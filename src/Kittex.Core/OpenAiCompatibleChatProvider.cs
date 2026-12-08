using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kittex.Services;
using static Kittex.Core.ProviderHttp;

namespace Kittex.Core;

public sealed record EndpointProbeResult(
    string NormalizedOrigin,
    IReadOnlyList<string> Models,
    EndpointCapabilities Capabilities);

public sealed record FirstPartyHandoffDescriptor(
    string Provider,
    string DisplayName,
    string ConsumerUrl,
    string NormalizedOrigin,
    ConnectionAccessKind AccessKind,
    string RouteBadge,
    string Summary);

public sealed class OpenAiCompatibleChatProvider : IChatProvider, IWorkModelProvider
{
    private static readonly Lazy<HttpClient> SharedOriginBoundClient =
        new(OriginCredentialGuard.CreateOriginBoundHttpClient);

    private const int MaxCatalogProbeBytes = 4 * 1024 * 1024;
    private readonly HttpClient _client;
    private readonly Func<string?> _readKey;
    private readonly IReadOnlyList<ChatToolDefinition>? _defaultTools;

    public OpenAiCompatibleChatProvider(
        HttpClient client,
        Func<string?> readKey,
        IReadOnlyList<ChatToolDefinition>? tools = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(readKey);
        _client = client;
        _readKey = readKey;
        _defaultTools = tools;
    }

    public OpenAiCompatibleChatProvider(
        Func<string?> readKey,
        IReadOnlyList<ChatToolDefinition>? tools = null)
        : this(SharedOriginBoundClient.Value, readKey, tools)
    {
    }

    public static EndpointCapabilities BaselineCapabilities => new(
        Text: true,
        Streaming: true,
        Vision: false,
        Attachments: false,
        Tools: false,
        Citations: false,
        Audio: false);

    public static FirstPartyHandoffDescriptor GetConsumerHandoff(string provider) => provider switch
    {
        DeepSeek => new FirstPartyHandoffDescriptor(
            Provider: DeepSeek,
            DisplayName: "DeepSeek Chat (Web)",
            ConsumerUrl: "https://chat.deepseek.com",
            NormalizedOrigin: "https://chat.deepseek.com:443",
            AccessKind: ConnectionAccessKind.ExternalHandoff,
            RouteBadge: ExternalClientManager.GetRouteBadge(ConnectionAccessKind.ExternalHandoff),
            Summary: "Opens DeepSeek’s first-party consumer chat separately from DeepSeek API platform balance."),
        Grok => new FirstPartyHandoffDescriptor(
            Provider: Grok,
            DisplayName: "Grok Consumer (grok.com)",
            ConsumerUrl: "https://grok.com",
            NormalizedOrigin: "https://grok.com:443",
            AccessKind: ConnectionAccessKind.ExternalHandoff,
            RouteBadge: ExternalClientManager.GetRouteBadge(ConnectionAccessKind.ExternalHandoff),
            Summary: "Opens Grok’s consumer web destination separately from xAI API accounts and billing."),
        Gemini => new FirstPartyHandoffDescriptor(
            Provider: Gemini,
            DisplayName: "Google Gemini (Web)",
            ConsumerUrl: "https://gemini.google.com",
            NormalizedOrigin: "https://gemini.google.com:443",
            AccessKind: ConnectionAccessKind.ExternalHandoff,
            RouteBadge: ExternalClientManager.GetRouteBadge(ConnectionAccessKind.ExternalHandoff),
            Summary: "Opens Google’s first-party Gemini consumer app separately from Gemini Developer API projects."),
        _ => throw new ArgumentException($"Provider '{provider}' does not define a consumer web handoff.", nameof(provider))
    };

    public static ChatConnection CreateConsumerHandoffConnection(string id, string provider, string? displayName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var descriptor = GetConsumerHandoff(provider);
        return new ChatConnection(
            Id: id,
            DisplayName: string.IsNullOrWhiteSpace(displayName) ? descriptor.DisplayName : displayName.Trim(),
            Model: "",
            Provider: descriptor.Provider,
            AccessKind: ConnectionAccessKind.ExternalHandoff,
            BillingKind: BillingProfileKind.PersonalSubscription,
            EndpointOrigin: descriptor.NormalizedOrigin,
            EndpointBaseUrl: descriptor.ConsumerUrl,
            LifecycleState: SessionLifecycleState.Active);
    }

    public Task<EndpointProbeResult> TestConnectionAsync(
        ChatConnection connection,
        CancellationToken cancellationToken = default) =>
        ProbeEndpointAsync(connection, cancellationToken);

    public async Task<EndpointProbeResult> ProbeEndpointAsync(
        ChatConnection connection,
        CancellationToken cancellationToken = default,
        bool probeCapabilitiesEndpoint = false)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActiveLifecycle(connection);
        EnsureNativeOrSessionRoute(connection);

