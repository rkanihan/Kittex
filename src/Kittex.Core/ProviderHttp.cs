using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public enum ProviderErrorKind
{
    InvalidKey,
    Authentication = InvalidKey,
    AccessDenied,
    RateLimited,
    QuotaExhausted,
    BalanceExhausted,
    OriginMismatch,
    SessionInactive,
    Unavailable,
    InvalidResponse,
    RequestRejected,
    Incomplete,
    UnsupportedContent,
    ContextTooLarge
}

public class ProviderServiceException : InvalidOperationException
{
    public ProviderServiceException(ProviderErrorKind kind, string message) : base(message) => Kind = kind;

    public ProviderServiceException(ProviderErrorKind kind, string message, Exception? innerException)
        : base(message, innerException) => Kind = kind;

    public ProviderErrorKind Kind { get; }
}

public sealed class ProviderException : ProviderServiceException
{
    public ProviderException(ProviderErrorKind kind, string message) : base(kind, message)
    {
    }

    public ProviderException(ProviderErrorKind kind, string message, Exception? innerException)
        : base(kind, message, innerException)
    {
    }
}

public static class OriginCredentialGuard
{
    public static string NormalizeOrigin(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Endpoint origin must be an absolute HTTP or HTTPS URI.");

        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Endpoint origin must not embed user credentials.");

        string scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https"))
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Endpoint origin must use http or https.");

        if (string.IsNullOrWhiteSpace(uri.Host) || uri.Port <= 0)
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Endpoint origin must specify a valid host and port.");

        string host = uri.Host.ToLowerInvariant();
        if (uri.HostNameType == UriHostNameType.IPv6 && !host.StartsWith('['))
            host = $"[{host}]";

        return string.Create(CultureInfo.InvariantCulture, $"{scheme}://{host}:{uri.Port}");
    }

    public static string NormalizeOrigin(string originOrUrl)
    {
        if (string.IsNullOrWhiteSpace(originOrUrl))
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Configure an explicit endpoint origin before sending requests.");

        if (!Uri.TryCreate(originOrUrl.Trim(), UriKind.Absolute, out var uri))
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Configure a valid absolute HTTP or HTTPS endpoint origin.");

        return NormalizeOrigin(uri);
    }

    public static void EnsureSameOrigin(string configuredOrigin, Uri requestUri)
    {
        ArgumentNullException.ThrowIfNull(requestUri);
        string expected = NormalizeOrigin(configuredOrigin);
        string actual = NormalizeOrigin(requestUri);
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            throw new ProviderException(
                ProviderErrorKind.OriginMismatch,
                $"Blocked request to {actual} because this connection’s credentials are bound to {expected}.");
        }
    }

    public static SocketsHttpHandler CreateOriginBoundHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false
    };

    public static HttpClient CreateOriginBoundHttpClient() => new(CreateOriginBoundHandler(), disposeHandler: true);

    public static void InspectResponseRedirect(string configuredOrigin, Uri requestUri, HttpResponseMessage response)
    {
        ArgumentNullException.ThrowIfNull(requestUri);
        ArgumentNullException.ThrowIfNull(response);

        int code = (int)response.StatusCode;
        if (code is not (301 or 302 or 303 or 307 or 308) && (code < 300 || code >= 400))
            return;

        if (!response.Headers.TryGetValues("Location", out var rawValues))
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                $"Endpoint returned an unexpected HTTP {code} redirect.");
        }

        string[] locations = rawValues as string[] ?? rawValues.ToArray();
        if (locations.Length == 0)
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                $"Endpoint returned an unexpected HTTP {code} redirect.");
        }

        if (locations.Length > 1)
        {
            throw new ProviderException(
                ProviderErrorKind.OriginMismatch,
                "Blocked malformed redirect location from endpoint.");
        }

        string rawLocation = locations[0];
        if (string.IsNullOrWhiteSpace(rawLocation) ||
            rawLocation.TrimStart().StartsWith("//", StringComparison.Ordinal) ||
            !Uri.TryCreate(rawLocation.Trim(), UriKind.RelativeOrAbsolute, out var parsedLocation))
        {
            throw new ProviderException(
                ProviderErrorKind.OriginMismatch,
                "Blocked malformed redirect location from endpoint.");
        }

        Uri redirectTarget;
        try
        {
            redirectTarget = parsedLocation.IsAbsoluteUri ? parsedLocation : new Uri(requestUri, parsedLocation);
        }
        catch (Exception)
        {
            throw new ProviderException(
                ProviderErrorKind.OriginMismatch,
                "Blocked malformed redirect location from endpoint.");
        }

        EnsureSameOrigin(configuredOrigin, redirectTarget);

        throw new ProviderException(
            ProviderErrorKind.RequestRejected,
            $"Endpoint returned an unexpected HTTP {code} redirect.");
    }
}

