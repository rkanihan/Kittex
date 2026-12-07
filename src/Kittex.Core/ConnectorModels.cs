using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kittex.Core;

public enum McpTransportKind
{
    Stdio,
    StreamableHttp
}

public enum McpServerStatus
{
    Disconnected,
    Connected,
    Faulted,
    Revoked,
    AuthRequired
}

public enum PluginStatus
{
    Disabled,
    Enabled,
    Faulted
}

public enum CloudConnectorLifecycleState
{
    Disconnected,
    ConsentPending,
    Active,
    ReconsentRequired,
    Revoked,
    Expired,
    Faulted
}

public enum ExternalCitationSourceKind
{
    McpStdio,
    McpHttp,
    Plugin,
    CloudConnector
}

public enum ConnectorWritebackStatus
{
    Staged,
    AwaitingApproval,
    Committed,
    ConflictPreserved,
    Denied,
    Failed
}

public sealed class ConnectorScopeConsentRequiredException : WorkspaceValidationException
{
    public const string DefaultErrorCode = "scope_consent_required";

    public ConnectorScopeConsentRequiredException(
        string message,
        IReadOnlyList<string> currentScopes,
        IReadOnlyList<string> requiredScopes,
        IReadOnlyList<string>? missingScopes = null,
        string? connectorId = null,
        Exception? innerException = null)
        : base(DefaultErrorCode, message, innerException)
    {
        ConnectorId = string.IsNullOrWhiteSpace(connectorId) ? null : connectorId.Trim();
        CurrentScopes = NormalizeScopeList(currentScopes);
        RequiredScopes = NormalizeScopeList(requiredScopes);
        MissingScopes = missingScopes is not null
            ? NormalizeScopeList(missingScopes)
            : ComputeMissingScopes(CurrentScopes, RequiredScopes);
    }

    public string? ConnectorId { get; }

    public IReadOnlyList<string> CurrentScopes { get; }

    public IReadOnlyList<string> RequiredScopes { get; }

    public IReadOnlyList<string> MissingScopes { get; }

    internal static IReadOnlyList<string> NormalizeScopeList(IEnumerable<string>? scopes)
    {
        if (scopes is null)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (string raw in scopes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            foreach (string token in raw.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string norm = token.ToLowerInvariant();
                if (seen.Add(norm))
                    result.Add(norm);
            }
        }

        return result;
    }

    internal static IReadOnlyList<string> ComputeMissingScopes(
        IReadOnlyList<string> currentScopes,
        IReadOnlyList<string> requiredScopes)
    {
        var currentSet = new HashSet<string>(currentScopes, StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (string req in requiredScopes)
        {
            if (!currentSet.Contains(req))
                missing.Add(req);
        }

        return missing;
    }
}

public sealed record ConnectorOAuthSecretBundle(
    [property: JsonPropertyName("accessToken")] string AccessToken,
    [property: JsonPropertyName("refreshToken")] string? RefreshToken = null,
    [property: JsonPropertyName("tokenType")] string TokenType = "Bearer",
    [property: JsonPropertyName("expiresUtcMs")] long? ExpiresUtcMs = null);

public interface IConnectorSecretStore
{
    bool HasSecret(string keyId);
    string? ReadSecret(string keyId);
    void SaveSecret(string keyId, string encodedSecret);
    void RemoveSecret(string keyId);
}

public sealed class DelegateConnectorSecretStore : IConnectorSecretStore
{
    private readonly Func<string, string?> _readSecret;
    private readonly Action<string, string> _saveSecret;
    private readonly Action<string> _removeSecret;
    private readonly Func<string, bool>? _hasSecret;

    public DelegateConnectorSecretStore(
        Func<string, string?>? readSecret = null,
        Action<string, string>? saveSecret = null,
        Action<string>? removeSecret = null,
        Func<string, bool>? hasSecret = null)
    {
        _readSecret = readSecret ?? (static _ => null);
        _saveSecret = saveSecret ?? (static (_, _) => { });
        _removeSecret = removeSecret ?? (static _ => { });
        _hasSecret = hasSecret;
    }

    public bool HasSecret(string keyId) =>
        _hasSecret is not null ? _hasSecret(keyId) : !string.IsNullOrEmpty(_readSecret(keyId));

    public string? ReadSecret(string keyId) => _readSecret(keyId);

    public void SaveSecret(string keyId, string encodedSecret) => _saveSecret(keyId, encodedSecret);

