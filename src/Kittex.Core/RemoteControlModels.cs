using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Kittex.Core.Checks")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Kittex.E2E.Checks")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Kittex")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Kittex.Desktop")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("KittexSetup")]

namespace Kittex.Core;

public enum RemoteCapabilityCeiling
{
    ChatOnly = 0,
    WorkspaceWork = 1,
    FullHostControl = 2
}

public enum RemoteApprovalPolicy
{
    RemoteOrHost = 0,
    RequireHostApproval = 1
}

public enum RemoteServerLifecycleState
{
    Stopped = 0,
    Starting = 1,
    Listening = 2,
    PortInUse = 3,
    Faulted = 4
}

public enum RemoteSessionMode
{
    Chat = 0,
    Work = 1
}

public static class RemoteControlFormatters
{
    public static string FormatCapabilityCeiling(RemoteCapabilityCeiling ceiling) => ceiling switch
    {
        RemoteCapabilityCeiling.ChatOnly => "chat_only",
        RemoteCapabilityCeiling.WorkspaceWork => "workspace_work",
        RemoteCapabilityCeiling.FullHostControl => "full_host_control",
        _ => throw new ArgumentOutOfRangeException(nameof(ceiling))
    };

    public static string FormatCapabilityCeilingDisplay(RemoteCapabilityCeiling ceiling) => ceiling switch
    {
        RemoteCapabilityCeiling.ChatOnly => "Chat only",
        RemoteCapabilityCeiling.WorkspaceWork => "Workspace Work",
        RemoteCapabilityCeiling.FullHostControl => "Full Host Control",
        _ => "Workspace Work"
    };

    public static RemoteCapabilityCeiling ParseCapabilityCeiling(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Remote capability ceiling is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "chatonly" or "chat" => RemoteCapabilityCeiling.ChatOnly,
            "workspacework" or "workspace" or "work" => RemoteCapabilityCeiling.WorkspaceWork,
            "fullhostcontrol" or "fullhost" or "full" or "hostcontrol" => RemoteCapabilityCeiling.FullHostControl,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported remote capability ceiling '{raw}'.")
        };
    }

    public static string FormatApprovalPolicy(RemoteApprovalPolicy policy) => policy switch
    {
        RemoteApprovalPolicy.RemoteOrHost => "remote_or_host",
        RemoteApprovalPolicy.RequireHostApproval => "require_host_approval",
        _ => throw new ArgumentOutOfRangeException(nameof(policy))
    };

    public static string FormatApprovalPolicyDisplay(RemoteApprovalPolicy policy) => policy switch
    {
        RemoteApprovalPolicy.RemoteOrHost => "Remote or Host can approve",
        RemoteApprovalPolicy.RequireHostApproval => "Require Host approval",
        _ => "Remote or Host can approve"
    };

    public static RemoteApprovalPolicy ParseApprovalPolicy(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Remote approval policy is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "remoteorhost" or "remoteorhostcanapprove" or "both" or "either" => RemoteApprovalPolicy.RemoteOrHost,
            "requirehostapproval" or "hostonly" or "host" => RemoteApprovalPolicy.RequireHostApproval,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported remote approval policy '{raw}'.")
        };
    }

    public static string FormatServerLifecycleState(RemoteServerLifecycleState state) => state switch
    {
        RemoteServerLifecycleState.Stopped => "stopped",
        RemoteServerLifecycleState.Starting => "starting",
        RemoteServerLifecycleState.Listening => "listening",
        RemoteServerLifecycleState.PortInUse => "port_in_use",
        RemoteServerLifecycleState.Faulted => "faulted",
        _ => throw new ArgumentOutOfRangeException(nameof(state))
    };

    public static RemoteServerLifecycleState ParseServerLifecycleState(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return RemoteServerLifecycleState.Stopped;

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "stopped" => RemoteServerLifecycleState.Stopped,
            "starting" => RemoteServerLifecycleState.Starting,
            "listening" => RemoteServerLifecycleState.Listening,
            "portinuse" => RemoteServerLifecycleState.PortInUse,
            "faulted" => RemoteServerLifecycleState.Faulted,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported remote server state '{raw}'.")
        };
    }

    public static string FormatSessionMode(RemoteSessionMode mode) => mode switch
    {
        RemoteSessionMode.Chat => "chat",
        RemoteSessionMode.Work => "work",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static RemoteSessionMode ParseSessionMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return RemoteSessionMode.Chat;

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "chat" => RemoteSessionMode.Chat,
            "work" => RemoteSessionMode.Work,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported remote session mode '{raw}'.")
        };
    }
}

public sealed record RemoteControlSettingsRecord(
    int Port,
    string AuthorizedPeerIp,
    RemoteCapabilityCeiling CapabilityCeiling,
    RemoteApprovalPolicy ApprovalPolicy,
    bool AutoShareProjects,
    IReadOnlyList<string> SharedProjectIds,
    string TokenSha256Hex,
    string TokenHint,
    long TokenRevision,
    string CertificateFingerprintSha256,
    string CertificateSubject,
    long CertificateNotBeforeUtcMs,
    long CertificateNotAfterUtcMs,
    long CertificateRevision,
    long UpdatedUtcMs);

public sealed record RemoteAuditEventRecord(
    string Id,
    string EventKind,
    string PeerIp,
    string Summary,
    string? DetailsJson,
    long CreatedUtcMs);

public sealed record RemotePairingBundle(
    string HostAddressHint,
    int Port,
    string AuthorizedPeerIp,
    string CertificateFingerprint,
    string BearerToken,
    long TokenRevision,
    long CertificateRevision,
    string UbuntuPairCommand);

public sealed record RemoteServerStatusSnapshot(
    RemoteServerLifecycleState State,
    int ConfiguredPort,
    int? BoundPort,
    string AuthorizedPeerIp,
    string TlsProtocolSummary,
    string CertificateFingerprint,
    long CertificateNotAfterUtcMs,
    string TokenHint,
    long TokenRevision,
    RemoteCapabilityCeiling CapabilityCeiling,
    RemoteApprovalPolicy ApprovalPolicy,
    bool AutoShareProjects,
    IReadOnlyList<string> SharedProjectIds,
    int ActiveSseConnections,
    string StatusMessage,
    long UpdatedUtcMs);

