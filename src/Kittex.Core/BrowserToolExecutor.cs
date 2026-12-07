using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kittex.Core;

public sealed class BrowserToolExecutor
{
    private static readonly JsonSerializerOptions OutputJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
        WriteIndented = false
    };

    private readonly BrowserSessionManager _sessionManager;

    public BrowserToolExecutor(BrowserSessionManager sessionManager)
    {
        ArgumentNullException.ThrowIfNull(sessionManager);
        _sessionManager = sessionManager;
    }

    public BrowserSessionManager SessionManager => _sessionManager;

    public Task<(string OutputJson, bool IsError, bool PausedForApproval, WorkApprovalRecord? PendingApproval, BrowserSessionRecord? Session)> ExecuteToolAsync(
        string toolName,
        JsonElement arguments,
        string? projectId,
        string? taskId,
        string? threadId,
        WorkExecutionPolicy policy,
        CancellationToken ct = default) =>
        ExecuteToolForStepAsync(toolName, arguments, projectId, taskId, stepId: null, threadId, policy, ct);

    public async Task<(string OutputJson, bool IsError, bool PausedForApproval, WorkApprovalRecord? PendingApproval, BrowserSessionRecord? Session)> ExecuteToolForStepAsync(
        string toolName,
        JsonElement arguments,
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        WorkExecutionPolicy policy,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _ = policy;

        if (string.IsNullOrWhiteSpace(toolName))
        {
            return BuildErrorResult("invalid_argument", "Browser tool name is required.", null);
        }

        string normalizedTool = toolName.Trim().ToLowerInvariant();
        string? requestedSessionId = GetJsonString(arguments, "sessionId");

        try
        {
            switch (normalizedTool)
            {
                case M8ToolCatalog.BrowserSession:
                    return await ExecuteBrowserSessionToolAsync(arguments, requestedSessionId, projectId, threadId, ct)
                        .ConfigureAwait(false);

                case M8ToolCatalog.BrowserNavigate:
                {
                    var session = RequireTargetSession(requestedSessionId, projectId, threadId);
                    string? tabId = GetJsonString(arguments, "tabId");
                    if (!string.IsNullOrWhiteSpace(tabId) &&
                        !string.Equals(tabId.Trim(), session.ActiveTabId, StringComparison.OrdinalIgnoreCase))
                    {
                        session = await _sessionManager.SelectTabAsync(session.Id, tabId, ct).ConfigureAwait(false);
                    }

                    string? direction = GetJsonString(arguments, "direction");
                    string? url = GetJsonString(arguments, "url");

                    BrowserPageInspection inspection;
                    if (!string.IsNullOrWhiteSpace(direction) && string.IsNullOrWhiteSpace(url))
                    {
                        inspection = await _sessionManager.NavigateHistoryAsync(session.Id, direction, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(url))
                            throw new WorkspaceValidationException("invalid_argument", "Either 'url' or 'direction' ('back'|'forward') is required for browser_navigate.");

                        inspection = await _sessionManager.NavigateAsync(session.Id, url, taskId, ct).ConfigureAwait(false);
                    }

                    var updatedSession = _sessionManager.Store.RequireBrowserSession(session.Id);
                    string json = SerializeOutput(new
                    {
                        ok = true,
                        tool = M8ToolCatalog.BrowserNavigate,
                        session = updatedSession,
                        inspection
                    });
                    return (json, false, false, null, updatedSession);
                }

                case M8ToolCatalog.BrowserInspect:
                {
                    var session = RequireTargetSession(requestedSessionId, projectId, threadId);
                    bool captureScreenshot = GetJsonBool(arguments, "captureScreenshot") ?? true;
                    var inspection = await _sessionManager.InspectPageAsync(session.Id, captureScreenshot, ct).ConfigureAwait(false);
                    var updatedSession = _sessionManager.Store.RequireBrowserSession(session.Id);

                    string json = SerializeOutput(new
                    {
                        ok = true,
                        tool = M8ToolCatalog.BrowserInspect,
                        session = updatedSession,
                        inspection
                    });
                    return (json, false, false, null, updatedSession);
                }

                case M8ToolCatalog.BrowserClick:
                {
                    var session = RequireTargetSession(requestedSessionId, projectId, threadId);
                    string? refId = GetJsonString(arguments, "refId");
                    string? selector = GetJsonString(arguments, "selector");
                    string button = GetJsonString(arguments, "button") ?? "left";

                    var outcome = await _sessionManager.ClickAsync(
                        session.Id,
                        refId,
                        selector,
                        button,
                        taskId,
                        stepId,
                        ct).ConfigureAwait(false);

                    return MapActionOutcome(M8ToolCatalog.BrowserClick, outcome);
                }

                case M8ToolCatalog.BrowserType:
                {
                    var session = RequireTargetSession(requestedSessionId, projectId, threadId);
                    string? text = GetJsonString(arguments, "text");
                    if (text is null)
                        throw new WorkspaceValidationException("invalid_argument", "'text' is required for browser_type.");

                    string? refId = GetJsonString(arguments, "refId");
                    string? selector = GetJsonString(arguments, "selector");
                    bool clearFirst = GetJsonBool(arguments, "clearFirst") ?? false;
                    bool pressEnter = GetJsonBool(arguments, "pressEnter") ?? false;

                    var outcome = await _sessionManager.TypeAsync(
                        session.Id,
                        text,
                        refId,
                        selector,
                        clearFirst,
                        pressEnter,
                        taskId,
                        stepId,
                        ct).ConfigureAwait(false);

                    return MapActionOutcome(M8ToolCatalog.BrowserType, outcome);
                }

                case M8ToolCatalog.BrowserFillForm:
                {
                    var session = RequireTargetSession(requestedSessionId, projectId, threadId);
                    if (arguments.ValueKind != JsonValueKind.Object ||
                        !arguments.TryGetProperty("fields", out var fieldsProp) ||
                        fieldsProp.ValueKind != JsonValueKind.Object)
                    {
                        throw new WorkspaceValidationException("invalid_argument", "'fields' object is required for browser_fill_form.");
                    }

                    var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var prop in fieldsProp.EnumerateObject())
                    {
                        fields[prop.Name] = prop.Value.ValueKind == JsonValueKind.String
                            ? prop.Value.GetString() ?? ""
                            : prop.Value.GetRawText();
                    }

                    bool submit = GetJsonBool(arguments, "submit") ?? false;
                    var outcome = await _sessionManager.FillFormAsync(
                        session.Id,
                        fields,
                        submit,
                        taskId,
                        stepId,
                        ct).ConfigureAwait(false);

                    return MapActionOutcome(M8ToolCatalog.BrowserFillForm, outcome);
                }

                case M8ToolCatalog.BrowserScroll:
                {
                    var session = RequireTargetSession(requestedSessionId, projectId, threadId);
                    int deltaX = GetJsonInt(arguments, "deltaX") ?? 0;
                    int deltaY = GetJsonInt(arguments, "deltaY") ?? 0;
                    string? direction = GetJsonString(arguments, "direction");
                    string? selector = GetJsonString(arguments, "selector");

                    var outcome = await _sessionManager.ScrollAsync(
                        session.Id,
                        deltaX,
                        deltaY,
                        direction,
                        selector,
                        ct).ConfigureAwait(false);

                    return MapActionOutcome(M8ToolCatalog.BrowserScroll, outcome);
                }

                case M8ToolCatalog.BrowserScreenshot:
                {
                    var session = RequireTargetSession(requestedSessionId, projectId, threadId);
                    bool fullPage = GetJsonBool(arguments, "fullPage") ?? false;
                    var shot = await _sessionManager.CaptureScreenshotAsync(session.Id, fullPage, ct).ConfigureAwait(false);
                    var updatedSession = _sessionManager.Store.RequireBrowserSession(session.Id);

                    string json = SerializeOutput(new
                    {
                        ok = true,
                        tool = M8ToolCatalog.BrowserScreenshot,
                        session = updatedSession,
                        tabId = shot.TabId,
                        url = shot.Url,
                        title = shot.Title,
                        snapshotPngRelPath = shot.RelativePath,
                        snapshotSha256 = shot.Sha256,
                        widthPx = shot.WidthPx,
                        heightPx = shot.HeightPx,
                        byteLength = shot.PngBytes.Length
                    });
                    return (json, false, false, null, updatedSession);
                }

                default:
                    return BuildErrorResult("unsupported_tool", $"Unsupported browser tool '{toolName}'.", null);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (WorkspaceException ex)
        {
            BrowserSessionRecord? current = TryGetSessionSafe(requestedSessionId, projectId, threadId);
            return BuildErrorResult(ex.ErrorCode, ex.Message, current);
        }
        catch (Exception ex)
        {
            BrowserSessionRecord? current = TryGetSessionSafe(requestedSessionId, projectId, threadId);
            return BuildErrorResult("browser_tool_failed", ex.Message, current);
        }
    }

    private async Task<(string OutputJson, bool IsError, bool PausedForApproval, WorkApprovalRecord? PendingApproval, BrowserSessionRecord? Session)> ExecuteBrowserSessionToolAsync(
        JsonElement arguments,
        string? requestedSessionId,
        string? projectId,
        string? threadId,
        CancellationToken ct)
    {
        string rawAction = GetJsonString(arguments, "action")
            ?? throw new WorkspaceValidationException("invalid_argument", "'action' is required for browser_session.");
        string normAction = WorkspaceFormatters.NormalizeToken(rawAction);

        switch (normAction)
        {
            case "launch":
            {
                EnsureRequestedSessionNotUnderUserControl(requestedSessionId);
                string? profileName = GetJsonString(arguments, "profileName");
                int? cdpPort = GetJsonInt(arguments, "cdpPort");
                string? cdpUrl = GetJsonString(arguments, "cdpEndpointUrl") ?? GetJsonString(arguments, "cdpUrl");
                string? browserExe = GetJsonString(arguments, "browserExecutablePath") ?? GetJsonString(arguments, "browserExe");
                string? url = GetJsonString(arguments, "url");
                bool headless = GetJsonBool(arguments, "headless") ?? false;
                bool useLoopback = GetJsonBool(arguments, "useLoopbackFixture") ?? false;
                bool forceNewSession = (GetJsonBool(arguments, "forceNewSession") ?? GetJsonBool(arguments, "forceNew")) ?? false;

                if (!forceNewSession && cdpPort is null && string.IsNullOrWhiteSpace(cdpUrl))
                {
                    if (string.IsNullOrWhiteSpace(requestedSessionId) &&
                        _sessionManager.TryFindSessionUnderUserControl(projectId, threadId) is { } activeTakeoverSession)
                    {
                        return BuildErrorResult(
                            "user_takeover_active",
                            $"Browser session '{activeTakeoverSession.Id}' is currently under manual user control ('{M8AutomationFormatters.FormatBrowserSessionStatus(activeTakeoverSession.Status)}'). Resume the active session before launching or specify forceNewSession=true.",
                            activeTakeoverSession);
                    }

                    var reusable = _sessionManager.TryResolveReusableSession(
                        requestedSessionId: requestedSessionId,
                        projectId: projectId,
                        threadId: threadId,
                        profileName: profileName,
                        useLoopbackFixture: useLoopback,
                        headless: headless);

                    if (reusable is not null)
                    {
                        var prepared = _sessionManager.PrepareReusableSession(reusable);
                        if (!string.IsNullOrWhiteSpace(url) &&
                            !string.Equals(url.Trim(), "about:blank", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(prepared.ActiveUrl, url.Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            _ = await _sessionManager.NavigateAsync(prepared.Id, url, taskId: null, ct).ConfigureAwait(false);
                        }

                        var refreshed = await _sessionManager.GetSessionStatusAsync(prepared.Id, ct).ConfigureAwait(false);
                        string reusedJson = SerializeOutput(new
                        {
                            ok = true,
                            tool = M8ToolCatalog.BrowserSession,
                            action = "launch",
                            reused = true,
                            session = refreshed
                        });
                        return (reusedJson, false, false, null, refreshed);
                    }
                }

                var launched = await _sessionManager.LaunchOrAttachAsync(
                    projectId: projectId,
                    threadId: threadId,
                    profileName: profileName,
                    cdpEndpointUrl: null,
                    cdpPort: cdpPort,
                    browserExecutablePath: browserExe,
                    initialUrl: url,
                    headless: headless,
                    useLoopbackFixture: useLoopback,
                    attachOnly: false,
                    sessionId: requestedSessionId,
                    ct: ct).ConfigureAwait(false);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "launch",
                    reused = false,
                    session = launched
                });
                return (json, false, false, null, launched);
            }

            case "attach":
            {
                EnsureRequestedSessionNotUnderUserControl(requestedSessionId);
                string? profileName = GetJsonString(arguments, "profileName");
                string? cdpUrl = GetJsonString(arguments, "cdpEndpointUrl") ?? GetJsonString(arguments, "cdpUrl");
                int? cdpPort = GetJsonInt(arguments, "cdpPort");
                string? url = GetJsonString(arguments, "url");

                var attached = await _sessionManager.LaunchOrAttachAsync(
                    projectId: projectId,
                    threadId: threadId,
                    profileName: profileName,
                    cdpEndpointUrl: cdpUrl,
                    cdpPort: cdpPort,
                    browserExecutablePath: null,
                    initialUrl: url,
                    headless: false,
                    useLoopbackFixture: false,
                    attachOnly: true,
                    sessionId: requestedSessionId,
                    ct: ct).ConfigureAwait(false);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "attach",
                    session = attached
                });
                return (json, false, false, null, attached);
            }

            case "status":
            {
                var target = RequireTargetSession(requestedSessionId, projectId, threadId);
                var status = await _sessionManager.GetSessionStatusAsync(target.Id, ct).ConfigureAwait(false);
                var pendingPreview = BrowserSessionManager.TryParsePendingSubmissionPreview(status.PendingSubmissionJson);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "status",
                    session = status,
                    pendingSubmissionPreview = pendingPreview
                });
                return (json, false, false, null, status);
            }

            case "list":
            {
                var list = _sessionManager.Store.ListBrowserSessions(projectId, threadId);
                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "list",
                    sessions = list
                });
                return (json, false, false, null, list.FirstOrDefault());
            }

            case "tabs":
            {
                var target = RequireTargetSession(requestedSessionId, projectId, threadId);
                var tabs = await _sessionManager.ListTabsAsync(target.Id, ct).ConfigureAwait(false);
                var refreshed = _sessionManager.Store.RequireBrowserSession(target.Id);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "tabs",
                    session = refreshed,
                    tabs
                });
                return (json, false, false, null, refreshed);
            }

            case "newtab":
            {
                var target = RequireTargetSession(requestedSessionId, projectId, threadId);
                string? url = GetJsonString(arguments, "url");
                var tab = await _sessionManager.OpenTabAsync(target.Id, url, ct).ConfigureAwait(false);
                var refreshed = _sessionManager.Store.RequireBrowserSession(target.Id);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "new_tab",
                    session = refreshed,
                    tab
                });
                return (json, false, false, null, refreshed);
            }

            case "selecttab":
            {
                var target = RequireTargetSession(requestedSessionId, projectId, threadId);
                string tabId = GetJsonString(arguments, "tabId")
                    ?? throw new WorkspaceValidationException("invalid_argument", "'tabId' is required for select_tab.");
                var refreshed = await _sessionManager.SelectTabAsync(target.Id, tabId, ct).ConfigureAwait(false);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "select_tab",
                    session = refreshed
                });
                return (json, false, false, null, refreshed);
            }

            case "closetab":
            {
                var target = RequireTargetSession(requestedSessionId, projectId, threadId);
                string tabId = GetJsonString(arguments, "tabId") ?? target.ActiveTabId
                    ?? throw new WorkspaceValidationException("invalid_argument", "'tabId' is required for close_tab.");
                var refreshed = await _sessionManager.CloseTabAsync(target.Id, tabId, ct).ConfigureAwait(false);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "close_tab",
                    session = refreshed
                });
                return (json, false, false, null, refreshed);
            }

            case "history":
            {
                var target = RequireTargetSession(requestedSessionId, projectId, threadId);
                string? tabId = GetJsonString(arguments, "tabId");
                int limit = GetJsonInt(arguments, "limit") ?? 100;
                var history = _sessionManager.ListNavigationHistory(target.Id, tabId, limit);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "history",
                    session = target,
                    history
                });
                return (json, false, false, null, target);
            }

            case "back":
            case "forward":
            {
                var target = RequireTargetSession(requestedSessionId, projectId, threadId);
                string? entryId = GetJsonString(arguments, "historyEntryId");
                string directive = !string.IsNullOrWhiteSpace(entryId) ? entryId : normAction;
                var inspection = await _sessionManager.NavigateHistoryAsync(target.Id, directive, ct).ConfigureAwait(false);
                var refreshed = _sessionManager.Store.RequireBrowserSession(target.Id);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = normAction,
                    session = refreshed,
                    inspection
                });
                return (json, false, false, null, refreshed);
            }

            case "takeover":
            case "resume":
            case "continue":
            case "approvesubmit":
            case "approvesubmission":
            case "denysubmit":
            case "denysubmission":
            case "stop":
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Browser session action '{rawAction}' is reserved for explicit user control and cannot be invoked by an agent tool.");

            case "close":
            {
                var target = RequireTargetSession(requestedSessionId, projectId, threadId);
                EnsureAgentClosePermitted(target);
                var closed = await _sessionManager.CloseSessionAsync(target.Id, ct).ConfigureAwait(false);

                string json = SerializeOutput(new
                {
                    ok = true,
                    tool = M8ToolCatalog.BrowserSession,
                    action = "close",
                    session = closed
                });
                return (json, false, false, null, closed);
            }

            default:
                throw new WorkspaceValidationException("invalid_argument", $"Unsupported browser_session action '{rawAction}'.");
        }
    }

    private (string OutputJson, bool IsError, bool PausedForApproval, WorkApprovalRecord? PendingApproval, BrowserSessionRecord? Session) MapActionOutcome(
        string toolName,
        BrowserActionOutcome outcome)
    {
        if (outcome.PausedForUserHandoff)
        {
            string sensKindStr = M8AutomationFormatters.FormatBrowserSensitiveKind(outcome.SensitiveKind);
            string json = SerializeOutput(new
            {
                ok = false,
                tool = toolName,
                pausedForUserHandoff = true,
                errorCode = outcome.ErrorCode ?? "sensitive_handoff_required",
                sensitiveKind = sensKindStr,
                summary = outcome.Summary,
                approvalId = outcome.PendingApproval?.Id,
                session = outcome.Session,
                inspection = outcome.Inspection
            });
            return (json, false, true, outcome.PendingApproval, outcome.Session);
        }

        if (outcome.PausedForSubmissionApproval)
        {
            string json = SerializeOutput(new
            {
                ok = false,
                tool = toolName,
                pausedForSubmissionApproval = true,
                errorCode = outcome.ErrorCode ?? "consequential_submission_approval_required",
                sensitiveKind = "consequential_submit",
                summary = outcome.Summary,
                approvalId = outcome.PendingApproval?.Id,
                submissionPreview = outcome.SubmissionPreview,
                session = outcome.Session,
                inspection = outcome.Inspection
            });
            return (json, false, true, outcome.PendingApproval, outcome.Session);
        }

        if (!outcome.Ok)
        {
            string json = SerializeOutput(new
            {
                ok = false,
                tool = toolName,
                haltedByStopOrTakeover = outcome.HaltedByStopOrTakeover,
                errorCode = outcome.ErrorCode ?? "browser_action_failed",
                message = outcome.Summary,
                summary = outcome.Summary,
                charactersTyped = outcome.CharactersTyped,
                session = outcome.Session
            });
            return (json, true, false, null, outcome.Session);
        }

        string okJson = SerializeOutput(new
        {
            ok = true,
            tool = toolName,
            action = outcome.Action,
            summary = outcome.Summary,
            charactersTyped = outcome.CharactersTyped,
            session = outcome.Session,
            inspection = outcome.Inspection
        });
        return (okJson, false, false, null, outcome.Session);
    }

    private void EnsureRequestedSessionNotUnderUserControl(string? requestedSessionId)
    {
        if (string.IsNullOrWhiteSpace(requestedSessionId))
            return;

        if (_sessionManager.Store.GetBrowserSession(requestedSessionId.Trim()) is { } existing &&
            existing.Status is BrowserSessionStatus.TakeoverActive
                or BrowserSessionStatus.AwaitingUserHandoff
                or BrowserSessionStatus.AwaitingSubmissionApproval)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"Cannot replace browser session '{existing.Id}' while it is under user control or awaiting approval ('{M8AutomationFormatters.FormatBrowserSessionStatus(existing.Status)}').");
        }
    }

    private static void EnsureAgentClosePermitted(BrowserSessionRecord session)
    {
        switch (session.Status)
        {
            case BrowserSessionStatus.TakeoverActive:
                throw new WorkspaceValidationException(
                    "browser_takeover_active",
                    session.TakeoverReason ?? "Manual browser takeover is active. Resume session before closing via agent tool.");
            case BrowserSessionStatus.AwaitingUserHandoff:
                throw new WorkspaceValidationException(
                    "sensitive_handoff_required",
                    session.TakeoverReason ?? "Browser session is awaiting manual user sign-in or CAPTCHA completion.");
            case BrowserSessionStatus.AwaitingSubmissionApproval:
                throw new WorkspaceValidationException(
                    "consequential_submission_approval_required",
                    "Browser session is awaiting user approval or denial of a consequential form submission.");
        }
    }

    private BrowserSessionRecord RequireTargetSession(string? requestedSessionId, string? projectId, string? threadId)
    {
        if (!string.IsNullOrWhiteSpace(requestedSessionId))
        {
            return _sessionManager.Store.RequireBrowserSession(requestedSessionId.Trim());
        }

        var resolved = _sessionManager.ResolveSessionForContext(null, projectId, threadId);
        if (resolved is null)
        {
            throw new WorkspaceValidationException(
                "no_active_browser_session",
                "No active browser session found. Call browser_session with action='launch' or action='attach' first.");
        }

        return resolved;
    }

    private BrowserSessionRecord? TryGetSessionSafe(string? requestedSessionId, string? projectId, string? threadId)
    {
        try
        {
            return _sessionManager.ResolveSessionForContext(requestedSessionId, projectId, threadId);
        }
        catch
        {
            return null;
        }
    }

    private static (string OutputJson, bool IsError, bool PausedForApproval, WorkApprovalRecord? PendingApproval, BrowserSessionRecord? Session) BuildErrorResult(
        string errorCode,
        string message,
        BrowserSessionRecord? session)
    {
        string json = SerializeOutput(new
        {
            ok = false,
            errorCode,
            message,
            session
        });
        return (json, true, false, null, session);
    }

    private static string SerializeOutput<T>(T payload) =>
        JsonSerializer.Serialize(payload, OutputJsonOptions);

    private static string? GetJsonString(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int? GetJsonInt(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.TryGetInt32(out int v)
            ? v
            : null;

    private static bool? GetJsonBool(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean()
            : null;
}