    public void RemoveSecret(string keyId) => _removeSecret(keyId);
}

public sealed class InMemoryConnectorSecretStore : IConnectorSecretStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);

    public bool HasSecret(string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        lock (_gate)
        {
            return _entries.TryGetValue(keyId, out string? v) && !string.IsNullOrEmpty(v);
        }
    }

    public string? ReadSecret(string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        lock (_gate)
        {
            return _entries.TryGetValue(keyId, out string? v) && !string.IsNullOrEmpty(v) ? v : null;
        }
    }

    public void SaveSecret(string keyId, string encodedSecret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        if (!ConnectorSecretCodec.IsCredentialStoreSafeAscii(encodedSecret))
        {
            throw new ArgumentException("Secret value must be printable ASCII ('!'..'~') without spaces or newlines and <= 1280 chars.", nameof(encodedSecret));
        }

        lock (_gate)
        {
            _entries[keyId] = encodedSecret;
        }
    }

    public void RemoveSecret(string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        lock (_gate)
        {
            _entries.Remove(keyId);
        }
    }
}

public static class ConnectorSecretCodec
{
    public const int MaxCredentialChars = 1280; // 5 * 512 / sizeof(char) in WindowsCredentialStore

    private static readonly JsonSerializerOptions CodecJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private sealed record BearerTokenEnvelope(
        [property: JsonPropertyName("bearerToken")] string BearerToken);

    public static string GetMcpAuthKeyId(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
            throw new WorkspaceValidationException("invalid_argument", "MCP server ID is required.");
        return $"mcp-auth:{serverId.Trim()}";
    }

    public static string GetConnectorOAuthKeyId(string connectorId)
    {
        if (string.IsNullOrWhiteSpace(connectorId))
            throw new WorkspaceValidationException("invalid_argument", "Connector ID is required.");
        return $"connector-oauth:{connectorId.Trim()}";
    }

    public static bool IsCredentialStoreSafeAscii(string? value) =>
        !string.IsNullOrEmpty(value) &&
        value.Length <= MaxCredentialChars &&
        value.All(static c => c is >= '!' and <= '~');

    public static bool IsStrictBase64Url(string? value) =>
        !string.IsNullOrEmpty(value) &&
        value.Length <= MaxCredentialChars &&
        value.All(static c =>
            (c >= 'A' && c <= 'Z') ||
            (c >= 'a' && c <= 'z') ||
            (c >= '0' && c <= '9') ||
            c == '-' ||
            c == '_');