internal static class ProviderHttp
{
    internal const string OpenAi = "openai";
    internal const string Anthropic = "anthropic";
    internal const string Gemini = "gemini";
    internal const string DeepSeek = "deepseek";
    internal const string Grok = "grok";
    internal const string Compatible = "compatible";
    internal const string Codex = "codex";
    internal const string ClaudeCode = "claude-code";
    internal const string AnthropicVersion = "2026-10-21";
    internal const string EventStreamMediaType = "text/event-stream";

    internal const string DefaultGeminiBaseUrl = "https://generativelanguage.googleapis.com/v1beta";
    internal const string DefaultGeminiOrigin = "https://generativelanguage.googleapis.com:443";
    internal const string DefaultDeepSeekBaseUrl = "https://api.deepseek.com";
    internal const string DefaultDeepSeekOrigin = "https://api.deepseek.com:443";
    internal const string DefaultGrokBaseUrl = "https://api.x.ai";
    internal const string DefaultGrokOrigin = "https://api.x.ai:443";

    internal static string Name(string provider) => provider switch
    {
        Anthropic => "Anthropic",
        Gemini => "Gemini",
        DeepSeek => "DeepSeek",
        Grok => "xAI Grok",
        Compatible => "Compatible endpoint",
        Codex => "Codex",
        ClaudeCode => "Claude Code",
        _ => "OpenAI"
    };