public sealed record RemoteThreadSummaryDto(
    string Id,
    string Title,
    string Mode,
    string? ProjectId,
    string? ProjectName,
    string? ConnectionId,
    string? Model,
    string LiveStatus,
    string? LatestTaskId,
    int PendingApprovalCount,
    long UpdatedUtcMs);

public sealed record RemoteLiveEvent(
    string EventName,
    string? ThreadId,
    string? TaskId,
    object Payload,
    long TimestampUtcMs);

public sealed record RemoteConnectionSummaryDto(
    string Id,
    string DisplayName,
    string Provider,
    string Model,
    string ThinkingEffort,
    string AccessKind,
    bool IsReady,
    string? AccountLabel = null,
    string? DestinationLabel = null,
    IReadOnlyList<string>? AvailableModels = null,
    IReadOnlyList<string>? SupportedThinkingEfforts = null,
    IReadOnlyDictionary<string, IReadOnlyList<string>>? ModelThinkingEfforts = null);

public sealed record RemoteProjectSummaryDto(
    string Id,
    string Name,
    bool HasRootPath,
    string? RootName,
    long UpdatedUtcMs);

public sealed record RemoteThreadDetail(
    RemoteThreadSummaryDto Thread,
    IReadOnlyList<ChatTurn> Turns,
    WorkTask? Task,
    IReadOnlyList<WorkActivityItemRecord> Activities,
    IReadOnlyList<WorkApprovalRecord> PendingApprovals,
    IReadOnlyList<ConversationArtifactCard> Artifacts);

public sealed record RemoteChatStreamRequest(
    string Prompt,
    string? ConnectionId = null,
    string? Model = null,
    string? ThinkingEffort = null,
    string? ProjectId = null,
    string? TargetArtifactId = null);

public sealed record RemoteWorkStreamRequest(
    string? Prompt,
    string? ProjectId = null,
    string? TaskId = null,
    string? ConnectionId = null,
    string? Model = null,
    string? ThinkingEffort = null,
    string? Policy = null,
    bool ApprovePlan = false,
    bool Resume = false,
    bool? WaitForLiveApproval = true);

public sealed record RemoteSseEvent(
    string EventName,
    string DataJson);

public sealed record RemoteApprovalResolutionResult(
    WorkApprovalRecord Approval,
    string NormalizedDecision,
    string? GrantId,
    string ResolvedBy);

// ==================== DPAPI & Secret Store ====================

public interface IRemoteSecretStore
{
    bool HasSecret(string keyId);
    string? ReadSecret(string keyId);
    void SaveSecret(string keyId, string value);
    void RemoveSecret(string keyId);
}

internal static class RemoteDpapiHelper
{
    private const uint CryptProtectUiForbidden = 0x1;
    private static readonly byte[] NonWindowsFallbackMagic = "KTXAES01"u8.ToArray();

    public static byte[] Protect(ReadOnlySpan<byte> plaintext, string description)
    {
        if (OperatingSystem.IsWindows())
        {
            return ProtectWindows(plaintext, description);
        }

        return ProtectAesFallback(plaintext, description);
    }

    public static byte[] Unprotect(ReadOnlySpan<byte> ciphertext, string description)
    {
        if (OperatingSystem.IsWindows())
        {
            return UnprotectWindows(ciphertext);
        }

        return UnprotectAesFallback(ciphertext, description);
    }

    public static void WriteProtectedFileAtomically(string targetPath, ReadOnlySpan<byte> plaintext, string description)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        byte[] encrypted = Protect(plaintext, description);
        string fullPath = Path.GetFullPath(targetPath);
        string directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException($"Invalid secret file path '{targetPath}'.");
        Directory.CreateDirectory(directory);