    public static string ToBase64Url(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return "";

        string base64 = Convert.ToBase64String(bytes);
        return base64.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool TryFromBase64Url(string? base64Url, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(base64Url))
            return false;

        string trimmed = base64Url.Trim();
        foreach (char c in trimmed)
        {
            bool valid = (c >= 'A' && c <= 'Z') ||
                         (c >= 'a' && c <= 'z') ||
                         (c >= '0' && c <= '9') ||
                         c == '-' ||
                         c == '_';
            if (!valid)
                return false;
        }

        string padded = trimmed.Replace('-', '+').Replace('_', '/');
        int mod = padded.Length % 4;
        if (mod == 1)
            return false;
        if (mod == 2)
            padded += "==";
        else if (mod == 3)
            padded += "=";

        try
        {
            bytes = Convert.FromBase64String(padded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static byte[] FromBase64Url(string base64Url)
    {
        if (!TryFromBase64Url(base64Url, out byte[] bytes))
            throw new WorkspaceValidationException("invalid_secret_encoding", "Stored secret is not valid Base64Url.");
        return bytes;
    }

    public static string EncodeBearerToken(string bearerToken)
    {
        if (string.IsNullOrWhiteSpace(bearerToken))
            throw new WorkspaceValidationException("invalid_argument", "Bearer token must not be empty.");

        string trimmed = bearerToken.Trim();
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(new BearerTokenEnvelope(trimmed), CodecJsonOptions);
        try
        {
            string encoded = ToBase64Url(jsonBytes);
            if (!IsCredentialStoreSafeAscii(encoded))
            {
                throw new WorkspaceValidationException(
                    "secret_too_large",
                    $"Encoded bearer token exceeds the {MaxCredentialChars}-character credential vault limit.");
            }

            return encoded;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(jsonBytes);
        }
    }

    public static string? DecodeBearerToken(string? storedSecret)
    {
        if (string.IsNullOrWhiteSpace(storedSecret))
            return null;

        string trimmed = storedSecret.Trim();
        if (TryFromBase64Url(trimmed, out byte[] decodedBytes))
        {
            try
            {
                var envelope = JsonSerializer.Deserialize<BearerTokenEnvelope>(decodedBytes, CodecJsonOptions);
                if (envelope is not null && !string.IsNullOrWhiteSpace(envelope.BearerToken))
                    return envelope.BearerToken;
            }
            catch (JsonException)
            {
                // Fall through to raw printable ASCII compatibility path.
            }
            finally
            {
                CryptographicOperations.ZeroMemory(decodedBytes);
            }
        }

        return IsCredentialStoreSafeAscii(trimmed) ? trimmed : null;
    }

    public static string EncodeOAuthBundle(ConnectorOAuthSecretBundle bundle)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        if (string.IsNullOrWhiteSpace(bundle.AccessToken))
            throw new WorkspaceValidationException("invalid_argument", "OAuth access token is required.");

        var normalized = bundle with
        {
            AccessToken = bundle.AccessToken.Trim(),
            RefreshToken = string.IsNullOrWhiteSpace(bundle.RefreshToken) ? null : bundle.RefreshToken.Trim(),
            TokenType = string.IsNullOrWhiteSpace(bundle.TokenType) ? "Bearer" : bundle.TokenType.Trim()
        };

        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(normalized, CodecJsonOptions);
        try
        {
            string encoded = ToBase64Url(jsonBytes);
            if (!IsStrictBase64Url(encoded))
            {
                throw new WorkspaceValidationException(
                    "secret_too_large",
                    $"Encoded OAuth token bundle exceeds the {MaxCredentialChars}-character credential vault limit.");
            }

            return encoded;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(jsonBytes);
        }
    }

    public static bool TryDecodeOAuthBundle(string? storedSecret, out ConnectorOAuthSecretBundle? bundle)
    {
        bundle = null;
        if (string.IsNullOrWhiteSpace(storedSecret))
            return false;

        if (!TryFromBase64Url(storedSecret.Trim(), out byte[] decodedBytes))
            return false;

        try
        {
            var parsed = JsonSerializer.Deserialize<ConnectorOAuthSecretBundle>(decodedBytes, CodecJsonOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.AccessToken))
                return false;

            bundle = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decodedBytes);
        }
    }

    public static ConnectorOAuthSecretBundle? DecodeOAuthBundle(string? storedSecret) =>
        TryDecodeOAuthBundle(storedSecret, out var bundle) ? bundle : null;
}

// ==================== Persistent SQLite Records ====================

