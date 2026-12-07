global using WorkModelToolDefinition = Kittex.Core.ChatToolDefinition;

using System.Globalization;
using System.Text.Json;

namespace Kittex.Core;

// ==================== Browser Enums & DTOs ====================

public enum BrowserSessionStatus
{
    Disconnected,
    Connected,
    TakeoverActive,
    AwaitingUserHandoff,
    AwaitingSubmissionApproval,
    Stopped,
    Faulted
}

public enum BrowserSensitiveKind
{
    None,
    Signin,
    Captcha,
    TwoFactor,
    ConsequentialSubmit
}

public sealed record BrowserSessionRecord(
    string Id,
    string? ProjectId,
    string? ThreadId,
    string ProfileName,
    string UserDataDir,
    string BrowserExecutable,
    string CdpEndpointUrl,
    int CdpPort,
    int? BrowserPid,
    bool IsManagedProcess,
    BrowserSessionStatus Status,
    string? ActiveTabId,
    string ActiveUrl,
    string ActiveTitle,
    string? TakeoverReason,
    string? PendingApprovalId,
    string? PendingSubmissionJson,
    string? LastSnapshotPngRelPath,
    string? LastSnapshotSha256,
    string? LastErrorCode,
    string? LastErrorMessage,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record BrowserNavigationEntryRecord(
    string Id,
    string SessionId,
    string TabId,
    int Ordinal,
    string Url,
    string Title,
    string TransitionKind,
    string DomSummary,
    string? SnapshotPngRelPath,
    string? SnapshotSha256,
    BrowserSensitiveKind SensitiveKind,
    long CreatedUtc);

public sealed record BrowserTabInfo(
    string TabId,
    string Url,
    string Title,
    string WebSocketDebuggerUrl,
    bool IsActive);

public sealed record BrowserInteractiveElement(
    string RefId,
    string TagName,
    string Role,
    string Name,
    string Selector,
    string InputType,
    string RedactedValuePreview,
    bool IsSensitiveInput,
    bool IsConsequentialSubmit,
    ArtifactRect Bounds);

public sealed record BrowserPageInspection(
    string SessionId,
    string TabId,
    string Url,
    string Title,
    string TextExcerpt,
    BrowserSensitiveKind SensitiveKind,
    string? SensitiveReason,
    IReadOnlyList<BrowserInteractiveElement> Elements,
    string? SnapshotPngRelPath,
    string? SnapshotSha256);

public sealed record ConsequentialSubmissionPreview(
    string PreviewId,
    string SessionId,
    string TabId,
    string HttpMethod,
    string DestinationOrigin,
    string DestinationUrl,
    string ActionLabel,
    IReadOnlyDictionary<string, string> SanitizedFields,
    string? SnapshotPngRelPath);

public interface IBrowserCdpTransport : IAsyncDisposable
{
    Task<IReadOnlyList<BrowserTabInfo>> ListTabsAsync(string endpointBaseUrl, CancellationToken ct = default);
    Task<BrowserTabInfo> OpenNewTabAsync(string endpointBaseUrl, string? url, CancellationToken ct = default);
    Task ActivateTabAsync(string endpointBaseUrl, string tabId, CancellationToken ct = default);
    Task CloseTabAsync(string endpointBaseUrl, string tabId, CancellationToken ct = default);
    Task ConnectTabWebSocketAsync(string webSocketDebuggerUrl, CancellationToken ct = default);
    Task<JsonElement> SendCdpCommandAsync(string method, object? parameters, CancellationToken ct = default);
    bool IsConnected { get; }
}

// ==================== Computer Use, UIA & Screen Capture Enums, DTOs & Drivers ====================

public enum ComputerUseGrantScopeKind
{
    Once,
    AppWindow,
    ProcessExecutable,
    FullDesktop,
    Task
}

public enum ComputerUseGrantDecision
{
    Allow,
    Deny
}

public sealed record ComputerUseGrantRecord(
    string Id,
    string? ProjectId,
    string? ThreadId,
    string? TaskId,
    ComputerUseGrantScopeKind ScopeKind,
    ComputerUseGrantDecision Decision,
    string ProcessName,
    string ExecutablePath,
    string WindowTitlePattern,
    string HwndHex,
    string? OperationId,
    bool Consumed,
    bool Revoked,
    string Reason,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record ComputerUseTraceRecord(
    string Id,
    string? ProjectId,
    string? TaskId,
    string? ThreadId,
    string? AgentRunId,
    string ActionKind,
    int HierarchyTier,
    string TargetProcessName,
    string TargetWindowTitle,
    string TargetHwndHex,
    int? LogicalX,
    int? LogicalY,
    int? PhysicalX,
    int? PhysicalY,
    double DpiScale,
    string ControlName,
    string ControlType,
    string AutomationId,
    string? ScreenshotPngRelPath,
    string? ScreenshotSha256,
    bool IndicatorVisible,
    string Status,
    string? ErrorCode,
    string Summary,
    string DetailsJson,
    long CreatedUtc);

public sealed record UiaWindowSummary(
    string HwndHex,
    long HwndValue,
    int ProcessId,
    string ProcessName,
    string ExecutablePath,
    string WindowTitle,
    string ClassName,
    int Left,
    int Top,
    int Width,
    int Height,
    double DpiScale,
    bool IsForeground);

public sealed record UiaControlNode(
    string RuntimeOrPathId,
    string ControlType,
    string Name,
    string AutomationId,
    string ClassName,
    int Left,
    int Top,
    int Width,
    int Height,
    bool IsEnabled,
    bool IsOffscreen,
    bool IsPassword,
    IReadOnlyList<string> SupportedPatterns,
    IReadOnlyList<UiaControlNode> Children);

public sealed record ScreenCaptureResult(
    byte[] PngBytes,
    string Sha256,
    string RelativeBlobPath,
    int WidthPx,
    int HeightPx,
    int OriginPhysicalX,
    int OriginPhysicalY,
    double DpiScale,
    string ScopeKind,
    string? TargetHwndHex,
    string? TargetWindowTitle,
    bool IndicatorActive);

public sealed record DesktopCoordMapping(
    int LogicalX,
    int LogicalY,
    int PhysicalX,
    int PhysicalY,
    int NormalizedAbsX,
    int NormalizedAbsY,
    double DpiScale);

public interface IDesktopInputDriver
{
    DesktopCoordMapping MapCoordinates(int logicalX, int logicalY, int originPhysicalX, int originPhysicalY, double dpiScale);
    (int X, int Y) GetCursorPhysicalPosition();
    uint GetLastInputTickMs();
    long GetForegroundWindowHandle();
    bool IsEmergencyStopChordPressed();
    Task MoveCursorAsync(DesktopCoordMapping target, CancellationToken ct = default);
    Task ClickAsync(DesktopCoordMapping target, string button, int clickCount, CancellationToken ct = default);
    Task DragAsync(DesktopCoordMapping start, DesktopCoordMapping end, int steps, CancellationToken ct = default);
    Task ScrollAsync(DesktopCoordMapping target, int deltaX, int deltaY, CancellationToken ct = default);
    Task TypeTextAsync(string text, Func<bool>? checkAbortBeforeChar, CancellationToken ct = default);
    Task SendKeyChordAsync(string chord, CancellationToken ct = default);
}

public sealed record UiaActionOutcome(
    bool Ok,
    string Action,
    string ControlName,
    string ControlType,
    string AutomationId,
    string? CurrentValuePreview,
    string? ToggleState,
    ArtifactRect? Bounds,
    string? ErrorCode,
    string Summary);

public interface IUiaBackend
{
    IReadOnlyList<UiaWindowSummary> ListTopLevelWindows(bool includeMinimized = false);
    UiaWindowSummary? TryGetWindowInfo(long hwnd);
    UiaControlNode InspectWindowTree(long hwnd, int maxDepth = 4, int maxNodes = 120);
    UiaActionOutcome ExecuteControlAction(long hwnd, string action, string? automationId, string? controlName, string? controlType, string? valueText);
}

public interface IScreenCaptureBackend
{
    ScreenCaptureResult CaptureWindow(WorkspaceStore store, long hwnd, ArtifactRect? highlightRect = null, (int X, int Y)? highlightPoint = null);
    ScreenCaptureResult CaptureDisplay(WorkspaceStore store, int displayIndex = 0, ArtifactRect? highlightRect = null, (int X, int Y)? highlightPoint = null);
}

public interface IActiveControlIndicator : IDisposable
{
    bool IsVisible { get; }
    string ActiveLabel { get; }
    void ShowForBounds(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight, string statusLabel);
    void Hide();
}

// ==================== Host File, PowerShell & Safety Enums & DTOs ====================

public enum HostAccessMode
{
    ScopedGrants,
    ElevatedFullAccess
}

public enum HostCapability
{
    Read,
    Write,
    Organize,
    Delete,
    Execute,
    PowerShell
}

public enum HostGrantScopeKind
{
    Once,
    Directory,
    ElevatedFullAccess,
    Task
}

public sealed record HostAccessPolicyRecord(
    string ScopeKey,
    string? ProjectId,
    string? ThreadId,
    HostAccessMode Mode,
    bool WarningAcknowledged,
    long UpdatedUtc);

public sealed record HostAccessGrantRecord(
    string Id,
    string? ProjectId,
    string? ThreadId,
    string? TaskId,
    HostGrantScopeKind ScopeKind,
    HostCapability Capability,
    WorkGrantDecision Decision,
    string ResolvedHostPath,
    string? OperationId,
    bool DestructiveConfirmed,
    bool Consumed,
    bool Revoked,
    string Reason,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record HostActionJournalRecord(
    string Id,
    string? ProjectId,
    string? TaskId,
    string? StepId,
    string? ThreadId,
    string OperationId,
    string Category,
    string ActionKind,
    string TargetPath,
    string? SecondaryPath,
    string WorkingDirectory,
    string CommandText,
    string ExpectedEffects,
    bool IsDestructive,
    string? GrantId,
    string? ApprovalId,
    string? StagingPath,
    string? UndoBackupPath,
    int? Pid,
    int? ExitCode,
    string Stdout,
    string Stderr,
    bool OutputTruncated,
    string? SourceSha256,
    string? ResultSha256,
    string Status,
    string? ErrorCode,
    string Summary,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record HostActionOutcome(
    bool Ok,
    bool PausedForApproval,
    bool PausedForDestructiveConfirm,
    string Status,
    string? ErrorCode,
    string Summary,
    HostActionJournalRecord Journal,
    string? ContentText = null,
    IReadOnlyList<string>? Entries = null,
    string? DiffText = null,
    WorkApprovalRecord? PendingApproval = null);

public sealed record WorkCommandLiveOutputDelta(
    string CommandRunId,
    string JournalId,
    string StreamName,
    string DeltaText,
    bool Truncated)
{
    public WorkCommandLiveDelta ToWorkCommandLiveDelta() =>
        new(CommandRunId, StreamName, DeltaText, Truncated);

    public static implicit operator WorkCommandLiveDelta(WorkCommandLiveOutputDelta delta) =>
        new(delta.CommandRunId, delta.StreamName, delta.DeltaText, delta.Truncated);
}

public sealed record HostFileActionRequest(
    string Action,
    string Path,
    string? DestinationPath = null,
    string? Content = null,
    byte[]? ContentBytes = null,
    IReadOnlyList<string>? Arguments = null,
    string? WorkingDirectory = null,
    string? ProjectId = null,
    string? TaskId = null,
    string? StepId = null,
    string? ThreadId = null,
    string? OperationId = null,
    WorkExecutionPolicy Policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
    bool DestructiveConfirmed = false,
    bool PauseOnMissingGrant = true,
    string? ExplicitGrantId = null,
    int MaxBytes = 262_144,
    int TimeoutMs = 30_000,
    bool PlanApproved = false);

public sealed record HostPowerShellRequest(
    string? Command = null,
    string? ScriptPath = null,
    IReadOnlyList<string>? Arguments = null,
    string? WorkingDirectory = null,
    string ExpectedEffects = "",
    string Shell = "windows_powershell",
    int TimeoutMs = 30_000,
    int MaxOutputBytes = 262_144,
    string? ProjectId = null,
    string? TaskId = null,
    string? StepId = null,
    string? ThreadId = null,
    string? OperationId = null,
    WorkExecutionPolicy Policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
    bool DestructiveConfirmed = false,
    bool PauseOnMissingGrant = true,
    string? ExplicitGrantId = null,
    bool PlanApproved = false);

public sealed record HostPowerShellOutcome(
    bool Ok,
    bool PausedForApproval,
    bool PausedForDestructiveConfirm,
    string Status,
    string? ErrorCode,
    string Summary,
    HostActionJournalRecord Journal,
    WorkCommandRun? MirroredCommandRun = null,
    WorkApprovalRecord? PendingApproval = null);

// ==================== Voice Input Enums, DTOs & Drivers ====================

public enum VoiceTranscriptionMode
{
    Local,
    Provider
}

public sealed record VoiceInputSettingsRecord(
    string ProfileKey,
    string SelectedDeviceId,
    string SelectedDeviceName,
    VoiceTranscriptionMode TranscriptionMode,
    string? ProviderConnectionId,
    bool DisclosureAcknowledgedLocal,
    bool DisclosureAcknowledgedProvider,
    int SilenceTimeoutMs,
    int MaxRecordMs,
    long UpdatedUtc);

public sealed record MicrophoneDeviceInfo(
    string DeviceId,
    string Name,
    int Channels,
    bool IsDefault);

public sealed record VoiceCaptureOutcome(
    byte[] WavBytes,
    int DurationMs,
    double PeakLevel,
    bool TimedOutOnSilence);

public sealed record VoiceDictationResult(
    string TranscriptText,
    string Mode,
    string DeviceId,
    string DeviceName,
    int DurationMs,
    string DisclosureSummary);

public sealed record VoiceInputStatusSnapshot(
    VoiceInputSettingsRecord Settings,
    IReadOnlyList<MicrophoneDeviceInfo> Devices,
    bool IsRecording,
    string LocalDisclosureSummary,
    string ProviderDisclosureSummary);

public interface IVoiceCaptureBackend
{
    IReadOnlyList<MicrophoneDeviceInfo> ListInputDevices();
    Task<VoiceCaptureOutcome> CaptureWavAsync(string deviceId, int maxRecordMs, int silenceTimeoutMs, Action<double>? onLevel, CancellationToken ct = default);
    Task AbortAsync();
}

public interface IVoiceTranscriptionBackend
{
    Task<string> TranscribeLocalAsync(byte[] wavBytes, string stagingDirectory, int timeoutMs, CancellationToken ct = default);
    Task<string> TranscribeProviderAsync(byte[] wavBytes, ChatConnection connection, HttpClient httpClient, string? apiKey, int timeoutMs, CancellationToken ct = default);
}

// ==================== Least-Privilege Tool Hierarchy ====================

public enum LeastPrivilegeTier
{
    ConnectorsAndArtifacts = 1,
    WorkspaceAndHostActions = 2,
    BrowserCdpAutomation = 3,
    WindowsUiAutomation = 4,
    PixelComputerUse = 5
}

public static class LeastPrivilegeToolHierarchy
{
    public const int Tier1ConnectorsAndArtifacts = 1;
    public const int Tier2WorkspaceAndHostActions = 2;
    public const int Tier3BrowserCdpAutomation = 3;
    public const int Tier4WindowsUiAutomation = 4;
    public const int Tier5PixelComputerUse = 5;

    public const string SystemPromptGuidance =
        "Follow Kittex's 5-tier least-privilege tool hierarchy: " +
        "(Tier 1) prefer structured connectors and versioned document artifacts (mcp__*, plugin__*, connector_*, artifact_*) first; " +
        "(Tier 2) prefer direct scoped workspace tools and structured host actions (read_file, edit_file, run_command, host_file, run_powershell) over GUI driving; " +
        "(Tier 3) for web workflows, use structured CDP browser tools (browser_session, browser_navigate, browser_inspect, browser_click, browser_type, browser_fill_form, browser_scroll, browser_screenshot), reusing an already-open session in the current thread/project via browser_session(status) or browser_navigate instead of launching duplicate browser windows unless forceNewSession=true is explicitly requested, and yielding immediately to manual takeover, sensitive sign-in/2FA/CAPTCHA handoffs, and consequential-submission approvals; " +
        "(Tier 4) for native desktop applications, call uia_list_windows first to check for and reuse an already-open application window before launching a new process via host_file or run_powershell, and prefer semantic Windows UI Automation (uia_list_windows, uia_inspect, uia_act) under per-application grants; " +
        "(Tier 5) use pixel-level screen_capture and computer_use coordinate synthesis only when Tiers 1-4 cannot accomplish the step.";

    public static int ClassifyToolTier(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return Tier2WorkspaceAndHostActions;

        string t = toolName.Trim().ToLowerInvariant();

        if (t.StartsWith("mcp__", StringComparison.Ordinal) ||
            t.StartsWith("plugin__", StringComparison.Ordinal) ||
            t.StartsWith("connector_", StringComparison.Ordinal) ||
            t.StartsWith("artifact_", StringComparison.Ordinal))
        {
            return Tier1ConnectorsAndArtifacts;
        }

        if (t is "read_file" or "list_directory" or "search_project" or "edit_file" or
            "run_command" or "compare_revisions" or "update_plan" or "delegate_subagent" or
            "host_file" or "run_powershell")
        {
            return Tier2WorkspaceAndHostActions;
        }

        if (t.StartsWith("browser_", StringComparison.Ordinal))
        {
            return Tier3BrowserCdpAutomation;
        }

        if (t.StartsWith("uia_", StringComparison.Ordinal))
        {
            return Tier4WindowsUiAutomation;
        }

        if (t is "screen_capture" or "computer_use")
        {
            return Tier5PixelComputerUse;
        }

        return Tier2WorkspaceAndHostActions;
    }
}

// ==================== Canonical 15-Tool Catalog (M8ToolCatalog) ====================

public static class M8ToolCatalog
{
    public const string BrowserSession = "browser_session";
    public const string BrowserNavigate = "browser_navigate";
    public const string BrowserInspect = "browser_inspect";
    public const string BrowserClick = "browser_click";
    public const string BrowserType = "browser_type";
    public const string BrowserFillForm = "browser_fill_form";
    public const string BrowserScroll = "browser_scroll";
    public const string BrowserScreenshot = "browser_screenshot";

    public const string UiaListWindows = "uia_list_windows";
    public const string UiaInspect = "uia_inspect";
    public const string UiaAct = "uia_act";

    public const string ScreenCapture = "screen_capture";
    public const string ComputerUse = "computer_use";

    public const string HostFile = "host_file";
    public const string RunPowerShell = "run_powershell";

    private static readonly IReadOnlyList<WorkModelToolDefinition> BrowserTools =
    [
        new(
            BrowserSession,
            "Launch, attach to, inspect tabs/history, switch tabs, or close a dedicated visible Chromium/Edge CDP browser session (reuses an open session in the current thread/project unless forceNewSession=true).",
            """{"type":"object","properties":{"action":{"type":"string","enum":["launch","attach","status","tabs","new_tab","select_tab","close_tab","history","back","forward","close"]},"sessionId":{"type":"string"},"profileName":{"type":"string"},"cdpEndpointUrl":{"type":"string"},"cdpPort":{"type":"integer"},"url":{"type":"string"},"tabId":{"type":"string"},"historyEntryId":{"type":"string"},"headless":{"type":"boolean"},"useLoopbackFixture":{"type":"boolean"},"forceNewSession":{"type":"boolean"}},"required":["action"]}"""),
        new(
            BrowserNavigate,
            "Navigate the active or specified browser tab to an HTTP/HTTPS URL or step back/forward in tab history.",
            """{"type":"object","properties":{"sessionId":{"type":"string"},"url":{"type":"string"},"tabId":{"type":"string"},"direction":{"type":"string","enum":["back","forward"]}}}"""),
        new(
            BrowserInspect,
            "Inspect the active browser page DOM and accessibility interactive elements, redacted input state, sensitive sign-in/CAPTCHA status, and optional PNG snapshot.",
            """{"type":"object","properties":{"sessionId":{"type":"string"},"captureScreenshot":{"type":"boolean"}}}"""),
        new(
            BrowserClick,
            "Click an interactive browser element by refId or CSS selector, automatically pausing for sensitive sign-in/CAPTCHA handoff or consequential submission approval.",
            """{"type":"object","properties":{"sessionId":{"type":"string"},"refId":{"type":"string"},"selector":{"type":"string"},"button":{"type":"string","enum":["left","right","middle"]}}}"""),
        new(
            BrowserType,
            "Type text into a non-sensitive browser input by refId or CSS selector; halts immediately on takeover or keyboard stop and hands off password/OTP/CAPTCHA inputs to the user.",
            """{"type":"object","properties":{"sessionId":{"type":"string"},"refId":{"type":"string"},"selector":{"type":"string"},"text":{"type":"string"},"clearFirst":{"type":"boolean"},"pressEnter":{"type":"boolean"}},"required":["text"]}"""),
        new(
            BrowserFillForm,
            "Populate multiple non-sensitive form fields (selector or refId mapped to value) and optionally trigger submission with consequential destination/payload preview.",
            """{"type":"object","properties":{"sessionId":{"type":"string"},"fields":{"type":"object","additionalProperties":{"type":"string"}},"submit":{"type":"boolean"}},"required":["fields"]}"""),
        new(
            BrowserScroll,
            "Scroll the active browser viewport or target element by pixel deltas or direction.",
            """{"type":"object","properties":{"sessionId":{"type":"string"},"deltaX":{"type":"integer"},"deltaY":{"type":"integer"},"direction":{"type":"string","enum":["up","down","top","bottom"]},"selector":{"type":"string"}}}"""),
        new(
            BrowserScreenshot,
            "Capture a live PNG snapshot of the active browser tab over CDP and update the workbench Preview.",
            """{"type":"object","properties":{"sessionId":{"type":"string"},"fullPage":{"type":"boolean"}}}""")
    ];

    private static readonly IReadOnlyList<WorkModelToolDefinition> NonBrowserAutomationTools =
    [
        new(
            UiaListWindows,
            "List visible top-level Windows desktop application windows with HWND, process name, executable path, bounds, and DPI scale.",
            """{"type":"object","properties":{"includeMinimized":{"type":"boolean"},"processFilter":{"type":"string"}}}"""),
        new(
            UiaInspect,
            "Inspect the Windows UI Automation control hierarchy of a target window (hwnd), gated by per-application permission prompts.",
            """{"type":"object","properties":{"hwnd":{"type":"string"},"maxDepth":{"type":"integer"},"maxNodes":{"type":"integer"}},"required":["hwnd"]}"""),
        new(
            UiaAct,
            "Execute a semantic Windows UI Automation action (invoke, set_value, focus, toggle) on a granted desktop control.",
            """{"type":"object","properties":{"hwnd":{"type":"string"},"action":{"type":"string","enum":["invoke","set_value","focus","toggle"]},"automationId":{"type":"string"},"controlName":{"type":"string"},"controlType":{"type":"string"},"value":{"type":"string"}},"required":["hwnd","action"]}"""),
        new(
            ScreenCapture,
            "Capture a window- or display-scoped PNG screenshot with active-control reticle overlay.",
            """{"type":"object","properties":{"scope":{"type":"string","enum":["window","display"]},"hwnd":{"type":"string"},"displayIndex":{"type":"integer"},"highlightX":{"type":"integer"},"highlightY":{"type":"integer"}}}"""),
        new(
            ComputerUse,
            "Execute a DPI-aware Computer Use desktop input action (move, click, double_click, right_click, drag, scroll, type, key, screenshot) under single-session desktop lock and focus/intervention auto-pause.",
            """{"type":"object","properties":{"action":{"type":"string","enum":["move","click","double_click","right_click","drag","scroll","type","key","screenshot"]},"hwnd":{"type":"string"},"x":{"type":"integer"},"y":{"type":"integer"},"endX":{"type":"integer"},"endY":{"type":"integer"},"deltaX":{"type":"integer"},"deltaY":{"type":"integer"},"button":{"type":"string","enum":["left","right","middle"]},"text":{"type":"string"},"key":{"type":"string"},"dpiScale":{"type":"number"},"steps":{"type":"integer"},"captureScreenshot":{"type":"boolean"}},"required":["action"]}"""),
        new(
            HostFile,
            "Read, list, stat, write, mkdir, copy, move, delete, or execute files on the host computer under directory/elevated grants, safety guards, and destructive-action confirmation stops.",
            """{"type":"object","properties":{"action":{"type":"string","enum":["read","list","stat","write","mkdir","copy","move","delete","execute"]},"path":{"type":"string"},"destinationPath":{"type":"string"},"content":{"type":"string"},"contentBase64":{"type":"string"},"arguments":{"type":"array","items":{"type":"string"}},"workingDirectory":{"type":"string"},"maxBytes":{"type":"integer"},"timeoutMs":{"type":"integer"},"confirmDestructive":{"type":"boolean"},"forceNewSession":{"type":"boolean"}},"required":["action","path"]}"""),
        new(
            RunPowerShell,
            "Run a Windows PowerShell command or .ps1 script with working-directory and expected-effects disclosure, policy approvals, live Activity terminal streaming, and child-process-tree stop.",
            """{"type":"object","properties":{"command":{"type":"string"},"scriptPath":{"type":"string"},"arguments":{"type":"array","items":{"type":"string"}},"workingDirectory":{"type":"string"},"expectedEffects":{"type":"string"},"shell":{"type":"string","enum":["windows_powershell","pwsh"]},"timeoutMs":{"type":"integer"},"maxOutputBytes":{"type":"integer"},"confirmDestructive":{"type":"boolean"},"forceNewSession":{"type":"boolean"}},"required":["expectedEffects"]}""")
    ];

    private static readonly IReadOnlyList<WorkModelToolDefinition> AllAutomationTools =
        [.. BrowserTools, .. NonBrowserAutomationTools];

    private static readonly HashSet<string> BrowserToolNames = new(StringComparer.OrdinalIgnoreCase)
    {
        BrowserSession,
        BrowserNavigate,
        BrowserInspect,
        BrowserClick,
        BrowserType,
        BrowserFillForm,
        BrowserScroll,
        BrowserScreenshot
    };

    private static readonly HashSet<string> AllM8ToolNames = new(
        AllAutomationTools.Select(static d => d.Name),
        StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<WorkModelToolDefinition> GetBrowserToolDefinitions() => BrowserTools;

    public static IReadOnlyList<WorkModelToolDefinition> GetAllWorkAutomationToolDefinitions() => AllAutomationTools;

    public static bool IsM8Tool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && AllM8ToolNames.Contains(toolName.Trim());

    public static bool IsBrowserTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && BrowserToolNames.Contains(toolName.Trim());

    public static bool IsUiaTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) &&
        toolName.Trim() is var t &&
        (string.Equals(t, UiaListWindows, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(t, UiaInspect, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(t, UiaAct, StringComparison.OrdinalIgnoreCase));

    public static bool IsComputerUseOrCaptureTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) &&
        toolName.Trim() is var t &&
        (string.Equals(t, ScreenCapture, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(t, ComputerUse, StringComparison.OrdinalIgnoreCase));

    public static bool IsHostActionTool(string? toolName) =>
        !string.IsNullOrWhiteSpace(toolName) &&
        toolName.Trim() is var t &&
        (string.Equals(t, HostFile, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(t, RunPowerShell, StringComparison.OrdinalIgnoreCase));
}

// ==================== Formatters & Wire Parsers ====================

public static class M8AutomationFormatters
{
    public static string FormatBrowserSessionStatus(BrowserSessionStatus status) => status switch
    {
        BrowserSessionStatus.Disconnected => "disconnected",
        BrowserSessionStatus.Connected => "connected",
        BrowserSessionStatus.TakeoverActive => "takeover_active",
        BrowserSessionStatus.AwaitingUserHandoff => "awaiting_user_handoff",
        BrowserSessionStatus.AwaitingSubmissionApproval => "awaiting_submission_approval",
        BrowserSessionStatus.Stopped => "stopped",
        BrowserSessionStatus.Faulted => "faulted",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static BrowserSessionStatus ParseBrowserSessionStatus(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Browser session status is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "disconnected" => BrowserSessionStatus.Disconnected,
            "connected" => BrowserSessionStatus.Connected,
            "takeoveractive" or "takeover" => BrowserSessionStatus.TakeoverActive,
            "awaitinguserhandoff" or "userhandoff" => BrowserSessionStatus.AwaitingUserHandoff,
            "awaitingsubmissionapproval" or "submissionapproval" => BrowserSessionStatus.AwaitingSubmissionApproval,
            "stopped" => BrowserSessionStatus.Stopped,
            "faulted" => BrowserSessionStatus.Faulted,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported browser session status '{raw}'.")
        };
    }

    public static string FormatBrowserSensitiveKind(BrowserSensitiveKind kind) => kind switch
    {
        BrowserSensitiveKind.None => "none",
        BrowserSensitiveKind.Signin => "signin",
        BrowserSensitiveKind.Captcha => "captcha",
        BrowserSensitiveKind.TwoFactor => "two_factor",
        BrowserSensitiveKind.ConsequentialSubmit => "consequential_submit",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static BrowserSensitiveKind ParseBrowserSensitiveKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return BrowserSensitiveKind.None;

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "none" => BrowserSensitiveKind.None,
            "signin" or "login" or "password" => BrowserSensitiveKind.Signin,
            "captcha" => BrowserSensitiveKind.Captcha,
            "twofactor" or "2fa" or "otp" or "mfa" => BrowserSensitiveKind.TwoFactor,
            "consequentialsubmit" or "submit" => BrowserSensitiveKind.ConsequentialSubmit,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported browser sensitive kind '{raw}'.")
        };
    }

    public static string FormatComputerUseGrantScopeKind(ComputerUseGrantScopeKind kind) => kind switch
    {
        ComputerUseGrantScopeKind.Once => "once",
        ComputerUseGrantScopeKind.AppWindow => "app_window",
        ComputerUseGrantScopeKind.ProcessExecutable => "process_executable",
        ComputerUseGrantScopeKind.FullDesktop => "full_desktop",
        ComputerUseGrantScopeKind.Task => "task",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static ComputerUseGrantScopeKind ParseComputerUseGrantScopeKind(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Computer Use grant scope kind is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "once" or "allowonce" => ComputerUseGrantScopeKind.Once,
            "appwindow" or "window" or "allowwindow" => ComputerUseGrantScopeKind.AppWindow,
            "processexecutable" or "app" or "process" or "allowapp" or "executable" => ComputerUseGrantScopeKind.ProcessExecutable,
            "fulldesktop" or "desktop" or "allowfulldesktop" => ComputerUseGrantScopeKind.FullDesktop,
            "task" or "allowtask" or "taskscope" => ComputerUseGrantScopeKind.Task,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported Computer Use grant scope kind '{raw}'.")
        };
    }

    public static string FormatComputerUseGrantDecision(ComputerUseGrantDecision decision) => decision switch
    {
        ComputerUseGrantDecision.Allow => "allow",
        ComputerUseGrantDecision.Deny => "deny",
        _ => throw new ArgumentOutOfRangeException(nameof(decision))
    };

    public static ComputerUseGrantDecision ParseComputerUseGrantDecision(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Computer Use grant decision is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "allow" or "allowonce" or "allowtask" or "allowwindow" or "allowapp" or "allowfulldesktop" or "accept" or "approve" => ComputerUseGrantDecision.Allow,
            "deny" or "decline" or "reject" => ComputerUseGrantDecision.Deny,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported Computer Use grant decision '{raw}'.")
        };
    }

    public static string FormatHostAccessMode(HostAccessMode mode) => mode switch
    {
        HostAccessMode.ScopedGrants => "scoped_grants",
        HostAccessMode.ElevatedFullAccess => "elevated_full_access",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static HostAccessMode ParseHostAccessMode(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Host access mode is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "scopedgrants" or "scoped" or "default" => HostAccessMode.ScopedGrants,
            "elevatedfullaccess" or "elevated" or "fullaccess" => HostAccessMode.ElevatedFullAccess,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported host access mode '{raw}'.")
        };
    }

    public static string FormatHostCapability(HostCapability capability) => capability switch
    {
        HostCapability.Read => "read",
        HostCapability.Write => "write",
        HostCapability.Organize => "organize",
        HostCapability.Delete => "delete",
        HostCapability.Execute => "execute",
        HostCapability.PowerShell => "powershell",
        _ => throw new ArgumentOutOfRangeException(nameof(capability))
    };

    public static HostCapability ParseHostCapability(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Host capability is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "read" or "list" or "stat" => HostCapability.Read,
            "write" or "edit" => HostCapability.Write,
            "organize" or "mkdir" or "copy" or "move" => HostCapability.Organize,
            "delete" or "remove" => HostCapability.Delete,
            "execute" or "exec" or "launch" => HostCapability.Execute,
            "powershell" or "pwsh" or "script" => HostCapability.PowerShell,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported host capability '{raw}'.")
        };
    }

    public static string FormatHostGrantScopeKind(HostGrantScopeKind kind) => kind switch
    {
        HostGrantScopeKind.Once => "once",
        HostGrantScopeKind.Directory => "directory",
        HostGrantScopeKind.ElevatedFullAccess => "elevated_full_access",
        HostGrantScopeKind.Task => "task",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static HostGrantScopeKind ParseHostGrantScopeKind(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Host grant scope kind is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "once" or "allowonce" or "single" => HostGrantScopeKind.Once,
            "directory" or "folder" or "allowdirectory" or "allowfolder" => HostGrantScopeKind.Directory,
            "elevatedfullaccess" or "elevated" or "fullaccess" => HostGrantScopeKind.ElevatedFullAccess,
            "task" or "allowtask" or "taskscope" => HostGrantScopeKind.Task,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported host grant scope kind '{raw}'.")
        };
    }

    public static string FormatVoiceTranscriptionMode(VoiceTranscriptionMode mode) => mode switch
    {
        VoiceTranscriptionMode.Local => "local",
        VoiceTranscriptionMode.Provider => "provider",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static VoiceTranscriptionMode ParseVoiceTranscriptionMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return VoiceTranscriptionMode.Local;

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "local" or "ondevice" or "windows" => VoiceTranscriptionMode.Local,
            "provider" or "cloud" or "remote" => VoiceTranscriptionMode.Provider,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported voice transcription mode '{raw}'.")
        };
    }

    public static string FormatHwndHex(long hwnd) =>
        hwnd == 0 ? "" : string.Create(CultureInfo.InvariantCulture, $"0x{(ulong)hwnd:X}");

    public static long ParseHwnd(string? rawHwnd)
    {
        if (string.IsNullOrWhiteSpace(rawHwnd))
            throw new WorkspaceValidationException("invalid_argument", "Window handle (hwnd) is required.");

        string trimmed = rawHwnd.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (ulong.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hexVal) && hexVal != 0)
                return unchecked((long)hexVal);
        }
        else if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long decVal) && decVal != 0)
        {
            return decVal;
        }
        else if (ulong.TryParse(trimmed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong bareHex) && bareHex != 0)
        {
            return unchecked((long)bareHex);
        }

        throw new WorkspaceValidationException("invalid_argument", $"Invalid window handle '{rawHwnd}'.");
    }
}
