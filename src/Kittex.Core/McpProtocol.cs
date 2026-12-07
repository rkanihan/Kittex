using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kittex.Core;

public static class McpProtocolVersions
{
    public const string Latest = "2025-03-26";
    public const string Fallback = "2024-11-05";

    public static IReadOnlyList<string> Supported { get; } = [Latest, Fallback];

    public static bool IsSupported(string? version) =>
        !string.IsNullOrWhiteSpace(version) &&
        (string.Equals(version.Trim(), Latest, StringComparison.Ordinal) ||
         string.Equals(version.Trim(), Fallback, StringComparison.Ordinal));
}

public static class McpJsonOptions
{
    public static readonly JsonSerializerOptions Default = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };
}

public interface IMcpTransport : IAsyncDisposable
{
    McpTransportKind Kind { get; }
    bool IsConnected { get; }
    int? ProcessId { get; }
    string? SessionId { get; }
    string? NegotiatedProtocolVersion { get; }
    void SetNegotiatedProtocolVersion(string version);
    Task<JsonElement> SendRequestAsync(string requestId, string method, JsonElement? parameters = null, CancellationToken cancellationToken = default);
    Task SendNotificationAsync(string method, JsonElement? parameters = null, CancellationToken cancellationToken = default);
    Task DisconnectAsync(CancellationToken cancellationToken = default);
}

public sealed record McpImplementationInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("version")] string Version);

public sealed record McpServerCapabilities(
    bool Tools = false,
    bool Resources = false,
    bool Prompts = false,
    string RawJson = "{}");

public sealed record McpInitializeResult(
    string NegotiatedProtocolVersion,
    McpImplementationInfo ServerInfo,
    McpServerCapabilities Capabilities,
    string? Instructions = null);

public sealed record McpToolDefinition(
    string Name,
    string Description,
    JsonElement InputSchema);

public sealed record McpContentBlock(
    string Type,
    string? Text = null,
    string? MimeType = null,
    string? DataBase64 = null,
    string? ResourceUri = null);

public sealed record McpToolCallResult(
    IReadOnlyList<McpContentBlock> Content,
    bool IsError = false,
    JsonElement? StructuredContent = null)
{
    public string GetCombinedText()
    {
        if (Content is null || Content.Count == 0)
            return "";

        var parts = new List<string>(Content.Count);
        foreach (var block in Content)
        {
            if (!string.IsNullOrEmpty(block.Text))
                parts.Add(block.Text);
        }

        return string.Join("\n", parts);
    }
}

public sealed record McpResourceDefinition(
    string Uri,
    string Name,
    string? Title = null,
    string? Description = null,
    string? MimeType = null,
    string? Revision = null);

public sealed record McpResourceListPage(
    IReadOnlyList<McpResourceDefinition> Resources,
    string? NextCursor = null);

public sealed record McpResourceContentItem(
    string Uri,
    string? MimeType,
    string? Text,
    byte[]? BlobBytes,
    string? Revision = null,
    string? Title = null)
{
    public byte[] GetBytesUtf8()
    {
        if (BlobBytes is not null)
            return BlobBytes;
        return string.IsNullOrEmpty(Text) ? [] : System.Text.Encoding.UTF8.GetBytes(Text);
    }
}

public sealed record McpResourceReadResult(
    IReadOnlyList<McpResourceContentItem> Contents);

public sealed record McpPromptArgument(
    string Name,
    string? Description = null,
    bool Required = false);

public sealed record McpPromptDefinition(
    string Name,
    string? Description,
    IReadOnlyList<McpPromptArgument> Arguments);

public sealed record McpPromptMessage(
    string Role,
    string Text,
    string ContentType = "text");

public sealed record McpPromptGetResult(
    string? Description,
    IReadOnlyList<McpPromptMessage> Messages);

public sealed record McpCancelledNotificationTrace(
    string RequestId,
    string? Reason,
    long ReceivedUtcMs);

public sealed class McpRpcException : WorkspaceValidationException
{
    public McpRpcException(int rpcCode, string message, string errorCode = "mcp_rpc_error", JsonElement? errorData = null)
        : base(errorCode, message)
    {
        RpcCode = rpcCode;
        ErrorData = errorData;
    }

    public int RpcCode { get; }

    public JsonElement? ErrorData { get; }
}

internal static class McpJsonHelpers
{
    public static string ExtractIdKey(JsonElement idElement) => idElement.ValueKind switch
    {
        JsonValueKind.String => idElement.GetString() ?? "",
        JsonValueKind.Number => idElement.GetRawText(),
        _ => idElement.GetRawText()
    };

    public static string? GetString(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propName, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    public static int? GetInt32(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propName, out var prop) &&
            prop.ValueKind == JsonValueKind.Number &&
            prop.TryGetInt32(out int val))
        {
            return val;
        }

        return null;
    }

    public static bool GetBool(JsonElement obj, string propName, bool defaultValue = false)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(propName, out var prop))
        {
            if (prop.ValueKind == JsonValueKind.True)
                return true;
            if (prop.ValueKind == JsonValueKind.False)
                return false;
        }

        return defaultValue;
    }

    public static JsonElement EmptyObjectSchema()
    {
        using var doc = JsonDocument.Parse("""{"type":"object","properties":{}}""");
        return doc.RootElement.Clone();
    }

    public static JsonElement ParseSchema(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