public sealed record McpServerRecord(
    string Id,
    string DisplayName,
    McpTransportKind TransportKind,
    string? Command,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    string? EndpointUrl,
    string? EndpointOrigin,
    string RequestedProtocolVersion,
    string? NegotiatedProtocolVersion,
    string? ServerName,
    string? ServerVersion,
    string CapabilitiesJson,
    McpServerStatus Status,
    int? LastPid,
    string? LastErrorCode,
    string? LastErrorMessage,
    long CredentialRevision,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record ProjectMcpBindingRecord(
    string ProjectId,
    string ServerId,
    bool IsEnabled,
    long UpdatedUtc);

public sealed record PluginRegistrationRecord(
    string Id,
    string ManifestPath,
    string SchemaVersion,
    string DisplayName,
    string Version,
    string Description,
    string PublisherName,
    string PublisherDomain,
    bool PublisherVerified,
    string PublisherContact,
    string EntryKind,
    string EntryTarget,
    IReadOnlyList<string> RequestedCapabilities,
    string ManifestJson,
    string ManifestSha256,
    PluginStatus Status,
    int? LastHostPid,
    string? LastErrorCode,
    string? LastErrorMessage,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record ProjectPluginBindingRecord(
    string ProjectId,
    string PluginId,
    bool IsEnabled,
    IReadOnlyList<string> ApprovedCapabilities,
    long UpdatedUtc);

public sealed record CloudConnectorRecord(
    string Id,
    string ProviderKind,
    string DisplayName,
    string EndpointBaseUrl,
    string EndpointOrigin,
    string AuthorizationEndpoint,
    string TokenEndpoint,
    string? RevocationEndpoint,
    string ClientId,
    IReadOnlyList<string> GrantedScopes,
    string? AccountLabel,
    CloudConnectorLifecycleState LifecycleState,
    long CredentialRevision,
    string? LastErrorCode,
    string? LastErrorMessage,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record ProjectConnectorBindingRecord(
    string ProjectId,
    string ConnectorId,
    bool IsEnabled,
    long UpdatedUtc);

public sealed record ExternalCitationRecord(
    string Id,
    string ProjectId,
    string? ThreadId,
    string? TurnId,
    string? TaskId,
    ExternalCitationSourceKind SourceKind,
    string ProviderId,
    string ProviderLabel,
    string ResourceUri,
    string? RemoteItemId,
    string Title,
    string MediaType,
    string? RemoteRevisionId,
    string ContentSha256,
    long ByteLength,
    string CachedBlobRelPath,
    string Excerpt,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record ConnectorWritebackRecord(
    string Id,
    string ProjectId,
    string ConnectorId,
    string? CitationId,
    string? TaskId,
    string? StepId,
    string? ApprovalId,
    string? GrantId,
    string RemoteItemId,
    string ResourceUri,
    string Title,
    string BaseRevisionId,
    string BaseSha256,
    string ProposedSha256,
    string ProposedBlobRelPath,
    ConnectorWritebackStatus Status,
    string? ResultingRevisionId,
    string? ConflictRemoteRevisionId,
    string? ConflictRemoteSha256,
    string? ConflictRemoteBlobRelPath,
    string? ConflictCopyUri,
    string? ConflictArtifactId,
    string DiffText,
    string Summary,
    long CreatedUtc,
    long UpdatedUtc);

// ==================== Discovery, OAuth & Cloud File DTOs ====================

public sealed record DiscoveredMcpPromptArgument(
    string Name,
    string? Description,
    bool Required);

public sealed record DiscoveredMcpTool(
    string SourceKind,
    string ProviderId,
    string ProviderLabel,
    string Name,
    string Description,
    JsonElement InputSchema,
    string? NegotiatedProtocolVersion = null);

public sealed record DiscoveredMcpResource(
    string SourceKind,
    string ProviderId,
    string ProviderLabel,
    string Uri,
    string Name,
    string Title,
    string? Description,
    string MediaType,
    string? Revision = null);

public sealed record DiscoveredMcpPrompt(
    string SourceKind,
    string ProviderId,
    string ProviderLabel,
    string Name,
    string Description,
    IReadOnlyList<DiscoveredMcpPromptArgument> Arguments);

public sealed record ProjectMcpCatalog(
    string ProjectId,
    IReadOnlyList<DiscoveredMcpTool> Tools,
    IReadOnlyList<DiscoveredMcpResource> Resources,
    IReadOnlyList<DiscoveredMcpPrompt> Prompts,
    IReadOnlyList<McpServerRecord>? EnabledServers = null,
    IReadOnlyList<PluginRegistrationRecord>? EnabledPlugins = null);

public sealed record PendingOAuthSession(
    string SessionId,
    string ConnectorId,
    IReadOnlyList<string> RequestedScopes,
    string State,
    string CodeVerifier,
    string CodeChallenge,
    string RedirectUri,
    string AuthorizationUrl,
    long CreatedUtcMs,
    CloudConnectorLifecycleState PreviousLifecycleState,
    IReadOnlyList<string> PreviousGrantedScopes,
    long BaseCredentialRevision = 0);

public sealed record CloudFileSummary(
    string FileId,
    string Name,
    string MediaType,
    long ByteLength,
    string RevisionId,
    long UpdatedUtcMs,
    string? Path = null);

public sealed record CloudFileReadResult(
    CloudFileSummary File,
    byte[] ContentBytes,
    string TextPreview,
    ExternalCitationRecord Citation);

public sealed record ConnectorWritebackResult(
    string Status,
    ConnectorWritebackRecord Record,
    bool ConflictDetected,
    bool RemoteVersionPreserved,
    bool LocalVersionPreserved,
    ExternalCitationRecord? UpdatedCitation = null,
    ArtifactRecord? ConflictArtifact = null,
    WorkApprovalRecord? PendingApproval = null,
    string? GrantId = null);

// ==================== Formatters ====================

public static class ConnectorFormatters
{
    public static string FormatMcpTransportKind(McpTransportKind kind) => kind switch
    {
        McpTransportKind.Stdio => "stdio",
        McpTransportKind.StreamableHttp => "streamable_http",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static McpTransportKind ParseMcpTransportKind(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "MCP transport kind is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "stdio" or "localstdio" => McpTransportKind.Stdio,
            "streamablehttp" or "http" or "https" or "sse" => McpTransportKind.StreamableHttp,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported MCP transport kind '{raw}'.")
        };
    }

    public static string FormatMcpServerStatus(McpServerStatus status) => status switch
    {
        McpServerStatus.Disconnected => "disconnected",
        McpServerStatus.Connected => "connected",
        McpServerStatus.Faulted => "faulted",
        McpServerStatus.Revoked => "revoked",
        McpServerStatus.AuthRequired => "auth_required",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static McpServerStatus ParseMcpServerStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "MCP server status is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "disconnected" => McpServerStatus.Disconnected,
            "connected" => McpServerStatus.Connected,
            "faulted" => McpServerStatus.Faulted,
            "revoked" => McpServerStatus.Revoked,
            "authrequired" => McpServerStatus.AuthRequired,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported MCP server status '{raw}'.")
        };
    }

    public static string FormatPluginStatus(PluginStatus status) => status switch
    {
        PluginStatus.Disabled => "disabled",
        PluginStatus.Enabled => "enabled",
        PluginStatus.Faulted => "faulted",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static PluginStatus ParsePluginStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Plugin status is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "disabled" => PluginStatus.Disabled,
            "enabled" => PluginStatus.Enabled,
            "faulted" => PluginStatus.Faulted,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported plugin status '{raw}'.")
        };
    }

    public static string FormatConnectorLifecycleState(CloudConnectorLifecycleState state) => state switch
    {
        CloudConnectorLifecycleState.Disconnected => "disconnected",
        CloudConnectorLifecycleState.ConsentPending => "consent_pending",
        CloudConnectorLifecycleState.Active => "active",
        CloudConnectorLifecycleState.ReconsentRequired => "reconsent_required",
        CloudConnectorLifecycleState.Revoked => "revoked",
        CloudConnectorLifecycleState.Expired => "expired",
        CloudConnectorLifecycleState.Faulted => "faulted",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    public static CloudConnectorLifecycleState ParseConnectorLifecycleState(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Connector lifecycle state is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "disconnected" => CloudConnectorLifecycleState.Disconnected,
            "consentpending" => CloudConnectorLifecycleState.ConsentPending,
            "active" => CloudConnectorLifecycleState.Active,
            "reconsentrequired" => CloudConnectorLifecycleState.ReconsentRequired,
            "revoked" => CloudConnectorLifecycleState.Revoked,
            "expired" => CloudConnectorLifecycleState.Expired,
            "faulted" => CloudConnectorLifecycleState.Faulted,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported connector lifecycle state '{raw}'.")
        };
    }

    public static string FormatCitationSourceKind(ExternalCitationSourceKind kind) => kind switch
    {
        ExternalCitationSourceKind.McpStdio => "mcp_stdio",
        ExternalCitationSourceKind.McpHttp => "mcp_http",
        ExternalCitationSourceKind.Plugin => "plugin",
        ExternalCitationSourceKind.CloudConnector => "cloud_connector",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static ExternalCitationSourceKind ParseCitationSourceKind(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "External citation source kind is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "mcpstdio" => ExternalCitationSourceKind.McpStdio,
            "mcphttp" => ExternalCitationSourceKind.McpHttp,
            "plugin" => ExternalCitationSourceKind.Plugin,
            "cloudconnector" or "cloud" => ExternalCitationSourceKind.CloudConnector,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported external citation source kind '{raw}'.")
        };
    }

    public static string FormatWritebackStatus(ConnectorWritebackStatus status) => status switch
    {
        ConnectorWritebackStatus.Staged => "staged",
        ConnectorWritebackStatus.AwaitingApproval => "awaiting_approval",
        ConnectorWritebackStatus.Committed => "committed",
        ConnectorWritebackStatus.ConflictPreserved => "conflict_preserved",
        ConnectorWritebackStatus.Denied => "denied",
        ConnectorWritebackStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static ConnectorWritebackStatus ParseWritebackStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Connector writeback status is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "staged" => ConnectorWritebackStatus.Staged,
            "awaitingapproval" => ConnectorWritebackStatus.AwaitingApproval,
            "committed" => ConnectorWritebackStatus.Committed,
            "conflictpreserved" => ConnectorWritebackStatus.ConflictPreserved,
            "denied" => ConnectorWritebackStatus.Denied,
            "failed" => ConnectorWritebackStatus.Failed,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported connector writeback status '{raw}'.")
        };
    }

    public static string SanitizeSlug(string? raw, string fallback = "item")
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        string trimmed = raw.Trim();
        var sb = new StringBuilder(trimmed.Length);
        foreach (char c in trimmed)
        {
            if ((c >= 'a' && c <= 'z') ||
                (c >= 'A' && c <= 'Z') ||
                (c >= '0' && c <= '9') ||
                c == '-' ||
                c == '_' ||
                c == '.')
            {
                sb.Append(c);
            }
            else
            {
                sb.Append('_');
            }
        }

        string candidate = sb.ToString().Trim('.', '_');
        if (candidate.Length == 0 || candidate is "." or "..")
        {
            string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed)))[..12];
            return $"{fallback}_{hash}";
        }

        if (candidate.Length > 80)
        {
            string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(trimmed)))[..12];
            candidate = $"{candidate[..64]}_{hash}";
        }

        return candidate;
    }

    public static string BuildCollisionFreeGrantSegment(string raw, string fallback = "item")
    {
        string exact = raw ?? "";
        string hash12 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(exact)))[..12];

        var sb = new StringBuilder(Math.Min(exact.Length, 40));
        foreach (char c in exact.Trim())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')
            {
                sb.Append(c);
            }
            else if (c is >= 'A' and <= 'Z')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append('_');
            }

            if (sb.Length >= 40)
                break;
        }

        string safeLowerPrefix = sb.ToString().Trim('_', '-');
        if (safeLowerPrefix.Length == 0)
        {
            string cleanFallback = string.IsNullOrWhiteSpace(fallback) ? "item" : fallback.Trim().ToLowerInvariant();
            var fb = new StringBuilder(cleanFallback.Length);
            foreach (char c in cleanFallback)
            {
                if (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')
                    fb.Append(c);
            }

            safeLowerPrefix = fb.Length > 0 ? fb.ToString() : "item";
        }

        return $"{safeLowerPrefix}-{hash12}";
    }

    public static string SanitizeToolIdentifier(string prefix, string providerId, string toolName)
    {
        static string CleanPart(string s, int maxLen)
        {
            var sb = new StringBuilder(Math.Min(s.Length, maxLen));
            foreach (char c in s)
            {
                if ((c >= 'a' && c <= 'z') ||
                    (c >= 'A' && c <= 'Z') ||
                    (c >= '0' && c <= '9') ||
                    c == '_' ||
                    c == '-')
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append('_');
                }

                if (sb.Length >= maxLen)
                    break;
            }

            string res = sb.ToString().Trim('_');
            return res.Length == 0 ? "x" : res;
        }

        string p = CleanPart(prefix, 8);
        string prov = CleanPart(providerId, 20);
        string tool = CleanPart(toolName, 30);
        string combined = $"{p}__{prov}__{tool}";
        return combined.Length <= 64 ? combined : combined[..64];
    }

    public static string BuildExcerpt(ReadOnlySpan<byte> bytes, int maxChars = 280)
    {
        if (bytes.IsEmpty)
            return "";

        if (!WorkDiffEngine.TryDecodeDiffText(bytes, out string text) || string.IsNullOrWhiteSpace(text))
            return string.Create(CultureInfo.InvariantCulture, $"Binary resource ({bytes.Length} bytes)");

        string collapsed = string.Join(' ', text
            .Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (collapsed.Length <= maxChars)
            return collapsed;

        return string.Concat(collapsed.AsSpan(0, Math.Max(1, maxChars - 1)), "…");
    }
}

