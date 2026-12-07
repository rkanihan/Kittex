using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed class DocumentWorkerClient : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _timerGate = new();
    private WorkerProcessSession? _session;
    private Timer? _idleTimer;
    private long _idleTimerGeneration;
    private int _activeRequests;
    private int _totalWorkerStarts;
    private int _disposed;

    public DocumentWorkerClient(DocumentWorkerOptions? options = null)
    {
        Options = options ?? new DocumentWorkerOptions();
        // Lazy start: zero processes spawned during construction.
    }

    public DocumentWorkerOptions Options { get; }

    public bool IsWorkerRunning => _session is { IsAlive: true };

    public int? CurrentWorkerPid => _session is { IsAlive: true } s ? s.Pid : null;

    public int TotalWorkerStarts => Volatile.Read(ref _totalWorkerStarts);

    public async Task<DocumentWorkerResponse> PingAsync(
        string? protocolVersionOverride = null,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteRawAsync(
            operation: "hello",
            payload: null,
            timeoutMs: Options.DefaultOperationTimeoutMs,
            maxMemoryBytes: Options.MaxMemoryBytes,
            protocolVersionOverride: protocolVersionOverride,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            CancelIdleTimer();
            if (_session is { } active)
            {
                _session = null;
                await active.GracefulStopAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<DocumentWorkerResponse> InjectFaultAsync(
        string faultKind,
        int? hangMs = null,
        long? allocateBytes = null,
        bool ignoreCancel = false,
        int? timeoutMs = null,
        long? maxMemoryBytes = null,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            faultKind,
            hangMs,
            allocateBytes,
            ignoreCancel
        }, DocumentWorkerProtocol.JsonOptions);

        return await ExecuteRawAsync(
            operation: "fault_inject",
            payload: payload,
            timeoutMs: timeoutMs ?? Options.DefaultOperationTimeoutMs,
            maxMemoryBytes: maxMemoryBytes ?? Options.MaxMemoryBytes,
            protocolVersionOverride: null,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<IngestedDocumentResult> IngestAsync(
        string fileName,
        string? mediaType,
        ReadOnlyMemory<byte> bytes,
        bool renderPagePreviews = false,
        CancellationToken cancellationToken = default)
    {
        var (result, _) = await IngestWithMetricsAsync(fileName, mediaType, bytes, cancellationToken, renderPagePreviews).ConfigureAwait(false);
        return result;
    }

    public async Task<(IngestedDocumentResult Result, long PeakMemoryBytes)> IngestWithMetricsAsync(
        string fileName,
        string? mediaType,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default,
        bool renderPagePreviews = false)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            fileName,
            mediaType,
            bytesBase64 = Convert.ToBase64String(bytes.Span),
            renderPagePreviews
        }, DocumentWorkerProtocol.JsonOptions);

        var resp = await ExecuteRawAsync(
            "ingest",
            payload,
            Options.DefaultOperationTimeoutMs,
            Options.MaxMemoryBytes,
            null,
            cancellationToken).ConfigureAwait(false);

        var result = resp.Result.HasValue
            ? JsonSerializer.Deserialize<IngestedDocumentResult>(resp.Result.Value.GetRawText(), DocumentWorkerProtocol.JsonOptions)
            : null;
        if (result is null)
            throw new DocumentWorkerException("worker_protocol_error", "Document worker returned an empty ingest result.");

        return (result, resp.PeakMemoryBytes);
    }

    public async Task<DocumentWorkerExecutionResult> CreateArtifactAsync(
        ArtifactFormat format,
        string title,
        string? fileName = null,
        string? content = null,
        JsonElement? spec = null,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            format = ArtifactFormatters.FormatArtifactFormat(format),
            title,
            fileName,
            content,
            spec
        }, DocumentWorkerProtocol.JsonOptions);

        var resp = await ExecuteRawAsync(
            "create",
            payload,
            Options.DefaultOperationTimeoutMs,
            Options.MaxMemoryBytes,
            null,
            cancellationToken).ConfigureAwait(false);

        return ParseExecutionResult(resp);
    }

    public async Task<DocumentWorkerExecutionResult> ReviseArtifactAsync(
        ArtifactFormat format,
        string title,
        string fileName,
        ReadOnlyMemory<byte> baseBytes,
        string? content = null,
        JsonElement? operations = null,
        CancellationToken cancellationToken = default)
    {
        var (res, _) = await ReviseWithMetricsAsync(format, title, fileName, baseBytes, content, operations, cancellationToken).ConfigureAwait(false);
        return res;
    }

    public async Task<(DocumentWorkerExecutionResult Result, long PeakMemoryBytes)> ReviseWithMetricsAsync(
        ArtifactFormat format,
        string title,
        string fileName,
        ReadOnlyMemory<byte> baseBytes,
        string? content = null,
        JsonElement? operations = null,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            format = ArtifactFormatters.FormatArtifactFormat(format),
            title,
            fileName,
            baseBytesBase64 = Convert.ToBase64String(baseBytes.Span),
            content,
            operations
        }, DocumentWorkerProtocol.JsonOptions);

        var resp = await ExecuteRawAsync(
            "revise",
            payload,
            Options.DefaultOperationTimeoutMs,
            Options.MaxMemoryBytes,
            null,
            cancellationToken).ConfigureAwait(false);

        return (ParseExecutionResult(resp), resp.PeakMemoryBytes);
    }

    public async Task<(ArtifactPreviewModel Preview, IReadOnlyList<byte[]> PagePreviewPngs)> RenderPreviewAsync(
        string fileName,
        ArtifactFormat? format,
        string? mediaType,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            fileName,
            format = format.HasValue ? ArtifactFormatters.FormatArtifactFormat(format.Value) : null,
            mediaType,
            bytesBase64 = Convert.ToBase64String(bytes.Span)
        }, DocumentWorkerProtocol.JsonOptions);

        var resp = await ExecuteRawAsync(
            "render_preview",
            payload,
            Options.DefaultOperationTimeoutMs,
            Options.MaxMemoryBytes,
            null,
            cancellationToken).ConfigureAwait(false);

        if (!resp.Result.HasValue || resp.Result.Value.ValueKind != JsonValueKind.Object)
            throw new DocumentWorkerException("worker_protocol_error", "Document worker returned an invalid preview payload.");

        var root = resp.Result.Value;
        var preview = root.TryGetProperty("preview", out var pEl)
            ? JsonSerializer.Deserialize<ArtifactPreviewModel>(pEl.GetRawText(), DocumentWorkerProtocol.JsonOptions)
            : null;
        if (preview is null)
            throw new DocumentWorkerException("worker_protocol_error", "Document worker preview payload was null.");

        var pngs = new List<byte[]>();
        if (root.TryGetProperty("pagePreviewPngsBase64", out var pngArr) && pngArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pngArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } b64)
                    pngs.Add(Convert.FromBase64String(b64));
            }
        }

        return (preview, pngs);
    }

    public async Task<ArtifactRevisionComparisonResult> CompareRevisionsAsync(
        string artifactId,
        ArtifactFormat format,
        string fileName,
        int leftRevision,
        ReadOnlyMemory<byte> leftBytes,
        int rightRevision,
        ReadOnlyMemory<byte> rightBytes,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            artifactId,
            format = ArtifactFormatters.FormatArtifactFormat(format),
            fileName,
            leftRevision,
            rightRevision,
            leftBytesBase64 = Convert.ToBase64String(leftBytes.Span),
            rightBytesBase64 = Convert.ToBase64String(rightBytes.Span)
        }, DocumentWorkerProtocol.JsonOptions);

        var resp = await ExecuteRawAsync(
            "compare",
            payload,
            Options.DefaultOperationTimeoutMs,
            Options.MaxMemoryBytes,
            null,
            cancellationToken).ConfigureAwait(false);

        var parsed = resp.Result.HasValue
            ? JsonSerializer.Deserialize<ArtifactRevisionComparisonResult>(resp.Result.Value.GetRawText(), DocumentWorkerProtocol.JsonOptions)
            : null;
        return parsed ?? throw new DocumentWorkerException("worker_protocol_error", "Document worker returned an invalid compare response.");
    }

    public async Task<IndependentVerificationSummary> VerifyIndependentAsync(
        string fileName,
        ReadOnlyMemory<byte> artifactBytes,
        ReadOnlyMemory<byte> baselineBytes = default,
        IReadOnlyCollection<int>? editedTargets = null,
        CancellationToken cancellationToken = default)
    {
        var payload = JsonSerializer.SerializeToElement(new
        {
            fileName,
            artifactBytesBase64 = Convert.ToBase64String(artifactBytes.Span),
            baselineBytesBase64 = baselineBytes.IsEmpty ? null : Convert.ToBase64String(baselineBytes.Span),
            editedTargets
        }, DocumentWorkerProtocol.JsonOptions);

        var resp = await ExecuteRawAsync(
            "verify_independent",
            payload,
            Options.DefaultOperationTimeoutMs,
            Options.MaxMemoryBytes,
            null,
            cancellationToken).ConfigureAwait(false);

        var parsed = resp.Result.HasValue
            ? JsonSerializer.Deserialize<IndependentVerificationSummary>(resp.Result.Value.GetRawText(), DocumentWorkerProtocol.JsonOptions)
            : null;
        return parsed ?? throw new DocumentWorkerException("worker_protocol_error", "Document worker returned an invalid independent verification payload.");
    }

    public async Task<DocumentWorkerResponse> ExecuteRawAsync(
        string operation,
        JsonElement? payload,
        int? timeoutMs = null,
        long? maxMemoryBytes = null,
        string? protocolVersionOverride = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        int effectiveTimeout = Math.Clamp(timeoutMs ?? Options.DefaultOperationTimeoutMs, 50, 120_000);
        long effectiveMaxMem = Math.Clamp(maxMemoryBytes ?? Options.MaxMemoryBytes, 4L * 1024 * 1024, 2L * 1024 * 1024 * 1024);
        string effectiveVersion = protocolVersionOverride ?? Options.RequestedProtocolVersion ?? DocumentWorkerProtocol.ProtocolVersion;

        Interlocked.Increment(ref _activeRequests);
        CancelIdleTimer();

        try
        {
            var session = await EnsureWorkerStartedAsync(effectiveVersion, cancellationToken).ConfigureAwait(false);
            string reqId = $"req_{Guid.NewGuid():N}";
            var req = new DocumentWorkerRequest(
                Contract: DocumentWorkerProtocol.ContractName,
                ProtocolVersion: effectiveVersion,
                RequestId: reqId,
                Operation: operation,
                TimeoutMs: effectiveTimeout,
                MaxMemoryBytes: effectiveMaxMem,
                TargetRequestId: null,
                Payload: payload);

            DocumentWorkerResponse resp;
            try
            {
                resp = await session.SendAndWaitAsync(req, effectiveTimeout, effectiveMaxMem, cancellationToken).ConfigureAwait(false);
            }
            catch (DocumentWorkerException ex) when (cancellationToken.IsCancellationRequested)
            {
                if (!session.IsAlive)
                {
                    await DetachDeadSessionAsync(session).ConfigureAwait(false);
                }
                throw new OperationCanceledException("Document worker operation cancelled.", ex, cancellationToken);
            }
            catch
            {
                if (!session.IsAlive)
                {
                    await DetachDeadSessionAsync(session).ConfigureAwait(false);
                }
                throw;
            }

            if (!resp.Ok)
            {
                string errCode = string.IsNullOrWhiteSpace(resp.ErrorCode) ? "worker_operation_failed" : resp.ErrorCode!;
                string errMsg = string.IsNullOrWhiteSpace(resp.ErrorMessage) ? $"Document worker operation '{operation}' failed." : resp.ErrorMessage!;
                if (errCode == "cancelled" && cancellationToken.IsCancellationRequested)
                    throw new OperationCanceledException(errMsg, cancellationToken);
                throw new DocumentWorkerException(errCode, errMsg);
            }

            return resp;
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeRequests) == 0 && Volatile.Read(ref _disposed) == 0)
            {
                ArmIdleTimer();
            }
        }
    }

    private async Task<WorkerProcessSession> EnsureWorkerStartedAsync(string requestedVersion, CancellationToken cancellationToken)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is { IsAlive: true } existing)
            {
                if (!DocumentWorkerHost.IsSupportedProtocol(DocumentWorkerProtocol.ContractName, requestedVersion))
                {
                    // Let the request flow through to the worker so the worker's own protocol gate responds deterministically.
                    return existing;
                }

                return existing;
            }

            if (_session is not null)
            {
                _session.Dispose();
                _session = null;
            }

            var (fileName, arguments, dotnetRoot) = ResolveWorkerCommand(Options);
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8NoBom,
                StandardOutputEncoding = Utf8NoBom,
                StandardErrorEncoding = Utf8NoBom
            };

            foreach (string arg in arguments)
                psi.ArgumentList.Add(arg);

            ConfigureDotnetEnvironment(psi, dotnetRoot);

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            if (!proc.Start())
                throw new DocumentWorkerException("worker_start_failed", $"Failed to start document worker '{fileName}'.");

            IntPtr jobHandle = IntPtr.Zero;
            if (OperatingSystem.IsWindows())
            {
                long osCap = Math.Max(Options.MaxMemoryBytes, 128L * 1024 * 1024);
                jobHandle = WindowsJobObjectHelper.TryAssignProcessMemoryJob(proc, osCap);
            }

            var created = new WorkerProcessSession(proc, jobHandle);
            Interlocked.Increment(ref _totalWorkerStarts);

            // Negotiate versioned contract via hello handshake
            var helloReq = new DocumentWorkerRequest(
                Contract: DocumentWorkerProtocol.ContractName,
                ProtocolVersion: requestedVersion,
                RequestId: $"hello_{Guid.NewGuid():N}",
                Operation: "hello",
                TimeoutMs: Math.Clamp(Options.DefaultOperationTimeoutMs, 200, 15_000),
                MaxMemoryBytes: Math.Max(Options.MaxMemoryBytes, 64L * 1024 * 1024));

            DocumentWorkerResponse helloResp;
            try
            {
                helloResp = await created.SendAndWaitAsync(
                    helloReq,
                    helloReq.TimeoutMs,
                    helloReq.MaxMemoryBytes,
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await created.GracefulStopAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
                throw;
            }

            if (!helloResp.Ok)
            {
                await created.GracefulStopAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
                throw new DocumentWorkerException(
                    helloResp.ErrorCode ?? "unsupported_protocol_version",
                    helloResp.ErrorMessage ?? "Document worker protocol handshake failed.");
            }

            if (!DocumentWorkerHost.IsSupportedProtocol(helloResp.Contract, helloResp.ProtocolVersion))
            {
                await created.GracefulStopAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
                throw new DocumentWorkerException(
                    "unsupported_protocol_version",
                    $"Document worker reported incompatible contract '{helloResp.Contract}' version '{helloResp.ProtocolVersion}'.");
            }

            _session = created;
            return created;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task DetachDeadSessionAsync(WorkerProcessSession dead)
    {
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_session, dead))
            {
                _session = null;
            }
            dead.Dispose();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void ArmIdleTimer()
    {
        TimeSpan delay = Options.IdleShutdownDelay;
        if (delay <= TimeSpan.Zero || delay == Timeout.InfiniteTimeSpan || Volatile.Read(ref _disposed) != 0)
            return;

        lock (_timerGate)
        {
            if (Volatile.Read(ref _activeRequests) > 0 || Volatile.Read(ref _disposed) != 0)
                return;

            long expectedGen = Interlocked.Increment(ref _idleTimerGeneration);
            _idleTimer?.Dispose();
            _idleTimer = new Timer(_ => _ = Task.Run(() => OnIdleTimerFiredAsync(expectedGen)), null, delay, Timeout.InfiniteTimeSpan);
        }
    }

    private void CancelIdleTimer()
    {
        Interlocked.Increment(ref _idleTimerGeneration);
        lock (_timerGate)
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
        }
    }

    private async Task OnIdleTimerFiredAsync(long expectedGen)
    {
        if (Volatile.Read(ref _activeRequests) > 0 ||
            Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _idleTimerGeneration) != expectedGen)
        {
            return;
        }

        bool lockAcquired = false;
        try
        {
            await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            lockAcquired = true;
            if (Volatile.Read(ref _disposed) != 0 ||
                Volatile.Read(ref _activeRequests) > 0 ||
                Volatile.Read(ref _idleTimerGeneration) != expectedGen ||
                _session is null)
            {
                return;
            }

            var idleSession = _session;
            _session = null;
            await idleSession.GracefulStopAsync(TimeSpan.FromMilliseconds(400)).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            if (lockAcquired)
            {
                try { _lifecycleLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static DocumentWorkerExecutionResult ParseExecutionResult(DocumentWorkerResponse resp)
    {
        if (!resp.Result.HasValue || resp.Result.Value.ValueKind != JsonValueKind.Object)
            throw new DocumentWorkerException("worker_protocol_error", "Document worker returned an invalid execution result.");

        var r = resp.Result.Value;
        byte[] bytes = Convert.FromBase64String(r.GetProperty("artifactBytesBase64").GetString() ?? "");
        string sha256 = r.GetProperty("sha256").GetString() ?? "";
        var format = ArtifactFormatters.ParseArtifactFormat(r.GetProperty("format").GetString() ?? "plain_text");
        string mediaType = r.GetProperty("mediaType").GetString() ?? "application/octet-stream";
        string summary = r.GetProperty("summary").GetString() ?? "";
        var preview = JsonSerializer.Deserialize<ArtifactPreviewModel>(r.GetProperty("preview").GetRawText(), DocumentWorkerProtocol.JsonOptions)
            ?? throw new DocumentWorkerException("worker_protocol_error", "Worker execution result is missing preview model.");

        List<byte[]>? pngs = null;
        if (r.TryGetProperty("pagePreviewPngsBase64", out var pngEl) && pngEl.ValueKind == JsonValueKind.Array)
        {
            pngs = [];
            foreach (var item in pngEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    pngs.Add(Convert.FromBase64String(s));
            }
        }

        UnsupportedEditExplanation? unsupported = null;
        if (r.TryGetProperty("unsupportedEdit", out var uEl) && uEl.ValueKind == JsonValueKind.Object)
        {
            unsupported = JsonSerializer.Deserialize<UnsupportedEditExplanation>(uEl.GetRawText(), DocumentWorkerProtocol.JsonOptions);
        }

        return new DocumentWorkerExecutionResult(bytes, sha256, format, mediaType, summary, preview, pngs, unsupported);
    }

    private static (string FileName, IReadOnlyList<string> Arguments, string? DotnetRoot) ResolveWorkerCommand(DocumentWorkerOptions options)
    {
        string? dotnetRoot = ResolveDotnetRoot();
        string dotnetExe = ResolveDotnetExecutable(dotnetRoot);

        if (!string.IsNullOrWhiteSpace(options.ExecutablePath))
        {
            return (options.ExecutablePath.Trim(), options.Arguments ?? [], dotnetRoot);
        }

        string baseDir = AppContext.BaseDirectory;
        string workerExeName = OperatingSystem.IsWindows() ? "Kittex.DocumentWorker.exe" : "Kittex.DocumentWorker";
        string localExe = Path.Combine(baseDir, workerExeName);
        if (File.Exists(localExe) && CanLaunchLocalWorkerApphost(baseDir))
            return (localExe, [], dotnetRoot);

        string localDll = Path.Combine(baseDir, "Kittex.DocumentWorker.dll");
        if (File.Exists(localDll) && !IsSelfContainedAppDirectory(baseDir))
            return (dotnetExe, ["exec", localDll], dotnetRoot);

        // Search upward for repo build outputs (Release then Debug)
        string? repoRoot = TryFindRepoRoot(baseDir) ?? TryFindRepoRoot(Environment.CurrentDirectory);
        if (repoRoot is not null)
        {
            foreach (string cfg in new[] { "Release", "Debug" })
            {
                string candidateExe = Path.Combine(repoRoot, "src", "Kittex.DocumentWorker", "bin", cfg, "net10.0", workerExeName);
                if (File.Exists(candidateExe))
                    return (candidateExe, [], dotnetRoot);

                string candidateDll = Path.Combine(repoRoot, "src", "Kittex.DocumentWorker", "bin", cfg, "net10.0", "Kittex.DocumentWorker.dll");
                if (File.Exists(candidateDll))
                    return (dotnetExe, ["exec", candidateDll], dotnetRoot);
            }
        }

        // Built-in desktop fallback: Kittex.exe --document-worker
        string desktopExeName = OperatingSystem.IsWindows() ? "Kittex.exe" : "Kittex";
        string localDesktopExe = Path.Combine(baseDir, desktopExeName);
        if (File.Exists(localDesktopExe))
            return (localDesktopExe, ["--document-worker"], dotnetRoot);

        throw new DocumentWorkerException(
            "worker_not_found",
            $"Could not locate '{workerExeName}' in '{baseDir}' or repository build outputs.");
    }

    private static bool IsSelfContainedAppDirectory(string baseDir)
    {
        string hostFxr = OperatingSystem.IsWindows() ? "hostfxr.dll" : (OperatingSystem.IsMacOS() ? "libhostfxr.dylib" : "libhostfxr.so");
        return File.Exists(Path.Combine(baseDir, hostFxr)) && !Directory.Exists(Path.Combine(baseDir, "shared"));
    }

    private static bool CanLaunchLocalWorkerApphost(string baseDir)
    {
        if (!IsSelfContainedAppDirectory(baseDir))
            return true;

        string runtimeConfigPath = Path.Combine(baseDir, "Kittex.DocumentWorker.runtimeconfig.json");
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

    private static string? ResolveDotnetRoot()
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

        // Derive from current .NET 10 runtime directory (<dotnetRoot>/shared/Microsoft.NETCore.App/10.x.y/)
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

    private static string ResolveDotnetExecutable(string? dotnetRoot)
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

    private static void ConfigureDotnetEnvironment(ProcessStartInfo psi, string? dotnetRoot)
    {
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
        {
            psi.Environment["DOTNET_ROOT"] = dotnetRoot;
            string currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            psi.Environment["PATH"] = string.IsNullOrEmpty(currentPath)
                ? dotnetRoot
                : $"{dotnetRoot}{Path.PathSeparator}{currentPath}";
        }

        psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        psi.Environment["DOTNET_NOLOGO"] = "1";
    }

    private static string? TryFindRepoRoot(string startDir)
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

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CancelIdleTimer();
        await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_session is { } s)
            {
                _session = null;
                await s.GracefulStopAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            }
        }
        finally
        {
            _lifecycleLock.Release();
            _lifecycleLock.Dispose();
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    // ==================== Worker Process Session ====================

    private sealed class WorkerProcessSession : IDisposable
    {
        private readonly Process _process;
        private readonly IntPtr _jobHandle;
        private readonly SemaphoreSlim _stdinLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<DocumentWorkerResponse>> _pending = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _stderrLines = new();
        private readonly long _baselinePrivateBytes;
        private readonly Task _stdoutLoop;
        private readonly Task _stderrLoop;
        private int _closed;
        private int _sessionDisposed;

        public WorkerProcessSession(Process process, IntPtr jobHandle)
        {
            _process = process;
            _jobHandle = jobHandle;
            Pid = process.Id;
            try
            {
                _baselinePrivateBytes = process.PrivateMemorySize64;
            }
            catch
            {
                _baselinePrivateBytes = 32L * 1024 * 1024;
            }

            _stdoutLoop = Task.Run(ReadStdoutLoopAsync);
            _stderrLoop = Task.Run(ReadStderrLoopAsync);
        }

        public int Pid { get; }

        public bool IsAlive
        {
            get
            {
                if (Volatile.Read(ref _closed) != 0)
                    return false;
                try { return !_process.HasExited; }
                catch { return false; }
            }
        }

        public async Task<DocumentWorkerResponse> SendAndWaitAsync(
            DocumentWorkerRequest request,
            int timeoutMs,
            long maxMemoryBytes,
            CancellationToken callerToken)
        {
            var tcs = new TaskCompletionSource<DocumentWorkerResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[request.RequestId] = tcs;

            try
            {
                await WriteRequestFrameAsync(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _pending.TryRemove(request.RequestId, out _);
                KillTreeBestEffort();
                throw new DocumentWorkerException("worker_crashed", $"Failed to write request to document worker: {ex.Message}", ex);
            }

            using var cancelReg = callerToken.Register(() => _ = Task.Run(() => HandleCallerCancelAsync(request.RequestId, tcs, callerToken)));

            var sw = Stopwatch.StartNew();
            int watchdogLimitMs = timeoutMs + 250;

            while (!tcs.Task.IsCompleted)
            {
                int remaining = watchdogLimitMs - (int)sw.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    KillTreeBestEffort();
                    throw new DocumentWorkerException(
                        "worker_timeout",
                        $"Document worker exceeded its {timeoutMs} ms operation time limit and was terminated.");
                }

                // Host-side memory monitor
                if (TryInspectExceededMemory(maxMemoryBytes, out long observedPrivate))
                {
                    KillTreeBestEffort();
                    throw new DocumentWorkerException(
                        "worker_memory_limit_exceeded",
                        $"Document worker private memory ({observedPrivate:N0} bytes) exceeded configured memory limit ({maxMemoryBytes:N0} bytes).");
                }

                var delayTask = Task.Delay(Math.Min(40, Math.Max(10, remaining)), CancellationToken.None);
                await Task.WhenAny(tcs.Task, delayTask).ConfigureAwait(false);
            }

            return await tcs.Task.ConfigureAwait(false);
        }

        private bool TryInspectExceededMemory(long maxMemoryBytes, out long observedPrivateBytes)
        {
            observedPrivateBytes = 0;
            try
            {
                if (_process.HasExited)
                    return false;
                _process.Refresh();
                observedPrivateBytes = _process.PrivateMemorySize64;
                long growthOverBaseline = Math.Max(0L, observedPrivateBytes - _baselinePrivateBytes);
                // Trigger if either growth over CLR baseline exceeds maxMemoryBytes OR absolute private bytes exceed max(maxMemoryBytes, baseline + maxMemoryBytes)
                long absoluteCeiling = Math.Max(maxMemoryBytes, _baselinePrivateBytes + maxMemoryBytes);
                return growthOverBaseline > maxMemoryBytes || observedPrivateBytes > absoluteCeiling;
            }
            catch
            {
                return false;
            }
        }

        private async Task HandleCallerCancelAsync(
            string targetRequestId,
            TaskCompletionSource<DocumentWorkerResponse> tcs,
            CancellationToken callerToken)
        {
            try
            {
                var cancelFrame = new DocumentWorkerRequest(
                    Contract: DocumentWorkerProtocol.ContractName,
                    ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
                    RequestId: $"cancel_{Guid.NewGuid():N}",
                    Operation: "cancel",
                    TimeoutMs: 500,
                    MaxMemoryBytes: 64L * 1024 * 1024,
                    TargetRequestId: targetRequestId);
                await WriteRequestFrameAsync(cancelFrame).ConfigureAwait(false);
            }
            catch
            {
            }

            // Give cooperative cancellation 250 ms; otherwise kill process tree
            var grace = Task.Delay(250);
            var finished = await Task.WhenAny(tcs.Task, grace).ConfigureAwait(false);
            if (!ReferenceEquals(finished, tcs.Task))
            {
                _pending.TryRemove(targetRequestId, out _);
                tcs.TrySetCanceled(callerToken);
                KillTreeBestEffort();
            }
        }

        private async Task WriteRequestFrameAsync(DocumentWorkerRequest req)
        {
            string line = JsonSerializer.Serialize(req, DocumentWorkerProtocol.JsonOptions);
            await _stdinLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_process.HasExited)
                    throw new InvalidOperationException("Document worker process has exited.");
                await _process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                _stdinLock.Release();
            }
        }

        private async Task ReadStdoutLoopAsync()
        {
            try
            {
                while (true)
                {
                    string? line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                    if (line is null)
                        break;
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    DocumentWorkerResponse? parsed;
                    try
                    {
                        parsed = JsonSerializer.Deserialize<DocumentWorkerResponse>(line, DocumentWorkerProtocol.JsonOptions);
                    }
                    catch (JsonException ex)
                    {
                        KillTreeBestEffort();
                        FaultAllPending(new DocumentWorkerException(
                            "worker_protocol_error",
                            $"Document worker emitted malformed non-JSON stdout output: {ex.Message}"));
                        return;
                    }

                    if (parsed is null || !string.Equals(parsed.Contract, DocumentWorkerProtocol.ContractName, StringComparison.Ordinal))
                    {
                        KillTreeBestEffort();
                        FaultAllPending(new DocumentWorkerException(
                            "worker_protocol_error",
                            "Document worker emitted an invalid protocol response envelope."));
                        return;
                    }

                    if (_pending.TryRemove(parsed.RequestId, out var waiter))
                    {
                        waiter.TrySetResult(parsed);
                    }
                }
            }
            catch (Exception ex)
            {
                FaultAllPending(new DocumentWorkerException("worker_crashed", $"Document worker stdout reader faulted: {ex.Message}", ex));
            }
            finally
            {
                Interlocked.Exchange(ref _closed, 1);
                string diag = string.Join(" | ", _stderrLines);
                int? exitCode = null;
                try { if (_process.HasExited) exitCode = _process.ExitCode; } catch { }

                bool isOomExit = exitCode is unchecked((int)0xC0000017) or 134 ||
                                 diag.Contains("OutOfMemoryException", StringComparison.OrdinalIgnoreCase);

                string code = isOomExit ? "worker_memory_limit_exceeded" : "worker_crashed";
                string msg = isOomExit
                    ? "Document worker terminated due to exceeding OS/runtime memory limits."
                    : $"Document worker exited unexpectedly (exitCode={exitCode?.ToString() ?? "unknown"}).";

                FaultAllPending(new DocumentWorkerException(code, msg));
            }
        }

        private async Task ReadStderrLoopAsync()
        {
            try
            {
                while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } errLine)
                {
                    if (_stderrLines.Count >= 16)
                        _stderrLines.TryDequeue(out _);
                    _stderrLines.Enqueue(errLine);
                }
            }
            catch
            {
            }
        }

        private void FaultAllPending(Exception error)
        {
            foreach (var kv in _pending)
            {
                if (_pending.TryRemove(kv.Key, out var tcs))
                    tcs.TrySetException(error);
            }
        }

        public async Task GracefulStopAsync(TimeSpan timeout)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                Dispose();
                return;
            }

            try
            {
                if (!_process.HasExited)
                {
                    var stopReq = new DocumentWorkerRequest(
                        Contract: DocumentWorkerProtocol.ContractName,
                        ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
                        RequestId: $"shutdown_{Guid.NewGuid():N}",
                        Operation: "shutdown",
                        TimeoutMs: 500,
                        MaxMemoryBytes: 64L * 1024 * 1024);
                    await WriteRequestFrameAsync(stopReq).ConfigureAwait(false);
                    using var cts = new CancellationTokenSource(timeout);
                    await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                KillTreeBestEffort();
                try { await Task.WhenAll(_stdoutLoop, _stderrLoop).WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false); } catch { }
                Dispose();
            }
        }

        public void KillTreeBestEffort()
        {
            Interlocked.Exchange(ref _closed, 1);
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            catch { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _sessionDisposed, 1) != 0)
                return;

            KillTreeBestEffort();
            try { _process.Dispose(); } catch { }
            try { _stdinLock.Dispose(); } catch { }
            if (OperatingSystem.IsWindows() && _jobHandle != IntPtr.Zero)
            {
                WindowsJobObjectHelper.CloseJobHandle(_jobHandle);
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static class WindowsJobObjectHelper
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
