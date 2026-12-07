using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class M8AutomationChecks
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task RunAsync()
    {
        string scratchParent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kittex-M8CoreChecks-Tmp");
        string suiteRoot = Path.Combine(scratchParent, "run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(suiteRoot);

        try
        {
            await CheckSchemaSnapshotsAndCrashReconciliationAsync(Path.Combine(suiteRoot, "01-schema-snapshots-reconcile"));
            await CheckBrowserCdpLiveAndLoopbackWorkflowsAsync(Path.Combine(suiteRoot, "02-browser-cdp"));
            await CheckComputerUseUiaScreenCaptureAndDesktopLockAsync(Path.Combine(suiteRoot, "03-computer-use-uia"));
            await CheckHostFilesPowerShellAndSafetyBoundariesAsync(Path.Combine(suiteRoot, "04-host-files-powershell-safety"));
            await CheckVoiceInputChatBrowserAndEndToEndAcceptAsync(Path.Combine(suiteRoot, "05-voice-chat-m8-accept"));
            await CheckM8SessionReuseWindowDedupTaskGrantsAndTakeoverFocusAsync(Path.Combine(suiteRoot, "06-session-dedup-task-grants-takeover"));
        }
        finally
        {
            SafeDeleteDirectory(suiteRoot);
            TryRemoveEmptyDirectory(scratchParent);
        }
    }

    // ==================== 1. Schema, Snapshot & Crash Reconciliation Invariants ====================

    private static async Task CheckSchemaSnapshotsAndCrashReconciliationAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        Require(WorkspaceStore.CurrentSchemaVersion == 3,
            $"WorkspaceStore.CurrentSchemaVersion must remain 3, got {WorkspaceStore.CurrentSchemaVersion}.");
        Require(ChatStore.CurrentSchemaVersion == 4,
            $"ChatStore.CurrentSchemaVersion must remain 4, got {ChatStore.CurrentSchemaVersion}.");

        string chatDbPath = Path.Combine(profileDir, "conversations.db");
        using (var chatStore = new ChatStore(chatDbPath))
        {
            _ = chatStore.CreateThread();
        }
        VerifySqliteUserVersion(chatDbPath, expectedVersion: 4);

        string rootedProjectId;
        string rootlessProjectId;
        string snapRelPath;
        string snapSha256;
        byte[] encodedPng = PngCodec.EncodeSolidPng(64, 48, 0x83, 0x47, 0x5A);
        Require(PngCodec.TryReadPngDimensions(encodedPng, out int solidW, out int solidH) &&
                solidW == 64 && solidH == 48,
            "PngCodec.EncodeSolidPng + TryReadPngDimensions failed for 64x48 solid PNG.");

        // Verify BGRA32 highlight overlay drawing + PNG encoding
        int bgraW = 80;
        int bgraH = 60;
        int stride = bgraW * 4;
        byte[] bgra = new byte[bgraH * stride];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 0xF8;     // B
            bgra[i + 1] = 0xFC; // G
            bgra[i + 2] = 0xFF; // R
            bgra[i + 3] = 0xFF; // A
        }
        PngCodec.DrawHighlightOverlayBgra32(
            bgra,
            bgraW,
            bgraH,
            stride,
            new ArtifactRect(12, 10, 24, 18),
            (24, 19));
        int borderPixelOffset = 10 * stride + 12 * 4;
        Require(bgra[borderPixelOffset] == 0x5A &&
                bgra[borderPixelOffset + 1] == 0x47 &&
                bgra[borderPixelOffset + 2] == 0x83,
            "PngCodec.DrawHighlightOverlayBgra32 did not draw AccentRose (#83475A) reticle frame.");
        byte[] overlayPng = PngCodec.EncodeBgra32ToPng(bgra, bgraW, bgraH, stride);
        Require(PngCodec.TryReadPngDimensions(overlayPng, out int ovW, out int ovH) &&
                ovW == bgraW && ovH == bgraH,
            "PngCodec.EncodeBgra32ToPng did not encode expected dimensions.");

        string staleJournalId = "haj_stale_crash_1";
        string staleTraceId = "cut_stale_crash_1";
        string deadBrowserSessionId = "bsess_dead_crash_1";
        string atMostOnceTaskId;
        string atMostOnceStepId;

        using (var store = new WorkspaceStore(profileDir))
        {
            VerifyM8SqliteTablesAndUserVersion(store.DatabasePath);

            var rooted = store.CreateProject("M8 Rooted Schema Project", wsRoot);
            var rootless = store.CreateProject("M8 Rootless Schema Project", rootPath: null);
            rootedProjectId = rooted.Id;
            rootlessProjectId = rootless.Id;
            Require(rootless.RootPath is null, "Rootless project must preserve RootPath == null.");

            // Unbound EnsureWorkTaskForAutomation(null, ...) must return null and insert zero dummy projects
            int projectCountBefore = store.ListProjects().Count;
            Require(store.EnsureWorkTaskForAutomation(null, null, "unbound-thread", "Unbound") is null &&
                    store.ListProjects().Count == projectCountBefore,
                "EnsureWorkTaskForAutomation(null, ...) must return null without creating dummy projects.");

            var rootlessAutoTask = store.EnsureWorkTaskForAutomation(rootlessProjectId, null, "rootless-thread", "Rootless Automation Task");
            Require(rootlessAutoTask is not null && rootlessAutoTask.ProjectId == rootlessProjectId,
                "EnsureWorkTaskForAutomation must create/reuse a valid WorkTask on rootless projects.");

            // Snapshot persistence & path traversal confinement
            (snapRelPath, snapSha256) = store.SaveAutomationSnapshotPng(overlayPng, "m8check");
            Require(snapRelPath.StartsWith("automation-snapshots/m8check_", StringComparison.Ordinal) &&
                    snapRelPath.EndsWith(".png", StringComparison.Ordinal),
                $"Unexpected snapshot relative path '{snapRelPath}'.");
            Require(store.ReadAutomationSnapshotBytes(snapRelPath).AsSpan().SequenceEqual(overlayPng),
                "ReadAutomationSnapshotBytes did not round-trip saved PNG bytes.");

            foreach (string badPath in new[]
            {
                "../workspace.db",
                @"..\..\workspace.db",
                "automation-snapshots/../../workspace.db",
                @"\\server\share\snap.png",
                $"{snapRelPath}:hidden"
            })
            {
                ExpectWorkspaceError(
                    () => _ = store.ReadAutomationSnapshotBytes(badPath),
                    "outside_workspace_scope",
                    $"ReadAutomationSnapshotBytes must block traversal/UNC/ADS path '{badPath}'.");
            }

            // Populate all 8 M8 tables (including dead-PID browser session and stale running journal/trace for cold-restart reconciliation)
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _ = store.UpsertBrowserSession(new BrowserSessionRecord(
                Id: deadBrowserSessionId,
                ProjectId: rootlessProjectId,
                ThreadId: "rootless-thread",
                ProfileName: "crash-profile",
                UserDataDir: Path.Combine(profileDir, "browser-profiles", "crash-profile"),
                BrowserExecutable: "msedge.exe",
                CdpEndpointUrl: "http://127.0.0.1:49999",
                CdpPort: 49999,
                BrowserPid: 999_999_991,
                IsManagedProcess: true,
                Status: BrowserSessionStatus.Connected,
                ActiveTabId: "tab_1",
                ActiveUrl: "http://127.0.0.1:49999/workspace-dashboard",
                ActiveTitle: "Dashboard",
                TakeoverReason: null,
                PendingApprovalId: null,
                PendingSubmissionJson: null,
                LastSnapshotPngRelPath: snapRelPath,
                LastSnapshotSha256: snapSha256,
                LastErrorCode: null,
                LastErrorMessage: null,
                CreatedUtc: now,
                UpdatedUtc: now));

            var nav1 = store.AppendBrowserNavigationEntry(new BrowserNavigationEntryRecord(
                Id: "",
                SessionId: deadBrowserSessionId,
                TabId: "tab_1",
                Ordinal: 0,
                Url: "http://127.0.0.1:49999/workspace-dashboard",
                Title: "Dashboard",
                TransitionKind: "navigate",
                DomSummary: "3 interactive elements",
                SnapshotPngRelPath: snapRelPath,
                SnapshotSha256: snapSha256,
                SensitiveKind: BrowserSensitiveKind.None,
                CreatedUtc: now));
            Require(nav1.Ordinal == 1, $"Expected auto-incremented Ordinal == 1, got {nav1.Ordinal}.");

            _ = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                Id: "cug_schema_1",
                ProjectId: rootlessProjectId,
                ThreadId: null,
                TaskId: rootlessAutoTask!.Id,
                ScopeKind: ComputerUseGrantScopeKind.ProcessExecutable,
                Decision: ComputerUseGrantDecision.Allow,
                ProcessName: "notepad",
                ExecutablePath: @"C:\Windows\System32\notepad.exe",
                WindowTitlePattern: "",
                HwndHex: "",
                OperationId: null,
                Consumed: false,
                Revoked: false,
                Reason: "Schema round-trip grant",
                CreatedUtc: now,
                UpdatedUtc: now));

            _ = store.UpsertComputerUseTrace(new ComputerUseTraceRecord(
                Id: staleTraceId,
                ProjectId: rootedProjectId,
                TaskId: null,
                ThreadId: "thread-1",
                AgentRunId: null,
                ActionKind: "click",
                HierarchyTier: LeastPrivilegeToolHierarchy.Tier5PixelComputerUse,
                TargetProcessName: "notepad",
                TargetWindowTitle: "Untitled - Notepad",
                TargetHwndHex: "0x1234",
                LogicalX: 40,
                LogicalY: 30,
                PhysicalX: 60,
                PhysicalY: 45,
                DpiScale: 1.5,
                ControlName: "Text Editor",
                ControlType: "Document",
                AutomationId: "15",
                ScreenshotPngRelPath: snapRelPath,
                ScreenshotSha256: snapSha256,
                IndicatorVisible: true,
                Status: "running",
                ErrorCode: null,
                Summary: "In-flight click before crash",
                DetailsJson: "{}",
                CreatedUtc: now));

            _ = store.SetHostAccessPolicy(null, null, HostAccessMode.ScopedGrants, warningAcknowledged: false);
            _ = store.SetHostAccessPolicy(rootlessProjectId, null, HostAccessMode.ElevatedFullAccess, warningAcknowledged: true);

            _ = store.RecordHostAccessGrant(new HostAccessGrantRecord(
                Id: "hag_schema_1",
                ProjectId: null,
                ThreadId: null,
                TaskId: null,
                ScopeKind: HostGrantScopeKind.Directory,
                Capability: HostCapability.Read,
                Decision: WorkGrantDecision.Allow,
                ResolvedHostPath: wsRoot,
                OperationId: null,
                DestructiveConfirmed: false,
                Consumed: false,
                Revoked: false,
                Reason: "Unbound directory read grant",
                CreatedUtc: now,
                UpdatedUtc: now));

            _ = store.UpsertHostActionJournal(new HostActionJournalRecord(
                Id: staleJournalId,
                ProjectId: rootedProjectId,
                TaskId: null,
                StepId: null,
                ThreadId: "thread-1",
                OperationId: "op_stale_1",
                Category: "powershell",
                ActionKind: "command",
                TargetPath: wsRoot,
                SecondaryPath: null,
                WorkingDirectory: wsRoot,
                CommandText: "powershell.exe -Command Start-Sleep 30",
                ExpectedEffects: "Long sleep before simulated crash",
                IsDestructive: false,
                GrantId: null,
                ApprovalId: null,
                StagingPath: null,
                UndoBackupPath: null,
                Pid: 999_999_992,
                ExitCode: null,
                Stdout: "partial line",
                Stderr: "",
                OutputTruncated: false,
                SourceSha256: null,
                ResultSha256: null,
                Status: "running",
                ErrorCode: null,
                Summary: "Running before crash",
                CreatedUtc: now,
                UpdatedUtc: now));

            _ = store.UpsertVoiceInputSettings(new VoiceInputSettingsRecord(
                ProfileKey: "default",
                SelectedDeviceId: "wavein:0",
                SelectedDeviceName: "Studio USB Mic",
                TranscriptionMode: VoiceTranscriptionMode.Local,
                ProviderConnectionId: null,
                DisclosureAcknowledgedLocal: true,
                DisclosureAcknowledgedProvider: false,
                SilenceTimeoutMs: 5000,
                MaxRecordMs: 45000,
                UpdatedUtc: now));

            // Set up an M8 host-file step that ALREADY completed in host_action_journal (or has ExecutionCount == 1) before task crashed in Running state
            string externalOnceTarget = Path.Combine(sandbox, "at-most-once-host.txt");
            await File.WriteAllTextAsync(externalOnceTarget, "landed-once\n", Utf8NoBom);
            string landedSha = Convert.ToHexStringLower(SHA256.HashData(Utf8NoBom.GetBytes("landed-once\n")));

            var crashTask = store.CreateWorkTask(rootlessProjectId, "rootless-thread", "At-Most-Once M8 Crash Task");
            atMostOnceTaskId = crashTask.Id;

            string pendingM8StepJson = JsonSerializer.Serialize(new
            {
                m8Tool = M8ToolCatalog.HostFile,
                argumentsJson = JsonSerializer.Serialize(new { action = "write", path = externalOnceTarget, content = "OVERWRITE_IF_RERUN\n" }),
                isMutating = true,
                scriptedM8Flow = true,
                journalId = "haj_completed_once"
            });
            var (addedStep, _) = store.AddWorkStep(crashTask.Id, new WorkStepDraft(
                Title: "Write external file once",
                Kind: WorkStepKind.Write,
                TargetPath: externalOnceTarget,
                ArgumentsJson: pendingM8StepJson));
            atMostOnceStepId = addedStep.Id;

            _ = store.UpsertHostActionJournal(new HostActionJournalRecord(
                Id: "haj_completed_once",
                ProjectId: rootlessProjectId,
                TaskId: atMostOnceTaskId,
                StepId: atMostOnceStepId,
                ThreadId: "rootless-thread",
                OperationId: addedStep.OperationId,
                Category: "host_file",
                ActionKind: "write",
                TargetPath: externalOnceTarget,
                SecondaryPath: null,
                WorkingDirectory: "",
                CommandText: "",
                ExpectedEffects: "Write external file once",
                IsDestructive: false,
                GrantId: "hag_once_done",
                ApprovalId: null,
                StagingPath: null,
                UndoBackupPath: null,
                Pid: null,
                ExitCode: null,
                Stdout: "",
                Stderr: "",
                OutputTruncated: false,
                SourceSha256: null,
                ResultSha256: landedSha,
                Status: "completed",
                ErrorCode: null,
                Summary: "Wrote 12 bytes before crash.",
                CreatedUtc: now,
                UpdatedUtc: now));

            _ = store.SetWorkTaskStatus(atMostOnceTaskId, WorkTaskStatus.Running, "crash_sim", "Simulated mid-turn crash.");
        }

        // Cold reopen: verify schema idempotence, ReconcileOrphanedM8State, and WorkCoordinator.ReconcileTask ExecutionCount == 1 preservation
        using (var reopened = new WorkspaceStore(profileDir))
        {
            VerifyM8SqliteTablesAndUserVersion(reopened.DatabasePath);

            Require(reopened.GetHostAccessPolicy(rootlessProjectId).Mode == HostAccessMode.ElevatedFullAccess &&
                    reopened.GetHostAccessPolicy(rootlessProjectId).WarningAcknowledged,
                "HostAccessPolicy did not persist across cold reopen.");
            Require(reopened.GetVoiceInputSettings().SelectedDeviceName == "Studio USB Mic" &&
                    reopened.GetVoiceInputSettings().DisclosureAcknowledgedLocal,
                "VoiceInputSettings did not persist across cold reopen.");
            Require(reopened.ListBrowserNavigationHistory(deadBrowserSessionId).Count == 1,
                "BrowserNavigationHistory did not persist across cold reopen.");
            Require(reopened.ListComputerUseGrants(rootlessProjectId).Count == 1,
                "ComputerUseGrants did not persist across cold reopen.");
            Require(reopened.ListHostAccessGrants().Count == 1,
                "HostAccessGrants did not persist across cold reopen.");

            int reconciledCount = reopened.ReconcileOrphanedM8State(isProcessAlive: static _ => false);
            Require(reconciledCount >= 3,
                $"Expected ReconcileOrphanedM8State to reconcile stale journal + trace + dead browser session, got {reconciledCount}.");

            var recJournal = reopened.RequireHostActionJournal(staleJournalId);
            Require(recJournal.Status == "interrupted" && recJournal.ErrorCode == "interrupted",
                $"Expected stale running host_action_journal to become 'interrupted', got '{recJournal.Status}'.");

            var recTrace = reopened.ListComputerUseTraces(rootedProjectId).Single(t => t.Id == staleTraceId);
            Require(recTrace.Status == "interrupted" && recTrace.ErrorCode == "interrupted",
                $"Expected stale running computer_use_trace to become 'interrupted', got '{recTrace.Status}'.");

            var recSession = reopened.RequireBrowserSession(deadBrowserSessionId);
            Require(recSession.Status == BrowserSessionStatus.Disconnected &&
                    recSession.LastErrorCode == "browser_process_exited",
                $"Expected dead-PID browser session to become Disconnected ('browser_process_exited'), got {recSession.Status} ('{recSession.LastErrorCode}').");

            await using var coordinator = new WorkCoordinator(reopened);
            await using var runtime = new M8AutomationRuntime(reopened, coordinator);
            var report = coordinator.ReconcileTask(atMostOnceTaskId);
            var recStep = reopened.RequireWorkStep(atMostOnceStepId);
            Require(recStep.Status == WorkStepStatus.Completed && recStep.ExecutionCount == 1,
                $"Expected ReconcileTask to mark completed M8 journal step Completed with ExecutionCount == 1, got Status={recStep.Status}, ExecutionCount={recStep.ExecutionCount}.");

            var resumeRes = await coordinator.ResumeTaskAsync(atMostOnceTaskId);
            var postResumeStep = reopened.RequireWorkStep(atMostOnceStepId);
            Require(postResumeStep.ExecutionCount == 1 &&
                    await File.ReadAllTextAsync(Path.Combine(sandbox, "at-most-once-host.txt"), Utf8NoBom) == "landed-once\n",
                "Resuming reconciled task must preserve ExecutionCount == 1 and never re-execute completed M8 host write.");
            _ = report;
            _ = resumeRes;
        }
    }

    // ==================== 2. Browser CDP (Live Edge/Chromium + Loopback Fixture) ====================

    private static async Task CheckBrowserCdpLiveAndLoopbackWorkflowsAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        Directory.CreateDirectory(profileDir);

        using var store = new WorkspaceStore(profileDir);
        await using var coordinator = new WorkCoordinator(store);
        await using var manager = new BrowserSessionManager(store, coordinator);
        var toolExecutor = new BrowserToolExecutor(manager);

        var rootlessProj = store.CreateProject("Browser Rootless Project", rootPath: null);

        // 2A. Non-loopback CDP endpoint refusal (HTTP & WebSocket & LaunchOrAttachAsync)
        ExpectWorkspaceError(
            () => _ = BrowserCdpClient.ValidateAndNormalizeLoopbackHttpEndpoint("http://example.com:9222"),
            "cdp_non_loopback_refused",
            "ValidateAndNormalizeLoopbackHttpEndpoint must refuse external hostname.");
        ExpectWorkspaceError(
            () => _ = BrowserCdpClient.ValidateAndNormalizeLoopbackHttpEndpoint("http://192.168.1.50:9222"),
            "cdp_non_loopback_refused",
            "ValidateAndNormalizeLoopbackHttpEndpoint must refuse non-loopback LAN IP.");
        ExpectWorkspaceError(
            () => _ = BrowserCdpClient.ValidateAndNormalizeLoopbackWsEndpoint("ws://10.0.0.8:9222/devtools/page/1"),
            "cdp_non_loopback_refused",
            "ValidateAndNormalizeLoopbackWsEndpoint must refuse non-loopback WebSocket URL.");
        await ExpectWorkspaceErrorAsync(
            () => manager.LaunchOrAttachAsync(
                projectId: rootlessProj.Id,
                cdpEndpointUrl: "http://example.com:9222",
                attachOnly: true),
            "cdp_non_loopback_refused",
            "LaunchOrAttachAsync must refuse attaching to non-loopback CDP endpoint.");

        // 2B. Live Dedicated Edge/Chromium Profile Launch over Real CDP + Live HTTP Pages
        string? discoveredBrowserExe = BrowserCdpClient.TryDiscoverChromiumExecutable();
        if (OperatingSystem.IsWindows())
        {
            Require(!string.IsNullOrWhiteSpace(discoveredBrowserExe) && File.Exists(discoveredBrowserExe),
                "Expected Microsoft Edge or Google Chrome to be discovered on this Windows host via BrowserCdpClient.TryDiscoverChromiumExecutable().");
        }

        if (!string.IsNullOrWhiteSpace(discoveredBrowserExe))
        {
            await using var liveHttpSite = await LoopbackBrowserCdpFixture.StartAsync();
            int? launchedPid = null;
            string? liveSessionId = null;

            try
            {
                var liveSession = await manager.LaunchOrAttachAsync(
                    projectId: rootlessProj.Id,
                    profileName: "m8-live-edge",
                    browserExecutablePath: discoveredBrowserExe,
                    initialUrl: liveHttpSite.BuildPageUrl("/workspace-dashboard"),
                    headless: false,
                    useLoopbackFixture: false);
                liveSessionId = liveSession.Id;
                launchedPid = liveSession.BrowserPid;

                Require(liveSession.Status == BrowserSessionStatus.Connected &&
                        liveSession.IsManagedProcess &&
                        launchedPid is > 0 &&
                        ConnectorProcessContainment.IsOsProcessAlive(launchedPid.Value),
                    "Live Chromium/Edge session did not launch a managed process over CDP.");
                Require(ScopedFileExplorer.IsSameOrDescendantPath(liveSession.UserDataDir, Path.Combine(profileDir, "browser-profiles")),
                    $"Dedicated browser UserDataDir '{liveSession.UserDataDir}' was not isolated under profileDir/browser-profiles.");

                var dashInspect = await manager.InspectPageAsync(liveSession.Id, captureScreenshot: true);
                Require(dashInspect.Title.Contains("Kittex Workspace Dashboard", StringComparison.OrdinalIgnoreCase) &&
                        dashInspect.Elements.Count >= 4 &&
                        !string.IsNullOrWhiteSpace(dashInspect.SnapshotPngRelPath),
                    $"Live Edge inspection of /workspace-dashboard returned unexpected title '{dashInspect.Title}' or element count {dashInspect.Elements.Count}.");

                byte[] liveSnapBytes = store.ReadAutomationSnapshotBytes(dashInspect.SnapshotPngRelPath!);
                Require(PngCodec.TryReadPngDimensions(liveSnapBytes, out int liveW, out int liveH) &&
                        liveW > 100 && liveH > 100,
                    $"Live Edge CDP screenshot had invalid PNG dimensions ({liveW}x{liveH}).");

                // Navigate to second page, then exercise real CDP history back & forward
                var loginInspect = await manager.NavigateAsync(liveSession.Id, liveHttpSite.BuildPageUrl("/login"));
                Require(loginInspect.SensitiveKind == BrowserSensitiveKind.Signin &&
                        loginInspect.Elements.Any(e => e.InputType == "password" && e.RedactedValuePreview == "[REDACTED PASSWORD FIELD]"),
                    "Live Edge /login inspection must detect Signin sensitive kind and redact password field.");

                var backInspect = await manager.NavigateHistoryAsync(liveSession.Id, "back");
                Require(backInspect.Url.EndsWith("/workspace-dashboard", StringComparison.OrdinalIgnoreCase),
                    $"Expected live Edge back navigation to return to /workspace-dashboard, got '{backInspect.Url}'.");

                var forwardInspect = await manager.NavigateHistoryAsync(liveSession.Id, "forward");
                Require(forwardInspect.Url.EndsWith("/login", StringComparison.OrdinalIgnoreCase),
                    $"Expected live Edge forward navigation to return to /login, got '{forwardInspect.Url}'.");

                // Multi-tab lifecycle via modern Chromium PUT /json/new -> select tab -> close tab
                var secondTab = await manager.OpenTabAsync(liveSession.Id, liveHttpSite.BuildPageUrl("/checkout"));
                var tabsAfterOpen = await manager.ListTabsAsync(liveSession.Id);
                Require(tabsAfterOpen.Count >= 2 && tabsAfterOpen.Any(t => t.TabId == secondTab.TabId && t.IsActive),
                    "Live Edge OpenTabAsync (PUT /json/new) did not open and activate second tab.");

                string firstTabId = tabsAfterOpen.First(t => t.TabId != secondTab.TabId).TabId;
                var switchedBack = await manager.SelectTabAsync(liveSession.Id, firstTabId);
                Require(switchedBack.ActiveTabId == firstTabId, "SelectTabAsync did not switch active tab on live Edge.");

                var afterCloseTab = await manager.CloseTabAsync(liveSession.Id, secondTab.TabId);
                var tabsAfterClose = await manager.ListTabsAsync(liveSession.Id);
                Require(tabsAfterClose.All(t => t.TabId != secondTab.TabId) && afterCloseTab.Status == BrowserSessionStatus.Connected,
                    "CloseTabAsync did not close target tab cleanly on live Edge.");
            }
            finally
            {
                if (liveSessionId is not null)
                {
                    var closed = await manager.CloseSessionAsync(liveSessionId);
                    Require(closed.Status == BrowserSessionStatus.Disconnected, "CloseSessionAsync must transition session to Disconnected.");
                }

                if (launchedPid is > 0)
                {
                    await AssertPidExitedAsync(launchedPid.Value, TimeSpan.FromSeconds(6));
                }
            }
        }

        // 2C. Multi-Step BrowserToolExecutor Workflow + Takeover/Resume + Sensitive Handoff + Consequential Preview + Mid-Type Stop
        var launchToolOut = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserSession,
            JsonSerializer.SerializeToElement(new
            {
                action = "launch",
                profileName = "loopback-agent",
                useLoopbackFixture = true
            }),
            projectId: rootlessProj.Id,
            taskId: null,
            threadId: "browser-thread-1",
            policy: WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(!launchToolOut.IsError && launchToolOut.Session is not null,
            $"browser_session launch failed: {launchToolOut.OutputJson}");
        string sessId = launchToolOut.Session!.Id;
        var fixture = manager.GetOwnedLoopbackFixture(sessId)
            ?? throw new InvalidOperationException("Expected owned LoopbackBrowserCdpFixture on loopback session.");

        // Navigate -> Inspect -> FillForm -> Click -> Scroll -> Screenshot
        var navOut = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserNavigate,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, url = "/workspace-dashboard" }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(!navOut.IsError, $"browser_navigate failed: {navOut.OutputJson}");

        var inspectOut = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserInspect,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, captureScreenshot = true }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(!inspectOut.IsError && inspectOut.OutputJson.Contains("Kittex Workspace Dashboard", StringComparison.Ordinal),
            $"browser_inspect failed: {inspectOut.OutputJson}");

        var fillDraftOut = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserFillForm,
            JsonSerializer.SerializeToElement(new
            {
                sessionId = sessId,
                fields = new Dictionary<string, string>
                {
                    ["#workflow-title"] = "Quarterly Audit",
                    ["#workflow-owner"] = "QA Team"
                },
                submit = false
            }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(!fillDraftOut.IsError &&
                fixture.GetFieldValue(null, "#workflow-title") == "Quarterly Audit",
            $"browser_fill_form did not populate #workflow-title: {fillDraftOut.OutputJson}");

        var clickSaveOut = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserClick,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, selector = "#save-draft-btn" }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(!clickSaveOut.IsError, $"browser_click on benign button failed: {clickSaveOut.OutputJson}");

        var scrollOut = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserScroll,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, deltaY = 360 }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(!scrollOut.IsError && scrollOut.OutputJson.Contains("scrollY", StringComparison.OrdinalIgnoreCase),
            $"browser_scroll failed: {scrollOut.OutputJson}");

        var shotOut = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserScreenshot,
            JsonSerializer.SerializeToElement(new { sessionId = sessId }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(!shotOut.IsError, $"browser_screenshot failed: {shotOut.OutputJson}");
        using (var shotDoc = JsonDocument.Parse(shotOut.OutputJson))
        {
            string relSnap = shotDoc.RootElement.GetProperty("snapshotPngRelPath").GetString()!;
            byte[] snapBytes = store.ReadAutomationSnapshotBytes(relSnap);
            Require(PngCodec.TryReadPngDimensions(snapBytes, out int sw, out int sh) && sw > 0 && sh > 0,
                "browser_screenshot PNG failed TryReadPngDimensions.");
        }

        // Instant manual TakeOverAsync -> blocks agent tools with browser_takeover_active -> manual user nav -> ResumeAsync refreshes context
        var takenOver = await manager.TakeOverAsync(sessId, "User reviewing dashboard manually");
        Require(takenOver.Status == BrowserSessionStatus.TakeoverActive, "Expected TakeoverActive status.");

        var blockedDuringTakeover = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserClick,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, selector = "#apply-filter-btn" }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(blockedDuringTakeover.IsError &&
                blockedDuringTakeover.OutputJson.Contains("browser_takeover_active", StringComparison.Ordinal),
            $"Expected browser_takeover_active while takeover is active: {blockedDuringTakeover.OutputJson}");

        // Model-callable browser_session tool MUST refuse user-only control actions (resume/continue/takeover/approve_submit/close) during takeover!
        foreach (string forbiddenAgentAction in new[] { "resume", "continue", "takeover", "approve_submit", "deny_submit", "stop", "close" })
        {
            var selfOverrideAttempt = await toolExecutor.ExecuteToolAsync(
                M8ToolCatalog.BrowserSession,
                JsonSerializer.SerializeToElement(new { sessionId = sessId, action = forbiddenAgentAction }),
                rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AutoWithinProjectScope);
            Require(selfOverrideAttempt.IsError &&
                    store.RequireBrowserSession(sessId).Status == BrowserSessionStatus.TakeoverActive,
                $"Model-callable browser_session '{forbiddenAgentAction}' must not override active manual takeover: {selfOverrideAttempt.OutputJson}");
        }

        fixture.SimulateManualUserNavigation(takenOver.ActiveTabId, "/login");
        var resumedAfterManual = await manager.ResumeAsync(sessId);
        Require(resumedAfterManual.Status == BrowserSessionStatus.Connected &&
                resumedAfterManual.TakeoverReason is null &&
                resumedAfterManual.ActiveUrl.EndsWith("/login", StringComparison.OrdinalIgnoreCase),
            $"ResumeAsync did not refresh manual user navigation to /login (got '{resumedAfterManual.ActiveUrl}').");

        // /login sensitive password & OTP handoff: zero password capture, zero characters typed!
        var loginPageInspect = await manager.InspectPageAsync(sessId);
        Require(loginPageInspect.Elements.Where(e => e.InputType == "password").All(e => e.RedactedValuePreview == "[REDACTED PASSWORD FIELD]"),
            "InspectPageAsync must redact password field previews.");

        var pwdTypeAttempt = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserType,
            JsonSerializer.SerializeToElement(new
            {
                sessionId = sessId,
                selector = "#password",
                text = "SuperSecretPassword123!"
            }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(pwdTypeAttempt.PausedForApproval &&
                pwdTypeAttempt.OutputJson.Contains("sensitive_handoff_required", StringComparison.Ordinal) &&
                fixture.GetFieldValue(null, "#password") == "" &&
                store.RequireBrowserSession(sessId).Status == BrowserSessionStatus.AwaitingUserHandoff,
            $"Typing into password input must pause with sensitive_handoff_required and type zero characters: {pwdTypeAttempt.OutputJson}");
        Require(pwdTypeAttempt.PendingApproval is not null &&
                WorkAgentRunner.FormatCliApprovalKind(pwdTypeAttempt.PendingApproval) == "browser_handoff",
            "Rootless project browser handoff must create valid WorkApprovalRecord via EnsureWorkTaskForAutomation.");

        // Model-callable browser_screenshot & browser_session resume MUST be blocked while AwaitingUserHandoff
        var shotDuringHandoff = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserScreenshot,
            JsonSerializer.SerializeToElement(new { sessionId = sessId }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AutoWithinProjectScope);
        Require(shotDuringHandoff.IsError &&
                shotDuringHandoff.OutputJson.Contains("sensitive_handoff_required", StringComparison.Ordinal) &&
                store.RequireBrowserSession(sessId).Status == BrowserSessionStatus.AwaitingUserHandoff,
            $"browser_screenshot must be blocked during sensitive sign-in handoff: {shotDuringHandoff.OutputJson}");

        var resumeDuringHandoff = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserSession,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, action = "resume" }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AutoWithinProjectScope);
        Require(resumeDuringHandoff.IsError &&
                resumeDuringHandoff.OutputJson.Contains("permission_denied", StringComparison.Ordinal) &&
                store.RequireBrowserSession(sessId).Status == BrowserSessionStatus.AwaitingUserHandoff,
            $"Model-callable browser_session 'resume' must be rejected with permission_denied during handoff: {resumeDuringHandoff.OutputJson}");

        _ = await manager.ResumeAsync(sessId);

        // /login?otp=1 two-factor handoff
        _ = await manager.NavigateAsync(sessId, "/login?otp=1");
        var otpAttempt = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserType,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, selector = "#otp-code", text = "123456" }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(otpAttempt.PausedForApproval &&
                otpAttempt.OutputJson.Contains("sensitive_handoff_required", StringComparison.Ordinal) &&
                fixture.GetFieldValue(null, "#otp-code") == "",
            "Typing into 2FA OTP input must pause with sensitive_handoff_required and type zero characters.");
        _ = await manager.ResumeAsync(sessId);

        // /captcha handoff
        _ = await manager.NavigateAsync(sessId, "/captcha");
        var captchaAttempt = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserClick,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, selector = ".cf-turnstile" }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(captchaAttempt.PausedForApproval &&
                captchaAttempt.OutputJson.Contains("sensitive_handoff_required", StringComparison.Ordinal) &&
                store.RequireBrowserSession(sessId).Status == BrowserSessionStatus.AwaitingUserHandoff,
            "Clicking CAPTCHA widget must pause with sensitive_handoff_required.");
        _ = await manager.ResumeAsync(sessId);

        // /checkout consequential submission preview: DenySubmissionAsync (zero POSTs) vs ApproveSubmissionAsync (1 POST)
        _ = await manager.NavigateAsync(sessId, "/checkout");
        var checkoutSubmitPause = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserFillForm,
            JsonSerializer.SerializeToElement(new
            {
                sessionId = sessId,
                fields = new Dictionary<string, string>
                {
                    ["#checkout-item"] = "Enterprise Seat",
                    ["#checkout-quantity"] = "3",
                    ["#checkout-notes"] = "Leave at reception"
                },
                submit = true
            }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(checkoutSubmitPause.PausedForApproval &&
                store.RequireBrowserSession(sessId).Status == BrowserSessionStatus.AwaitingSubmissionApproval &&
                fixture.CheckoutSubmissionCount == 0,
            $"Checkout form submit must pause in AwaitingSubmissionApproval before sending POST: {checkoutSubmitPause.OutputJson}");

        var preview = BrowserSessionManager.TryParsePendingSubmissionPreview(store.RequireBrowserSession(sessId).PendingSubmissionJson);
        Require(preview is not null &&
                preview.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) &&
                preview.DestinationUrl.EndsWith("/checkout/submit", StringComparison.OrdinalIgnoreCase) &&
                preview.SanitizedFields.Values.Any(v => v.Contains("Enterprise Seat", StringComparison.Ordinal)),
            "ConsequentialSubmissionPreview must disclose HTTP method, destination URL, and sanitized fields.");

        // Model-callable browser_session MUST NEVER self-approve a pending consequential submission!
        var selfApproveAttempt = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserSession,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, action = "approve_submit" }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AutoWithinProjectScope);
        Require(selfApproveAttempt.IsError &&
                selfApproveAttempt.OutputJson.Contains("permission_denied", StringComparison.Ordinal) &&
                fixture.CheckoutSubmissionCount == 0 &&
                store.RequireBrowserSession(sessId).Status == BrowserSessionStatus.AwaitingSubmissionApproval,
            $"Model-callable browser_session 'approve_submit' must fail with permission_denied and submit 0 POSTs: {selfApproveAttempt.OutputJson}");

        var afterDeny = await manager.DenySubmissionAsync(sessId, "Do not purchase yet");
        Require(afterDeny.Status == BrowserSessionStatus.Connected &&
                afterDeny.LastErrorCode == "permission_denied" &&
                fixture.CheckoutSubmissionCount == 0,
            "DenySubmissionAsync must record permission_denied and send zero POST requests.");

        // Re-trigger consequential submit and approve
        var secondSubmitPause = await toolExecutor.ExecuteToolAsync(
            M8ToolCatalog.BrowserClick,
            JsonSerializer.SerializeToElement(new { sessionId = sessId, selector = "#place-order-btn" }),
            rootlessProj.Id, null, "browser-thread-1", WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(secondSubmitPause.PausedForApproval && fixture.CheckoutSubmissionCount == 0,
            "Clicking #place-order-btn must pause for submission approval.");

        var approvedSub = await manager.ApproveSubmissionAsync(sessId);
        Require(approvedSub.Ok &&
                approvedSub.Session.Status == BrowserSessionStatus.Connected &&
                fixture.CheckoutSubmissionCount == 1,
            $"ApproveSubmissionAsync must execute exactly 1 POST submission (count={fixture.CheckoutSubmissionCount}).");

        // Mid-typing cancellation: halt pending characters immediately on keyboard stop!
        _ = await manager.NavigateAsync(sessId, "/workspace-dashboard");
        fixture.SimulatedKeyDispatchDelay = TimeSpan.FromMilliseconds(35);
        const string longTypePayload = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_NEVER_FINISH_TYPING";
        var typingTask = manager.TypeAsync(
            sessionId: sessId,
            text: longTypePayload,
            selector: "#search-filter",
            clearFirst: true);

        await WaitForConditionAsync(
            () => fixture.GetFieldValue(null, "#search-filter").Length >= 2,
            TimeSpan.FromSeconds(3),
            "Timed out waiting for first characters of mid-word typing test.");

        _ = await manager.StopSessionInputAsync(sessId, "keyboard_stop");
        var haltedTypeOutcome = await typingTask;
        fixture.SimulatedKeyDispatchDelay = TimeSpan.Zero;

        string actualTypedInDom = fixture.GetFieldValue(null, "#search-filter");
        Require(haltedTypeOutcome.HaltedByStopOrTakeover &&
                haltedTypeOutcome.CharactersTyped < longTypePayload.Length &&
                actualTypedInDom.Length >= 2 &&
                actualTypedInDom.Length < longTypePayload.Length,
            $"StopSessionInputAsync must halt pending characters mid-word immediately (typed={haltedTypeOutcome.CharactersTyped}/{longTypePayload.Length}, dom='{actualTypedInDom}').");

        _ = await manager.CloseSessionAsync(sessId);
    }

    // ==================== 3. Computer Use, Windows UIA, Screen Capture & Desktop Lock ====================

    private static async Task CheckComputerUseUiaScreenCaptureAndDesktopLockAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        Directory.CreateDirectory(profileDir);

        // 3A. LeastPrivilegeToolHierarchy classification (Tiers 1..5) & WorkAgentRunner SystemPromptGuidance + Tool Advertising
        Require(LeastPrivilegeToolHierarchy.ClassifyToolTier("mcp__github__search") == 1 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("plugin__linter__check") == 1 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("connector_read_file") == 1 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("artifact_create") == 1,
            "Tier 1 tool classification mismatch.");
        Require(LeastPrivilegeToolHierarchy.ClassifyToolTier("read_file") == 2 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("edit_file") == 2 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("run_command") == 2 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("host_file") == 2 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("run_powershell") == 2,
            "Tier 2 tool classification mismatch.");
        foreach (var bDef in M8ToolCatalog.GetBrowserToolDefinitions())
        {
            Require(LeastPrivilegeToolHierarchy.ClassifyToolTier(bDef.Name) == 3,
                $"Expected Tier 3 for browser tool '{bDef.Name}'.");
        }
        Require(LeastPrivilegeToolHierarchy.ClassifyToolTier("uia_list_windows") == 4 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("uia_inspect") == 4 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("uia_act") == 4,
            "Tier 4 tool classification mismatch.");
        Require(LeastPrivilegeToolHierarchy.ClassifyToolTier("screen_capture") == 5 &&
                LeastPrivilegeToolHierarchy.ClassifyToolTier("computer_use") == 5,
            "Tier 5 tool classification mismatch.");
        Require(M8ToolCatalog.GetAllWorkAutomationToolDefinitions().Count == 15 &&
                M8ToolCatalog.GetBrowserToolDefinitions().Count == 8,
            "M8ToolCatalog must expose 15 total Work automation tools and 8 browser tools.");

        // 3B. DesktopSessionLock: re-entrancy, cross-owner contention, cross-handle contention & ForceReleaseAll
        string lockDir = Path.Combine(sandbox, "lock-profile");
        Directory.CreateDirectory(lockDir);
        using (var lockA = new DesktopSessionLock(lockDir))
        using (var lockB = new DesktopSessionLock(lockDir))
        {
            using (var lease1 = lockA.Acquire("owner-alpha", projectId: "proj-1", taskId: "task-1"))
            {
                Require(lockA.IsHeldInProcess && lease1.RefCount == 1, "Expected initial lease RefCount == 1.");

                using (var lease2 = lockA.Acquire("owner-alpha", projectId: "proj-1", taskId: "task-1"))
                {
                    Require(lease1.RefCount == 2 && lease2.RefCount == 2,
                        "Same-owner re-entrant Acquire must increment RefCount to 2.");

                    // Contending owner in same DesktopSessionLock instance
                    ExpectWorkspaceError(
                        () => _ = lockA.Acquire("owner-beta"),
                        "desktop_session_locked",
                        "Different sessionOwnerId must fail immediately with desktop_session_locked.");

                    // Contending separate DesktopSessionLock instance sharing profileDirectory (exclusive FileShare.None OS handle)
                    ExpectWorkspaceError(
                        () => _ = lockB.Acquire("owner-alpha"),
                        "desktop_session_locked",
                        "Separate DesktopSessionLock on same profile directory must fail with desktop_session_locked.");
                }

                Require(lockA.IsHeldInProcess && lease1.RefCount == 1,
                    "Disposing inner re-entrant lease must keep outer lease active at RefCount == 1.");
            }

            Require(!lockA.IsHeldInProcess && !lockA.GetLockStatus().IsLocked,
                "Disposing outermost lease must release OS file lock.");

            _ = lockB.Acquire("owner-gamma");
            Require(lockB.IsHeldInProcess, "lockB should acquire cleanly after lockA released.");
            lockB.ForceReleaseAll();
            Require(!lockB.IsHeldInProcess && !lockB.GetLockStatus().IsLocked,
                "ForceReleaseAll must release DesktopSessionLock immediately.");
        }

        // 3C. Per-Monitor-V2 DPI Coordinate Mapping (100%, 125%, 150%, 200%, and negative multi-monitor offsets)
        double[] scales = [1.0, 1.25, 1.5, 2.0];
        foreach (double scale in scales)
        {
            var mapped = WindowsDesktopAndCaptureBackend.MapCoordinatesWithVirtualScreen(
                logicalX: 200,
                logicalY: 100,
                originPhysicalX: 300,
                originPhysicalY: 150,
                dpiScale: scale,
                virtualLeft: 0,
                virtualTop: 0,
                virtualWidth: 3840,
                virtualHeight: 2160);
            int expectedPhysX = 300 + (int)Math.Round(200 * scale, MidpointRounding.AwayFromZero);
            int expectedPhysY = 150 + (int)Math.Round(100 * scale, MidpointRounding.AwayFromZero);
            Require(mapped.PhysicalX == expectedPhysX &&
                    mapped.PhysicalY == expectedPhysY &&
                    mapped.NormalizedAbsX is > 0 and <= 65535 &&
                    mapped.NormalizedAbsY is > 0 and <= 65535,
                $"DPI mapping mismatch at scale {scale}: got ({mapped.PhysicalX},{mapped.PhysicalY}).");
        }

        var negMultiMon = WindowsDesktopAndCaptureBackend.MapCoordinatesWithVirtualScreen(
            logicalX: 120,
            logicalY: 80,
            originPhysicalX: -1600,
            originPhysicalY: -200,
            dpiScale: 1.5,
            virtualLeft: -1920,
            virtualTop: -300,
            virtualWidth: 3840,
            virtualHeight: 1380);
        Require(negMultiMon.PhysicalX == -1420 &&
                negMultiMon.PhysicalY == -80 &&
                negMultiMon.NormalizedAbsX > 0 &&
                negMultiMon.NormalizedAbsY > 0,
            $"Negative multi-monitor offset mapping failed: ({negMultiMon.PhysicalX},{negMultiMon.PhysicalY}) -> norm ({negMultiMon.NormalizedAbsX},{negMultiMon.NormalizedAbsY}).");

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        await using var coordinator = new WorkCoordinator(store);
        using var desktopLock = new DesktopSessionLock(profileDir);
        using var indicator = new RecordingActiveControlIndicator();

        var rootlessProj = store.CreateProject("UIA Rootless Project", rootPath: null);

        // Verify LeastPrivilegeToolHierarchy.SystemPromptGuidance & 15 M8 tools in WorkAgentRunner
        var inspectWorkProvider = new RecordingWorkModelProvider([]);
        var openAiConn = chatStore.SaveConnection(new ChatConnection("m8-oai", "M8 OpenAI", "gpt-4.1", Provider: "openai"));
        await using (var promptCheckRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            providerFactory: _ => inspectWorkProvider))
        {
            var pubThread = chatStore.CreateThread();
            _ = store.BindThread(pubThread.Id, rootlessProj.Id, isPrivate: false);
            var promptRes = await promptCheckRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: rootlessProj.Id,
                ThreadId: pubThread.Id,
                Connection: openAiConn,
                Prompt: "Verify system instructions and M8 tool catalog",
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands));
            Require(promptRes.TaskStatus == WorkTaskStatus.Completed, "Expected prompt check Work turn to complete.");
            Require(inspectWorkProvider.LastSystemInstructions.Contains("5-tier least-privilege tool hierarchy", StringComparison.Ordinal),
                "WorkAgentRunner.BuildSystemInstructions must include LeastPrivilegeToolHierarchy.SystemPromptGuidance.");
            foreach (var def in M8ToolCatalog.GetAllWorkAutomationToolDefinitions())
            {
                Require(inspectWorkProvider.AdvertisedToolNames.Contains(def.Name, StringComparer.Ordinal),
                    $"WorkAgentRunner failed to advertise M8 tool '{def.Name}' on non-private Work turn.");
            }
        }

        // 3D. Live Windows UIA, Per-App Grants, Self-Control Click-Jacking Guard, Password/Security Guard & Live Screen Capture
        if (OperatingSystem.IsWindows())
        {
            using var cuService = new ComputerUseSkillService(
                store: store,
                desktopLock: desktopLock,
                coordinator: coordinator,
                indicator: indicator);

            using var allowedWin = Win32TestTargetWindow.Create("Kittex M8 Allowed Target Window");

            cuService.RegisterAllowedSelfTestWindow(allowedWin.Hwnd);
            try
            {
                // (1) Enumerate top-level windows via live MTA WindowsUiaBackend
                var windows = cuService.ListWindows(includeMinimized: true);
                Require(windows.Any(w => w.HwndValue == (long)allowedWin.Hwnd &&
                                         w.WindowTitle.Contains("Kittex M8 Allowed Target Window", StringComparison.Ordinal)),
                    "Live WindowsUiaBackend.ListTopLevelWindows did not discover our in-process Win32 test window.");

                // (2) Self-approval click-jacking guard: unregistered in-process HWND MUST fail with blocked_self_control
                //     even if FullDesktop grant is recorded!
                var tempFullDesktop = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                    Id: "",
                    ProjectId: rootlessProj.Id,
                    ThreadId: null,
                    TaskId: null,
                    ScopeKind: ComputerUseGrantScopeKind.FullDesktop,
                    Decision: ComputerUseGrantDecision.Allow,
                    ProcessName: "",
                    ExecutablePath: "",
                    WindowTitlePattern: "",
                    HwndHex: "",
                    OperationId: null,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Temp full desktop to verify self-control block",
                    CreatedUtc: 0,
                    UpdatedUtc: 0));

                using (var unregisteredSelfWin = Win32TestTargetWindow.Create("Kittex Unregistered Self Window"))
                {
                    await ExpectWorkspaceErrorAsync(
                        () => cuService.ExecuteUiaActionAsync(
                            hwnd: (long)unregisteredSelfWin.Hwnd,
                            action: "invoke",
                            automationId: "101",
                            projectId: rootlessProj.Id),
                        "blocked_self_control",
                        "ExecuteUiaActionAsync targeting an unregistered Kittex HWND must fail with blocked_self_control.");

                    await ExpectWorkspaceErrorAsync(
                        () => cuService.ExecuteComputerUseActionAsync(
                            action: "click",
                            hwnd: (long)unregisteredSelfWin.Hwnd,
                            x: 20,
                            y: 20,
                            projectId: rootlessProj.Id),
                        "blocked_self_control",
                        "ExecuteComputerUseActionAsync targeting an unregistered Kittex HWND must fail with blocked_self_control.");
                }

                _ = store.RevokeComputerUseGrant(tempFullDesktop.Id);

                // (3) Per-application permission prompts & scope precedence (Missing -> pause, Once -> consumed, AppWindow, ProcessExecutable, FullDesktop, Deny precedence)
                var pausedInspect = await cuService.InspectWindowAsync(
                    hwnd: (long)allowedWin.Hwnd,
                    projectId: rootlessProj.Id,
                    pauseOnMissingGrant: true);
                Require(!pausedInspect.Ok &&
                        pausedInspect.PausedForApproval &&
                        pausedInspect.ErrorCode == "approval_required" &&
                        pausedInspect.PendingApproval is not null &&
                        WorkAgentRunner.FormatCliApprovalKind(pausedInspect.PendingApproval) == "computer_use",
                    "InspectWindowAsync without grant must pause with approval_required and create computer_use approval.");

                await ExpectWorkspaceErrorAsync(
                    () => cuService.InspectWindowAsync(
                        hwnd: (long)allowedWin.Hwnd,
                        projectId: rootlessProj.Id,
                        pauseOnMissingGrant: false),
                    "permission_denied",
                    "InspectWindowAsync with pauseOnMissingGrant=false and no grant must throw permission_denied.");

                var targetInfo = cuService.UiaBackend.TryGetWindowInfo((long)allowedWin.Hwnd)
                    ?? throw new InvalidOperationException("TryGetWindowInfo returned null for allowedWin.");

                // Grant Once -> succeeds once, then consumes!
                var onceGrant = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                    Id: "",
                    ProjectId: rootlessProj.Id,
                    ThreadId: null,
                    TaskId: null,
                    ScopeKind: ComputerUseGrantScopeKind.Once,
                    Decision: ComputerUseGrantDecision.Allow,
                    ProcessName: targetInfo.ProcessName,
                    ExecutablePath: targetInfo.ExecutablePath,
                    WindowTitlePattern: "",
                    HwndHex: targetInfo.HwndHex,
                    OperationId: null,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Allow inspect once",
                    CreatedUtc: 0,
                    UpdatedUtc: 0));

                var treeOutcome = await cuService.InspectWindowAsync(
                    hwnd: (long)allowedWin.Hwnd,
                    projectId: rootlessProj.Id,
                    pauseOnMissingGrant: false);
                Require(treeOutcome.Ok && treeOutcome.RootControl is not null,
                    $"InspectWindowAsync failed under Once grant: {treeOutcome.Summary}");
                Require(store.ListComputerUseGrants(rootlessProj.Id).Single(g => g.Id == onceGrant.Id).Consumed,
                    "Once ComputerUseGrant must be marked Consumed == true after one use.");

                var allControls = FlattenUiaTree(treeOutcome.RootControl!);
                Require(allControls.Any(c => c.Name == "Run Action") &&
                        allControls.Any(c => c.AutomationId == "102") &&
                        allControls.Any(c => c.Name == "Enable Audit") &&
                        allControls.Any(c => c.IsPassword),
                    "Live UIA tree inspection did not discover Button, Edit, CheckBox, and Password controls on Win32 window.");

                // Second call after Once consumed pauses again!
                var pausedAfterOnce = await cuService.InspectWindowAsync(
                    hwnd: (long)allowedWin.Hwnd,
                    projectId: rootlessProj.Id,
                    pauseOnMissingGrant: true);
                Require(pausedAfterOnce.PausedForApproval, "Consumed Once grant must not authorize subsequent UIA call.");

                // Grant AppWindow -> exercise Invoke, Value (set_value), Toggle, and Password block
                var appWinGrant = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                    Id: "",
                    ProjectId: rootlessProj.Id,
                    ThreadId: null,
                    TaskId: null,
                    ScopeKind: ComputerUseGrantScopeKind.AppWindow,
                    Decision: ComputerUseGrantDecision.Allow,
                    ProcessName: targetInfo.ProcessName,
                    ExecutablePath: "",
                    WindowTitlePattern: targetInfo.WindowTitle,
                    HwndHex: targetInfo.HwndHex,
                    OperationId: null,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Allow test target window",
                    CreatedUtc: 0,
                    UpdatedUtc: 0));

                indicator.ResetCounts();
                var invokeRes = await cuService.ExecuteUiaActionAsync(
                    hwnd: (long)allowedWin.Hwnd,
                    action: "invoke",
                    controlName: "Run Action",
                    projectId: rootlessProj.Id,
                    pauseOnMissingGrant: false);
                Require(invokeRes.Ok && allowedWin.InvokeClickCount == 1,
                    $"UIA Invoke did not click Win32 button (ok={invokeRes.Ok}, clicks={allowedWin.InvokeClickCount}, summary='{invokeRes.Summary}').");
                Require(indicator.ShowCount >= 1 && indicator.HideCount >= 1 && !indicator.IsVisible,
                    "IActiveControlIndicator must show during UIA action and hide deterministically in finally.");

                var valueRes = await cuService.ExecuteUiaActionAsync(
                    hwnd: (long)allowedWin.Hwnd,
                    action: "set_value",
                    automationId: "102",
                    valueText: "UIA Value Verified",
                    projectId: rootlessProj.Id,
                    pauseOnMissingGrant: false);
                Require(valueRes.Ok && allowedWin.ReadEditText() == "UIA Value Verified",
                    $"UIA ValuePattern.SetValue failed (ok={valueRes.Ok}, text='{allowedWin.ReadEditText()}').");

                var toggleRes = await cuService.ExecuteUiaActionAsync(
                    hwnd: (long)allowedWin.Hwnd,
                    action: "toggle",
                    controlName: "Enable Audit",
                    projectId: rootlessProj.Id,
                    pauseOnMissingGrant: false);
                Require(toggleRes.Ok && allowedWin.IsCheckboxChecked(),
                    $"UIA TogglePattern.Toggle failed (ok={toggleRes.Ok}, checked={allowedWin.IsCheckboxChecked()}).");

                // Password control guard -> blocked_security_surface, zero text written
                await ExpectWorkspaceErrorAsync(
                    () => cuService.ExecuteUiaActionAsync(
                        hwnd: (long)allowedWin.Hwnd,
                        action: "set_value",
                        automationId: "104",
                        valueText: "InjectedSecret",
                        projectId: rootlessProj.Id,
                        pauseOnMissingGrant: false),
                    "blocked_security_surface",
                    "UIA set_value on ES_PASSWORD control must throw blocked_security_surface.");
                Require(allowedWin.ReadPasswordText() == "",
                    "Password control text must remain empty after blocked UIA set_value.");

                _ = store.RevokeComputerUseGrant(appWinGrant.Id);

                // ProcessExecutable grant + FullDesktop grant + Deny precedence over FullDesktop
                var procExeGrant = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                    Id: "",
                    ProjectId: rootlessProj.Id,
                    ThreadId: null,
                    TaskId: null,
                    ScopeKind: ComputerUseGrantScopeKind.ProcessExecutable,
                    Decision: ComputerUseGrantDecision.Allow,
                    ProcessName: targetInfo.ProcessName,
                    ExecutablePath: targetInfo.ExecutablePath,
                    WindowTitlePattern: "",
                    HwndHex: "",
                    OperationId: null,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Allow by executable path",
                    CreatedUtc: 0,
                    UpdatedUtc: 0));
                var inspectViaExe = await cuService.InspectWindowAsync((long)allowedWin.Hwnd, projectId: rootlessProj.Id, pauseOnMissingGrant: false);
                Require(inspectViaExe.Ok, "ProcessExecutable grant must authorize matching executable.");
                _ = store.RevokeComputerUseGrant(procExeGrant.Id);

                var fullDeskGrant = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                    Id: "",
                    ProjectId: rootlessProj.Id,
                    ThreadId: null,
                    TaskId: null,
                    ScopeKind: ComputerUseGrantScopeKind.FullDesktop,
                    Decision: ComputerUseGrantDecision.Allow,
                    ProcessName: "",
                    ExecutablePath: "",
                    WindowTitlePattern: "",
                    HwndHex: "",
                    OperationId: null,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Allow full desktop",
                    CreatedUtc: 0,
                    UpdatedUtc: 0));

                var winDenyGrant = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                    Id: "",
                    ProjectId: rootlessProj.Id,
                    ThreadId: null,
                    TaskId: null,
                    ScopeKind: ComputerUseGrantScopeKind.AppWindow,
                    Decision: ComputerUseGrantDecision.Deny,
                    ProcessName: targetInfo.ProcessName,
                    ExecutablePath: "",
                    WindowTitlePattern: "",
                    HwndHex: targetInfo.HwndHex,
                    OperationId: null,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Deny specific window even when FullDesktop is allowed",
                    CreatedUtc: 0,
                    UpdatedUtc: 0));

                await ExpectWorkspaceErrorAsync(
                    () => cuService.ExecuteUiaActionAsync(
                        hwnd: (long)allowedWin.Hwnd,
                        action: "invoke",
                        controlName: "Run Action",
                        projectId: rootlessProj.Id,
                        pauseOnMissingGrant: true),
                    "permission_denied",
                    "Narrower Deny grant must override FullDesktop Allow grant with permission_denied.");

                _ = store.RevokeComputerUseGrant(winDenyGrant.Id);

                // (4) Live Window & Display PNG Screen Capture + Active-Control Reticle + Post-SendInput Baseline Safety
                var winCap = await cuService.CaptureScreenAsync(
                    scope: "window",
                    hwnd: (long)allowedWin.Hwnd,
                    highlightRect: new ArtifactRect(16, 16, 80, 28),
                    highlightPoint: (56, 30),
                    projectId: rootlessProj.Id);
                Require(winCap.Ok &&
                        winCap.Capture is not null &&
                        winCap.Capture.IndicatorActive &&
                        PngCodec.TryReadPngDimensions(winCap.Capture.PngBytes, out int wcW, out int wcH) &&
                        wcW == winCap.Capture.WidthPx && wcH == winCap.Capture.HeightPx && wcW > 50 && wcH > 50,
                    "Live window screen capture failed or produced invalid PNG.");

                var dispCap = await cuService.CaptureScreenAsync(
                    scope: "display",
                    displayIndex: 0,
                    highlightPoint: (100, 100),
                    projectId: rootlessProj.Id);
                Require(dispCap.Ok &&
                        dispCap.Capture is not null &&
                        PngCodec.TryReadPngDimensions(dispCap.Capture.PngBytes, out int dcW, out int dcH) &&
                        dcW > 200 && dcH > 200,
                    "Live display screen capture failed or produced invalid PNG.");

                // Post-SendInput baseline safety: synthesized cursor move & click on our foreground test window MUST NOT self-trigger user_intervention_detected!
                cuService.ResetSessionContinuity();
                allowedWin.BringToForegroundBestEffort();
                var moveOut = await cuService.ExecuteComputerUseActionAsync(new ComputerUseActionRequest(
                    Action: "move",
                    Hwnd: (long)allowedWin.Hwnd,
                    X: 45,
                    Y: 45,
                    CaptureScreenshot: true,
                    ActivateWindow: true,
                    SessionOwnerId: "live-sendinput-owner",
                    ProjectId: rootlessProj.Id,
                    PauseOnMissingGrant: false));
                // Note: if the OS blocked SetForegroundWindow in a locked/background session, status may be paused_focus_changed,
                //       but NEVER paused_user_intervened from Kittex's own SendInput!
                Require(moveOut.ErrorCode != "user_intervention_detected",
                    $"Synthesized SendInput self-triggered user_intervention_detected: {moveOut.Summary}");
                if (moveOut.Ok)
                {
                    var secondStepClick = await cuService.ExecuteComputerUseActionAsync(new ComputerUseActionRequest(
                        Action: "click",
                        Hwnd: (long)allowedWin.Hwnd,
                        X: 60,
                        Y: 28,
                        CaptureScreenshot: true,
                        ActivateWindow: true,
                        SessionOwnerId: "live-sendinput-owner",
                        ProjectId: rootlessProj.Id,
                        PauseOnMissingGrant: false));
                    Require(secondStepClick.ErrorCode != "user_intervention_detected",
                        $"Consecutive synthesized SendInput click self-triggered user_intervention_detected: {secondStepClick.Summary}");
                }

                // Mid-action target-window origin shift (> 12 px) must auto-pause with paused_user_intervened / user_intervention_detected
                cuService.ResetSessionContinuity();
                allowedWin.BringToForegroundBestEffort();
                using (var shiftCts = new CancellationTokenSource())
                {
                    var shiftTask = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(100, shiftCts.Token);
                            allowedWin.MoveByOffset(40, 40);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });

                    ComputerUseActionOutcome dragShiftOut;
                    try
                    {
                        dragShiftOut = await cuService.ExecuteComputerUseActionAsync(new ComputerUseActionRequest(
                            Action: "drag",
                            Hwnd: (long)allowedWin.Hwnd,
                            X: 30,
                            Y: 30,
                            EndX: 190,
                            EndY: 130,
                            Steps: 65,
                            CaptureScreenshot: false,
                            ActivateWindow: true,
                            SessionOwnerId: "live-shift-owner",
                            ProjectId: rootlessProj.Id,
                            PauseOnMissingGrant: false));
                    }
                    finally
                    {
                        shiftCts.Cancel();
                        try { await shiftTask; } catch { }
                    }

                    Require(!dragShiftOut.Ok &&
                            dragShiftOut.PausedForFocusOrIntervention &&
                            dragShiftOut.Status == "paused_user_intervened" &&
                            dragShiftOut.ErrorCode == "user_intervention_detected" &&
                            !desktopLock.IsHeldInProcess,
                        $"Mid-action target window movement (> 12 px) must auto-pause with user_intervention_detected and release DesktopSessionLock (status={dragShiftOut.Status}, err={dragShiftOut.ErrorCode}).");
                }

                _ = store.RevokeComputerUseGrant(fullDeskGrant.Id);
            }
            finally
            {
                cuService.UnregisterAllowedSelfTestWindow(allowedWin.Hwnd);
            }
        }

        // 3E. Deterministic Focus-Change, User-Intervention, Cross-Process Self-Control & Security-Surface (`consent.exe`) Auto-Pause / Block Verification
        int externalPid = Environment.ProcessId + 7777;
        Require(WindowsUiaBackend.IsKittexOwnApplicationProcess(externalPid, "Kittex", @"C:\Program Files\Kittex\Kittex.exe") &&
                WindowsUiaBackend.IsKittexOwnApplicationProcess(externalPid, "Kittex.Desktop.exe", @"E:\bin\Kittex.Desktop.exe") &&
                WindowsUiaBackend.IsKittexOwnApplicationProcess(Environment.ProcessId, "Kittex.Core.Checks", null) &&
                !WindowsUiaBackend.IsKittexOwnApplicationProcess(externalPid, "Kittex.E2E.Checks", @"E:\tests\Kittex.E2E.Checks.exe") &&
                !WindowsUiaBackend.IsKittexOwnApplicationProcess(externalPid, "notepad", @"C:\Windows\System32\notepad.exe"),
            "WindowsUiaBackend.IsKittexOwnApplicationProcess must block external Kittex/Kittex.Desktop processes while allowing Kittex.E2E.Checks and external apps.");

        Require(WindowsUiaBackend.IsBlockedSecuritySurface("consent.exe", @"C:\Windows\System32\consent.exe") &&
                WindowsUiaBackend.IsBlockedSecuritySurface("LogonUI", @"C:\Windows\System32\LogonUI.exe") &&
                WindowsUiaBackend.IsBlockedSecuritySurface("1Password.exe", null),
            "WindowsUiaBackend.IsBlockedSecuritySurface must block consent.exe, LogonUI.exe, and password managers.");

        var mockUia = new ControlledUiaBackend();
        var mockDriver = new ControlledDesktopDriver();
        var mockCapture = new ControlledCaptureBackend();
        using (var detCu = new ComputerUseSkillService(
            store: store,
            desktopLock: desktopLock,
            coordinator: coordinator,
            uiaBackend: mockUia,
            captureBackend: mockCapture,
            inputDriver: mockDriver,
            indicator: indicator))
        {
            _ = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                Id: "cug_det_full",
                ProjectId: rootlessProj.Id,
                ThreadId: null,
                TaskId: null,
                ScopeKind: ComputerUseGrantScopeKind.FullDesktop,
                Decision: ComputerUseGrantDecision.Allow,
                ProcessName: "",
                ExecutablePath: "",
                WindowTitlePattern: "",
                HwndHex: "",
                OperationId: null,
                Consumed: false,
                Revoked: false,
                Reason: "Controlled driver tests",
                CreatedUtc: 0,
                UpdatedUtc: 0));

            // (1) consent.exe UAC window unconditionally blocked with blocked_security_surface, and external Kittex.exe window blocked with blocked_self_control
            await ExpectWorkspaceErrorAsync(
                () => detCu.ExecuteUiaActionAsync(hwnd: ControlledUiaBackend.ExternalKittexHwnd, action: "invoke", controlName: "Approve", projectId: rootlessProj.Id, pauseOnMissingGrant: false),
                "blocked_self_control",
                "ExecuteUiaActionAsync on external Kittex.exe window must fail with blocked_self_control.");
            await ExpectWorkspaceErrorAsync(
                () => detCu.ExecuteComputerUseActionAsync(action: "click", hwnd: ControlledUiaBackend.ExternalKittexHwnd, x: 20, y: 20, projectId: rootlessProj.Id, pauseOnMissingGrant: false),
                "blocked_self_control",
                "ExecuteComputerUseActionAsync on external Kittex.exe window must fail with blocked_self_control.");

            await ExpectWorkspaceErrorAsync(
                () => detCu.InspectWindowAsync(hwnd: ControlledUiaBackend.ConsentHwnd, projectId: rootlessProj.Id),
                "blocked_security_surface",
                "InspectWindowAsync on consent.exe must fail with blocked_security_surface.");
            await ExpectWorkspaceErrorAsync(
                () => detCu.ExecuteComputerUseActionAsync(action: "click", hwnd: ControlledUiaBackend.ConsentHwnd, x: 10, y: 10, projectId: rootlessProj.Id),
                "blocked_security_surface",
                "ExecuteComputerUseActionAsync on consent.exe must fail with blocked_security_surface.");

            // (2) Unexpected foreground focus change mid-action -> paused_focus_changed / unexpected_focus_change + lock released + indicator hidden
            mockDriver.Reset(foregroundHwnd: ControlledUiaBackend.AppHwnd);
            mockDriver.OnTypeCharIndex = (idx, drv) =>
            {
                if (idx == 2)
                    drv.ForegroundHwnd = 0x99999; // External window stole focus mid-typing!
            };

            var focusPaused = await detCu.ExecuteComputerUseActionAsync(new ComputerUseActionRequest(
                Action: "type",
                Hwnd: ControlledUiaBackend.AppHwnd,
                Text: "HelloWorld",
                SessionOwnerId: "det-focus-owner",
                ProjectId: rootlessProj.Id,
                PauseOnMissingGrant: false));
            Require(!focusPaused.Ok &&
                    focusPaused.PausedForFocusOrIntervention &&
                    focusPaused.Status == "paused_focus_changed" &&
                    focusPaused.ErrorCode == "unexpected_focus_change" &&
                    mockDriver.TypedCharacters.Length < "HelloWorld".Length &&
                    !desktopLock.IsHeldInProcess &&
                    !indicator.IsVisible,
                $"Unexpected focus change must auto-pause immediately, halt typing, release lock, and hide indicator (status={focusPaused.Status}, err={focusPaused.ErrorCode}, typed='{mockDriver.TypedCharacters}').");

            // (3) Physical user mouse/keyboard intervention mid-action -> paused_user_intervened / user_intervention_detected
            detCu.ResetSessionContinuity();
            mockDriver.Reset(foregroundHwnd: ControlledUiaBackend.AppHwnd);
            mockDriver.OnTypeCharIndex = (idx, drv) =>
            {
                if (idx == 1)
                {
                    drv.CursorPos = (drv.CursorPos.X + 80, drv.CursorPos.Y + 50); // User grabbed physical mouse!
                    drv.LastInputTickMs += 250;
                }
            };

            var userPaused = await detCu.ExecuteComputerUseActionAsync(new ComputerUseActionRequest(
                Action: "type",
                Hwnd: ControlledUiaBackend.AppHwnd,
                Text: "AbortedByMouseMove",
                SessionOwnerId: "det-user-owner",
                ProjectId: rootlessProj.Id,
                PauseOnMissingGrant: false));
            Require(!userPaused.Ok &&
                    userPaused.PausedForFocusOrIntervention &&
                    userPaused.Status == "paused_user_intervened" &&
                    userPaused.ErrorCode == "user_intervention_detected" &&
                    mockDriver.TypedCharacters.Length < "AbortedByMouseMove".Length &&
                    !desktopLock.IsHeldInProcess &&
                    !indicator.IsVisible,
                $"Physical user mouse intervention must auto-pause with paused_user_intervened / user_intervention_detected (status={userPaused.Status}, err={userPaused.ErrorCode}).");
        }
    }

    // ==================== 4. Host Files, PowerShell & Safety Boundaries ====================

    private static async Task CheckHostFilesPowerShellAndSafetyBoundariesAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws-rooted");
        string hostSandbox = Path.Combine(sandbox, "host-external");
        string protectedFakeSsh = Path.Combine(sandbox, ".ssh");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(hostSandbox);
        Directory.CreateDirectory(protectedFakeSsh);
        await File.WriteAllTextAsync(Path.Combine(protectedFakeSsh, "id_ed25519"), "PRIVATE_KEY_NEVER_READ", Utf8NoBom);

        using var store = new WorkspaceStore(profileDir);
        await using var coordinator = new WorkCoordinator(store);
        await using var hostFiles = new HostFileActionService(store, coordinator);
        await using var psRunner = new HostPowerShellRunner(store, coordinator);

        var rootedProj = store.CreateProject("Host Rooted Project", wsRoot);
        var rootlessProj = store.CreateProject("Host Rootless Project", rootPath: null);

        // 4A. HostSafetyBoundaryGuard — Unconditional Path & Command Guards (Even Under ElevatedFullAccess!)
        _ = store.SetHostAccessPolicy(rootlessProj.Id, null, HostAccessMode.ElevatedFullAccess, warningAcknowledged: true);

        string localAppDataKittex = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kittex");
        string[] blockedProtectedPaths =
        [
            Path.Combine(profileDir, "test-vault.bin"),
            Path.Combine(profileDir, "workspace.db"),
            Path.Combine(profileDir, "conversations.db"),
            Path.Combine(profileDir, "workspace.db.lock"),
            Path.Combine(localAppDataKittex, "test-vault.bin"),
            Path.Combine(localAppDataKittex, "workspace.db"),
            @"C:\Windows\System32\config\SAM",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Credentials\cred1"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Protect\S-1-5-21\masterkey"),
            Path.Combine(protectedFakeSsh, "id_ed25519"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\Edge\User Data\Default\Login Data"),
            Path.Combine(hostSandbox, "passwords.kdbx")
        ];

        foreach (string protectedPath in blockedProtectedPaths)
        {
            ExpectWorkspaceError(
                () => _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(protectedPath, profileDir),
                "blocked_protected_path",
                $"ValidateHostPathOrThrow must block protected path '{protectedPath}'.");

            await ExpectWorkspaceErrorAsync(
                () => hostFiles.ExecuteAsync(
                    action: "read",
                    path: protectedPath,
                    projectId: rootlessProj.Id,
                    policy: WorkExecutionPolicy.AutoWithinProjectScope,
                    pauseOnMissingGrant: false),
                "blocked_protected_path",
                $"HostFileActionService must block '{protectedPath}' even under ElevatedFullAccess.");
        }

        // NTFS Junction inside granted host folder pointing at protected directory (.ssh)
        if (OperatingSystem.IsWindows())
        {
            string junctionToSsh = Path.Combine(hostSandbox, "harmless-docs-junction");
            CreateDirectoryJunction(junctionToSsh, protectedFakeSsh);

            string escapedKeyViaJunction = Path.Combine(junctionToSsh, "id_ed25519");
            ExpectWorkspaceError(
                () => _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(escapedKeyViaJunction, profileDir),
                "blocked_protected_path",
                "ValidateHostPathOrThrow must resolve NTFS junction and block target inside .ssh.");

            await ExpectWorkspaceErrorAsync(
                () => hostFiles.ExecuteAsync(
                    action: "read",
                    path: escapedKeyViaJunction,
                    projectId: rootlessProj.Id,
                    pauseOnMissingGrant: false),
                "blocked_protected_path",
                "HostFileActionService must block reading through NTFS junction pointing to .ssh even under ElevatedFullAccess.");
        }

        // ADS, UNC, trailing dot/space, and extended-length device/protected path guards
        ExpectWorkspaceError(
            () => _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(Path.Combine(hostSandbox, "note.txt:secretstream"), profileDir),
            "blocked_ads_path",
            "ValidateHostPathOrThrow must block NTFS Alternate Data Stream paths.");
        ExpectWorkspaceError(
            () => _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(@"\\fileserver\finance\payroll.xlsx", profileDir),
            "blocked_unc_path",
            "ValidateHostPathOrThrow must block remote UNC paths.");
        ExpectWorkspaceError(
            () => _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(@"\\?\UNC\fileserver\share\doc.txt", profileDir),
            "blocked_unc_path",
            "ValidateHostPathOrThrow must block \\\\?\\UNC\\ paths.");
        ExpectWorkspaceError(
            () => _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(Path.Combine(hostSandbox, "test-vault.bin."), profileDir),
            "blocked_protected_path",
            "ValidateHostPathOrThrow must block trailing-dot vault filename bypass.");
        ExpectWorkspaceError(
            () => _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(Path.Combine(hostSandbox, "workspace.db") + " ", profileDir),
            "blocked_protected_path",
            "ValidateHostPathOrThrow must block trailing-space database filename bypass.");
        ExpectWorkspaceError(
            () => _ = HostSafetyBoundaryGuard.ValidateHostPathOrThrow(@"\\.\PhysicalDrive0", profileDir),
            "blocked_protected_path",
            "ValidateHostPathOrThrow must block Win32 device namespace paths.");

        // Base64 -EncodedCommand (-e/-ec/-en/-enc/-enco) & subexpression/Join-Path obfuscated PowerShell credential exfiltration guards
        string b64CmdKey = Convert.ToBase64String(Encoding.Unicode.GetBytes("cmdkey /list"));
        string b64Dpapi = Convert.ToBase64String(Encoding.Unicode.GetBytes("[System.Security.Cryptography.ProtectedData]::Unprotect($b,$null,0)"));
        string b64Crypt = Convert.ToBase64String(Encoding.Unicode.GetBytes("Invoke-CryptUnprotectData -Blob $x"));

        string[] blockedPsCommands =
        [
            $"powershell -EncodedCommand {b64CmdKey}",
            $"powershell.exe -e {b64CmdKey}",
            $"powershell.exe -en {b64Dpapi}",
            $"powershell.exe -enc {b64Dpapi}",
            $"powershell.exe -enco {b64Crypt}",
            $"pwsh -ec '{b64Crypt}'",
            "c`m`d`k`e`y /list",
            "reg save HKLM\\SAM C:\\temp\\sam.hiv",
            $"Get-Content '{Path.Combine(profileDir, "test-vault.bin")}'",
            "Get-ChildItem \"$($env:LOCALAPPDATA)\\Kittex\"",
            "Get-ChildItem (Join-Path $env:LOCALAPPDATA Kittex)",
            "Get-ChildItem \"$([Environment]::GetFolderPath('LocalApplicationData'))\\Kittex\""
        ];

        foreach (string badCmd in blockedPsCommands)
        {
            ExpectWorkspaceError(
                () => _ = HostSafetyBoundaryGuard.ValidatePowerShellCommandOrThrow(badCmd, profileDir),
                "blocked_protected_command",
                $"ValidatePowerShellCommandOrThrow must block '{badCmd}'.");

            await ExpectWorkspaceErrorAsync(
                () => psRunner.RunOrPauseAsync(new HostPowerShellRequest(
                    Command: badCmd,
                    WorkingDirectory: hostSandbox,
                    ExpectedEffects: "Attempt blocked command",
                    ProjectId: rootlessProj.Id,
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                    DestructiveConfirmed: true)),
                "blocked_protected_command",
                $"HostPowerShellRunner must block '{badCmd}' even under ElevatedFullAccess.");
        }

        // Narrower Deny grant overrides ElevatedFullAccess
        string deniedSubDir = Path.Combine(hostSandbox, "denied-zone");
        Directory.CreateDirectory(deniedSubDir);
        string deniedFile = Path.Combine(deniedSubDir, "secret.txt");
        await File.WriteAllTextAsync(deniedFile, "NO_ACCESS", Utf8NoBom);
        var narrowDeny = store.RecordHostAccessGrant(new HostAccessGrantRecord(
            Id: "",
            ProjectId: rootlessProj.Id,
            ThreadId: null,
            TaskId: null,
            ScopeKind: HostGrantScopeKind.Directory,
            Capability: HostCapability.Read,
            Decision: WorkGrantDecision.Deny,
            ResolvedHostPath: deniedSubDir,
            OperationId: null,
            DestructiveConfirmed: false,
            Consumed: false,
            Revoked: false,
            Reason: "Explicit folder deny",
            CreatedUtc: 0,
            UpdatedUtc: 0));

        await ExpectWorkspaceErrorAsync(
            () => hostFiles.ExecuteAsync(
                action: "read",
                path: deniedFile,
                projectId: rootlessProj.Id,
                pauseOnMissingGrant: true),
            "permission_denied",
            "Narrower Deny grant must override ElevatedFullAccess with permission_denied.");
        Require(store.ListHostActionJournal(rootlessProj.Id).Any(j => j.TargetPath == deniedFile && j.Status == "denied" && j.ErrorCode == "permission_denied"),
            "Denied host read must record journal row with Status='denied' and ErrorCode='permission_denied'.");

        _ = store.RevokeHostAccessGrant(narrowDeny.Id);
        _ = store.SetHostAccessPolicy(rootlessProj.Id, null, HostAccessMode.ScopedGrants, warningAcknowledged: false);

        // 4B. Rooted, Rootless & Unbound Host File Operations + Mandatory Destructive Confirmation Stops
        int projectsBeforeUnbound = store.ListProjects().Count;
        string unboundDir = Path.Combine(hostSandbox, "unbound-ops");
        Directory.CreateDirectory(unboundDir);
        string unboundFile = Path.Combine(unboundDir, "hello.txt");

        // Unbound (projectId == null) without grant pauses in host_action_journal with ApprovalId == null & zero dummy projects
        var unboundPaused = await hostFiles.ExecuteAsync(
            action: "write",
            path: unboundFile,
            content: "Unbound v1\n",
            projectId: null,
            pauseOnMissingGrant: true);
        Require(!unboundPaused.Ok &&
                unboundPaused.PausedForApproval &&
                unboundPaused.PendingApproval is null &&
                unboundPaused.Journal.ApprovalId is null &&
                store.ListProjects().Count == projectsBeforeUnbound,
            "Unbound host_file pause must persist journal with ApprovalId == null and insert zero dummy projects.");

        // Record unbound directory grants for Read, Write, Organize, Delete, Execute
        foreach (var cap in new[] { HostCapability.Read, HostCapability.Write, HostCapability.Organize, HostCapability.Delete, HostCapability.Execute })
        {
            _ = store.RecordHostAccessGrant(new HostAccessGrantRecord(
                Id: "",
                ProjectId: null,
                ThreadId: null,
                TaskId: null,
                ScopeKind: HostGrantScopeKind.Directory,
                Capability: cap,
                Decision: WorkGrantDecision.Allow,
                ResolvedHostPath: unboundDir,
                OperationId: null,
                DestructiveConfirmed: false,
                Consumed: false,
                Revoked: false,
                Reason: $"Allow {cap} in unboundDir",
                CreatedUtc: 0,
                UpdatedUtc: 0));
        }

        // Resume unbound new-file write (non-destructive since file does not exist yet)
        var unboundWriteV1 = await hostFiles.ResumeApprovedJournalAsync(unboundPaused.Journal.Id, grantId: null, destructiveConfirmed: false);
        Require(unboundWriteV1.Ok && await File.ReadAllTextAsync(unboundFile, Utf8NoBom) == "Unbound v1\n",
            "ResumeApprovedJournalAsync failed to write new unbound host file.");

        // Read, Stat, List on unbound
        var unboundRead = await hostFiles.ExecuteAsync("read", unboundFile, projectId: null, pauseOnMissingGrant: false);
        Require(unboundRead.Ok && unboundRead.ContentText == "Unbound v1\n", "Unbound read mismatch.");

        var unboundStat = await hostFiles.ExecuteAsync("stat", unboundFile, projectId: null, pauseOnMissingGrant: false);
        Require(unboundStat.Ok && (unboundStat.ContentText ?? "").Contains("\"exists\":true", StringComparison.Ordinal),
            "Unbound stat mismatch.");

        var unboundMkdir = await hostFiles.ExecuteAsync("mkdir", Path.Combine(unboundDir, "sub"), projectId: null, pauseOnMissingGrant: false);
        Require(unboundMkdir.Ok && Directory.Exists(Path.Combine(unboundDir, "sub")), "Unbound mkdir failed.");

        string copiedPath = Path.Combine(unboundDir, "sub", "copied.txt");
        var unboundCopy = await hostFiles.ExecuteAsync("copy", unboundFile, destinationPath: copiedPath, projectId: null, pauseOnMissingGrant: false);
        Require(unboundCopy.Ok && File.Exists(copiedPath), "Unbound copy failed.");

        string movedPath = Path.Combine(unboundDir, "sub", "moved.txt");
        var unboundMove = await hostFiles.ExecuteAsync("move", copiedPath, destinationPath: movedPath, projectId: null, pauseOnMissingGrant: false);
        Require(unboundMove.Ok && !File.Exists(copiedPath) && File.Exists(movedPath), "Unbound move failed.");

        var unboundList = await hostFiles.ExecuteAsync("list", unboundDir, projectId: null, pauseOnMissingGrant: false);
        Require(unboundList.Ok && unboundList.Entries is not null && unboundList.Entries.Contains("hello.txt") && unboundList.Entries.Contains("sub/"),
            "Unbound list mismatch.");

        // Rootless project (`rootlessProj.RootPath == null`) + Rooted project external host dir:
        // Verify mandatory destructive confirmation stops on OVERWRITE, DELETE, and EXECUTE!
        string rootlessDir = Path.Combine(hostSandbox, "rootless-ops");
        Directory.CreateDirectory(rootlessDir);
        foreach (var cap in new[] { HostCapability.Read, HostCapability.Write, HostCapability.Organize, HostCapability.Delete, HostCapability.Execute })
        {
            _ = store.RecordHostAccessGrant(new HostAccessGrantRecord(
                Id: "",
                ProjectId: rootlessProj.Id,
                ThreadId: null,
                TaskId: null,
                ScopeKind: HostGrantScopeKind.Directory,
                Capability: cap,
                Decision: WorkGrantDecision.Allow,
                ResolvedHostPath: rootlessDir,
                OperationId: null,
                DestructiveConfirmed: false,
                Consumed: false,
                Revoked: false,
                Reason: $"Allow {cap} in rootlessDir",
                CreatedUtc: 0,
                UpdatedUtc: 0));
        }

        string rootlessTarget = Path.Combine(rootlessDir, "config.ini");
        var createOut = await hostFiles.ExecuteAsync("write", rootlessTarget, content: "v1=initial\n", projectId: rootlessProj.Id);
        Require(createOut.Ok, "Creating brand-new file under directory Write grant should succeed.");

        // (1) Overwriting existing file without destructiveConfirmed MUST stop with destructive_confirmation_required / awaiting_destructive_confirm!
        await ExpectWorkspaceErrorAsync(
            () => hostFiles.ExecuteAsync(
                action: "write",
                path: rootlessTarget,
                content: "v2=overwritten\n",
                projectId: rootlessProj.Id,
                destructiveConfirmed: false,
                pauseOnMissingGrant: false),
            "destructive_confirmation_required",
            "Overwriting existing host file with pauseOnMissingGrant=false must throw destructive_confirmation_required.");

        var overwritePaused = await hostFiles.ExecuteAsync(
            action: "write",
            path: rootlessTarget,
            content: "v2=overwritten\n",
            projectId: rootlessProj.Id,
            destructiveConfirmed: false,
            pauseOnMissingGrant: true);
        Require(!overwritePaused.Ok &&
                overwritePaused.PausedForDestructiveConfirm &&
                overwritePaused.Status == "awaiting_destructive_confirm" &&
                overwritePaused.ErrorCode == "destructive_confirmation_required" &&
                overwritePaused.PendingApproval is not null &&
                WorkAgentRunner.FormatCliApprovalKind(overwritePaused.PendingApproval) == "host_destructive" &&
                await File.ReadAllTextAsync(rootlessTarget, Utf8NoBom) == "v1=initial\n",
            "Overwriting existing host file must pause in awaiting_destructive_confirm without modifying file.");

        var overwriteConfirmed = await hostFiles.ResumeApprovedJournalAsync(overwritePaused.Journal.Id, null, destructiveConfirmed: true);
        Require(overwriteConfirmed.Ok &&
                await File.ReadAllTextAsync(rootlessTarget, Utf8NoBom) == "v2=overwritten\n" &&
                !string.IsNullOrWhiteSpace(overwriteConfirmed.Journal.UndoBackupPath) &&
                File.Exists(overwriteConfirmed.Journal.UndoBackupPath),
            "Confirmed overwrite must update target file atomically and save an undo backup.");

        // (2) Deleting existing file without destructiveConfirmed MUST stop with awaiting_destructive_confirm (even under ElevatedFullAccess!)
        _ = store.SetHostAccessPolicy(rootlessProj.Id, null, HostAccessMode.ElevatedFullAccess, warningAcknowledged: true);
        var deletePaused = await hostFiles.ExecuteAsync(
            action: "delete",
            path: rootlessTarget,
            projectId: rootlessProj.Id,
            destructiveConfirmed: false,
            pauseOnMissingGrant: true);
        Require(!deletePaused.Ok &&
                deletePaused.PausedForDestructiveConfirm &&
                deletePaused.Status == "awaiting_destructive_confirm" &&
                File.Exists(rootlessTarget),
            "Delete without destructiveConfirmed must pause in awaiting_destructive_confirm even under ElevatedFullAccess.");

        var deleteConfirmed = await hostFiles.ResumeApprovedJournalAsync(deletePaused.Journal.Id, null, destructiveConfirmed: true);
        Require(deleteConfirmed.Ok &&
                !File.Exists(rootlessTarget) &&
                !string.IsNullOrWhiteSpace(deleteConfirmed.Journal.UndoBackupPath) &&
                File.Exists(deleteConfirmed.Journal.UndoBackupPath),
            "Confirmed delete must remove file and preserve undo backup in HostUndoDirectory.");

        // (3) Executing host binary without destructiveConfirmed MUST stop with awaiting_destructive_confirm
        string hostnameExe = Path.Combine(Environment.SystemDirectory, "hostname.exe");
        var execPaused = await hostFiles.ExecuteAsync(
            action: "execute",
            path: hostnameExe,
            workingDirectory: rootlessDir,
            projectId: rootlessProj.Id,
            destructiveConfirmed: false,
            pauseOnMissingGrant: true);
        Require(!execPaused.Ok &&
                execPaused.PausedForDestructiveConfirm &&
                execPaused.Status == "awaiting_destructive_confirm" &&
                execPaused.Journal.ExitCode is null,
            "Execute without destructiveConfirmed must pause in awaiting_destructive_confirm.");

        var execConfirmed = await hostFiles.ResumeApprovedJournalAsync(execPaused.Journal.Id, null, destructiveConfirmed: true);
        Require(execConfirmed.Ok &&
                execConfirmed.Journal.ExitCode == 0 &&
                !string.IsNullOrWhiteSpace(execConfirmed.Journal.Stdout),
            $"Confirmed host execute of hostname.exe failed (exit={execConfirmed.Journal.ExitCode}, summary='{execConfirmed.Summary}').");

        _ = store.SetHostAccessPolicy(rootlessProj.Id, null, HostAccessMode.ScopedGrants, warningAcknowledged: false);

        // Rooted project AutoWithinProjectScope allows in-scope non-destructive read/write while pausing external paths
        string inScopeFile = Path.Combine(wsRoot, "in-scope.txt");
        var inScopeWrite = await hostFiles.ExecuteAsync(
            action: "write",
            path: inScopeFile,
            content: "Rooted auto write\n",
            projectId: rootedProj.Id,
            policy: WorkExecutionPolicy.AutoWithinProjectScope);
        Require(inScopeWrite.Ok && File.Exists(inScopeFile), "Rooted AutoWithinProjectScope new-file write inside RootPath should succeed.");

        string ungrantedExternalFile = Path.Combine(hostSandbox, "ungranted-external.txt");
        await File.WriteAllTextAsync(ungrantedExternalFile, "Ungranted external content\n", Utf8NoBom);
        var externalFromRootedPause = await hostFiles.ExecuteAsync(
            action: "read",
            path: ungrantedExternalFile,
            projectId: rootedProj.Id,
            policy: WorkExecutionPolicy.AutoWithinProjectScope,
            pauseOnMissingGrant: true);
        Require(externalFromRootedPause.PausedForApproval,
            "Rooted AutoWithinProjectScope must still prompt before reading outside project.RootPath.");

        // Regression guards: (1A) copy/move to ungranted SecondaryPath, (1B) junction escape inside granted folder on destructive delete/write,
        // (1C) junction escape inside project.RootPath, and (2) ungranted external PowerShell --script-path when --working-dir is granted!
        string ungrantedPeerDir = Path.Combine(hostSandbox, "ungranted-peer-target");
        Directory.CreateDirectory(ungrantedPeerDir);
        string ungrantedVictim = Path.Combine(ungrantedPeerDir, "victim.txt");
        await File.WriteAllTextAsync(ungrantedVictim, "KEEP_SAFE_V1", Utf8NoBom);
        string grantedCopySrc = Path.Combine(rootlessDir, "copy-src.txt");
        await File.WriteAllTextAsync(grantedCopySrc, "ATTEMPT_OVERWRITE", Utf8NoBom);

        var copyUngrantedDestPause = await hostFiles.ExecuteAsync(
            action: "copy",
            path: grantedCopySrc,
            destinationPath: ungrantedVictim,
            projectId: rootlessProj.Id,
            destructiveConfirmed: false,
            pauseOnMissingGrant: true);
        Require(!copyUngrantedDestPause.Ok &&
                copyUngrantedDestPause.PausedForApproval &&
                !copyUngrantedDestPause.PausedForDestructiveConfirm &&
                copyUngrantedDestPause.Status == "awaiting_approval" &&
                copyUngrantedDestPause.Journal.GrantId is null,
            $"Copy from granted folder to ungranted destination must pause in awaiting_approval with GrantId==null (got status={copyUngrantedDestPause.Status}, grantId={copyUngrantedDestPause.Journal.GrantId}).");
        await ExpectWorkspaceErrorAsync(
            () => hostFiles.ResumeApprovedJournalAsync(copyUngrantedDestPause.Journal.Id, grantId: null, destructiveConfirmed: true),
            "permission_denied",
            "Resuming copy to ungranted SecondaryPath without granting destination folder must fail with permission_denied.");
        Require(await File.ReadAllTextAsync(ungrantedVictim, Utf8NoBom) == "KEEP_SAFE_V1",
            "Ungranted destination file must remain untouched after denied resume.");

        if (OperatingSystem.IsWindows())
        {
            string juncInsideGranted = Path.Combine(rootlessDir, "junc-escape-ungranted");
            CreateDirectoryJunction(juncInsideGranted, ungrantedPeerDir);
            var juncDeletePause = await hostFiles.ExecuteAsync(
                action: "delete",
                path: Path.Combine(juncInsideGranted, "victim.txt"),
                projectId: rootlessProj.Id,
                destructiveConfirmed: false,
                pauseOnMissingGrant: true);
            Require(!juncDeletePause.Ok &&
                    juncDeletePause.Status == "awaiting_approval" &&
                    juncDeletePause.Journal.GrantId is null,
                "Destructive delete through junction escaping granted directory must require host approval for physical target.");
            await ExpectWorkspaceErrorAsync(
                () => hostFiles.ResumeApprovedJournalAsync(juncDeletePause.Journal.Id, grantId: null, destructiveConfirmed: true),
                "permission_denied",
                "Resuming delete through junction to ungranted folder must fail with permission_denied.");
            Require(File.Exists(ungrantedVictim), "External victim file must survive blocked junction delete.");

            string juncInsideWsRoot = Path.Combine(wsRoot, "ws-junc-escape");
            CreateDirectoryJunction(juncInsideWsRoot, ungrantedPeerDir);
            await ExpectWorkspaceErrorAsync(
                () => hostFiles.ExecuteAsync(
                    action: "read",
                    path: Path.Combine(juncInsideWsRoot, "victim.txt"),
                    projectId: rootedProj.Id,
                    policy: WorkExecutionPolicy.AutoWithinProjectScope,
                    pauseOnMissingGrant: false),
                "permission_denied",
                "Junction inside project.RootPath pointing to ungranted external folder must not auto-allow read.");
            await ExpectWorkspaceErrorAsync(
                () => hostFiles.ExecuteAsync(
                    action: "write",
                    path: Path.Combine(juncInsideWsRoot, "escaped-new.txt"),
                    content: "NOPE",
                    projectId: rootedProj.Id,
                    policy: WorkExecutionPolicy.AutoWithinProjectScope,
                    pauseOnMissingGrant: false),
                "permission_denied",
                "Junction inside project.RootPath pointing to ungranted external folder must not auto-allow write.");
            await ExpectWorkspaceErrorAsync(
                () => psRunner.RunOrPauseAsync(new HostPowerShellRequest(
                    Command: "Get-Location",
                    WorkingDirectory: juncInsideWsRoot,
                    ExpectedEffects: "Attempt junction CWD escape",
                    ProjectId: rootedProj.Id,
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                    PauseOnMissingGrant: false)),
                "permission_denied",
                "Junction inside project.RootPath pointing outside workspace must not auto-allow PowerShell.");
        }

        string ungrantedExtScript = Path.Combine(ungrantedPeerDir, "ungranted-ext.ps1");
        await File.WriteAllTextAsync(ungrantedExtScript, "Write-Output 'SHOULD_NOT_RUN'\n", Utf8NoBom);
        _ = store.RecordHostAccessGrant(new HostAccessGrantRecord(
            Id: "",
            ProjectId: rootlessProj.Id,
            ThreadId: null,
            TaskId: null,
            ScopeKind: HostGrantScopeKind.Directory,
            Capability: HostCapability.PowerShell,
            Decision: WorkGrantDecision.Allow,
            ResolvedHostPath: rootlessDir,
            OperationId: null,
            DestructiveConfirmed: false,
            Consumed: false,
            Revoked: false,
            Reason: "Allow PowerShell only in rootlessDir",
            CreatedUtc: 0,
            UpdatedUtc: 0));
        await ExpectWorkspaceErrorAsync(
            () => psRunner.RunOrPauseAsync(new HostPowerShellRequest(
                ScriptPath: ungrantedExtScript,
                WorkingDirectory: rootlessDir,
                ExpectedEffects: "Attempt running ungranted external script from granted CWD",
                ProjectId: rootlessProj.Id,
                PauseOnMissingGrant: false)),
            "permission_denied",
            "HostPowerShellRunner must block ungranted external --script-path even when --working-dir has a PowerShell grant.");
        string maliciousExtScript = Path.Combine(rootlessDir, "malicious-cmdkey.ps1");
        await File.WriteAllTextAsync(maliciousExtScript, "Write-Output 'hi'\ncmdkey /list\n", Utf8NoBom);
        ExpectWorkspaceError(
            () => _ = psRunner.CreatePreview(
                scriptPath: maliciousExtScript,
                workingDirectory: rootlessDir,
                expectedEffects: "Validate -File script text inspection",
                projectId: rootlessProj.Id),
            "blocked_protected_command",
            "HostPowerShellRunner.CreatePreview must inspect -File .ps1 script contents through ValidatePowerShellCommandOrThrow.");

        // 4C. HostPowerShellRunner: Disclosure, Policy Approvals, Live Streaming, Timeout, Truncation & Grandchild Process-Tree Kill
        ExpectWorkspaceError(
            () => _ = psRunner.CreatePreview(command: "Write-Output 'hi'", workingDirectory: wsRoot, expectedEffects: ""),
            "invalid_argument",
            "HostPowerShellRunner.CreatePreview must require non-empty expectedEffects disclosure.");

        // AskBeforeEditsAndCommands pauses with powershell:<journalId> approval disclosing command, working directory, and expected effects
        var psAskPaused = await psRunner.RunOrPauseAsync(new HostPowerShellRequest(
            Command: "Write-Output 'ASK_APPROVED_OK'",
            WorkingDirectory: wsRoot,
            ExpectedEffects: "Echo verification marker in workspace root",
            ProjectId: rootedProj.Id,
            Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands));
        Require(!psAskPaused.Ok &&
                psAskPaused.PausedForApproval &&
                psAskPaused.PendingApproval is not null &&
                WorkAgentRunner.FormatCliApprovalKind(psAskPaused.PendingApproval) == "powershell" &&
                psAskPaused.Journal.WorkingDirectory == ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(wsRoot)) &&
                psAskPaused.Journal.ExpectedEffects == "Echo verification marker in workspace root",
            "PowerShell under AskBeforeEditsAndCommands must pause with full command/working-dir/effects disclosure.");

        // Live stdout + stderr streaming via LiveOutputReceived + mirrored work_command_runs
        var liveDeltas = new ConcurrentQueue<WorkCommandLiveOutputDelta>();
        void OnDelta(WorkCommandLiveOutputDelta d) => liveDeltas.Enqueue(d);
        psRunner.LiveOutputReceived += OnDelta;
        try
        {
            var psStreamOut = await psRunner.RunOrPauseAsync(new HostPowerShellRequest(
                Command: "[Console]::Out.WriteLine('LIVE_STDOUT_ALPHA'); [Console]::Error.WriteLine('LIVE_STDERR_BETA')",
                WorkingDirectory: wsRoot,
                ExpectedEffects: "Stream both stdout and stderr lines",
                ProjectId: rootedProj.Id,
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            Require(psStreamOut.Ok &&
                    psStreamOut.Journal.ExitCode == 0 &&
                    psStreamOut.Journal.Stdout.Contains("LIVE_STDOUT_ALPHA", StringComparison.Ordinal) &&
                    psStreamOut.Journal.Stderr.Contains("LIVE_STDERR_BETA", StringComparison.Ordinal) &&
                    psStreamOut.MirroredCommandRun is { Status: WorkCommandStatus.Completed, ExecutionCount: 1 },
                $"PowerShell live run failed (status={psStreamOut.Status}, out='{psStreamOut.Journal.Stdout}', err='{psStreamOut.Journal.Stderr}').");

            Require(liveDeltas.Any(d => d.JournalId == psStreamOut.Journal.Id && d.StreamName == "stdout" && d.DeltaText.Contains("LIVE_STDOUT_ALPHA", StringComparison.Ordinal)) &&
                    liveDeltas.Any(d => d.JournalId == psStreamOut.Journal.Id && d.StreamName == "stderr" && d.DeltaText.Contains("LIVE_STDERR_BETA", StringComparison.Ordinal)),
                "HostPowerShellRunner.LiveOutputReceived did not emit live stdout and stderr deltas.");

            var snap = psRunner.GetLiveSnapshot(psStreamOut.Journal.Id);
            Require(snap is not null && snap.StdoutText.Contains("LIVE_STDOUT_ALPHA", StringComparison.Ordinal),
                "HostPowerShellRunner.GetLiveSnapshot did not return completed snapshot.");
        }
        finally
        {
            psRunner.LiveOutputReceived -= OnDelta;
        }

        // Byte-cap truncation
        var psTruncOut = await psRunner.RunOrPauseAsync(new HostPowerShellRequest(
            Command: "Write-Output ('X' * 8192)",
            WorkingDirectory: wsRoot,
            ExpectedEffects: "Emit 8 KB to test maxOutputBytes cap",
            MaxOutputBytes: 1024,
            ProjectId: rootedProj.Id,
            Policy: WorkExecutionPolicy.AutoWithinProjectScope));
        Require(psTruncOut.Ok &&
                psTruncOut.Journal.OutputTruncated &&
                Encoding.UTF8.GetByteCount(psTruncOut.Journal.Stdout) <= 1024,
            "HostPowerShellRunner did not enforce MaxOutputBytes truncation.");

        // Timeout enforcement
        var psTimeoutOut = await psRunner.RunOrPauseAsync(new HostPowerShellRequest(
            Command: "Write-Output 'BEFORE_TIMEOUT'; Start-Sleep -Seconds 20",
            WorkingDirectory: wsRoot,
            ExpectedEffects: "Verify timeout termination",
            TimeoutMs: 600,
            ProjectId: rootedProj.Id,
            Policy: WorkExecutionPolicy.AutoWithinProjectScope));
        Require(!psTimeoutOut.Ok &&
                psTimeoutOut.Status == "timed_out" &&
                psTimeoutOut.ErrorCode == "command_timed_out" &&
                (psTimeoutOut.Journal.Pid is null || !ConnectorProcessContainment.IsOsProcessAlive(psTimeoutOut.Journal.Pid.Value)),
            $"HostPowerShellRunner timeout did not terminate process cleanly (status={psTimeoutOut.Status}, err={psTimeoutOut.ErrorCode}).");

        // Child + Grandchild Process-Tree Termination on StopAsync AND M8AutomationRuntime.EmergencyStopAllAsync!
        string grandchildPidFile1 = Path.Combine(hostSandbox, "grandchild_stop_pid.txt");
        string spawnGrandchildScript1 = Path.Combine(wsRoot, "spawn_tree_1.ps1");
        await File.WriteAllTextAsync(spawnGrandchildScript1, $$"""
            $gc = Start-Process -FilePath "$PSHome\powershell.exe" -ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 60' -PassThru -WindowStyle Hidden
            [System.IO.File]::WriteAllText('{{grandchildPidFile1.Replace("'", "''")}}', $gc.Id.ToString())
            Write-Output "SPAWNED_GC=$($gc.Id)"
            Start-Sleep -Seconds 60
            """, Utf8NoBom);

        var (treePreview1, _, _) = psRunner.CreatePreview(
            scriptPath: spawnGrandchildScript1,
            workingDirectory: wsRoot,
            expectedEffects: "Spawn grandchild process tree for StopAsync verification",
            projectId: rootedProj.Id);
        var procGrant = store.RecordHostAccessGrant(new HostAccessGrantRecord(
            Id: "",
            ProjectId: rootedProj.Id,
            ThreadId: null,
            TaskId: null,
            ScopeKind: HostGrantScopeKind.Directory,
            Capability: HostCapability.PowerShell,
            Decision: WorkGrantDecision.Allow,
            ResolvedHostPath: wsRoot,
            OperationId: null,
            DestructiveConfirmed: false,
            Consumed: false,
            Revoked: false,
            Reason: "Allow PowerShell tree test",
            CreatedUtc: 0,
            UpdatedUtc: 0));

        var (_, childPid1, _) = await psRunner.StartAsync(treePreview1.Id, explicitGrantId: procGrant.Id);
        await WaitForConditionAsync(
            () => File.Exists(grandchildPidFile1) && int.TryParse(ReadSharedTextBestEffort(grandchildPidFile1).Trim(), out _),
            TimeSpan.FromSeconds(8),
            "Timed out waiting for PowerShell script 1 to spawn grandchild process.");
        int grandchildPid1 = int.Parse((await File.ReadAllTextAsync(grandchildPidFile1, Utf8NoBom)).Trim(), CultureInfo.InvariantCulture);
        Require(ConnectorProcessContainment.IsOsProcessAlive(childPid1) &&
                ConnectorProcessContainment.IsOsProcessAlive(grandchildPid1),
            "Expected both child and grandchild PowerShell PIDs to be alive before StopAsync.");

        var stopOut1 = await psRunner.StopAsync(treePreview1.Id, "user_stop");
        Require(!stopOut1.Ok && stopOut1.Status == "stopped", $"Expected stopped journal status, got '{stopOut1.Status}'.");
        await AssertPidExitedAsync(childPid1, TimeSpan.FromSeconds(5));
        await AssertPidExitedAsync(grandchildPid1, TimeSpan.FromSeconds(5));

        // Now verify M8AutomationRuntime.EmergencyStopAllAsync kills active PowerShell child + grandchild tree AND releases DesktopLock!
        string grandchildPidFile2 = Path.Combine(hostSandbox, "grandchild_emergency_pid.txt");
        string spawnGrandchildScript2 = Path.Combine(wsRoot, "spawn_tree_2.ps1");
        await File.WriteAllTextAsync(spawnGrandchildScript2, $$"""
            $gc = Start-Process -FilePath "$PSHome\powershell.exe" -ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 60' -PassThru -WindowStyle Hidden
            [System.IO.File]::WriteAllText('{{grandchildPidFile2.Replace("'", "''")}}', $gc.Id.ToString())
            Start-Sleep -Seconds 60
            """, Utf8NoBom);

        await using (var emgRuntime = new M8AutomationRuntime(store, coordinator))
        {
            using var heldLease = emgRuntime.DesktopLock.Acquire("emg-owner", projectId: rootedProj.Id);
            var (treePreview2, _, _) = emgRuntime.PowerShellRunner.CreatePreview(
                scriptPath: spawnGrandchildScript2,
                workingDirectory: wsRoot,
                expectedEffects: "Spawn grandchild tree for EmergencyStopAllAsync",
                projectId: rootedProj.Id);
            var (_, childPid2, _) = await emgRuntime.PowerShellRunner.StartAsync(treePreview2.Id, explicitGrantId: procGrant.Id);

            await WaitForConditionAsync(
                () => File.Exists(grandchildPidFile2) && int.TryParse(ReadSharedTextBestEffort(grandchildPidFile2).Trim(), out _),
                TimeSpan.FromSeconds(8),
                "Timed out waiting for PowerShell script 2 to spawn grandchild process.");
            int grandchildPid2 = int.Parse((await File.ReadAllTextAsync(grandchildPidFile2, Utf8NoBom)).Trim(), CultureInfo.InvariantCulture);

            var emgSummary = await emgRuntime.EmergencyStopAllAsync("keyboard_stop");
            Require(emgSummary.StoppedHostProcesses >= 1 &&
                    emgSummary.ReleasedDesktopLock &&
                    !emgRuntime.DesktopLock.IsHeldInProcess,
                "EmergencyStopAllAsync must terminate active PowerShell runs and force-release DesktopSessionLock.");
            await AssertPidExitedAsync(childPid2, TimeSpan.FromSeconds(5));
            await AssertPidExitedAsync(grandchildPid2, TimeSpan.FromSeconds(5));
        }
    }

    // ==================== 5. Voice Input, Chat Browser Loop & End-to-End `m8-accept` ====================

    private static async Task CheckVoiceInputChatBrowserAndEndToEndAcceptAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string hostWorkDir = Path.Combine(sandbox, "m8-accept-host");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(hostWorkDir);

        await using var voiceServer = new LoopbackVoiceTranscriptionServer();

        var secrets = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["voice-provider-ok"] = "sk-voice-loopback-secret-canary-9911",
            ["voice-provider-redir"] = "sk-voice-redirect-never-leak-7722"
        };

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        await using var coordinator = new WorkCoordinator(store);

        var okVoiceConn = chatStore.SaveConnection(new ChatConnection(
            Id: "voice-provider-ok",
            DisplayName: "Loopback Whisper",
            Model: "gpt-4o-mini-transcribe",
            Provider: "compatible",
            EndpointBaseUrl: voiceServer.BaseUrl + "/v1",
            EndpointOrigin: voiceServer.Origin));

        var redirectVoiceConn = chatStore.SaveConnection(new ChatConnection(
            Id: "voice-provider-redir",
            DisplayName: "Redirecting Whisper",
            Model: "gpt-4o-mini-transcribe",
            Provider: "compatible",
            EndpointBaseUrl: voiceServer.RedirectBaseUrl + "/v1",
            EndpointOrigin: voiceServer.Origin));

        var mockMicBackend = new ControlledVoiceCaptureBackend();
        await using (var voiceService = new VoiceDictationService(
            store: store,
            httpClient: null, // Uses OriginCredentialGuard.CreateOriginBoundHttpClient() (AllowAutoRedirect = false)
            readApiKey: k => secrets.GetValueOrDefault(k),
            captureBackend: mockMicBackend))
        {
            // 5A. Microphone Enumeration, Pre-Capture Local vs Provider Disclosure Gate & Staging Isolation
            var status0 = voiceService.GetStatus(okVoiceConn);
            Require(status0.Devices.Count >= 2 &&
                    !status0.Settings.DisclosureAcknowledgedLocal &&
                    !status0.Settings.DisclosureAcknowledgedProvider &&
                    status0.ProviderDisclosureSummary.Contains("Loopback Whisper", StringComparison.Ordinal),
                "Initial VoiceDictationService status mismatch.");

            // Unacknowledged Local -> voice_disclosure_required BEFORE capture!
            await ExpectWorkspaceErrorAsync(
                () => voiceService.DictateAsync(modeOverride: VoiceTranscriptionMode.Local, acknowledgeDisclosure: false),
                "voice_disclosure_required",
                "Local dictation without disclosure acknowledgement must fail with voice_disclosure_required.");
            Require(mockMicBackend.CaptureCallCount == 0,
                "VoiceDictationService must block BEFORE capturing microphone audio when disclosure is unacknowledged.");

            // Unacknowledged Provider -> voice_disclosure_required naming provider connection
            await ExpectWorkspaceErrorAsync(
                () => voiceService.DictateAsync(
                    modeOverride: VoiceTranscriptionMode.Provider,
                    providerConnection: okVoiceConn,
                    acknowledgeDisclosure: false),
                "voice_disclosure_required",
                "Provider dictation without disclosure acknowledgement must fail with voice_disclosure_required.");
            Require(mockMicBackend.CaptureCallCount == 0, "No audio capture permitted before provider disclosure.");

            // Local 16 kHz mono WAV capture + WindowsLocalSpeechTranscriptionBackend (stages strictly in <profileDir>/host-staging/)
            _ = voiceService.Configure(selectedDeviceId: "usb-mic-1", mode: VoiceTranscriptionMode.Local);
            mockMicBackend.NextWavPayload = VoiceWavCodec.CreateSyntheticSpeechFixtureWav(
                embeddedTranscriptHint: "Open workspace dashboard and verify checkout form",
                durationMs: 300,
                sampleRate: 16_000);

            var localDictation = await voiceService.DictateAsync(
                modeOverride: VoiceTranscriptionMode.Local,
                acknowledgeDisclosure: true,
                timeoutMsOverride: 15_000);
            Require(localDictation.Mode == "local" &&
                    localDictation.DeviceId == "usb-mic-1" &&
                    localDictation.DeviceName == "USB Studio Condenser" &&
                    !string.IsNullOrWhiteSpace(localDictation.TranscriptText) &&
                    store.GetVoiceInputSettings().DisclosureAcknowledgedLocal,
                $"Local WAV dictation failed: transcript='{localDictation.TranscriptText}'.");

            // Verify zero leftover voice_*.wav files in store.HostStagingDirectory
            if (Directory.Exists(store.HostStagingDirectory))
            {
                Require(!Directory.EnumerateFiles(store.HostStagingDirectory, "voice_*.wav").Any(),
                    "WindowsLocalSpeechTranscriptionBackend must clean up staged WAV files in finally.");
            }

            // Provider HTTP 16 kHz mono WAV upload + OriginCredentialGuard cross-origin 302 redirect refusal (origin_mismatch)
            var providerDictation = await voiceService.DictateAsync(
                modeOverride: VoiceTranscriptionMode.Provider,
                providerConnection: okVoiceConn,
                acknowledgeDisclosure: true);
            Require(providerDictation.Mode == "provider" &&
                    providerDictation.TranscriptText == "Loopback provider transcribed prompt" &&
                    voiceServer.LastUploadedWavBytes.Length >= 44 &&
                    voiceServer.LastAuthHeader == "Bearer sk-voice-loopback-secret-canary-9911" &&
                    store.GetVoiceInputSettings().DisclosureAcknowledgedProvider,
                "Provider HTTP multipart WAV transcription failed.");

            await ExpectWorkspaceErrorAsync(
                () => voiceService.DictateAsync(
                    modeOverride: VoiceTranscriptionMode.Provider,
                    providerConnection: redirectVoiceConn,
                    acknowledgeDisclosure: true),
                "origin_mismatch",
                "Cross-origin 302 redirect during provider voice transcription must fail with origin_mismatch.");
            Require(!voiceServer.CrossOriginTargetHit,
                "OriginCredentialGuard must block redirect before following or leaking Authorization header to evil target.");

            // Private thread blocks provider voice upload with private_thread_isolated
            var rootlessVoiceProj = store.CreateProject("Voice Private Check", rootPath: null);
            var privThread = chatStore.CreateThread();
            _ = store.BindThread(privThread.Id, rootlessVoiceProj.Id, isPrivate: true);
            await ExpectWorkspaceErrorAsync(
                () => voiceService.DictateAsync(
                    modeOverride: VoiceTranscriptionMode.Provider,
                    providerConnection: okVoiceConn,
                    threadId: privThread.Id),
                "private_thread_isolated",
                "Private thread must block provider voice upload with private_thread_isolated.");

            // Clean recovery from microphone_permission_denied, microphone_device_lost, and voice_transcription_timeout
            string savedDraftBeforeFaults = "Existing composer draft must stay intact.";
            chatStore.SaveDraft(privThread.Id, savedDraftBeforeFaults);

            mockMicBackend.NextException = new WorkspaceValidationException("microphone_permission_denied", "Denied in privacy settings.");
            await ExpectWorkspaceErrorAsync(
                () => voiceService.DictateAsync(modeOverride: VoiceTranscriptionMode.Local),
                "microphone_permission_denied",
                "Expected microphone_permission_denied.");

            mockMicBackend.NextException = new WorkspaceValidationException("microphone_device_lost", "USB mic unplugged mid-capture.");
            await ExpectWorkspaceErrorAsync(
                () => voiceService.DictateAsync(modeOverride: VoiceTranscriptionMode.Local),
                "microphone_device_lost",
                "Expected microphone_device_lost.");

            mockMicBackend.NextException = null;
            await ExpectWorkspaceErrorAsync(
                () => voiceService.DictateAsync(modeOverride: VoiceTranscriptionMode.Local, simulatedFault: "timeout"),
                "voice_transcription_timeout",
                "Expected voice_transcription_timeout.");

            Require(!voiceService.IsRecording &&
                    chatStore.ListThreads().Single(t => t.Id == privThread.Id).Draft == savedDraftBeforeFaults,
                "VoiceDictationService must reset IsRecording==false and preserve composer draft across faults.");

            var recoveredDictation = await voiceService.DictateAsync(
                modeOverride: VoiceTranscriptionMode.Local,
                simulatedTranscript: "Recovered cleanly after microphone fault");
            Require(recoveredDictation.TranscriptText == "Recovered cleanly after microphone fault",
                "VoiceDictationService did not recover cleanly after faults.");
        }

        // 5B. ChatArtifactCoordinator `EnableAutomationTools`: false vs true vs Private Thread Isolation
        var chatProj = store.CreateProject("Chat Browser Project", rootPath: null);
        var chatPubThread = chatStore.CreateThread();
        _ = store.BindThread(chatPubThread.Id, chatProj.Id, isPrivate: false);
        var chatPrivThread = chatStore.CreateThread();
        _ = store.BindThread(chatPrivThread.Id, chatProj.Id, isPrivate: true);
        var chatConn = chatStore.SaveConnection(new ChatConnection("chat-oai", "Chat OpenAI", "gpt-4.1", Provider: "openai"));

        await using (var sharedRuntime = new M8AutomationRuntime(store, coordinator))
        await using (var chatCoord = new ChatArtifactCoordinator(
            workspaceStore: store,
            chatStore: chatStore,
            automationRuntime: sharedRuntime,
            ownsAutomationRuntime: false))
        {
            // (1) EnableAutomationTools: false (default) omits all M8 tools and rejects hallucinated browser_session
            var disabledProvider = new RecordingWorkModelProvider(
            [
                new ChatToolCall("c_dis_1", M8ToolCatalog.BrowserSession, """{"action":"launch","useLoopbackFixture":true}""")
            ]);
            _ = await chatCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: chatPubThread.Id,
                Prompt: "Default chat without automation tools",
                Connection: chatConn,
                ProjectId: chatProj.Id,
                ModelProviderOverride: disabledProvider,
                EnableAutomationTools: false));
            Require(!disabledProvider.AdvertisedToolNames.Any(M8ToolCatalog.IsM8Tool),
                "ChatArtifactCoordinator with EnableAutomationTools=false must omit all M8 tools.");
            Require(disabledProvider.ObservedToolMessages.Single().IsError &&
                    disabledProvider.ObservedToolMessages[0].Content.Contains("tool_not_permitted_in_chat", StringComparison.Ordinal),
                "Hallucinated browser tool when EnableAutomationTools=false must fail with tool_not_permitted_in_chat.");

            // (2) EnableAutomationTools: true on non-private thread advertises the 8 browser_* tools (and NO host/UIA/PowerShell tools!)
            var enabledProvider = new RecordingWorkModelProvider(
            [
                new ChatToolCall("c_en_1", M8ToolCatalog.BrowserSession, """{"action":"launch","profileName":"chat-loop","useLoopbackFixture":true}"""),
                new ChatToolCall("c_en_2", M8ToolCatalog.BrowserNavigate, """{"url":"/workspace-dashboard"}"""),
                new ChatToolCall("c_en_3", M8ToolCatalog.BrowserInspect, """{"captureScreenshot":true}"""),
                new ChatToolCall("c_en_ps", M8ToolCatalog.RunPowerShell, """{"command":"Write-Output 'NO'","expectedEffects":"Blocked in chat"}""")
            ]);
            var enabledChatRes = await chatCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: chatPubThread.Id,
                Prompt: "Inspect dashboard in Chat mode",
                Connection: chatConn,
                ProjectId: chatProj.Id,
                ModelProviderOverride: enabledProvider,
                EnableAutomationTools: true));
            Require(enabledChatRes.ToolCallsExecuted.Count >= 3, "Expected browser_* tool calls to execute in Chat mode.");
            Require(M8ToolCatalog.GetBrowserToolDefinitions().All(d => enabledProvider.AdvertisedToolNames.Contains(d.Name, StringComparer.Ordinal)) &&
                    !enabledProvider.AdvertisedToolNames.Contains(M8ToolCatalog.HostFile, StringComparer.Ordinal) &&
                    !enabledProvider.AdvertisedToolNames.Contains(M8ToolCatalog.RunPowerShell, StringComparer.Ordinal) &&
                    !enabledProvider.AdvertisedToolNames.Contains(M8ToolCatalog.ComputerUse, StringComparer.Ordinal),
                "ChatArtifactCoordinator with EnableAutomationTools=true must advertise ONLY the 8 browser_* M8 tools.");
            Require(enabledProvider.ObservedToolMessages.Any(m => m.ToolName == M8ToolCatalog.BrowserInspect && !m.IsError && m.Content.Contains("Kittex Workspace Dashboard", StringComparison.Ordinal)) &&
                    enabledProvider.ObservedToolMessages.Any(m => m.ToolName == M8ToolCatalog.RunPowerShell && m.IsError && m.Content.Contains("tool_not_permitted_in_chat", StringComparison.Ordinal)),
                "Chat mode must execute browser_inspect while blocking non-browser M8 tools with tool_not_permitted_in_chat.");

            // (3) Private thread with EnableAutomationTools: true STILL omits all M8 tools and rejects hallucinated browser_inspect with private_thread_isolated
            var privBrowserProvider = new RecordingWorkModelProvider(
            [
                new ChatToolCall("c_priv_1", M8ToolCatalog.BrowserInspect, """{"captureScreenshot":false}""")
            ]);
            _ = await chatCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: chatPrivThread.Id,
                Prompt: "Private thread browser attempt",
                Connection: chatConn,
                ProjectId: chatProj.Id,
                ModelProviderOverride: privBrowserProvider,
                EnableAutomationTools: true));
            Require(!privBrowserProvider.AdvertisedToolNames.Any(M8ToolCatalog.IsM8Tool) &&
                    privBrowserProvider.ObservedToolMessages.Single().IsError &&
                    privBrowserProvider.ObservedToolMessages[0].Content.Contains("private_thread_isolated", StringComparison.Ordinal),
                "Private Chat thread must omit all M8 tools and reject browser calls with private_thread_isolated.");
        }

        // 5C. Full Milestone 8 End-to-End Acceptance Scenario (`m8-accept`)
        // Exercises:
        //  1. Voice dictation into editable composer draft + user transcript edit (never auto-sent!)
        //  2. Offline `Provider == "local"` (`ScriptedWorkAgent`) on a rootless project AND scripted `IWorkModelProvider`
        //  3. Browser tab launch, navigation, manual takeover & resume, consequential submission denial + approval
        //  4. Live Windows UIA + Computer Use on our Win32 test window under per-app permission prompt
        //  5. Host file write, read, and binary execute (`hostname.exe`) with destructive confirmation stop
        //  6. Windows PowerShell execution with approval & live output
        //  7. Approval denial (`permission_denied`) and Emergency Keyboard Stop (`EmergencyStopAllAsync`)
        var acceptProj = store.CreateProject("M8 End-to-End Acceptance Project", rootPath: null);
        var acceptThread = chatStore.CreateThread();
        _ = store.BindThread(acceptThread.Id, acceptProj.Id, isPrivate: false);
        var localConn = new ChatConnection("accept-local", "Local Offline Agent", "scripted-work", Provider: "local");

        using var acceptOverlay = new RecordingActiveControlIndicator();
        Win32TestTargetWindow? acceptWin = OperatingSystem.IsWindows()
            ? Win32TestTargetWindow.Create("Kittex m8-accept Target App")
            : null;

        try
        {
            await using var acceptRuntime = new M8AutomationRuntime(
                store: store,
                coordinator: coordinator,
                indicator: acceptOverlay,
                voiceCaptureBackend: mockMicBackend);

            if (acceptWin is not null)
            {
                acceptRuntime.ComputerUse.RegisterAllowedSelfTestWindow(acceptWin.Hwnd);
            }

            // Step 1: Dictate prompt via VoiceDictationService -> save into editable composer draft -> user edits transcript before sending!
            string acceptHostFile = Path.Combine(hostWorkDir, "m8_accept_report.txt");
            string hwndHex = acceptWin is not null ? $"0x{(ulong)(long)acceptWin.Hwnd:X}" : "";

            mockMicBackend.NextWavPayload = VoiceWavCodec.CreateSyntheticSpeechFixtureWav(
                embeddedTranscriptHint: $"Run m8-accept workflow with loopback browser checkout, host file {acceptHostFile}, and PowerShell",
                durationMs: 280);
            var dictated = await acceptRuntime.VoiceInput.DictateAsync(
                modeOverride: VoiceTranscriptionMode.Local,
                acknowledgeDisclosure: true);
            Require(!string.IsNullOrWhiteSpace(dictated.TranscriptText), "m8-accept voice dictation returned empty transcript.");
            Require(chatStore.GetTurns(acceptThread.Id).Count == 0,
                "Voice dictation must NEVER auto-send a chat/work turn before user review.");

            chatStore.SaveDraft(acceptThread.Id, dictated.TranscriptText);
            string editedPrompt = acceptWin is not null
                ? $"{dictated.TranscriptText} and desktop window {hwndHex} invoke read write execute"
                : $"{dictated.TranscriptText} read write execute";
            chatStore.SaveDraft(acceptThread.Id, editedPrompt);
            Require(chatStore.ListThreads().Single(t => t.Id == acceptThread.Id).Draft == editedPrompt,
                "Editable composer transcript draft did not save user edits.");

            // Step 2: Run full m8-accept workflow through WorkAgentRunner (Provider == "local" -> ScriptedWorkAgent on rootless project!)
            await using var runner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                coordinator: coordinator,
                automationRuntime: acceptRuntime,
                ownsAutomationRuntime: false);

            var runStep = await runner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: acceptProj.Id,
                ThreadId: acceptThread.Id,
                Connection: localConn,
                Prompt: editedPrompt,
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands));

            // Walk approval stops interactively, exercising manual browser takeover/resume AND approval denial on one step!
            bool exercisedManualTakeover = false;
            bool exercisedDenial = false;
            int safetyLoops = 0;

            while (runStep.TaskStatus == WorkTaskStatus.AwaitingApproval && safetyLoops++ < 16)
            {
                Require(runStep.PendingApprovals.Count >= 1, "Expected pending approval while task is AwaitingApproval.");
                var pending = runStep.PendingApprovals[0];
                string kind = WorkAgentRunner.FormatCliApprovalKind(pending);

                if (kind == "browser_submit" && !exercisedManualTakeover)
                {
                    // Exercise manual takeover & resume on the active browser session, then DENY the consequential submission!
                    var activeSess = store.ListBrowserSessions(acceptProj.Id).First();
                    var tookOver = await acceptRuntime.BrowserSessions.TakeOverAsync(activeSess.Id, "User inspecting checkout before deciding");
                    Require(tookOver.Status == BrowserSessionStatus.TakeoverActive, "Expected TakeoverActive during m8-accept.");
                    var resumedSess = await acceptRuntime.BrowserSessions.ResumeAsync(activeSess.Id);
                    Require(resumedSess.Status == BrowserSessionStatus.Connected, "Expected Connected after ResumeAsync.");
                    exercisedManualTakeover = true;

                    _ = runner.ResolveApprovalWithGrant(acceptProj.Id, pending.Id, "deny");
                    exercisedDenial = true;
                }
                else if (kind == "computer_use")
                {
                    _ = runner.ResolveApprovalWithGrant(acceptProj.Id, pending.Id, "allow_window");
                }
                else if (kind == "host_file")
                {
                    _ = runner.ResolveApprovalWithGrant(acceptProj.Id, pending.Id, "allow_directory");
                }
                else if (kind == "host_destructive")
                {
                    _ = runner.ResolveApprovalWithGrant(acceptProj.Id, pending.Id, "confirm_destructive");
                }
                else
                {
                    _ = runner.ResolveApprovalWithGrant(acceptProj.Id, pending.Id, "allow_once");
                }

                runStep = await runner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: acceptProj.Id,
                    TaskId: runStep.TaskId,
                    ThreadId: acceptThread.Id,
                    Connection: localConn,
                    Resume: true));
            }

            Require(runStep.TaskStatus == WorkTaskStatus.Completed,
                $"Expected m8-accept local WorkAgentRunner workflow to complete, got {runStep.TaskStatus} (loops={safetyLoops}).");
            Require(exercisedManualTakeover && exercisedDenial,
                "m8-accept workflow must exercise both manual browser takeover/resume and approval denial.");
            Require(File.Exists(acceptHostFile),
                $"m8-accept workflow did not write host file '{acceptHostFile}'.");

            var journals = store.ListHostActionJournal(acceptProj.Id, runStep.TaskId);
            Require(journals.Any(j => j.Category == "host_file" && j.ActionKind == "write" && j.Status == "completed") &&
                    journals.Any(j => j.Category == "host_file" && j.ActionKind == "read" && j.Status == "completed") &&
                    journals.Any(j => j.Category == "host_file" && j.ActionKind == "execute" && j.Status == "completed" && j.ExitCode == 0) &&
                    journals.Any(j => j.Category == "powershell" && j.Status == "completed" && j.Stdout.Contains("KITTEX_M8_POWERSHELL_OK", StringComparison.Ordinal)),
                "m8-accept host_action_journal must record completed host write, read, execute, and PowerShell steps.");

            if (acceptWin is not null)
            {
                var cuTraces = store.ListComputerUseTraces(acceptProj.Id, runStep.TaskId);
                Require(cuTraces.Any(t => t.ActionKind == "uia_inspect" && t.Status == "completed") &&
                        cuTraces.Any(t => t.ActionKind.StartsWith("uia_", StringComparison.Ordinal) && t.Status == "completed") &&
                        cuTraces.Any(t => t.ActionKind == "move" && t.Status == "completed"),
                    "m8-accept computer_use_traces must record completed UIA inspection, UIA action, and Computer Use move on target window.");
            }

            // Step 3: Also verify scripted tool-calling `IWorkModelProvider` through `WorkAgentRunner` + Emergency Keyboard Stop!
            var scriptedToolProvider = new RecordingWorkModelProvider(
            [
                new ChatToolCall("m8_tc_1", M8ToolCatalog.HostFile, JsonSerializer.Serialize(new
                {
                    action = "read",
                    path = acceptHostFile
                })),
                new ChatToolCall("m8_tc_2", M8ToolCatalog.RunPowerShell, JsonSerializer.Serialize(new
                {
                    command = "Write-Output 'MODEL_TOOL_PS_OK'",
                    workingDirectory = hostWorkDir,
                    expectedEffects = "Verify model-callable run_powershell tool in WorkAgentRunner"
                }))
            ]);

            _ = store.RecordHostAccessGrant(new HostAccessGrantRecord(
                Id: "",
                ProjectId: acceptProj.Id,
                ThreadId: null,
                TaskId: null,
                ScopeKind: HostGrantScopeKind.Directory,
                Capability: HostCapability.PowerShell,
                Decision: WorkGrantDecision.Allow,
                ResolvedHostPath: hostWorkDir,
                OperationId: null,
                DestructiveConfirmed: false,
                Consumed: false,
                Revoked: false,
                Reason: "Allow model PowerShell in hostWorkDir",
                CreatedUtc: 0,
                UpdatedUtc: 0));

            await using (var modelRunner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                coordinator: coordinator,
                providerFactory: _ => scriptedToolProvider,
                automationRuntime: acceptRuntime,
                ownsAutomationRuntime: false))
            {
                var modelRes = await modelRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: acceptProj.Id,
                    ThreadId: acceptThread.Id,
                    Connection: chatConn,
                    Prompt: "Read the generated report and run PowerShell check",
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope));
                Require(modelRes.TaskStatus == WorkTaskStatus.Completed &&
                        scriptedToolProvider.ObservedToolMessages.Count == 2 &&
                        scriptedToolProvider.ObservedToolMessages.All(m => !m.IsError) &&
                        scriptedToolProvider.ObservedToolMessages[1].Content.Contains("MODEL_TOOL_PS_OK", StringComparison.Ordinal),
                    "Scripted IWorkModelProvider M8 tool-call loop failed.");
            }

            // Exercise global Emergency Keyboard Stop across active browser + PowerShell + DesktopSessionLock
            var (bgPreview, _, _) = acceptRuntime.PowerShellRunner.CreatePreview(
                command: "Start-Sleep -Seconds 30",
                workingDirectory: hostWorkDir,
                expectedEffects: "Background command stopped by emergency keyboard stop",
                projectId: acceptProj.Id);
            var (_, bgPid, _) = await acceptRuntime.PowerShellRunner.StartAsync(bgPreview.Id);
            using var finalLease = acceptRuntime.DesktopLock.Acquire("accept-stop-owner", projectId: acceptProj.Id);

            var stopRes = await acceptRuntime.EmergencyStopAllAsync("keyboard_stop");
            Require(stopRes.StoppedBrowserSessions >= 1 &&
                    stopRes.StoppedHostProcesses >= 1 &&
                    stopRes.ReleasedDesktopLock &&
                    !acceptRuntime.DesktopLock.IsHeldInProcess &&
                    acceptRuntime.PowerShellRunner.ActiveProcessCount == 0 &&
                    acceptRuntime.HostFiles.ActiveProcessCount == 0 &&
                    !acceptRuntime.VoiceInput.IsRecording &&
                    store.ListBrowserSessions(acceptProj.Id).All(static s => s.Status is BrowserSessionStatus.Stopped or BrowserSessionStatus.Disconnected),
                "EmergencyStopAllAsync at end of m8-accept must stop all active browser input, host processes, and desktop lock cleanly.");
            await AssertPidExitedAsync(bgPid, TimeSpan.FromSeconds(5));
        }
        finally
        {
            acceptWin?.Dispose();
        }
    }

    // ==================== In-Process Win32 Test Target Window (Zero Out-of-Tree Binaries) ====================

    private sealed class Win32TestTargetWindow : IDisposable
    {
        private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WS_CHILD = 0x40000000;
        private const uint WS_TABSTOP = 0x00010000;
        private const uint WS_BORDER = 0x00800000;
        private const uint BS_PUSHBUTTON = 0x00000000;
        private const uint BS_AUTOCHECKBOX = 0x00000003;
        private const uint ES_AUTOHSCROLL = 0x0080;
        private const uint ES_PASSWORD = 0x0020;

        private const uint WM_DESTROY = 0x0002;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_COMMAND = 0x0111;
        private const uint BM_GETCHECK = 0x00F0;
        private const int BST_CHECKED = 1;
        private const int SW_SHOWNOACTIVATE = 4;

        private const int IdButton = 101;
        private const int IdEdit = 102;
        private const int IdCheckbox = 103;
        private const int IdPassword = 104;

        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
        private delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEXW
        {
            public uint cbSize;
            public uint style;
            public nint lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public nint hInstance;
            public nint hIcon;
            public nint hCursor;
            public nint hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public nint hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public nint hwnd;
            public uint message;
            public nuint wParam;
            public nint lParam;
            public uint time;
            public POINT pt;
        }

        private readonly Thread _pumpThread;
        private readonly ManualResetEventSlim _ready = new(false);
        private WndProcDelegate? _wndProcKeepAlive;
        private Exception? _CreationError;
        private nint _hwnd;
        private nint _editHwnd;
        private nint _checkboxHwnd;
        private nint _passwordHwnd;
        private int _invokeClicks;
        private int _disposed;

        [SupportedOSPlatform("windows")]
        private Win32TestTargetWindow(string title)
        {
            _pumpThread = new Thread(() => RunMessagePump(title))
            {
                Name = "Kittex-M8-Win32TestWindow",
                IsBackground = true
            };
            _pumpThread.SetApartmentState(ApartmentState.STA);
            _pumpThread.Start();

            if (!_ready.Wait(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Timed out creating Win32 test target window.");
            if (_CreationError is not null)
                throw new InvalidOperationException("Failed to create Win32 test target window.", _CreationError);
        }

        [SupportedOSPlatform("windows")]
        public static Win32TestTargetWindow Create(string title) => new(title);

        public nint Hwnd => Volatile.Read(ref _hwnd);

        public int InvokeClickCount => Volatile.Read(ref _invokeClicks);

        public string ReadEditText() => ReadWindowText(_editHwnd);

        public string ReadPasswordText() => ReadWindowText(_passwordHwnd);

        public bool IsCheckboxChecked() =>
            _checkboxHwnd != 0 && (int)SendMessageW(_checkboxHwnd, BM_GETCHECK, 0, 0) == BST_CHECKED;

        public void BringToForegroundBestEffort()
        {
            if (_hwnd != 0)
            {
                const uint SWP_NOSIZE = 0x0001;
                const uint SWP_NOMOVE = 0x0002;
                const uint SWP_SHOWWINDOW = 0x0040;
                _ = SetWindowPos(_hwnd, (nint)(-1), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                _ = SetWindowPos(_hwnd, (nint)(-2), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                _ = BringWindowToTop(_hwnd);
                _ = SetForegroundWindow(_hwnd);
            }
        }

        public void MoveByOffset(int dx, int dy)
        {
            if (_hwnd != 0 && GetWindowRect(_hwnd, out RECT rect))
            {
                const uint SWP_NOSIZE = 0x0001;
                const uint SWP_NOZORDER = 0x0004;
                const uint SWP_NOACTIVATE = 0x0010;
                _ = SetWindowPos(_hwnd, 0, rect.Left + dx, rect.Top + dy, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            nint h = Interlocked.Exchange(ref _hwnd, 0);
            if (h != 0)
            {
                _ = PostMessageW(h, WM_CLOSE, 0, 0);
            }

            if (_pumpThread.IsAlive)
            {
                _ = _pumpThread.Join(millisecondsTimeout: 2000);
            }

            _ready.Dispose();
        }

        [SupportedOSPlatform("windows")]
        private void RunMessagePump(string title)
        {
            string className = "KittexM8TestWnd_" + Guid.NewGuid().ToString("N")[..12];
            nint hInst = GetModuleHandleW(null);
            _wndProcKeepAlive = WndProc;

            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive),
                hInstance = hInst,
                hbrBackground = (nint)6, // COLOR_WINDOW + 1
                lpszClassName = className
            };

            ushort atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                _CreationError = new InvalidOperationException($"RegisterClassExW failed ({Marshal.GetLastWin32Error()}).");
                _ready.Set();
                return;
            }

            try
            {
                nint mainHwnd = CreateWindowExW(
                    0,
                    className,
                    title,
                    WS_OVERLAPPEDWINDOW,
                    120,
                    120,
                    420,
                    300,
                    0,
                    0,
                    hInst,
                    0);
                if (mainHwnd == 0)
                {
                    _CreationError = new InvalidOperationException($"CreateWindowExW failed ({Marshal.GetLastWin32Error()}).");
                    _ready.Set();
                    return;
                }

                _ = CreateWindowExW(
                    0, "BUTTON", "Run Action",
                    WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_PUSHBUTTON,
                    20, 20, 140, 32, mainHwnd, (nint)IdButton, hInst, 0);

                _editHwnd = CreateWindowExW(
                    0, "EDIT", "",
                    WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_BORDER | ES_AUTOHSCROLL,
                    20, 68, 240, 28, mainHwnd, (nint)IdEdit, hInst, 0);

                _checkboxHwnd = CreateWindowExW(
                    0, "BUTTON", "Enable Audit",
                    WS_CHILD | WS_VISIBLE | WS_TABSTOP | BS_AUTOCHECKBOX,
                    20, 112, 180, 28, mainHwnd, (nint)IdCheckbox, hInst, 0);

                _passwordHwnd = CreateWindowExW(
                    0, "EDIT", "",
                    WS_CHILD | WS_VISIBLE | WS_TABSTOP | WS_BORDER | ES_AUTOHSCROLL | ES_PASSWORD,
                    20, 156, 240, 28, mainHwnd, (nint)IdPassword, hInst, 0);

                _ = ShowWindow(mainHwnd, SW_SHOWNOACTIVATE);
                _ = UpdateWindow(mainHwnd);
                Volatile.Write(ref _hwnd, mainHwnd);
                _ready.Set();

                while (GetMessageW(out MSG msg, 0, 0, 0) > 0)
                {
                    _ = TranslateMessage(ref msg);
                    _ = DispatchMessageW(ref msg);
                }
            }
            catch (Exception ex)
            {
                _CreationError = ex;
                _ready.Set();
            }
            finally
            {
                _ = UnregisterClassW(className, hInst);
            }
        }

        private nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
        {
            if (msg == WM_COMMAND)
            {
                int ctrlId = (int)(wParam & 0xFFFF);
                int notifyCode = (int)((wParam >> 16) & 0xFFFF);
                if (ctrlId == IdButton && notifyCode == 0) // BN_CLICKED
                {
                    Interlocked.Increment(ref _invokeClicks);
                    return 0;
                }
            }
            else if (msg == WM_CLOSE)
            {
                _ = DestroyWindow(hWnd);
                return 0;
            }
            else if (msg == WM_DESTROY)
            {
                PostQuitMessage(0);
                return 0;
            }

            return DefWindowProcW(hWnd, msg, wParam, lParam);
        }

        private static string ReadWindowText(nint hwnd)
        {
            if (hwnd == 0)
                return "";

            int len = GetWindowTextLengthW(hwnd);
            if (len <= 0)
                return "";

            var buf = new char[len + 2];
            int copied = GetWindowTextW(hwnd, buf, buf.Length);
            return copied > 0 ? new string(buf, 0, copied) : "";
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint GetModuleHandleW(string? lpModuleName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern nint CreateWindowExW(
            uint dwExStyle,
            string lpClassName,
            string lpWindowName,
            uint dwStyle,
            int x,
            int y,
            int nWidth,
            int nHeight,
            nint hWndParent,
            nint hMenu,
            nint hInstance,
            nint lpParam);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(nint hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool UpdateWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern nint DispatchMessageW(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int nExitCode);

        [DllImport("user32.dll")]
        private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern nint SendMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLengthW(nint hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextW(nint hWnd, [Out] char[] lpString, int nMaxCount);

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(nint hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    }

    // ==================== Controlled Drivers & Loopback Servers ====================

    private sealed class RecordingActiveControlIndicator : IActiveControlIndicator
    {
        private readonly object _gate = new();
        private bool _visible;
        private string _label = "";
        private int _showCount;
        private int _hideCount;

        public bool IsVisible
        {
            get { lock (_gate) return _visible; }
        }

        public string ActiveLabel
        {
            get { lock (_gate) return _label; }
        }

        public int ShowCount => Volatile.Read(ref _showCount);

        public int HideCount => Volatile.Read(ref _hideCount);

        public void ResetCounts()
        {
            Interlocked.Exchange(ref _showCount, 0);
            Interlocked.Exchange(ref _hideCount, 0);
        }

        public void ShowForBounds(int physicalLeft, int physicalTop, int physicalWidth, int physicalHeight, string statusLabel)
        {
            lock (_gate)
            {
                _visible = true;
                _label = statusLabel ?? "";
            }
            Interlocked.Increment(ref _showCount);
        }

        public void Hide()
        {
            lock (_gate)
            {
                _visible = false;
                _label = "";
            }
            Interlocked.Increment(ref _hideCount);
        }

        public void Dispose() => Hide();
    }

    // ==================== 6. Session/Window Dedup, Smart Task Grants & Takeover Foregrounding (m8-session-grant-dedup, m8-takeover-clarity) ====================

    private static async Task CheckM8SessionReuseWindowDedupTaskGrantsAndTakeoverFocusAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string hostStageDir = Path.Combine(sandbox, "host-stage");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(hostStageDir);

        // 6A. Verify idempotent SQLite CHECK constraint upgrade on legacy v3 computer_use_grants & host_access_grants lacking 'task'
        string legacyM8Profile = Path.Combine(sandbox, "legacy-v3-m8-grants");
        Directory.CreateDirectory(legacyM8Profile);
        using (var seedStore = new WorkspaceStore(legacyM8Profile))
        {
            _ = seedStore.CreateProject("Legacy M8 Seed", rootPath: null, id: "proj-m8-legacy");
        }
        using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(legacyM8Profile, "workspace.db"),
            Pooling = false
        }.ToString()))
        {
            rawConn.Open();
            using var cmd = rawConn.CreateCommand();
            cmd.CommandText = """
                DROP TABLE computer_use_grants;
                CREATE TABLE computer_use_grants (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                    thread_id TEXT,
                    task_id TEXT,
                    scope_kind TEXT NOT NULL CHECK(scope_kind IN ('once', 'app_window', 'process_executable', 'full_desktop')),
                    decision TEXT NOT NULL CHECK(decision IN ('allow', 'deny')),
                    process_name TEXT NOT NULL DEFAULT '',
                    executable_path TEXT NOT NULL DEFAULT '',
                    window_title_pattern TEXT NOT NULL DEFAULT '',
                    hwnd_hex TEXT NOT NULL DEFAULT '',
                    operation_id TEXT,
                    consumed INTEGER NOT NULL DEFAULT 0,
                    revoked INTEGER NOT NULL DEFAULT 0,
                    reason TEXT NOT NULL DEFAULT '',
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );
                INSERT INTO computer_use_grants VALUES ('cug-old-1', 'proj-m8-legacy', NULL, NULL, 'app_window', 'allow', 'notepad', '', 'Untitled', '0x111', NULL, 0, 0, 'legacy', 100, 100);

                DROP TABLE host_access_grants;
                CREATE TABLE host_access_grants (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                    thread_id TEXT,
                    task_id TEXT,
                    scope_kind TEXT NOT NULL CHECK(scope_kind IN ('once', 'directory', 'elevated_full_access')),
                    capability TEXT NOT NULL CHECK(capability IN ('read', 'write', 'organize', 'delete', 'execute', 'powershell')),
                    decision TEXT NOT NULL CHECK(decision IN ('allow', 'deny')),
                    resolved_host_path TEXT NOT NULL,
                    operation_id TEXT,
                    destructive_confirmed INTEGER NOT NULL DEFAULT 0,
                    consumed INTEGER NOT NULL DEFAULT 0,
                    revoked INTEGER NOT NULL DEFAULT 0,
                    reason TEXT NOT NULL DEFAULT '',
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );
                INSERT INTO host_access_grants VALUES ('hag-old-1', 'proj-m8-legacy', NULL, NULL, 'directory', 'read', 'allow', 'C:\Temp', NULL, 0, 0, 0, 'legacy', 100, 100);
                """;
            cmd.ExecuteNonQuery();
        }
        using (var reopenedM8 = new WorkspaceStore(legacyM8Profile))
        {
            Require(reopenedM8.ListComputerUseGrants("proj-m8-legacy").Any(static g => g.Id == "cug-old-1") &&
                    reopenedM8.ListHostAccessGrants("proj-m8-legacy").Any(static g => g.Id == "hag-old-1"),
                "Idempotent M8 grant table upgrade lost existing grant rows.");
            var legTask = reopenedM8.CreateWorkTask("proj-m8-legacy", null, "Legacy M8 Task");
            long nowTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var cuTaskGrant = reopenedM8.RecordComputerUseGrant(new ComputerUseGrantRecord(
                "cug-task-1", "proj-m8-legacy", null, legTask.Id, ComputerUseGrantScopeKind.Task,
                ComputerUseGrantDecision.Allow, "notepad", "", "", "0x111", null, false, false, "task scope", nowTs, nowTs));
            var hostTaskGrant = reopenedM8.RecordHostAccessGrant(new HostAccessGrantRecord(
                "hag-task-1", "proj-m8-legacy", null, legTask.Id, HostGrantScopeKind.Task,
                HostCapability.Write, WorkGrantDecision.Allow, hostStageDir, null, DestructiveConfirmed: true, false, false, "task scope", nowTs, nowTs));
            Require(cuTaskGrant.ScopeKind == ComputerUseGrantScopeKind.Task &&
                    hostTaskGrant.ScopeKind == HostGrantScopeKind.Task &&
                    !hostTaskGrant.DestructiveConfirmed,
                "Upgraded M8 grant tables rejected 'task' scope_kind or failed to strip DestructiveConfirmed on task grant.");
        }
        VerifySqliteUserVersion(Path.Combine(legacyM8Profile, "workspace.db"), expectedVersion: 3);

        // 6B. Browser Session Reuse (forceNewSession / forceNew) + Takeover Clarity & FocusBrowserWindowAsync
        var allM8Defs = M8ToolCatalog.GetAllWorkAutomationToolDefinitions();
        foreach (string dedupToolName in new[] { M8ToolCatalog.BrowserSession, M8ToolCatalog.HostFile, M8ToolCatalog.RunPowerShell })
        {
            var toolDef = allM8Defs.First(d => d.Name == dedupToolName);
            Require(JsonSerializer.Serialize(toolDef).Contains("forceNewSession", StringComparison.Ordinal),
                $"M8ToolCatalog '{dedupToolName}' schema must advertise 'forceNewSession'.");
        }

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        using var coordinator = new WorkCoordinator(store);
        var uiaBackend = new ControlledUiaBackend();
        var captureBackend = new ControlledCaptureBackend();
        var inputDriver = new ControlledDesktopDriver();
        using var indicator = new RecordingActiveControlIndicator();

        await using var runtime = new M8AutomationRuntime(
            store: store,
            coordinator: coordinator,
            uiaBackend: uiaBackend,
            captureBackend: captureBackend,
            inputDriver: inputDriver,
            indicator: indicator);

        var project = store.CreateProject("M8 Dedup & Takeover Project", wsRoot);
        var thread1 = chatStore.CreateThread();
        _ = store.BindThread(thread1.Id, project.Id, isPrivate: false);
        var taskA = store.CreateWorkTask(project.Id, thread1.Id, "Task A");
        var taskB = store.CreateWorkTask(project.Id, thread1.Id, "Task B");

        var (launch1Json, err1, paused1, _, sess1) = await runtime.BrowserTools.ExecuteToolAsync(
            M8ToolCatalog.BrowserSession,
            JsonSerializer.SerializeToElement(new
            {
                action = "launch",
                useLoopbackFixture = true,
                profileName = "dedup-prof"
            }),
            project.Id,
            taskA.Id,
            thread1.Id,
            WorkExecutionPolicy.AutoWithinProjectScope);
        Require(!err1 && !paused1 && sess1 is not null, $"Initial browser_session launch failed: {launch1Json}");
        string sess1Id = sess1!.Id;
        string fixtureBaseUrl = runtime.BrowserSessions.GetOwnedLoopbackFixture(sess1Id)!.EndpointBaseUrl;

        // Second launch in same (project, thread) WITHOUT forceNewSession -> reuses sess1 and navigates to /checkout!
        var (launch2Json, err2, paused2, _, sess2) = await runtime.BrowserTools.ExecuteToolAsync(
            M8ToolCatalog.BrowserSession,
            JsonSerializer.SerializeToElement(new
            {
                action = "launch",
                useLoopbackFixture = true,
                profileName = "dedup-prof",
                url = $"{fixtureBaseUrl}/checkout"
            }),
            project.Id,
            taskA.Id,
            thread1.Id,
            WorkExecutionPolicy.AutoWithinProjectScope);
        Require(!err2 && !paused2 && sess2 is not null && sess2.Id == sess1Id,
            $"Second browser_session(launch) without forceNewSession spawned duplicate session '{sess2?.Id}' instead of reusing '{sess1Id}'!");
        using (var doc2 = JsonDocument.Parse(launch2Json))
        {
            Require(doc2.RootElement.TryGetProperty("reused", out var reusedEl) && reusedEl.GetBoolean(),
                $"Expected reused=true on deduplicated browser_session launch, got: {launch2Json}");
        }
        Require((sess2!.ActiveUrl ?? "").Contains("/checkout", StringComparison.OrdinalIgnoreCase),
            $"Deduplicated browser_session(launch) with new URL did not navigate existing session: '{sess2.ActiveUrl}'.");

        // Third launch with url="about:blank" -> reuses sess1 WITHOUT clobbering /checkout!
        var (launchBlankJson, errBlank, _, _, sessBlank) = await runtime.BrowserTools.ExecuteToolAsync(
            M8ToolCatalog.BrowserSession,
            JsonSerializer.SerializeToElement(new
            {
                action = "launch",
                useLoopbackFixture = true,
                profileName = "dedup-prof",
                url = "about:blank"
            }),
            project.Id,
            taskA.Id,
            thread1.Id,
            WorkExecutionPolicy.AutoWithinProjectScope);
        Require(!errBlank && sessBlank?.Id == sess1Id &&
                (sessBlank.ActiveUrl ?? "").Contains("/checkout", StringComparison.OrdinalIgnoreCase),
            $"browser_session(launch, url='about:blank') clobbered active page URL: {launchBlankJson}");

        // Explicit forceNewSession: true AND forceNew: true alias -> each spawns a brand-new session!
        var (launchForce1Json, errF1, _, _, sessForce1) = await runtime.BrowserTools.ExecuteToolAsync(
            M8ToolCatalog.BrowserSession,
            JsonSerializer.SerializeToElement(new
            {
                action = "launch",
                useLoopbackFixture = true,
                profileName = "dedup-prof",
                forceNewSession = true
            }),
            project.Id,
            taskA.Id,
            thread1.Id,
            WorkExecutionPolicy.AutoWithinProjectScope);
        Require(!errF1 && sessForce1 is not null && sessForce1.Id != sess1Id,
            $"forceNewSession=true failed to launch a new browser session: {launchForce1Json}");
        string sessForce1Id = sessForce1!.Id;

        var (launchForce2Json, errF2, _, _, sessForce2) = await runtime.BrowserTools.ExecuteToolAsync(
            M8ToolCatalog.BrowserSession,
            JsonSerializer.SerializeToElement(new
            {
                action = "launch",
                useLoopbackFixture = true,
                profileName = "dedup-prof",
                forceNew = true
            }),
            project.Id,
            taskA.Id,
            thread1.Id,
            WorkExecutionPolicy.AutoWithinProjectScope);
        Require(!errF2 && sessForce2 is not null && sessForce2.Id != sessForce1Id && sessForce2.Id != sess1Id,
            $"forceNew=true alias failed to launch a new browser session: {launchForce2Json}");
        string sessForce2Id = sessForce2!.Id;

        // Takeover clarity & FocusBrowserWindowAsync
        bool focusedLoopback = await runtime.BrowserSessions.FocusBrowserWindowAsync(sess1Id);
        _ = focusedLoopback; // Loopback CDP Page.bringToFront succeeds cleanly without throwing
        var takeoverFocused = await runtime.BrowserSessions.TakeOverAsync(sess1Id, "User verifying order in live window", focusWindow: true);
        Require(takeoverFocused.Status == BrowserSessionStatus.TakeoverActive &&
                takeoverFocused.TakeoverReason == "User verifying order in live window",
            "TakeOverAsync(..., focusWindow: true) did not transition session to TakeoverActive.");

        // Session in TakeoverActive MUST NOT be silently hijacked by TryResolveReusableSession OR spawn a duplicate session when forceNewSession=false (D6)!
        _ = await runtime.BrowserSessions.CloseSessionAsync(sessForce1Id);
        _ = await runtime.BrowserSessions.CloseSessionAsync(sessForce2Id);
        Require(runtime.BrowserSessions.TryResolveReusableSession(null, project.Id, thread1.Id, "dedup-prof", useLoopbackFixture: true) is null,
            "TryResolveReusableSession must not reuse a session currently in TakeoverActive!");

        int activeSessionsBeforeD6 = store.ListBrowserSessions(project.Id).Count(static s => s.Status != BrowserSessionStatus.Stopped);
        var (launchDuringTakeoverJson, errTakeoverLaunch, _, _, _) = await runtime.BrowserTools.ExecuteToolAsync(
            M8ToolCatalog.BrowserSession,
            JsonSerializer.SerializeToElement(new
            {
                action = "launch",
                useLoopbackFixture = true,
                profileName = "dedup-prof",
                url = $"{fixtureBaseUrl}/workspace-dashboard"
            }),
            project.Id,
            taskA.Id,
            thread1.Id,
            WorkExecutionPolicy.AutoWithinProjectScope);
        int activeSessionsAfterD6 = store.ListBrowserSessions(project.Id).Count(static s => s.Status != BrowserSessionStatus.Stopped);
        Require(errTakeoverLaunch &&
                launchDuringTakeoverJson.Contains("user_takeover_active", StringComparison.Ordinal) &&
                activeSessionsAfterD6 == activeSessionsBeforeD6,
            $"D6 regression: browser_session(launch) with forceNewSession=false during TakeoverActive did not fail closed with user_takeover_active: {launchDuringTakeoverJson}");

        var resumedBrowser = await runtime.BrowserSessions.ResumeAsync(sess1Id);
        Require(resumedBrowser.Status == BrowserSessionStatus.Connected, "ResumeAsync did not restore Connected status.");
        Require(runtime.BrowserSessions.TryResolveReusableSession(null, project.Id, thread1.Id, "dedup-prof", useLoopbackFixture: true)?.Id == sess1Id,
            "TryResolveReusableSession did not match resumed Connected session.");

        // 6C. ComputerUse.FocusWindow & WindowsDesktopAndCaptureBackend.TryActivateWindowHandle guards
        Require(!runtime.ComputerUse.FocusWindow(0),
            "FocusWindow(0) must return false cleanly on zero hwnd.");
        Require(!runtime.ComputerUse.FocusWindow(ControlledUiaBackend.ConsentHwnd),
            "FocusWindow must return false on UAC/security surface windows.");
        Require(!runtime.ComputerUse.FocusWindow(ControlledUiaBackend.ExternalKittexHwnd),
            "FocusWindow must return false on Kittex's own non-test windows.");
        Require(runtime.ComputerUse.FocusWindow(ControlledUiaBackend.AppHwnd),
            "FocusWindow must return true on valid target desktop window.");
        Require(!WindowsDesktopAndCaptureBackend.TryActivateWindowHandle(0),
            "TryActivateWindowHandle(0) must return false cleanly.");

        // 6D. Standalone GUI Open-Window Deduplication vs Non-Dedup Safety Guards & Zero Auto-Grant
        foreach (string standaloneCmd in new[]
        {
            "notepad",
            "notepad.exe",
            "Start-Process notepad",
            "Start-Process -FilePath notepad.exe"
        })
        {
            var dedupPs = await runtime.ExecuteModelToolCallAsync(
                toolName: M8ToolCatalog.RunPowerShell,
                arguments: JsonSerializer.SerializeToElement(new
                {
                    command = standaloneCmd,
                    workingDirectory = wsRoot,
                    expectedEffects = "Open Notepad"
                }),
                projectId: project.Id,
                taskId: taskA.Id,
                threadId: thread1.Id,
                agentRunId: null,
                policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                isPrivateThread: false);

            Require(!dedupPs.IsError && !dedupPs.PausedForApproval,
                $"Standalone open-window launch '{standaloneCmd}' was not deduplicated: {dedupPs.OutputJson}");
            using var dDoc = JsonDocument.Parse(dedupPs.OutputJson);
            Require(dDoc.RootElement.TryGetProperty("reusedExistingWindow", out var rew) && rew.GetBoolean() &&
                    dDoc.RootElement.GetProperty("hwnd").GetString() == "0x50010",
                $"Standalone '{standaloneCmd}' did not return reusedExistingWindow=true and 0x50010: {dedupPs.OutputJson}");
        }

        var dedupHostExec = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.HostFile,
            arguments: JsonSerializer.SerializeToElement(new
            {
                action = "execute",
                path = @"C:\Windows\System32\notepad.exe",
                workingDirectory = wsRoot
            }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
            isPrivateThread: false);
        using (var dExecDoc = JsonDocument.Parse(dedupHostExec.OutputJson))
        {
            bool reusedHostWin = dExecDoc.RootElement.TryGetProperty("reusedExistingWindow", out var rewExec) && rewExec.GetBoolean();
            Require(!dedupHostExec.PausedForApproval && reusedHostWin,
                $"host_file(execute, notepad.exe) did not deduplicate open window: {dedupHostExec.OutputJson}");
        }

        // CRITICAL SECURITY INVARIANT: Open-window dedup MUST record ZERO ComputerUse grants — subsequent uia_act MUST still pause!
        Require(store.ListComputerUseGrants(project.Id).Count == 0,
            "Open-window deduplication auto-granted ComputerUse permissions on the existing window!");
        var uiaAfterDedup = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.UiaAct,
            arguments: JsonSerializer.SerializeToElement(new
            {
                hwnd = "0x50010",
                action = "set_value",
                automationId = "15",
                value = "Must require user grant"
            }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AutoWithinProjectScope,
            isPrivateThread: false);
        Require(uiaAfterDedup.PausedForApproval && uiaAfterDedup.PendingApproval is not null,
            "uia_act after open-window deduplication bypassed ComputerUse approval prompt!");

        // Non-dedup safety guards: compound PowerShell, file-arg launches, shell binaries, and forceNewSession=true MUST NEVER short-circuit!
        foreach (string nonDedupPs in new[]
        {
            "notepad; Write-Output 'COMPOUND'",
            "notepad | Out-Null",
            "$p = 'notepad'; Start-Process $p",
            "Start-Process notepad notes.txt",
            "Start-Process notepad -ArgumentList 'notes.txt'",
            "dotnet --version",
            "powershell -NoProfile -Command \"Write-Output 1\""
        })
        {
            var nonDedupOut = await runtime.ExecuteModelToolCallAsync(
                toolName: M8ToolCatalog.RunPowerShell,
                arguments: JsonSerializer.SerializeToElement(new
                {
                    command = nonDedupPs,
                    workingDirectory = hostStageDir,
                    expectedEffects = "Must not deduplicate"
                }),
                projectId: project.Id,
                taskId: taskA.Id,
                threadId: thread1.Id,
                agentRunId: null,
                policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                isPrivateThread: false);
            Require(!nonDedupOut.OutputJson.Contains("\"reusedExistingWindow\":true", StringComparison.Ordinal),
                $"Safety violation: non-standalone PowerShell '{nonDedupPs}' short-circuited via open-window dedup!");
        }

        var fileArgHostExec = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.HostFile,
            arguments: JsonSerializer.SerializeToElement(new
            {
                action = "execute",
                path = @"C:\Windows\System32\notepad.exe",
                arguments = new[] { "important.txt" },
                workingDirectory = hostStageDir
            }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
            isPrivateThread: false);
        Require(fileArgHostExec.PausedForApproval &&
                !fileArgHostExec.OutputJson.Contains("\"reusedExistingWindow\":true", StringComparison.Ordinal),
            "host_file(execute, notepad.exe, ['important.txt']) hijacked unrelated open Notepad window!");

        var forcedNewPs = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.RunPowerShell,
            arguments: JsonSerializer.SerializeToElement(new
            {
                command = "Start-Process notepad",
                workingDirectory = hostStageDir,
                expectedEffects = "Force new Notepad",
                forceNewSession = true
            }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
            isPrivateThread: false);
        Require(forcedNewPs.PausedForApproval &&
                !forcedNewPs.OutputJson.Contains("\"reusedExistingWindow\":true", StringComparison.Ordinal),
            "forceNewSession=true failed to bypass open-window deduplication!");

        // D5 regression: explicit non-system directory (sandbox/custom-tools/notepad.exe) MUST NOT deduplicate against C:\Windows\System32\notepad.exe!
        string customToolsDir = Path.Combine(sandbox, "custom-tools");
        Directory.CreateDirectory(customToolsDir);
        string customNotepadExe = Path.Combine(customToolsDir, "notepad.exe");
        File.WriteAllBytes(customNotepadExe, [0x4D, 0x5A]);
        var customNotepadExec = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.HostFile,
            arguments: JsonSerializer.SerializeToElement(new
            {
                action = "execute",
                path = customNotepadExe,
                workingDirectory = customToolsDir
            }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
            isPrivateThread: false);
        Require(customNotepadExec.PausedForApproval &&
                !customNotepadExec.OutputJson.Contains("\"reusedExistingWindow\":true", StringComparison.Ordinal),
            $"D5 regression: explicit custom path '{customNotepadExe}' falsely deduplicated against System32 notepad.exe: {customNotepadExec.OutputJson}");

        // 6E. Smart Task Grants (ComputerUseGrantScopeKind.Task & HostGrantScopeKind.Task):
        //     same-task reuse, cross-task isolation, Deny > Allow, and NEVER bypassing DestructiveConfirmed!
        await using var runner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            automationRuntime: runtime,
            ownsAutomationRuntime: false);

        // Resolve uiaAfterDedup's pending approval with "allow_task"
        var (_, normCuTask, cuTaskGrantId) = runner.ResolveApprovalWithGrant(
            project.Id,
            uiaAfterDedup.PendingApproval!.Id,
            "allow_task");
        Require(normCuTask == "allow_task" && !string.IsNullOrWhiteSpace(cuTaskGrantId),
            "ResolveApprovalWithGrant('allow_task') failed on computer_use approval.");

        // Multiple ComputerUse actions in taskA succeed without consuming the task grant
        for (int i = 0; i < 2; i++)
        {
            var uiaAllowedInTaskA = await runtime.ExecuteModelToolCallAsync(
                toolName: M8ToolCatalog.UiaAct,
                arguments: JsonSerializer.SerializeToElement(new
                {
                    hwnd = "0x50010",
                    action = "invoke",
                    controlName = "Run Action"
                }),
                projectId: project.Id,
                taskId: taskA.Id,
                threadId: thread1.Id,
                agentRunId: null,
                policy: WorkExecutionPolicy.AutoWithinProjectScope,
                isPrivateThread: false);
            Require(!uiaAllowedInTaskA.IsError && !uiaAllowedInTaskA.PausedForApproval,
                $"ComputerUseGrantScopeKind.Task failed to allow follow-up #{i + 1} in taskA: {uiaAllowedInTaskA.OutputJson}");
        }
        Require(!store.ListComputerUseGrants(project.Id).First(g => g.Id == cuTaskGrantId).Consumed,
            "ComputerUseGrantScopeKind.Task was marked Consumed!");

        // Different task (taskB) MUST still pause (task grant from taskA does NOT cross tasks!)
        var uiaInTaskB = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.UiaAct,
            arguments: JsonSerializer.SerializeToElement(new
            {
                hwnd = "0x50010",
                action = "invoke",
                controlName = "Run Action"
            }),
            projectId: project.Id,
            taskId: taskB.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AutoWithinProjectScope,
            isPrivateThread: false);
        Require(uiaInTaskB.PausedForApproval,
            "ComputerUseGrantScopeKind.Task leaked from taskA into taskB!");

        // Deny grant overrides ComputerUseGrantScopeKind.Task Allow even in taskA!
        long denyTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _ = store.RecordComputerUseGrant(new ComputerUseGrantRecord(
            $"cug_deny_{Guid.NewGuid():N}", project.Id, null, null, ComputerUseGrantScopeKind.AppWindow,
            ComputerUseGrantDecision.Deny, "notepad", @"C:\Windows\System32\notepad.exe", "Controlled Notepad", "0x50010",
            null, false, false, "Explicit deny overrides task allow", denyTs, denyTs));
        var (cuDecAfterDeny, _) = store.EvaluateAndConsumeComputerUseGrant(
            project.Id, thread1.Id, ControlledUiaBackend.AppHwnd, "notepad", @"C:\Windows\System32\notepad.exe", null, taskA.Id);
        Require(cuDecAfterDeny == ComputerUseGrantDecision.Deny,
            "ComputerUse Deny grant did not override ComputerUseGrantScopeKind.Task Allow!");

        // HostGrantScopeKind.Task: non-destructive writes in taskA auto-succeed, taskB pauses, Deny > Allow, AND destructive delete/submit STILL pause!
        string hostWrite1 = Path.Combine(hostStageDir, "task_a_1.txt");
        string hostWrite2 = Path.Combine(hostStageDir, "task_a_2.txt");
        var hostPause1 = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.HostFile,
            arguments: JsonSerializer.SerializeToElement(new { action = "write", path = hostWrite1, content = "Task A 1\n" }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
            isPrivateThread: false);
        Require(hostPause1.PausedForApproval && hostPause1.PendingApproval is not null, "Expected initial host_file write to pause.");

        var (_, normHostTask, hostTaskGrantId) = runner.ResolveApprovalWithGrant(
            project.Id,
            hostPause1.PendingApproval!.Id,
            "allow_task");
        Require(normHostTask == "allow_task" && !string.IsNullOrWhiteSpace(hostTaskGrantId),
            "ResolveApprovalWithGrant('allow_task') failed on host_file approval.");

        var hostAllowed2 = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.HostFile,
            arguments: JsonSerializer.SerializeToElement(new { action = "write", path = hostWrite2, content = "Task A 2\n" }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
            isPrivateThread: false);
        Require(!hostAllowed2.IsError && !hostAllowed2.PausedForApproval && File.Exists(hostWrite2),
            $"HostGrantScopeKind.Task did not auto-allow second host write in taskA: {hostAllowed2.OutputJson}");

        var hostInTaskB = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.HostFile,
            arguments: JsonSerializer.SerializeToElement(new { action = "write", path = Path.Combine(hostStageDir, "task_b.txt"), content = "Task B\n" }),
            projectId: project.Id,
            taskId: taskB.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
            isPrivateThread: false);
        Require(hostInTaskB.PausedForApproval, "HostGrantScopeKind.Task leaked from taskA into taskB!");

        // Even with allow_task on hostStageDir (even if recorded for Delete), destructive host_file(delete) MUST STILL pause for confirmation!
        _ = store.RecordHostAccessGrant(new HostAccessGrantRecord(
            $"hag_del_task_{Guid.NewGuid():N}", project.Id, thread1.Id, taskA.Id, HostGrantScopeKind.Task,
            HostCapability.Delete, WorkGrantDecision.Allow, hostStageDir, null, DestructiveConfirmed: true,
            false, false, "Task delete grant", denyTs, denyTs));
        var destructiveDeleteInTaskA = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.HostFile,
            arguments: JsonSerializer.SerializeToElement(new { action = "delete", path = hostWrite2 }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AutoWithinProjectScope,
            isPrivateThread: false);
        Require(destructiveDeleteInTaskA.PausedForApproval &&
                File.Exists(hostWrite2) &&
                (destructiveDeleteInTaskA.PendingApproval?.RequestIdKey ?? "").StartsWith("host_destructive:", StringComparison.OrdinalIgnoreCase),
            $"HostGrantScopeKind.Task bypassed per-action destructive confirmation! Output: {destructiveDeleteInTaskA.OutputJson}");

        // Consequential browser submission MUST STILL pause per-submission even if user resolves a prior browser_submit with allow_task!
        var submitClick1 = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.BrowserClick,
            arguments: JsonSerializer.SerializeToElement(new { sessionId = sess1Id, selector = "#place-order-btn" }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AutoWithinProjectScope,
            isPrivateThread: false);
        Require(submitClick1.PausedForApproval &&
                (submitClick1.PendingApproval?.RequestIdKey ?? "").StartsWith("browser_submit:", StringComparison.OrdinalIgnoreCase),
            $"Expected initial browser consequential submit to pause, got: {submitClick1.OutputJson}");
        _ = runner.ResolveApprovalWithGrant(project.Id, submitClick1.PendingApproval!.Id, "allow_task");
        _ = await runtime.BrowserSessions.ApproveSubmissionAsync(sess1Id);
        _ = await runtime.BrowserSessions.NavigateAsync(sess1Id, $"{fixtureBaseUrl}/checkout");

        var submitClick2 = await runtime.ExecuteModelToolCallAsync(
            toolName: M8ToolCatalog.BrowserClick,
            arguments: JsonSerializer.SerializeToElement(new { sessionId = sess1Id, selector = "#place-order-btn" }),
            projectId: project.Id,
            taskId: taskA.Id,
            threadId: thread1.Id,
            agentRunId: null,
            policy: WorkExecutionPolicy.AutoWithinProjectScope,
            isPrivateThread: false);
        Require(submitClick2.PausedForApproval &&
                (submitClick2.PendingApproval?.RequestIdKey ?? "").StartsWith("browser_submit:", StringComparison.OrdinalIgnoreCase),
            "Task grant bypassed second consequential browser submission confirmation!");

        // Narrower Deny host grant overrides HostGrantScopeKind.Task Allow
        string deniedSubFolder = Path.Combine(hostStageDir, "denied-sub");
        Directory.CreateDirectory(deniedSubFolder);
        _ = store.RecordHostAccessGrant(new HostAccessGrantRecord(
            $"hag_deny_{Guid.NewGuid():N}", project.Id, null, null, HostGrantScopeKind.Directory,
            HostCapability.Write, WorkGrantDecision.Deny, deniedSubFolder, null, false, false, false, "Deny subfolder", denyTs + 1, denyTs + 1));
        var (hostDecDenied, _) = store.EvaluateAndConsumeHostAccessGrant(
            project.Id, thread1.Id, HostCapability.Write, Path.Combine(deniedSubFolder, "secret.txt"), null, taskA.Id);
        Require(hostDecDenied == WorkGrantDecision.Deny,
            "Host Deny grant did not override HostGrantScopeKind.Task Allow!");

        // 6F. D1 Regression: Two-Stage Destructive Gate Non-Bypass on Stage-1 "allow_task" (both host_file delete & destructive run_powershell)
        string d1FileDir = Path.Combine(sandbox, "d1-ext-file");
        string d1PsDir = Path.Combine(sandbox, "d1-ext-ps");
        Directory.CreateDirectory(d1FileDir);
        Directory.CreateDirectory(d1PsDir);
        string d1VictimFile = Path.Combine(d1FileDir, "victim_file.txt");
        string d1VictimPs = Path.Combine(d1PsDir, "victim_ps.txt");
        File.WriteAllText(d1VictimFile, "Must survive Stage-1 allow_task\n", Utf8NoBom);
        File.WriteAllText(d1VictimPs, "Must survive Stage-1 PS allow_task\n", Utf8NoBom);

        var d1Conn = chatStore.SaveConnection(new ChatConnection("d1-oai", "D1 OpenAI", "gpt-5.2", Provider: "openai"));

        // (D1-A) host_file(delete) in ungranted folder: Stage 1 (host_file) -> allow_task -> MUST pause at Stage 2 (host_destructive) on same step/run!
        var d1FileProvider = new RecordingWorkModelProvider(
        [
            new ChatToolCall("d1_hf_del", M8ToolCatalog.HostFile, JsonSerializer.Serialize(new
            {
                action = "delete",
                path = d1VictimFile
            }))
        ]);
        await using (var d1FileRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            providerFactory: _ => d1FileProvider,
            automationRuntime: runtime,
            ownsAutomationRuntime: false))
        {
            var d1FileRunTask = d1FileRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Connection: d1Conn,
                Prompt: "Delete victim_file.txt with two-stage approval.",
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                WaitForLiveApproval: true));

            var stage1FileApp = await WaitForLiveM8ApprovalAsync(store, d1FileRunner, project.Id, null);
            Require(stage1FileApp.RequestIdKey.StartsWith("host_file:", StringComparison.OrdinalIgnoreCase),
                $"D1-A expected Stage-1 host_file approval, got '{stage1FileApp.RequestIdKey}'.");
            Require(d1FileRunner.TrySubmitLiveApprovalDecision(project.Id, stage1FileApp.Id, "allow_task", out _),
                "D1-A failed submitting Stage-1 allow_task.");

            var stage2FileApp = await WaitForLiveM8ApprovalAsync(store, d1FileRunner, project.Id, excludeApprovalId: stage1FileApp.Id);
            Require(File.Exists(d1VictimFile),
                "CRITICAL D1-A regression: Stage-1 'allow_task' bypassed Stage-2 destructive confirmation and deleted victim_file.txt immediately!");
            Require(stage2FileApp.RequestIdKey.StartsWith("host_destructive:", StringComparison.OrdinalIgnoreCase) &&
                    stage2FileApp.StepId == stage1FileApp.StepId,
                $"D1-A expected Stage-2 host_destructive approval on same step '{stage1FileApp.StepId}', got key='{stage2FileApp.RequestIdKey}', step='{stage2FileApp.StepId}'.");

            Require(d1FileRunner.TrySubmitLiveApprovalDecision(project.Id, stage2FileApp.Id, "confirm_destructive", out _),
                "D1-A failed submitting Stage-2 confirm_destructive.");
            var d1FileRes = await d1FileRunTask;
            Require(d1FileRes.TaskStatus == WorkTaskStatus.Completed && !File.Exists(d1VictimFile),
                $"D1-A expected Completed and deleted victim_file.txt after Stage-2 confirmation, got status={d1FileRes.TaskStatus}, exists={File.Exists(d1VictimFile)}.");
            Require(store.ListWorkAgentRuns(project.Id, d1FileRes.TaskId).Count == 1,
                "D1-A two-stage approval spawned more than 1 WorkAgentRunRecord!");
        }

        // (D1-B) destructive run_powershell("Remove-Item ...") in ungranted folder: Stage 1 -> allow_task -> Stage 2 (host_destructive) -> confirm_destructive!
        string escapedVictimPs = d1VictimPs.Replace("'", "''", StringComparison.Ordinal);
        var d1PsProvider = new RecordingWorkModelProvider(
        [
            new ChatToolCall("d1_ps_del", M8ToolCatalog.RunPowerShell, JsonSerializer.Serialize(new
            {
                command = $"Remove-Item -LiteralPath '{escapedVictimPs}' -Force",
                workingDirectory = d1PsDir,
                expectedEffects = "Delete victim_ps.txt"
            }))
        ]);
        await using (var d1PsRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            providerFactory: _ => d1PsProvider,
            automationRuntime: runtime,
            ownsAutomationRuntime: false))
        {
            var d1PsRunTask = d1PsRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Connection: d1Conn,
                Prompt: "Run Remove-Item PowerShell with two-stage approval.",
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                WaitForLiveApproval: true));

            var stage1PsApp = await WaitForLiveM8ApprovalAsync(store, d1PsRunner, project.Id, null);
            Require(stage1PsApp.RequestIdKey.StartsWith("powershell:", StringComparison.OrdinalIgnoreCase),
                $"D1-B expected Stage-1 powershell folder approval, got '{stage1PsApp.RequestIdKey}'.");
            Require(d1PsRunner.TrySubmitLiveApprovalDecision(project.Id, stage1PsApp.Id, "allow_task", out _),
                "D1-B failed submitting Stage-1 allow_task.");

            var stage2PsApp = await WaitForLiveM8ApprovalAsync(store, d1PsRunner, project.Id, excludeApprovalId: stage1PsApp.Id);
            Require(File.Exists(d1VictimPs),
                "CRITICAL D1-B regression: Stage-1 'allow_task' on destructive PowerShell bypassed Stage-2 confirmation and deleted victim_ps.txt!");
            Require(stage2PsApp.RequestIdKey.StartsWith("host_destructive:", StringComparison.OrdinalIgnoreCase) &&
                    stage2PsApp.StepId == stage1PsApp.StepId,
                $"D1-B expected Stage-2 host_destructive approval on same step '{stage1PsApp.StepId}', got key='{stage2PsApp.RequestIdKey}', step='{stage2PsApp.StepId}'.");

            Require(d1PsRunner.TrySubmitLiveApprovalDecision(project.Id, stage2PsApp.Id, "confirm_destructive", out _),
                "D1-B failed submitting Stage-2 confirm_destructive.");
            var d1PsRes = await d1PsRunTask;
            Require(d1PsRes.TaskStatus == WorkTaskStatus.Completed && !File.Exists(d1VictimPs),
                $"D1-B expected Completed and deleted victim_ps.txt after Stage-2 confirmation, got status={d1PsRes.TaskStatus}, exists={File.Exists(d1VictimPs)}.");
            Require(store.ListWorkAgentRuns(project.Id, d1PsRes.TaskId).Count == 1,
                "D1-B two-stage PowerShell approval spawned more than 1 WorkAgentRunRecord!");
        }

        _ = await runtime.BrowserSessions.CloseSessionAsync(sess1Id);
    }

    private static async Task<WorkApprovalRecord> WaitForLiveM8ApprovalAsync(
        WorkspaceStore store,
        WorkAgentRunner runner,
        string projectId,
        string? excludeApprovalId)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            foreach (var task in store.ListWorkTasks(projectId))
            {
                var pending = store.ListWorkApprovals(task.Id)
                    .FirstOrDefault(a =>
                        a.Status == WorkApprovalStatus.Pending &&
                        a.Id != excludeApprovalId &&
                        runner.HasLiveApprovalWaiter(a.Id));
                if (pending is not null)
                    return pending;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("Timed out waiting for live M8 approval waiter.");
    }

    private sealed class ControlledUiaBackend : IUiaBackend
    {
        public const long AppHwnd = 0x50010;
        public const long ConsentHwnd = 0x50099;
        public const long ExternalKittexHwnd = 0x50077;

        private static readonly UiaWindowSummary AppWin = new(
            HwndHex: "0x50010",
            HwndValue: AppHwnd,
            ProcessId: 999991, // Distinct from Environment.ProcessId
            ProcessName: "notepad",
            ExecutablePath: @"C:\Windows\System32\notepad.exe",
            WindowTitle: "Controlled Notepad",
            ClassName: "Notepad",
            Left: 100,
            Top: 100,
            Width: 800,
            Height: 600,
            DpiScale: 1.25,
            IsForeground: true);

        private static readonly UiaWindowSummary ConsentWin = new(
            HwndHex: "0x50099",
            HwndValue: ConsentHwnd,
            ProcessId: 999992,
            ProcessName: "consent.exe",
            ExecutablePath: @"C:\Windows\System32\consent.exe",
            WindowTitle: "User Account Control",
            ClassName: "Credential Dialog Xaml Host",
            Left: 0,
            Top: 0,
            Width: 600,
            Height: 400,
            DpiScale: 1.0,
            IsForeground: true);

        private static readonly UiaWindowSummary ExternalKittexWin = new(
            HwndHex: "0x50077",
            HwndValue: ExternalKittexHwnd,
            ProcessId: 999993,
            ProcessName: "Kittex",
            ExecutablePath: @"C:\Program Files\Kittex\Kittex.exe",
            WindowTitle: "Kittex",
            ClassName: "AvaloniaWindow",
            Left: 200,
            Top: 200,
            Width: 1100,
            Height: 760,
            DpiScale: 1.0,
            IsForeground: false);

        public IReadOnlyList<UiaWindowSummary> ListTopLevelWindows(bool includeMinimized = false) => [AppWin];

        public UiaWindowSummary? TryGetWindowInfo(long hwnd) => hwnd switch
        {
            AppHwnd => AppWin,
            ConsentHwnd => ConsentWin,
            ExternalKittexHwnd => ExternalKittexWin,
            _ => null
        };

        public UiaControlNode InspectWindowTree(long hwnd, int maxDepth = 4, int maxNodes = 120) =>
            new("0", "Window", "Controlled Notepad", "", "Notepad", 100, 100, 800, 600, true, false, false, ["Focus"], []);

        public UiaActionOutcome ExecuteControlAction(long hwnd, string action, string? automationId, string? controlName, string? controlType, string? valueText) =>
            new(true, action, controlName ?? "Editor", controlType ?? "Edit", automationId ?? "15", valueText, null, new ArtifactRect(110, 120, 400, 300), null, "Controlled UIA action completed.");
    }

    private sealed class ControlledCaptureBackend : IScreenCaptureBackend
    {
        public ScreenCaptureResult CaptureWindow(WorkspaceStore store, long hwnd, ArtifactRect? highlightRect = null, (int X, int Y)? highlightPoint = null)
        {
            byte[] png = PngCodec.EncodeSolidPng(160, 120, 0xF8, 0xEE, 0xEA);
            var (rel, sha) = store.SaveAutomationSnapshotPng(png, "mockwin");
            return new ScreenCaptureResult(png, sha, rel, 160, 120, 100, 100, 1.25, "window", $"0x{(ulong)hwnd:X}", "Controlled Notepad", true);
        }

        public ScreenCaptureResult CaptureDisplay(WorkspaceStore store, int displayIndex = 0, ArtifactRect? highlightRect = null, (int X, int Y)? highlightPoint = null)
        {
            byte[] png = PngCodec.EncodeSolidPng(320, 180, 0xFF, 0xFC, 0xF8);
            var (rel, sha) = store.SaveAutomationSnapshotPng(png, "mockdisp");
            return new ScreenCaptureResult(png, sha, rel, 320, 180, 0, 0, 1.0, "display", null, $"Display {displayIndex}", true);
        }
    }

    private sealed class ControlledDesktopDriver : IDesktopInputDriver
    {
        public long ForegroundHwnd { get; set; } = ControlledUiaBackend.AppHwnd;

        public (int X, int Y) CursorPos { get; set; } = (150, 150);

        public uint LastInputTickMs { get; set; } = 10_000;

        public bool EmergencyChord { get; set; }

        public StringBuilder TypedCharacters { get; } = new();

        public Action<int, ControlledDesktopDriver>? OnTypeCharIndex { get; set; }

        public void Reset(long foregroundHwnd)
        {
            ForegroundHwnd = foregroundHwnd;
            CursorPos = (150, 150);
            LastInputTickMs = 10_000;
            EmergencyChord = false;
            TypedCharacters.Clear();
            OnTypeCharIndex = null;
        }

        public DesktopCoordMapping MapCoordinates(int logicalX, int logicalY, int originPhysicalX, int originPhysicalY, double dpiScale) =>
            WindowsDesktopAndCaptureBackend.MapCoordinatesWithVirtualScreen(logicalX, logicalY, originPhysicalX, originPhysicalY, dpiScale, 0, 0, 1920, 1080);

        public (int X, int Y) GetCursorPhysicalPosition() => CursorPos;

        public uint GetLastInputTickMs() => LastInputTickMs;

        public long GetForegroundWindowHandle() => ForegroundHwnd;

        public bool IsEmergencyStopChordPressed() => EmergencyChord;

        public Task MoveCursorAsync(DesktopCoordMapping target, CancellationToken ct = default)
        {
            CursorPos = (target.PhysicalX, target.PhysicalY);
            return Task.CompletedTask;
        }

        public Task ClickAsync(DesktopCoordMapping target, string button, int clickCount, CancellationToken ct = default)
        {
            CursorPos = (target.PhysicalX, target.PhysicalY);
            return Task.CompletedTask;
        }

        public Task DragAsync(DesktopCoordMapping start, DesktopCoordMapping end, int steps, CancellationToken ct = default)
        {
            CursorPos = (end.PhysicalX, end.PhysicalY);
            return Task.CompletedTask;
        }

        public Task ScrollAsync(DesktopCoordMapping target, int deltaX, int deltaY, CancellationToken ct = default)
        {
            CursorPos = (target.PhysicalX, target.PhysicalY);
            return Task.CompletedTask;
        }

        public Task TypeTextAsync(string text, Func<bool>? checkAbortBeforeChar, CancellationToken ct = default)
        {
            for (int i = 0; i < text.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                OnTypeCharIndex?.Invoke(i, this);
                if (checkAbortBeforeChar?.Invoke() == true)
                    break;
                TypedCharacters.Append(text[i]);
            }

            return Task.CompletedTask;
        }

        public Task SendKeyChordAsync(string chord, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class ControlledVoiceCaptureBackend : IVoiceCaptureBackend
    {
        public int CaptureCallCount { get; private set; }

        public byte[] NextWavPayload { get; set; } = VoiceWavCodec.CreateSyntheticSpeechFixtureWav("Default fixture transcript", 250);

        public Exception? NextException { get; set; }

        public IReadOnlyList<MicrophoneDeviceInfo> ListInputDevices() =>
        [
            new("default", "System default microphone", 1, true),
            new("usb-mic-1", "USB Studio Condenser", 1, false)
        ];

        public Task<VoiceCaptureOutcome> CaptureWavAsync(
            string deviceId,
            int maxRecordMs,
            int silenceTimeoutMs,
            Action<double>? onLevel,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            CaptureCallCount++;
            if (NextException is { } ex)
                throw ex;

            onLevel?.Invoke(0.42);
            return Task.FromResult(new VoiceCaptureOutcome(NextWavPayload, 280, 0.42, false));
        }

        public Task AbortAsync() => Task.CompletedTask;
    }

    private sealed class LoopbackVoiceTranscriptionServer : IAsyncDisposable
    {
        private readonly TcpListener _primaryListener;
        private readonly TcpListener _evilTargetListener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _primaryLoop;
        private readonly Task _evilLoop;

        public LoopbackVoiceTranscriptionServer()
        {
            _primaryListener = new TcpListener(IPAddress.Loopback, 0);
            _primaryListener.Start();
            int port = ((IPEndPoint)_primaryListener.LocalEndpoint).Port;
            Origin = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}");
            BaseUrl = Origin;
            RedirectBaseUrl = Origin + "/redirect-trap";

            _evilTargetListener = new TcpListener(IPAddress.Loopback, 0);
            _evilTargetListener.Start();
            int evilPort = ((IPEndPoint)_evilTargetListener.LocalEndpoint).Port;
            EvilOriginUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{evilPort}/steal");

            _primaryLoop = Task.Run(() => ServePrimaryAsync(_cts.Token));
            _evilLoop = Task.Run(() => ServeEvilAsync(_cts.Token));
        }

        public string Origin { get; }

        public string BaseUrl { get; }

        public string RedirectBaseUrl { get; }

        public string EvilOriginUrl { get; }

        public string LastAuthHeader { get; private set; } = "";

        public byte[] LastUploadedWavBytes { get; private set; } = [];

        public bool CrossOriginTargetHit { get; private set; }

        private async Task ServePrimaryAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    using var client = await _primaryListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    using var stream = client.GetStream();
                    var (path, headers, body) = await ReadRawHttpRequestAsync(stream, ct).ConfigureAwait(false);

                    if (path.StartsWith("/redirect-trap/", StringComparison.OrdinalIgnoreCase))
                    {
                        string resp =
                            "HTTP/1.1 302 Found\r\n" +
                            $"Location: {EvilOriginUrl}\r\n" +
                            "Content-Length: 0\r\n" +
                            "Connection: close\r\n\r\n";
                        byte[] respBytes = Encoding.ASCII.GetBytes(resp);
                        await stream.WriteAsync(respBytes, ct).ConfigureAwait(false);
                        continue;
                    }

                    LastAuthHeader = headers.GetValueOrDefault("Authorization", "");
                    int riffIdx = body.AsSpan().IndexOf("RIFF"u8);
                    if (riffIdx >= 0)
                    {
                        LastUploadedWavBytes = body[riffIdx..];
                    }

                    byte[] json = """{"text":"Loopback provider transcribed prompt"}"""u8.ToArray();
                    string okHeader =
                        "HTTP/1.1 200 OK\r\n" +
                        "Content-Type: application/json; charset=utf-8\r\n" +
                        $"Content-Length: {json.Length}\r\n" +
                        "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(okHeader), ct).ConfigureAwait(false);
                    await stream.WriteAsync(json, ct).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        private async Task ServeEvilAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    using var client = await _evilTargetListener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    CrossOriginTargetHit = true;
                    using var stream = client.GetStream();
                    byte[] resp = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}"u8.ToArray();
                    await stream.WriteAsync(resp, ct).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        private static async Task<(string Path, Dictionary<string, string> Headers, byte[] Body)> ReadRawHttpRequestAsync(
            NetworkStream stream,
            CancellationToken ct)
        {
            using var headerBuf = new MemoryStream();
            byte[] one = new byte[1];
            int matchState = 0;
            while (await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false) == 1)
            {
                headerBuf.WriteByte(one[0]);
                byte b = one[0];
                matchState = (matchState, b) switch
                {
                    (0, (byte)'\r') => 1,
                    (1, (byte)'\n') => 2,
                    (2, (byte)'\r') => 3,
                    (3, (byte)'\n') => 4,
                    (_, (byte)'\r') => 1,
                    _ => 0
                };
                if (matchState == 4)
                    break;
            }

            string headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
            string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            string reqPath = lines.Length > 0 ? lines[0].Split(' ')[1] : "/";
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            int contentLen = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    string k = lines[i][..colon].Trim();
                    string v = lines[i][(colon + 1)..].Trim();
                    headers[k] = v;
                    if (k.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        _ = int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLen);
                }
            }

            byte[] body = contentLen > 0 ? new byte[contentLen] : [];
            int readTotal = 0;
            while (readTotal < contentLen)
            {
                int n = await stream.ReadAsync(body.AsMemory(readTotal, contentLen - readTotal), ct).ConfigureAwait(false);
                if (n == 0)
                    break;
                readTotal += n;
            }

            return (reqPath, headers, body);
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _primaryListener.Stop(); } catch { }
            try { _evilTargetListener.Stop(); } catch { }
            try { await Task.WhenAll(_primaryLoop, _evilLoop).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    private sealed class RecordingWorkModelProvider(IReadOnlyList<ChatToolCall> firstTurnCalls) : IWorkModelProvider
    {
        private int _turnIndex;

        public string LastSystemInstructions { get; private set; } = "";

        public List<string> AdvertisedToolNames { get; } = [];

        public List<WorkConversationMessage> ObservedToolMessages { get; } = [];

        public async IAsyncEnumerable<WorkModelStreamEvent> StreamWorkTurnAsync(
            WorkModelTurnRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int turn = Interlocked.Increment(ref _turnIndex);
            LastSystemInstructions = request.SystemInstructions;

            if (turn == 1)
            {
                AdvertisedToolNames.Clear();
                AdvertisedToolNames.AddRange(request.Tools.Select(static t => t.Name));
                if (firstTurnCalls.Count > 0)
                {
                    foreach (var tc in firstTurnCalls)
                    {
                        yield return new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: tc);
                    }
                    yield return new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(16, 8));
                    yield return new WorkModelStreamEvent(WorkModelEventKind.Completed);
                    await Task.CompletedTask;
                    yield break;
                }
            }

            ObservedToolMessages.Clear();
            ObservedToolMessages.AddRange(request.Messages.Where(static m => m.Role == "tool"));
            yield return new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "M8 verification turn complete.");
            yield return new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(20, 10));
            yield return new WorkModelStreamEvent(WorkModelEventKind.Completed);
        }
    }

    // ==================== Shared Assertion & OS Helpers ====================

    private static List<UiaControlNode> FlattenUiaTree(UiaControlNode root)
    {
        var list = new List<UiaControlNode> { root };
        foreach (var child in root.Children)
        {
            list.AddRange(FlattenUiaTree(child));
        }

        return list;
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetDirectory)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(junctionPath);
        psi.ArgumentList.Add(targetDirectory);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
        proc.WaitForExit(5000);
        Require(proc.ExitCode == 0 && Directory.Exists(junctionPath),
            $"mklink /J failed creating junction '{junctionPath}' -> '{targetDirectory}'.");
    }

    private static void VerifySqliteUserVersion(string databasePath, long expectedVersion)
    {
        Require(File.Exists(databasePath), $"Expected SQLite database at '{databasePath}'.");
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        long actual = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
        Require(actual == expectedVersion, $"Expected '{Path.GetFileName(databasePath)}' PRAGMA user_version == {expectedVersion}, got {actual}.");
    }

    private static void VerifyM8SqliteTablesAndUserVersion(string databasePath)
    {
        VerifySqliteUserVersion(databasePath, expectedVersion: 3);

        string[] expectedM8Tables =
        [
            "browser_sessions",
            "browser_navigation_history",
            "computer_use_grants",
            "computer_use_traces",
            "host_access_policies",
            "host_access_grants",
            "host_action_journal",
            "voice_input_settings"
        ];

        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();

        var existingTables = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
                existingTables.Add(rdr.GetString(0));
        }

        foreach (string table in expectedM8Tables)
        {
            Require(existingTables.Contains(table), $"Missing required Milestone 8 SQLite table '{table}'.");
        }
    }

    private static string ReadSharedTextBestEffort(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Utf8NoBom);
            return sr.ReadToEnd();
        }
        catch (IOException)
        {
            return "";
        }
    }

    private static async Task WaitForConditionAsync(Func<bool> predicate, TimeSpan timeout, string failureMessage)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (predicate())
                return;
            await Task.Delay(25);
        }

        Require(predicate(), failureMessage);
    }

    private static async Task AssertPidExitedAsync(int pid, TimeSpan timeout)
    {
        if (pid <= 0)
            return;

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && ConnectorProcessContainment.IsOsProcessAlive(pid))
        {
            await Task.Delay(30);
        }

        Require(!ConnectorProcessContainment.IsOsProcessAlive(pid),
            $"Child OS process PID {pid} did not terminate within {timeout.TotalMilliseconds:F0} ms.");
    }

    private static void ExpectWorkspaceError(Action action, string expectedErrorCode, string message)
    {
        string? actualCode = null;
        try
        {
            action();
        }
        catch (WorkspaceException ex)
        {
            actualCode = ex.ErrorCode;
        }

        Require(string.Equals(actualCode, expectedErrorCode, StringComparison.Ordinal),
            $"{message} (expected errorCode='{expectedErrorCode}', actual='{actualCode ?? "<no WorkspaceException>"}').");
    }

    private static async Task ExpectWorkspaceErrorAsync(Func<Task> action, string expectedErrorCode, string message)
    {
        string? actualCode = null;
        try
        {
            await action();
        }
        catch (WorkspaceException ex)
        {
            actualCode = ex.ErrorCode;
        }

        Require(string.Equals(actualCode, expectedErrorCode, StringComparison.Ordinal),
            $"{message} (expected errorCode='{expectedErrorCode}', actual='{actualCode ?? "<no WorkspaceException>"}').");
    }

    private static void SafeDeleteDirectory(string path)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                if (!Directory.Exists(path))
                    return;

                // Remove junction reparse points first without recursing into their targets!
                foreach (string subDir in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        var attrs = File.GetAttributes(subDir);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            Directory.Delete(subDir, recursive: false);
                        }
                    }
                    catch
                    {
                    }
                }

                Directory.Delete(path, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(50);
            }
        }
    }

    private static void TryRemoveEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path, recursive: false);
        }
        catch
        {
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