// ==================== Executable Resolution & OS Job Object Containment ====================

public static class PluginHostExecutableResolver
{
    public static (string FileName, IReadOnlyList<string> Arguments, string? DotnetRoot) ResolvePluginHostCommand(
        string? executableOverride = null,
        IReadOnlyList<string>? extraArguments = null)
    {
        return ResolveCommandCore(
            modeFlag: "--plugin-host",
            includeFlagForDedicatedExe: true,
            executableOverride: executableOverride,
            extraArguments: extraArguments);
    }

    public static (string FileName, IReadOnlyList<string> Arguments, string? DotnetRoot) ResolveMcpFixtureServerCommand(
        string? negotiateVersion = null,
        string? traceFilePath = null,
        string? executableOverride = null)
    {
        var extra = new List<string>();
        if (!string.IsNullOrWhiteSpace(negotiateVersion))
        {
            extra.Add("--negotiate-version");
            extra.Add(negotiateVersion.Trim());
        }

        if (!string.IsNullOrWhiteSpace(traceFilePath))
        {
            extra.Add("--trace-file");
            extra.Add(traceFilePath.Trim());
        }

        return ResolveCommandCore(
            modeFlag: "--mcp-fixture-server",
            includeFlagForDedicatedExe: true,
            executableOverride: executableOverride,
            extraArguments: extra);
    }

