using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Kittex.Core;

public sealed class WorkCommandRunner : IAsyncDisposable, IDisposable
{
    public const int DefaultTimeoutMs = 10_000;
    public const int MaxAllowedTimeoutMs = 600_000;
    public const int DefaultMaxOutputBytes = 262_144;
    public const int MaxAllowedOutputBytes = 16 * 1024 * 1024;

    private const int InterimDbFlushIntervalMs = 100;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly WorkspaceStore _store;
    private readonly WorkFileTools _fileTools;
    private readonly ConcurrentDictionary<string, ActiveCommandHandle> _activeRuns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (bool StdoutTruncated, bool StderrTruncated)> _completedStreamTruncations = new(StringComparer.Ordinal);
    private Func<string, bool>? _isTaskActivelyOrchestrated;
    private int _disposed;

    public event EventHandler<WorkCommandLiveDelta>? LiveOutputReceived;

    public WorkCommandRunner(WorkspaceStore store, WorkFileTools? fileTools = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _fileTools = fileTools ?? new WorkFileTools(store);
    }

    internal void SetTaskOrchestrationCheck(Func<string, bool>? check) =>
        _isTaskActivelyOrchestrated = check;

    private bool IsTaskActivelyOrchestrated(string? taskId) =>
        !string.IsNullOrWhiteSpace(taskId) && _isTaskActivelyOrchestrated?.Invoke(taskId.Trim()) == true;

    public WorkCommandRun CreatePreview(
        string projectId,
        string executable,
        IReadOnlyList<string>? arguments,
        string? workingDirectory,
        string expectedEffects,
        int timeoutMs = DefaultTimeoutMs,
        int maxOutputBytes = DefaultMaxOutputBytes,
        string? taskId = null,
        string? stepId = null,
        string? operationId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        var project = _store.RequireProject(projectId);

        if (string.IsNullOrWhiteSpace(executable))
            throw new WorkspaceValidationException("invalid_argument", "Command executable is required.");
        if (executable.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Command executable contains invalid control characters.");

        if (string.IsNullOrWhiteSpace(expectedEffects))
            throw new WorkspaceValidationException("invalid_argument", "Expected effects description is required before running a command.");

        if (timeoutMs <= 0 || timeoutMs > MaxAllowedTimeoutMs)
            throw new WorkspaceValidationException("invalid_argument", $"Command timeoutMs must be between 1 and {MaxAllowedTimeoutMs}.");
        if (maxOutputBytes <= 0 || maxOutputBytes > MaxAllowedOutputBytes)
            throw new WorkspaceValidationException("invalid_argument", $"Command maxOutputBytes must be between 1 and {MaxAllowedOutputBytes}.");

        var normalizedArgs = new List<string>(arguments?.Count ?? 0);
        if (arguments is not null)
        {
            foreach (string? arg in arguments)
            {
                string safeArg = arg ?? "";
                if (safeArg.IndexOf('\0') >= 0)
                    throw new WorkspaceValidationException("invalid_argument", "Command arguments cannot contain NUL characters.");
                normalizedArgs.Add(safeArg);
            }
        }

        string effectiveWorkingDirInput = string.IsNullOrWhiteSpace(workingDirectory) ? "." : workingDirectory;
        var (_, resolvedWorkingDirectory) = WorkFileTools.ResolveWorkScopedPath(
            project.RootPath,
            effectiveWorkingDirInput,
            allowRootItself: true);

        if (File.Exists(resolvedWorkingDirectory) && !Directory.Exists(resolvedWorkingDirectory))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Command working directory '{workingDirectory}' is a file, not a directory.");
        }

        if (!Directory.Exists(resolvedWorkingDirectory))
        {
            throw new WorkspaceNotFoundException(
                "directory_not_found",
                $"Command working directory '{workingDirectory}' does not exist.");
        }

        string trimmedExecutable = executable.Trim();
        string commandDisplay = FormatCommandDisplay(trimmedExecutable, normalizedArgs);

        return _store.InsertWorkCommandPreview(
            projectId: project.Id,
            taskId: taskId,
            stepId: stepId,
            operationId: operationId,
            executable: trimmedExecutable,
            arguments: normalizedArgs,
            commandDisplay: commandDisplay,
            workingDirectory: resolvedWorkingDirectory,
            expectedEffects: expectedEffects.Trim(),
            timeoutMs: timeoutMs,
            maxOutputBytes: maxOutputBytes);
    }

    public WorkCommandStartResult Start(string? commandRunId, string? explicitGrantId = null)
    {
        var (handle, startedRun, pid) = StartCore(commandRunId, explicitGrantId, keepTaskRunningForOrchestrator: false);
        _ = handle;
        return new WorkCommandStartResult(
            CommandRunId: startedRun.CommandRunId,
            Pid: pid,
            Status: WorkFormatters.FormatCommandStatus(WorkCommandStatus.Running),
            CommandRun: startedRun with { Pid = pid });
    }

