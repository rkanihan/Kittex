using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kittex.Services;
using static Kittex.Core.ProviderHttp;

namespace Kittex.Core;

public enum OpenAiChatError
{
    Configuration,
    Unauthorized,
    Forbidden,
    ModelNotFound,
    RateLimit,
    Unavailable,
    Rejected,
    Transport,
    InvalidResponse,
    Incomplete,
    ProviderFailure,
    QuotaExhausted,
    ContextTooLarge,
    UnsupportedContent
}

public sealed class OpenAiChatException : InvalidOperationException
{
    internal OpenAiChatException(OpenAiChatError category, string message) : base(message) => Category = category;

    public OpenAiChatError Category { get; }
}

public sealed class OpenAiChatProvider(HttpClient client, Func<string?> readKey) : IChatProvider, IWorkModelProvider
{
    private static readonly Uri ResponsesEndpoint = new("https://api.openai.com/v1/responses");

    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActiveLifecycle(connection);
        if (string.IsNullOrWhiteSpace(connection.Model))
            throw new OpenAiChatException(OpenAiChatError.Configuration, "Enter an OpenAI model before sending a message.");

        if (history.Count == 0 || history.Any(turn =>
            turn.Role is not ("user" or "assistant") || turn.Text is null ||
            (turn.Role == "user" && turn.Text.Length == 0 && turn.Attachments.Count == 0)))
        {
            throw new OpenAiChatException(OpenAiChatError.Configuration, "The conversation contains invalid OpenAI message history.");
        }

        var capabilities = ChatContextInspector.GetCapabilities(OpenAi, connection.Model);
        if (!capabilities.SupportsChat)
            throw new OpenAiChatException(OpenAiChatError.UnsupportedContent, $"OpenAI model “{connection.Model}” does not support chat responses.");

        if (capabilities.MaxContextTokens is { } maxTokens && ChatContextInspector.EstimateHistoryTokens(history) > maxTokens)
        {
            throw new OpenAiChatException(OpenAiChatError.ContextTooLarge,
                $"This conversation exceeds {connection.Model}’s {maxTokens:N0}-token context limit.");
        }

        var key = ReadKey();
        var input = await BuildInputAsync(connection, capabilities, history, cancellationToken).ConfigureAwait(false);
        string? reasoningEffort = ResolveReasoningEffortWireValue(connection.Model, connection.ThinkingEffort);

        string payloadJson = reasoningEffort is null
            ? JsonSerializer.Serialize(new
            {
                model = connection.Model,
                input,
                stream = true,
                store = false
            })
            : JsonSerializer.Serialize(new
            {
                model = connection.Model,
                input,
                reasoning = new { effort = reasoningEffort },
                stream = true,
                store = false
            });