    private static (string FileName, IReadOnlyList<string> Arguments, string? DotnetRoot) ResolveCommandCore(
        string modeFlag,
        bool includeFlagForDedicatedExe,
        string? executableOverride,
        IReadOnlyList<string>? extraArguments)
    {
        string? dotnetRoot = ResolveDotnetRoot();
        string dotnetExe = ResolveDotnetExecutable(dotnetRoot);

        static IReadOnlyList<string> BuildArgs(IEnumerable<string> prefix, IReadOnlyList<string>? tail)
        {
            var list = new List<string>(prefix);
            if (tail is not null)
            {
                foreach (string item in tail)
                {
                    if (!string.IsNullOrEmpty(item))
                        list.Add(item);
                }
            }

            return list;
        }

        if (!string.IsNullOrWhiteSpace(executableOverride))
        {
            return (executableOverride.Trim(), BuildArgs([], extraArguments), dotnetRoot);
        }

        string baseDir = AppContext.BaseDirectory;
        string hostExeName = OperatingSystem.IsWindows() ? "Kittex.PluginHost.exe" : "Kittex.PluginHost";
        string localExe = Path.Combine(baseDir, hostExeName);
        if (File.Exists(localExe) && CanLaunchLocalPluginHostApphost(baseDir))
        {
            return (
                localExe,
                BuildArgs(includeFlagForDedicatedExe ? [modeFlag] : [], extraArguments),
                dotnetRoot);
        }

        string localDll = Path.Combine(baseDir, "Kittex.PluginHost.dll");
        if (File.Exists(localDll) && !IsSelfContainedAppDirectory(baseDir))
        {
            return (
                dotnetExe,
                BuildArgs(["exec", localDll, modeFlag], extraArguments),
                dotnetRoot);
        }

        string? repoRoot = TryFindRepoRoot(baseDir) ?? TryFindRepoRoot(Environment.CurrentDirectory);
        if (repoRoot is not null)
        {
            foreach (string cfg in new[] { "Release", "Debug" })
            {
                string candidateExe = Path.Combine(repoRoot, "src", "Kittex.PluginHost", "bin", cfg, "net10.0", hostExeName);
                if (File.Exists(candidateExe))
                {
                    return (
                        candidateExe,
                        BuildArgs(includeFlagForDedicatedExe ? [modeFlag] : [], extraArguments),
                        dotnetRoot);
                }

                string candidateDll = Path.Combine(repoRoot, "src", "Kittex.PluginHost", "bin", cfg, "net10.0", "Kittex.PluginHost.dll");
                if (File.Exists(candidateDll))
                {
                    return (
                        dotnetExe,
                        BuildArgs(["exec", candidateDll, modeFlag], extraArguments),
                        dotnetRoot);
                }
            }
        }

        string desktopExeName = OperatingSystem.IsWindows() ? "Kittex.exe" : "Kittex";
        string localDesktopExe = Path.Combine(baseDir, desktopExeName);
        if (File.Exists(localDesktopExe))
        {
            return (
                localDesktopExe,
                BuildArgs([modeFlag], extraArguments),
                dotnetRoot);
        }

        throw new WorkspaceValidationException(
            "plugin_host_not_found",
            $"Could not locate '{hostExeName}' in '{baseDir}' or repository build outputs.");
    }