    internal static void EnsureActiveLifecycle(ChatConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.LifecycleState != SessionLifecycleState.Active)
        {
            string stateLabel = connection.LifecycleState switch
            {
                SessionLifecycleState.SignedOut => "signed out",
                SessionLifecycleState.Cancelled => "cancelled",
                SessionLifecycleState.Expired => "expired",
                SessionLifecycleState.Revoked => "revoked",
                SessionLifecycleState.QuotaExhausted => "at its subscription quota limit",
                _ => "inactive"
            };
            throw new ProviderException(
                ProviderErrorKind.SessionInactive,
                $"Connection “{connection.DisplayName}” is {stateLabel}. Re-authenticate or explicitly choose an active connection before sending.");
        }
    }

    internal static Uri BuildOpenAiCompatibleEndpoint(string baseUrl, string v1SubPath)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var baseUri))
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Configure a valid HTTP or HTTPS endpoint URL.");

        _ = OriginCredentialGuard.NormalizeOrigin(baseUri);
        if (!string.IsNullOrEmpty(baseUri.Query) || !string.IsNullOrEmpty(baseUri.Fragment))
            throw new ProviderException(ProviderErrorKind.RequestRejected, "Endpoint base URL must not include query parameters or fragments.");

        string trimmedPath = baseUri.AbsolutePath.TrimEnd('/');
        string prefix = trimmedPath.Length == 0
            ? "/v1"
            : trimmedPath.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)
                ? trimmedPath
                : $"{trimmedPath}/v1";

        return new UriBuilder(baseUri)
        {
            Path = $"{prefix}/{v1SubPath.TrimStart('/')}",
            Query = "",
            Fragment = ""
        }.Uri;
    }

    internal static bool IsValidKey(string? key) =>
        !string.IsNullOrEmpty(key) && key.All(character => character is >= '!' and <= '~');

    internal static void Authenticate(HttpRequestMessage request, string provider, string? key, string? workspaceId = null)
    {
        if (provider == Gemini)
        {
            if (!IsValidKey(key))
                throw new ProviderException(ProviderErrorKind.InvalidKey, "Save a valid Gemini API key before sending a message.");

            request.Headers.Add("x-goog-api-key", key!);
            if (!string.IsNullOrEmpty(workspaceId))
            {
                if (workspaceId.Length > 256 || !IsValidKey(workspaceId))
                    throw new ProviderException(ProviderErrorKind.RequestRejected, "Enter a valid Google Cloud project ID.");
                request.Headers.Add("x-goog-user-project", workspaceId);
            }

            return;
        }

        if (provider == Compatible && string.IsNullOrEmpty(key))
        {
            return;
        }

        if (!IsValidKey(key))
            throw new ProviderException(ProviderErrorKind.InvalidKey, $"Enter a valid {Name(provider)} API key for this connection.");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (provider == Anthropic)
        {
            request.Headers.Add("anthropic-version", AnthropicVersion);
            if (!string.IsNullOrEmpty(workspaceId))
            {
                if (workspaceId.Length > 256 || !IsValidKey(workspaceId))
                    throw new ProviderException(ProviderErrorKind.RequestRejected, "Enter a valid Anthropic workspace ID.");
                request.Headers.Add("anthropic-workspace-id", workspaceId);
            }
        }
    }

    internal static async Task<ProviderException> ReadStatusErrorAsync(
        HttpResponseMessage response, string provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int? retryAfterSeconds = GetRetryAfterSeconds(response.Headers.RetryAfter);
        if ((int)response.StatusCode is >= 400 and < 500)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await response.Content.LoadIntoBufferAsync(32 * 1024, deadline.Token).ConfigureAwait(false);
                using var payload = JsonDocument.Parse(
                    await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false));
                var error = GetProperty(payload.RootElement, "error");
                if (error.ValueKind != JsonValueKind.Object)
                    error = payload.RootElement;
                return CreateError(provider, error, response.StatusCode, retryAfterSeconds);
            }
            catch (Exception error) when (error is JsonException || IsTransportError(error))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        return CreateError(provider, default, response.StatusCode, retryAfterSeconds);
    }

    internal static ProviderException CreateError(
        string provider, JsonElement error, HttpStatusCode? status = null, int? retryAfterSeconds = null)
    {
        string name = Name(provider);
        string? type = GetString(error, "type");
        string? rpcStatus = GetString(error, "status");
        string? code = provider == Anthropic
            ? GetString(GetProperty(error, "details"), "error_code") ?? GetString(error, "code")
            : GetString(error, "code");
        string? rawMessage = GetString(error, "message");
        string? param = GetString(error, "param");
        bool geminiInvalidKeyDetail = provider == Gemini && HasErrorDetailReason(error, "API_KEY_INVALID");

        if (provider == Anthropic &&
            rawMessage?.StartsWith("This API key is not scoped to a workspace", StringComparison.Ordinal) == true)
            return new(ProviderErrorKind.AccessDenied, "Enter the Anthropic workspace ID or use a workspace-scoped API key.");

        if (type == "insufficient_balance" || code == "insufficient_balance" ||
            (provider == DeepSeek &&
             (status == HttpStatusCode.PaymentRequired ||
              ContainsAnyIgnoreCase(rawMessage, "insufficient balance", "insufficient_balance"))))
        {
            return new(ProviderErrorKind.BalanceExhausted, $"{name} reported an exhausted platform balance. Top up the account balance or switch connections.");
        }

        if (status == HttpStatusCode.Unauthorized || type == "authentication_error" || code == "invalid_api_key" ||
            rpcStatus == "UNAUTHENTICATED" || geminiInvalidKeyDetail ||
            (provider == Gemini && ContainsAnyIgnoreCase(rawMessage, "API key not valid", "API_KEY_INVALID")))
            return new(ProviderErrorKind.InvalidKey, $"{name} rejected the API key. Check the key for this connection.");
        if (status == HttpStatusCode.Forbidden || type == "permission_error" || rpcStatus == "PERMISSION_DENIED")
            return new(ProviderErrorKind.AccessDenied, $"{name} denied access. Check the permissions for this connection.");
        if (status == HttpStatusCode.PaymentRequired || type is "billing_error" or "insufficient_quota" ||
            code is "insufficient_quota" or "credit_balance_exhausted" or "organization_spend_limit_exceeded" or
                "project_spend_limit_exceeded" or "organization_usage_limit_exceeded" or "enforced_spend_limit_reached" ||
            (provider == Gemini && rpcStatus == "RESOURCE_EXHAUSTED" &&
             ContainsAnyIgnoreCase(rawMessage, "quota", "billing")) ||
            (provider == Anthropic &&
             (rawMessage?.StartsWith("You have reached your specified API usage limits", StringComparison.Ordinal) == true ||
              rawMessage?.StartsWith("You have reached your specified workspace API usage limits", StringComparison.Ordinal) == true)))
            return new(ProviderErrorKind.QuotaExhausted, $"{name} reported a billing or spending limit. Check the account’s billing and usage settings.");
        if (status == HttpStatusCode.TooManyRequests || type == "rate_limit_error" || rpcStatus == "RESOURCE_EXHAUSTED" ||
            code is "rate_limit_exceeded" or "slow_down")
            return new(ProviderErrorKind.RateLimited, retryAfterSeconds is > 0
                ? $"{name} reported a rate limit. Wait {retryAfterSeconds}s and try again."
                : $"{name} reported a rate limit. Wait and try again.");
        if (status == HttpStatusCode.RequestEntityTooLarge ||
            type == "request_too_large" ||
            code is "context_length_exceeded" or "string_above_max_length" or "model_context_window_exceeded" ||
            ContainsAnyIgnoreCase(rawMessage,
                "maximum context length", "context_length_exceeded", "prompt is too long",
                "request_too_large", "too many total text bytes", "input is too long", "token count exceeds"))
            return new(ProviderErrorKind.ContextTooLarge,
                $"{name} reported that this conversation or its attachments exceed the model’s context limit. Shorten the conversation, remove large inputs, or choose a larger-context model.");
        if (code is "invalid_image" or "invalid_image_format" or "invalid_image_mode" or "image_parse_error" or
                "unsupported_file" or "invalid_file" ||
            ContainsAnyIgnoreCase(param, "image", "input_image", "input_file") ||
            ContainsAnyIgnoreCase(rawMessage,
                "invalid image", "unsupported image", "could not process image", "does not support image",
                "image_url is only supported", "cannot read image", "unsupported media_type", "could not process pdf",
                "unable to process input image"))
            return new(ProviderErrorKind.UnsupportedContent,
                $"{name} could not process an attached image or file with the selected model. Remove the attachment or choose a compatible model.");
        if (status >= HttpStatusCode.InternalServerError || type is "api_error" or "overloaded_error" or "timeout_error" or "service_unavailable_error" ||
            rpcStatus is "INTERNAL" or "UNAVAILABLE" or "DEADLINE_EXCEEDED" ||
            code is "server_error" or "server_is_overloaded")
            return new(ProviderErrorKind.Unavailable, $"{name} is temporarily unavailable.");

        return new(ProviderErrorKind.RequestRejected, status is { } statusCode
            ? $"{name} rejected the request (HTTP {(int)statusCode})."
            : $"{name} could not complete the response.");
    }

    private static bool HasErrorDetailReason(JsonElement error, string expectedReason)
    {
        var details = GetProperty(error, "details");
        if (details.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var item in details.EnumerateArray())
        {
            if (string.Equals(GetString(item, "reason"), expectedReason, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal static StreamReader CreateEventReader(Stream stream) => new(
        stream,
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: true, throwOnInvalidBytes: true),
        detectEncodingFromByteOrderMarks: false);

    internal static async Task<string?> ReadEventDataAsync(StreamReader reader, CancellationToken cancellationToken)
    {
        StringBuilder? data = null;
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

        return null;
    }

    internal static JsonElement GetProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    internal static string? GetString(JsonElement element, string name)
    {
        JsonElement value = GetProperty(element, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    internal static long? GetTokenCount(JsonElement element, string name)
    {
        JsonElement value = GetProperty(element, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long count) && count >= 0
            ? count : null;
    }

    internal static bool IsTransportError(Exception error) =>
        error is HttpRequestException or IOException or InvalidOperationException or OperationCanceledException;

    private static int? GetRetryAfterSeconds(RetryConditionHeaderValue? retryAfter)
    {
        TimeSpan? delay = retryAfter?.Delta ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        if (delay is not { TotalSeconds: > 0 and <= 3600 } valid)
            return null;

        return Math.Max(1, (int)Math.Ceiling(valid.TotalSeconds));
    }

    private static bool ContainsAnyIgnoreCase(string? value, params ReadOnlySpan<string> patterns)
    {
        if (string.IsNullOrEmpty(value))
            return false;

        foreach (var pattern in patterns)
        {
            if (value.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}
