using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Kittex.Core;

public enum CodexApprovalKind
{
    CommandExecution,
    FileChange
}

public enum CodexApprovalDecision
{
    Accept,
    AcceptForSession,
    Decline,
    Cancel
}

public sealed record CodexApprovalRequest(
    string RequestIdKey,
    CodexApprovalKind Kind,
    string ThreadId,
    string TurnId,
    string ItemId,
    string? Command,
    string? WorkingDirectory,
    string? Reason,
    string? GrantRoot);

public sealed record CodexDynamicToolCallRequest(
    string RequestIdKey,
    string ThreadId,
    string TurnId,
    string CallId,
    string ToolName,
    string ArgumentsJson);

public sealed record CodexDynamicToolCallResult(
    string OutputText,
    bool Success);

public sealed record CodexAccountSnapshot(
    string? AuthType,
    string? PlanType,
    string? Email,
    string? WorkspaceName,
    bool RequiresOpenaiAuth)
{
    public bool IsSignedIn => !string.IsNullOrWhiteSpace(AuthType);

    public bool IsChatGptSubscription =>
        string.Equals(AuthType, "chatgpt", StringComparison.OrdinalIgnoreCase);

    public string FormatEntitlementBadge()
    {
        if (!IsSignedIn)
            return RequiresOpenaiAuth ? "Sign-in required · Codex" : "Unauthenticated · Codex";

        if (string.Equals(AuthType, "apiKey", StringComparison.OrdinalIgnoreCase))
            return "OpenAI API key · Codex CLI";

        string normalizedPlan = (PlanType ?? "").Trim().ToLowerInvariant();
        string planLabel = normalizedPlan switch
        {
            "plus" => "ChatGPT Plus",
            "pro" => "ChatGPT Pro",
            "prolite" => "ChatGPT Pro Lite",
            "team" => "ChatGPT Team",
            "business" => "ChatGPT Business",
            "enterprise" => "ChatGPT Enterprise",
            "edu" => "ChatGPT Edu",
            "go" => "ChatGPT Go",
            "free" => "ChatGPT Free",
            { Length: > 0 } other => $"ChatGPT {char.ToUpperInvariant(other[0])}{other[1..]}",
            _ => "ChatGPT"
        };

        return $"{planLabel} · Codex entitlement";
    }

    public string FormatAccountSummary(bool includeEmail = true)
    {
        string badge = FormatEntitlementBadge();
        var parts = new List<string>(3) { badge };
        if (includeEmail && !string.IsNullOrWhiteSpace(Email))
            parts.Add(Email.Trim());
        if (!string.IsNullOrWhiteSpace(WorkspaceName))
            parts.Add($"workspace {WorkspaceName.Trim()}");
        return string.Join(" · ", parts);
    }
}

public sealed record CodexRateLimitWindowSnapshot(
    int UsedPercent,
    long? WindowDurationMins,
    long? ResetsAtUnixSeconds)
{
    public string FormatWindowLabel()
    {
        string windowName = WindowDurationMins switch
        {
            300 => "5h",
            10080 => "Weekly",
            { } mins when mins >= 1440 && mins % 1440 == 0 => string.Create(CultureInfo.InvariantCulture, $"{mins / 1440}d"),
            { } mins when mins >= 60 && mins % 60 == 0 => string.Create(CultureInfo.InvariantCulture, $"{mins / 60}h"),
            { } mins and > 0 => string.Create(CultureInfo.InvariantCulture, $"{mins}m"),
            _ => "Window"
        };
        return string.Create(CultureInfo.InvariantCulture, $"{windowName}: {UsedPercent}% used");
    }
}

public sealed record CodexRateLimitsSnapshot(
    bool? OrdinaryUsageAllowed,
    string? PlanType,
    CodexRateLimitWindowSnapshot? Primary,
    CodexRateLimitWindowSnapshot? Secondary,
    bool? SpendControlReached,
    int? AvailableResetCredits = null)
{
    public bool IsQuotaExhausted =>
        OrdinaryUsageAllowed == false ||
        SpendControlReached == true ||
        (Primary is { UsedPercent: >= 100 } && OrdinaryUsageAllowed != true) ||
        (Secondary is { UsedPercent: >= 100 } && OrdinaryUsageAllowed != true);

    public string FormatSummary()
    {
        var segments = new List<string>(4);
        if (Primary is not null)
            segments.Add(Primary.FormatWindowLabel());
        if (Secondary is not null)
            segments.Add(Secondary.FormatWindowLabel());
        if (AvailableResetCredits is > 0)
            segments.Add(string.Create(CultureInfo.InvariantCulture, $"{AvailableResetCredits.Value} reset credit(s)"));
        if (OrdinaryUsageAllowed == false)
            segments.Add("allowance exhausted");
        else if (SpendControlReached == true)
            segments.Add("spend control reached");

        return segments.Count > 0 ? string.Join(" · ", segments) : "Subscription limits active";
    }
}

public sealed record CodexModelInfo(
    string Id,
    string Model,
    string DisplayName,
    string Description,
    bool IsDefault,
    bool SupportsImages);

public sealed record CodexLoginChallenge(
    string LoginId,
    string AuthUrl);

public sealed record CodexLoginCompletion(
    string? LoginId,
    bool Success,
    string? ErrorMessage);

public sealed record CodexStatusSnapshot(
    string ServerUserAgent,
    CodexAccountSnapshot Account,
    CodexRateLimitsSnapshot? RateLimits,
    IReadOnlyList<CodexModelInfo> Models);

public interface ICodexRpcTransport : IAsyncDisposable
{
    Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken = default);
    ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default);
    string GetDiagnosticTail();
}

public sealed class StreamCodexRpcTransport : ICodexRpcTransport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly bool _leaveOpen;
    private int _disposed;

    public StreamCodexRpcTransport(Stream clientToServer, Stream serverToClient, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(clientToServer);
        ArgumentNullException.ThrowIfNull(serverToClient);
        _leaveOpen = leaveOpen;
        _writer = new StreamWriter(clientToServer, Utf8NoBom, bufferSize: 4096, leaveOpen: leaveOpen)
        {
            NewLine = "\n",
            AutoFlush = false
        };
        _reader = new StreamReader(serverToClient, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: leaveOpen);
    }

    public async Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jsonLine);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _writer.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default) =>
        _reader.ReadLineAsync(cancellationToken);

    public string GetDiagnosticTail() => "";

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Do not call _writeLock.Dispose(): new SemaphoreSlim(1, 1) allocates zero unmanaged OS handles
        // unless AvailableWaitHandle is accessed, and leaving _writeLock undisposed guarantees every
        // queued WriteLineAsync waiter wakes sequentially, observes _disposed != 0, and releases the next waiter.
        bool lockAcquired = await _writeLock.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        try
        {
            if (!_leaveOpen)
            {
                try
                {
                    await _writer.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                }

                try
                {
                    _reader.Dispose();
                }
                catch (Exception)
                {
                }
            }
        }
        finally
        {
            if (lockAcquired)
            {
                _writeLock.Release();
            }
        }
    }
}

