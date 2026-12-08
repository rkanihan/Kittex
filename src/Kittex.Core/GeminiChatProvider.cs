using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kittex.Services;
using static Kittex.Core.ProviderHttp;

namespace Kittex.Core;

public sealed record GeminiAccountMetadata(
    string? ProjectId,
    string ApiTier,
    bool IsPaidTier,
    string FirstPartyConsumerUrl = "https://gemini.google.com");

public sealed class GeminiChatProvider : IChatProvider, IWorkModelProvider
{
    private static readonly Lazy<HttpClient> SharedOriginBoundClient =
        new(OriginCredentialGuard.CreateOriginBoundHttpClient);

    private readonly HttpClient _client;
    private readonly Func<string?> _readKey;
    private readonly Action<GeminiAccountMetadata>? _onAccountMetadata;

    public GeminiChatProvider(
        HttpClient client,
        Func<string?> readKey,
        Action<GeminiAccountMetadata>? onAccountMetadata = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(readKey);
        _client = client;
        _readKey = readKey;
        _onAccountMetadata = onAccountMetadata;
    }

    public GeminiChatProvider(
        Func<string?> readKey,
        Action<GeminiAccountMetadata>? onAccountMetadata = null)
        : this(SharedOriginBoundClient.Value, readKey, onAccountMetadata)
    {
    }

    public GeminiAccountMetadata? LastAccountMetadata { get; private set; }

    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(history);
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActiveLifecycle(connection);

