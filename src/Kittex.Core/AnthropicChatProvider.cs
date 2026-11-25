using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using static Kittex.Core.ProviderHttp;

namespace Kittex.Core;

public sealed class AnthropicChatProvider(HttpClient client, Func<string?> readKey) : IChatProvider
{
    private static readonly Uri MessagesEndpoint = new("https://api.anthropic.com/v1/messages");
    private const int MaxOutputTokens = 4096;

    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
        using var request = new HttpRequestMessage(HttpMethod.Post, MessagesEndpoint)
        {
            Content = JsonContent.Create(new
            {
                model = connection.Model,
                messages,
                max_tokens = MaxOutputTokens,
                stream = true
            })
        };
        Authenticate(request, Anthropic, key, connection.WorkspaceId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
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
                    if (GetString(block, "type") is "tool_use" or "server_tool_use" or "mcp_tool_use")
                        throw UnsupportedContent();
                    if (GetString(block, "type") == "text" && GetString(block, "text") is { Length: > 0 } initialText)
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

                totalAttachmentBytes += bytes.LongLength;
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
                        blocks.Add(new
                        {
                            type = "document",
                            title = attachment.FileName,
                            source = new
                            {
                                type = "text",
                                media_type = "text/plain",
                                data = ChatAttachmentValidator.DecodeUtf8Text(bytes)
                            }
                        });
                        break;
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
}
