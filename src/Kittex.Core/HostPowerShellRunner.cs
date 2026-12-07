using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed class HostPowerShellRunner : IAsyncDisposable, IDisposable
{
    public const int DefaultTimeoutMs = 30_000;
    public const int MaxAllowedTimeoutMs = 600_000;
    public const int DefaultMaxOutputBytes = 262_144;
    public const int MaxAllowedOutputBytes = 16 * 1024 * 1024;
    private const int InterimDbFlushIntervalMs = 100;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions SidecarJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly WorkspaceStore _store;
    private readonly WorkCoordinator? _coordinator;
    private readonly ConcurrentDictionary<string, ActivePowerShellHandle> _activeRuns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (bool StdoutTruncated, bool StderrTruncated)> _completedTruncations = new(StringComparer.Ordinal);
    private int _disposed;

    public event Action<WorkCommandLiveOutputDelta>? LiveOutputReceived;

    public HostPowerShellRunner(WorkspaceStore store, WorkCoordinator? coordinator = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _coordinator = coordinator;
    }

    public WorkspaceStore Store => _store;

    public WorkCoordinator? Coordinator => _coordinator;

    public int ActiveProcessCount => _activeRuns.Count;

    public (HostActionJournalRecord Journal, WorkCommandRun? MirroredCommandRun, PowerShellCommandSafetyAnalysis Safety) CreatePreview(
        HostPowerShellRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return CreatePreview(
            command: request.Command,
            scriptPath: request.ScriptPath,
            arguments: request.Arguments,
            workingDirectory: request.WorkingDirectory,
            expectedEffects: request.ExpectedEffects,
            shell: request.Shell,
            timeoutMs: request.TimeoutMs,
            maxOutputBytes: request.MaxOutputBytes,
            projectId: request.ProjectId,
            taskId: request.TaskId,
            stepId: request.StepId,
            threadId: request.ThreadId,
            operationId: request.OperationId);
    }

    public (HostActionJournalRecord Journal, WorkCommandRun? MirroredCommandRun, PowerShellCommandSafetyAnalysis Safety) CreatePreview(
        string? command = null,
        string? scriptPath = null,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        string expectedEffects = "",
        string shell = "windows_powershell",
        int timeoutMs = DefaultTimeoutMs,
        int maxOutputBytes = DefaultMaxOutputBytes,
        string? projectId = null,
        string? taskId = null,
        string? stepId = null,
        string? threadId = null,
        string? operationId = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        bool hasCommand = !string.IsNullOrWhiteSpace(command);
        bool hasScript = !string.IsNullOrWhiteSpace(scriptPath);
        if (!hasCommand && !hasScript)
            throw new WorkspaceValidationException("invalid_argument", "Either a PowerShell 'command' or 'scriptPath' is required.");

        if (string.IsNullOrWhiteSpace(expectedEffects))
            throw new WorkspaceValidationException("invalid_argument", "Expected effects disclosure is required before running PowerShell.");

        if (timeoutMs <= 0 || timeoutMs > MaxAllowedTimeoutMs)
            throw new WorkspaceValidationException("invalid_argument", $"PowerShell timeoutMs must be between 1 and {MaxAllowedTimeoutMs}.");
        if (maxOutputBytes <= 0 || maxOutputBytes > MaxAllowedOutputBytes)
            throw new WorkspaceValidationException("invalid_argument", $"PowerShell maxOutputBytes must be between 1 and {MaxAllowedOutputBytes}.");

        string? normProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        string? normTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
        string? normStepId = string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim();
        string? normThreadId = string.IsNullOrWhiteSpace(threadId) ? null : threadId.Trim();
        string effOperationId = string.IsNullOrWhiteSpace(operationId) ? $"op_{Guid.NewGuid():N}" : operationId.Trim();

        WorkspaceProject? project = normProjectId is not null ? _store.RequireProject(normProjectId) : null;
        string? projectRoot = !string.IsNullOrWhiteSpace(project?.RootPath)
            ? ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(project!.RootPath!))
            : null;

        string rawCwd = !string.IsNullOrWhiteSpace(workingDirectory)
            ? ResolveRelativeInput(workingDirectory, projectRoot)
            : (projectRoot ?? ResolveSafeDefaultWorkingDirectory());

        string resolvedWorkingDir;
        try
        {
            resolvedWorkingDir = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(rawCwd, _store.ProfileDirectory);
        }
        catch (WorkspaceValidationException ex)
        {
            RecordBlockedGuardJournal(normProjectId, normTaskId, normStepId, normThreadId, effOperationId, "command", rawCwd, command ?? scriptPath ?? "", expectedEffects, ex);
            throw;
        }

        if (File.Exists(resolvedWorkingDir) && !Directory.Exists(resolvedWorkingDir))
            throw new WorkspaceValidationException("not_a_directory", $"PowerShell working directory '{resolvedWorkingDir}' is a file, not a directory.");
        if (!Directory.Exists(resolvedWorkingDir))
            throw new WorkspaceNotFoundException("directory_not_found", $"PowerShell working directory '{resolvedWorkingDir}' does not exist.");

        var normalizedArgs = new List<string>(arguments?.Count ?? 0);
        if (arguments is not null)
        {
            foreach (string? arg in arguments)
            {
                string safe = arg ?? "";
                if (safe.IndexOf('\0') >= 0)
                    throw new WorkspaceValidationException("invalid_argument", "PowerShell arguments cannot contain NUL characters.");
                normalizedArgs.Add(safe);
            }
        }

        string? resolvedScriptPath = null;
        string? scriptSha256 = null;
        var inspectionBuilder = new StringBuilder();

        if (hasScript)
        {
            string rawScript = ResolveRelativeInput(scriptPath!, resolvedWorkingDir);
            try
            {
                resolvedScriptPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(rawScript, _store.ProfileDirectory);
            }
            catch (WorkspaceValidationException ex)
            {
                RecordBlockedGuardJournal(normProjectId, normTaskId, normStepId, normThreadId, effOperationId, "script", rawScript, scriptPath!, expectedEffects, ex);
                throw;
            }

            if (!File.Exists(resolvedScriptPath))
                throw new WorkspaceNotFoundException("file_not_found", $"PowerShell script '{resolvedScriptPath}' does not exist.");

            byte[] scriptBytes = File.ReadAllBytes(resolvedScriptPath);
            scriptSha256 = Convert.ToHexStringLower(SHA256.HashData(scriptBytes));
            string scriptText = Encoding.UTF8.GetString(scriptBytes);
            inspectionBuilder.AppendLine(scriptText);
        }

        if (hasCommand)
        {
            inspectionBuilder.AppendLine(command!.Trim());
        }

        if (normalizedArgs.Count > 0)
        {
            inspectionBuilder.AppendLine(string.Join(' ', normalizedArgs));
        }

        PowerShellCommandSafetyAnalysis safety;
        try
        {
            safety = HostSafetyBoundaryGuard.ValidatePowerShellCommandOrThrow(
                inspectionBuilder.ToString(),
                _store.ProfileDirectory);
        }
        catch (WorkspaceValidationException ex)
        {
            RecordBlockedGuardJournal(
                normProjectId,
                normTaskId,
                normStepId,
                normThreadId,
                effOperationId,
                hasScript ? "script" : "command",
                resolvedScriptPath ?? resolvedWorkingDir,
                command ?? resolvedScriptPath ?? "",
                expectedEffects,
                ex);
            throw;
        }

        string normalizedShell = NormalizeShellKind(shell);
        string resolvedPsExe = ResolvePowerShellExecutable(normalizedShell);
        var processArgs = BuildPowerShellInvocationArguments(hasScript, resolvedScriptPath, command, normalizedArgs);
        string displayCommand = FormatDisplayCommand(resolvedPsExe, hasScript, resolvedScriptPath, command, normalizedArgs);

        // When projectId != null, ensure a valid WorkTask (including rootless projects!) and mirror into work_command_runs
        WorkCommandRun? mirroredRun = null;
        string? ensuredTaskId = normTaskId;
        if (normProjectId is not null)
        {
            var ensuredTask = _store.EnsureWorkTaskForAutomation(
                normProjectId,
                normTaskId,
                normThreadId,
                $"PowerShell: {TruncateSingleLine(hasScript ? Path.GetFileName(resolvedScriptPath!) : command!, 56)}");
            ensuredTaskId = ensuredTask?.Id;

            string? validStepId = !string.IsNullOrWhiteSpace(normStepId) &&
                                  ensuredTaskId is not null &&
                                  _store.GetWorkStep(normStepId) is { } s &&
                                  string.Equals(s.TaskId, ensuredTaskId, StringComparison.Ordinal)
                ? s.Id
                : null;

            mirroredRun = _store.InsertWorkCommandPreview(
                projectId: normProjectId,
                taskId: ensuredTaskId,
                stepId: validStepId,
                operationId: effOperationId,
                executable: resolvedPsExe,
                arguments: processArgs,
                commandDisplay: displayCommand,
                workingDirectory: resolvedWorkingDir,
                expectedEffects: expectedEffects.Trim(),
                timeoutMs: timeoutMs,
                maxOutputBytes: maxOutputBytes);
        }

        string journalId = mirroredRun?.CommandRunId ?? $"psj_{Guid.NewGuid():N}";

        Directory.CreateDirectory(_store.HostStagingDirectory);
        string sidecarPath = Path.Combine(_store.HostStagingDirectory, $"ps_{journalId}.json");
        var sidecar = new PowerShellSidecarPayload(
            Executable: resolvedPsExe,
            Arguments: processArgs,
            WorkingDirectory: resolvedWorkingDir,
            TimeoutMs: timeoutMs,
            MaxOutputBytes: maxOutputBytes,
            Shell: normalizedShell,
            MirroredCommandRunId: mirroredRun?.CommandRunId);
        File.WriteAllBytes(sidecarPath, JsonSerializer.SerializeToUtf8Bytes(sidecar, SidecarJsonOptions));

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var journal = _store.UpsertHostActionJournal(new HostActionJournalRecord(
            Id: journalId,
            ProjectId: normProjectId,
            TaskId: ensuredTaskId,
            StepId: normStepId,
            ThreadId: normThreadId,
            OperationId: effOperationId,
            Category: "powershell",
            ActionKind: hasScript ? "script" : "command",
            TargetPath: resolvedScriptPath ?? resolvedWorkingDir,
            SecondaryPath: mirroredRun?.CommandRunId,
            WorkingDirectory: resolvedWorkingDir,
            CommandText: displayCommand,
            ExpectedEffects: expectedEffects.Trim(),
            IsDestructive: safety.IsDestructive,
            GrantId: null,
            ApprovalId: null,
            StagingPath: sidecarPath,
            UndoBackupPath: null,
            Pid: null,
            ExitCode: null,
            Stdout: "",
            Stderr: "",
            OutputTruncated: false,
            SourceSha256: scriptSha256,
            ResultSha256: null,
            Status: "previewed",
            ErrorCode: null,
            Summary: $"Previewed PowerShell ({normalizedShell}) in '{resolvedWorkingDir}': {expectedEffects.Trim()}",
            CreatedUtc: now,
            UpdatedUtc: now));

        return (journal, mirroredRun, safety);
    }

    public async Task<HostPowerShellOutcome> RunOrPauseAsync(
        HostPowerShellRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (journal, _, _) = CreatePreview(request);
        return await RunOrPauseAsync(
            journalId: journal.Id,
            policy: request.Policy,
            destructiveConfirmed: request.DestructiveConfirmed,
            pauseOnMissingGrant: request.PauseOnMissingGrant,
            explicitGrantId: request.ExplicitGrantId,
            planApproved: request.PlanApproved,
            ct: ct).ConfigureAwait(false);
    }

    public async Task<HostPowerShellOutcome> RunOrPauseAsync(
        string journalId,
        WorkExecutionPolicy policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
        bool destructiveConfirmed = false,
        bool pauseOnMissingGrant = true,
        string? explicitGrantId = null,
        bool planApproved = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var journal = ResolveJournalRecord(journalId);
        if (string.Equals(journal.Status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            var existingMirrored = GetMirroredRunIfAny(journal);
            return new HostPowerShellOutcome(true, false, false, "completed", null, journal.Summary, journal, existingMirrored);
        }

        if (journal.Status is "cancelled" or "denied" or "blocked_guard")
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"PowerShell journal '{journal.Id}' cannot run from status '{journal.Status}'.");
        }

        WorkspaceProject? project = !string.IsNullOrWhiteSpace(journal.ProjectId)
            ? _store.RequireProject(journal.ProjectId!)
            : null;
        string? projectRoot = !string.IsNullOrWhiteSpace(project?.RootPath)
            ? ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(project!.RootPath!))
            : null;

        var gate = EvaluatePowerShellGate(
            journal,
            projectRoot,
            policy,
            planApproved,
            destructiveConfirmed,
            explicitGrantId);

        if (gate.IsDenied)
        {
            CleanupSidecarBestEffort(journal.StagingPath);
            var deniedJournal = _store.UpsertHostActionJournal(journal with
            {
                GrantId = gate.MatchedGrant?.Id,
                StagingPath = null,
                Status = "denied",
                ErrorCode = "permission_denied",
                Summary = gate.Reason,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            var deniedMirrored = SyncMirroredStatus(deniedJournal, WorkCommandStatus.Denied, errorCode: "permission_denied");
            throw new WorkspaceValidationException("permission_denied", deniedJournal.Summary);
        }

        if (gate.NeedsApproval || gate.NeedsDestructiveConfirm)
        {
            bool isDestructiveGate = gate.NeedsDestructiveConfirm;
            string pausedStatus = isDestructiveGate ? "awaiting_destructive_confirm" : "awaiting_approval";
            string errCode = isDestructiveGate ? "destructive_confirmation_required" : "permission_denied";

            if (!pauseOnMissingGrant)
            {
                CleanupSidecarBestEffort(journal.StagingPath);
                var halted = _store.UpsertHostActionJournal(journal with
                {
                    StagingPath = null,
                    Status = isDestructiveGate ? "awaiting_destructive_confirm" : "denied",
                    ErrorCode = errCode,
                    Summary = gate.Reason,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                if (!isDestructiveGate)
                    _ = SyncMirroredStatus(halted, WorkCommandStatus.Denied, errorCode: "permission_denied");
                throw new WorkspaceValidationException(errCode, halted.Summary);
            }

            WorkApprovalRecord? approval = null;
            string? ensuredTaskId = journal.TaskId;
            if (!string.IsNullOrWhiteSpace(journal.ProjectId) && _coordinator is not null)
            {
                var ensuredTask = _store.EnsureWorkTaskForAutomation(
                    journal.ProjectId,
                    journal.TaskId,
                    journal.ThreadId,
                    $"PowerShell: {TruncateSingleLine(journal.CommandText, 56)}");
                if (ensuredTask is not null)
                {
                    ensuredTaskId = ensuredTask.Id;
                    string? validStepId = !string.IsNullOrWhiteSpace(journal.StepId) &&
                                          _store.GetWorkStep(journal.StepId) is { } s &&
                                          string.Equals(s.TaskId, ensuredTask.Id, StringComparison.Ordinal)
                        ? s.Id
                        : null;

                    string reqKey = isDestructiveGate ? $"host_destructive:{journal.Id}" : $"powershell:{journal.Id}";
                    var existingPending = _store.ListWorkApprovals(ensuredTask.Id)
                        .FirstOrDefault(a => a.Status == WorkApprovalStatus.Pending && string.Equals(a.RequestIdKey, reqKey, StringComparison.Ordinal));

                    string approvalGrantRoot = gate.RequiredApprovalRoot ?? journal.WorkingDirectory;
                    approval = existingPending ?? _coordinator.CreatePendingApproval(
                        projectId: journal.ProjectId!,
                        taskId: ensuredTask.Id,
                        stepId: validStepId,
                        request: new CodexApprovalRequest(
                            RequestIdKey: reqKey,
                            Kind: CodexApprovalKind.CommandExecution,
                            ThreadId: journal.ThreadId ?? "",
                            TurnId: "",
                            ItemId: validStepId ?? journal.Id,
                            Command: journal.CommandText,
                            WorkingDirectory: journal.WorkingDirectory,
                            Reason: gate.Reason,
                            GrantRoot: approvalGrantRoot),
                        source: WorkApprovalSource.LocalWork);
                }
            }

            var pausedJournal = _store.UpsertHostActionJournal(journal with
            {
                TaskId = ensuredTaskId,
                GrantId = null,
                ApprovalId = approval?.Id,
                Status = pausedStatus,
                ErrorCode = isDestructiveGate ? "destructive_confirmation_required" : "approval_required",
                Summary = gate.Reason,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });

            return new HostPowerShellOutcome(
                Ok: false,
                PausedForApproval: true,
                PausedForDestructiveConfirm: isDestructiveGate,
                Status: pausedStatus,
                ErrorCode: pausedJournal.ErrorCode,
                Summary: gate.Reason,
                Journal: pausedJournal,
                MirroredCommandRun: GetMirroredRunIfAny(pausedJournal),
                PendingApproval: approval);
        }

        var handle = StartAuthorizedHandle(journal, gate.MatchedGrant?.Id ?? explicitGrantId);
        await using var reg = ct.Register(() =>
        {
            handle.RequestCancel("cancelled");
            HostProcessContainment.KillProcessTreeBestEffort(handle.Process, handle.ReleaseJobHandle());
        });

        var outcome = await handle.CompletionTask.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return outcome;
    }

    public Task<(HostActionJournalRecord Journal, int Pid, WorkCommandRun? MirroredCommandRun)> StartAsync(
        string commandOrJournalId,
        string? explicitGrantId = null,
        bool destructiveConfirmed = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var journal = ResolveJournalRecord(commandOrJournalId);
        WorkspaceProject? project = !string.IsNullOrWhiteSpace(journal.ProjectId)
            ? _store.RequireProject(journal.ProjectId!)
            : null;
        string? projectRoot = !string.IsNullOrWhiteSpace(project?.RootPath)
            ? ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(project!.RootPath!))
            : null;

        WorkExecutionPolicy effectivePolicy = project is not null
            ? _store.GetWorkExecutionPolicy(project.Id, journal.ThreadId)
            : WorkExecutionPolicy.AskBeforeEditsAndCommands;

        var gate = EvaluatePowerShellGate(
            journal,
            projectRoot,
            effectivePolicy,
            planApproved: true,
            destructiveConfirmed: destructiveConfirmed,
            explicitGrantId: explicitGrantId);

        if (gate.IsDenied)
            throw new WorkspaceValidationException("permission_denied", gate.Reason);
        if (gate.NeedsDestructiveConfirm)
            throw new WorkspaceValidationException("destructive_confirmation_required", gate.Reason);
        if (gate.NeedsApproval)
            throw new WorkspaceValidationException("permission_denied", gate.Reason);

        var handle = StartAuthorizedHandle(journal, gate.MatchedGrant?.Id);
        var updatedJournal = _store.RequireHostActionJournal(journal.Id);
        return Task.FromResult((updatedJournal, handle.Pid, GetMirroredRunIfAny(updatedJournal)));
    }

    public async Task<HostPowerShellOutcome> WaitForCompletionAsync(string commandOrJournalId, CancellationToken ct = default)
    {
        var journal = ResolveJournalRecord(commandOrJournalId);
        if (_activeRuns.TryGetValue(journal.Id, out var handle))
        {
            return await handle.CompletionTask.WaitAsync(ct).ConfigureAwait(false);
        }

        bool ok = string.Equals(journal.Status, "completed", StringComparison.OrdinalIgnoreCase);
        return new HostPowerShellOutcome(
            Ok: ok,
            PausedForApproval: journal.Status is "awaiting_approval" or "awaiting_destructive_confirm",
            PausedForDestructiveConfirm: journal.Status == "awaiting_destructive_confirm",
            Status: journal.Status,
            ErrorCode: journal.ErrorCode,
            Summary: journal.Summary,
            Journal: journal,
            MirroredCommandRun: GetMirroredRunIfAny(journal));
    }

    public HostActionJournalRecord DenyPendingJournal(string commandOrJournalId, string? reason = null)
    {
        var journal = ResolveJournalRecord(commandOrJournalId);
        CleanupSidecarBestEffort(journal.StagingPath);
        string summary = string.IsNullOrWhiteSpace(reason) ? "PowerShell execution denied by user." : reason.Trim();
        var denied = _store.UpsertHostActionJournal(journal with
        {
            StagingPath = null,
            Status = "denied",
            ErrorCode = "permission_denied",
            Summary = summary,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
        _ = SyncMirroredStatus(denied, WorkCommandStatus.Denied, errorCode: "permission_denied");
        return denied;
    }

    public WorkCommandLiveSnapshot? GetLiveSnapshot(string commandOrJournalId)
    {
        if (string.IsNullOrWhiteSpace(commandOrJournalId))
            return null;

        string trimmed = commandOrJournalId.Trim();
        if (_activeRuns.TryGetValue(trimmed, out var active))
        {
            return active.CreateSnapshot();
        }

        var journal = _store.GetHostActionJournal(trimmed) ?? _store.FindHostActionJournalByOperationId(trimmed);
        if (journal is null || !string.Equals(journal.Category, "powershell", StringComparison.OrdinalIgnoreCase))
            return null;

        if (_activeRuns.TryGetValue(journal.Id, out var activeByJournal))
        {
            return activeByJournal.CreateSnapshot();
        }

        bool stdoutTrunc = journal.OutputTruncated && journal.Stdout.Length > 0;
        bool stderrTrunc = journal.OutputTruncated && journal.Stderr.Length > 0;
        if (_completedTruncations.TryGetValue(journal.Id, out var truncFlags))
        {
            stdoutTrunc = truncFlags.StdoutTruncated;
            stderrTrunc = truncFlags.StderrTruncated;
        }

        return new WorkCommandLiveSnapshot(
            CommandRunId: journal.SecondaryPath ?? journal.Id,
            StdoutText: journal.Stdout,
            StderrText: journal.Stderr,
            StdoutTruncated: stdoutTrunc,
            StderrTruncated: stderrTrunc,
            OutputTruncated: journal.OutputTruncated,
            IsRunning: journal.Status == "running",
            Pid: journal.Pid,
            ExitCode: journal.ExitCode,
            Status: MapJournalStatusToWorkCommandStatus(journal.Status),
            Executable: "powershell.exe",
            CommandDisplay: journal.CommandText,
            WorkingDirectory: journal.WorkingDirectory);
    }

    public async Task<HostPowerShellOutcome> StopAsync(
        string commandOrJournalId,
        string reason = "stopped",
        CancellationToken ct = default)
    {
        string safeReason = string.IsNullOrWhiteSpace(reason) ? "stopped" : reason.Trim();
        var journal = ResolveJournalRecord(commandOrJournalId);

        if (_activeRuns.TryGetValue(journal.Id, out var active))
        {
            active.RequestCancel(safeReason);
            HostProcessContainment.KillProcessTreeBestEffort(active.Process, active.ReleaseJobHandle());
            return await active.CompletionTask.WaitAsync(ct).ConfigureAwait(false);
        }

        if (journal.Status is "previewed" or "awaiting_approval" or "awaiting_destructive_confirm" or "running")
        {
            CleanupSidecarBestEffort(journal.StagingPath);
            var stoppedJournal = _store.UpsertHostActionJournal(journal with
            {
                StagingPath = null,
                Status = "stopped",
                ErrorCode = safeReason,
                Summary = $"PowerShell command stopped ({safeReason}).",
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            var mirrored = SyncMirroredStatus(stoppedJournal, WorkCommandStatus.Cancelled, cancelled: true, errorCode: safeReason);
            return new HostPowerShellOutcome(false, false, false, "stopped", safeReason, stoppedJournal.Summary, stoppedJournal, mirrored);
        }

        return new HostPowerShellOutcome(
            Ok: journal.Status == "completed",
            PausedForApproval: false,
            PausedForDestructiveConfirm: false,
            Status: journal.Status,
            ErrorCode: journal.ErrorCode,
            Summary: journal.Summary,
            Journal: journal,
            MirroredCommandRun: GetMirroredRunIfAny(journal));
    }

    public async Task<int> StopAllAsync(string reason = "emergency_stop")
    {
        string safeReason = string.IsNullOrWhiteSpace(reason) ? "emergency_stop" : reason.Trim();
        var handles = _activeRuns.Values.Distinct().ToArray();
        int count = 0;

        foreach (var h in handles)
        {
            h.RequestCancel(safeReason);
            HostProcessContainment.KillProcessTreeBestEffort(h.Process, h.ReleaseJobHandle());
            count++;
        }

        foreach (var h in handles)
        {
            try
            {
                _ = await h.CompletionTask.WaitAsync(TimeSpan.FromMilliseconds(750)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        return count;
    }

    // ==================== Process Execution & Live Stream Pump ====================

    private ActivePowerShellHandle StartAuthorizedHandle(HostActionJournalRecord journal, string? grantId)
    {
        // Re-validate working directory & target path before process launch (TOCTOU guard)
        _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(journal.WorkingDirectory, _store.ProfileDirectory);
        if (journal.ActionKind == "script" && !string.IsNullOrWhiteSpace(journal.TargetPath))
        {
            _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(journal.TargetPath, _store.ProfileDirectory);
            if (!File.Exists(journal.TargetPath))
                throw new WorkspaceNotFoundException("file_not_found", $"PowerShell script '{journal.TargetPath}' does not exist.");
            string currentScript = File.ReadAllText(journal.TargetPath, Encoding.UTF8);
            _ = HostSafetyBoundaryGuard.ValidatePowerShellCommandOrThrow(currentScript, _store.ProfileDirectory);
        }

        PowerShellSidecarPayload? sidecar = null;
        if (!string.IsNullOrWhiteSpace(journal.StagingPath) && File.Exists(journal.StagingPath))
        {
            try
            {
                sidecar = JsonSerializer.Deserialize<PowerShellSidecarPayload>(
                    File.ReadAllBytes(journal.StagingPath),
                    SidecarJsonOptions);
            }
            catch
            {
            }
        }

        string psExe = sidecar?.Executable ?? ResolvePowerShellExecutable("windows_powershell");
        IReadOnlyList<string> args = sidecar?.Arguments ?? ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", journal.CommandText];
        string cwd = sidecar?.WorkingDirectory ?? journal.WorkingDirectory;
        int timeoutMs = sidecar?.TimeoutMs is > 0 ? sidecar.TimeoutMs : DefaultTimeoutMs;
        int maxOutputBytes = sidecar?.MaxOutputBytes is > 0 ? sidecar.MaxOutputBytes : DefaultMaxOutputBytes;
        string commandRunId = sidecar?.MirroredCommandRunId ?? journal.SecondaryPath ?? journal.Id;

        var psi = new ProcessStartInfo
        {
            FileName = psExe,
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        foreach (string a in args)
            psi.ArgumentList.Add(a);

        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!process.Start())
        {
            process.Dispose();
            throw new WorkspaceValidationException("process_start_failed", $"Failed to start '{psExe}'.");
        }

        try { process.StandardInput.Close(); } catch { }

        IntPtr jobHandle = HostProcessContainment.TryAssignKillOnCloseJob(
            process,
            HostProcessContainment.DefaultHostProcessMaxMemoryBytes);

        int pid = process.Id;
        long startedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var runningJournal = _store.UpsertHostActionJournal(journal with
        {
            GrantId = grantId ?? journal.GrantId,
            Pid = pid,
            Stdout = "",
            Stderr = "",
            OutputTruncated = false,
            Status = "running",
            ErrorCode = null,
            Summary = $"Running PowerShell (PID {pid}) in '{cwd}'.",
            UpdatedUtc = startedUtc
        });

        if (!string.IsNullOrWhiteSpace(runningJournal.ProjectId) && !string.IsNullOrWhiteSpace(runningJournal.SecondaryPath))
        {
            _ = _store.SyncMirroredPowerShellCommandRun(
                commandRunId: runningJournal.SecondaryPath!,
                status: WorkCommandStatus.Running,
                pid: pid,
                exitCode: null,
                stdout: "",
                stderr: "",
                outputTruncated: false,
                timedOut: false,
                cancelled: false,
                durationMs: 0,
                errorCode: null,
                grantId: runningJournal.GrantId,
                startedUtc: startedUtc,
                incrementExecutionCount: true);
        }

        var handle = new ActivePowerShellHandle(
            journalId: runningJournal.Id,
            commandRunId: commandRunId,
            executable: psExe,
            commandDisplay: runningJournal.CommandText,
            workingDirectory: cwd,
            maxOutputBytes: maxOutputBytes,
            startedUtc: startedUtc,
            process: process,
            jobHandle: jobHandle);

        _activeRuns[runningJournal.Id] = handle;
        if (!string.Equals(commandRunId, runningJournal.Id, StringComparison.Ordinal))
            _activeRuns[commandRunId] = handle;

        handle.StartMonitorTask(MonitorExecutionAsync(handle, runningJournal, timeoutMs));
        return handle;
    }

    private async Task<HostPowerShellOutcome> MonitorExecutionAsync(
        ActivePowerShellHandle handle,
        HostActionJournalRecord initialJournal,
        int timeoutMs)
    {
        using var timeoutCts = new CancellationTokenSource(timeoutMs);
        using var flushStopCts = new CancellationTokenSource();

        await using var timeoutReg = timeoutCts.Token.Register(() =>
        {
            handle.MarkTimedOut();
            HostProcessContainment.KillProcessTreeBestEffort(handle.Process, handle.ReleaseJobHandle());
        });

        var stdoutPump = PumpStreamAsync(handle, handle.Process.StandardOutput.BaseStream, "stdout");
        var stderrPump = PumpStreamAsync(handle, handle.Process.StandardError.BaseStream, "stderr");
        var interimFlushLoop = PeriodicInterimFlushAsync(handle, initialJournal, flushStopCts.Token);

        try
        {
            await handle.Process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await Task.WhenAll(stdoutPump, stderrPump).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
        }

        flushStopCts.Cancel();
        try { await interimFlushLoop.ConfigureAwait(false); } catch { }

        _activeRuns.TryRemove(handle.JournalId, out _);
        _activeRuns.TryRemove(handle.CommandRunId, out _);
        HostProcessContainment.KillProcessTreeBestEffort(handle.Process, handle.ReleaseJobHandle());
        CleanupSidecarBestEffort(initialJournal.StagingPath);

        int? exitCode = null;
        try { if (handle.Process.HasExited) exitCode = handle.Process.ExitCode; } catch { }
        handle.Process.Dispose();

        var (stdoutText, stderrText, stdoutTrunc, stderrTrunc, anyTrunc) = handle.CaptureOutputs();
        _completedTruncations[handle.JournalId] = (stdoutTrunc, stderrTrunc);

        long completedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long durationMs = Math.Max(0, completedUtc - handle.StartedUtc);

        string finalJournalStatus;
        WorkCommandStatus mirroredStatus;
        string? errorCode;
        string summary;
        bool ok = false;

        if (handle.CancelReason is { } cancelReason)
        {
            bool isDisposedInterrupt = string.Equals(cancelReason, "disposed", StringComparison.OrdinalIgnoreCase);
            finalJournalStatus = isDisposedInterrupt ? "interrupted" : "stopped";
            mirroredStatus = isDisposedInterrupt ? WorkCommandStatus.Interrupted : WorkCommandStatus.Cancelled;
            errorCode = cancelReason;
            summary = $"PowerShell stopped ({cancelReason}) after {durationMs} ms.";
        }
        else if (handle.TimedOut)
        {
            finalJournalStatus = "timed_out";
            mirroredStatus = WorkCommandStatus.TimedOut;
            errorCode = "command_timed_out";
            summary = $"PowerShell timed out after {timeoutMs} ms.";
        }
        else if (exitCode == 0)
        {
            ok = true;
            finalJournalStatus = "completed";
            mirroredStatus = WorkCommandStatus.Completed;
            errorCode = null;
            summary = $"PowerShell completed (exit 0) in {durationMs} ms.";
        }
        else
        {
            finalJournalStatus = "failed";
            mirroredStatus = WorkCommandStatus.Failed;
            errorCode = "non_zero_exit";
            summary = $"PowerShell exited with code {exitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.";
        }

        HostActionJournalRecord finalJournal = initialJournal;
        WorkCommandRun? finalMirrored = null;
        try
        {
            finalJournal = _store.UpsertHostActionJournal(initialJournal with
            {
                StagingPath = null,
                Pid = handle.Pid,
                ExitCode = exitCode,
                Stdout = stdoutText,
                Stderr = stderrText,
                OutputTruncated = anyTrunc,
                Status = finalJournalStatus,
                ErrorCode = errorCode,
                Summary = summary,
                UpdatedUtc = completedUtc
            });

            if (!string.IsNullOrWhiteSpace(finalJournal.ProjectId) && !string.IsNullOrWhiteSpace(finalJournal.SecondaryPath))
            {
                finalMirrored = _store.SyncMirroredPowerShellCommandRun(
                    commandRunId: finalJournal.SecondaryPath!,
                    status: mirroredStatus,
                    pid: handle.Pid,
                    exitCode: exitCode,
                    stdout: stdoutText,
                    stderr: stderrText,
                    outputTruncated: anyTrunc,
                    timedOut: handle.TimedOut,
                    cancelled: handle.CancelReason is not null && !string.Equals(handle.CancelReason, "disposed", StringComparison.OrdinalIgnoreCase),
                    durationMs: durationMs,
                    errorCode: errorCode,
                    grantId: finalJournal.GrantId,
                    completedUtc: completedUtc);
            }
        }
        catch (ObjectDisposedException)
        {
        }

        return new HostPowerShellOutcome(
            Ok: ok,
            PausedForApproval: false,
            PausedForDestructiveConfirm: false,
            Status: finalJournalStatus,
            ErrorCode: errorCode,
            Summary: summary,
            Journal: finalJournal,
            MirroredCommandRun: finalMirrored);
    }

    private async Task PumpStreamAsync(ActivePowerShellHandle handle, Stream stream, string streamName)
    {
        byte[] byteBuf = new byte[4096];
        char[] charBuf = new char[4096];
        Decoder decoder = Utf8NoBom.GetDecoder();

        try
        {
            while (true)
            {
                int bytesRead = await stream.ReadAsync(byteBuf).ConfigureAwait(false);
                if (bytesRead <= 0)
                    break;

                int charsDecoded = decoder.GetChars(byteBuf, 0, bytesRead, charBuf, 0, flush: false);
                if (charsDecoded <= 0)
                    continue;

                var (acceptedText, truncated) = handle.AppendChunk(streamName, charBuf.AsSpan(0, charsDecoded));
                if (acceptedText.Length > 0 || truncated)
                {
                    var delta = new WorkCommandLiveOutputDelta(
                        CommandRunId: handle.CommandRunId,
                        JournalId: handle.JournalId,
                        StreamName: streamName,
                        DeltaText: acceptedText,
                        Truncated: truncated);
                    try { LiveOutputReceived?.Invoke(delta); } catch { }
                }
            }

            int tailChars = decoder.GetChars([], 0, 0, charBuf, 0, flush: true);
            if (tailChars > 0)
            {
                var (acceptedTail, truncated) = handle.AppendChunk(streamName, charBuf.AsSpan(0, tailChars));
                if (acceptedTail.Length > 0 || truncated)
                {
                    var delta = new WorkCommandLiveOutputDelta(
                        CommandRunId: handle.CommandRunId,
                        JournalId: handle.JournalId,
                        StreamName: streamName,
                        DeltaText: acceptedTail,
                        Truncated: truncated);
                    try { LiveOutputReceived?.Invoke(delta); } catch { }
                }
            }
        }
        catch
        {
        }
    }

    private async Task PeriodicInterimFlushAsync(
        ActivePowerShellHandle handle,
        HostActionJournalRecord baseJournal,
        CancellationToken stopToken)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(InterimDbFlushIntervalMs));
            while (await timer.WaitForNextTickAsync(stopToken).ConfigureAwait(false))
            {
                if (!handle.ConsumeDirtyFlag())
                    continue;

                var (stdout, stderr, _, _, anyTrunc) = handle.CaptureOutputs();
                try
                {
                    if (_store.GetHostActionJournal(handle.JournalId) is { Status: "running" } liveJournal)
                    {
                        _ = _store.UpsertHostActionJournal(liveJournal with
                        {
                            Stdout = stdout,
                            Stderr = stderr,
                            OutputTruncated = anyTrunc,
                            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        });
                    }

                    if (!string.IsNullOrWhiteSpace(baseJournal.ProjectId) && !string.IsNullOrWhiteSpace(baseJournal.SecondaryPath))
                    {
                        _store.UpdateRunningCommandOutput(baseJournal.SecondaryPath!, stdout, stderr, anyTrunc);
                    }
                }
                catch
                {
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ==================== Policy & Grant Evaluation ====================

    private (bool IsDenied, bool NeedsApproval, bool NeedsDestructiveConfirm, HostAccessGrantRecord? MatchedGrant, string? RequiredApprovalRoot, string Reason) EvaluatePowerShellGate(
        HostActionJournalRecord journal,
        string? projectRoot,
        WorkExecutionPolicy policy,
        bool planApproved,
        bool destructiveConfirmed,
        string? explicitGrantId)
    {
        string targetCheckPath = !string.IsNullOrWhiteSpace(journal.TargetPath) ? journal.TargetPath : journal.WorkingDirectory;
        bool hasSeparateScriptPath = !ScopedFileExplorer.PathsEqual(targetCheckPath, journal.WorkingDirectory);

        bool cwdInsideProjectRoot =
            !string.IsNullOrWhiteSpace(projectRoot) &&
            HostSafetyBoundaryGuard.IsLexicallyAndPhysicallyInsideRoot(journal.WorkingDirectory, projectRoot);
        bool scriptInsideProjectRoot =
            !hasSeparateScriptPath
                ? cwdInsideProjectRoot
                : (!string.IsNullOrWhiteSpace(projectRoot) &&
                   HostSafetyBoundaryGuard.IsLexicallyAndPhysicallyInsideRoot(targetCheckPath, projectRoot));

        bool isPlanApprovedEffective = planApproved || IsPlanApprovedOnTask(journal.TaskId);
        bool policyAllowsInProject =
            policy == WorkExecutionPolicy.AutoWithinProjectScope ||
            (policy == WorkExecutionPolicy.PlanFirst && isPlanApprovedEffective);

        // Honor workspace-scoped Command deny grants before any allow/destructive decision when inside a rooted project
        if (projectRoot is not null &&
            !string.IsNullOrWhiteSpace(journal.ProjectId) &&
            _coordinator is not null)
        {
            if (cwdInsideProjectRoot && TryCheckWorkspaceCommandDenied(projectRoot, journal, journal.WorkingDirectory, out string? cwdWsDenyReason))
                return (true, false, false, null, null, cwdWsDenyReason!);

            if (hasSeparateScriptPath && scriptInsideProjectRoot && TryCheckWorkspaceCommandDenied(projectRoot, journal, targetCheckPath, out string? scriptWsDenyReason))
                return (true, false, false, null, null, scriptWsDenyReason!);
        }

        // If destructive and not yet confirmed, inspect grants first without prematurely consuming a Once grant
        if (journal.IsDestructive && !destructiveConfirmed)
        {
            string? normTaskId = string.IsNullOrWhiteSpace(journal.TaskId) ? null : journal.TaskId.Trim();
            static bool MatchesTaskScope(HostAccessGrantRecord g, string? tid) =>
                g.ScopeKind != HostGrantScopeKind.Task ||
                (!string.IsNullOrWhiteSpace(tid) && !string.IsNullOrWhiteSpace(g.TaskId) && string.Equals(g.TaskId, tid, StringComparison.Ordinal));

            var grants = _store.ListHostAccessGrants(journal.ProjectId, includeRevoked: false);
            foreach (var g in grants)
            {
                if (g.Capability != HostCapability.PowerShell)
                    continue;
                if (g.ThreadId is not null && !string.Equals(g.ThreadId, journal.ThreadId, StringComparison.Ordinal))
                    continue;
                if (!MatchesTaskScope(g, normTaskId))
                    continue;
                if (g.Decision == WorkGrantDecision.Deny &&
                    (HostSafetyBoundaryGuard.DoesHostGrantCoverPath(g, journal.WorkingDirectory, journal.OperationId) ||
                     (hasSeparateScriptPath && HostSafetyBoundaryGuard.DoesHostGrantCoverPath(g, targetCheckPath, journal.OperationId))))
                {
                    return (true, false, false, g, null, $"PowerShell execution denied by host grant on '{g.ResolvedHostPath}'.");
                }
            }

            var hostPolicy = _store.GetHostAccessPolicy(journal.ProjectId, journal.ThreadId);
            bool hasElevatedFullAccess = hostPolicy.Mode == HostAccessMode.ElevatedFullAccess && hostPolicy.WarningAcknowledged;

            var cwdAllow = grants.FirstOrDefault(g =>
                g.Capability == HostCapability.PowerShell &&
                g.Decision == WorkGrantDecision.Allow &&
                (g.ThreadId is null || string.Equals(g.ThreadId, journal.ThreadId, StringComparison.Ordinal)) &&
                MatchesTaskScope(g, normTaskId) &&
                HostSafetyBoundaryGuard.DoesHostGrantCoverPath(g, journal.WorkingDirectory, journal.OperationId));

            if (cwdAllow is null &&
                TryValidateExplicitPowerShellGrant(journal, journal.WorkingDirectory, explicitGrantId, out var expCwd))
            {
                cwdAllow = expCwd;
            }

            bool cwdCovered =
                cwdAllow is not null ||
                hasElevatedFullAccess ||
                (cwdInsideProjectRoot && policyAllowsInProject);

            if (!cwdCovered)
            {
                return (
                    false,
                    true,
                    false,
                    null,
                    journal.WorkingDirectory,
                    $"Approve PowerShell in '{journal.WorkingDirectory}': {journal.CommandText} — Effects: {journal.ExpectedEffects}");
            }

            HostAccessGrantRecord? scriptAllow = cwdAllow;
            if (hasSeparateScriptPath)
            {
                scriptAllow = grants.FirstOrDefault(g =>
                    g.Capability == HostCapability.PowerShell &&
                    g.Decision == WorkGrantDecision.Allow &&
                    (g.ThreadId is null || string.Equals(g.ThreadId, journal.ThreadId, StringComparison.Ordinal)) &&
                    MatchesTaskScope(g, normTaskId) &&
                    HostSafetyBoundaryGuard.DoesHostGrantCoverPath(g, targetCheckPath, journal.OperationId));

                if (scriptAllow is null &&
                    TryValidateExplicitPowerShellGrant(journal, targetCheckPath, explicitGrantId, out var expScript))
                {
                    scriptAllow = expScript;
                }

                bool scriptCovered =
                    scriptAllow is not null ||
                    hasElevatedFullAccess ||
                    (scriptInsideProjectRoot && policyAllowsInProject);

                if (!scriptCovered)
                {
                    string scriptDir = Path.GetDirectoryName(targetCheckPath) ?? targetCheckPath;
                    return (
                        false,
                        true,
                        false,
                        null,
                        scriptDir,
                        $"Approve PowerShell script '{targetCheckPath}' (working directory '{journal.WorkingDirectory}'): {journal.ExpectedEffects}");
                }
            }

            bool confirmedByGrants =
                cwdAllow is { ScopeKind: not HostGrantScopeKind.Task, DestructiveConfirmed: true } &&
                (!hasSeparateScriptPath || scriptAllow is { ScopeKind: not HostGrantScopeKind.Task, DestructiveConfirmed: true });

            if (!confirmedByGrants)
            {
                return (
                    false,
                    false,
                    true,
                    null,
                    journal.WorkingDirectory,
                    $"Confirm destructive PowerShell command in '{journal.WorkingDirectory}': {journal.ExpectedEffects}");
            }
        }

        // Standard atomic grant evaluation (Deny > Allow & Task/Directory/ElevatedFullAccess, consumes Once)
        var (cwdDecision, cwdGrant) = _store.EvaluateAndConsumeHostAccessGrant(
            journal.ProjectId,
            journal.ThreadId,
            HostCapability.PowerShell,
            journal.WorkingDirectory,
            journal.OperationId,
            journal.TaskId);

        if (cwdDecision == WorkGrantDecision.Deny)
            return (true, false, false, cwdGrant, null, $"PowerShell execution denied in '{journal.WorkingDirectory}'.");

        HostAccessGrantRecord? explicitCwdGrant = null;
        bool cwdAuthorized =
            cwdDecision == WorkGrantDecision.Allow ||
            TryValidateExplicitPowerShellGrant(journal, journal.WorkingDirectory, explicitGrantId, out explicitCwdGrant) ||
            (cwdInsideProjectRoot && policyAllowsInProject);
        HostAccessGrantRecord? effCwdGrant = cwdGrant ?? explicitCwdGrant;

        HostAccessGrantRecord? effScriptGrant = effCwdGrant;
        bool scriptAuthorized = cwdAuthorized;
        if (hasSeparateScriptPath)
        {
            var (scriptDecision, scriptGrant) = _store.EvaluateAndConsumeHostAccessGrant(
                journal.ProjectId,
                journal.ThreadId,
                HostCapability.PowerShell,
                targetCheckPath,
                journal.OperationId,
                journal.TaskId);
            if (scriptDecision == WorkGrantDecision.Deny)
                return (true, false, false, scriptGrant, null, $"PowerShell script execution denied for '{targetCheckPath}'.");

            bool coveredBySameOnce =
                effCwdGrant is { ScopeKind: HostGrantScopeKind.Once } &&
                HostSafetyBoundaryGuard.DoesHostGrantCoverPath(effCwdGrant with { Consumed = false }, targetCheckPath, journal.OperationId);

            HostAccessGrantRecord? explicitScriptGrant = null;
            scriptAuthorized =
                scriptDecision == WorkGrantDecision.Allow ||
                coveredBySameOnce ||
                TryValidateExplicitPowerShellGrant(journal, targetCheckPath, explicitGrantId, out explicitScriptGrant) ||
                (scriptInsideProjectRoot && policyAllowsInProject);

            effScriptGrant = scriptGrant ?? (coveredBySameOnce ? effCwdGrant : explicitScriptGrant);
        }

        if (!cwdAuthorized)
        {
            return (
                false,
                true,
                false,
                null,
                journal.WorkingDirectory,
                $"Approve PowerShell in '{journal.WorkingDirectory}': {journal.CommandText} — Effects: {journal.ExpectedEffects}");
        }

        if (!scriptAuthorized)
        {
            string scriptDir = Path.GetDirectoryName(targetCheckPath) ?? targetCheckPath;
            return (
                false,
                true,
                false,
                null,
                scriptDir,
                $"Approve PowerShell script '{targetCheckPath}' (working directory '{journal.WorkingDirectory}'): {journal.ExpectedEffects}");
        }

        bool hasDestructiveConfirm =
            destructiveConfirmed ||
            (effCwdGrant is { ScopeKind: not HostGrantScopeKind.Task, DestructiveConfirmed: true } &&
             (!hasSeparateScriptPath || effScriptGrant is { ScopeKind: not HostGrantScopeKind.Task, DestructiveConfirmed: true }));
        if (journal.IsDestructive && !hasDestructiveConfirm)
        {
            return (
                false,
                false,
                true,
                null,
                journal.WorkingDirectory,
                $"Confirm destructive PowerShell command in '{journal.WorkingDirectory}': {journal.ExpectedEffects}");
        }

        return (false, false, false, effScriptGrant ?? effCwdGrant, null, "Allowed.");
    }

    private bool TryValidateExplicitPowerShellGrant(
        HostActionJournalRecord journal,
        string candidatePath,
        string? explicitGrantId,
        out HostAccessGrantRecord? matchedGrant)
    {
        matchedGrant = null;
        if (string.IsNullOrWhiteSpace(explicitGrantId))
            return false;

        string trimmedId = explicitGrantId.Trim();
        string? normTaskId = string.IsNullOrWhiteSpace(journal.TaskId) ? null : journal.TaskId.Trim();
        var grants = _store.ListHostAccessGrants(journal.ProjectId, includeRevoked: false);
        var found = grants.FirstOrDefault(g => string.Equals(g.Id, trimmedId, StringComparison.Ordinal));
        if (found is null ||
            found.Revoked ||
            found.Decision != WorkGrantDecision.Allow ||
            found.Capability != HostCapability.PowerShell ||
            (found.ThreadId is not null && !string.Equals(found.ThreadId, journal.ThreadId, StringComparison.Ordinal)) ||
            (found.ScopeKind == HostGrantScopeKind.Task && (normTaskId is null || string.IsNullOrWhiteSpace(found.TaskId) || !string.Equals(found.TaskId, normTaskId, StringComparison.Ordinal))))
        {
            return false;
        }

        var checkCandidate = found.ScopeKind == HostGrantScopeKind.Once &&
                             found.Consumed &&
                             !string.IsNullOrWhiteSpace(found.OperationId) &&
                             string.Equals(found.OperationId, journal.OperationId, StringComparison.Ordinal)
            ? found with { Consumed = false }
            : found;

        if (!HostSafetyBoundaryGuard.DoesHostGrantCoverPath(checkCandidate, candidatePath, journal.OperationId))
            return false;

        matchedGrant = found;
        return true;
    }

    private bool TryCheckWorkspaceCommandDenied(
        string projectRoot,
        HostActionJournalRecord journal,
        string candidateFullPath,
        out string? denyReason)
    {
        denyReason = null;
        try
        {
            string relPath = ScopedFileExplorer.ToNormalizedRelativePath(projectRoot, candidateFullPath);
            var wsCheck = _coordinator!.FileTools.CheckGrant(
                journal.ProjectId!,
                WorkCapability.Command,
                string.IsNullOrEmpty(relPath) ? "." : relPath,
                journal.OperationId,
                taskId: journal.TaskId,
                stepId: journal.StepId);
            if (wsCheck.Grant?.Decision == WorkGrantDecision.Deny)
            {
                denyReason = $"PowerShell execution denied by workspace command grant on '{candidateFullPath}'.";
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    // ==================== Helpers ====================

    private HostActionJournalRecord ResolveJournalRecord(string commandOrJournalId)
    {
        if (string.IsNullOrWhiteSpace(commandOrJournalId))
            throw new WorkspaceValidationException("invalid_argument", "PowerShell command or journal ID is required.");

        string trimmed = commandOrJournalId.Trim();
        var journal = _store.GetHostActionJournal(trimmed)
            ?? _store.FindHostActionJournalByOperationId(trimmed)
            ?? throw new WorkspaceNotFoundException("journal_not_found", $"PowerShell journal '{trimmed}' was not found.");

        if (!string.Equals(journal.Category, "powershell", StringComparison.OrdinalIgnoreCase))
            throw new WorkspaceValidationException("invalid_argument", $"Journal '{journal.Id}' is not a PowerShell journal entry.");

        return journal;
    }

    private WorkCommandRun? GetMirroredRunIfAny(HostActionJournalRecord journal) =>
        !string.IsNullOrWhiteSpace(journal.ProjectId) && !string.IsNullOrWhiteSpace(journal.SecondaryPath)
            ? _store.GetWorkCommandRun(journal.SecondaryPath!)
            : null;

    private WorkCommandRun? SyncMirroredStatus(
        HostActionJournalRecord journal,
        WorkCommandStatus status,
        bool timedOut = false,
        bool cancelled = false,
        string? errorCode = null)
    {
        if (string.IsNullOrWhiteSpace(journal.ProjectId) || string.IsNullOrWhiteSpace(journal.SecondaryPath))
            return null;

        return _store.SyncMirroredPowerShellCommandRun(
            commandRunId: journal.SecondaryPath!,
            status: status,
            pid: journal.Pid,
            exitCode: journal.ExitCode,
            stdout: journal.Stdout,
            stderr: journal.Stderr,
            outputTruncated: journal.OutputTruncated,
            timedOut: timedOut,
            cancelled: cancelled,
            durationMs: 0,
            errorCode: errorCode,
            grantId: journal.GrantId,
            completedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private bool IsPlanApprovedOnTask(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return false;

        try
        {
            return _store.ListWorkApprovals(taskId).Any(static a =>
                a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase) &&
                a.Status == WorkApprovalStatus.Resolved &&
                a.Decision is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession);
        }
        catch
        {
            return false;
        }
    }

    private void RecordBlockedGuardJournal(
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        string operationId,
        string actionKind,
        string targetPath,
        string commandText,
        string expectedEffects,
        WorkspaceValidationException ex)
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _ = _store.UpsertHostActionJournal(new HostActionJournalRecord(
                Id: $"psj_{Guid.NewGuid():N}",
                ProjectId: projectId,
                TaskId: taskId,
                StepId: stepId,
                ThreadId: threadId,
                OperationId: operationId,
                Category: "powershell",
                ActionKind: actionKind,
                TargetPath: targetPath,
                SecondaryPath: null,
                WorkingDirectory: "",
                CommandText: commandText,
                ExpectedEffects: expectedEffects ?? "",
                IsDestructive: false,
                GrantId: null,
                ApprovalId: null,
                StagingPath: null,
                UndoBackupPath: null,
                Pid: null,
                ExitCode: null,
                Stdout: "",
                Stderr: "",
                OutputTruncated: false,
                SourceSha256: null,
                ResultSha256: null,
                Status: "blocked_guard",
                ErrorCode: ex.ErrorCode,
                Summary: ex.Message,
                CreatedUtc: now,
                UpdatedUtc: now));
        }
        catch
        {
        }
    }

    private string ResolveSafeDefaultWorkingDirectory()
    {
        string cwd = Environment.CurrentDirectory;
        try
        {
            return HostSafetyBoundaryGuard.ValidateHostPathOrThrow(cwd, _store.ProfileDirectory);
        }
        catch
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return !string.IsNullOrWhiteSpace(userProfile) && Directory.Exists(userProfile) ? userProfile : cwd;
        }
    }

    private static string ResolveRelativeInput(string raw, string? baseDirectory)
    {
        string cleaned = WorkspaceStore.StripSurroundingQuotes(raw);
        if (cleaned.StartsWith(@"\\", StringComparison.Ordinal) ||
            cleaned.StartsWith("//", StringComparison.Ordinal) ||
            Path.IsPathRooted(cleaned))
        {
            return cleaned;
        }

        return Path.Combine(baseDirectory ?? Environment.CurrentDirectory, cleaned);
    }

    private static string NormalizeShellKind(string? shell)
    {
        if (string.IsNullOrWhiteSpace(shell))
            return "windows_powershell";

        return WorkspaceFormatters.NormalizeToken(shell) switch
        {
            "windowspowershell" or "powershell" or "powershell5" or "desktop" => "windows_powershell",
            "pwsh" or "powershellcore" or "powershell7" or "core" => "pwsh",
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported PowerShell flavor '{shell}'. Expected 'windows_powershell' or 'pwsh'.")
        };
    }

    public static string ResolvePowerShellExecutable(string normalizedShell, string? customOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(customOverride))
        {
            string full = Path.GetFullPath(WorkspaceStore.StripSurroundingQuotes(customOverride));
            if (!File.Exists(full))
                throw new WorkspaceNotFoundException("file_not_found", $"Custom PowerShell executable '{full}' was not found.");
            return full;
        }

        if (string.Equals(normalizedShell, "pwsh", StringComparison.OrdinalIgnoreCase))
        {
            if (OperatingSystem.IsWindows())
            {
                string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                if (!string.IsNullOrEmpty(pf))
                {
                    string pwsh7 = Path.Combine(pf, "PowerShell", "7", "pwsh.exe");
                    if (File.Exists(pwsh7))
                        return pwsh7;
                }

                string? pathPwsh = FindExecutableOnPath("pwsh.exe");
                if (pathPwsh is not null)
                    return pathPwsh;
            }
            else
            {
                string? unixPwsh = FindExecutableOnPath("pwsh");
                if (unixPwsh is not null)
                    return unixPwsh;
            }
        }

        if (OperatingSystem.IsWindows())
        {
            string sysRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(sysRoot))
            {
                string winPs = Path.Combine(sysRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
                if (File.Exists(winPs))
                    return winPs;
            }

            string? pathWinPs = FindExecutableOnPath("powershell.exe");
            if (pathWinPs is not null)
                return pathWinPs;
        }

        return OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
    }

    private static string? FindExecutableOnPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
            return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, exeName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
            }
        }

        return null;
    }

    private static List<string> BuildPowerShellInvocationArguments(
        bool hasScript,
        string? resolvedScriptPath,
        string? commandText,
        IReadOnlyList<string> extraArgs)
    {
        var list = new List<string>(8 + extraArgs.Count)
        {
            "-NoLogo",
            "-NoProfile",
            "-NonInteractive",
            "-ExecutionPolicy",
            "Bypass"
        };

        if (hasScript && !string.IsNullOrWhiteSpace(resolvedScriptPath))
        {
            list.Add("-File");
            list.Add(resolvedScriptPath!);
            foreach (string a in extraArgs)
                list.Add(a);
        }
        else
        {
            // Ensure UTF-8 console encoding for crisp live streaming
            string wrappedCommand =
                "[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); " +
                (commandText ?? "").Trim();
            list.Add("-Command");
            list.Add(wrappedCommand);
            foreach (string a in extraArgs)
                list.Add(a);
        }

        return list;
    }

    private static string FormatDisplayCommand(
        string psExe,
        bool hasScript,
        string? resolvedScriptPath,
        string? commandText,
        IReadOnlyList<string> extraArgs)
    {
        string shellLabel = Path.GetFileName(psExe);
        if (hasScript && !string.IsNullOrWhiteSpace(resolvedScriptPath))
        {
            var displayArgs = new List<string> { "-File", resolvedScriptPath! };
            displayArgs.AddRange(extraArgs);
            return HostFileActionService.FormatCommandDisplay(shellLabel, displayArgs);
        }

        return $"{shellLabel} -Command {(commandText ?? "").Trim()}";
    }

    private static WorkCommandStatus MapJournalStatusToWorkCommandStatus(string status) => status switch
    {
        "previewed" or "awaiting_approval" or "awaiting_destructive_confirm" => WorkCommandStatus.Previewed,
        "running" => WorkCommandStatus.Running,
        "completed" => WorkCommandStatus.Completed,
        "timed_out" => WorkCommandStatus.TimedOut,
        "stopped" or "cancelled" => WorkCommandStatus.Cancelled,
        "denied" or "blocked_guard" => WorkCommandStatus.Denied,
        "interrupted" => WorkCommandStatus.Interrupted,
        _ => WorkCommandStatus.Failed
    };

    private static string TruncateSingleLine(string? raw, int maxChars)
    {
        string single = (raw ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= maxChars ? single : single[..Math.Max(1, maxChars - 1)] + "…";
    }

    private static void CleanupSidecarBestEffort(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _ = await StopAllAsync("disposed").ConfigureAwait(false);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private sealed record PowerShellSidecarPayload(
        string Executable,
        IReadOnlyList<string> Arguments,
        string WorkingDirectory,
        int TimeoutMs,
        int MaxOutputBytes,
        string Shell,
        string? MirroredCommandRunId);

    private sealed class ActivePowerShellHandle(
        string journalId,
        string commandRunId,
        string executable,
        string commandDisplay,
        string workingDirectory,
        int maxOutputBytes,
        long startedUtc,
        Process process,
        IntPtr jobHandle)
    {
        private readonly object _bufLock = new();
        private readonly StringBuilder _stdout = new();
        private readonly StringBuilder _stderr = new();
        private int _totalBytes;
        private bool _stdoutTruncated;
        private bool _stderrTruncated;
        private int _dirty;
        private IntPtr _jobHandle = jobHandle;
        private string? _cancelReason;
        private int _timedOut;
        private readonly TaskCompletionSource<HostPowerShellOutcome> _completionTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string JournalId { get; } = journalId;
        public string CommandRunId { get; } = commandRunId;
        public string Executable { get; } = executable;
        public string CommandDisplay { get; } = commandDisplay;
        public string WorkingDirectory { get; } = workingDirectory;
        public long StartedUtc { get; } = startedUtc;
        public Process Process { get; } = process;
        public int Pid { get; } = process.Id;
        public Task<HostPowerShellOutcome> CompletionTask => _completionTcs.Task;
        public string? CancelReason => Volatile.Read(ref _cancelReason);
        public bool TimedOut => Volatile.Read(ref _timedOut) != 0;

        public void StartMonitorTask(Task<HostPowerShellOutcome> monitorTask)
        {
            _ = monitorTask.ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception is not null)
                    _completionTcs.TrySetException(t.Exception.InnerExceptions);
                else if (t.IsCanceled)
                    _completionTcs.TrySetCanceled();
                else
                    _completionTcs.TrySetResult(t.Result);
            }, TaskScheduler.Default);
        }

        public void RequestCancel(string reason) =>
            Interlocked.CompareExchange(ref _cancelReason, reason, null);

        public void MarkTimedOut() =>
            Interlocked.Exchange(ref _timedOut, 1);

        public IntPtr ReleaseJobHandle() =>
            Interlocked.Exchange(ref _jobHandle, IntPtr.Zero);

        public (string AcceptedText, bool Truncated) AppendChunk(string streamName, ReadOnlySpan<char> chars)
        {
            lock (_bufLock)
            {
                int remainingBytes = maxOutputBytes - _totalBytes;
                bool isStdout = string.Equals(streamName, "stdout", StringComparison.OrdinalIgnoreCase);

                if (remainingBytes <= 0)
                {
                    if (isStdout) _stdoutTruncated = true;
                    else _stderrTruncated = true;
                    Interlocked.Exchange(ref _dirty, 1);
                    return ("", true);
                }

                int chunkByteCount = Utf8NoBom.GetByteCount(chars);
                if (chunkByteCount <= remainingBytes)
                {
                    string accepted = new(chars);
                    if (isStdout) _stdout.Append(accepted);
                    else _stderr.Append(accepted);
                    _totalBytes += chunkByteCount;
                    Interlocked.Exchange(ref _dirty, 1);
                    return (accepted, false);
                }

                // Slice cleanly on char/surrogate boundary within remaining byte budget
                int takenChars = 0;
                int takenBytes = 0;
                while (takenChars < chars.Length)
                {
                    int charStep = char.IsHighSurrogate(chars[takenChars]) && takenChars + 1 < chars.Length ? 2 : 1;
                    int stepBytes = Utf8NoBom.GetByteCount(chars.Slice(takenChars, charStep));
                    if (takenBytes + stepBytes > remainingBytes)
                        break;
                    takenChars += charStep;
                    takenBytes += stepBytes;
                }

                string partial = takenChars > 0 ? new string(chars[..takenChars]) : "";
                if (partial.Length > 0)
                {
                    if (isStdout) _stdout.Append(partial);
                    else _stderr.Append(partial);
                    _totalBytes += takenBytes;
                }

                if (isStdout) _stdoutTruncated = true;
                else _stderrTruncated = true;
                Interlocked.Exchange(ref _dirty, 1);
                return (partial, true);
            }
        }

        public bool ConsumeDirtyFlag() =>
            Interlocked.Exchange(ref _dirty, 0) != 0;

        public (string Stdout, string Stderr, bool StdoutTruncated, bool StderrTruncated, bool AnyTruncated) CaptureOutputs()
        {
            lock (_bufLock)
            {
                bool any = _stdoutTruncated || _stderrTruncated;
                return (_stdout.ToString(), _stderr.ToString(), _stdoutTruncated, _stderrTruncated, any);
            }
        }

        public WorkCommandLiveSnapshot CreateSnapshot()
        {
            var (stdout, stderr, outTrunc, errTrunc, anyTrunc) = CaptureOutputs();
            bool running = !_completionTcs.Task.IsCompleted;
            return new WorkCommandLiveSnapshot(
                CommandRunId: CommandRunId,
                StdoutText: stdout,
                StderrText: stderr,
                StdoutTruncated: outTrunc,
                StderrTruncated: errTrunc,
                OutputTruncated: anyTrunc,
                IsRunning: running,
                Pid: Pid,
                ExitCode: null,
                Status: WorkCommandStatus.Running,
                Executable: Executable,
                CommandDisplay: CommandDisplay,
                WorkingDirectory: WorkingDirectory);
        }
    }
}
