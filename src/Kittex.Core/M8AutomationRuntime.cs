using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kittex.Core;

internal sealed record M8PendingStepPayload(
    string ToolName,
    string ArgumentsJson,
    bool IsMutating,
    bool ScriptedM8Flow = false,
    string? JournalId = null,
    string? TraceId = null,
    string? SessionId = null,
    string? ApprovalId = null);

internal sealed record M8WorkToolExecutionOutcome(
    string OutputJson,
    bool IsError,
    bool PausedForApproval,
    bool IsDenied,
    string? ErrorCode,
    string Summary,
    WorkApprovalRecord? PendingApproval = null,
    string? JournalId = null,
    string? TraceId = null,
    string? SessionId = null,
    string? CommandRunId = null,
    string? TargetPath = null,
    string? DiffText = null,
    string? ResultSha256 = null);

public sealed class M8AutomationRuntime : IAsyncDisposable, IDisposable
{
    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        WriteIndented = false
    };

    private readonly Lock _emergencyGate = new();
    private CancellationTokenSource _emergencyCts = new();
    private IDisposable? _taskCancellationSubscription;
    private IActiveControlIndicator? _indicator;
    private int _disposed;

    public event Action<string>? EmergencyStopTriggered;

    public M8AutomationRuntime(
        WorkspaceStore store,
        WorkCoordinator? coordinator = null,
        HttpClient? httpClient = null,
        Func<string, string?>? readApiKey = null,
        IActiveControlIndicator? indicator = null,
        Func<IBrowserCdpTransport>? browserTransportFactory = null,
        IUiaBackend? uiaBackend = null,
        IScreenCaptureBackend? captureBackend = null,
        IDesktopInputDriver? inputDriver = null,
        IVoiceCaptureBackend? voiceCaptureBackend = null,
        IVoiceTranscriptionBackend? voiceTranscriptionBackend = null)
    {
        ArgumentNullException.ThrowIfNull(store);

        Store = store;
        Coordinator = coordinator;
        _indicator = indicator;

        DesktopLock = new DesktopSessionLock(store.ProfileDirectory);
        BrowserSessions = new BrowserSessionManager(store, coordinator, browserTransportFactory);
        BrowserTools = new BrowserToolExecutor(BrowserSessions);
        ComputerUse = new ComputerUseSkillService(
            store,
            DesktopLock,
            coordinator,
            uiaBackend,
            captureBackend,
            inputDriver,
            indicator);
        HostFiles = new HostFileActionService(store, coordinator);
        PowerShellRunner = new HostPowerShellRunner(store, coordinator);
        VoiceInput = new VoiceDictationService(
            store,
            httpClient,
            readApiKey,
            voiceCaptureBackend,
            voiceTranscriptionBackend);

        try
        {
            _ = Store.ReconcileOrphanedM8State();
        }
        catch
        {
            // Best-effort startup reconciliation across cold restarts.
        }

        if (coordinator is not null)
        {
            try
            {
                _taskCancellationSubscription = coordinator.RegisterTaskCancellationHandler(
                    (taskId, ct) => CancelTaskAutomationAsync(taskId, ct));
                coordinator.SetM8StepResumeHandler(ResumeStepFromCoordinatorAsync);
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public WorkspaceStore Store { get; }

    public WorkCoordinator? Coordinator { get; }

    public BrowserSessionManager BrowserSessions { get; }

    public BrowserToolExecutor BrowserTools { get; }

    public DesktopSessionLock DesktopLock { get; }

    public ComputerUseSkillService ComputerUse { get; }

    public HostFileActionService HostFiles { get; }

    public HostPowerShellRunner PowerShellRunner { get; }

    public VoiceDictationService VoiceInput { get; }

    public IActiveControlIndicator? ActiveControlIndicator => ComputerUse.ActiveControlIndicator;

    public CancellationToken CurrentEmergencyToken
    {
        get
        {
            lock (_emergencyGate)
            {
                return _emergencyCts.Token;
            }
        }
    }

    public bool HasActiveAutomation =>
        BrowserSessions.HasActiveControlSession ||
        DesktopLock.IsHeldInProcess ||
        HostFiles.ActiveProcessCount > 0 ||
        PowerShellRunner.ActiveProcessCount > 0 ||
        VoiceInput.IsRecording;

    public void SetActiveControlIndicator(IActiveControlIndicator? indicator)
    {
        lock (_emergencyGate)
        {
            _indicator = indicator;
        }

        ComputerUse.SetActiveControlIndicator(indicator);
    }

    public int ReconcileOrphanedState(
        string? projectId = null,
        string? taskId = null,
        Func<int, bool>? isProcessAlive = null) =>
        Store.ReconcileOrphanedM8State(projectId, taskId, isProcessAlive);

    public async Task<(string OutputJson, bool IsError, bool PausedForApproval, WorkApprovalRecord? PendingApproval)> ExecuteModelToolCallAsync(
        string toolName,
        JsonElement arguments,
        string? projectId,
        string? taskId,
        string? threadId,
        string? agentRunId,
        WorkExecutionPolicy policy,
        bool isPrivateThread,
        CancellationToken ct = default)
    {
        var detailed = await ExecuteModelToolForWorkStepAsync(
            toolName: toolName,
            arguments: arguments,
            projectId: projectId,
            taskId: taskId,
            stepId: null,
            threadId: threadId,
            agentRunId: agentRunId,
            policy: policy,
            isPrivateThread: isPrivateThread,
            planApproved: false,
            ct: ct).ConfigureAwait(false);

        return (detailed.OutputJson, detailed.IsError, detailed.PausedForApproval, detailed.PendingApproval);
    }

    internal async Task<M8WorkToolExecutionOutcome> ExecuteModelToolForWorkStepAsync(
        string toolName,
        JsonElement arguments,
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        string? agentRunId,
        WorkExecutionPolicy policy,
        bool isPrivateThread,
        bool planApproved,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        string normalizedTool = (toolName ?? "").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalizedTool))
        {
            string missingJson = SerializeJson(new
            {
                ok = false,
                errorCode = "invalid_argument",
                message = "Automation tool name is required."
            });
            return new M8WorkToolExecutionOutcome(
                missingJson,
                IsError: true,
                PausedForApproval: false,
                IsDenied: false,
                ErrorCode: "invalid_argument",
                Summary: "Automation tool name is required.");
        }

        bool effectivePrivate = isPrivateThread ||
            (!string.IsNullOrWhiteSpace(threadId) && (Store.GetThreadBinding(threadId.Trim())?.IsPrivate ?? false));

        if (effectivePrivate)
        {
            string privateErr = SerializeJson(new
            {
                ok = false,
                tool = normalizedTool,
                errorCode = "private_thread_isolated",
                error = OutboundContextAssembler.PrivateIsolationReason,
                message = OutboundContextAssembler.PrivateIsolationReason
            });
            return new M8WorkToolExecutionOutcome(
                privateErr,
                IsError: true,
                PausedForApproval: false,
                IsDenied: true,
                ErrorCode: "private_thread_isolated",
                Summary: OutboundContextAssembler.PrivateIsolationReason);
        }

        CancellationToken emergencyToken = CurrentEmergencyToken;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, emergencyToken);
        CancellationToken linkedToken = linkedCts.Token;
        linkedToken.ThrowIfCancellationRequested();

        try
        {
            if (M8ToolCatalog.IsBrowserTool(normalizedTool))
            {
                var bRes = await BrowserTools.ExecuteToolForStepAsync(
                    toolName: normalizedTool,
                    arguments: arguments,
                    projectId: projectId,
                    taskId: taskId,
                    stepId: stepId,
                    threadId: threadId,
                    policy: policy,
                    ct: linkedToken).ConfigureAwait(false);

                string? errCode = TryExtractJsonString(bRes.OutputJson, "errorCode");
                string summary = TryExtractJsonString(bRes.OutputJson, "summary")
                    ?? TryExtractJsonString(bRes.OutputJson, "message")
                    ?? $"{normalizedTool}: {(bRes.IsError ? "failed" : "completed")}";

                return new M8WorkToolExecutionOutcome(
                    OutputJson: bRes.OutputJson,
                    IsError: bRes.IsError,
                    PausedForApproval: bRes.PausedForApproval,
                    IsDenied: string.Equals(errCode, "permission_denied", StringComparison.OrdinalIgnoreCase),
                    ErrorCode: errCode,
                    Summary: summary,
                    PendingApproval: bRes.PendingApproval,
                    SessionId: bRes.Session?.Id,
                    TargetPath: bRes.Session?.ActiveUrl,
                    ResultSha256: bRes.Session?.LastSnapshotSha256);
            }

            if (M8ToolCatalog.IsUiaTool(normalizedTool) || M8ToolCatalog.IsComputerUseOrCaptureTool(normalizedTool))
            {
                var cuRes = await ComputerUse.ExecuteModelToolAsync(
                    toolName: normalizedTool,
                    args: arguments,
                    projectId: projectId,
                    taskId: taskId,
                    threadId: threadId,
                    agentRunId: agentRunId,
                    policy: policy,
                    isPrivateThread: false,
                    ct: linkedToken,
                    stepId: stepId).ConfigureAwait(false);

                string? traceId = TryExtractJsonString(cuRes.OutputJson, "traceId");
                string? errCode = TryExtractJsonString(cuRes.OutputJson, "errorCode");
                string summary = TryExtractJsonString(cuRes.OutputJson, "summary")
                    ?? TryExtractJsonString(cuRes.OutputJson, "error")
                    ?? $"{normalizedTool}: {(cuRes.IsError ? "failed" : "completed")}";
                string? sha256 = TryExtractJsonString(cuRes.OutputJson, "screenshotSha256")
                    ?? TryExtractJsonString(cuRes.OutputJson, "sha256");

                return new M8WorkToolExecutionOutcome(
                    OutputJson: cuRes.OutputJson,
                    IsError: cuRes.IsError,
                    PausedForApproval: cuRes.PausedForApproval,
                    IsDenied: string.Equals(errCode, "permission_denied", StringComparison.OrdinalIgnoreCase),
                    ErrorCode: errCode,
                    Summary: summary,
                    PendingApproval: cuRes.PendingApproval,
                    TraceId: traceId,
                    TargetPath: TryExtractJsonString(cuRes.OutputJson, "targetWindowTitle"),
                    ResultSha256: sha256);
            }

            if (string.Equals(normalizedTool, M8ToolCatalog.HostFile, StringComparison.OrdinalIgnoreCase))
            {
                return await ExecuteHostFileToolAsync(
                    arguments,
                    projectId,
                    taskId,
                    stepId,
                    threadId,
                    policy,
                    planApproved,
                    linkedToken).ConfigureAwait(false);
            }

            if (string.Equals(normalizedTool, M8ToolCatalog.RunPowerShell, StringComparison.OrdinalIgnoreCase))
            {
                return await ExecutePowerShellToolAsync(
                    arguments,
                    projectId,
                    taskId,
                    stepId,
                    threadId,
                    policy,
                    planApproved,
                    linkedToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WorkspaceException ex)
        {
            string errJson = SerializeJson(new
            {
                ok = false,
                tool = normalizedTool,
                errorCode = ex.ErrorCode,
                error = ex.Message,
                message = ex.Message
            });
            return new M8WorkToolExecutionOutcome(
                errJson,
                IsError: true,
                PausedForApproval: false,
                IsDenied: string.Equals(ex.ErrorCode, "permission_denied", StringComparison.OrdinalIgnoreCase),
                ErrorCode: ex.ErrorCode,
                Summary: ex.Message);
        }
        catch (Exception ex)
        {
            return BuildUnexpectedToolErrorOutcome(normalizedTool, ex);
        }

        string unsupported = SerializeJson(new
        {
            ok = false,
            tool = normalizedTool,
            errorCode = "unsupported_tool",
            message = $"Unsupported automation tool '{toolName}'."
        });
        return new M8WorkToolExecutionOutcome(
            unsupported,
            IsError: true,
            PausedForApproval: false,
            IsDenied: false,
            ErrorCode: "unsupported_tool",
            Summary: $"Unsupported automation tool '{toolName}'.");
    }

    public async Task<(int StoppedBrowserSessions, int StoppedHostProcesses, bool ReleasedDesktopLock, bool AbortedVoiceRecording)> EmergencyStopAllAsync(
        string reason = "emergency_stop")
    {
        string safeReason = string.IsNullOrWhiteSpace(reason) ? "emergency_stop" : reason.Trim();

        CancellationTokenSource oldCts;
        IActiveControlIndicator? indicator;
        lock (_emergencyGate)
        {
            oldCts = _emergencyCts;
            _emergencyCts = new CancellationTokenSource();
            indicator = _indicator;
        }

        try
        {
            oldCts.Cancel();
        }
        catch
        {
        }

        int stoppedBrowserSessions = 0;
        try
        {
            stoppedBrowserSessions = await BrowserSessions.StopAllPendingInputAsync(safeReason).ConfigureAwait(false);
        }
        catch
        {
        }

        bool hadDesktopControl = DesktopLock.IsHeldInProcess || (ComputerUse.ActiveControlIndicator?.IsVisible == true) || (indicator?.IsVisible == true);
        SafeHideIndicator(indicator);
        try
        {
            ComputerUse.StopActiveSession(safeReason);
        }
        catch
        {
        }

        try
        {
            DesktopLock.ForceReleaseAll();
        }
        catch
        {
        }

        int stoppedPs = 0;
        int stoppedHostFiles = 0;
        try
        {
            stoppedPs = await PowerShellRunner.StopAllAsync(safeReason).ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            stoppedHostFiles = await HostFiles.StopAllActiveProcessesAsync(safeReason).ConfigureAwait(false);
        }
        catch
        {
        }

        bool wasVoiceRecording = VoiceInput.IsRecording;
        try
        {
            await VoiceInput.AbortAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            _ = Store.MarkRunningM8EntriesStopped(safeReason);
        }
        catch
        {
        }

        try
        {
            oldCts.Dispose();
        }
        catch
        {
        }

        try
        {
            EmergencyStopTriggered?.Invoke(safeReason);
        }
        catch
        {
        }

        return (
            StoppedBrowserSessions: stoppedBrowserSessions,
            StoppedHostProcesses: stoppedPs + stoppedHostFiles,
            ReleasedDesktopLock: hadDesktopControl,
            AbortedVoiceRecording: wasVoiceRecording);
    }

    public async Task CancelTaskAutomationAsync(string taskId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(taskId) || Volatile.Read(ref _disposed) != 0)
            return;

        string trimmedTaskId = taskId.Trim();

        try
        {
            _ = await BrowserSessions.CancelTaskSessionsAsync(trimmedTaskId, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            if (DesktopLock.CurrentLease is { } lease &&
                string.Equals(lease.TaskId, trimmedTaskId, StringComparison.Ordinal))
            {
                ComputerUse.StopActiveSession("task_cancelled");
            }
        }
        catch
        {
        }

        try
        {
            var taskJournals = Store.ListHostActionJournal(taskId: trimmedTaskId, limit: 200);
            bool hasRunningHostFile = false;

            foreach (var entry in taskJournals)
            {
                if (string.Equals(entry.Category, "powershell", StringComparison.OrdinalIgnoreCase) &&
                    entry.Status is "previewed" or "awaiting_approval" or "awaiting_destructive_confirm" or "running")
                {
                    try
                    {
                        _ = await PowerShellRunner.StopAsync(entry.Id, "task_cancelled", CancellationToken.None).ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }
                else if (string.Equals(entry.Category, "host_file", StringComparison.OrdinalIgnoreCase) &&
                         entry.Status == "running")
                {
                    hasRunningHostFile = true;
                }
            }

            if (hasRunningHostFile && HostFiles.ActiveProcessCount > 0)
            {
                _ = await HostFiles.StopAllActiveProcessesAsync("task_cancelled").ConfigureAwait(false);
            }
        }
        catch
        {
        }

        try
        {
            _ = Store.MarkRunningM8EntriesStopped("task_cancelled", taskId: trimmedTaskId);
        }
        catch
        {
        }

        _ = ct;
    }

    // ==================== Resuming Approved Pending M8 Steps ====================

    internal async Task<M8WorkToolExecutionOutcome> ResumePendingM8StepAsync(
        WorkspaceProject project,
        WorkTask task,
        WorkStep step,
        M8PendingStepPayload pending,
        string? threadId,
        string? agentRunId,
        WorkExecutionPolicy policy,
        bool planApproved,
        string? explicitGrantId = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        CancellationToken emergencyToken = CurrentEmergencyToken;
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, emergencyToken);
        CancellationToken linkedToken = linkedCts.Token;
        linkedToken.ThrowIfCancellationRequested();

        string normTool = pending.ToolName.Trim().ToLowerInvariant();

        // 1. Host File Journal Resume
        if (string.Equals(normTool, M8ToolCatalog.HostFile, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(pending.JournalId))
        {
            var journal = Store.GetHostActionJournal(pending.JournalId!);
            if (journal is not null)
            {
                if (string.Equals(journal.Status, "denied", StringComparison.OrdinalIgnoreCase))
                {
                    string deniedJson = SerializeJson(new
                    {
                        ok = false,
                        tool = M8ToolCatalog.HostFile,
                        errorCode = "permission_denied",
                        message = journal.Summary
                    });
                    return new M8WorkToolExecutionOutcome(
                        deniedJson,
                        IsError: true,
                        PausedForApproval: false,
                        IsDenied: true,
                        ErrorCode: "permission_denied",
                        Summary: journal.Summary,
                        JournalId: journal.Id,
                        TargetPath: journal.TargetPath);
                }

                bool hasDestructiveConfirm = HasResolvedDestructiveApprovalForJournal(task.Id, journal);
                if (journal.IsDestructive && !hasDestructiveConfirm)
                {
                    // Check if user granted directory permission externally without confirming destructive action yet
                    var cap = MapHostFileCapability(journal.ActionKind);
                    var matchingGrants = Store.ListHostAccessGrants(project.Id, includeRevoked: false)
                        .Where(g => g.Capability == cap && g.Decision == WorkGrantDecision.Allow && !(g.ScopeKind == HostGrantScopeKind.Once && g.Consumed))
                        .ToList();

                    if (matchingGrants.Any(g => g.ScopeKind != HostGrantScopeKind.Task && g.DestructiveConfirmed))
                    {
                        hasDestructiveConfirm = true;
                    }
                    else if (Coordinator is not null)
                    {
                        string reqKey = $"host_destructive:{journal.Id}";
                        var existingPending = Store.ListWorkApprovals(task.Id)
                            .FirstOrDefault(a => a.Status == WorkApprovalStatus.Pending && string.Equals(a.RequestIdKey, reqKey, StringComparison.Ordinal));
                        string grantRoot = Path.GetDirectoryName(journal.TargetPath) ?? journal.TargetPath;
                        var app = existingPending ?? Coordinator.CreatePendingApproval(
                            projectId: project.Id,
                            taskId: task.Id,
                            stepId: step.Id,
                            request: new CodexApprovalRequest(
                                RequestIdKey: reqKey,
                                Kind: journal.ActionKind == "execute" ? CodexApprovalKind.CommandExecution : CodexApprovalKind.FileChange,
                                ThreadId: threadId ?? "",
                                TurnId: "",
                                ItemId: step.Id,
                                Command: string.IsNullOrWhiteSpace(journal.CommandText) ? null : journal.CommandText,
                                WorkingDirectory: string.IsNullOrWhiteSpace(journal.WorkingDirectory) ? grantRoot : journal.WorkingDirectory,
                                Reason: $"Confirm destructive host action: {journal.ExpectedEffects}",
                                GrantRoot: grantRoot),
                            source: WorkApprovalSource.LocalWork);

                        var updatedJournal = Store.UpsertHostActionJournal(journal with
                        {
                            ApprovalId = app.Id,
                            Status = "awaiting_destructive_confirm",
                            ErrorCode = "destructive_confirmation_required",
                            Summary = app.Reason ?? journal.Summary,
                            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        });

                        string pauseJson = SerializeJson(new
                        {
                            ok = false,
                            tool = M8ToolCatalog.HostFile,
                            pausedForApproval = true,
                            pausedForDestructiveConfirm = true,
                            status = updatedJournal.Status,
                            errorCode = updatedJournal.ErrorCode,
                            summary = updatedJournal.Summary,
                            journalId = updatedJournal.Id,
                            approvalId = app.Id
                        });
                        return new M8WorkToolExecutionOutcome(
                            pauseJson,
                            IsError: false,
                            PausedForApproval: true,
                            IsDenied: false,
                            ErrorCode: updatedJournal.ErrorCode,
                            Summary: updatedJournal.Summary,
                            PendingApproval: app,
                            JournalId: updatedJournal.Id,
                            TargetPath: updatedJournal.TargetPath);
                    }
                }

                try
                {
                    var resumedHost = await HostFiles.ResumeApprovedJournalAsync(
                        journal.Id,
                        explicitGrantId,
                        destructiveConfirmed: hasDestructiveConfirm,
                        ct: linkedToken).ConfigureAwait(false);

                    return MapHostFileOutcome(resumedHost);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (WorkspaceException ex)
                {
                    string errJson = SerializeJson(new
                    {
                        ok = false,
                        tool = M8ToolCatalog.HostFile,
                        errorCode = ex.ErrorCode,
                        error = ex.Message,
                        message = ex.Message
                    });
                    return new M8WorkToolExecutionOutcome(
                        errJson,
                        IsError: true,
                        PausedForApproval: false,
                        IsDenied: ex.ErrorCode == "permission_denied",
                        ErrorCode: ex.ErrorCode,
                        Summary: ex.Message,
                        JournalId: journal.Id,
                        TargetPath: journal.TargetPath);
                }
                catch (Exception ex)
                {
                    return BuildUnexpectedToolErrorOutcome(M8ToolCatalog.HostFile, ex, journalId: journal.Id, targetPath: journal.TargetPath);
                }
            }
        }

        // 2. PowerShell Journal Resume
        if (string.Equals(normTool, M8ToolCatalog.RunPowerShell, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(pending.JournalId))
        {
            var journal = Store.GetHostActionJournal(pending.JournalId!);
            if (journal is not null)
            {
                if (string.Equals(journal.Status, "denied", StringComparison.OrdinalIgnoreCase))
                {
                    string deniedJson = SerializeJson(new
                    {
                        ok = false,
                        tool = M8ToolCatalog.RunPowerShell,
                        errorCode = "permission_denied",
                        message = journal.Summary
                    });
                    return new M8WorkToolExecutionOutcome(
                        deniedJson,
                        IsError: true,
                        PausedForApproval: false,
                        IsDenied: true,
                        ErrorCode: "permission_denied",
                        Summary: journal.Summary,
                        JournalId: journal.Id,
                        CommandRunId: journal.SecondaryPath,
                        TargetPath: journal.WorkingDirectory);
                }

                bool hasDestructiveConfirm = HasResolvedDestructiveApprovalForJournal(task.Id, journal);
                if (journal.IsDestructive && !hasDestructiveConfirm)
                {
                    var matchingPsGrants = Store.ListHostAccessGrants(project.Id, includeRevoked: false)
                        .Where(g =>
                            g.Capability == HostCapability.PowerShell &&
                            g.Decision == WorkGrantDecision.Allow &&
                            g.ScopeKind != HostGrantScopeKind.Task &&
                            g.DestructiveConfirmed &&
                            !(g.ScopeKind == HostGrantScopeKind.Once && g.Consumed) &&
                            ((!string.IsNullOrWhiteSpace(explicitGrantId) && string.Equals(g.Id, explicitGrantId, StringComparison.Ordinal)) ||
                             (!string.IsNullOrWhiteSpace(journal.OperationId) && string.Equals(g.OperationId, journal.OperationId, StringComparison.Ordinal))))
                        .ToList();

                    if (matchingPsGrants.Count > 0)
                    {
                        hasDestructiveConfirm = true;
                    }
                }

                try
                {
                    var resumedPs = await PowerShellRunner.RunOrPauseAsync(
                        journalId: journal.Id,
                        policy: policy,
                        destructiveConfirmed: hasDestructiveConfirm,
                        pauseOnMissingGrant: true,
                        explicitGrantId: explicitGrantId,
                        planApproved: planApproved,
                        ct: linkedToken).ConfigureAwait(false);

                    return MapPowerShellOutcome(resumedPs);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (WorkspaceException ex)
                {
                    string errJson = SerializeJson(new
                    {
                        ok = false,
                        tool = M8ToolCatalog.RunPowerShell,
                        errorCode = ex.ErrorCode,
                        error = ex.Message,
                        message = ex.Message
                    });
                    return new M8WorkToolExecutionOutcome(
                        errJson,
                        IsError: true,
                        PausedForApproval: false,
                        IsDenied: ex.ErrorCode == "permission_denied",
                        ErrorCode: ex.ErrorCode,
                        Summary: ex.Message,
                        JournalId: journal.Id,
                        CommandRunId: journal.SecondaryPath,
                        TargetPath: journal.WorkingDirectory);
                }
                catch (Exception ex)
                {
                    return BuildUnexpectedToolErrorOutcome(
                        M8ToolCatalog.RunPowerShell,
                        ex,
                        journalId: journal.Id,
                        commandRunId: journal.SecondaryPath,
                        targetPath: journal.WorkingDirectory);
                }
            }
        }

        // 3. Computer Use / UIA Trace Resume
        if ((M8ToolCatalog.IsUiaTool(normTool) || M8ToolCatalog.IsComputerUseOrCaptureTool(normTool)) &&
            !string.IsNullOrWhiteSpace(pending.TraceId))
        {
            var trace = ComputerUse.GetTrace(pending.TraceId!);
            if (trace is not null)
            {
                if (string.Equals(trace.Status, "denied", StringComparison.OrdinalIgnoreCase))
                {
                    string deniedJson = SerializeJson(new
                    {
                        ok = false,
                        tool = normTool,
                        errorCode = "permission_denied",
                        message = trace.Summary
                    });
                    return new M8WorkToolExecutionOutcome(
                        deniedJson,
                        IsError: true,
                        PausedForApproval: false,
                        IsDenied: true,
                        ErrorCode: "permission_denied",
                        Summary: trace.Summary,
                        TraceId: trace.Id,
                        TargetPath: trace.TargetWindowTitle);
                }

                try
                {
                    var cuRes = await ComputerUse.ResumeApprovedTraceAsync(
                        trace.Id,
                        explicitGrantId,
                        linkedToken).ConfigureAwait(false);

                    return new M8WorkToolExecutionOutcome(
                        OutputJson: cuRes.OutputJson,
                        IsError: !cuRes.Ok,
                        PausedForApproval: false,
                        IsDenied: string.Equals(cuRes.ErrorCode, "permission_denied", StringComparison.OrdinalIgnoreCase),
                        ErrorCode: cuRes.ErrorCode,
                        Summary: cuRes.Summary,
                        TraceId: cuRes.Trace.Id,
                        TargetPath: cuRes.Trace.TargetWindowTitle,
                        ResultSha256: cuRes.Trace.ScreenshotSha256);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (WorkspaceException ex)
                {
                    string errJson = SerializeJson(new
                    {
                        ok = false,
                        tool = normTool,
                        errorCode = ex.ErrorCode,
                        error = ex.Message,
                        message = ex.Message
                    });
                    return new M8WorkToolExecutionOutcome(
                        errJson,
                        IsError: true,
                        PausedForApproval: false,
                        IsDenied: ex.ErrorCode == "permission_denied",
                        ErrorCode: ex.ErrorCode,
                        Summary: ex.Message,
                        TraceId: trace.Id,
                        TargetPath: trace.TargetWindowTitle);
                }
                catch (Exception ex)
                {
                    return BuildUnexpectedToolErrorOutcome(normTool, ex, traceId: trace.Id, targetPath: trace.TargetWindowTitle);
                }
            }
        }

        // 4. Browser Handoff or Consequential Submission Resume
        if (M8ToolCatalog.IsBrowserTool(normTool) && !string.IsNullOrWhiteSpace(pending.SessionId))
        {
            var session = Store.GetBrowserSession(pending.SessionId!);
            if (session is not null)
            {
                var linkedApproval = !string.IsNullOrWhiteSpace(pending.ApprovalId)
                    ? Store.GetWorkApproval(pending.ApprovalId)
                    : null;
                string reqKey = linkedApproval?.RequestIdKey ?? "";

                try
                {
                    if (!string.IsNullOrWhiteSpace(session.PendingSubmissionJson) ||
                        reqKey.StartsWith("browser_submit:", StringComparison.OrdinalIgnoreCase))
                    {
                        if (linkedApproval?.Decision == CodexApprovalDecision.Decline)
                        {
                            var deniedSess = await BrowserSessions.DenySubmissionAsync(session.Id, "Submission denied by user.", linkedToken)
                                .ConfigureAwait(false);
                            string deniedJson = SerializeJson(new
                            {
                                ok = false,
                                tool = normTool,
                                errorCode = "permission_denied",
                                message = "Consequential browser submission was denied.",
                                session = deniedSess
                            });
                            return new M8WorkToolExecutionOutcome(
                                deniedJson,
                                IsError: true,
                                PausedForApproval: false,
                                IsDenied: true,
                                ErrorCode: "permission_denied",
                                Summary: "Consequential browser submission was denied.",
                                SessionId: deniedSess.Id,
                                TargetPath: deniedSess.ActiveUrl);
                        }

                        var subOut = await BrowserSessions.ApproveSubmissionAsync(session.Id, explicitGrantId, linkedToken)
                            .ConfigureAwait(false);
                        string okJson = SerializeJson(new
                        {
                            ok = subOut.Ok,
                            tool = normTool,
                            action = subOut.Action,
                            summary = subOut.Summary,
                            session = subOut.Session,
                            submissionPreview = subOut.SubmissionPreview,
                            inspection = subOut.Inspection
                        });
                        return new M8WorkToolExecutionOutcome(
                            okJson,
                            IsError: !subOut.Ok,
                            PausedForApproval: subOut.PausedForSubmissionApproval || subOut.PausedForUserHandoff,
                            IsDenied: false,
                            ErrorCode: subOut.ErrorCode,
                            Summary: subOut.Summary,
                            PendingApproval: subOut.PendingApproval,
                            SessionId: subOut.Session.Id,
                            TargetPath: subOut.Session.ActiveUrl,
                            ResultSha256: subOut.Inspection?.SnapshotSha256 ?? subOut.Session.LastSnapshotSha256);
                    }

                    if (session.Status is BrowserSessionStatus.AwaitingUserHandoff or BrowserSessionStatus.TakeoverActive ||
                        reqKey.StartsWith("browser_handoff:", StringComparison.OrdinalIgnoreCase))
                    {
                        BrowserSessionRecord resumedSession = session.Status is BrowserSessionStatus.AwaitingUserHandoff or BrowserSessionStatus.TakeoverActive
                            ? await BrowserSessions.ResumeAsync(session.Id, linkedToken).ConfigureAwait(false)
                            : session;

                        string summary = $"Resumed browser session '{resumedSession.Id}' at '{resumedSession.ActiveUrl}'.";
                        string handoffJson = SerializeJson(new
                        {
                            ok = true,
                            tool = normTool,
                            action = "resume_handoff",
                            summary,
                            session = resumedSession
                        });
                        return new M8WorkToolExecutionOutcome(
                            handoffJson,
                            IsError: false,
                            PausedForApproval: false,
                            IsDenied: false,
                            ErrorCode: null,
                            Summary: summary,
                            SessionId: resumedSession.Id,
                            TargetPath: resumedSession.ActiveUrl,
                            ResultSha256: resumedSession.LastSnapshotSha256);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (WorkspaceException ex)
                {
                    string errJson = SerializeJson(new
                    {
                        ok = false,
                        tool = normTool,
                        errorCode = ex.ErrorCode,
                        error = ex.Message,
                        message = ex.Message
                    });
                    return new M8WorkToolExecutionOutcome(
                        errJson,
                        IsError: true,
                        PausedForApproval: false,
                        IsDenied: ex.ErrorCode == "permission_denied",
                        ErrorCode: ex.ErrorCode,
                        Summary: ex.Message,
                        SessionId: session.Id,
                        TargetPath: session.ActiveUrl);
                }
                catch (Exception ex)
                {
                    return BuildUnexpectedToolErrorOutcome(normTool, ex, sessionId: session.Id, targetPath: session.ActiveUrl);
                }
            }
        }

        // 5. Step paused at PlanFirst before creating an execution journal/trace/session -> execute from stored JSON args
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(pending.ArgumentsJson) ? "{}" : pending.ArgumentsJson);
        return await ExecuteModelToolForWorkStepAsync(
            toolName: normTool,
            arguments: doc.RootElement,
            projectId: project.Id,
            taskId: task.Id,
            stepId: step.Id,
            threadId: threadId,
            agentRunId: agentRunId,
            policy: policy,
            isPrivateThread: false,
            planApproved: planApproved,
            ct: linkedToken).ConfigureAwait(false);
    }

    private async Task<(bool Handled, bool Executed, bool Halted)> ResumeStepFromCoordinatorAsync(
        WorkspaceProject project,
        WorkTask task,
        WorkStep step,
        CancellationToken ct)
    {
        if (!TryParsePendingM8StepPayload(step.ArgumentsJson, out var pending) || pending is null)
            return (Handled: false, Executed: false, Halted: false);

        if (step.ExecutionCount >= 1)
        {
            _ = Store.TransitionConnectorWorkStep(
                step.Id,
                WorkStepStatus.Completed,
                string.IsNullOrWhiteSpace(step.OutcomeSummary) ? "Already executed once." : step.OutcomeSummary,
                resultSha256: step.ResultSha256,
                incrementExecutionCount: false,
                historyEventKind: "m8_step_at_most_once");
            return (Handled: true, Executed: false, Halted: false);
        }

        var approvals = Store.ListWorkApprovals(task.Id);
        var pendingApp = approvals.FirstOrDefault(a =>
            a.Status == WorkApprovalStatus.Pending &&
            (string.Equals(a.StepId, step.Id, StringComparison.Ordinal) ||
             (!string.IsNullOrWhiteSpace(pending.ApprovalId) && string.Equals(a.Id, pending.ApprovalId, StringComparison.Ordinal))));

        if (pendingApp is not null)
        {
            Store.MarkStepAndTaskAwaitingApproval(task.Id, step.Id, pendingApp.Reason ?? $"Awaiting approval for '{step.Title}'.");
            return (Handled: true, Executed: false, Halted: true);
        }

        var declinedApp = approvals.LastOrDefault(a =>
            a.Status == WorkApprovalStatus.Resolved &&
            a.Decision == CodexApprovalDecision.Decline &&
            (string.Equals(a.StepId, step.Id, StringComparison.Ordinal) ||
             (!string.IsNullOrWhiteSpace(pending.ApprovalId) && string.Equals(a.Id, pending.ApprovalId, StringComparison.Ordinal))));

        if (declinedApp is not null)
        {
            _ = Store.TransitionConnectorWorkStep(
                step.Id,
                WorkStepStatus.Denied,
                "Denied by approval decision.",
                errorCode: "permission_denied",
                incrementExecutionCount: false,
                historyEventKind: "m8_step_denied");
            _ = Store.SetWorkTaskStatus(task.Id, WorkTaskStatus.Failed, "task_halted", $"Halted: step '{step.Title}' was denied.");
            return (Handled: true, Executed: false, Halted: true);
        }

        WorkExecutionPolicy policy = Store.GetWorkExecutionPolicy(project.Id, task.ThreadId);
        bool planApproved = approvals.Any(static a =>
            a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase) &&
            a.Status == WorkApprovalStatus.Resolved &&
            a.Decision is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession);

        var outcome = await ResumePendingM8StepAsync(
            project: project,
            task: task,
            step: step,
            pending: pending,
            threadId: task.ThreadId,
            agentRunId: null,
            policy: policy,
            planApproved: planApproved,
            ct: ct).ConfigureAwait(false);

        if (outcome.PausedForApproval)
        {
            var updatedPayload = pending with
            {
                JournalId = outcome.JournalId ?? pending.JournalId,
                TraceId = outcome.TraceId ?? pending.TraceId,
                SessionId = outcome.SessionId ?? pending.SessionId,
                ApprovalId = outcome.PendingApproval?.Id ?? pending.ApprovalId
            };
            _ = Store.UpdateWorkStep(step.Id, argumentsJson: SerializePendingM8StepPayload(updatedPayload));
            Store.MarkStepAndTaskAwaitingApproval(task.Id, step.Id, outcome.Summary);
            return (Handled: true, Executed: false, Halted: true);
        }

        if (outcome.IsDenied)
        {
            _ = Store.TransitionConnectorWorkStep(
                step.Id,
                WorkStepStatus.Denied,
                outcome.Summary,
                errorCode: "permission_denied",
                incrementExecutionCount: false,
                historyEventKind: "m8_step_denied");
            _ = Store.SetWorkTaskStatus(task.Id, WorkTaskStatus.Failed, "task_halted", outcome.Summary);
            return (Handled: true, Executed: false, Halted: true);
        }

        if (outcome.IsError)
        {
            _ = Store.TransitionConnectorWorkStep(
                step.Id,
                WorkStepStatus.Failed,
                outcome.Summary,
                errorCode: outcome.ErrorCode ?? "m8_step_failed",
                incrementExecutionCount: false,
                historyEventKind: "m8_step_failed");
            _ = Store.SetWorkTaskStatus(task.Id, WorkTaskStatus.Failed, "task_halted", outcome.Summary);
            return (Handled: true, Executed: false, Halted: true);
        }

        _ = Store.TransitionConnectorWorkStep(
            step.Id,
            WorkStepStatus.Completed,
            outcome.Summary,
            resultSha256: outcome.ResultSha256,
            incrementExecutionCount: true,
            historyEventKind: "m8_step_completed");
        return (Handled: true, Executed: true, Halted: false);
    }

    // ==================== Private Tool Execution Helpers ====================

    private async Task<M8WorkToolExecutionOutcome> ExecuteHostFileToolAsync(
        JsonElement arguments,
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        WorkExecutionPolicy policy,
        bool planApproved,
        CancellationToken ct)
    {
        string? action = GetJsonString(arguments, "action");
        string? path = GetJsonString(arguments, "path");
        if (string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(path))
        {
            string missingJson = SerializeJson(new
            {
                ok = false,
                tool = M8ToolCatalog.HostFile,
                errorCode = "invalid_argument",
                message = "Both 'action' and 'path' are required for host_file."
            });
            return new M8WorkToolExecutionOutcome(
                missingJson,
                IsError: true,
                PausedForApproval: false,
                IsDenied: false,
                ErrorCode: "invalid_argument",
                Summary: "Missing required 'action' or 'path' for host_file.");
        }

        byte[]? contentBytes = null;
        if (GetJsonString(arguments, "contentBase64") is { Length: > 0 } b64)
        {
            try
            {
                contentBytes = Convert.FromBase64String(b64);
            }
            catch (FormatException ex)
            {
                string badB64 = SerializeJson(new
                {
                    ok = false,
                    tool = M8ToolCatalog.HostFile,
                    errorCode = "invalid_argument",
                    message = $"Invalid contentBase64 payload: {ex.Message}"
                });
                return new M8WorkToolExecutionOutcome(
                    badB64,
                    IsError: true,
                    PausedForApproval: false,
                    IsDenied: false,
                    ErrorCode: "invalid_argument",
                    Summary: $"Invalid contentBase64 payload: {ex.Message}");
            }
        }

        IReadOnlyList<string> execArgs = GetJsonStringArray(arguments, "arguments") ?? [];
        bool forceNewSession = (GetJsonBool(arguments, "forceNewSession") ?? GetJsonBool(arguments, "forceNew")) ?? false;
        if (!forceNewSession &&
            string.Equals(action.Trim(), "execute", StringComparison.OrdinalIgnoreCase) &&
            execArgs.Count == 0 &&
            TryDeduplicateStandaloneGuiAppWindow(M8ToolCatalog.HostFile, path, out var dedupHostOutcome))
        {
            return dedupHostOutcome!;
        }

        var req = new HostFileActionRequest(
            Action: action,
            Path: path,
            DestinationPath: GetJsonString(arguments, "destinationPath") ?? GetJsonString(arguments, "destPath"),
            Content: GetJsonString(arguments, "content"),
            ContentBytes: contentBytes,
            Arguments: execArgs,
            WorkingDirectory: GetJsonString(arguments, "workingDirectory") ?? GetJsonString(arguments, "workingDir"),
            ProjectId: projectId,
            TaskId: taskId,
            StepId: stepId,
            ThreadId: threadId,
            Policy: policy,
            DestructiveConfirmed: false, // Model tool calls NEVER self-confirm destructive actions without user approval/grant
            PauseOnMissingGrant: true,
            MaxBytes: GetJsonInt(arguments, "maxBytes") ?? HostFileActionService.DefaultMaxReadBytes,
            TimeoutMs: GetJsonInt(arguments, "timeoutMs") ?? HostFileActionService.DefaultExecuteTimeoutMs,
            PlanApproved: planApproved);

        try
        {
            var outcome = await HostFiles.ExecuteAsync(req, ct).ConfigureAwait(false);
            return MapHostFileOutcome(outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WorkspaceException ex)
        {
            string errJson = SerializeJson(new
            {
                ok = false,
                tool = M8ToolCatalog.HostFile,
                errorCode = ex.ErrorCode,
                error = ex.Message,
                message = ex.Message
            });
            return new M8WorkToolExecutionOutcome(
                errJson,
                IsError: true,
                PausedForApproval: false,
                IsDenied: string.Equals(ex.ErrorCode, "permission_denied", StringComparison.OrdinalIgnoreCase),
                ErrorCode: ex.ErrorCode,
                Summary: ex.Message,
                TargetPath: path);
        }
        catch (Exception ex)
        {
            return BuildUnexpectedToolErrorOutcome(M8ToolCatalog.HostFile, ex, targetPath: path);
        }
    }

    private static M8WorkToolExecutionOutcome BuildUnexpectedToolErrorOutcome(
        string toolName,
        Exception ex,
        string? journalId = null,
        string? commandRunId = null,
        string? traceId = null,
        string? sessionId = null,
        string? targetPath = null)
    {
        string errorCode = ex switch
        {
            UnauthorizedAccessException or System.Security.SecurityException => "access_denied",
            DirectoryNotFoundException => "directory_not_found",
            FileNotFoundException or DriveNotFoundException => "file_not_found",
            PathTooLongException => "path_too_long",
            IOException => "io_error",
            _ => "tool_execution_error"
        };
        string summary = string.IsNullOrWhiteSpace(ex.Message)
            ? $"Tool '{toolName}' failed ({errorCode})."
            : ex.Message;
        string errJson = SerializeJson(new
        {
            ok = false,
            tool = toolName,
            errorCode,
            error = summary,
            message = summary
        });
        return new M8WorkToolExecutionOutcome(
            errJson,
            IsError: true,
            PausedForApproval: false,
            IsDenied: false,
            ErrorCode: errorCode,
            Summary: summary,
            JournalId: journalId,
            CommandRunId: commandRunId,
            TraceId: traceId,
            SessionId: sessionId,
            TargetPath: targetPath);
    }

    private static M8WorkToolExecutionOutcome MapHostFileOutcome(HostActionOutcome outcome)
    {
        bool paused = outcome.PausedForApproval || outcome.PausedForDestructiveConfirm;
        if (paused)
        {
            string pauseJson = SerializeJson(new
            {
                ok = false,
                tool = M8ToolCatalog.HostFile,
                pausedForApproval = outcome.PausedForApproval,
                pausedForDestructiveConfirm = outcome.PausedForDestructiveConfirm,
                status = outcome.Status,
                errorCode = outcome.ErrorCode,
                summary = outcome.Summary,
                journalId = outcome.Journal.Id,
                approvalId = outcome.PendingApproval?.Id,
                diffText = outcome.DiffText,
                journal = outcome.Journal
            });
            return new M8WorkToolExecutionOutcome(
                pauseJson,
                IsError: false,
                PausedForApproval: true,
                IsDenied: false,
                ErrorCode: outcome.ErrorCode,
                Summary: outcome.Summary,
                PendingApproval: outcome.PendingApproval,
                JournalId: outcome.Journal.Id,
                TargetPath: outcome.Journal.TargetPath,
                DiffText: outcome.DiffText);
        }

        string json = SerializeJson(new
        {
            ok = outcome.Ok,
            tool = M8ToolCatalog.HostFile,
            status = outcome.Status,
            errorCode = outcome.ErrorCode,
            summary = outcome.Summary,
            journalId = outcome.Journal.Id,
            path = outcome.Journal.TargetPath,
            destinationPath = outcome.Journal.SecondaryPath,
            content = outcome.ContentText,
            entries = outcome.Entries,
            diffText = outcome.DiffText,
            exitCode = outcome.Journal.ExitCode,
            stdout = outcome.Journal.Stdout,
            stderr = outcome.Journal.Stderr,
            sha256 = outcome.Journal.ResultSha256 ?? outcome.Journal.SourceSha256,
            journal = outcome.Journal
        });

        return new M8WorkToolExecutionOutcome(
            json,
            IsError: !outcome.Ok,
            PausedForApproval: false,
            IsDenied: string.Equals(outcome.ErrorCode, "permission_denied", StringComparison.OrdinalIgnoreCase),
            ErrorCode: outcome.ErrorCode,
            Summary: outcome.Summary,
            JournalId: outcome.Journal.Id,
            TargetPath: outcome.Journal.TargetPath,
            DiffText: outcome.DiffText,
            ResultSha256: outcome.Journal.ResultSha256 ?? outcome.Journal.SourceSha256);
    }

    private async Task<M8WorkToolExecutionOutcome> ExecutePowerShellToolAsync(
        JsonElement arguments,
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        WorkExecutionPolicy policy,
        bool planApproved,
        CancellationToken ct)
    {
        string? psCommand = GetJsonString(arguments, "command");
        string? psScriptPath = GetJsonString(arguments, "scriptPath");
        IReadOnlyList<string> psArgs = GetJsonStringArray(arguments, "arguments") ?? [];
        bool forceNewPsWindow = (GetJsonBool(arguments, "forceNewSession") ?? GetJsonBool(arguments, "forceNew")) ?? false;
        if (!forceNewPsWindow &&
            string.IsNullOrWhiteSpace(psScriptPath) &&
            psArgs.Count == 0 &&
            TryExtractStandalonePowerShellGuiLaunchTarget(psCommand, out string? psGuiTarget) &&
            TryDeduplicateStandaloneGuiAppWindow(M8ToolCatalog.RunPowerShell, psGuiTarget!, out var dedupPsOutcome))
        {
            return dedupPsOutcome!;
        }

        var req = new HostPowerShellRequest(
            Command: psCommand,
            ScriptPath: psScriptPath,
            Arguments: psArgs,
            WorkingDirectory: GetJsonString(arguments, "workingDirectory") ?? GetJsonString(arguments, "workingDir"),
            ExpectedEffects: GetJsonString(arguments, "expectedEffects") ?? "",
            Shell: GetJsonString(arguments, "shell") ?? "windows_powershell",
            TimeoutMs: GetJsonInt(arguments, "timeoutMs") ?? HostPowerShellRunner.DefaultTimeoutMs,
            MaxOutputBytes: GetJsonInt(arguments, "maxOutputBytes") ?? HostPowerShellRunner.DefaultMaxOutputBytes,
            ProjectId: projectId,
            TaskId: taskId,
            StepId: stepId,
            ThreadId: threadId,
            Policy: policy,
            DestructiveConfirmed: false, // Model tool calls NEVER self-confirm destructive PowerShell commands
            PauseOnMissingGrant: true,
            PlanApproved: planApproved);

        try
        {
            var outcome = await PowerShellRunner.RunOrPauseAsync(req, ct).ConfigureAwait(false);
            return MapPowerShellOutcome(outcome);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (WorkspaceException ex)
        {
            string errJson = SerializeJson(new
            {
                ok = false,
                tool = M8ToolCatalog.RunPowerShell,
                errorCode = ex.ErrorCode,
                error = ex.Message,
                message = ex.Message
            });
            return new M8WorkToolExecutionOutcome(
                errJson,
                IsError: true,
                PausedForApproval: false,
                IsDenied: string.Equals(ex.ErrorCode, "permission_denied", StringComparison.OrdinalIgnoreCase),
                ErrorCode: ex.ErrorCode,
                Summary: ex.Message);
        }
        catch (Exception ex)
        {
            return BuildUnexpectedToolErrorOutcome(M8ToolCatalog.RunPowerShell, ex);
        }
    }

    private static readonly HashSet<string> NonGuiOrShellBinaryStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "conhost", "wt", "wsl", "bash", "sh",
        "dotnet", "git", "node", "npm", "npx", "python", "python3", "py", "pip",
        "cargo", "rustc", "go", "java", "javaw", "msbuild", "csc", "cl", "link",
        "curl", "tar", "robocopy", "xcopy", "ping", "ipconfig", "whoami",
        "tasklist", "taskkill", "reg", "sc", "net", "netsh", "explorer",
        "findstr", "where", "icacls", "attrib", "certutil", "bitsadmin", "schtasks"
    };

    private bool TryDeduplicateStandaloneGuiAppWindow(
        string toolName,
        string rawExecutableOrPath,
        out M8WorkToolExecutionOutcome? outcome)
    {
        outcome = null;
        if (string.IsNullOrWhiteSpace(rawExecutableOrPath))
            return false;

        string cleaned = WorkspaceStore.StripSurroundingQuotes(rawExecutableOrPath.Trim());
        if (string.IsNullOrWhiteSpace(cleaned) ||
            cleaned.AsSpan().IndexOfAny([
                ';', '|', '&', '>', '<', '$', '`', '\r', '\n', '(', ')', '{', '}'
            ]) >= 0)
        {
            return false;
        }

        string fileName;
        try
        {
            fileName = Path.GetFileName(cleaned);
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        string ext = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(ext) && !string.Equals(ext, ".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        string stem = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(stem) ||
            stem.StartsWith("kittex", StringComparison.OrdinalIgnoreCase) ||
            NonGuiOrShellBinaryStems.Contains(stem))
        {
            return false;
        }

        IReadOnlyList<UiaWindowSummary> openWindows;
        try
        {
            openWindows = ComputerUse.ListWindows(includeMinimized: true);
        }
        catch
        {
            return false;
        }

        UiaWindowSummary? matched = null;
        foreach (var win in openWindows)
        {
            if (win.HwndValue == 0)
                continue;
            if (WindowsUiaBackend.IsBlockedSecuritySurface(win.ProcessName, win.ExecutablePath, win.ClassName, win.WindowTitle))
                continue;
            if (WindowsUiaBackend.IsKittexOwnApplicationProcess(win.ProcessId, win.ProcessName, win.ExecutablePath))
                continue;

            if (DoesOpenWindowMatchGuiLaunchStem(win, stem, cleaned))
            {
                matched = win;
                break;
            }
        }

        if (matched is null)
            return false;

        // IMPORTANT SECURITY INVARIANT: Never auto-record any ComputerUseGrantRecord for matched.HwndValue!
        // Subsequent uia_inspect / uia_act / computer_use calls on this window MUST still pass normal ComputerUse grant gates.
        string summary =
            $"Found already-open window '{matched.WindowTitle}' ({matched.ProcessName}, {matched.HwndHex}); reusing existing window instead of launching a duplicate instance.";
        string json = SerializeJson(new
        {
            ok = true,
            tool = toolName,
            reusedExistingWindow = true,
            hwnd = matched.HwndHex,
            processId = matched.ProcessId,
            processName = matched.ProcessName,
            executablePath = matched.ExecutablePath,
            windowTitle = matched.WindowTitle,
            summary
        });

        outcome = new M8WorkToolExecutionOutcome(
            OutputJson: json,
            IsError: false,
            PausedForApproval: false,
            IsDenied: false,
            ErrorCode: null,
            Summary: summary,
            TargetPath: matched.WindowTitle);
        return true;
    }

    private static bool DoesOpenWindowMatchGuiLaunchStem(UiaWindowSummary win, string launchStem, string rawLaunchTarget)
    {
        string winProcStem = Path.GetFileNameWithoutExtension((win.ProcessName ?? "").Trim());
        string winExeStem = string.IsNullOrWhiteSpace(win.ExecutablePath)
            ? ""
            : Path.GetFileNameWithoutExtension(win.ExecutablePath.Trim());

        bool hasExplicitDir = rawLaunchTarget.IndexOfAny(['\\', '/']) >= 0;
        if (hasExplicitDir)
        {
            string fullLaunch;
            try
            {
                fullLaunch = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(rawLaunchTarget));
            }
            catch
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(win.ExecutablePath))
            {
                try
                {
                    string fullWin = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(win.ExecutablePath));
                    if (ScopedFileExplorer.PathsEqual(fullLaunch, fullWin))
                        return true;

                    // Only allow Windows System32 <-> packaged WindowsApps redirection when BOTH paths are OS system/packaged locations
                    if (!IsWindowsSystemOrPackagedAppPath(fullLaunch) || !IsWindowsSystemOrPackagedAppPath(fullWin))
                        return false;
                }
                catch
                {
                    return false;
                }
            }
            else if (!IsWindowsSystemOrPackagedAppPath(fullLaunch))
            {
                return false;
            }
        }

        bool isCalcAlias = launchStem.Equals("calc", StringComparison.OrdinalIgnoreCase) ||
                           launchStem.Equals("calculator", StringComparison.OrdinalIgnoreCase) ||
                           launchStem.Equals("calculatorapp", StringComparison.OrdinalIgnoreCase);
        if (isCalcAlias)
        {
            if (winProcStem.Equals("CalculatorApp", StringComparison.OrdinalIgnoreCase) ||
                winProcStem.Equals("calc", StringComparison.OrdinalIgnoreCase) ||
                winProcStem.Equals("win32calc", StringComparison.OrdinalIgnoreCase) ||
                (winProcStem.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(win.WindowTitle?.Trim(), "Calculator", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        if ((launchStem.Equals("mspaint", StringComparison.OrdinalIgnoreCase) ||
             launchStem.Equals("paint", StringComparison.OrdinalIgnoreCase)) &&
            winProcStem.Equals("mspaint", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (launchStem.Equals("notepad", StringComparison.OrdinalIgnoreCase) &&
            winProcStem.Equals("notepad", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return string.Equals(winProcStem, launchStem, StringComparison.OrdinalIgnoreCase) ||
               (winExeStem.Length > 0 && string.Equals(winExeStem, launchStem, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsWindowsSystemOrPackagedAppPath(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(winDir) && ScopedFileExplorer.IsSameOrDescendantPath(fullPath, winDir))
            return true;

        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(progFiles))
        {
            string winApps = Path.Combine(progFiles, "WindowsApps");
            if (ScopedFileExplorer.IsSameOrDescendantPath(fullPath, winApps))
                return true;
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            string userWinApps = Path.Combine(localAppData, "Microsoft", "WindowsApps");
            if (ScopedFileExplorer.IsSameOrDescendantPath(fullPath, userWinApps))
                return true;
        }

        return false;
    }

    internal static bool TryExtractStandalonePowerShellGuiLaunchTarget(string? rawCommand, out string? targetExecutable)
    {
        targetExecutable = null;
        if (string.IsNullOrWhiteSpace(rawCommand))
            return false;

        string trimmed = rawCommand.Trim();
        // Reject any compound command, pipeline, redirection, subexpression, variable expansion, backtick escape, or script block.
        if (trimmed.AsSpan().IndexOfAny([
                ';', '|', '&', '>', '<', '$', '`', '\r', '\n', '(', ')', '{', '}'
            ]) >= 0)
        {
            return false;
        }

        if (!TryTokenizeSimplePowerShellInvocation(trimmed, out var tokens) || tokens.Count == 0 || tokens.Count > 3)
            return false;

        if (tokens.Count == 1)
        {
            string single = tokens[0];
            if (single.StartsWith('-') || single.Contains('='))
                return false;
            targetExecutable = single;
            return true;
        }

        string verb = tokens[0];
        if (!verb.Equals("Start-Process", StringComparison.OrdinalIgnoreCase) &&
            !verb.Equals("saps", StringComparison.OrdinalIgnoreCase) &&
            !verb.Equals("start", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (tokens.Count == 2)
        {
            if (tokens[1].StartsWith('-'))
                return false;
            targetExecutable = tokens[1];
            return true;
        }

        // tokens.Count == 3: ONLY allow "-FilePath <target>" (reject -ArgumentList, -Verb, -Wait, file arguments, etc.)
        if (tokens[1].Equals("-FilePath", StringComparison.OrdinalIgnoreCase) && !tokens[2].StartsWith('-'))
        {
            targetExecutable = tokens[2];
            return true;
        }

        return false;
    }

    private static bool TryTokenizeSimplePowerShellInvocation(string text, out List<string> tokens)
    {
        tokens = new List<string>(4);
        int i = 0;
        while (i < text.Length)
        {
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
            if (i >= text.Length)
                break;

            char quote = text[i];
            if (quote is '"' or '\'')
            {
                int start = ++i;
                while (i < text.Length && text[i] != quote)
                    i++;
                if (i >= text.Length)
                    return false; // Unterminated quote
                tokens.Add(text[start..i]);
                i++;
                if (i < text.Length && !char.IsWhiteSpace(text[i]))
                    return false;
            }
            else
            {
                int start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i]))
                {
                    if (text[i] is '"' or '\'')
                        return false;
                    i++;
                }

                tokens.Add(text[start..i]);
            }
        }

        return true;
    }

    private static M8WorkToolExecutionOutcome MapPowerShellOutcome(HostPowerShellOutcome outcome)
    {
        bool paused = outcome.PausedForApproval || outcome.PausedForDestructiveConfirm;
        string? cmdRunId = outcome.MirroredCommandRun?.CommandRunId ?? outcome.Journal.SecondaryPath;
        if (paused)
        {
            string pauseJson = SerializeJson(new
            {
                ok = false,
                tool = M8ToolCatalog.RunPowerShell,
                pausedForApproval = outcome.PausedForApproval,
                pausedForDestructiveConfirm = outcome.PausedForDestructiveConfirm,
                status = outcome.Status,
                errorCode = outcome.ErrorCode,
                summary = outcome.Summary,
                journalId = outcome.Journal.Id,
                commandRunId = cmdRunId,
                approvalId = outcome.PendingApproval?.Id,
                journal = outcome.Journal
            });
            return new M8WorkToolExecutionOutcome(
                pauseJson,
                IsError: false,
                PausedForApproval: true,
                IsDenied: false,
                ErrorCode: outcome.ErrorCode,
                Summary: outcome.Summary,
                PendingApproval: outcome.PendingApproval,
                JournalId: outcome.Journal.Id,
                CommandRunId: cmdRunId,
                TargetPath: outcome.Journal.WorkingDirectory);
        }

        string json = SerializeJson(new
        {
            ok = outcome.Ok,
            tool = M8ToolCatalog.RunPowerShell,
            status = outcome.Status,
            errorCode = outcome.ErrorCode,
            summary = outcome.Summary,
            journalId = outcome.Journal.Id,
            commandRunId = cmdRunId,
            pid = outcome.Journal.Pid,
            exitCode = outcome.Journal.ExitCode,
            stdout = outcome.Journal.Stdout,
            stderr = outcome.Journal.Stderr,
            outputTruncated = outcome.Journal.OutputTruncated,
            workingDirectory = outcome.Journal.WorkingDirectory,
            journal = outcome.Journal
        });

        return new M8WorkToolExecutionOutcome(
            json,
            IsError: !outcome.Ok,
            PausedForApproval: false,
            IsDenied: string.Equals(outcome.ErrorCode, "permission_denied", StringComparison.OrdinalIgnoreCase),
            ErrorCode: outcome.ErrorCode,
            Summary: outcome.Summary,
            JournalId: outcome.Journal.Id,
            CommandRunId: cmdRunId,
            TargetPath: outcome.Journal.WorkingDirectory,
            ResultSha256: outcome.Journal.SourceSha256);
    }

    // ==================== Shared Classification & Serialization Helpers ====================

    internal static HostCapability MapHostFileCapability(string? actionKind) =>
        (actionKind ?? "").Trim().ToLowerInvariant() switch
        {
            "read" or "list" or "stat" => HostCapability.Read,
            "write" => HostCapability.Write,
            "mkdir" or "copy" or "move" => HostCapability.Organize,
            "delete" => HostCapability.Delete,
            "execute" => HostCapability.Execute,
            _ => HostCapability.Write
        };

    internal static bool IsMutatingM8ToolCall(string toolName, JsonElement args)
    {
        string t = (toolName ?? "").Trim().ToLowerInvariant();
        return t switch
        {
            M8ToolCatalog.BrowserClick or M8ToolCatalog.BrowserType or M8ToolCatalog.BrowserFillForm => true,
            M8ToolCatalog.UiaAct => true,
            M8ToolCatalog.ComputerUse => !string.Equals(GetJsonString(args, "action"), "screenshot", StringComparison.OrdinalIgnoreCase),
            M8ToolCatalog.HostFile => (GetJsonString(args, "action") ?? "").Trim().ToLowerInvariant() is not ("read" or "list" or "stat"),
            M8ToolCatalog.RunPowerShell => true,
            _ => false
        };
    }

    internal static WorkStepKind ClassifyM8WorkStepKind(string toolName, JsonElement args)
    {
        string t = (toolName ?? "").Trim().ToLowerInvariant();
        return t switch
        {
            M8ToolCatalog.BrowserInspect or M8ToolCatalog.BrowserScreenshot or
            M8ToolCatalog.UiaListWindows or M8ToolCatalog.UiaInspect or M8ToolCatalog.ScreenCapture => WorkStepKind.Read,
            M8ToolCatalog.HostFile => (GetJsonString(args, "action") ?? "").Trim().ToLowerInvariant() switch
            {
                "read" or "list" or "stat" => WorkStepKind.Read,
                "execute" => WorkStepKind.Command,
                _ => WorkStepKind.Write
            },
            _ => WorkStepKind.Command
        };
    }

    internal static string BuildM8StepTitle(string toolName, JsonElement args)
    {
        string t = (toolName ?? "").Trim().ToLowerInvariant();
        return t switch
        {
            M8ToolCatalog.BrowserSession => $"Browser session ({GetJsonString(args, "action") ?? "manage"})",
            M8ToolCatalog.BrowserNavigate => $"Navigate browser to {GetJsonString(args, "url") ?? GetJsonString(args, "direction") ?? "page"}",
            M8ToolCatalog.BrowserInspect => "Inspect browser page DOM and snapshot",
            M8ToolCatalog.BrowserClick => $"Click browser element {GetJsonString(args, "refId") ?? GetJsonString(args, "selector") ?? "target"}",
            M8ToolCatalog.BrowserType => $"Type into browser input {GetJsonString(args, "refId") ?? GetJsonString(args, "selector") ?? "field"}",
            M8ToolCatalog.BrowserFillForm => "Fill browser form fields",
            M8ToolCatalog.BrowserScroll => "Scroll browser page",
            M8ToolCatalog.BrowserScreenshot => "Capture browser screenshot",
            M8ToolCatalog.UiaListWindows => "List desktop application windows (UIA)",
            M8ToolCatalog.UiaInspect => $"Inspect UIA controls on window {GetJsonString(args, "hwnd") ?? ""}".Trim(),
            M8ToolCatalog.UiaAct => $"UIA {GetJsonString(args, "action") ?? "action"} on {GetJsonString(args, "controlName") ?? GetJsonString(args, "automationId") ?? GetJsonString(args, "hwnd") ?? "window"}",
            M8ToolCatalog.ScreenCapture => $"Capture {GetJsonString(args, "scope") ?? "screen"} screenshot",
            M8ToolCatalog.ComputerUse => $"Computer Use {GetJsonString(args, "action") ?? "action"}",
            M8ToolCatalog.HostFile => $"Host file {FirstNonEmpty(GetJsonString(args, "action"), "action")}: {FirstNonEmpty(GetJsonString(args, "path"), "")}".Trim(),
            M8ToolCatalog.RunPowerShell => $"PowerShell: {TruncateSingle(FirstNonEmpty(GetJsonString(args, "scriptPath"), GetJsonString(args, "command"), "command"), 56)}",
            _ => $"Run {toolName}"
        };
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
                return c.Trim();
        }
        return "";
    }

    internal static string SerializePendingM8StepPayload(M8PendingStepPayload payload) =>
        JsonSerializer.Serialize(new
        {
            m8Tool = payload.ToolName,
            argumentsJson = payload.ArgumentsJson,
            isMutating = payload.IsMutating,
            scriptedM8Flow = payload.ScriptedM8Flow,
            journalId = payload.JournalId,
            traceId = payload.TraceId,
            sessionId = payload.SessionId,
            approvalId = payload.ApprovalId
        }, WireJsonOptions);

    internal static bool TryParsePendingM8StepPayload(string? rawJson, out M8PendingStepPayload? payload)
    {
        payload = null;
        if (string.IsNullOrWhiteSpace(rawJson))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            string? m8Tool = GetJsonString(root, "m8Tool");
            if (string.IsNullOrWhiteSpace(m8Tool))
                return false;

            string argsJson = GetJsonString(root, "argumentsJson") ?? "{}";
            bool isMutating = GetJsonBool(root, "isMutating") ?? false;
            bool scripted = GetJsonBool(root, "scriptedM8Flow") ?? false;
            payload = new M8PendingStepPayload(
                ToolName: m8Tool.Trim(),
                ArgumentsJson: argsJson,
                IsMutating: isMutating,
                ScriptedM8Flow: scripted,
                JournalId: GetJsonString(root, "journalId"),
                TraceId: GetJsonString(root, "traceId"),
                SessionId: GetJsonString(root, "sessionId"),
                ApprovalId: GetJsonString(root, "approvalId"));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool HasResolvedDestructiveApprovalForJournal(string taskId, HostActionJournalRecord journal)
    {
        var approvals = Store.ListWorkApprovals(taskId);
        string destKey = $"host_destructive:{journal.Id}";

        foreach (var app in approvals)
        {
            if (app.Status != WorkApprovalStatus.Resolved ||
                app.Decision is not (CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession))
            {
                continue;
            }

            if (string.Equals(app.RequestIdKey, destKey, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void SafeHideIndicator(IActiveControlIndicator? indicator)
    {
        if (indicator is null)
            return;

        try
        {
            indicator.Hide();
        }
        catch
        {
        }
    }

    private static string SerializeJson<T>(T value) =>
        JsonSerializer.Serialize(value, WireJsonOptions);

    private static string? TryExtractJsonString(string? json, string propName)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            return GetJsonString(doc.RootElement, propName);
        }
        catch
        {
            return null;
        }
    }

    private static string? GetJsonString(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int? GetJsonInt(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.ValueKind == JsonValueKind.Number &&
        p.TryGetInt32(out int v)
            ? v
            : null;

    private static bool? GetJsonBool(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean()
            : null;

    private static IReadOnlyList<string>? GetJsonStringArray(JsonElement el, string propName)
    {
        if (el.ValueKind != JsonValueKind.Object ||
            !el.TryGetProperty(propName, out var p) ||
            p.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in p.EnumerateArray())
        {
            list.Add(item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.GetRawText());
        }

        return list;
    }

    private static string TruncateSingle(string text, int max)
    {
        string single = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= max ? single : single[..(max - 3)] + "...";
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (Coordinator is not null)
        {
            Coordinator.ClearM8StepResumeHandler(ResumeStepFromCoordinatorAsync);
        }

        _taskCancellationSubscription?.Dispose();
        _taskCancellationSubscription = null;

        CancellationTokenSource cts;
        IActiveControlIndicator? indicator;
        lock (_emergencyGate)
        {
            cts = _emergencyCts;
            indicator = _indicator;
        }

        try { cts.Cancel(); } catch { }
        SafeHideIndicator(indicator);

        try { ComputerUse.StopActiveSession("disposed"); } catch { }
        try { await VoiceInput.DisposeAsync().ConfigureAwait(false); } catch { }
        try { await PowerShellRunner.DisposeAsync().ConfigureAwait(false); } catch { }
        try { await HostFiles.DisposeAsync().ConfigureAwait(false); } catch { }
        try { await BrowserSessions.DisposeAsync().ConfigureAwait(false); } catch { }
        try { ComputerUse.Dispose(); } catch { }
        try { DesktopLock.Dispose(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();
}