        string fileName = Path.GetFileName(fullPath);
        string stagingPath = Path.Combine(directory, $"{fileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(stagingPath, encrypted);
            File.Move(stagingPath, fullPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(stagingPath))
                    File.Delete(stagingPath);
            }
            catch (IOException)
            {
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWindows(ReadOnlySpan<byte> plaintext, string description)
    {
        int allocLength = Math.Max(1, plaintext.Length);
        nint inPtr = Marshal.AllocHGlobal(allocLength);
        try
        {
            if (!plaintext.IsEmpty)
            {
                byte[] temp = plaintext.ToArray();
                try
                {
                    Marshal.Copy(temp, 0, inPtr, temp.Length);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(temp);
                }
            }
            else
            {
                Marshal.WriteByte(inPtr, 0);
            }

            var inBlob = new DataBlob
            {
                cbData = (uint)plaintext.Length,
                pbData = inPtr
            };

            if (!CryptProtectData(
                    ref inBlob,
                    description,
                    nint.Zero,
                    nint.Zero,
                    nint.Zero,
                    CryptProtectUiForbidden,
                    out var outBlob))
            {
                int error = Marshal.GetLastPInvokeError();
                throw new CryptographicException($"Windows DPAPI CryptProtectData failed (error {error}).");
            }

            try
            {
                byte[] cipher = new byte[outBlob.cbData];
                if (outBlob.cbData > 0 && outBlob.pbData != nint.Zero)
                    Marshal.Copy(outBlob.pbData, cipher, 0, (int)outBlob.cbData);
                return cipher;
            }
            finally
            {
                if (outBlob.pbData != nint.Zero)
                    _ = LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            byte[] zeros = new byte[allocLength];
            Marshal.Copy(zeros, 0, inPtr, allocLength);
            Marshal.FreeHGlobal(inPtr);
        }
    }

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWindows(ReadOnlySpan<byte> ciphertext)
    {
        int allocLength = Math.Max(1, ciphertext.Length);
        nint inPtr = Marshal.AllocHGlobal(allocLength);
        try
        {
            if (!ciphertext.IsEmpty)
            {
                byte[] temp = ciphertext.ToArray();
                Marshal.Copy(temp, 0, inPtr, temp.Length);
            }
            else
            {
                Marshal.WriteByte(inPtr, 0);
            }

            var inBlob = new DataBlob
            {
                cbData = (uint)ciphertext.Length,
                pbData = inPtr
            };

            if (!CryptUnprotectData(
                    ref inBlob,
                    nint.Zero,
                    nint.Zero,
                    nint.Zero,
                    nint.Zero,
                    CryptProtectUiForbidden,
                    out var outBlob))
            {
                int error = Marshal.GetLastPInvokeError();
                throw new CryptographicException($"Windows DPAPI CryptUnprotectData failed (error {error}).");
            }

            try
            {
                byte[] plain = new byte[outBlob.cbData];
                if (outBlob.cbData > 0 && outBlob.pbData != nint.Zero)
                    Marshal.Copy(outBlob.pbData, plain, 0, (int)outBlob.cbData);
                return plain;
            }
            finally
            {
                if (outBlob.pbData != nint.Zero)
                {
                    if (outBlob.cbData > 0)
                    {
                        byte[] zeros = new byte[outBlob.cbData];
                        Marshal.Copy(zeros, 0, outBlob.pbData, (int)outBlob.cbData);
                    }

                    _ = LocalFree(outBlob.pbData);
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    private static byte[] ProtectAesFallback(ReadOnlySpan<byte> plaintext, string description)
    {
        byte[] key = DerivePerUserKey(description);
        try
        {
            byte[] nonce = new byte[12];
            RandomNumberGenerator.Fill(nonce);
            byte[] tag = new byte[16];
            byte[] cipher = new byte[plaintext.Length];
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, cipher, tag);

            byte[] output = new byte[NonWindowsFallbackMagic.Length + nonce.Length + tag.Length + cipher.Length];
            Buffer.BlockCopy(NonWindowsFallbackMagic, 0, output, 0, NonWindowsFallbackMagic.Length);
            Buffer.BlockCopy(nonce, 0, output, NonWindowsFallbackMagic.Length, nonce.Length);
            Buffer.BlockCopy(tag, 0, output, NonWindowsFallbackMagic.Length + nonce.Length, tag.Length);
            Buffer.BlockCopy(cipher, 0, output, NonWindowsFallbackMagic.Length + nonce.Length + tag.Length, cipher.Length);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] UnprotectAesFallback(ReadOnlySpan<byte> ciphertext, string description)
    {
        int headerLen = NonWindowsFallbackMagic.Length + 12 + 16;
        if (ciphertext.Length < headerLen ||
            !ciphertext[..NonWindowsFallbackMagic.Length].SequenceEqual(NonWindowsFallbackMagic))
        {
            throw new CryptographicException("Invalid encrypted secret envelope.");
        }

        byte[] key = DerivePerUserKey(description);
        try
        {
            ReadOnlySpan<byte> nonce = ciphertext.Slice(NonWindowsFallbackMagic.Length, 12);
            ReadOnlySpan<byte> tag = ciphertext.Slice(NonWindowsFallbackMagic.Length + 12, 16);
            ReadOnlySpan<byte> cipher = ciphertext[headerLen..];
            byte[] plain = new byte[cipher.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] DerivePerUserKey(string description)
    {
        string material = $"{Environment.UserName}|{Environment.MachineName}|KittexRemote|{description}";
        return SHA256.HashData(Encoding.UTF8.GetBytes(material));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint cbData;
        public nint pbData;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("Crypt32.dll", EntryPoint = "CryptProtectData", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [SupportedOSPlatform("windows")]
    [DllImport("Crypt32.dll", EntryPoint = "CryptUnprotectData", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [SupportedOSPlatform("windows")]
    [DllImport("Kernel32.dll", EntryPoint = "LocalFree", ExactSpelling = true, SetLastError = true)]
    private static extern nint LocalFree(nint hMem);
}

public sealed class DpapiRemoteSecretStore : IRemoteSecretStore
{
    public const string BearerTokenKeyId = "remote-control:bearer-token";
    private const string DpapiDescription = "KittexRemoteControlSecret";

    private readonly object _gate = new();
    private readonly string _secretsFilePath;
    private readonly IConnectorSecretStore? _mirrorStore;

    public DpapiRemoteSecretStore(string remoteControlDirectory, IConnectorSecretStore? mirrorStore = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteControlDirectory);
        string fullDir = Path.GetFullPath(remoteControlDirectory.Trim());
        Directory.CreateDirectory(fullDir);
        _secretsFilePath = Path.Combine(fullDir, "remote-secrets.dpapi");
        _mirrorStore = mirrorStore;
    }

    public string SecretsFilePath => _secretsFilePath;

    public bool HasSecret(string keyId) => !string.IsNullOrEmpty(ReadSecret(keyId));

    public string? ReadSecret(string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        string trimmedKey = keyId.Trim();

        lock (_gate)
        {
            if (File.Exists(_secretsFilePath))
            {
                var entries = LoadEntriesLocked();
                if (entries.TryGetValue(trimmedKey, out string? value) && !string.IsNullOrEmpty(value))
                {
                    return value;
                }
            }
            else if (_mirrorStore is not null)
            {
                try
                {
                    string? mirrored = _mirrorStore.ReadSecret(trimmedKey);
                    if (!string.IsNullOrEmpty(mirrored))
                    {
                        return ConnectorSecretCodec.DecodeBearerToken(mirrored) ?? mirrored;
                    }
                }
                catch
                {
                }
            }

            return null;
        }
    }

    public void SaveSecret(string keyId, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        string trimmedKey = keyId.Trim();
        string trimmedValue = value.Trim();

        lock (_gate)
        {
            var entries = LoadEntriesLocked();
            entries[trimmedKey] = trimmedValue;
            SaveEntriesLocked(entries);

            if (_mirrorStore is not null && ConnectorSecretCodec.IsCredentialStoreSafeAscii(trimmedValue))
            {
                try
                {
                    _mirrorStore.SaveSecret(trimmedKey, trimmedValue);
                }
                catch
                {
                }
            }
        }
    }

    public void RemoveSecret(string keyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        string trimmedKey = keyId.Trim();

        lock (_gate)
        {
            if (File.Exists(_secretsFilePath))
            {
                var entries = LoadEntriesLocked();
                if (entries.Remove(trimmedKey))
                {
                    SaveEntriesLocked(entries);
                }
            }

            if (_mirrorStore is not null)
            {
                try
                {
                    _mirrorStore.RemoveSecret(trimmedKey);
                }
                catch
                {
                }
            }
        }
    }

    private Dictionary<string, string> LoadEntriesLocked()
    {
        if (!File.Exists(_secretsFilePath))
            return new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            byte[] encrypted = File.ReadAllBytes(_secretsFilePath);
            if (encrypted.Length == 0)
                return new Dictionary<string, string>(StringComparer.Ordinal);

            byte[] decrypted = RemoteDpapiHelper.Unprotect(encrypted, DpapiDescription);
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(decrypted);
                return parsed is null
                    ? new Dictionary<string, string>(StringComparer.Ordinal)
                    : new Dictionary<string, string>(parsed, StringComparer.Ordinal);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(decrypted);
            }
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private void SaveEntriesLocked(Dictionary<string, string> entries)
    {
        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(entries);
        try
        {
            RemoteDpapiHelper.WriteProtectedFileAtomically(_secretsFilePath, plaintext, DpapiDescription);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}

// ==================== Constant-Time Auth & Rate Limiter ====================

public sealed class RemoteAuthRateLimiter
{
    private const int MaxTrackedPeers = 256;
    private static readonly TimeSpan MaxLockoutDuration = TimeSpan.FromSeconds(60);

    private readonly object _gate = new();
    private readonly int _failureThreshold;
    private readonly long _windowMs;
    private readonly long _initialLockoutMs;
    private readonly Func<long> _utcNowMs;
    private readonly Dictionary<string, PeerAuthState> _states = new(StringComparer.Ordinal);

    public RemoteAuthRateLimiter(
        int failureThreshold = 5,
        TimeSpan? failureWindow = null,
        TimeSpan? initialLockoutDuration = null,
        Func<long>? utcNowMs = null)
    {
        _failureThreshold = Math.Max(1, failureThreshold);
        _windowMs = Math.Max(100, (long)(failureWindow ?? TimeSpan.FromSeconds(60)).TotalMilliseconds);
        _initialLockoutMs = Math.Max(100, (long)(initialLockoutDuration ?? TimeSpan.FromSeconds(2)).TotalMilliseconds);
        _utcNowMs = utcNowMs ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public bool IsRateLimited(string peerKey, out int retryAfterSeconds)
    {
        string key = string.IsNullOrWhiteSpace(peerKey) ? "unknown" : peerKey.Trim();
        long now = _utcNowMs();

        lock (_gate)
        {
            if (!_states.TryGetValue(key, out var state))
            {
                retryAfterSeconds = 0;
                return false;
            }

            if (state.LockedUntilUtcMs > now)
            {
                long remainingMs = state.LockedUntilUtcMs - now;
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(remainingMs / 1000.0));
                return true;
            }

            retryAfterSeconds = 0;
            return false;
        }
    }

    public void RecordFailure(string peerKey, out bool isNowLockedOut, out int retryAfterSeconds)
    {
        string key = string.IsNullOrWhiteSpace(peerKey) ? "unknown" : peerKey.Trim();
        long now = _utcNowMs();

        lock (_gate)
        {
            if (!_states.TryGetValue(key, out var state))
            {
                if (_states.Count >= MaxTrackedPeers)
                {
                    string? oldestKey = _states
                        .OrderBy(static kvp => kvp.Value.LastSeenUtcMs)
                        .Select(static kvp => kvp.Key)
                        .FirstOrDefault();
                    if (oldestKey is not null)
                        _states.Remove(oldestKey);
                }

                state = new PeerAuthState();
                _states[key] = state;
            }

            state.LastSeenUtcMs = now;
            long cutoff = now - _windowMs;
            while (state.FailureTimestampsMs.Count > 0 && state.FailureTimestampsMs.Peek() < cutoff)
            {
                _ = state.FailureTimestampsMs.Dequeue();
            }

            state.FailureTimestampsMs.Enqueue(now);
            if (state.FailureTimestampsMs.Count >= _failureThreshold)
            {
                int shift = Math.Clamp(state.LockoutEscalationCount, 0, 6);
                long durationMs = Math.Min((long)MaxLockoutDuration.TotalMilliseconds, _initialLockoutMs << shift);
                state.LockoutEscalationCount = Math.Min(state.LockoutEscalationCount + 1, 6);
                state.LockedUntilUtcMs = Math.Max(state.LockedUntilUtcMs, now + durationMs);
                long remainingMs = state.LockedUntilUtcMs - now;
                retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(remainingMs / 1000.0));
                isNowLockedOut = true;
                return;
            }

            retryAfterSeconds = 0;
            isNowLockedOut = false;
        }
    }

    public void RecordSuccess(string peerKey)
    {
        if (string.IsNullOrWhiteSpace(peerKey))
            return;

        lock (_gate)
        {
            _states.Remove(peerKey.Trim());
        }
    }

    private sealed class PeerAuthState
    {
        public Queue<long> FailureTimestampsMs { get; } = new();
        public long LockedUntilUtcMs { get; set; }
        public int LockoutEscalationCount { get; set; }
        public long LastSeenUtcMs { get; set; }
    }
}

// ==================== Additive SQLite Store (remote_control.db) ====================

public sealed class RemoteControlStore : IDisposable
{
    public const int DefaultPort = 47831;
    public const string ExclusiveAuthorizedPeerIp = "44.64.0.24";
    public const string TokenPrefix = "ktx_rc_";
    public const string StaticTestingBearerToken = "ktx_rc_kittex_static_test_token_2026_9f8e7d6c5b4a3210";
    public const int AuditLogMaxRows = 500;

    private static readonly JsonSerializerOptions StoreJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly object _gate = new();
    private readonly string _hostProfileDirectory;
    private readonly string _remoteControlDirectory;
    private readonly string _databasePath;
    private readonly SqliteConnection _connection;
    private readonly IRemoteSecretStore _secretStore;
    private readonly RemoteCertificateManager _certificateManager;
    private bool _disposed;

    public RemoteControlStore(
        string hostOrRemoteProfileDirectory,
        IConnectorSecretStore? mirrorSecretStore = null,
        RemoteCertificateManager? certificateManager = null,
        IRemoteSecretStore? customSecretStore = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostOrRemoteProfileDirectory);

        string fullInput = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(hostOrRemoteProfileDirectory.Trim()));
        if (!Directory.Exists(fullInput) &&
            (fullInput.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
             fullInput.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)))
        {
            _databasePath = fullInput;
            _remoteControlDirectory = Path.GetDirectoryName(fullInput)
                ?? throw new ArgumentException("Database path must reside in a valid directory.", nameof(hostOrRemoteProfileDirectory));
            _hostProfileDirectory = string.Equals(Path.GetFileName(_remoteControlDirectory), "remote-control", StringComparison.OrdinalIgnoreCase)
                ? (Path.GetDirectoryName(_remoteControlDirectory) ?? _remoteControlDirectory)
                : _remoteControlDirectory;
        }
        else if (string.Equals(Path.GetFileName(fullInput), "remote-control", StringComparison.OrdinalIgnoreCase))
        {
            _remoteControlDirectory = fullInput;
            _hostProfileDirectory = Path.GetDirectoryName(fullInput) ?? fullInput;
            _databasePath = Path.Combine(_remoteControlDirectory, "remote_control.db");
        }
        else
        {
            _hostProfileDirectory = fullInput;
            _remoteControlDirectory = Path.Combine(_hostProfileDirectory, "remote-control");
            _databasePath = Path.Combine(_remoteControlDirectory, "remote_control.db");
        }

        Directory.CreateDirectory(_remoteControlDirectory);
        _certificateManager = certificateManager ?? new RemoteCertificateManager(_remoteControlDirectory);
        _secretStore = customSecretStore ?? new DpapiRemoteSecretStore(_remoteControlDirectory, mirrorSecretStore);

        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 3
        }.ToString());

        try
        {
            _connection.Open();
            InitializeSchema();
            _ = EnsureProvisioned();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string HostProfileDirectory => _hostProfileDirectory;

    public string RemoteControlDirectory => _remoteControlDirectory;

    public string DatabasePath => _databasePath;

    public IRemoteSecretStore SecretStore => _secretStore;

    public RemoteCertificateManager CertificateManager => _certificateManager;

    public static string GenerateBearerToken()
    {
        Span<byte> rawBytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(rawBytes);
        string encoded = ConnectorSecretCodec.ToBase64Url(rawBytes);
        CryptographicOperations.ZeroMemory(rawBytes);
        return string.Concat(TokenPrefix, encoded);
    }

    public static string ComputeTokenSha256Hex(string rawToken)
    {
        ArgumentNullException.ThrowIfNull(rawToken);
        byte[] utf8 = Encoding.UTF8.GetBytes(rawToken);
        try
        {
            return Convert.ToHexStringLower(SHA256.HashData(utf8));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
        }
    }

    public static string FormatTokenHint(string rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken) || rawToken.Length < 4)
            return "ktx_rc_…";

        string trimmed = rawToken.Trim();
        return "ktx_rc_…" + trimmed[^4..];
    }

    public RemoteControlSettingsRecord EnsureProvisioned()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var existing = QuerySettingsRowLocked();
            long now = NowUtcMs();

            if (existing is null)
            {
                string initialToken = StaticTestingBearerToken;
                string tokenSha = ComputeTokenSha256Hex(initialToken);
                string tokenHint = FormatTokenHint(initialToken);
                _secretStore.SaveSecret(DpapiRemoteSecretStore.BearerTokenKeyId, initialToken);

                using var cert = _certificateManager.LoadOrCreateServerCertificate(out string certFp);
                long notBeforeMs = new DateTimeOffset(cert.NotBefore.ToUniversalTime()).ToUnixTimeMilliseconds();
                long notAfterMs = new DateTimeOffset(cert.NotAfter.ToUniversalTime()).ToUnixTimeMilliseconds();

                using var tx = _connection.BeginTransaction();
                ExecuteNonQueryLocked("""
                    INSERT INTO remote_control_settings (
                        id, port, authorized_peer_ip, capability_ceiling, approval_policy,
                        auto_share_projects, shared_project_ids_json, token_sha256, token_hint, token_revision,
                        cert_fingerprint_sha256, cert_subject, cert_not_before_utc, cert_not_after_utc, cert_revision, updated_utc
                    )
                    VALUES (
                        1, $port, $peerIp, 'full_host_control', 'remote_or_host',
                        1, '[]', $tokenSha, $tokenHint, 1,
                        $certFp, $certSubject, $notBefore, $notAfter, 1, $updated
                    );
                    """, tx,
                    ("$port", DefaultPort),
                    ("$peerIp", ExclusiveAuthorizedPeerIp),
                    ("$tokenSha", tokenSha),
                    ("$tokenHint", tokenHint),
                    ("$certFp", certFp),
                    ("$certSubject", cert.Subject),
                    ("$notBefore", notBeforeMs),
                    ("$notAfter", notAfterMs),
                    ("$updated", now));

                InsertAuditEventLocked(
                    tx,
                    eventKind: "provisioned",
                    peerIp: "local",
                    summary: $"Provisioned Remote Control TLS certificate ({certFp[..Math.Min(19, certFp.Length)]}…) and bearer token.",
                    detailsJson: null,
                    createdUtcMs: now);
                tx.Commit();

                return QuerySettingsRowLocked()!;
            }

            bool updated = false;
            string expectedStaticSha = ComputeTokenSha256Hex(StaticTestingBearerToken);
            if (!VerifyHashConstantTime(expectedStaticSha, existing.TokenSha256Hex))
            {
                string freshToken = StaticTestingBearerToken;
                string freshSha = expectedStaticSha;
                string freshHint = FormatTokenHint(freshToken);
                _secretStore.SaveSecret(DpapiRemoteSecretStore.BearerTokenKeyId, freshToken);

                ExecuteNonQueryLocked("""
                    UPDATE remote_control_settings
                    SET token_sha256 = $sha,
                        token_hint = $hint,
                        token_revision = token_revision + 1,
                        updated_utc = $updated
                    WHERE id = 1;
                    """, null,
                    ("$sha", freshSha),
                    ("$hint", freshHint),
                    ("$updated", now));
                updated = true;
            }
            else
            {
                _secretStore.SaveSecret(DpapiRemoteSecretStore.BearerTokenKeyId, StaticTestingBearerToken);
            }

            using (var cert = _certificateManager.LoadOrCreateServerCertificate(out string actualCertFp))
            {
                if (!string.Equals(actualCertFp, existing.CertificateFingerprintSha256, StringComparison.OrdinalIgnoreCase))
                {
                    long notBeforeMs = new DateTimeOffset(cert.NotBefore.ToUniversalTime()).ToUnixTimeMilliseconds();
                    long notAfterMs = new DateTimeOffset(cert.NotAfter.ToUniversalTime()).ToUnixTimeMilliseconds();
                    ExecuteNonQueryLocked("""
                        UPDATE remote_control_settings
                        SET cert_fingerprint_sha256 = $fp,
                            cert_subject = $subj,
                            cert_not_before_utc = $notBefore,
                            cert_not_after_utc = $notAfter,
                            cert_revision = cert_revision + 1,
                            updated_utc = $updated
                        WHERE id = 1;
                        """, null,
                        ("$fp", actualCertFp),
                        ("$subj", cert.Subject),
                        ("$notBefore", notBeforeMs),
                        ("$notAfter", notAfterMs),
                        ("$updated", now));
                    updated = true;
                }
            }

            return updated ? QuerySettingsRowLocked()! : existing;
        }
    }

    /// <summary>
    /// Queries SQLite <c>remote_control_settings</c> directly on every call so out-of-process CLI
    /// rotations or policy changes take effect immediately on live servers.
    /// </summary>
    public RemoteControlSettingsRecord GetSettings()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return QuerySettingsRowLocked() ?? EnsureProvisioned();
        }
    }

    public string GetRawBearerToken()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var settings = QuerySettingsRowLocked() ?? EnsureProvisioned();
            string? raw = _secretStore.ReadSecret(DpapiRemoteSecretStore.BearerTokenKeyId);
            if (!string.IsNullOrWhiteSpace(raw) &&
                VerifyHashConstantTime(ComputeTokenSha256Hex(raw), settings.TokenSha256Hex))
            {
                return raw;
            }

            _ = EnsureProvisioned();
            return _secretStore.ReadSecret(DpapiRemoteSecretStore.BearerTokenKeyId)
                ?? throw new InvalidOperationException("Failed to provision Remote Control bearer token.");
        }
    }

    public bool VerifyBearerTokenConstantTime(string? candidateBearerToken)
    {
        var settings = GetSettings();
        if (string.IsNullOrWhiteSpace(candidateBearerToken))
            return false;

        string trimmed = candidateBearerToken.Trim();
        byte[] candidateBytes = Encoding.UTF8.GetBytes(trimmed);
        byte[] candidateHash = SHA256.HashData(candidateBytes);
        CryptographicOperations.ZeroMemory(candidateBytes);

        byte[] expectedHash;
        try
        {
            expectedHash = Convert.FromHexString(settings.TokenSha256Hex);
        }
        catch (FormatException)
        {
            return false;
        }

        bool hashMatch = CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash);
        bool prefixMatch = trimmed.StartsWith(TokenPrefix, StringComparison.Ordinal);
        return hashMatch && prefixMatch;
    }