    public static void ConfigureDotnetEnvironment(ProcessStartInfo psi, string? dotnetRoot = null)
    {
        ArgumentNullException.ThrowIfNull(psi);
        string? effectiveRoot = string.IsNullOrWhiteSpace(dotnetRoot) ? ResolveDotnetRoot() : dotnetRoot;
        if (!string.IsNullOrWhiteSpace(effectiveRoot))
        {
            psi.Environment["DOTNET_ROOT"] = effectiveRoot;
            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            psi.Environment["PATH"] = string.IsNullOrEmpty(currentPath)
                ? effectiveRoot
                : $"{effectiveRoot}{Path.PathSeparator}{currentPath}";
        }

        psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        psi.Environment["DOTNET_NOLOGO"] = "1";
    }

    public static string? ResolveDotnetRoot()
    {
        string exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        string? existingEnv = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(existingEnv) && File.Exists(Path.Combine(existingEnv, exeName)))
            return Path.GetFullPath(existingEnv);

        string? repoRoot = TryFindRepoRoot(AppContext.BaseDirectory) ?? TryFindRepoRoot(Environment.CurrentDirectory);
        if (repoRoot is not null)
        {
            string repoDotnet = Path.Combine(repoRoot, ".dotnet");
            if (File.Exists(Path.Combine(repoDotnet, exeName)))
                return repoDotnet;
        }