    public Task<WorkCommandRun> RunAsync(
        string? commandRunId,
        string? explicitGrantId = null,
        CancellationToken cancellationToken = default) =>
        RunCoreAsync(commandRunId, explicitGrantId, keepTaskRunningForOrchestrator: false, cancellationToken);

    internal Task<WorkCommandRun> RunForOrchestratorAsync(
        string? commandRunId,
        string? explicitGrantId = null,
        CancellationToken cancellationToken = default) =>
        RunCoreAsync(commandRunId, explicitGrantId, keepTaskRunningForOrchestrator: true, cancellationToken);

    private async Task<WorkCommandRun> RunCoreAsync(
        string? commandRunId,
        string? explicitGrantId,
        bool keepTaskRunningForOrchestrator,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (handle, _, _) = StartCore(commandRunId, explicitGrantId, keepTaskRunningForOrchestrator);

        await using var reg = cancellationToken.Register(() =>
        {
            handle.RequestInterrupt();
            TryKillProcessTree(handle.Process);
        });

        return await handle.CompletionTask.ConfigureAwait(false);
    }

    public WorkCommandStatusResult GetStatus(string commandRunId)
    {
        var run = _store.RequireWorkCommandRun(commandRunId);
        if (_activeRuns.TryGetValue(run.CommandRunId, out var active) &&
            run.Status == WorkCommandStatus.Running)
        {
            var live = active.CreateSnapshot(run);
            var merged = run with
            {
                Pid = live.Pid ?? run.Pid,
                Stdout = live.StdoutText,
                Stderr = live.StderrText,
                OutputTruncated = live.OutputTruncated
            };
            return new WorkCommandStatusResult(merged, IsRunning: true);
        }

        return new WorkCommandStatusResult(run, IsRunning: false);
    }

    public WorkCommandLiveSnapshot? GetLiveCommandSnapshot(string commandRunId)
    {
        if (string.IsNullOrWhiteSpace(commandRunId))
            return null;

        string trimmed = commandRunId.Trim();
        var dbRun = _store.GetWorkCommandRun(trimmed);

        if (_activeRuns.TryGetValue(trimmed, out var active))
        {
            return active.CreateSnapshot(dbRun);
        }

        if (dbRun is null)
            return null;

        bool stdoutTrunc;
        bool stderrTrunc;
        if (_completedStreamTruncations.TryGetValue(dbRun.CommandRunId, out var flags))
        {
            stdoutTrunc = flags.StdoutTruncated;
            stderrTrunc = flags.StderrTruncated;
        }
        else
        {
            stdoutTrunc = dbRun.OutputTruncated && dbRun.Stdout.Length > 0;
            stderrTrunc = dbRun.OutputTruncated && dbRun.Stderr.Length > 0;
        }

        return new WorkCommandLiveSnapshot(
            CommandRunId: dbRun.CommandRunId,
            StdoutText: dbRun.Stdout,
            StderrText: dbRun.Stderr,
            StdoutTruncated: stdoutTrunc,
            StderrTruncated: stderrTrunc,
            OutputTruncated: dbRun.OutputTruncated,
            IsRunning: false,
            Pid: dbRun.Pid,
            ExitCode: dbRun.ExitCode,
            Status: dbRun.Status,
            Executable: dbRun.Executable,
            CommandDisplay: dbRun.CommandDisplay,
            WorkingDirectory: dbRun.WorkingDirectory);
    }

    public async Task<WorkCommandCancelResult> CancelAsync(
        string commandRunId,
        CancellationToken cancellationToken = default)
    {
        var existing = _store.RequireWorkCommandRun(commandRunId);

        if (_activeRuns.TryGetValue(existing.CommandRunId, out var active))
        {
            active.RequestCancel();
            TryKillProcessTree(active.Process);
            var completedRun = await active.CompletionTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new WorkCommandCancelResult(completedRun, StoppedProcess: true);
        }

        if (existing.Status is WorkCommandStatus.Previewed or WorkCommandStatus.Running or WorkCommandStatus.Interrupted)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long duration = existing.StartedUtc is { } started ? Math.Max(0, now - started) : 0;
            var cancelledRun = _store.FinalizeWorkCommandExecution(
                commandRunId: existing.CommandRunId,
                finalStatus: WorkCommandStatus.Cancelled,
                exitCode: existing.ExitCode,
                stdout: existing.Stdout,
                stderr: existing.Stderr,
                outputTruncated: existing.OutputTruncated,
                timedOut: false,
                cancelled: true,
                durationMs: duration,
                errorCode: "cancelled",
                completedUtc: now,
                keepTaskRunningForOrchestrator: IsTaskActivelyOrchestrated(existing.TaskId));

            if (_activeRuns.TryGetValue(existing.CommandRunId, out var lateActive))
            {
                lateActive.RequestCancel();
                TryKillProcessTree(lateActive.Process);
                var completedLateRun = await lateActive.CompletionTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                return new WorkCommandCancelResult(completedLateRun, StoppedProcess: true);
            }

            return new WorkCommandCancelResult(cancelledRun, StoppedProcess: false);
        }

