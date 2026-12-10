using System.Net.Http.Headers;
using System.Text.Json;
using static Kittex.Core.ProviderHttp;

namespace Kittex.Core;

public static class ProviderModelCatalog
{
    private static readonly Uri OpenAiEndpoint = new("https://api.openai.com/v1/models");
    private static readonly Uri AnthropicEndpoint = new("https://api.anthropic.com/v1/models");
    private const int MaxPages = 32;
    private const int MaxPageBytes = 4 * 1024 * 1024;

    public static async Task<IReadOnlyList<string>> ListAsync(
        HttpClient client,
        string provider,
        string? key,
        CancellationToken cancellationToken,
        string? workspaceId = null,
        string? endpointBaseUrl = null,
        string? configuredOrigin = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        cancellationToken.ThrowIfCancellationRequested();

        var (endpoint, boundOrigin) = ResolveCatalogEndpoint(provider, endpointBaseUrl, configuredOrigin);
        if (boundOrigin is not null)
        {
            OriginCredentialGuard.EnsureSameOrigin(boundOrigin, endpoint);
        }

        string name = Name(provider);
        if (provider == Compatible)
        {
            if (!string.IsNullOrEmpty(key) && !IsValidKey(key))
                throw new ProviderException(ProviderErrorKind.InvalidKey, $"Enter a valid {name} API key for this connection.");
        }
        else if (!IsValidKey(key))
        {
            throw new ProviderException(ProviderErrorKind.InvalidKey, $"Enter a valid {name} API key for this connection.");
        }

        var modelIds = new HashSet<string>(StringComparer.Ordinal);
        var models = new List<string>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            for (int page = 0; page < MaxPages; page++)
            {
                Uri uri = cursor is null ? endpoint : new UriBuilder(endpoint)
                {
                    Query = provider == Gemini
                        ? $"pageToken={Uri.EscapeDataString(cursor)}"
                        : $"after_id={Uri.EscapeDataString(cursor)}"
                }.Uri;

                if (boundOrigin is not null)
                {
                    OriginCredentialGuard.EnsureSameOrigin(boundOrigin, uri);
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                Authenticate(request, provider, key, workspaceId);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);

                if (boundOrigin is not null)
                {
                    OriginCredentialGuard.InspectResponseRedirect(boundOrigin, uri, response);
                }

                if (!response.IsSuccessStatusCode)
                    throw await ReadStatusErrorAsync(response, provider, deadline.Token).ConfigureAwait(false);

                await response.Content.LoadIntoBufferAsync(MaxPageBytes, deadline.Token).ConfigureAwait(false);
                using var payload = JsonDocument.Parse(
                    await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false));

                if (provider == Gemini)
                {
                    ReadGeminiModelsPage(payload.RootElement, name, modelIds, models);
                    deadline.Token.ThrowIfCancellationRequested();
                    string? nextPageToken = GetString(payload.RootElement, "nextPageToken");
                    if (string.IsNullOrEmpty(nextPageToken))
                        return models;
                    if (string.IsNullOrWhiteSpace(nextPageToken) || !cursors.Add(nextPageToken))
                        throw InvalidCatalog(name);
                    cursor = nextPageToken;
                    continue;
                }

                var data = GetProperty(payload.RootElement, "data");
                if (data.ValueKind != JsonValueKind.Array)
                    throw InvalidCatalog(name);
                foreach (var model in data.EnumerateArray())
                {
                    string? id = GetString(model, "id");
                    if (string.IsNullOrWhiteSpace(id))
                        throw InvalidCatalog(name);
                    if (modelIds.Add(id))
                        models.Add(id);
                }

                deadline.Token.ThrowIfCancellationRequested();
                if (provider is OpenAi or DeepSeek or Grok or Compatible)
                    return models;

                var hasMore = GetProperty(payload.RootElement, "has_more");
                if (hasMore.ValueKind == JsonValueKind.False)
                    return models;

                cursor = GetString(payload.RootElement, "last_id");
                if (hasMore.ValueKind != JsonValueKind.True || string.IsNullOrWhiteSpace(cursor) || !cursors.Add(cursor))
                    throw InvalidCatalog(name);
            }
        }
        catch (JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw InvalidCatalog(name);
        }
        catch (Exception error) when (error is not ProviderServiceException && IsTransportError(error))
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(ProviderErrorKind.Unavailable, $"Kittex could not retrieve models from {name}.");
        }

        throw InvalidCatalog(name);
    }

    private static (Uri Endpoint, string? BoundOrigin) ResolveCatalogEndpoint(
        string provider, string? endpointBaseUrl, string? configuredOrigin)
    {
        switch (provider)
        {
            case OpenAi when string.IsNullOrWhiteSpace(endpointBaseUrl):
                return (OpenAiEndpoint, configuredOrigin);
            case OpenAi:
                return (BuildOpenAiCompatibleEndpoint(endpointBaseUrl!, "models"),
                    !string.IsNullOrWhiteSpace(configuredOrigin)
                        ? configuredOrigin
                        : OriginCredentialGuard.NormalizeOrigin(endpointBaseUrl!));

            case Anthropic when string.IsNullOrWhiteSpace(endpointBaseUrl):
                return (AnthropicEndpoint, configuredOrigin);
            case Anthropic:
                return (BuildOpenAiCompatibleEndpoint(endpointBaseUrl!, "models"),
                    !string.IsNullOrWhiteSpace(configuredOrigin)
                        ? configuredOrigin
                        : OriginCredentialGuard.NormalizeOrigin(endpointBaseUrl!));

            case DeepSeek:
            {
                bool hasCustomBase = !string.IsNullOrWhiteSpace(endpointBaseUrl);
                string baseUrl = hasCustomBase ? endpointBaseUrl! : DefaultDeepSeekBaseUrl;
                Uri endpoint = BuildOpenAiCompatibleEndpoint(baseUrl, "models");
                string origin = !string.IsNullOrWhiteSpace(configuredOrigin)
                    ? configuredOrigin
                    : hasCustomBase
                        ? OriginCredentialGuard.NormalizeOrigin(baseUrl)
                        : DefaultDeepSeekOrigin;
                return (endpoint, origin);
            }

            case Grok:
            {
                bool hasCustomBase = !string.IsNullOrWhiteSpace(endpointBaseUrl);
                string baseUrl = hasCustomBase ? endpointBaseUrl! : DefaultGrokBaseUrl;
                Uri endpoint = BuildOpenAiCompatibleEndpoint(baseUrl, "models");
                string origin = !string.IsNullOrWhiteSpace(configuredOrigin)
                    ? configuredOrigin
                    : hasCustomBase
                        ? OriginCredentialGuard.NormalizeOrigin(baseUrl)
                        : DefaultGrokOrigin;
                return (endpoint, origin);
            }

            case Compatible:
            {
                string? rawBase = !string.IsNullOrWhiteSpace(endpointBaseUrl) ? endpointBaseUrl : configuredOrigin;
                if (string.IsNullOrWhiteSpace(rawBase))
                    throw new ProviderException(ProviderErrorKind.OriginMismatch, "Configure an explicit endpoint URL before listing models.");
                string origin = !string.IsNullOrWhiteSpace(configuredOrigin)
                    ? configuredOrigin
                    : OriginCredentialGuard.NormalizeOrigin(rawBase);
                return (BuildOpenAiCompatibleEndpoint(rawBase, "models"), origin);
            }

            case Gemini:
            {
                bool hasCustomBase = !string.IsNullOrWhiteSpace(endpointBaseUrl);
                string baseUrl = hasCustomBase ? endpointBaseUrl! : DefaultGeminiBaseUrl;
                Uri endpoint = BuildGeminiModelsEndpoint(baseUrl);
                string origin = !string.IsNullOrWhiteSpace(configuredOrigin)
                    ? configuredOrigin
                    : hasCustomBase
                        ? OriginCredentialGuard.NormalizeOrigin(baseUrl)
                        : DefaultGeminiOrigin;
                return (endpoint, origin);
            }

            default:
                throw new ProviderException(ProviderErrorKind.RequestRejected, "This provider has no model catalog.");
        }
    }

    internal static Uri BuildGeminiModelsEndpoint(string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri))
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Configure a valid Gemini endpoint URL.");

        _ = OriginCredentialGuard.NormalizeOrigin(baseUri);
        if (!string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
            throw new ProviderException(ProviderErrorKind.RequestRejected, "Gemini endpoint base URL must not include query parameters or fragments.");

        string trimmedPath = baseUri.AbsolutePath.TrimEnd('/');
        if (trimmedPath.Length == 0)
            trimmedPath = "/v1beta";

        return new UriBuilder(baseUri)
        {
            Path = $"{trimmedPath}/models",
            Query = "",
            Fragment = ""
        }.Uri;
    }

    private static void ReadGeminiModelsPage(
        JsonElement root, string name, HashSet<string> modelIds, List<string> models)
    {
        var list = GetProperty(root, "models");
        if (list.ValueKind != JsonValueKind.Array)
            throw InvalidCatalog(name);

        foreach (var entry in list.EnumerateArray())
        {
            string? rawName = GetString(entry, "name") ?? GetString(entry, "id");
            if (string.IsNullOrWhiteSpace(rawName))
                throw InvalidCatalog(name);

            if (!SupportsGeminiGeneration(entry))
                continue;

            string normalized = rawName.StartsWith("models/", StringComparison.Ordinal)
                ? rawName["models/".Length..]
                : rawName;
            if (string.IsNullOrWhiteSpace(normalized))
                throw InvalidCatalog(name);

            if (modelIds.Add(normalized))
                models.Add(normalized);
        }
    }

    private static bool SupportsGeminiGeneration(JsonElement entry)
    {
        var methods = GetProperty(entry, "supportedGenerationMethods");
        if (methods.ValueKind != JsonValueKind.Array)
            return true;

        foreach (var method in methods.EnumerateArray())
        {
            if (method.ValueKind == JsonValueKind.String &&
                method.GetString() is "generateContent" or "streamGenerateContent")
            {
                return true;
            }
        }

        return false;
    }

    private static readonly string[] CuratedOpenAiModels =
        ["gpt-5.2", "gpt-5", "gpt-5-mini", "o3", "o4-mini", "gpt-4.1", "gpt-4.1-mini", "gpt-4o"];

    private static readonly string[] CuratedCodexModels =
        ["gpt-5.2-codex", "gpt-5-codex", "o3", "o4-mini"];

    private static readonly string[] CuratedAnthropicModels =
        ["claude-opus-4-1", "claude-sonnet-4-5", "claude-sonnet-4-20250514", "claude-3-7-sonnet-latest", "claude-3-5-haiku-latest"];

    private static readonly string[] CuratedGeminiModels =
        ["gemini-2.5-pro", "gemini-2.5-flash", "gemini-2.0-flash"];

    private static readonly string[] CuratedDeepSeekModels =
        ["deepseek-reasoner", "deepseek-chat"];

    private static readonly string[] CuratedGrokModels =
        ["grok-3", "grok-3-mini", "grok-2-vision-1212"];

    private static readonly string[] CuratedLocalModels =
        ["offline-demo"];

    private static readonly string[] CuratedClaudeCodeModels =
        ["claude-code"];

    private static readonly ThinkingEffort[] AllEffortsWithOffAndExtraHigh =
    [
        ThinkingEffort.Default,
        ThinkingEffort.Off,
        ThinkingEffort.Low,
        ThinkingEffort.Medium,
        ThinkingEffort.High,
        ThinkingEffort.ExtraHigh
    ];

    private static readonly ThinkingEffort[] EffortsWithoutOffWithExtraHigh =
    [
        ThinkingEffort.Default,
        ThinkingEffort.Low,
        ThinkingEffort.Medium,
        ThinkingEffort.High,
        ThinkingEffort.ExtraHigh
    ];

    private static readonly ThinkingEffort[] EffortsWithOffUpToHigh =
    [
        ThinkingEffort.Default,
        ThinkingEffort.Off,
        ThinkingEffort.Low,
        ThinkingEffort.Medium,
        ThinkingEffort.High
    ];

    private static readonly ThinkingEffort[] EffortsStandardLowMedHigh =
    [
        ThinkingEffort.Default,
        ThinkingEffort.Low,
        ThinkingEffort.Medium,
        ThinkingEffort.High
    ];

    public static IReadOnlyList<string> GetCuratedModels(string provider) =>
        (provider ?? "").Trim().ToLowerInvariant() switch
        {
            "openai" => CuratedOpenAiModels,
            "codex" => CuratedCodexModels,
            "anthropic" => CuratedAnthropicModels,
            "gemini" => CuratedGeminiModels,
            "deepseek" => CuratedDeepSeekModels,
            "grok" => CuratedGrokModels,
            "compatible" => [],
            "local" => CuratedLocalModels,
            "claude-code" => CuratedClaudeCodeModels,
            _ => []
        };

    public static IReadOnlyList<string> MergeAvailableModels(
        ChatConnection connection,
        IReadOnlyList<string>? discoveredModels = null)
    {
        ArgumentNullException.ThrowIfNull(connection);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var merged = new List<string>();

        void AppendCandidate(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
                return;

            string trimmed = candidate.Trim();
            if (seen.Add(trimmed))
                merged.Add(trimmed);
        }

        AppendCandidate(connection.Model);
        if (discoveredModels is not null)
        {
            foreach (var discovered in discoveredModels)
                AppendCandidate(discovered);
        }

        foreach (var curated in GetCuratedModels(connection.Provider))
            AppendCandidate(curated);

        return merged;
    }

    public static IReadOnlyList<ThinkingEffort> GetSupportedThinkingEfforts(string provider, string? model)
    {
        string p = (provider ?? "").Trim().ToLowerInvariant();
        if (p == "codex")
            return EffortsWithoutOffWithExtraHigh;

        string m = NormalizeModelIdentifier(model, out string leaf);
        if (m.Length == 0)
            return [];

        switch (p)
        {
            case "openai":
            {
                if (IsOpenAiNonReasoningOrUtilityModel(leaf))
                    return [];

                if (IsOpenAiOSeriesModel(leaf))
                {
                    return leaf.Contains("codex", StringComparison.Ordinal) || HasWordToken(leaf, "pro")
                        ? EffortsWithoutOffWithExtraHigh
                        : EffortsStandardLowMedHigh;
                }

                if (leaf.Contains("codex", StringComparison.Ordinal) || HasWordToken(leaf, "pro"))
                    return EffortsWithoutOffWithExtraHigh;

                return AllEffortsWithOffAndExtraHigh;
            }

            case "anthropic":
                return IsAnthropicNonThinkingOrUtilityModel(leaf)
                    ? []
                    : AllEffortsWithOffAndExtraHigh;

            case "gemini":
                return IsGeminiNonThinkingOrUtilityModel(leaf)
                    ? []
                    : AllEffortsWithOffAndExtraHigh;

            case "deepseek":
                return IsDeepSeekNonReasoningOrUtilityModel(leaf)
                    ? []
                    : EffortsStandardLowMedHigh;

            case "grok":
                return IsGrokNonReasoningOrUtilityModel(leaf)
                    ? []
                    : EffortsWithOffUpToHigh;

            case "compatible":
                return IsCompatibleReasoningModel(leaf)
                    ? EffortsWithOffUpToHigh
                    : [];

            default:
                return [];
        }
    }

    internal static bool SupportsOpenAiExtraHighWireEffort(string? model)
    {
        _ = NormalizeModelIdentifier(model, out string leaf);
        if (leaf.Length == 0)
            return false;

        if (leaf.Contains("codex", StringComparison.Ordinal))
            return true;

        if (IsOpenAiOSeriesModel(leaf))
            return false;

        if (TryParseMajorMinorAfterPrefix(leaf, "gpt-", out int major, out int minor))
            return major > 5 || (major == 5 && minor >= 2);

        return !IsOpenAiNonReasoningOrUtilityModel(leaf);
    }

    internal static string NormalizeModelIdentifier(string? model, out string leaf)
    {
        string m = (model ?? "").Trim().ToLowerInvariant();
        if (m.StartsWith("models/", StringComparison.Ordinal))
            m = m["models/".Length..];

        if (m.StartsWith("ft:", StringComparison.Ordinal))
        {
            string rest = m["ft:".Length..];
            int colon = rest.IndexOf(':');
            m = colon > 0 ? rest[..colon] : rest;
        }

        int slash = m.LastIndexOf('/');
        leaf = slash >= 0 ? m[(slash + 1)..] : m;
        return m;
    }

    internal static bool IsOpenAiOSeriesModel(string leaf)
    {
        if (leaf.Length < 2 || leaf[0] != 'o' || !char.IsAsciiDigit(leaf[1]))
            return false;

        int i = 2;
        while (i < leaf.Length && char.IsAsciiDigit(leaf[i]))
            i++;

        return i == leaf.Length || leaf[i] is '-' or '.' or '_';
    }

    internal static bool TryParseMajorMinorAfterPrefix(string value, string prefix, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        int i = prefix.Length;
        if (i >= value.Length || !char.IsAsciiDigit(value[i]))
            return false;

        while (i < value.Length && char.IsAsciiDigit(value[i]))
        {
            major = (major * 10) + (value[i] - '0');
            i++;
        }

        if (i < value.Length && value[i] is '.' or '-' && i + 1 < value.Length && char.IsAsciiDigit(value[i + 1]))
        {
            i++;
            while (i < value.Length && char.IsAsciiDigit(value[i]))
            {
                minor = (minor * 10) + (value[i] - '0');
                i++;
            }
        }

        return true;
    }

    internal static bool HasMajorVersionAtLeast(string value, string prefix, int minMajor) =>
        TryParseMajorMinorAfterPrefix(value, prefix, out int major, out _) && major >= minMajor;

    private static bool HasWordToken(string value, string token)
    {
        int idx = 0;
        while ((idx = value.IndexOf(token, idx, StringComparison.Ordinal)) >= 0)
        {
            bool leftBoundary = idx == 0 || !char.IsAsciiLetterOrDigit(value[idx - 1]);
            int end = idx + token.Length;
            bool rightBoundary = end == value.Length || !char.IsAsciiLetterOrDigit(value[end]);
            if (leftBoundary && rightBoundary)
                return true;
            idx = end;
        }

        return false;
    }

    private static bool IsNonChatUtilityOrMediaModel(string leaf) =>
        leaf.StartsWith("dall-e", StringComparison.Ordinal) ||
        leaf.StartsWith("whisper", StringComparison.Ordinal) ||
        leaf.StartsWith("tts-", StringComparison.Ordinal) ||
        leaf.EndsWith("-tts", StringComparison.Ordinal) ||
        leaf.Contains("-tts-", StringComparison.Ordinal) ||
        leaf.EndsWith("-transcribe", StringComparison.Ordinal) ||
        leaf.Contains("-transcribe-", StringComparison.Ordinal) ||
        leaf.Contains("embedding", StringComparison.Ordinal) ||
        leaf.Contains("moderation", StringComparison.Ordinal) ||
        leaf.StartsWith("sora", StringComparison.Ordinal) ||
        leaf.StartsWith("imagen", StringComparison.Ordinal) ||
        leaf.StartsWith("veo", StringComparison.Ordinal) ||
        leaf.StartsWith("babbage", StringComparison.Ordinal) ||
        leaf.StartsWith("davinci", StringComparison.Ordinal) ||
        leaf.StartsWith("ada-", StringComparison.Ordinal) ||
        leaf.StartsWith("curie-", StringComparison.Ordinal);

    private static bool IsOpenAiNonReasoningOrUtilityModel(string leaf)
    {
        if (IsNonChatUtilityOrMediaModel(leaf) ||
            leaf.StartsWith("gpt-image", StringComparison.Ordinal) ||
            leaf.StartsWith("chatgpt-image", StringComparison.Ordinal) ||
            leaf.StartsWith("gpt-audio", StringComparison.Ordinal) ||
            leaf.StartsWith("gpt-realtime", StringComparison.Ordinal) ||
            leaf.Contains("-audio-", StringComparison.Ordinal) ||
            leaf.Contains("-realtime-", StringComparison.Ordinal) ||
            leaf.Contains("-search-", StringComparison.Ordinal) ||
            leaf.StartsWith("chatgpt-4o", StringComparison.Ordinal))
        {
            return true;
        }

        if (TryParseMajorMinorAfterPrefix(leaf, "gpt-", out int gptMajor, out _))
            return gptMajor <= 4;

        return false;
    }

    private static bool IsAnthropicNonThinkingOrUtilityModel(string leaf)
    {
        if (IsNonChatUtilityOrMediaModel(leaf) ||
            leaf.StartsWith("voyage", StringComparison.Ordinal) ||
            leaf.StartsWith("claude-1", StringComparison.Ordinal) ||
            leaf.StartsWith("claude-2", StringComparison.Ordinal) ||
            leaf.StartsWith("claude-instant", StringComparison.Ordinal) ||
            leaf.StartsWith("claude-3-haiku", StringComparison.Ordinal) ||
            leaf.StartsWith("claude-3-sonnet", StringComparison.Ordinal) ||
            leaf.StartsWith("claude-3-opus", StringComparison.Ordinal) ||
            leaf.StartsWith("claude-3-5", StringComparison.Ordinal) ||
            leaf.StartsWith("claude-3.5", StringComparison.Ordinal) ||
            leaf.Contains("haiku-3-5", StringComparison.Ordinal) ||
            leaf.Contains("haiku-3.5", StringComparison.Ordinal) ||
            leaf.Contains("sonnet-3-5", StringComparison.Ordinal) ||
            leaf.Contains("sonnet-3.5", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static bool IsGeminiNonThinkingOrUtilityModel(string leaf)
    {
        if (IsNonChatUtilityOrMediaModel(leaf) ||
            leaf.StartsWith("aqa", StringComparison.Ordinal) ||
            leaf.Contains("-bison", StringComparison.Ordinal) ||
            leaf.StartsWith("learnlm-1", StringComparison.Ordinal) ||
            leaf is "gemini-pro" or "gemini-pro-vision" or "gemini-ultra" ||
            leaf.StartsWith("gemini-1.", StringComparison.Ordinal) ||
            leaf.StartsWith("gemini-1-", StringComparison.Ordinal))
        {
            return true;
        }

        if ((leaf.StartsWith("gemini-2.0", StringComparison.Ordinal) ||
             leaf.StartsWith("gemini-2-0", StringComparison.Ordinal)) &&
            !leaf.Contains("thinking", StringComparison.Ordinal))
        {
            return true;
        }

        if (leaf.StartsWith("gemma-", StringComparison.Ordinal) &&
            !leaf.Contains("thinking", StringComparison.Ordinal) &&
            !leaf.Contains("reason", StringComparison.Ordinal) &&
            !HasMajorVersionAtLeast(leaf, "gemma-", 4))
        {
            return true;
        }

        return false;
    }

    private static bool IsDeepSeekNonReasoningOrUtilityModel(string leaf) =>
        IsNonChatUtilityOrMediaModel(leaf) ||
        leaf is "deepseek-chat" or "deepseek-coder" or "deepseek-v2" or "deepseek-v2.5" or "deepseek-v3";

    private static bool IsGrokNonReasoningOrUtilityModel(string leaf) =>
        IsNonChatUtilityOrMediaModel(leaf) ||
        leaf.Contains("imagine", StringComparison.Ordinal) ||
        leaf.Contains("image", StringComparison.Ordinal) ||
        leaf is "grok-beta" or "grok-vision-beta" ||
        leaf.StartsWith("grok-1", StringComparison.Ordinal) ||
        leaf.StartsWith("grok-2", StringComparison.Ordinal);

    private static bool IsCompatibleReasoningModel(string leaf)
    {
        if (IsNonChatUtilityOrMediaModel(leaf) ||
            leaf.StartsWith("gpt-image", StringComparison.Ordinal) ||
            leaf.StartsWith("chatgpt-image", StringComparison.Ordinal))
        {
            return false;
        }

        if (HasMajorVersionAtLeast(leaf, "gpt-", 5) ||
            IsOpenAiOSeriesModel(leaf) ||
            leaf.Contains("codex", StringComparison.Ordinal))
        {
            return true;
        }

        if ((leaf.StartsWith("claude-", StringComparison.Ordinal) ||
             leaf.StartsWith("opus-", StringComparison.Ordinal) ||
             leaf.StartsWith("sonnet-", StringComparison.Ordinal) ||
             leaf.StartsWith("haiku-", StringComparison.Ordinal)) &&
            !IsAnthropicNonThinkingOrUtilityModel(leaf))
        {
            return true;
        }

        if (leaf.StartsWith("gemini-", StringComparison.Ordinal) &&
            !IsGeminiNonThinkingOrUtilityModel(leaf))
        {
            return true;
        }

        if (leaf.StartsWith("grok-", StringComparison.Ordinal) &&
            !IsGrokNonReasoningOrUtilityModel(leaf))
        {
            return true;
        }

        if (leaf.StartsWith("deepseek-", StringComparison.Ordinal) &&
            !IsDeepSeekNonReasoningOrUtilityModel(leaf))
        {
            return true;
        }

        return leaf.Contains("r1", StringComparison.Ordinal) ||
               leaf.Contains("r2", StringComparison.Ordinal) ||
               leaf.Contains("qwq", StringComparison.Ordinal) ||
               HasMajorVersionAtLeast(leaf, "qwen", 3) ||
               HasMajorVersionAtLeast(leaf, "qwen-", 3) ||
               leaf.StartsWith("kimi-k2", StringComparison.Ordinal) ||
               leaf.StartsWith("minimax-m", StringComparison.Ordinal) ||
               HasMajorVersionAtLeast(leaf, "glm-", 5) ||
               leaf.StartsWith("glm-4.5", StringComparison.Ordinal) ||
               leaf.StartsWith("glm-4.6", StringComparison.Ordinal) ||
               leaf.StartsWith("glm-4.7", StringComparison.Ordinal) ||
               leaf.StartsWith("glm-z", StringComparison.Ordinal) ||
               leaf.Contains("magistral", StringComparison.Ordinal) ||
               leaf.Contains("nemotron", StringComparison.Ordinal) ||
               leaf.Contains("cogito", StringComparison.Ordinal) ||
               leaf.Contains("thinking", StringComparison.Ordinal) ||
               leaf.Contains("reason", StringComparison.Ordinal) ||
               HasWordToken(leaf, "think") ||
               HasWordToken(leaf, "sol") ||
               HasWordToken(leaf, "terra") ||
               HasWordToken(leaf, "luna") ||
               HasWordToken(leaf, "neon") ||
               HasWordToken(leaf, "hydrogen");
    }

    public static bool SupportsThinkingEffort(string provider, string? model) =>
        GetSupportedThinkingEfforts(provider, model).Count > 0;

    public static ThinkingEffort NormalizeThinkingEffort(string provider, string? model, ThinkingEffort requested)
    {
        if (requested == ThinkingEffort.Default)
            return ThinkingEffort.Default;

        var supported = GetSupportedThinkingEfforts(provider, model);
        if (supported.Count == 0)
            return ThinkingEffort.Default;

        if (supported.Contains(requested))
            return requested;

        if (requested == ThinkingEffort.ExtraHigh && supported.Contains(ThinkingEffort.High))
            return ThinkingEffort.High;

        if (requested == ThinkingEffort.Off)
            return ThinkingEffort.Default;

        return ThinkingEffort.Default;
    }

    private static ProviderException InvalidCatalog(string name) =>
        new(ProviderErrorKind.InvalidResponse, $"{name} returned an invalid or incomplete model list.");
}
