using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class M5SubstrateChecks
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task RunAsync()
    {
        string scratchParent = Path.Combine(AppContext.BaseDirectory, "m5-substrate-checks-scratch");
        string suiteRoot = Path.Combine(scratchParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(suiteRoot);

        try
        {
            CheckHtmlUxSpecAndBundledParity();
            CheckAdditiveSchemaCrudAndColdRestartReconciliation(Path.Combine(suiteRoot, "01-schema-crud-reconcile"));
            CheckRevisionBlobsColdRestartAndAdaptiveDiffs(Path.Combine(suiteRoot, "02-revisions-and-diffs"));
            CheckProjectChangesApplyRevertConflictAndJunctionGuard(Path.Combine(suiteRoot, "03-changes-apply-revert"));
            CheckProjectTreePreviewAndMentions(Path.Combine(suiteRoot, "04-tree-preview-mentions"));
            await CheckLiveStreamingBoundedCommandOutputAndChildStopAsync(Path.Combine(suiteRoot, "05-live-command-stream"));
        }
        finally
        {
            SafeCleanupScratchRoot(scratchParent);
        }
    }

    // ==================== 1. UX Spec & HTML Parity (m5-ux-spec) ====================

    private static void CheckHtmlUxSpecAndBundledParity()
    {
        string repoRoot = FindRepoRoot();
        string planPath = Path.Combine(repoRoot, "docs", "development-plan.html");
        if (!File.Exists(planPath))
        {
            return;
        }

        byte[] planBytes = File.ReadAllBytes(planPath);
        string planHtml = Encoding.UTF8.GetString(planBytes);

        // Preserve #m0..#m10 anchors and #foundation counts (157 of 174, 8 of 11, 30 of 30, 22 of 22)
        for (int m = 0; m <= 10; m++)
        {
            Require(planHtml.Contains($"id=\"m{m}\"", StringComparison.OrdinalIgnoreCase),
                $"development-plan.html missing anchor #m{m}.");
        }

        Require(planHtml.Contains("157 of 174 tasks", StringComparison.Ordinal) &&
                planHtml.Contains("8 of 11 milestones complete", StringComparison.Ordinal) &&
                planHtml.Contains("30 of 30", StringComparison.Ordinal) &&
                planHtml.Contains("22 of 22", StringComparison.Ordinal),
            "development-plan.html #foundation counts must reflect 157/174, 8/11, 30/30, and 22/22.");

        // Verify #m5-ux-spec comparative matrix & explicit Kittex specification
        Require(planHtml.Contains("id=\"m5-ux-spec\"", StringComparison.Ordinal),
            "development-plan.html must define #m5-ux-spec.");
        foreach (string surfaceToken in new[]
        {
            "ChatGPT Desktop", "Codex", "Claude Desktop", "Cowork", "Claude Code",
            "Google Antigravity", "Kittex Work Surface", "GridSplitter", "IWorkModelProvider",
            "Plan first", "Ask before edits and commands", "Auto within project scope",
            "Agents &amp; Thinking", "Version Diff", "Terminal &amp; Attention"
        })
        {
            Require(planHtml.Contains(surfaceToken, StringComparison.Ordinal),
                $"development-plan.html #m5-ux-spec is missing required token '{surfaceToken}'.");
        }

        // Verify closed M5 UX decision in #release
        Require(planHtml.Contains("Closed decision · M5 agentic Work UX", StringComparison.Ordinal) &&
                planHtml.Contains("<em>Evidence:</em>", StringComparison.Ordinal) &&
                planHtml.Contains("<em>Revisit trigger:</em>", StringComparison.Ordinal),
            "development-plan.html #release must record the Closed decision · M5 entry with Evidence and Revisit trigger.");

        // Verify byte-for-byte SHA-256 parity with newest built desktop executable's docs/development-plan.html
        string[] exeCandidates =
        [
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "Kittex.exe"),
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "win-x64", "Kittex.exe"),
            Path.Combine(repoRoot, "artifacts", "win-x64", "Kittex.exe")
        ];
        string? newestExe = exeCandidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (newestExe is not null)
        {
            string bundledPlanPath = Path.Combine(Path.GetDirectoryName(newestExe)!, "docs", "development-plan.html");
            if (File.Exists(bundledPlanPath))
            {
                byte[] bundledHash = SHA256.HashData(File.ReadAllBytes(bundledPlanPath));
                byte[] repoHash = SHA256.HashData(planBytes);
                Require(repoHash.AsSpan().SequenceEqual(bundledHash),
                    $"Bundled '{bundledPlanPath}' SHA-256 does not match docs/development-plan.html.");
            }
        }
    }

    // ==================== 2. Additive SQLite Schema, CRUD & Cold-Restart Reconciliation ====================

    private static void CheckAdditiveSchemaCrudAndColdRestartReconciliation(string sandbox)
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

        string projectId;
        string taskId;

        using (var store = new WorkspaceStore(profileDir))
        {
            var project = store.CreateProject("Agentic Schema Proj", wsRoot);
            projectId = project.Id;
            var task = store.CreateWorkTask(projectId, "thread-a", "Agentic Run Task");
            taskId = task.Id;

            // Policy defaults & thread override precedence
            Require(store.GetWorkExecutionPolicy(projectId) == WorkExecutionPolicy.AskBeforeEditsAndCommands,
                "Default project execution policy must be AskBeforeEditsAndCommands.");
            store.SetWorkExecutionPolicy(projectId, WorkExecutionPolicy.PlanFirst);
            Require(store.GetWorkExecutionPolicy(projectId) == WorkExecutionPolicy.PlanFirst,
                "Project policy did not update to PlanFirst.");
            Require(store.GetWorkExecutionPolicy(projectId, "thread-a") == WorkExecutionPolicy.PlanFirst,
                "Thread without override must inherit project policy.");

            store.SetWorkExecutionPolicy(projectId, WorkExecutionPolicy.AutoWithinProjectScope, "thread-a");
            Require(store.GetWorkExecutionPolicy(projectId, "thread-a") == WorkExecutionPolicy.AutoWithinProjectScope,
                "Thread policy override did not take precedence over project policy.");
            Require(store.GetWorkExecutionPolicy(projectId, "thread-b") == WorkExecutionPolicy.PlanFirst,
                "Unrelated thread should fall back to project policy.");

            RequireDomainError(
                () => store.SetWorkExecutionPolicy(projectId, "yolo_invalid"),
                "invalid_argument",
                "Invalid execution policy string must fail with invalid_argument");

            // Parent/child work_agent_runs across all statuses
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _ = store.UpsertWorkAgentRun(new WorkAgentRunRecord(
                Id: "run-root",
                ProjectId: projectId,
                TaskId: taskId,
                ThreadId: "thread-a",
                ParentAgentRunId: null,
                RoleName: "Lead Agent",
                Objective: "Explore and implement",
                Provider: "local",
                ConnectionId: "conn-local",
                Model: "scripted-work",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                Status: WorkAgentRunStatus.Running,
                ReasoningTrace: "Planning steps...",
                ToolOutputSummary: "Read 2 files",
                InputTokens: 120,
                OutputTokens: 45,
                TotalTokens: 0,
                ErrorCode: null,
                StartedUtc: now,
                CompletedUtc: null,
                UpdatedUtc: now));

            _ = store.UpsertWorkAgentRun(new WorkAgentRunRecord(
                Id: "run-child-wait",
                ProjectId: projectId,
                TaskId: taskId,
                ThreadId: "thread-a",
                ParentAgentRunId: "run-root",
                RoleName: "Verifier Subagent",
                Objective: "Await command approval",
                Provider: "openai",
                ConnectionId: "conn-oai",
                Model: "gpt-5",
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                Status: WorkAgentRunStatus.WaitingApproval,
                ReasoningTrace: "Waiting on user decision",
                ToolOutputSummary: "",
                InputTokens: 80,
                OutputTokens: 20,
                TotalTokens: 100,
                ErrorCode: null,
                StartedUtc: now + 1,
                CompletedUtc: null,
                UpdatedUtc: now + 1));

            _ = store.UpsertWorkAgentRun(new WorkAgentRunRecord(
                Id: "run-child-done",
                ProjectId: projectId,
                TaskId: taskId,
                ThreadId: "thread-a",
                ParentAgentRunId: "run-root",
                RoleName: "Explorer Subagent",
                Objective: "Scan tree",
                Provider: "anthropic",
                ConnectionId: "conn-ant",
                Model: "claude-sonnet",
                Policy: WorkExecutionPolicy.PlanFirst,
                Status: WorkAgentRunStatus.Completed,
                ReasoningTrace: "Finished scan",
                ToolOutputSummary: "Found 4 files",
                InputTokens: 50,
                OutputTokens: 30,
                TotalTokens: 80,
                ErrorCode: null,
                StartedUtc: now + 2,
                CompletedUtc: now + 50,
                UpdatedUtc: now + 50));

            _ = store.UpsertWorkAgentRun(new WorkAgentRunRecord(
                Id: "run-child-stopped",
                ProjectId: projectId,
                TaskId: taskId,
                ThreadId: "thread-a",
                ParentAgentRunId: "run-root",
                RoleName: "Cancelled Subagent",
                Objective: "Aborted check",
                Provider: "local",
                ConnectionId: "conn-local",
                Model: "scripted",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                Status: WorkAgentRunStatus.Stopped,
                ReasoningTrace: "Stopped by user",
                ToolOutputSummary: "",
                InputTokens: 10,
                OutputTokens: 5,
                TotalTokens: 15,
                ErrorCode: "stopped",
                StartedUtc: now + 3,
                CompletedUtc: now + 40,
                UpdatedUtc: now + 40));

            _ = store.UpsertWorkAgentRun(new WorkAgentRunRecord(
                Id: "run-child-failed",
                ProjectId: projectId,
                TaskId: taskId,
                ThreadId: "thread-a",
                ParentAgentRunId: "run-root",
                RoleName: "Failed Subagent",
                Objective: "Broken tool",
                Provider: "gemini",
                ConnectionId: "conn-gem",
                Model: "gemini-pro",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                Status: WorkAgentRunStatus.Failed,
                ReasoningTrace: "Failed",
                ToolOutputSummary: "",
                InputTokens: 12,
                OutputTokens: 4,
                TotalTokens: 16,
                ErrorCode: "tool_error",
                StartedUtc: now + 4,
                CompletedUtc: now + 45,
                UpdatedUtc: now + 45));

            // Activity stream auto-sequence & update preservation
            var act1 = store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: "act-1",
                ProjectId: projectId,
                TaskId: taskId,
                ThreadId: "thread-a",
                TurnId: "turn-1",
                AgentRunId: "run-root",
                SequenceOrder: 0,
                Kind: WorkActivityKind.Thinking,
                Title: "Thinking",
                Summary: "Analyzing codebase",
                BodyText: "Initial reasoning...",
                TargetPath: null,
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "running",
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: now,
                UpdatedUtc: now));
            var act2 = store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: "act-2",
                ProjectId: projectId,
                TaskId: taskId,
                ThreadId: "thread-a",
                TurnId: "turn-1",
                AgentRunId: "run-root",
                SequenceOrder: 0,
                Kind: WorkActivityKind.Edit,
                Title: "Edited Calculator.cs",
                Summary: "+8 -2",
                BodyText: "Updated Add()",
                TargetPath: "src/Calculator.cs",
                LinesAdded: 8,
                LinesRemoved: 2,
                Status: "completed",
                IsCollapsedByDefault: true,
                StagedChangeId: "sc-demo",
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: now + 5,
                UpdatedUtc: now + 5));
            Require(act1.SequenceOrder == 1 && act2.SequenceOrder == 2,
                $"Expected auto sequence orders 1 and 2, got {act1.SequenceOrder} and {act2.SequenceOrder}.");

            // Updating act-1 with SequenceOrder=0 must preserve SequenceOrder == 1
            var act1Updated = store.UpsertWorkActivityItem(act1 with { BodyText = "Expanded reasoning", SequenceOrder = 0 });
            Require(act1Updated.SequenceOrder == 1 && act1Updated.BodyText == "Expanded reasoning",
                "UpsertWorkActivityItem altered existing SequenceOrder on update.");

            // UI Panel state clamping ([240.0, 1400.0]) & 4-view NormalizeInspectorView persistence
            foreach (var (rawView, expectedView) in new (string? Raw, string Expected)[]
            {
                ("preview", "preview"),
                ("document-preview", "preview"),
                ("document_preview", "preview"),
                ("doc_preview", "preview"),
                ("doc-preview", "preview"),
                ("files", "files"),
                ("explorer", "files"),
                ("tree", "files"),
                ("search", "files"),
                ("library", "files"),
                ("changes", "changes"),
                ("diff", "changes"),
                ("activity", "activity"),
                ("agents", "activity"),
                ("terminal", "activity"),
                (null, "files"),
                ("", "files"),
                ("   ", "files"),
                ("legacy_unknown_tab", "files")
            })
            {
                string actualView = WorkspaceStore.NormalizeInspectorView(rawView);
                Require(actualView == expectedView,
                    $"NormalizeInspectorView('{rawView ?? "<null>"}') returned '{actualView}', expected '{expectedView}'.");
            }

            var panelUndersized = store.UpsertWorkUiPanelState(new WorkUiPanelState("project:" + projectId + ":min", 120.0, "explorer", true, now));
            Require(panelUndersized is { DockWidth: 240.0, ActiveTab: "files", IsDockOpen: true },
                "WorkUiPanelState did not clamp undersized DockWidth to 240 or normalize 'explorer' -> 'files'.");

            var panelInvalid = store.UpsertWorkUiPanelState(new WorkUiPanelState("project:" + projectId + ":nan", double.NaN, "agents", false, now));
            Require(panelInvalid is { DockWidth: 396.0, ActiveTab: "activity", IsDockOpen: false },
                "WorkUiPanelState did not default NaN DockWidth to 396 or normalize 'agents' -> 'activity'.");

            var panelDocPreview = store.UpsertWorkUiPanelState(new WorkUiPanelState("project:" + projectId + ":doc", 1200.0, "document-preview", true, now));
            Require(panelDocPreview is { DockWidth: 1200.0, ActiveTab: "preview", IsDockOpen: true },
                "WorkUiPanelState did not preserve widened 1200.0 DockWidth or normalize 'document-preview' -> 'preview'.");

            var panelSaved = store.UpsertWorkUiPanelState(new WorkUiPanelState("project:" + projectId, 2000.0, "diff", true, now));
            Require(panelSaved.DockWidth == 1400.0 && panelSaved.ActiveTab == "changes" && panelSaved.IsDockOpen,
                "WorkUiPanelState did not clamp oversized DockWidth to 1400 or normalize 'diff' -> 'changes'.");
        }

        // Inspect raw SQLite PRAGMA user_version == 3 and presence of all 5 new tables
        string dbPath = Path.Combine(profileDir, "workspace.db");
        using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString()))
        {
            rawConn.Open();
            using (var verCmd = rawConn.CreateCommand())
            {
                verCmd.CommandText = "PRAGMA user_version;";
                long userVer = (long)verCmd.ExecuteScalar()!;
                Require(userVer == 3L, $"Expected PRAGMA user_version == 3, got {userVer}.");
            }

            foreach (string tableName in new[]
            {
                "work_project_policies",
                "work_agent_runs",
                "work_activity_items",
                "work_revision_blobs",
                "work_ui_panel_states"
            })
            {
                using var tblCmd = rawConn.CreateCommand();
                tblCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
                tblCmd.Parameters.AddWithValue("$name", tableName);
                long count = (long)tblCmd.ExecuteScalar()!;
                Require(count == 1L, $"Missing expected additive SQLite table '{tableName}'.");
            }
        }

        // Cold restart: reopen WorkspaceStore (verifying idempotent EnsureAgenticWorkSchema) & reconcile in-flight runs
        using (var reopened = new WorkspaceStore(profileDir))
        {
            Require(reopened.GetWorkExecutionPolicy(projectId) == WorkExecutionPolicy.PlanFirst &&
                    reopened.GetWorkExecutionPolicy(projectId, "thread-a") == WorkExecutionPolicy.AutoWithinProjectScope,
                "Policies did not survive cold restart.");

            var panel = reopened.GetWorkUiPanelState("project:" + projectId);
            Require(panel is { DockWidth: 1400.0, ActiveTab: "changes", IsDockOpen: true },
                "WorkUiPanelState (DockWidth=1400.0, ActiveTab='changes') did not survive cold restart.");

            var panelMinReopened = reopened.GetWorkUiPanelState("project:" + projectId + ":min");
            Require(panelMinReopened is { DockWidth: 240.0, ActiveTab: "files", IsDockOpen: true },
                "Normalized 'files' ActiveTab and 240.0 DockWidth did not survive cold restart.");

            var panelNanReopened = reopened.GetWorkUiPanelState("project:" + projectId + ":nan");
            Require(panelNanReopened is { DockWidth: 396.0, ActiveTab: "activity", IsDockOpen: false },
                "Normalized 'activity' ActiveTab and 396.0 DockWidth did not survive cold restart.");

            var panelDocReopened = reopened.GetWorkUiPanelState("project:" + projectId + ":doc");
            Require(panelDocReopened is { DockWidth: 1200.0, ActiveTab: "preview", IsDockOpen: true },
                "Normalized 'preview' ActiveTab and 1200.0 DockWidth did not survive cold restart.");

            int reconciled = reopened.ReconcileAgenticWorkState(projectId, taskId);
            Require(reconciled == 2, $"Expected 2 in-flight agent runs reconciled, got {reconciled}.");

            var rootRun = reopened.GetWorkAgentRun("run-root")!;
            var waitRun = reopened.GetWorkAgentRun("run-child-wait")!;
            var doneRun = reopened.GetWorkAgentRun("run-child-done")!;
            var stoppedRun = reopened.GetWorkAgentRun("run-child-stopped")!;
            var failedRun = reopened.GetWorkAgentRun("run-child-failed")!;

            Require(rootRun.Status == WorkAgentRunStatus.Interrupted && rootRun.CompletedUtc is not null && rootRun.TotalTokens == 165,
                "Running root agent run was not marked interrupted with CompletedUtc and computed TotalTokens.");
            Require(waitRun.Status == WorkAgentRunStatus.Interrupted && waitRun.CompletedUtc is not null,
                "WaitingApproval child agent run was not marked interrupted.");
            Require(doneRun.Status == WorkAgentRunStatus.Completed && doneRun.CompletedUtc == doneRun.UpdatedUtc,
                "Completed child agent run was mutated by ReconcileAgenticWorkState.");
            Require(stoppedRun.Status == WorkAgentRunStatus.Stopped,
                "Stopped child agent run was mutated by ReconcileAgenticWorkState.");
            Require(failedRun.Status == WorkAgentRunStatus.Failed && failedRun.ErrorCode == "tool_error",
                "Failed child agent run was mutated by ReconcileAgenticWorkState.");

            var activities = reopened.ListWorkActivityItems(projectId, taskId, "thread-a");
            Require(activities.Count == 2 && activities[0].Status == "interrupted" && activities[1].Status == "completed",
                "Running activity item was not marked interrupted on ReconcileAgenticWorkState.");
        }
    }

    // ==================== 3. Revision Blobs, Cold Restart & Adaptive Diffs ====================

    private static void CheckRevisionBlobsColdRestartAndAdaptiveDiffs(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string codeRoot = Path.Combine(sandbox, "code-repo");
        string docRoot = Path.Combine(sandbox, "doc-folder");
        string outsideDir = Path.Combine(sandbox, "outside");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(codeRoot, "src"));
        Directory.CreateDirectory(Path.Combine(codeRoot, "assets"));
        Directory.CreateDirectory(docRoot);
        Directory.CreateDirectory(outsideDir);

        File.WriteAllText(Path.Combine(codeRoot, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />\n", Utf8NoBom);
        string calcPath = Path.Combine(codeRoot, "src", "Calculator.cs");
        const string calcV1 = "namespace Demo;\npublic static class Calculator\n{\n    public static int Add(int a, int b) => a + b;\n}\n";
        const string calcV2 = "namespace Demo;\npublic static class Calculator\n{\n    public static int Add(int a, int b) => checked(a + b);\n    public static int Sub(int a, int b) => a - b;\n}\n";
        const string calcV3 = "namespace Demo;\npublic static class Calculator\n{\n    public static int Add(int a, int b) => checked(a + b);\n    public static int Multiply(int a, int b) => checked(a * b);\n}\n";
        const string calcDiskV4 = "namespace Demo;\n// Uncommitted working-tree tweak\npublic static class Calculator\n{\n    public static int Add(int a, int b) => checked(a + b);\n    public static int Multiply(int a, int b) => checked(a * b);\n}\n";
        File.WriteAllText(calcPath, calcV1, Utf8NoBom);

        string binPath = Path.Combine(codeRoot, "assets", "icon.bin");
        byte[] binV1 = [0x89, 0x50, 0x4E, 0x47, 0x00, 0xFF, 0x10, 0x20];
        byte[] binV2 = [0x89, 0x50, 0x4E, 0x47, 0x00, 0xFE, 0x30, 0x40, 0x50, 0x60];
        File.WriteAllBytes(binPath, binV1);

        string guidePath = Path.Combine(docRoot, "guide.md");
        const string guideV1 = "# Onboarding Guide\n\nWelcome to the initial draft of the workspace handbook for new contributors.\n";
        const string guideV2 = "# Onboarding Guide\n\nWelcome to the published edition of the workspace handbook for all engineers.\n\nSecond paragraph added with clear review notes.\n";
        File.WriteAllText(guidePath, guideV1, Utf8NoBom);

        string escapeJunc = Path.Combine(codeRoot, "escape_junc");
        CreateDirectoryJunction(escapeJunc, outsideDir);

        string codeProjectId;
        string docProjectId;

        try
        {
            using (var store = new WorkspaceStore(profileDir))
            {
                // Verify > 4 MiB blob is skipped without throwing
                byte[] oversized = new byte[WorkspaceStore.MaxRevisionBlobBytes + 32];
                oversized[0] = (byte)'X';
                string oversizedSha = Convert.ToHexStringLower(SHA256.HashData(oversized));
                store.SaveRevisionBlob(oversizedSha, oversized, isUtf8Text: true);
                Require(!store.HasRevisionBlob(oversizedSha), "Oversized (> 4 MiB) blob should not be stored.");

                var codeProj = store.CreateProject("Code Repo", codeRoot);
                var docProj = store.CreateProject("Docs Folder", docRoot);
                codeProjectId = codeProj.Id;
                docProjectId = docProj.Id;

                var tools = new WorkFileTools(store);
                tools.RecordGrant(codeProjectId, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
                tools.RecordGrant(docProjectId, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

                // Stage V2 on untracked Calculator.cs -> verify baseline vs staged BEFORE commit
                var scCalcV2 = tools.StageFileChange(codeProjectId, "src/Calculator.cs", calcV2);
                var preCommitDiff = tools.CompareFileRevisions(
                    codeProjectId,
                    "src/Calculator.cs",
                    "baseline",
                    "staged",
                    layout: WorkDiffLayoutKind.SideBySide);
                Require(preCommitDiff.PresentationKind == WorkDiffPresentationKind.Coding &&
                        preCommitDiff.Layout == WorkDiffLayoutKind.SideBySide &&
                        preCommitDiff.LinesAdded == 2 &&
                        preCommitDiff.LinesRemoved == 1 &&
                        preCommitDiff.SideBySideRows.Any(r => r.Kind == WorkDiffLineKind.Modified) &&
                        preCommitDiff.SideBySideRows.Any(r => r.Kind == WorkDiffLineKind.Added),
                    "Pre-commit baseline vs staged SideBySide diff failed on untracked Calculator.cs.");

                var commitV2 = tools.CommitStagedChange(scCalcV2.Id);
                Require(commitV2.RevisionNumber == 2, $"Expected RevisionNumber == 2 on first commit of existing file, got {commitV2.RevisionNumber}.");

                var scCalcV3 = tools.StageFileChange(codeProjectId, "src/Calculator.cs", calcV3);
                var commitV3 = tools.CommitStagedChange(scCalcV3.Id);
                Require(commitV3.RevisionNumber == 3, $"Expected RevisionNumber == 3 on second commit, got {commitV3.RevisionNumber}.");

                // External working-tree edit to V4 on disk (so disk != rev:1, rev:2, rev:3)
                File.WriteAllText(calcPath, calcDiskV4, Utf8NoBom);

                // Binary V1 -> V2 commit
                var scBin = tools.StageFileChangeBytes(codeProjectId, "assets/icon.bin", binV2);
                var commitBin = tools.CommitStagedChange(scBin.Id);
                Require(commitBin.RevisionNumber == 2, "Expected binary file commit to reach RevisionNumber == 2.");

                // Document V1 -> V2 commit
                var scDoc = tools.StageFileChange(docProjectId, "guide.md", guideV2);
                var commitDoc = tools.CommitStagedChange(scDoc.Id);
                Require(commitDoc.RevisionNumber == 2, "Expected document file commit to reach RevisionNumber == 2.");
            }

            // Cold restart: reopen brand-new WorkspaceStore and diff historical revisions
            using (var reopened = new WorkspaceStore(profileDir))
            {
                var tools = new WorkFileTools(reopened);

                // rev:1 vs rev:2 (both overwritten by rev:3 and V4 on disk!)
                var diff12 = tools.CompareFileRevisions(codeProjectId, "src/Calculator.cs", "rev:1", "rev:2");
                Require(diff12.PresentationKind == WorkDiffPresentationKind.Coding &&
                        diff12.LeftRevisionNumber == 1 &&
                        diff12.RightRevisionNumber == 2 &&
                        diff12.LinesAdded == 2 &&
                        diff12.LinesRemoved == 1 &&
                        diff12.UnifiedDiffText.Contains("-    public static int Add(int a, int b) => a + b;", StringComparison.Ordinal) &&
                        diff12.UnifiedDiffText.Contains("+    public static int Sub(int a, int b) => a - b;", StringComparison.Ordinal) &&
                        diff12.Revisions.Count == 3 &&
                        diff12.Revisions.All(r => r.HasSnapshot),
                    "Cold-restart rev:1 vs rev:2 diff failed.");

                // rev:2 vs rev:3 in SideBySide layout (Sub removed/modified -> Multiply)
                var diff23 = tools.CompareFileRevisions(
                    codeProjectId,
                    "src/Calculator.cs",
                    "rev:2",
                    "rev:3",
                    layout: WorkDiffLayoutKind.SideBySide);
                Require(diff23.LinesAdded == 1 &&
                        diff23.LinesRemoved == 1 &&
                        diff23.SideBySideRows.Any(r => r.Kind == WorkDiffLineKind.Modified &&
                                                       r.LeftText.Contains("Sub", StringComparison.Ordinal) &&
                                                       r.RightText.Contains("Multiply", StringComparison.Ordinal)),
                    "Cold-restart rev:2 vs rev:3 SideBySide Modified row mismatch.");

                // rev:2 vs live disk (V4)
                var diff2Disk = tools.CompareFileRevisions(codeProjectId, "src/Calculator.cs", "rev:2", "disk");
                Require(diff2Disk.RightLabel == "disk" &&
                        diff2Disk.LinesAdded == 2 &&
                        diff2Disk.LinesRemoved == 1 &&
                        diff2Disk.UnifiedDiffText.Contains("+// Uncommitted working-tree tweak", StringComparison.Ordinal),
                    "Cold-restart rev:2 vs disk diff mismatch.");

                // Document prose diff (word-level [-removed-] and {+added+} highlights)
                var docDiff = tools.CompareFileRevisions(docProjectId, "guide.md", "rev:1", "rev:2");
                Require(docDiff.PresentationKind == WorkDiffPresentationKind.Document &&
                        docDiff.ParagraphsChanged >= 2 &&
                        docDiff.WordsAdded > 0 &&
                        docDiff.WordsRemoved > 0 &&
                        docDiff.DocumentReadableDiffText.Contains("[-initial draft-]", StringComparison.Ordinal) &&
                        docDiff.DocumentReadableDiffText.Contains("{+published edition+}", StringComparison.Ordinal) &&
                        docDiff.DocumentReadableDiffText.Contains("Second paragraph added", StringComparison.Ordinal),
                    $"Document readable diff did not render inline word deltas:\n{docDiff.DocumentReadableDiffText}");

                // Presentation override (Document -> Coding)
                var docForcedCoding = tools.CompareFileRevisions(
                    docProjectId,
                    "guide.md",
                    "rev:1",
                    "rev:2",
                    presentationOverride: WorkDiffPresentationKind.Coding);
                Require(docForcedCoding.PresentationKind == WorkDiffPresentationKind.Coding &&
                        docForcedCoding.DocumentReadableDiffText == "",
                    "Presentation override to Coding was not honored.");

                // Binary metadata fallback without garbled NUL bytes
                var binDiff = tools.CompareFileRevisions(codeProjectId, "assets/icon.bin", "rev:1", "rev:2");
                Require(binDiff.PresentationKind == WorkDiffPresentationKind.Binary &&
                        binDiff.SideBySideRows.Count == 0 &&
                        !binDiff.UnifiedDiffText.Contains('\0') &&
                        binDiff.UnifiedDiffText.Contains("8 bytes", StringComparison.Ordinal) &&
                        binDiff.UnifiedDiffText.Contains("10 bytes", StringComparison.Ordinal) &&
                        binDiff.UnifiedDiffText.Contains(binDiff.LeftSha256, StringComparison.Ordinal),
                    "Binary revision diff did not emit clean metadata summary.");

                // Escape rejection
                RequireScopeEscape(
                    () => tools.CompareFileRevisions(codeProjectId, "../outside/secret.txt", "baseline", "disk"),
                    "Parent escape CompareFileRevisions");
                RequireScopeEscape(
                    () => tools.CompareFileRevisions(codeProjectId, "escape_junc/secret.txt", "baseline", "disk"),
                    "Junction escape CompareFileRevisions");
            }
        }
        finally
        {
            SafeUnlinkJunction(escapeJunc);
        }
    }

    // ==================== 4. Changes Summary, Apply, Revert, Conflict & Junction Guard ====================

    private static void CheckProjectChangesApplyRevertConflictAndJunctionGuard(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string docWsRoot = Path.Combine(sandbox, "doc-ws");
        string outsideDir = Path.Combine(sandbox, "outside");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsRoot, "src"));
        Directory.CreateDirectory(docWsRoot);
        Directory.CreateDirectory(outsideDir);

        File.WriteAllText(Path.Combine(wsRoot, "Demo.slnx"), "<Solution />\n", Utf8NoBom);
        string appPath = Path.Combine(wsRoot, "src", "App.cs");
        const string appOrig = "public class App\n{\n    public int Version => 1;\n}\n";
        const string appV2 = "public class App\n{\n    public int Version => 2;\n    public string Name => \"Kittex\";\n}\n";
        const string appV3 = "public class App\n{\n    public int Version => 3;\n    public string Name => \"Kittex M5\";\n}\n";
        File.WriteAllText(appPath, appOrig, Utf8NoBom);
        File.WriteAllText(Path.Combine(docWsRoot, "notes.md"), "# Notes\n\nParagraph one.\n", Utf8NoBom);

        using var store = new WorkspaceStore(profileDir);
        var proj = store.CreateProject("Changes Proj", wsRoot);
        var docProj = store.CreateProject("Doc Changes Proj", docWsRoot);
        var tools = new WorkFileTools(store);
        tools.RecordGrant(proj.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

        Require(tools.GetProjectChangesSummary(proj.Id).ProjectKind == WorkDiffPresentationKind.Coding,
            "Expected Coding ProjectKind for repo with .slnx.");
        Require(tools.GetProjectChangesSummary(docProj.Id).ProjectKind == WorkDiffPresentationKind.Document,
            "Expected Document ProjectKind for markdown-only folder.");

        // Stage existing edit + stage brand-new file + stage discardable edit
        var scMod = tools.StageFileChange(proj.Id, "src/App.cs", appV2);
        var scNew = tools.StageFileChange(proj.Id, "src/Helper.cs", "public static class Helper {}\n");
        var scDiscard = tools.StageFileChange(proj.Id, "src/Temp.cs", "// discard me\n");

        var summaryStaged = tools.GetProjectChangesSummary(proj.Id);
        Require(summaryStaged.TouchedFilesCount == 3 &&
                summaryStaged.TotalLinesAdded == (2 + 1 + 1) &&
                summaryStaged.TotalLinesRemoved == 1,
            $"Unexpected staged summary counts: touched={summaryStaged.TouchedFilesCount}, +{summaryStaged.TotalLinesAdded}/-{summaryStaged.TotalLinesRemoved}.");

        // Revert staged change -> discards staging temp file without touching disk
        var revertStaged = tools.RevertChangeById(proj.Id, scDiscard.Id);
        Require(revertStaged.Succeeded && revertStaged.Status == "denied" && !File.Exists(scDiscard.StagingFilePath),
            "RevertChangeById on staged change did not discard staging file.");
        Require(tools.GetProjectChangesSummary(proj.Id).TouchedFilesCount == 2,
            "Reverted staged change still counted in TouchedFilesCount.");

        // Apply single + ApplyAll remaining
        var applyMod = tools.ApplyStagedChangeById(proj.Id, scMod.Id);
        Require(applyMod.Succeeded && applyMod.Status == "committed" && applyMod.RevisionNumber == 2,
            "ApplyStagedChangeById failed to commit existing file edit.");

        var applyAll = tools.ApplyAllStagedChanges(proj.Id);
        Require(applyAll.Succeeded && applyAll.Results.Count == 1 && applyAll.Results[0].RevisionNumber == 1,
            "ApplyAllStagedChanges failed to commit remaining brand-new file.");
        string helperPath = Path.Combine(wsRoot, "src", "Helper.cs");
        Require(File.Exists(helperPath), "Brand-new Helper.cs was not written to disk.");

        // Revert committed brand-new file (file_existed_before == false) -> deletes file cleanly
        var revertNew = tools.RevertChangeById(proj.Id, scNew.Id);
        Require(revertNew.Succeeded && revertNew.Status == "undone" && !File.Exists(helperPath),
            "Reverting committed brand-new file did not delete newly created Helper.cs.");

        // Concurrent modification guard on committed undo
        File.WriteAllText(appPath, "// External edit causing conflict\n", Utf8NoBom);
        RequireDomainError(
            () => tools.RevertChangeById(proj.Id, scMod.Id),
            "concurrent_modification",
            "RevertChangeById must reject external modification with concurrent_modification");
        File.WriteAllText(appPath, appV2, Utf8NoBom);

        // Second edit V2 -> V3 committed + V4 staged, then RevertAllChanges unwinds LIFO back to appOrig!
        var scV3 = tools.StageFileChange(proj.Id, "src/App.cs", appV3);
        _ = tools.ApplyStagedChangeById(proj.Id, scV3.Id);
        _ = tools.StageFileChange(proj.Id, "src/App.cs", "// V4 staged\n");

        var revertAll = tools.RevertAllChanges(proj.Id);
        Require(revertAll.Succeeded &&
                revertAll.Summary.TouchedFilesCount == 0 &&
                revertAll.Summary.TotalLinesAdded == 0 &&
                revertAll.Summary.TotalLinesRemoved == 0 &&
                File.ReadAllText(appPath, Utf8NoBom) == appOrig,
            "RevertAllChanges did not unwind multi-revision edits LIFO back to original baseline.");

        // TOCTOU NTFS junction swap after staging must be blocked with outside_workspace_scope on Apply & Revert
        string subDir = Path.Combine(wsRoot, "swap_sub");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "target.txt"), "safe\n", Utf8NoBom);
        var scSwap = tools.StageFileChange(proj.Id, "swap_sub/target.txt", "hijack\n");
        Directory.Delete(subDir, recursive: true);
        CreateDirectoryJunction(subDir, outsideDir);
        try
        {
            RequireScopeEscape(() => tools.ApplyStagedChangeById(proj.Id, scSwap.Id), "ApplyStagedChangeById junction swap");
            RequireScopeEscape(() => tools.RevertChangeById(proj.Id, scSwap.Id), "RevertChangeById junction swap");
        }
        finally
        {
            SafeUnlinkJunction(subDir);
        }
    }

    // ==================== 5. Project Tree, Quick Preview & @-Mentions ====================

    private static void CheckProjectTreePreviewAndMentions(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string outsideDir = Path.Combine(sandbox, "outside");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsRoot, "src", "deep"));
        Directory.CreateDirectory(Path.Combine(wsRoot, "docs"));
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "secret.txt"), "top secret\n", Utf8NoBom);

        // Excluded directories
        foreach (string excluded in new[] { ".git", "bin", "obj", ".dotnet", "node_modules", ".kittex-trash" })
        {
            string dir = Path.Combine(wsRoot, excluded);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "ignored.txt"), "skip me\n", Utf8NoBom);
        }

        File.WriteAllText(Path.Combine(wsRoot, "README.md"), "# Project Readme\nLine 2\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "src", "Program.cs"), "Console.WriteLine(1);\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "src", "deep", "Leaf.cs"), "class Leaf {}\n", Utf8NoBom);
        File.WriteAllBytes(Path.Combine(wsRoot, "docs", "blob.dat"), [0x00, 0xFF, 0xAA, 0x55]);

        string escapeJunc = Path.Combine(wsRoot, "escape_junc");
        string cycleJunc = Path.Combine(wsRoot, "src", "cycle_self");
        CreateDirectoryJunction(escapeJunc, outsideDir);
        CreateDirectoryJunction(cycleJunc, Path.Combine(wsRoot, "src"));

        string projectId;
        try
        {
            using (var store = new WorkspaceStore(profileDir))
            {
                var proj = store.CreateProject("Tree & Mention Proj", wsRoot);
                projectId = proj.Id;
                var tools = new WorkFileTools(store);
                tools.RecordGrant(projectId, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
                tools.RecordGrant(projectId, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

                // Read README.md, modify Program.cs (committed), stage NewStaged.cs
                _ = tools.ReadProjectPath(projectId, "README.md");
                var scProg = tools.StageFileChange(projectId, "src/Program.cs", "Console.WriteLine(2);\nConsole.WriteLine(3);\n");
                _ = tools.CommitStagedChange(scProg.Id);
                _ = tools.StageFileChange(projectId, "src/NewStaged.cs", "class NewStaged {}\n");

                var tree = tools.BuildProjectTree(projectId);
                // Top-level directories first (docs, src), then README.md; excluded dirs & escape_junc absent!
                Require(tree.Nodes.Count == 3 &&
                        tree.Nodes[0].IsDirectory && tree.Nodes[0].Name == "docs" &&
                        tree.Nodes[1].IsDirectory && tree.Nodes[1].Name == "src" &&
                        !tree.Nodes[2].IsDirectory && tree.Nodes[2].Name == "README.md",
                    $"Unexpected top-level tree ordering or entries: {string.Join(", ", tree.Nodes.Select(n => n.Name))}");

                var readmeNode = tree.Nodes[2];
                Require(readmeNode.WasRead && readmeNode.ChangeState == "none",
                    "README.md tree node should report WasRead=true and ChangeState=none.");

                var srcNode = tree.Nodes[1];
                var progNode = srcNode.Children.Single(n => n.Name == "Program.cs");
                var stagedNode = srcNode.Children.Single(n => n.Name == "NewStaged.cs");
                Require(progNode.ChangeState == "modified" && progNode.LinesAdded == 2 && progNode.LinesRemoved == 1,
                    "Program.cs tree node did not report modified +2/-1.");
                Require(stagedNode.ChangeState == "staged" && stagedNode.LinesAdded == 1 && stagedNode.LinesRemoved == 0,
                    "Uncommitted NewStaged.cs did not appear in tree with ChangeState=staged.");

                // Filter & maxDepth checks
                var filtered = tools.BuildProjectTree(projectId, filter: "Leaf");
                Require(filtered.Nodes.Count == 1 && filtered.Nodes[0].Name == "src",
                    "Filter 'Leaf' did not prune non-matching branches.");

                var shallow = tools.BuildProjectTree(projectId, maxDepth: 1);
                Require(shallow.Nodes.All(n => n.Children.Count == 0),
                    "maxDepth=1 should not populate grandchildren.");

                // Quick file preview
                var textPrev = tools.PreviewProjectFile(projectId, "README.md");
                var binPrev = tools.PreviewProjectFile(projectId, "docs/blob.dat");
                Require(textPrev.PreviewKind == "text" && textPrev.TextPreview.Contains("Project Readme", StringComparison.Ordinal),
                    "Text PreviewProjectFile failed.");
                Require(binPrev.PreviewKind == "binary" && binPrev.TextPreview == "",
                    "Binary PreviewProjectFile failed.");

                // @-mention insertion + UTF-16 surrogate-pair safety + scope escape checks
                var m1 = tools.InsertProjectMention(projectId, @"src\Program.cs", "Please inspect@", 15);
                Require(m1.MentionToken == "@src/Program.cs" && m1.UpdatedDraft == "Please inspect@ @src/Program.cs ",
                    $"Unexpected non-trigger '@' mention result: '{m1.UpdatedDraft}'");

                var mTrigger = tools.InsertProjectMention(projectId, @"src\Program.cs", "Please inspect @", 16);
                Require(mTrigger.UpdatedDraft == "Please inspect @src/Program.cs " && mTrigger.NewCaretIndex == mTrigger.UpdatedDraft.Length,
                    $"Trigger '@' replacement failed: '{mTrigger.UpdatedDraft}'");

                // Emoji 🚀 is 2 UTF-16 code units at indices 4 and 5 in "Fix 🚀bug"; passing caretIndex=5 must not split surrogate pair!
                const string emojiDraft = "Fix \U0001F680bug";
                Require(char.IsHighSurrogate(emojiDraft[4]) && char.IsLowSurrogate(emojiDraft[5]), "Emoji test fixture sanity check.");
                var mEmoji = tools.InsertProjectMention(projectId, "README.md", emojiDraft, caretIndex: 5);
                Require(IsValidUtf16(mEmoji.UpdatedDraft) && mEmoji.UpdatedDraft.Contains("\U0001F680", StringComparison.Ordinal),
                    "InsertProjectMention split UTF-16 surrogate pair!");

                RequireScopeEscape(() => tools.InsertProjectMention(projectId, "../outside/secret.txt", "", 0), "Parent escape mention");
                RequireScopeEscape(() => tools.InsertProjectMention(projectId, "escape_junc/secret.txt", "", 0), "Junction escape mention");
                RequireScopeEscape(() => tools.InsertProjectMention(projectId, "README.md:ads", "", 0), "ADS colon mention");
                RequireScopeEscape(() => tools.InsertProjectMention(projectId, ".kittex-trash/ignored.txt", "", 0), "Trash path mention");
            }

            // Cold restart: verify WasRead persists across store reopen
            using (var reopened = new WorkspaceStore(profileDir))
            {
                var tools = new WorkFileTools(reopened);
                var treeAfterRestart = tools.BuildProjectTree(projectId);
                var readmeAfterRestart = treeAfterRestart.Nodes.Single(n => n.Name == "README.md");
                Require(readmeAfterRestart.WasRead, "WasRead indicator on README.md did not survive cold restart.");
            }
        }
        finally
        {
            SafeUnlinkJunction(cycleJunc);
            SafeUnlinkJunction(escapeJunc);
        }
    }

    // ==================== 6. Live Streaming Bounded Command Output & Child-Process Tree Stop ====================

    private static async Task CheckLiveStreamingBoundedCommandOutputAndChildStopAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        string childPidFile = Path.Combine(wsRoot, "child.pid");
        string psExe = ResolvePowerShellExecutable();

        using var store = new WorkspaceStore(profileDir);
        var proj = store.CreateProject("Live Cmd Proj", wsRoot);
        var tools = new WorkFileTools(store);
        tools.RecordGrant(proj.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

        await using var runner = new WorkCommandRunner(store, tools);
        var receivedDeltas = new ConcurrentQueue<WorkCommandLiveDelta>();
        runner.LiveOutputReceived += (_, delta) => receivedDeltas.Enqueue(delta);

        // Part A: Live snapshot, LiveOutputReceived event, interim SQLite flush BEFORE exit, and child-tree kill
        string liveScript =
            $"$child = Start-Process -FilePath '{psExe.Replace("'", "''")}' -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 30' -PassThru -WindowStyle Hidden; " +
            $"[System.IO.File]::WriteAllText('{childPidFile.Replace("'", "''")}', $child.Id.ToString()); " +
            "[Console]::Out.WriteLine('LIVE_STDOUT_ALPHA'); [Console]::Out.Flush(); " +
            "[Console]::Error.WriteLine('LIVE_STDERR_BETA'); [Console]::Error.Flush(); " +
            "Start-Sleep -Seconds 30; " +
            "[Console]::Out.WriteLine('NEVER_REACHED');";

        var preview = runner.CreatePreview(
            projectId: proj.Id,
            executable: psExe,
            arguments: ["-NoProfile", "-NonInteractive", "-Command", liveScript],
            workingDirectory: ".",
            expectedEffects: "Stream live output and spawn child sleeper",
            timeoutMs: 30_000,
            maxOutputBytes: 65_536);

        var started = runner.Start(preview.CommandRunId);
        Require(started.Pid > 0, "Expected running process PID > 0.");

        // Poll until live snapshot AND SQLite work_command_runs both show LIVE_STDOUT_ALPHA while STILL running
        var sw = Stopwatch.StartNew();
        bool sawLiveSnapshot = false;
        bool sawInterimSqliteFlush = false;
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            var snap = runner.GetLiveCommandSnapshot(preview.CommandRunId);
            if (snap is { IsRunning: true } &&
                snap.StdoutText.Contains("LIVE_STDOUT_ALPHA", StringComparison.Ordinal) &&
                snap.StderrText.Contains("LIVE_STDERR_BETA", StringComparison.Ordinal))
            {
                sawLiveSnapshot = true;
            }

            var dbRow = store.GetWorkCommandRun(preview.CommandRunId);
            if (dbRow is { Status: WorkCommandStatus.Running } &&
                dbRow.Stdout.Contains("LIVE_STDOUT_ALPHA", StringComparison.Ordinal) &&
                dbRow.Stderr.Contains("LIVE_STDERR_BETA", StringComparison.Ordinal) &&
                File.Exists(childPidFile))
            {
                sawInterimSqliteFlush = true;
            }

            if (sawLiveSnapshot && sawInterimSqliteFlush)
                break;

            await Task.Delay(40);
        }

        Require(sawLiveSnapshot, "GetLiveCommandSnapshot did not expose live stdout/stderr while command was still running.");
        Require(sawInterimSqliteFlush, "Interim SQLite flush did not update work_command_runs while command was still running.");
        Require(receivedDeltas.Any(d => d.CommandRunId == preview.CommandRunId && d.StreamName == "stdout" && d.DeltaText.Contains("LIVE_STDOUT_ALPHA", StringComparison.Ordinal)) &&
                receivedDeltas.Any(d => d.CommandRunId == preview.CommandRunId && d.StreamName == "stderr" && d.DeltaText.Contains("LIVE_STDERR_BETA", StringComparison.Ordinal)),
            "LiveOutputReceived did not emit stdout and stderr deltas.");

        int childPid = int.Parse(File.ReadAllText(childPidFile).Trim());
        var cancelRes = await runner.CancelAsync(preview.CommandRunId);
        Require(cancelRes.StoppedProcess &&
                cancelRes.CommandRun.Status == WorkCommandStatus.Cancelled &&
                !cancelRes.CommandRun.Stdout.Contains("NEVER_REACHED", StringComparison.Ordinal),
            "CancelAsync did not stop running command cleanly.");

        // Verify spawned child process was also killed by entireProcessTree
        bool childExited = await WaitForPidExitAsync(childPid, TimeSpan.FromSeconds(5));
        Require(childExited, $"Child process PID {childPid} survived parent CancelAsync process-tree kill.");

        // Part B: MaxOutputBytes truncation with multi-byte UTF-8 safety
        string utf8FloodScript = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8; 1..40 | ForEach-Object { [Console]::Out.Write('Café🚀Line_') }";
        var truncPreview = runner.CreatePreview(
            projectId: proj.Id,
            executable: psExe,
            arguments: ["-NoProfile", "-NonInteractive", "-Command", utf8FloodScript],
            workingDirectory: ".",
            expectedEffects: "Verify UTF-8 safe MaxOutputBytes truncation",
            timeoutMs: 15_000,
            maxOutputBytes: 128);

        var truncRun = await runner.RunAsync(truncPreview.CommandRunId);
        var postSnap = runner.GetLiveCommandSnapshot(truncPreview.CommandRunId)!;
        Require(truncRun.OutputTruncated &&
                postSnap.OutputTruncated &&
                postSnap.StdoutTruncated &&
                !postSnap.IsRunning &&
                Utf8NoBom.GetByteCount(truncRun.Stdout) <= 128 &&
                !truncRun.Stdout.Contains('\uFFFD') &&
                IsValidUtf16(truncRun.Stdout),
            "Bounded MaxOutputBytes truncation failed or corrupted multi-byte UTF-8 boundary.");
    }

    // ==================== Helpers ====================

    private static string ResolvePowerShellExecutable()
    {
        string sysPs = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        return File.Exists(sysPs) ? sysPs : "powershell.exe";
    }

    private static async Task<bool> WaitForPidExitAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                    return true;
            }
            catch (ArgumentException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            await Task.Delay(50);
        }

        try
        {
            using var lingering = Process.GetProcessById(pid);
            if (!lingering.HasExited)
                lingering.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
        }

        return false;
    }

    private static bool IsValidUtf16(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    return false;
                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static void CreateDirectoryJunction(string linkPath, string targetPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(linkPath);
        psi.ArgumentList.Add(targetPath);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch cmd.exe for mklink /J.");
        proc.WaitForExit(10_000);
        Require(proc.ExitCode == 0 && Directory.Exists(linkPath), $"mklink /J failed for '{linkPath}' -> '{targetPath}'.");
    }

    private static void SafeUnlinkJunction(string linkPath)
    {
        try
        {
            if (Directory.Exists(linkPath))
                Directory.Delete(linkPath, recursive: false);
        }
        catch (Exception)
        {
        }
    }

    private static void SafeCleanupScratchRoot(string scratchParent)
    {
        try
        {
            if (Directory.Exists(scratchParent))
                Directory.Delete(scratchParent, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private static string FindRepoRoot()
    {
        string[] seeds = [AppContext.BaseDirectory, Directory.GetCurrentDirectory()];
        foreach (string seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed))
                continue;

            var dir = new DirectoryInfo(Path.GetFullPath(seed));
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Kittex.slnx")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }

        throw new InvalidOperationException("Could not locate Kittex.slnx.");
    }

    private static void RequireScopeEscape(Action action, string context) =>
        RequireDomainError(action, WorkspaceScopeException.DefaultErrorCode, context);

    private static void RequireDomainError(Action action, string expectedErrorCode, string context)
    {
        try
        {
            action();
        }
        catch (WorkspaceException ex) when (string.Equals(ex.ErrorCode, expectedErrorCode, StringComparison.Ordinal))
        {
            return;
        }
        catch (WorkspaceException ex)
        {
            throw new InvalidOperationException(
                $"{context}: expected ErrorCode '{expectedErrorCode}', got '{ex.ErrorCode}' ({ex.Message}).", ex);
        }

        throw new InvalidOperationException($"{context}: expected WorkspaceException('{expectedErrorCode}'), but call succeeded.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
