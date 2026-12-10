using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed class HostFileActionService : IAsyncDisposable, IDisposable
{
    public const int DefaultMaxReadBytes = 262_144;
    public const int MaxAllowedReadBytes = 16 * 1024 * 1024;
    public const long MaxUndoBackupBytes = 4L * 1024 * 1024;
    public const int DefaultExecuteTimeoutMs = 30_000;
    public const int MaxExecuteTimeoutMs = 600_000;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions SidecarJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly WorkspaceStore _store;
    private readonly WorkCoordinator? _coordinator;
    private readonly ConcurrentDictionary<string, ActiveHostProcessHandle> _activeProcesses = new(StringComparer.Ordinal);
    private int _disposed;

    public HostFileActionService(WorkspaceStore store, WorkCoordinator? coordinator = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _coordinator = coordinator;
    }

    public WorkspaceStore Store => _store;

    public WorkCoordinator? Coordinator => _coordinator;

    public int ActiveProcessCount => _activeProcesses.Count;

    public Task<HostActionOutcome> ExecuteAsync(
        string action,
        string path,
        string? destinationPath = null,
        string? content = null,
        byte[]? contentBytes = null,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        string? projectId = null,
        string? taskId = null,
        string? stepId = null,
        string? threadId = null,
        WorkExecutionPolicy policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
        bool destructiveConfirmed = false,
        bool pauseOnMissingGrant = true,
        string? explicitGrantId = null,
        int maxBytes = DefaultMaxReadBytes,
        int timeoutMs = DefaultExecuteTimeoutMs,
        bool planApproved = false,
        CancellationToken ct = default)
    {
        return ExecuteAsync(new HostFileActionRequest(
            Action: action,
            Path: path,
            DestinationPath: destinationPath,
            Content: content,
            ContentBytes: contentBytes,
            Arguments: arguments,
            WorkingDirectory: workingDirectory,
            ProjectId: projectId,
            TaskId: taskId,
            StepId: stepId,
            ThreadId: threadId,
            Policy: policy,
            DestructiveConfirmed: destructiveConfirmed,
            PauseOnMissingGrant: pauseOnMissingGrant,
            ExplicitGrantId: explicitGrantId,
            MaxBytes: maxBytes,
            TimeoutMs: timeoutMs,
            PlanApproved: planApproved), ct);
    }

    public async Task<HostActionOutcome> ExecuteAsync(
        HostFileActionRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        string normalizedAction = NormalizeActionKind(request.Action);
        string? normProjectId = string.IsNullOrWhiteSpace(request.ProjectId) ? null : request.ProjectId.Trim();
        string? normTaskId = string.IsNullOrWhiteSpace(request.TaskId) ? null : request.TaskId.Trim();
        string? normStepId = string.IsNullOrWhiteSpace(request.StepId) ? null : request.StepId.Trim();
        string? normThreadId = string.IsNullOrWhiteSpace(request.ThreadId) ? null : request.ThreadId.Trim();
        string operationId = string.IsNullOrWhiteSpace(request.OperationId) ? $"op_{Guid.NewGuid():N}" : request.OperationId.Trim();
        string journalId = $"haj_{Guid.NewGuid():N}";

        WorkspaceProject? project = normProjectId is not null ? _store.RequireProject(normProjectId) : null;
        string? projectRoot = !string.IsNullOrWhiteSpace(project?.RootPath)
            ? ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(project!.RootPath!))
            : null;

        string rawTargetCandidate = ResolveRelativeInputAgainstBase(request.Path, request.WorkingDirectory, projectRoot);
        string resolvedTargetPath;
        try
        {
            resolvedTargetPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(rawTargetCandidate, _store.ProfileDirectory);
        }
        catch (WorkspaceValidationException ex)
        {
            RecordBlockedGuardJournal(journalId, normProjectId, normTaskId, normStepId, normThreadId, operationId, normalizedAction, request.Path ?? "", null, ex);
            throw;
        }

        string? resolvedSecondaryPath = null;
        if (normalizedAction is "copy" or "move")
        {
            if (string.IsNullOrWhiteSpace(request.DestinationPath))
                throw new WorkspaceValidationException("invalid_argument", $"Destination path is required for host '{normalizedAction}'.");

            string rawDestCandidate = ResolveRelativeInputAgainstBase(request.DestinationPath, request.WorkingDirectory, projectRoot);
            try
            {
                resolvedSecondaryPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(rawDestCandidate, _store.ProfileDirectory);
            }
            catch (WorkspaceValidationException ex)
            {
                RecordBlockedGuardJournal(journalId, normProjectId, normTaskId, normStepId, normThreadId, operationId, normalizedAction, resolvedTargetPath, request.DestinationPath, ex);
                throw;
            }

            // If source is a file and destination is an existing directory, resolve target file inside destination directory
            if (File.Exists(resolvedTargetPath) && Directory.Exists(resolvedSecondaryPath))
            {
                resolvedSecondaryPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(
                    Path.Combine(resolvedSecondaryPath, Path.GetFileName(resolvedTargetPath)),
                    _store.ProfileDirectory);
            }
        }

        string effectiveWorkingDirectory = "";
        if (normalizedAction == "execute")
        {
            string rawCwd = !string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? ResolveRelativeInputAgainstBase(request.WorkingDirectory, null, projectRoot)
                : (Path.GetDirectoryName(resolvedTargetPath) ?? projectRoot ?? Environment.CurrentDirectory);
            try
            {
                effectiveWorkingDirectory = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(rawCwd, _store.ProfileDirectory);
            }
            catch (WorkspaceValidationException ex)
            {
                RecordBlockedGuardJournal(journalId, normProjectId, normTaskId, normStepId, normThreadId, operationId, normalizedAction, resolvedTargetPath, null, ex);
                throw;
            }

            if (!Directory.Exists(effectiveWorkingDirectory))
                throw new WorkspaceNotFoundException("directory_not_found", $"Working directory '{effectiveWorkingDirectory}' does not exist.");
        }

        HostCapability requiredCap = MapActionCapability(normalizedAction);

        // Prepare staging, diff, hashes & destructive classification before permission checks
        string? stagingPath = null;
        string? sourceSha256 = null;
        string? proposedSha256 = null;
        string? diffText = null;
        string commandText = "";
        bool isDestructive = false;
        string expectedEffects;

        switch (normalizedAction)
        {
            case "read":
            case "list":
            case "stat":
            {
                if (File.Exists(resolvedTargetPath))
                {
                    sourceSha256 = TryComputeFileSha256(resolvedTargetPath, out _);
                }
                expectedEffects = $"Inspect host {normalizedAction} at '{resolvedTargetPath}'.";
                break;
            }

            case "write":
            {
                byte[] proposedBytes = request.ContentBytes ?? Utf8NoBom.GetBytes(request.Content ?? "");
                proposedSha256 = Convert.ToHexStringLower(SHA256.HashData(proposedBytes));

                Directory.CreateDirectory(_store.HostStagingDirectory);
                stagingPath = Path.Combine(_store.HostStagingDirectory, $"write_{journalId}.bin");
                await WriteBytesAtomicallyAsync(stagingPath, proposedBytes, ct).ConfigureAwait(false);

                bool targetExists = File.Exists(resolvedTargetPath);
                byte[]? existingBytes = null;
                long existingLen = 0;
                if (targetExists)
                {
                    sourceSha256 = TryComputeFileSha256(resolvedTargetPath, out existingLen);
                    if (existingLen <= MaxUndoBackupBytes)
                    {
                        try { existingBytes = await File.ReadAllBytesAsync(resolvedTargetPath, ct).ConfigureAwait(false); } catch { }
                    }
                    isDestructive = true; // Overwriting an existing host file requires destructive confirmation!
                }

                var diff = WorkDiffEngine.CompareTexts(
                    relativePath: Path.GetFileName(resolvedTargetPath),
                    leftLabel: targetExists ? "existing" : "none",
                    leftSha256: sourceSha256 ?? "",
                    leftBytes: existingBytes,
                    leftExists: targetExists,
                    rightLabel: "proposed",
                    rightSha256: proposedSha256,
                    rightBytes: proposedBytes,
                    rightExists: true,
                    projectRootPath: projectRoot);
                diffText = diff.UnifiedDiffText;
                expectedEffects = targetExists
                    ? $"Overwrite existing host file '{resolvedTargetPath}' ({existingLen} bytes, sha256={ShortSha(sourceSha256)}) with {proposedBytes.Length} bytes (sha256={ShortSha(proposedSha256)})."
                    : $"Create new host file '{resolvedTargetPath}' ({proposedBytes.Length} bytes, sha256={ShortSha(proposedSha256)}).";
                break;
            }

            case "mkdir":
            {
                expectedEffects = $"Create host directory '{resolvedTargetPath}'.";
                break;
            }

            case "copy":
            case "move":
            {
                bool destExists = File.Exists(resolvedSecondaryPath!) || Directory.Exists(resolvedSecondaryPath!);
                isDestructive = destExists;
                if (File.Exists(resolvedTargetPath))
                {
                    sourceSha256 = TryComputeFileSha256(resolvedTargetPath, out _);
                }
                expectedEffects = destExists
                    ? $"{char.ToUpperInvariant(normalizedAction[0])}{normalizedAction[1..]} '{resolvedTargetPath}' overwriting existing '{resolvedSecondaryPath}'."
                    : $"{char.ToUpperInvariant(normalizedAction[0])}{normalizedAction[1..]} '{resolvedTargetPath}' to '{resolvedSecondaryPath}'.";
                break;
            }

            case "delete":
            {
                isDestructive = true;
                long byteLen = 0;
                if (File.Exists(resolvedTargetPath))
                {
                    sourceSha256 = TryComputeFileSha256(resolvedTargetPath, out byteLen);
                }
                expectedEffects = File.Exists(resolvedTargetPath)
                    ? $"Permanently delete host file '{resolvedTargetPath}' ({byteLen} bytes, sha256={ShortSha(sourceSha256)})."
                    : $"Delete host path '{resolvedTargetPath}'.";
                break;
            }

            case "execute":
            {
                isDestructive = true;
                if (!File.Exists(resolvedTargetPath))
                    throw new WorkspaceNotFoundException("file_not_found", $"Host executable '{resolvedTargetPath}' does not exist.");

                sourceSha256 = TryComputeFileSha256(resolvedTargetPath, out long exeBytes);
                var safeArgs = NormalizeArguments(request.Arguments);
                commandText = FormatCommandDisplay(resolvedTargetPath, safeArgs);

                Directory.CreateDirectory(_store.HostStagingDirectory);
                stagingPath = Path.Combine(_store.HostStagingDirectory, $"exec_{journalId}.json");
                var sidecar = new ExecuteSidecarPayload(
                    Executable: resolvedTargetPath,
                    Arguments: safeArgs,
                    WorkingDirectory: effectiveWorkingDirectory,
                    MaxBytes: Math.Clamp(request.MaxBytes, 1024, MaxAllowedReadBytes),
                    TimeoutMs: Math.Clamp(request.TimeoutMs, 100, MaxExecuteTimeoutMs));
                byte[] sidecarBytes = JsonSerializer.SerializeToUtf8Bytes(sidecar, SidecarJsonOptions);
                await WriteBytesAtomicallyAsync(stagingPath, sidecarBytes, ct).ConfigureAwait(false);

                expectedEffects =
                    $"Execute host binary '{resolvedTargetPath}' ({exeBytes} bytes, sha256={ShortSha(sourceSha256)}) " +
                    $"in '{effectiveWorkingDirectory}' with command: {commandText}";
                break;
            }

            default:
                throw new WorkspaceValidationException("invalid_argument", $"Unsupported host file action '{request.Action}'.");
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var journal = _store.UpsertHostActionJournal(new HostActionJournalRecord(
            Id: journalId,
            ProjectId: normProjectId,
            TaskId: normTaskId,
            StepId: normStepId,
            ThreadId: normThreadId,
            OperationId: operationId,
            Category: "host_file",
            ActionKind: normalizedAction,
            TargetPath: resolvedTargetPath,
            SecondaryPath: resolvedSecondaryPath,
            WorkingDirectory: effectiveWorkingDirectory,
            CommandText: commandText,
            ExpectedEffects: expectedEffects,
            IsDestructive: isDestructive,
            GrantId: null,
            ApprovalId: null,
            StagingPath: stagingPath,
            UndoBackupPath: null,
            Pid: null,
            ExitCode: null,
            Stdout: "",
            Stderr: "",
            OutputTruncated: false,
            SourceSha256: sourceSha256,
            ResultSha256: proposedSha256,
            Status: "previewed",
            ErrorCode: null,
            Summary: expectedEffects,
            CreatedUtc: now,
            UpdatedUtc: now));

        // 1. Evaluate grants across BOTH TargetPath and SecondaryPath (with lexical + physical containment)
        var (grantDecision, matchedGrant, grantErrorReason, missingGrantPath, grantConfirmedDestructive) = CheckGrantsForHostAction(
            normProjectId,
            normThreadId,
            projectRoot,
            request.Policy,
            request.PlanApproved,
            normTaskId,
            normalizedAction,
            requiredCap,
            resolvedTargetPath,
            resolvedSecondaryPath,
            operationId,
            request.ExplicitGrantId,
            isDestructive,
            request.DestructiveConfirmed);

        if (grantDecision == WorkGrantDecision.Deny)
        {
            CleanupStagingBestEffort(stagingPath);
            journal = _store.UpsertHostActionJournal(journal with
            {
                GrantId = matchedGrant?.Id,
                StagingPath = null,
                Status = "denied",
                ErrorCode = "permission_denied",
                Summary = grantErrorReason ?? $"Host '{normalizedAction}' denied by explicit host access grant.",
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            throw new WorkspaceValidationException("permission_denied", journal.Summary);
        }

        bool hasDestructiveConfirmation =
            request.DestructiveConfirmed ||
            grantConfirmedDestructive;

        string approvalTargetPath = missingGrantPath ?? resolvedSecondaryPath ?? resolvedTargetPath;

        // 2. PlanFirst gate (if mutating/external and plan not yet approved)
        bool isMutating = normalizedAction is not ("read" or "list" or "stat");
        if (request.Policy == WorkExecutionPolicy.PlanFirst &&
            isMutating &&
            !request.PlanApproved &&
            !IsPlanApprovedOnTask(normTaskId) &&
            grantDecision != WorkGrantDecision.Allow)
        {
            return PauseOrThrowForApproval(
                journal with { GrantId = null },
                diffText,
                pauseForDestructive: false,
                pauseOnMissingGrant: request.PauseOnMissingGrant,
                grantRoot: ResolveGrantDirectoryForTarget(approvalTargetPath),
                reason: $"Plan approval and host permission required before '{normalizedAction}' on '{approvalTargetPath}'.");
        }

        // 3. Missing directory/capability grant on TargetPath or SecondaryPath
        if (grantDecision != WorkGrantDecision.Allow)
        {
            return PauseOrThrowForApproval(
                journal with { GrantId = null },
                diffText,
                pauseForDestructive: false,
                pauseOnMissingGrant: request.PauseOnMissingGrant,
                grantRoot: ResolveGrantDirectoryForTarget(approvalTargetPath),
                reason: isDestructive
                    ? $"{expectedEffects} Confirmation and host grant required for '{approvalTargetPath}'."
                    : $"Grant host {M8AutomationFormatters.FormatHostCapability(requiredCap)} access for '{approvalTargetPath}'.");
        }

        // 4. Mandatory destructive confirmation stop (even under ElevatedFullAccess or Directory grant!)
        if (isDestructive && !hasDestructiveConfirmation)
        {
            return PauseOrThrowForApproval(
                journal with { GrantId = null },
                diffText,
                pauseForDestructive: true,
                pauseOnMissingGrant: request.PauseOnMissingGrant,
                grantRoot: ResolveGrantDirectoryForTarget(resolvedSecondaryPath ?? resolvedTargetPath),
                reason: $"Confirm destructive host action: {expectedEffects}");
        }

        return await PerformAuthorizedActionAsync(
            journal with { GrantId = matchedGrant?.Id ?? request.ExplicitGrantId },
            diffText,
            Math.Clamp(request.MaxBytes, 1024, MaxAllowedReadBytes),
            Math.Clamp(request.TimeoutMs, 100, MaxExecuteTimeoutMs),
            ct).ConfigureAwait(false);
    }

    public async Task<HostActionOutcome> ResumeApprovedJournalAsync(
        string journalId,
        string? grantId,
        bool destructiveConfirmed,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var journal = _store.RequireHostActionJournal(journalId);
        if (!string.Equals(journal.Category, "host_file", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceValidationException("invalid_argument", $"Journal '{journal.Id}' is not a host_file journal entry.");
        }

        if (string.Equals(journal.Status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return new HostActionOutcome(
                Ok: true,
                PausedForApproval: false,
                PausedForDestructiveConfirm: false,
                Status: journal.Status,
                ErrorCode: null,
                Summary: journal.Summary,
                Journal: journal);
        }

        if (journal.Status is "cancelled" or "denied" or "blocked_guard")
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Host action journal '{journal.Id}' cannot be resumed from status '{journal.Status}'.");
        }

        // Re-validate safety boundaries on resume (prevents TOCTOU symlink swaps while paused!)
        _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(journal.TargetPath, _store.ProfileDirectory);
        if (!string.IsNullOrWhiteSpace(journal.SecondaryPath))
            _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(journal.SecondaryPath, _store.ProfileDirectory);
        if (!string.IsNullOrWhiteSpace(journal.WorkingDirectory))
            _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(journal.WorkingDirectory, _store.ProfileDirectory);

        WorkspaceProject? project = !string.IsNullOrWhiteSpace(journal.ProjectId)
            ? _store.RequireProject(journal.ProjectId!)
            : null;
        string? projectRoot = !string.IsNullOrWhiteSpace(project?.RootPath)
            ? ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(project!.RootPath!))
            : null;
        WorkExecutionPolicy effectivePolicy = project is not null
            ? _store.GetWorkExecutionPolicy(project.Id, journal.ThreadId)
            : WorkExecutionPolicy.AskBeforeEditsAndCommands;
        bool planApproved = IsPlanApprovedOnTask(journal.TaskId);

        HostCapability cap = MapActionCapability(journal.ActionKind);
        var (targetDecision, targetGrant) = _store.EvaluateAndConsumeHostAccessGrant(
            journal.ProjectId,
            journal.ThreadId,
            cap,
            journal.TargetPath,
            journal.OperationId,
            journal.TaskId);

        if (targetDecision == WorkGrantDecision.Deny)
        {
            CleanupStagingBestEffort(journal.StagingPath);
            var denied = _store.UpsertHostActionJournal(journal with
            {
                Status = "denied",
                ErrorCode = "permission_denied",
                Summary = $"Host '{journal.ActionKind}' denied by host access grant on '{journal.TargetPath}'.",
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            throw new WorkspaceValidationException("permission_denied", denied.Summary);
        }

        HostAccessGrantRecord? validatedExplicitTargetGrant = null;
        bool targetAuthorized =
            targetDecision == WorkGrantDecision.Allow ||
            TryValidateExplicitHostGrant(journal.ProjectId, journal.ThreadId, journal.TaskId, cap, journal.TargetPath, journal.OperationId, grantId, out validatedExplicitTargetGrant) ||
            IsAutoAllowedInsideProjectRoot(projectRoot, effectivePolicy, planApproved, journal.TaskId, journal.TargetPath, null) ||
            (journal.ActionKind is "read" or "list" or "stat" &&
             ((projectRoot is not null && HostSafetyBoundaryGuard.IsLexicallyAndPhysicallyInsideRoot(journal.TargetPath, projectRoot)) ||
              (journal.ProjectId is not null && string.IsNullOrWhiteSpace(projectRoot) &&
               effectivePolicy is WorkExecutionPolicy.AskBeforeEditsAndCommands or WorkExecutionPolicy.AutoWithinProjectScope)));

        // Never bypass missing target grant by trusting a stale journal.GrantId!
        if (!targetAuthorized)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"Host '{journal.ActionKind}' on '{journal.TargetPath}' has no active allow grant.");
        }

        HostAccessGrantRecord? effectiveTargetGrant = targetGrant ?? validatedExplicitTargetGrant;
        HostAccessGrantRecord? effectiveSecGrant = null;

        if (!string.IsNullOrWhiteSpace(journal.SecondaryPath))
        {
            var (secDecision, secGrant) = _store.EvaluateAndConsumeHostAccessGrant(
                journal.ProjectId,
                journal.ThreadId,
                cap,
                journal.SecondaryPath!,
                journal.OperationId,
                journal.TaskId);

            if (secDecision == WorkGrantDecision.Deny)
            {
                CleanupStagingBestEffort(journal.StagingPath);
                var deniedSec = _store.UpsertHostActionJournal(journal with
                {
                    Status = "denied",
                    ErrorCode = "permission_denied",
                    Summary = $"Host '{journal.ActionKind}' denied by host access grant on destination '{journal.SecondaryPath}'.",
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                throw new WorkspaceValidationException("permission_denied", deniedSec.Summary);
            }

            HostAccessGrantRecord? validatedExplicitSecGrant = null;
            bool coveredBySameOnceGrant =
                effectiveTargetGrant is { ScopeKind: HostGrantScopeKind.Once } &&
                HostSafetyBoundaryGuard.DoesHostGrantCoverPath(effectiveTargetGrant with { Consumed = false }, journal.SecondaryPath!, journal.OperationId);

            bool secAuthorized =
                secDecision == WorkGrantDecision.Allow ||
                coveredBySameOnceGrant ||
                TryValidateExplicitHostGrant(journal.ProjectId, journal.ThreadId, journal.TaskId, cap, journal.SecondaryPath!, journal.OperationId, grantId, out validatedExplicitSecGrant) ||
                IsAutoAllowedInsideProjectRoot(projectRoot, effectivePolicy, planApproved, journal.TaskId, journal.SecondaryPath!, null);

            if (!secAuthorized)
            {
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Host '{journal.ActionKind}' destination '{journal.SecondaryPath}' has no active allow grant.");
            }

            effectiveSecGrant = secGrant ?? (coveredBySameOnceGrant ? effectiveTargetGrant : validatedExplicitSecGrant);
        }

        bool grantDestructiveConfirmed =
            effectiveTargetGrant?.DestructiveConfirmed == true &&
            (string.IsNullOrWhiteSpace(journal.SecondaryPath) || effectiveSecGrant?.DestructiveConfirmed == true);
        bool isDestructiveConfirmed = destructiveConfirmed || grantDestructiveConfirmed;

        if (journal.IsDestructive && !isDestructiveConfirmed)
        {
            throw new WorkspaceValidationException(
                "destructive_confirmation_required",
                $"Destructive confirmation is required before executing '{journal.ActionKind}' on '{journal.SecondaryPath ?? journal.TargetPath}'.");
        }

        string? recordedGrantId = effectiveSecGrant?.Id ?? effectiveTargetGrant?.Id;
        return await PerformAuthorizedActionAsync(
            journal with { GrantId = recordedGrantId },
            diffText: null,
            maxBytes: DefaultMaxReadBytes,
            timeoutMs: DefaultExecuteTimeoutMs,
            ct).ConfigureAwait(false);
    }

    public HostActionJournalRecord DenyPendingJournal(string journalId, string? reason = null)
    {
        var journal = _store.RequireHostActionJournal(journalId);
        CleanupStagingBestEffort(journal.StagingPath);
        string summary = string.IsNullOrWhiteSpace(reason) ? $"Host '{journal.ActionKind}' denied by user." : reason.Trim();
        return _store.UpsertHostActionJournal(journal with
        {
            StagingPath = null,
            Status = "denied",
            ErrorCode = "permission_denied",
            Summary = summary,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });
    }

    public async Task<int> StopAllActiveProcessesAsync(string reason = "emergency_stop")
    {
        string safeReason = string.IsNullOrWhiteSpace(reason) ? "emergency_stop" : reason.Trim();
        var handles = _activeProcesses.Values.ToArray();
        int stopped = 0;

        foreach (var handle in handles)
        {
            if (_activeProcesses.TryRemove(handle.JournalId, out _))
            {
                handle.MarkStopped(safeReason);
                HostProcessContainment.KillProcessTreeBestEffort(handle.Process, handle.ReleaseJobHandle());
                stopped++;
            }
        }

        foreach (var handle in handles)
        {
            try
            {
                await handle.CompletionTcs.Task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        return stopped;
    }

    // ==================== Core Execution Engine ====================

    private async Task<HostActionOutcome> PerformAuthorizedActionAsync(
        HostActionJournalRecord journal,
        string? diffText,
        int maxBytes,
        int timeoutMs,
        CancellationToken ct)
    {
        try
        {
            return await PerformAuthorizedActionCoreAsync(journal, diffText, maxBytes, timeoutMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WorkspaceException)
        {
            throw;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Security.SecurityException
            or DirectoryNotFoundException
            or FileNotFoundException
            or DriveNotFoundException
            or PathTooLongException
            or IOException
            or System.ComponentModel.Win32Exception)
        {
            CleanupStagingBestEffort(journal.StagingPath);
            string errorCode = ex switch
            {
                UnauthorizedAccessException or System.Security.SecurityException => "access_denied",
                DirectoryNotFoundException => "directory_not_found",
                FileNotFoundException or DriveNotFoundException => "file_not_found",
                PathTooLongException => "path_too_long",
                _ => "io_error"
            };
            string summary = string.IsNullOrWhiteSpace(ex.Message)
                ? $"Host '{journal.ActionKind}' failed on '{journal.TargetPath}' ({errorCode})."
                : ex.Message;
            var failed = _store.UpsertHostActionJournal(journal with
            {
                StagingPath = null,
                Status = "failed",
                ErrorCode = errorCode,
                Summary = summary,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            return new HostActionOutcome(
                Ok: false,
                PausedForApproval: false,
                PausedForDestructiveConfirm: false,
                Status: "failed",
                ErrorCode: errorCode,
                Summary: summary,
                Journal: failed);
        }
    }

    private async Task<HostActionOutcome> PerformAuthorizedActionCoreAsync(
        HostActionJournalRecord journal,
        string? diffText,
        int maxBytes,
        int timeoutMs,
        CancellationToken ct)
    {
        switch (journal.ActionKind)
        {
            case "read":
            {
                if (!File.Exists(journal.TargetPath))
                    throw new WorkspaceNotFoundException("file_not_found", $"Host file '{journal.TargetPath}' does not exist.");

                byte[] slice;
                long totalLength;
                bool truncated;
                string sha256;

                using (var fs = new FileStream(journal.TargetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    totalLength = fs.Length;
                    sha256 = Convert.ToHexStringLower(SHA256.HashData(fs));
                    fs.Position = 0;
                    int toRead = (int)Math.Min(totalLength, maxBytes);
                    slice = toRead == 0 ? [] : new byte[toRead];
                    int offset = 0;
                    while (offset < toRead)
                    {
                        int n = await fs.ReadAsync(slice.AsMemory(offset, toRead - offset), ct).ConfigureAwait(false);
                        if (n == 0)
                            break;
                        offset += n;
                    }
                    if (offset < slice.Length)
                        Array.Resize(ref slice, offset);
                    truncated = totalLength > slice.Length;
                }

                string ext = Path.GetExtension(journal.TargetPath);
                bool isRichDocExt = ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".docx", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase);

                string? richExtracted = null;
                if (isRichDocExt && totalLength > 0 && totalLength <= MaxAllowedReadBytes)
                {
                    try
                    {
                        byte[] docBytes = truncated
                            ? await File.ReadAllBytesAsync(journal.TargetPath, ct).ConfigureAwait(false)
                            : slice;
                        var ingested = await DocumentIngestionService.Shared.IngestBytesAsync(
                            Path.GetFileName(journal.TargetPath),
                            mediaType: null,
                            bytes: docBytes,
                            renderPagePreviews: false,
                            cancellationToken: ct).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(ingested.StructuredText))
                        {
                            richExtracted = ingested.StructuredText;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                    }
                }

                string contentText = !string.IsNullOrWhiteSpace(richExtracted)
                    ? richExtracted!
                    : (WorkspacePreviewLoader.TryDecodeTextPreview(slice, truncated, out string decoded)
                        ? decoded
                        : $"[Binary file: {totalLength} bytes, sha256={sha256}]");

                string summary = $"Read {slice.Length} of {totalLength} byte(s) from '{journal.TargetPath}'.";
                var completed = _store.UpsertHostActionJournal(journal with
                {
                    SourceSha256 = sha256,
                    ResultSha256 = sha256,
                    OutputTruncated = truncated,
                    Status = "completed",
                    ErrorCode = null,
                    Summary = summary,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                return new HostActionOutcome(
                    Ok: true,
                    PausedForApproval: false,
                    PausedForDestructiveConfirm: false,
                    Status: "completed",
                    ErrorCode: null,
                    Summary: summary,
                    Journal: completed,
                    ContentText: contentText);
            }

            case "list":
            {
                if (!Directory.Exists(journal.TargetPath))
                    throw new WorkspaceNotFoundException("directory_not_found", $"Host directory '{journal.TargetPath}' does not exist.");

                const FileAttributes LegacyProtectedJunctionMask =
                    FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System;

                var entries = new List<string>();
                var dirInfo = new DirectoryInfo(journal.TargetPath);
                foreach (var item in dirInfo.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
                {
                    ct.ThrowIfCancellationRequested();
                    FileAttributes attrs;
                    try
                    {
                        attrs = item.Attributes;
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                        continue;
                    }

                    // Skip legacy Windows compatibility junctions (e.g., Documents\My Music, My Pictures, My Videos, Application Data)
                    // that carry Directory + ReparsePoint + Hidden + System and deny directory listing on Windows.
                    if ((attrs & LegacyProtectedJunctionMask) == LegacyProtectedJunctionMask)
                        continue;

                    bool isDir = (attrs & FileAttributes.Directory) != 0;
                    entries.Add(isDir ? $"{item.Name}/" : item.Name);
                    if (entries.Count >= 500)
                        break;
                }

                entries.Sort(StringComparer.OrdinalIgnoreCase);
                string summary = $"Listed {entries.Count} item(s) in '{journal.TargetPath}'.";
                var completed = _store.UpsertHostActionJournal(journal with
                {
                    Status = "completed",
                    ErrorCode = null,
                    Summary = summary,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                return new HostActionOutcome(
                    Ok: true,
                    PausedForApproval: false,
                    PausedForDestructiveConfirm: false,
                    Status: "completed",
                    ErrorCode: null,
                    Summary: summary,
                    Journal: completed,
                    ContentText: string.Join("\n", entries),
                    Entries: entries);
            }

            case "stat":
            {
                bool isFile = File.Exists(journal.TargetPath);
                bool isDir = Directory.Exists(journal.TargetPath);
                if (!isFile && !isDir)
                    throw new WorkspaceNotFoundException("file_not_found", $"Host path '{journal.TargetPath}' does not exist.");

                long byteLen = 0;
                string? sha = null;
                long lastWriteMs;
                if (isFile)
                {
                    var fi = new FileInfo(journal.TargetPath);
                    byteLen = fi.Length;
                    lastWriteMs = new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
                    sha = TryComputeFileSha256(journal.TargetPath, out _);
                }
                else
                {
                    var di = new DirectoryInfo(journal.TargetPath);
                    lastWriteMs = new DateTimeOffset(di.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
                }

                string statJson = JsonSerializer.Serialize(new
                {
                    path = journal.TargetPath,
                    exists = true,
                    isDirectory = isDir,
                    byteLength = byteLen,
                    sha256 = sha,
                    lastWriteUtc = lastWriteMs
                }, SidecarJsonOptions);

                string summary = isDir
                    ? $"Inspected directory '{journal.TargetPath}'."
                    : $"Inspected file '{journal.TargetPath}' ({byteLen} bytes).";

                var completed = _store.UpsertHostActionJournal(journal with
                {
                    SourceSha256 = sha,
                    ResultSha256 = sha,
                    Status = "completed",
                    ErrorCode = null,
                    Summary = summary,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                return new HostActionOutcome(
                    Ok: true,
                    PausedForApproval: false,
                    PausedForDestructiveConfirm: false,
                    Status: "completed",
                    ErrorCode: null,
                    Summary: summary,
                    Journal: completed,
                    ContentText: statJson);
            }

            case "write":
            {
                if (string.IsNullOrWhiteSpace(journal.StagingPath) || !File.Exists(journal.StagingPath))
                {
                    throw new WorkspaceNotFoundException(
                        "staging_not_found",
                        $"Staged write payload for journal '{journal.Id}' is missing.");
                }

                byte[] payload = await File.ReadAllBytesAsync(journal.StagingPath, ct).ConfigureAwait(false);
                string resultSha = Convert.ToHexStringLower(SHA256.HashData(payload));

                string? undoPath = null;
                string? beforeSha = journal.SourceSha256;
                if (File.Exists(journal.TargetPath))
                {
                    beforeSha = TryComputeFileSha256(journal.TargetPath, out long existingLen);
                    if (existingLen <= MaxUndoBackupBytes)
                    {
                        undoPath = await SaveUndoBackupAsync(journal.Id, journal.TargetPath, ct).ConfigureAwait(false);
                    }
                }

                string? parentDir = Path.GetDirectoryName(journal.TargetPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(parentDir, _store.ProfileDirectory);
                    Directory.CreateDirectory(parentDir);
                }

                await WriteBytesAtomicallyAsync(journal.TargetPath, payload, ct).ConfigureAwait(false);
                CleanupStagingBestEffort(journal.StagingPath);

                string summary = $"Wrote {payload.Length} byte(s) to '{journal.TargetPath}' (sha256={ShortSha(resultSha)}).";
                var completed = _store.UpsertHostActionJournal(journal with
                {
                    StagingPath = null,
                    UndoBackupPath = undoPath,
                    SourceSha256 = beforeSha,
                    ResultSha256 = resultSha,
                    Status = "completed",
                    ErrorCode = null,
                    Summary = summary,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                return new HostActionOutcome(
                    Ok: true,
                    PausedForApproval: false,
                    PausedForDestructiveConfirm: false,
                    Status: "completed",
                    ErrorCode: null,
                    Summary: summary,
                    Journal: completed,
                    DiffText: diffText);
            }

            case "mkdir":
            {
                Directory.CreateDirectory(journal.TargetPath);
                string summary = $"Created directory '{journal.TargetPath}'.";
                var completed = _store.UpsertHostActionJournal(journal with
                {
                    Status = "completed",
                    ErrorCode = null,
                    Summary = summary,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                return new HostActionOutcome(
                    Ok: true,
                    PausedForApproval: false,
                    PausedForDestructiveConfirm: false,
                    Status: "completed",
                    ErrorCode: null,
                    Summary: summary,
                    Journal: completed);
            }

            case "copy":
            case "move":
            {
                string destPath = journal.SecondaryPath
                    ?? throw new WorkspaceValidationException("invalid_argument", $"Destination path is missing for '{journal.ActionKind}'.");

                bool srcIsFile = File.Exists(journal.TargetPath);
                bool srcIsDir = Directory.Exists(journal.TargetPath);
                if (!srcIsFile && !srcIsDir)
                    throw new WorkspaceNotFoundException("file_not_found", $"Source path '{journal.TargetPath}' does not exist.");

                string? undoPath = null;
                if (File.Exists(destPath))
                {
                    _ = TryComputeFileSha256(destPath, out long destLen);
                    if (destLen <= MaxUndoBackupBytes)
                        undoPath = await SaveUndoBackupAsync(journal.Id, destPath, ct).ConfigureAwait(false);
                }

                string? destParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destParent))
                    Directory.CreateDirectory(destParent);

                string? resultSha = null;
                if (journal.ActionKind == "copy")
                {
                    if (srcIsDir)
                    {
                        CopyDirectoryRecursive(journal.TargetPath, destPath, ct);
                    }
                    else
                    {
                        File.Copy(journal.TargetPath, destPath, overwrite: true);
                        resultSha = TryComputeFileSha256(destPath, out _);
                    }
                }
                else
                {
                    if (srcIsDir)
                    {
                        if (ScopedFileExplorer.IsSameOrDescendantPath(destPath, journal.TargetPath))
                        {
                            throw new WorkspaceValidationException("invalid_move_target", "Cannot move a directory into itself.");
                        }
                        if (Directory.Exists(destPath))
                            Directory.Delete(destPath, recursive: true);
                        Directory.Move(journal.TargetPath, destPath);
                    }
                    else
                    {
                        File.Move(journal.TargetPath, destPath, overwrite: true);
                        resultSha = TryComputeFileSha256(destPath, out _);
                    }
                }

                string summary = $"{(journal.ActionKind == "copy" ? "Copied" : "Moved")} '{journal.TargetPath}' to '{destPath}'.";
                var completed = _store.UpsertHostActionJournal(journal with
                {
                    UndoBackupPath = undoPath,
                    ResultSha256 = resultSha,
                    Status = "completed",
                    ErrorCode = null,
                    Summary = summary,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                return new HostActionOutcome(
                    Ok: true,
                    PausedForApproval: false,
                    PausedForDestructiveConfirm: false,
                    Status: "completed",
                    ErrorCode: null,
                    Summary: summary,
                    Journal: completed);
            }

            case "delete":
            {
                if (!ScopedFileExplorer.TryGetAttributes(journal.TargetPath, out var attrs))
                    throw new WorkspaceNotFoundException("file_not_found", $"Host path '{journal.TargetPath}' does not exist.");

                bool isDir = (attrs & FileAttributes.Directory) != 0;
                bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
                string? undoPath = null;
                string? beforeSha = journal.SourceSha256;

                if (!isDir && !isReparse)
                {
                    beforeSha = TryComputeFileSha256(journal.TargetPath, out long len);
                    if (len <= MaxUndoBackupBytes)
                    {
                        undoPath = await SaveUndoBackupAsync(journal.Id, journal.TargetPath, ct).ConfigureAwait(false);
                    }
                }

                if (isReparse)
                {
                    // Unlink reparse point only; never recurse into external link target
                    if (isDir)
                        Directory.Delete(journal.TargetPath, recursive: false);
                    else
                        File.Delete(journal.TargetPath);
                }
                else if (isDir)
                {
                    Directory.Delete(journal.TargetPath, recursive: true);
                }
                else
                {
                    File.Delete(journal.TargetPath);
                }

                string summary = $"Deleted host {(isDir ? "directory" : "file")} '{journal.TargetPath}'.";
                var completed = _store.UpsertHostActionJournal(journal with
                {
                    UndoBackupPath = undoPath,
                    SourceSha256 = beforeSha,
                    Status = "completed",
                    ErrorCode = null,
                    Summary = summary,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });

                return new HostActionOutcome(
                    Ok: true,
                    PausedForApproval: false,
                    PausedForDestructiveConfirm: false,
                    Status: "completed",
                    ErrorCode: null,
                    Summary: summary,
                    Journal: completed);
            }

            case "execute":
            {
                return await ExecuteHostBinaryAsync(journal, maxBytes, timeoutMs, ct).ConfigureAwait(false);
            }

            default:
                throw new WorkspaceValidationException("invalid_argument", $"Unsupported host action '{journal.ActionKind}'.");
        }
    }

    private async Task<HostActionOutcome> ExecuteHostBinaryAsync(
        HostActionJournalRecord journal,
        int fallbackMaxBytes,
        int fallbackTimeoutMs,
        CancellationToken ct)
    {
        ExecuteSidecarPayload? sidecar = null;
        if (!string.IsNullOrWhiteSpace(journal.StagingPath) && File.Exists(journal.StagingPath))
        {
            try
            {
                byte[] sidecarBytes = await File.ReadAllBytesAsync(journal.StagingPath, ct).ConfigureAwait(false);
                sidecar = JsonSerializer.Deserialize<ExecuteSidecarPayload>(sidecarBytes, SidecarJsonOptions);
            }
            catch
            {
            }
        }

        string exePath = sidecar?.Executable ?? journal.TargetPath;
        IReadOnlyList<string> args = sidecar?.Arguments ?? [];
        string cwd = !string.IsNullOrWhiteSpace(sidecar?.WorkingDirectory)
            ? sidecar!.WorkingDirectory
            : (!string.IsNullOrWhiteSpace(journal.WorkingDirectory)
                ? journal.WorkingDirectory
                : (Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory));
        int effectiveMaxBytes = sidecar?.MaxBytes is > 0 ? sidecar.MaxBytes : fallbackMaxBytes;
        int effectiveTimeoutMs = sidecar?.TimeoutMs is > 0 ? sidecar.TimeoutMs : fallbackTimeoutMs;

        if (!File.Exists(exePath))
            throw new WorkspaceNotFoundException("file_not_found", $"Host executable '{exePath}' does not exist.");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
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

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        if (!proc.Start())
        {
            proc.Dispose();
            throw new WorkspaceValidationException("process_start_failed", $"Failed to start host executable '{exePath}'.");
        }

        try { proc.StandardInput.Close(); } catch { }
        IntPtr jobHandle = HostProcessContainment.TryAssignKillOnCloseJob(
            proc,
            HostProcessContainment.DefaultHostProcessMaxMemoryBytes);

        int pid = proc.Id;
        var activeHandle = new ActiveHostProcessHandle(journal.Id, proc, jobHandle);
        _activeProcesses[journal.Id] = activeHandle;

        journal = _store.UpsertHostActionJournal(journal with
        {
            Pid = pid,
            Status = "running",
            Summary = $"Running '{journal.CommandText}' (PID {pid}).",
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        using var timeoutCts = new CancellationTokenSource(effectiveTimeoutMs);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        await using var killReg = linkedCts.Token.Register(() =>
        {
            HostProcessContainment.KillProcessTreeBestEffort(proc, IntPtr.Zero);
        });

        var stdoutTask = ReadBoundedStreamAsync(proc.StandardOutput.BaseStream, effectiveMaxBytes);
        var stderrTask = ReadBoundedStreamAsync(proc.StandardError.BaseStream, effectiveMaxBytes);

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            timedOut = true;
            HostProcessContainment.KillProcessTreeBestEffort(proc, activeHandle.ReleaseJobHandle());
            try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }
        catch (OperationCanceledException)
        {
            HostProcessContainment.KillProcessTreeBestEffort(proc, activeHandle.ReleaseJobHandle());
            try { await proc.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        }
        finally
        {
            _activeProcesses.TryRemove(journal.Id, out _);
            HostProcessContainment.CloseJobHandle(activeHandle.ReleaseJobHandle());
            CleanupStagingBestEffort(journal.StagingPath);
        }

        var (stdoutText, stdoutTrunc) = await AwaitBoundedStreamSafeAsync(stdoutTask).ConfigureAwait(false);
        var (stderrText, stderrTrunc) = await AwaitBoundedStreamSafeAsync(stderrTask).ConfigureAwait(false);
        bool truncated = stdoutTrunc || stderrTrunc;

        int? exitCode = null;
        try { if (proc.HasExited) exitCode = proc.ExitCode; } catch { }
        proc.Dispose();
        activeHandle.CompletionTcs.TrySetResult();

        if (activeHandle.StopReason is { } stopReason)
        {
            var stoppedRec = _store.UpsertHostActionJournal(journal with
            {
                StagingPath = null,
                ExitCode = exitCode,
                Stdout = stdoutText,
                Stderr = stderrText,
                OutputTruncated = truncated,
                Status = "stopped",
                ErrorCode = stopReason,
                Summary = $"Stopped host executable '{Path.GetFileName(exePath)}' ({stopReason}).",
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            return new HostActionOutcome(false, false, false, "stopped", stopReason, stoppedRec.Summary, stoppedRec, stdoutText);
        }

        if (ct.IsCancellationRequested)
        {
            var cancelledRec = _store.UpsertHostActionJournal(journal with
            {
                StagingPath = null,
                ExitCode = exitCode,
                Stdout = stdoutText,
                Stderr = stderrText,
                OutputTruncated = truncated,
                Status = "stopped",
                ErrorCode = "cancelled",
                Summary = $"Cancelled host executable '{Path.GetFileName(exePath)}'.",
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            ct.ThrowIfCancellationRequested();
        }

        if (timedOut)
        {
            var timedOutRec = _store.UpsertHostActionJournal(journal with
            {
                StagingPath = null,
                ExitCode = exitCode,
                Stdout = stdoutText,
                Stderr = stderrText,
                OutputTruncated = truncated,
                Status = "timed_out",
                ErrorCode = "command_timed_out",
                Summary = $"Host executable '{Path.GetFileName(exePath)}' timed out after {effectiveTimeoutMs} ms.",
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            return new HostActionOutcome(false, false, false, "timed_out", "command_timed_out", timedOutRec.Summary, timedOutRec, stdoutText);
        }

        bool ok = exitCode == 0;
        string finalStatus = ok ? "completed" : "failed";
        string? errCode = ok ? null : "non_zero_exit";
        string summary = ok
            ? $"Executed '{Path.GetFileName(exePath)}' (exit 0)."
            : $"Host executable '{Path.GetFileName(exePath)}' exited with code {exitCode?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}.";

        var finalRec = _store.UpsertHostActionJournal(journal with
        {
            StagingPath = null,
            ExitCode = exitCode,
            Stdout = stdoutText,
            Stderr = stderrText,
            OutputTruncated = truncated,
            Status = finalStatus,
            ErrorCode = errCode,
            Summary = summary,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        return new HostActionOutcome(ok, false, false, finalStatus, errCode, summary, finalRec, stdoutText);
    }

    // ==================== Approval & Grant Helpers ====================

    private (WorkGrantDecision? Decision, HostAccessGrantRecord? MatchedGrant, string? ErrorReason, string? MissingGrantPath, bool DestructiveConfirmedByGrant) CheckGrantsForHostAction(
        string? projectId,
        string? threadId,
        string? projectRoot,
        WorkExecutionPolicy policy,
        bool planApproved,
        string? taskId,
        string action,
        HostCapability requiredCap,
        string resolvedTargetPath,
        string? resolvedSecondaryPath,
        string operationId,
        string? explicitGrantId,
        bool isDestructive,
        bool destructiveConfirmed)
    {
        // If destructive and not yet confirmed, inspect grants WITHOUT burning a Once grant prematurely,
        // while enforcing BOTH lexical + physical containment AND requiring grants on BOTH TargetPath and SecondaryPath!
        if (isDestructive && !destructiveConfirmed)
        {
            string? normTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
            static bool MatchesTaskScope(HostAccessGrantRecord g, string? tid) =>
                g.ScopeKind != HostGrantScopeKind.Task ||
                (!string.IsNullOrWhiteSpace(tid) && !string.IsNullOrWhiteSpace(g.TaskId) && string.Equals(g.TaskId, tid, StringComparison.Ordinal));

            var existingGrants = _store.ListHostAccessGrants(projectId, includeRevoked: false);
            foreach (var g in existingGrants)
            {
                if (g.Capability != requiredCap)
                    continue;
                if (g.ThreadId is not null && !string.Equals(g.ThreadId, threadId, StringComparison.Ordinal))
                    continue;
                if (!MatchesTaskScope(g, normTaskId))
                    continue;
                if (g.Decision == WorkGrantDecision.Deny &&
                    HostSafetyBoundaryGuard.DoesHostGrantCoverPath(g, resolvedTargetPath, operationId))
                {
                    return (WorkGrantDecision.Deny, g, $"Host '{action}' denied by explicit host grant on '{g.ResolvedHostPath}'.", null, false);
                }
            }

            if (resolvedSecondaryPath is not null)
            {
                foreach (var g in existingGrants)
                {
                    if (g.Capability != requiredCap)
                        continue;
                    if (g.ThreadId is not null && !string.Equals(g.ThreadId, threadId, StringComparison.Ordinal))
                        continue;
                    if (!MatchesTaskScope(g, normTaskId))
                        continue;
                    if (g.Decision == WorkGrantDecision.Deny &&
                        HostSafetyBoundaryGuard.DoesHostGrantCoverPath(g, resolvedSecondaryPath, operationId))
                    {
                        return (WorkGrantDecision.Deny, g, $"Host '{action}' denied by explicit host grant on '{g.ResolvedHostPath}'.", null, false);
                    }
                }
            }

            var hostPolicy = _store.GetHostAccessPolicy(projectId, threadId);
            bool hasElevatedFullAccess = hostPolicy.Mode == HostAccessMode.ElevatedFullAccess && hostPolicy.WarningAcknowledged;

            var targetAllow = existingGrants.FirstOrDefault(g =>
                g.Capability == requiredCap &&
                g.Decision == WorkGrantDecision.Allow &&
                (g.ThreadId is null || string.Equals(g.ThreadId, threadId, StringComparison.Ordinal)) &&
                MatchesTaskScope(g, normTaskId) &&
                HostSafetyBoundaryGuard.DoesHostGrantCoverPath(g, resolvedTargetPath, operationId));

            if (targetAllow is null &&
                TryValidateExplicitHostGrant(projectId, threadId, taskId, requiredCap, resolvedTargetPath, operationId, explicitGrantId, out var expTarget))
            {
                targetAllow = expTarget;
            }

            bool targetCovered =
                targetAllow is not null ||
                hasElevatedFullAccess ||
                IsAutoAllowedInsideProjectRoot(projectRoot, policy, planApproved, taskId, resolvedTargetPath, null);

            if (!targetCovered)
            {
                return (null, null, null, resolvedTargetPath, false);
            }

            HostAccessGrantRecord? secAllow = null;
            if (resolvedSecondaryPath is not null)
            {
                secAllow = existingGrants.FirstOrDefault(g =>
                    g.Capability == requiredCap &&
                    g.Decision == WorkGrantDecision.Allow &&
                    (g.ThreadId is null || string.Equals(g.ThreadId, threadId, StringComparison.Ordinal)) &&
                    MatchesTaskScope(g, normTaskId) &&
                    HostSafetyBoundaryGuard.DoesHostGrantCoverPath(g, resolvedSecondaryPath, operationId));

                if (secAllow is null &&
                    TryValidateExplicitHostGrant(projectId, threadId, taskId, requiredCap, resolvedSecondaryPath, operationId, explicitGrantId, out var expSec))
                {
                    secAllow = expSec;
                }

                bool secCovered =
                    secAllow is not null ||
                    hasElevatedFullAccess ||
                    IsAutoAllowedInsideProjectRoot(projectRoot, policy, planApproved, taskId, resolvedSecondaryPath, null);

                if (!secCovered)
                {
                    return (null, null, null, resolvedSecondaryPath, false);
                }
            }

            bool confirmedByGrant =
                targetAllow is { ScopeKind: not HostGrantScopeKind.Task, DestructiveConfirmed: true } &&
                (resolvedSecondaryPath is null || secAllow is { ScopeKind: not HostGrantScopeKind.Task, DestructiveConfirmed: true });

            // If grants themselves already carry DestructiveConfirmed == true, proceed to consume Once atomically below;
            // otherwise return Allow with DestructiveConfirmedByGrant == false so ExecuteAsync pauses in awaiting_destructive_confirm.
            if (!confirmedByGrant)
            {
                return (WorkGrantDecision.Allow, secAllow ?? targetAllow, null, null, false);
            }
        }

        // Standard atomic grant evaluation (honors Deny > Allow & Task/Directory/ElevatedFullAccess, consumes Once)
        var (primaryDecision, primaryGrant) = _store.EvaluateAndConsumeHostAccessGrant(
            projectId, threadId, requiredCap, resolvedTargetPath, operationId, taskId);
        if (primaryDecision == WorkGrantDecision.Deny)
            return (WorkGrantDecision.Deny, primaryGrant, $"Host '{action}' denied on '{resolvedTargetPath}'.", null, false);

        HostAccessGrantRecord? validatedExplicitPrimary = null;
        bool primaryAuthorized =
            primaryDecision == WorkGrantDecision.Allow ||
            TryValidateExplicitHostGrant(projectId, threadId, taskId, requiredCap, resolvedTargetPath, operationId, explicitGrantId, out validatedExplicitPrimary) ||
            IsAutoAllowedInsideProjectRoot(projectRoot, policy, planApproved, taskId, resolvedTargetPath, null) ||
            (action is "read" or "list" or "stat" &&
             ((projectRoot is not null && HostSafetyBoundaryGuard.IsLexicallyAndPhysicallyInsideRoot(resolvedTargetPath, projectRoot)) ||
              (projectId is not null && string.IsNullOrWhiteSpace(projectRoot) &&
               policy is WorkExecutionPolicy.AskBeforeEditsAndCommands or WorkExecutionPolicy.AutoWithinProjectScope)));

        HostAccessGrantRecord? effPrimaryGrant = primaryGrant ?? validatedExplicitPrimary;

        if (resolvedSecondaryPath is not null)
        {
            var (secDecision, secGrant) = _store.EvaluateAndConsumeHostAccessGrant(
                projectId, threadId, requiredCap, resolvedSecondaryPath, operationId, taskId);
            if (secDecision == WorkGrantDecision.Deny)
                return (WorkGrantDecision.Deny, secGrant, $"Host '{action}' denied on destination '{resolvedSecondaryPath}'.", null, false);

            if (!primaryAuthorized)
                return (null, null, null, resolvedTargetPath, false);

            HostAccessGrantRecord? validatedExplicitSec = null;
            bool coveredBySameOnce =
                effPrimaryGrant is { ScopeKind: HostGrantScopeKind.Once } &&
                HostSafetyBoundaryGuard.DoesHostGrantCoverPath(effPrimaryGrant with { Consumed = false }, resolvedSecondaryPath, operationId);

            bool secAuthorized =
                secDecision == WorkGrantDecision.Allow ||
                coveredBySameOnce ||
                TryValidateExplicitHostGrant(projectId, threadId, taskId, requiredCap, resolvedSecondaryPath, operationId, explicitGrantId, out validatedExplicitSec) ||
                IsAutoAllowedInsideProjectRoot(projectRoot, policy, planApproved, taskId, resolvedSecondaryPath, null);

            if (!secAuthorized)
                return (null, null, null, resolvedSecondaryPath, false);

            var effSecGrant = secGrant ?? (coveredBySameOnce ? effPrimaryGrant : validatedExplicitSec);
            bool bothDestConfirmed =
                effPrimaryGrant is { ScopeKind: not HostGrantScopeKind.Task, DestructiveConfirmed: true } &&
                effSecGrant is { ScopeKind: not HostGrantScopeKind.Task, DestructiveConfirmed: true };
            return (WorkGrantDecision.Allow, effSecGrant ?? effPrimaryGrant, null, null, bothDestConfirmed);
        }

        if (!primaryAuthorized)
            return (null, null, null, resolvedTargetPath, false);

        return (WorkGrantDecision.Allow, effPrimaryGrant, null, null, effPrimaryGrant is { ScopeKind: not HostGrantScopeKind.Task, DestructiveConfirmed: true });
    }

    private bool TryValidateExplicitHostGrant(
        string? projectId,
        string? threadId,
        string? taskId,
        HostCapability requiredCap,
        string targetPath,
        string operationId,
        string? explicitGrantId,
        out HostAccessGrantRecord? matchedGrant)
    {
        matchedGrant = null;
        if (string.IsNullOrWhiteSpace(explicitGrantId))
            return false;

        string trimmedId = explicitGrantId.Trim();
        string? normTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
        var grants = _store.ListHostAccessGrants(projectId, includeRevoked: false);
        var found = grants.FirstOrDefault(g => string.Equals(g.Id, trimmedId, StringComparison.Ordinal));
        if (found is null ||
            found.Revoked ||
            found.Decision != WorkGrantDecision.Allow ||
            found.Capability != requiredCap ||
            (found.ThreadId is not null && !string.Equals(found.ThreadId, threadId, StringComparison.Ordinal)) ||
            (found.ScopeKind == HostGrantScopeKind.Task && (normTaskId is null || string.IsNullOrWhiteSpace(found.TaskId) || !string.Equals(found.TaskId, normTaskId, StringComparison.Ordinal))))
        {
            return false;
        }

        // Allow already-consumed Once grant ONLY if it was bound to this exact operationId
        var checkCandidate = found.ScopeKind == HostGrantScopeKind.Once &&
                             found.Consumed &&
                             !string.IsNullOrWhiteSpace(found.OperationId) &&
                             string.Equals(found.OperationId, operationId, StringComparison.Ordinal)
            ? found with { Consumed = false }
            : found;

        if (!HostSafetyBoundaryGuard.DoesHostGrantCoverPath(checkCandidate, targetPath, operationId))
            return false;

        matchedGrant = found;
        return true;
    }

    private bool IsAutoAllowedInsideProjectRoot(
        string? projectRoot,
        WorkExecutionPolicy policy,
        bool planApproved,
        string? taskId,
        string resolvedTargetPath,
        string? resolvedSecondaryPath)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
            return false;

        bool targetInRoot = HostSafetyBoundaryGuard.IsLexicallyAndPhysicallyInsideRoot(resolvedTargetPath, projectRoot);
        bool secInRoot = resolvedSecondaryPath is null || HostSafetyBoundaryGuard.IsLexicallyAndPhysicallyInsideRoot(resolvedSecondaryPath, projectRoot);
        if (!targetInRoot || !secInRoot)
            return false;

        return policy == WorkExecutionPolicy.AutoWithinProjectScope ||
               (policy == WorkExecutionPolicy.PlanFirst && (planApproved || IsPlanApprovedOnTask(taskId)));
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

    private HostActionOutcome PauseOrThrowForApproval(
        HostActionJournalRecord journal,
        string? diffText,
        bool pauseForDestructive,
        bool pauseOnMissingGrant,
        string grantRoot,
        string reason)
    {
        string pausedStatus = pauseForDestructive ? "awaiting_destructive_confirm" : "awaiting_approval";
        string errorCode = pauseForDestructive ? "destructive_confirmation_required" : "permission_denied";

        if (!pauseOnMissingGrant)
        {
            CleanupStagingBestEffort(journal.StagingPath);
            var halted = _store.UpsertHostActionJournal(journal with
            {
                StagingPath = null,
                Status = pauseForDestructive ? "awaiting_destructive_confirm" : "denied",
                ErrorCode = errorCode,
                Summary = reason,
                UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });
            throw new WorkspaceValidationException(errorCode, halted.Summary);
        }

        WorkApprovalRecord? approval = null;
        string? ensuredTaskId = journal.TaskId;

        // Rootless & unbound FK invariant: ONLY create WorkApprovalRecord when projectId is non-empty!
        if (!string.IsNullOrWhiteSpace(journal.ProjectId) && _coordinator is not null)
        {
            var ensuredTask = _store.EnsureWorkTaskForAutomation(
                journal.ProjectId,
                journal.TaskId,
                journal.ThreadId,
                $"Host {journal.ActionKind}: {Path.GetFileName(journal.TargetPath)}");

            if (ensuredTask is not null)
            {
                ensuredTaskId = ensuredTask.Id;
                string? validStepId = !string.IsNullOrWhiteSpace(journal.StepId) &&
                                      _store.GetWorkStep(journal.StepId) is { } s &&
                                      string.Equals(s.TaskId, ensuredTask.Id, StringComparison.Ordinal)
                    ? s.Id
                    : null;

                string reqKey = pauseForDestructive
                    ? $"host_destructive:{journal.Id}"
                    : $"host_file:{journal.Id}";

                approval = _coordinator.CreatePendingApproval(
                    projectId: journal.ProjectId!,
                    taskId: ensuredTask.Id,
                    stepId: validStepId,
                    request: new CodexApprovalRequest(
                        RequestIdKey: reqKey,
                        Kind: journal.ActionKind == "execute" ? CodexApprovalKind.CommandExecution : CodexApprovalKind.FileChange,
                        ThreadId: journal.ThreadId ?? "",
                        TurnId: "",
                        ItemId: validStepId ?? journal.Id,
                        Command: string.IsNullOrWhiteSpace(journal.CommandText) ? null : journal.CommandText,
                        WorkingDirectory: string.IsNullOrWhiteSpace(journal.WorkingDirectory) ? grantRoot : journal.WorkingDirectory,
                        Reason: reason,
                        GrantRoot: grantRoot),
                    source: WorkApprovalSource.LocalWork);
            }
        }

        var pausedJournal = _store.UpsertHostActionJournal(journal with
        {
            TaskId = ensuredTaskId,
            ApprovalId = approval?.Id,
            Status = pausedStatus,
            ErrorCode = pauseForDestructive ? "destructive_confirmation_required" : "approval_required",
            Summary = reason,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        return new HostActionOutcome(
            Ok: false,
            PausedForApproval: true,
            PausedForDestructiveConfirm: pauseForDestructive,
            Status: pausedStatus,
            ErrorCode: pausedJournal.ErrorCode,
            Summary: reason,
            Journal: pausedJournal,
            DiffText: diffText,
            PendingApproval: approval);
    }

    private void RecordBlockedGuardJournal(
        string journalId,
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        string operationId,
        string actionKind,
        string targetPath,
        string? secondaryPath,
        WorkspaceValidationException ex)
    {
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _ = _store.UpsertHostActionJournal(new HostActionJournalRecord(
                Id: journalId,
                ProjectId: projectId,
                TaskId: taskId,
                StepId: stepId,
                ThreadId: threadId,
                OperationId: operationId,
                Category: "host_file",
                ActionKind: actionKind,
                TargetPath: targetPath,
                SecondaryPath: secondaryPath,
                WorkingDirectory: "",
                CommandText: "",
                ExpectedEffects: "",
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

    // ==================== Static File & Stream Utilities ====================

    private static string NormalizeActionKind(string? rawAction)
    {
        if (string.IsNullOrWhiteSpace(rawAction))
            throw new WorkspaceValidationException("invalid_argument", "Host file action is required.");

        return WorkspaceFormatters.NormalizeToken(rawAction) switch
        {
            "read" => "read",
            "list" or "ls" or "dir" => "list",
            "stat" or "info" => "stat",
            "write" or "save" => "write",
            "mkdir" or "createdirectory" => "mkdir",
            "copy" or "cp" => "copy",
            "move" or "mv" or "rename" => "move",
            "delete" or "rm" or "del" => "delete",
            "execute" or "exec" or "run" or "launch" => "execute",
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported host file action '{rawAction}'.")
        };
    }

    private static HostCapability MapActionCapability(string normalizedAction) => normalizedAction switch
    {
        "read" or "list" or "stat" => HostCapability.Read,
        "write" => HostCapability.Write,
        "mkdir" or "copy" or "move" => HostCapability.Organize,
        "delete" => HostCapability.Delete,
        "execute" => HostCapability.Execute,
        _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported host file action '{normalizedAction}'.")
    };

    private static string ResolveRelativeInputAgainstBase(string? rawPath, string? workingDir, string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new WorkspaceValidationException("invalid_argument", "Host path is required.");

        string cleaned = WorkspaceStore.StripSurroundingQuotes(rawPath);
        if (cleaned.StartsWith(@"\\", StringComparison.Ordinal) ||
            cleaned.StartsWith("//", StringComparison.Ordinal) ||
            Path.IsPathRooted(cleaned))
        {
            return cleaned;
        }

        // Preserve any colon on relative input so HostSafetyBoundaryGuard catches ADS ('file.txt:stream')!
        string baseDir = !string.IsNullOrWhiteSpace(workingDir)
            ? WorkspaceStore.StripSurroundingQuotes(workingDir)
            : (projectRoot ?? Environment.CurrentDirectory);
        return Path.Combine(baseDir, cleaned);
    }

    private static string ResolveGrantDirectoryForTarget(string fullTargetPath)
    {
        if (Directory.Exists(fullTargetPath))
            return ScopedFileExplorer.TrimTrailingSeparator(fullTargetPath);

        string? parent = Path.GetDirectoryName(fullTargetPath);
        return string.IsNullOrWhiteSpace(parent)
            ? fullTargetPath
            : ScopedFileExplorer.TrimTrailingSeparator(parent);
    }

    private async Task<string> SaveUndoBackupAsync(string journalId, string sourceFilePath, CancellationToken ct)
    {
        Directory.CreateDirectory(_store.HostUndoDirectory);
        string safeName = ScopedFileExplorer.SanitizeFileNameSegment(Path.GetFileName(sourceFilePath));
        string backupPath = Path.Combine(_store.HostUndoDirectory, $"undo_{journalId}_{safeName}");
        byte[] bytes = await File.ReadAllBytesAsync(sourceFilePath, ct).ConfigureAwait(false);
        await WriteBytesAtomicallyAsync(backupPath, bytes, ct).ConfigureAwait(false);
        return backupPath;
    }

    private static async Task WriteBytesAtomicallyAsync(string targetPath, byte[] bytes, CancellationToken ct)
    {
        string dir = Path.GetDirectoryName(targetPath) ?? Environment.CurrentDirectory;
        Directory.CreateDirectory(dir);
        string tmp = Path.Combine(dir, $".kittex_stage_{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await fs.WriteAsync(bytes, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tmp, targetPath, overwrite: true);
        }
        finally
        {
            CleanupStagingBestEffort(tmp);
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            if (ScopedFileExplorer.TryGetAttributes(file, out var fAttrs) && (fAttrs & FileAttributes.ReparsePoint) != 0)
                continue;
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string sub in Directory.EnumerateDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            if (ScopedFileExplorer.TryGetAttributes(sub, out var dAttrs) && (dAttrs & FileAttributes.ReparsePoint) != 0)
                continue;
            CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)), ct);
        }
    }

    private static string? TryComputeFileSha256(string filePath, out long byteLength)
    {
        byteLength = 0;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byteLength = fs.Length;
            return Convert.ToHexStringLower(SHA256.HashData(fs));
        }
        catch
        {
            return null;
        }
    }

    private static string ShortSha(string? sha) =>
        string.IsNullOrWhiteSpace(sha) ? "none" : sha[..Math.Min(12, sha.Length)];

    private static List<string> NormalizeArguments(IReadOnlyList<string>? arguments)
    {
        var list = new List<string>(arguments?.Count ?? 0);
        if (arguments is null)
            return list;

        foreach (string? raw in arguments)
        {
            string val = raw ?? "";
            if (val.IndexOf('\0') >= 0)
                throw new WorkspaceValidationException("invalid_argument", "Executable arguments cannot contain NUL characters.");
            list.Add(val);
        }

        return list;
    }

    internal static string FormatCommandDisplay(string executable, IReadOnlyList<string> arguments)
    {
        static string QuoteIfNeeded(string s) =>
            s.Length == 0 || s.AsSpan().IndexOfAny(' ', '\t', '"') >= 0
                ? $"\"{s.Replace("\"", "\\\"", StringComparison.Ordinal)}\""
                : s;

        var sb = new StringBuilder(QuoteIfNeeded(executable));
        foreach (string arg in arguments)
        {
            sb.Append(' ');
            sb.Append(QuoteIfNeeded(arg));
        }

        return sb.ToString();
    }

    private static async Task<(string Text, bool Truncated)> ReadBoundedStreamAsync(Stream stream, int maxBytes)
    {
        using var ms = new MemoryStream(Math.Min(maxBytes, 16_384));
        byte[] buf = new byte[4096];
        bool truncated = false;
        while (true)
        {
            int n = await stream.ReadAsync(buf).ConfigureAwait(false);
            if (n <= 0)
                break;

            int remaining = maxBytes - (int)ms.Length;
            if (remaining > 0)
            {
                int toCopy = Math.Min(remaining, n);
                ms.Write(buf, 0, toCopy);
                if (toCopy < n)
                    truncated = true;
            }
            else
            {
                truncated = true;
            }
        }

        string text = Utf8NoBom.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        return (text, truncated);
    }

    private static async Task<(string Text, bool Truncated)> AwaitBoundedStreamSafeAsync(Task<(string Text, bool Truncated)> task)
    {
        try
        {
            return await task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
            return ("", false);
        }
    }

    private static void CleanupStagingBestEffort(string? path)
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

        _ = await StopAllActiveProcessesAsync("disposed").ConfigureAwait(false);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private sealed record ExecuteSidecarPayload(
        string Executable,
        IReadOnlyList<string> Arguments,
        string WorkingDirectory,
        int MaxBytes,
        int TimeoutMs);

    private sealed class ActiveHostProcessHandle(string journalId, Process process, IntPtr jobHandle)
    {
        private IntPtr _jobHandle = jobHandle;
        private string? _stopReason;

        public string JournalId { get; } = journalId;
        public Process Process { get; } = process;
        public TaskCompletionSource CompletionTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? StopReason => Volatile.Read(ref _stopReason);

        public void MarkStopped(string reason) =>
            Interlocked.CompareExchange(ref _stopReason, reason, null);

        public IntPtr ReleaseJobHandle() =>
            Interlocked.Exchange(ref _jobHandle, IntPtr.Zero);
    }
}
