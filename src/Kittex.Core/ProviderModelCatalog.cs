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
        string m = (model ?? "").Trim().ToLowerInvariant();
        if (m.StartsWith("models/", StringComparison.Ordinal))
            m = m["models/".Length..];

        switch (p)
        {
            case "openai":
            {
                bool isReasoning = m.StartsWith("o1", StringComparison.Ordinal) ||
                                   m.StartsWith("o3", StringComparison.Ordinal) ||
                                   m.StartsWith("o4", StringComparison.Ordinal) ||
                                   m.StartsWith("gpt-5", StringComparison.Ordinal) ||
                                   m.Contains("codex", StringComparison.Ordinal);
                if (!isReasoning)
                    return [];

                if (m.Contains("codex", StringComparison.Ordinal) ||
                    m.StartsWith("gpt-5.2", StringComparison.Ordinal) ||
                    m.Contains("pro", StringComparison.Ordinal))
                {
                    return m.StartsWith("gpt-5", StringComparison.Ordinal) &&
                           !m.Contains("pro", StringComparison.Ordinal) &&
                           !m.Contains("codex", StringComparison.Ordinal)
                        ? AllEffortsWithOffAndExtraHigh
                        : EffortsWithoutOffWithExtraHigh;
                }

                if (m.StartsWith("gpt-5", StringComparison.Ordinal))
                    return AllEffortsWithOffAndExtraHigh;

                if (m.StartsWith("o1", StringComparison.Ordinal) ||
                    m.StartsWith("o3", StringComparison.Ordinal) ||
                    m.StartsWith("o4", StringComparison.Ordinal))
                {
                    return EffortsStandardLowMedHigh;
                }

                return [];
            }

            case "codex":
                return EffortsWithoutOffWithExtraHigh;

            case "anthropic":
                return m.Contains("claude-3-7", StringComparison.Ordinal) ||
                       m.Contains("claude-4", StringComparison.Ordinal) ||
                       m.Contains("sonnet-4", StringComparison.Ordinal) ||
                       m.Contains("opus-4", StringComparison.Ordinal) ||
                       m.Contains("haiku-4", StringComparison.Ordinal)
                    ? AllEffortsWithOffAndExtraHigh
                    : [];

            case "gemini":
                return m.Contains("2.5", StringComparison.Ordinal) ||
                       m.Contains("gemini-3", StringComparison.Ordinal) ||
                       m.Contains("thinking", StringComparison.Ordinal)
                    ? AllEffortsWithOffAndExtraHigh
                    : [];

            case "deepseek":
                return m.Contains("reasoner", StringComparison.Ordinal) ||
                       m.Contains("r1", StringComparison.Ordinal)
                    ? EffortsStandardLowMedHigh
                    : [];

            case "grok":
                return m.Contains("mini", StringComparison.Ordinal) ||
                       m.Contains("reason", StringComparison.Ordinal) ||
                       m.StartsWith("grok-3", StringComparison.Ordinal) ||
                       m.StartsWith("grok-4", StringComparison.Ordinal)
                    ? EffortsWithOffUpToHigh
                    : [];

            case "compatible":
                return m.Contains("r1", StringComparison.Ordinal) ||
                       m.Contains("qwq", StringComparison.Ordinal) ||
                       m.Contains("qwen3", StringComparison.Ordinal) ||
                       m.Contains("o1", StringComparison.Ordinal) ||
                       m.Contains("o3", StringComparison.Ordinal) ||
                       m.Contains("o4", StringComparison.Ordinal) ||
                       m.Contains("gpt-5", StringComparison.Ordinal) ||
                       m.Contains("thinking", StringComparison.Ordinal) ||
                       m.Contains("reason", StringComparison.Ordinal)
                    ? EffortsWithOffUpToHigh
                    : [];

            default:
                return [];
        }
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
