using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kittex.Core;

public sealed record ComputerUseActionRequest(
    string Action,
    long? Hwnd = null,
    int? X = null,
    int? Y = null,
    int? EndX = null,
    int? EndY = null,
    int DeltaX = 0,
    int DeltaY = 0,
    string Button = "left",
    string? Text = null,
    string? Key = null,
    double? DpiScale = null,
    int Steps = 10,
    bool CaptureScreenshot = true,
    bool ActivateWindow = true,
    string? SessionOwnerId = null,
    string? ProjectId = null,
    string? TaskId = null,
    string? StepId = null,
    string? ThreadId = null,
    string? AgentRunId = null,
    string? OperationId = null,
    WorkExecutionPolicy Policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
    bool PauseOnMissingGrant = true,
    string? ExplicitGrantId = null);

public sealed record UiaInspectionOutcome(
    bool Ok,
    bool PausedForApproval,
    string Status,
    string? ErrorCode,
    string Summary,
    UiaWindowSummary Window,
    UiaControlNode? RootControl,
    ComputerUseTraceRecord Trace,
    WorkApprovalRecord? PendingApproval = null);

public sealed record UiaSkillActionOutcome(
    bool Ok,
    bool PausedForApproval,
    string Status,
    string? ErrorCode,
    string Summary,
    UiaWindowSummary Window,
    UiaActionOutcome? ActionResult,
    ComputerUseTraceRecord Trace,
    WorkApprovalRecord? PendingApproval = null);

public sealed record ScreenCaptureSkillOutcome(
    bool Ok,
    bool PausedForApproval,
    string Status,
    string? ErrorCode,
    string Summary,
    ScreenCaptureResult? Capture,
    ComputerUseTraceRecord Trace,
    WorkApprovalRecord? PendingApproval = null);

public sealed record ComputerUseActionOutcome(
    bool Ok,
    bool PausedForApproval,
    bool PausedForFocusOrIntervention,
    string Status,
    string? ErrorCode,
    string Summary,
    ComputerUseTraceRecord Trace,
    DesktopCoordMapping? Coordinates = null,
    DesktopCoordMapping? EndCoordinates = null,
    ScreenCaptureResult? Screenshot = null,
    WorkApprovalRecord? PendingApproval = null);

public sealed record ComputerUseResumeOutcome(
    bool Ok,
    string Kind,
    string Status,
    string? ErrorCode,
    string Summary,
    ComputerUseTraceRecord Trace,
    string OutputJson);

public sealed class ComputerUseSkillService : IDisposable
{
    private const long SessionContinuityMaxAgeMs = 10_000;

    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly WorkspaceStore _store;
    private readonly DesktopSessionLock _desktopLock;
    private readonly WorkCoordinator? _coordinator;
    private readonly IUiaBackend _uiaBackend;
    private readonly bool _ownsUiaBackend;
    private readonly IScreenCaptureBackend _captureBackend;
    private readonly IDesktopInputDriver _inputDriver;

    private readonly Lock _stateGate = new();
    private readonly ConcurrentDictionary<long, byte> _allowedSelfTestWindows = new();
    private readonly ConcurrentDictionary<string, SessionContinuitySnapshot> _sessionContinuity = new(StringComparer.Ordinal);
    private IActiveControlIndicator? _indicator;
    private CancellationTokenSource? _activeSessionCts;
    private string? _activeRunningTraceId;
    private int _pendingServiceInterventionFlag;
    private int _disposed;

    public ComputerUseSkillService(
        WorkspaceStore store,
        DesktopSessionLock desktopLock,
        WorkCoordinator? coordinator = null,
        IUiaBackend? uiaBackend = null,
        IScreenCaptureBackend? captureBackend = null,
        IDesktopInputDriver? inputDriver = null,
        IActiveControlIndicator? indicator = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(desktopLock);

        _store = store;
        _desktopLock = desktopLock;
        _coordinator = coordinator;
        _indicator = indicator;

        if (uiaBackend is null)
        {
            _uiaBackend = new WindowsUiaBackend(IsAllowedSelfTestWindowInternal);
            _ownsUiaBackend = true;
        }
        else
        {
            _uiaBackend = uiaBackend;
            _ownsUiaBackend = false;
        }

        if (captureBackend is not null && inputDriver is not null)
        {
            _captureBackend = captureBackend;
            _inputDriver = inputDriver;
        }
        else
        {
            var defaultDesktopBackend = new WindowsDesktopAndCaptureBackend();
            _captureBackend = captureBackend ?? defaultDesktopBackend;
            _inputDriver = inputDriver ?? defaultDesktopBackend;
        }
    }

    public WorkspaceStore Store => _store;

    public DesktopSessionLock DesktopLock => _desktopLock;

    public WorkCoordinator? Coordinator => _coordinator;

    public IUiaBackend UiaBackend => _uiaBackend;

    public IScreenCaptureBackend CaptureBackend => _captureBackend;

    public IDesktopInputDriver InputDriver => _inputDriver;

    public IActiveControlIndicator? ActiveControlIndicator
    {
        get
        {
            lock (_stateGate)
            {
                return _indicator;
            }
        }
    }

    public void SetActiveControlIndicator(IActiveControlIndicator? indicator)
    {
        lock (_stateGate)
        {
            _indicator = indicator;
        }
    }

    public void RegisterAllowedSelfTestWindow(nint hwnd)
    {
        if (hwnd == 0)
            return;

        _allowedSelfTestWindows[(long)hwnd] = 1;
        WindowsUiaBackend.RegisterGlobalAllowedSelfTestWindow(hwnd);
    }

    public void UnregisterAllowedSelfTestWindow(nint hwnd)
    {
        if (hwnd == 0)
            return;

        _allowedSelfTestWindows.TryRemove((long)hwnd, out _);
        WindowsUiaBackend.UnregisterGlobalAllowedSelfTestWindow(hwnd);
    }

    public bool IsAllowedSelfTestWindow(nint hwnd) =>
        hwnd != 0 && IsAllowedSelfTestWindowInternal((long)hwnd);

    public void ResetSessionContinuity()
    {
        Interlocked.Exchange(ref _pendingServiceInterventionFlag, 0);
        _sessionContinuity.Clear();
        if (_inputDriver is WindowsDesktopAndCaptureBackend winBackend)
        {
            winBackend.ResetSynthesizedBaseline();
        }
    }

    public void NotifyExternalUserIntervention(int cursorDeltaPx = 48)
    {
        Interlocked.Exchange(ref _pendingServiceInterventionFlag, 1);
        if (_inputDriver is WindowsDesktopAndCaptureBackend winBackend)
        {
            winBackend.RecordExternalUserInterventionSignal(cursorDeltaPx);
        }
    }

    public void StopActiveSession(string reason = "emergency_stop")
    {
        Interlocked.Exchange(ref _pendingServiceInterventionFlag, 0);
        if (_inputDriver is WindowsDesktopAndCaptureBackend winBackend)
        {
            winBackend.ClearExternalUserInterventionSignal();
        }
        string safeReason = string.IsNullOrWhiteSpace(reason) ? "emergency_stop" : reason.Trim();
        CancellationTokenSource? ctsToCancel;
        string? runningTraceId;
        IActiveControlIndicator? indicator;

        lock (_stateGate)
        {
            ctsToCancel = _activeSessionCts;
            _activeSessionCts = null;
            runningTraceId = _activeRunningTraceId;
            _activeRunningTraceId = null;
            indicator = _indicator;
        }

        if (ctsToCancel is not null)
        {
            try { ctsToCancel.Cancel(); } catch { }
        }

        SafeHideIndicator(indicator);
        _desktopLock.ForceReleaseAll();
        _sessionContinuity.Clear();

        if (!string.IsNullOrWhiteSpace(runningTraceId))
        {
            try
            {
                if (GetTrace(runningTraceId) is { Status: "running" } trace)
                {
                    _ = _store.UpsertComputerUseTrace(trace with
                    {
                        IndicatorVisible = false,
                        Status = "stopped",
                        ErrorCode = safeReason,
                        Summary = $"Stopped active desktop control session ({safeReason})."
                    });
                }
            }
            catch
            {
            }
        }
    }

    // ==================== 1. Window Discovery (`uia_list_windows`) ====================