public sealed class CodexProcessTransport : ICodexRpcTransport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const string CmdBatchShimEnvVar = "__KITTEX_CODEX_SHIM";

    private readonly Process _process;
    private readonly StreamWriter _stdinWriter;
    private readonly StreamReader _stdoutReader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentQueue<string> _stderrTail = new();
    private readonly Task _stderrDrainTask;
    private int _disposed;

    private CodexProcessTransport(Process process)
    {
        _process = process;
        _stdinWriter = new StreamWriter(process.StandardInput.BaseStream, Utf8NoBom, bufferSize: 4096, leaveOpen: false)
        {
            NewLine = "\n",
            AutoFlush = false
        };
        _stdoutReader = new StreamReader(process.StandardOutput.BaseStream, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: false);
        _stderrDrainTask = Task.Run(() => DrainStderrAsync(process.StandardError));
    }

    public static CodexProcessTransport Start(
        string? customExecutablePath = null,
        string? workingDirectory = null,
        IReadOnlyList<string>? arguments = null)
    {
        string rawExe = string.IsNullOrWhiteSpace(customExecutablePath) ? "codex" : customExecutablePath.Trim();
        IReadOnlyList<string> effectiveArgs = arguments ?? ["app-server"];

        var resolved = ResolveExecutableForAppServer(rawExe, effectiveArgs);
        if (resolved.MissingExplicitFile)
        {
            throw new ProviderException(
                ProviderErrorKind.Unavailable,
                $"Codex executable '{rawExe}' was not found.");
        }

        if (resolved.InvalidBatchCommand)
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                "Codex executable path or arguments contained disallowed shell characters.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = resolved.FileName,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            psi.WorkingDirectory = workingDirectory;

        if (resolved.BatchShimPath is not null)
            psi.Environment[CmdBatchShimEnvVar] = resolved.BatchShimPath;

        if (resolved.CmdBatchArguments is not null)
        {
            psi.Arguments = resolved.CmdBatchArguments;
        }
        else
        {
            foreach (var arg in effectiveArgs)
                psi.ArgumentList.Add(arg);
        }

        var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                throw new ProviderException(ProviderErrorKind.Unavailable, "Failed to start Codex app server process.");
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException ||
                                   (ex is Win32Exception w32 && w32.NativeErrorCode is 2 or 3))
        {
            process.Dispose();
            throw new ProviderException(
                ProviderErrorKind.Unavailable,
                "OpenAI Codex CLI is not installed or could not be found on PATH. Install `@openai/codex` or configure its executable path.",
                ex);
        }
        catch (Exception ex) when (ex is not ProviderServiceException)
        {
            process.Dispose();
            throw new ProviderException(ProviderErrorKind.Unavailable, $"Could not start Codex app server: {ex.Message}", ex);
        }

        return new CodexProcessTransport(process);
    }

    public async Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(jsonLine);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            await _stdinWriter.WriteLineAsync(jsonLine.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _stdinWriter.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new ProviderException(ProviderErrorKind.Unavailable, "Codex app server closed its input pipe unexpectedly.", ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default) =>
        _stdoutReader.ReadLineAsync(cancellationToken);

    public string GetDiagnosticTail() =>
        string.Join(" | ", _stderrTail);

    private async Task DrainStderrAsync(StreamReader stderr)
    {
        try
        {
            while (await stderr.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                string trimmed = line.Trim();
                if (trimmed.Length == 0)
                    continue;
                _stderrTail.Enqueue(trimmed.Length > 240 ? trimmed[..240] : trimmed);
                while (_stderrTail.Count > 6)
                    _stderrTail.TryDequeue(out _);
            }
        }
        catch (Exception)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }

        // Serialize _stdinWriter.Close() behind _writeLock after terminating the child process so a blocked
        // stdin pipe cannot stall the wait, and leave _writeLock undisposed so queued waiters drain cleanly.
        bool lockAcquired = await _writeLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        try
        {
            try
            {
                _stdinWriter.Close();
            }
            catch (Exception)
            {
            }
        }
        finally
        {
            if (lockAcquired)
            {
                _writeLock.Release();
            }
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        try
        {
            await _stderrDrainTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        _process.Dispose();
    }

    private readonly record struct ResolvedCodexCommand(
        string FileName,
        string? CmdBatchArguments,
        string? BatchShimPath,
        bool MissingExplicitFile,
        bool InvalidBatchCommand = false);

    internal static string? TryResolveNpmVendorCodexBinary(string batchShimPath)
    {
        try
        {
            string? shimDir = Path.GetDirectoryName(Path.GetFullPath(batchShimPath));
            if (string.IsNullOrWhiteSpace(shimDir))
                return null;

            string fileName = Path.GetFileNameWithoutExtension(batchShimPath);
            if (!string.Equals(fileName, "codex", StringComparison.OrdinalIgnoreCase))
                return null;

            var (pkgSuffix, triple) = RuntimeInformation.OSArchitecture == Architecture.Arm64
                ? ("win32-arm64", "aarch64-pc-windows-msvc")
                : ("win32-x64", "x86_64-pc-windows-msvc");

            string[] candidates =
            [
                Path.Combine(shimDir, "node_modules", "@openai", "codex", "node_modules", $"@openai", $"codex-{pkgSuffix}", "vendor", triple, "bin", "codex.exe"),
                Path.Combine(shimDir, "node_modules", "@openai", $"codex-{pkgSuffix}", "vendor", triple, "bin", "codex.exe"),
                Path.Combine(shimDir, "node_modules", "@openai", "codex", "vendor", triple, "bin", "codex.exe")
            ];

            foreach (var candidate in candidates)
            {
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        catch (Exception)
        {
        }

        return null;
    }

    private static ResolvedCodexCommand ResolveExecutableForAppServer(
        string executable,
        IReadOnlyList<string> arguments)
    {
        if (!OperatingSystem.IsWindows())
            return new(executable, null, null, MissingExplicitFile: false);

        if (string.IsNullOrWhiteSpace(executable) || executable.IndexOfAny(['"', '\r', '\n', '\0']) >= 0)
            return new(executable, null, null, MissingExplicitFile: false, InvalidBatchCommand: true);

        bool hasPathSeparator = executable.Contains(Path.DirectorySeparatorChar) ||
                                executable.Contains(Path.AltDirectorySeparatorChar) ||
                                Path.IsPathRooted(executable);

        if (hasPathSeparator)
        {
            if (!File.Exists(executable))
                return new(executable, null, null, MissingExplicitFile: true);

            if (IsBatchShim(executable))
            {
                if (TryResolveNpmVendorCodexBinary(executable) is { } vendorExe)
                    return new(vendorExe, null, null, MissingExplicitFile: false);

                if (!AllArgumentsSafeForCmd(arguments))
                    return new(executable, null, null, MissingExplicitFile: false, InvalidBatchCommand: true);

                return new(GetComSpec(), BuildCmdBatchArguments(arguments), executable, MissingExplicitFile: false);
            }

            return new(executable, null, null, MissingExplicitFile: false);
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            bool hasExtension = Path.HasExtension(executable);
            string[] extensions = hasExtension ? [""] : [".exe", ".cmd", ".bat"];

            foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string dir = rawDir.Trim().Trim('"');
                if (dir.Length == 0)
                    continue;

                foreach (var ext in extensions)
                {
                    try
                    {
                        string candidate = Path.Combine(dir, executable + ext);
                        if (!File.Exists(candidate))
                            continue;

                        if (IsBatchShim(candidate))
                        {
                            if (TryResolveNpmVendorCodexBinary(candidate) is { } vendorExe)
                                return new(vendorExe, null, null, MissingExplicitFile: false);

                            if (AllArgumentsSafeForCmd(arguments))
                                return new(GetComSpec(), BuildCmdBatchArguments(arguments), candidate, MissingExplicitFile: false);
                            continue;
                        }

                        return new(candidate, null, null, MissingExplicitFile: false);
                    }
                    catch (ArgumentException)
                    {
                    }
                }
            }
        }

        return new(executable, null, null, MissingExplicitFile: false);
    }

    private static bool IsBatchShim(string path) =>
        path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

    private static string BuildCmdBatchArguments(IReadOnlyList<string> arguments) =>
        arguments.Count == 0
            ? $"/d /v:off /s /c \"\"%{CmdBatchShimEnvVar}%\"\""
            : $"/d /v:off /s /c \"\"%{CmdBatchShimEnvVar}%\" {string.Join(' ', arguments)}\"";

    private static bool AllArgumentsSafeForCmd(IReadOnlyList<string> arguments) =>
        arguments.All(arg => arg.Length > 0 && arg.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '='));

    private static string GetComSpec() =>
        Path.Combine(Environment.SystemDirectory, "cmd.exe");
}

public sealed class CodexAppServerClient : IAsyncDisposable
{
    private readonly ICodexRpcTransport _transport;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Channel<(string Method, JsonElement Params)> _notifications =
        Channel.CreateUnbounded<(string Method, JsonElement Params)>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = true
        });
    private readonly CancellationTokenSource _readerCts = new();
    private readonly Task _readerLoopTask;
    private Func<CodexApprovalRequest, CancellationToken, Task<CodexApprovalDecision>>? _approvalHandler;
    private Func<CodexDynamicToolCallRequest, CancellationToken, Task<CodexDynamicToolCallResult>>? _dynamicToolHandler;
    private Action<CodexRateLimitsSnapshot>? _rateLimitsObserver;
    private long _nextId;
    private int _disposed;

    public CodexAppServerClient(
        ICodexRpcTransport transport,
        Func<CodexApprovalRequest, CancellationToken, Task<CodexApprovalDecision>>? approvalHandler = null,
        Action<CodexRateLimitsSnapshot>? rateLimitsObserver = null,
        Func<CodexDynamicToolCallRequest, CancellationToken, Task<CodexDynamicToolCallResult>>? dynamicToolHandler = null)
    {
        ArgumentNullException.ThrowIfNull(transport);
        _transport = transport;
        _approvalHandler = approvalHandler;
        _rateLimitsObserver = rateLimitsObserver;
        _dynamicToolHandler = dynamicToolHandler;
        _readerLoopTask = Task.Run(() => ReadLoopAsync(_readerCts.Token));
    }

    public string ServerUserAgent { get; private set; } = "";

    public void SetApprovalHandler(Func<CodexApprovalRequest, CancellationToken, Task<CodexApprovalDecision>>? handler) =>
        _approvalHandler = handler;

    public void SetDynamicToolHandler(Func<CodexDynamicToolCallRequest, CancellationToken, Task<CodexDynamicToolCallResult>>? handler) =>
        _dynamicToolHandler = handler;

    public void SetRateLimitsObserver(Action<CodexRateLimitsSnapshot>? observer) =>
        _rateLimitsObserver = observer;

    public static async Task<CodexAppServerClient> StartAsync(
        string? customExecutablePath = null,
        string? workingDirectory = null,
        Func<CodexApprovalRequest, CancellationToken, Task<CodexApprovalDecision>>? approvalHandler = null,
        Action<CodexRateLimitsSnapshot>? rateLimitsObserver = null,
        CancellationToken cancellationToken = default)
    {
        var transport = CodexProcessTransport.Start(customExecutablePath, workingDirectory);
        var client = new CodexAppServerClient(transport, approvalHandler, rateLimitsObserver);
        try
        {
            await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        var initResult = await SendRequestAsync(
            "initialize",
            new
            {
                clientInfo = new
                {
                    name = "kittex",
                    title = "Kittex",
                    version = "0.1.0"
                },
                capabilities = new
                {
                    experimentalApi = true,
                    requestAttestation = false
                }
            },
            cancellationToken).ConfigureAwait(false);

        if (initResult.ValueKind == JsonValueKind.Object &&
            initResult.TryGetProperty("userAgent", out var ua) &&
            ua.ValueKind == JsonValueKind.String)
        {
            ServerUserAgent = ua.GetString() ?? "";
        }

        string initializedJson = JsonSerializer.Serialize(new { method = "initialized" });
        await _transport.WriteLineAsync(initializedJson, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CodexAccountSnapshot> ReadAccountAsync(bool refreshToken = false, CancellationToken cancellationToken = default)
    {
        var result = await SendRequestAsync(
            "account/read",
            new { refreshToken },
            cancellationToken).ConfigureAwait(false);

        return ParseAccountSnapshot(result);
    }

    public async Task<CodexLoginChallenge> StartChatGptLoginAsync(CancellationToken cancellationToken = default)
    {
        var result = await SendRequestAsync(
            "account/login/start",
            new { type = "chatgpt" },
            cancellationToken).ConfigureAwait(false);

        string? loginId = TryGetString(result, "loginId");
        string? authUrl = TryGetString(result, "authUrl");
        if (string.IsNullOrWhiteSpace(loginId) || string.IsNullOrWhiteSpace(authUrl))
        {
            throw new ProviderException(
                ProviderErrorKind.InvalidResponse,
                "Codex app server did not return a valid ChatGPT sign-in URL.");
        }

        if (!Uri.TryCreate(authUrl, UriKind.Absolute, out var parsedUri) ||
            !string.Equals(parsedUri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
        {
            throw new ProviderException(
                ProviderErrorKind.OriginMismatch,
                "Codex app server returned a non-HTTPS sign-in URL.");
        }

        return new CodexLoginChallenge(loginId, authUrl);
    }

    public async Task<CodexLoginCompletion> WaitForLoginCompletionAsync(
        string expectedLoginId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedLoginId);
        await foreach (var (method, payload) in _notifications.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!string.Equals(method, "account/login/completed", StringComparison.Ordinal))
                continue;

            string? loginId = TryGetString(payload, "loginId");
            if (loginId is not null && !string.Equals(loginId, expectedLoginId, StringComparison.Ordinal))
                continue;

            bool success = payload.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
            string? error = TryGetString(payload, "error");
            return new CodexLoginCompletion(loginId, success, error);
        }

        throw new ProviderException(
            ProviderErrorKind.Incomplete,
            "Codex app server closed before ChatGPT sign-in finished.");
    }

    public async Task CancelLoginAsync(string loginId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(loginId);
        _ = await SendRequestAsync(
            "account/login/cancel",
            new { loginId },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task LogoutAsync(CancellationToken cancellationToken = default)
    {
        _ = await SendRequestAsync("account/logout", new { }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<CodexModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
    {
        var models = new List<CodexModelInfo>();
        string? cursor = null;

        try
        {
            for (int page = 0; page < 10; page++)
            {
                var result = await SendRequestAsync(
                    "model/list",
                    new { cursor, includeHidden = false, limit = 50 },
                    cancellationToken).ConfigureAwait(false);

                if (result.ValueKind == JsonValueKind.Object &&
                    result.TryGetProperty("data", out var data) &&
                    data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        string? id = TryGetString(item, "model") ?? TryGetString(item, "id");
                        if (string.IsNullOrWhiteSpace(id))
                            continue;

                        string displayName = TryGetString(item, "displayName") ?? id;
                        string description = TryGetString(item, "description") ?? "";
                        bool isDefault = item.TryGetProperty("isDefault", out var def) && def.ValueKind == JsonValueKind.True;
                        bool supportsImages = true;
                        if (item.TryGetProperty("inputModalities", out var modalities) && modalities.ValueKind == JsonValueKind.Array)
                        {
                            supportsImages = modalities.EnumerateArray()
                                .Any(m => m.ValueKind == JsonValueKind.String &&
                                          string.Equals(m.GetString(), "image", StringComparison.OrdinalIgnoreCase));
                        }

                        models.Add(new CodexModelInfo(id, id, displayName, description, isDefault, supportsImages));
                    }
                }

                cursor = TryGetString(result, "nextCursor");
                if (string.IsNullOrWhiteSpace(cursor))
                    break;
            }
        }
        catch (ProviderServiceException ex) when (ex.Kind == ProviderErrorKind.RequestRejected)
        {
            // Older or minimal Codex app-server builds without model/list fall back to curated Codex presets.
        }

        if (models.Count == 0)
        {
            var curated = ProviderModelCatalog.GetCuratedModels("codex");
            for (int i = 0; i < curated.Count; i++)
            {
                string id = curated[i];
                models.Add(new CodexModelInfo(id, id, id, "", IsDefault: i == 0, SupportsImages: true));
            }
        }

        return models;
    }

    public static string? ResolveTurnEffort(ThinkingEffort thinkingEffort) => thinkingEffort switch
    {
        ThinkingEffort.Low => "low",
        ThinkingEffort.Medium => "medium",
        ThinkingEffort.High => "high",
        ThinkingEffort.ExtraHigh => "xhigh",
        _ => null
    };

    public async Task<CodexRateLimitsSnapshot?> ReadRateLimitsAsync(CancellationToken cancellationToken = default)
    {
        var result = await SendRequestAsync("account/rateLimits/read", new { }, cancellationToken).ConfigureAwait(false);
        var parsed = ParseRateLimitsSnapshot(result);
        if (parsed is not null)
            _rateLimitsObserver?.Invoke(parsed);
        return parsed;
    }

    public async Task<CodexStatusSnapshot> InspectStatusAsync(CancellationToken cancellationToken = default)
    {
        var account = await ReadAccountAsync(refreshToken: false, cancellationToken).ConfigureAwait(false);
        if (!account.IsSignedIn && account.RequiresOpenaiAuth)
        {
            return new CodexStatusSnapshot(ServerUserAgent, account, RateLimits: null, Models: []);
        }

        var models = await ListModelsAsync(cancellationToken).ConfigureAwait(false);
        CodexRateLimitsSnapshot? limits = null;
        try
        {
            limits = await ReadRateLimitsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderServiceException)
        {
            // API-key or non-subscription Codex modes may not expose ChatGPT rateLimits.
        }

        return new CodexStatusSnapshot(ServerUserAgent, account, limits, models);
    }

    public async Task<string> StartThreadAsync(
        string? model,
        string? workingDirectory,
        string? developerInstructions = null,
        string approvalPolicy = "untrusted",
        string? sandboxMode = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<ChatToolDefinition>? dynamicTools = null)
    {
        string effectiveSandbox = sandboxMode ??
            (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
                ? "workspace-write"
                : "read-only");

        string? normalizedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
        string? normalizedCwd = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? Path.GetFullPath(workingDirectory)
            : null;
        string? normalizedInstructions = string.IsNullOrWhiteSpace(developerInstructions) ? null : developerInstructions;

        object wireParams;
        if (dynamicTools is { Count: > 0 })
        {
            var wireTools = new List<object>(dynamicTools.Count);
            foreach (var tool in dynamicTools)
            {
                using var schemaDoc = JsonDocument.Parse(
                    string.IsNullOrWhiteSpace(tool.ParametersJsonSchema) ? """{"type":"object"}""" : tool.ParametersJsonSchema);
                wireTools.Add(new
                {
                    name = tool.Name,
                    description = tool.Description,
                    inputSchema = schemaDoc.RootElement.Clone()
                });
            }

            wireParams = new
            {
                model = normalizedModel,
                cwd = normalizedCwd,
                approvalPolicy,
                sandbox = effectiveSandbox,
                developerInstructions = normalizedInstructions,
                dynamicTools = wireTools
            };
        }
        else
        {
            wireParams = new
            {
                model = normalizedModel,
                cwd = normalizedCwd,
                approvalPolicy,
                sandbox = effectiveSandbox,
                developerInstructions = normalizedInstructions
            };
        }

        var result = await SendRequestAsync(
            "thread/start",
            wireParams,
            cancellationToken).ConfigureAwait(false);

        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("thread", out var threadEl) &&
            TryGetString(threadEl, "id") is { Length: > 0 } threadId)
        {
            return threadId;
        }

        throw new ProviderException(
            ProviderErrorKind.InvalidResponse,
            "Codex app server did not return a thread ID from thread/start.");
    }

    public async IAsyncEnumerable<StreamEvent> StreamTurnAsync(
        string threadId,
        IReadOnlyList<object> inputItems,
        string? model,
        string? workingDirectory,
        string approvalPolicy = "untrusted",
        Action<CodexApprovalRequest, CodexApprovalDecision>? onApprovalResolved = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        Action<string, JsonElement>? onNotification = null,
        ThinkingEffort thinkingEffort = ThinkingEffort.Default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentNullException.ThrowIfNull(inputItems);

        var approvalAuditQueue = new ConcurrentQueue<string>();
        var previousApprovalHandler = _approvalHandler;

        _approvalHandler = async (request, ct) =>
        {
            var decision = previousApprovalHandler is not null
                ? await previousApprovalHandler(request, ct).ConfigureAwait(false)
                : CodexApprovalDecision.Decline;

            onApprovalResolved?.Invoke(request, decision);
            string kindText = request.Kind == CodexApprovalKind.CommandExecution ? "command" : "file change";
            string targetText = request.Kind == CodexApprovalKind.CommandExecution
                ? (request.Command ?? "(command)")
                : (request.GrantRoot ?? request.Reason ?? "(workspace file)");
            if (targetText.Length > 100)
                targetText = targetText[..97] + "...";
            string decisionText = decision switch
            {
                CodexApprovalDecision.Accept => "approved once",
                CodexApprovalDecision.AcceptForSession => "approved for session",
                CodexApprovalDecision.Cancel => "cancelled",
                _ => "declined"
            };
            approvalAuditQueue.Enqueue($"\n[Codex approval · {kindText} {decisionText}: {targetText}]\n");
            return decision;
        };

        string? turnId = null;
        try
        {
            string? normalizedCwd = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
                ? Path.GetFullPath(workingDirectory)
                : null;
            string? normalizedModel = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
            string? effortWire = ResolveTurnEffort(thinkingEffort);

            object turnStartParams = effortWire is not null
                ? new
                {
                    threadId,
                    cwd = normalizedCwd,
                    model = normalizedModel,
                    effort = effortWire,
                    approvalPolicy,
                    input = inputItems
                }
                : new
                {
                    threadId,
                    cwd = normalizedCwd,
                    model = normalizedModel,
                    approvalPolicy,
                    input = inputItems
                };

            var turnStartResult = await SendRequestAsync(
                "turn/start",
                turnStartParams,
                cancellationToken).ConfigureAwait(false);

            if (turnStartResult.ValueKind == JsonValueKind.Object &&
                turnStartResult.TryGetProperty("turn", out var turnEl))
            {
                turnId = TryGetString(turnEl, "id");
            }

            using var interruptReg = cancellationToken.Register(() =>
            {
                if (!string.IsNullOrWhiteSpace(turnId))
                {
                    _ = InterruptTurnFireAndForgetAsync(threadId, turnId);
                }
            });

            TokenUsage? latestUsage = null;
            bool emittedUsage = false;
            var assembledDelta = new StringBuilder();

            await foreach (var (method, payload) in _notifications.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                while (approvalAuditQueue.TryDequeue(out var auditLine))
                {
                    yield return new StreamEvent(auditLine);
                }

                string? notifThreadId = TryGetString(payload, "threadId");
                if (notifThreadId is not null && !string.Equals(notifThreadId, threadId, StringComparison.Ordinal))
                    continue;

                onNotification?.Invoke(method, payload);

                switch (method)
                {
                    case "item/agentMessage/delta":
                    {
                        string? delta = TryGetString(payload, "delta");
                        if (!string.IsNullOrEmpty(delta))
                        {
                            assembledDelta.Append(delta);
                            yield return new StreamEvent(delta);
                        }
                        break;
                    }

                    case "thread/tokenUsage/updated":
                    {
                        if (TryParseTokenUsage(payload) is { } usage)
                        {
                            latestUsage = usage;
                            emittedUsage = true;
                            yield return new StreamEvent("", usage);
                        }
                        break;
                    }

                    case "turn/completed":
                    {
                        while (approvalAuditQueue.TryDequeue(out var trailingAudit))
                        {
                            yield return new StreamEvent(trailingAudit);
                        }

                        if (payload.TryGetProperty("turn", out var completedTurn) &&
                            completedTurn.ValueKind == JsonValueKind.Object)
                        {
                            // Fallback if the model emitted a completed agentMessage item without prior streaming deltas
                            if (assembledDelta.Length == 0 &&
                                completedTurn.TryGetProperty("items", out var itemsEl) &&
                                itemsEl.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var item in itemsEl.EnumerateArray())
                                {
                                    if (string.Equals(TryGetString(item, "type"), "agentMessage", StringComparison.Ordinal) &&
                                        TryGetString(item, "text") is { Length: > 0 } fullText)
                                    {
                                        assembledDelta.Append(fullText);
                                        yield return new StreamEvent(fullText);
                                    }
                                }
                            }

                            string status = TryGetString(completedTurn, "status") ?? "completed";
                            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
                            {
                                throw MapTurnFailureException(completedTurn);
                            }

                            if (string.Equals(status, "interrupted", StringComparison.OrdinalIgnoreCase))
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                throw new ProviderException(
                                    ProviderErrorKind.Incomplete,
                                    "The Codex turn was interrupted before completion.");
                            }
                        }

                        if (latestUsage is not null && !emittedUsage)
                            yield return new StreamEvent("", latestUsage);

                        yield break;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new ProviderException(
                ProviderErrorKind.Incomplete,
                "Codex app server stream ended before the turn completed.");
        }
        finally
        {
            _approvalHandler = previousApprovalHandler;
        }
    }

    public async Task InterruptTurnAsync(string threadId, string turnId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(turnId);
        _ = await SendRequestAsync(
            "turn/interrupt",
            new { threadId, turnId },
            cancellationToken).ConfigureAwait(false);
    }

    private async Task InterruptTurnFireAndForgetAsync(string threadId, string turnId)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await InterruptTurnAsync(threadId, turnId, cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private async Task<JsonElement> SendRequestAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken)
    {
        long id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, tcs))
            throw new InvalidOperationException("Duplicate JSON-RPC request ID.");

        string requestJson = parameters is null
            ? JsonSerializer.Serialize(new { id, method })
            : JsonSerializer.Serialize(new { id, method, @params = parameters });

        try
        {
            await _transport.WriteLineAsync(requestJson, cancellationToken).ConfigureAwait(false);
            using var reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        Exception? fatalError = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await _transport.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                    break;

                string trimmed = line.Trim();
                if (trimmed.Length == 0)
                    continue;

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(trimmed);
                }
                catch (JsonException)
                {
                    continue;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        continue;

                    bool hasId = root.TryGetProperty("id", out var idElement) &&
                                 idElement.ValueKind is JsonValueKind.Number or JsonValueKind.String;
                    bool hasMethod = root.TryGetProperty("method", out var methodElement) &&
                                     methodElement.ValueKind == JsonValueKind.String;

                    if (hasId && hasMethod)
                    {
                        string serverMethod = methodElement.GetString()!;
                        JsonElement idClone = idElement.Clone();
                        JsonElement paramsClone = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                        _ = Task.Run(() => HandleServerRequestAsync(idClone, serverMethod, paramsClone, cancellationToken), CancellationToken.None);
                    }
                    else if (hasId)
                    {
                        if (TryExtractNumericId(idElement, out long responseId) &&
                            _pending.TryRemove(responseId, out var waiter))
                        {
                            if (root.TryGetProperty("error", out var errorEl) && errorEl.ValueKind == JsonValueKind.Object)
                            {
                                waiter.TrySetException(MapRpcErrorException(errorEl));
                            }
                            else if (root.TryGetProperty("result", out var resultEl))
                            {
                                waiter.TrySetResult(resultEl.Clone());
                            }
                            else
                            {
                                waiter.TrySetResult(default);
                            }
                        }
                    }
                    else if (hasMethod)
                    {
                        string notifMethod = methodElement.GetString()!;
                        JsonElement notifParams = root.TryGetProperty("params", out var np) ? np.Clone() : default;

                        if (string.Equals(notifMethod, "account/rateLimits/updated", StringComparison.Ordinal) &&
                            notifParams.ValueKind == JsonValueKind.Object)
                        {
                            var updatedLimits = ParseRateLimitsSnapshot(notifParams);
                            if (updatedLimits is not null)
                                _rateLimitsObserver?.Invoke(updatedLimits);
                        }

                        _notifications.Writer.TryWrite((notifMethod, notifParams));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            fatalError = ex;
        }
        finally
        {
            string tail = _transport.GetDiagnosticTail();
            string message = string.IsNullOrWhiteSpace(tail)
                ? "Codex app server exited unexpectedly."
                : "Codex app server exited unexpectedly.";
            var closedEx = fatalError as ProviderServiceException
                ?? new ProviderException(ProviderErrorKind.Unavailable, message, fatalError);

            foreach (var pair in _pending)
            {
                if (_pending.TryRemove(pair.Key, out var waiter))
                    waiter.TrySetException(closedEx);
            }

            _notifications.Writer.TryComplete();
        }
    }

    private async Task HandleServerRequestAsync(
        JsonElement rawId,
        string method,
        JsonElement parameters,
        CancellationToken cancellationToken)
    {
        object rawIdValue = rawId.ValueKind == JsonValueKind.Number && rawId.TryGetInt64(out long numId)
            ? numId
            : (object)(rawId.GetString() ?? "");
        string idKey = Convert.ToString(rawIdValue, CultureInfo.InvariantCulture) ?? "";

        try
        {
            if (method is "item/commandExecution/requestApproval" or "item/fileChange/requestApproval")
            {
                var kind = method == "item/commandExecution/requestApproval"
                    ? CodexApprovalKind.CommandExecution
                    : CodexApprovalKind.FileChange;

                var request = new CodexApprovalRequest(
                    RequestIdKey: idKey,
                    Kind: kind,
                    ThreadId: TryGetString(parameters, "threadId") ?? "",
                    TurnId: TryGetString(parameters, "turnId") ?? "",
                    ItemId: TryGetString(parameters, "itemId") ?? "",
                    Command: TryGetString(parameters, "command"),
                    WorkingDirectory: TryGetString(parameters, "cwd"),
                    Reason: TryGetString(parameters, "reason"),
                    GrantRoot: TryGetString(parameters, "grantRoot"));

                var handler = _approvalHandler;
                CodexApprovalDecision decision;
                if (handler is not null)
                {
                    try
                    {
                        decision = await handler(request, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        decision = CodexApprovalDecision.Cancel;
                    }
                }
                else
                {
                    decision = CodexApprovalDecision.Decline;
                }

                string wireDecision = decision switch
                {
                    CodexApprovalDecision.Accept => "accept",
                    CodexApprovalDecision.AcceptForSession => "acceptForSession",
                    CodexApprovalDecision.Cancel => "cancel",
                    _ => "decline"
                };

                string responseJson = JsonSerializer.Serialize(new
                {
                    id = rawIdValue,
                    result = new { decision = wireDecision }
                });
                await _transport.WriteLineAsync(responseJson, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (method is "execCommandApproval" or "applyPatchApproval")
            {
                var kind = method == "execCommandApproval"
                    ? CodexApprovalKind.CommandExecution
                    : CodexApprovalKind.FileChange;

                string? commandText = null;
                if (parameters.ValueKind == JsonValueKind.Object &&
                    parameters.TryGetProperty("command", out var cmdArr) &&
                    cmdArr.ValueKind == JsonValueKind.Array)
                {
                    commandText = string.Join(' ', cmdArr.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()));
                }

                var request = new CodexApprovalRequest(
                    RequestIdKey: idKey,
                    Kind: kind,
                    ThreadId: TryGetString(parameters, "conversationId") ?? "",
                    TurnId: TryGetString(parameters, "callId") ?? "",
                    ItemId: TryGetString(parameters, "callId") ?? "",
                    Command: commandText,
                    WorkingDirectory: TryGetString(parameters, "cwd"),
                    Reason: TryGetString(parameters, "reason"),
                    GrantRoot: TryGetString(parameters, "grantRoot"));

                var handler = _approvalHandler;
                CodexApprovalDecision decision;
                if (handler is not null)
                {
                    try
                    {
                        decision = await handler(request, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        decision = CodexApprovalDecision.Cancel;
                    }
                }
                else
                {
                    decision = CodexApprovalDecision.Decline;
                }

                string legacyDecision = decision switch
                {
                    CodexApprovalDecision.Accept => "approved",
                    CodexApprovalDecision.AcceptForSession => "approved_for_session",
                    CodexApprovalDecision.Cancel => "abort",
                    _ => "denied"
                };

                string responseJson = JsonSerializer.Serialize(new
                {
                    id = rawIdValue,
                    result = new { decision = legacyDecision }
                });
                await _transport.WriteLineAsync(responseJson, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            if (method is "item/tool/call" or "tool/call")
            {
                string threadId = TryGetString(parameters, "threadId") ?? "";
                string turnId = TryGetString(parameters, "turnId") ?? "";
                string callId = TryGetString(parameters, "callId") ?? TryGetString(parameters, "id") ?? idKey;
                string toolName = TryGetString(parameters, "tool") ?? TryGetString(parameters, "name") ?? "";
                string argsJson = "{}";
                if (parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("arguments", out var argsEl))
                {
                    argsJson = argsEl.ValueKind switch
                    {
                        JsonValueKind.String => argsEl.GetString() ?? "{}",
                        JsonValueKind.Object => argsEl.GetRawText(),
                        _ => "{}"
                    };
                }

                var dynHandler = _dynamicToolHandler;
                CodexDynamicToolCallResult toolResult;
                if (dynHandler is not null)
                {
                    try
                    {
                        var toolReq = new CodexDynamicToolCallRequest(
                            RequestIdKey: idKey,
                            ThreadId: threadId,
                            TurnId: turnId,
                            CallId: callId,
                            ToolName: toolName,
                            ArgumentsJson: argsJson);
                        toolResult = await dynHandler(toolReq, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        toolResult = new CodexDynamicToolCallResult(
                            JsonSerializer.Serialize(new { ok = false, errorCode = "cancelled", message = "Tool call cancelled." }),
                            Success: false);
                    }
                    catch (Exception ex)
                    {
                        toolResult = new CodexDynamicToolCallResult(
                            JsonSerializer.Serialize(new { ok = false, errorCode = "tool_execution_failed", message = ex.Message }),
                            Success: false);
                    }
                }
                else
                {
                    toolResult = new CodexDynamicToolCallResult(
                        JsonSerializer.Serialize(new { ok = false, errorCode = "unsupported_tool", message = $"No dynamic tool handler registered for '{toolName}'." }),
                        Success: false);
                }

                string responseJson = JsonSerializer.Serialize(new
                {
                    id = rawIdValue,
                    result = new
                    {
                        contentItems = new object[]
                        {
                            new
                            {
                                type = "inputText",
                                text = toolResult.OutputText
                            }
                        },
                        success = toolResult.Success
                    }
                });
                await _transport.WriteLineAsync(responseJson, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            string unsupportedJson = JsonSerializer.Serialize(new
            {
                id = rawIdValue,
                error = new
                {
                    code = -32601,
                    message = $"Unsupported server request '{method}'."
                }
            });
            await _transport.WriteLineAsync(unsupportedJson, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    internal static CodexAccountSnapshot ParseAccountSnapshot(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
            return new CodexAccountSnapshot(null, null, null, null, RequiresOpenaiAuth: true);

        bool requiresAuth = !result.TryGetProperty("requiresOpenaiAuth", out var reqEl) ||
                            reqEl.ValueKind != JsonValueKind.False;

        if (!result.TryGetProperty("account", out var acctEl) || acctEl.ValueKind != JsonValueKind.Object)
            return new CodexAccountSnapshot(null, null, null, null, requiresAuth);

        return new CodexAccountSnapshot(
            AuthType: TryGetString(acctEl, "type"),
            PlanType: TryGetString(acctEl, "planType"),
            Email: TryGetString(acctEl, "email"),
            WorkspaceName: TryGetString(acctEl, "workspaceName"),
            RequiresOpenaiAuth: requiresAuth);
    }

    internal static CodexRateLimitsSnapshot? ParseRateLimitsSnapshot(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object)
            return null;

        bool? ordinaryAllowed = result.TryGetProperty("ordinaryUsageAllowed", out var ordEl)
            ? ordEl.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;

        int? resetCreditsCount = null;
        if (result.TryGetProperty("rateLimitResetCredits", out var rcEl) &&
            rcEl.ValueKind == JsonValueKind.Object &&
            rcEl.TryGetProperty("availableCount", out var countEl) &&
            countEl.TryGetInt32(out int countVal))
        {
            resetCreditsCount = countVal;
        }

        JsonElement limitsObj = result.TryGetProperty("rateLimits", out var inner) && inner.ValueKind == JsonValueKind.Object
            ? inner
            : result;

        string? planType = TryGetString(limitsObj, "planType");
        bool? spendControlReached = limitsObj.TryGetProperty("spendControlReached", out var scEl)
            ? scEl.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            }
            : null;

        var primary = limitsObj.TryGetProperty("primary", out var primEl) && primEl.ValueKind == JsonValueKind.Object
            ? ParseRateWindow(primEl)
            : null;
        var secondary = limitsObj.TryGetProperty("secondary", out var secEl) && secEl.ValueKind == JsonValueKind.Object
            ? ParseRateWindow(secEl)
            : null;

        if (ordinaryAllowed is null && planType is null && primary is null && secondary is null && spendControlReached is null)
            return null;

        return new CodexRateLimitsSnapshot(
            OrdinaryUsageAllowed: ordinaryAllowed,
            PlanType: planType,
            Primary: primary,
            Secondary: secondary,
            SpendControlReached: spendControlReached,
            AvailableResetCredits: resetCreditsCount);
    }

    private static CodexRateLimitWindowSnapshot ParseRateWindow(JsonElement windowEl)
    {
        int usedPercent = windowEl.TryGetProperty("usedPercent", out var up) && up.TryGetInt32(out int pct)
            ? Math.Clamp(pct, 0, 100)
            : 0;
        long? durationMins = windowEl.TryGetProperty("windowDurationMins", out var wd) && wd.TryGetInt64(out long mins)
            ? mins
            : null;
        long? resetsAt = windowEl.TryGetProperty("resetsAt", out var ra) && ra.TryGetInt64(out long ts)
            ? ts
            : null;
        return new CodexRateLimitWindowSnapshot(usedPercent, durationMins, resetsAt);
    }

    private static TokenUsage? TryParseTokenUsage(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("tokenUsage", out var tu) ||
            tu.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonElement bucket = tu.TryGetProperty("last", out var lastEl) && lastEl.ValueKind == JsonValueKind.Object
            ? lastEl
            : tu.TryGetProperty("total", out var totalEl) && totalEl.ValueKind == JsonValueKind.Object
                ? totalEl
                : default;

        if (bucket.ValueKind != JsonValueKind.Object)
            return null;

        long? input = bucket.TryGetProperty("inputTokens", out var inEl) && inEl.TryGetInt64(out long inVal) ? inVal : null;
        long? output = bucket.TryGetProperty("outputTokens", out var outEl) && outEl.TryGetInt64(out long outVal) ? outVal : null;
        return input is not null || output is not null ? new TokenUsage(input, output) : null;
    }

    private static ProviderException MapTurnFailureException(JsonElement completedTurn)
    {
        string message = "The Codex Work session turn failed.";
        string? code = null;

        if (completedTurn.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
        {
            if (TryGetString(errEl, "message") is { Length: > 0 } errMsg)
                message = errMsg;

            if (errEl.TryGetProperty("codexErrorInfo", out var infoEl))
            {
                if (infoEl.ValueKind == JsonValueKind.String)
                {
                    code = infoEl.GetString();
                }
                else if (infoEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in infoEl.EnumerateObject())
                    {
                        code = prop.Name;
                        break;
                    }
                }
            }
        }

        ProviderErrorKind kind = code switch
        {
            "usageLimitExceeded" or "sessionBudgetExceeded" or "rateLimitExceeded" => ProviderErrorKind.QuotaExhausted,
            "apiKeySpendLimitExceeded" or "projectSpendLimitExceeded" or "organizationSpendLimitExceeded" => ProviderErrorKind.BalanceExhausted,
            "unauthorized" => ProviderErrorKind.Authentication,
            "contextWindowExceeded" => ProviderErrorKind.ContextTooLarge,
            "serverOverloaded" or "flexUnavailable" or "policyCapacityUnavailable" or
            "httpConnectionFailed" or "responseStreamConnectionFailed" or "responseStreamDisconnected" => ProviderErrorKind.Unavailable,
            _ => ClassifyMessageErrorKind(message)
        };

        if (kind == ProviderErrorKind.QuotaExhausted)
        {
            message = $"{message} Paid API fallback is paused — explicitly select a paid API connection if you want to continue on API billing.";
        }

        return new ProviderException(kind, message);
    }

    private static ProviderException MapRpcErrorException(JsonElement errorEl)
    {
        string message = TryGetString(errorEl, "message") ?? "Codex app server rejected the request.";
        var kind = ClassifyMessageErrorKind(message);
        return new ProviderException(kind, message);
    }

    private static ProviderErrorKind ClassifyMessageErrorKind(string message)
    {
        string lower = message.ToLowerInvariant();
        if (lower.Contains("usage limit", StringComparison.Ordinal) ||
            lower.Contains("quota", StringComparison.Ordinal) ||
            lower.Contains("rate limit", StringComparison.Ordinal))
        {
            return ProviderErrorKind.QuotaExhausted;
        }

        if (lower.Contains("sign in", StringComparison.Ordinal) ||
            lower.Contains("login", StringComparison.Ordinal) ||
            lower.Contains("unauthorized", StringComparison.Ordinal) ||
            lower.Contains("authentication", StringComparison.Ordinal))
        {
            return ProviderErrorKind.SessionInactive;
        }

        return ProviderErrorKind.RequestRejected;
    }

    private static bool TryExtractNumericId(JsonElement idElement, out long id)
    {
        if (idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out id))
            return true;
        if (idElement.ValueKind == JsonValueKind.String &&
            long.TryParse(idElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
        {
            return true;
        }

        id = 0;
        return false;
    }

    private static string? TryGetString(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _readerCts.Cancel();
        await _transport.DisposeAsync().ConfigureAwait(false);
        try
        {
            await _readerLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        _readerCts.Dispose();
    }
}

public sealed class CodexChatProvider : IChatProvider
{
    private readonly Func<CancellationToken, Task<CodexAppServerClient>> _clientFactory;
    private readonly string? _workingDirectory;
    private readonly string _approvalPolicy;
    private readonly Action<CodexAccountSnapshot, CodexRateLimitsSnapshot?>? _onSessionMetadata;
    private readonly Action<CodexApprovalRequest, CodexApprovalDecision>? _onApprovalResolved;

    public CodexChatProvider(
        string? customExecutablePath = null,
        string? workingDirectory = null,
        string approvalPolicy = "untrusted",
        Func<CodexApprovalRequest, CancellationToken, Task<CodexApprovalDecision>>? approvalHandler = null,
        Action<CodexAccountSnapshot, CodexRateLimitsSnapshot?>? onSessionMetadata = null,
        Action<CodexApprovalRequest, CodexApprovalDecision>? onApprovalResolved = null,
        Func<CancellationToken, Task<CodexAppServerClient>>? customClientFactory = null)
    {
        _workingDirectory = workingDirectory;
        _approvalPolicy = string.IsNullOrWhiteSpace(approvalPolicy) ? "untrusted" : approvalPolicy;
        _onSessionMetadata = onSessionMetadata;
        _onApprovalResolved = onApprovalResolved;
        _clientFactory = customClientFactory ?? (ct => CodexAppServerClient.StartAsync(
            customExecutablePath,
            workingDirectory,
            approvalHandler,
            limits =>
            {
                if (_lastAccount is not null)
                    _onSessionMetadata?.Invoke(_lastAccount, limits);
            },
            ct));
    }

    private CodexAccountSnapshot? _lastAccount;

    public async IAsyncEnumerable<StreamEvent> StreamAsync(
        ChatConnection connection,
        IReadOnlyList<ChatTurn> history,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(history);

        if (connection.LifecycleState == SessionLifecycleState.QuotaExhausted)
        {
            throw new ProviderException(
                ProviderErrorKind.QuotaExhausted,
                $"Subscription allowance on “{connection.DisplayName}” is exhausted. Paid API fallback is paused until you explicitly select a paid API profile.");
        }

        if (connection.LifecycleState != SessionLifecycleState.Active)
        {
            throw new ProviderException(
                ProviderErrorKind.SessionInactive,
                $"Connection “{connection.DisplayName}” is {ChatStore.FormatLifecycleState(connection.LifecycleState)}. Sign in or reactivate before starting a Codex turn.");
        }

        if (history.Count == 0 || history[^1].Role != "user")
        {
            throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                "Conversation history must end with a user message.");
        }

        string? effectiveWorkspace = !string.IsNullOrWhiteSpace(_workingDirectory) && Directory.Exists(_workingDirectory)
            ? _workingDirectory
            : !string.IsNullOrWhiteSpace(connection.WorkspaceId) && Directory.Exists(connection.WorkspaceId)
                ? connection.WorkspaceId
                : null;

        await using var client = await _clientFactory(cancellationToken).ConfigureAwait(false);
        var account = await client.ReadAccountAsync(refreshToken: false, cancellationToken).ConfigureAwait(false);
        _lastAccount = account;

        if (!account.IsSignedIn && account.RequiresOpenaiAuth)
        {
            throw new ProviderException(
                ProviderErrorKind.SessionInactive,
                "ChatGPT sign-in is required in the Codex app server. Open Client / handoff or Connections to sign in with ChatGPT.");
        }

        CodexRateLimitsSnapshot? rateLimits = null;
        try
        {
            rateLimits = await client.ReadRateLimitsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderServiceException)
        {
        }

        _onSessionMetadata?.Invoke(account, rateLimits);

        if (rateLimits is { IsQuotaExhausted: true })
        {
            throw new ProviderException(
                ProviderErrorKind.QuotaExhausted,
                $"Codex subscription allowance is exhausted ({rateLimits.FormatSummary()}). Paid API fallback is paused until you explicitly switch to an API key connection.");
        }

        string? priorHistoryInstructions = BuildPriorHistoryInstructions(history);
        var inputItems = await BuildTurnInputItemsAsync(history[^1], cancellationToken).ConfigureAwait(false);

        string threadId = await client.StartThreadAsync(
            connection.Model,
            effectiveWorkspace,
            priorHistoryInstructions,
            _approvalPolicy,
            sandboxMode: null,
            cancellationToken).ConfigureAwait(false);

        await foreach (var ev in client.StreamTurnAsync(
                           threadId,
                           inputItems,
                           connection.Model,
                           effectiveWorkspace,
                           _approvalPolicy,
                           _onApprovalResolved,
                           cancellationToken,
                           thinkingEffort: connection.ThinkingEffort).ConfigureAwait(false))
        {
            yield return ev;
        }
    }

    private static string? BuildPriorHistoryInstructions(IReadOnlyList<ChatTurn> history)
    {
        if (history.Count <= 1)
            return null;

        var sb = new StringBuilder();
        sb.AppendLine("Prior conversation turns in this Kittex thread (continue naturally from the latest user request):");
        for (int i = 0; i < history.Count - 1; i++)
        {
            var turn = history[i];
            string speaker = turn.Role == "user" ? "User" : $"Assistant ({turn.Model})";
            sb.AppendLine($"[{speaker}]:");
            sb.AppendLine(turn.Text);
            sb.AppendLine();
        }

        return sb.ToString().Trim();
    }

    private static async Task<IReadOnlyList<object>> BuildTurnInputItemsAsync(
        ChatTurn userTurn,
        CancellationToken cancellationToken)
    {
        var items = new List<object>();
        var textBuilder = new StringBuilder(userTurn.Text ?? "");

        foreach (var attachment in userTurn.Attachments)
        {
            if (attachment.Kind == ChatAttachmentKind.Text)
            {
                byte[] bytes = await attachment.ReadBytesAsync(cancellationToken).ConfigureAwait(false);
                string decoded = Encoding.UTF8.GetString(bytes);
                if (textBuilder.Length > 0)
                    textBuilder.AppendLine().AppendLine();
                textBuilder.AppendLine($"--- Attached file: {attachment.FileName} ---");
                textBuilder.AppendLine(decoded);
                textBuilder.Append($"--- End attached file: {attachment.FileName} ---");
            }
            else if (attachment.Kind == ChatAttachmentKind.Image)
            {
                if (!string.IsNullOrWhiteSpace(attachment.StoragePath) && File.Exists(attachment.StoragePath))
                {
                    items.Add(new
                    {
                        type = "localImage",
                        path = Path.GetFullPath(attachment.StoragePath)
                    });
                }
                else
                {
                    byte[] bytes = await attachment.ReadBytesAsync(cancellationToken).ConfigureAwait(false);
                    string dataUrl = $"data:{attachment.MediaType};base64,{Convert.ToBase64String(bytes)}";
                    items.Add(new
                    {
                        type = "image",
                        url = dataUrl
                    });
                }
            }
        }

        string combinedText = textBuilder.ToString();
        if (!string.IsNullOrWhiteSpace(combinedText) || items.Count == 0)
        {
            items.Insert(0, new
            {
                type = "text",
                text = combinedText,
                text_elements = Array.Empty<object>()
            });
        }

        return items;
    }
}