    public (string BearerToken, RemoteControlSettingsRecord Settings) RotateBearerToken(string actor = "host")
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _ = QuerySettingsRowLocked() ?? EnsureProvisioned();

            string newToken = GenerateBearerToken();
            string tokenSha = ComputeTokenSha256Hex(newToken);
            string tokenHint = FormatTokenHint(newToken);
            long now = NowUtcMs();

            _secretStore.SaveSecret(DpapiRemoteSecretStore.BearerTokenKeyId, newToken);

            using var tx = _connection.BeginTransaction();
            ExecuteNonQueryLocked("""
                UPDATE remote_control_settings
                SET token_sha256 = $sha,
                    token_hint = $hint,
                    token_revision = token_revision + 1,
                    updated_utc = $updated
                WHERE id = 1;
                """, tx,
                ("$sha", tokenSha),
                ("$hint", tokenHint),
                ("$updated", now));

            string safeActor = string.IsNullOrWhiteSpace(actor) ? "host" : actor.Trim();
            InsertAuditEventLocked(
                tx,
                eventKind: "token_rotated",
                peerIp: safeActor,
                summary: $"Rotated Remote Control bearer token ({tokenHint}).",
                detailsJson: JsonSerializer.Serialize(new { actor = safeActor, tokenHint }, StoreJsonOptions),
                createdUtcMs: now);
            tx.Commit();