        var (modelsUri, configuredOrigin) = ResolveEndpoint(connection, "models");
        OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, modelsUri);
        string normalizedOrigin = OriginCredentialGuard.NormalizeOrigin(configuredOrigin);

        string provider = EffectiveProvider(connection.Provider);
        string? key = ReadKey(connection, provider, cancellationToken);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));

        var models = new List<string>();
        var seenModels = new HashSet<string>(StringComparer.Ordinal);
        var capabilities = BaselineCapabilities;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, modelsUri);
            AuthenticateOptionalOrRequired(request, connection, provider, key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            OriginCredentialGuard.InspectResponseRedirect(normalizedOrigin, modelsUri, response);
            if (!response.IsSuccessStatusCode)
                throw await ReadStatusErrorAsync(response, provider, deadline.Token).ConfigureAwait(false);

            await response.Content.LoadIntoBufferAsync(MaxCatalogProbeBytes, deadline.Token).ConfigureAwait(false);
            using var payload = JsonDocument.Parse(
                await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false));
            var root = payload.RootElement;

            capabilities = MergeExplicitCapabilities(capabilities, root);

            var data = GetProperty(root, "data");
            if (data.ValueKind != JsonValueKind.Array)
            {
                throw new ProviderException(
                    ProviderErrorKind.InvalidResponse,
                    $"{Name(provider)} returned an invalid model catalog response.");
            }

            foreach (var entry in data.EnumerateArray())
            {
                string? id = GetString(entry, "id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    throw new ProviderException(
                        ProviderErrorKind.InvalidResponse,
                        $"{Name(provider)} returned a model entry without an identifier.");
                }

                if (seenModels.Add(id))
                    models.Add(id);

                if (string.IsNullOrWhiteSpace(connection.Model) ||
                    string.Equals(id, connection.Model, StringComparison.OrdinalIgnoreCase))
                {
                    capabilities = MergeExplicitCapabilities(capabilities, entry);
                }
            }

            if (probeCapabilitiesEndpoint)
            {
                var (capsUri, _) = ResolveEndpoint(connection, "capabilities");
                OriginCredentialGuard.EnsureSameOrigin(normalizedOrigin, capsUri);
                using var capsRequest = new HttpRequestMessage(HttpMethod.Get, capsUri);
                AuthenticateOptionalOrRequired(capsRequest, connection, provider, key);
                capsRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                using var capsResponse = await _client.SendAsync(capsRequest, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
                OriginCredentialGuard.InspectResponseRedirect(normalizedOrigin, capsUri, capsResponse);
                if (capsResponse.IsSuccessStatusCode)
                {
                    await capsResponse.Content.LoadIntoBufferAsync(MaxCatalogProbeBytes, deadline.Token).ConfigureAwait(false);
                    using var capsDoc = JsonDocument.Parse(
                        await capsResponse.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false));
                    capabilities = MergeExplicitCapabilities(capabilities, capsDoc.RootElement);
                }
                else if (capsResponse.StatusCode != HttpStatusCode.NotFound)
                {
                    throw await ReadStatusErrorAsync(capsResponse, provider, deadline.Token).ConfigureAwait(false);
                }
            }
        }
        catch (JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(
                ProviderErrorKind.InvalidResponse,
                $"{Name(provider)} returned malformed capability or model metadata.");
        }
        catch (Exception error) when (error is not ProviderServiceException && IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(
                ProviderErrorKind.Unavailable,
                $"Kittex could not reach {Name(provider)}.");
        }

        return new EndpointProbeResult(normalizedOrigin, models, capabilities);
    }

    public IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        CancellationToken cancellationToken) =>
        StreamWithToolsAsync(connection, history, _defaultTools, cancellationToken);

    public async IAsyncEnumerable<StreamEvent> StreamWithToolsAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        IReadOnlyList<ChatToolDefinition>? tools,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(history);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActiveLifecycle(connection);
        EnsureNativeOrSessionRoute(connection);

        string provider = EffectiveProvider(connection.Provider);
        string providerName = Name(provider);

        if (string.IsNullOrWhiteSpace(connection.Model))
            throw new ProviderException(ProviderErrorKind.RequestRejected, $"Enter a {providerName} model before sending a message.");

        if (history.Count == 0 || history[^1].Role != "user" || history.Any(turn =>
            turn.Role is not ("user" or "assistant") || turn.Text is null ||
            (turn.Role == "user" && turn.Text.Length == 0 && turn.Attachments.Count == 0)))
        {
            throw new ProviderException(ProviderErrorKind.RequestRejected, $"The conversation contains invalid {providerName} message history.");
        }

        if (connection.Capabilities is { Streaming: false } || connection.Capabilities is { Text: false })
        {
            throw new ProviderException(
                ProviderErrorKind.UnsupportedContent,
                $"Endpoint “{connection.DisplayName}” does not advertise text streaming support.");
        }

        bool toolsSupported = provider is Grok or DeepSeek || connection.Capabilities?.Tools == true;
        if (tools is { Count: > 0 } && !toolsSupported)
        {
            throw new ProviderException(
                ProviderErrorKind.UnsupportedContent,
                $"Tool calls are disabled for “{connection.DisplayName}” until capability probing confirms tool support.");
        }

        var capabilities = ChatContextInspector.GetCapabilities(connection);
        if (!capabilities.SupportsChat)
        {
            throw new ProviderException(
                ProviderErrorKind.UnsupportedContent,
                $"{providerName} model “{connection.Model}” does not support chat responses.");
        }

        if (capabilities.MaxContextTokens is { } maxTokens && ChatContextInspector.EstimateHistoryTokens(history) > maxTokens)
        {
            throw new ProviderException(
                ProviderErrorKind.ContextTooLarge,
                $"This conversation exceeds {connection.Model}’s {maxTokens:N0}-token context limit.");
        }

        var (endpointUri, configuredOrigin) = ResolveEndpoint(connection, "chat/completions");
        OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, endpointUri);
        string normalizedOrigin = OriginCredentialGuard.NormalizeOrigin(configuredOrigin);

        string? key = ReadKey(connection, provider, cancellationToken);
        var messages = await BuildMessagesAsync(connection, providerName, capabilities, history, cancellationToken).ConfigureAwait(false);
        string? reasoningEffort = ResolveReasoningEffortWireValue(provider, connection.Model, connection.ThinkingEffort);
        string payloadJson = SerializeChatCompletionPayload(connection.Model, messages, tools, reasoningEffort);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        AuthenticateOptionalOrRequired(request, connection, provider, key);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        string requestId = Guid.NewGuid().ToString("N");

        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "some-chat",
            logRequest = request.ToString(),
            logPayload = JsonNode.Parse(payloadJson),
            logTimestamp = DateTimeOffset.UtcNow
        });
        using var response = await SendAsync(request, providerName, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "some-chat",
            logResponse = response.ToString(),
            logToken = cancellationToken,
            logTimestamp = DateTimeOffset.UtcNow
        });

        OriginCredentialGuard.InspectResponseRedirect(normalizedOrigin, endpointUri, response);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                $"{providerName} could not find the selected model or chat completions endpoint.");
        }

        if (!response.IsSuccessStatusCode)
            throw await ReadStatusErrorAsync(response, provider, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderException(
                ProviderErrorKind.InvalidResponse,
                $"{providerName} returned an unexpected response format.");
        }

        using var reader = CreateEventReader(await OpenStreamAsync(response, providerName, cancellationToken).ConfigureAwait(false));
        var toolCalls = new SortedDictionary<int, ToolCallAccumulator>();
        bool emittedToolCalls = false;
        bool sawTerminalFinish = false;
        bool sawDone = false;
        long? lastInputTokens = null;
        long? lastOutputTokens = null;

        var requestEvents = new List<JsonElement>();
        try
        {
            while (await ReadEventAsync(reader, providerName, cancellationToken).ConfigureAwait(false) is { } data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (data == "[DONE]")
                {
                    sawDone = true;
                    break;
                }

                using var chunkDoc = ParseChunk(data, providerName);
                var root = chunkDoc.RootElement;

                var errorElement = GetProperty(root, "error");
                if (errorElement.ValueKind == JsonValueKind.Object)
                    throw CreateError(provider, errorElement);
                if (GetString(root, "type") == "error")
                    throw CreateError(provider, root);

                var choices = GetProperty(root, "choices");
                if (choices.ValueKind == JsonValueKind.Array)
                {
                    foreach (var choice in choices.EnumerateArray())
                    {
                        var delta = GetProperty(choice, "delta");
                        if (delta.ValueKind == JsonValueKind.Object)
                        {
                            if (GetString(delta, "content") is { Length: > 0 } contentDelta)
                            {
                                yield return new StreamEvent(contentDelta);
                            }

                            var deltaTools = GetProperty(delta, "tool_calls");
                            if (deltaTools.ValueKind == JsonValueKind.Array)
                            {
                                if (!toolsSupported)
                                {
                                    throw new ProviderException(
                                        ProviderErrorKind.UnsupportedContent,
                                        $"{providerName} returned a tool call that is not enabled for this connection.");
                                }

                                AccumulateToolCallDeltas(deltaTools, toolCalls);
                            }
                        }

                        string? finishReason = GetString(choice, "finish_reason");
                        switch (finishReason)
                        {
                            case "stop":
                                sawTerminalFinish = true;
                                break;
                            case "tool_calls":
                                sawTerminalFinish = true;
                                if (!emittedToolCalls && toolCalls.Count > 0)
                                {
                                    emittedToolCalls = true;
                                    foreach (var completedCall in FlushToolCalls(toolCalls, providerName))
                                        yield return new StreamEvent("", ToolCall: completedCall);
                                }
                                break;
                            case "length":
                                throw new ProviderException(
                                    ProviderErrorKind.Incomplete,
                                    $"{providerName} stopped before finishing the reply because it reached a token limit.");
                            case "content_filter":
                                throw new ProviderException(
                                    ProviderErrorKind.RequestRejected,
                                    $"{providerName} stopped the reply due to content filtering.");
                        }
                    }
                }

                var usageElement = GetProperty(root, "usage");
                if (usageElement.ValueKind == JsonValueKind.Object)
                {
                    long? promptTokens = GetTokenCount(usageElement, "prompt_tokens") ?? GetTokenCount(usageElement, "input_tokens");
                    long? completionTokens = GetTokenCount(usageElement, "completion_tokens") ?? GetTokenCount(usageElement, "output_tokens");
                    if ((promptTokens is not null || completionTokens is not null) &&
                        (promptTokens != lastInputTokens || completionTokens != lastOutputTokens))
                    {
                        lastInputTokens = promptTokens ?? lastInputTokens;
                        lastOutputTokens = completionTokens ?? lastOutputTokens;
                        yield return new StreamEvent("", new TokenUsage(lastInputTokens, lastOutputTokens));
                    }
                }
            }
        }
        finally
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "some-chat",
                phase = "response",
                statusCode = (int)response.StatusCode,
                logEvents = requestEvents.ToArray(),
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!emittedToolCalls && (sawDone || sawTerminalFinish) && toolCalls.Count > 0)
        {
            foreach (var completedCall in FlushToolCalls(toolCalls, providerName))
                yield return new StreamEvent("", ToolCall: completedCall);
        }

        if (!sawDone && !sawTerminalFinish)
        {
            throw new ProviderException(
                ProviderErrorKind.Incomplete,
                $"The {providerName} stream ended before the reply was complete.");
        }
    }

    private static string EffectiveProvider(string provider) => provider switch
    {
        DeepSeek => DeepSeek,
        Grok => Grok,
        OpenAi => OpenAi,
        _ => Compatible
    };

    private static void EnsureNativeOrSessionRoute(ChatConnection connection)
    {
        if (connection.AccessKind == ConnectionAccessKind.ExternalHandoff)
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                $"“{connection.DisplayName}” is an external handoff destination and opens in the provider’s first-party application.");
        }
    }

    private static (Uri EndpointUri, string ConfiguredOrigin) ResolveEndpoint(ChatConnection connection, string v1SubPath)
    {
        string provider = EffectiveProvider(connection.Provider);
        string? rawBaseUrl = connection.EndpointBaseUrl;
        string? rawOrigin = connection.EndpointOrigin;

        switch (provider)
        {
            case DeepSeek:
                {
                    bool hasCustomBase = !string.IsNullOrWhiteSpace(rawBaseUrl);
                    string effectiveBaseUrl = hasCustomBase ? rawBaseUrl! : DefaultDeepSeekBaseUrl;
                    Uri endpoint = BuildOpenAiCompatibleEndpoint(effectiveBaseUrl, v1SubPath);
                    string effectiveOrigin = !string.IsNullOrWhiteSpace(rawOrigin)
                        ? rawOrigin
                        : hasCustomBase
                            ? OriginCredentialGuard.NormalizeOrigin(effectiveBaseUrl)
                            : DefaultDeepSeekOrigin;
                    return (endpoint, effectiveOrigin);
                }
            case Grok:
                {
                    bool hasCustomBase = !string.IsNullOrWhiteSpace(rawBaseUrl);
                    string effectiveBaseUrl = hasCustomBase ? rawBaseUrl! : DefaultGrokBaseUrl;
                    Uri endpoint = BuildOpenAiCompatibleEndpoint(effectiveBaseUrl, v1SubPath);
                    string effectiveOrigin = !string.IsNullOrWhiteSpace(rawOrigin)
                        ? rawOrigin
                        : hasCustomBase
                            ? OriginCredentialGuard.NormalizeOrigin(effectiveBaseUrl)
                            : DefaultGrokOrigin;
                    return (endpoint, effectiveOrigin);
                }
            default:
                if (string.IsNullOrWhiteSpace(rawBaseUrl) && string.IsNullOrWhiteSpace(rawOrigin))
                {
                    throw new ProviderException(
                        ProviderErrorKind.OriginMismatch,
                        "Configure an explicit endpoint URL and origin before connecting.");
                }

                rawBaseUrl = string.IsNullOrWhiteSpace(rawBaseUrl) ? rawOrigin : rawBaseUrl;
                rawOrigin = string.IsNullOrWhiteSpace(rawOrigin)
                    ? OriginCredentialGuard.NormalizeOrigin(rawBaseUrl!)
                    : rawOrigin;
                break;
        }

        return (BuildOpenAiCompatibleEndpoint(rawBaseUrl!, v1SubPath), rawOrigin!);
    }

    private string? ReadKey(ChatConnection connection, string provider, CancellationToken cancellationToken)
    {
        string? key;
        try
        {
            key = _readKey();
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(
                ProviderErrorKind.InvalidKey,
                $"The saved {Name(provider)} API key could not be read.");
        }

        bool optionalKey = provider == Compatible || connection.BillingKind == BillingProfileKind.LocalEndpoint;
        if (string.IsNullOrEmpty(key))
        {
            if (optionalKey)
                return null;

            throw new ProviderException(
                ProviderErrorKind.InvalidKey,
                $"Save a valid {Name(provider)} API key before sending a message.");
        }

        if (!IsValidKey(key))
        {
            throw new ProviderException(
                ProviderErrorKind.InvalidKey,
                $"The saved {Name(provider)} API key has an invalid format.");
        }

        return key;
    }

    private static void AuthenticateOptionalOrRequired(
        HttpRequestMessage request,
        ChatConnection connection,
        string provider,
        string? key)
    {
        if (string.IsNullOrEmpty(key) &&
            (provider == Compatible || connection.BillingKind == BillingProfileKind.LocalEndpoint))
        {
            return;
        }

        Authenticate(request, provider == Compatible ? Compatible : provider, key);
    }

    private static async Task<object[]> BuildMessagesAsync(
        ChatConnection connection,
        string providerName,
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
                throw new ProviderException(ProviderErrorKind.RequestRejected, "Only user messages can include attachments.");

            var parts = new List<object>(turn.Attachments.Count + 1);
            foreach (var attachment in turn.Attachments)
            {
                if (ChatContextInspector.CheckAttachmentCompatibility(connection, capabilities, attachment) is { } issue)
                    throw new ProviderException(ProviderErrorKind.UnsupportedContent, issue);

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
                    throw new ProviderException(
                        ProviderErrorKind.RequestRejected,
                        $"Kittex couldn’t read the attached file “{attachment.FileName}”.");
                }

                if (ChatAttachmentValidator.VerifyPayloadBytes(attachment, bytes) is { } payloadError)
                    throw new ProviderException(ProviderErrorKind.UnsupportedContent, payloadError);

                totalAttachmentBytes += ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType)
                    ? Math.Min(bytes.LongLength, 64 * 1024L)
                    : bytes.LongLength;
                if (capabilities.MaxTotalAttachmentBytes > 0 && totalAttachmentBytes > capabilities.MaxTotalAttachmentBytes)
                {
                    throw new ProviderException(
                        ProviderErrorKind.ContextTooLarge,
                        $"Combined attachments exceed {providerName}’s {ChatAttachmentValidator.FormatSize(capabilities.MaxTotalAttachmentBytes)} request limit.");
                }

                switch (attachment.Kind)
                {
                    case ChatAttachmentKind.Image:
                        parts.Add(new
                        {
                            type = "image_url",
                            image_url = new
                            {
                                url = $"data:{attachment.MediaType};base64,{Convert.ToBase64String(bytes)}"
                            }
                        });
                        break;
                    case ChatAttachmentKind.Pdf:
                        parts.Add(new
                        {
                            type = "file",
                            file = new
                            {
                                filename = attachment.FileName,
                                file_data = $"data:application/pdf;base64,{Convert.ToBase64String(bytes)}"
                            }
                        });
                        break;
                    case ChatAttachmentKind.Text:
                        {
                            string extractedText = ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType)
                                ? await DocumentIngestionService.ExtractAttachmentTextForWireAsync(attachment, bytes, cancellationToken).ConfigureAwait(false)
                                : ChatAttachmentValidator.DecodeUtf8Text(bytes);
                            parts.Add(new
                            {
                                type = "text",
                                text = $"Attached file ({attachment.FileName}):\n{extractedText}"
                            });
                            break;
                        }
                }
            }

            if (turn.Text.Length > 0)
                parts.Add(new { type = "text", text = turn.Text });

            messages.Add(new { role = turn.Role, content = parts.ToArray() });
        }

        return messages.ToArray();
    }

    internal static string? ResolveReasoningEffortWireValue(string provider, string? model, ThinkingEffort requested)
    {
        var effective = ProviderModelCatalog.NormalizeThinkingEffort(provider, model, requested);
        return effective switch
        {
            ThinkingEffort.Low => "low",
            ThinkingEffort.Medium => "medium",
            ThinkingEffort.High or ThinkingEffort.ExtraHigh => "high",
            _ => null
        };
    }

    private static string SerializeChatCompletionPayload(
        string model,
        object[] messages,
        IReadOnlyList<ChatToolDefinition>? tools,
        string? reasoningEffort = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model", model);
            writer.WritePropertyName("messages");
            JsonSerializer.Serialize(writer, messages);
            if (!string.IsNullOrEmpty(reasoningEffort))
                writer.WriteString("reasoning_effort", reasoningEffort);
            writer.WriteBoolean("stream", true);

            if (tools is { Count: > 0 })
            {
                writer.WritePropertyName("tools");
                writer.WriteStartArray();
                foreach (var tool in tools)
                {
                    if (string.IsNullOrWhiteSpace(tool.Name))
                        throw new ProviderException(ProviderErrorKind.RequestRejected, "Tool definitions must specify a function name.");

                    writer.WriteStartObject();
                    writer.WriteString("type", "function");
                    writer.WritePropertyName("function");
                    writer.WriteStartObject();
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
                        try
                        {
                            using var schemaDoc = JsonDocument.Parse(tool.ParametersJsonSchema);
                            schemaDoc.RootElement.WriteTo(writer);
                        }
                        catch (JsonException)
                        {
                            throw new ProviderException(
                                ProviderErrorKind.RequestRejected,
                                $"Tool “{tool.Name}” has an invalid JSON schema.");
                        }
                    }

                    writer.WriteEndObject();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static EndpointCapabilities MergeExplicitCapabilities(EndpointCapabilities current, JsonElement container)
    {
        if (container.ValueKind != JsonValueKind.Object)
            return current;

        bool text = current.Text;
        bool streaming = current.Streaming;
        bool vision = current.Vision;
        bool attachments = current.Attachments;
        bool tools = current.Tools;
        bool citations = current.Citations;
        bool audio = current.Audio;

        var capsProp = GetProperty(container, "capabilities");
        if (capsProp.ValueKind == JsonValueKind.Object)
        {
            if (TryReadBool(capsProp, "text", out bool explicitText))
                text = explicitText;
            if (TryReadBool(capsProp, "streaming", out bool explicitStream))
                streaming = explicitStream;
            if (ReadAnyTrue(capsProp, "vision", "images", "image_input"))
                vision = true;
            if (ReadAnyTrue(capsProp, "attachments", "files", "pdf", "documents"))
                attachments = true;
            if (ReadAnyTrue(capsProp, "tools", "tool_calls", "function_calling"))
                tools = true;
            if (ReadAnyTrue(capsProp, "citations", "grounding"))
                citations = true;
            if (ReadAnyTrue(capsProp, "audio", "audio_input", "speech"))
                audio = true;
        }
        else if (capsProp.ValueKind == JsonValueKind.Array)
        {
            ApplyFeatureTokens(capsProp, ref vision, ref attachments, ref tools, ref citations, ref audio);
        }

        foreach (string arrayField in new[] { "modalities", "input_modalities", "supported_features" })
        {
            var arrayProp = GetProperty(container, arrayField);
            if (arrayProp.ValueKind == JsonValueKind.Array)
                ApplyFeatureTokens(arrayProp, ref vision, ref attachments, ref tools, ref citations, ref audio);
        }

        return new EndpointCapabilities(
            Text: text,
            Streaming: streaming,
            Vision: vision,
            Attachments: attachments,
            Tools: tools,
            Citations: citations,
            Audio: audio);
    }

    private static void ApplyFeatureTokens(
        JsonElement array,
        ref bool vision,
        ref bool attachments,
        ref bool tools,
        ref bool citations,
        ref bool audio)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
                continue;

            switch (item.GetString()?.Trim().ToLowerInvariant())
            {
                case "vision" or "image" or "images" or "image_input":
                    vision = true;
                    break;
                case "attachments" or "attachment" or "files" or "file" or "pdf" or "documents":
                    attachments = true;
                    break;
                case "tools" or "tool_calls" or "function_calling" or "functions":
                    tools = true;
                    break;
                case "citations" or "citation" or "grounding":
                    citations = true;
                    break;
                case "audio" or "audio_input" or "speech":
                    audio = true;
                    break;
            }
        }
    }

    private static bool TryReadBool(JsonElement obj, string name, out bool value)
    {
        var prop = GetProperty(obj, name);
        if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = prop.GetBoolean();
            return true;
        }

        value = false;
        return false;
    }

    private static bool ReadAnyTrue(JsonElement obj, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            if (TryReadBool(obj, name, out bool flag) && flag)
                return true;
        }

        return false;
    }

    private static void AccumulateToolCallDeltas(
        JsonElement deltaTools,
        SortedDictionary<int, ToolCallAccumulator> accumulators)
    {
        foreach (var entry in deltaTools.EnumerateArray())
        {
            int index = 0;
            var indexProp = GetProperty(entry, "index");
            if (indexProp.ValueKind == JsonValueKind.Number && indexProp.TryGetInt32(out int parsedIndex) && parsedIndex >= 0)
                index = parsedIndex;

            if (!accumulators.TryGetValue(index, out var acc))
            {
                acc = new ToolCallAccumulator();
                accumulators[index] = acc;
            }

            if (GetString(entry, "id") is { Length: > 0 } id)
                acc.Id = id;

            var fn = GetProperty(entry, "function");
            if (fn.ValueKind == JsonValueKind.Object)
            {
                if (GetString(fn, "name") is { Length: > 0 } fnName)
                    acc.Name.Append(fnName);
                if (GetString(fn, "arguments") is { Length: > 0 } fnArgs)
                    acc.Arguments.Append(fnArgs);
            }
        }
    }

    private static IReadOnlyList<ChatToolCall> FlushToolCalls(
        SortedDictionary<int, ToolCallAccumulator> accumulators,
        string providerName)
    {
        var list = new List<ChatToolCall>(accumulators.Count);
        foreach (var (index, acc) in accumulators)
        {
            string name = acc.Name.ToString();
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ProviderException(
                    ProviderErrorKind.InvalidResponse,
                    $"{providerName} returned a streamed tool call without a function name.");
            }

            string id = string.IsNullOrWhiteSpace(acc.Id) ? $"call_{index}" : acc.Id;
            string args = acc.Arguments.Length == 0 ? "{}" : acc.Arguments.ToString();
            list.Add(new ChatToolCall(id, name, args, index));
        }

        return list;
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        string providerName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is not ProviderServiceException && IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(ProviderErrorKind.Unavailable, $"Kittex could not reach {providerName}.");
        }
    }

    private static async Task<Stream> OpenStreamAsync(
        HttpResponseMessage response,
        string providerName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(
                ProviderErrorKind.Unavailable,
                $"The {providerName} response stream could not be opened.");
        }
    }

    private static async Task<string?> ReadEventAsync(
        StreamReader reader,
        string providerName,
        CancellationToken cancellationToken)
    {
        try
        {
            return await ReadEventDataAsync(reader, cancellationToken).ConfigureAwait(false);
        }
        catch (DecoderFallbackException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(
                ProviderErrorKind.InvalidResponse,
                $"{providerName} sent invalid UTF-8 in the response stream.");
        }
        catch (Exception error) when (IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(
                ProviderErrorKind.Unavailable,
                $"The connection to {providerName} was interrupted.");
        }
    }

    private static JsonDocument ParseChunk(string data, string providerName)
    {
        try
        {
            return JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            throw new ProviderException(
                ProviderErrorKind.InvalidResponse,
                $"{providerName} sent a malformed response stream event.");
        }
    }

    private sealed class ToolCallAccumulator
    {
        public string? Id { get; set; }
        public StringBuilder Name { get; } = new();
        public StringBuilder Arguments { get; } = new();
    }

    public async IAsyncEnumerable<WorkModelStreamEvent> StreamWorkTurnAsync(
        WorkModelTurnRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = request.Connection ?? throw new ArgumentNullException(nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActiveLifecycle(connection);
        EnsureNativeOrSessionRoute(connection);

        string provider = EffectiveProvider(connection.Provider);
        string providerName = Name(provider);

        if (string.IsNullOrWhiteSpace(connection.Model))
            throw new ProviderException(ProviderErrorKind.RequestRejected, $"Enter a {providerName} model before sending a Work prompt.");
        if (request.Messages is null || request.Messages.Count == 0)
            throw new ProviderException(ProviderErrorKind.RequestRejected, $"Work turn requires at least one {providerName} message.");

        if (connection.Capabilities is { Streaming: false } || connection.Capabilities is { Text: false })
        {
            throw new ProviderException(
                ProviderErrorKind.UnsupportedContent,
                $"Endpoint “{connection.DisplayName}” does not advertise text streaming support.");
        }

        bool explicitlyNoTools = provider is not (Grok or DeepSeek or OpenAi) &&
                                 connection.Capabilities is { Tools: false };
        if (request.Tools is { Count: > 0 } && explicitlyNoTools)
        {
            throw new ProviderException(
                ProviderErrorKind.UnsupportedContent,
                $"Tool calls are disabled for “{connection.DisplayName}” because capability probing reported Tools=false.");
        }

        var capabilities = ChatContextInspector.GetCapabilities(connection);
        if (!capabilities.SupportsChat)
        {
            throw new ProviderException(
                ProviderErrorKind.UnsupportedContent,
                $"{providerName} model “{connection.Model}” does not support chat or Work responses.");
        }

        var (endpointUri, configuredOrigin) = ResolveEndpoint(connection, "chat/completions");
        OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, endpointUri);
        string normalizedOrigin = OriginCredentialGuard.NormalizeOrigin(configuredOrigin);

        string? key = ReadKey(connection, provider, cancellationToken);
        var messages = await BuildWorkMessagesAsync(
            connection,
            providerName,
            capabilities,
            request.SystemInstructions,
            request.Messages,
            cancellationToken).ConfigureAwait(false);
        string? reasoningEffort = ResolveReasoningEffortWireValue(provider, connection.Model, connection.ThinkingEffort);
        string payloadJson = SerializeChatCompletionPayload(connection.Model, messages, request.Tools, reasoningEffort);

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        AuthenticateOptionalOrRequired(httpRequest, connection, provider, key);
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

        using var response = await SendAsync(httpRequest, providerName, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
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
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                $"{providerName} could not find the selected model or chat completions endpoint.");
        }

        if (!response.IsSuccessStatusCode)
            throw await ReadStatusErrorAsync(response, provider, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderException(
                ProviderErrorKind.InvalidResponse,
                $"{providerName} returned an unexpected response format.");
        }

        using var reader = CreateEventReader(await OpenStreamAsync(response, providerName, cancellationToken).ConfigureAwait(false));
        var toolCalls = new SortedDictionary<int, ToolCallAccumulator>();
        bool emittedToolCalls = false;
        bool sawTerminalFinish = false;
        bool sawDone = false;
        long? lastInputTokens = null;
        long? lastOutputTokens = null;

        var responseEvents = new List<JsonElement>();
        try
        {
            while (await ReadEventAsync(reader, providerName, cancellationToken).ConfigureAwait(false) is { } data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (data == "[DONE]")
                {
                    sawDone = true;
                    break;
                }

                using var chunkDoc = ParseChunk(data, providerName);
                var root = chunkDoc.RootElement;

                var errorElement = GetProperty(root, "error");
                if (errorElement.ValueKind == JsonValueKind.Object)
                    throw CreateError(provider, errorElement);
                if (GetString(root, "type") == "error")
                    throw CreateError(provider, root);

                var choices = GetProperty(root, "choices");
                if (choices.ValueKind == JsonValueKind.Array)
                {
                    foreach (var choice in choices.EnumerateArray())
                    {
                        var delta = GetProperty(choice, "delta");
                        if (delta.ValueKind == JsonValueKind.Object)
                        {
                            string? reasoningDelta = GetString(delta, "reasoning_content") ?? GetString(delta, "reasoning");
                            if (!string.IsNullOrEmpty(reasoningDelta))
                            {
                                yield return new WorkModelStreamEvent(WorkModelEventKind.ThinkingDelta, Delta: reasoningDelta);
                            }

                            if (GetString(delta, "content") is { Length: > 0 } contentDelta)
                            {
                                yield return new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: contentDelta);
                            }

                            var deltaTools = GetProperty(delta, "tool_calls");
                            if (deltaTools.ValueKind == JsonValueKind.Array)
                            {
                                AccumulateToolCallDeltas(deltaTools, toolCalls);
                            }
                        }

                        string? finishReason = GetString(choice, "finish_reason");
                        switch (finishReason)
                        {
                            case "stop":
                                sawTerminalFinish = true;
                                break;
                            case "tool_calls":
                                sawTerminalFinish = true;
                                if (!emittedToolCalls && toolCalls.Count > 0)
                                {
                                    emittedToolCalls = true;
                                    foreach (var completedCall in FlushToolCalls(toolCalls, providerName))
                                        yield return new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: completedCall);
                                }
                                break;
                            case "length":
                                throw new ProviderException(
                                    ProviderErrorKind.Incomplete,
                                    $"{providerName} stopped before finishing the reply because it reached a token limit.");
                            case "content_filter":
                                throw new ProviderException(
                                    ProviderErrorKind.RequestRejected,
                                    $"{providerName} stopped the reply due to content filtering.");
                        }
                    }
                }

                var usageElement = GetProperty(root, "usage");
                if (usageElement.ValueKind == JsonValueKind.Object)
                {
                    long? promptTokens = GetTokenCount(usageElement, "prompt_tokens") ?? GetTokenCount(usageElement, "input_tokens");
                    long? completionTokens = GetTokenCount(usageElement, "completion_tokens") ?? GetTokenCount(usageElement, "output_tokens");
                    if ((promptTokens is not null || completionTokens is not null) &&
                        (promptTokens != lastInputTokens || completionTokens != lastOutputTokens))
                    {
                        lastInputTokens = promptTokens ?? lastInputTokens;
                        lastOutputTokens = completionTokens ?? lastOutputTokens;
                        yield return new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(lastInputTokens, lastOutputTokens));
                    }
                }
            }
        }
        finally
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "some-work",
                phase = "response",
                statusCode = (int)response.StatusCode,
                events = responseEvents.ToArray(),
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!emittedToolCalls && (sawDone || sawTerminalFinish) && toolCalls.Count > 0)
        {
            foreach (var completedCall in FlushToolCalls(toolCalls, providerName))
                yield return new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: completedCall);
        }

        if (!sawDone && !sawTerminalFinish)
        {
            throw new ProviderException(
                ProviderErrorKind.Incomplete,
                $"The {providerName} stream ended before the reply was complete.");
        }

        yield return new WorkModelStreamEvent(WorkModelEventKind.Completed);
    }

    private static async Task<object[]> BuildWorkMessagesAsync(
        ChatConnection connection,
        string providerName,
        ModelCapabilities capabilities,
        string? systemInstructions,
        IReadOnlyList<WorkConversationMessage> messages,
        CancellationToken cancellationToken)
    {
        var list = new List<object>(messages.Count + 1);
        if (!string.IsNullOrWhiteSpace(systemInstructions))
        {
            list.Add(new
            {
                role = "system",
                content = systemInstructions
            });
        }

        foreach (var msg in messages)
        {
            string role = (msg.Role ?? "").Trim().ToLowerInvariant();
            if (role == "tool")
            {
                list.Add(new
                {
                    role = "tool",
                    tool_call_id = msg.ToolCallId ?? "",
                    content = msg.Content ?? ""
                });
                continue;
            }

            if (role == "assistant")
            {
                if (msg.ToolCalls is { Count: > 0 })
                {
                    list.Add(new
                    {
                        role = "assistant",
                        content = string.IsNullOrEmpty(msg.Content) ? (string?)null : msg.Content,
                        reasoning_content = string.IsNullOrEmpty(msg.ReasoningText) ? null : msg.ReasoningText,
                        tool_calls = msg.ToolCalls.Select(static tc => new
                        {
                            id = tc.Id,
                            type = "function",
                            function = new
                            {
                                name = tc.Name,
                                arguments = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson
                            }
                        }).ToArray()
                    });
                }
                else
                {
                    list.Add(new
                    {
                        role = "assistant",
                        content = msg.Content ?? ""
                    });
                }
                continue;
            }

            if (msg.Attachments.Count > 0)
            {
                var fakeTurn = new ChatTurn("work-user", "user", msg.Content ?? "", connection.Id, connection.Model, "complete", Attachments: msg.Attachments);
                var built = await BuildMessagesAsync(connection, providerName, capabilities, [fakeTurn], cancellationToken).ConfigureAwait(false);
                list.AddRange(built);
            }
            else
            {
                list.Add(new
                {
                    role = "user",
                    content = msg.Content ?? ""
                });
            }
        }

        return list.ToArray();
    }
}