        using var request = new HttpRequestMessage(HttpMethod.Post, ResponsesEndpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        Authenticate(request, OpenAi, key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        string requestId = Guid.NewGuid().ToString("N");

        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "openai-chat",
            logRequest = request.ToString(),
            logPayload = JsonNode.Parse(payloadJson),
            logTimestamp = DateTimeOffset.UtcNow
        });
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "openai-chat",
            logResponse = response.ToString(),
            logToken = cancellationToken,
            logTimestamp = DateTimeOffset.UtcNow
        });
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new OpenAiChatException(OpenAiChatError.ModelNotFound, "OpenAI could not find the selected model.");

            throw AsOpenAiError(await ReadStatusErrorAsync(response, OpenAi, cancellationToken).ConfigureAwait(false));
        }

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
            throw new OpenAiChatException(OpenAiChatError.InvalidResponse, "OpenAI returned an unexpected response format.");

        using var reader = CreateEventReader(await OpenStreamAsync(response, cancellationToken).ConfigureAwait(false));
        var sawTextDelta = false;

        var requestEvents = new List<JsonElement>();
        try
        {
            while (await ReadEventAsync(reader, cancellationToken).ConfigureAwait(false) is { } data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (data == "[DONE]")
                    break;

                var (type, delta, completedText, usage, failure) = ParseEvent(data);
                if (!sawTextDelta && type == "response.completed" && completedText is { Length: > 0 })
                {
                    yield return new StreamEvent(completedText);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (usage is not null)
                {
                    yield return new StreamEvent("", usage);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                if (failure is not null)
                    throw failure;

                switch (type)
                {
                    case "response.output_text.delta":
                    case "response.refusal.delta":
                        if (delta is { Length: > 0 })
                        {
                            sawTextDelta = true;
                            yield return new StreamEvent(delta);
                        }
                        break;
                    case "response.completed":
                        yield break;
                    case "response.incomplete":
                        throw new OpenAiChatException(OpenAiChatError.Incomplete, "OpenAI reported that the response was incomplete.");
                    case "response.cancelled":
                        throw new OpenAiChatException(OpenAiChatError.Incomplete, "OpenAI reported that the response was cancelled.");
                }
            }
        }
        finally
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "openai-chat",
                phase = "response",
                statusCode = (int)response.StatusCode,
                events = requestEvents.ToArray(),
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new OpenAiChatException(OpenAiChatError.Incomplete, "The OpenAI stream ended before the response was complete.");
    }

    private static async Task<object[]> BuildInputAsync(
        ChatConnection connection,
        ModelCapabilities capabilities,
        IReadOnlyList<ChatTurn> history,
        CancellationToken cancellationToken)
    {
        var items = new object[history.Count];
        long totalAttachmentBytes = 0;
        for (int index = 0; index < history.Count; index++)
        {
            var turn = history[index];
            if (turn.Attachments.Count == 0)
            {
                items[index] = new { role = turn.Role, content = turn.Text };
                continue;
            }

            if (turn.Role != "user")
                throw new OpenAiChatException(OpenAiChatError.Configuration, "Only user messages can include attachments.");

            var blocks = new List<object>(turn.Attachments.Count + 1);
            foreach (var attachment in turn.Attachments)
            {
                if (ChatContextInspector.CheckAttachmentCompatibility(connection with { Provider = OpenAi }, capabilities, attachment) is { } issue)
                    throw new OpenAiChatException(OpenAiChatError.UnsupportedContent, issue);

                byte[] bytes;
                try
                {
                    bytes = await attachment.ReadBytesAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    throw new OpenAiChatException(OpenAiChatError.Configuration,
                        $"Kittex couldn’t read the attached file “{attachment.FileName}”.");
                }

                if (ChatAttachmentValidator.VerifyPayloadBytes(attachment, bytes) is { } payloadError)
                    throw new OpenAiChatException(OpenAiChatError.UnsupportedContent, payloadError);

                totalAttachmentBytes += ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType)
                    ? Math.Min(bytes.LongLength, 64 * 1024L)
                    : bytes.LongLength;
                if (capabilities.MaxTotalAttachmentBytes > 0 && totalAttachmentBytes > capabilities.MaxTotalAttachmentBytes)
                {
                    throw new OpenAiChatException(OpenAiChatError.ContextTooLarge,
                        $"Combined attachments exceed OpenAI’s {ChatAttachmentValidator.FormatSize(capabilities.MaxTotalAttachmentBytes)} request limit.");
                }

                switch (attachment.Kind)
                {
                    case ChatAttachmentKind.Image:
                        blocks.Add(new
                        {
                            type = "input_image",
                            image_url = $"data:{attachment.MediaType};base64,{Convert.ToBase64String(bytes)}",
                            detail = "auto"
                        });
                        break;
                    case ChatAttachmentKind.Pdf:
                        blocks.Add(new
                        {
                            type = "input_file",
                            filename = attachment.FileName,
                            file_data = $"data:application/pdf;base64,{Convert.ToBase64String(bytes)}"
                        });
                        break;
                    case ChatAttachmentKind.Text:
                        {
                            string extractedText = ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType)
                                ? await DocumentIngestionService.ExtractAttachmentTextForWireAsync(attachment, bytes, cancellationToken).ConfigureAwait(false)
                                : ChatAttachmentValidator.DecodeUtf8Text(bytes);
                            blocks.Add(new
                            {
                                type = "input_text",
                                text = $"Attached file ({attachment.FileName}):\n{extractedText}"
                            });
                            break;
                        }
                }
            }

            if (turn.Text.Length > 0)
                blocks.Add(new { type = "input_text", text = turn.Text });

            items[index] = new { role = turn.Role, content = blocks.ToArray() };
        }

        return items;
    }

    private string ReadKey()
    {
        string? key;
        try
        {
            key = readKey();
        }
        catch (Exception)
        {
            throw new OpenAiChatException(OpenAiChatError.Configuration, "The saved OpenAI key could not be read.");
        }

        if (string.IsNullOrEmpty(key))
            throw new OpenAiChatException(OpenAiChatError.Configuration, "Save an OpenAI API key before sending a message.");

        if (!IsValidKey(key))
            throw new OpenAiChatException(OpenAiChatError.Configuration, "The saved OpenAI API key has an invalid format.");

        return key;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OpenAiChatException(OpenAiChatError.Transport, "Kittex could not reach OpenAI.");
        }
    }

    private static async Task<Stream> OpenStreamAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OpenAiChatException(OpenAiChatError.Transport, "The OpenAI response stream could not be opened.");
        }
    }

    private static async Task<string?> ReadEventAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadEventDataAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (DecoderFallbackException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OpenAiChatException(OpenAiChatError.InvalidResponse, "OpenAI sent invalid UTF-8 in the response stream.");
        }
        catch (Exception error) when (IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OpenAiChatException(OpenAiChatError.Transport, "The connection to OpenAI was interrupted.");
        }
    }

    private static (string Type, string? Delta, string? CompletedText, TokenUsage? Usage, OpenAiChatException? Failure) ParseEvent(string data)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            JsonElement root = json.RootElement;
            if (GetString(root, "type") is { Length: > 0 } type)
            {
                var response = GetProperty(root, "response");
                switch (type)
                {
                    case "response.output_text.delta":
                    case "response.refusal.delta":
                        if (GetString(root, "delta") is { } delta)
                            return (type, delta, null, null, null);
                        break;
                    case "response.output_item.added":
                        if (IsToolCallItem(GetProperty(root, "item")))
                            return (type, null, null, null, UnsupportedToolAction());
                        return (type, null, null, null, null);
                    case "response.function_call_arguments.delta":
                    case "response.function_call_arguments.done":
                    case "response.custom_tool_call_input.delta":
                    case "response.custom_tool_call_input.done":
                    case "response.mcp_call_arguments.delta":
                    case "response.mcp_call_arguments.done":
                        return (type, null, null, null, UnsupportedToolAction());
                    case "response.completed":
                        if (GetString(response, "status") == "completed")
                        {
                            if (ContainsToolCall(response))
                                return (type, null, null, ReadUsage(response), UnsupportedToolAction());
                            return (type, null, ExtractCompletedText(response), ReadUsage(response), null);
                        }
                        break;
                    case "response.incomplete":
                    case "response.cancelled":
                        return (type, null, null, ReadUsage(response), null);
                    case "response.failed":
                        return (type, null, null, ReadUsage(response),
                            AsOpenAiError(CreateError(OpenAi, GetProperty(response, "error")), streaming: true));
                    case "error":
                        var errorPayload = GetProperty(root, "error");
                        if (errorPayload.ValueKind != JsonValueKind.Object)
                            errorPayload = root;
                        return (type, null, null, null, AsOpenAiError(CreateError(OpenAi, errorPayload), streaming: true));
                    default:
                        return (type, null, null, null, null);
                }
            }
        }
        catch (JsonException)
        {
            // Omit the raw stream event from the error shown to the user.
        }

        throw new OpenAiChatException(OpenAiChatError.InvalidResponse, "OpenAI sent a malformed response stream event.");
    }

    private static bool IsToolCallItem(JsonElement item) =>
        GetString(item, "type") is "function_call" or "custom_tool_call" or "mcp_call" or "computer_call";

    private static bool ContainsToolCall(JsonElement response)
    {
        var output = GetProperty(response, "output");
        if (output.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in output.EnumerateArray())
        {
            if (IsToolCallItem(item))
                return true;
        }

        return false;
    }

    private static string? ExtractCompletedText(JsonElement response)
    {
        var output = GetProperty(response, "output");
        if (output.ValueKind != JsonValueKind.Array)
            return null;

        StringBuilder? text = null;
        foreach (var item in output.EnumerateArray())
        {
            if (GetString(item, "type") != "message")
                continue;

            var content = GetProperty(item, "content");
            if (content.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var part in content.EnumerateArray())
            {
                var partType = GetString(part, "type");
                var fragment = partType switch
                {
                    "output_text" => GetString(part, "text"),
                    "refusal" => GetString(part, "refusal"),
                    _ => null
                };
                if (!string.IsNullOrEmpty(fragment))
                {
                    text ??= new StringBuilder();
                    text.Append(fragment);
                }
            }
        }

        return text?.ToString();
    }

    private static TokenUsage? ReadUsage(JsonElement response)
    {
        var usage = GetProperty(response, "usage");
        long? input = GetTokenCount(usage, "input_tokens");
        long? output = GetTokenCount(usage, "output_tokens");
        return input is not null || output is not null ? new TokenUsage(input, output) : null;
    }

    private static OpenAiChatException UnsupportedToolAction() =>
        new(OpenAiChatError.UnsupportedContent, "OpenAI returned a tool action that this chat does not support.");

    private static OpenAiChatException AsOpenAiError(ProviderServiceException error, bool streaming = false) =>
        new(error.Kind switch
        {
            ProviderErrorKind.InvalidKey => OpenAiChatError.Unauthorized,
            ProviderErrorKind.AccessDenied => OpenAiChatError.Forbidden,
            ProviderErrorKind.RateLimited => OpenAiChatError.RateLimit,
            ProviderErrorKind.QuotaExhausted => OpenAiChatError.QuotaExhausted,
            ProviderErrorKind.ContextTooLarge => OpenAiChatError.ContextTooLarge,
            ProviderErrorKind.UnsupportedContent => OpenAiChatError.UnsupportedContent,
            ProviderErrorKind.Unavailable => OpenAiChatError.Unavailable,
            _ => streaming ? OpenAiChatError.ProviderFailure : OpenAiChatError.Rejected
        }, error.Message);

    public async IAsyncEnumerable<WorkModelStreamEvent> StreamWorkTurnAsync(
        WorkModelTurnRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = request.Connection ?? throw new ArgumentNullException(nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActiveLifecycle(connection);

        if (string.IsNullOrWhiteSpace(connection.Model))
            throw new OpenAiChatException(OpenAiChatError.Configuration, "Enter an OpenAI model before sending a Work prompt.");
        if (request.Messages is null || request.Messages.Count == 0)
            throw new OpenAiChatException(OpenAiChatError.Configuration, "Work turn requires at least one message.");

        var capabilities = ChatContextInspector.GetCapabilities(OpenAi, connection.Model);
        if (!capabilities.SupportsChat)
            throw new OpenAiChatException(OpenAiChatError.UnsupportedContent, $"OpenAI model “{connection.Model}” does not support chat or Work responses.");

        var (endpointUri, configuredOrigin) = ResolveWorkEndpoint(connection);
        string? normalizedOrigin = null;
        if (configuredOrigin is not null)
        {
            OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, endpointUri);
            normalizedOrigin = OriginCredentialGuard.NormalizeOrigin(configuredOrigin);
        }

        string? key;
        if (!string.IsNullOrWhiteSpace(connection.EndpointBaseUrl) &&
            connection.BillingKind == BillingProfileKind.LocalEndpoint)
        {
            string? rawKey = null;
            try { rawKey = readKey(); } catch { }
            key = string.IsNullOrEmpty(rawKey) ? null : ReadKey();
        }
        else
        {
            key = ReadKey();
        }

        var inputItems = await BuildWorkInputAsync(connection, capabilities, request.Messages, cancellationToken).ConfigureAwait(false);
        string? reasoningEffort = ResolveReasoningEffortWireValue(connection.Model, connection.ThinkingEffort);
        string payloadJson = SerializeWorkResponsesPayload(
            connection.Model,
            request.SystemInstructions,
            inputItems,
            request.Tools,
            reasoningEffort);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(key))
            Authenticate(httpRequest, OpenAi, key);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        string requestId = Guid.NewGuid().ToString("N");

        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "openai-work",
            logRequest = request.ToString(),
            loghttpRequest = httpRequest.ToString(),
            logKey = key?.ToString(),
            logpayload = JsonNode.Parse(payloadJson),
            logTimestamp = DateTimeOffset.UtcNow
        });
        using var response = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (normalizedOrigin is not null)
            OriginCredentialGuard.InspectResponseRedirect(normalizedOrigin, endpointUri, response);

        if (!response.IsSuccessStatusCode)
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "openai-work",
                phase = "response-error",
                statusCode = (int)response.StatusCode,
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new OpenAiChatException(OpenAiChatError.ModelNotFound, "OpenAI could not find the selected model.");

            throw AsOpenAiError(await ReadStatusErrorAsync(response, OpenAi, cancellationToken).ConfigureAwait(false));
        }

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
            throw new OpenAiChatException(OpenAiChatError.InvalidResponse, "OpenAI returned an unexpected response format.");

        using var reader = CreateEventReader(await OpenStreamAsync(response, cancellationToken).ConfigureAwait(false));
        var toolAccumulators = new SortedDictionary<int, WorkFunctionCallAccumulator>();
        var itemIdToOutputIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        bool sawTextDelta = false;
        int fallbackToolIndex = 0;

        var responseEvents = new List<JsonElement>();
        try
        {
            while (await ReadEventAsync(reader, cancellationToken).ConfigureAwait(false) is { } data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (data == "[DONE]")
                {
                    foreach (var (_, acc) in toolAccumulators)
                    {
                        if (!acc.Emitted && !string.IsNullOrWhiteSpace(acc.Name))
                        {
                            acc.Emitted = true;
                            string args = acc.Arguments.Length > 0 ? acc.Arguments.ToString() : "{}";
                            yield return new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall(acc.CallId ?? $"call_{acc.OutputIndex}", acc.Name!, args, acc.OutputIndex));
                        }
                    }

                    yield return new WorkModelStreamEvent(WorkModelEventKind.Completed);
                    yield break;
                }

                JsonDocument json;
                try
                {
                    json = JsonDocument.Parse(data);
                }
                catch (JsonException)
                {
                    throw new OpenAiChatException(OpenAiChatError.InvalidResponse, "OpenAI sent a malformed response stream event.");
                }

                using (json)
                {
                    var root = json.RootElement;
                    responseEvents.Add(root.Clone());

                    string? type = GetString(root, "type");
                    if (string.IsNullOrEmpty(type))
                        throw new OpenAiChatException(OpenAiChatError.InvalidResponse, "OpenAI sent a malformed response stream event.");

                    var respEl = GetProperty(root, "response");
                    switch (type)
                    {
                        case "response.reasoning_summary_text.delta":
                        case "response.reasoning_text.delta":
                        case "response.reasoning.delta":
                            {
                                if (GetString(root, "delta") is { Length: > 0 } thinkDelta)
                                {
                                    yield return new WorkModelStreamEvent(WorkModelEventKind.ThinkingDelta, Delta: thinkDelta);
                                }
                                break;
                            }

                        case "response.output_text.delta":
                        case "response.refusal.delta":
                            {
                                if (GetString(root, "delta") is { Length: > 0 } textDelta)
                                {
                                    sawTextDelta = true;
                                    yield return new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: textDelta);
                                }
                                break;
                            }

                        case "response.output_item.added":
                            {
                                var item = GetProperty(root, "item");
                                string? itemType = GetString(item, "type");
                                int outIdx = ReadOutputIndex(root, ref fallbackToolIndex);
                                if (itemType == "function_call")
                                {
                                    string? itemId = GetString(item, "id");
                                    string? callId = GetString(item, "call_id") ?? itemId;
                                    string? fnName = GetString(item, "name");
                                    string? initArgs = GetString(item, "arguments");
                                    if (!toolAccumulators.TryGetValue(outIdx, out var acc))
                                    {
                                        acc = new WorkFunctionCallAccumulator { OutputIndex = outIdx };
                                        toolAccumulators[outIdx] = acc;
                                    }

                                    if (!string.IsNullOrEmpty(callId))
                                        acc.CallId = callId;
                                    if (!string.IsNullOrEmpty(fnName))
                                        acc.Name = fnName;
                                    if (!string.IsNullOrEmpty(initArgs) && acc.Arguments.Length == 0)
                                        acc.Arguments.Append(initArgs);
                                    if (!string.IsNullOrEmpty(itemId))
                                        itemIdToOutputIndex[itemId] = outIdx;
                                }
                                else if (itemType == "reasoning")
                                {
                                    var summaryArr = GetProperty(item, "summary");
                                    if (summaryArr.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var sPart in summaryArr.EnumerateArray())
                                        {
                                            if (GetString(sPart, "text") is { Length: > 0 } sText)
                                                yield return new WorkModelStreamEvent(WorkModelEventKind.ThinkingDelta, Delta: sText);
                                        }
                                    }
                                }
                                break;
                            }

                        case "response.function_call_arguments.delta":
                            {
                                int outIdx = ResolveAccumulatorIndex(root, itemIdToOutputIndex, ref fallbackToolIndex);
                                if (!toolAccumulators.TryGetValue(outIdx, out var acc))
                                {
                                    acc = new WorkFunctionCallAccumulator { OutputIndex = outIdx };
                                    toolAccumulators[outIdx] = acc;
                                }

                                if (GetString(root, "name") is { Length: > 0 } fnName && string.IsNullOrEmpty(acc.Name))
                                    acc.Name = fnName;
                                if (GetString(root, "call_id") is { Length: > 0 } cid && string.IsNullOrEmpty(acc.CallId))
                                    acc.CallId = cid;
                                if (GetString(root, "delta") is { Length: > 0 } argDelta)
                                    acc.Arguments.Append(argDelta);
                                break;
                            }

                        case "response.function_call_arguments.done":
                            {
                                int outIdx = ResolveAccumulatorIndex(root, itemIdToOutputIndex, ref fallbackToolIndex);
                                if (!toolAccumulators.TryGetValue(outIdx, out var acc))
                                {
                                    acc = new WorkFunctionCallAccumulator { OutputIndex = outIdx };
                                    toolAccumulators[outIdx] = acc;
                                }

                                if (GetString(root, "name") is { Length: > 0 } fnName)
                                    acc.Name = fnName;
                                if (GetString(root, "call_id") is { Length: > 0 } cid)
                                    acc.CallId = cid;
                                if (GetString(root, "arguments") is { Length: > 0 } fullArgs)
                                {
                                    acc.Arguments.Clear();
                                    acc.Arguments.Append(fullArgs);
                                }

                                if (!acc.Emitted && !string.IsNullOrWhiteSpace(acc.Name))
                                {
                                    acc.Emitted = true;
                                    string args = acc.Arguments.Length > 0 ? acc.Arguments.ToString() : "{}";
                                    yield return new WorkModelStreamEvent(
                                        WorkModelEventKind.ToolCall,
                                        ToolCall: new ChatToolCall(acc.CallId ?? $"call_{outIdx}", acc.Name!, args, outIdx));
                                }
                                break;
                            }

                        case "response.output_item.done":
                            {
                                var item = GetProperty(root, "item");
                                if (GetString(item, "type") == "function_call")
                                {
                                    int outIdx = ResolveAccumulatorIndex(root, itemIdToOutputIndex, ref fallbackToolIndex);
                                    toolAccumulators.TryGetValue(outIdx, out var acc);
                                    if (acc is null || !acc.Emitted)
                                    {
                                        string? callId = GetString(item, "call_id") ?? GetString(item, "id") ?? acc?.CallId ?? $"call_{outIdx}";
                                        string? name = GetString(item, "name") ?? acc?.Name;
                                        string? args = GetString(item, "arguments");
                                        if (string.IsNullOrEmpty(args) && acc is { Arguments.Length: > 0 })
                                            args = acc.Arguments.ToString();
                                        if (!string.IsNullOrWhiteSpace(name))
                                        {
                                            if (acc is not null)
                                                acc.Emitted = true;
                                            else
                                                toolAccumulators[outIdx] = new WorkFunctionCallAccumulator { OutputIndex = outIdx, CallId = callId, Name = name, Emitted = true };

                                            yield return new WorkModelStreamEvent(
                                                WorkModelEventKind.ToolCall,
                                                ToolCall: new ChatToolCall(callId!, name!, string.IsNullOrWhiteSpace(args) ? "{}" : args!, outIdx));
                                        }
                                    }
                                }
                                break;
                            }

                        case "response.completed":
                            {
                                var output = GetProperty(respEl, "output");
                                if (output.ValueKind == JsonValueKind.Array)
                                {
                                    int idx = 0;
                                    foreach (var item in output.EnumerateArray())
                                    {
                                        if (GetString(item, "type") == "function_call")
                                        {
                                            bool alreadyEmitted = toolAccumulators.Values.Any(a =>
                                                a.Emitted &&
                                                (a.OutputIndex == idx ||
                                                (!string.IsNullOrEmpty(a.CallId) &&
                                                (string.Equals(a.CallId, GetString(item, "call_id"), StringComparison.Ordinal) ||
                                                string.Equals(a.CallId, GetString(item, "id"), StringComparison.Ordinal)))));
                                            if (!alreadyEmitted)
                                            {
                                                string callId = GetString(item, "call_id") ?? GetString(item, "id") ?? $"call_{idx}";
                                                string? fnName = GetString(item, "name");
                                                string fnArgs = GetString(item, "arguments") ?? "{}";
                                                if (!string.IsNullOrWhiteSpace(fnName))
                                                {
                                                    toolAccumulators[idx] = new WorkFunctionCallAccumulator { OutputIndex = idx, CallId = callId, Name = fnName, Emitted = true };
                                                    yield return new WorkModelStreamEvent(
                                                        WorkModelEventKind.ToolCall,
                                                        ToolCall: new ChatToolCall(callId, fnName!, string.IsNullOrWhiteSpace(fnArgs) ? "{}" : fnArgs, idx));
                                                }
                                            }
                                        }

                                        idx++;
                                    }
                                }

                                foreach (var (_, acc) in toolAccumulators)
                                {
                                    if (!acc.Emitted && !string.IsNullOrWhiteSpace(acc.Name))
                                    {
                                        acc.Emitted = true;
                                        string args = acc.Arguments.Length > 0 ? acc.Arguments.ToString() : "{}";
                                        yield return new WorkModelStreamEvent(
                                            WorkModelEventKind.ToolCall,
                                            ToolCall: new ChatToolCall(acc.CallId ?? $"call_{acc.OutputIndex}", acc.Name!, args, acc.OutputIndex));
                                    }
                                }

                                if (!sawTextDelta && ExtractCompletedText(respEl) is { Length: > 0 } completedText)
                                {
                                    yield return new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: completedText);
                                }

                                if (ReadUsage(respEl) is { } usage)
                                {
                                    yield return new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: usage);
                                }

                                yield return new WorkModelStreamEvent(WorkModelEventKind.Completed);
                                yield break;
                            }

                        case "response.incomplete":
                            throw new OpenAiChatException(OpenAiChatError.Incomplete, "OpenAI reported that the response was incomplete.");
                        case "response.cancelled":
                            throw new OpenAiChatException(OpenAiChatError.Incomplete, "OpenAI reported that the response was cancelled.");
                        case "response.failed":
                            throw AsOpenAiError(CreateError(OpenAi, GetProperty(respEl, "error")), streaming: true);
                        case "error":
                            {
                                var errorPayload = GetProperty(root, "error");
                                if (errorPayload.ValueKind != JsonValueKind.Object)
                                    errorPayload = root;
                                throw AsOpenAiError(CreateError(OpenAi, errorPayload), streaming: true);
                            }
                    }
                }
            }
        }
        finally
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "openai-work",
                phase = "response",
                statusCode = (int)response.StatusCode,
                events = responseEvents.ToArray(),
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new OpenAiChatException(OpenAiChatError.Incomplete, "The OpenAI stream ended before the response was complete.");
    }

    private static (Uri EndpointUri, string? ConfiguredOrigin) ResolveWorkEndpoint(ChatConnection connection)
    {
        if (string.IsNullOrWhiteSpace(connection.EndpointBaseUrl))
            return (ResponsesEndpoint, null);

        string rawBase = connection.EndpointBaseUrl.Trim();
        if (!Uri.TryCreate(rawBase, UriKind.Absolute, out var baseUri))
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Configure a valid HTTP or HTTPS OpenAI endpoint URL.");

        string normalizedBaseOrigin = OriginCredentialGuard.NormalizeOrigin(baseUri);
        string configuredOrigin = !string.IsNullOrWhiteSpace(connection.EndpointOrigin)
            ? connection.EndpointOrigin
            : normalizedBaseOrigin;

        string trimmedPath = baseUri.AbsolutePath.TrimEnd('/');
        Uri endpointUri = trimmedPath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? new UriBuilder(baseUri) { Query = "", Fragment = "" }.Uri
            : BuildOpenAiCompatibleEndpoint(rawBase, "responses");

        return (endpointUri, configuredOrigin);
    }

    private static int ReadOutputIndex(JsonElement root, ref int fallbackToolIndex)
    {
        var idxEl = GetProperty(root, "output_index");
        if (idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out int parsed) && parsed >= 0)
            return parsed;
        return fallbackToolIndex++;
    }

    private static int ResolveAccumulatorIndex(
        JsonElement root,
        Dictionary<string, int> itemIdToOutputIndex,
        ref int fallbackToolIndex)
    {
        var idxEl = GetProperty(root, "output_index");
        if (idxEl.ValueKind == JsonValueKind.Number && idxEl.TryGetInt32(out int parsed) && parsed >= 0)
            return parsed;

        if (GetString(root, "item_id") is { Length: > 0 } itemId &&
            itemIdToOutputIndex.TryGetValue(itemId, out int mapped))
        {
            return mapped;
        }

        return fallbackToolIndex++;
    }

    private static async Task<List<object>> BuildWorkInputAsync(
        ChatConnection connection,
        ModelCapabilities capabilities,
        IReadOnlyList<WorkConversationMessage> messages,
        CancellationToken cancellationToken)
    {
        var items = new List<object>(messages.Count);
        long totalAttachmentBytes = 0;

        foreach (var msg in messages)
        {
            string role = (msg.Role ?? "").Trim().ToLowerInvariant();
            if (role == "tool")
            {
                items.Add(new
                {
                    type = "function_call_output",
                    call_id = msg.ToolCallId ?? "",
                    output = msg.Content ?? ""
                });
                continue;
            }

            if (role == "assistant")
            {
                if (!string.IsNullOrEmpty(msg.Content))
                {
                    items.Add(new
                    {
                        role = "assistant",
                        content = msg.Content
                    });
                }

                if (msg.ToolCalls is { Count: > 0 })
                {
                    foreach (var tc in msg.ToolCalls)
                    {
                        items.Add(new
                        {
                            type = "function_call",
                            call_id = tc.Id,
                            name = tc.Name,
                            arguments = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson
                        });
                    }
                }

                continue;
            }

            if (msg.Attachments.Count == 0)
            {
                items.Add(new
                {
                    role = "user",
                    content = msg.Content ?? ""
                });
                continue;
            }

            var fakeTurn = new ChatTurn("work-user", "user", msg.Content ?? "", connection.Id, connection.Model, "complete", Attachments: msg.Attachments);
            var converted = await BuildInputAsync(connection, capabilities, [fakeTurn], cancellationToken).ConfigureAwait(false);
            foreach (var c in converted)
                items.Add(c);
            _ = totalAttachmentBytes;
        }

        return items;
    }

    internal static string? ResolveReasoningEffortWireValue(string? model, ThinkingEffort requested)
    {
        string normalizedModel = (model ?? "").Trim();
        var effective = ProviderModelCatalog.NormalizeThinkingEffort(OpenAi, normalizedModel, requested);
        return effective switch
        {
            ThinkingEffort.Off => "none",
            ThinkingEffort.Low => "low",
            ThinkingEffort.Medium => "medium",
            ThinkingEffort.High => "high",
            ThinkingEffort.ExtraHigh =>
                ProviderModelCatalog.SupportsOpenAiExtraHighWireEffort(normalizedModel)
                    ? "xhigh"
                    : "high",
            _ => null
        };
    }

    private static string SerializeWorkResponsesPayload(
        string model,
        string? systemInstructions,
        List<object> inputItems,
        IReadOnlyList<ChatToolDefinition>? tools,
        string? reasoningEffort = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model);
            if (!string.IsNullOrWhiteSpace(systemInstructions))
                writer.WriteString("instructions", systemInstructions);
            writer.WritePropertyName("input");
            JsonSerializer.Serialize(writer, inputItems);
            if (!string.IsNullOrEmpty(reasoningEffort))
            {
                writer.WritePropertyName("reasoning");
                writer.WriteStartObject();
                writer.WriteString("effort", reasoningEffort);
                writer.WriteEndObject();
            }
            writer.WriteBoolean("stream", true);
            writer.WriteBoolean("store", false);

            if (tools is { Count: > 0 })
            {
                writer.WritePropertyName("tools");
                writer.WriteStartArray();
                foreach (var tool in tools)
                {
                    if (string.IsNullOrWhiteSpace(tool.Name))
                        throw new OpenAiChatException(OpenAiChatError.Configuration, "Tool definitions must specify a function name.");

                    writer.WriteStartObject();
                    writer.WriteString("type", "function");
                    writer.WriteString("name", tool.Name);
                    if (!string.IsNullOrWhiteSpace(tool.Description))
                        writer.WriteString("description", tool.Description);
                    writer.WritePropertyName("parameters");
                    if (string.IsNullOrWhiteSpace(tool.ParametersJsonSchema))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "object");
                        writer.WriteEndObject();
                    }
                    else
                    {
                        using var schemaDoc = JsonDocument.Parse(tool.ParametersJsonSchema);
                        schemaDoc.RootElement.WriteTo(writer);
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private sealed class WorkFunctionCallAccumulator
    {
        public int OutputIndex { get; init; }
        public string? CallId { get; set; }
        public string? Name { get; set; }
        public StringBuilder Arguments { get; } = new();
        public bool Emitted { get; set; }
    }
}
