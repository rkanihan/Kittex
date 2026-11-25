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
        HttpClient client, string provider, string key, CancellationToken cancellationToken, string? workspaceId = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Uri endpoint = provider switch
        {
            OpenAi => OpenAiEndpoint,
            Anthropic => AnthropicEndpoint,
            _ => throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "This provider has no model catalog.")
        };

        string name = Name(provider);
        if (!IsValidKey(key))
            throw new ProviderServiceException(ProviderErrorKind.InvalidKey, $"Enter a valid {name} API key for this connection.");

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
                    Query = $"after_id={Uri.EscapeDataString(cursor)}"
                }.Uri;
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                Authenticate(request, provider, key, workspaceId);
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw await ReadStatusErrorAsync(response, provider, deadline.Token).ConfigureAwait(false);

                await response.Content.LoadIntoBufferAsync(MaxPageBytes, deadline.Token).ConfigureAwait(false);
                using var payload = JsonDocument.Parse(
                    await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false));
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
                if (provider == OpenAi)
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
            throw new ProviderServiceException(ProviderErrorKind.Unavailable, $"Kittex could not retrieve models from {name}.");
        }

        throw InvalidCatalog(name);
    }

    private static ProviderServiceException InvalidCatalog(string name) =>
        new(ProviderErrorKind.InvalidResponse, $"{name} returned an invalid or incomplete model list.");
}
