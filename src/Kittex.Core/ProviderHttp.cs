using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public enum ProviderErrorKind
{
    InvalidKey,
    AccessDenied,
    RateLimited,
    QuotaExhausted,
    Unavailable,
    InvalidResponse,
    RequestRejected,
    Incomplete,
    UnsupportedContent,
    ContextTooLarge
}

public sealed class ProviderServiceException : InvalidOperationException
{
    internal ProviderServiceException(ProviderErrorKind kind, string message) : base(message) => Kind = kind;

    public ProviderErrorKind Kind { get; }
}

internal static class ProviderHttp
{
    internal const string OpenAi = "openai";
    internal const string Anthropic = "anthropic";
    internal const string AnthropicVersion = "2026-10-21";
    internal const string EventStreamMediaType = "text/event-stream";

    internal static string Name(string provider) => provider == Anthropic ? "Anthropic" : "OpenAI";

    internal static bool IsValidKey(string? key) =>
        !string.IsNullOrEmpty(key) && key.All(character => character is >= '!' and <= '~');

    internal static void Authenticate(HttpRequestMessage request, string provider, string key, string? workspaceId = null)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (provider == Anthropic)
        {
            request.Headers.Add("anthropic-version", AnthropicVersion);
            if (!string.IsNullOrEmpty(workspaceId))
            {
                if (workspaceId.Length > 256 || !IsValidKey(workspaceId))
                    throw new ProviderServiceException(ProviderErrorKind.RequestRejected, "Enter a valid Anthropic workspace ID.");
                request.Headers.Add("anthropic-workspace-id", workspaceId);
            }
        }
    }

    internal static async Task<ProviderServiceException> ReadStatusErrorAsync(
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

    internal static ProviderServiceException CreateError(
        string provider, JsonElement error, HttpStatusCode? status = null, int? retryAfterSeconds = null)
    {
        string name = Name(provider);
        string? type = GetString(error, "type");
        string? code = provider == Anthropic
            ? GetString(GetProperty(error, "details"), "error_code") ?? GetString(error, "code")
            : GetString(error, "code");
        string? rawMessage = GetString(error, "message");
        string? param = GetString(error, "param");

        if (provider == Anthropic &&
            rawMessage?.StartsWith("This API key is not scoped to a workspace", StringComparison.Ordinal) == true)
            return new(ProviderErrorKind.AccessDenied, "Enter the Anthropic workspace ID or use a workspace-scoped API key.");

        if (status == HttpStatusCode.Unauthorized || type == "authentication_error" || code == "invalid_api_key")
            return new(ProviderErrorKind.InvalidKey, $"{name} rejected the API key. Check the key for this connection.");
        if (status == HttpStatusCode.Forbidden || type == "permission_error")
            return new(ProviderErrorKind.AccessDenied, $"{name} denied access. Check the permissions for this connection.");
        if (status == HttpStatusCode.PaymentRequired || type is "billing_error" or "insufficient_quota" ||
            code is "insufficient_quota" or "credit_balance_exhausted" or "organization_spend_limit_exceeded" or
                "project_spend_limit_exceeded" or "organization_usage_limit_exceeded" or "enforced_spend_limit_reached" ||
            (provider == Anthropic &&
             (rawMessage?.StartsWith("You have reached your specified API usage limits", StringComparison.Ordinal) == true ||
              rawMessage?.StartsWith("You have reached your specified workspace API usage limits", StringComparison.Ordinal) == true)))
            return new(ProviderErrorKind.QuotaExhausted, $"{name} reported a billing or spending limit. Check the account’s billing and usage settings.");
        if (status == HttpStatusCode.TooManyRequests || type == "rate_limit_error" || code is "rate_limit_exceeded" or "slow_down")
            return new(ProviderErrorKind.RateLimited, retryAfterSeconds is > 0
                ? $"{name} reported a rate limit. Wait {retryAfterSeconds}s and try again."
                : $"{name} reported a rate limit. Wait and try again.");
        if (status == HttpStatusCode.RequestEntityTooLarge ||
            type == "request_too_large" ||
            code is "context_length_exceeded" or "string_above_max_length" or "model_context_window_exceeded" ||
            ContainsAnyIgnoreCase(rawMessage,
                "maximum context length", "context_length_exceeded", "prompt is too long",
                "request_too_large", "too many total text bytes", "input is too long"))
            return new(ProviderErrorKind.ContextTooLarge,
                $"{name} reported that this conversation or its attachments exceed the model’s context limit. Shorten the conversation, remove large inputs, or choose a larger-context model.");
        if (code is "invalid_image" or "invalid_image_format" or "invalid_image_mode" or "image_parse_error" or
                "unsupported_file" or "invalid_file" ||
            ContainsAnyIgnoreCase(param, "image", "input_image", "input_file") ||
            ContainsAnyIgnoreCase(rawMessage,
                "invalid image", "unsupported image", "could not process image", "does not support image",
                "image_url is only supported", "cannot read image", "unsupported media_type", "could not process pdf"))
            return new(ProviderErrorKind.UnsupportedContent,
                $"{name} could not process an attached image or file with the selected model. Remove the attachment or choose a compatible model.");
        if (status >= HttpStatusCode.InternalServerError || type is "api_error" or "overloaded_error" or "timeout_error" or "service_unavailable_error" ||
            code is "server_error" or "server_is_overloaded")
            return new(ProviderErrorKind.Unavailable, $"{name} is temporarily unavailable.");

        return new(ProviderErrorKind.RequestRejected, status is { } statusCode
            ? $"{name} rejected the request (HTTP {(int)statusCode})."
            : $"{name} could not complete the response.");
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
