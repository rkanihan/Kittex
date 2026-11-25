using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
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

public sealed class OpenAiChatProvider(HttpClient client, Func<string?> readKey) : IChatProvider
{
    private static readonly Uri ResponsesEndpoint = new("https://api.openai.com/v1/responses");

    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
        using var request = new HttpRequestMessage(HttpMethod.Post, ResponsesEndpoint)
        {
            Content = JsonContent.Create(new
            {
                model = connection.Model,
                input,
                stream = true,
                store = false
            })
        };
        Authenticate(request, OpenAi, key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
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

                totalAttachmentBytes += bytes.LongLength;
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
                        blocks.Add(new
                        {
                            type = "input_text",
                            text = $"Attached file ({attachment.FileName}):\n{ChatAttachmentValidator.DecodeUtf8Text(bytes)}"
                        });
                        break;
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
}