        try
        {
            var dir = new DirectoryInfo(RuntimeEnvironment.GetRuntimeDirectory());
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, exeName)))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        catch
        {
        }

        return null;
    }

    public static string ResolveDotnetExecutable(string? dotnetRoot)
    {
        string exeName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            string candidate = Path.Combine(dotnetRoot, exeName);
            if (File.Exists(candidate))
                return candidate;
        }

        return exeName;
    }

    private static bool IsSelfContainedAppDirectory(string baseDir)
    {
        string hostFxr = OperatingSystem.IsWindows() ? "hostfxr.dll" : (OperatingSystem.IsMacOS() ? "libhostfxr.dylib" : "libhostfxr.so");
        return File.Exists(Path.Combine(baseDir, hostFxr)) && !Directory.Exists(Path.Combine(baseDir, "shared"));
    }

    private static bool CanLaunchLocalPluginHostApphost(string baseDir)
    {
        if (!IsSelfContainedAppDirectory(baseDir))
            return true;

        string runtimeConfigPath = Path.Combine(baseDir, "Kittex.PluginHost.runtimeconfig.json");
        if (!File.Exists(runtimeConfigPath))
            return false;

        try
        {
            string json = File.ReadAllText(runtimeConfigPath);
            return json.Contains("\"includedFrameworks\"", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    internal static string? TryFindRepoRoot(string startDir)
    {
        try
        {
            var dir = new DirectoryInfo(startDir);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Kittex.slnx")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }
        catch
        {
        }

        return null;
    }
}

public static class ConnectorProcessContainment
{
    public const long DefaultMaxMemoryBytes = 256L * 1024 * 1024;

    public static IntPtr TryAssignJobObject(Process process, long maxMemoryBytes = DefaultMaxMemoryBytes)
    {
        ArgumentNullException.ThrowIfNull(process);
        if (!OperatingSystem.IsWindows())
            return IntPtr.Zero;

        return WindowsJobNative.TryAssignProcessMemoryJob(process, maxMemoryBytes);
    }

    public static void CloseJobObject(IntPtr jobHandle)
    {
        if (OperatingSystem.IsWindows() && jobHandle != IntPtr.Zero)
        {
            WindowsJobNative.CloseJobHandle(jobHandle);
        }
    }

    public static void KillProcessTreeBestEffort(Process? process)
    {
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) { }
        catch { }
    }

    public static bool IsOsProcessAlive(int pid)
    {
        if (pid <= 0)
            return false;

        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static class WindowsJobNative
    {
        private const uint JobObjectLimitProcessMemory = 0x00000100;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const int JobObjectExtendedLimitInformationClass = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            IntPtr hJob,
            int infoType,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        public static IntPtr TryAssignProcessMemoryJob(Process process, long maxMemoryBytes)
        {
            IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
                return IntPtr.Zero;

            try
            {
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
                {
                    BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
                    {
                        LimitFlags = JobObjectLimitProcessMemory | JobObjectLimitKillOnJobClose
                    },
                    ProcessMemoryLimit = (nuint)Math.Max(64L * 1024 * 1024, maxMemoryBytes)
                };

                if (!SetInformationJobObject(
                        job,
                        JobObjectExtendedLimitInformationClass,
                        ref info,
                        (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()) ||
                    !AssignProcessToJobObject(job, process.Handle))
                {
                    CloseHandle(job);
                    return IntPtr.Zero;
                }

                return job;
            }
            catch
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
        }

        public static void CloseJobHandle(IntPtr jobHandle)
        {
            if (jobHandle != IntPtr.Zero)
            {
                try { _ = CloseHandle(jobHandle); } catch { }
            }
        }
    }
}
