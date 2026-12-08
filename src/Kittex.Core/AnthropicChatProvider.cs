using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kittex.Services;
using static Kittex.Core.ProviderHttp;

namespace Kittex.Core;

public sealed class AnthropicChatProvider(HttpClient client, Func<string?> readKey) : IChatProvider, IWorkModelProvider
{
    private static readonly Uri MessagesEndpoint = new("https://api.anthropic.com/v1/messages");
    private const int MaxOutputTokens = 4096;

    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActiveLifecycle(connection);
        if (string.IsNullOrWhiteSpace(connection.Model))
            throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "Enter an Anthropic model before sending a message.");
        if (history.Count == 0 || history[^1].Role != "user" || history.Any(turn =>
            turn.Role is not ("user" or "assistant") || turn.Text is null ||
            (turn.Role == "user" && string.IsNullOrEmpty(turn.Text) && turn.Attachments.Count == 0)))
            throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "The conversation contains invalid Anthropic message history.");

        var capabilities = ChatContextInspector.GetCapabilities(Anthropic, connection.Model);
        if (!capabilities.SupportsChat)
            throw new ProviderServiceException(ProviderErrorKind.UnsupportedContent, $"Anthropic model “{connection.Model}” does not support chat responses.");

        if (capabilities.MaxContextTokens is { } maxTokens && ChatContextInspector.EstimateHistoryTokens(history) > maxTokens)
        {
            throw new ProviderServiceException(ProviderErrorKind.ContextTooLarge,
                $"This conversation exceeds {connection.Model}’s {maxTokens:N0}-token context limit.");
        }

        var key = ReadKey(cancellationToken);
        var messages = await BuildMessagesAsync(connection, capabilities, history, cancellationToken).ConfigureAwait(false);
        var (emitDisabled, budgetTokens, maxOutTokens) = ResolveThinkingConfig(connection.Model, connection.ThinkingEffort);

        string payloadJson = emitDisabled
            ? JsonSerializer.Serialize(new
            {
                model = connection.Model,
                messages,
                max_tokens = maxOutTokens,
                thinking = new { type = "disabled" },
                stream = true
            })
            : budgetTokens > 0
                ? JsonSerializer.Serialize(new
                {
                    model = connection.Model,
                    messages,
                    max_tokens = maxOutTokens,
                    thinking = new { type = "enabled", budget_tokens = budgetTokens },
                    stream = true
                })
                : JsonSerializer.Serialize(new
                {
                    model = connection.Model,
                    messages,
                    max_tokens = MaxOutputTokens,
                    stream = true
                });

        using var request = new HttpRequestMessage(HttpMethod.Post, MessagesEndpoint)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        Authenticate(request, Anthropic, key, connection.WorkspaceId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        string requestId = Guid.NewGuid().ToString("N");

        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "anthropic-chat",
            logRequest = request.ToString(),
            logPayload = JsonNode.Parse(payloadJson),
            logTimestamp = DateTimeOffset.UtcNow
        });
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "anthropic-chat",
            logResponse = response.ToString(),
            logToken = cancellationToken,
            logTimestamp = DateTimeOffset.UtcNow
        });
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "Anthropic could not find the selected model or workspace.");
        if (!response.IsSuccessStatusCode)
            throw await ReadStatusErrorAsync(response, Anthropic, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
            throw new ProviderServiceException(ProviderErrorKind.InvalidResponse, "Anthropic returned an unexpected response format.");

        using var reader = CreateEventReader(await OpenStreamAsync(response, cancellationToken).ConfigureAwait(false));
        long? input = null;
        long? cacheCreation = null;
        long? cacheRead = null;
        long? output = null;
        string? stopReason = null;

        var requestEvents = new List<JsonElement>();
        try
        {
            while (await ReadEventAsync(reader, cancellationToken).ConfigureAwait(false) is { } data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var payload = ParseEvent(data);
                var root = payload.RootElement;
                var usage = default(JsonElement);
                var type = GetString(root, "type");
                switch (type)
                {
                    case "content_block_start":
                        var block = GetProperty(root, "content_block");
                        string? chatBlockType = GetString(block, "type");
                        if (chatBlockType is "tool_use" or "server_tool_use" or "mcp_tool_use")
                            throw UnsupportedContent();
                        if (chatBlockType is "thinking" or "redacted_thinking")
                            break;
                        if (chatBlockType == "text" && GetString(block, "text") is { Length: > 0 } initialText)
                            yield return new StreamEvent(initialText);
                        break;
                    case "content_block_delta":
                        var delta = GetProperty(root, "delta");
                        switch (GetString(delta, "type"))
                        {
                            case "text_delta":
                                string text = GetString(delta, "text") ?? throw MalformedEvent();
                                if (text.Length > 0)
                                    yield return new StreamEvent(text);
                                break;
                            case "thinking_delta":
                            case "signature_delta":
                                break;
                            case "input_json_delta":
                                throw UnsupportedContent();
                            case null:
                                throw MalformedEvent();
                        }
                        break;
                    case "message_start":
                        usage = GetProperty(GetProperty(root, "message"), "usage");
                        break;
                    case "message_delta":
                        stopReason = GetString(GetProperty(root, "delta"), "stop_reason") ?? stopReason;
                        usage = GetProperty(root, "usage");
                        break;
                    case "message_stop":
                        if (stopReason is "max_tokens" or "model_context_window_exceeded")
                            throw new ProviderServiceException(ProviderErrorKind.Incomplete, "Anthropic stopped before finishing the reply because it reached a token limit.");
                        if (stopReason is "tool_use" or "pause_turn")
                            throw UnsupportedContent();
                        yield break;
                    case "error":
                        throw CreateError(Anthropic, GetProperty(root, "error"));
                    case null or "":
                        throw MalformedEvent();
                }

                if (usage.ValueKind == JsonValueKind.Object)
                {
                    var previous = (input, cacheCreation, cacheRead, output);
                    input = GetTokenCount(usage, "input_tokens") ?? input;
                    cacheCreation = GetTokenCount(usage, "cache_creation_input_tokens") ?? cacheCreation;
                    cacheRead = GetTokenCount(usage, "cache_read_input_tokens") ?? cacheRead;
                    if (type == "message_delta")
                        output = GetTokenCount(usage, "output_tokens") ?? output;
                    if (previous != (input, cacheCreation, cacheRead, output))
                    {
                        long? totalInput = GetTotalInput(input, cacheCreation, cacheRead);
                        if (totalInput is not null || output is not null)
                            yield return new StreamEvent("", new TokenUsage(totalInput, output));
                    }
                }
            }
        }
        finally
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "anthropic-chat",
                phase = "response",
                statusCode = (int)response.StatusCode,
                events = requestEvents.ToArray(),
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new ProviderServiceException(ProviderErrorKind.Incomplete, "The Anthropic stream ended before the reply was complete.");
    }

    private static async Task<object[]> BuildMessagesAsync(
        ChatConnection connection,
        ModelCapabilities capabilities,
        IReadOnlyList<ChatTurn> history,
        CancellationToken cancellationToken)
    {
        var messages = new List<object>(history.Count);
        long totalAttachmentBytes = 0;
        foreach (var turn in history)
        {
            if (turn.Text.Length == 0 && turn.Attachments.Count == 0)
                continue;

            if (turn.Attachments.Count == 0)
            {
                messages.Add(new { role = turn.Role, content = turn.Text });
                continue;
            }

            if (turn.Role != "user")
                throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "Only user messages can include attachments.");

            var blocks = new List<object>(turn.Attachments.Count + 1);
            foreach (var attachment in turn.Attachments)
            {
                if (ChatContextInspector.CheckAttachmentCompatibility(connection with { Provider = Anthropic }, capabilities, attachment) is { } issue)
                    throw new ProviderServiceException(ProviderErrorKind.UnsupportedContent, issue);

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
                    throw new ProviderServiceException(ProviderErrorKind.RequestRejected,
                        $"Kittex couldn’t read the attached file “{attachment.FileName}”.");
                }

                if (ChatAttachmentValidator.VerifyPayloadBytes(attachment, bytes) is { } payloadError)
                    throw new ProviderServiceException(ProviderErrorKind.UnsupportedContent, payloadError);

                if (attachment.Kind == ChatAttachmentKind.Image && bytes.LongLength > ChatContextInspector.AnthropicMaxRawImageBytes)
                {
                    throw new ProviderServiceException(ProviderErrorKind.UnsupportedContent,
                        $"“{attachment.FileName}” exceeds Anthropic’s 5 MiB base64 image limit.");
                }

                totalAttachmentBytes += ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType)
                    ? Math.Min(bytes.LongLength, 64 * 1024L)
                    : bytes.LongLength;
                if (capabilities.MaxTotalAttachmentBytes > 0 && totalAttachmentBytes > capabilities.MaxTotalAttachmentBytes)
                {
                    throw new ProviderServiceException(ProviderErrorKind.ContextTooLarge,
                        $"Combined attachments exceed Anthropic’s {ChatAttachmentValidator.FormatSize(capabilities.MaxTotalAttachmentBytes)} request limit.");
                }

                switch (attachment.Kind)
                {
                    case ChatAttachmentKind.Image:
                        blocks.Add(new
                        {
                            type = "image",
                            source = new
                            {
                                type = "base64",
                                media_type = attachment.MediaType,
                                data = Convert.ToBase64String(bytes)
                            }
                        });
                        break;
                    case ChatAttachmentKind.Pdf:
                        blocks.Add(new
                        {
                            type = "document",
                            title = attachment.FileName,
                            source = new
                            {
                                type = "base64",
                                media_type = "application/pdf",
                                data = Convert.ToBase64String(bytes)
                            }
                        });
                        break;
                    case ChatAttachmentKind.Text:
                        {
                            string extractedText = ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType)
                                ? await DocumentIngestionService.ExtractAttachmentTextForWireAsync(attachment, bytes, cancellationToken).ConfigureAwait(false)
                                : ChatAttachmentValidator.DecodeUtf8Text(bytes);
                            blocks.Add(new
                            {
                                type = "document",
                                title = attachment.FileName,
                                source = new
                                {
                                    type = "text",
                                    media_type = "text/plain",
                                    data = extractedText
                                }
                            });
                            break;
                        }
                }
            }

            if (turn.Text.Length > 0)
                blocks.Add(new { type = "text", text = turn.Text });

            messages.Add(new { role = turn.Role, content = blocks.ToArray() });
        }

        return messages.ToArray();
    }

    private string ReadKey(CancellationToken cancellationToken)
    {
        string? key;
        try
        {
            key = readKey();
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderServiceException(ProviderErrorKind.InvalidKey, "The saved Anthropic API key could not be read.");
        }

        if (!IsValidKey(key))
            throw new ProviderServiceException(ProviderErrorKind.InvalidKey, "Save a valid Anthropic API key before sending a message.");
        return key!;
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
            throw new ProviderServiceException(ProviderErrorKind.Unavailable, "Kittex could not reach Anthropic.");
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
            throw new ProviderServiceException(ProviderErrorKind.Unavailable, "The Anthropic response stream could not be opened.");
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
            throw new ProviderServiceException(ProviderErrorKind.InvalidResponse, "Anthropic sent invalid UTF-8 in the response stream.");
        }
        catch (Exception error) when (IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderServiceException(ProviderErrorKind.Unavailable, "The connection to Anthropic was interrupted.");
        }
    }

    private static JsonDocument ParseEvent(string data)
    {
        try
        {
            return JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            throw MalformedEvent();
        }
    }

    private static long? GetTotalInput(long? input, long? cacheCreation, long? cacheRead)
    {
        if (input is null && cacheCreation is null && cacheRead is null)
            return null;
        try
        {
            return checked(input.GetValueOrDefault() + cacheCreation.GetValueOrDefault() + cacheRead.GetValueOrDefault());
        }
        catch (OverflowException)
        {
            throw MalformedEvent();
        }
    }

    private static ProviderServiceException MalformedEvent() =>
        new(ProviderErrorKind.InvalidResponse, "Anthropic sent a malformed response stream event.");

    private static ProviderServiceException UnsupportedContent() =>
        new(ProviderErrorKind.UnsupportedContent, "Anthropic returned a tool action that this chat does not support.");

    public async IAsyncEnumerable<WorkModelStreamEvent> StreamWorkTurnAsync(
        WorkModelTurnRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = request.Connection ?? throw new ArgumentNullException(nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActiveLifecycle(connection);

        if (string.IsNullOrWhiteSpace(connection.Model))
            throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "Enter an Anthropic model before sending a Work prompt.");
        if (request.Messages is null || request.Messages.Count == 0)
            throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "Work turn requires at least one message.");

        var capabilities = ChatContextInspector.GetCapabilities(Anthropic, connection.Model);
        if (!capabilities.SupportsChat)
            throw new ProviderServiceException(ProviderErrorKind.UnsupportedContent, $"Anthropic model “{connection.Model}” does not support chat or Work responses.");

        var (endpointUri, configuredOrigin) = ResolveWorkEndpoint(connection);
        string? normalizedOrigin = null;
        if (configuredOrigin is not null)
        {
            OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, endpointUri);
            normalizedOrigin = OriginCredentialGuard.NormalizeOrigin(configuredOrigin);
        }

        string key = ReadKey(cancellationToken);
        string payloadJson = await BuildWorkMessagesPayloadAsync(
            connection,
            capabilities,
            request.SystemInstructions,
            request.Messages,
            request.Tools,
            cancellationToken).ConfigureAwait(false);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        Authenticate(httpRequest, Anthropic, key, connection.WorkspaceId);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        string requestId = Guid.NewGuid().ToString("N");

        BackgroundLogService.LogAsync(new
        {
            requestId,
            loghttpSource = "anthropic-work",
            loghttpRequest = request.ToString(),
            logpayload = JsonNode.Parse(payloadJson),
            loghttpTimestamp = DateTimeOffset.UtcNow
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
                logSource = "anthropic-work",
                phase = "response-error",
                statusCode = (int)response.StatusCode,
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "Anthropic could not find the selected model or workspace.");
        if (!response.IsSuccessStatusCode)
            throw await ReadStatusErrorAsync(response, Anthropic, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
            throw new ProviderServiceException(ProviderErrorKind.InvalidResponse, "Anthropic returned an unexpected response format.");

        using var reader = CreateEventReader(await OpenStreamAsync(response, cancellationToken).ConfigureAwait(false));
        long? input = null;
        long? cacheCreation = null;
        long? cacheRead = null;
        long? output = null;
        string? stopReason = null;
        var activeThinkingBlocks = new SortedDictionary<int, AnthropicThinkingBlockAccumulator>();
        var activeToolBlocks = new SortedDictionary<int, AnthropicToolBlockAccumulator>();
        int nextFallbackBlockIndex = 0;

        var responseEvents = new List<JsonElement>();
        try
        {
            while (await ReadEventAsync(reader, cancellationToken).ConfigureAwait(false) is { } data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (data == "[DONE]")
                {
                    foreach (var (_, pendingThinking) in activeThinkingBlocks)
                    {
                        yield return new WorkModelStreamEvent(
                            WorkModelEventKind.ThinkingDelta,
                            Delta: "",
                            ThinkingBlock: pendingThinking.ToRecord());
                    }

                    foreach (var (_, pendingBlock) in activeToolBlocks)
                    {
                        if (!string.IsNullOrWhiteSpace(pendingBlock.Name))
                        {
                            string argsJson = pendingBlock.ResolveArgumentsJson();
                            yield return new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall(pendingBlock.Id, pendingBlock.Name!, argsJson, pendingBlock.Index));
                        }
                    }

                    yield return new WorkModelStreamEvent(WorkModelEventKind.Completed);
                    yield break;
                }

                using var payload = ParseEvent(data);
                var root = payload.RootElement;
                var usage = default(JsonElement);
                var type = GetString(root, "type");
                switch (type)
                {
                    case "content_block_start":
                        {
                            int blockIndex = ReadBlockIndex(root, ref nextFallbackBlockIndex);
                            var block = GetProperty(root, "content_block");
                            string? blockType = GetString(block, "type");
                            switch (blockType)
                            {
                                case "thinking":
                                    {
                                        var thinkAcc = new AnthropicThinkingBlockAccumulator
                                        {
                                            Index = blockIndex,
                                            Type = "thinking"
                                        };
                                        if (GetString(block, "signature") is { Length: > 0 } initSig)
                                            thinkAcc.Signature.Append(initSig);
                                        if (GetString(block, "thinking") is { Length: > 0 } initThinking)
                                        {
                                            thinkAcc.Thinking.Append(initThinking);
                                            yield return new WorkModelStreamEvent(WorkModelEventKind.ThinkingDelta, Delta: initThinking);
                                        }

                                        activeThinkingBlocks[blockIndex] = thinkAcc;
                                        break;
                                    }
                                case "redacted_thinking":
                                    {
                                        activeThinkingBlocks[blockIndex] = new AnthropicThinkingBlockAccumulator
                                        {
                                            Index = blockIndex,
                                            Type = "redacted_thinking",
                                            Data = GetString(block, "data") ?? ""
                                        };
                                        break;
                                    }
                                case "text":
                                    if (GetString(block, "text") is { Length: > 0 } initialText)
                                        yield return new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: initialText);
                                    break;
                                case "tool_use":
                                    {
                                        string id = GetString(block, "id") ?? $"toolu_{blockIndex}";
                                        string? name = GetString(block, "name");
                                        string? initialInputJson = null;
                                        var inputEl = GetProperty(block, "input");
                                        if (inputEl.ValueKind == JsonValueKind.Object)
                                        {
                                            string rawInput = inputEl.GetRawText();
                                            if (rawInput != "{}")
                                                initialInputJson = rawInput;
                                        }

                                        activeToolBlocks[blockIndex] = new AnthropicToolBlockAccumulator
                                        {
                                            Index = blockIndex,
                                            Id = id,
                                            Name = name,
                                            InitialInputJson = initialInputJson
                                        };
                                        break;
                                    }
                            }
                            break;
                        }

                    case "content_block_delta":
                        {
                            int blockIndex = ReadBlockIndex(root, ref nextFallbackBlockIndex);
                            var delta = GetProperty(root, "delta");
                            switch (GetString(delta, "type"))
                            {
                                case "thinking_delta":
                                    {
                                        string thinkText = GetString(delta, "thinking") ?? "";
                                        if (activeThinkingBlocks.TryGetValue(blockIndex, out var thinkAcc))
                                            thinkAcc.Thinking.Append(thinkText);
                                        if (thinkText.Length > 0)
                                            yield return new WorkModelStreamEvent(WorkModelEventKind.ThinkingDelta, Delta: thinkText);
                                        break;
                                    }
                                case "signature_delta":
                                    {
                                        string sigDelta = GetString(delta, "signature") ?? "";
                                        if (activeThinkingBlocks.TryGetValue(blockIndex, out var thinkAcc))
                                            thinkAcc.Signature.Append(sigDelta);
                                        break;
                                    }
                                case "text_delta":
                                    string text = GetString(delta, "text") ?? throw MalformedEvent();
                                    if (text.Length > 0)
                                        yield return new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: text);
                                    break;
                                case "input_json_delta":
                                    {
                                        string partialJson = GetString(delta, "partial_json") ?? "";
                                        if (activeToolBlocks.TryGetValue(blockIndex, out var toolAcc))
                                        {
                                            toolAcc.PartialJson.Append(partialJson);
                                        }
                                        break;
                                    }
                                case null:
                                    throw MalformedEvent();
                            }
                            break;
                        }

                    case "content_block_stop":
                        {
                            var idxProp = GetProperty(root, "index");
                            if (idxProp.ValueKind == JsonValueKind.Number && idxProp.TryGetInt32(out int stoppedIndex))
                            {
                                if (activeThinkingBlocks.Remove(stoppedIndex, out var completedThinking))
                                {
                                    yield return new WorkModelStreamEvent(
                                        WorkModelEventKind.ThinkingDelta,
                                        Delta: "",
                                        ThinkingBlock: completedThinking.ToRecord());
                                }

                                if (activeToolBlocks.Remove(stoppedIndex, out var completedTool) &&
                                    !string.IsNullOrWhiteSpace(completedTool.Name))
                                {
                                    string argsJson = completedTool.ResolveArgumentsJson();
                                    yield return new WorkModelStreamEvent(
                                        WorkModelEventKind.ToolCall,
                                        ToolCall: new ChatToolCall(completedTool.Id, completedTool.Name!, argsJson, completedTool.Index));
                                }
                            }
                            break;
                        }

                    case "message_start":
                        usage = GetProperty(GetProperty(root, "message"), "usage");
                        break;

                    case "message_delta":
                        stopReason = GetString(GetProperty(root, "delta"), "stop_reason") ?? stopReason;
                        usage = GetProperty(root, "usage");
                        break;

                    case "message_stop":
                        {
                            foreach (var (_, pendingThinking) in activeThinkingBlocks)
                            {
                                yield return new WorkModelStreamEvent(
                                    WorkModelEventKind.ThinkingDelta,
                                    Delta: "",
                                    ThinkingBlock: pendingThinking.ToRecord());
                            }

                            activeThinkingBlocks.Clear();

                            foreach (var (_, pendingBlock) in activeToolBlocks)
                            {
                                if (!string.IsNullOrWhiteSpace(pendingBlock.Name))
                                {
                                    string argsJson = pendingBlock.ResolveArgumentsJson();
                                    yield return new WorkModelStreamEvent(
                                        WorkModelEventKind.ToolCall,
                                        ToolCall: new ChatToolCall(pendingBlock.Id, pendingBlock.Name!, argsJson, pendingBlock.Index));
                                }
                            }

                            activeToolBlocks.Clear();
                            if (stopReason is "max_tokens" or "model_context_window_exceeded")
                                throw new ProviderServiceException(ProviderErrorKind.Incomplete, "Anthropic stopped before finishing the reply because it reached a token limit.");

                            yield return new WorkModelStreamEvent(WorkModelEventKind.Completed);
                            yield break;
                        }

                    case "error":
                        throw CreateError(Anthropic, GetProperty(root, "error"));

                    case null or "":
                        throw MalformedEvent();
                }

                if (usage.ValueKind == JsonValueKind.Object)
                {
                    var previous = (input, cacheCreation, cacheRead, output);
                    input = GetTokenCount(usage, "input_tokens") ?? input;
                    cacheCreation = GetTokenCount(usage, "cache_creation_input_tokens") ?? cacheCreation;
                    cacheRead = GetTokenCount(usage, "cache_read_input_tokens") ?? cacheRead;
                    if (type == "message_delta")
                        output = GetTokenCount(usage, "output_tokens") ?? output;
                    if (previous != (input, cacheCreation, cacheRead, output))
                    {
                        long? totalInput = GetTotalInput(input, cacheCreation, cacheRead);
                        if (totalInput is not null || output is not null)
                            yield return new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(totalInput, output));
                    }
                }
            }
        }
        finally
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "anthropic-work",
                phase = "response",
                statusCode = (int)response.StatusCode,
                events = responseEvents.ToArray(),
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new ProviderServiceException(ProviderErrorKind.Incomplete, "The Anthropic stream ended before the reply was complete.");
    }

    private static (Uri EndpointUri, string? ConfiguredOrigin) ResolveWorkEndpoint(ChatConnection connection)
    {
        if (string.IsNullOrWhiteSpace(connection.EndpointBaseUrl))
            return (MessagesEndpoint, null);

        string rawBase = connection.EndpointBaseUrl.Trim();
        if (!Uri.TryCreate(rawBase, UriKind.Absolute, out var baseUri))
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Configure a valid HTTP or HTTPS Anthropic endpoint URL.");

        string normalizedBaseOrigin = OriginCredentialGuard.NormalizeOrigin(baseUri);
        string configuredOrigin = !string.IsNullOrWhiteSpace(connection.EndpointOrigin)
            ? connection.EndpointOrigin
            : normalizedBaseOrigin;

        string trimmedPath = baseUri.AbsolutePath.TrimEnd('/');
        Uri endpointUri = trimmedPath.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
            ? new UriBuilder(baseUri) { Query = "", Fragment = "" }.Uri
            : BuildOpenAiCompatibleEndpoint(rawBase, "messages");

        return (endpointUri, configuredOrigin);
    }

    private static int ReadBlockIndex(JsonElement root, ref int fallback)
    {
        var idxProp = GetProperty(root, "index");
        if (idxProp.ValueKind == JsonValueKind.Number && idxProp.TryGetInt32(out int idx) && idx >= 0)
            return idx;
        return fallback++;
    }

    internal static (bool EmitDisabled, int BudgetTokens, int MaxTokens) ResolveThinkingConfig(
        string? model,
        ThinkingEffort requested)
    {
        var effective = ProviderModelCatalog.NormalizeThinkingEffort(Anthropic, model, requested);
        return effective switch
        {
            ThinkingEffort.Off => (true, 0, MaxOutputTokens),
            ThinkingEffort.Low => (false, 1024, Math.Max(MaxOutputTokens, 1024 + 4096)),
            ThinkingEffort.Medium => (false, 4096, Math.Max(MaxOutputTokens, 4096 + 4096)),
            ThinkingEffort.High => (false, 10000, Math.Max(MaxOutputTokens, 10000 + 4096)),
            ThinkingEffort.ExtraHigh => (false, 16000, Math.Max(MaxOutputTokens, 16000 + 4096)),
            _ => (false, 0, MaxOutputTokens)
        };
    }

    private static async Task<string> BuildWorkMessagesPayloadAsync(
        ChatConnection connection,
        ModelCapabilities capabilities,
        string? systemInstructions,
        IReadOnlyList<WorkConversationMessage> messages,
        IReadOnlyList<ChatToolDefinition>? tools,
        CancellationToken cancellationToken)
    {
        var (emitDisabled, budgetTokens, maxOutTokens) = ResolveThinkingConfig(connection.Model, connection.ThinkingEffort);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model", connection.Model);
            writer.WriteNumber("max_tokens", maxOutTokens);
            writer.WriteBoolean("stream", true);

            if (emitDisabled)
            {
                writer.WritePropertyName("thinking");
                writer.WriteStartObject();
                writer.WriteString("type", "disabled");
                writer.WriteEndObject();
            }
            else if (budgetTokens > 0)
            {
                writer.WritePropertyName("thinking");
                writer.WriteStartObject();
                writer.WriteString("type", "enabled");
                writer.WriteNumber("budget_tokens", budgetTokens);
                writer.WriteEndObject();
            }

            if (!string.IsNullOrWhiteSpace(systemInstructions))
                writer.WriteString("system", systemInstructions);

            writer.WritePropertyName("messages");
            writer.WriteStartArray();

            int i = 0;
            while (i < messages.Count)
            {
                var msg = messages[i];
                string role = (msg.Role ?? "").Trim().ToLowerInvariant();
                if (role == "tool")
                {
                    writer.WriteStartObject();
                    writer.WriteString("role", "user");
                    writer.WritePropertyName("content");
                    writer.WriteStartArray();
                    while (i < messages.Count && string.Equals((messages[i].Role ?? "").Trim(), "tool", StringComparison.OrdinalIgnoreCase))
                    {
                        var toolMsg = messages[i];
                        writer.WriteStartObject();
                        writer.WriteString("type", "tool_result");
                        writer.WriteString("tool_use_id", toolMsg.ToolCallId ?? "");
                        writer.WriteString("content", toolMsg.Content ?? "");
                        if (toolMsg.IsError)
                            writer.WriteBoolean("is_error", true);
                        writer.WriteEndObject();
                        i++;
                    }
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    continue;
                }

                if (role == "assistant")
                {
                    writer.WriteStartObject();
                    writer.WriteString("role", "assistant");
                    writer.WritePropertyName("content");
                    writer.WriteStartArray();

                    bool wroteAnyBlock = false;
                    if (!emitDisabled && msg.ThinkingBlocks is { Count: > 0 })
                    {
                        foreach (var tb in msg.ThinkingBlocks)
                        {
                            if (string.Equals(tb.Type, "redacted_thinking", StringComparison.Ordinal))
                            {
                                writer.WriteStartObject();
                                writer.WriteString("type", "redacted_thinking");
                                writer.WriteString("data", tb.Data ?? "");
                                writer.WriteEndObject();
                                wroteAnyBlock = true;
                            }
                            else if (string.Equals(tb.Type, "thinking", StringComparison.Ordinal))
                            {
                                writer.WriteStartObject();
                                writer.WriteString("type", "thinking");
                                writer.WriteString("thinking", tb.Thinking ?? "");
                                writer.WriteString("signature", tb.Signature ?? "");
                                writer.WriteEndObject();
                                wroteAnyBlock = true;
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(msg.Content))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "text");
                        writer.WriteString("text", msg.Content);
                        writer.WriteEndObject();
                        wroteAnyBlock = true;
                    }

                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        foreach (var tc in msg.ToolCalls)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("type", "tool_use");
                            writer.WriteString("id", tc.Id);
                            writer.WriteString("name", tc.Name);
                            writer.WritePropertyName("input");
                            WriteJsonObjectOrEmpty(writer, tc.ArgumentsJson);
                            writer.WriteEndObject();
                            wroteAnyBlock = true;
                        }
                    }

                    if (!wroteAnyBlock)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("type", "text");
                        writer.WriteString("text", " ");
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    i++;
                    continue;
                }

                if (msg.Attachments.Count > 0)
                {
                    var fakeTurn = new ChatTurn("work-user", "user", msg.Content ?? "", connection.Id, connection.Model, "complete", Attachments: msg.Attachments);
                    var built = await BuildMessagesAsync(connection, capabilities, [fakeTurn], cancellationToken).ConfigureAwait(false);
                    foreach (var item in built)
                        JsonSerializer.Serialize(writer, item);
                }
                else
                {
                    writer.WriteStartObject();
                    writer.WriteString("role", "user");
                    writer.WriteString("content", msg.Content ?? "");
                    writer.WriteEndObject();
                }

                i++;
            }

            writer.WriteEndArray();

            if (tools is { Count: > 0 })
            {
                writer.WritePropertyName("tools");
                writer.WriteStartArray();
                foreach (var tool in tools)
                {
                    if (string.IsNullOrWhiteSpace(tool.Name))
                        throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "Tool definitions must specify a function name.");

                    writer.WriteStartObject();
                    writer.WriteString("name", tool.Name);
                    if (!string.IsNullOrWhiteSpace(tool.Description))
                        writer.WriteString("description", tool.Description);
                    writer.WritePropertyName("input_schema");
                    WriteJsonObjectOrSchema(writer, tool.ParametersJsonSchema);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static void WriteJsonObjectOrEmpty(Utf8JsonWriter writer, string? rawJson)
    {
        if (!string.IsNullOrWhiteSpace(rawJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    doc.RootElement.WriteTo(writer);
                    return;
                }
            }
            catch (JsonException)
            {
            }
        }

        writer.WriteStartObject();
        writer.WriteEndObject();
    }

    private static void WriteJsonObjectOrSchema(Utf8JsonWriter writer, string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "object");
            writer.WriteEndObject();
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            doc.RootElement.WriteTo(writer);
        }
        catch (JsonException)
        {
            throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "Tool definition contains an invalid JSON schema.");
        }
    }

    private sealed class AnthropicThinkingBlockAccumulator
    {
        public int Index { get; init; }
        public required string Type { get; init; }
        public StringBuilder Thinking { get; } = new();
        public StringBuilder Signature { get; } = new();
        public string? Data { get; init; }

        public AnthropicThinkingBlock ToRecord() =>
            string.Equals(Type, "redacted_thinking", StringComparison.Ordinal)
                ? new AnthropicThinkingBlock("redacted_thinking", Data: Data ?? "")
                : new AnthropicThinkingBlock("thinking", Thinking: Thinking.ToString(), Signature: Signature.ToString());
    }

    private sealed class AnthropicToolBlockAccumulator
    {
        public int Index { get; init; }
        public required string Id { get; init; }
        public string? Name { get; init; }
        public string? InitialInputJson { get; init; }
        public StringBuilder PartialJson { get; } = new();

        public string ResolveArgumentsJson()
        {
            if (PartialJson.Length > 0)
                return PartialJson.ToString();
            if (!string.IsNullOrWhiteSpace(InitialInputJson))
                return InitialInputJson!;
            return "{}";
        }
    }
}
