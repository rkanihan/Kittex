using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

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
    ProviderFailure
}

public sealed class OpenAiChatException : InvalidOperationException
{
    internal OpenAiChatException(OpenAiChatError category, string message) : base(message) => Category = category;

    public OpenAiChatError Category { get; }
}

public sealed class OpenAiChatProvider(HttpClient client, Func<string?> readKey) : IChatProvider
{
    private static readonly Uri ResponsesEndpoint = new("https://api.openai.com/v1/responses");
    private const string EventStreamMediaType = "text/event-stream";

    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(connection.Model))
            throw new OpenAiChatException(OpenAiChatError.Configuration, "Enter an OpenAI model before sending a message.");

        if (history.Count == 0 || history.Any(turn =>
            turn.Role is not ("user" or "assistant") || turn.Text is null))
        {
            throw new OpenAiChatException(OpenAiChatError.Configuration, "The conversation contains invalid OpenAI message history.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, ResponsesEndpoint)
        {
            Content = JsonContent.Create(new
            {
                model = connection.Model,
                input = history.Select(turn => new { role = turn.Role, content = turn.Text }).ToArray(),
                stream = true,
                store = false
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ReadKey());
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(EventStreamMediaType));

        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!response.IsSuccessStatusCode)
            throw CreateStatusError(response.StatusCode);

        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, EventStreamMediaType, StringComparison.OrdinalIgnoreCase))
            throw new OpenAiChatException(OpenAiChatError.InvalidResponse, "OpenAI returned an unexpected response format.");

        using var reader = new StreamReader(
            await OpenStreamAsync(response, cancellationToken).ConfigureAwait(false),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
            detectEncodingFromByteOrderMarks: false);

        while (await ReadEventDataAsync(reader, cancellationToken).ConfigureAwait(false) is { } data)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (data == "[DONE]")
                break;

            var (type, delta, errorCode) = ParseEvent(data);
            switch (type)
            {
                case "response.output_text.delta":
                case "response.refusal.delta":
                    if (delta is { Length: > 0 })
                        yield return new StreamEvent(delta);
                    break;
                case "response.completed":
                    yield break;
                case "response.incomplete":
                    throw new OpenAiChatException(OpenAiChatError.Incomplete, "OpenAI reported that the response was incomplete.");
                case "response.failed":
                case "response.cancelled":
                case "error":
                    throw CreateProviderError(errorCode);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw new OpenAiChatException(OpenAiChatError.Incomplete, "The OpenAI stream ended before the response was complete.");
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

        if (key.Any(character => character is < '!' or > '~'))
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

    private static async Task<string?> ReadEventDataAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        StringBuilder? data = null;
        try
        {
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (line.Length == 0)
                {
                    if (data is { Length: > 0 })
                        return data.ToString();

                    data = null;
                    continue;
                }

                if (line == "data" || line.StartsWith("data:", StringComparison.Ordinal))
                {
                    int offset = line.Length > 5 && line[5] == ' ' ? 6 : Math.Min(5, line.Length);
                    if (data is null)
                        data = new StringBuilder();
                    else
                        data.Append('\n');
                    data.Append(line, offset, line.Length - offset);
                }
            }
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

        return null;
    }

    private static (string Type, string? Delta, string? ErrorCode) ParseEvent(string data)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            JsonElement root = json.RootElement;
            if (GetString(root, "type") is { Length: > 0 } type)
            {
                switch (type)
                {
                    case "response.output_text.delta":
                    case "response.refusal.delta":
                        if (GetString(root, "delta") is { } delta)
                            return (type, delta, null);
                        break;
                    case "response.completed":
                        if (GetString(GetProperty(root, "response"), "status") == "completed")
                            return (type, null, null);
                        break;
                    case "response.failed":
                        return (type, null, GetString(GetProperty(GetProperty(root, "response"), "error"), "code"));
                    case "error":
                        return (type, null, GetString(root, "code"));
                    default:
                        return (type, null, null);
                }
            }
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // Omit the raw stream event from the error shown to the user.
        }

        throw new OpenAiChatException(OpenAiChatError.InvalidResponse, "OpenAI sent a malformed response stream event.");
    }

    private static JsonElement GetProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? GetString(JsonElement element, string name)
    {
        JsonElement value = GetProperty(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static bool IsTransportError(Exception error) =>
        error is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException;

    private static OpenAiChatException CreateStatusError(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => new(OpenAiChatError.Unauthorized, "OpenAI rejected the API key. Update the key in OpenAI settings."),
        HttpStatusCode.Forbidden => new(OpenAiChatError.Forbidden, "OpenAI denied access. Check the API key permissions for this model."),
        HttpStatusCode.NotFound => new(OpenAiChatError.ModelNotFound, "OpenAI could not find the selected model."),
        HttpStatusCode.TooManyRequests => new(OpenAiChatError.RateLimit, "OpenAI rejected the request because of a rate or quota limit."),
        >= HttpStatusCode.InternalServerError => new(OpenAiChatError.Unavailable, "OpenAI is temporarily unavailable."),
        _ => new(OpenAiChatError.Rejected, $"OpenAI rejected the request (HTTP {(int)status}).")
    };

    private static OpenAiChatException CreateProviderError(string? code) => code switch
    {
        "invalid_api_key" => CreateStatusError(HttpStatusCode.Unauthorized),
        "rate_limit_exceeded" or "insufficient_quota" => CreateStatusError(HttpStatusCode.TooManyRequests),
        "server_error" or "server_is_overloaded" => CreateStatusError(HttpStatusCode.ServiceUnavailable),
        _ => new(OpenAiChatError.ProviderFailure, "OpenAI could not complete the response.")
    };
}
