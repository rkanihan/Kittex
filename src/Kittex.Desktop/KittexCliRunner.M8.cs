using System.Globalization;
using System.Text;
using System.Text.Json;
using Kittex.Core;

namespace Kittex.Desktop;

internal static partial class KittexCliRunner
{
    // ==================== Chat Artifact Turn with Automation Tools ====================

    private static async Task<object> HandleChatArtifactTurnWithAutomationAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string threadId = args.RequireNonEmpty("thread-id");
        string prompt = args.Get("prompt") ?? "";
        string? connectionId = args.Get("connection-id", "connection");
        string? projectId = args.Get("project-id");
        IReadOnlyList<string>? attachmentPaths = args.Has("attachment-paths", "attachment-path")
            ? ParseFlexibleStringList(args.Get("attachment-paths", "attachment-path"), "attachment-paths")
            : null;
        if (attachmentPaths is { Count: > 0 })
        {
            foreach (string ap in attachmentPaths)
                EnsureNoAlternateDataStreamOrNul(ap);
        }

        IReadOnlyList<string>? assetIds = args.Has("asset-ids", "asset-id")
            ? ParseFlexibleStringList(args.Get("asset-ids", "asset-id"), "asset-ids")
            : null;
        IReadOnlyList<string>? libraryItemIds = args.Has("library-item-ids", "library-item-id")
            ? ParseFlexibleStringList(args.Get("library-item-ids", "library-item-id"), "library-item-ids")
            : null;
        string? targetArtifactId = args.Get("target-artifact-id", "artifact-id");
        string? selectionAnchor = args.Get("selection-anchor");
        string? selectedText = args.Get("selected-text");

        var coordinator = session.GetChatArtifactCoordinator();
        var res = await coordinator.RunTurnAsync(
            new ChatArtifactTurnRequest(
                ThreadId: threadId,
                Prompt: prompt,
                ConnectionId: connectionId,
                ProjectId: projectId,
                AttachmentPaths: attachmentPaths,
                AssetIds: assetIds,
                LibraryItemIds: libraryItemIds,
                TargetArtifactId: targetArtifactId,
                SelectionAnchor: selectionAnchor,
                SelectedText: selectedText,
                EnableAutomationTools: true),
            cancellationToken).ConfigureAwait(false);