        if (connection.AccessKind == ConnectionAccessKind.ExternalHandoff)
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                "This Gemini destination opens Google’s first-party consumer app (https://gemini.google.com) rather than streaming via a Developer API project.");
        }

        string modelId = NormalizeModelId(connection.Model);
        if (history.Count == 0 || history[^1].Role != "user" || history.Any(turn =>
            turn.Role is not ("user" or "assistant") || turn.Text is null ||
            (turn.Role == "user" && turn.Text.Length == 0 && turn.Attachments.Count == 0)))
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                "The conversation contains invalid Gemini message history.");
        }

        var capabilities = ChatContextInspector.GetCapabilities(connection with { Provider = Gemini });
        if (!capabilities.SupportsChat)
        {
            throw new ProviderException(
                ProviderErrorKind.UnsupportedContent,
                $"Gemini model “{connection.Model}” does not support chat responses.");
        }

        if (capabilities.MaxContextTokens is { } maxTokens && ChatContextInspector.EstimateHistoryTokens(history) > maxTokens)
        {
            throw new ProviderException(
                ProviderErrorKind.ContextTooLarge,
                $"This conversation exceeds {connection.Model}’s {maxTokens:N0}-token context limit.");
        }

        var (endpointUri, configuredOrigin) = ResolveStreamingEndpoint(connection, modelId);
        OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, endpointUri);
        string normalizedOrigin = OriginCredentialGuard.NormalizeOrigin(configuredOrigin);

        string key = ReadKey(cancellationToken);
        var contents = await BuildContentsAsync(connection, capabilities, history, cancellationToken).ConfigureAwait(false);
        int? thinkingBudget = ResolveThinkingBudget(modelId, connection.ThinkingEffort);
        string payloadJson = thinkingBudget is { } budget
            ? JsonSerializer.Serialize(new
            {
                contents,
                generationConfig = new
                {
                    thinkingConfig = new { thinkingBudget = budget }
                }
            })
            : JsonSerializer.Serialize(new { contents });

        using var request = new HttpRequestMessage(HttpMethod.Post, endpointUri)
        {
            Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
        };
        Authenticate(request, Gemini, key, connection.WorkspaceId);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        string requestId = Guid.NewGuid().ToString("N");

        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "gemini-chat",
            logRequest = request.ToString(),
            logPayload = JsonNode.Parse(payloadJson),
            logTimestamp = DateTimeOffset.UtcNow
        });
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "gemini-chat",
            logResponse = response.ToString(),
            logToken = cancellationToken,
            logTimestamp = DateTimeOffset.UtcNow
        });
        OriginCredentialGuard.InspectResponseRedirect(normalizedOrigin, endpointUri, response);

        var metadata = ExtractHeaderMetadata(connection, response.Headers);
        PublishMetadata(metadata);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                "Gemini could not find the selected model or Developer API project.");
        }

        if (!response.IsSuccessStatusCode)
            throw await ReadStatusErrorAsync(response, Gemini, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderException(
                ProviderErrorKind.InvalidResponse,
                "Gemini returned an unexpected response format.");
        }

        using var reader = CreateEventReader(await OpenStreamAsync(response, cancellationToken).ConfigureAwait(false));
        long? lastPromptTokens = null;
        long? lastCandidateTokens = null;
        bool sawStopFinish = false;
        bool sawAnyCandidate = false;
        bool sawDoneMarker = false;

        var requestEvents = new List<JsonElement>();
        try
        {
            while (await ReadEventAsync(reader, cancellationToken).ConfigureAwait(false) is { } data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (data == "[DONE]")
                {
                    sawDoneMarker = true;
                    break;
                }

                using var doc = ParseChunk(data);
                var root = doc.RootElement;

                var errorElement = GetProperty(root, "error");
                if (errorElement.ValueKind == JsonValueKind.Object)
                    throw CreateError(Gemini, errorElement);

                var updatedMetadata = RefinePayloadMetadata(metadata, root);
                if (updatedMetadata != metadata)
                {
                    metadata = updatedMetadata;
                    PublishMetadata(metadata);
                }

                var promptFeedback = GetProperty(root, "promptFeedback");
                if (promptFeedback.ValueKind == JsonValueKind.Object &&
                    !string.IsNullOrWhiteSpace(GetString(promptFeedback, "blockReason")))
                {
                    throw new ProviderException(
                        ProviderErrorKind.RequestRejected,
                        "Gemini blocked the prompt due to safety or policy settings.");
                }

                var candidates = GetProperty(root, "candidates");
                if (candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0)
                {
                    sawAnyCandidate = true;
                    var candidate = candidates[0];
                    var content = GetProperty(candidate, "content");
                    var parts = GetProperty(content, "parts");
                    if (parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in parts.EnumerateArray())
                        {
                            if (GetProperty(part, "thought").ValueKind == JsonValueKind.True)
                                continue;

                            if (GetProperty(part, "functionCall").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ||
                                GetProperty(part, "executableCode").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                            {
                                throw new ProviderException(
                                    ProviderErrorKind.UnsupportedContent,
                                    "Gemini returned a tool action that this chat does not support.");
                            }

                            if (GetString(part, "text") is { Length: > 0 } textDelta)
                                yield return new StreamEvent(textDelta);
                        }
                    }

                    string? finishReason = GetString(candidate, "finishReason");
                    switch (finishReason)
                    {
                        case "STOP":
                            sawStopFinish = true;
                            break;
                        case "MAX_TOKENS":
                            throw new ProviderException(
                                ProviderErrorKind.Incomplete,
                                "Gemini stopped before finishing the reply because it reached a token limit.");
                        case "MALFORMED_FUNCTION_CALL" or "UNEXPECTED_TOOL_CALL":
                            throw new ProviderException(
                                ProviderErrorKind.UnsupportedContent,
                                "Gemini returned a tool action that this chat does not support.");
                        case "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII":
                            throw new ProviderException(
                                ProviderErrorKind.RequestRejected,
                                "Gemini stopped the reply due to safety or policy filtering.");
                    }
                }

                var usageMetadata = GetProperty(root, "usageMetadata");
                if (usageMetadata.ValueKind == JsonValueKind.Object)
                {
                    long? promptTokens = GetTokenCount(usageMetadata, "promptTokenCount");
                    long? candidateTokens = GetTokenCount(usageMetadata, "candidatesTokenCount");
                    if ((promptTokens is not null || candidateTokens is not null) &&
                        (promptTokens != lastPromptTokens || candidateTokens != lastCandidateTokens))
                    {
                        lastPromptTokens = promptTokens ?? lastPromptTokens;
                        lastCandidateTokens = candidateTokens ?? lastCandidateTokens;
                        yield return new StreamEvent("", new TokenUsage(lastPromptTokens, lastCandidateTokens));
                    }
                }
            }
        }
        finally
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "gemini-chat",
                phase = "response",
                statusCode = (int)response.StatusCode,
                events = requestEvents.ToArray(),
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!sawStopFinish && !(sawDoneMarker && sawAnyCandidate))
        {
            throw new ProviderException(
                ProviderErrorKind.Incomplete,
                "The Gemini stream ended before the reply was complete.");
        }
    }

    private void PublishMetadata(GeminiAccountMetadata metadata)
    {
        LastAccountMetadata = metadata;
        _onAccountMetadata?.Invoke(metadata);
    }

    private static GeminiAccountMetadata ExtractHeaderMetadata(
        ChatConnection connection,
        HttpResponseHeaders headers)
    {
        string? projectId = ReadFirstHeader(
            headers,
            "x-goog-project-id",
            "x-goog-user-project",
            "x-goog-authenticated-project",
            "x-goog-api-project",
            "x-goog-quota-user");

        if (!string.IsNullOrWhiteSpace(projectId) &&
            projectId.StartsWith("projects/", StringComparison.OrdinalIgnoreCase))
        {
            projectId = projectId["projects/".Length..];
        }

        if (string.IsNullOrWhiteSpace(projectId) && !string.IsNullOrWhiteSpace(connection.WorkspaceId))
            projectId = connection.WorkspaceId;

        string? rawTier = ReadFirstHeader(
            headers,
            "x-goog-api-tier",
            "x-goog-billing-tier",
            "x-goog-tier");

        string normalizedTier = NormalizeTier(rawTier ?? connection.AccountTier);
        return new GeminiAccountMetadata(
            ProjectId: projectId,
            ApiTier: normalizedTier,
            IsPaidTier: normalizedTier == "paid");
    }

    private static GeminiAccountMetadata RefinePayloadMetadata(
        GeminiAccountMetadata current,
        JsonElement root)
    {
        string? projectId = GetString(root, "projectId") ?? current.ProjectId;
        var usageMetadata = GetProperty(root, "usageMetadata");
        if (string.IsNullOrWhiteSpace(projectId) && usageMetadata.ValueKind == JsonValueKind.Object)
            projectId = GetString(usageMetadata, "projectId");

        string? rawTier = GetString(root, "apiTier")
            ?? GetString(root, "tier")
            ?? (usageMetadata.ValueKind == JsonValueKind.Object
                ? GetString(usageMetadata, "trafficType") ?? GetString(usageMetadata, "tier")
                : null);

        string tier = rawTier is not null ? NormalizeTier(rawTier) : current.ApiTier;
        if (tier == "unknown" && current.ApiTier != "unknown")
            tier = current.ApiTier;

        return new GeminiAccountMetadata(
            ProjectId: projectId,
            ApiTier: tier,
            IsPaidTier: tier == "paid");
    }

    private static string NormalizeTier(string? rawTier)
    {
        if (string.IsNullOrWhiteSpace(rawTier))
            return "unknown";

        string lower = rawTier.Trim().ToLowerInvariant();
        if (lower.Contains("free", StringComparison.Ordinal) || lower == "unpaid")
            return "free";

        if (lower.Contains("paid", StringComparison.Ordinal) ||
            lower.Contains("pay-as-you-go", StringComparison.Ordinal) ||
            lower.Contains("on_demand", StringComparison.Ordinal) ||
            lower.Contains("tier-1", StringComparison.Ordinal) ||
            lower.Contains("tier_1", StringComparison.Ordinal) ||
            lower.Contains("tier1", StringComparison.Ordinal) ||
            lower.Contains("tier-2", StringComparison.Ordinal) ||
            lower.Contains("tier_2", StringComparison.Ordinal) ||
            lower.Contains("tier2", StringComparison.Ordinal) ||
            lower.Contains("standard", StringComparison.Ordinal))
        {
            return "paid";
        }

        return "unknown";
    }

    private static string? ReadFirstHeader(HttpResponseHeaders headers, params ReadOnlySpan<string> names)
    {
        foreach (var name in names)
        {
            if (headers.TryGetValues(name, out var values))
            {
                string? first = values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
                if (!string.IsNullOrEmpty(first))
                    return first;
            }
        }

        return null;
    }

    private static string NormalizeModelId(string? rawModel)
    {
        if (string.IsNullOrWhiteSpace(rawModel))
            throw new ProviderException(ProviderErrorKind.RequestRejected, "Enter a Gemini model before sending a message.");

        string trimmed = rawModel.Trim();
        if (trimmed.StartsWith("models/", StringComparison.Ordinal))
            trimmed = trimmed["models/".Length..];

        if (trimmed.Length == 0 || trimmed.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ProviderException(ProviderErrorKind.RequestRejected, "Enter a valid Gemini model ID.");

        return trimmed;
    }

    private static (Uri EndpointUri, string ConfiguredOrigin) ResolveStreamingEndpoint(
        ChatConnection connection,
        string modelId)
    {
        bool hasCustomBase = !string.IsNullOrWhiteSpace(connection.EndpointBaseUrl);
        string baseUrl = hasCustomBase
            ? connection.EndpointBaseUrl!
            : DefaultGeminiBaseUrl;

        if (!Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri))
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Configure a valid Gemini endpoint URL.");

        string normalizedBaseOrigin = OriginCredentialGuard.NormalizeOrigin(baseUri);
        if (!string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
            throw new ProviderException(ProviderErrorKind.RequestRejected, "Gemini endpoint base URL must not include query parameters or fragments.");

        string configuredOrigin = !string.IsNullOrWhiteSpace(connection.EndpointOrigin)
            ? connection.EndpointOrigin
            : hasCustomBase
                ? normalizedBaseOrigin
                : DefaultGeminiOrigin;

        string trimmedPath = baseUri.AbsolutePath.TrimEnd('/');
        if (trimmedPath.Length == 0)
            trimmedPath = "/v1beta";

        var endpointUri = new UriBuilder(baseUri)
        {
            Path = $"{trimmedPath}/models/{modelId}:streamGenerateContent",
            Query = "alt=sse",
            Fragment = ""
        }.Uri;

        return (endpointUri, configuredOrigin);
    }

    private static async Task<object[]> BuildContentsAsync(
        ChatConnection connection,
        ModelCapabilities capabilities,
        IReadOnlyList<ChatTurn> history,
        CancellationToken cancellationToken)
    {
        var contents = new List<object>(history.Count);
        long totalAttachmentBytes = 0;

        foreach (var turn in history)
        {
            if (turn.Text.Length == 0 && turn.Attachments.Count == 0)
                continue;

            string geminiRole = turn.Role == "assistant" ? "model" : "user";
            var parts = new List<object>(turn.Attachments.Count + 1);

            if (turn.Attachments.Count > 0)
            {
                if (turn.Role != "user")
                    throw new ProviderException(ProviderErrorKind.RequestRejected, "Only user messages can include attachments.");

                foreach (var attachment in turn.Attachments)
                {
                    if (ChatContextInspector.CheckAttachmentCompatibility(connection with { Provider = Gemini }, capabilities, attachment) is { } issue)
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
                            $"Combined attachments exceed Gemini’s {ChatAttachmentValidator.FormatSize(capabilities.MaxTotalAttachmentBytes)} request limit.");
                    }

                    if (attachment.Kind is ChatAttachmentKind.Image or ChatAttachmentKind.Pdf)
                    {
                        parts.Add(new
                        {
                            inlineData = new
                            {
                                mimeType = attachment.MediaType,
                                data = Convert.ToBase64String(bytes)
                            }
                        });
                    }
                    else
                    {
                        string extractedText = ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType)
                            ? await DocumentIngestionService.ExtractAttachmentTextForWireAsync(attachment, bytes, cancellationToken).ConfigureAwait(false)
                            : ChatAttachmentValidator.DecodeUtf8Text(bytes);
                        parts.Add(new
                        {
                            text = $"Attached file ({attachment.FileName}):\n{extractedText}"
                        });
                    }
                }
            }

            if (turn.Text.Length > 0)
                parts.Add(new { text = turn.Text });

            contents.Add(new { role = geminiRole, parts = parts.ToArray() });
        }

        return contents.ToArray();
    }

    private string ReadKey(CancellationToken cancellationToken)
    {
        string? key;
        try
        {
            key = _readKey();
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(ProviderErrorKind.InvalidKey, "The saved Gemini API key could not be read.");
        }

        if (!IsValidKey(key))
            throw new ProviderException(ProviderErrorKind.InvalidKey, "Save a valid Gemini API key before sending a message.");

        return key!;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            return await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (error is not ProviderServiceException && IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(ProviderErrorKind.Unavailable, "Kittex could not reach Gemini.");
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
            throw new ProviderException(ProviderErrorKind.Unavailable, "The Gemini response stream could not be opened.");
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
            throw new ProviderException(ProviderErrorKind.InvalidResponse, "Gemini sent invalid UTF-8 in the response stream.");
        }
        catch (Exception error) when (IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(ProviderErrorKind.Unavailable, "The connection to Gemini was interrupted.");
        }
    }

    private static JsonDocument ParseChunk(string data)
    {
        try
        {
            return JsonDocument.Parse(data);
        }
        catch (JsonException)
        {
            throw new ProviderException(ProviderErrorKind.InvalidResponse, "Gemini sent a malformed response stream event.");
        }
    }

    public async IAsyncEnumerable<WorkModelStreamEvent> StreamWorkTurnAsync(
        WorkModelTurnRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var connection = request.Connection ?? throw new ArgumentNullException(nameof(request));
        cancellationToken.ThrowIfCancellationRequested();
        EnsureActiveLifecycle(connection);

        if (connection.AccessKind == ConnectionAccessKind.ExternalHandoff)
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                "This Gemini destination opens Google’s first-party consumer app (https://gemini.google.com) rather than streaming via a Developer API project.");
        }

        string modelId = NormalizeModelId(connection.Model);
        if (request.Messages is null || request.Messages.Count == 0)
            throw new ProviderException(ProviderErrorKind.RequestRejected, "Work turn requires at least one Gemini message.");

        var capabilities = ChatContextInspector.GetCapabilities(connection with { Provider = Gemini });
        if (!capabilities.SupportsChat)
        {
            throw new ProviderException(
                ProviderErrorKind.UnsupportedContent,
                $"Gemini model “{connection.Model}” does not support chat or Work responses.");
        }

        var (endpointUri, configuredOrigin) = ResolveStreamingEndpoint(connection, modelId);
        OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, endpointUri);
        string normalizedOrigin = OriginCredentialGuard.NormalizeOrigin(configuredOrigin);

        string key = ReadKey(cancellationToken);
        string payloadJson = await BuildWorkPayloadAsync(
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
        Authenticate(httpRequest, Gemini, key, connection.WorkspaceId);
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        string requestId = Guid.NewGuid().ToString("N");

        BackgroundLogService.LogAsync(new
        {
            requestId,
            logSource = "gemini-work",
            logRequest = request.ToString(),
            logPayload = JsonNode.Parse(payloadJson),
            logTimestamp = DateTimeOffset.UtcNow
        });

        using var response = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        OriginCredentialGuard.InspectResponseRedirect(normalizedOrigin, endpointUri, response);

        if (!response.IsSuccessStatusCode)
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "gemini-work",
                phase = "response-error",
                statusCode = (int)response.StatusCode,
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        var metadata = ExtractHeaderMetadata(connection, response.Headers);
        PublishMetadata(metadata);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                "Gemini could not find the selected model or Developer API project.");
        }

        if (!response.IsSuccessStatusCode)
            throw await ReadStatusErrorAsync(response, Gemini, cancellationToken).ConfigureAwait(false);

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderException(
                ProviderErrorKind.InvalidResponse,
                "Gemini returned an unexpected response format.");
        }

        using var reader = CreateEventReader(await OpenStreamAsync(response, cancellationToken).ConfigureAwait(false));
        long? lastPromptTokens = null;
        long? lastCandidateTokens = null;
        bool sawStopFinish = false;
        bool sawAnyCandidate = false;
        bool sawDoneMarker = false;
        bool sawFunctionCall = false;
        int toolCallIndex = 0;

        var responseEvents = new List<JsonElement>();
        try
        {
            while (await ReadEventAsync(reader, cancellationToken).ConfigureAwait(false) is { } data)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (data == "[DONE]")
                {
                    sawDoneMarker = true;
                    break;
                }

                using var doc = ParseChunk(data);
                var root = doc.RootElement;

                var errorElement = GetProperty(root, "error");
                if (errorElement.ValueKind == JsonValueKind.Object)
                    throw CreateError(Gemini, errorElement);

                var updatedMetadata = RefinePayloadMetadata(metadata, root);
                if (updatedMetadata != metadata)
                {
                    metadata = updatedMetadata;
                    PublishMetadata(metadata);
                }

                var promptFeedback = GetProperty(root, "promptFeedback");
                if (promptFeedback.ValueKind == JsonValueKind.Object &&
                    !string.IsNullOrWhiteSpace(GetString(promptFeedback, "blockReason")))
                {
                    throw new ProviderException(
                        ProviderErrorKind.RequestRejected,
                        "Gemini blocked the prompt due to safety or policy settings.");
                }

                var candidates = GetProperty(root, "candidates");
                if (candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0)
                {
                    sawAnyCandidate = true;
                    var candidate = candidates[0];
                    var content = GetProperty(candidate, "content");
                    var parts = GetProperty(content, "parts");
                    if (parts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var part in parts.EnumerateArray())
                        {
                            var thoughtEl = GetProperty(part, "thought");
                            bool isThought = thoughtEl.ValueKind == JsonValueKind.True;
                            if (isThought)
                            {
                                if (GetString(part, "text") is { Length: > 0 } thoughtText)
                                {
                                    yield return new WorkModelStreamEvent(WorkModelEventKind.ThinkingDelta, Delta: thoughtText);
                                }
                                continue;
                            }

                            var fnCall = GetProperty(part, "functionCall");
                            if (fnCall.ValueKind == JsonValueKind.Object)
                            {
                                string? fnName = GetString(fnCall, "name");
                                if (string.IsNullOrWhiteSpace(fnName))
                                {
                                    throw new ProviderException(
                                        ProviderErrorKind.InvalidResponse,
                                        "Gemini returned a functionCall part without a function name.");
                                }

                                string callId = GetString(fnCall, "id") ?? $"gemini_call_{toolCallIndex}";
                                var argsProp = GetProperty(fnCall, "args");
                                string argsJson = argsProp.ValueKind == JsonValueKind.Object
                                    ? argsProp.GetRawText()
                                    : "{}";
                                sawFunctionCall = true;
                                yield return new WorkModelStreamEvent(
                                    WorkModelEventKind.ToolCall,
                                    ToolCall: new ChatToolCall(callId, fnName!, argsJson, toolCallIndex++));
                                continue;
                            }

                            if (GetString(part, "text") is { Length: > 0 } textDelta)
                            {
                                yield return new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: textDelta);
                            }
                        }
                    }

                    string? finishReason = GetString(candidate, "finishReason");
                    switch (finishReason)
                    {
                        case "STOP" or "TOOL_CALL":
                            sawStopFinish = true;
                            break;
                        case "MAX_TOKENS":
                            throw new ProviderException(
                                ProviderErrorKind.Incomplete,
                                "Gemini stopped before finishing the reply because it reached a token limit.");
                        case "SAFETY" or "RECITATION" or "BLOCKLIST" or "PROHIBITED_CONTENT" or "SPII":
                            throw new ProviderException(
                                ProviderErrorKind.RequestRejected,
                                "Gemini stopped the reply due to safety or policy filtering.");
                    }
                }

                var usageMetadata = GetProperty(root, "usageMetadata");
                if (usageMetadata.ValueKind == JsonValueKind.Object)
                {
                    long? promptTokens = GetTokenCount(usageMetadata, "promptTokenCount");
                    long? candidateTokens = GetTokenCount(usageMetadata, "candidatesTokenCount");
                    if ((promptTokens is not null || candidateTokens is not null) &&
                        (promptTokens != lastPromptTokens || candidateTokens != lastCandidateTokens))
                    {
                        lastPromptTokens = promptTokens ?? lastPromptTokens;
                        lastCandidateTokens = candidateTokens ?? lastCandidateTokens;
                        yield return new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(lastPromptTokens, lastCandidateTokens));
                    }
                }
            }
        }
        finally
        {
            BackgroundLogService.LogAsync(new
            {
                requestId,
                logSource = "gemini-work",
                phase = "response",
                statusCode = (int)response.StatusCode,
                events = responseEvents.ToArray(),
                logTimestamp = DateTimeOffset.UtcNow
            });
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!sawStopFinish && !sawFunctionCall && !(sawDoneMarker && sawAnyCandidate))
        {
            throw new ProviderException(
                ProviderErrorKind.Incomplete,
                "The Gemini stream ended before the reply was complete.");
        }

        yield return new WorkModelStreamEvent(WorkModelEventKind.Completed);
    }

    internal static int? ResolveThinkingBudget(string? modelId, ThinkingEffort requested)
    {
        string normalized = (modelId ?? "").Trim();
        var effective = ProviderModelCatalog.NormalizeThinkingEffort(Gemini, normalized, requested);
        return effective switch
        {
            ThinkingEffort.Off => normalized.Contains("pro", StringComparison.OrdinalIgnoreCase) ? 128 : 0,
            ThinkingEffort.Low => 1024,
            ThinkingEffort.Medium => 4096,
            ThinkingEffort.High => 8192,
            ThinkingEffort.ExtraHigh => 24576,
            _ => null
        };
    }

    private static async Task<string> BuildWorkPayloadAsync(
        ChatConnection connection,
        ModelCapabilities capabilities,
        string? systemInstructions,
        IReadOnlyList<WorkConversationMessage> messages,
        IReadOnlyList<ChatToolDefinition>? tools,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();

            if (!string.IsNullOrWhiteSpace(systemInstructions))
            {
                writer.WritePropertyName("systemInstruction");
                writer.WriteStartObject();
                writer.WritePropertyName("parts");
                writer.WriteStartArray();
                writer.WriteStartObject();
                writer.WriteString("text", systemInstructions);
                writer.WriteEndObject();
                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WritePropertyName("contents");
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
                    writer.WritePropertyName("parts");
                    writer.WriteStartArray();
                    while (i < messages.Count && string.Equals((messages[i].Role ?? "").Trim(), "tool", StringComparison.OrdinalIgnoreCase))
                    {
                        var toolMsg = messages[i];
                        writer.WriteStartObject();
                        writer.WritePropertyName("functionResponse");
                        writer.WriteStartObject();
                        writer.WriteString("name", string.IsNullOrWhiteSpace(toolMsg.ToolName) ? "tool" : toolMsg.ToolName);
                        writer.WritePropertyName("response");
                        writer.WriteStartObject();
                        writer.WriteString("result", toolMsg.Content ?? "");
                        if (toolMsg.IsError)
                            writer.WriteBoolean("isError", true);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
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
                    writer.WriteString("role", "model");
                    writer.WritePropertyName("parts");
                    writer.WriteStartArray();

                    if (!string.IsNullOrEmpty(msg.Content))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("text", msg.Content);
                        writer.WriteEndObject();
                    }

                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        foreach (var tc in msg.ToolCalls)
                        {
                            writer.WriteStartObject();
                            writer.WritePropertyName("functionCall");
                            writer.WriteStartObject();
                            writer.WriteString("name", tc.Name);
                            writer.WritePropertyName("args");
                            WriteGeminiArgsObject(writer, tc.ArgumentsJson);
                            writer.WriteEndObject();
                            writer.WriteEndObject();
                        }
                    }
                    else if (string.IsNullOrEmpty(msg.Content))
                    {
                        writer.WriteStartObject();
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
                    var built = await BuildContentsAsync(connection, capabilities, [fakeTurn], cancellationToken).ConfigureAwait(false);
                    foreach (var item in built)
                        JsonSerializer.Serialize(writer, item);
                }
                else
                {
                    writer.WriteStartObject();
                    writer.WriteString("role", "user");
                    writer.WritePropertyName("parts");
                    writer.WriteStartArray();
                    writer.WriteStartObject();
                    writer.WriteString("text", msg.Content ?? "");
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                i++;
            }

            writer.WriteEndArray();

            if (tools is { Count: > 0 })
            {
                writer.WritePropertyName("tools");
                writer.WriteStartArray();
                writer.WriteStartObject();
                writer.WritePropertyName("functionDeclarations");
                writer.WriteStartArray();
                foreach (var tool in tools)
                {
                    if (string.IsNullOrWhiteSpace(tool.Name))
                        throw new ProviderException(ProviderErrorKind.RequestRejected, "Tool definitions must specify a function name.");

                    writer.WriteStartObject();
                    writer.WriteString("name", tool.Name);
                    if (!string.IsNullOrWhiteSpace(tool.Description))
                        writer.WriteString("description", tool.Description);
                    writer.WritePropertyName("parameters");
                    WriteGeminiSchema(writer, tool.ParametersJsonSchema);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.WriteEndArray();
            }

            if (ResolveThinkingBudget(NormalizeModelId(connection.Model), connection.ThinkingEffort) is { } workBudget)
            {
                writer.WritePropertyName("generationConfig");
                writer.WriteStartObject();
                writer.WritePropertyName("thinkingConfig");
                writer.WriteStartObject();
                writer.WriteNumber("thinkingBudget", workBudget);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static void WriteGeminiArgsObject(Utf8JsonWriter writer, string? rawJson)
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

    private static void WriteGeminiSchema(Utf8JsonWriter writer, string? schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "OBJECT");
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
            throw new ProviderException(ProviderErrorKind.RequestRejected, "Tool definition contains an invalid JSON schema.");
        }
    }
}