        return new WorkCommandCancelResult(existing, StoppedProcess: false);
    }

    public async Task<(bool StoppedProcess, IReadOnlyList<string> CancelledStepIds)> CancelTaskCommandsAsync(
        string taskId,
        CancellationToken cancellationToken = default)
    {
        var preHandles = BeginCancelTaskCommands(taskId);
        return await CompleteCancelTaskCommandsAsync(taskId, preHandles, cancellationToken).ConfigureAwait(false);
    }

    internal IReadOnlyList<Task<WorkCommandRun>> BeginCancelTaskCommands(string taskId) =>
        CollectAndRequestCancelForTaskHandles(taskId).Select(static h => h.CompletionTask).ToArray();

    internal async Task<(bool StoppedProcess, IReadOnlyList<string> CancelledStepIds)> CompleteCancelTaskCommandsAsync(
        string taskId,
        IReadOnlyList<Task<WorkCommandRun>>? priorCompletionTasks,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return (false, []);

        var latestHandles = CollectAndRequestCancelForTaskHandles(taskId);
        var waitTasks = new List<Task<WorkCommandRun>>((priorCompletionTasks?.Count ?? 0) + latestHandles.Length);
        if (priorCompletionTasks is not null)
            waitTasks.AddRange(priorCompletionTasks);
        foreach (var handle in latestHandles)
        {
            if (!waitTasks.Contains(handle.CompletionTask))
                waitTasks.Add(handle.CompletionTask);
        }

        if (waitTasks.Count == 0)
            return (false, []);

        var completedRuns = await Task.WhenAll(waitTasks)
            .WaitAsync(cancellationToken)
            .ConfigureAwait(false);

        var stepIds = new List<string>();
        foreach (var run in completedRuns)
        {
            if (!string.IsNullOrWhiteSpace(run.StepId) && !stepIds.Contains(run.StepId, StringComparer.Ordinal))
                stepIds.Add(run.StepId);
        }

        foreach (var handle in latestHandles)
        {
            if (!string.IsNullOrWhiteSpace(handle.StepId) && !stepIds.Contains(handle.StepId, StringComparer.Ordinal))
                stepIds.Add(handle.StepId);
        }

        return (true, stepIds);
    }

    private ActiveCommandHandle[] CollectAndRequestCancelForTaskHandles(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return [];

        string trimmedTaskId = taskId.Trim();
        var matchingHandles = _activeRuns.Values
            .Where(h => string.Equals(h.TaskId, trimmedTaskId, StringComparison.Ordinal))
            .ToArray();

        foreach (var handle in matchingHandles)
        {
            handle.RequestCancel();
            TryKillProcessTree(handle.Process);
        }

        return matchingHandles;
    }

    public bool HasActiveCommandForTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return false;

        string trimmed = taskId.Trim();
        return _activeRuns.Values.Any(h => string.Equals(h.TaskId, trimmed, StringComparison.Ordinal));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        var handles = _activeRuns.Values.ToArray();
        foreach (var handle in handles)
        {
            handle.RequestInterrupt();
            TryKillProcessTree(handle.Process);
        }

        if (handles.Length > 0)
        {
            try
            {
                await Task.WhenAll(handles.Select(h => h.CompletionTask))
                    .WaitAsync(TimeSpan.FromSeconds(5))
                    .ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();

    private (ActiveCommandHandle Handle, WorkCommandRun StartedRun, int Pid) StartCore(
        string? commandRunId,
        string? explicitGrantId,
        bool keepTaskRunningForOrchestrator)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);

        if (string.IsNullOrWhiteSpace(commandRunId))
        {
            throw new WorkspaceValidationException(
                "preview_required",
                "A command preview must be created before executing a local command.");
        }

        var run = _store.RequireWorkCommandRun(commandRunId);
        if (string.IsNullOrWhiteSpace(run.ExpectedEffects) || string.IsNullOrWhiteSpace(run.WorkingDirectory))
        {
            throw new WorkspaceValidationException(
                "preview_required",
                "Command preview is missing required working directory or expected effects.");
        }

        if (run.Status is not (WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted))
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Command preview '{run.CommandRunId}' cannot be started from status '{WorkFormatters.FormatCommandStatus(run.Status)}'.");
        }

        string? effectiveTaskId = run.TaskId;
        if (run.StepId is not null)
        {
            var linkedStep = _store.RequireWorkStep(run.StepId);
            if (linkedStep.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Work step '{linkedStep.Id}' is already '{WorkFormatters.FormatStepStatus(linkedStep.Status)}' and cannot be re-executed.");
            }

            effectiveTaskId ??= linkedStep.TaskId;
        }

        if (effectiveTaskId is not null &&
            _store.GetWorkTask(effectiveTaskId) is { Status: WorkTaskStatus.Cancelled })
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Command preview '{run.CommandRunId}' cannot be started while task '{effectiveTaskId}' is cancelled.");
        }

        var project = _store.RequireProject(run.ProjectId);

        // TOCTOU scope & reparse check on workingDirectory right before spawning process
        var (_, resolvedWorkingDir) = WorkFileTools.ResolveWorkScopedPath(
            project.RootPath,
            run.WorkingDirectory,
            allowRootItself: true);

        if (!Directory.Exists(resolvedWorkingDir))
        {
            throw new WorkspaceNotFoundException(
                "directory_not_found",
                $"Command working directory '{resolvedWorkingDir}' no longer exists.");
        }

        var grantCheck = _fileTools.CheckGrantForResolvedPath(
            projectId: project.Id,
            capability: WorkCapability.Command,
            resolvedTargetPath: resolvedWorkingDir,
            operationId: run.OperationId,
            explicitGrantId: explicitGrantId,
            allowReadForSearch: false,
            taskId: run.TaskId,
            stepId: run.StepId);

        if (!grantCheck.Allowed || grantCheck.Grant is null)
        {
            if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                _store.RecordStepPermissionDenied(run.StepId, run.OperationId, "command");

            throw new WorkspaceValidationException(
                "permission_denied",
                $"Command permission is not granted for '{run.CommandDisplay}'.");
        }

        long startedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var startedRun = _store.BeginWorkCommandExecution(
            commandRunId: run.CommandRunId,
            grantId: grantCheck.Grant.Id,
            consumeOnceGrant: grantCheck.Grant.ScopeKind == WorkGrantScopeKind.Once,
            startedUtc: startedUtc);

        bool effectiveKeepRunning = keepTaskRunningForOrchestrator || IsTaskActivelyOrchestrated(effectiveTaskId);
        var psi = BuildProcessStartInfo(run.Executable, run.Arguments, resolvedWorkingDir);
        var process = new Process { StartInfo = psi };

        try
        {
            if (!process.Start())
            {
                process.Dispose();
                long failUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _store.RevertCommandExecutionOnStartFailure(
                    commandRunId: run.CommandRunId,
                    errorCode: "executable_not_found",
                    errorMessage: "Process failed to start.",
                    failedUtc: failUtc,
                    keepTaskRunningForOrchestrator: effectiveKeepRunning);
                throw new WorkspaceNotFoundException("executable_not_found", $"Failed to start command executable '{run.Executable}'.");
            }
        }
        catch (WorkspaceException)
        {
            throw;
        }
        catch (Exception ex) when (IsMissingExecutableException(ex))
        {
            process.Dispose();
            long failUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _store.RevertCommandExecutionOnStartFailure(
                commandRunId: run.CommandRunId,
                errorCode: "executable_not_found",
                errorMessage: ex.Message,
                failedUtc: failUtc,
                keepTaskRunningForOrchestrator: effectiveKeepRunning);
            throw new WorkspaceNotFoundException(
                "executable_not_found",
                $"Command executable '{run.Executable}' was not found.",
                ex);
        }
        catch (Exception ex)
        {
            process.Dispose();
            long failUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _store.RevertCommandExecutionOnStartFailure(
                commandRunId: run.CommandRunId,
                errorCode: "command_execution_error",
                errorMessage: ex.Message,
                failedUtc: failUtc,
                keepTaskRunningForOrchestrator: effectiveKeepRunning);
            throw new WorkspaceValidationException(
                "command_execution_error",
                $"Failed to start command executable '{run.Executable}': {ex.Message}",
                ex);
        }

        // Immediately close child stdin so batch CLI NDJSON pipes are never inherited or blocked
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception)
        {
        }

        int pid;
        try
        {
            pid = process.Id;
        }
        catch (InvalidOperationException)
        {
            pid = 0;
        }

        if (pid > 0)
            _store.UpdateWorkCommandPid(run.CommandRunId, pid);

        var budget = new SharedOutputBudget(run.MaxOutputBytes);
        var handle = new ActiveCommandHandle(
            commandRunId: run.CommandRunId,
            taskId: effectiveTaskId,
            stepId: run.StepId,
            process: process,
            pid: pid > 0 ? pid : null,
            initialRun: startedRun,
            budget: budget,
            keepTaskRunningForOrchestrator: keepTaskRunningForOrchestrator);

        _activeRuns[run.CommandRunId] = handle;

        var latestRun = _store.GetWorkCommandRun(run.CommandRunId);
        var latestTask = run.TaskId is not null ? _store.GetWorkTask(run.TaskId) : null;
        if (latestRun?.Status == WorkCommandStatus.Cancelled ||
            latestTask?.Status == WorkTaskStatus.Cancelled)
        {
            handle.RequestCancel();
            TryKillProcessTree(process);
        }
        else if (Volatile.Read(ref _disposed) != 0)
        {
            handle.RequestInterrupt();
            TryKillProcessTree(process);
        }

        _ = Task.Run(() => MonitorProcessAsync(startedRun, handle, startedUtc));

        return (handle, startedRun, pid);
    }

    private async Task MonitorProcessAsync(
        WorkCommandRun run,
        ActiveCommandHandle handle,
        long startedUtc)
    {
        var stopwatch = Stopwatch.StartNew();
        var budget = handle.Budget;
        var process = handle.Process;

        using var flushCts = new CancellationTokenSource();
        Task flushLoopTask = FlushRunningOutputLoopAsync(handle, flushCts.Token);
        Task<string> stdoutTask = DrainStreamBoundedAsync(process.StandardOutput.BaseStream, "stdout", handle);
        Task<string> stderrTask = DrainStreamBoundedAsync(process.StandardError.BaseStream, "stderr", handle);

        bool timedOut = false;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(handle.ManualCancelToken);
            timeoutCts.CancelAfter(run.TimeoutMs);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (handle.IsCancelRequested || handle.IsInterruptRequested)
                {
                    TryKillProcessTree(process);
                }
            }
            catch (OperationCanceledException)
            {
                if (!handle.IsCancelRequested && !handle.IsInterruptRequested)
                    timedOut = true;

                TryKillProcessTree(process);
                await WaitForExitBestEffortAsync(process, TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }

            try
            {
                await Task.WhenAll(stdoutTask, stderrTask)
                    .WaitAsync(TimeSpan.FromSeconds(2))
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                TryCloseStreamBestEffort(process.StandardOutput.BaseStream);
                TryCloseStreamBestEffort(process.StandardError.BaseStream);
                try
                {
                    await Task.WhenAll(stdoutTask, stderrTask)
                        .WaitAsync(TimeSpan.FromSeconds(1))
                        .ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            await StopFlushLoopAsync(flushCts, flushLoopTask).ConfigureAwait(false);

            string stdout = stdoutTask.IsCompletedSuccessfully
                ? stdoutTask.Result
                : handle.StdoutBuffer.GetFullDecodedText(budget.IsTruncated);
            string stderr = stderrTask.IsCompletedSuccessfully
                ? stderrTask.Result
                : handle.StderrBuffer.GetFullDecodedText(budget.IsTruncated);

            int? exitCode = null;
            try
            {
                if (process.HasExited)
                    exitCode = process.ExitCode;
            }
            catch (Exception)
            {
            }

            bool cancelled = false;
            WorkCommandStatus finalStatus;
            string? errorCode;
            if (handle.IsCancelRequested)
            {
                cancelled = true;
                timedOut = false;
                finalStatus = WorkCommandStatus.Cancelled;
                errorCode = "cancelled";
            }
            else if (handle.IsInterruptRequested)
            {
                cancelled = false;
                timedOut = false;
                finalStatus = WorkCommandStatus.Interrupted;
                errorCode = "interrupted";
            }
            else if (timedOut)
            {
                finalStatus = WorkCommandStatus.TimedOut;
                errorCode = "command_timed_out";
            }
            else if (exitCode == 0)
            {
                finalStatus = WorkCommandStatus.Completed;
                errorCode = null;
            }
            else
            {
                finalStatus = WorkCommandStatus.Failed;
                errorCode = "non_zero_exit";
            }

            stopwatch.Stop();
            long completedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long durationMs = Math.Max(stopwatch.ElapsedMilliseconds, completedUtc - startedUtc);

            _completedStreamTruncations[run.CommandRunId] = (handle.StdoutBuffer.IsTruncated, handle.StderrBuffer.IsTruncated);
            bool keepTaskRunning = handle.KeepTaskRunningForOrchestrator || IsTaskActivelyOrchestrated(handle.TaskId);
            var finalized = _store.FinalizeWorkCommandExecution(
                commandRunId: run.CommandRunId,
                finalStatus: finalStatus,
                exitCode: exitCode,
                stdout: stdout,
                stderr: stderr,
                outputTruncated: budget.IsTruncated,
                timedOut: timedOut,
                cancelled: cancelled,
                durationMs: durationMs,
                errorCode: errorCode,
                completedUtc: completedUtc,
                keepTaskRunningForOrchestrator: keepTaskRunning);

            _activeRuns.TryRemove(run.CommandRunId, out _);
            handle.SetResult(finalized);
        }
        catch (Exception ex)
        {
            await StopFlushLoopAsync(flushCts, flushLoopTask).ConfigureAwait(false);
            long completedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            try
            {
                _completedStreamTruncations[run.CommandRunId] = (handle.StdoutBuffer.IsTruncated, handle.StderrBuffer.IsTruncated);
                bool wasCancelled = handle.IsCancelRequested;
                bool wasInterrupted = !wasCancelled && handle.IsInterruptRequested;
                bool keepTaskRunning = handle.KeepTaskRunningForOrchestrator || IsTaskActivelyOrchestrated(handle.TaskId);
                var failed = _store.FinalizeWorkCommandExecution(
                    commandRunId: run.CommandRunId,
                    finalStatus: wasCancelled
                        ? WorkCommandStatus.Cancelled
                        : wasInterrupted
                            ? WorkCommandStatus.Interrupted
                            : WorkCommandStatus.Failed,
                    exitCode: null,
                    stdout: handle.StdoutBuffer.GetFullDecodedText(budget.IsTruncated),
                    stderr: ex.Message,
                    outputTruncated: budget.IsTruncated,
                    timedOut: false,
                    cancelled: wasCancelled,
                    durationMs: Math.Max(0, completedUtc - startedUtc),
                    errorCode: wasCancelled
                        ? "cancelled"
                        : wasInterrupted
                            ? "interrupted"
                            : "command_execution_error",
                    completedUtc: completedUtc,
                    keepTaskRunningForOrchestrator: keepTaskRunning);
                _activeRuns.TryRemove(run.CommandRunId, out _);
                handle.SetResult(failed);
            }
            catch (Exception inner)
            {
                _activeRuns.TryRemove(run.CommandRunId, out _);
                handle.SetException(inner);
            }
        }
        finally
        {
            _activeRuns.TryRemove(run.CommandRunId, out _);
            handle.Dispose();
        }
    }

    private async Task<string> DrainStreamBoundedAsync(
        Stream stream,
        string streamName,
        ActiveCommandHandle handle)
    {
        var targetBuffer = streamName == "stdout" ? handle.StdoutBuffer : handle.StderrBuffer;
        byte[] buffer = new byte[4096];

        try
        {
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false);
                if (read <= 0)
                    break;

                int keep = handle.Budget.ReserveBytes(read, out bool newlyTruncatedOnRead);
                string deltaText = targetBuffer.AppendBytesAndDecodeDelta(
                    buffer.AsSpan(0, keep),
                    truncatedOnAppend: newlyTruncatedOnRead || keep < read);

                if (deltaText.Length > 0 || newlyTruncatedOnRead)
                {
                    handle.MarkOutputDirty();
                    RaiseLiveOutputDelta(new WorkCommandLiveDelta(
                        CommandRunId: handle.CommandRunId,
                        StreamName: streamName,
                        DeltaText: deltaText,
                        Truncated: targetBuffer.IsTruncated || handle.Budget.IsTruncated));
                    TryFlushInterimOutputIfDue(handle);
                }
            }
        }
        catch (Exception)
        {
        }

        return targetBuffer.GetFullDecodedText(handle.Budget.IsTruncated);
    }

    private void RaiseLiveOutputDelta(WorkCommandLiveDelta delta)
    {
        var handlers = LiveOutputReceived;
        if (handlers is null)
            return;

        try
        {
            handlers.Invoke(this, delta);
        }
        catch (Exception)
        {
        }
    }

    private void TryFlushInterimOutputIfDue(ActiveCommandHandle handle)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        long nowTicksMs = Environment.TickCount64;
        if (!handle.TryAcquireFlushSlot(nowTicksMs, InterimDbFlushIntervalMs))
            return;

        FlushHandleOutputToStoreBestEffort(handle);
    }

    private async Task FlushRunningOutputLoopAsync(ActiveCommandHandle handle, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(InterimDbFlushIntervalMs));
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _disposed) != 0)
                    break;

                if (handle.ConsumeDirtyFlag())
                {
                    handle.RecordFlushTimestamp(Environment.TickCount64);
                    FlushHandleOutputToStoreBestEffort(handle);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private void FlushHandleOutputToStoreBestEffort(ActiveCommandHandle handle)
    {
        try
        {
            var snap = handle.CreateSnapshot(null);
            _store.UpdateRunningCommandOutput(
                commandRunId: handle.CommandRunId,
                stdout: snap.StdoutText,
                stderr: snap.StderrText,
                outputTruncated: snap.OutputTruncated);
        }
        catch (Exception)
        {
        }
    }

    private static async Task StopFlushLoopAsync(CancellationTokenSource flushCts, Task flushLoopTask)
    {
        try
        {
            flushCts.Cancel();
        }
        catch (Exception)
        {
        }

        try
        {
            await flushLoopTask.ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static ReadOnlySpan<byte> TrimIncompleteUtf8Tail(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return bytes;

        int checkLimit = Math.Min(bytes.Length, 4);
        for (int back = 1; back <= checkLimit; back++)
        {
            byte b = bytes[^back];
            if ((b & 0x80) == 0)
                return bytes; // ASCII byte is complete

            if ((b & 0xC0) == 0xC0)
            {
                int expectedLen = (b & 0xE0) == 0xC0 ? 2
                    : (b & 0xF0) == 0xE0 ? 3
                    : (b & 0xF8) == 0xF0 ? 4
                    : 1;

                if (back < expectedLen)
                    return bytes[..^back];

                return bytes;
            }
        }

        return bytes;
    }

    private static ProcessStartInfo BuildProcessStartInfo(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory)
    {
        string resolvedExe = ResolveExecutablePath(executable, workingDirectory);
        string ext = Path.GetExtension(resolvedExe);
        bool isCmdBatch = ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                          ext.Equals(".bat", StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo
        {
            FileName = isCmdBatch ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : resolvedExe,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        if (isCmdBatch)
        {
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(resolvedExe);
        }

        foreach (string arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        return psi;
    }

    private static string ResolveExecutablePath(string executable, string workingDirectory)
    {
        string trimmed = executable.Trim();
        bool hasDirectoryPart = Path.IsPathRooted(trimmed) ||
                                trimmed.Contains(Path.DirectorySeparatorChar) ||
                                trimmed.Contains(Path.AltDirectorySeparatorChar);

        string[] winExts = [".exe", ".com", ".cmd", ".bat"];

        if (hasDirectoryPart)
        {
            string candidate = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(workingDirectory, trimmed));

            if (File.Exists(candidate))
                return candidate;

            if (string.IsNullOrEmpty(Path.GetExtension(candidate)))
            {
                foreach (string ext in winExts)
                {
                    if (File.Exists(candidate + ext))
                        return candidate + ext;
                }
            }

            return candidate;
        }

        bool hasExt = !string.IsNullOrEmpty(Path.GetExtension(trimmed));
        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                if (hasExt)
                {
                    string full = Path.Combine(rawDir, trimmed);
                    if (File.Exists(full))
                        return full;
                }
                else
                {
                    foreach (string ext in winExts)
                    {
                        string full = Path.Combine(rawDir, trimmed + ext);
                        if (File.Exists(full))
                            return full;
                    }
                }
            }
            catch (Exception)
            {
            }
        }

        return trimmed;
    }

    public static string FormatCommandDisplay(string executable, IReadOnlyList<string> arguments)
    {
        var sb = new StringBuilder();
        sb.Append(QuoteTokenIfNeeded(executable));
        foreach (string arg in arguments)
        {
            sb.Append(' ').Append(QuoteTokenIfNeeded(arg));
        }

        return sb.ToString();
    }

    private static string QuoteTokenIfNeeded(string token)
    {
        if (string.IsNullOrEmpty(token))
            return "\"\"";

        bool needsQuotes = false;
        foreach (char c in token)
        {
            if (char.IsWhiteSpace(c) || c == '"')
            {
                needsQuotes = true;
                break;
            }
        }

        if (!needsQuotes)
            return token;

        return "\"" + token.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";
    }

    private static bool IsMissingExecutableException(Exception ex) =>
        ex is FileNotFoundException or DirectoryNotFoundException ||
        (ex is Win32Exception w32 && w32.NativeErrorCode is 2 or 3);

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                TryTaskKillProcessTree(process.Id);

            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }
    }

    private static void TryTaskKillProcessTree(int pid)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "taskkill.exe",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("/PID");
            psi.ArgumentList.Add(pid.ToString());
            psi.ArgumentList.Add("/T");
            psi.ArgumentList.Add("/F");

            using var killer = Process.Start(psi);
            if (killer is not null)
                killer.WaitForExit(1500);
        }
        catch (Exception)
        {
        }
    }

    private static async Task WaitForExitBestEffortAsync(Process process, TimeSpan timeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeout);
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    private static void TryCloseStreamBestEffort(Stream stream)
    {
        try
        {
            stream.Close();
        }
        catch (Exception)
        {
        }
    }

    private sealed class SharedOutputBudget(int maxBytes)
    {
        private int _remaining = maxBytes;
        private int _truncated;

        public bool IsTruncated => Volatile.Read(ref _truncated) != 0;

        public int ReserveBytes(int count, out bool newlyTruncated)
        {
            newlyTruncated = false;
            while (true)
            {
                int current = Volatile.Read(ref _remaining);
                if (current <= 0)
                {
                    newlyTruncated = Interlocked.Exchange(ref _truncated, 1) == 0;
                    return 0;
                }

                int grant = Math.Min(current, count);
                int next = current - grant;
                if (Interlocked.CompareExchange(ref _remaining, next, current) == current)
                {
                    if (grant < count)
                        newlyTruncated = Interlocked.Exchange(ref _truncated, 1) == 0;
                    return grant;
                }
            }
        }
    }

    private sealed class LiveStreamAccumulator : IDisposable
    {
        private readonly object _sync = new();
        private readonly MemoryStream _stream = new();
        private int _decodedByteOffset;
        private bool _isTruncated;

        public bool IsTruncated
        {
            get
            {
                lock (_sync)
                    return _isTruncated;
            }
        }

        public string AppendBytesAndDecodeDelta(ReadOnlySpan<byte> bytesToAppend, bool truncatedOnAppend)
        {
            lock (_sync)
            {
                if (truncatedOnAppend)
                    _isTruncated = true;

                if (!bytesToAppend.IsEmpty)
                    _stream.Write(bytesToAppend);

                if (_stream.Length == 0 || _decodedByteOffset >= _stream.Length)
                    return "";

                ReadOnlySpan<byte> allBytes = _stream.GetBuffer().AsSpan(0, (int)_stream.Length);
                int safeEnd = TrimIncompleteUtf8Tail(allBytes).Length;
                if (safeEnd <= _decodedByteOffset)
                    return "";

                string delta = Utf8NoBom.GetString(allBytes.Slice(_decodedByteOffset, safeEnd - _decodedByteOffset));
                _decodedByteOffset = safeEnd;
                return delta;
            }
        }

        public (string Text, bool Truncated) GetSnapshot(bool globalTruncated)
        {
            lock (_sync)
            {
                if (_stream.Length == 0)
                    return ("", _isTruncated);

                ReadOnlySpan<byte> allBytes = _stream.GetBuffer().AsSpan(0, (int)_stream.Length);
                ReadOnlySpan<byte> safeBytes = TrimIncompleteUtf8Tail(allBytes);
                _ = globalTruncated;
                return (Utf8NoBom.GetString(safeBytes), _isTruncated);
            }
        }

        public string GetFullDecodedText(bool globalTruncated)
        {
            lock (_sync)
            {
                if (_stream.Length == 0)
                    return "";

                ReadOnlySpan<byte> bytes = _stream.GetBuffer().AsSpan(0, (int)_stream.Length);
                if (globalTruncated || _isTruncated)
                    bytes = TrimIncompleteUtf8Tail(bytes);

                return Utf8NoBom.GetString(bytes);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _stream.Dispose();
            }
        }
    }

    private sealed class ActiveCommandHandle(
        string commandRunId,
        string? taskId,
        string? stepId,
        Process process,
        int? pid,
        WorkCommandRun initialRun,
        SharedOutputBudget budget,
        bool keepTaskRunningForOrchestrator) : IDisposable
    {
        private readonly CancellationTokenSource _manualCancelCts = new();
        private readonly TaskCompletionSource<WorkCommandRun> _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _cancelRequested;
        private int _interruptRequested;
        private int _dirtyOutput;
        private long _lastFlushTickMs;

        public string CommandRunId { get; } = commandRunId;
        public string? TaskId { get; } = taskId;
        public string? StepId { get; } = stepId;
        public Process Process { get; } = process;
        public int? Pid { get; } = pid;
        public WorkCommandRun InitialRun { get; } = initialRun;
        public SharedOutputBudget Budget { get; } = budget;
        public LiveStreamAccumulator StdoutBuffer { get; } = new();
        public LiveStreamAccumulator StderrBuffer { get; } = new();
        public bool KeepTaskRunningForOrchestrator { get; } = keepTaskRunningForOrchestrator;
        public CancellationToken ManualCancelToken => _manualCancelCts.Token;
        public bool IsCancelRequested => Volatile.Read(ref _cancelRequested) != 0;
        public bool IsInterruptRequested => Volatile.Read(ref _interruptRequested) != 0;
        public Task<WorkCommandRun> CompletionTask => _tcs.Task;

        public void MarkOutputDirty() => Interlocked.Exchange(ref _dirtyOutput, 1);

        public bool ConsumeDirtyFlag() => Interlocked.Exchange(ref _dirtyOutput, 0) != 0;

        public void RecordFlushTimestamp(long nowTickMs) => Interlocked.Exchange(ref _lastFlushTickMs, nowTickMs);

        public bool TryAcquireFlushSlot(long nowTickMs, int minIntervalMs)
        {
            long prev = Interlocked.Read(ref _lastFlushTickMs);
            if (prev != 0 && (nowTickMs - prev) < minIntervalMs)
                return false;

            if (Interlocked.CompareExchange(ref _lastFlushTickMs, nowTickMs, prev) != prev)
                return false;

            Interlocked.Exchange(ref _dirtyOutput, 0);
            return true;
        }

        public WorkCommandLiveSnapshot CreateSnapshot(WorkCommandRun? dbRun)
        {
            bool globalTrunc = Budget.IsTruncated;
            var (stdout, stdoutTrunc) = StdoutBuffer.GetSnapshot(globalTrunc);
            var (stderr, stderrTrunc) = StderrBuffer.GetSnapshot(globalTrunc);
            var meta = dbRun ?? InitialRun;

            return new WorkCommandLiveSnapshot(
                CommandRunId: CommandRunId,
                StdoutText: stdout,
                StderrText: stderr,
                StdoutTruncated: stdoutTrunc,
                StderrTruncated: stderrTrunc,
                OutputTruncated: globalTrunc || stdoutTrunc || stderrTrunc,
                IsRunning: true,
                Pid: Pid ?? meta.Pid,
                ExitCode: null,
                Status: WorkCommandStatus.Running,
                Executable: meta.Executable,
                CommandDisplay: meta.CommandDisplay,
                WorkingDirectory: meta.WorkingDirectory);
        }

        public void RequestCancel()
        {
            if (Interlocked.Exchange(ref _cancelRequested, 1) == 0)
            {
                try
                {
                    _manualCancelCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void RequestInterrupt()
        {
            if (Interlocked.Exchange(ref _interruptRequested, 1) == 0)
            {
                try
                {
                    _manualCancelCts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void SetResult(WorkCommandRun run) => _tcs.TrySetResult(run);
        public void SetException(Exception ex) => _tcs.TrySetException(ex);

        public void Dispose()
        {
            try
            {
                _manualCancelCts.Dispose();
            }
            catch (Exception)
            {
            }

            StdoutBuffer.Dispose();
            StderrBuffer.Dispose();

            try
            {
                Process.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }
}