        return new
        {
            threadId = res.ThreadId,
            userTurnId = res.UserTurnId,
            assistantTurnId = res.AssistantTurnId,
            turnId = res.AssistantTurnId,
            assistantText = res.AssistantText,
            reply = res.AssistantText,
            text = res.AssistantText,
            toolCallsExecuted = res.ToolCallsExecuted.Select(static tc => new
            {
                id = tc.Id,
                name = tc.Name,
                argumentsJson = tc.ArgumentsJson
            }).ToArray(),
            artifactCards = res.ArtifactCards.Select(FormatConversationArtifactCardDto).ToArray(),
            inputTokens = res.Usage?.InputTokens,
            outputTokens = res.Usage?.OutputTokens
        };
    }

    // ==================== 1. browser-session ====================

    private static async Task<object> HandleBrowserSessionAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string action = NormalizeKey(args.Get("action") ?? "status");
        var runtime = session.GetAutomationRuntime();
        var store = session.GetWorkspaceStore();

        switch (action)
        {
            case "launch" or "open":
            case "attach":
            {
                string? projectId = args.Get("project-id");
                string? threadId = args.Get("thread-id");
                string? profileName = args.Get("profile-name", "name");
                string? cdpUrl = args.Get("cdp-url", "endpoint-url", "endpoint");
                int? cdpPort = args.GetOptionalInt32("cdp-port");
                string? browserExe = args.Get("browser-exe", "exe");
                string? initialUrl = args.Get("url");
                bool headless = args.GetBool("headless", defaultValue: false);
                bool useLoopbackFixture = args.GetBool("use-loopback-fixture", defaultValue: false) ||
                                          args.GetBool("use-builtin-fixture", defaultValue: false);
                string? sessionId = args.Get("session-id", "id");

                var rec = await runtime.BrowserSessions.LaunchOrAttachAsync(
                    projectId: projectId,
                    threadId: threadId,
                    profileName: profileName,
                    cdpEndpointUrl: cdpUrl,
                    cdpPort: cdpPort,
                    browserExecutablePath: browserExe,
                    initialUrl: initialUrl,
                    headless: headless,
                    useLoopbackFixture: useLoopbackFixture,
                    attachOnly: action == "attach",
                    sessionId: sessionId,
                    ct: cancellationToken).ConfigureAwait(false);

                string? fixtureBaseUrl = runtime.BrowserSessions.GetOwnedLoopbackFixture(rec.Id)?.EndpointBaseUrl;
                return new
                {
                    id = rec.Id,
                    sessionId = rec.Id,
                    projectId = rec.ProjectId,
                    threadId = rec.ThreadId,
                    profileName = rec.ProfileName,
                    userDataDir = rec.UserDataDir,
                    browserExecutable = rec.BrowserExecutable,
                    cdpEndpointUrl = rec.CdpEndpointUrl,
                    cdpPort = rec.CdpPort,
                    browserPid = rec.BrowserPid,
                    isManagedProcess = rec.IsManagedProcess,
                    status = M8AutomationFormatters.FormatBrowserSessionStatus(rec.Status),
                    activeTabId = rec.ActiveTabId,
                    activeUrl = rec.ActiveUrl,
                    activeTitle = rec.ActiveTitle,
                    fixtureBaseUrl,
                    lastSnapshotPngRelPath = rec.LastSnapshotPngRelPath,
                    lastSnapshotFullPath = ResolveAutomationSnapshotFullPathM8(store, rec.LastSnapshotPngRelPath),
                    lastSnapshotSha256 = rec.LastSnapshotSha256,
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "status" or "get":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                var rec = await runtime.BrowserSessions.GetSessionStatusAsync(sessionId, cancellationToken).ConfigureAwait(false);
                return new
                {
                    id = rec.Id,
                    sessionId = rec.Id,
                    projectId = rec.ProjectId,
                    threadId = rec.ThreadId,
                    status = M8AutomationFormatters.FormatBrowserSessionStatus(rec.Status),
                    cdpEndpointUrl = rec.CdpEndpointUrl,
                    cdpPort = rec.CdpPort,
                    browserPid = rec.BrowserPid,
                    activeTabId = rec.ActiveTabId,
                    activeUrl = rec.ActiveUrl,
                    activeTitle = rec.ActiveTitle,
                    takeoverReason = rec.TakeoverReason,
                    pendingApprovalId = rec.PendingApprovalId,
                    pendingSubmission = TryParsePendingSubmissionPreviewM8(rec.PendingSubmissionJson),
                    lastSnapshotPngRelPath = rec.LastSnapshotPngRelPath,
                    lastSnapshotFullPath = ResolveAutomationSnapshotFullPathM8(store, rec.LastSnapshotPngRelPath),
                    lastSnapshotSha256 = rec.LastSnapshotSha256,
                    lastErrorCode = rec.LastErrorCode,
                    lastErrorMessage = rec.LastErrorMessage,
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "list":
            {
                string? projectId = args.Get("project-id");
                string? threadId = args.Get("thread-id");
                var sessions = store.ListBrowserSessions(projectId, threadId);
                return new
                {
                    activeSessionCount = runtime.BrowserSessions.ActiveSessionCount,
                    sessions = sessions.Select(s => FormatBrowserSessionDtoM8(s, store)).ToArray()
                };
            }

            case "tabs" or "listtabs":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                var tabs = await runtime.BrowserSessions.ListTabsAsync(sessionId, cancellationToken).ConfigureAwait(false);
                var rec = store.RequireBrowserSession(sessionId);
                return new
                {
                    sessionId = rec.Id,
                    activeTabId = rec.ActiveTabId,
                    tabs = tabs.Select(FormatBrowserTabDtoM8).ToArray()
                };
            }

            case "newtab" or "opentab":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                string? url = args.Get("url");
                var tab = await runtime.BrowserSessions.OpenTabAsync(sessionId, url, cancellationToken).ConfigureAwait(false);
                var rec = store.RequireBrowserSession(sessionId);
                return new
                {
                    sessionId = rec.Id,
                    tabId = tab.TabId,
                    activeTabId = rec.ActiveTabId,
                    url = tab.Url,
                    title = tab.Title,
                    tab = FormatBrowserTabDtoM8(tab),
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "selecttab" or "activatetab":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                string tabId = args.RequireNonEmpty("tab-id");
                var rec = await runtime.BrowserSessions.SelectTabAsync(sessionId, tabId, cancellationToken).ConfigureAwait(false);
                return new
                {
                    sessionId = rec.Id,
                    activeTabId = rec.ActiveTabId,
                    activeUrl = rec.ActiveUrl,
                    activeTitle = rec.ActiveTitle,
                    status = M8AutomationFormatters.FormatBrowserSessionStatus(rec.Status),
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "closetab":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                string tabId = args.RequireNonEmpty("tab-id");
                var rec = await runtime.BrowserSessions.CloseTabAsync(sessionId, tabId, cancellationToken).ConfigureAwait(false);
                return new
                {
                    sessionId = rec.Id,
                    closedTabId = tabId,
                    activeTabId = rec.ActiveTabId,
                    activeUrl = rec.ActiveUrl,
                    activeTitle = rec.ActiveTitle,
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "navigate":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                string url = args.RequireNonEmpty("url");
                string? taskId = args.Get("task-id");
                var inspection = await runtime.BrowserSessions.NavigateAsync(sessionId, url, taskId, cancellationToken).ConfigureAwait(false);
                var rec = store.RequireBrowserSession(sessionId);
                return new
                {
                    sessionId = rec.Id,
                    tabId = inspection.TabId,
                    url = inspection.Url,
                    title = inspection.Title,
                    sensitiveKind = M8AutomationFormatters.FormatBrowserSensitiveKind(inspection.SensitiveKind),
                    snapshotPngRelPath = inspection.SnapshotPngRelPath,
                    snapshotFullPath = ResolveAutomationSnapshotFullPathM8(store, inspection.SnapshotPngRelPath),
                    snapshotSha256 = inspection.SnapshotSha256,
                    inspection = FormatBrowserInspectionDtoM8(inspection, store),
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "history" or "listhistory":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                string? tabId = args.Get("tab-id");
                int limit = args.GetInt32("limit", defaultValue: 100);
                var entries = runtime.BrowserSessions.ListNavigationHistory(sessionId, tabId, limit);
                return new
                {
                    sessionId,
                    count = entries.Count,
                    entries = entries.Select(e => new
                    {
                        id = e.Id,
                        sessionId = e.SessionId,
                        tabId = e.TabId,
                        ordinal = e.Ordinal,
                        url = e.Url,
                        title = e.Title,
                        transitionKind = e.TransitionKind,
                        domSummary = e.DomSummary,
                        snapshotPngRelPath = e.SnapshotPngRelPath,
                        snapshotFullPath = ResolveAutomationSnapshotFullPathM8(store, e.SnapshotPngRelPath),
                        snapshotSha256 = e.SnapshotSha256,
                        sensitiveKind = M8AutomationFormatters.FormatBrowserSensitiveKind(e.SensitiveKind),
                        createdUtc = e.CreatedUtc
                    }).ToArray()
                };
            }

            case "back" or "forward":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                string directive = args.Get("history-entry-id") ?? action;
                var inspection = await runtime.BrowserSessions.NavigateHistoryAsync(sessionId, directive, cancellationToken).ConfigureAwait(false);
                var rec = store.RequireBrowserSession(sessionId);
                return new
                {
                    sessionId = rec.Id,
                    direction = action,
                    tabId = inspection.TabId,
                    url = inspection.Url,
                    title = inspection.Title,
                    inspection = FormatBrowserInspectionDtoM8(inspection, store),
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "takeover":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                string? reason = args.Get("reason");
                bool focusWindow = args.GetBool("focus", defaultValue: false);
                var rec = await runtime.BrowserSessions.TakeOverAsync(sessionId, reason, focusWindow, cancellationToken).ConfigureAwait(false);
                return new
                {
                    sessionId = rec.Id,
                    status = M8AutomationFormatters.FormatBrowserSessionStatus(rec.Status),
                    takeoverReason = rec.TakeoverReason,
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "focus" or "focuswindow":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                bool focused = await runtime.BrowserSessions.FocusBrowserWindowAsync(sessionId, cancellationToken).ConfigureAwait(false);
                var rec = store.RequireBrowserSession(sessionId);
                return new
                {
                    sessionId = rec.Id,
                    focused,
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "resume" or "continue":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                var rec = await runtime.BrowserSessions.ResumeAsync(sessionId, cancellationToken).ConfigureAwait(false);
                return new
                {
                    sessionId = rec.Id,
                    status = M8AutomationFormatters.FormatBrowserSessionStatus(rec.Status),
                    activeTabId = rec.ActiveTabId,
                    activeUrl = rec.ActiveUrl,
                    activeTitle = rec.ActiveTitle,
                    lastSnapshotPngRelPath = rec.LastSnapshotPngRelPath,
                    lastSnapshotFullPath = ResolveAutomationSnapshotFullPathM8(store, rec.LastSnapshotPngRelPath),
                    lastSnapshotSha256 = rec.LastSnapshotSha256,
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "approvesubmit" or "approvesubmission":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                string? grantId = args.Get("grant-id");
                var outcome = await runtime.BrowserSessions.ApproveSubmissionAsync(sessionId, grantId, cancellationToken).ConfigureAwait(false);
                return new
                {
                    sessionId = outcome.Session.Id,
                    action = outcome.Action,
                    status = M8AutomationFormatters.FormatBrowserSessionStatus(outcome.Session.Status),
                    summary = outcome.Summary,
                    activeUrl = outcome.Session.ActiveUrl,
                    activeTitle = outcome.Session.ActiveTitle,
                    submissionPreview = outcome.SubmissionPreview,
                    inspection = outcome.Inspection is null ? null : FormatBrowserInspectionDtoM8(outcome.Inspection, store),
                    session = FormatBrowserSessionDtoM8(outcome.Session, store)
                };
            }

            case "denysubmit" or "denysubmission":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                string? reason = args.Get("reason");
                var rec = await runtime.BrowserSessions.DenySubmissionAsync(sessionId, reason, cancellationToken).ConfigureAwait(false);
                return new
                {
                    sessionId = rec.Id,
                    status = M8AutomationFormatters.FormatBrowserSessionStatus(rec.Status),
                    denied = true,
                    errorCode = rec.LastErrorCode,
                    summary = rec.LastErrorMessage,
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            case "stop":
            {
                string reason = args.Get("reason") ?? "emergency_stop";
                int stoppedCount = await runtime.BrowserSessions.StopAllPendingInputAsync(reason).ConfigureAwait(false);
                return new
                {
                    stopped = true,
                    reason,
                    stoppedBrowserSessions = stoppedCount
                };
            }

            case "close" or "disconnect":
            {
                string sessionId = ResolveRequiredBrowserSessionIdM8(runtime, args);
                var rec = await runtime.BrowserSessions.CloseSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
                return new
                {
                    sessionId = rec.Id,
                    closed = true,
                    status = M8AutomationFormatters.FormatBrowserSessionStatus(rec.Status),
                    session = FormatBrowserSessionDtoM8(rec, store)
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported browser-session action '{args.Get("action")}'.");
        }
    }

    // ==================== 2. browser-tool ====================

    private static async Task<object> HandleBrowserToolAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        var runtime = session.GetAutomationRuntime();
        var store = session.GetWorkspaceStore();

        string rawTool = args.RequireNonEmpty("tool", "name");
        string canonicalTool = CanonicalizeBrowserToolNameM8(rawTool);
        string? projectId = args.Get("project-id");
        string? taskId = args.Get("task-id");
        string? threadId = args.Get("thread-id");
        WorkExecutionPolicy policy = args.Has("policy")
            ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
            : (projectId is not null ? store.GetWorkExecutionPolicy(projectId, threadId) : WorkExecutionPolicy.AskBeforeEditsAndCommands);

        JsonElement toolArguments = BuildBrowserToolArgumentsM8(args);

        int? cancelAfterMs = args.GetOptionalInt32("cancel-after-ms");
        int? stopAfterMs = args.GetOptionalInt32("stop-after-ms");
        int? takeoverAfterMs = args.GetOptionalInt32("takeover-after-ms");
        if (cancelAfterMs is <= 0)
            throw new CliCommandException("invalid_argument", "Option '--cancel-after-ms' must be greater than 0.");
        if (stopAfterMs is <= 0)
            throw new CliCommandException("invalid_argument", "Option '--stop-after-ms' must be greater than 0.");
        if (takeoverAfterMs is <= 0)
            throw new CliCommandException("invalid_argument", "Option '--takeover-after-ms' must be greater than 0.");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (cancelAfterMs.HasValue)
            linkedCts.CancelAfter(cancelAfterMs.Value);

        using var bgTimerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? bgInterruptTask = null;
        if (stopAfterMs.HasValue || takeoverAfterMs.HasValue)
        {
            string? targetSessId = args.Get("session-id", "id");
            int delayMs = takeoverAfterMs ?? stopAfterMs!.Value;
            bool doTakeover = takeoverAfterMs.HasValue;
            bgInterruptTask = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, bgTimerCts.Token).ConfigureAwait(false);
                    if (doTakeover && !string.IsNullOrWhiteSpace(targetSessId))
                    {
                        _ = await runtime.BrowserSessions.TakeOverAsync(targetSessId!, "Manual takeover during active typing.").ConfigureAwait(false);
                    }
                    else
                    {
                        _ = await runtime.BrowserSessions.StopAllPendingInputAsync("keyboard_stop").ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        string outputJson;
        bool isError;
        bool pausedForApproval;
        WorkApprovalRecord? pendingApproval;
        BrowserSessionRecord? sessionRec;

        try
        {
            (outputJson, isError, pausedForApproval, pendingApproval, sessionRec) = await runtime.BrowserTools
                .ExecuteToolAsync(canonicalTool, toolArguments, projectId, taskId, threadId, policy, linkedCts.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            try { bgTimerCts.Cancel(); } catch { }
            if (bgInterruptTask is not null)
            {
                try { await bgInterruptTask.ConfigureAwait(false); } catch { }
            }
        }

        using var outDoc = JsonDocument.Parse(outputJson);
        JsonElement root = outDoc.RootElement.Clone();

        if (isError && !pausedForApproval)
        {
            string errCode = ReadJsonPropString(root, "errorCode") ?? "browser_action_failed";
            string errMsg = ReadJsonPropString(root, "message")
                ?? ReadJsonPropString(root, "error")
                ?? ReadJsonPropString(root, "summary")
                ?? $"Browser tool '{canonicalTool}' failed.";
            throw new CliCommandException(errCode, errMsg, root);
        }

        if (pausedForApproval && args.Has("pause-on-missing-grant") && !args.GetBool("pause-on-missing-grant", defaultValue: true))
        {
            string errCode = ReadJsonPropString(root, "errorCode") ?? "approval_required";
            string errMsg = ReadJsonPropString(root, "summary") ?? $"Browser tool '{canonicalTool}' requires user approval.";
            throw new CliCommandException(errCode, errMsg, root);
        }

        bool pausedForUserHandoff = TryGetJsonProp(root, "pausedForUserHandoff", out var handoffEl) && handoffEl.ValueKind == JsonValueKind.True;
        bool pausedForSubmissionApproval = TryGetJsonProp(root, "pausedForSubmissionApproval", out var subEl) && subEl.ValueKind == JsonValueKind.True;
        bool? reused = TryGetJsonProp(root, "reused", out var reusedEl) && reusedEl.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? reusedEl.GetBoolean()
            : null;

        return new
        {
            tool = canonicalTool,
            status = sessionRec is not null
                ? M8AutomationFormatters.FormatBrowserSessionStatus(sessionRec.Status)
                : (pausedForApproval ? "awaiting_approval" : "completed"),
            reused,
            pausedForApproval,
            pausedForUserHandoff,
            pausedForSubmissionApproval,
            errorCode = ReadJsonPropString(root, "errorCode"),
            sensitiveKind = ReadJsonPropString(root, "sensitiveKind"),
            summary = ReadJsonPropString(root, "summary"),
            charactersTyped = TryGetJsonProp(root, "charactersTyped", out var charsEl) && charsEl.TryGetInt32(out int ctVal) ? ctVal : (int?)null,
            approvalId = pendingApproval?.Id ?? ReadJsonPropString(root, "approvalId"),
            sessionId = sessionRec?.Id,
            activeTabId = sessionRec?.ActiveTabId,
            activeUrl = sessionRec?.ActiveUrl,
            activeTitle = sessionRec?.ActiveTitle,
            snapshotPngRelPath = sessionRec?.LastSnapshotPngRelPath,
            snapshotFullPath = ResolveAutomationSnapshotFullPathM8(store, sessionRec?.LastSnapshotPngRelPath),
            snapshotSha256 = sessionRec?.LastSnapshotSha256,
            submissionPreview = TryGetJsonProp(root, "submissionPreview", out var spEl) && spEl.ValueKind == JsonValueKind.Object ? spEl : (JsonElement?)null,
            inspection = TryGetJsonProp(root, "inspection", out var inspEl) && inspEl.ValueKind == JsonValueKind.Object ? inspEl : (JsonElement?)null,
            result = root,
            session = sessionRec is null ? null : FormatBrowserSessionDtoM8(sessionRec, store)
        };
    }

    // ==================== 3. computer-use ====================

    private static async Task<object> HandleComputerUseAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string action = NormalizeKey(args.Get("action") ?? "run");
        var runtime = session.GetAutomationRuntime();
        var store = session.GetWorkspaceStore();

        switch (action)
        {
            case "run" or "act" or "execute":
            {
                string actionKind = args.RequireNonEmpty("action-kind", "kind", "tool");
                long? hwnd = args.Has("hwnd") ? M8AutomationFormatters.ParseHwnd(args.RequireNonEmpty("hwnd")) : null;
                int? x = args.GetOptionalInt32("x");
                int? y = args.GetOptionalInt32("y");
                int? endX = args.GetOptionalInt32("end-x");
                int? endY = args.GetOptionalInt32("end-y");
                int deltaX = args.GetInt32("delta-x", defaultValue: 0);
                int deltaY = args.GetInt32("delta-y", defaultValue: 0);
                string button = args.Get("button") ?? "left";
                string? text = args.Get("text");
                string? key = args.Get("key");
                double? dpiScale = args.GetOptionalDouble("dpi-scale");
                int steps = args.GetInt32("steps", defaultValue: 10);
                bool captureScreenshot = args.GetBool("capture-screenshot", defaultValue: true);
                bool activateWindow = args.GetBool("activate-window", defaultValue: true);
                string? sessionOwner = args.Get("session-owner");
                string? projectId = args.Get("project-id");
                string? taskId = args.Get("task-id");
                string? stepId = args.Get("step-id");
                string? threadId = args.Get("thread-id");
                string? agentRunId = args.Get("agent-run-id");
                string? operationId = args.Get("operation-id");
                string? grantId = args.Get("grant-id");
                bool pauseOnMissingGrant = args.GetBool("pause-on-missing-grant", defaultValue: true);
                WorkExecutionPolicy policy = args.Has("policy")
                    ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
                    : (projectId is not null ? store.GetWorkExecutionPolicy(projectId, threadId) : WorkExecutionPolicy.AskBeforeEditsAndCommands);

                if (args.Has("decision", "grant-decision"))
                {
                    var recordedGrant = RecordInlineComputerUseGrantM8(
                        runtime,
                        store,
                        hwnd,
                        projectId,
                        threadId,
                        taskId,
                        operationId,
                        args.RequireNonEmpty("decision", "grant-decision"),
                        args.Get("scope-kind"),
                        args.Get("reason"));
                    if (recordedGrant.Decision == ComputerUseGrantDecision.Allow)
                        grantId ??= recordedGrant.Id;
                }

                var outcome = await runtime.ComputerUse.ExecuteComputerUseActionAsync(
                    new ComputerUseActionRequest(
                        Action: actionKind,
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
                        SessionOwnerId: sessionOwner,
                        ProjectId: projectId,
                        TaskId: taskId,
                        StepId: stepId,
                        ThreadId: threadId,
                        AgentRunId: agentRunId,
                        OperationId: operationId,
                        Policy: policy,
                        PauseOnMissingGrant: pauseOnMissingGrant,
                        ExplicitGrantId: grantId),
                    cancellationToken).ConfigureAwait(false);

                var dto = FormatComputerUseActionOutcomeDtoM8(outcome, store);
                if (!outcome.Ok && !outcome.PausedForApproval)
                {
                    throw new CliCommandException(
                        outcome.ErrorCode ?? "computer_use_failed",
                        outcome.Summary,
                        dto);
                }

                return dto;
            }

            case "resume":
            {
                string traceId = args.RequireNonEmpty("trace-id", "id");
                string? grantId = args.Get("grant-id");
                var resumed = await runtime.ComputerUse.ResumeApprovedTraceAsync(traceId, grantId, cancellationToken).ConfigureAwait(false);
                var dto = new
                {
                    traceId = resumed.Trace.Id,
                    kind = resumed.Kind,
                    status = resumed.Status,
                    errorCode = resumed.ErrorCode,
                    summary = resumed.Summary,
                    screenshotPngRelPath = resumed.Trace.ScreenshotPngRelPath,
                    screenshotFullPath = ResolveAutomationSnapshotFullPathM8(store, resumed.Trace.ScreenshotPngRelPath),
                    screenshotSha256 = resumed.Trace.ScreenshotSha256,
                    trace = FormatComputerUseTraceDtoM8(resumed.Trace, store)
                };

                if (!resumed.Ok)
                    throw new CliCommandException(resumed.ErrorCode ?? "computer_use_failed", resumed.Summary, dto);

                return dto;
            }

            case "grant":
            {
                string? traceId = args.Get("trace-id");
                ComputerUseGrantScopeKind scopeKind = M8AutomationFormatters.ParseComputerUseGrantScopeKind(
                    args.Get("scope-kind", "scope") ?? "app_window");
                ComputerUseGrantDecision decision = M8AutomationFormatters.ParseComputerUseGrantDecision(
                    args.Get("decision", "grant-decision") ?? "allow");
                string? reason = args.Get("reason");

                ComputerUseGrantRecord saved;
                if (!string.IsNullOrWhiteSpace(traceId))
                {
                    saved = runtime.ComputerUse.RecordDecisionGrantForTrace(traceId, scopeKind, decision, reason);
                }
                else
                {
                    long? hwnd = args.Has("hwnd") ? M8AutomationFormatters.ParseHwnd(args.RequireNonEmpty("hwnd")) : null;
                    UiaWindowSummary? winInfo = hwnd.HasValue ? runtime.ComputerUse.UiaBackend.TryGetWindowInfo(hwnd.Value) : null;

                    string procName = args.Get("process-name") ?? winInfo?.ProcessName ?? "";
                    string exePath = args.Get("exe-path", "executable-path", "exe") ?? winInfo?.ExecutablePath ?? "";
                    string titlePat = args.Get("window-title", "title") ?? winInfo?.WindowTitle ?? "";
                    string hwndHex = hwnd.HasValue ? M8AutomationFormatters.FormatHwndHex(hwnd.Value) : "";

                    if (scopeKind != ComputerUseGrantScopeKind.FullDesktop &&
                        string.IsNullOrWhiteSpace(procName) &&
                        string.IsNullOrWhiteSpace(exePath) &&
                        string.IsNullOrWhiteSpace(hwndHex))
                    {
                        throw new CliCommandException(
                            "invalid_argument",
                            "Provide --hwnd, --process-name, or --exe-path when recording a scoped Computer Use grant.");
                    }

                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    saved = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                        Id: args.Get("grant-id", "id") ?? $"cug_{Guid.NewGuid():N}",
                        ProjectId: args.Get("project-id"),
                        ThreadId: args.Get("thread-id"),
                        TaskId: args.Get("task-id"),
                        ScopeKind: scopeKind,
                        Decision: decision,
                        ProcessName: procName,
                        ExecutablePath: exePath,
                        WindowTitlePattern: titlePat,
                        HwndHex: scopeKind == ComputerUseGrantScopeKind.FullDesktop ? "" : hwndHex,
                        OperationId: args.Get("operation-id"),
                        Consumed: false,
                        Revoked: false,
                        Reason: reason ?? $"CLI Computer Use {M8AutomationFormatters.FormatComputerUseGrantDecision(decision)} ({M8AutomationFormatters.FormatComputerUseGrantScopeKind(scopeKind)})",
                        CreatedUtc: now,
                        UpdatedUtc: now));
                }

                return new
                {
                    id = saved.Id,
                    grantId = saved.Id,
                    scopeKind = M8AutomationFormatters.FormatComputerUseGrantScopeKind(saved.ScopeKind),
                    decision = M8AutomationFormatters.FormatComputerUseGrantDecision(saved.Decision),
                    grant = FormatComputerUseGrantDtoM8(saved)
                };
            }

            case "grants" or "listgrants":
            {
                string? projectId = args.Get("project-id");
                bool includeRevoked = args.GetBool("include-revoked", defaultValue: false);
                var grants = store.ListComputerUseGrants(projectId, includeRevoked);
                return new
                {
                    count = grants.Count,
                    grants = grants.Select(FormatComputerUseGrantDtoM8).ToArray()
                };
            }

            case "revokegrant" or "revoke":
            {
                string grantId = args.RequireNonEmpty("grant-id", "id");
                var revoked = store.RevokeComputerUseGrant(grantId);
                return new
                {
                    id = revoked.Id,
                    grantId = revoked.Id,
                    revoked = revoked.Revoked,
                    grant = FormatComputerUseGrantDtoM8(revoked)
                };
            }

            case "traces" or "listtraces":
            {
                string? projectId = args.Get("project-id");
                string? taskId = args.Get("task-id");
                int limit = args.GetInt32("limit", defaultValue: 200);
                var traces = store.ListComputerUseTraces(projectId, taskId, limit);
                return new
                {
                    count = traces.Count,
                    traces = traces.Select(t => FormatComputerUseTraceDtoM8(t, store)).ToArray()
                };
            }

            case "lockstatus":
            {
                var current = runtime.DesktopLock.CurrentLease;
                return new
                {
                    isHeldInProcess = runtime.DesktopLock.IsHeldInProcess,
                    sessionOwnerId = current?.SessionOwnerId,
                    projectId = current?.ProjectId,
                    taskId = current?.TaskId,
                    threadId = current?.ThreadId,
                    agentRunId = current?.AgentRunId,
                    acquiredUtc = current?.AcquiredUtc,
                    lockFilePath = Path.Combine(store.ProfileDirectory, "desktop-session.lock")
                };
            }

            case "acquirelock" or "holdlock":
            {
                string owner = args.Get("session-owner") ?? $"cli_owner_{Environment.ProcessId}";
                string? projectId = args.Get("project-id");
                string? taskId = args.Get("task-id");
                string? threadId = args.Get("thread-id");
                int? holdMs = args.GetOptionalInt32("hold-ms");

                if (holdMs.HasValue && holdMs.Value > 0 && !session.IsBatchSession)
                {
                    using var lease = runtime.DesktopLock.Acquire(owner, projectId, taskId, threadId);
                    await Task.Delay(Math.Min(holdMs.Value, 60_000), cancellationToken).ConfigureAwait(false);
                    return new
                    {
                        acquired = true,
                        releasedAfterHold = true,
                        sessionOwnerId = lease.SessionOwnerId,
                        heldMs = holdMs.Value
                    };
                }

                var held = session.AcquireAndHoldDesktopLease(owner, projectId, taskId, threadId);
                return new
                {
                    acquired = true,
                    isHeldInProcess = runtime.DesktopLock.IsHeldInProcess,
                    sessionOwnerId = held.SessionOwnerId,
                    acquiredUtc = held.AcquiredUtc
                };
            }

            case "releaselock":
            {
                bool releasedSessionLease = session.ReleaseHeldDesktopLease();
                runtime.DesktopLock.ForceReleaseAll();
                return new
                {
                    released = true,
                    releasedSessionLease,
                    isHeldInProcess = runtime.DesktopLock.IsHeldInProcess
                };
            }

            case "stop":
            {
                string reason = args.Get("reason") ?? "emergency_stop";
                _ = session.ReleaseHeldDesktopLease();
                runtime.ComputerUse.StopActiveSession(reason);
                return new
                {
                    stopped = true,
                    reason,
                    isHeldInProcess = runtime.DesktopLock.IsHeldInProcess
                };
            }

            case "focus" or "focuswindow":
            {
                long hwnd = ResolveTargetHwndM8(runtime, args);
                bool focused = runtime.ComputerUse.FocusWindow(hwnd);
                return new
                {
                    hwnd = M8AutomationFormatters.FormatHwndHex(hwnd),
                    focused
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported computer-use action '{args.Get("action")}'.");
        }
    }

    // ==================== 4. uia-control ====================

    private static async Task<object> HandleUiaControlAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string action = NormalizeKey(args.Get("action") ?? "list-windows");
        var runtime = session.GetAutomationRuntime();
        var store = session.GetWorkspaceStore();

        switch (action)
        {
            case "listwindows" or "list":
            {
                bool includeMinimized = args.GetBool("include-minimized", defaultValue: false);
                string? processFilter = args.Get("process-name", "filter", "query");
                string? titleFilter = args.Get("window-title", "title");

                var windows = runtime.ComputerUse.ListWindows(includeMinimized, processFilter);
                if (!string.IsNullOrWhiteSpace(titleFilter))
                {
                    string tf = titleFilter.Trim();
                    windows = windows
                        .Where(w => w.WindowTitle.Contains(tf, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                }

                return new
                {
                    count = windows.Count,
                    hierarchyTier = LeastPrivilegeToolHierarchy.Tier4WindowsUiAutomation,
                    windows = windows.Select(FormatUiaWindowDtoM8).ToArray()
                };
            }

            case "inspect":
            {
                long hwnd = ResolveTargetHwndM8(runtime, args);
                int maxDepth = args.GetInt32("max-depth", defaultValue: 4);
                int maxNodes = args.GetInt32("max-nodes", defaultValue: 120);
                string? projectId = args.Get("project-id");
                string? taskId = args.Get("task-id");
                string? stepId = args.Get("step-id");
                string? threadId = args.Get("thread-id");
                string? operationId = args.Get("operation-id");
                string? grantId = args.Get("grant-id");
                bool pauseOnMissingGrant = args.GetBool("pause-on-missing-grant", defaultValue: true);
                WorkExecutionPolicy policy = args.Has("policy")
                    ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
                    : (projectId is not null ? store.GetWorkExecutionPolicy(projectId, threadId) : WorkExecutionPolicy.AskBeforeEditsAndCommands);

                if (args.Has("grant-decision", "decision"))
                {
                    var recordedGrant = RecordInlineComputerUseGrantM8(
                        runtime,
                        store,
                        hwnd,
                        projectId,
                        threadId,
                        taskId,
                        operationId,
                        args.RequireNonEmpty("grant-decision", "decision"),
                        args.Get("scope-kind"),
                        args.Get("reason"));
                    if (recordedGrant.Decision == ComputerUseGrantDecision.Allow)
                        grantId ??= recordedGrant.Id;
                }

                var outcome = await runtime.ComputerUse.InspectWindowAsync(
                    hwnd: hwnd,
                    maxDepth: maxDepth,
                    maxNodes: maxNodes,
                    projectId: projectId,
                    taskId: taskId,
                    stepId: stepId,
                    threadId: threadId,
                    operationId: operationId,
                    policy: policy,
                    pauseOnMissingGrant: pauseOnMissingGrant,
                    explicitGrantId: grantId,
                    ct: cancellationToken).ConfigureAwait(false);

                var dto = new
                {
                    status = outcome.Status,
                    pausedForApproval = outcome.PausedForApproval,
                    errorCode = outcome.ErrorCode,
                    summary = outcome.Summary,
                    traceId = outcome.Trace.Id,
                    approvalId = outcome.PendingApproval?.Id,
                    window = FormatUiaWindowDtoM8(outcome.Window),
                    rootControl = outcome.RootControl,
                    trace = FormatComputerUseTraceDtoM8(outcome.Trace, store)
                };

                if (!outcome.Ok && !outcome.PausedForApproval)
                    throw new CliCommandException(outcome.ErrorCode ?? "uia_inspect_failed", outcome.Summary, dto);

                return dto;
            }

            case "act" or "execute":
            {
                long hwnd = ResolveTargetHwndM8(runtime, args);
                string uiaAction = args.RequireNonEmpty("uia-action", "kind");
                string? automationId = args.Get("automation-id");
                string? controlName = args.Get("control-name", "name");
                string? controlType = args.Get("control-type");
                string? valueText = args.Get("value", "text");
                string? sessionOwner = args.Get("session-owner");
                string? projectId = args.Get("project-id");
                string? taskId = args.Get("task-id");
                string? stepId = args.Get("step-id");
                string? threadId = args.Get("thread-id");
                string? operationId = args.Get("operation-id");
                string? grantId = args.Get("grant-id");
                bool pauseOnMissingGrant = args.GetBool("pause-on-missing-grant", defaultValue: true);
                WorkExecutionPolicy policy = args.Has("policy")
                    ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
                    : (projectId is not null ? store.GetWorkExecutionPolicy(projectId, threadId) : WorkExecutionPolicy.AskBeforeEditsAndCommands);

                if (args.Has("grant-decision", "decision"))
                {
                    var recordedGrant = RecordInlineComputerUseGrantM8(
                        runtime,
                        store,
                        hwnd,
                        projectId,
                        threadId,
                        taskId,
                        operationId,
                        args.RequireNonEmpty("grant-decision", "decision"),
                        args.Get("scope-kind"),
                        args.Get("reason"));
                    if (recordedGrant.Decision == ComputerUseGrantDecision.Allow)
                        grantId ??= recordedGrant.Id;
                }

                var outcome = await runtime.ComputerUse.ExecuteUiaActionAsync(
                    hwnd: hwnd,
                    action: uiaAction,
                    automationId: automationId,
                    controlName: controlName,
                    controlType: controlType,
                    valueText: valueText,
                    sessionOwnerId: sessionOwner,
                    projectId: projectId,
                    taskId: taskId,
                    stepId: stepId,
                    threadId: threadId,
                    operationId: operationId,
                    policy: policy,
                    pauseOnMissingGrant: pauseOnMissingGrant,
                    explicitGrantId: grantId,
                    ct: cancellationToken).ConfigureAwait(false);

                var dto = new
                {
                    status = outcome.Status,
                    pausedForApproval = outcome.PausedForApproval,
                    errorCode = outcome.ErrorCode,
                    summary = outcome.Summary,
                    traceId = outcome.Trace.Id,
                    approvalId = outcome.PendingApproval?.Id,
                    window = FormatUiaWindowDtoM8(outcome.Window),
                    result = outcome.ActionResult,
                    trace = FormatComputerUseTraceDtoM8(outcome.Trace, store)
                };

                if (!outcome.Ok && !outcome.PausedForApproval)
                    throw new CliCommandException(outcome.ErrorCode ?? "uia_action_failed", outcome.Summary, dto);

                return dto;
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported uia-control action '{args.Get("action")}'.");
        }
    }

    // ==================== 5. screen-capture ====================

    private static async Task<object> HandleScreenCaptureAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        var runtime = session.GetAutomationRuntime();
        var store = session.GetWorkspaceStore();

        string scope = args.Get("scope") ?? (args.Has("hwnd") ? "window" : "display");
        long? hwnd = args.Has("hwnd") ? M8AutomationFormatters.ParseHwnd(args.RequireNonEmpty("hwnd")) : null;
        int displayIndex = args.GetInt32("display-index", defaultValue: 0);
        int? hx = args.GetOptionalInt32("highlight-x");
        int? hy = args.GetOptionalInt32("highlight-y");
        (int X, int Y)? highlightPoint = hx.HasValue && hy.HasValue ? (hx.Value, hy.Value) : null;
        string? projectId = args.Get("project-id");
        string? taskId = args.Get("task-id");
        string? stepId = args.Get("step-id");
        string? threadId = args.Get("thread-id");
        string? grantId = args.Get("grant-id");
        bool requireGrant = args.GetBool("require-grant", defaultValue: false);
        bool pauseOnMissingGrant = args.GetBool("pause-on-missing-grant", defaultValue: true);
        string? outputPath = args.Get("output-path");

        var outcome = await runtime.ComputerUse.CaptureScreenAsync(
            scope: scope,
            hwnd: hwnd,
            displayIndex: displayIndex,
            highlightRect: null,
            highlightPoint: highlightPoint,
            projectId: projectId,
            taskId: taskId,
            stepId: stepId,
            threadId: threadId,
            requireGrant: requireGrant,
            pauseOnMissingGrant: pauseOnMissingGrant,
            explicitGrantId: grantId,
            ct: cancellationToken).ConfigureAwait(false);

        string? savedOutputPath = null;
        if (!string.IsNullOrWhiteSpace(outputPath) && outcome.Capture?.PngBytes is { Length: > 0 } pngBytes)
        {
            savedOutputPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(outputPath, store.ProfileDirectory);
            string? parentDir = Path.GetDirectoryName(savedOutputPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);
            await File.WriteAllBytesAsync(savedOutputPath, pngBytes, cancellationToken).ConfigureAwait(false);
        }

        var dto = new
        {
            status = outcome.Status,
            pausedForApproval = outcome.PausedForApproval,
            errorCode = outcome.ErrorCode,
            summary = outcome.Summary,
            traceId = outcome.Trace.Id,
            approvalId = outcome.PendingApproval?.Id,
            scope = outcome.Capture?.ScopeKind ?? scope,
            widthPx = outcome.Capture?.WidthPx,
            heightPx = outcome.Capture?.HeightPx,
            originPhysicalX = outcome.Capture?.OriginPhysicalX,
            originPhysicalY = outcome.Capture?.OriginPhysicalY,
            dpiScale = outcome.Capture?.DpiScale,
            sha256 = outcome.Capture?.Sha256,
            relativeBlobPath = outcome.Capture?.RelativeBlobPath,
            fullBlobPath = ResolveAutomationSnapshotFullPathM8(store, outcome.Capture?.RelativeBlobPath),
            outputPath = savedOutputPath,
            targetHwndHex = outcome.Capture?.TargetHwndHex,
            targetWindowTitle = outcome.Capture?.TargetWindowTitle,
            indicatorActive = outcome.Capture?.IndicatorActive,
            trace = FormatComputerUseTraceDtoM8(outcome.Trace, store)
        };

        if (!outcome.Ok && !outcome.PausedForApproval)
            throw new CliCommandException(outcome.ErrorCode ?? "screen_capture_failed", outcome.Summary, dto);

        return dto;
    }

    // ==================== 6. host-access ====================

    private static object HandleHostAccess(
        CliSessionContext session,
        CliArgBag args)
    {
        string action = NormalizeKey(args.Get("action") ?? "get-policy");
        var store = session.GetWorkspaceStore();

        switch (action)
        {
            case "getpolicy" or "policy":
            {
                string? projectId = args.Get("project-id");
                string? threadId = args.Get("thread-id");
                var pol = store.GetHostAccessPolicy(projectId, threadId);
                return new
                {
                    scopeKey = pol.ScopeKey,
                    projectId = pol.ProjectId,
                    threadId = pol.ThreadId,
                    mode = M8AutomationFormatters.FormatHostAccessMode(pol.Mode),
                    warningAcknowledged = pol.WarningAcknowledged,
                    updatedUtc = pol.UpdatedUtc
                };
            }

            case "setpolicy":
            {
                string? projectId = args.Get("project-id");
                string? threadId = args.Get("thread-id");
                HostAccessMode mode = M8AutomationFormatters.ParseHostAccessMode(args.RequireNonEmpty("mode"));
                bool acknowledgeWarning = args.GetBool("acknowledge-warning", defaultValue: false);
                var pol = store.SetHostAccessPolicy(projectId, threadId, mode, acknowledgeWarning);
                return new
                {
                    scopeKey = pol.ScopeKey,
                    projectId = pol.ProjectId,
                    threadId = pol.ThreadId,
                    mode = M8AutomationFormatters.FormatHostAccessMode(pol.Mode),
                    warningAcknowledged = pol.WarningAcknowledged,
                    updatedUtc = pol.UpdatedUtc
                };
            }

            case "grant":
            {
                string? projectId = args.Get("project-id");
                string? threadId = args.Get("thread-id");
                string? taskId = args.Get("task-id");
                HostCapability capability = M8AutomationFormatters.ParseHostCapability(args.RequireNonEmpty("capability"));
                HostGrantScopeKind scopeKind = M8AutomationFormatters.ParseHostGrantScopeKind(
                    args.Get("scope-kind", "scope") ?? "directory");
                WorkGrantDecision decision = WorkFormatters.ParseGrantDecision(args.Get("decision") ?? "allow");
                bool destructiveConfirmed = args.GetBool("confirm-destructive", defaultValue: false) ||
                                            args.GetBool("destructive-confirmed", defaultValue: false);
                string rawPath = args.Get("path", "scope-path", "target-path")
                    ?? (scopeKind == HostGrantScopeKind.ElevatedFullAccess ? "*" : throw new CliCommandException("invalid_argument", "Required argument '--path' is missing for host-access grant."));

                string resolvedPath;
                if (scopeKind == HostGrantScopeKind.ElevatedFullAccess && rawPath.Trim() == "*")
                {
                    resolvedPath = "*";
                }
                else
                {
                    resolvedPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(rawPath, store.ProfileDirectory);
                }

                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var grant = store.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: args.Get("grant-id", "id") ?? $"hag_{Guid.NewGuid():N}",
                    ProjectId: projectId,
                    ThreadId: threadId,
                    TaskId: taskId,
                    ScopeKind: scopeKind,
                    Capability: capability,
                    Decision: decision,
                    ResolvedHostPath: resolvedPath,
                    OperationId: args.Get("operation-id"),
                    DestructiveConfirmed: destructiveConfirmed,
                    Consumed: false,
                    Revoked: false,
                    Reason: args.Get("reason") ?? $"CLI host grant ({M8AutomationFormatters.FormatHostCapability(capability)}, {M8AutomationFormatters.FormatHostGrantScopeKind(scopeKind)})",
                    CreatedUtc: now,
                    UpdatedUtc: now));

                return new
                {
                    id = grant.Id,
                    grantId = grant.Id,
                    capability = M8AutomationFormatters.FormatHostCapability(grant.Capability),
                    scopeKind = M8AutomationFormatters.FormatHostGrantScopeKind(grant.ScopeKind),
                    decision = WorkFormatters.FormatGrantDecision(grant.Decision),
                    resolvedHostPath = grant.ResolvedHostPath,
                    destructiveConfirmed = grant.DestructiveConfirmed,
                    grant = FormatHostAccessGrantDtoM8(grant)
                };
            }

            case "listgrants" or "grants":
            {
                string? projectId = args.Get("project-id");
                bool includeRevoked = args.GetBool("include-revoked", defaultValue: false);
                var grants = store.ListHostAccessGrants(projectId, includeRevoked);
                return new
                {
                    count = grants.Count,
                    grants = grants.Select(FormatHostAccessGrantDtoM8).ToArray()
                };
            }

            case "revokegrant" or "revoke":
            {
                string grantId = args.RequireNonEmpty("grant-id", "id");
                var revoked = store.RevokeHostAccessGrant(grantId);
                return new
                {
                    id = revoked.Id,
                    grantId = revoked.Id,
                    revoked = revoked.Revoked,
                    grant = FormatHostAccessGrantDtoM8(revoked)
                };
            }

            case "journal" or "listjournal":
            {
                string? projectId = args.Get("project-id");
                string? taskId = args.Get("task-id");
                string? category = args.Get("category");
                int limit = args.GetInt32("limit", defaultValue: 200);
                var entries = store.ListHostActionJournal(projectId, taskId, category, limit);
                return new
                {
                    count = entries.Count,
                    entries = entries.Select(FormatHostJournalDtoM8).ToArray()
                };
            }

            case "checkguard" or "guard":
            {
                string? rawPath = args.Get("path", "target-path");
                string? rawCommand = args.Get("command");
                if (string.IsNullOrWhiteSpace(rawPath) && string.IsNullOrWhiteSpace(rawCommand))
                {
                    throw new CliCommandException("invalid_argument", "Provide --path and/or --command for host-access --action check-guard.");
                }

                string? validatedPath = null;
                if (!string.IsNullOrWhiteSpace(rawPath))
                {
                    validatedPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(rawPath, store.ProfileDirectory);
                }

                bool isDestructive = false;
                string? safetyReason = null;
                if (!string.IsNullOrWhiteSpace(rawCommand))
                {
                    var cmdSafety = HostSafetyBoundaryGuard.ValidatePowerShellCommandOrThrow(rawCommand, store.ProfileDirectory);
                    isDestructive = cmdSafety.IsDestructive;
                    safetyReason = cmdSafety.DestructiveReasons.Count > 0 ? string.Join("; ", cmdSafety.DestructiveReasons) : null;
                }

                return new
                {
                    allowed = true,
                    resolvedPath = validatedPath,
                    isDestructive,
                    destructiveReason = safetyReason
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported host-access action '{args.Get("action")}'.");
        }
    }

    // ==================== 7. host-file ====================

    private static async Task<object> HandleHostFileAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        var runtime = session.GetAutomationRuntime();
        var store = session.GetWorkspaceStore();

        string action = NormalizeKey(args.RequireNonEmpty("action"));
        bool confirmDestructive = args.GetBool("confirm-destructive", defaultValue: false) ||
                                  args.GetBool("destructive-confirmed", defaultValue: false);
        string? grantId = args.Get("grant-id");

        if (action == "resume")
        {
            string journalId = args.RequireNonEmpty("journal-id", "id");
            var resumed = await runtime.HostFiles
                .ResumeApprovedJournalAsync(journalId, grantId, confirmDestructive, cancellationToken)
                .ConfigureAwait(false);
            return FormatHostFileOutcomeDtoM8(resumed);
        }

        if (action == "deny")
        {
            string journalId = args.RequireNonEmpty("journal-id", "id");
            var denied = runtime.HostFiles.DenyPendingJournal(journalId, args.Get("reason"));
            return new
            {
                journalId = denied.Id,
                status = denied.Status,
                errorCode = denied.ErrorCode,
                summary = denied.Summary,
                journal = FormatHostJournalDtoM8(denied)
            };
        }

        string path = args.RequireNonEmpty("path", "target-path");
        string? destPath = args.Get("dest-path", "destination-path", "to", "new-path");
        string? workingDir = args.Get("working-dir", "working-directory", "cwd");
        string? projectId = args.Get("project-id");
        string? taskId = args.Get("task-id");
        string? stepId = args.Get("step-id");
        string? threadId = args.Get("thread-id");
        string? operationId = args.Get("operation-id");
        bool approvePlan = args.GetBool("approve-plan", defaultValue: false);
        bool pauseOnMissingGrant = args.GetBool("pause-on-missing-grant", defaultValue: true);
        int maxBytes = args.GetInt32("max-bytes", defaultValue: HostFileActionService.DefaultMaxReadBytes);
        int timeoutMs = args.GetInt32("timeout-ms", defaultValue: HostFileActionService.DefaultExecuteTimeoutMs);
        WorkExecutionPolicy policy = args.Has("policy")
            ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
            : (projectId is not null ? store.GetWorkExecutionPolicy(projectId, threadId) : WorkExecutionPolicy.AskBeforeEditsAndCommands);

        string? content = args.Get("content");
        byte[]? contentBytes = null;
        if (args.Has("content-base64"))
        {
            try
            {
                contentBytes = Convert.FromBase64String(args.RequireNonEmpty("content-base64"));
            }
            catch (FormatException ex)
            {
                throw new CliCommandException("invalid_argument", $"Invalid Base64 in '--content-base64': {ex.Message}");
            }
        }
        else if (args.Has("content-file"))
        {
            string contentFile = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(args.RequireNonEmpty("content-file"), store.ProfileDirectory);
            if (!File.Exists(contentFile))
                throw new WorkspaceNotFoundException("file_not_found", $"Content file '{contentFile}' was not found.");
            contentBytes = await File.ReadAllBytesAsync(contentFile, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<string>? execArgs = args.Has("args-json", "arguments-json", "args", "arguments")
            ? ParseJsonStringArray(args.Get("args-json", "arguments-json", "args", "arguments"), "args-json")
            : null;

        var outcome = await runtime.HostFiles.ExecuteAsync(
            new HostFileActionRequest(
                Action: action,
                Path: path,
                DestinationPath: destPath,
                Content: content,
                ContentBytes: contentBytes,
                Arguments: execArgs,
                WorkingDirectory: workingDir,
                ProjectId: projectId,
                TaskId: taskId,
                StepId: stepId,
                ThreadId: threadId,
                OperationId: operationId,
                Policy: policy,
                DestructiveConfirmed: confirmDestructive,
                PauseOnMissingGrant: pauseOnMissingGrant,
                ExplicitGrantId: grantId,
                MaxBytes: maxBytes,
                TimeoutMs: timeoutMs,
                PlanApproved: approvePlan),
            cancellationToken).ConfigureAwait(false);

        return FormatHostFileOutcomeDtoM8(outcome);
    }

    // ==================== 8. powershell-run ====================

    private static async Task<object> HandlePowerShellRunAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        var runtime = session.GetAutomationRuntime();
        var store = session.GetWorkspaceStore();
        string action = NormalizeKey(args.Get("action") ?? "run");

        string? projectId = args.Get("project-id");
        string? taskId = args.Get("task-id");
        string? stepId = args.Get("step-id");
        string? threadId = args.Get("thread-id");
        string? operationId = args.Get("operation-id");
        string? grantId = args.Get("grant-id");
        bool confirmDestructive = args.GetBool("confirm-destructive", defaultValue: false) ||
                                  args.GetBool("destructive-confirmed", defaultValue: false);
        bool pauseOnMissingGrant = args.GetBool("pause-on-missing-grant", defaultValue: true);
        bool approvePlan = args.GetBool("approve-plan", defaultValue: false);
        WorkExecutionPolicy policy = args.Has("policy")
            ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
            : (projectId is not null ? store.GetWorkExecutionPolicy(projectId, threadId) : WorkExecutionPolicy.AskBeforeEditsAndCommands);

        switch (action)
        {
            case "preview":
            {
                var req = BuildPowerShellRequestM8(args, projectId, taskId, stepId, threadId, operationId, policy, confirmDestructive, pauseOnMissingGrant, grantId, approvePlan);
                var (journal, mirrored, safety) = runtime.PowerShellRunner.CreatePreview(req);
                return new
                {
                    journalId = journal.Id,
                    commandRunId = mirrored?.CommandRunId ?? journal.SecondaryPath,
                    status = journal.Status,
                    shell = req.Shell,
                    workingDirectory = journal.WorkingDirectory,
                    commandText = journal.CommandText,
                    expectedEffects = journal.ExpectedEffects,
                    isDestructive = safety.IsDestructive,
                    destructiveReason = safety.DestructiveReasons.Count > 0 ? string.Join("; ", safety.DestructiveReasons) : null,
                    journal = FormatHostJournalDtoM8(journal),
                    commandRun = mirrored is null ? null : FormatCommandRunDto(mirrored)
                };
            }

            case "run":
            {
                string? existingId = args.Get("journal-id", "command-run-id", "id");
                HostPowerShellOutcome outcome;
                if (!string.IsNullOrWhiteSpace(existingId) && !args.Has("command", "script-path"))
                {
                    outcome = await runtime.PowerShellRunner.RunOrPauseAsync(
                        journalId: existingId,
                        policy: policy,
                        destructiveConfirmed: confirmDestructive,
                        pauseOnMissingGrant: pauseOnMissingGrant,
                        explicitGrantId: grantId,
                        planApproved: approvePlan,
                        ct: cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    var req = BuildPowerShellRequestM8(args, projectId, taskId, stepId, threadId, operationId, policy, confirmDestructive, pauseOnMissingGrant, grantId, approvePlan);
                    outcome = await runtime.PowerShellRunner.RunOrPauseAsync(req, cancellationToken).ConfigureAwait(false);
                }

                return FormatPowerShellOutcomeDtoM8(outcome);
            }

            case "start":
            {
                string? targetId = args.Get("journal-id", "command-run-id", "id");
                if (string.IsNullOrWhiteSpace(targetId))
                {
                    var req = BuildPowerShellRequestM8(args, projectId, taskId, stepId, threadId, operationId, policy, confirmDestructive, pauseOnMissingGrant, grantId, approvePlan);
                    var (previewJournal, _, _) = runtime.PowerShellRunner.CreatePreview(req);
                    targetId = previewJournal.Id;
                }

                var (journal, pid, mirrored) = await runtime.PowerShellRunner
                    .StartAsync(targetId, grantId, confirmDestructive, cancellationToken)
                    .ConfigureAwait(false);

                return new
                {
                    journalId = journal.Id,
                    commandRunId = mirrored?.CommandRunId ?? journal.SecondaryPath,
                    pid,
                    status = journal.Status,
                    workingDirectory = journal.WorkingDirectory,
                    commandText = journal.CommandText,
                    expectedEffects = journal.ExpectedEffects,
                    journal = FormatHostJournalDtoM8(journal),
                    commandRun = mirrored is null ? null : FormatCommandRunDto(mirrored)
                };
            }

            case "status":
            {
                string targetId = args.RequireNonEmpty("journal-id", "command-run-id", "id");
                var snap = runtime.PowerShellRunner.GetLiveSnapshot(targetId);
                if (snap is null)
                {
                    var journal = store.RequireHostActionJournal(targetId);
                    return new
                    {
                        journalId = journal.Id,
                        commandRunId = journal.SecondaryPath,
                        isRunning = journal.Status == "running",
                        pid = journal.Pid,
                        exitCode = journal.ExitCode,
                        status = journal.Status,
                        stdout = journal.Stdout,
                        stderr = journal.Stderr,
                        outputTruncated = journal.OutputTruncated,
                        journal = FormatHostJournalDtoM8(journal)
                    };
                }

                var resolvedJournal = store.GetHostActionJournal(targetId)
                    ?? store.ListHostActionJournal(limit: 500).LastOrDefault(j =>
                        string.Equals(j.SecondaryPath, targetId, StringComparison.Ordinal) ||
                        string.Equals(j.OperationId, targetId, StringComparison.Ordinal));
                return new
                {
                    journalId = resolvedJournal?.Id ?? targetId,
                    commandRunId = snap.CommandRunId,
                    isRunning = snap.IsRunning,
                    pid = snap.Pid,
                    exitCode = snap.ExitCode,
                    status = resolvedJournal?.Status ?? WorkFormatters.FormatCommandStatus(snap.Status),
                    stdout = snap.StdoutText,
                    stderr = snap.StderrText,
                    stdoutText = snap.StdoutText,
                    stderrText = snap.StderrText,
                    stdoutTruncated = snap.StdoutTruncated,
                    stderrTruncated = snap.StderrTruncated,
                    outputTruncated = snap.OutputTruncated,
                    workingDirectory = snap.WorkingDirectory,
                    commandText = snap.CommandDisplay,
                    journal = resolvedJournal is null ? null : FormatHostJournalDtoM8(resolvedJournal)
                };
            }

            case "wait":
            {
                string targetId = args.RequireNonEmpty("journal-id", "command-run-id", "id");
                var outcome = await runtime.PowerShellRunner.WaitForCompletionAsync(targetId, cancellationToken).ConfigureAwait(false);
                return FormatPowerShellOutcomeDtoM8(outcome);
            }

            case "stop":
            {
                string targetId = args.RequireNonEmpty("journal-id", "command-run-id", "id");
                string reason = args.Get("reason") ?? "stopped";
                var outcome = await runtime.PowerShellRunner.StopAsync(targetId, reason, cancellationToken).ConfigureAwait(false);
                return FormatPowerShellOutcomeDtoM8(outcome);
            }

            case "deny":
            {
                string targetId = args.RequireNonEmpty("journal-id", "command-run-id", "id");
                var denied = runtime.PowerShellRunner.DenyPendingJournal(targetId, args.Get("reason"));
                return new
                {
                    journalId = denied.Id,
                    commandRunId = denied.SecondaryPath,
                    status = denied.Status,
                    errorCode = denied.ErrorCode,
                    summary = denied.Summary,
                    journal = FormatHostJournalDtoM8(denied)
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported powershell-run action '{args.Get("action")}'.");
        }
    }

    // ==================== 9. voice-input ====================

    private static async Task<object> HandleVoiceInputAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        var runtime = session.GetAutomationRuntime();
        var store = session.GetWorkspaceStore();
        string action = NormalizeKey(args.Get("action") ?? "status");

        ChatConnection? ResolveSelectedVoiceConnection(string? explicitConnId, VoiceInputSettingsRecord currentSettings)
        {
            string? targetConnId = !string.IsNullOrWhiteSpace(explicitConnId)
                ? explicitConnId.Trim()
                : (!string.IsNullOrWhiteSpace(currentSettings.ProviderConnectionId)
                    ? currentSettings.ProviderConnectionId
                    : session.ActiveConnectionId);
            if (string.IsNullOrWhiteSpace(targetConnId))
                return null;

            return !string.IsNullOrWhiteSpace(explicitConnId)
                ? RequireConnection(session.GetChatStore(), targetConnId)
                : session.GetChatStore().GetConnection(targetConnId);
        }

        switch (action)
        {
            case "status":
            {
                var currentSettings = store.GetVoiceInputSettings();
                var conn = ResolveSelectedVoiceConnection(args.Get("connection-id", "connection"), currentSettings);
                var snap = runtime.VoiceInput.GetStatus(conn);
                return new
                {
                    isRecording = snap.IsRecording,
                    localDisclosureSummary = snap.LocalDisclosureSummary,
                    providerDisclosureSummary = snap.ProviderDisclosureSummary,
                    settings = FormatVoiceSettingsDtoM8(snap.Settings),
                    devices = snap.Devices.Select(FormatMicDeviceDtoM8).ToArray()
                };
            }

            case "devices":
            {
                var devices = runtime.VoiceInput.ListDevices();
                return new
                {
                    count = devices.Count,
                    devices = devices.Select(FormatMicDeviceDtoM8).ToArray()
                };
            }

            case "configure" or "save":
            {
                var current = store.GetVoiceInputSettings();
                VoiceTranscriptionMode? mode = args.Has("mode")
                    ? M8AutomationFormatters.ParseVoiceTranscriptionMode(args.RequireNonEmpty("mode"))
                    : null;
                VoiceTranscriptionMode effectiveMode = mode ?? current.TranscriptionMode;

                bool? ackLocal = args.Has("acknowledge-local-disclosure")
                    ? args.GetBool("acknowledge-local-disclosure", defaultValue: false)
                    : null;
                bool? ackProvider = args.Has("acknowledge-provider-disclosure")
                    ? args.GetBool("acknowledge-provider-disclosure", defaultValue: false)
                    : null;

                if (args.Has("acknowledge-disclosure"))
                {
                    bool ackVal = args.GetBool("acknowledge-disclosure", defaultValue: false);
                    if (effectiveMode == VoiceTranscriptionMode.Provider)
                        ackProvider = ackVal;
                    else
                        ackLocal = ackVal;
                }

                string? connId = args.Has("connection-id", "connection")
                    ? (args.Get("connection-id", "connection") ?? "")
                    : null;
                if (!string.IsNullOrWhiteSpace(connId))
                    _ = RequireConnection(session.GetChatStore(), connId);

                var updated = runtime.VoiceInput.Configure(
                    selectedDeviceId: args.Get("device-id"),
                    selectedDeviceName: args.Get("device-name"),
                    mode: mode,
                    providerConnectionId: connId,
                    acknowledgeLocalDisclosure: ackLocal,
                    acknowledgeProviderDisclosure: ackProvider,
                    silenceTimeoutMs: args.GetOptionalInt32("silence-timeout-ms"),
                    maxRecordMs: args.GetOptionalInt32("max-record-ms"));

                return new
                {
                    settings = FormatVoiceSettingsDtoM8(updated),
                    selectedDeviceId = updated.SelectedDeviceId,
                    selectedDeviceName = updated.SelectedDeviceName,
                    mode = M8AutomationFormatters.FormatVoiceTranscriptionMode(updated.TranscriptionMode),
                    providerConnectionId = updated.ProviderConnectionId,
                    disclosureAcknowledgedLocal = updated.DisclosureAcknowledgedLocal,
                    disclosureAcknowledgedProvider = updated.DisclosureAcknowledgedProvider
                };
            }

            case "dictate":
            {
                var current = store.GetVoiceInputSettings();
                VoiceTranscriptionMode? modeOverride = args.Has("mode")
                    ? M8AutomationFormatters.ParseVoiceTranscriptionMode(args.RequireNonEmpty("mode"))
                    : null;
                string? explicitConnId = args.Get("connection-id", "connection");
                var conn = ResolveSelectedVoiceConnection(explicitConnId, current);
                string? threadId = args.Get("thread-id");
                bool isPrivate = args.GetBool("private", defaultValue: false);
                bool allowPrivateProviderAudio = args.GetBool("allow-private-provider-audio", defaultValue: false);
                bool acknowledgeDisclosure = args.GetBool("acknowledge-disclosure", defaultValue: false);
                string? wavPath = args.Get("wav-path");
                if (!string.IsNullOrWhiteSpace(wavPath))
                    wavPath = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(wavPath, store.ProfileDirectory);

                var result = await runtime.VoiceInput.DictateAsync(
                    modeOverride: modeOverride,
                    deviceIdOverride: args.Get("device-id"),
                    providerConnection: conn,
                    acknowledgeDisclosure: acknowledgeDisclosure,
                    isPrivateThread: isPrivate,
                    allowPrivateProviderAudio: allowPrivateProviderAudio,
                    threadId: threadId,
                    wavFilePath: wavPath,
                    simulatedTranscript: args.Get("simulate-transcript"),
                    simulatedFault: args.Get("simulate-fault"),
                    timeoutMsOverride: args.GetOptionalInt32("timeout-ms", "timeout"),
                    ct: cancellationToken).ConfigureAwait(false);

                string? updatedDraft = null;
                if (!string.IsNullOrWhiteSpace(threadId))
                {
                    string cleanThreadId = threadId.Trim();
                    var existingBinding = store.GetThreadBinding(cleanThreadId);
                    string priorDraft = existingBinding?.Draft ?? "";
                    updatedDraft = string.IsNullOrWhiteSpace(priorDraft)
                        ? result.TranscriptText
                        : $"{priorDraft.TrimEnd()} {result.TranscriptText}";

                    var chatStore = session.GetChatStore();
                    try
                    {
                        chatStore.SaveDraft(cleanThreadId, updatedDraft);
                    }
                    catch
                    {
                    }

                    if (existingBinding is not null)
                    {
                        _ = store.BindThread(
                            cleanThreadId,
                            existingBinding.ProjectId,
                            existingBinding.IsPrivate,
                            updatedDraft,
                            existingBinding.Title);
                    }
                }

                return new
                {
                    transcriptText = result.TranscriptText,
                    text = result.TranscriptText,
                    mode = result.Mode,
                    deviceId = result.DeviceId,
                    deviceName = result.DeviceName,
                    durationMs = result.DurationMs,
                    disclosureSummary = result.DisclosureSummary,
                    threadId,
                    composerDraft = updatedDraft ?? result.TranscriptText,
                    autoSent = false
                };
            }

            case "abort" or "stop":
            {
                await runtime.VoiceInput.AbortAsync().ConfigureAwait(false);
                return new
                {
                    aborted = true,
                    isRecording = runtime.VoiceInput.IsRecording
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported voice-input action '{args.Get("action")}'.");
        }
    }

    // ==================== 10. automation-stop ====================

    private static async Task<object> HandleAutomationStopAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string reason = args.Get("reason") ?? "emergency_stop";
        bool releasedCliLease = session.ReleaseHeldDesktopLease();
        var runtime = session.GetAutomationRuntime();
        var summary = await runtime.EmergencyStopAllAsync(reason).ConfigureAwait(false);
        bool anyConnectedBrowser = session.GetWorkspaceStore().ListBrowserSessions()
            .Any(static s => s.Status == BrowserSessionStatus.Connected);
        bool hasActive = anyConnectedBrowser ||
                         runtime.DesktopLock.IsHeldInProcess ||
                         runtime.HostFiles.ActiveProcessCount > 0 ||
                         runtime.PowerShellRunner.ActiveProcessCount > 0 ||
                         runtime.VoiceInput.IsRecording;

        return new
        {
            stopped = true,
            reason,
            stoppedBrowserSessions = summary.StoppedBrowserSessions,
            stoppedHostProcesses = summary.StoppedHostProcesses,
            releasedDesktopLock = summary.ReleasedDesktopLock || releasedCliLease,
            abortedVoiceRecording = summary.AbortedVoiceRecording,
            hasActiveAutomation = hasActive
        };
    }

    // ==================== M8 CLI Helpers & DTO Formatters ====================

    private static string ResolveRequiredBrowserSessionIdM8(M8AutomationRuntime runtime, CliArgBag args)
    {
        string? explicitId = args.Get("session-id", "id");
        if (!string.IsNullOrWhiteSpace(explicitId))
            return explicitId.Trim();

        var resolved = runtime.BrowserSessions.ResolveSessionForContext(
            sessionId: null,
            projectId: args.Get("project-id"),
            threadId: args.Get("thread-id"));
        if (resolved is not null)
            return resolved.Id;

        throw new CliCommandException("invalid_argument", "Required argument '--session-id' is missing and no active browser session was found.");
    }

    private static string CanonicalizeBrowserToolNameM8(string rawTool) =>
        NormalizeKey(rawTool) switch
        {
            "navigate" or "browsernavigate" => M8ToolCatalog.BrowserNavigate,
            "inspect" or "browserinspect" => M8ToolCatalog.BrowserInspect,
            "click" or "browserclick" => M8ToolCatalog.BrowserClick,
            "type" or "browsertype" => M8ToolCatalog.BrowserType,
            "fillform" or "browserfillform" => M8ToolCatalog.BrowserFillForm,
            "scroll" or "browserscroll" => M8ToolCatalog.BrowserScroll,
            "screenshot" or "browserscreenshot" => M8ToolCatalog.BrowserScreenshot,
            "session" or "browsersession" => M8ToolCatalog.BrowserSession,
            _ => throw new CliCommandException("invalid_argument", $"Unsupported browser-tool '{rawTool}'.")
        };

    private static JsonElement BuildBrowserToolArgumentsM8(CliArgBag args)
    {
        var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (args.Has("args-json", "arguments-json"))
        {
            string rawJson = args.RequireNonEmpty("args-json", "arguments-json");
            try
            {
                using var parsed = JsonDocument.Parse(rawJson);
                if (parsed.RootElement.ValueKind != JsonValueKind.Object)
                    throw new CliCommandException("invalid_argument", "Option '--args-json' must be a JSON object.");
                foreach (var prop in parsed.RootElement.EnumerateObject())
                    dict[prop.Name] = prop.Value.Clone();
            }
            catch (JsonException ex)
            {
                throw new CliCommandException("invalid_argument", $"Malformed JSON in '--args-json': {ex.Message}");
            }
        }

        if (args.Has("session-id", "id"))
            dict["sessionId"] = args.RequireNonEmpty("session-id", "id");
        if (args.Has("tab-id"))
            dict["tabId"] = args.RequireNonEmpty("tab-id");
        if (args.Has("action"))
            dict["action"] = args.RequireNonEmpty("action");
        if (args.Has("url"))
            dict["url"] = args.RequireNonEmpty("url");
        if (args.Has("direction"))
            dict["direction"] = args.RequireNonEmpty("direction");
        if (args.Has("selector"))
            dict["selector"] = args.RequireNonEmpty("selector");
        if (args.Has("ref-id"))
            dict["refId"] = args.RequireNonEmpty("ref-id");
        if (args.Has("text"))
            dict["text"] = args.Get("text") ?? "";
        if (args.Has("button"))
            dict["button"] = args.RequireNonEmpty("button");
        if (args.Has("clear-first"))
            dict["clearFirst"] = args.GetBool("clear-first", defaultValue: true);
        if (args.Has("press-enter"))
            dict["pressEnter"] = args.GetBool("press-enter", defaultValue: false);
        if (args.Has("submit"))
            dict["submit"] = args.GetBool("submit", defaultValue: false);
        if (args.Has("full-page"))
            dict["fullPage"] = args.GetBool("full-page", defaultValue: false);
        if (args.Has("force-new-session", "force-new"))
        {
            dict["forceNewSession"] = args.Has("force-new-session")
                ? args.GetBool("force-new-session", defaultValue: false)
                : args.GetBool("force-new", defaultValue: false);
        }
        if (args.Has("use-loopback-fixture"))
            dict["useLoopbackFixture"] = args.GetBool("use-loopback-fixture", defaultValue: false);
        if (args.Has("headless"))
            dict["headless"] = args.GetBool("headless", defaultValue: false);
        if (args.Has("profile-name"))
            dict["profileName"] = args.RequireNonEmpty("profile-name");
        if (args.Has("cdp-port"))
            dict["cdpPort"] = args.RequireInt32("cdp-port");
        if (args.Has("cdp-url", "endpoint-url"))
            dict["cdpEndpointUrl"] = args.RequireNonEmpty("cdp-url", "endpoint-url");
        if (args.Has("delta-x"))
            dict["deltaX"] = args.RequireInt32("delta-x");
        if (args.Has("delta-y"))
            dict["deltaY"] = args.RequireInt32("delta-y");
        if (args.Has("x"))
            dict["x"] = args.RequireInt32("x");
        if (args.Has("y"))
            dict["y"] = args.RequireInt32("y");
        if (args.Has("fields-json"))
        {
            string rawFields = args.RequireNonEmpty("fields-json");
            try
            {
                using var fieldsDoc = JsonDocument.Parse(rawFields);
                if (fieldsDoc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new CliCommandException("invalid_argument", "Option '--fields-json' must be a JSON object.");
                dict["fields"] = fieldsDoc.RootElement.Clone();
            }
            catch (JsonException ex)
            {
                throw new CliCommandException("invalid_argument", $"Malformed JSON in '--fields-json': {ex.Message}");
            }
        }

        byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(dict, WireJsonOptions);
        using var finalDoc = JsonDocument.Parse(serialized);
        return finalDoc.RootElement.Clone();
    }

    private static long ResolveTargetHwndM8(M8AutomationRuntime runtime, CliArgBag args)
    {
        if (args.Has("hwnd"))
            return M8AutomationFormatters.ParseHwnd(args.RequireNonEmpty("hwnd"));

        string? procFilter = args.Get("process-name");
        string? titleFilter = args.Get("window-title", "title");
        if (!string.IsNullOrWhiteSpace(procFilter) || !string.IsNullOrWhiteSpace(titleFilter))
        {
            var windows = runtime.ComputerUse.ListWindows(includeMinimized: false, processFilter: procFilter);
            if (!string.IsNullOrWhiteSpace(titleFilter))
            {
                string tf = titleFilter.Trim();
                windows = windows.Where(w => w.WindowTitle.Contains(tf, StringComparison.OrdinalIgnoreCase)).ToArray();
            }

            if (windows.Count > 0)
                return windows[0].HwndValue;

            throw new WorkspaceNotFoundException("window_not_found", $"No visible desktop window matched '{procFilter ?? titleFilter}'.");
        }

        throw new CliCommandException("invalid_argument", "Provide --hwnd (or --process-name / --window-title) to target a window.");
    }

    private static ComputerUseGrantRecord RecordInlineComputerUseGrantM8(
        M8AutomationRuntime runtime,
        WorkspaceStore store,
        long? hwnd,
        string? projectId,
        string? threadId,
        string? taskId,
        string? operationId,
        string rawDecision,
        string? rawScopeKind,
        string? reason)
    {
        ComputerUseGrantDecision decision = M8AutomationFormatters.ParseComputerUseGrantDecision(rawDecision);
        ComputerUseGrantScopeKind scopeKind = !string.IsNullOrWhiteSpace(rawScopeKind)
            ? M8AutomationFormatters.ParseComputerUseGrantScopeKind(rawScopeKind)
            : NormalizeKey(rawDecision) switch
            {
                "allowonce" => ComputerUseGrantScopeKind.Once,
                "allowtask" or "task" => ComputerUseGrantScopeKind.Task,
                "allowwindow" => ComputerUseGrantScopeKind.AppWindow,
                "allowapp" or "allowproject" => ComputerUseGrantScopeKind.ProcessExecutable,
                "allowfulldesktop" => ComputerUseGrantScopeKind.FullDesktop,
                _ => hwnd.HasValue ? ComputerUseGrantScopeKind.AppWindow : ComputerUseGrantScopeKind.FullDesktop
            };

        UiaWindowSummary? win = hwnd.HasValue ? runtime.ComputerUse.UiaBackend.TryGetWindowInfo(hwnd.Value) : null;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return store.RecordComputerUseGrant(new ComputerUseGrantRecord(
            Id: $"cug_{Guid.NewGuid():N}",
            ProjectId: projectId,
            ThreadId: threadId,
            TaskId: taskId,
            ScopeKind: scopeKind,
            Decision: decision,
            ProcessName: win?.ProcessName ?? "",
            ExecutablePath: win?.ExecutablePath ?? "",
            WindowTitlePattern: win?.WindowTitle ?? "",
            HwndHex: scopeKind == ComputerUseGrantScopeKind.FullDesktop || !hwnd.HasValue ? "" : M8AutomationFormatters.FormatHwndHex(hwnd.Value),
            OperationId: scopeKind == ComputerUseGrantScopeKind.Once ? operationId : null,
            Consumed: false,
            Revoked: false,
            Reason: reason ?? $"Inline CLI Computer Use {M8AutomationFormatters.FormatComputerUseGrantDecision(decision)}",
            CreatedUtc: now,
            UpdatedUtc: now));
    }

    private static HostPowerShellRequest BuildPowerShellRequestM8(
        CliArgBag args,
        string? projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        string? operationId,
        WorkExecutionPolicy policy,
        bool confirmDestructive,
        bool pauseOnMissingGrant,
        string? grantId,
        bool approvePlan)
    {
        string? command = args.Get("command");
        string? scriptPath = args.Get("script-path");
        if (string.IsNullOrWhiteSpace(command) && string.IsNullOrWhiteSpace(scriptPath))
            throw new CliCommandException("invalid_argument", "Provide --command or --script-path for powershell-run.");

        IReadOnlyList<string>? psArgs = args.Has("args-json", "arguments-json", "args", "arguments")
            ? ParseJsonStringArray(args.Get("args-json", "arguments-json", "args", "arguments"), "args-json")
            : null;
        string? workingDir = args.Get("working-dir", "working-directory", "cwd");
        string expectedEffects = args.Get("expected-effects", "effects")
            ?? $"Execute PowerShell {(string.IsNullOrWhiteSpace(scriptPath) ? "command" : $"script '{Path.GetFileName(scriptPath)}'")}";
        string shell = args.Get("shell") ?? "windows_powershell";
        int timeoutMs = args.GetInt32("timeout-ms", defaultValue: 30_000);
        int maxOutputBytes = args.GetInt32("max-output-bytes", defaultValue: 262_144);

        return new HostPowerShellRequest(
            Command: command,
            ScriptPath: scriptPath,
            Arguments: psArgs,
            WorkingDirectory: workingDir,
            ExpectedEffects: expectedEffects,
            Shell: shell,
            TimeoutMs: timeoutMs,
            MaxOutputBytes: maxOutputBytes,
            ProjectId: projectId,
            TaskId: taskId,
            StepId: stepId,
            ThreadId: threadId,
            OperationId: operationId,
            Policy: policy,
            DestructiveConfirmed: confirmDestructive,
            PauseOnMissingGrant: pauseOnMissingGrant,
            ExplicitGrantId: grantId,
            PlanApproved: approvePlan);
    }

    private static string? ResolveAutomationSnapshotFullPathM8(WorkspaceStore store, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return null;

        try
        {
            string normalizedRel = relativePath.Trim().Replace('/', Path.DirectorySeparatorChar);
            string fullPath = Path.GetFullPath(Path.Combine(store.ProfileDirectory, normalizedRel));
            string snapshotsDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(store.AutomationSnapshotsDirectory));
            return ScopedFileExplorer.IsSameOrDescendantPath(fullPath, snapshotsDir) ? fullPath : null;
        }
        catch
        {
            return null;
        }
    }

    private static ConsequentialSubmissionPreview? TryParsePendingSubmissionPreviewM8(string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            JsonElement previewEl = TryGetJsonProp(root, "preview", out var nested) && nested.ValueKind == JsonValueKind.Object
                ? nested
                : root;
            return JsonSerializer.Deserialize<ConsequentialSubmissionPreview>(previewEl.GetRawText(), WireJsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static object FormatBrowserSessionDtoM8(BrowserSessionRecord s, WorkspaceStore store) => new
    {
        id = s.Id,
        sessionId = s.Id,
        projectId = s.ProjectId,
        threadId = s.ThreadId,
        profileName = s.ProfileName,
        userDataDir = s.UserDataDir,
        browserExecutable = s.BrowserExecutable,
        cdpEndpointUrl = s.CdpEndpointUrl,
        cdpPort = s.CdpPort,
        browserPid = s.BrowserPid,
        isManagedProcess = s.IsManagedProcess,
        status = M8AutomationFormatters.FormatBrowserSessionStatus(s.Status),
        activeTabId = s.ActiveTabId,
        activeUrl = s.ActiveUrl,
        activeTitle = s.ActiveTitle,
        takeoverReason = s.TakeoverReason,
        pendingApprovalId = s.PendingApprovalId,
        pendingSubmission = TryParsePendingSubmissionPreviewM8(s.PendingSubmissionJson),
        lastSnapshotPngRelPath = s.LastSnapshotPngRelPath,
        lastSnapshotFullPath = ResolveAutomationSnapshotFullPathM8(store, s.LastSnapshotPngRelPath),
        lastSnapshotSha256 = s.LastSnapshotSha256,
        lastErrorCode = s.LastErrorCode,
        lastErrorMessage = s.LastErrorMessage,
        createdUtc = s.CreatedUtc,
        updatedUtc = s.UpdatedUtc
    };

    private static object FormatBrowserTabDtoM8(BrowserTabInfo t) => new
    {
        tabId = t.TabId,
        url = t.Url,
        title = t.Title,
        webSocketDebuggerUrl = t.WebSocketDebuggerUrl,
        isActive = t.IsActive
    };

    private static object FormatBrowserInspectionDtoM8(BrowserPageInspection insp, WorkspaceStore store) => new
    {
        sessionId = insp.SessionId,
        tabId = insp.TabId,
        url = insp.Url,
        title = insp.Title,
        textExcerpt = insp.TextExcerpt,
        sensitiveKind = M8AutomationFormatters.FormatBrowserSensitiveKind(insp.SensitiveKind),
        sensitiveReason = insp.SensitiveReason,
        elementsCount = insp.Elements.Count,
        elements = insp.Elements,
        snapshotPngRelPath = insp.SnapshotPngRelPath,
        snapshotFullPath = ResolveAutomationSnapshotFullPathM8(store, insp.SnapshotPngRelPath),
        snapshotSha256 = insp.SnapshotSha256
    };

    private static object FormatUiaWindowDtoM8(UiaWindowSummary w) => new
    {
        hwndHex = w.HwndHex,
        hwndValue = w.HwndValue,
        processId = w.ProcessId,
        processName = w.ProcessName,
        executablePath = w.ExecutablePath,
        windowTitle = w.WindowTitle,
        className = w.ClassName,
        left = w.Left,
        top = w.Top,
        width = w.Width,
        height = w.Height,
        dpiScale = w.DpiScale,
        isForeground = w.IsForeground
    };

    private static object FormatComputerUseGrantDtoM8(ComputerUseGrantRecord g) => new
    {
        id = g.Id,
        grantId = g.Id,
        projectId = g.ProjectId,
        threadId = g.ThreadId,
        taskId = g.TaskId,
        scopeKind = M8AutomationFormatters.FormatComputerUseGrantScopeKind(g.ScopeKind),
        decision = M8AutomationFormatters.FormatComputerUseGrantDecision(g.Decision),
        processName = g.ProcessName,
        executablePath = g.ExecutablePath,
        windowTitlePattern = g.WindowTitlePattern,
        hwndHex = g.HwndHex,
        operationId = g.OperationId,
        consumed = g.Consumed,
        revoked = g.Revoked,
        reason = g.Reason,
        createdUtc = g.CreatedUtc,
        updatedUtc = g.UpdatedUtc
    };

    private static object FormatComputerUseTraceDtoM8(ComputerUseTraceRecord t, WorkspaceStore store) => new
    {
        id = t.Id,
        traceId = t.Id,
        projectId = t.ProjectId,
        taskId = t.TaskId,
        threadId = t.ThreadId,
        agentRunId = t.AgentRunId,
        actionKind = t.ActionKind,
        hierarchyTier = t.HierarchyTier,
        targetProcessName = t.TargetProcessName,
        targetWindowTitle = t.TargetWindowTitle,
        targetHwndHex = t.TargetHwndHex,
        logicalX = t.LogicalX,
        logicalY = t.LogicalY,
        physicalX = t.PhysicalX,
        physicalY = t.PhysicalY,
        dpiScale = t.DpiScale,
        controlName = t.ControlName,
        controlType = t.ControlType,
        automationId = t.AutomationId,
        screenshotPngRelPath = t.ScreenshotPngRelPath,
        screenshotFullPath = ResolveAutomationSnapshotFullPathM8(store, t.ScreenshotPngRelPath),
        screenshotSha256 = t.ScreenshotSha256,
        indicatorVisible = t.IndicatorVisible,
        status = t.Status,
        errorCode = t.ErrorCode,
        summary = t.Summary,
        createdUtc = t.CreatedUtc
    };

    private static object FormatComputerUseActionOutcomeDtoM8(ComputerUseActionOutcome o, WorkspaceStore store) => new
    {
        status = o.Status,
        pausedForApproval = o.PausedForApproval,
        pausedForFocusOrIntervention = o.PausedForFocusOrIntervention,
        errorCode = o.ErrorCode,
        summary = o.Summary,
        traceId = o.Trace.Id,
        approvalId = o.PendingApproval?.Id,
        coordinates = o.Coordinates,
        endCoordinates = o.EndCoordinates,
        screenshotPngRelPath = o.Screenshot?.RelativeBlobPath ?? o.Trace.ScreenshotPngRelPath,
        screenshotFullPath = ResolveAutomationSnapshotFullPathM8(store, o.Screenshot?.RelativeBlobPath ?? o.Trace.ScreenshotPngRelPath),
        screenshotSha256 = o.Screenshot?.Sha256 ?? o.Trace.ScreenshotSha256,
        indicatorVisible = o.Trace.IndicatorVisible,
        trace = FormatComputerUseTraceDtoM8(o.Trace, store)
    };

    private static object FormatHostAccessGrantDtoM8(HostAccessGrantRecord g) => new
    {
        id = g.Id,
        grantId = g.Id,
        projectId = g.ProjectId,
        threadId = g.ThreadId,
        taskId = g.TaskId,
        scopeKind = M8AutomationFormatters.FormatHostGrantScopeKind(g.ScopeKind),
        capability = M8AutomationFormatters.FormatHostCapability(g.Capability),
        decision = WorkFormatters.FormatGrantDecision(g.Decision),
        resolvedHostPath = g.ResolvedHostPath,
        operationId = g.OperationId,
        destructiveConfirmed = g.DestructiveConfirmed,
        consumed = g.Consumed,
        revoked = g.Revoked,
        reason = g.Reason,
        createdUtc = g.CreatedUtc,
        updatedUtc = g.UpdatedUtc
    };

    private static object FormatHostJournalDtoM8(HostActionJournalRecord j) => new
    {
        id = j.Id,
        journalId = j.Id,
        projectId = j.ProjectId,
        taskId = j.TaskId,
        stepId = j.StepId,
        threadId = j.ThreadId,
        operationId = j.OperationId,
        category = j.Category,
        actionKind = j.ActionKind,
        targetPath = j.TargetPath,
        secondaryPath = j.SecondaryPath,
        workingDirectory = j.WorkingDirectory,
        commandText = j.CommandText,
        expectedEffects = j.ExpectedEffects,
        isDestructive = j.IsDestructive,
        grantId = j.GrantId,
        approvalId = j.ApprovalId,
        undoBackupPath = j.UndoBackupPath,
        pid = j.Pid,
        exitCode = j.ExitCode,
        stdout = j.Stdout,
        stderr = j.Stderr,
        outputTruncated = j.OutputTruncated,
        sourceSha256 = j.SourceSha256,
        resultSha256 = j.ResultSha256,
        status = j.Status,
        errorCode = j.ErrorCode,
        summary = j.Summary,
        createdUtc = j.CreatedUtc,
        updatedUtc = j.UpdatedUtc
    };

    private static object FormatHostFileOutcomeDtoM8(HostActionOutcome o) => new
    {
        status = o.Status,
        actionCompleted = o.Ok,
        pausedForApproval = o.PausedForApproval,
        pausedForDestructiveConfirm = o.PausedForDestructiveConfirm,
        errorCode = o.ErrorCode,
        summary = o.Summary,
        journalId = o.Journal.Id,
        taskId = o.Journal.TaskId,
        approvalId = o.PendingApproval?.Id ?? o.Journal.ApprovalId,
        grantId = o.Journal.GrantId,
        actionKind = o.Journal.ActionKind,
        path = o.Journal.TargetPath,
        destinationPath = o.Journal.SecondaryPath,
        workingDirectory = o.Journal.WorkingDirectory,
        isDestructive = o.Journal.IsDestructive,
        content = o.ContentText,
        entries = o.Entries,
        diffText = o.DiffText,
        pid = o.Journal.Pid,
        exitCode = o.Journal.ExitCode,
        stdout = o.Journal.Stdout,
        stderr = o.Journal.Stderr,
        outputTruncated = o.Journal.OutputTruncated,
        sourceSha256 = o.Journal.SourceSha256,
        resultSha256 = o.Journal.ResultSha256,
        undoBackupPath = o.Journal.UndoBackupPath,
        journal = FormatHostJournalDtoM8(o.Journal)
    };

    private static object FormatPowerShellOutcomeDtoM8(HostPowerShellOutcome o) => new
    {
        status = o.Status,
        actionCompleted = o.Ok,
        pausedForApproval = o.PausedForApproval,
        pausedForDestructiveConfirm = o.PausedForDestructiveConfirm,
        errorCode = o.ErrorCode,
        summary = o.Summary,
        journalId = o.Journal.Id,
        commandRunId = o.MirroredCommandRun?.CommandRunId ?? o.Journal.SecondaryPath,
        taskId = o.Journal.TaskId,
        approvalId = o.PendingApproval?.Id ?? o.Journal.ApprovalId,
        grantId = o.Journal.GrantId,
        workingDirectory = o.Journal.WorkingDirectory,
        commandText = o.Journal.CommandText,
        expectedEffects = o.Journal.ExpectedEffects,
        isDestructive = o.Journal.IsDestructive,
        pid = o.Journal.Pid,
        exitCode = o.Journal.ExitCode,
        stdout = o.Journal.Stdout,
        stderr = o.Journal.Stderr,
        stdoutText = o.Journal.Stdout,
        stderrText = o.Journal.Stderr,
        outputTruncated = o.Journal.OutputTruncated,
        journal = FormatHostJournalDtoM8(o.Journal),
        commandRun = o.MirroredCommandRun is null ? null : FormatCommandRunDto(o.MirroredCommandRun)
    };

    private static object FormatVoiceSettingsDtoM8(VoiceInputSettingsRecord s) => new
    {
        profileKey = s.ProfileKey,
        selectedDeviceId = s.SelectedDeviceId,
        selectedDeviceName = s.SelectedDeviceName,
        mode = M8AutomationFormatters.FormatVoiceTranscriptionMode(s.TranscriptionMode),
        providerConnectionId = s.ProviderConnectionId,
        disclosureAcknowledgedLocal = s.DisclosureAcknowledgedLocal,
        disclosureAcknowledgedProvider = s.DisclosureAcknowledgedProvider,
        silenceTimeoutMs = s.SilenceTimeoutMs,
        maxRecordMs = s.MaxRecordMs,
        updatedUtc = s.UpdatedUtc
    };

    private static object FormatMicDeviceDtoM8(MicrophoneDeviceInfo d) => new
    {
        deviceId = d.DeviceId,
        name = d.Name,
        channels = d.Channels,
        isDefault = d.IsDefault
    };
}