            return (newToken, QuerySettingsRowLocked()!);
        }
    }

    public (X509Certificate2 Certificate, RemoteControlSettingsRecord Settings) RotateServerCertificate(string actor = "host")
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _ = QuerySettingsRowLocked() ?? EnsureProvisioned();

            var newCert = _certificateManager.RotateServerCertificate(out string certFp);
            long notBeforeMs = new DateTimeOffset(newCert.NotBefore.ToUniversalTime()).ToUnixTimeMilliseconds();
            long notAfterMs = new DateTimeOffset(newCert.NotAfter.ToUniversalTime()).ToUnixTimeMilliseconds();
            long now = NowUtcMs();

            using var tx = _connection.BeginTransaction();
            ExecuteNonQueryLocked("""
                UPDATE remote_control_settings
                SET cert_fingerprint_sha256 = $fp,
                    cert_subject = $subj,
                    cert_not_before_utc = $notBefore,
                    cert_not_after_utc = $notAfter,
                    cert_revision = cert_revision + 1,
                    updated_utc = $updated
                WHERE id = 1;
                """, tx,
                ("$fp", certFp),
                ("$subj", newCert.Subject),
                ("$notBefore", notBeforeMs),
                ("$notAfter", notAfterMs),
                ("$updated", now));

            string safeActor = string.IsNullOrWhiteSpace(actor) ? "host" : actor.Trim();
            InsertAuditEventLocked(
                tx,
                eventKind: "certificate_rotated",
                peerIp: safeActor,
                summary: $"Rotated Remote Control ECDSA P-256 TLS certificate ({certFp[..Math.Min(23, certFp.Length)]}…).",
                detailsJson: JsonSerializer.Serialize(new { actor = safeActor, certificateFingerprint = certFp }, StoreJsonOptions),
                createdUtcMs: now);
            tx.Commit();

            return (newCert, QuerySettingsRowLocked()!);
        }
    }

    public RemoteControlSettingsRecord RotateCertificateAndDispose(string actor = "host")
    {
        var (cert, settings) = RotateServerCertificate(actor);
        cert.Dispose();
        return settings;
    }

    public RemoteControlSettingsRecord UpdatePolicy(
        RemoteCapabilityCeiling? capabilityCeiling = null,
        RemoteApprovalPolicy? approvalPolicy = null,
        bool? autoShareProjects = null,
        IReadOnlyList<string>? sharedProjectIds = null,
        string actor = "host")
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var current = QuerySettingsRowLocked() ?? EnsureProvisioned();

            var nextCeiling = capabilityCeiling ?? current.CapabilityCeiling;
            var nextApproval = approvalPolicy ?? current.ApprovalPolicy;
            bool nextAutoShare = autoShareProjects ?? current.AutoShareProjects;
            IReadOnlyList<string> nextSharedIds = sharedProjectIds is not null
                ? sharedProjectIds
                    .Where(static id => !string.IsNullOrWhiteSpace(id))
                    .Select(static id => id.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
                : current.SharedProjectIds;

            string sharedJson = JsonSerializer.Serialize(nextSharedIds, StoreJsonOptions);
            long now = NowUtcMs();

            using var tx = _connection.BeginTransaction();
            ExecuteNonQueryLocked("""
                UPDATE remote_control_settings
                SET capability_ceiling = $cap,
                    approval_policy = $app,
                    auto_share_projects = $autoShare,
                    shared_project_ids_json = $sharedJson,
                    authorized_peer_ip = $peerIp,
                    updated_utc = $updated
                WHERE id = 1;
                """, tx,
                ("$cap", RemoteControlFormatters.FormatCapabilityCeiling(nextCeiling)),
                ("$app", RemoteControlFormatters.FormatApprovalPolicy(nextApproval)),
                ("$autoShare", nextAutoShare ? 1 : 0),
                ("$sharedJson", sharedJson),
                ("$peerIp", ExclusiveAuthorizedPeerIp),
                ("$updated", now));

            string safeActor = string.IsNullOrWhiteSpace(actor) ? "host" : actor.Trim();
            string capWire = RemoteControlFormatters.FormatCapabilityCeiling(nextCeiling);
            string appWire = RemoteControlFormatters.FormatApprovalPolicy(nextApproval);
            InsertAuditEventLocked(
                tx,
                eventKind: "policy_updated",
                peerIp: safeActor,
                summary: $"Updated Remote Control policy: capability={capWire}, approval={appWire}, autoShareProjects={nextAutoShare}.",
                detailsJson: JsonSerializer.Serialize(new
                {
                    actor = safeActor,
                    capabilityCeiling = capWire,
                    approvalPolicy = appWire,
                    autoShareProjects = nextAutoShare,
                    sharedProjectIds = nextSharedIds
                }, StoreJsonOptions),
                createdUtcMs: now);
            tx.Commit();

            return QuerySettingsRowLocked()!;
        }
    }

    public RemotePairingBundle BuildPairingBundle(string? hostAddressOverride = null, int? portOverride = null)
    {
        var settings = GetSettings();
        string rawToken = GetRawBearerToken();
        string hostHint = !string.IsNullOrWhiteSpace(hostAddressOverride)
            ? hostAddressOverride.Trim()
            : DetectPreferredLanIpv4Address();
        int effectivePort = portOverride is > 0 ? portOverride.Value : settings.Port;

        string command = string.Create(
            CultureInfo.InvariantCulture,
            $"kittex-remote pair --host {hostHint} --port {effectivePort} --fingerprint {settings.CertificateFingerprintSha256} --token {rawToken}");

        return new RemotePairingBundle(
            HostAddressHint: hostHint,
            Port: effectivePort,
            AuthorizedPeerIp: ExclusiveAuthorizedPeerIp,
            CertificateFingerprint: settings.CertificateFingerprintSha256,
            BearerToken: rawToken,
            TokenRevision: settings.TokenRevision,
            CertificateRevision: settings.CertificateRevision,
            UbuntuPairCommand: command);
    }

    public static string DetectPreferredLanIpv4Address()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var props = nic.GetIPProperties();
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork ||
                        IPAddress.IsLoopback(uni.Address))
                    {
                        continue;
                    }

                    byte[] b = uni.Address.GetAddressBytes();
                    // Skip link-local 169.254.x.x
                    if (b[0] == 169 && b[1] == 254)
                        continue;

                    return uni.Address.ToString();
                }
            }
        }
        catch
        {
        }

        return "<windows-host-ip>";
    }

    public RemoteAuditEventRecord RecordAuditEvent(
        string eventKind,
        string peerIp,
        string summary,
        string? detailsJson = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventKind);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            long now = NowUtcMs();
            using var tx = _connection.BeginTransaction();
            var inserted = InsertAuditEventLocked(
                tx,
                eventKind.Trim(),
                string.IsNullOrWhiteSpace(peerIp) ? "unknown" : peerIp.Trim(),
                summary ?? "",
                detailsJson,
                now);
            tx.Commit();
            return inserted;
        }
    }

    public IReadOnlyList<RemoteAuditEventRecord> ListAuditEvents(int limit = 100)
    {
        int clampedLimit = Math.Clamp(limit, 1, AuditLogMaxRows);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = """
                SELECT id, event_kind, peer_ip, summary, details_json, created_utc
                FROM remote_control_audit_log
                ORDER BY created_utc DESC, rowid DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$limit", clampedLimit);
            using var reader = cmd.ExecuteReader();
            var list = new List<RemoteAuditEventRecord>();
            while (reader.Read())
            {
                list.Add(new RemoteAuditEventRecord(
                    Id: reader.GetString(0),
                    EventKind: reader.GetString(1),
                    PeerIp: reader.GetString(2),
                    Summary: reader.GetString(3),
                    DetailsJson: reader.IsDBNull(4) ? null : reader.GetString(4),
                    CreatedUtcMs: reader.GetInt64(5)));
            }

            return list;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _connection.Dispose();
        }
    }

    private void InitializeSchema()
    {
        ExecuteNonQueryLocked("""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = FULL;
            PRAGMA busy_timeout = 3000;
            PRAGMA foreign_keys = ON;

            CREATE TABLE IF NOT EXISTS remote_control_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                port INTEGER NOT NULL DEFAULT 47831,
                authorized_peer_ip TEXT NOT NULL DEFAULT '44.64.0.24',
                capability_ceiling TEXT NOT NULL DEFAULT 'workspace_work',
                approval_policy TEXT NOT NULL DEFAULT 'remote_or_host',
                auto_share_projects INTEGER NOT NULL DEFAULT 1 CHECK (auto_share_projects IN (0, 1)),
                shared_project_ids_json TEXT NOT NULL DEFAULT '[]',
                token_sha256 TEXT NOT NULL,
                token_hint TEXT NOT NULL,
                token_revision INTEGER NOT NULL DEFAULT 1,
                cert_fingerprint_sha256 TEXT NOT NULL,
                cert_subject TEXT NOT NULL,
                cert_not_before_utc INTEGER NOT NULL,
                cert_not_after_utc INTEGER NOT NULL,
                cert_revision INTEGER NOT NULL DEFAULT 1,
                updated_utc INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS remote_control_audit_log (
                id TEXT PRIMARY KEY NOT NULL,
                event_kind TEXT NOT NULL,
                peer_ip TEXT NOT NULL,
                summary TEXT NOT NULL,
                details_json TEXT,
                created_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_remote_audit_created ON remote_control_audit_log(created_utc DESC);
            """, null);
    }

    private RemoteControlSettingsRecord? QuerySettingsRowLocked()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = """
            SELECT port, authorized_peer_ip, capability_ceiling, approval_policy,
                   auto_share_projects, shared_project_ids_json, token_sha256, token_hint, token_revision,
                   cert_fingerprint_sha256, cert_subject, cert_not_before_utc, cert_not_after_utc, cert_revision, updated_utc
            FROM remote_control_settings
            WHERE id = 1;
            """;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        int port = reader.GetInt32(0);
        if (port is <= 0 or > 65535)
            port = DefaultPort;

        RemoteCapabilityCeiling ceiling = RemoteCapabilityCeiling.WorkspaceWork;
        try { ceiling = RemoteControlFormatters.ParseCapabilityCeiling(reader.GetString(2)); } catch { }

        RemoteApprovalPolicy approvalPolicy = RemoteApprovalPolicy.RemoteOrHost;
        try { approvalPolicy = RemoteControlFormatters.ParseApprovalPolicy(reader.GetString(3)); } catch { }

        bool autoShare = reader.GetInt64(4) != 0;
        IReadOnlyList<string> sharedIds = [];
        try
        {
            string rawJson = reader.IsDBNull(5) ? "[]" : reader.GetString(5);
            var parsed = JsonSerializer.Deserialize<string[]>(rawJson, StoreJsonOptions);
            if (parsed is { Length: > 0 })
            {
                sharedIds = parsed
                    .Where(static s => !string.IsNullOrWhiteSpace(s))
                    .Select(static s => s.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
            }
        }
        catch
        {
        }

        return new RemoteControlSettingsRecord(
            Port: port,
            AuthorizedPeerIp: ExclusiveAuthorizedPeerIp,
            CapabilityCeiling: ceiling,
            ApprovalPolicy: approvalPolicy,
            AutoShareProjects: autoShare,
            SharedProjectIds: sharedIds,
            TokenSha256Hex: reader.GetString(6),
            TokenHint: reader.GetString(7),
            TokenRevision: reader.GetInt64(8),
            CertificateFingerprintSha256: reader.GetString(9),
            CertificateSubject: reader.GetString(10),
            CertificateNotBeforeUtcMs: reader.GetInt64(11),
            CertificateNotAfterUtcMs: reader.GetInt64(12),
            CertificateRevision: reader.GetInt64(13),
            UpdatedUtcMs: reader.GetInt64(14));
    }

    private RemoteAuditEventRecord InsertAuditEventLocked(
        SqliteTransaction? tx,
        string eventKind,
        string peerIp,
        string summary,
        string? detailsJson,
        long createdUtcMs)
    {
        string id = $"rcaud_{Guid.NewGuid():N}";
        ExecuteNonQueryLocked("""
            INSERT INTO remote_control_audit_log (id, event_kind, peer_ip, summary, details_json, created_utc)
            VALUES ($id, $kind, $peer, $summary, $details, $created);

            DELETE FROM remote_control_audit_log
            WHERE id NOT IN (
                SELECT id FROM remote_control_audit_log
                ORDER BY created_utc DESC, rowid DESC
                LIMIT $maxRows
            );
            """, tx,
            ("$id", id),
            ("$kind", eventKind),
            ("$peer", peerIp),
            ("$summary", summary),
            ("$details", (object?)detailsJson ?? DBNull.Value),
            ("$created", createdUtcMs),
            ("$maxRows", AuditLogMaxRows));

        return new RemoteAuditEventRecord(id, eventKind, peerIp, summary, detailsJson, createdUtcMs);
    }

    private void ExecuteNonQueryLocked(
        string sql,
        SqliteTransaction? tx,
        params (string Name, object Value)[] parameters)
    {
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        _ = cmd.ExecuteNonQuery();
    }

    private static bool VerifyHashConstantTime(string hexA, string hexB)
    {
        try
        {
            byte[] a = Convert.FromHexString(hexA);
            byte[] b = Convert.FromHexString(hexB);
            return CryptographicOperations.FixedTimeEquals(a, b);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private static long NowUtcMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