    public IReadOnlyList<UiaWindowSummary> ListWindows(
        bool includeMinimized = false,
        string? processFilter = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var windows = _uiaBackend.ListTopLevelWindows(includeMinimized);
        if (string.IsNullOrWhiteSpace(processFilter))
            return windows;

        string filter = processFilter.Trim();
        return windows
            .Where(w =>
                w.ProcessName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                w.WindowTitle.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                w.ExecutablePath.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(w.HwndHex, filter, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // ==================== 2. UIA Tree Inspection (`uia_inspect`) ====================

    public Task<UiaInspectionOutcome> InspectWindowAsync(
        long hwnd,
        int maxDepth = 4,
        int maxNodes = 120,
        string? projectId = null,
        string? taskId = null,
        string? stepId = null,
        string? threadId = null,
        string? agentRunId = null,
        string? operationId = null,
        WorkExecutionPolicy policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
        bool pauseOnMissingGrant = true,
        string? explicitGrantId = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        if (hwnd == 0)
            throw new WorkspaceValidationException("invalid_argument", "Window handle (hwnd) is required.");

        string? normProjectId = NormalizeNullable(projectId);
        string? normTaskId = NormalizeNullable(taskId);
        string? normStepId = NormalizeNullable(stepId);
        string? normThreadId = NormalizeNullable(threadId);
        string? normAgentRunId = NormalizeNullable(agentRunId);
        string opId = NormalizeNullable(operationId) ?? $"op_{Guid.NewGuid():N}";
        string traceId = $"cut_{Guid.NewGuid():N}";

        var window = RequireWindowSummary(hwnd);
        EnforceSecuritySurfaceGuardOrThrow(
            window,
            traceId,
            "uia_inspect",
            LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
            normProjectId,
            normTaskId,
            normThreadId,
            normAgentRunId);

        int clampedDepth = Math.Clamp(maxDepth, 1, 12);
        int clampedNodes = Math.Clamp(maxNodes, 1, 1000);

        string detailsJson = SerializeStoredTracePayload(new StoredTracePayload(
            Kind: "uia_inspect",
            OperationId: opId,
            StepId: normStepId,
            ExecutablePath: window.ExecutablePath,
            ProcessId: window.ProcessId,
            Hwnd: hwnd,
            MaxDepth: clampedDepth,
            MaxNodes: clampedNodes));

        var grantEval = CheckOrPauseForWindowGrant(
            traceId: traceId,
            actionKind: "uia_inspect",
            hierarchyTier: LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
            window: window,
            projectId: normProjectId,
            taskId: normTaskId,
            stepId: normStepId,
            threadId: normThreadId,
            agentRunId: normAgentRunId,
            operationId: opId,
            policy: policy,
            pauseOnMissingGrant: pauseOnMissingGrant,
            explicitGrantId: explicitGrantId,
            detailsJson: detailsJson,
            approvalReason: $"Allow Kittex to inspect UI controls in '{FormatWindowDisplayLabel(window)}' ({window.ProcessName})?");

        if (grantEval.PausedTrace is not null)
        {
            return Task.FromResult(new UiaInspectionOutcome(
                Ok: false,
                PausedForApproval: true,
                Status: "awaiting_approval",
                ErrorCode: "approval_required",
                Summary: grantEval.PausedTrace.Summary,
                Window: window,
                RootControl: null,
                Trace: grantEval.PausedTrace,
                PendingApproval: grantEval.PendingApproval));
        }

        var rootNode = _uiaBackend.InspectWindowTree(hwnd, clampedDepth, clampedNodes);
        int totalControls = CountTreeNodes(rootNode);
        string summary = $"Inspected {totalControls} control(s) in '{FormatWindowDisplayLabel(window)}' ({window.ProcessName}).";

        var completedTrace = _store.UpsertComputerUseTrace(new ComputerUseTraceRecord(
            Id: traceId,
            ProjectId: normProjectId,
            TaskId: grantEval.EnsuredTaskId ?? normTaskId,
            ThreadId: normThreadId,
            AgentRunId: normAgentRunId,
            ActionKind: "uia_inspect",
            HierarchyTier: LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
            TargetProcessName: window.ProcessName,
            TargetWindowTitle: window.WindowTitle,
            TargetHwndHex: window.HwndHex,
            LogicalX: null,
            LogicalY: null,
            PhysicalX: null,
            PhysicalY: null,
            DpiScale: window.DpiScale,
            ControlName: rootNode.Name,
            ControlType: rootNode.ControlType,
            AutomationId: rootNode.AutomationId,
            ScreenshotPngRelPath: null,
            ScreenshotSha256: null,
            IndicatorVisible: false,
            Status: "completed",
            ErrorCode: null,
            Summary: summary,
            DetailsJson: detailsJson,
            CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        return Task.FromResult(new UiaInspectionOutcome(
            Ok: true,
            PausedForApproval: false,
            Status: "completed",
            ErrorCode: null,
            Summary: summary,
            Window: window,
            RootControl: rootNode,
            Trace: completedTrace));
    }

    // ==================== 3. UIA Semantic Control Action (`uia_act`) ====================

    public Task<UiaSkillActionOutcome> ExecuteUiaActionAsync(
        long hwnd,
        string action,
        string? automationId = null,
        string? controlName = null,
        string? controlType = null,
        string? valueText = null,
        string? sessionOwnerId = null,
        string? projectId = null,
        string? taskId = null,
        string? stepId = null,
        string? threadId = null,
        string? agentRunId = null,
        string? operationId = null,
        WorkExecutionPolicy policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
        bool pauseOnMissingGrant = true,
        string? explicitGrantId = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();
        if (hwnd == 0)
            throw new WorkspaceValidationException("invalid_argument", "Window handle (hwnd) is required.");

        string normalizedAction = NormalizeUiaActionName(action);
        string? normProjectId = NormalizeNullable(projectId);
        string? normTaskId = NormalizeNullable(taskId);
        string? normStepId = NormalizeNullable(stepId);
        string? normThreadId = NormalizeNullable(threadId);
        string? normAgentRunId = NormalizeNullable(agentRunId);
        string opId = NormalizeNullable(operationId) ?? $"op_{Guid.NewGuid():N}";
        string traceId = $"cut_{Guid.NewGuid():N}";

        var window = RequireWindowSummary(hwnd);
        EnforceSelfControlGuardOrThrow(
            window,
            traceId,
            $"uia_{normalizedAction}",
            LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
            normProjectId,
            normTaskId,
            normThreadId,
            normAgentRunId);
        EnforceSecuritySurfaceGuardOrThrow(
            window,
            traceId,
            $"uia_{normalizedAction}",
            LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
            normProjectId,
            normTaskId,
            normThreadId,
            normAgentRunId);

        string detailsJson = SerializeStoredTracePayload(new StoredTracePayload(
            Kind: "uia_act",
            OperationId: opId,
            StepId: normStepId,
            ExecutablePath: window.ExecutablePath,
            ProcessId: window.ProcessId,
            Hwnd: hwnd,
            UiaAction: normalizedAction,
            AutomationId: automationId,
            ControlName: controlName,
            ControlType: controlType,
            ValueText: valueText,
            SessionOwnerId: sessionOwnerId));

        string targetCtrlLabel = !string.IsNullOrWhiteSpace(controlName)
            ? controlName.Trim()
            : (!string.IsNullOrWhiteSpace(automationId) ? automationId.Trim() : (controlType ?? "control"));

        var grantEval = CheckOrPauseForWindowGrant(
            traceId: traceId,
            actionKind: $"uia_{normalizedAction}",
            hierarchyTier: LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
            window: window,
            projectId: normProjectId,
            taskId: normTaskId,
            stepId: normStepId,
            threadId: normThreadId,
            agentRunId: normAgentRunId,
            operationId: opId,
            policy: policy,
            pauseOnMissingGrant: pauseOnMissingGrant,
            explicitGrantId: explicitGrantId,
            detailsJson: detailsJson,
            approvalReason: $"Allow Kittex to perform UIA '{normalizedAction}' on '{targetCtrlLabel}' in '{FormatWindowDisplayLabel(window)}' ({window.ProcessName})?");

        if (grantEval.PausedTrace is not null)
        {
            return Task.FromResult(new UiaSkillActionOutcome(
                Ok: false,
                PausedForApproval: true,
                Status: "awaiting_approval",
                ErrorCode: "approval_required",
                Summary: grantEval.PausedTrace.Summary,
                Window: window,
                ActionResult: null,
                Trace: grantEval.PausedTrace,
                PendingApproval: grantEval.PendingApproval));
        }

        string effectiveOwner = ResolveSessionOwnerId(sessionOwnerId, normAgentRunId, grantEval.EnsuredTaskId ?? normTaskId, normThreadId, normProjectId);
        using var lease = _desktopLock.Acquire(effectiveOwner, normProjectId, grantEval.EnsuredTaskId ?? normTaskId, normThreadId, normAgentRunId);

        var indicator = ActiveControlIndicator;
        bool indicatorShown = TryShowIndicatorForWindow(indicator, window, $"Kittex UIA · {window.ProcessName}");
        long createdUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        _ = _store.UpsertComputerUseTrace(new ComputerUseTraceRecord(
            Id: traceId,
            ProjectId: normProjectId,
            TaskId: grantEval.EnsuredTaskId ?? normTaskId,
            ThreadId: normThreadId,
            AgentRunId: normAgentRunId,
            ActionKind: $"uia_{normalizedAction}",
            HierarchyTier: LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
            TargetProcessName: window.ProcessName,
            TargetWindowTitle: window.WindowTitle,
            TargetHwndHex: window.HwndHex,
            LogicalX: null,
            LogicalY: null,
            PhysicalX: null,
            PhysicalY: null,
            DpiScale: window.DpiScale,
            ControlName: controlName ?? "",
            ControlType: controlType ?? "",
            AutomationId: automationId ?? "",
            ScreenshotPngRelPath: null,
            ScreenshotSha256: null,
            IndicatorVisible: indicatorShown,
            Status: "running",
            ErrorCode: null,
            Summary: $"Executing UIA '{normalizedAction}' on '{FormatWindowDisplayLabel(window)}'.",
            DetailsJson: detailsJson,
            CreatedUtc: createdUtc));

        SetActiveRunningTrace(traceId, null);
        try
        {
            UiaActionOutcome outcome = _uiaBackend.ExecuteControlAction(
                hwnd,
                normalizedAction,
                automationId,
                controlName,
                controlType,
                valueText);

            if (outcome.ErrorCode is "blocked_security_surface" or "blocked_self_control")
            {
                _ = _store.UpsertComputerUseTrace(new ComputerUseTraceRecord(
                    Id: traceId,
                    ProjectId: normProjectId,
                    TaskId: grantEval.EnsuredTaskId ?? normTaskId,
                    ThreadId: normThreadId,
                    AgentRunId: normAgentRunId,
                    ActionKind: $"uia_{normalizedAction}",
                    HierarchyTier: LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
                    TargetProcessName: window.ProcessName,
                    TargetWindowTitle: window.WindowTitle,
                    TargetHwndHex: window.HwndHex,
                    LogicalX: null,
                    LogicalY: null,
                    PhysicalX: null,
                    PhysicalY: null,
                    DpiScale: window.DpiScale,
                    ControlName: outcome.ControlName,
                    ControlType: outcome.ControlType,
                    AutomationId: outcome.AutomationId,
                    ScreenshotPngRelPath: null,
                    ScreenshotSha256: null,
                    IndicatorVisible: false,
                    Status: "denied",
                    ErrorCode: outcome.ErrorCode,
                    Summary: outcome.Summary,
                    DetailsJson: detailsJson,
                    CreatedUtc: createdUtc));

                throw new WorkspaceValidationException(outcome.ErrorCode, outcome.Summary);
            }

            string finalStatus = outcome.Ok ? "completed" : "failed";
            var savedTrace = _store.UpsertComputerUseTrace(new ComputerUseTraceRecord(
                Id: traceId,
                ProjectId: normProjectId,
                TaskId: grantEval.EnsuredTaskId ?? normTaskId,
                ThreadId: normThreadId,
                AgentRunId: normAgentRunId,
                ActionKind: $"uia_{normalizedAction}",
                HierarchyTier: LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
                TargetProcessName: window.ProcessName,
                TargetWindowTitle: window.WindowTitle,
                TargetHwndHex: window.HwndHex,
                LogicalX: null,
                LogicalY: null,
                PhysicalX: outcome.Bounds is { } b ? (int)Math.Round(b.X + b.Width / 2.0) : null,
                PhysicalY: outcome.Bounds is { } b2 ? (int)Math.Round(b2.Y + b2.Height / 2.0) : null,
                DpiScale: window.DpiScale,
                ControlName: outcome.ControlName,
                ControlType: outcome.ControlType,
                AutomationId: outcome.AutomationId,
                ScreenshotPngRelPath: null,
                ScreenshotSha256: null,
                IndicatorVisible: indicatorShown,
                Status: finalStatus,
                ErrorCode: outcome.ErrorCode,
                Summary: outcome.Summary,
                DetailsJson: detailsJson,
                CreatedUtc: createdUtc));

            return Task.FromResult(new UiaSkillActionOutcome(
                Ok: outcome.Ok,
                PausedForApproval: false,
                Status: finalStatus,
                ErrorCode: outcome.ErrorCode,
                Summary: outcome.Summary,
                Window: window,
                ActionResult: outcome,
                Trace: savedTrace));
        }
        finally
        {
            ClearActiveRunningTrace(traceId);
            SafeHideIndicator(indicator);
        }
    }

    // ==================== 4. Window & Display Screen Capture (`screen_capture`) ====================

    public Task<ScreenCaptureSkillOutcome> CaptureScreenAsync(
        string scope = "window",
        long? hwnd = null,
        int displayIndex = 0,
        ArtifactRect? highlightRect = null,
        (int X, int Y)? highlightPoint = null,
        string? projectId = null,
        string? taskId = null,
        string? stepId = null,
        string? threadId = null,
        string? agentRunId = null,
        string? operationId = null,
        bool requireGrant = false,
        bool pauseOnMissingGrant = true,
        string? explicitGrantId = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        string normalizedScope = NormalizeCaptureScope(scope, hwnd);
        string? normProjectId = NormalizeNullable(projectId);
        string? normTaskId = NormalizeNullable(taskId);
        string? normStepId = NormalizeNullable(stepId);
        string? normThreadId = NormalizeNullable(threadId);
        string? normAgentRunId = NormalizeNullable(agentRunId);
        string opId = NormalizeNullable(operationId) ?? $"op_{Guid.NewGuid():N}";
        string traceId = $"cut_{Guid.NewGuid():N}";

        UiaWindowSummary? targetWindow = null;
        if (normalizedScope == "window")
        {
            if (hwnd is null or 0)
                throw new WorkspaceValidationException("invalid_argument", "Window handle (hwnd) is required when screen_capture scope is 'window'.");

            targetWindow = RequireWindowSummary(hwnd.Value);
            EnforceSecuritySurfaceGuardOrThrow(
                targetWindow,
                traceId,
                "screen_capture",
                LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                normProjectId,
                normTaskId,
                normThreadId,
                normAgentRunId);

            // Always honor explicit Deny grants; enforce Allow grant when requireGrant is true
            var (grantDec, _) = _store.EvaluateAndConsumeComputerUseGrant(
                normProjectId,
                normThreadId,
                targetWindow.HwndValue,
                targetWindow.ProcessName,
                targetWindow.ExecutablePath,
                opId,
                normTaskId);

            if (grantDec == ComputerUseGrantDecision.Deny)
            {
                RecordDeniedTraceAndThrow(
                    traceId,
                    "screen_capture",
                    LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                    targetWindow,
                    normProjectId,
                    normTaskId,
                    normThreadId,
                    normAgentRunId,
                    "permission_denied",
                    $"Screen capture of '{FormatWindowDisplayLabel(targetWindow)}' denied by Computer Use grant.");
            }

            if (requireGrant && grantDec != ComputerUseGrantDecision.Allow && string.IsNullOrWhiteSpace(explicitGrantId))
            {
                string detailsJson = SerializeStoredTracePayload(new StoredTracePayload(
                    Kind: "screen_capture",
                    OperationId: opId,
                    StepId: normStepId,
                    ExecutablePath: targetWindow.ExecutablePath,
                    ProcessId: targetWindow.ProcessId,
                    Hwnd: targetWindow.HwndValue,
                    Scope: normalizedScope,
                    DisplayIndex: displayIndex,
                    HighlightX: highlightPoint?.X,
                    HighlightY: highlightPoint?.Y));

                var paused = CreatePausedGrantOutcome(
                    traceId,
                    "screen_capture",
                    LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                    targetWindow,
                    normProjectId,
                    normTaskId,
                    normStepId,
                    normThreadId,
                    normAgentRunId,
                    detailsJson,
                    pauseOnMissingGrant,
                    $"Allow Kittex to capture screenshots of '{FormatWindowDisplayLabel(targetWindow)}' ({targetWindow.ProcessName})?");

                return Task.FromResult(new ScreenCaptureSkillOutcome(
                    Ok: false,
                    PausedForApproval: true,
                    Status: "awaiting_approval",
                    ErrorCode: "approval_required",
                    Summary: paused.PausedTrace.Summary,
                    Capture: null,
                    Trace: paused.PausedTrace,
                    PendingApproval: paused.PendingApproval));
            }
        }
        else
        {
            // Display capture: ensure foreground window is not an OS security surface and honor any FullDesktop Deny grant
            long fgHwnd = _inputDriver.GetForegroundWindowHandle();
            if (fgHwnd != 0 && _uiaBackend.TryGetWindowInfo(fgHwnd) is { } fgWin &&
                WindowsUiaBackend.IsBlockedSecuritySurface(fgWin.ProcessName, fgWin.ExecutablePath, fgWin.ClassName, fgWin.WindowTitle))
            {
                RecordDeniedTraceAndThrow(
                    traceId,
                    "screen_capture",
                    LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                    fgWin,
                    normProjectId,
                    normTaskId,
                    normThreadId,
                    normAgentRunId,
                    "blocked_security_surface",
                    $"Display capture blocked while protected security surface '{fgWin.ProcessName}' is active.");
            }

            var (dispDec, _) = _store.EvaluateAndConsumeComputerUseGrant(normProjectId, normThreadId, 0, "", "", opId, normTaskId);
            if (dispDec == ComputerUseGrantDecision.Deny)
            {
                RecordDeniedTraceAndThrow(
                    traceId,
                    "screen_capture",
                    LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                    null,
                    normProjectId,
                    normTaskId,
                    normThreadId,
                    normAgentRunId,
                    "permission_denied",
                    "Display screen capture denied by Computer Use grant.");
            }
        }

        var indicator = ActiveControlIndicator;
        bool indicatorShown = false;
        try
        {
            if (targetWindow is not null)
            {
                indicatorShown = TryShowIndicatorForWindow(indicator, targetWindow, $"Kittex capturing · {targetWindow.ProcessName}");
            }
            else if (indicator is not null)
            {
                var (vL, vT, vW, vH) = (_inputDriver as WindowsDesktopAndCaptureBackend)?.GetVirtualScreenBounds() ?? (0, 0, 1920, 1080);
                indicator.ShowForBounds(vL, vT, vW, vH, $"Kittex capturing · Display {displayIndex}");
                indicatorShown = indicator.IsVisible;
            }

            ScreenCaptureResult capture = normalizedScope == "window"
                ? _captureBackend.CaptureWindow(_store, targetWindow!.HwndValue, highlightRect, highlightPoint)
                : _captureBackend.CaptureDisplay(_store, displayIndex, highlightRect, highlightPoint);

            if (indicatorShown && !capture.IndicatorActive)
            {
                capture = capture with { IndicatorActive = true };
            }

            string summary = normalizedScope == "window"
                ? $"Captured window '{FormatWindowDisplayLabel(targetWindow!)}' ({capture.WidthPx}x{capture.HeightPx} px, DPI {capture.DpiScale:0.##}x)."
                : $"Captured display {displayIndex} ({capture.WidthPx}x{capture.HeightPx} px, DPI {capture.DpiScale:0.##}x).";

            var trace = _store.UpsertComputerUseTrace(new ComputerUseTraceRecord(
                Id: traceId,
                ProjectId: normProjectId,
                TaskId: normTaskId,
                ThreadId: normThreadId,
                AgentRunId: normAgentRunId,
                ActionKind: "screen_capture",
                HierarchyTier: LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                TargetProcessName: targetWindow?.ProcessName ?? "",
                TargetWindowTitle: capture.TargetWindowTitle ?? "",
                TargetHwndHex: capture.TargetHwndHex ?? "",
                LogicalX: highlightPoint?.X,
                LogicalY: highlightPoint?.Y,
                PhysicalX: highlightPoint is { } hp ? capture.OriginPhysicalX + hp.X : null,
                PhysicalY: highlightPoint is { } hp2 ? capture.OriginPhysicalY + hp2.Y : null,
                DpiScale: capture.DpiScale,
                ControlName: "",
                ControlType: "",
                AutomationId: "",
                ScreenshotPngRelPath: capture.RelativeBlobPath,
                ScreenshotSha256: capture.Sha256,
                IndicatorVisible: capture.IndicatorActive,
                Status: "completed",
                ErrorCode: null,
                Summary: summary,
                DetailsJson: SerializeStoredTracePayload(new StoredTracePayload(
                    Kind: "screen_capture",
                    OperationId: opId,
                    StepId: normStepId,
                    Scope: normalizedScope,
                    Hwnd: targetWindow?.HwndValue,
                    DisplayIndex: displayIndex)),
                CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            return Task.FromResult(new ScreenCaptureSkillOutcome(
                Ok: true,
                PausedForApproval: false,
                Status: "completed",
                ErrorCode: null,
                Summary: summary,
                Capture: capture,
                Trace: trace));
        }
        finally
        {
            SafeHideIndicator(indicator);
        }
    }

    // ==================== 5. Pixel Computer Use Skill (`computer_use`) ====================

    public Task<ComputerUseActionOutcome> ExecuteComputerUseActionAsync(
        string action,
        long? hwnd = null,
        int? x = null,
        int? y = null,
        int? endX = null,
        int? endY = null,
        int deltaX = 0,
        int deltaY = 0,
        string button = "left",
        string? text = null,
        string? key = null,
        double? dpiScale = null,
        int steps = 10,
        bool captureScreenshot = true,
        bool activateWindow = true,
        string? sessionOwnerId = null,
        string? projectId = null,
        string? taskId = null,
        string? stepId = null,
        string? threadId = null,
        string? agentRunId = null,
        string? operationId = null,
        WorkExecutionPolicy policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
        bool pauseOnMissingGrant = true,
        string? explicitGrantId = null,
        CancellationToken ct = default)
    {
        return ExecuteComputerUseActionAsync(new ComputerUseActionRequest(
            Action: action,
            Hwnd: hwnd,
            X: x,
            Y: y,
            EndX: endX,
            EndY: endY,
            DeltaX: deltaX,
            DeltaY: deltaY,
            Button: button,
            Text: text,
            Key: key,
            DpiScale: dpiScale,
            Steps: steps,
            CaptureScreenshot: captureScreenshot,
            ActivateWindow: activateWindow,
            SessionOwnerId: sessionOwnerId,
            ProjectId: projectId,
            TaskId: taskId,
            StepId: stepId,
            ThreadId: threadId,
            AgentRunId: agentRunId,
            OperationId: operationId,
            Policy: policy,
            PauseOnMissingGrant: pauseOnMissingGrant,
            ExplicitGrantId: explicitGrantId), ct);
    }

    public async Task<ComputerUseActionOutcome> ExecuteComputerUseActionAsync(
        ComputerUseActionRequest request,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        string normalizedAction = NormalizeComputerUseActionName(request.Action);
        string? normProjectId = NormalizeNullable(request.ProjectId);
        string? normTaskId = NormalizeNullable(request.TaskId);
        string? normStepId = NormalizeNullable(request.StepId);
        string? normThreadId = NormalizeNullable(request.ThreadId);
        string? normAgentRunId = NormalizeNullable(request.AgentRunId);
        string opId = NormalizeNullable(request.OperationId) ?? $"op_{Guid.NewGuid():N}";
        string traceId = $"cut_{Guid.NewGuid():N}";

        // Validate action-specific arguments early before locking or prompting
        ValidateComputerUseArguments(normalizedAction, request);

        UiaWindowSummary? window = null;
        if (request.Hwnd is { } targetHwnd && targetHwnd != 0)
        {
            window = RequireWindowSummary(targetHwnd);
            EnforceSelfControlGuardOrThrow(
                window,
                traceId,
                normalizedAction,
                LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                normProjectId,
                normTaskId,
                normThreadId,
                normAgentRunId);
            EnforceSecuritySurfaceGuardOrThrow(
                window,
                traceId,
                normalizedAction,
                LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                normProjectId,
                normTaskId,
                normThreadId,
                normAgentRunId);
        }
        else
        {
            long fgHwnd = _inputDriver.GetForegroundWindowHandle();
            if (fgHwnd != 0 && _uiaBackend.TryGetWindowInfo(fgHwnd) is { } fgWin)
            {
                EnforceSelfControlGuardOrThrow(
                    fgWin,
                    traceId,
                    normalizedAction,
                    LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                    normProjectId,
                    normTaskId,
                    normThreadId,
                    normAgentRunId);
                EnforceSecuritySurfaceGuardOrThrow(
                    fgWin,
                    traceId,
                    normalizedAction,
                    LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                    normProjectId,
                    normTaskId,
                    normThreadId,
                    normAgentRunId);
            }
        }

        string detailsJson = SerializeStoredTracePayload(new StoredTracePayload(
            Kind: "computer_use",
            OperationId: opId,
            StepId: normStepId,
            ExecutablePath: window?.ExecutablePath ?? "",
            ProcessId: window?.ProcessId,
            Hwnd: window?.HwndValue,
            ComputerAction: normalizedAction,
            X: request.X,
            Y: request.Y,
            EndX: request.EndX,
            EndY: request.EndY,
            DeltaX: request.DeltaX,
            DeltaY: request.DeltaY,
            Button: request.Button,
            Text: request.Text,
            Key: request.Key,
            DpiScale: request.DpiScale,
            Steps: request.Steps,
            CaptureScreenshot: request.CaptureScreenshot,
            ActivateWindow: request.ActivateWindow,
            SessionOwnerId: request.SessionOwnerId));

        string? ensuredTaskId = normTaskId;
        if (window is not null)
        {
            var grantEval = CheckOrPauseForWindowGrant(
                traceId: traceId,
                actionKind: normalizedAction,
                hierarchyTier: LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                window: window,
                projectId: normProjectId,
                taskId: normTaskId,
                stepId: normStepId,
                threadId: normThreadId,
                agentRunId: normAgentRunId,
                operationId: opId,
                policy: request.Policy,
                pauseOnMissingGrant: request.PauseOnMissingGrant,
                explicitGrantId: request.ExplicitGrantId,
                detailsJson: detailsJson,
                approvalReason: $"Allow Kittex Computer Use ('{normalizedAction}') on '{FormatWindowDisplayLabel(window)}' ({window.ProcessName})?");

            ensuredTaskId = grantEval.EnsuredTaskId ?? normTaskId;
            if (grantEval.PausedTrace is not null)
            {
                return new ComputerUseActionOutcome(
                    Ok: false,
                    PausedForApproval: true,
                    PausedForFocusOrIntervention: false,
                    Status: "awaiting_approval",
                    ErrorCode: "approval_required",
                    Summary: grantEval.PausedTrace.Summary,
                    Trace: grantEval.PausedTrace,
                    PendingApproval: grantEval.PendingApproval);
            }
        }
        else
        {
            var desktopGrantEval = CheckOrPauseForFullDesktopGrant(
                traceId: traceId,
                actionKind: normalizedAction,
                projectId: normProjectId,
                taskId: normTaskId,
                stepId: normStepId,
                threadId: normThreadId,
                agentRunId: normAgentRunId,
                operationId: opId,
                policy: request.Policy,
                pauseOnMissingGrant: request.PauseOnMissingGrant,
                explicitGrantId: request.ExplicitGrantId,
                detailsJson: detailsJson);

            ensuredTaskId = desktopGrantEval.EnsuredTaskId ?? normTaskId;
            if (desktopGrantEval.PausedTrace is not null)
            {
                return new ComputerUseActionOutcome(
                    Ok: false,
                    PausedForApproval: true,
                    PausedForFocusOrIntervention: false,
                    Status: "awaiting_approval",
                    ErrorCode: "approval_required",
                    Summary: desktopGrantEval.PausedTrace.Summary,
                    Trace: desktopGrantEval.PausedTrace,
                    PendingApproval: desktopGrantEval.PendingApproval);
            }
        }

        if (normalizedAction == "screenshot")
        {
            var capOut = await CaptureScreenAsync(
                scope: window is not null ? "window" : "display",
                hwnd: window?.HwndValue,
                displayIndex: 0,
                highlightPoint: request.X.HasValue && request.Y.HasValue ? (request.X.Value, request.Y.Value) : null,
                projectId: normProjectId,
                taskId: ensuredTaskId,
                stepId: normStepId,
                threadId: normThreadId,
                agentRunId: normAgentRunId,
                operationId: opId,
                requireGrant: false,
                pauseOnMissingGrant: request.PauseOnMissingGrant,
                explicitGrantId: request.ExplicitGrantId,
                ct: ct).ConfigureAwait(false);

            return new ComputerUseActionOutcome(
                Ok: capOut.Ok,
                PausedForApproval: capOut.PausedForApproval,
                PausedForFocusOrIntervention: false,
                Status: capOut.Status,
                ErrorCode: capOut.ErrorCode,
                Summary: capOut.Summary,
                Trace: capOut.Trace,
                Screenshot: capOut.Capture,
                PendingApproval: capOut.PendingApproval);
        }

        string effectiveOwner = ResolveSessionOwnerId(
            request.SessionOwnerId,
            normAgentRunId,
            ensuredTaskId,
            normThreadId,
            normProjectId);

        using var lease = _desktopLock.Acquire(effectiveOwner, normProjectId, ensuredTaskId, normThreadId, normAgentRunId);
        using var actionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        CancellationToken linkedCt = actionCts.Token;

        double effectiveDpi = request.DpiScale is { } d && double.IsFinite(d) && d > 0
            ? d
            : (window?.DpiScale ?? 1.0);
        int originX = window?.Left ?? 0;
        int originY = window?.Top ?? 0;

        DesktopCoordMapping? startMapping = request.X.HasValue && request.Y.HasValue
            ? _inputDriver.MapCoordinates(request.X.Value, request.Y.Value, originX, originY, effectiveDpi)
            : null;
        DesktopCoordMapping? endMapping = request.EndX.HasValue && request.EndY.HasValue
            ? _inputDriver.MapCoordinates(request.EndX.Value, request.EndY.Value, originX, originY, effectiveDpi)
            : null;

        var indicator = ActiveControlIndicator;
        bool indicatorShown = false;
        long createdUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var runningTrace = _store.UpsertComputerUseTrace(new ComputerUseTraceRecord(
            Id: traceId,
            ProjectId: normProjectId,
            TaskId: ensuredTaskId,
            ThreadId: normThreadId,
            AgentRunId: normAgentRunId,
            ActionKind: normalizedAction,
            HierarchyTier: LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
            TargetProcessName: window?.ProcessName ?? "",
            TargetWindowTitle: window?.WindowTitle ?? "",
            TargetHwndHex: window?.HwndHex ?? "",
            LogicalX: startMapping?.LogicalX,
            LogicalY: startMapping?.LogicalY,
            PhysicalX: startMapping?.PhysicalX,
            PhysicalY: startMapping?.PhysicalY,
            DpiScale: effectiveDpi,
            ControlName: "",
            ControlType: "",
            AutomationId: "",
            ScreenshotPngRelPath: null,
            ScreenshotSha256: null,
            IndicatorVisible: indicator is not null,
            Status: "running",
            ErrorCode: null,
            Summary: $"Executing Computer Use '{normalizedAction}'.",
            DetailsJson: detailsJson,
            CreatedUtc: createdUtc));

        SetActiveRunningTrace(traceId, actionCts);

        try
        {
            if (window is not null)
            {
                indicatorShown = TryShowIndicatorForWindow(indicator, window, $"Kittex controlling · {window.ProcessName}");
            }
            else if (indicator is not null)
            {
                var (vL, vT, vW, vH) = (_inputDriver as WindowsDesktopAndCaptureBackend)?.GetVirtualScreenBounds() ?? (0, 0, 1920, 1080);
                indicator.ShowForBounds(vL, vT, vW, vH, "Kittex controlling · Desktop");
                indicatorShown = indicator.IsVisible;
            }

            using var physicalGate = (_inputDriver as WindowsDesktopAndCaptureBackend)?.EnterPhysicalDesktopGate(linkedCt)
                ?? NoOpDisposable.Instance;

            // 1. Pre-input emergency stop & session continuity check
            if (Interlocked.Exchange(ref _pendingServiceInterventionFlag, 0) != 0 ||
                _inputDriver.IsEmergencyStopChordPressed())
            {
                return CompleteWithAutoPause(
                    runningTrace,
                    lease,
                    effectiveOwner,
                    ensuredTaskId,
                    status: "paused_user_intervened",
                    errorCode: "user_intervention_detected",
                    summary: "Paused Computer Use immediately: external user intervention or stop chord detected.",
                    startMapping,
                    endMapping);
            }

            if (TryDetectBetweenStepFocusOrIntervention(effectiveOwner, normProjectId, ensuredTaskId, window, out string? preStatus, out string? preErrorCode, out string? preSummary))
            {
                return CompleteWithAutoPause(
                    runningTrace,
                    lease,
                    effectiveOwner,
                    ensuredTaskId,
                    status: preStatus!,
                    errorCode: preErrorCode!,
                    summary: preSummary!,
                    startMapping,
                    endMapping);
            }

            // 2. Focus verification / initial target activation
            if (window is not null)
            {
                if (_inputDriver is WindowsDesktopAndCaptureBackend realWinDriver)
                {
                    realWinDriver.SetTargetWindowHint(window.HwndValue);
                    if (request.ActivateWindow)
                    {
                        _ = realWinDriver.TryActivateWindow(window.HwndValue);
                    }
                }

                long currentFg = _inputDriver.GetForegroundWindowHandle();
                if (currentFg != 0 && currentFg != window.HwndValue)
                {
                    return CompleteWithAutoPause(
                        runningTrace,
                        lease,
                        effectiveOwner,
                        ensuredTaskId,
                        status: "paused_focus_changed",
                        errorCode: "unexpected_focus_change",
                        summary: $"Paused Computer Use: foreground window (0x{(ulong)currentFg:X}) does not match expected target '{FormatWindowDisplayLabel(window)}' ({window.HwndHex}).",
                        startMapping,
                        endMapping);
                }

                // Never type text into a focused password control
                if (normalizedAction == "type" &&
                    _uiaBackend is WindowsUiaBackend realUia &&
                    realUia.IsFocusedControlPasswordInWindow(window.HwndValue))
                {
                    RecordDeniedTraceAndThrow(
                        traceId,
                        normalizedAction,
                        LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                        window,
                        normProjectId,
                        ensuredTaskId,
                        normThreadId,
                        normAgentRunId,
                        "blocked_security_surface",
                        $"Refusing Computer Use 'type' into a focused password control in '{FormatWindowDisplayLabel(window)}'.");
                }
            }

            // 3. Establish in-action FocusAndInterventionMonitor
            var monitor = new FocusAndInterventionMonitor(
                _inputDriver,
                window,
                initialCursor: _inputDriver.GetCursorPhysicalPosition(),
                initialInputTick: ReadLatestBaselineTick(),
                externalInterventionCheck: () => Interlocked.Exchange(ref _pendingServiceInterventionFlag, 0) != 0);

            // 4. Execute synthesized input action
            switch (normalizedAction)
            {
                case "move":
                {
                    await _inputDriver.MoveCursorAsync(startMapping!, linkedCt).ConfigureAwait(false);
                    monitor.RefreshExpectedState((startMapping!.PhysicalX, startMapping.PhysicalY));
                    break;
                }

                case "click":
                {
                    await _inputDriver.ClickAsync(startMapping!, request.Button, clickCount: 1, linkedCt).ConfigureAwait(false);
                    monitor.RefreshExpectedState((startMapping!.PhysicalX, startMapping.PhysicalY));
                    break;
                }

                case "double_click":
                {
                    await _inputDriver.ClickAsync(startMapping!, request.Button, clickCount: 2, linkedCt).ConfigureAwait(false);
                    monitor.RefreshExpectedState((startMapping!.PhysicalX, startMapping.PhysicalY));
                    break;
                }

                case "right_click":
                {
                    await _inputDriver.ClickAsync(startMapping!, "right", clickCount: 1, linkedCt).ConfigureAwait(false);
                    monitor.RefreshExpectedState((startMapping!.PhysicalX, startMapping.PhysicalY));
                    break;
                }

                case "drag":
                {
                    if (_inputDriver is WindowsDesktopAndCaptureBackend realWinDriver)
                    {
                        await realWinDriver.DragInternalAsync(
                            startMapping!,
                            endMapping!,
                            request.Steps,
                            checkAbortBeforeStep: () => monitor.CheckTriggered(),
                            linkedCt).ConfigureAwait(false);
                    }
                    else
                    {
                        await _inputDriver.DragAsync(startMapping!, endMapping!, request.Steps, linkedCt).ConfigureAwait(false);
                    }

                    if (monitor.TriggeredStatus is null)
                    {
                        monitor.RefreshExpectedState((endMapping!.PhysicalX, endMapping.PhysicalY));
                    }
                    break;
                }

                case "scroll":
                {
                    var scrollTarget = startMapping ?? BuildFallbackCenterCoord(window, effectiveDpi);
                    startMapping = scrollTarget;
                    await _inputDriver.ScrollAsync(scrollTarget, request.DeltaX, request.DeltaY, linkedCt).ConfigureAwait(false);
                    monitor.RefreshExpectedState((scrollTarget.PhysicalX, scrollTarget.PhysicalY));
                    break;
                }

                case "type":
                {
                    if (startMapping is not null)
                    {
                        await _inputDriver.ClickAsync(startMapping, "left", clickCount: 1, linkedCt).ConfigureAwait(false);
                        monitor.RefreshExpectedState((startMapping.PhysicalX, startMapping.PhysicalY));
                    }

                    await _inputDriver.TypeTextAsync(
                        request.Text ?? "",
                        checkAbortBeforeChar: () => monitor.CheckTriggered(),
                        linkedCt).ConfigureAwait(false);

                    if (monitor.TriggeredStatus is null)
                    {
                        monitor.RefreshExpectedState(null);
                    }
                    break;
                }

                case "key":
                {
                    await _inputDriver.SendKeyChordAsync(request.Key!, linkedCt).ConfigureAwait(false);
                    monitor.RefreshExpectedState(null);
                    break;
                }
            }

            // 5. Post-action focus / user intervention check
            if (monitor.TriggeredStatus is not null || monitor.CheckTriggered())
            {
                return CompleteWithAutoPause(
                    runningTrace,
                    lease,
                    effectiveOwner,
                    ensuredTaskId,
                    status: monitor.TriggeredStatus!,
                    errorCode: monitor.TriggeredErrorCode!,
                    summary: monitor.TriggeredSummary!,
                    startMapping,
                    endMapping);
            }

            // 6. Save session continuity baseline for subsequent steps
            (int X, int Y)? finalPhysicalPt = (_inputDriver as WindowsDesktopAndCaptureBackend)?.LastSynthesizedPhysicalPoint
                ?? _inputDriver.GetCursorPhysicalPosition();

            _sessionContinuity[effectiveOwner] = new SessionContinuitySnapshot(
                TargetHwnd: window?.HwndValue,
                LastSynthesizedCursor: finalPhysicalPt,
                RecordedUtcMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            // 7. Optional post-action screenshot with active reticle
            ScreenCaptureResult? postCapture = null;
            if (request.CaptureScreenshot)
            {
                postCapture = TryCapturePostActionScreenshotBestEffort(window, startMapping, endMapping);
            }

            string completedSummary = BuildCompletedActionSummary(normalizedAction, window, startMapping, endMapping, request);
            var completedTrace = _store.UpsertComputerUseTrace(runningTrace with
            {
                LogicalX = (endMapping ?? startMapping)?.LogicalX,
                LogicalY = (endMapping ?? startMapping)?.LogicalY,
                PhysicalX = (endMapping ?? startMapping)?.PhysicalX,
                PhysicalY = (endMapping ?? startMapping)?.PhysicalY,
                ScreenshotPngRelPath = postCapture?.RelativeBlobPath,
                ScreenshotSha256 = postCapture?.Sha256,
                IndicatorVisible = indicatorShown || postCapture?.IndicatorActive == true,
                Status = "completed",
                ErrorCode = null,
                Summary = completedSummary
            });

            return new ComputerUseActionOutcome(
                Ok: true,
                PausedForApproval: false,
                PausedForFocusOrIntervention: false,
                Status: "completed",
                ErrorCode: null,
                Summary: completedSummary,
                Trace: completedTrace,
                Coordinates: startMapping,
                EndCoordinates: endMapping,
                Screenshot: postCapture);
        }
        catch (OperationCanceledException)
        {
            _sessionContinuity.TryRemove(effectiveOwner, out _);
            _ = _store.UpsertComputerUseTrace(runningTrace with
            {
                IndicatorVisible = false,
                Status = "stopped",
                ErrorCode = "emergency_stop",
                Summary = $"Stopped Computer Use '{normalizedAction}' on cancellation."
            });
            throw;
        }
        finally
        {
            ClearActiveRunningTrace(traceId);
            SafeHideIndicator(indicator);
        }
    }

    // ==================== Model Tool Dispatcher (`ExecuteModelToolAsync`) ====================

    public async Task<(string OutputJson, bool IsError, bool PausedForApproval, WorkApprovalRecord? PendingApproval)> ExecuteModelToolAsync(
        string toolName,
        JsonElement args,
        string? projectId = null,
        string? taskId = null,
        string? threadId = null,
        string? agentRunId = null,
        WorkExecutionPolicy policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
        bool isPrivateThread = false,
        CancellationToken ct = default,
        string? stepId = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        if (isPrivateThread)
        {
            string errJson = JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "private_thread_isolated",
                error = "Desktop UI Automation and Computer Use tools are disabled in private threads."
            }, WireJsonOptions);
            return (errJson, true, false, null);
        }

        string normTool = (toolName ?? "").Trim().ToLowerInvariant();
        try
        {
            switch (normTool)
            {
                case M8ToolCatalog.UiaListWindows:
                {
                    bool includeMin = ReadJsonBool(args, "includeMinimized", defaultValue: false);
                    string? filter = ReadJsonString(args, "processFilter");
                    var windows = ListWindows(includeMin, filter);
                    string json = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        tool = M8ToolCatalog.UiaListWindows,
                        count = windows.Count,
                        windows
                    }, WireJsonOptions);
                    return (json, false, false, null);
                }

                case M8ToolCatalog.UiaInspect:
                {
                    long hwnd = ReadRequiredJsonHwnd(args, "hwnd");
                    int maxDepth = ReadJsonInt(args, "maxDepth", 4);
                    int maxNodes = ReadJsonInt(args, "maxNodes", 120);

                    var outcome = await InspectWindowAsync(
                        hwnd: hwnd,
                        maxDepth: maxDepth,
                        maxNodes: maxNodes,
                        projectId: projectId,
                        taskId: taskId,
                        stepId: stepId,
                        threadId: threadId,
                        agentRunId: agentRunId,
                        policy: policy,
                        pauseOnMissingGrant: true,
                        ct: ct).ConfigureAwait(false);

                    string json = JsonSerializer.Serialize(new
                    {
                        ok = outcome.Ok,
                        tool = M8ToolCatalog.UiaInspect,
                        pausedForApproval = outcome.PausedForApproval,
                        status = outcome.Status,
                        errorCode = outcome.ErrorCode,
                        summary = outcome.Summary,
                        traceId = outcome.Trace.Id,
                        approvalId = outcome.PendingApproval?.Id,
                        window = outcome.Window,
                        rootControl = outcome.RootControl
                    }, WireJsonOptions);

                    return (json, !outcome.Ok && !outcome.PausedForApproval, outcome.PausedForApproval, outcome.PendingApproval);
                }

                case M8ToolCatalog.UiaAct:
                {
                    long hwnd = ReadRequiredJsonHwnd(args, "hwnd");
                    string act = ReadJsonString(args, "action")
                        ?? throw new WorkspaceValidationException("invalid_argument", "Property 'action' is required for uia_act.");
                    string? autoId = ReadJsonString(args, "automationId");
                    string? ctrlName = ReadJsonString(args, "controlName");
                    string? ctrlType = ReadJsonString(args, "controlType");
                    string? valText = ReadJsonString(args, "value") ?? ReadJsonString(args, "valueText");

                    var outcome = await ExecuteUiaActionAsync(
                        hwnd: hwnd,
                        action: act,
                        automationId: autoId,
                        controlName: ctrlName,
                        controlType: ctrlType,
                        valueText: valText,
                        projectId: projectId,
                        taskId: taskId,
                        stepId: stepId,
                        threadId: threadId,
                        agentRunId: agentRunId,
                        policy: policy,
                        pauseOnMissingGrant: true,
                        ct: ct).ConfigureAwait(false);

                    string json = JsonSerializer.Serialize(new
                    {
                        ok = outcome.Ok,
                        tool = M8ToolCatalog.UiaAct,
                        pausedForApproval = outcome.PausedForApproval,
                        status = outcome.Status,
                        errorCode = outcome.ErrorCode,
                        summary = outcome.Summary,
                        traceId = outcome.Trace.Id,
                        approvalId = outcome.PendingApproval?.Id,
                        window = outcome.Window,
                        result = outcome.ActionResult
                    }, WireJsonOptions);

                    return (json, !outcome.Ok && !outcome.PausedForApproval, outcome.PausedForApproval, outcome.PendingApproval);
                }

                case M8ToolCatalog.ScreenCapture:
                {
                    string scope = ReadJsonString(args, "scope") ?? (HasJsonProperty(args, "hwnd") ? "window" : "display");
                    long? hwnd = TryReadOptionalJsonHwnd(args, "hwnd");
                    int dispIdx = ReadJsonInt(args, "displayIndex", 0);
                    int? hx = ReadOptionalJsonInt(args, "highlightX");
                    int? hy = ReadOptionalJsonInt(args, "highlightY");
                    (int X, int Y)? hPt = hx.HasValue && hy.HasValue ? (hx.Value, hy.Value) : null;

                    var outcome = await CaptureScreenAsync(
                        scope: scope,
                        hwnd: hwnd,
                        displayIndex: dispIdx,
                        highlightPoint: hPt,
                        projectId: projectId,
                        taskId: taskId,
                        stepId: stepId,
                        threadId: threadId,
                        agentRunId: agentRunId,
                        requireGrant: false,
                        pauseOnMissingGrant: true,
                        ct: ct).ConfigureAwait(false);

                    string json = JsonSerializer.Serialize(new
                    {
                        ok = outcome.Ok,
                        tool = M8ToolCatalog.ScreenCapture,
                        pausedForApproval = outcome.PausedForApproval,
                        status = outcome.Status,
                        errorCode = outcome.ErrorCode,
                        summary = outcome.Summary,
                        traceId = outcome.Trace.Id,
                        approvalId = outcome.PendingApproval?.Id,
                        scopeKind = outcome.Capture?.ScopeKind,
                        widthPx = outcome.Capture?.WidthPx,
                        heightPx = outcome.Capture?.HeightPx,
                        originPhysicalX = outcome.Capture?.OriginPhysicalX,
                        originPhysicalY = outcome.Capture?.OriginPhysicalY,
                        dpiScale = outcome.Capture?.DpiScale,
                        sha256 = outcome.Capture?.Sha256,
                        relativeBlobPath = outcome.Capture?.RelativeBlobPath,
                        targetHwndHex = outcome.Capture?.TargetHwndHex,
                        targetWindowTitle = outcome.Capture?.TargetWindowTitle,
                        indicatorActive = outcome.Capture?.IndicatorActive
                    }, WireJsonOptions);

                    return (json, !outcome.Ok && !outcome.PausedForApproval, outcome.PausedForApproval, outcome.PendingApproval);
                }

                case M8ToolCatalog.ComputerUse:
                {
                    string act = ReadJsonString(args, "action")
                        ?? throw new WorkspaceValidationException("invalid_argument", "Property 'action' is required for computer_use.");
                    long? hwnd = TryReadOptionalJsonHwnd(args, "hwnd");
                    int? x = ReadOptionalJsonInt(args, "x");
                    int? y = ReadOptionalJsonInt(args, "y");
                    int? endX = ReadOptionalJsonInt(args, "endX");
                    int? endY = ReadOptionalJsonInt(args, "endY");
                    int dx = ReadJsonInt(args, "deltaX", 0);
                    int dy = ReadJsonInt(args, "deltaY", 0);
                    string button = ReadJsonString(args, "button") ?? "left";
                    string? text = ReadJsonString(args, "text");
                    string? key = ReadJsonString(args, "key");
                    double? dpi = ReadOptionalJsonDouble(args, "dpiScale");
                    int steps = ReadJsonInt(args, "steps", 10);
                    bool capScreen = ReadJsonBool(args, "captureScreenshot", defaultValue: true);
                    bool activateWin = ReadJsonBool(args, "activateWindow", defaultValue: true);

                    var outcome = await ExecuteComputerUseActionAsync(new ComputerUseActionRequest(
                        Action: act,
                        Hwnd: hwnd,
                        X: x,
                        Y: y,
                        EndX: endX,
                        EndY: endY,
                        DeltaX: dx,
                        DeltaY: dy,
                        Button: button,
                        Text: text,
                        Key: key,
                        DpiScale: dpi,
                        Steps: steps,
                        CaptureScreenshot: capScreen,
                        ActivateWindow: activateWin,
                        ProjectId: projectId,
                        TaskId: taskId,
                        StepId: stepId,
                        ThreadId: threadId,
                        AgentRunId: agentRunId,
                        Policy: policy,
                        PauseOnMissingGrant: true), ct).ConfigureAwait(false);

                    string json = JsonSerializer.Serialize(new
                    {
                        ok = outcome.Ok,
                        tool = M8ToolCatalog.ComputerUse,
                        pausedForApproval = outcome.PausedForApproval,
                        pausedForFocusOrIntervention = outcome.PausedForFocusOrIntervention,
                        status = outcome.Status,
                        errorCode = outcome.ErrorCode,
                        summary = outcome.Summary,
                        traceId = outcome.Trace.Id,
                        approvalId = outcome.PendingApproval?.Id,
                        coordinates = outcome.Coordinates,
                        endCoordinates = outcome.EndCoordinates,
                        screenshotPath = outcome.Screenshot?.RelativeBlobPath,
                        screenshotSha256 = outcome.Screenshot?.Sha256
                    }, WireJsonOptions);

                    return (json, !outcome.Ok && !outcome.PausedForApproval, outcome.PausedForApproval, outcome.PendingApproval);
                }

                default:
                    throw new WorkspaceValidationException("unsupported_tool", $"Unsupported Computer Use / UIA tool '{toolName}'.");
            }
        }
        catch (WorkspaceException ex)
        {
            string errJson = JsonSerializer.Serialize(new
            {
                ok = false,
                tool = normTool,
                errorCode = ex.ErrorCode,
                error = ex.Message
            }, WireJsonOptions);
            return (errJson, true, false, null);
        }
    }

    // ==================== Trace Lookup, Grant Recording & Approval Resume ====================

    public ComputerUseTraceRecord? GetTrace(string traceId)
    {
        if (string.IsNullOrWhiteSpace(traceId))
            return null;

        string trimmed = traceId.Trim();
        return _store.ListComputerUseTraces(limit: 2000)
            .FirstOrDefault(t => string.Equals(t.Id, trimmed, StringComparison.Ordinal));
    }

    public ComputerUseTraceRecord RequireTrace(string traceId) =>
        GetTrace(traceId) ?? throw new WorkspaceNotFoundException("trace_not_found", $"Computer Use trace '{traceId}' was not found.");

    public ComputerUseGrantRecord RecordDecisionGrantForTrace(
        string traceId,
        ComputerUseGrantScopeKind scopeKind,
        ComputerUseGrantDecision decision,
        string? reason = null)
    {
        var trace = RequireTrace(traceId);
        var payload = TryDeserializeTracePayload(trace.DetailsJson);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var grant = _store.RecordComputerUseGrant(new ComputerUseGrantRecord(
            Id: $"cug_{Guid.NewGuid():N}",
            ProjectId: trace.ProjectId,
            ThreadId: trace.ThreadId,
            TaskId: trace.TaskId,
            ScopeKind: scopeKind,
            Decision: decision,
            ProcessName: trace.TargetProcessName,
            ExecutablePath: payload?.ExecutablePath ?? "",
            WindowTitlePattern: trace.TargetWindowTitle,
            HwndHex: scopeKind == ComputerUseGrantScopeKind.FullDesktop ? "" : trace.TargetHwndHex,
            OperationId: scopeKind == ComputerUseGrantScopeKind.Once ? payload?.OperationId : null,
            Consumed: false,
            Revoked: false,
            Reason: reason ?? (decision == ComputerUseGrantDecision.Allow
                ? $"Approved Computer Use ({M8AutomationFormatters.FormatComputerUseGrantScopeKind(scopeKind)})"
                : "Denied Computer Use permission prompt"),
            CreatedUtc: now,
            UpdatedUtc: now));

        if (decision == ComputerUseGrantDecision.Deny && trace.Status == "awaiting_approval")
        {
            _ = DenyPendingTrace(trace.Id, grant.Reason);
        }

        return grant;
    }

    public ComputerUseTraceRecord DenyPendingTrace(string traceId, string? reason = null)
    {
        var trace = RequireTrace(traceId);
        string summary = string.IsNullOrWhiteSpace(reason)
            ? $"Computer Use '{trace.ActionKind}' denied by user."
            : reason.Trim();

        return _store.UpsertComputerUseTrace(trace with
        {
            IndicatorVisible = false,
            Status = "denied",
            ErrorCode = "permission_denied",
            Summary = summary
        });
    }

    public async Task<ComputerUseResumeOutcome> ResumeApprovedTraceAsync(
        string traceId,
        string? explicitGrantId = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        var trace = RequireTrace(traceId);
        if (string.Equals(trace.Status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            string doneJson = JsonSerializer.Serialize(new
            {
                ok = true,
                traceId = trace.Id,
                status = trace.Status,
                summary = trace.Summary
            }, WireJsonOptions);
            return new ComputerUseResumeOutcome(true, trace.ActionKind, trace.Status, null, trace.Summary, trace, doneJson);
        }

        if (trace.Status is "denied" or "stopped")
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Computer Use trace '{trace.Id}' cannot be resumed from status '{trace.Status}'.");
        }

        var payload = TryDeserializeTracePayload(trace.DetailsJson)
            ?? throw new WorkspaceValidationException("invalid_step_state", $"Computer Use trace '{trace.Id}' is missing stored replay parameters.");

        long hwndVal = payload.Hwnd ?? (!string.IsNullOrWhiteSpace(trace.TargetHwndHex) ? M8AutomationFormatters.ParseHwnd(trace.TargetHwndHex) : 0);

        switch (payload.Kind)
        {
            case "uia_inspect":
            {
                var res = await InspectWindowAsync(
                    hwnd: hwndVal,
                    maxDepth: payload.MaxDepth ?? 4,
                    maxNodes: payload.MaxNodes ?? 120,
                    projectId: trace.ProjectId,
                    taskId: trace.TaskId,
                    stepId: payload.StepId,
                    threadId: trace.ThreadId,
                    agentRunId: trace.AgentRunId,
                    operationId: payload.OperationId,
                    policy: WorkExecutionPolicy.AutoWithinProjectScope,
                    pauseOnMissingGrant: false,
                    explicitGrantId: explicitGrantId,
                    ct: ct).ConfigureAwait(false);

                var merged = _store.UpsertComputerUseTrace(trace with
                {
                    ControlName = res.Trace.ControlName,
                    ControlType = res.Trace.ControlType,
                    AutomationId = res.Trace.AutomationId,
                    Status = res.Status,
                    ErrorCode = res.ErrorCode,
                    Summary = res.Summary
                });

                string outJson = JsonSerializer.Serialize(new
                {
                    ok = res.Ok,
                    traceId = merged.Id,
                    status = merged.Status,
                    summary = merged.Summary,
                    rootControl = res.RootControl
                }, WireJsonOptions);

                return new ComputerUseResumeOutcome(res.Ok, "uia_inspect", merged.Status, merged.ErrorCode, merged.Summary, merged, outJson);
            }

            case "uia_act":
            {
                var res = await ExecuteUiaActionAsync(
                    hwnd: hwndVal,
                    action: payload.UiaAction ?? "invoke",
                    automationId: payload.AutomationId,
                    controlName: payload.ControlName,
                    controlType: payload.ControlType,
                    valueText: payload.ValueText,
                    sessionOwnerId: payload.SessionOwnerId,
                    projectId: trace.ProjectId,
                    taskId: trace.TaskId,
                    stepId: payload.StepId,
                    threadId: trace.ThreadId,
                    agentRunId: trace.AgentRunId,
                    operationId: payload.OperationId,
                    policy: WorkExecutionPolicy.AutoWithinProjectScope,
                    pauseOnMissingGrant: false,
                    explicitGrantId: explicitGrantId,
                    ct: ct).ConfigureAwait(false);

                var merged = _store.UpsertComputerUseTrace(trace with
                {
                    ControlName = res.Trace.ControlName,
                    ControlType = res.Trace.ControlType,
                    AutomationId = res.Trace.AutomationId,
                    PhysicalX = res.Trace.PhysicalX,
                    PhysicalY = res.Trace.PhysicalY,
                    IndicatorVisible = res.Trace.IndicatorVisible,
                    Status = res.Status,
                    ErrorCode = res.ErrorCode,
                    Summary = res.Summary
                });

                string outJson = JsonSerializer.Serialize(new
                {
                    ok = res.Ok,
                    traceId = merged.Id,
                    status = merged.Status,
                    errorCode = merged.ErrorCode,
                    summary = merged.Summary,
                    result = res.ActionResult
                }, WireJsonOptions);

                return new ComputerUseResumeOutcome(res.Ok, "uia_act", merged.Status, merged.ErrorCode, merged.Summary, merged, outJson);
            }

            case "screen_capture":
            {
                (int X, int Y)? hp = payload.HighlightX.HasValue && payload.HighlightY.HasValue
                    ? (payload.HighlightX.Value, payload.HighlightY.Value)
                    : null;

                var res = await CaptureScreenAsync(
                    scope: payload.Scope ?? "window",
                    hwnd: hwndVal != 0 ? hwndVal : null,
                    displayIndex: payload.DisplayIndex ?? 0,
                    highlightPoint: hp,
                    projectId: trace.ProjectId,
                    taskId: trace.TaskId,
                    stepId: payload.StepId,
                    threadId: trace.ThreadId,
                    agentRunId: trace.AgentRunId,
                    operationId: payload.OperationId,
                    requireGrant: true,
                    pauseOnMissingGrant: false,
                    explicitGrantId: explicitGrantId,
                    ct: ct).ConfigureAwait(false);

                var merged = _store.UpsertComputerUseTrace(trace with
                {
                    ScreenshotPngRelPath = res.Trace.ScreenshotPngRelPath,
                    ScreenshotSha256 = res.Trace.ScreenshotSha256,
                    IndicatorVisible = res.Trace.IndicatorVisible,
                    Status = res.Status,
                    ErrorCode = res.ErrorCode,
                    Summary = res.Summary
                });

                string outJson = JsonSerializer.Serialize(new
                {
                    ok = res.Ok,
                    traceId = merged.Id,
                    status = merged.Status,
                    screenshotPath = merged.ScreenshotPngRelPath,
                    sha256 = merged.ScreenshotSha256,
                    summary = merged.Summary
                }, WireJsonOptions);

                return new ComputerUseResumeOutcome(res.Ok, "screen_capture", merged.Status, merged.ErrorCode, merged.Summary, merged, outJson);
            }

            default:
            {
                var res = await ExecuteComputerUseActionAsync(new ComputerUseActionRequest(
                    Action: payload.ComputerAction ?? trace.ActionKind,
                    Hwnd: hwndVal != 0 ? hwndVal : null,
                    X: payload.X,
                    Y: payload.Y,
                    EndX: payload.EndX,
                    EndY: payload.EndY,
                    DeltaX: payload.DeltaX ?? 0,
                    DeltaY: payload.DeltaY ?? 0,
                    Button: payload.Button ?? "left",
                    Text: payload.Text,
                    Key: payload.Key,
                    DpiScale: payload.DpiScale,
                    Steps: payload.Steps ?? 10,
                    CaptureScreenshot: payload.CaptureScreenshot ?? true,
                    ActivateWindow: payload.ActivateWindow ?? true,
                    SessionOwnerId: payload.SessionOwnerId,
                    ProjectId: trace.ProjectId,
                    TaskId: trace.TaskId,
                    StepId: payload.StepId,
                    ThreadId: trace.ThreadId,
                    AgentRunId: trace.AgentRunId,
                    OperationId: payload.OperationId,
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                    PauseOnMissingGrant: false,
                    ExplicitGrantId: explicitGrantId), ct).ConfigureAwait(false);

                var merged = _store.UpsertComputerUseTrace(trace with
                {
                    LogicalX = res.Trace.LogicalX,
                    LogicalY = res.Trace.LogicalY,
                    PhysicalX = res.Trace.PhysicalX,
                    PhysicalY = res.Trace.PhysicalY,
                    ScreenshotPngRelPath = res.Trace.ScreenshotPngRelPath,
                    ScreenshotSha256 = res.Trace.ScreenshotSha256,
                    IndicatorVisible = res.Trace.IndicatorVisible,
                    Status = res.Status,
                    ErrorCode = res.ErrorCode,
                    Summary = res.Summary
                });

                string outJson = JsonSerializer.Serialize(new
                {
                    ok = res.Ok,
                    traceId = merged.Id,
                    status = merged.Status,
                    errorCode = merged.ErrorCode,
                    screenshotPath = merged.ScreenshotPngRelPath,
                    summary = merged.Summary
                }, WireJsonOptions);

                return new ComputerUseResumeOutcome(res.Ok, "computer_use", merged.Status, merged.ErrorCode, merged.Summary, merged, outJson);
            }
        }
    }

    public bool FocusWindow(long hwnd)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (hwnd == 0)
            return false;

        var win = _uiaBackend.TryGetWindowInfo(hwnd);
        if (win is null)
            return false;

        if (WindowsUiaBackend.IsBlockedSecuritySurface(win.ProcessName, win.ExecutablePath, win.ClassName, win.WindowTitle))
            return false;

        if (WindowsUiaBackend.IsKittexOwnApplicationProcess(win.ProcessId, win.ProcessName, win.ExecutablePath) &&
            !(win.ProcessId == Environment.ProcessId && IsAllowedSelfTestWindowInternal(win.HwndValue)))
        {
            return false;
        }

        if (_inputDriver is WindowsDesktopAndCaptureBackend realWinDriver)
            return realWinDriver.TryActivateWindow(win.HwndValue);

        try
        {
            var res = _uiaBackend.ExecuteControlAction(win.HwndValue, "focus", null, null, null, null);
            return res.Ok || _inputDriver.GetForegroundWindowHandle() == win.HwndValue;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        StopActiveSession("disposed");

        if (_ownsUiaBackend && _uiaBackend is IDisposable dispUia)
        {
            try { dispUia.Dispose(); } catch { }
        }
    }

    // ==================== Private Guards, Grants & Monitor Helpers ====================

    private bool IsAllowedSelfTestWindowInternal(long hwnd) =>
        hwnd != 0 && (_allowedSelfTestWindows.ContainsKey(hwnd) || WindowsUiaBackend.IsGlobalAllowedSelfTestWindow(hwnd));

    private UiaWindowSummary RequireWindowSummary(long hwnd) =>
        _uiaBackend.TryGetWindowInfo(hwnd)
        ?? throw new WorkspaceNotFoundException(
            "window_not_found",
            $"Target window '{M8AutomationFormatters.FormatHwndHex(hwnd)}' was not found.");

    private void EnforceSelfControlGuardOrThrow(
        UiaWindowSummary window,
        string traceId,
        string actionKind,
        int tier,
        string? projectId,
        string? taskId,
        string? threadId,
        string? agentRunId)
    {
        if (WindowsUiaBackend.IsKittexOwnApplicationProcess(window.ProcessId, window.ProcessName, window.ExecutablePath) &&
            !(window.ProcessId == Environment.ProcessId && IsAllowedSelfTestWindowInternal(window.HwndValue)))
        {
            RecordDeniedTraceAndThrow(
                traceId,
                actionKind,
                tier,
                window,
                projectId,
                taskId,
                threadId,
                agentRunId,
                "blocked_self_control",
                "Refusing to control Kittex's own window to prevent self-approval click-jacking.");
        }
    }

    private void EnforceSecuritySurfaceGuardOrThrow(
        UiaWindowSummary window,
        string traceId,
        string actionKind,
        int tier,
        string? projectId,
        string? taskId,
        string? threadId,
        string? agentRunId)
    {
        if (WindowsUiaBackend.IsBlockedSecuritySurface(window.ProcessName, window.ExecutablePath, window.ClassName, window.WindowTitle))
        {
            RecordDeniedTraceAndThrow(
                traceId,
                actionKind,
                tier,
                window,
                projectId,
                taskId,
                threadId,
                agentRunId,
                "blocked_security_surface",
                $"Refusing desktop automation on protected OS or credential surface '{window.ProcessName}'.");
        }
    }

    private void RecordDeniedTraceAndThrow(
        string traceId,
        string actionKind,
        int tier,
        UiaWindowSummary? window,
        string? projectId,
        string? taskId,
        string? threadId,
        string? agentRunId,
        string errorCode,
        string summary)
    {
        try
        {
            _ = _store.UpsertComputerUseTrace(new ComputerUseTraceRecord(
                Id: traceId,
                ProjectId: projectId,
                TaskId: taskId,
                ThreadId: threadId,
                AgentRunId: agentRunId,
                ActionKind: actionKind,
                HierarchyTier: tier,
                TargetProcessName: window?.ProcessName ?? "",
                TargetWindowTitle: window?.WindowTitle ?? "",
                TargetHwndHex: window?.HwndHex ?? "",
                LogicalX: null,
                LogicalY: null,
                PhysicalX: null,
                PhysicalY: null,
                DpiScale: window?.DpiScale ?? 1.0,
                ControlName: "",
                ControlType: "",
                AutomationId: "",
                ScreenshotPngRelPath: null,
                ScreenshotSha256: null,
                IndicatorVisible: false,
                Status: "denied",
                ErrorCode: errorCode,
                Summary: summary,
                DetailsJson: "{}",
                CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        }
        catch
        {
        }

        throw new WorkspaceValidationException(errorCode, summary);
    }

    private (string? EnsuredTaskId, ComputerUseTraceRecord? PausedTrace, WorkApprovalRecord? PendingApproval) CheckOrPauseForWindowGrant(
        string traceId,
        string actionKind,
        int hierarchyTier,
        UiaWindowSummary window,
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        string? agentRunId,
        string operationId,
        WorkExecutionPolicy policy,
        bool pauseOnMissingGrant,
        string? explicitGrantId,
        string detailsJson,
        string approvalReason)
    {
        var (decision, matchedGrant) = _store.EvaluateAndConsumeComputerUseGrant(
            projectId,
            threadId,
            window.HwndValue,
            window.ProcessName,
            window.ExecutablePath,
            operationId,
            taskId);

        if (decision == ComputerUseGrantDecision.Deny)
        {
            RecordDeniedTraceAndThrow(
                traceId,
                actionKind,
                hierarchyTier,
                window,
                projectId,
                taskId,
                threadId,
                agentRunId,
                "permission_denied",
                $"Computer Use access to '{FormatWindowDisplayLabel(window)}' ({window.ProcessName}) was denied.");
        }

        bool isAllowed = decision == ComputerUseGrantDecision.Allow || !string.IsNullOrWhiteSpace(explicitGrantId);
        if (isAllowed && (policy != WorkExecutionPolicy.PlanFirst || matchedGrant is not null || !string.IsNullOrWhiteSpace(explicitGrantId) || IsPlanApprovedOnTask(taskId)))
        {
            return (taskId, null, null);
        }

        var paused = CreatePausedGrantOutcome(
            traceId,
            actionKind,
            hierarchyTier,
            window,
            projectId,
            taskId,
            stepId,
            threadId,
            agentRunId,
            detailsJson,
            pauseOnMissingGrant,
            approvalReason);

        return (paused.EnsuredTaskId, paused.PausedTrace, paused.PendingApproval);
    }

    private (string? EnsuredTaskId, ComputerUseTraceRecord? PausedTrace, WorkApprovalRecord? PendingApproval) CheckOrPauseForFullDesktopGrant(
        string traceId,
        string actionKind,
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        string? agentRunId,
        string operationId,
        WorkExecutionPolicy policy,
        bool pauseOnMissingGrant,
        string? explicitGrantId,
        string detailsJson)
    {
        var (decision, matchedGrant) = _store.EvaluateAndConsumeComputerUseGrant(
            projectId,
            threadId,
            0,
            "",
            "",
            operationId,
            taskId);

        if (decision == ComputerUseGrantDecision.Deny)
        {
            RecordDeniedTraceAndThrow(
                traceId,
                actionKind,
                LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                null,
                projectId,
                taskId,
                threadId,
                agentRunId,
                "permission_denied",
                "Full-desktop Computer Use access was denied.");
        }

        bool isAllowed = decision == ComputerUseGrantDecision.Allow || !string.IsNullOrWhiteSpace(explicitGrantId);
        if (isAllowed && (policy != WorkExecutionPolicy.PlanFirst || matchedGrant is not null || !string.IsNullOrWhiteSpace(explicitGrantId) || IsPlanApprovedOnTask(taskId)))
        {
            return (taskId, null, null);
        }

        var paused = CreatePausedGrantOutcome(
            traceId,
            actionKind,
            LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
            window: null,
            projectId,
            taskId,
            stepId,
            threadId,
            agentRunId,
            detailsJson,
            pauseOnMissingGrant,
            reason: $"Allow Kittex full-desktop Computer Use ('{actionKind}')?");

        return (paused.EnsuredTaskId, paused.PausedTrace, paused.PendingApproval);
    }

    private (string? EnsuredTaskId, ComputerUseTraceRecord PausedTrace, WorkApprovalRecord? PendingApproval) CreatePausedGrantOutcome(
        string traceId,
        string actionKind,
        int hierarchyTier,
        UiaWindowSummary? window,
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        string? agentRunId,
        string detailsJson,
        bool pauseOnMissingGrant,
        string reason)
    {
        if (!pauseOnMissingGrant)
        {
            RecordDeniedTraceAndThrow(
                traceId,
                actionKind,
                hierarchyTier,
                window,
                projectId,
                taskId,
                threadId,
                agentRunId,
                "permission_denied",
                reason);
        }

        WorkApprovalRecord? approval = null;
        string? ensuredTaskId = taskId;

        // Rootless & unbound FK invariant: ONLY call CreatePendingApproval when projectId is non-empty!
        if (!string.IsNullOrWhiteSpace(projectId) && _coordinator is not null)
        {
            string defaultTaskTitle = window is not null
                ? $"Computer Use: {window.ProcessName}"
                : $"Computer Use: {actionKind}";

            var ensuredTask = _store.EnsureWorkTaskForAutomation(projectId, taskId, threadId, defaultTaskTitle);
            if (ensuredTask is not null)
            {
                ensuredTaskId = ensuredTask.Id;
                string? validStepId = !string.IsNullOrWhiteSpace(stepId) &&
                                      _store.GetWorkStep(stepId) is { } s &&
                                      string.Equals(s.TaskId, ensuredTask.Id, StringComparison.Ordinal)
                    ? s.Id
                    : null;

                string grantLabel = window is not null
                    ? (!string.IsNullOrWhiteSpace(window.ExecutablePath) ? window.ExecutablePath : $"{window.ProcessName} ({window.HwndHex})")
                    : "Full Desktop";

                string? exeDir = !string.IsNullOrWhiteSpace(window?.ExecutablePath)
                    ? Path.GetDirectoryName(window!.ExecutablePath)
                    : null;

                approval = _coordinator.CreatePendingApproval(
                    projectId: projectId!,
                    taskId: ensuredTask.Id,
                    stepId: validStepId,
                    request: new CodexApprovalRequest(
                        RequestIdKey: $"computer_use:{traceId}",
                        Kind: CodexApprovalKind.CommandExecution,
                        ThreadId: threadId ?? "",
                        TurnId: "",
                        ItemId: validStepId ?? traceId,
                        Command: window is not null
                            ? $"{actionKind} -> {FormatWindowDisplayLabel(window)} ({window.ProcessName}, {window.HwndHex})"
                            : $"{actionKind} -> Full Desktop",
                        WorkingDirectory: exeDir,
                        Reason: reason,
                        GrantRoot: grantLabel),
                    source: WorkApprovalSource.LocalWork);
            }
        }

        var pausedTrace = _store.UpsertComputerUseTrace(new ComputerUseTraceRecord(
            Id: traceId,
            ProjectId: projectId,
            TaskId: ensuredTaskId,
            ThreadId: threadId,
            AgentRunId: agentRunId,
            ActionKind: actionKind,
            HierarchyTier: hierarchyTier,
            TargetProcessName: window?.ProcessName ?? "",
            TargetWindowTitle: window?.WindowTitle ?? "",
            TargetHwndHex: window?.HwndHex ?? "",
            LogicalX: null,
            LogicalY: null,
            PhysicalX: null,
            PhysicalY: null,
            DpiScale: window?.DpiScale ?? 1.0,
            ControlName: "",
            ControlType: "",
            AutomationId: "",
            ScreenshotPngRelPath: null,
            ScreenshotSha256: null,
            IndicatorVisible: false,
            Status: "awaiting_approval",
            ErrorCode: "approval_required",
            Summary: reason,
            DetailsJson: detailsJson,
            CreatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        return (ensuredTaskId, pausedTrace, approval);
    }

    private bool TryDetectBetweenStepFocusOrIntervention(
        string effectiveOwner,
        string? projectId,
        string? taskId,
        UiaWindowSummary? window,
        out string? pausedStatus,
        out string? errorCode,
        out string? summary)
    {
        pausedStatus = null;
        errorCode = null;
        summary = null;

        long nowUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long? expectedHwnd = null;
        (int X, int Y)? expectedCursor = null;
        bool usedInMemoryContinuity = false;

        if (_sessionContinuity.TryGetValue(effectiveOwner, out var inMem) &&
            nowUtc - inMem.RecordedUtcMs <= SessionContinuityMaxAgeMs)
        {
            usedInMemoryContinuity = true;
            expectedHwnd = inMem.TargetHwnd;
            expectedCursor = inMem.LastSynthesizedCursor;
        }
        else if (window is not null)
        {
            var recentTraces = _store.ListComputerUseTraces(projectId, taskId, limit: 25);
            var lastTrace = recentTraces.Count > 0 ? recentTraces[^1] : null;
            if (lastTrace is not null &&
                !string.Equals(lastTrace.Id, _activeRunningTraceId, StringComparison.Ordinal) &&
                lastTrace.HierarchyTier == LeastPrivilegeToolHierarchy.Tier5PixelComputerUse &&
                lastTrace.ActionKind is not "screen_capture" &&
                string.Equals(lastTrace.Status, "completed", StringComparison.Ordinal) &&
                nowUtc - lastTrace.CreatedUtc <= SessionContinuityMaxAgeMs &&
                string.Equals(lastTrace.TargetHwndHex, window.HwndHex, StringComparison.OrdinalIgnoreCase))
            {
                expectedHwnd = window.HwndValue;
                if (lastTrace.PhysicalX is { } px && lastTrace.PhysicalY is { } py)
                {
                    expectedCursor = (px, py);
                }
            }
        }

        if (window is not null && expectedHwnd == window.HwndValue)
        {
            long fg = _inputDriver.GetForegroundWindowHandle();
            if (fg != 0 && fg != window.HwndValue)
            {
                pausedStatus = "paused_focus_changed";
                errorCode = "unexpected_focus_change";
                summary = $"Paused Computer Use: foreground window changed unexpectedly from '{FormatWindowDisplayLabel(window)}' ({window.HwndHex}) to 0x{(ulong)fg:X}.";
                return true;
            }
        }

        if (expectedCursor is { } expPt &&
            (usedInMemoryContinuity ||
             _inputDriver is not WindowsDesktopAndCaptureBackend winCursorBackend ||
             winCursorBackend.CanQueryLivePhysicalCursor()))
        {
            var curPt = _inputDriver.GetCursorPhysicalPosition();
            double dist = ComputeCursorDistance(curPt, expPt);
            if (dist > WindowsDesktopAndCaptureBackend.CursorInterventionThresholdPx)
            {
                pausedStatus = "paused_user_intervened";
                errorCode = "user_intervention_detected";
                summary = $"Paused Computer Use: physical cursor moved {dist:0.0} px from last synthesized position ({expPt.X}, {expPt.Y}).";
                return true;
            }
        }

        return false;
    }

    private ComputerUseActionOutcome CompleteWithAutoPause(
        ComputerUseTraceRecord runningTrace,
        DesktopLockLease lease,
        string sessionOwnerId,
        string? taskId,
        string status,
        string errorCode,
        string summary,
        DesktopCoordMapping? startMapping,
        DesktopCoordMapping? endMapping)
    {
        Interlocked.Exchange(ref _pendingServiceInterventionFlag, 0);
        if (_inputDriver is WindowsDesktopAndCaptureBackend winPauseBackend)
        {
            winPauseBackend.ClearExternalUserInterventionSignal();
        }

        _sessionContinuity.TryRemove(sessionOwnerId, out _);
        SafeHideIndicator(ActiveControlIndicator);
        lease.Dispose();

        var pausedTrace = _store.UpsertComputerUseTrace(runningTrace with
        {
            IndicatorVisible = false,
            Status = status,
            ErrorCode = errorCode,
            Summary = summary
        });

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            try
            {
                if (_store.GetWorkTask(taskId) is { Status: WorkTaskStatus.Running })
                {
                    _ = _store.SetWorkTaskStatus(
                        taskId,
                        WorkTaskStatus.Paused,
                        historyEventKind: status,
                        historySummary: summary);
                }
            }
            catch
            {
            }
        }

        return new ComputerUseActionOutcome(
            Ok: false,
            PausedForApproval: false,
            PausedForFocusOrIntervention: true,
            Status: status,
            ErrorCode: errorCode,
            Summary: summary,
            Trace: pausedTrace,
            Coordinates: startMapping,
            EndCoordinates: endMapping);
    }

    private ScreenCaptureResult? TryCapturePostActionScreenshotBestEffort(
        UiaWindowSummary? window,
        DesktopCoordMapping? startMapping,
        DesktopCoordMapping? endMapping)
    {
        try
        {
            var activePt = endMapping ?? startMapping;
            if (window is not null)
            {
                (int X, int Y)? relPt = activePt is not null
                    ? (activePt.PhysicalX - window.Left, activePt.PhysicalY - window.Top)
                    : null;
                return _captureBackend.CaptureWindow(_store, window.HwndValue, highlightRect: null, highlightPoint: relPt);
            }

            (int X, int Y)? dispPt = activePt is not null ? (activePt.PhysicalX, activePt.PhysicalY) : null;
            return _captureBackend.CaptureDisplay(_store, 0, highlightRect: null, highlightPoint: dispPt);
        }
        catch
        {
            return null;
        }
    }

    private DesktopCoordMapping BuildFallbackCenterCoord(UiaWindowSummary? window, double dpiScale)
    {
        if (window is not null)
        {
            int centerLogicalX = Math.Max(1, (int)Math.Round((window.Width / 2.0) / Math.Max(0.25, dpiScale)));
            int centerLogicalY = Math.Max(1, (int)Math.Round((window.Height / 2.0) / Math.Max(0.25, dpiScale)));
            return _inputDriver.MapCoordinates(centerLogicalX, centerLogicalY, window.Left, window.Top, dpiScale);
        }

        var cur = _inputDriver.GetCursorPhysicalPosition();
        return _inputDriver.MapCoordinates(cur.X, cur.Y, 0, 0, 1.0);
    }

    private uint ReadLatestBaselineTick() =>
        (_inputDriver as WindowsDesktopAndCaptureBackend)?.LastSynthesizedInputTickMs
        ?? _inputDriver.GetLastInputTickMs();

    private void SetActiveRunningTrace(string traceId, CancellationTokenSource? cts)
    {
        lock (_stateGate)
        {
            _activeRunningTraceId = traceId;
            _activeSessionCts = cts;
        }
    }

    private void ClearActiveRunningTrace(string traceId)
    {
        lock (_stateGate)
        {
            if (string.Equals(_activeRunningTraceId, traceId, StringComparison.Ordinal))
            {
                _activeRunningTraceId = null;
                _activeSessionCts = null;
            }
        }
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

    private static bool TryShowIndicatorForWindow(IActiveControlIndicator? indicator, UiaWindowSummary window, string label)
    {
        if (indicator is null)
            return false;

        try
        {
            indicator.ShowForBounds(
                window.Left,
                window.Top,
                Math.Max(1, window.Width),
                Math.Max(1, window.Height),
                label);
            return indicator.IsVisible;
        }
        catch
        {
            return false;
        }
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

    private static double ComputeCursorDistance((int X, int Y) a, (int X, int Y) b)
    {
        double dx = (double)a.X - b.X;
        double dy = (double)a.Y - b.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static string ResolveSessionOwnerId(
        string? explicitOwner,
        string? agentRunId,
        string? taskId,
        string? threadId,
        string? projectId)
    {
        if (!string.IsNullOrWhiteSpace(explicitOwner))
            return explicitOwner.Trim();
        if (!string.IsNullOrWhiteSpace(agentRunId))
            return $"run:{agentRunId}";
        if (!string.IsNullOrWhiteSpace(taskId))
            return $"task:{taskId}";
        if (!string.IsNullOrWhiteSpace(threadId))
            return $"thread:{threadId}";
        if (!string.IsNullOrWhiteSpace(projectId))
            return $"project:{projectId}";
        return "default_desktop_session";
    }

    private static string FormatWindowDisplayLabel(UiaWindowSummary window) =>
        !string.IsNullOrWhiteSpace(window.WindowTitle) ? window.WindowTitle : window.ProcessName;

    private static int CountTreeNodes(UiaControlNode node)
    {
        int count = 1;
        foreach (var child in node.Children)
            count += CountTreeNodes(child);
        return count;
    }

    private static string NormalizeUiaActionName(string? rawAction)
    {
        if (string.IsNullOrWhiteSpace(rawAction))
            throw new WorkspaceValidationException("invalid_argument", "UIA action is required.");

        return WorkspaceFormatters.NormalizeToken(rawAction) switch
        {
            "invoke" or "click" or "press" => "invoke",
            "setvalue" or "value" => "set_value",
            "focus" or "setfocus" => "focus",
            "toggle" => "toggle",
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported UIA action '{rawAction}'.")
        };
    }

    private static string NormalizeCaptureScope(string? rawScope, long? hwnd)
    {
        if (string.IsNullOrWhiteSpace(rawScope))
            return hwnd is not null and not 0 ? "window" : "display";

        return WorkspaceFormatters.NormalizeToken(rawScope) switch
        {
            "window" or "hwnd" or "app" => "window",
            "display" or "screen" or "monitor" or "desktop" => "display",
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported screen capture scope '{rawScope}'.")
        };
    }

    private static string NormalizeComputerUseActionName(string? rawAction)
    {
        if (string.IsNullOrWhiteSpace(rawAction))
            throw new WorkspaceValidationException("invalid_argument", "Computer Use action is required.");

        return WorkspaceFormatters.NormalizeToken(rawAction) switch
        {
            "move" or "movecursor" or "hover" => "move",
            "click" or "leftclick" => "click",
            "doubleclick" => "double_click",
            "rightclick" or "contextclick" => "right_click",
            "drag" or "mousedrag" => "drag",
            "scroll" or "wheel" => "scroll",
            "type" or "typetext" or "input" => "type",
            "key" or "keypress" or "chord" or "hotkey" => "key",
            "screenshot" or "capture" => "screenshot",
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported Computer Use action '{rawAction}'.")
        };
    }

    private static void ValidateComputerUseArguments(string normalizedAction, ComputerUseActionRequest req)
    {
        switch (normalizedAction)
        {
            case "move" or "click" or "double_click" or "right_click":
                if (!req.X.HasValue || !req.Y.HasValue)
                    throw new WorkspaceValidationException("invalid_argument", $"Coordinates 'x' and 'y' are required for Computer Use '{normalizedAction}'.");
                break;

            case "drag":
                if (!req.X.HasValue || !req.Y.HasValue || !req.EndX.HasValue || !req.EndY.HasValue)
                    throw new WorkspaceValidationException("invalid_argument", "Start ('x', 'y') and end ('endX', 'endY') coordinates are required for Computer Use 'drag'.");
                break;

            case "type":
                if (req.Text is null)
                    throw new WorkspaceValidationException("invalid_argument", "Property 'text' is required for Computer Use 'type'.");
                break;

            case "key":
                if (string.IsNullOrWhiteSpace(req.Key))
                    throw new WorkspaceValidationException("invalid_argument", "Property 'key' is required for Computer Use 'key'.");
                // Validate chord upfront (blocks Ctrl+Alt+Del / Win+L even on mock drivers!)
                _ = WindowsDesktopAndCaptureBackend.ParseAndValidateKeyChord(req.Key);
                break;
        }
    }

    private static string BuildCompletedActionSummary(
        string action,
        UiaWindowSummary? window,
        DesktopCoordMapping? start,
        DesktopCoordMapping? end,
        ComputerUseActionRequest req)
    {
        string targetSuffix = window is not null
            ? $" on '{FormatWindowDisplayLabel(window)}'"
            : " on desktop";

        return action switch
        {
            "move" => $"Moved cursor to logical ({start!.LogicalX}, {start.LogicalY}) -> physical ({start.PhysicalX}, {start.PhysicalY}) @ {start.DpiScale:0.##}x{targetSuffix}.",
            "click" => $"Clicked ({req.Button}) at logical ({start!.LogicalX}, {start.LogicalY}) -> physical ({start.PhysicalX}, {start.PhysicalY}) @ {start.DpiScale:0.##}x{targetSuffix}.",
            "double_click" => $"Double-clicked ({req.Button}) at logical ({start!.LogicalX}, {start.LogicalY}) -> physical ({start.PhysicalX}, {start.PhysicalY}) @ {start.DpiScale:0.##}x{targetSuffix}.",
            "right_click" => $"Right-clicked at logical ({start!.LogicalX}, {start.LogicalY}) -> physical ({start.PhysicalX}, {start.PhysicalY}) @ {start.DpiScale:0.##}x{targetSuffix}.",
            "drag" => $"Dragged from physical ({start!.PhysicalX}, {start.PhysicalY}) to ({end!.PhysicalX}, {end.PhysicalY}){targetSuffix}.",
            "scroll" => $"Scrolled ({req.DeltaX}, {req.DeltaY}) at physical ({start!.PhysicalX}, {start.PhysicalY}){targetSuffix}.",
            "type" => $"Typed {(req.Text?.Length ?? 0)} character(s){targetSuffix}.",
            "key" => $"Sent key chord '{req.Key}'{targetSuffix}.",
            _ => $"Completed Computer Use '{action}'{targetSuffix}."
        };
    }

    private static string SerializeStoredTracePayload(StoredTracePayload payload) =>
        JsonSerializer.Serialize(payload, WireJsonOptions);

    private static StoredTracePayload? TryDeserializeTracePayload(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            return JsonSerializer.Deserialize<StoredTracePayload>(json, WireJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeNullable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // ==================== JSON Argument Readers ====================

    private static bool HasJsonProperty(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var el) && el.ValueKind != JsonValueKind.Null;

    private static string? ReadJsonString(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var el))
            return null;

        return el.ValueKind switch
        {
            JsonValueKind.String => el.GetString(),
            JsonValueKind.Number => el.GetRawText(),
            _ => null
        };
    }

    private static long ReadRequiredJsonHwnd(JsonElement obj, string name)
    {
        long? parsed = TryReadOptionalJsonHwnd(obj, name);
        return parsed is { } h && h != 0
            ? h
            : throw new WorkspaceValidationException("invalid_argument", $"Valid window handle '{name}' is required.");
    }

    private static long? TryReadOptionalJsonHwnd(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long numVal))
            return numVal == 0 ? null : numVal;

        if (el.ValueKind == JsonValueKind.String)
        {
            string? raw = el.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                return null;
            return M8AutomationFormatters.ParseHwnd(raw);
        }

        throw new WorkspaceValidationException("invalid_argument", $"Invalid window handle property '{name}'.");
    }

    private static int ReadJsonInt(JsonElement obj, string name, int defaultValue) =>
        ReadOptionalJsonInt(obj, name) ?? defaultValue;

    private static int? ReadOptionalJsonInt(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;

        if (el.ValueKind == JsonValueKind.Number)
        {
            if (el.TryGetInt32(out int val))
                return val;
            if (el.TryGetDouble(out double d) && double.IsFinite(d))
                return (int)Math.Round(d);
        }

        if (el.ValueKind == JsonValueKind.String &&
            int.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
        {
            return parsed;
        }

        return null;
    }

    private static double? ReadOptionalJsonDouble(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;

        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double d) && double.IsFinite(d))
            return d;

        if (el.ValueKind == JsonValueKind.String &&
            double.TryParse(el.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            return parsed;
        }

        return null;
    }

    private static bool ReadJsonBool(JsonElement obj, string name, bool defaultValue)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return defaultValue;

        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(el.GetString(), out bool b) => b,
            _ => defaultValue
        };
    }

    // ==================== Focus & Intervention Monitor ====================

    private sealed class FocusAndInterventionMonitor(
        IDesktopInputDriver inputDriver,
        UiaWindowSummary? expectedWindow,
        (int X, int Y) initialCursor,
        uint initialInputTick,
        Func<bool>? externalInterventionCheck = null)
    {
        private readonly (int Left, int Top)? _initialWindowOrigin = expectedWindow is not null
            ? (expectedWindow.Left, expectedWindow.Top)
            : null;
        private (int X, int Y) _expectedCursor = initialCursor;
        private uint _baselineInputTick = initialInputTick;

        public string? TriggeredStatus { get; private set; }
        public string? TriggeredErrorCode { get; private set; }
        public string? TriggeredSummary { get; private set; }

        public void RefreshExpectedState((int X, int Y)? explicitCursor)
        {
            if (inputDriver is WindowsDesktopAndCaptureBackend winBackend)
            {
                if (winBackend.LastSynthesizedInputTickMs is { } synthTick)
                {
                    _baselineInputTick = synthTick;
                }

                if (winBackend.LastSynthesizedPhysicalPoint is { } synthPt)
                {
                    _expectedCursor = synthPt;
                }
                else if (explicitCursor.HasValue)
                {
                    _expectedCursor = explicitCursor.Value;
                }
            }
            else if (explicitCursor is { } targetPt)
            {
                // For injected mock drivers: accept either unchanged stub cursor or target-aligned cursor,
                // while preserving unexpected cursor jumps so intervention tests still trigger cleanly.
                var cur = inputDriver.GetCursorPhysicalPosition();
                if (ComputeCursorDistance(cur, targetPt) <= WindowsDesktopAndCaptureBackend.CursorInterventionThresholdPx)
                {
                    _expectedCursor = cur;
                }
                else if (ComputeCursorDistance(cur, _expectedCursor) > WindowsDesktopAndCaptureBackend.CursorInterventionThresholdPx)
                {
                    _expectedCursor = targetPt;
                }
            }
        }

        public bool CheckTriggered()
        {
            if (TriggeredStatus is not null)
                return true;

            // Sync latest post-SendInput baseline from WindowsDesktopAndCaptureBackend first
            var winBackend = inputDriver as WindowsDesktopAndCaptureBackend;
            if (winBackend?.LastSynthesizedInputTickMs is { } latestSynthTick)
            {
                _baselineInputTick = latestSynthTick;
            }
            if (winBackend?.LastSynthesizedPhysicalPoint is { } latestSynthCursor)
            {
                _expectedCursor = latestSynthCursor;
            }

            // 1. Explicit external intervention signal or emergency stop chord check
            if (externalInterventionCheck?.Invoke() == true || inputDriver.IsEmergencyStopChordPressed())
            {
                TriggeredStatus = "paused_user_intervened";
                TriggeredErrorCode = "user_intervention_detected";
                TriggeredSummary = "Paused Computer Use: user intervention or emergency stop chord detected.";
                return true;
            }

            // 2. Unexpected foreground window focus change or external window movement check (when window-scoped)
            if (expectedWindow is not null)
            {
                long fg = inputDriver.GetForegroundWindowHandle();
                if (fg != 0 && fg != expectedWindow.HwndValue)
                {
                    TriggeredStatus = "paused_focus_changed";
                    TriggeredErrorCode = "unexpected_focus_change";
                    TriggeredSummary = $"Paused Computer Use: foreground window changed unexpectedly from '{FormatWindowDisplayLabel(expectedWindow)}' ({expectedWindow.HwndHex}) to 0x{(ulong)fg:X}.";
                    return true;
                }

                if (winBackend is not null &&
                    _initialWindowOrigin is { } initOrigin &&
                    WindowsDesktopAndCaptureBackend.TryGetLiveWindowOrigin(expectedWindow.HwndValue, out var liveOrigin))
                {
                    double winShift = ComputeCursorDistance(liveOrigin, initOrigin);
                    if (winShift > WindowsDesktopAndCaptureBackend.CursorInterventionThresholdPx)
                    {
                        TriggeredStatus = "paused_user_intervened";
                        TriggeredErrorCode = "user_intervention_detected";
                        TriggeredSummary = $"Paused Computer Use: target window '{FormatWindowDisplayLabel(expectedWindow)}' moved unexpectedly by {winShift:0.0} px during active control.";
                        return true;
                    }
                }
            }

            // 3. Physical cursor movement > 12 px check
            var curPos = inputDriver.GetCursorPhysicalPosition();
            double cursorDist = ComputeCursorDistance(curPos, _expectedCursor);
            if (cursorDist > WindowsDesktopAndCaptureBackend.CursorInterventionThresholdPx)
            {
                TriggeredStatus = "paused_user_intervened";
                TriggeredErrorCode = "user_intervention_detected";
                TriggeredSummary = $"Paused Computer Use: physical cursor moved {cursorDist:0.0} px away from synthesized target ({_expectedCursor.X}, {_expectedCursor.Y}).";
                return true;
            }

            // 4. Last input tick advanced > 60 ms beyond Kittex's post-SendInput baseline
            uint currentTick = inputDriver.GetLastInputTickMs();
            uint tickDelta = unchecked(currentTick - _baselineInputTick);
            if (tickDelta > WindowsDesktopAndCaptureBackend.PostSendInputGraceWindowMs && tickDelta < 0x80000000u)
            {
                if (winBackend is null || !winBackend.IsWithinPostSendInputGraceWindow())
                {
                    TriggeredStatus = "paused_user_intervened";
                    TriggeredErrorCode = "user_intervention_detected";
                    TriggeredSummary = $"Paused Computer Use: external keyboard or mouse input detected ({tickDelta} ms past synthesized input baseline).";
                    return true;
                }
            }

            return false;
        }
    }

    private sealed record SessionContinuitySnapshot(
        long? TargetHwnd,
        (int X, int Y)? LastSynthesizedCursor,
        long RecordedUtcMs);

    private sealed record StoredTracePayload(
        string Kind,
        string OperationId,
        string? StepId = null,
        string? ExecutablePath = null,
        int? ProcessId = null,
        long? Hwnd = null,
        int? MaxDepth = null,
        int? MaxNodes = null,
        string? UiaAction = null,
        string? AutomationId = null,
        string? ControlName = null,
        string? ControlType = null,
        string? ValueText = null,
        string? Scope = null,
        int? DisplayIndex = null,
        int? HighlightX = null,
        int? HighlightY = null,
        string? ComputerAction = null,
        int? X = null,
        int? Y = null,
        int? EndX = null,
        int? EndY = null,
        int? DeltaX = null,
        int? DeltaY = null,
        string? Button = null,
        string? Text = null,
        string? Key = null,
        double? DpiScale = null,
        int? Steps = null,
        bool? CaptureScreenshot = null,
        bool? ActivateWindow = null,
        string? SessionOwnerId = null);

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}
