using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class WorkModeChecks
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task RunAsync()
    {
        string scratchParent = Path.Combine(AppContext.BaseDirectory, "m5-checks-scratch");
        string suiteRoot = Path.Combine(scratchParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(suiteRoot);

        try
        {
            CheckSchemaV2ToV3MigrationAndBackup(Path.Combine(suiteRoot, "01-v2-to-v3-migration"));
            CheckTaskPlansEditableStepsAndPersistentJournal(Path.Combine(suiteRoot, "02-plans-and-journal"));
            await CheckScopedReadsSearchAndNtfsJunctionSafetyAsync(Path.Combine(suiteRoot, "03-scoped-reads-junctions"));
            await CheckGrantsOnceProjectScopeRevokeAndCrossProjectIsolationAsync(Path.Combine(suiteRoot, "04-grants-isolation"));
            CheckStagedDiffsAtomicCommitConcurrentConflictAndUndo(Path.Combine(suiteRoot, "05-diff-commit-undo"));
            await CheckBoundedCommandPreviewTimeoutAndOutputTruncationAsync(Path.Combine(suiteRoot, "06-bounded-commands"));
            await CheckTaskPauseAndLiveChildProcessTreeCancelAsync(Path.Combine(suiteRoot, "07-pause-and-cancel"));
            await CheckCodexNativeApprovalsModernLegacyAndSubprocessAsync(Path.Combine(suiteRoot, "08-codex-approvals"));
            await CheckCrashWindowReconciliationAndAtMostOnceResumeAsync(Path.Combine(suiteRoot, "09-reconcile-resume"));
            await CheckModeSwitchStatePreservationAndFullM5AcceptAsync(Path.Combine(suiteRoot, "10-mode-switch-and-accept"));
            await CheckCompletedStepSingleExecutionAndUndoBackupHygieneAsync(Path.Combine(suiteRoot, "11-completed-step-single-execution"));
            await CheckPairwiseDenyPrecedenceLibraryIsolationAndReconciliationHygieneAsync(Path.Combine(suiteRoot, "12-pairwise-deny-library-reconcile"));
            await CheckInScopeJunctionGrantsMultiRevisionNewUndoAndBoundCheckAsync(Path.Combine(suiteRoot, "13-junction-grants-multi-undo-bound-check"));
            await CheckTier4ResumeFailureCancelledGuardCommandRaceAndCrashGrantLinkageAsync(Path.Combine(suiteRoot, "14-tier4-resume-cancel-race-crash-grant"));
            await CheckTier5DirectCommandLifecycleImmutabilityAndDisposeRaceAsync(Path.Combine(suiteRoot, "15-t5-cmd-race"));
        }
        finally
        {
            SafeCleanupScratchRoot(scratchParent);
        }
    }

    // ==================== 1. Schema v2 -> v3 Migration & Backup ====================

    private static void CheckSchemaV2ToV3MigrationAndBackup(string sandbox)
    {
        Require(WorkspaceStore.CurrentSchemaVersion == 3, $"Expected WorkspaceStore.CurrentSchemaVersion == 3, got {WorkspaceStore.CurrentSchemaVersion}.");
        Require(ChatStore.CurrentSchemaVersion == 4, $"Expected ChatStore.CurrentSchemaVersion == 4, got {ChatStore.CurrentSchemaVersion}.");

        // Fresh v0 -> v3 must not create .bak-v0
        string freshProfile = Path.Combine(sandbox, "fresh-v3");
        Directory.CreateDirectory(freshProfile);
        using (var fresh = new WorkspaceStore(freshProfile))
        {
            _ = fresh.CreateProject("Fresh v3 Project");
            Require(!File.Exists(Path.Combine(freshProfile, "workspace.db.bak-v0")), "Fresh DB must not create workspace.db.bak-v0.");
        }

        // Authentic Schema v2 -> v3 migration with .bak-v2 preservation
        string v2Profile = Path.Combine(sandbox, "v2-upgrade");
        string wsRoot = Path.Combine(sandbox, "v2-ws");
        Directory.CreateDirectory(v2Profile);
        Directory.CreateDirectory(wsRoot);
        string v2DbPath = Path.Combine(v2Profile, "workspace.db");

        using (var v2Conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = v2DbPath,
            Pooling = false
        }.ToString()))
        {
            v2Conn.Open();
            using var cmd = v2Conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                CREATE TABLE workspace_settings (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL);
                CREATE TABLE projects (
                    id TEXT PRIMARY KEY NOT NULL,
                    name TEXT NOT NULL,
                    root_path TEXT,
                    instructions TEXT NOT NULL DEFAULT '',
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );
                CREATE TABLE project_threads (
                    thread_id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                    is_private INTEGER NOT NULL DEFAULT 0,
                    draft TEXT NOT NULL DEFAULT '',
                    title TEXT NOT NULL DEFAULT '',
                    updated_utc INTEGER NOT NULL
                );
                CREATE TABLE library_items (
                    id TEXT PRIMARY KEY NOT NULL,
                    file_name TEXT NOT NULL,
                    media_type TEXT NOT NULL,
                    byte_length INTEGER NOT NULL,
                    sha256 TEXT NOT NULL UNIQUE,
                    blob_path TEXT NOT NULL,
                    created_utc INTEGER NOT NULL
                );
                CREATE TABLE assets (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                    link_kind TEXT NOT NULL,
                    display_label TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    media_type TEXT NOT NULL,
                    byte_length INTEGER NOT NULL,
                    current_sha256 TEXT NOT NULL,
                    current_revision_number INTEGER NOT NULL,
                    current_revision_id TEXT NOT NULL,
                    resolved_path TEXT NOT NULL,
                    library_item_id TEXT REFERENCES library_items(id),
                    health_status TEXT NOT NULL,
                    updated_utc INTEGER NOT NULL
                );
                CREATE TABLE file_revisions (
                    id TEXT PRIMARY KEY NOT NULL,
                    asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                    revision_number INTEGER NOT NULL,
                    sha256 TEXT NOT NULL,
                    byte_length INTEGER NOT NULL,
                    recorded_path TEXT NOT NULL,
                    created_utc INTEGER NOT NULL,
                    UNIQUE(asset_id, revision_number)
                );
                CREATE TABLE annotations (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                    asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                    target_kind TEXT NOT NULL,
                    start_offset INTEGER,
                    end_offset INTEGER,
                    selected_text TEXT,
                    region_x REAL,
                    region_y REAL,
                    region_width REAL,
                    region_height REAL,
                    note TEXT NOT NULL DEFAULT '',
                    source_revision_id TEXT NOT NULL,
                    source_sha256 TEXT NOT NULL,
                    is_stale INTEGER NOT NULL DEFAULT 0,
                    created_utc INTEGER NOT NULL
                );
                CREATE TABLE memories (
                    id TEXT PRIMARY KEY NOT NULL,
                    scope TEXT NOT NULL,
                    project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                    fact_text TEXT NOT NULL,
                    source_kind TEXT NOT NULL,
                    source_id TEXT NOT NULL,
                    source_label TEXT NOT NULL DEFAULT '',
                    is_pinned INTEGER NOT NULL DEFAULT 1,
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );
                CREATE VIRTUAL TABLE workspace_fts USING fts5(project_id UNINDEXED, asset_id UNINDEXED, doc_key UNINDEXED, title, content, tokenize = 'unicode61');
                CREATE VIRTUAL TABLE memory_fts USING fts5(memory_id UNINDEXED, scope UNINDEXED, project_id UNINDEXED, fact_text, source_label, tokenize = 'unicode61');
                CREATE TABLE library_trial_events (
                    id TEXT PRIMARY KEY NOT NULL,
                    event_kind TEXT NOT NULL,
                    project_id TEXT,
                    project_name TEXT NOT NULL DEFAULT '',
                    file_name TEXT NOT NULL DEFAULT '',
                    link_mode_label TEXT NOT NULL DEFAULT '',
                    behavior_summary TEXT NOT NULL,
                    created_utc INTEGER NOT NULL
                );
                INSERT INTO projects (id, name, root_path, instructions, created_utc, updated_utc)
                VALUES ('proj-v2', 'Legacy V2 Project', $root, 'Keep v2 data safe.', 1000, 1000);
                INSERT INTO memories (id, scope, project_id, fact_text, source_kind, source_id, source_label, is_pinned, created_utc, updated_utc)
                VALUES ('mem-v2', 'project', 'proj-v2', 'Legacy v2 pinned fact', 'note', 'src-1', 'V2 Note', 1, 1000, 1000);
                INSERT INTO memory_fts (memory_id, scope, project_id, fact_text, source_label)
                VALUES ('mem-v2', 'project', 'proj-v2', 'Legacy v2 pinned fact', 'V2 Note');
                PRAGMA user_version = 2;
                """;
            cmd.Parameters.AddWithValue("$root", wsRoot);
            cmd.ExecuteNonQuery();
        }

        string bakV2Path = v2DbPath + ".bak-v2";
        DateTime bakWriteTime;

        using (var upgraded = new WorkspaceStore(v2Profile))
        {
            Require(File.Exists(bakV2Path), "Upgrade from v2 to v3 did not create workspace.db.bak-v2.");
            bakWriteTime = File.GetLastWriteTimeUtc(bakV2Path);

            var proj = upgraded.GetProject("proj-v2");
            Require(proj is not null && proj.Name == "Legacy V2 Project", "V2 project row was lost during v3 migration.");
            var memories = upgraded.ListMemories("proj-v2", MemoryScope.Project);
            Require(memories.Count == 1 && memories[0].FactText == "Legacy v2 pinned fact", "V2 memory row was lost during v3 migration.");

            var task = upgraded.CreateWorkTask("proj-v2", null, "Post-upgrade v3 task", [new WorkStepDraft("Verify v3 table")]);
            Require(task.Steps.Count == 1, "Failed to insert into v3 work_tasks/work_steps after upgrade.");
        }

        // Verify .bak-v2 retained user_version == 2 and live workspace.db has user_version == 3 & all 8 v3 tables
        using (var bakConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = bakV2Path, Pooling = false }.ToString()))
        {
            bakConn.Open();
            using var vCmd = bakConn.CreateCommand();
            vCmd.CommandText = "PRAGMA user_version;";
            long bakVer = (long)vCmd.ExecuteScalar()!;
            Require(bakVer == 2L, $"Expected workspace.db.bak-v2 user_version == 2, got {bakVer}.");
        }

        string[] expectedV3Tables =
        [
            "work_tasks",
            "work_steps",
            "work_history_events",
            "work_grants",
            "work_staged_changes",
            "work_approvals",
            "work_command_runs",
            "thread_mode_states"
        ];

        using (var liveConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = v2DbPath, Pooling = false }.ToString()))
        {
            liveConn.Open();
            using var vCmd = liveConn.CreateCommand();
            vCmd.CommandText = "PRAGMA user_version;";
            long liveVer = (long)vCmd.ExecuteScalar()!;
            Require(liveVer == 3L, $"Expected upgraded workspace.db user_version == 3, got {liveVer}.");

            foreach (string table in expectedV3Tables)
            {
                using var tCmd = liveConn.CreateCommand();
                tCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
                tCmd.Parameters.AddWithValue("$name", table);
                long exists = (long)tCmd.ExecuteScalar()!;
                Require(exists == 1L, $"Missing expected Schema v3 table '{table}'.");
            }
        }

        // Reopen v3 and ensure .bak-v2 is NOT overwritten
        File.SetLastWriteTimeUtc(bakV2Path, new DateTime(2023, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        using (var reopened = new WorkspaceStore(v2Profile))
        {
            Require(reopened.ListWorkTasks("proj-v2").Count == 1, "Reopened v3 store lost work task.");
        }

        Require(File.GetLastWriteTimeUtc(bakV2Path) == new DateTime(2023, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            "Reopening an already-v3 database overwrote workspace.db.bak-v2.");
        _ = bakWriteTime;
    }

    // ==================== 2. Editable Plans & Persistent Journal (m5-plan, m5-journal) ====================

    private static void CheckTaskPlansEditableStepsAndPersistentJournal(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "workspace");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        string readmePath = Path.Combine(wsRoot, "README.md");
        File.WriteAllText(readmePath, "# Kittex M5 Plan Check\n", Utf8NoBom);

        string projectId;
        string taskId;
        string step1Id;
        string step2Id;
        string expectedSha;

        using (var store = new WorkspaceStore(profileDir))
        {
            var project = store.CreateProject("Plan Project", wsRoot);
            projectId = project.Id;
            var imported = store.ImportAsset(project.Id, AssetLinkKind.ExternalLink, sourcePath: readmePath);
            expectedSha = imported.CurrentSha256;

            RequireDomainError(() => store.CreateWorkTask("missing-proj", null, "Valid title"), "project_not_found", "Missing project task creation");
            RequireDomainError(() => store.CreateWorkTask(project.Id, null, "   "), "invalid_argument", "Blank task title");
            RequireDomainError(() => store.CreateWorkTask(project.Id, null, "Task", [new WorkStepDraft("  ")]), "invalid_argument", "Blank initial step title");

            var task = store.CreateWorkTask(
                project.Id,
                threadId: null,
                title: "Refactor Workspace Module",
                initialSteps:
                [
                    new WorkStepDraft("Read README.md", WorkStepKind.Read, TargetPath: "README.md", OperationId: "op-read-readme"),
                    new WorkStepDraft("Draft architecture notes", WorkStepKind.Note, Description: "Initial draft")
                ]);
            taskId = task.Id;
            Require(task.Steps.Count == 2 && task.Steps[0].Ordinal == 1 && task.Steps[1].Ordinal == 2, "Initial step ordinals mismatch.");

            var (addedStep, afterAdd) = store.AddWorkStep(task.Id, new WorkStepDraft("Temporary step", WorkStepKind.Note));
            Require(afterAdd.Steps.Count == 3 && addedStep.Ordinal == 3, "Added step ordinal mismatch.");

            var (updatedStep2, _) = store.UpdateWorkStep(
                task.Steps[1].Id,
                title: "Write architecture summary",
                description: "Updated step description",
                targetPath: "SUMMARY.md",
                kind: WorkStepKind.Write);
            Require(updatedStep2.Title == "Write architecture summary" && updatedStep2.Kind == WorkStepKind.Write, "UpdateWorkStep did not update pending step.");

            // Reorder pending steps and remove temporary step
            var (_, afterRemove) = (addedStep, store.RemoveWorkStep(addedStep.Id));
            Require(afterRemove.Steps.Count == 2 && afterRemove.Steps[0].Ordinal == 1 && afterRemove.Steps[1].Ordinal == 2, "RemoveWorkStep did not repack ordinals.");

            step1Id = afterRemove.Steps[0].Id;
            step2Id = afterRemove.Steps[1].Id;

            // Execute step 1 via WorkFileTools so it becomes Completed with full journal metadata
            var tools = new WorkFileTools(store);
            var grant = tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "README.md", operationId: "op-read-readme", taskId: task.Id, stepId: step1Id);
            var readRes = tools.ReadProjectPath(project.Id, "README.md", mode: "file", taskId: task.Id, stepId: step1Id, operationId: "op-read-readme", explicitGrantId: grant.Id);
            Require(readRes.Sha256 == expectedSha && readRes.SourceRevisionId == imported.CurrentRevisionId, "ReadProjectPath did not return expected SHA-256 and SourceRevisionId.");

            // Completed step must reject mutation, removal, and direct execution replay with invalid_step_state
            RequireDomainError(() => store.UpdateWorkStep(step1Id, title: "Tamper completed"), "invalid_step_state", "Completed step update must fail");
            RequireDomainError(() => store.RemoveWorkStep(step1Id), "invalid_step_state", "Completed step removal must fail");
            RequireDomainError(() => tools.ReadProjectPath(project.Id, "README.md", taskId: task.Id, stepId: step1Id), "invalid_step_state", "Completed step direct read replay must fail");
            RequireDomainError(() => tools.SearchProjectAsync(project.Id, "Kittex", taskId: task.Id, stepId: step1Id).GetAwaiter().GetResult(), "invalid_step_state", "Completed step direct search replay must fail");
            RequireDomainError(() => tools.StageFileChange(project.Id, "README.md", "tamper\n", taskId: task.Id, stepId: step1Id), "invalid_step_state", "Completed step direct stage replay must fail");

            // Reorder validation errors + valid reorder preserving completed step journal
            RequireDomainError(() => store.ReorderWorkSteps(task.Id, ["nonexistent-step", step2Id]), "step_not_found", "Missing step ID in reorder");
            RequireDomainError(() => store.ReorderWorkSteps(task.Id, [step1Id, step1Id]), "invalid_argument", "Duplicate step ID in reorder");
            RequireDomainError(() => store.ReorderWorkSteps(task.Id, [step1Id]), "invalid_argument", "Count mismatch in reorder");

            var (reorderedSteps, _) = store.ReorderWorkSteps(task.Id, [step2Id, step1Id]);
            Require(reorderedSteps[0].Id == step2Id && reorderedSteps[0].Ordinal == 1 &&
                    reorderedSteps[1].Id == step1Id && reorderedSteps[1].Ordinal == 2 &&
                    reorderedSteps[1].ExecutionCount == 1 &&
                    reorderedSteps[1].OperationId == "op-read-readme" &&
                    reorderedSteps[1].SourceSha256 == expectedSha &&
                    reorderedSteps[1].Status == WorkStepStatus.Completed,
                "ReorderWorkSteps did not preserve completed step journal metadata.");
        }

        // Cold restart verification for m5-plan & m5-journal
        using (var reopened = new WorkspaceStore(profileDir))
        {
            var reloaded = reopened.RequireWorkTask(taskId);
            Require(reloaded.ProjectId == projectId && reloaded.Steps.Count == 2, "Task steps did not survive cold restart.");
            var completedStep = reloaded.Steps.Single(s => s.Id == step1Id);
            Require(completedStep.OperationId == "op-read-readme" &&
                    completedStep.Status == WorkStepStatus.Completed &&
                    completedStep.ExecutionCount == 1 &&
                    completedStep.SourceSha256 == expectedSha &&
                    completedStep.ResultSha256 == expectedSha &&
                    !string.IsNullOrWhiteSpace(completedStep.SourceRevisionId) &&
                    !string.IsNullOrWhiteSpace(completedStep.ApprovalId),
                "Step journal fields (OperationId, SourceRevisionId, SourceSha256, ApprovalId, ExecutionCount) did not survive restart.");
            Require(reloaded.History.Count >= 5 &&
                    reloaded.History[0].EventKind == "task_created" &&
                    reloaded.History.Any(h => h.EventKind == "file_read"),
                "Chronological execution history did not survive cold restart.");
        }
    }

    // ==================== 3. Scoped Reads, Search & NTFS Junction Safety (m5-reads) ====================

    private static async Task CheckScopedReadsSearchAndNtfsJunctionSafetyAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string siblingEvil = Path.Combine(sandbox, "ws_evil");
        string externalSecrets = Path.Combine(sandbox, "external_secrets");

        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsRoot, "sub"));
        Directory.CreateDirectory(Path.Combine(wsRoot, "nested"));
        Directory.CreateDirectory(siblingEvil);
        Directory.CreateDirectory(externalSecrets);

        File.WriteAllText(Path.Combine(wsRoot, "a"), "One-letter file for ADS test\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "sub", "guide.txt"), "KITTEX_SCOPED_TOKEN_9981 inside safe subfolder.\n", Utf8NoBom);
        string bigText = new string('A', 8192) + "\n";
        File.WriteAllText(Path.Combine(wsRoot, "oversized.txt"), bigText, Utf8NoBom);
        string siblingSecretFile = Path.Combine(siblingEvil, "leak.txt");
        string externalSecretFile = Path.Combine(externalSecrets, "top_secret.txt");
        File.WriteAllText(siblingSecretFile, "KITTEX_SCOPED_TOKEN_9981 EVIL_SIBLING\n", Utf8NoBom);
        File.WriteAllText(externalSecretFile, "KITTEX_SCOPED_TOKEN_9981 EXTERNAL_SECRET\n", Utf8NoBom);

        string leafJunction = Path.Combine(wsRoot, "leaf_out");
        string intermediateJunction = Path.Combine(wsRoot, "nested", "bridge_out");
        string cycleJunction = Path.Combine(wsRoot, "sub", "cycle_loop");

        CreateDirectoryJunction(leafJunction, externalSecrets);
        CreateDirectoryJunction(intermediateJunction, externalSecrets);
        CreateDirectoryJunction(cycleJunction, wsRoot);

        try
        {
            using var store = new WorkspaceStore(profileDir);
            var rootless = store.CreateProject("Rootless Project", rootPath: null);
            var project = store.CreateProject("Scoped Read Project", wsRoot);
            var tools = new WorkFileTools(store);

            // Rootless project must fail with project_has_no_root
            RequireDomainError(() => tools.RecordGrant(rootless.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, "."),
                "project_has_no_root", "Rootless project grant");

            tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

            // Escape attempts must ALL throw WorkspaceScopeException("outside_workspace_scope")
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, "../external_secrets/top_secret.txt"), "Parent traversal read");
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, siblingSecretFile), "Sibling-prefix collision read");
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, externalSecretFile), "External absolute path read");
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, @"\\192.0.2.1\share\secret.txt"), "UNC share read");
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, "sub/guide.txt:ads_stream"), "Relative NTFS ADS colon read");
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, "a:ads_stream"), "Single-letter filename NTFS ADS colon read");
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, Path.Combine(wsRoot, "sub", "guide.txt") + ":ads"), "Rooted NTFS ADS colon read");
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, "leaf_out", mode: "list"), "Escaping leaf junction list");
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, "leaf_out/top_secret.txt", mode: "file"), "Escaping leaf junction file read");
            RequireScopeEscape(() => tools.ReadProjectPath(project.Id, "nested/bridge_out/top_secret.txt", mode: "file"), "Escaping intermediate junction file read");
            await RequireScopeEscapeAsync(() => tools.SearchProjectAsync(project.Id, "KITTEX_SCOPED_TOKEN_9981", pathPrefix: "nested/bridge_out"), "Escaping junction search prefix");

            // Root listing must omit leaf_out while including safe folders
            var rootList = tools.ReadProjectPath(project.Id, ".", mode: "list");
            Require(!rootList.Entries.Any(e => e.Name == "leaf_out"), "Root directory listing exposed escaping NTFS junction 'leaf_out'.");
            Require(rootList.Entries.Any(e => e.Name == "sub" && e.IsDirectory), "Root directory listing missed 'sub'.");

            // Bounded maxBytes truncation check
            var boundedRead = tools.ReadProjectPath(project.Id, "oversized.txt", mode: "file", maxBytes: 1024);
            Require(boundedRead.Truncated && boundedRead.Content is not null && boundedRead.Content.Length == 1024,
                "ReadProjectPath did not truncate oversized text file to maxBytes.");

            // In-scope junction cycle (ws/sub/cycle_loop -> ws) must terminate cleanly without duplicates or external leaks
            var searchRes = await tools.SearchProjectAsync(project.Id, "KITTEX_SCOPED_TOKEN_9981", pathPrefix: ".");
            Require(searchRes.Hits.Count == 1 && searchRes.Hits[0].RelativePath == "sub/guide.txt",
                $"Expected exactly 1 deduplicated in-scope search hit despite junction cycle, got {searchRes.Hits.Count}.");
        }
        finally
        {
            SafeUnlinkJunction(cycleJunction);
            SafeUnlinkJunction(intermediateJunction);
            SafeUnlinkJunction(leafJunction);
        }

        Require(File.Exists(externalSecretFile), "External target file was harmed during junction test cleanup.");
    }

    // ==================== 4. Grants & Cross-Project Isolation (m5-grants) ====================

    private static async Task CheckGrantsOnceProjectScopeRevokeAndCrossProjectIsolationAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string alphaRoot = Path.Combine(sandbox, "alpha");
        string betaRoot = Path.Combine(sandbox, "beta");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(alphaRoot, "src", "sub"));
        Directory.CreateDirectory(Path.Combine(alphaRoot, "src_evil"));
        Directory.CreateDirectory(Path.Combine(alphaRoot, "docs"));
        Directory.CreateDirectory(Path.Combine(betaRoot, "src"));

        File.WriteAllText(Path.Combine(alphaRoot, "src", "a.cs"), "class A {}", Utf8NoBom);
        File.WriteAllText(Path.Combine(alphaRoot, "src", "sub", "b.cs"), "class B {}", Utf8NoBom);
        File.WriteAllText(Path.Combine(alphaRoot, "src_evil", "x.cs"), "class X {}", Utf8NoBom);
        File.WriteAllText(Path.Combine(alphaRoot, "docs", "readme.md"), "Alpha docs", Utf8NoBom);
        File.WriteAllText(Path.Combine(betaRoot, "src", "a.cs"), "class BetaA {}", Utf8NoBom);

        string inWorkspaceEscapeJunction = Path.Combine(alphaRoot, "src", "jump_docs");
        CreateDirectoryJunction(inWorkspaceEscapeJunction, Path.Combine(alphaRoot, "docs"));

        try
        {
            using var store = new WorkspaceStore(profileDir);
            var alpha = store.CreateProject("Alpha Grants", alphaRoot);
            var beta = store.CreateProject("Beta Grants", betaRoot);
            var tools = new WorkFileTools(store);

            // Ungranted actions fail with permission_denied
            RequireDomainError(() => tools.ReadProjectPath(alpha.Id, "src/a.cs"), "permission_denied", "Ungranted read");
            await RequireDomainErrorAsync(() => tools.SearchProjectAsync(alpha.Id, "class"), "permission_denied", "Ungranted search");

            // One-operation allow without operationId fails with invalid_argument
            RequireDomainError(() => tools.RecordGrant(alpha.Id, WorkCapability.Read, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "src/a.cs", operationId: null),
                "invalid_argument", "Once allow grant without operationId");

            // One-operation allow bound to op-1 succeeds once, then is consumed and rejected for op-2 or repeat
            var onceGrant = tools.RecordGrant(alpha.Id, "read", "one_operation", "allow_once", "src/a.cs", operationId: "op-1");
            Require(!onceGrant.Consumed, "Newly created once grant should not be consumed.");

            RequireDomainError(() => tools.ReadProjectPath(alpha.Id, "src/a.cs", operationId: "op-2", explicitGrantId: onceGrant.Id),
                "permission_denied", "Once grant used with wrong operationId");

            var firstRead = tools.ReadProjectPath(alpha.Id, "src/a.cs", operationId: "op-1");
            Require(firstRead.Content == "class A {}", "First read with once grant failed.");
            Require(store.RequireWorkGrant(onceGrant.Id).Consumed, "Once grant was not marked Consumed = true after execution.");

            RequireDomainError(() => tools.ReadProjectPath(alpha.Id, "src/a.cs", operationId: "op-1"),
                "permission_denied", "Consumed once grant allowed second execution");

            // Project-scoped grant on src/ covers src/a.cs and src/sub/b.cs, satisfies search, blocks src_evil/ & docs/ & in-workspace junction src/jump_docs -> docs
            var srcGrant = tools.RecordGrant(alpha.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, "src");
            Require(tools.ReadProjectPath(alpha.Id, "src/a.cs").Content == "class A {}", "Project-scope read on src/a.cs failed.");
            Require(tools.ReadProjectPath(alpha.Id, "src/sub/b.cs").Content == "class B {}", "Project-scope read on src/sub/b.cs failed.");

            var srcSearch = await tools.SearchProjectAsync(alpha.Id, "class", pathPrefix: "src");
            Require(srcSearch.Hits.Count == 2, $"Expected 2 hits under granted src/, got {srcSearch.Hits.Count}.");

            RequireDomainError(() => tools.ReadProjectPath(alpha.Id, "src_evil/x.cs"), "permission_denied", "Sibling subpath src_evil matched src grant");
            RequireDomainError(() => tools.ReadProjectPath(alpha.Id, "docs/readme.md"), "permission_denied", "Outside granted subpath docs/readme.md");
            RequireDomainError(() => tools.ReadProjectPath(alpha.Id, "src/jump_docs/readme.md"), "permission_denied", "In-workspace junction escaping narrow src/ grant");

            // Cross-project isolation: Alpha grant never authorizes Beta
            RequireDomainError(() => tools.ReadProjectPath(beta.Id, "src/a.cs"), "permission_denied", "Cross-project grant bleed into Beta");
            RequireDomainError(() => tools.ReadProjectPath(beta.Id, "src/a.cs", explicitGrantId: srcGrant.Id), "permission_denied", "Explicit cross-project grantId bleed");

            // Explicit deny decision overrides and journals step denial
            var task = store.CreateWorkTask(alpha.Id, null, "Deny Check", [new WorkStepDraft("Read sub/b.cs", WorkStepKind.Read, "src/sub/b.cs", OperationId: "op-deny")]);
            tools.RecordGrant(alpha.Id, WorkCapability.Read, WorkGrantScopeKind.Once, WorkGrantDecision.Deny, "src/sub/b.cs", operationId: "op-deny", taskId: task.Id, stepId: task.Steps[0].Id, reason: "User declined read.");
            Require(store.RequireWorkStep(task.Steps[0].Id).Status == WorkStepStatus.Denied, "Step was not marked denied upon recording deny decision.");
            RequireDomainError(() => tools.ReadProjectPath(alpha.Id, "src/sub/b.cs", operationId: "op-deny"), "permission_denied", "Explicit once deny did not override project_scope allow");

            // Revoke project_scope grant -> blocks src/a.cs immediately
            var revoked = tools.RevokeGrant(srcGrant.Id);
            Require(revoked.Revoked, "RevokeGrant did not set Revoked = true.");
            RequireDomainError(() => tools.ReadProjectPath(alpha.Id, "src/a.cs"), "permission_denied", "Revoked grant still allowed read");
        }
        finally
        {
            SafeUnlinkJunction(inWorkspaceEscapeJunction);
        }
    }

    // ==================== 5. Staged Diffs, Atomic Commit, Conflict & Undo (m5-diff, m5-commit) ====================

    private static void CheckStagedDiffsAtomicCommitConcurrentConflictAndUndo(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string outsideDir = Path.Combine(sandbox, "outside");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(outsideDir);

        string trackedPath = Path.Combine(wsRoot, "tracked.md");
        string originalText = "Line 1\nLine 2 original\nLine 3\n";
        File.WriteAllText(trackedPath, originalText, Utf8NoBom);

        string escapeJunction = Path.Combine(wsRoot, "escape_junc");
        CreateDirectoryJunction(escapeJunction, outsideDir);

        try
        {
            using var store = new WorkspaceStore(profileDir);
            var project = store.CreateProject("Diff & Commit Project", wsRoot);
            var asset = store.ImportAsset(project.Id, AssetLinkKind.ExternalLink, sourcePath: trackedPath);
            var annotation = store.SaveTextAnnotation(project.Id, asset.Id, 0, 6, "Header note");
            Require(!annotation.IsStale && asset.CurrentRevisionNumber == 1, "Initial asset/annotation state invalid.");

            var tools = new WorkFileTools(store);

            // Escaping / ADS staging targets must fail with outside_workspace_scope
            RequireScopeEscape(() => tools.StageFileChange(project.Id, "../outside/pwn.txt", "bad"), "Parent escape stage");
            RequireScopeEscape(() => tools.StageFileChange(project.Id, "escape_junc/pwn.txt", "bad"), "Junction escape stage");
            RequireScopeEscape(() => tools.StageFileChange(project.Id, "tracked.md:ads", "bad"), "ADS colon stage");

            // Stage edit on existing file -> live file untouched, unified diff accurate
            string proposedText = "Line 1\nLine 2 updated!\nLine 3\nLine 4 added\n";
            var stagedEdit = tools.StageFileChange(project.Id, "tracked.md", proposedText, operationId: "op-edit-1");
            Require(File.ReadAllText(trackedPath, Utf8NoBom) == originalText, "Staging modified live target file prematurely.");
            Require(File.Exists(stagedEdit.StagingFilePath), "Staging file was not written under work-staging.");
            Require(stagedEdit.SourceExists &&
                    stagedEdit.SourceSha256 == asset.CurrentSha256 &&
                    stagedEdit.SourceRevisionId == asset.CurrentRevisionId &&
                    stagedEdit.SourceRevisionNumber == 1,
                "Staged edit did not capture baseline SourceSha256/SourceRevisionId.");
            Require(stagedEdit.DiffText.Contains("--- a/tracked.md\n", StringComparison.Ordinal) &&
                    stagedEdit.DiffText.Contains("+++ b/tracked.md\n", StringComparison.Ordinal) &&
                    stagedEdit.DiffText.Contains("@@ -1,3 +1,4 @@", StringComparison.Ordinal) &&
                    stagedEdit.DiffText.Contains("-Line 2 original", StringComparison.Ordinal) &&
                    stagedEdit.DiffText.Contains("+Line 2 updated!", StringComparison.Ordinal) &&
                    stagedEdit.DiffText.Contains("+Line 4 added", StringComparison.Ordinal),
                $"Unified diff output was inaccurate:\n{stagedEdit.DiffText}");

            // Deny check: stage another edit and deny -> staging temp deleted, live file untouched
            var toDeny = tools.StageFileChange(project.Id, "tracked.md", "Denied content\n", operationId: "op-deny-stage");
            string deniedStagingFile = toDeny.StagingFilePath;
            var denyRes = tools.DenyStagedChange(toDeny.Id, "Rejected in review");
            Require(denyRes.Status == "denied" && !File.Exists(deniedStagingFile), "DenyStagedChange did not clean staging temp file.");
            Require(File.ReadAllText(trackedPath, Utf8NoBom) == originalText, "DenyStagedChange altered live target file.");

            // Concurrent modification conflict check before commit
            tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            File.WriteAllText(trackedPath, "Concurrent external edit!\n", Utf8NoBom);
            var diffCheckConflict = tools.InspectStagedDiff(stagedEdit.Id);
            Require(!diffCheckConflict.LiveMatchesSource, "InspectStagedDiff failed to detect external edit.");
            RequireDomainError(() => tools.CommitStagedChange(stagedEdit.Id), "concurrent_modification", "Commit must abort on concurrent external edit");
            Require(File.ReadAllText(trackedPath, Utf8NoBom) == "Concurrent external edit!\n", "Failed commit clobbered concurrent external edit!");

            // Restore baseline bytes and commit atomically -> v1 -> v2 + stale annotation + ExecutionCount == 1
            File.WriteAllText(trackedPath, originalText, Utf8NoBom);
            var commitRes = tools.CommitStagedChange(stagedEdit.Id);
            Require(commitRes.Status == "committed" &&
                    commitRes.RevisionNumber == 2 &&
                    commitRes.ExecutionCount == 1 &&
                    File.ReadAllText(trackedPath, Utf8NoBom) == proposedText,
                "Atomic commit did not update file bytes and advance revision to v2.");
            Require(!File.Exists(stagedEdit.StagingFilePath), "Committed staging temp file was not cleaned up.");

            var staleAnn = store.ListAnnotations(project.Id, asset.Id).Single();
            Require(staleAnn.IsStale, "Commit did not flag prior v1 text annotation as stale.");
            RequireDomainError(() => tools.CommitStagedChange(stagedEdit.Id), "already_committed", "Duplicate commit must fail with already_committed");

            // Undo committed edit -> restores originalText and advances revision v2 -> v3
            var undoRes = tools.UndoCommittedChange(stagedEdit.Id);
            Require(undoRes.Status == "undone" &&
                    undoRes.RestoredExists &&
                    undoRes.RestoredSha256 == asset.CurrentSha256 &&
                    undoRes.RevisionNumber == 3 &&
                    File.ReadAllText(trackedPath, Utf8NoBom) == originalText,
                "UndoCommittedChange did not restore exact baseline bytes and advance to v3.");

            // Stage & commit brand-new file creation, then undo -> deletes created file
            string newRelPath = "sub/created_file.txt";
            string newFullPath = Path.Combine(wsRoot, "sub", "created_file.txt");
            var stagedCreate = tools.StageFileChange(project.Id, newRelPath, "Created file body\n", operationId: "op-create-1");
            Require(!stagedCreate.SourceExists && !File.Exists(newFullPath), "Staged file creation touched disk before commit.");
            var createCommit = tools.CommitStagedChange(stagedCreate.Id);
            Require(File.Exists(newFullPath) && createCommit.RevisionNumber == 1, "New file commit failed.");

            var undoCreate = tools.UndoCommittedChange(stagedCreate.Id);
            Require(!undoCreate.RestoredExists && !File.Exists(newFullPath), "Undoing newly created file did not remove file.");

            // Post-commit external edit blocks Undo with concurrent_modification
            var stagedEdit2 = tools.StageFileChange(project.Id, "tracked.md", "Second edit\n", operationId: "op-edit-2");
            _ = tools.CommitStagedChange(stagedEdit2.Id);
            File.WriteAllText(trackedPath, "External post-commit edit!\n", Utf8NoBom);
            RequireDomainError(() => tools.UndoCommittedChange(stagedEdit2.Id), "concurrent_modification", "Undo must abort on post-commit external edit");
            Require(File.ReadAllText(trackedPath, Utf8NoBom) == "External post-commit edit!\n", "Aborted undo clobbered post-commit external edit!");

            // Multi-line & multi-hunk unified diff regression checks (10-line start/end, 20-line 2-hunk, 12-line merged hunk, 0 orphan .tmp files)
            string tenPath = Path.Combine(wsRoot, "ten_lines.txt");
            string tenOriginal = string.Join('\n', Enumerable.Range(1, 10).Select(n => $"Line {n}")) + "\n";
            File.WriteAllText(tenPath, tenOriginal, Utf8NoBom);

            string[] tenLine1EditedArr = Enumerable.Range(1, 10).Select(n => $"Line {n}").ToArray();
            tenLine1EditedArr[0] = "Line 1 EDITED";
            string tenLine1Edited = string.Join('\n', tenLine1EditedArr) + "\n";
            var stagedTen1 = tools.StageFileChange(project.Id, "ten_lines.txt", tenLine1Edited, operationId: "op-ten-1");
            Require(stagedTen1.DiffText.Contains("@@ -1,4 +1,4 @@\n", StringComparison.Ordinal) &&
                    stagedTen1.DiffText.Contains("-Line 1\n+Line 1 EDITED\n Line 2\n Line 3\n Line 4\n", StringComparison.Ordinal) &&
                    !stagedTen1.DiffText.Contains("Line 5", StringComparison.Ordinal),
                $"10-line line-1 unified diff mismatch:\n{stagedTen1.DiffText}");
            _ = tools.DenyStagedChange(stagedTen1.Id, "Cleanup Probe G staging check");

            string[] tenLine10EditedArr = Enumerable.Range(1, 10).Select(n => $"Line {n}").ToArray();
            tenLine10EditedArr[9] = "Line 10 EDITED";
            string diffTen10 = WorkFileTools.BuildUnifiedDiff(
                "ten_lines.txt",
                sourceExists: true,
                Utf8NoBom.GetBytes(tenOriginal),
                Utf8NoBom.GetBytes(string.Join('\n', tenLine10EditedArr) + "\n"));
            Require(diffTen10.Contains("@@ -7,4 +7,4 @@\n", StringComparison.Ordinal) &&
                    diffTen10.Contains(" Line 7\n Line 8\n Line 9\n-Line 10\n+Line 10 EDITED\n", StringComparison.Ordinal) &&
                    !diffTen10.Contains("Line 6", StringComparison.Ordinal),
                $"10-line line-10 unified diff mismatch:\n{diffTen10}");

            string twentyPath = Path.Combine(wsRoot, "twenty_lines.txt");
            string twentyOriginal = string.Join('\n', Enumerable.Range(1, 20).Select(n => $"Line {n}")) + "\n";
            File.WriteAllText(twentyPath, twentyOriginal, Utf8NoBom);
            string[] twentyEditedArr = Enumerable.Range(1, 20).Select(n => $"Line {n}").ToArray();
            twentyEditedArr[1] = "Line 2 HUNK1";
            twentyEditedArr[18] = "Line 19 HUNK2";
            string twentyEdited = string.Join('\n', twentyEditedArr) + "\n";

            var stagedTwenty = tools.StageFileChange(project.Id, "twenty_lines.txt", twentyEdited, operationId: "op-twenty-2hunk");
            int hunkCount20 = stagedTwenty.DiffText.Split("@@ -", StringSplitOptions.None).Length - 1;
            Require(hunkCount20 == 2 &&
                    stagedTwenty.DiffText.Contains("@@ -1,5 +1,5 @@\n", StringComparison.Ordinal) &&
                    stagedTwenty.DiffText.Contains("@@ -16,5 +16,5 @@\n", StringComparison.Ordinal) &&
                    stagedTwenty.DiffText.Contains("-Line 2\n+Line 2 HUNK1\n", StringComparison.Ordinal) &&
                    stagedTwenty.DiffText.Contains("-Line 19\n+Line 19 HUNK2\n", StringComparison.Ordinal) &&
                    !stagedTwenty.DiffText.Contains("Line 10", StringComparison.Ordinal),
                $"20-line 2-hunk unified diff mismatch:\n{stagedTwenty.DiffText}");
            var commitTwenty = tools.CommitStagedChange(stagedTwenty.Id);
            Require(commitTwenty.Status == "committed" && File.ReadAllText(twentyPath, Utf8NoBom) == twentyEdited,
                "20-line multi-hunk commit failed.");
            var undoTwenty = tools.UndoCommittedChange(stagedTwenty.Id);
            Require(undoTwenty.Status == "undone" && File.ReadAllText(twentyPath, Utf8NoBom) == twentyOriginal,
                "20-line multi-hunk undo failed.");

            string twelveOriginal = string.Join('\n', Enumerable.Range(1, 12).Select(n => $"Line {n}")) + "\n";
            string[] twelveEditedArr = Enumerable.Range(1, 12).Select(n => $"Line {n}").ToArray();
            twelveEditedArr[1] = "Line 2 EDITED";
            twelveEditedArr[7] = "Line 8 EDITED";
            string diffTwelveMerged = WorkFileTools.BuildUnifiedDiff(
                "twelve_lines.txt",
                sourceExists: true,
                Utf8NoBom.GetBytes(twelveOriginal),
                Utf8NoBom.GetBytes(string.Join('\n', twelveEditedArr) + "\n"));
            int hunkCount12 = diffTwelveMerged.Split("@@ -", StringSplitOptions.None).Length - 1;
            Require(hunkCount12 == 1 &&
                    diffTwelveMerged.Contains("@@ -1,11 +1,11 @@\n", StringComparison.Ordinal) &&
                    diffTwelveMerged.Contains("-Line 2\n+Line 2 EDITED\n", StringComparison.Ordinal) &&
                    diffTwelveMerged.Contains("-Line 8\n+Line 8 EDITED\n", StringComparison.Ordinal) &&
                    !diffTwelveMerged.Contains("Line 12", StringComparison.Ordinal),
                $"12-line merged-hunk unified diff mismatch:\n{diffTwelveMerged}");

            Require(Directory.GetFiles(store.WorkStagingDirectory, "*.tmp", SearchOption.AllDirectories).Length == 0,
                "Orphan .tmp files remained in work-staging directory.");
        }
        finally
        {
            SafeUnlinkJunction(escapeJunction);
        }
    }

    // ==================== 6. Bounded Commands, Preview, Truncation & Timeout (m5-command) ====================

    private static async Task CheckBoundedCommandPreviewTimeoutAndOutputTruncationAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string outsideDir = Path.Combine(sandbox, "outside");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(outsideDir);

        string escapeJunction = Path.Combine(wsRoot, "junc_out");
        CreateDirectoryJunction(escapeJunction, outsideDir);

        string powershellExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershellExe))
            powershellExe = "powershell.exe";

        try
        {
            using var store = new WorkspaceStore(profileDir);
            var project = store.CreateProject("Command Project", wsRoot);
            var tools = new WorkFileTools(store);
            await using var runner = new WorkCommandRunner(store, tools);

            // Preview required & workingDirectory scope checks
            await RequireDomainErrorAsync(() => runner.RunAsync(null), "preview_required", "Missing preview ID");
            RequireScopeEscape(() => runner.CreatePreview(project.Id, powershellExe, ["-NoProfile", "-Command", "exit 0"], "../outside", "Escape cwd"), "Parent escape cwd");
            RequireScopeEscape(() => runner.CreatePreview(project.Id, powershellExe, ["-NoProfile", "-Command", "exit 0"], "junc_out", "Junction escape cwd"), "Junction escape cwd");
            RequireDomainError(() => runner.CreatePreview(project.Id, powershellExe, ["-NoProfile"], ".", "   "), "invalid_argument", "Blank expectedEffects");

            // Create preview -> no process spawned; running without grant -> permission_denied
            string noisyScript = Path.Combine(wsRoot, "noisy.ps1");
            File.WriteAllText(noisyScript, """
                $line = '0123456789ABCDEF' * 16
                for ($i = 0; $i -lt 700; $i++) {
                    [Console]::Out.WriteLine($line)
                }
                """, Utf8NoBom);

            var preview = runner.CreatePreview(
                project.Id,
                powershellExe,
                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", noisyScript],
                workingDirectory: ".",
                expectedEffects: "Emit large stdout stream to verify bounded capture without pipe deadlock.",
                timeoutMs: 15_000,
                maxOutputBytes: 4096,
                operationId: "op-cmd-noisy");
            Require(preview.Status == WorkCommandStatus.Previewed && preview.Pid is null && preview.ExecutionCount == 0,
                "Command preview should not execute before approval.");

            await RequireDomainErrorAsync(() => runner.RunAsync(preview.CommandRunId), "permission_denied", "Ungranted command run");

            tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var noisyResult = await runner.RunAsync(preview.CommandRunId);
            Require(noisyResult.Status == WorkCommandStatus.Completed &&
                    noisyResult.ExitCode == 0 &&
                    noisyResult.OutputTruncated &&
                    Utf8NoBom.GetByteCount(noisyResult.Stdout) + Utf8NoBom.GetByteCount(noisyResult.Stderr) <= 4096 &&
                    noisyResult.ExecutionCount == 1,
                $"Bounded output capture failed: status={noisyResult.Status}, truncated={noisyResult.OutputTruncated}, len={noisyResult.Stdout.Length}.");

            // Timeout + grandchild process-tree kill verification
            string grandchildPidFile = Path.Combine(wsRoot, "timeout_grandchild.pid");
            string hangScript = Path.Combine(wsRoot, "hang_tree.ps1");
            File.WriteAllText(hangScript, $$"""
                $child = Start-Process -FilePath 'ping.exe' -ArgumentList '-n','60','127.0.0.1' -WindowStyle Hidden -PassThru
                [System.IO.File]::WriteAllText('{{grandchildPidFile.Replace("'", "''")}}', $child.Id.ToString())
                Start-Sleep -Seconds 60
                """, Utf8NoBom);

            var hangPreview = runner.CreatePreview(
                project.Id,
                powershellExe,
                ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", hangScript],
                workingDirectory: ".",
                expectedEffects: "Test timeout termination of child and grandchild process tree.",
                timeoutMs: 1200,
                maxOutputBytes: 16_384,
                operationId: "op-cmd-timeout");

            var timedOutRun = await runner.RunAsync(hangPreview.CommandRunId);
            Require(timedOutRun.TimedOut && timedOutRun.Status == WorkCommandStatus.TimedOut,
                $"Expected timed_out status, got {timedOutRun.Status}.");

            if (timedOutRun.Pid is { } parentPid && parentPid > 0)
            {
                await WaitUntilProcessExitedAsync(parentPid, TimeSpan.FromSeconds(5));
            }

            if (File.Exists(grandchildPidFile) && int.TryParse(File.ReadAllText(grandchildPidFile).Trim(), out int grandPid))
            {
                await WaitUntilProcessExitedAsync(grandPid, TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            SafeUnlinkJunction(escapeJunction);
        }
    }

    // ==================== 7. Task Pause & Live Child-Process Tree Cancel (m5-cancel) ====================

    private static async Task CheckTaskPauseAndLiveChildProcessTreeCancelAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        string safeFile = Path.Combine(wsRoot, "untouched.txt");
        File.WriteAllText(safeFile, "Original workspace bytes.\n", Utf8NoBom);

        string powershellExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershellExe))
            powershellExe = "powershell.exe";

        using var store = new WorkspaceStore(profileDir);
        await using var coordinator = new WorkCoordinator(store);
        var project = store.CreateProject("Cancel Project", wsRoot);

        // 1. PauseTask: status becomes paused and remaining pending steps remain editable
        var pauseTask = store.CreateWorkTask(
            project.Id,
            null,
            "Pausable Plan",
            [
                new WorkStepDraft("Pending step A", WorkStepKind.Note),
                new WorkStepDraft("Pending step B", WorkStepKind.Note)
            ]);
        var paused = coordinator.PauseTask(pauseTask.Id);
        Require(paused.Status == WorkTaskStatus.Paused, "PauseTask did not set task status to Paused.");
        var (editedAfterPause, _) = store.UpdateWorkStep(paused.Steps[0].Id, title: "Edited while paused");
        Require(editedAfterPause.Title == "Edited while paused", "Pending step could not be edited while task was paused.");

        // 2. Live background child + grandchild process tree cancellation + uncommitted staging cleanup
        var cancelTask = store.CreateWorkTask(
            project.Id,
            null,
            "Live Cancel Task",
            [
                new WorkStepDraft("Run long background command", WorkStepKind.Command, OperationId: "op-live-cancel"),
                new WorkStepDraft("Uncommitted write step", WorkStepKind.Write, TargetPath: "untouched.txt", OperationId: "op-uncommitted-stage")
            ]);

        var uncommittedStage = coordinator.FileTools.StageFileChange(
            project.Id,
            "untouched.txt",
            "Should never be committed!\n",
            taskId: cancelTask.Id,
            stepId: cancelTask.Steps[1].Id,
            operationId: "op-uncommitted-stage");
        Require(File.Exists(uncommittedStage.StagingFilePath), "Staging temp file should exist before cancel.");

        string grandPidFile = Path.Combine(wsRoot, "cancel_grandchild.pid");
        string cancelScript = Path.Combine(wsRoot, "cancel_tree.ps1");
        File.WriteAllText(cancelScript, $$"""
            $child = Start-Process -FilePath 'ping.exe' -ArgumentList '-n','60','127.0.0.1' -WindowStyle Hidden -PassThru
            [System.IO.File]::WriteAllText('{{grandPidFile.Replace("'", "''")}}', $child.Id.ToString())
            Start-Sleep -Seconds 60
            """, Utf8NoBom);

        var cmdPreview = coordinator.CommandRunner.CreatePreview(
            project.Id,
            powershellExe,
            ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", cancelScript],
            workingDirectory: ".",
            expectedEffects: "Long-running tree for live cancellation test.",
            timeoutMs: 60_000,
            maxOutputBytes: 65_536,
            taskId: cancelTask.Id,
            stepId: cancelTask.Steps[0].Id,
            operationId: "op-live-cancel");

        coordinator.FileTools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, ".", operationId: "op-live-cancel");
        var started = coordinator.CommandRunner.Start(cmdPreview.CommandRunId);
        Require(started.Pid > 0 && coordinator.CommandRunner.GetStatus(cmdPreview.CommandRunId).IsRunning,
            "Background command did not report running state.");

        // Wait until grandchild PID file is written so both child and grandchild are genuinely running
        var sw = Stopwatch.StartNew();
        int grandPid = 0;
        while (sw.ElapsedMilliseconds < 8000)
        {
            if (File.Exists(grandPidFile) && int.TryParse(File.ReadAllText(grandPidFile).Trim(), out grandPid) && grandPid > 0)
                break;
            await Task.Delay(50);
        }

        Require(grandPid > 0, "Background script did not spawn grandchild process within 8s.");

        var cancelRes = await coordinator.CancelTaskAsync(cancelTask.Id);
        Require(cancelRes.StoppedProcess, "CancelTaskAsync did not report StoppedProcess == true.");
        Require(cancelRes.Task.Status == WorkTaskStatus.Cancelled, "Cancelled task status was not Cancelled.");
        Require(cancelRes.CancelledStepIds.Contains(cancelTask.Steps[0].Id), "CancelledStepIds omitted running command step.");

        await WaitUntilProcessExitedAsync(started.Pid, TimeSpan.FromSeconds(5));
        await WaitUntilProcessExitedAsync(grandPid, TimeSpan.FromSeconds(5));

        Require(!File.Exists(uncommittedStage.StagingFilePath), "CancelTaskAsync did not clean uncommitted staging .tmp file.");
        Require(File.ReadAllText(safeFile, Utf8NoBom) == "Original workspace bytes.\n", "CancelTaskAsync altered live workspace file!");
    }

    // ==================== 8. Codex Native Approvals & Chat Guard Parity (m5-approvals) ====================

    private static async Task CheckCodexNativeApprovalsModernLegacyAndSubprocessAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        string taskId;

        using (var store = new WorkspaceStore(profileDir))
        await using (var coordinator = new WorkCoordinator(store))
        {
            var project = store.CreateProject("Codex Approvals Project", wsRoot);
            var task = store.CreateWorkTask(project.Id, null, "Codex Native Approval History", [new WorkStepDraft("Run Codex turn", WorkStepKind.Command)]);
            taskId = task.Id;

            // A. Exercise all 4 RPC approval methods + live DecideApproval over real AnonymousPipe StreamCodexRpcTransport
            using var clientToServerRead = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
            using var clientToServerWrite = new AnonymousPipeClientStream(PipeDirection.Out, clientToServerRead.GetClientHandleAsString());
            using var serverToClientWrite = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None);
            using var serverToClientRead = new AnonymousPipeClientStream(PipeDirection.In, serverToClientWrite.GetClientHandleAsString());

            var observedServerDecisions = new List<string>();
            Task mockServerTask = Task.Run(async () =>
            {
                using var serverReader = new StreamReader(clientToServerRead, Utf8NoBom);
                await using var serverWriter = new StreamWriter(serverToClientWrite, Utf8NoBom) { NewLine = "\n", AutoFlush = true };

                // 1. initialize
                string? initLine = await serverReader.ReadLineAsync();
                using (var doc = JsonDocument.Parse(initLine!))
                {
                    long id = doc.RootElement.GetProperty("id").GetInt64();
                    await serverWriter.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { userAgent = "codex-fixture/1.0" } }));
                }

                // initialized notification
                _ = await serverReader.ReadLineAsync();

                // 2. thread/start
                string? threadStartLine = await serverReader.ReadLineAsync();
                using (var doc = JsonDocument.Parse(threadStartLine!))
                {
                    long id = doc.RootElement.GetProperty("id").GetInt64();
                    await serverWriter.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { thread = new { id = "codex-thr-1" } } }));
                }

                // 3. turn/start
                string? turnStartLine = await serverReader.ReadLineAsync();
                using (var doc = JsonDocument.Parse(turnStartLine!))
                {
                    long id = doc.RootElement.GetProperty("id").GetInt64();
                    await serverWriter.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { turn = new { id = "codex-turn-1" } } }));
                }

                // Request 1: modern command execution -> expect "accept"
                await serverWriter.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    id = 101,
                    method = "item/commandExecution/requestApproval",
                    @params = new { threadId = "codex-thr-1", turnId = "codex-turn-1", itemId = "item-cmd-1", command = "dotnet test", cwd = wsRoot, reason = "Run unit tests" }
                }));
                using (var r1 = JsonDocument.Parse((await serverReader.ReadLineAsync())!))
                {
                    observedServerDecisions.Add(r1.RootElement.GetProperty("result").GetProperty("decision").GetString()!);
                }

                // Request 2: modern file change -> expect "acceptForSession"
                await serverWriter.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    id = 102,
                    method = "item/fileChange/requestApproval",
                    @params = new { threadId = "codex-thr-1", turnId = "codex-turn-1", itemId = "item-file-2", grantRoot = wsRoot, reason = "Update Program.cs" }
                }));
                using (var r2 = JsonDocument.Parse((await serverReader.ReadLineAsync())!))
                {
                    observedServerDecisions.Add(r2.RootElement.GetProperty("result").GetProperty("decision").GetString()!);
                }

                // Request 3: legacy execCommandApproval -> expect "denied"
                await serverWriter.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    id = "legacy-3",
                    method = "execCommandApproval",
                    @params = new { conversationId = "codex-thr-1", callId = "call-3", command = new[] { "git", "clean", "-fdx" }, cwd = wsRoot, reason = "Destructive clean" }
                }));
                using (var r3 = JsonDocument.Parse((await serverReader.ReadLineAsync())!))
                {
                    observedServerDecisions.Add(r3.RootElement.GetProperty("result").GetProperty("decision").GetString()!);
                }

                // Request 4: legacy applyPatchApproval -> expect "abort"
                await serverWriter.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    id = "legacy-4",
                    method = "applyPatchApproval",
                    @params = new { conversationId = "codex-thr-1", callId = "call-4", grantRoot = wsRoot, reason = "Apply risky patch" }
                }));
                using (var r4 = JsonDocument.Parse((await serverReader.ReadLineAsync())!))
                {
                    observedServerDecisions.Add(r4.RootElement.GetProperty("result").GetProperty("decision").GetString()!);
                }

                await serverWriter.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    method = "item/agentMessage/delta",
                    @params = new { threadId = "codex-thr-1", delta = "Completed all approval checks." }
                }));
                await serverWriter.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    method = "turn/completed",
                    @params = new { threadId = "codex-thr-1", turn = new { id = "codex-turn-1", status = "completed" } }
                }));
            });

            await using (var streamTransport = new StreamCodexRpcTransport(clientToServerWrite, serverToClientRead, leaveOpen: false))
            {
                var turnResult = await coordinator.RunCodexTurnInTaskAsync(
                    projectId: project.Id,
                    taskId: task.Id,
                    stepId: task.Steps[0].Id,
                    transport: streamTransport,
                    prompt: "Run checks and propose edits.",
                    decisionResolver: async (pending, ct) =>
                    {
                        if (pending.RequestIdKey == "101")
                        {
                            // Exercise live async DecideApproval + WaitForApprovalDecisionAsync!
                            _ = Task.Run(() => coordinator.DecideApproval(pending.Id, "accept"), ct);
                            return await coordinator.WaitForApprovalDecisionAsync(pending.Id, ct);
                        }

                        return pending.RequestIdKey switch
                        {
                            "102" => CodexApprovalDecision.AcceptForSession,
                            "legacy-3" => CodexApprovalDecision.Decline,
                            _ => CodexApprovalDecision.Cancel
                        };
                    });

                await mockServerTask;
                Require(turnResult.Approvals.Count == 4, $"Expected 4 approvals in turn result, got {turnResult.Approvals.Count}.");
                Require(turnResult.AssistantText.Contains("Completed all approval checks.", StringComparison.Ordinal),
                    "Codex turn assistant text missing expected delta.");
            }

            Require(observedServerDecisions.SequenceEqual(["accept", "acceptForSession", "denied", "abort"]),
                $"Wire approval responses did not match modern+legacy protocol: [{string.Join(", ", observedServerDecisions)}]");

            // B. Exercise subprocess CodexProcessTransport overload via PowerShell mock stdio JSON-RPC script
            string powershellExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (!File.Exists(powershellExe))
                powershellExe = "powershell.exe";

            string mockRpcScript = Path.Combine(wsRoot, "mock-codex-rpc.ps1");
            File.WriteAllText(mockRpcScript, """
                $init = [Console]::In.ReadLine() | ConvertFrom-Json
                [Console]::Out.WriteLine((@{ id = $init.id; result = @{ userAgent = 'ps-codex-mock/1.0' } } | ConvertTo-Json -Compress))
                [Console]::Out.Flush()
                $null = [Console]::In.ReadLine()
                $thr = [Console]::In.ReadLine() | ConvertFrom-Json
                [Console]::Out.WriteLine((@{ id = $thr.id; result = @{ thread = @{ id = 'subproc-thr' } } } | ConvertTo-Json -Compress))
                [Console]::Out.Flush()
                $turn = [Console]::In.ReadLine() | ConvertFrom-Json
                [Console]::Out.WriteLine((@{ id = $turn.id; result = @{ turn = @{ id = 'subproc-turn' } } } | ConvertTo-Json -Compress))
                [Console]::Out.Flush()
                [Console]::Out.WriteLine((@{ id = 501; method = 'item/commandExecution/requestApproval'; params = @{ threadId = 'subproc-thr'; turnId = 'subproc-turn'; itemId = 'item-501'; command = 'dotnet --info'; reason = 'Check SDK' } } | ConvertTo-Json -Compress -Depth 5))
                [Console]::Out.Flush()
                $approvalResp = [Console]::In.ReadLine() | ConvertFrom-Json
                $dec = $approvalResp.result.decision
                [Console]::Out.WriteLine((@{ method = 'item/agentMessage/delta'; params = @{ threadId = 'subproc-thr'; delta = "Subprocess decision=$dec" } } | ConvertTo-Json -Compress -Depth 5))
                [Console]::Out.WriteLine((@{ method = 'turn/completed'; params = @{ threadId = 'subproc-thr'; turn = @{ id = 'subproc-turn'; status = 'completed' } } } | ConvertTo-Json -Compress -Depth 5))
                [Console]::Out.Flush()
                """, Utf8NoBom);

            var subprocTurn = await coordinator.RunCodexTurnInTaskAsync(
                projectId: project.Id,
                taskId: task.Id,
                stepId: task.Steps[0].Id,
                codexExecutablePath: powershellExe,
                codexArguments: ["-NoProfile", "-ExecutionPolicy", "Bypass", "-File", mockRpcScript],
                prompt: "Verify subprocess Codex approval.",
                decision: CodexApprovalDecision.Accept);

            Require(subprocTurn.Approvals.Count == 1 &&
                    subprocTurn.Approvals[0].Decision == CodexApprovalDecision.Accept &&
                    subprocTurn.AssistantText.Contains("Subprocess decision=accept", StringComparison.Ordinal),
                "Subprocess CodexProcessTransport turn approval failed.");
        }

        // Cold restart check on persisted approvals + history
        using (var reopened = new WorkspaceStore(profileDir))
        {
            var approvals = reopened.ListWorkApprovals(taskId);
            Require(approvals.Count == 5 && approvals.All(a => a.Status == WorkApprovalStatus.Resolved),
                $"Expected 5 resolved approvals after cold restart, got {approvals.Count}.");
            var task = reopened.RequireWorkTask(taskId);
            Require(task.History.Count(h => h.EventKind == "approval_requested") == 5 &&
                    task.History.Count(h => h.EventKind == "approval_resolved") == 5,
                "Approval request/resolution events were not persisted in task history.");
        }

        // Verify Chat-mode raw delta.tool_calls guard remains untouched (ProviderErrorKind.UnsupportedContent when Capabilities.Tools == false)
        const string unexpectedToolSse = """
            data: {"choices":[{"delta":{"tool_calls":[{"index":0,"id":"call_1","function":{"name":"rm_rf","arguments":"{}"}}]}}]}

            data: [DONE]

            """;
        using var httpClient = new HttpClient(new StubSseHandler(unexpectedToolSse));
        var chatOnlyProvider = new OpenAiCompatibleChatProvider(
            httpClient,
            static () => "test-key");
        var chatOnlyConn = new ChatConnection(
            Id: "custom-chat-only",
            DisplayName: "Chat Only Endpoint",
            Model: "test-model",
            Provider: "compatible",
            BillingKind: BillingProfileKind.LocalEndpoint,
            EndpointOrigin: "http://127.0.0.1:18080",
            EndpointBaseUrl: "http://127.0.0.1:18080/v1",
            Capabilities: new EndpointCapabilities(
                Text: true,
                Streaming: true,
                Vision: false,
                Attachments: false,
                Tools: false,
                Citations: false,
                Audio: false));

        bool blockedToolCall = false;
        try
        {
            ChatTurn[] history = [new ChatTurn("u1", "user", "Hi", chatOnlyConn.Id, chatOnlyConn.Model, "complete")];
            await foreach (var _ in chatOnlyProvider.StreamAsync(chatOnlyConn, history, CancellationToken.None))
            {
            }
        }
        catch (ProviderException pex) when (pex.Kind == ProviderErrorKind.UnsupportedContent)
        {
            blockedToolCall = true;
        }

        Require(blockedToolCall, "Chat-mode raw delta.tool_calls guard did not reject tool call with UnsupportedContent.");
    }

    // ==================== 9. Crash-Window Reconciliation & At-Most-Once Resume (m5-resume) ====================

    private static async Task CheckCrashWindowReconciliationAndAtMostOnceResumeAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        string readFile = Path.Combine(wsRoot, "config.json");
        string landedFile = Path.Combine(wsRoot, "landed.txt");
        string unlandedFile = Path.Combine(wsRoot, "unlanded.txt");
        File.WriteAllText(readFile, "{\"ok\":true}\n", Utf8NoBom);
        File.WriteAllText(landedFile, "Before crash\n", Utf8NoBom);
        File.WriteAllText(unlandedFile, "Original unlanded\n", Utf8NoBom);

        string projectId;
        string taskId;
        string step1Id;
        string step2Id;
        string step3Id;
        string step4Id;
        var sentinelWriteUtc = new DateTime(2024, 2, 10, 12, 30, 0, DateTimeKind.Utc);

        using (var store = new WorkspaceStore(profileDir))
        {
            var project = store.CreateProject("Resume Project", wsRoot);
            projectId = project.Id;
            var tools = new WorkFileTools(store);

            var task = store.CreateWorkTask(
                project.Id,
                null,
                "Crash Recovery Task",
                [
                    new WorkStepDraft("Read config.json", WorkStepKind.Read, TargetPath: "config.json", OperationId: "op-r1"),
                    new WorkStepDraft("Write landed.txt", WorkStepKind.Write, TargetPath: "landed.txt", OperationId: "op-w2"),
                    new WorkStepDraft("Write unlanded.txt", WorkStepKind.Write, TargetPath: "unlanded.txt", OperationId: "op-w3"),
                    new WorkStepDraft("Run verification command", WorkStepKind.Command, TargetPath: ".", OperationId: "op-c4")
                ]);
            taskId = task.Id;
            step1Id = task.Steps[0].Id;
            step2Id = task.Steps[1].Id;
            step3Id = task.Steps[2].Id;
            step4Id = task.Steps[3].Id;

            // Step 1: already completed normally
            tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "config.json", operationId: "op-r1");
            _ = tools.ReadProjectPath(project.Id, "config.json", taskId: task.Id, stepId: step1Id, operationId: "op-r1");

            // Step 2: stage edit; simulate crash AFTER disk File.Replace landed ProposedSha256 but BEFORE DB finalized 'committed'
            var sc2 = tools.StageFileChange(project.Id, "landed.txt", "Landed before crash!\n", taskId: task.Id, stepId: step2Id, operationId: "op-w2");
            File.WriteAllText(landedFile, "Landed before crash!\n", Utf8NoBom);
            File.SetLastWriteTimeUtc(landedFile, sentinelWriteUtc);

            // Step 3: stage edit; simulate crash WHILE step was 'running' BEFORE disk write happened
            _ = tools.StageFileChange(project.Id, "unlanded.txt", "Written cleanly on resume!\n", taskId: task.Id, stepId: step3Id, operationId: "op-w3");
        }

        // Inject raw mid-crash SQLite state ('committing' on step2/sc2, 'running' on step3, 'running' on task)
        using (var crashConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(profileDir, "workspace.db"), Pooling = false }.ToString()))
        {
            crashConn.Open();
            using var cmd = crashConn.CreateCommand();
            cmd.CommandText = """
                UPDATE work_tasks SET status = 'running' WHERE id = $tid;
                UPDATE work_steps SET status = 'committing', execution_count = 0 WHERE id = $s2;
                UPDATE work_staged_changes SET status = 'committing', execution_count = 0 WHERE step_id = $s2;
                UPDATE work_steps SET status = 'running', execution_count = 0 WHERE id = $s3;
                """;
            cmd.Parameters.AddWithValue("$tid", taskId);
            cmd.Parameters.AddWithValue("$s2", step2Id);
            cmd.Parameters.AddWithValue("$s3", step3Id);
            cmd.ExecuteNonQuery();
        }

        // Cold restart -> ReconcileTask & ResumeTaskAsync
        using (var reopened = new WorkspaceStore(profileDir))
        await using (var coordinator = new WorkCoordinator(reopened))
        {
            var rec1 = coordinator.ReconcileTask(taskId);
            Require(rec1.AlreadyCompletedStepIds.SequenceEqual([step1Id]), "AlreadyCompletedStepIds mismatch.");
            Require(rec1.ReconciledFromDiskStepIds.SequenceEqual([step2Id]), "ReconciledFromDiskStepIds did not detect crash-landed step 2.");
            Require(rec1.PendingRetryStepIds.SequenceEqual([step3Id, step4Id]), "PendingRetryStepIds mismatch.");
            Require(File.GetLastWriteTimeUtc(landedFile) == sentinelWriteUtc, "ReconcileTask re-wrote landed.txt instead of reconciling idempotently!");
            Require(reopened.RequireWorkStep(step2Id).ExecutionCount == 1 && reopened.RequireWorkStep(step2Id).Status == WorkStepStatus.Completed,
                "Reconciled step 2 did not record ExecutionCount == 1 and status Completed.");
            Require(reopened.ListAssets(projectId).Any(a => a.FileName == "landed.txt" && a.CurrentRevisionNumber == 2),
                "ReconcileTask did not sync WorkspaceAsset v2 revision for crash-landed file.");

            // Second consecutive ReconcileTask call must be idempotent
            var rec2 = coordinator.ReconcileTask(taskId);
            Require(rec2.AlreadyCompletedStepIds.SequenceEqual([step1Id, step2Id]) &&
                    rec2.ReconciledFromDiskStepIds.Count == 0 &&
                    rec2.PendingRetryStepIds.SequenceEqual([step3Id, step4Id]),
                "Second ReconcileTask call was not idempotent.");

            // Grant step 3 (leaving step 4 ungranted) and call ResumeTaskAsync -> executes step 3 once, halts at step 4 awaiting_approval
            coordinator.FileTools.RecordGrant(projectId, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "unlanded.txt", operationId: "op-w3");
            var resume1 = await coordinator.ResumeTaskAsync(taskId);
            Require(resume1.SkippedStepIds.SequenceEqual([step1Id, step2Id]), "Resume 1 did not skip steps 1 & 2.");
            Require(resume1.ExecutedStepIds.SequenceEqual([step3Id]), "Resume 1 did not execute step 3.");
            Require(resume1.HaltedStepId == step4Id && resume1.Task.Status == WorkTaskStatus.AwaitingApproval,
                "Resume 1 did not halt cleanly at ungranted step 4 with awaiting_approval.");
            Require(File.ReadAllText(unlandedFile, Utf8NoBom) == "Written cleanly on resume!\n", "Step 3 did not commit unlanded.txt.");

            // Preview + grant step 4 and call ResumeTaskAsync -> skips steps 1..3, executes step 4 once, completes task
            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            _ = coordinator.CommandRunner.CreatePreview(
                projectId,
                cmdExe,
                ["/c", "echo", "resume-ok"],
                workingDirectory: ".",
                expectedEffects: "Echo resume-ok without modifying files.",
                taskId: taskId,
                stepId: step4Id,
                operationId: "op-c4");
            coordinator.FileTools.RecordGrant(projectId, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, ".", operationId: "op-c4");

            var resume2 = await coordinator.ResumeTaskAsync(taskId);
            Require(resume2.SkippedStepIds.SequenceEqual([step1Id, step2Id, step3Id]) &&
                    resume2.ExecutedStepIds.SequenceEqual([step4Id]) &&
                    resume2.HaltedStepId is null &&
                    resume2.Task.Status == WorkTaskStatus.Completed,
                "Resume 2 did not complete remaining step 4 cleanly.");

            Require(resume2.Task.Steps.All(s => s.Status == WorkStepStatus.Completed && s.ExecutionCount == 1),
                "At-most-once invariant violated: every approved step must have ExecutionCount == 1.");
            Require(File.GetLastWriteTimeUtc(landedFile) == sentinelWriteUtc, "ResumeTaskAsync re-wrote already-landed step 2!");
        }
    }

    // ==================== 10. Mode Switch Preservation & Full m5-accept Workflow ====================

    private static async Task CheckModeSwitchStatePreservationAndFullM5AcceptAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string chatDbPath = Path.Combine(profileDir, "conversations.db");
        string alphaRoot = Path.Combine(sandbox, "alpha-ws");
        string betaRoot = Path.Combine(sandbox, "beta-ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(alphaRoot);
        Directory.CreateDirectory(betaRoot);

        File.WriteAllText(Path.Combine(alphaRoot, "service.cs"), "namespace Alpha;\npublic class Service { public int V => 1; }\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(betaRoot, "service.cs"), "namespace Beta;\npublic class Service { public int V => 100; }\n", Utf8NoBom);

        string threadId;
        const string unicodeDraft = "Draft 🌸 line 1\nReviewing Service.V update";

        // Part A: Chat <-> Work mode switch state preservation across cold restart
        using (var chatStore = new ChatStore(chatDbPath))
        using (var store = new WorkspaceStore(profileDir))
        await using (var coordinator = new WorkCoordinator(store))
        {
            var alpha = store.CreateProject("Alpha Accept", alphaRoot);
            var chatThread = chatStore.CreateThread();
            threadId = chatThread.Id;
            store.BindThread(threadId, alpha.Id, isPrivate: false, draft: "initial", title: "Mode Switch Thread");

            var task = store.CreateWorkTask(alpha.Id, threadId, "Mode Switch Task", [new WorkStepDraft("Step 1")]);

            var workState = coordinator.SwitchThreadModeState(
                new ThreadModeStateUpdate(
                    ThreadId: threadId,
                    ActiveMode: WorkSurfaceMode.Work,
                    Draft: unicodeDraft,
                    SelectionStart: 14,
                    SelectionEnd: 6,
                    CaretIndex: 6,
                    ChatScrollOffsetY: 384.5,
                    WorkScrollOffsetY: 912.25,
                    SelectedTaskId: task.Id,
                    SelectedStepId: task.Steps[0].Id,
                    SelectedAssetIds: ["asset-a", "asset-b"],
                    SelectedExplorerRelativePath: "service.cs"),
                chatStore);

            Require(workState.ActiveMode == WorkSurfaceMode.Work && workState.Draft == unicodeDraft, "Failed to switch to Work mode with draft.");

            // Partial switch back to Chat omitting optional fields -> must preserve every omitted field!
            var backToChat = coordinator.SwitchThreadModeState(
                new ThreadModeStateUpdate(ThreadId: threadId, ActiveMode: WorkSurfaceMode.Chat),
                chatStore);

            Require(backToChat.ActiveMode == WorkSurfaceMode.Chat &&
                    backToChat.Draft == unicodeDraft &&
                    backToChat.SelectionStart == 14 &&
                    backToChat.SelectionEnd == 6 &&
                    backToChat.CaretIndex == 6 &&
                    Math.Abs(backToChat.ChatScrollOffsetY - 384.5) < 0.001 &&
                    Math.Abs(backToChat.WorkScrollOffsetY - 912.25) < 0.001 &&
                    backToChat.SelectedTaskId == task.Id &&
                    backToChat.SelectedStepId == task.Steps[0].Id &&
                    backToChat.SelectedAssetIds.SequenceEqual(["asset-a", "asset-b"]) &&
                    backToChat.SelectedExplorerRelativePath == "service.cs",
                "Switching Work -> Chat lost preserved draft, selection, scroll offset, or active item selection.");

            Require(chatStore.ListThreads().Single(t => t.Id == threadId).Draft == unicodeDraft &&
                    store.GetThreadBinding(threadId)!.Draft == unicodeDraft,
                "Draft did not synchronize across ChatStore and WorkspaceStore.");
        }

        // Part B: Cold restart check on ThreadModeState + Full m5-accept workflow across Alpha and Beta
        string acceptTaskId;
        string alphaId;
        string betaId;

        using (var store = new WorkspaceStore(profileDir))
        await using (var coordinator = new WorkCoordinator(store))
        {
            var recoveredMode = coordinator.GetThreadModeState(threadId);
            Require(recoveredMode.Draft == unicodeDraft &&
                    recoveredMode.SelectionStart == 14 &&
                    recoveredMode.SelectionEnd == 6 &&
                    Math.Abs(recoveredMode.WorkScrollOffsetY - 912.25) < 0.001,
                "ThreadModeState did not survive cold restart.");

            var alpha = store.ListProjects().Single(p => p.Name == "Alpha Accept");
            var beta = store.CreateProject("Beta Accept", betaRoot);
            alphaId = alpha.Id;
            betaId = beta.Id;

            // 1. Inspect folder (read & search)
            coordinator.FileTools.RecordGrant(alpha.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var listing = coordinator.FileTools.ReadProjectPath(alpha.Id, ".", mode: "list", operationId: "accept-list");
            Require(listing.Entries.Any(e => e.Name == "service.cs"), "Accept listing missed service.cs.");
            var search = await coordinator.FileTools.SearchProjectAsync(alpha.Id, "Service", operationId: "accept-search");
            Require(search.Hits.Count == 1 && search.Hits[0].RelativePath == "service.cs", "Accept search failed.");

            // 2. Create & edit task plan
            var acceptTask = store.CreateWorkTask(
                alpha.Id,
                threadId,
                "M5 Acceptance Workflow",
                [
                    new WorkStepDraft("Upgrade Service.V to 2", WorkStepKind.Write, TargetPath: "service.cs", OperationId: "accept-write-v2"),
                    new WorkStepDraft("Rejected experimental edit", WorkStepKind.Write, TargetPath: "service.cs", OperationId: "accept-write-denied"),
                    new WorkStepDraft("Create RELEASE_NOTES.md", WorkStepKind.Write, TargetPath: "RELEASE_NOTES.md", OperationId: "accept-write-notes")
                ]);
            acceptTaskId = acceptTask.Id;

            // 3. Stage & review diff -> grant once & commit atomically (v1 -> v2)
            string v2Content = "namespace Alpha;\npublic class Service { public int V => 2; }\n";
            var scV2 = coordinator.FileTools.StageFileChange(alpha.Id, "service.cs", v2Content, taskId: acceptTask.Id, stepId: acceptTask.Steps[0].Id, operationId: "accept-write-v2");
            Require(scV2.DiffText.Contains("-public class Service { public int V => 1; }", StringComparison.Ordinal) &&
                    scV2.DiffText.Contains("+public class Service { public int V => 2; }", StringComparison.Ordinal),
                "Accept diff did not show V => 1 to V => 2.");
            coordinator.FileTools.RecordGrant(alpha.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "service.cs", operationId: "accept-write-v2");
            var commitV2 = coordinator.FileTools.CommitStagedChange(scV2.Id);
            Require(commitV2.RevisionNumber == 2 && commitV2.ExecutionCount == 1, $"Expected v2 revision on first commit, got v{commitV2.RevisionNumber}.");

            // 4. Test Undo (v2 -> v3) and re-stage/commit (v3 -> v4)
            var undoV2 = coordinator.FileTools.UndoCommittedChange(scV2.Id);
            Require(undoV2.RevisionNumber == 3 && File.ReadAllText(Path.Combine(alphaRoot, "service.cs"), Utf8NoBom).Contains("V => 1", StringComparison.Ordinal),
                "Accept undo did not restore V => 1 at revision v3.");

            var scV4 = coordinator.FileTools.StageFileChange(alpha.Id, "service.cs", v2Content, operationId: "accept-write-v4");
            coordinator.FileTools.RecordGrant(alpha.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "service.cs", operationId: "accept-write-v4");
            var commitV4 = coordinator.FileTools.CommitStagedChange(scV4.Id);
            Require(commitV4.RevisionNumber == 4 && store.GetAssetRevisions(commitV4.AssetId).Count == 4,
                "Re-committing after undo did not advance revisions cleanly to v4.");

            // 5. Test denial on Step 2
            var scDeny = coordinator.FileTools.StageFileChange(alpha.Id, "service.cs", "bad edit\n", taskId: acceptTask.Id, stepId: acceptTask.Steps[1].Id, operationId: "accept-write-denied");
            _ = coordinator.FileTools.DenyStagedChange(scDeny.Id, "Declined risky edit");
            Require(store.RequireWorkStep(acceptTask.Steps[1].Id).Status == WorkStepStatus.Denied, "Denied step status mismatch.");

            // 6. Test concurrent external edit conflict
            var scConflict = coordinator.FileTools.StageFileChange(alpha.Id, "service.cs", "conflicting edit\n", operationId: "accept-conflict");
            coordinator.FileTools.RecordGrant(alpha.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "service.cs", operationId: "accept-conflict");
            string externalHotfix = "namespace Alpha;\npublic class Service { public int V => 2; // hotfix }\n";
            File.WriteAllText(Path.Combine(alphaRoot, "service.cs"), externalHotfix, Utf8NoBom);
            RequireDomainError(() => coordinator.FileTools.CommitStagedChange(scConflict.Id), "concurrent_modification", "Accept concurrent edit guard");
            Require(File.ReadAllText(Path.Combine(alphaRoot, "service.cs"), Utf8NoBom) == externalHotfix, "Concurrent hotfix was overwritten!");

            // 7. Switch Project Alpha <-> Project Beta: verify zero grant/task/file bleed
            _ = store.SwitchProject(beta.Id);
            Require(store.ListWorkTasks(beta.Id).Count == 0 && store.ListWorkGrants(beta.Id).Count == 0, "Alpha tasks or grants bled into Beta.");
            RequireDomainError(() => coordinator.FileTools.ReadProjectPath(beta.Id, "service.cs"), "permission_denied", "Alpha read grant bled into Beta");
            Require(File.ReadAllText(Path.Combine(betaRoot, "service.cs"), Utf8NoBom).Contains("V => 100", StringComparison.Ordinal), "Beta service.cs was mutated.");

            // 8. Stage Step 3 (RELEASE_NOTES.md) & grant once, simulate mid-run interruption before commit
            _ = store.SwitchProject(alpha.Id);
            _ = coordinator.FileTools.StageFileChange(alpha.Id, "RELEASE_NOTES.md", "# Release 1.0\nAll checks green.\n", taskId: acceptTask.Id, stepId: acceptTask.Steps[2].Id, operationId: "accept-write-notes");
            coordinator.FileTools.RecordGrant(alpha.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "RELEASE_NOTES.md", operationId: "accept-write-notes");
        }

        // Simulate interrupted step 3 before restart
        using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(profileDir, "workspace.db"), Pooling = false }.ToString()))
        {
            rawConn.Open();
            using var cmd = rawConn.CreateCommand();
            cmd.CommandText = "UPDATE work_steps SET status = 'running' WHERE operation_id = 'accept-write-notes';";
            cmd.ExecuteNonQuery();
        }

        // 9. Restart -> Reconcile & Resume -> verify file revisions and single execution of every approved action
        using (var finalStore = new WorkspaceStore(profileDir))
        await using (var finalCoordinator = new WorkCoordinator(finalStore))
        {
            var resumeResult = await finalCoordinator.ResumeTaskAsync(acceptTaskId);
            Require(resumeResult.Task.Status == WorkTaskStatus.Completed && resumeResult.HaltedStepId is null,
                "Final m5-accept resume did not complete task.");
            Require(File.ReadAllText(Path.Combine(alphaRoot, "RELEASE_NOTES.md"), Utf8NoBom) == "# Release 1.0\nAll checks green.\n",
                "RELEASE_NOTES.md was not committed on resume.");

            var finalTask = finalStore.RequireWorkTask(acceptTaskId);
            Require(finalTask.Steps[0].Status == WorkStepStatus.Completed && finalTask.Steps[0].ExecutionCount == 1, "Step 1 ExecutionCount != 1.");
            Require(finalTask.Steps[1].Status == WorkStepStatus.Denied && finalTask.Steps[1].ExecutionCount == 0, "Denied Step 2 ExecutionCount != 0.");
            Require(finalTask.Steps[2].Status == WorkStepStatus.Completed && finalTask.Steps[2].ExecutionCount == 1, "Step 3 ExecutionCount != 1.");
            Require(finalStore.ListWorkTasks(betaId).Count == 0 && finalStore.ListWorkTasks(alphaId).Count == 2, "Project task isolation failed after restart.");
        }
    }

    // ==================== 11. Completed-Step Single-Execution Immutability & Undo Backup Hygiene ====================

    private static async Task CheckCompletedStepSingleExecutionAndUndoBackupHygieneAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        string existingPath = Path.Combine(wsRoot, "existing.txt");
        File.WriteAllText(existingPath, "Baseline v1\n", Utf8NoBom);
        string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        using var store = new WorkspaceStore(profileDir);
        var project = store.CreateProject("Immutability Guard Project", wsRoot);
        var tools = new WorkFileTools(store);
        await using var runner = new WorkCommandRunner(store, tools);

        var task = store.CreateWorkTask(
            project.Id,
            threadId: null,
            title: "Completed Step Single Execution Checks",
            initialSteps:
            [
                new WorkStepDraft("Read existing.txt", WorkStepKind.Read, TargetPath: "existing.txt", OperationId: "op-imm-read-1"),
                new WorkStepDraft("Run bounded echo", WorkStepKind.Command, TargetPath: ".", OperationId: "op-imm-cmd-1"),
                new WorkStepDraft("Write task artifact", WorkStepKind.Write, TargetPath: "created.txt", OperationId: "op-imm-write-1")
            ]);

        string readStepId = task.Steps[0].Id;
        string cmdStepId = task.Steps[1].Id;
        string writeStepId = task.Steps[2].Id;

        // (i-a) Complete Read step, then verify CreatePreview targeting it throws invalid_step_state and preserves Kind, CommandRunId, ExecutionCount
        tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "existing.txt", operationId: "op-imm-read-1", taskId: task.Id, stepId: readStepId);
        _ = tools.ReadProjectPath(project.Id, "existing.txt", taskId: task.Id, stepId: readStepId, operationId: "op-imm-read-1");

        RequireDomainError(
            () => runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "tamper"], ".", "Attempt preview on completed read step", taskId: task.Id, stepId: readStepId, operationId: "op-tamper-read"),
            "invalid_step_state",
            "CreatePreview on completed Read step");

        var preservedReadStep = store.RequireWorkStep(readStepId);
        Require(preservedReadStep.Status == WorkStepStatus.Completed &&
                preservedReadStep.Kind == WorkStepKind.Read &&
                preservedReadStep.CommandRunId is null &&
                preservedReadStep.ExecutionCount == 1,
            "CreatePreview on completed Read step mutated step Kind, CommandRunId, or ExecutionCount.");

        // (ii-a) Pre-create two command previews linked to cmdStepId BEFORE completion; run preview 1, then verify preview 2 fails without consuming once grant
        var cmdPreview1 = runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "first-ok"], ".", "First command preview", taskId: task.Id, stepId: cmdStepId, operationId: "op-imm-cmd-1");
        var cmdPreview2 = runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "second-blocked"], ".", "Second pre-created command preview", taskId: task.Id, stepId: cmdStepId, operationId: "op-imm-cmd-2");

        var cmdGrant1 = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, ".", operationId: "op-imm-cmd-1", taskId: task.Id, stepId: cmdStepId);
        var cmdGrant2 = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, ".", operationId: "op-imm-cmd-2", taskId: task.Id, stepId: cmdStepId);

        var cmdRun1 = await runner.RunAsync(cmdPreview1.CommandRunId, cmdGrant1.Id);
        Require(cmdRun1.Status == WorkCommandStatus.Completed && store.RequireWorkGrant(cmdGrant1.Id).Consumed, "First command preview did not complete cleanly.");

        // (i-b) CreatePreview targeting completed Command step throws invalid_step_state and preserves Kind, CommandRunId, ExecutionCount
        RequireDomainError(
            () => runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "third-blocked"], ".", "Preview on completed command step", taskId: task.Id, stepId: cmdStepId, operationId: "op-imm-cmd-3"),
            "invalid_step_state",
            "CreatePreview on completed Command step");

        await RequireDomainErrorAsync(
            () => runner.RunAsync(cmdPreview2.CommandRunId, cmdGrant2.Id),
            "invalid_step_state",
            "RunAsync second pre-created command preview on completed step");
        RequireDomainError(
            () => runner.Start(cmdPreview2.CommandRunId, cmdGrant2.Id),
            "invalid_step_state",
            "Start second pre-created command preview on completed step");

        Require(!store.RequireWorkGrant(cmdGrant2.Id).Consumed, "Rejected second command preview consumed once grant.");
        var preservedCmdStep = store.RequireWorkStep(cmdStepId);
        Require(preservedCmdStep.Status == WorkStepStatus.Completed &&
                preservedCmdStep.Kind == WorkStepKind.Command &&
                preservedCmdStep.CommandRunId == cmdPreview1.CommandRunId &&
                preservedCmdStep.ExitCode == 0 &&
                preservedCmdStep.ExecutionCount == 1,
            "Completed Command step did not preserve Kind, CommandRunId, ExitCode == 0, and ExecutionCount == 1.");

        // (B-ADV-2) Cancelling unused sibling preview cmdPreview2 (and resolving a late approval) must NOT overwrite Completed cmdStepId or unlock re-execution
        await using var coordinator = new WorkCoordinator(store, tools, runner);
        var lateApproval = coordinator.CreatePendingApproval(
            project.Id,
            task.Id,
            cmdStepId,
            new CodexApprovalRequest("req-late-1", CodexApprovalKind.CommandExecution, "thr-1", "turn-1", "item-1", "echo late", wsRoot, "Late approval check", null));
        var resolvedLateApproval = coordinator.DecideApproval(lateApproval.Id, CodexApprovalDecision.Decline);
        Require(resolvedLateApproval.Status == WorkApprovalStatus.Resolved &&
                resolvedLateApproval.Decision == CodexApprovalDecision.Decline,
            "Late Codex approval record did not resolve cleanly.");

        var cancelSiblingCmd = await runner.CancelAsync(cmdPreview2.CommandRunId);
        Require(cancelSiblingCmd.CommandRun.Status == WorkCommandStatus.Cancelled && !cancelSiblingCmd.StoppedProcess,
            "Unused sibling command preview cmdPreview2 was not marked Cancelled.");

        var cmdStepAfterSiblingCancel = store.RequireWorkStep(cmdStepId);
        Require(cmdStepAfterSiblingCancel.Status == WorkStepStatus.Completed &&
                cmdStepAfterSiblingCancel.ExecutionCount == 1 &&
                cmdStepAfterSiblingCancel.ExitCode == 0 &&
                cmdStepAfterSiblingCancel.ErrorCode is null &&
                cmdStepAfterSiblingCancel.CommandRunId == cmdPreview1.CommandRunId &&
                cmdStepAfterSiblingCancel.ApprovalId == cmdGrant1.Id,
            "Cancelling unused sibling preview or resolving late approval corrupted completed Command step status, ExecutionCount, ExitCode, CommandRunId, or ApprovalId.");

        RequireDomainError(
            () => store.UpdateWorkStep(cmdStepId, title: "Rewrite after sibling cancel"),
            "invalid_step_state",
            "UpdateWorkStep on completed Command step after sibling preview cancel");
        RequireDomainError(
            () => store.RemoveWorkStep(cmdStepId),
            "invalid_step_state",
            "RemoveWorkStep on completed Command step after sibling preview cancel");
        RequireDomainError(
            () => runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "after-cancel-blocked"], ".", "Blocked second preview after sibling cancel", taskId: task.Id, stepId: cmdStepId),
            "invalid_step_state",
            "CreatePreview on completed Command step after sibling preview cancel");

        // (ii-b, B-ADV-3 & B-ADV-1) Pre-stage two file changes linked to writeStepId BEFORE completion; commit staged1, verify exact provenance & verify DenyStagedChange(staged2) preserves Completed step
        var staged1 = tools.StageFileChange(project.Id, "created.txt", "Created once\n", taskId: task.Id, stepId: writeStepId, operationId: "op-imm-write-1");
        var staged2 = tools.StageFileChange(project.Id, "existing.txt", "Overwrite attempt\n", taskId: task.Id, stepId: writeStepId, operationId: "op-imm-write-2");
        Require(staged1.SourceSha256 is null && staged2.SourceSha256 is not null, "Expected staged1.SourceSha256 == null and staged2.SourceSha256 != null.");

        var writeGrant1 = tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "created.txt", operationId: "op-imm-write-1", taskId: task.Id, stepId: writeStepId);
        var writeGrant2 = tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "existing.txt", operationId: "op-imm-write-2", taskId: task.Id, stepId: writeStepId);

        var committed1 = tools.CommitStagedChange(staged1.Id, writeGrant1.Id);
        Require(committed1.ExecutionCount == 1 && store.RequireWorkGrant(writeGrant1.Id).Consumed, "First staged change did not commit cleanly.");

        // (B-ADV-3) Completed writeStepId must record staged1's provenance (TargetPath, StagedChangeId, SourceSha256 == null, SourceRevisionId == null), NOT staged2's
        var preservedWriteStep = store.RequireWorkStep(writeStepId);
        Require(preservedWriteStep.Status == WorkStepStatus.Completed &&
                preservedWriteStep.ExecutionCount == 1 &&
                preservedWriteStep.StagedChangeId == staged1.Id &&
                preservedWriteStep.TargetPath == "created.txt" &&
                preservedWriteStep.SourceSha256 is null &&
                preservedWriteStep.SourceRevisionId is null &&
                preservedWriteStep.ResultSha256 == staged1.ProposedSha256,
            "Completed Write step did not record exact committed staged1 provenance (TargetPath, StagedChangeId, SourceSha256, ResultSha256).");

        RequireDomainError(
            () => tools.CommitStagedChange(staged2.Id, writeGrant2.Id),
            "invalid_step_state",
            "CommitStagedChange second pre-staged change on completed step");

        Require(!store.RequireWorkGrant(writeGrant2.Id).Consumed, "Rejected second staged commit consumed once grant.");
        Require(File.ReadAllText(existingPath, Utf8NoBom) == "Baseline v1\n", "Rejected second staged commit modified existing.txt.");
        int bakCountAfterSecondCommit = Directory.Exists(store.WorkUndoDirectory)
            ? Directory.GetFiles(store.WorkUndoDirectory, "*.bak", SearchOption.AllDirectories).Length
            : 0;
        Require(bakCountAfterSecondCommit == 0, $"Expected 0 orphan .bak files in work-undo/, found {bakCountAfterSecondCommit}.");

        // (B-ADV-1) Denying unused sibling draft staged2 cleans up staged2 without demoting completed writeStepId or allowing second execution
        string staged2TmpPath = staged2.StagingFilePath;
        var denySiblingRes = tools.DenyStagedChange(staged2.Id, "Dismiss superseded sibling draft");
        Require(denySiblingRes.Status == "denied" &&
                store.RequireWorkStagedChange(staged2.Id).Status == WorkStagedChangeStatus.Denied &&
                !File.Exists(staged2TmpPath),
            "DenyStagedChange on sibling draft staged2 did not mark staged2 denied and delete its staging file.");

        var writeStepAfterSiblingDeny = store.RequireWorkStep(writeStepId);
        Require(writeStepAfterSiblingDeny.Status == WorkStepStatus.Completed &&
                writeStepAfterSiblingDeny.ExecutionCount == 1 &&
                writeStepAfterSiblingDeny.ErrorCode is null &&
                writeStepAfterSiblingDeny.StagedChangeId == staged1.Id &&
                writeStepAfterSiblingDeny.TargetPath == "created.txt" &&
                writeStepAfterSiblingDeny.SourceSha256 is null &&
                writeStepAfterSiblingDeny.ResultSha256 == staged1.ProposedSha256,
            "DenyStagedChange on sibling draft staged2 demoted or mutated already-Completed writeStepId.");

        RequireDomainError(
            () => store.UpdateWorkStep(writeStepId, title: "Rewrite after sibling deny"),
            "invalid_step_state",
            "UpdateWorkStep on completed Write step after sibling deny");
        RequireDomainError(
            () => store.RemoveWorkStep(writeStepId),
            "invalid_step_state",
            "RemoveWorkStep on completed Write step after sibling deny");
        RequireDomainError(
            () => tools.StageFileChange(project.Id, "existing.txt", "Second execution on completed step\n", taskId: task.Id, stepId: writeStepId),
            "invalid_step_state",
            "StageFileChange on completed Write step after sibling deny");

        // Also verify B-ADV-3 non-null SourceSha256/SourceRevisionId provenance when sw1 edits a tracked file and sw2 creates a new file
        var existingAsset = store.ImportAsset(project.Id, AssetLinkKind.ExternalLink, sourcePath: existingPath);
        var (provenanceStep, _) = store.AddWorkStep(task.Id, new WorkStepDraft("Edit tracked file", WorkStepKind.Write, TargetPath: "other_new.txt", OperationId: "op-prov-existing"));
        var swTracked = tools.StageFileChange(project.Id, "existing.txt", "Baseline v1.1\n", taskId: task.Id, stepId: provenanceStep.Id, operationId: "op-prov-1");
        var swNewSibling = tools.StageFileChange(project.Id, "other_new.txt", "New sibling draft\n", taskId: task.Id, stepId: provenanceStep.Id, operationId: "op-prov-2");
        var grantTracked = tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "existing.txt", operationId: "op-prov-1", taskId: task.Id, stepId: provenanceStep.Id);
        _ = tools.CommitStagedChange(swTracked.Id, grantTracked.Id);
        var completedProvStep = store.RequireWorkStep(provenanceStep.Id);
        Require(completedProvStep.Status == WorkStepStatus.Completed &&
                completedProvStep.StagedChangeId == swTracked.Id &&
                completedProvStep.TargetPath == "existing.txt" &&
                completedProvStep.SourceSha256 == existingAsset.CurrentSha256 &&
                completedProvStep.SourceRevisionId == existingAsset.CurrentRevisionId &&
                completedProvStep.ResultSha256 == swTracked.ProposedSha256,
            "B-ADV-3 tracked-file commit after new-file sibling draft did not record swTracked SourceSha256, SourceRevisionId, TargetPath, and StagedChangeId.");
        _ = tools.DenyStagedChange(swNewSibling.Id, "Clean up unused sibling");
        _ = tools.UndoCommittedChange(swTracked.Id);
        Require(File.ReadAllText(existingPath, Utf8NoBom) == "Baseline v1\n", "Undo after provenance check did not restore Baseline v1.");

        // (ii-c & C-ADV-1) Unlanded commit IO failure cleans up undoBackupPath (.bak) AND unconsumes once write grant so retry after unlock succeeds
        var stagedIoFail = tools.StageFileChange(project.Id, "existing.txt", "Blocked by share mode\n", operationId: "op-io-fail-bak");
        var onceIoGrant = tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "existing.txt", operationId: "op-io-fail-bak");
        bool ioFailedAsExpected = false;
        using (var noDeleteReader = new FileStream(existingPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            _ = noDeleteReader;
            try
            {
                _ = tools.CommitStagedChange(stagedIoFail.Id);
            }
            catch (IOException)
            {
                ioFailedAsExpected = true;
            }
            catch (UnauthorizedAccessException)
            {
                ioFailedAsExpected = true;
            }
        }

        Require(ioFailedAsExpected, "Expected IOException/UnauthorizedAccessException when replacing file open without FileShare.Delete.");
        int bakCountAfterIoFailure = Directory.Exists(store.WorkUndoDirectory)
            ? Directory.GetFiles(store.WorkUndoDirectory, "*.bak", SearchOption.AllDirectories).Length
            : 0;
        var revertedStagedIo = store.RequireWorkStagedChange(stagedIoFail.Id);
        Require(bakCountAfterIoFailure == 0 &&
                revertedStagedIo.Status == WorkStagedChangeStatus.Staged &&
                revertedStagedIo.UndoBackupPath is null &&
                revertedStagedIo.GrantId is null,
            $"Expected 0 orphan .bak files and reverted staged row (UndoBackupPath=null, GrantId=null) after unlanded commit IO failure, found {bakCountAfterIoFailure}.");
        Require(!store.RequireWorkGrant(onceIoGrant.Id).Consumed,
            "Unlanded NTFS file-lock IO failure left once write grant Consumed == true despite 0 landed bytes.");
        Require(File.ReadAllText(existingPath, Utf8NoBom) == "Baseline v1\n", "Unlanded commit failure altered existing.txt.");

        // Retry after file lock closes succeeds using the preserved once grant, and THEN marks the once grant consumed
        var retriedIoCommit = tools.CommitStagedChange(stagedIoFail.Id);
        Require(retriedIoCommit.Status == "committed" &&
                retriedIoCommit.ExecutionCount == 1 &&
                File.ReadAllText(existingPath, Utf8NoBom) == "Blocked by share mode\n" &&
                store.RequireWorkGrant(onceIoGrant.Id).Consumed,
            "Retrying CommitStagedChange after lock release did not succeed and consume the once write grant.");

        var extraStagedSameOp = tools.StageFileChange(project.Id, "existing.txt", "Must fail after once grant consumed\n", operationId: "op-io-fail-bak");
        RequireDomainError(
            () => tools.CommitStagedChange(extraStagedSameOp.Id),
            "permission_denied",
            "Consumed once grant after successful retry must block subsequent commit");
        _ = tools.DenyStagedChange(extraStagedSameOp.Id, "Clean up exhausted-grant stage");

        // Pre-spawn missing executable failure also preserves once command grant and ExecutionCount == 0 for retry
        var (missingExeStep, _) = store.AddWorkStep(task.Id, new WorkStepDraft("Retryable command step", WorkStepKind.Command, TargetPath: ".", OperationId: "op-cmd-prespawn-once"));
        var badExePreview = runner.CreatePreview(project.Id, "nonexistent_kittex_binary_404_check.exe", [], ".", "Missing binary check", taskId: task.Id, stepId: missingExeStep.Id, operationId: "op-cmd-prespawn-once");
        var onceCmdRetryGrant = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, ".", operationId: "op-cmd-prespawn-once", taskId: task.Id, stepId: missingExeStep.Id);
        await RequireDomainErrorAsync(
            () => runner.RunAsync(badExePreview.CommandRunId),
            "executable_not_found",
            "Missing executable pre-spawn failure");
        Require(!store.RequireWorkGrant(onceCmdRetryGrant.Id).Consumed &&
                store.RequireWorkStep(missingExeStep.Id).ExecutionCount == 0,
            "Pre-spawn executable_not_found failure consumed once command grant or incremented ExecutionCount.");

        var fixedExePreview = runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "retry-after-missing-exe-ok"], ".", "Fixed binary retry", taskId: task.Id, stepId: missingExeStep.Id, operationId: "op-cmd-prespawn-once");
        var fixedExeRun = await runner.RunAsync(fixedExePreview.CommandRunId);
        Require(fixedExeRun.Status == WorkCommandStatus.Completed &&
                store.RequireWorkGrant(onceCmdRetryGrant.Id).Consumed &&
                store.RequireWorkStep(missingExeStep.Id).ExecutionCount == 1,
            "Retrying command step with valid preview after pre-spawn missing-executable failure did not succeed and consume once grant.");

        // Crash-window unlanded 'committing' reconciliation clears undo_backup_path/grant_id, deletes stale .bak, unconsumes once grant, and allows clean retry
        string crashUnlandedProfile = Path.Combine(sandbox, "profile-crash-unlanded");
        string crashUnlandedWs = Path.Combine(sandbox, "ws-crash-unlanded");
        Directory.CreateDirectory(crashUnlandedProfile);
        Directory.CreateDirectory(crashUnlandedWs);
        File.WriteAllText(Path.Combine(crashUnlandedWs, "target.txt"), "Original before crash\n", Utf8NoBom);

        string crashTaskId;
        string crashStepId;
        string crashStagedId;
        string crashOnceGrantId;
        string simulatedOrphanBak;

        using (var cStore = new WorkspaceStore(crashUnlandedProfile))
        {
            var cProj = cStore.CreateProject("Unlanded Committing Reconcile", crashUnlandedWs);
            var cTools = new WorkFileTools(cStore);
            var cTask = cStore.CreateWorkTask(cProj.Id, null, "Unlanded Crash Task",
                [new WorkStepDraft("Write target.txt", WorkStepKind.Write, TargetPath: "target.txt", OperationId: "op-unlanded-committing")]);
            crashTaskId = cTask.Id;
            crashStepId = cTask.Steps[0].Id;
            var cStaged = cTools.StageFileChange(cProj.Id, "target.txt", "Landed on retry\n", taskId: crashTaskId, stepId: crashStepId, operationId: "op-unlanded-committing");
            crashStagedId = cStaged.Id;
            var cGrant = cTools.RecordGrant(cProj.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "target.txt", operationId: "op-unlanded-committing", taskId: crashTaskId, stepId: crashStepId);
            crashOnceGrantId = cGrant.Id;

            Directory.CreateDirectory(cStore.WorkUndoDirectory);
            simulatedOrphanBak = Path.Combine(cStore.WorkUndoDirectory, $"{crashStagedId}.bak");
            File.WriteAllText(simulatedOrphanBak, "Original before crash\n", Utf8NoBom);
        }

        using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(crashUnlandedProfile, "workspace.db"), Pooling = false }.ToString()))
        {
            rawConn.Open();
            using var cmd = rawConn.CreateCommand();
            cmd.CommandText = """
                UPDATE work_grants SET consumed = 1 WHERE id = $gid;
                UPDATE work_staged_changes SET status = 'committing', undo_backup_path = $bak, grant_id = $gid WHERE id = $scid;
                UPDATE work_steps SET status = 'committing', approval_id = $gid WHERE id = $sid;
                UPDATE work_tasks SET status = 'running' WHERE id = $tid;
                """;
            cmd.Parameters.AddWithValue("$gid", crashOnceGrantId);
            cmd.Parameters.AddWithValue("$bak", simulatedOrphanBak);
            cmd.Parameters.AddWithValue("$scid", crashStagedId);
            cmd.Parameters.AddWithValue("$sid", crashStepId);
            cmd.Parameters.AddWithValue("$tid", crashTaskId);
            cmd.ExecuteNonQuery();
        }

        using (var cStoreReopen = new WorkspaceStore(crashUnlandedProfile))
        await using (var cCoord = new WorkCoordinator(cStoreReopen))
        {
            var rec = cCoord.ReconcileTask(crashTaskId);
            Require(rec.PendingRetryStepIds.Contains(crashStepId) &&
                    !File.Exists(simulatedOrphanBak) &&
                    !cStoreReopen.RequireWorkGrant(crashOnceGrantId).Consumed,
                "ReconcileTask on unlanded 'committing' staged change did not clean stale .bak and unconsume once grant.");
            var reconciledStaged = cStoreReopen.RequireWorkStagedChange(crashStagedId);
            Require(reconciledStaged.Status == WorkStagedChangeStatus.Staged &&
                    reconciledStaged.UndoBackupPath is null &&
                    reconciledStaged.GrantId is null,
                "ReconcileTask on unlanded 'committing' staged change did not clear UndoBackupPath and GrantId.");

            var resumed = await cCoord.ResumeTaskAsync(crashTaskId);
            Require(resumed.Task.Status == WorkTaskStatus.Completed &&
                    resumed.ExecutedStepIds.SequenceEqual([crashStepId]) &&
                    cStoreReopen.RequireWorkGrant(crashOnceGrantId).Consumed &&
                    File.ReadAllText(Path.Combine(crashUnlandedWs, "target.txt"), Utf8NoBom) == "Landed on retry\n",
                "ResumeTaskAsync after unlanded 'committing' crash reconciliation did not commit cleanly using restored once grant.");
        }
    }

    // ==================== 12. Pairwise Deny Precedence, Library Isolation & Reconciliation Hygiene ====================

    private static async Task CheckPairwiseDenyPrecedenceLibraryIsolationAndReconciliationHygieneAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string externalDir = Path.Combine(sandbox, "external");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsRoot, "secrets"));
        Directory.CreateDirectory(Path.Combine(wsRoot, "src"));
        Directory.CreateDirectory(externalDir);

        string publicPath = Path.Combine(wsRoot, "public.txt");
        string secretPath = Path.Combine(wsRoot, "secrets", "keys.txt");
        string srcPath = Path.Combine(wsRoot, "src", "module.cs");
        string externalCopySrc = Path.Combine(externalDir, "isolated_copy_seed.txt");
        File.WriteAllText(publicPath, "SHARED_PAIRWISE_TOKEN_77 PUBLIC_SAFE_CONTENT ::sym_ok_99\n", Utf8NoBom);
        File.WriteAllText(secretPath, "SHARED_PAIRWISE_TOKEN_77 TOP_SECRET_KEY_LEAK ::sym_ok_99\n", Utf8NoBom);
        File.WriteAllText(srcPath, "namespace Pairwise; public sealed class Module {}\n", Utf8NoBom);
        File.WriteAllText(externalCopySrc, "Managed isolated project copy seed.\n", Utf8NoBom);

        string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        // --- Part 1: Fix 1 (PW-RISK-1) Subpath project_scope deny, once deny vs explicit --grant-id, and task/step-bound once grants ---
        using (var store = new WorkspaceStore(profileDir))
        await using (var coordinator = new WorkCoordinator(store))
        {
            var project = store.CreateProject("Pairwise Hardening Project", wsRoot);
            var tools = coordinator.FileTools;
            var runner = coordinator.CommandRunner;

            var rootReadGrant = tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var rootSearchGrant = tools.RecordGrant(project.Id, WorkCapability.Search, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var rootCmdGrant = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var secretsReadDeny = tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets");

            // Narrower Read project_scope Deny on "secrets" MUST block:
            // (a) direct file read & list, EVEN when explicit --grant-id <rootReadGrant.Id> is supplied
            RequireDomainError(
                () => tools.ReadProjectPath(project.Id, "secrets/keys.txt", mode: "file"),
                "permission_denied",
                "Subpath Read deny blocks direct file read");
            RequireDomainError(
                () => tools.ReadProjectPath(project.Id, "secrets/keys.txt", mode: "file", explicitGrantId: rootReadGrant.Id),
                "permission_denied",
                "Subpath Read deny blocks explicit root --grant-id file read");
            RequireDomainError(
                () => tools.ReadProjectPath(project.Id, "secrets", mode: "list", explicitGrantId: rootReadGrant.Id),
                "permission_denied",
                "Subpath Read deny blocks explicit root --grant-id directory list");

            // (b) root ReadProjectPath (mode == "list") must filter out denied "secrets" child entry
            var rootListing = tools.ReadProjectPath(project.Id, ".", mode: "list", explicitGrantId: rootReadGrant.Id);
            Require(!rootListing.Entries.Any(e => string.Equals(e.Name, "secrets", StringComparison.OrdinalIgnoreCase)) &&
                    rootListing.Entries.Any(e => string.Equals(e.Name, "public.txt", StringComparison.OrdinalIgnoreCase)) &&
                    rootListing.Entries.Any(e => string.Equals(e.Name, "src", StringComparison.OrdinalIgnoreCase)),
                "Root list mode did not filter out subpath-denied 'secrets' directory.");

            // (c) root SearchProjectAsync must NOT exfiltrate denied Read secrets via root Search allow (both FTS5 token & substring walk)
            var ftsSearchWithReadDenyOnly = await tools.SearchProjectAsync(
                project.Id,
                "SHARED_PAIRWISE_TOKEN_77",
                pathPrefix: ".",
                explicitGrantId: rootSearchGrant.Id);
            Require(ftsSearchWithReadDenyOnly.Hits.Count == 1 &&
                    ftsSearchWithReadDenyOnly.Hits[0].RelativePath == "public.txt" &&
                    !ftsSearchWithReadDenyOnly.Hits.Any(h => h.Snippet.Contains("TOP_SECRET_KEY_LEAK", StringComparison.Ordinal)),
                "Root search leaked subpath Read-denied secret via FTS5 hit!");

            var walkSearchWithReadDenyOnly = await tools.SearchProjectAsync(
                project.Id,
                "::sym_ok_99",
                pathPrefix: ".",
                explicitGrantId: rootSearchGrant.Id);
            Require(walkSearchWithReadDenyOnly.Hits.Count == 1 &&
                    walkSearchWithReadDenyOnly.Hits[0].RelativePath == "public.txt",
                "Root search leaked subpath Read-denied secret via supplementary directory walk!");

            // Adding explicit Search project_scope Deny on "secrets" also blocks prefix search with explicit rootSearchGrant.Id & rootReadGrant.Id
            _ = tools.RecordGrant(project.Id, WorkCapability.Search, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets");
            await RequireDomainErrorAsync(
                () => tools.SearchProjectAsync(project.Id, "SHARED_PAIRWISE_TOKEN_77", pathPrefix: "secrets", explicitGrantId: rootSearchGrant.Id),
                "permission_denied",
                "Subpath Search deny blocks explicit rootSearchGrant.Id on secrets prefix");
            await RequireDomainErrorAsync(
                () => tools.SearchProjectAsync(project.Id, "SHARED_PAIRWISE_TOKEN_77", pathPrefix: "secrets", explicitGrantId: rootReadGrant.Id),
                "permission_denied",
                "Subpath Search/Read deny blocks explicit rootReadGrant.Id on secrets prefix");
            _ = secretsReadDeny;

            //Subpath Command project_scope Deny on "secrets" blocks command in "secrets" even with explicit rootCmdGrant.Id
            _ = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets");
            var secretCmdPrev = runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "denied-sub"], "secrets", "Attempt command in denied secrets folder", operationId: "op-cmd-sub-deny");
            await RequireDomainErrorAsync(
                () => runner.RunAsync(secretCmdPrev.CommandRunId, rootCmdGrant.Id),
                "permission_denied",
                "Subpath Command deny blocks explicit rootCmdGrant.Id");

            // (d) Active Once Deny overrides explicit root ProjectScope --grant-id for both WorkFileTools and WorkCommandRunner
            _ = tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.Once, WorkGrantDecision.Deny, "public.txt", operationId: "op-once-denied-read");
            RequireDomainError(
                () => tools.ReadProjectPath(project.Id, "public.txt", mode: "file", operationId: "op-once-denied-read", explicitGrantId: rootReadGrant.Id),
                "permission_denied",
                "Once Read deny blocks explicit rootReadGrant.Id");

            var cmdOnceDenyPrev = runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "blocked-once"], ".", "Command blocked by once deny", operationId: "op-once-denied-cmd");
            _ = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Deny, ".", operationId: "op-once-denied-cmd");
            await RequireDomainErrorAsync(
                () => runner.RunAsync(cmdOnceDenyPrev.CommandRunId, rootCmdGrant.Id),
                "permission_denied",
                "Once Command deny blocks explicit rootCmdGrant.Id");

            // (e) Task/Step-bound Once Allow grants reject cross-task, cross-step, unbound, and mismatched-op consumption
            var task1 = store.CreateWorkTask(
                project.Id,
                null,
                "Task 1 Bound Grants",
                [
                    new WorkStepDraft("T1 Step 1 Write", WorkStepKind.Write, TargetPath: "src/module.cs", OperationId: "op-shared-write"),
                    new WorkStepDraft("T1 Step 2 Write", WorkStepKind.Write, TargetPath: "src/module.cs", OperationId: "op-shared-write"),
                    new WorkStepDraft("T1 Step 3 Read", WorkStepKind.Read, TargetPath: "src/module.cs", OperationId: "op-shared-read"),
                    new WorkStepDraft("T1 Step 4 Cmd", WorkStepKind.Command, TargetPath: "src", OperationId: "op-shared-cmd")
                ]);
            var task2 = store.CreateWorkTask(
                project.Id,
                null,
                "Task 2 Rival Task",
                [
                    new WorkStepDraft("T2 Step 1 Write", WorkStepKind.Write, TargetPath: "src/module.cs", OperationId: "op-shared-write"),
                    new WorkStepDraft("T2 Step 2 Read", WorkStepKind.Read, TargetPath: "src/module.cs", OperationId: "op-shared-read"),
                    new WorkStepDraft("T2 Step 3 Cmd", WorkStepKind.Command, TargetPath: "src", OperationId: "op-shared-cmd")
                ]);

            _ = tools.RevokeGrant(rootReadGrant.Id);
            _ = tools.RevokeGrant(rootCmdGrant.Id);

            var boundWriteGrant = tools.RecordGrant(
                project.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                "src/module.cs", operationId: "op-shared-write", taskId: task1.Id, stepId: task1.Steps[0].Id);
            var boundReadGrant = tools.RecordGrant(
                project.Id, WorkCapability.Read, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                "src/module.cs", operationId: "op-shared-read", taskId: task1.Id, stepId: task1.Steps[2].Id);
            var boundCmdGrant = tools.RecordGrant(
                project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                "src", operationId: "op-shared-cmd", taskId: task1.Id, stepId: task1.Steps[3].Id);

            // Cross-task write theft (implicit & explicit --grant-id) + cross-step write theft + unbound write theft MUST fail
            var rivalStagedTask2 = tools.StageFileChange(project.Id, "src/module.cs", "// stolen by task2\n", taskId: task2.Id, stepId: task2.Steps[0].Id, operationId: "op-shared-write");
            var rivalStagedStep2 = tools.StageFileChange(project.Id, "src/module.cs", "// stolen by step2\n", taskId: task1.Id, stepId: task1.Steps[1].Id, operationId: "op-shared-write");
            var rivalStagedUnbound = tools.StageFileChange(project.Id, "src/module.cs", "// stolen unbound\n", operationId: "op-shared-write");

            RequireDomainError(() => tools.CommitStagedChange(rivalStagedTask2.Id), "permission_denied", "Cross-task once write theft (implicit)");
            RequireDomainError(() => tools.CommitStagedChange(rivalStagedTask2.Id, boundWriteGrant.Id), "permission_denied", "Cross-task once write theft (explicit grantId)");
            RequireDomainError(() => tools.CommitStagedChange(rivalStagedStep2.Id, boundWriteGrant.Id), "permission_denied", "Cross-step once write theft (explicit grantId)");
            RequireDomainError(() => tools.CommitStagedChange(rivalStagedUnbound.Id, boundWriteGrant.Id), "permission_denied", "Unbound once write theft (explicit grantId)");
            Require(!store.RequireWorkGrant(boundWriteGrant.Id).Consumed, "Rejected cross-task/step write attempts consumed bound once grant.");

            // Cross-task & unbound read theft (including null operationId with explicit step-bound grantId) MUST fail
            RequireDomainError(
                () => tools.ReadProjectPath(project.Id, "src/module.cs", taskId: task2.Id, stepId: task2.Steps[1].Id, operationId: "op-shared-read", explicitGrantId: boundReadGrant.Id),
                "permission_denied",
                "Cross-task once read theft");
            RequireDomainError(
                () => tools.ReadProjectPath(project.Id, "src/module.cs", operationId: null, explicitGrantId: boundReadGrant.Id),
                "permission_denied",
                "Unbound once read theft with null operationId");

            // Cross-task command theft MUST fail
            var rivalCmdPrev = runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "rival"], "src", "Rival task command", taskId: task2.Id, stepId: task2.Steps[2].Id, operationId: "op-shared-cmd");
            await RequireDomainErrorAsync(
                () => runner.RunAsync(rivalCmdPrev.CommandRunId, boundCmdGrant.Id),
                "permission_denied",
                "Cross-task once command theft");

            // Legitimate bound Task 1 steps consume their respective once grants cleanly!
            var legitStaged = tools.StageFileChange(project.Id, "src/module.cs", "namespace Pairwise; public sealed class Module { public int V => 2; }\n", taskId: task1.Id, stepId: task1.Steps[0].Id, operationId: "op-shared-write");
            var legitCommit = tools.CommitStagedChange(legitStaged.Id, boundWriteGrant.Id);
            Require(legitCommit.ExecutionCount == 1 && store.RequireWorkGrant(boundWriteGrant.Id).Consumed, "Legitimate step-bound once write commit failed.");

            var legitRead = tools.ReadProjectPath(project.Id, "src/module.cs", taskId: task1.Id, stepId: task1.Steps[2].Id, operationId: "op-shared-read", explicitGrantId: boundReadGrant.Id);
            Require(legitRead.Content!.Contains("V => 2", StringComparison.Ordinal) && store.RequireWorkGrant(boundReadGrant.Id).Consumed, "Legitimate step-bound once read failed.");

            var legitCmdPrev = runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "legit-bound-ok"], "src", "Legit bound command", taskId: task1.Id, stepId: task1.Steps[3].Id, operationId: "op-shared-cmd");
            var legitCmdRun = await runner.RunAsync(legitCmdPrev.CommandRunId, boundCmdGrant.Id);
            Require(legitCmdRun.Status == WorkCommandStatus.Completed && store.RequireWorkGrant(boundCmdGrant.Id).Consumed, "Legitimate step-bound once command failed.");

            // --- Part 2: Fix 2 (PW-1A & PW-1B) library-trial ProjectCopyCount Isolation & Undone New-File Asset Hygiene ---
            var genuineCopy = store.ImportAsset(project.Id, AssetLinkKind.ProjectCopy, sourcePath: externalCopySrc);
            Require(store.GetLibrarySharingOverview().ProjectCopyCount == 1,
                $"Expected ProjectCopyCount == 1 after importing 1 managed copy (despite in-place commit on src/module.cs), got {store.GetLibrarySharingOverview().ProjectCopyCount}.");

            _ = tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

            // Commit edit on unimported public.txt AND create brand-new generated/temp_created.cs
            var editUnimported = tools.StageFileChange(project.Id, "public.txt", "SHARED_PAIRWISE_TOKEN_77 PUBLIC_UPDATED_V2\n", operationId: "op-pw2-edit");
            _ = tools.CommitStagedChange(editUnimported.Id);

            var createNewStage = tools.StageFileChange(project.Id, "generated/temp_created.cs", "// EphemeralUndoSearchToken_8842\npublic static class TempCreated {}\n", operationId: "op-pw2-create");
            var createNewCommit = tools.CommitStagedChange(createNewStage.Id);
            Require(File.Exists(Path.Combine(wsRoot, "generated", "temp_created.cs")), "temp_created.cs was not written on commit.");

            var overviewAfterWorkCommits = store.GetLibrarySharingOverview();
            Require(overviewAfterWorkCommits.ProjectCopyCount == 1,
                $"PW-1A violated: in-place Work commits inflated GetLibrarySharingOverview().ProjectCopyCount to {overviewAfterWorkCommits.ProjectCopyCount} (expected 1).");
            string trialJson = store.ExportLibraryTrialReport("json");
            using (var parsedTrial = JsonDocument.Parse(trialJson))
            {
                Require(parsedTrial.RootElement.GetProperty("projectCopyCount").GetInt32() == 1,
                    "ExportLibraryTrialReport('json') projectCopyCount != 1 after Work commits.");
            }

            // Undo newly created file -> file deleted AND auto-created v1 asset, file_revisions, and workspace_fts entries cleanly removed (zero ghost missing_external rows)
            var undoNewRes = tools.UndoCommittedChange(createNewStage.Id);
            Require(!undoNewRes.RestoredExists && !File.Exists(Path.Combine(wsRoot, "generated", "temp_created.cs")),
                "UndoCommittedChange did not remove newly created temp_created.cs from disk.");
            var assetsAfterNewUndo = store.ListAssets(project.Id);
            Require(!assetsAfterNewUndo.Any(a => a.Id == createNewCommit.AssetId || string.Equals(a.FileName, "temp_created.cs", StringComparison.OrdinalIgnoreCase)),
                "PW-1B violated: UndoCommittedChange on newly created file left phantom asset row in ListAssets!");
            Require(!assetsAfterNewUndo.Any(a => a.HealthStatus == AssetHealthStatus.MissingExternal),
                "PW-1B violated: UndoCommittedChange left a MissingExternal ghost asset row!");
            Require((await store.SearchWorkspaceAsync(project.Id, "EphemeralUndoSearchToken_8842", reindex: false)).Count == 0,
                "PW-1B violated: UndoCommittedChange left stale workspace_fts entry for undone new file!");
            Require(store.GetAsset(genuineCopy.Id) is { HealthStatus: AssetHealthStatus.Ok }, "Genuine managed ProjectCopy asset was disturbed.");

            // Safety check: if a newly created file's asset HAS a user annotation, UndoCommittedChange preserves the asset & annotation rather than deleting user work
            var annotatedNewStage = tools.StageFileChange(project.Id, "generated/annotated_new.md", "# Annotated Draft\nImportant note target.\n", operationId: "op-pw2-ann-new");
            var annotatedNewCommit = tools.CommitStagedChange(annotatedNewStage.Id);
            _ = store.SaveTextAnnotation(project.Id, annotatedNewCommit.AssetId, 0, 17, "Keep user annotation provenance");
            _ = tools.UndoCommittedChange(annotatedNewStage.Id);
            Require(store.GetAsset(annotatedNewCommit.AssetId) is { HealthStatus: AssetHealthStatus.MissingExternal } &&
                    store.ListAnnotations(project.Id, annotatedNewCommit.AssetId).Count == 1,
                "Annotated new-file asset should preserve user annotation across undo.");
        }

        // --- Part 3: Fix 3 (C-ADV-2 Identical-Content Reconciliation Guard & Pending work_approvals Cancellation Hygiene) ---
        string cAdvProfile = Path.Combine(sandbox, "profile-cadv2");
        string cAdvWs = Path.Combine(sandbox, "ws-cadv2");
        Directory.CreateDirectory(cAdvProfile);
        Directory.CreateDirectory(cAdvWs);
        string sameContentFile = Path.Combine(cAdvWs, "same.txt");
        const string identicalText = "Exact same bytes before and after staging\n";
        File.WriteAllText(sameContentFile, identicalText, Utf8NoBom);

        string cAdvProjectId;
        string cAdvTaskId;
        string cAdvStepId;
        string cAdvStagedId;
        string revokedOnceGrantId;

        using (var store = new WorkspaceStore(cAdvProfile))
        {
            var proj = store.CreateProject("C-ADV-2 Project", cAdvWs);
            cAdvProjectId = proj.Id;
            var tools = new WorkFileTools(store);
            var task = store.CreateWorkTask(
                proj.Id,
                null,
                "Identical Content Reconcile Guard Task",
                [new WorkStepDraft("No-op identical write", WorkStepKind.Write, TargetPath: "same.txt", OperationId: "op-cadv2-noop")]);
            cAdvTaskId = task.Id;
            cAdvStepId = task.Steps[0].Id;

            var stagedNoop = tools.StageFileChange(proj.Id, "same.txt", identicalText, taskId: cAdvTaskId, stepId: cAdvStepId, operationId: "op-cadv2-noop");
            cAdvStagedId = stagedNoop.Id;
            Require(stagedNoop.SourceExists && stagedNoop.SourceSha256 == stagedNoop.ProposedSha256, "Expected SourceSha256 == ProposedSha256.");

            var revokedOnce = tools.RecordGrant(proj.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, "same.txt", operationId: "op-cadv2-noop", taskId: cAdvTaskId, stepId: cAdvStepId);
            revokedOnceGrantId = revokedOnce.Id;
            _ = tools.RevokeGrant(revokedOnceGrantId);
        }

        // Simulate crash while step was 'running' (CommittedSha256 is NULL, UndoBackupPath is NULL, write grant was revoked)
        using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(cAdvProfile, "workspace.db"), Pooling = false }.ToString()))
        {
            rawConn.Open();
            using var cmd = rawConn.CreateCommand();
            cmd.CommandText = """
                UPDATE work_tasks SET status = 'running' WHERE id = $tid;
                UPDATE work_steps SET status = 'running', execution_count = 0 WHERE id = $sid;
                """;
            cmd.Parameters.AddWithValue("$tid", cAdvTaskId);
            cmd.Parameters.AddWithValue("$sid", cAdvStepId);
            cmd.ExecuteNonQuery();
        }

        string cancelApprovalTaskId;
        string pendingApproval1Id;
        string timeoutApprovalId = "";

        using (var reopened = new WorkspaceStore(cAdvProfile))
        await using (var coordinator = new WorkCoordinator(reopened))
        {
            var rec = coordinator.ReconcileTask(cAdvTaskId);
            Require(rec.ReconciledFromDiskStepIds.Count == 0 &&
                    rec.PendingRetryStepIds.SequenceEqual([cAdvStepId]),
                "C-ADV-2 violated: uncommitted identical-content staged edit was falsely reconciled as landed from disk!");
            Require(reopened.RequireWorkStagedChange(cAdvStagedId).Status == WorkStagedChangeStatus.Staged &&
                    !reopened.RequireWorkGrant(revokedOnceGrantId).Consumed,
                "C-ADV-2 violated: uncommitted identical-content reconcile promoted staged change or consumed revoked once grant!");

            // Without an active grant, ResumeTaskAsync must halt at awaiting_approval rather than bypassing grant checks
            var haltedResume = await coordinator.ResumeTaskAsync(cAdvTaskId);
            Require(haltedResume.HaltedStepId == cAdvStepId &&
                    haltedResume.Task.Status == WorkTaskStatus.AwaitingApproval,
                "ResumeTaskAsync did not halt at awaiting_approval for ungranted identical-content step.");

            // Now grant once properly -> ResumeTaskAsync commits with real UndoBackupPath -> UndoCommittedChange succeeds cleanly!
            _ = coordinator.FileTools.RecordGrant(
                cAdvProjectId, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                "same.txt", operationId: "op-cadv2-noop", taskId: cAdvTaskId, stepId: cAdvStepId);
            var grantedResume = await coordinator.ResumeTaskAsync(cAdvTaskId);
            Require(grantedResume.Task.Status == WorkTaskStatus.Completed &&
                    grantedResume.ExecutedStepIds.SequenceEqual([cAdvStepId]),
                "ResumeTaskAsync with valid grant did not complete identical-content write step.");

            var undoNoop = coordinator.FileTools.UndoCommittedChange(cAdvStagedId);
            Require(undoNoop.Status == "undone" && undoNoop.RestoredExists &&
                    File.ReadAllText(sameContentFile, Utf8NoBom) == identicalText,
                "UndoCommittedChange failed after legitimate identical-content commit.");

            // Pending work_approvals cancellation hygiene:
            // (a) CancelTaskAsync resolves pending work_approvals to 'cancel' AND unblocks live WaitForApprovalDecisionAsync waiters
            var approvalTask = reopened.CreateWorkTask(
                cAdvProjectId,
                null,
                "Pending Approval Cancel Hygiene Task",
                [new WorkStepDraft("Await Codex approval", WorkStepKind.Command)]);
            cancelApprovalTaskId = approvalTask.Id;

            var pendingApproval = coordinator.CreatePendingApproval(
                cAdvProjectId,
                cancelApprovalTaskId,
                approvalTask.Steps[0].Id,
                new CodexApprovalRequest("req-cancel-1", CodexApprovalKind.CommandExecution, "thr-c", "turn-c", "item-c", "dotnet build", cAdvWs, "Build check", null));
            pendingApproval1Id = pendingApproval.Id;

            Task<CodexApprovalDecision> liveWaitTask = coordinator.WaitForApprovalDecisionAsync(pendingApproval1Id);
            var cancelTaskRes = await coordinator.CancelTaskAsync(cancelApprovalTaskId);
            var waiterDecision = await liveWaitTask.WaitAsync(TimeSpan.FromSeconds(3));
            Require(waiterDecision == CodexApprovalDecision.Cancel,
                $"Expected live approval waiter to resolve to Cancel upon CancelTaskAsync, got {waiterDecision}.");
            Require(cancelTaskRes.Task.Approvals.Single(a => a.Id == pendingApproval1Id) is
                    { Status: WorkApprovalStatus.Resolved, Decision: CodexApprovalDecision.Cancel, ResolvedUtc: not null },
                "FinalizeTaskCancellation did not resolve pending work_approval row to 'cancel'.");

            // (b) HandleCodexApprovalInTaskAsync resolves pending approval to 'cancel' when decisionResolver throws OperationCanceledException
            var timeoutTask = reopened.CreateWorkTask(cAdvProjectId, null, "Approval Timeout Hygiene Task");
            using var approvalTimeoutCts = new CancellationTokenSource();
            bool caughtOce = false;
            try
            {
                _ = await coordinator.HandleCodexApprovalInTaskAsync(
                    projectId: cAdvProjectId,
                    taskId: timeoutTask.Id,
                    stepId: null,
                    request: new CodexApprovalRequest("req-timeout-2", CodexApprovalKind.FileChange, "thr-t", "turn-t", "item-t", null, cAdvWs, "Timeout check", cAdvWs),
                    decisionResolver: async (rec, ct) =>
                    {
                        timeoutApprovalId = rec.Id;
                        approvalTimeoutCts.Cancel();
                        await Task.Delay(Timeout.Infinite, ct);
                        return CodexApprovalDecision.Accept;
                    },
                    cancellationToken: approvalTimeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                caughtOce = true;
            }

            Require(caughtOce && !string.IsNullOrEmpty(timeoutApprovalId), "Expected OperationCanceledException from cancelled decisionResolver.");
            var resolvedTimeoutApproval = reopened.RequireWorkApproval(timeoutApprovalId);
            Require(resolvedTimeoutApproval.Status == WorkApprovalStatus.Resolved &&
                    resolvedTimeoutApproval.Decision == CodexApprovalDecision.Cancel &&
                    resolvedTimeoutApproval.ResolvedUtc is not null,
                "HandleCodexApprovalInTaskAsync left pending approval unresolved on OperationCanceledException.");
        }

        // Cold reopen check on cancelled approval persistence
        using (var finalCheckStore = new WorkspaceStore(cAdvProfile))
        {
            var persistedCancelledApproval = finalCheckStore.RequireWorkApproval(pendingApproval1Id);
            var persistedTimeoutApproval = finalCheckStore.RequireWorkApproval(timeoutApprovalId);
            Require(persistedCancelledApproval.Status == WorkApprovalStatus.Resolved &&
                    persistedCancelledApproval.Decision == CodexApprovalDecision.Cancel &&
                    persistedTimeoutApproval.Status == WorkApprovalStatus.Resolved &&
                    persistedTimeoutApproval.Decision == CodexApprovalDecision.Cancel,
                "Cancelled approval resolution did not persist across cold restart.");
            var cancelledTaskReloaded = finalCheckStore.RequireWorkTask(cancelApprovalTaskId);
            Require(cancelledTaskReloaded.History.Any(h => h.EventKind == "approval_resolved" && h.Status == "cancel"),
                "Cancelled approval resolution was not journaled in work_history_events.");
        }
    }

    // ==================== 13. CHAL-1, CHAL-2 & CHAL-3 Regression Verification ====================

    private static async Task CheckInScopeJunctionGrantsMultiRevisionNewUndoAndBoundCheckAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsRoot, "secrets", "public_sub", "private"));
        Directory.CreateDirectory(Path.Combine(wsRoot, "real_dir"));

        string rootOkFile = Path.Combine(wsRoot, "root_ok.txt");
        string secretKeysFile = Path.Combine(wsRoot, "secrets", "keys.txt");
        string publicSubOpenFile = Path.Combine(wsRoot, "secrets", "public_sub", "open.txt");
        string deepPrivateFile = Path.Combine(wsRoot, "secrets", "public_sub", "private", "deep.txt");
        string realModFile = Path.Combine(wsRoot, "real_dir", "mod.md");

        File.WriteAllText(rootOkFile, "NESTED_TOK_555 ROOT_SAFE_OK ::sym_nest_55\n", Utf8NoBom);
        File.WriteAllText(secretKeysFile, "NESTED_TOK_555 SECRETS_DENIED_LEAK ::sym_nest_55\n", Utf8NoBom);
        File.WriteAllText(publicSubOpenFile, "NESTED_TOK_555 PUBLIC_SUB_OPEN_OK ::sym_nest_55\n", Utf8NoBom);
        File.WriteAllText(deepPrivateFile, "NESTED_TOK_555 DEEP_PRIVATE_DENIED_LEAK ::sym_nest_55\n", Utf8NoBom);
        File.WriteAllText(realModFile, "OriginalCanonical_100!\n", Utf8NoBom);

        string docsAliasJunction = Path.Combine(wsRoot, "docs_alias");
        string aliasDirJunction = Path.Combine(wsRoot, "alias_dir");
        CreateDirectoryJunction(docsAliasJunction, Path.Combine(wsRoot, "secrets"));
        CreateDirectoryJunction(aliasDirJunction, Path.Combine(wsRoot, "real_dir"));

        string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");

        try
        {
            // Verify ScopedFileExplorer.ResolvePhysicalPathSegmentWise expands intermediate directory junctions
            // for both existing files and non-existent trailing child paths.
            string resolvedExistingViaAlias = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(Path.Combine(docsAliasJunction, "keys.txt"));
            Require(string.Equals(resolvedExistingViaAlias, Path.TrimEndingDirectorySeparator(Path.GetFullPath(secretKeysFile)), StringComparison.OrdinalIgnoreCase),
                $"ResolvePhysicalPathSegmentWise did not expand intermediate junction for existing file: '{resolvedExistingViaAlias}' vs '{secretKeysFile}'.");

            string resolvedNewViaAlias = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(Path.Combine(docsAliasJunction, "new_sub", "new_secret.txt"));
            string expectedNewPhysical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(wsRoot, "secrets", "new_sub", "new_secret.txt")));
            Require(string.Equals(resolvedNewViaAlias, expectedNewPhysical, StringComparison.OrdinalIgnoreCase),
                $"ResolvePhysicalPathSegmentWise did not expand intermediate junction for non-existent trailing child: '{resolvedNewViaAlias}' vs '{expectedNewPhysical}'.");

            using (var store = new WorkspaceStore(profileDir))
            await using (var coordinator = new WorkCoordinator(store))
            {
                var project = store.CreateProject("CHAL Remediation Project", wsRoot);
                var tools = coordinator.FileTools;
                var runner = coordinator.CommandRunner;

                // --- CHAL-1 Part A: 4-level grant hierarchy (. allow -> secrets deny -> secrets/public_sub allow -> secrets/public_sub/private deny) ---
                var rootReadAllow = tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
                var rootSearchAllow = tools.RecordGrant(project.Id, WorkCapability.Search, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
                var rootWriteAllow = tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
                var rootCmdAllow = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

                _ = tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets");
                _ = tools.RecordGrant(project.Id, WorkCapability.Search, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets");
                _ = tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets");
                _ = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets");

                _ = tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, "secrets/public_sub");
                _ = tools.RecordGrant(project.Id, WorkCapability.Search, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, "secrets/public_sub");
                _ = tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, "secrets/public_sub");
                _ = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, "secrets/public_sub");

                _ = tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets/public_sub/private");
                _ = tools.RecordGrant(project.Id, WorkCapability.Search, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets/public_sub/private");
                _ = tools.RecordGrant(project.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets/public_sub/private");
                _ = tools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, "secrets/public_sub/private");

                // 1. Read checks through docs_alias junction
                RequireDomainError(
                    () => tools.ReadProjectPath(project.Id, "docs_alias/keys.txt", mode: "file"),
                    "permission_denied",
                    "CHAL-1: docs_alias/keys.txt read must be blocked by secrets Read deny");
                RequireDomainError(
                    () => tools.ReadProjectPath(project.Id, "docs_alias/keys.txt", mode: "file", explicitGrantId: rootReadAllow.Id),
                    "permission_denied",
                    "CHAL-1: docs_alias/keys.txt explicit rootReadAllow must be blocked by secrets Read deny");
                RequireDomainError(
                    () => tools.ReadProjectPath(project.Id, "docs_alias/public_sub/private/deep.txt", mode: "file", explicitGrantId: rootReadAllow.Id),
                    "permission_denied",
                    "CHAL-1: docs_alias/public_sub/private/deep.txt read must be blocked by 4th-level Read deny");

                var openViaAliasRead = tools.ReadProjectPath(project.Id, "docs_alias/public_sub/open.txt", mode: "file");
                Require(openViaAliasRead.Content!.Contains("PUBLIC_SUB_OPEN_OK", StringComparison.Ordinal),
                    "CHAL-1: docs_alias/public_sub/open.txt should be allowed by 3rd-level Read allow.");

                var rootList = tools.ReadProjectPath(project.Id, ".", mode: "list");
                Require(!rootList.Entries.Any(e => string.Equals(e.Name, "docs_alias", StringComparison.OrdinalIgnoreCase) ||
                                                   string.Equals(e.Name, "secrets", StringComparison.OrdinalIgnoreCase)),
                    "CHAL-1: root list mode must hide both denied 'secrets' and junction 'docs_alias'.");
                var pubSubList = tools.ReadProjectPath(project.Id, "docs_alias/public_sub", mode: "list");
                Require(pubSubList.Entries.Any(e => string.Equals(e.Name, "open.txt", StringComparison.OrdinalIgnoreCase)) &&
                        !pubSubList.Entries.Any(e => string.Equals(e.Name, "private", StringComparison.OrdinalIgnoreCase)),
                    "CHAL-1: docs_alias/public_sub list must expose open.txt while hiding 4th-level denied 'private'.");

                // 2. Search checks (--path-prefix . for both FTS5 token & substring walk)
                var ftsSearch = await tools.SearchProjectAsync(project.Id, "NESTED_TOK_555", pathPrefix: ".", explicitGrantId: rootSearchAllow.Id);
                Require(ftsSearch.Hits.Count == 2 &&
                        !ftsSearch.Hits.Any(h => h.Snippet.Contains("DENIED_LEAK", StringComparison.Ordinal) ||
                                                 h.RelativePath.EndsWith("keys.txt", StringComparison.OrdinalIgnoreCase) ||
                                                 h.RelativePath.EndsWith("deep.txt", StringComparison.OrdinalIgnoreCase)) &&
                        ftsSearch.Hits.Count(h => h.RelativePath.EndsWith("open.txt", StringComparison.OrdinalIgnoreCase)) == 1 &&
                        ftsSearch.Hits.Count(h => h.RelativePath == "root_ok.txt") == 1,
                    $"CHAL-1: FTS root search leaked denied files or failed deduplication: hits=[{string.Join(", ", ftsSearch.Hits.Select(h => h.RelativePath))}].");

                var walkSearch = await tools.SearchProjectAsync(project.Id, "::sym_nest_55", pathPrefix: ".", explicitGrantId: rootSearchAllow.Id);
                Require(walkSearch.Hits.Count == 2 &&
                        !walkSearch.Hits.Any(h => h.Snippet.Contains("DENIED_LEAK", StringComparison.Ordinal) ||
                                                  h.RelativePath.EndsWith("keys.txt", StringComparison.OrdinalIgnoreCase) ||
                                                  h.RelativePath.EndsWith("deep.txt", StringComparison.OrdinalIgnoreCase)) &&
                        walkSearch.Hits.Count(h => h.RelativePath.EndsWith("open.txt", StringComparison.OrdinalIgnoreCase)) == 1 &&
                        walkSearch.Hits.Count(h => h.RelativePath == "root_ok.txt") == 1,
                    $"CHAL-1: Walk root search leaked denied files or failed deduplication: hits=[{string.Join(", ", walkSearch.Hits.Select(h => h.RelativePath))}].");

                // 3. Write/Commit checks through docs_alias (existing, 4th-level, and brand-new file inside denied junction!)
                var stageDeniedExisting = tools.StageFileChange(project.Id, "docs_alias/keys.txt", "OVERWRITTEN_SECRET\n");
                RequireDomainError(
                    () => tools.CommitStagedChange(stageDeniedExisting.Id, rootWriteAllow.Id),
                    "permission_denied",
                    "CHAL-1: Commit via docs_alias/keys.txt must be blocked");
                Require(File.ReadAllText(secretKeysFile, Utf8NoBom).Contains("SECRETS_DENIED_LEAK", StringComparison.Ordinal),
                    "CHAL-1: Rejected commit modified secrets/keys.txt!");

                var stageDeniedNew = tools.StageFileChange(project.Id, "docs_alias/new_secret.txt", "BRAND_NEW_SECRET\n");
                RequireDomainError(
                    () => tools.CommitStagedChange(stageDeniedNew.Id, rootWriteAllow.Id),
                    "permission_denied",
                    "CHAL-1: Commit of brand-new file via docs_alias/new_secret.txt must be blocked");
                Require(!File.Exists(Path.Combine(wsRoot, "secrets", "new_secret.txt")),
                    "CHAL-1: Rejected commit created secrets/new_secret.txt!");

                var stageDeniedDeep = tools.StageFileChange(project.Id, "docs_alias/public_sub/private/deep.txt", "OVERWRITTEN_DEEP\n");
                RequireDomainError(
                    () => tools.CommitStagedChange(stageDeniedDeep.Id, rootWriteAllow.Id),
                    "permission_denied",
                    "CHAL-1: Commit via 4th-level docs_alias/public_sub/private/deep.txt must be blocked");

                // Allowed 3rd-level write via docs_alias/public_sub/open.txt succeeds and reverts cleanly
                string origOpenText = File.ReadAllText(publicSubOpenFile, Utf8NoBom);
                var stageAllowedOpen = tools.StageFileChange(project.Id, "docs_alias/public_sub/open.txt", origOpenText + "// allowed edit\n");
                var commitAllowedOpen = tools.CommitStagedChange(stageAllowedOpen.Id);
                Require(commitAllowedOpen.Status == "committed" &&
                        File.ReadAllText(publicSubOpenFile, Utf8NoBom).Contains("// allowed edit", StringComparison.Ordinal),
                    "CHAL-1: Commit via allowed 3rd-level docs_alias/public_sub/open.txt failed.");
                _ = tools.UndoCommittedChange(stageAllowedOpen.Id);

                // 4. Command checks through --working-dir docs_alias, docs_alias/public_sub/private, and allowed docs_alias/public_sub
                var cmdDeniedAlias = runner.CreatePreview(project.Id, cmdExe, ["/c", "cd"], "docs_alias", "Attempt cmd in denied junction");
                await RequireDomainErrorAsync(
                    () => runner.RunAsync(cmdDeniedAlias.CommandRunId, rootCmdAllow.Id),
                    "permission_denied",
                    "CHAL-1: Command in --working-dir docs_alias must be blocked");

                var cmdDeniedDeep = runner.CreatePreview(project.Id, cmdExe, ["/c", "cd"], "docs_alias/public_sub/private", "Attempt cmd in 4th-level denied junction");
                await RequireDomainErrorAsync(
                    () => runner.RunAsync(cmdDeniedDeep.CommandRunId, rootCmdAllow.Id),
                    "permission_denied",
                    "CHAL-1: Command in --working-dir docs_alias/public_sub/private must be blocked");

                var cmdAllowedPubSub = runner.CreatePreview(project.Id, cmdExe, ["/c", "echo", "pub-sub-ok"], "docs_alias/public_sub", "Allowed 3rd-level junction command");
                var cmdAllowedRun = await runner.RunAsync(cmdAllowedPubSub.CommandRunId);
                Require(cmdAllowedRun.Status == WorkCommandStatus.Completed && cmdAllowedRun.Stdout.Contains("pub-sub-ok", StringComparison.Ordinal),
                    "CHAL-1: Command in allowed 3rd-level --working-dir docs_alias/public_sub failed.");

                // 5. Once Deny recorded on real 'secrets/public_sub/open.txt' also blocks access via 'docs_alias/public_sub/open.txt'
                _ = tools.RecordGrant(project.Id, WorkCapability.Read, WorkGrantScopeKind.Once, WorkGrantDecision.Deny, "secrets/public_sub/open.txt", operationId: "op-junc-once-deny");
                RequireDomainError(
                    () => tools.ReadProjectPath(project.Id, "docs_alias/public_sub/open.txt", operationId: "op-junc-once-deny", explicitGrantId: rootReadAllow.Id),
                    "permission_denied",
                    "CHAL-1: Once Deny on real path must block access via junction alias");

                // --- CHAL-1 Part B: Commit & Undo via alias_dir/mod.md advances canonical WorkspaceAsset (aidReal) without minting duplicates ---
                var aidReal = store.ImportAsset(project.Id, AssetLinkKind.ExternalLink, sourcePath: realModFile);
                var annReal = store.SaveTextAnnotation(project.Id, aidReal.Id, 0, 17, "Canonical asset note");
                Require(!annReal.IsStale && aidReal.CurrentRevisionNumber == 1, "Initial aidReal state unexpected.");

                var stageAliasMod = tools.StageFileChange(project.Id, "alias_dir/mod.md", "UpdatedViaJunction_200\n");
                Require(stageAliasMod.SourceRevisionId == aidReal.CurrentRevisionId && stageAliasMod.SourceRevisionNumber == 1,
                    "CHAL-1: Staging via alias_dir/mod.md did not bind SourceRevisionId to canonical asset aidReal.");
                var commitAliasMod = tools.CommitStagedChange(stageAliasMod.Id);
                Require(commitAliasMod.AssetId == aidReal.Id && commitAliasMod.RevisionNumber == 2,
                    $"CHAL-1: Commit via alias_dir/mod.md minted duplicate asset '{commitAliasMod.AssetId}' instead of advancing aidReal '{aidReal.Id}'.");

                var modAssetsAfterCommit = store.ListAssets(project.Id)
                    .Where(a => string.Equals(a.FileName, "mod.md", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                Require(modAssetsAfterCommit.Count == 1 && modAssetsAfterCommit[0].Id == aidReal.Id && modAssetsAfterCommit[0].CurrentRevisionNumber == 2,
                    $"CHAL-1: Expected 1 mod.md asset at rev 2, got count={modAssetsAfterCommit.Count}.");
                Require(store.ListAnnotations(project.Id, aidReal.Id).Single().IsStale,
                    "CHAL-1: Commit via alias_dir/mod.md did not mark canonical asset annotation IsStale = true.");

                var undoAliasMod = tools.UndoCommittedChange(stageAliasMod.Id);
                Require(undoAliasMod.RestoredExists && undoAliasMod.RevisionNumber == 3 &&
                        store.GetAsset(aidReal.Id)?.CurrentRevisionNumber == 3,
                    "CHAL-1: Undo via alias_dir/mod.md did not advance canonical aidReal to revision 3.");

                // --- CHAL-2: Multi-revision brand-new file full LIFO undo leaves zero MissingExternal ghost assets ---
                var stMulti1 = tools.StageFileChange(project.Id, "gen/multi_new.cs", "// MultiNewFtsCanary_7711 v1\npublic class MultiNew { public int V => 1; }\n");
                var cmMulti1 = tools.CommitStagedChange(stMulti1.Id);
                Require(cmMulti1.RevisionNumber == 1, "Expected rev 1 on initial brand-new commit.");

                var stMulti2 = tools.StageFileChange(project.Id, "gen/multi_new.cs", "// MultiNewFtsCanary_7711 v2\npublic class MultiNew { public int V => 2; }\n");
                var cmMulti2 = tools.CommitStagedChange(stMulti2.Id);
                Require(cmMulti2.AssetId == cmMulti1.AssetId && cmMulti2.RevisionNumber == 2, "Expected rev 2 on second commit.");

                var undoMulti2 = tools.UndoCommittedChange(stMulti2.Id);
                Require(undoMulti2.RestoredExists && undoMulti2.RevisionNumber == 3, "Expected rev 3 after undoing v2.");

                var undoMulti1 = tools.UndoCommittedChange(stMulti1.Id);
                Require(!undoMulti1.RestoredExists && !File.Exists(Path.Combine(wsRoot, "gen", "multi_new.cs")),
                    "CHAL-2: Undoing initial creation stMulti1 did not delete gen/multi_new.cs.");

                var allAssetsAfterMultiUndo = store.ListAssets(project.Id);
                Require(!allAssetsAfterMultiUndo.Any(a => a.Id == cmMulti1.AssetId ||
                                                          string.Equals(a.FileName, "multi_new.cs", StringComparison.OrdinalIgnoreCase) ||
                                                          a.HealthStatus == AssetHealthStatus.MissingExternal),
                    "CHAL-2: Multi-revision brand-new file full LIFO undo left a phantom MissingExternal ghost asset!");
                Require((await store.SearchWorkspaceAsync(project.Id, "MultiNewFtsCanary_7711", reindex: false)).Count == 0,
                    "CHAL-2: Multi-revision brand-new file full LIFO undo left stale FTS5 rows!");

                // Safety check: annotated multi-revision brand-new file STILL preserves user annotation & asset on full undo
                var stAnn1 = tools.StageFileChange(project.Id, "gen/multi_ann.md", "# v1\n");
                var cmAnn1 = tools.CommitStagedChange(stAnn1.Id);
                var stAnn2 = tools.StageFileChange(project.Id, "gen/multi_ann.md", "# v2\n");
                _ = tools.CommitStagedChange(stAnn2.Id);
                _ = store.SaveTextAnnotation(project.Id, cmAnn1.AssetId, 0, 4, "Preserve multi-rev user note");
                _ = tools.UndoCommittedChange(stAnn2.Id);
                _ = tools.UndoCommittedChange(stAnn1.Id);
                Require(store.GetAsset(cmAnn1.AssetId) is { HealthStatus: AssetHealthStatus.MissingExternal } &&
                        store.ListAnnotations(project.Id, cmAnn1.AssetId).Count == 1,
                    "Annotated multi-revision brand-new file did not preserve user annotation across full undo.");

                // --- CHAL-3 (Core): CheckGrant honors taskId/stepId on step-bound once grants ---
                var boundTask = store.CreateWorkTask(
                    project.Id,
                    null,
                    "CHAL-3 Bound Check Task",
                    [
                        new WorkStepDraft("Bound write step", WorkStepKind.Write, TargetPath: "root_ok.txt", OperationId: "op-chal3-check"),
                        new WorkStepDraft("Other step", WorkStepKind.Write, TargetPath: "root_ok.txt", OperationId: "op-chal3-check")
                    ]);
                _ = tools.RevokeGrant(rootWriteAllow.Id);
                var stepBoundOnce = tools.RecordGrant(
                    project.Id,
                    WorkCapability.Write,
                    WorkGrantScopeKind.Once,
                    WorkGrantDecision.Allow,
                    scopePath: "root_ok.txt",
                    operationId: "op-chal3-check",
                    taskId: boundTask.Id,
                    stepId: boundTask.Steps[0].Id);

                Require(tools.CheckGrant(project.Id, WorkCapability.Write, "root_ok.txt", "op-chal3-check", stepBoundOnce.Id, taskId: boundTask.Id, stepId: boundTask.Steps[0].Id).Allowed,
                    "CHAL-3: Core CheckGrant returned Allowed=false for matching taskId + stepId + explicitGrantId.");
                Require(tools.CheckGrant(project.Id, WorkCapability.Write, "root_ok.txt", "op-chal3-check", taskId: boundTask.Id, stepId: boundTask.Steps[0].Id).Allowed,
                    "CHAL-3: Core CheckGrant returned Allowed=false for matching taskId + stepId (implicit).");
                Require(!tools.CheckGrant(project.Id, WorkCapability.Write, "root_ok.txt", "op-chal3-check", stepBoundOnce.Id).Allowed,
                    "CHAL-3: Core CheckGrant must return Allowed=false when taskId/stepId are omitted on step-bound once grant.");
                Require(!tools.CheckGrant(project.Id, WorkCapability.Write, "root_ok.txt", "op-chal3-check", stepBoundOnce.Id, taskId: boundTask.Id, stepId: boundTask.Steps[1].Id).Allowed,
                    "CHAL-3: Core CheckGrant must return Allowed=false for wrong stepId.");
            }

            // --- CHAL-1 & CHAL-3 End-to-End CLI Batch Verification (PreviewLoader cache invalidation across junction + work-grant --action check --task-id/--step-id) ---
            string? cliExe = TryFindDesktopExeForWorkCliCheck();
            if (cliExe is not null)
            {
                string cliProfile = Path.Combine(sandbox, "cli-profile");
                string cliWs = Path.Combine(sandbox, "cli-ws");
                Directory.CreateDirectory(cliProfile);
                Directory.CreateDirectory(Path.Combine(cliWs, "real_dir"));
                string cliRealMod = Path.Combine(cliWs, "real_dir", "mod.md");
                // Use identical byte lengths (22 bytes) to prove PreviewLoader.Invalidate evicts cached preview even within the same tick/length!
                File.WriteAllText(cliRealMod, "PreviewCachedOrig_100\n", Utf8NoBom);
                string cliAliasJunction = Path.Combine(cliWs, "alias_dir");
                CreateDirectoryJunction(cliAliasJunction, Path.Combine(cliWs, "real_dir"));

                try
                {
                    // Run an interactive batch session so PreviewLoader stays warm in memory across commit & undo!
                    var psi = new ProcessStartInfo
                    {
                        FileName = cliExe,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.ArgumentList.Add("--cli");
                    psi.ArgumentList.Add("--profile-dir");
                    psi.ArgumentList.Add(cliProfile);
                    psi.ArgumentList.Add("--isolated-vault");
                    psi.ArgumentList.Add("batch");

                    using var proc = Process.Start(psi)
                        ?? throw new InvalidOperationException("Failed to start Kittex.exe --cli batch.");

                    async Task<JsonDocument> SendBatchCmdAsync(object payload)
                    {
                        await proc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(payload));
                        await proc.StandardInput.FlushAsync();
                        string? line = await proc.StandardOutput.ReadLineAsync();
                        Require(!string.IsNullOrWhiteSpace(line), "Unexpected EOF from Kittex.exe --cli batch.");
                        return JsonDocument.Parse(line!);
                    }

                    using (var r1 = await SendBatchCmdAsync(new { id = "1", command = "project-create", args = new Dictionary<string, string> { ["id"] = "p-cli", ["name"] = "CliCheckProj", ["root-path"] = cliWs } }))
                        Require(r1.RootElement.GetProperty("ok").GetBoolean(), "CLI project-create failed.");

                    string cliAssetId;
                    using (var r2 = await SendBatchCmdAsync(new { id = "2", command = "asset-import", args = new Dictionary<string, string> { ["project-id"] = "p-cli", ["mode"] = "link", ["source-path"] = cliRealMod } }))
                    {
                        Require(r2.RootElement.GetProperty("ok").GetBoolean(), "CLI asset-import failed.");
                        cliAssetId = r2.RootElement.GetProperty("data").GetProperty("assetId").GetString()!;
                    }

                    using (var r3 = await SendBatchCmdAsync(new { id = "3", command = "preview-load", args = new Dictionary<string, string> { ["project-id"] = "p-cli", ["path"] = "real_dir/mod.md" } }))
                        Require(r3.RootElement.GetProperty("data").GetProperty("textContent").GetString() == "PreviewCachedOrig_100\n", "Initial CLI preview mismatch.");

                    using (var r4 = await SendBatchCmdAsync(new { id = "4", command = "preview-load", args = new Dictionary<string, string> { ["project-id"] = "p-cli", ["path"] = "real_dir/mod.md" } }))
                        Require(r4.RootElement.GetProperty("data").GetProperty("fromCache").GetBoolean(), "Second CLI preview should hit cache.");

                    string cliTaskId;
                    string cliStepId;
                    using (var r5 = await SendBatchCmdAsync(new { id = "5", command = "work-task", args = new Dictionary<string, string> { ["action"] = "create", ["project-id"] = "p-cli", ["title"] = "CLI Bound Task", ["steps-json"] = "[{\"title\":\"Edit via alias\",\"kind\":\"write\",\"targetPath\":\"alias_dir/mod.md\",\"operationId\":\"op-cli-bound\"}]" } }))
                    {
                        var taskEl = r5.RootElement.GetProperty("data").GetProperty("task");
                        cliTaskId = taskEl.GetProperty("id").GetString()!;
                        cliStepId = taskEl.GetProperty("steps")[0].GetProperty("id").GetString()!;
                    }

                    string cliGrantId;
                    using (var r6 = await SendBatchCmdAsync(new { id = "6", command = "work-grant", args = new Dictionary<string, string> { ["action"] = "record", ["project-id"] = "p-cli", ["capability"] = "write", ["scope-kind"] = "once", ["decision"] = "allow", ["scope-path"] = ".", ["operation-id"] = "op-cli-bound", ["task-id"] = cliTaskId, ["step-id"] = cliStepId } }))
                    {
                        cliGrantId = r6.RootElement.GetProperty("data").GetProperty("grant").GetProperty("id").GetString()!;
                    }

                    // CHAL-3 CLI verification: work-grant --action check with --task-id & --step-id MUST report allowed == true (and false when omitted)
                    using (var rCheckBound = await SendBatchCmdAsync(new { id = "7", command = "work-grant", args = new Dictionary<string, string> { ["action"] = "check", ["project-id"] = "p-cli", ["capability"] = "write", ["target-path"] = "alias_dir/mod.md", ["operation-id"] = "op-cli-bound", ["task-id"] = cliTaskId, ["step-id"] = cliStepId, ["grant-id"] = cliGrantId } }))
                    {
                        Require(rCheckBound.RootElement.GetProperty("ok").GetBoolean() &&
                                rCheckBound.RootElement.GetProperty("data").GetProperty("allowed").GetBoolean(),
                            "CHAL-3: CLI work-grant --action check returned allowed=false when valid --task-id and --step-id were supplied!");
                    }

                    using (var rCheckUnbound = await SendBatchCmdAsync(new { id = "8", command = "work-grant", args = new Dictionary<string, string> { ["action"] = "check", ["project-id"] = "p-cli", ["capability"] = "write", ["target-path"] = "alias_dir/mod.md", ["operation-id"] = "op-cli-bound", ["grant-id"] = cliGrantId } }))
                    {
                        Require(rCheckUnbound.RootElement.GetProperty("ok").GetBoolean() &&
                                !rCheckUnbound.RootElement.GetProperty("data").GetProperty("allowed").GetBoolean(),
                            "CHAL-3: CLI work-grant --action check returned allowed=true when --task-id/--step-id were omitted!");
                    }

                    // Commit via alias_dir/mod.md (exact same 22-byte length!) and verify canonical assetId + immediate PreviewLoader cache eviction on real_dir/mod.md
                    string cliStagedId;
                    using (var rStage = await SendBatchCmdAsync(new { id = "9", command = "work-stage", args = new Dictionary<string, string> { ["project-id"] = "p-cli", ["path"] = "alias_dir/mod.md", ["content"] = "UpdatedViaJuncNew_200\n", ["task-id"] = cliTaskId, ["step-id"] = cliStepId, ["operation-id"] = "op-cli-bound" } }))
                    {
                        cliStagedId = rStage.RootElement.GetProperty("data").GetProperty("stagedChange").GetProperty("id").GetString()!;
                    }

                    using (var rCommit = await SendBatchCmdAsync(new { id = "10", command = "work-commit", args = new Dictionary<string, string> { ["staged-id"] = cliStagedId, ["grant-id"] = cliGrantId } }))
                    {
                        var cmData = rCommit.RootElement.GetProperty("data");
                        Require(cmData.GetProperty("assetId").GetString() == cliAssetId &&
                                cmData.GetProperty("revisionNumber").GetInt32() == 2,
                            "CHAL-1 CLI: work-commit via alias_dir/mod.md did not update canonical cliAssetId to rev 2.");
                    }

                    using (var rPrevAfterCommit = await SendBatchCmdAsync(new { id = "11", command = "preview-load", args = new Dictionary<string, string> { ["project-id"] = "p-cli", ["path"] = "real_dir/mod.md" } }))
                    {
                        var pData = rPrevAfterCommit.RootElement.GetProperty("data");
                        Require(!pData.GetProperty("fromCache").GetBoolean() &&
                                pData.GetProperty("textContent").GetString() == "UpdatedViaJuncNew_200\n",
                            "CHAL-1 CLI: work-commit via alias_dir/mod.md did not invalidate PreviewLoader cache for real_dir/mod.md!");
                    }

                    // Cache again, then undo via alias_dir/mod.md, and verify PreviewLoader cache eviction on real_dir/mod.md
                    using (var rPrevWarm2 = await SendBatchCmdAsync(new { id = "12", command = "preview-load", args = new Dictionary<string, string> { ["project-id"] = "p-cli", ["path"] = "real_dir/mod.md" } }))
                        Require(rPrevWarm2.RootElement.GetProperty("data").GetProperty("fromCache").GetBoolean(), "Expected cached preview hit before undo.");

                    using (var rUndo = await SendBatchCmdAsync(new { id = "13", command = "work-undo", args = new Dictionary<string, string> { ["staged-id"] = cliStagedId } }))
                        Require(rUndo.RootElement.GetProperty("ok").GetBoolean(), "CLI work-undo failed.");

                    using (var rPrevAfterUndo = await SendBatchCmdAsync(new { id = "14", command = "preview-load", args = new Dictionary<string, string> { ["project-id"] = "p-cli", ["path"] = "real_dir/mod.md" } }))
                    {
                        var pData = rPrevAfterUndo.RootElement.GetProperty("data");
                        Require(!pData.GetProperty("fromCache").GetBoolean() &&
                                pData.GetProperty("textContent").GetString() == "PreviewCachedOrig_100\n",
                            "CHAL-1 CLI: work-undo via alias_dir/mod.md did not invalidate PreviewLoader cache for real_dir/mod.md!");
                    }

                    proc.StandardInput.Close();
                    await proc.WaitForExitAsync();
                    Require(proc.ExitCode == 0, $"Kittex.exe --cli batch exited with {proc.ExitCode}.");
                }
                finally
                {
                    SafeUnlinkJunction(cliAliasJunction);
                }
            }
        }
        finally
        {
            SafeUnlinkJunction(aliasDirJunction);
            SafeUnlinkJunction(docsAliasJunction);
        }
    }

    // ==================== 14. Tier 4 Hardening: Cancelled Guard, Resume Error/Interrupt Halt, Command Cancel Race & Crash Grant Linkage ====================

    private static async Task CheckTier4ResumeFailureCancelledGuardCommandRaceAndCrashGrantLinkageAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string tempProjRoot = Path.Combine(sandbox, "temp-proj-ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(tempProjRoot);

        string conflictPath = Path.Combine(wsRoot, "conflict.txt");
        File.WriteAllText(conflictPath, "Baseline v1\n", Utf8NoBom);
        string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");

        using (var store = new WorkspaceStore(profileDir))
        await using (var coordinator = new WorkCoordinator(store))
        {
            var project = store.CreateProject("Tier 4 Hardening Project", wsRoot);

            // --- Part A (F-T4-01): Cancelled tasks reject ResumeTaskAsync & RunCodexTurnInTaskAsync; Completed tasks stay idempotently resumable ---
            var cancelledTask = store.CreateWorkTask(
                project.Id,
                null,
                "Cancelled Guard Task",
                [
                    new WorkStepDraft("Pending note", WorkStepKind.Note, OperationId: "op-t4-cancel-note"),
                    new WorkStepDraft("Pending write", WorkStepKind.Write, TargetPath: "never_created.txt", OperationId: "op-t4-cancel-write")
                ]);
            var cancelRes = await coordinator.CancelTaskAsync(cancelledTask.Id);
            Require(cancelRes.Task.Status == WorkTaskStatus.Cancelled, "Expected cancelledTask to reach Cancelled status.");

            await RequireDomainErrorAsync(
                () => coordinator.ResumeTaskAsync(cancelledTask.Id),
                "invalid_step_state",
                "F-T4-01: ResumeTaskAsync must reject Cancelled tasks");
            Require(store.RequireWorkTask(cancelledTask.Id).Status == WorkTaskStatus.Cancelled &&
                    store.RequireWorkTask(cancelledTask.Id).Steps.All(s => s.ExecutionCount == 0),
                "F-T4-01: Cancelled task was mutated after rejected ResumeTaskAsync.");

            using (var dummyRead = new MemoryStream())
            using (var dummyWrite = new MemoryStream())
            await using (var dummyTransport = new StreamCodexRpcTransport(dummyWrite, dummyRead, leaveOpen: true))
            {
                await RequireDomainErrorAsync(
                    () => coordinator.RunCodexTurnInTaskAsync(project.Id, cancelledTask.Id, null, dummyTransport, "Should reject cancelled"),
                    "invalid_step_state",
                    "F-T4-01: RunCodexTurnInTaskAsync(transport) must reject Cancelled tasks");
            }

            await RequireDomainErrorAsync(
                () => coordinator.RunCodexTurnInTaskAsync(project.Id, cancelledTask.Id, null, cmdExe, ["/c", "echo", "nope"], "Should reject cancelled", CodexApprovalDecision.Decline),
                "invalid_step_state",
                "F-T4-01: RunCodexTurnInTaskAsync(exe) must reject Cancelled tasks before spawning process");

            var idempotentTask = store.CreateWorkTask(
                project.Id,
                null,
                "Completed Idempotent Task",
                [new WorkStepDraft("Single note step", WorkStepKind.Note, OperationId: "op-t4-idem-note")]);
            var firstComplete = await coordinator.ResumeTaskAsync(idempotentTask.Id);
            Require(firstComplete.Task.Status == WorkTaskStatus.Completed &&
                    firstComplete.ExecutedStepIds.SequenceEqual([idempotentTask.Steps[0].Id]),
                "First resume of idempotentTask did not complete.");

            var secondComplete = await coordinator.ResumeTaskAsync(idempotentTask.Id);
            Require(secondComplete.Task.Status == WorkTaskStatus.Completed &&
                    secondComplete.ExecutedStepIds.Count == 0 &&
                    secondComplete.SkippedStepIds.SequenceEqual([idempotentTask.Steps[0].Id]) &&
                    secondComplete.Task.Steps[0].ExecutionCount == 1,
                "F-T4-01: Completed task did not remain idempotently resumable with ExecutionCount == 1.");

            // --- Part B (F-T4-02 / RISK-T4-1): ResumeTaskAsync step failure transitions step & task to Failed (keeping staged change intact for retry), OperationCanceledException marks Interrupted, and RunCodexTurnInTaskAsync journals codex_turn_failed ---
            var failResumeTask = store.CreateWorkTask(
                project.Id,
                null,
                "Resume Failure Halt Task",
                [
                    new WorkStepDraft("Commit conflict.txt", WorkStepKind.Write, TargetPath: "conflict.txt", OperationId: "op-t4-conflict-write")
                ]);
            string conflictStepId = failResumeTask.Steps[0].Id;
            var stagedConflict = coordinator.FileTools.StageFileChange(
                project.Id,
                "conflict.txt",
                "Proposed v2\n",
                taskId: failResumeTask.Id,
                stepId: conflictStepId,
                operationId: "op-t4-conflict-write");
            var conflictOnceGrant = coordinator.FileTools.RecordGrant(
                project.Id,
                WorkCapability.Write,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: "conflict.txt",
                operationId: "op-t4-conflict-write",
                taskId: failResumeTask.Id,
                stepId: conflictStepId);

            // External edit causes CommitStagedChange inside ResumeTaskAsync to throw concurrent_modification
            File.WriteAllText(conflictPath, "External divergent edit!\n", Utf8NoBom);
            await RequireDomainErrorAsync(
                () => coordinator.ResumeTaskAsync(failResumeTask.Id),
                "concurrent_modification",
                "F-T4-02: ResumeTaskAsync must propagate concurrent_modification");

            var haltedTaskAfterError = store.RequireWorkTask(failResumeTask.Id);
            var haltedStepAfterError = store.RequireWorkStep(conflictStepId);
            var preservedStaged = store.RequireWorkStagedChange(stagedConflict.Id);
            Require(haltedTaskAfterError.Status == WorkTaskStatus.Failed,
                $"F-T4-02: Expected task status Failed after mid-resume WorkspaceException, got {haltedTaskAfterError.Status}.");
            Require(haltedStepAfterError.Status == WorkStepStatus.Failed &&
                    haltedStepAfterError.ErrorCode == "concurrent_modification" &&
                    haltedStepAfterError.ExecutionCount == 0,
                $"F-T4-02: Expected step status Failed with error_code='concurrent_modification', got {haltedStepAfterError.Status}/{haltedStepAfterError.ErrorCode}.");
            Require(preservedStaged.Status == WorkStagedChangeStatus.Staged && File.Exists(preservedStaged.StagingFilePath),
                "F-T4-02: Staged change was not preserved in 'staged' state for inspection/retry.");
            Require(!store.RequireWorkGrant(conflictOnceGrant.Id).Consumed,
                "F-T4-02: Failed commit during resume prematurely consumed once grant.");
            Require(haltedTaskAfterError.History.Any(h => h.EventKind == "task_halted" && h.Status == "failed"),
                "F-T4-02: Task history missing task_halted failed event.");
            Require(File.ReadAllText(conflictPath, Utf8NoBom) == "External divergent edit!\n",
                "F-T4-02: Failed resume clobbered external edit.");

            // Restore baseline bytes -> retrying ResumeTaskAsync succeeds cleanly using preserved staged change & unconsumed once grant!
            File.WriteAllText(conflictPath, "Baseline v1\n", Utf8NoBom);
            var recoveredResume = await coordinator.ResumeTaskAsync(failResumeTask.Id);
            Require(recoveredResume.Task.Status == WorkTaskStatus.Completed &&
                    recoveredResume.ExecutedStepIds.SequenceEqual([conflictStepId]) &&
                    store.RequireWorkStep(conflictStepId).ExecutionCount == 1 &&
                    store.RequireWorkGrant(conflictOnceGrant.Id).Consumed &&
                    File.ReadAllText(conflictPath, Utf8NoBom) == "Proposed v2\n",
                "F-T4-02: Retrying ResumeTaskAsync after resolving conflict did not complete step cleanly.");

            // External CancellationToken during ResumeTaskAsync (without CancelTaskAsync) transitions Running -> Interrupted
            using var midResumeCts = new CancellationTokenSource();
            var interruptTask = store.CreateWorkTask(
                project.Id,
                null,
                "External Token Interrupt Task",
                [
                    new WorkStepDraft("Long search/command step", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t4-ext-cancel")
                ]);
            var interruptPreview = coordinator.CommandRunner.CreatePreview(
                project.Id,
                pingExe,
                ["-n", "30", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Wait for external CancellationToken cancellation.",
                timeoutMs: 30_000,
                taskId: interruptTask.Id,
                stepId: interruptTask.Steps[0].Id,
                operationId: "op-t4-ext-cancel");
            coordinator.FileTools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Allow, ".", operationId: "op-t4-ext-cancel");

            Task<WorkResumeResult> runningResumeTask = Task.Run(() => coordinator.ResumeTaskAsync(interruptTask.Id, midResumeCts.Token));
            var waitStartSw = Stopwatch.StartNew();
            while (store.RequireWorkCommandRun(interruptPreview.CommandRunId).Status != WorkCommandStatus.Running &&
                   !runningResumeTask.IsCompleted &&
                   waitStartSw.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(15);
            }

            midResumeCts.Cancel();
            bool caughtOce = false;
            try
            {
                _ = await runningResumeTask;
            }
            catch (OperationCanceledException)
            {
                caughtOce = true;
            }

            var taskAfterOce = store.RequireWorkTask(interruptTask.Id);
            Require(caughtOce &&
                    taskAfterOce.Status == WorkTaskStatus.Interrupted &&
                    taskAfterOce.History.Any(h => h.EventKind == "task_interrupted"),
                $"F-T4-02: Expected external CancellationToken cancellation during ResumeTaskAsync to throw OperationCanceledException and mark task Interrupted, got caughtOce={caughtOce}, status={taskAfterOce.Status}.");

            if (store.RequireWorkCommandRun(interruptPreview.CommandRunId).Pid is { } intPid && intPid > 0)
                await WaitUntilProcessExitedAsync(intPid, TimeSpan.FromSeconds(5));

            // Verify RunCodexTurnInTaskAsync appends codex_turn_failed history event when turn fails
            using (var c2sRead = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None))
            using (var c2sWrite = new AnonymousPipeClientStream(PipeDirection.Out, c2sRead.GetClientHandleAsString()))
            using (var s2cWrite = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None))
            using (var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2cWrite.GetClientHandleAsString()))
            {
                Task failCodexServer = Task.Run(async () =>
                {
                    using var sr = new StreamReader(c2sRead, Utf8NoBom);
                    await using var sw = new StreamWriter(s2cWrite, Utf8NoBom) { NewLine = "\n", AutoFlush = true };

                    using (var initDoc = JsonDocument.Parse((await sr.ReadLineAsync())!))
                        await sw.WriteLineAsync(JsonSerializer.Serialize(new { id = initDoc.RootElement.GetProperty("id").GetInt64(), result = new { userAgent = "codex-fail-mock/1.0" } }));
                    _ = await sr.ReadLineAsync(); // initialized
                    using (var thrDoc = JsonDocument.Parse((await sr.ReadLineAsync())!))
                        await sw.WriteLineAsync(JsonSerializer.Serialize(new { id = thrDoc.RootElement.GetProperty("id").GetInt64(), result = new { thread = new { id = "thr-fail-1" } } }));
                    using (var turnDoc = JsonDocument.Parse((await sr.ReadLineAsync())!))
                        await sw.WriteLineAsync(JsonSerializer.Serialize(new { id = turnDoc.RootElement.GetProperty("id").GetInt64(), result = new { turn = new { id = "turn-fail-1" } } }));

                    await sw.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        method = "turn/completed",
                        @params = new
                        {
                            threadId = "thr-fail-1",
                            turn = new
                            {
                                id = "turn-fail-1",
                                status = "failed",
                                error = new { message = "Simulated upstream Codex turn failure" }
                            }
                        }
                    }));
                });

                bool threwCodexFailure = false;
                await using (var failTransport = new StreamCodexRpcTransport(c2sWrite, s2cRead, leaveOpen: false))
                {
                    try
                    {
                        await coordinator.RunCodexTurnInTaskAsync(project.Id, idempotentTask.Id, null, failTransport, "Trigger failure");
                    }
                    catch (ProviderException)
                    {
                        threwCodexFailure = true;
                    }
                }

                await failCodexServer;
                Require(threwCodexFailure, "Expected ProviderException on failed Codex turn.");
                Require(store.RequireWorkTask(idempotentTask.Id).History.Any(h => h.EventKind == "codex_turn_failed" && h.Status == "failed"),
                    "F-T4-02: RunCodexTurnInTaskAsync did not record codex_turn_failed in task history.");
            }

            // --- Part C (F-T4-03): FinalizeWorkCommandExecution clamps Cancelled + concurrent Start vs CancelTaskAsync race ---
            coordinator.FileTools.RecordGrant(project.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var clampPreview = coordinator.CommandRunner.CreatePreview(
                project.Id,
                pingExe,
                ["-n", "2", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Verify Cancelled status in DB is never overwritten by late exit 0.");
            var clampStarted = coordinator.CommandRunner.Start(clampPreview.CommandRunId);
            Require(clampStarted.Pid > 0, "Expected started ping PID > 0 for clamp check.");

            // Simulate concurrent cancel writing status='cancelled' to SQLite before child exits naturally with code 0
            using (var clampConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(profileDir, "workspace.db"), Pooling = false, DefaultTimeout = 5 }.ToString()))
            {
                clampConn.Open();
                using var cCmd = clampConn.CreateCommand();
                cCmd.CommandText = "UPDATE work_command_runs SET status = 'cancelled', cancelled = 1, error_code = 'cancelled' WHERE id = $id;";
                cCmd.Parameters.AddWithValue("$id", clampPreview.CommandRunId);
                cCmd.ExecuteNonQuery();
            }

            var clampSw = Stopwatch.StartNew();
            while (coordinator.CommandRunner.GetStatus(clampPreview.CommandRunId).IsRunning && clampSw.ElapsedMilliseconds < 6000)
            {
                await Task.Delay(25);
            }
            await WaitUntilProcessExitedAsync(clampStarted.Pid, TimeSpan.FromSeconds(5));

            var afterLateExit = store.RequireWorkCommandRun(clampPreview.CommandRunId);
            Require(afterLateExit.Status == WorkCommandStatus.Cancelled &&
                    afterLateExit.Cancelled &&
                    afterLateExit.ErrorCode == "cancelled",
                $"F-T4-03: Late process exit 0 overwrote Cancelled command status to {afterLateExit.Status}.");

            // Exercise real concurrent Start vs CancelTaskAsync race
            for (int iter = 0; iter < 3; iter++)
            {
                var raceTask = store.CreateWorkTask(
                    project.Id,
                    null,
                    $"Command Start/Cancel Race #{iter}",
                    [new WorkStepDraft("Long ping", WorkStepKind.Command, TargetPath: ".", OperationId: $"op-t4-race-{iter}")]);
                var racePreview = coordinator.CommandRunner.CreatePreview(
                    project.Id,
                    pingExe,
                    ["-n", "30", "127.0.0.1"],
                    workingDirectory: ".",
                    expectedEffects: "Concurrent start/cancel race test.",
                    timeoutMs: 30_000,
                    taskId: raceTask.Id,
                    stepId: raceTask.Steps[0].Id,
                    operationId: $"op-t4-race-{iter}");

                using var gate = new ManualResetEventSlim(false);
                Task<WorkCommandStartResult?> startTask = Task.Run(() =>
                {
                    gate.Wait();
                    try
                    {
                        return (WorkCommandStartResult?)coordinator.CommandRunner.Start(racePreview.CommandRunId);
                    }
                    catch (WorkspaceException)
                    {
                        return null;
                    }
                });
                Task<WorkCancelResult> cancelRaceTask = Task.Run(async () =>
                {
                    gate.Wait();
                    await Task.Yield();
                    return await coordinator.CancelTaskAsync(raceTask.Id);
                });

                gate.Set();
                var startedOrNull = await startTask;
                var cancelledRace = await cancelRaceTask;
                Require(cancelledRace.Task.Status == WorkTaskStatus.Cancelled, "Race task did not end Cancelled.");

                if (startedOrNull is { Pid: > 0 } racedStart)
                {
                    await WaitUntilProcessExitedAsync(racedStart.Pid, TimeSpan.FromSeconds(5));
                }

                // Wait briefly for any background MonitorProcessAsync completion and confirm status stays Cancelled
                var settleSw = Stopwatch.StartNew();
                while (coordinator.CommandRunner.GetStatus(racePreview.CommandRunId).IsRunning && settleSw.ElapsedMilliseconds < 3000)
                {
                    await Task.Delay(25);
                }

                var settledRun = store.RequireWorkCommandRun(racePreview.CommandRunId);
                Require(settledRun.Status == WorkCommandStatus.Cancelled && settledRun.Cancelled,
                    $"F-T4-03: Concurrent Start/Cancel left command run in status {settledRun.Status} instead of Cancelled.");
            }
        }

        // --- Part D (F-T4-04 / RISK-T4-2): Single task/step-bound grant linkage on crash-landed reconciliation (plus project_scope fallback) ---
        string crashProjectId;
        string taskAId;
        string stepAId;
        string stagedAId;
        string grantAId;
        string grantBId;
        string stepProjScopeId;
        string stagedProjScopeId;
        string projScopeWriteGrantId;

        using (var store = new WorkspaceStore(profileDir))
        {
            var project = store.ListProjects().Single(p => p.Name == "Tier 4 Hardening Project");
            crashProjectId = project.Id;
            var tools = new WorkFileTools(store);

            var taskA = store.CreateWorkTask(
                project.Id,
                null,
                "Crash Grant Linkage Task A",
                [
                    new WorkStepDraft("Crash-landed shared opId write", WorkStepKind.Write, TargetPath: "crash_a.txt", OperationId: "op-shared-crash"),
                    new WorkStepDraft("Crash-landed project_scope write", WorkStepKind.Write, TargetPath: "crash_proj_scope.txt", OperationId: "op-proj-scope-crash")
                ]);
            var taskB = store.CreateWorkTask(
                project.Id,
                null,
                "Sibling Task B With Colliding OpId",
                [
                    new WorkStepDraft("Sibling write with same opId", WorkStepKind.Write, TargetPath: "crash_b.txt", OperationId: "op-shared-crash")
                ]);

            taskAId = taskA.Id;
            stepAId = taskA.Steps[0].Id;
            stepProjScopeId = taskA.Steps[1].Id;

            var grantA = tools.RecordGrant(
                project.Id,
                WorkCapability.Write,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: "crash_a.txt",
                operationId: "op-shared-crash",
                taskId: taskA.Id,
                stepId: stepAId);
            var grantB = tools.RecordGrant(
                project.Id,
                WorkCapability.Write,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: "op-shared-crash",
                taskId: taskB.Id,
                stepId: taskB.Steps[0].Id);
            var projScopeWrite = tools.RecordGrant(
                project.Id,
                WorkCapability.Write,
                WorkGrantScopeKind.ProjectScope,
                WorkGrantDecision.Allow,
                scopePath: ".");

            grantAId = grantA.Id;
            grantBId = grantB.Id;
            projScopeWriteGrantId = projScopeWrite.Id;

            var stagedA = tools.StageFileChange(project.Id, "crash_a.txt", "Crash landed A!\n", taskId: taskA.Id, stepId: stepAId, operationId: "op-shared-crash");
            var stagedProj = tools.StageFileChange(project.Id, "crash_proj_scope.txt", "Crash landed via project scope!\n", taskId: taskA.Id, stepId: stepProjScopeId, operationId: "op-proj-scope-crash");
            stagedAId = stagedA.Id;
            stagedProjScopeId = stagedProj.Id;

            File.WriteAllText(Path.Combine(wsRoot, "crash_a.txt"), "Crash landed A!\n", Utf8NoBom);
            File.WriteAllText(Path.Combine(wsRoot, "crash_proj_scope.txt"), "Crash landed via project scope!\n", Utf8NoBom);
        }

        using (var crashConn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(profileDir, "workspace.db"), Pooling = false }.ToString()))
        {
            crashConn.Open();
            using var cmd = crashConn.CreateCommand();
            cmd.CommandText = """
                UPDATE work_tasks SET status = 'running' WHERE id = $tid;
                UPDATE work_steps SET status = 'committing', approval_id = NULL, execution_count = 0 WHERE id IN ($sA, $sP);
                UPDATE work_staged_changes SET status = 'committing', grant_id = NULL, execution_count = 0 WHERE id IN ($scA, $scP);
                """;
            cmd.Parameters.AddWithValue("$tid", taskAId);
            cmd.Parameters.AddWithValue("$sA", stepAId);
            cmd.Parameters.AddWithValue("$sP", stepProjScopeId);
            cmd.Parameters.AddWithValue("$scA", stagedAId);
            cmd.Parameters.AddWithValue("$scP", stagedProjScopeId);
            cmd.ExecuteNonQuery();
        }

        using (var reopened = new WorkspaceStore(profileDir))
        await using (var coordinator = new WorkCoordinator(reopened))
        {
            var rec = coordinator.ReconcileTask(taskAId);
            Require(rec.ReconciledFromDiskStepIds.SequenceEqual([stepAId, stepProjScopeId]),
                "F-T4-04: Expected both crash-landed steps on Task A to reconcile from disk.");
            Require(reopened.RequireWorkGrant(grantAId).Consumed,
                "F-T4-04: Task A's step-bound once grant was not marked consumed on crash-landed reconciliation.");
            Require(!reopened.RequireWorkGrant(grantBId).Consumed,
                "F-T4-04: Reconciling Task A erroneously consumed Task B's step-bound once grant with colliding operationId!");
            Require(reopened.RequireWorkStagedChange(stagedAId).GrantId == grantAId &&
                    reopened.RequireWorkStep(stepAId).ApprovalId == grantAId,
                "F-T4-04: Reconciled staged change and step did not link grantAId.");
            Require(reopened.RequireWorkStagedChange(stagedProjScopeId).GrantId == projScopeWriteGrantId &&
                    reopened.RequireWorkStep(stepProjScopeId).ApprovalId == projScopeWriteGrantId,
                "F-T4-04: Reconciled step without once grant did not link fallback project_scope allow grant ID.");

            // --- Part E (F-T4-05): DeleteProject & DeleteThreadWorkspaceState cleanup hygiene ---
            File.WriteAllText(Path.Combine(tempProjRoot, "disp.txt"), "Disposable v1\n", Utf8NoBom);
            var tempProj = reopened.CreateProject("Disposable Project", tempProjRoot);
            var dispTask = reopened.CreateWorkTask(tempProj.Id, "thr-disp-1", "Disposable Task", [new WorkStepDraft("Stage & commit")]);
            reopened.BindThread("thr-disp-1", tempProj.Id, isPrivate: false, draft: "Keep draft across project delete", title: "Disp Thread");
            _ = reopened.SaveThreadModeState(new ThreadModeStateUpdate(
                ThreadId: "thr-disp-1",
                ProjectId: tempProj.Id,
                ActiveMode: WorkSurfaceMode.Work,
                Draft: "Keep draft across project delete",
                SelectedTaskId: dispTask.Id,
                SelectedStepId: dispTask.Steps[0].Id,
                SelectedAssetIds: ["asset-dangling"],
                SelectedExplorerRelativePath: "disp.txt"), requireKnownThread: false);

            coordinator.FileTools.RecordGrant(tempProj.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var committedDisp = coordinator.FileTools.StageFileChange(tempProj.Id, "disp.txt", "Disposable v2\n", taskId: dispTask.Id);
            _ = coordinator.FileTools.CommitStagedChange(committedDisp.Id);
            string? undoBackupPath = reopened.RequireWorkStagedChange(committedDisp.Id).UndoBackupPath;
            var uncommittedDisp = coordinator.FileTools.StageFileChange(tempProj.Id, "disp.txt", "Disposable v3 uncommitted\n", taskId: dispTask.Id);
            string stagingTempPath = uncommittedDisp.StagingFilePath;

            Require(File.Exists(stagingTempPath) && !string.IsNullOrWhiteSpace(undoBackupPath) && File.Exists(undoBackupPath),
                "Expected disposable project staging .tmp and undo .bak files to exist before DeleteProject.");

            Require(reopened.DeleteProject(tempProj.Id), "DeleteProject returned false.");
            Require(!File.Exists(stagingTempPath) && !File.Exists(undoBackupPath!),
                "F-T4-05: DeleteProject left orphaned work-staging/*.tmp or work-undo/*.bak files.");

            var modeAfterProjDelete = reopened.GetThreadModeState("thr-disp-1", requireKnownThread: false);
            Require(modeAfterProjDelete.Draft == "Keep draft across project delete" &&
                    modeAfterProjDelete.ProjectId is null &&
                    modeAfterProjDelete.SelectedTaskId is null &&
                    modeAfterProjDelete.SelectedStepId is null &&
                    modeAfterProjDelete.SelectedAssetIds.Count == 0 &&
                    modeAfterProjDelete.SelectedExplorerRelativePath is null,
                "F-T4-05: DeleteProject did not scrub dangling project/task/step/asset references from thread_mode_states while preserving draft.");

            reopened.DeleteThreadWorkspaceState("thr-disp-1");
            Require(reopened.GetThreadBinding("thr-disp-1") is null,
                "F-T4-05: DeleteThreadWorkspaceState did not clean project_threads row.");
            _ = crashProjectId;

            // --- Part E.2 (CHAL-T4-01): Concurrent ResumeTaskAsync vs CancelTaskAsync barrier stress check (36 iterations across 0ms/1ms/3ms/10ms) ---
            string raceAllowedRoot = Path.Combine(sandbox, "race-allowed-ws");
            string raceUngrantedRoot = Path.Combine(sandbox, "race-ungranted-ws");
            string raceDeniedRoot = Path.Combine(sandbox, "race-denied-ws");
            Directory.CreateDirectory(raceAllowedRoot);
            Directory.CreateDirectory(raceUngrantedRoot);
            Directory.CreateDirectory(raceDeniedRoot);

            for (int fIdx = 0; fIdx < 8; fIdx++)
            {
                File.WriteAllText(
                    Path.Combine(raceAllowedRoot, $"doc_{fIdx}.txt"),
                    $"Searchable fixture line {fIdx} searchable_token_chal_t4_01\n",
                    Utf8NoBom);
            }
            File.WriteAllText(Path.Combine(raceUngrantedRoot, "readme.txt"), "Ungranted read fixture\n", Utf8NoBom);
            File.WriteAllText(Path.Combine(raceDeniedRoot, "secret.txt"), "Denied read fixture\n", Utf8NoBom);

            var raceAllowedProj = reopened.CreateProject("CHAL-T4-01 Allowed Race Project", raceAllowedRoot);
            var raceUngrantedProj = reopened.CreateProject("CHAL-T4-01 Ungranted Race Project", raceUngrantedRoot);
            var raceDeniedProj = reopened.CreateProject("CHAL-T4-01 Denied Race Project", raceDeniedRoot);

            coordinator.FileTools.RecordGrant(raceAllowedProj.Id, WorkCapability.Search, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            coordinator.FileTools.RecordGrant(raceAllowedProj.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            coordinator.FileTools.RecordGrant(raceAllowedProj.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            coordinator.FileTools.RecordGrant(raceDeniedProj.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, ".");

            int[] raceDelaysMs = [0, 1, 3, 10];

            // (a) 20 iterations: granted [Search, Command, Write] steps across 0ms, 1ms, 3ms, 10ms delays
            for (int iter = 0; iter < 20; iter++)
            {
                int delayMs = raceDelaysMs[iter % raceDelaysMs.Length];
                string writeRelPath = $"cancel_race_{iter}.txt";
                string writeFullPath = Path.Combine(raceAllowedRoot, writeRelPath);

                var multiRaceTask = reopened.CreateWorkTask(
                    raceAllowedProj.Id,
                    null,
                    $"CHAL-T4-01 Granted Multi-Step Race #{iter}",
                    [
                        new WorkStepDraft(
                            "Search project files",
                            WorkStepKind.Search,
                            TargetPath: ".",
                            OperationId: $"op-chal01-search-{iter}",
                            ArgumentsJson: JsonSerializer.Serialize(new { query = "searchable_token_chal_t4_01", pathPrefix = "." })),
                        new WorkStepDraft(
                            "Short bounded ping command",
                            WorkStepKind.Command,
                            TargetPath: ".",
                            OperationId: $"op-chal01-cmd-{iter}",
                            ArgumentsJson: JsonSerializer.Serialize(new
                            {
                                executable = pingExe,
                                arguments = new[] { "-n", "2", "127.0.0.1" },
                                workingDirectory = ".",
                                expectedEffects = "Concurrent resume vs cancel race command step.",
                                timeoutMs = 10_000
                            })),
                        new WorkStepDraft(
                            "Write target file",
                            WorkStepKind.Write,
                            TargetPath: writeRelPath,
                            OperationId: $"op-chal01-write-{iter}",
                            ArgumentsJson: JsonSerializer.Serialize(new { path = writeRelPath, content = $"Should not appear after cancel #{iter}\n" }))
                    ]);
                string writeStepId = multiRaceTask.Steps[2].Id;

                int seq = 0;
                int resumeDoneOrder = 0;
                int cancelDoneOrder = 0;

                using var barrier = new ManualResetEventSlim(false);
                Task<(WorkResumeResult? Result, Exception? Error)> resumeWorker = Task.Run(async () =>
                {
                    barrier.Wait();
                    try
                    {
                        var res = await coordinator.ResumeTaskAsync(multiRaceTask.Id, CancellationToken.None);
                        resumeDoneOrder = Interlocked.Increment(ref seq);
                        return ((WorkResumeResult?)res, (Exception?)null);
                    }
                    catch (Exception ex)
                    {
                        resumeDoneOrder = Interlocked.Increment(ref seq);
                        return (null, ex);
                    }
                });

                Task<(WorkCancelResult Cancel, bool FileExistedAtCancel)> cancelWorker = Task.Run(async () =>
                {
                    barrier.Wait();
                    if (delayMs > 0)
                        await Task.Delay(delayMs);
                    var cancelled = await coordinator.CancelTaskAsync(multiRaceTask.Id);
                    cancelDoneOrder = Interlocked.Increment(ref seq);
                    bool existedAtCancel = File.Exists(writeFullPath);
                    return (cancelled, existedAtCancel);
                });

                barrier.Set();
                var (resumeOutcome, resumeErr) = await resumeWorker;
                var (cancelOutcome, fileExistedAtCancel) = await cancelWorker;

                foreach (var cmdRun in reopened.ListWorkCommandRuns(raceAllowedProj.Id, multiRaceTask.Id))
                {
                    if (cmdRun.Pid is { } rPid && rPid > 0)
                        await WaitUntilProcessExitedAsync(rPid, TimeSpan.FromSeconds(5));
                }

                Require(cancelOutcome.Task.Status == WorkTaskStatus.Cancelled,
                    $"CHAL-T4-01 (a) iter={iter}: CancelTaskAsync returned {cancelOutcome.Task.Status} instead of Cancelled.");
                Require(resumeErr is not OperationCanceledException,
                    $"CHAL-T4-01 (a) iter={iter} (delay={delayMs}ms): ResumeTaskAsync(CancellationToken.None) threw spurious OperationCanceledException.");
                Require(resumeErr is null || (resumeErr is WorkspaceValidationException wve && wve.ErrorCode == "invalid_step_state"),
                    $"CHAL-T4-01 (a) iter={iter} (delay={delayMs}ms): ResumeTaskAsync threw unexpected exception {resumeErr?.GetType().Name}: {resumeErr?.Message}");
                if (cancelDoneOrder < resumeDoneOrder)
                {
                    Require(resumeOutcome is null || resumeOutcome.Task.Status == WorkTaskStatus.Cancelled,
                        $"CHAL-T4-01 (a) iter={iter} (delay={delayMs}ms): ResumeTaskAsync returned Task.Status={resumeOutcome?.Task.Status} after CancelTaskAsync completed.");
                }

                var persistedMulti = reopened.RequireWorkTask(multiRaceTask.Id);
                Require(persistedMulti.Status == WorkTaskStatus.Cancelled,
                    $"CHAL-T4-01 (a) iter={iter} (delay={delayMs}ms): Persisted task status was clobbered to {persistedMulti.Status} instead of Cancelled.");

                bool fileCreatedAfterCancel = !fileExistedAtCancel && File.Exists(writeFullPath);
                Require(!fileCreatedAfterCancel,
                    $"CHAL-T4-01 (a) iter={iter} (delay={delayMs}ms): Write step created '{writeRelPath}' on disk AFTER CancelTaskAsync completed!");
                if (!fileExistedAtCancel)
                {
                    Require(reopened.RequireWorkStep(writeStepId).Status != WorkStepStatus.Completed,
                        $"CHAL-T4-01 (a) iter={iter} (delay={delayMs}ms): Write step marked Completed after CancelTaskAsync completed.");
                }
            }

            // (b) 8 iterations: ungranted Read step (AwaitingApproval path -> persistedStatus == Cancelled)
            for (int iter = 0; iter < 8; iter++)
            {
                int delayMs = raceDelaysMs[iter % raceDelaysMs.Length];
                var ungrantedTask = reopened.CreateWorkTask(
                    raceUngrantedProj.Id,
                    null,
                    $"CHAL-T4-01 Ungranted Read Race #{iter}",
                    [new WorkStepDraft("Read readme.txt without grant", WorkStepKind.Read, TargetPath: "readme.txt", OperationId: $"op-chal01-ungranted-{iter}")]);

                int seq = 0;
                int resumeDoneOrder = 0;
                int cancelDoneOrder = 0;

                using var barrier = new ManualResetEventSlim(false);
                Task<(WorkResumeResult? Result, Exception? Error)> resumeWorker = Task.Run(async () =>
                {
                    barrier.Wait();
                    try
                    {
                        var res = await coordinator.ResumeTaskAsync(ungrantedTask.Id, CancellationToken.None);
                        resumeDoneOrder = Interlocked.Increment(ref seq);
                        return ((WorkResumeResult?)res, (Exception?)null);
                    }
                    catch (Exception ex)
                    {
                        resumeDoneOrder = Interlocked.Increment(ref seq);
                        return (null, ex);
                    }
                });
                Task<WorkCancelResult> cancelWorker = Task.Run(async () =>
                {
                    barrier.Wait();
                    if (delayMs > 0)
                        await Task.Delay(delayMs);
                    var cancelled = await coordinator.CancelTaskAsync(ungrantedTask.Id);
                    cancelDoneOrder = Interlocked.Increment(ref seq);
                    return cancelled;
                });

                barrier.Set();
                var (resumeOutcome, resumeErr) = await resumeWorker;
                var cancelOutcome = await cancelWorker;

                var persistedUngranted = reopened.RequireWorkTask(ungrantedTask.Id);
                Require(cancelOutcome.Task.Status == WorkTaskStatus.Cancelled &&
                        persistedUngranted.Status == WorkTaskStatus.Cancelled,
                    $"CHAL-T4-01 (b) iter={iter} (delay={delayMs}ms): Ungranted Read race left persistedStatus={persistedUngranted.Status} instead of Cancelled.");
                Require(resumeErr is not OperationCanceledException,
                    $"CHAL-T4-01 (b) iter={iter}: ResumeTaskAsync(CancellationToken.None) threw spurious OperationCanceledException.");
                Require(resumeErr is null || (resumeErr is WorkspaceValidationException wve && wve.ErrorCode == "invalid_step_state"),
                    $"CHAL-T4-01 (b) iter={iter}: Unexpected exception {resumeErr?.GetType().Name}: {resumeErr?.Message}");
                if (cancelDoneOrder < resumeDoneOrder)
                {
                    Require(resumeOutcome is null || resumeOutcome.Task.Status == WorkTaskStatus.Cancelled,
                        $"CHAL-T4-01 (b) iter={iter}: Expected ResumeTaskAsync result Cancelled after CancelTaskAsync completed, got {resumeOutcome?.Task.Status}.");
                }
            }

            // (c) 8 iterations: denied Read step (Failed path -> persistedStatus == Cancelled)
            for (int iter = 0; iter < 8; iter++)
            {
                int delayMs = raceDelaysMs[iter % raceDelaysMs.Length];
                var deniedTask = reopened.CreateWorkTask(
                    raceDeniedProj.Id,
                    null,
                    $"CHAL-T4-01 Denied Read Race #{iter}",
                    [new WorkStepDraft("Read secret.txt with deny grant", WorkStepKind.Read, TargetPath: "secret.txt", OperationId: $"op-chal01-denied-{iter}")]);

                int seq = 0;
                int resumeDoneOrder = 0;
                int cancelDoneOrder = 0;

                using var barrier = new ManualResetEventSlim(false);
                Task<(WorkResumeResult? Result, Exception? Error)> resumeWorker = Task.Run(async () =>
                {
                    barrier.Wait();
                    try
                    {
                        var res = await coordinator.ResumeTaskAsync(deniedTask.Id, CancellationToken.None);
                        resumeDoneOrder = Interlocked.Increment(ref seq);
                        return ((WorkResumeResult?)res, (Exception?)null);
                    }
                    catch (Exception ex)
                    {
                        resumeDoneOrder = Interlocked.Increment(ref seq);
                        return (null, ex);
                    }
                });
                Task<WorkCancelResult> cancelWorker = Task.Run(async () =>
                {
                    barrier.Wait();
                    if (delayMs > 0)
                        await Task.Delay(delayMs);
                    var cancelled = await coordinator.CancelTaskAsync(deniedTask.Id);
                    cancelDoneOrder = Interlocked.Increment(ref seq);
                    return cancelled;
                });

                barrier.Set();
                var (resumeOutcome, resumeErr) = await resumeWorker;
                var cancelOutcome = await cancelWorker;

                var persistedDenied = reopened.RequireWorkTask(deniedTask.Id);
                Require(cancelOutcome.Task.Status == WorkTaskStatus.Cancelled &&
                        persistedDenied.Status == WorkTaskStatus.Cancelled,
                    $"CHAL-T4-01 (c) iter={iter} (delay={delayMs}ms): Denied Read race left persistedStatus={persistedDenied.Status} instead of Cancelled.");
                Require(resumeErr is not OperationCanceledException,
                    $"CHAL-T4-01 (c) iter={iter}: ResumeTaskAsync(CancellationToken.None) threw spurious OperationCanceledException.");
                Require(resumeErr is null || (resumeErr is WorkspaceValidationException wve && wve.ErrorCode == "invalid_step_state"),
                    $"CHAL-T4-01 (c) iter={iter}: Unexpected exception {resumeErr?.GetType().Name}: {resumeErr?.Message}");
                if (cancelDoneOrder < resumeDoneOrder)
                {
                    Require(resumeOutcome is null || resumeOutcome.Task.Status == WorkTaskStatus.Cancelled,
                        $"CHAL-T4-01 (c) iter={iter}: Expected ResumeTaskAsync result Cancelled after CancelTaskAsync completed, got {resumeOutcome?.Task.Status}.");
                }
            }

            // --- Part E.3 (CHAL-T4-02): Non-cancel command interruption via external CancellationToken & WorkCoordinator.DisposeAsync ---
            string chal02Root = Path.Combine(sandbox, "chal02-interrupt-ws");
            Directory.CreateDirectory(chal02Root);
            var chal02Proj = reopened.CreateProject("CHAL-T4-02 Command Interrupt Project", chal02Root);

            // (a) External CancellationToken mid-Command on [Note, Command (ping -n 20), Write ("only_after_cmd.txt")] with step-bound Once grant
            string onlyAfterCmdPath = Path.Combine(chal02Root, "only_after_cmd.txt");
            var chal02TaskA = reopened.CreateWorkTask(
                chal02Proj.Id,
                null,
                "CHAL-T4-02 External CT Mid-Command Task",
                [
                    new WorkStepDraft("Step 1 prerequisite note", WorkStepKind.Note, OperationId: "op-chal02-a-note"),
                    new WorkStepDraft("Step 2 prerequisite command", WorkStepKind.Command, TargetPath: ".", OperationId: "op-chal02-a-cmd"),
                    new WorkStepDraft(
                        "Step 3 downstream write",
                        WorkStepKind.Write,
                        TargetPath: "only_after_cmd.txt",
                        OperationId: "op-chal02-a-write",
                        ArgumentsJson: JsonSerializer.Serialize(new { path = "only_after_cmd.txt", content = "Created only after command succeeded\n" }))
                ]);
            string noteStepAId = chal02TaskA.Steps[0].Id;
            string cmdStepAId = chal02TaskA.Steps[1].Id;
            string writeStepAId = chal02TaskA.Steps[2].Id;

            var previewA = coordinator.CommandRunner.CreatePreview(
                chal02Proj.Id,
                pingExe,
                ["-n", "20", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Long command interrupted by external caller CancellationToken.",
                timeoutMs: 30_000,
                taskId: chal02TaskA.Id,
                stepId: cmdStepAId,
                operationId: "op-chal02-a-cmd");
            var onceCmdGrantA = coordinator.FileTools.RecordGrant(
                chal02Proj.Id,
                WorkCapability.Command,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: "op-chal02-a-cmd",
                taskId: chal02TaskA.Id,
                stepId: cmdStepAId);
            var onceWriteGrantA = coordinator.FileTools.RecordGrant(
                chal02Proj.Id,
                WorkCapability.Write,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: "only_after_cmd.txt",
                operationId: "op-chal02-a-write",
                taskId: chal02TaskA.Id,
                stepId: writeStepAId);

            using (var midCtsA = new CancellationTokenSource())
            {
                Task<WorkResumeResult> runningA = Task.Run(() => coordinator.ResumeTaskAsync(chal02TaskA.Id, midCtsA.Token));
                var swWaitA = Stopwatch.StartNew();
                while (reopened.RequireWorkCommandRun(previewA.CommandRunId).Status != WorkCommandStatus.Running &&
                       !runningA.IsCompleted &&
                       swWaitA.ElapsedMilliseconds < 5000)
                {
                    await Task.Delay(15);
                }

                midCtsA.Cancel();
                bool caughtOceA = false;
                try
                {
                    _ = await runningA;
                }
                catch (OperationCanceledException)
                {
                    caughtOceA = true;
                }

                Require(caughtOceA, "CHAL-T4-02 (a): Expected OperationCanceledException on external caller token cancellation.");
            }

            if (reopened.RequireWorkCommandRun(previewA.CommandRunId).Pid is { } pidA && pidA > 0)
                await WaitUntilProcessExitedAsync(pidA, TimeSpan.FromSeconds(5));

            var taskAfterIntA = reopened.RequireWorkTask(chal02TaskA.Id);
            var cmdStepAfterIntA = reopened.RequireWorkStep(cmdStepAId);
            var cmdRunAfterIntA = reopened.RequireWorkCommandRun(previewA.CommandRunId);
            Require(taskAfterIntA.Status == WorkTaskStatus.Interrupted,
                $"CHAL-T4-02 (a): Expected task.Status == Interrupted, got {taskAfterIntA.Status}.");
            Require(cmdStepAfterIntA.Status == WorkStepStatus.Interrupted &&
                    cmdStepAfterIntA.ExecutionCount == 0 &&
                    cmdStepAfterIntA.ApprovalId is null &&
                    cmdStepAfterIntA.ErrorCode == "interrupted",
                $"CHAL-T4-02 (a): Expected cmdStep Interrupted with ExecutionCount=0 and ApprovalId=null, got status={cmdStepAfterIntA.Status}, execCount={cmdStepAfterIntA.ExecutionCount}, approvalId={cmdStepAfterIntA.ApprovalId}, err={cmdStepAfterIntA.ErrorCode}.");
            Require(cmdRunAfterIntA.Status == WorkCommandStatus.Interrupted &&
                    !cmdRunAfterIntA.Cancelled &&
                    cmdRunAfterIntA.ExecutionCount == 0 &&
                    cmdRunAfterIntA.GrantId is null &&
                    cmdRunAfterIntA.ErrorCode == "interrupted",
                $"CHAL-T4-02 (a): Expected commandRun Interrupted with Cancelled=false and ExecutionCount=0, got status={cmdRunAfterIntA.Status}, cancelled={cmdRunAfterIntA.Cancelled}, execCount={cmdRunAfterIntA.ExecutionCount}.");
            Require(taskAfterIntA.History.Any(h => h.EventKind == "command_interrupted" && h.Status == "interrupted"),
                "CHAL-T4-02 (a): Missing command_interrupted history event.");
            Require(!reopened.RequireWorkGrant(onceCmdGrantA.Id).Consumed,
                "CHAL-T4-02 (a): Interrupted command permanently consumed step-bound Once grant!");
            Require(!File.Exists(onlyAfterCmdPath) && reopened.RequireWorkStep(writeStepAId).ExecutionCount == 0,
                "CHAL-T4-02 (a): Downstream Write step executed despite interrupted Command step!");

            var reconciledA = coordinator.ReconcileTask(chal02TaskA.Id);
            Require(reconciledA.Task.Status == WorkTaskStatus.Interrupted &&
                    reconciledA.AlreadyCompletedStepIds.SequenceEqual([noteStepAId]) &&
                    reconciledA.PendingRetryStepIds.SequenceEqual([cmdStepAId, writeStepAId]),
                $"CHAL-T4-02 (a): ReconcileTask did not keep task Interrupted and include cmdStep in PendingRetryStepIds (status={reconciledA.Task.Status}, pending=[{string.Join(",", reconciledA.PendingRetryStepIds)}]).");

            _ = coordinator.CommandRunner.CreatePreview(
                chal02Proj.Id,
                cmdExe,
                ["/c", "echo", "chal02-a-ok"],
                workingDirectory: ".",
                expectedEffects: "Fast replacement command preview after interruption.",
                timeoutMs: 10_000,
                taskId: chal02TaskA.Id,
                stepId: cmdStepAId,
                operationId: "op-chal02-a-cmd");

            var resumedA = await coordinator.ResumeTaskAsync(chal02TaskA.Id, CancellationToken.None);
            Require(resumedA.Task.Status == WorkTaskStatus.Completed &&
                    resumedA.SkippedStepIds.SequenceEqual([noteStepAId]) &&
                    resumedA.ExecutedStepIds.SequenceEqual([cmdStepAId, writeStepAId]),
                $"CHAL-T4-02 (a): Subsequent ResumeTaskAsync did not execute both cmdStep and downstream Write step (skipped=[{string.Join(",", resumedA.SkippedStepIds)}], executed=[{string.Join(",", resumedA.ExecutedStepIds)}]).");
            Require(reopened.RequireWorkGrant(onceCmdGrantA.Id).Consumed &&
                    reopened.RequireWorkGrant(onceWriteGrantA.Id).Consumed &&
                    File.Exists(onlyAfterCmdPath) &&
                    File.ReadAllText(onlyAfterCmdPath, Utf8NoBom) == "Created only after command succeeded\n" &&
                    resumedA.Task.Steps.All(s => s.Status == WorkStepStatus.Completed && s.ExecutionCount == 1),
                "CHAL-T4-02 (a): Resumed task did not consume Once grants, commit file, and finish all 3 steps Completed with ExecutionCount == 1.");

            // Verify 2-step tail-command task [Note, Command] stays Interrupted on ReconcileTask and directly re-executes the Interrupted WorkCommandRun without re-previewing
            var tailCmdTask = reopened.CreateWorkTask(
                chal02Proj.Id,
                null,
                "CHAL-T4-02 Tail Command Direct Retry Task",
                [
                    new WorkStepDraft("Completed lead note", WorkStepKind.Note, OperationId: "op-chal02-tail-note"),
                    new WorkStepDraft("Final command step", WorkStepKind.Command, TargetPath: ".", OperationId: "op-chal02-tail-cmd")
                ]);
            string tailNoteId = tailCmdTask.Steps[0].Id;
            string tailCmdStepId = tailCmdTask.Steps[1].Id;
            var tailPreview = coordinator.CommandRunner.CreatePreview(
                chal02Proj.Id,
                pingExe,
                ["-n", "4", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Direct retry of interrupted tail command run without creating a new preview.",
                timeoutMs: 15_000,
                taskId: tailCmdTask.Id,
                stepId: tailCmdStepId,
                operationId: "op-chal02-tail-cmd");
            var tailOnceGrant = coordinator.FileTools.RecordGrant(
                chal02Proj.Id,
                WorkCapability.Command,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: "op-chal02-tail-cmd",
                taskId: tailCmdTask.Id,
                stepId: tailCmdStepId);

            using (var tailCts = new CancellationTokenSource())
            {
                Task<WorkResumeResult> runningTail = Task.Run(() => coordinator.ResumeTaskAsync(tailCmdTask.Id, tailCts.Token));
                var swTail = Stopwatch.StartNew();
                while (reopened.RequireWorkCommandRun(tailPreview.CommandRunId).Status != WorkCommandStatus.Running &&
                       !runningTail.IsCompleted &&
                       swTail.ElapsedMilliseconds < 5000)
                {
                    await Task.Delay(15);
                }

                tailCts.Cancel();
                try
                {
                    _ = await runningTail;
                }
                catch (OperationCanceledException)
                {
                }
            }

            if (reopened.RequireWorkCommandRun(tailPreview.CommandRunId).Pid is { } tailPid && tailPid > 0)
                await WaitUntilProcessExitedAsync(tailPid, TimeSpan.FromSeconds(5));

            var recTail = coordinator.ReconcileTask(tailCmdTask.Id);
            Require(recTail.Task.Status == WorkTaskStatus.Interrupted &&
                    recTail.PendingRetryStepIds.SequenceEqual([tailCmdStepId]),
                $"CHAL-T4-02 (tail): ReconcileTask promoted Interrupted tail-command task to {recTail.Task.Status} or omitted tailCmdStepId!");
            var resumedTail = await coordinator.ResumeTaskAsync(tailCmdTask.Id, CancellationToken.None);
            Require(resumedTail.Task.Status == WorkTaskStatus.Completed &&
                    resumedTail.SkippedStepIds.SequenceEqual([tailNoteId]) &&
                    resumedTail.ExecutedStepIds.SequenceEqual([tailCmdStepId]) &&
                    reopened.RequireWorkGrant(tailOnceGrant.Id).Consumed &&
                    reopened.RequireWorkCommandRun(tailPreview.CommandRunId).Status == WorkCommandStatus.Completed &&
                    reopened.RequireWorkCommandRun(tailPreview.CommandRunId).ExecutionCount == 1 &&
                    resumedTail.Task.Steps.All(s => s.Status == WorkStepStatus.Completed && s.ExecutionCount == 1),
                "CHAL-T4-02 (tail): Direct retry of Interrupted WorkCommandRun did not complete cleanly with ExecutionCount == 1.");

            // (b) WorkCoordinator.DisposeAsync() mid-Command with CancellationToken.None preserves Interrupted (NEVER Cancelled) and resumes on a new WorkCoordinator
            string onlyAfterDisposePath = Path.Combine(chal02Root, "only_after_dispose.txt");
            var chal02TaskB = reopened.CreateWorkTask(
                chal02Proj.Id,
                null,
                "CHAL-T4-02 DisposeAsync Mid-Command Task",
                [
                    new WorkStepDraft("Step 1 note before dispose", WorkStepKind.Note, OperationId: "op-chal02-b-note"),
                    new WorkStepDraft("Step 2 long command interrupted by DisposeAsync", WorkStepKind.Command, TargetPath: ".", OperationId: "op-chal02-b-cmd"),
                    new WorkStepDraft(
                        "Step 3 write after dispose recovery",
                        WorkStepKind.Write,
                        TargetPath: "only_after_dispose.txt",
                        OperationId: "op-chal02-b-write",
                        ArgumentsJson: JsonSerializer.Serialize(new { path = "only_after_dispose.txt", content = "Created after coordinator reopen\n" }))
                ]);
            string noteStepBId = chal02TaskB.Steps[0].Id;
            string cmdStepBId = chal02TaskB.Steps[1].Id;
            string writeStepBId = chal02TaskB.Steps[2].Id;

            WorkCommandRun previewB;
            WorkGrantRecord onceCmdGrantB;
            WorkGrantRecord onceWriteGrantB;
            var dispCoordinator = new WorkCoordinator(reopened);
            previewB = dispCoordinator.CommandRunner.CreatePreview(
                chal02Proj.Id,
                pingExe,
                ["-n", "20", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Long command interrupted by WorkCoordinator.DisposeAsync().",
                timeoutMs: 30_000,
                taskId: chal02TaskB.Id,
                stepId: cmdStepBId,
                operationId: "op-chal02-b-cmd");
            onceCmdGrantB = dispCoordinator.FileTools.RecordGrant(
                chal02Proj.Id,
                WorkCapability.Command,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: "op-chal02-b-cmd",
                taskId: chal02TaskB.Id,
                stepId: cmdStepBId);
            onceWriteGrantB = dispCoordinator.FileTools.RecordGrant(
                chal02Proj.Id,
                WorkCapability.Write,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: "only_after_dispose.txt",
                operationId: "op-chal02-b-write",
                taskId: chal02TaskB.Id,
                stepId: writeStepBId);

            Task<WorkResumeResult> runningB = Task.Run(() => dispCoordinator.ResumeTaskAsync(chal02TaskB.Id, CancellationToken.None));
            var swWaitB = Stopwatch.StartNew();
            while (reopened.RequireWorkCommandRun(previewB.CommandRunId).Status != WorkCommandStatus.Running &&
                   !runningB.IsCompleted &&
                   swWaitB.ElapsedMilliseconds < 5000)
            {
                await Task.Delay(15);
            }

            await dispCoordinator.DisposeAsync();
            var disposeResumeResult = await runningB;

            if (reopened.RequireWorkCommandRun(previewB.CommandRunId).Pid is { } pidB && pidB > 0)
                await WaitUntilProcessExitedAsync(pidB, TimeSpan.FromSeconds(5));

            var taskAfterDispose = reopened.RequireWorkTask(chal02TaskB.Id);
            var cmdStepAfterDispose = reopened.RequireWorkStep(cmdStepBId);
            var cmdRunAfterDispose = reopened.RequireWorkCommandRun(previewB.CommandRunId);
            Require(disposeResumeResult.Task.Status == WorkTaskStatus.Interrupted &&
                    taskAfterDispose.Status == WorkTaskStatus.Interrupted &&
                    disposeResumeResult.HaltedStepId == cmdStepBId,
                $"CHAL-T4-02 (b): WorkCoordinator.DisposeAsync() left task in {taskAfterDispose.Status} (return={disposeResumeResult.Task.Status}) instead of Interrupted!");
            Require(cmdStepAfterDispose.Status == WorkStepStatus.Interrupted &&
                    cmdStepAfterDispose.ExecutionCount == 0 &&
                    cmdRunAfterDispose.Status == WorkCommandStatus.Interrupted &&
                    !cmdRunAfterDispose.Cancelled &&
                    cmdRunAfterDispose.ExecutionCount == 0,
                $"CHAL-T4-02 (b): Expected cmdStep & cmdRun Interrupted with ExecutionCount=0 after DisposeAsync, got step={cmdStepAfterDispose.Status}, run={cmdRunAfterDispose.Status}.");
            Require(!reopened.RequireWorkGrant(onceCmdGrantB.Id).Consumed,
                "CHAL-T4-02 (b): DisposeAsync mid-command permanently consumed Once grant!");
            Require(!File.Exists(onlyAfterDisposePath),
                "CHAL-T4-02 (b): Downstream Write step executed during DisposeAsync!");

            await using (var freshCoordinator = new WorkCoordinator(reopened))
            {
                var recB = freshCoordinator.ReconcileTask(chal02TaskB.Id);
                Require(recB.Task.Status == WorkTaskStatus.Interrupted &&
                        recB.PendingRetryStepIds.SequenceEqual([cmdStepBId, writeStepBId]),
                    $"CHAL-T4-02 (b): Fresh coordinator ReconcileTask reported status={recB.Task.Status}, pending=[{string.Join(",", recB.PendingRetryStepIds)}].");

                _ = freshCoordinator.CommandRunner.CreatePreview(
                    chal02Proj.Id,
                    cmdExe,
                    ["/c", "echo", "chal02-b-ok"],
                    workingDirectory: ".",
                    expectedEffects: "Fast command preview on fresh coordinator after DisposeAsync.",
                    timeoutMs: 10_000,
                    taskId: chal02TaskB.Id,
                    stepId: cmdStepBId,
                    operationId: "op-chal02-b-cmd");

                var resumedB = await freshCoordinator.ResumeTaskAsync(chal02TaskB.Id, CancellationToken.None);
                Require(resumedB.Task.Status == WorkTaskStatus.Completed &&
                        resumedB.SkippedStepIds.SequenceEqual([noteStepBId]) &&
                        resumedB.ExecutedStepIds.SequenceEqual([cmdStepBId, writeStepBId]) &&
                        reopened.RequireWorkGrant(onceCmdGrantB.Id).Consumed &&
                        reopened.RequireWorkGrant(onceWriteGrantB.Id).Consumed &&
                        File.Exists(onlyAfterDisposePath) &&
                        File.ReadAllText(onlyAfterDisposePath, Utf8NoBom) == "Created after coordinator reopen\n" &&
                        resumedB.Task.Steps.All(s => s.Status == WorkStepStatus.Completed && s.ExecutionCount == 1),
                    "CHAL-T4-02 (b): Fresh WorkCoordinator did not cleanly reconcile and resume shutdown-interrupted task to Completed.");
            }
        }
    }

    // ==================== 15. Tier 5 Direct Command Task Lifecycle, Terminal Immutability & Dispose Race (BUG-M4T5-01..04) ====================

    private static async Task CheckTier5DirectCommandLifecycleImmutabilityAndDisposeRaceAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "workspace");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        await File.WriteAllTextAsync(Path.Combine(wsRoot, "doc.txt"), "Tier 5 unit check content\n", Utf8NoBom);

        string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        string pingExe = Path.Combine(Environment.SystemDirectory, "ping.exe");

        using var store = new WorkspaceStore(profileDir);
        var proj = store.CreateProject("Tier 5 Hardening Project", wsRoot);
        await store.IndexProjectAsync(proj.Id);

        // --- Part 1 (BUG-M4T5-01): Direct WorkCommandRunner lifecycle transitions out of 'running' ---
        await using (var coordinator = new WorkCoordinator(store))
        {
            _ = coordinator.FileTools.RecordGrant(
                proj.Id,
                WorkCapability.Command,
                WorkGrantScopeKind.ProjectScope,
                WorkGrantDecision.Allow,
                scopePath: ".");

            // (a) 1-step command task -> Completed
            var oneStepTask = store.CreateWorkTask(
                proj.Id,
                null,
                "Direct 1-Step Command Task",
                [new WorkStepDraft("Echo ok", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-cmd-1")]);
            var oneStepPrev = coordinator.CommandRunner.CreatePreview(
                proj.Id,
                cmdExe,
                ["/c", "echo", "t5u-ok"],
                workingDirectory: ".",
                expectedEffects: "Direct 1-step echo",
                taskId: oneStepTask.Id,
                stepId: oneStepTask.Steps[0].Id,
                operationId: "op-t5u-cmd-1");
            var oneStepRun = await coordinator.CommandRunner.RunAsync(oneStepPrev.CommandRunId);
            var oneStepAfter = store.RequireWorkTask(oneStepTask.Id);
            Require(oneStepRun.Status == WorkCommandStatus.Completed &&
                    oneStepAfter.Steps[0].Status == WorkStepStatus.Completed &&
                    oneStepAfter.Status == WorkTaskStatus.Completed,
                $"BUG-M4T5-01 (1-step): Expected task status Completed, got {oneStepAfter.Status}.");

            // (b) 2-step task (step 1 Completed, step 2 Pending) -> Pending
            var twoStepTask = store.CreateWorkTask(
                proj.Id,
                null,
                "Direct 2-Step Command Task",
                [
                    new WorkStepDraft("Step 1 echo", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-2s-1"),
                    new WorkStepDraft("Step 2 pending note", WorkStepKind.Note, OperationId: "op-t5u-2s-2")
                ]);
            var twoStepPrev = coordinator.CommandRunner.CreatePreview(
                proj.Id,
                cmdExe,
                ["/c", "echo", "step1-done"],
                workingDirectory: ".",
                expectedEffects: "Run step 1 directly",
                taskId: twoStepTask.Id,
                stepId: twoStepTask.Steps[0].Id,
                operationId: "op-t5u-2s-1");
            _ = await coordinator.CommandRunner.RunAsync(twoStepPrev.CommandRunId);
            var twoStepAfter = store.RequireWorkTask(twoStepTask.Id);
            Require(twoStepAfter.Steps[0].Status == WorkStepStatus.Completed &&
                    twoStepAfter.Steps[1].Status == WorkStepStatus.Pending &&
                    twoStepAfter.Status == WorkTaskStatus.Pending,
                $"BUG-M4T5-01 (2-step pending): Expected task status Pending, got {twoStepAfter.Status}.");

            // (c) Non-zero exit & timeout -> Failed; start-failure (missing executable) -> Failed & Once grant unconsumed
            var failTask = store.CreateWorkTask(
                proj.Id,
                null,
                "Direct Non-Zero Exit Task",
                [new WorkStepDraft("Exit 7", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-exit7")]);
            var failPrev = coordinator.CommandRunner.CreatePreview(
                proj.Id,
                cmdExe,
                ["/c", "exit", "/b", "7"],
                workingDirectory: ".",
                expectedEffects: "Non-zero exit check",
                taskId: failTask.Id,
                stepId: failTask.Steps[0].Id,
                operationId: "op-t5u-exit7");
            var failRun = await coordinator.CommandRunner.RunAsync(failPrev.CommandRunId);
            Require(failRun.Status == WorkCommandStatus.Failed &&
                    store.RequireWorkTask(failTask.Id).Status == WorkTaskStatus.Failed,
                $"BUG-M4T5-01 (exit 7): Expected task Failed, got {store.RequireWorkTask(failTask.Id).Status}.");

            var timeoutTask = store.CreateWorkTask(
                proj.Id,
                null,
                "Direct Timeout Task",
                [new WorkStepDraft("Timeout sleep", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-timeout")]);
            var timeoutPrev = coordinator.CommandRunner.CreatePreview(
                proj.Id,
                pingExe,
                ["-n", "10", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Timeout check",
                timeoutMs: 120,
                taskId: timeoutTask.Id,
                stepId: timeoutTask.Steps[0].Id,
                operationId: "op-t5u-timeout");
            var timeoutRun = await coordinator.CommandRunner.RunAsync(timeoutPrev.CommandRunId);
            Require(timeoutRun.Status == WorkCommandStatus.TimedOut &&
                    store.RequireWorkTask(timeoutTask.Id).Status == WorkTaskStatus.Failed,
                $"BUG-M4T5-01 (timeout): Expected task Failed, got {store.RequireWorkTask(timeoutTask.Id).Status}.");

            var missingExeTask = store.CreateWorkTask(
                proj.Id,
                null,
                "Missing Exe Direct Task",
                [new WorkStepDraft("Missing binary", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-missing-exe")]);
            var missingOnceGrant = coordinator.FileTools.RecordGrant(
                proj.Id,
                WorkCapability.Command,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: "op-t5u-missing-exe",
                taskId: missingExeTask.Id,
                stepId: missingExeTask.Steps[0].Id);
            var missingPrev = coordinator.CommandRunner.CreatePreview(
                proj.Id,
                Path.Combine(wsRoot, "definitely_missing_executable_9988.exe"),
                [],
                workingDirectory: ".",
                expectedEffects: "Missing exe check",
                taskId: missingExeTask.Id,
                stepId: missingExeTask.Steps[0].Id,
                operationId: "op-t5u-missing-exe");
            await RequireDomainErrorAsync(
                () => coordinator.CommandRunner.RunAsync(missingPrev.CommandRunId, missingOnceGrant.Id),
                "executable_not_found",
                "Direct RunAsync on missing executable");
            Require(!store.RequireWorkGrant(missingOnceGrant.Id).Consumed &&
                    store.RequireWorkTask(missingExeTask.Id).Status == WorkTaskStatus.Failed,
                $"BUG-M4T5-01 (missing exe): Expected unconsumed Once grant and Failed task, got {store.RequireWorkTask(missingExeTask.Id).Status}.");

            // (d) Direct Start + CancelAsync on individual command -> task transitions out of Running (Paused on 1-step, Pending when step 2 pending)
            var singleCancelTask = store.CreateWorkTask(
                proj.Id,
                null,
                "Direct Command Cancel Task",
                [
                    new WorkStepDraft("Long ping", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-cmd-cancel"),
                    new WorkStepDraft("Editable pending step", WorkStepKind.Note, OperationId: "op-t5u-note-after-cmd-cancel")
                ]);
            var cancelPrev = coordinator.CommandRunner.CreatePreview(
                proj.Id,
                pingExe,
                ["-n", "20", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Start and cancel individual command",
                timeoutMs: 25_000,
                taskId: singleCancelTask.Id,
                stepId: singleCancelTask.Steps[0].Id,
                operationId: "op-t5u-cmd-cancel");
            var startedCancelCmd = coordinator.CommandRunner.Start(cancelPrev.CommandRunId);
            Require(store.RequireWorkTask(singleCancelTask.Id).Status == WorkTaskStatus.Running,
                "Expected Running task while direct Start command is active.");
            var cmdCancelRes = await coordinator.CommandRunner.CancelAsync(cancelPrev.CommandRunId);
            if (startedCancelCmd.Pid > 0)
                await WaitUntilProcessExitedAsync(startedCancelCmd.Pid, TimeSpan.FromSeconds(4));

            var afterCmdCancelTask = store.RequireWorkTask(singleCancelTask.Id);
            Require(cmdCancelRes.StoppedProcess &&
                    afterCmdCancelTask.Status == WorkTaskStatus.Pending &&
                    afterCmdCancelTask.Steps[0].Status == WorkStepStatus.Cancelled,
                $"BUG-M4T5-01 (cmd cancel): Expected task status Pending and step 0 Cancelled, got task={afterCmdCancelTask.Status}, step={afterCmdCancelTask.Steps[0].Status}.");

            // Cancelled step on non-cancelled task cannot be edited or removed, while Pending step remains editable
            RequireDomainError(
                () => store.UpdateWorkStep(afterCmdCancelTask.Steps[0].Id, title: "Mutate cancelled step"),
                "invalid_step_state",
                "UpdateWorkStep on individually Cancelled step");
            RequireDomainError(
                () => store.RemoveWorkStep(afterCmdCancelTask.Steps[0].Id),
                "invalid_step_state",
                "RemoveWorkStep on individually Cancelled step");
            var (editedPending, _) = store.UpdateWorkStep(afterCmdCancelTask.Steps[1].Id, title: "Still editable pending step");
            Require(editedPending.Title == "Still editable pending step", "Pending step on non-cancelled task must remain editable.");
        }

        // (e) Direct Start + DisposeAsync (window close / batch EOF interruption) -> Interrupted task & command, Once grant unconsumed, re-runnable
        var interruptDirectTask = store.CreateWorkTask(
            proj.Id,
            null,
            "Direct Start Dispose Interruption Task",
            [new WorkStepDraft("Interruptible direct command", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-direct-int")]);
        WorkGrantRecord directOnceGrant;
        WorkCommandRun directPrev;
        int directPid;
        {
            await using var tempCoord = new WorkCoordinator(store);
            // Revoke prior project_scope command grant in a sub-project so Once grant is exercised exclusively
            var subWs = Path.Combine(sandbox, "ws-direct-int");
            Directory.CreateDirectory(subWs);
            var subProj = store.CreateProject("Direct Int SubProj", subWs);
            interruptDirectTask = store.CreateWorkTask(
                subProj.Id,
                null,
                "Isolated Direct Start Dispose Task",
                [new WorkStepDraft("Interruptible cmd", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-direct-int-isolated")]);
            directOnceGrant = tempCoord.FileTools.RecordGrant(
                subProj.Id,
                WorkCapability.Command,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: "op-t5u-direct-int-isolated",
                taskId: interruptDirectTask.Id,
                stepId: interruptDirectTask.Steps[0].Id);
            directPrev = tempCoord.CommandRunner.CreatePreview(
                subProj.Id,
                pingExe,
                ["-n", "25", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Direct start interrupted by coordinator disposal",
                timeoutMs: 30_000,
                taskId: interruptDirectTask.Id,
                stepId: interruptDirectTask.Steps[0].Id,
                operationId: "op-t5u-direct-int-isolated");
            directPid = tempCoord.CommandRunner.Start(directPrev.CommandRunId, directOnceGrant.Id).Pid;
        }
        if (directPid > 0)
            await WaitUntilProcessExitedAsync(directPid, TimeSpan.FromSeconds(4));

        var afterDirectDispose = store.RequireWorkTask(interruptDirectTask.Id);
        Require(afterDirectDispose.Status == WorkTaskStatus.Interrupted &&
                afterDirectDispose.Steps[0].Status == WorkStepStatus.Interrupted &&
                store.RequireWorkCommandRun(directPrev.CommandRunId).Status == WorkCommandStatus.Interrupted &&
                !store.RequireWorkGrant(directOnceGrant.Id).Consumed,
            $"BUG-M4T5-01/03 (direct Start + DisposeAsync): Expected Interrupted task/step/run and unconsumed Once grant, got task={afterDirectDispose.Status}.");

        // --- Part 2 (BUG-M4T5-02): Post-cancellation & post-resolution immutability ---
        await using (var coordinator = new WorkCoordinator(store))
        {
            var liveApprovalTask = store.CreateWorkTask(proj.Id, null, "Live Resolved Approval Immutability Task");
            var livePendingApp = coordinator.CreatePendingApproval(
                proj.Id,
                liveApprovalTask.Id,
                null,
                new CodexApprovalRequest("req-t5u-live", CodexApprovalKind.CommandExecution, "thr", "turn", "item", "dotnet --info", wsRoot, "Check", null));
            var resolvedDecline = coordinator.DecideApproval(livePendingApp.Id, CodexApprovalDecision.Decline);
            int historyCountAfterDecline = store.RequireWorkTask(liveApprovalTask.Id).History.Count;

            // Idempotent same-decision call succeeds without duplicating history; flipping throws invalid_step_state
            var sameDecision = coordinator.DecideApproval(livePendingApp.Id, CodexApprovalDecision.Decline);
            Require(sameDecision.Decision == CodexApprovalDecision.Decline &&
                    store.RequireWorkTask(liveApprovalTask.Id).History.Count == historyCountAfterDecline,
                "Idempotent same-decision ResolveWorkApproval mutated history.");
            RequireDomainError(
                () => coordinator.DecideApproval(livePendingApp.Id, CodexApprovalDecision.Accept),
                "invalid_step_state",
                "Flipping resolved approval from Decline to Accept on live task");

            // Duplicate DenyStagedChange on already-denied staged change throws invalid_step_state
            var liveDeniedStage = coordinator.FileTools.StageFileChange(proj.Id, "doc.txt", "denied-proposal\n", liveApprovalTask.Id, null, "op-t5u-dup-deny");
            _ = coordinator.FileTools.DenyStagedChange(liveDeniedStage.Id, "First deny");
            RequireDomainError(
                () => coordinator.FileTools.DenyStagedChange(liveDeniedStage.Id, "Second deny"),
                "invalid_step_state",
                "Second DenyStagedChange on already-Denied staged change");

            // Terminal Cancelled task immutability across approvals, staged changes, steps, and task-scoped reads/searches
            var termTask = store.CreateWorkTask(
                proj.Id,
                null,
                "Terminal Cancelled Immutability Task",
                [
                    new WorkStepDraft("Running cmd", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-term-cmd"),
                    new WorkStepDraft("Staged write", WorkStepKind.Write, TargetPath: "doc.txt", OperationId: "op-t5u-term-write"),
                    new WorkStepDraft("Pending note", WorkStepKind.Note, OperationId: "op-t5u-term-note")
                ]);
            string termCmdStepId = termTask.Steps[0].Id;
            string termWriteStepId = termTask.Steps[1].Id;
            string termNoteStepId = termTask.Steps[2].Id;

            var termApp = coordinator.CreatePendingApproval(
                proj.Id,
                termTask.Id,
                termCmdStepId,
                new CodexApprovalRequest("req-t5u-term", CodexApprovalKind.FileChange, "thr", "turn", "item", null, wsRoot, "Patch", wsRoot));
            _ = coordinator.DecideApproval(termApp.Id, CodexApprovalDecision.Decline);

            var termStaged = coordinator.FileTools.StageFileChange(
                proj.Id,
                "doc.txt",
                "should-never-commit-or-turn-denied\n",
                termTask.Id,
                termWriteStepId,
                "op-t5u-term-write");

            var termPrev = coordinator.CommandRunner.CreatePreview(
                proj.Id,
                pingExe,
                ["-n", "20", "127.0.0.1"],
                workingDirectory: ".",
                expectedEffects: "Active command cancelled by task cancel",
                timeoutMs: 25_000,
                taskId: termTask.Id,
                stepId: termCmdStepId,
                operationId: "op-t5u-term-cmd");
            int termPid = coordinator.CommandRunner.Start(termPrev.CommandRunId).Pid;

            var cancelTerm = await coordinator.CancelTaskAsync(termTask.Id);
            if (termPid > 0)
                await WaitUntilProcessExitedAsync(termPid, TimeSpan.FromSeconds(4));
            Require(cancelTerm.Task.Status == WorkTaskStatus.Cancelled &&
                    store.RequireWorkStagedChange(termStaged.Id).Status == WorkStagedChangeStatus.Cancelled,
                "Expected Cancelled task and Cancelled staged change.");

            RequireDomainError(
                () => coordinator.CreatePendingApproval(
                    proj.Id,
                    termTask.Id,
                    null,
                    new CodexApprovalRequest("req-t5u-after-cancel", CodexApprovalKind.CommandExecution, "thr", "turn", "item", "echo no", wsRoot, "No", null)),
                "invalid_step_state",
                "CreatePendingApproval on cancelled task");
            RequireDomainError(
                () => coordinator.DecideApproval(termApp.Id, CodexApprovalDecision.Accept),
                "invalid_step_state",
                "DecideApproval (flip) on cancelled task");
            RequireDomainError(
                () => coordinator.DecideApproval(termApp.Id, CodexApprovalDecision.Decline),
                "invalid_step_state",
                "DecideApproval (same decision) on cancelled task");
            RequireDomainError(
                () => coordinator.FileTools.DenyStagedChange(termStaged.Id, "Post-cancel deny"),
                "invalid_step_state",
                "DenyStagedChange on cancelled staged change");
            Require(store.RequireWorkStagedChange(termStaged.Id).Status == WorkStagedChangeStatus.Cancelled &&
                    store.RequireWorkStep(termWriteStepId).Status == WorkStepStatus.AwaitingApproval,
                "Denied staged change check mutated cancelled staged change or write step.");

            RequireDomainError(
                () => store.AddWorkStep(termTask.Id, new WorkStepDraft("Ghost step", WorkStepKind.Note)),
                "invalid_step_state",
                "AddWorkStep on cancelled task");
            RequireDomainError(
                () => store.UpdateWorkStep(termCmdStepId, title: "Edit cancelled step"),
                "invalid_step_state",
                "UpdateWorkStep on cancelled step");
            RequireDomainError(
                () => store.UpdateWorkStep(termNoteStepId, title: "Edit pending step on cancelled task"),
                "invalid_step_state",
                "UpdateWorkStep on pending step of cancelled task");
            RequireDomainError(
                () => store.ReorderWorkSteps(termTask.Id, [termNoteStepId, termWriteStepId, termCmdStepId]),
                "invalid_step_state",
                "ReorderWorkSteps on cancelled task");
            RequireDomainError(
                () => store.RemoveWorkStep(termCmdStepId),
                "invalid_step_state",
                "RemoveWorkStep on cancelled step");
            RequireDomainError(
                () => store.RemoveWorkStep(termNoteStepId),
                "invalid_step_state",
                "RemoveWorkStep on pending step of cancelled task");

            var readOnceOnCancelled = coordinator.FileTools.RecordGrant(
                proj.Id,
                WorkCapability.Read,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: "op-t5u-read-cancelled");
            var searchOnceOnCancelled = coordinator.FileTools.RecordGrant(
                proj.Id,
                WorkCapability.Search,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: "op-t5u-search-cancelled");

            RequireDomainError(
                () => coordinator.FileTools.ReadProjectPath(
                    proj.Id,
                    "doc.txt",
                    mode: "file",
                    taskId: termTask.Id,
                    stepId: null,
                    operationId: "op-t5u-read-cancelled",
                    explicitGrantId: readOnceOnCancelled.Id),
                "invalid_step_state",
                "ReadProjectPath with --task-id <cancelledTask> and no --step-id");
            await RequireDomainErrorAsync(
                () => coordinator.FileTools.SearchProjectAsync(
                    proj.Id,
                    "Tier",
                    pathPrefix: ".",
                    taskId: termTask.Id,
                    stepId: null,
                    operationId: "op-t5u-search-cancelled",
                    explicitGrantId: searchOnceOnCancelled.Id),
                "invalid_step_state",
                "SearchProjectAsync with --task-id <cancelledTask> and no --step-id");
            Require(!store.RequireWorkGrant(readOnceOnCancelled.Id).Consumed &&
                    !store.RequireWorkGrant(searchOnceOnCancelled.Id).Consumed,
                "Cancelled-task ReadProjectPath/SearchProjectAsync consumed Once grant!");
        }

        // --- Part 3 (BUG-M4T5-04): Simultaneous callerCts.Cancel() + WorkCoordinator.DisposeAsync() auto-preview race ---
        for (int iter = 0; iter < 15; iter++)
        {
            string opIdStep1 = $"op-t5u-race-s1-{iter}";
            string opIdAuto = $"op-t5u-race-s2-{iter}";
            var raceTask = store.CreateWorkTask(
                proj.Id,
                null,
                $"Auto-Preview Dispose Race #{iter}",
                [
                    new WorkStepDraft(
                        "Step 1 fast cmd",
                        WorkStepKind.Command,
                        TargetPath: ".",
                        OperationId: opIdStep1,
                        ArgumentsJson: JsonSerializer.Serialize(new
                        {
                            executable = cmdExe,
                            arguments = new[] { "/c", "echo", $"s1-{iter}" },
                            workingDirectory = ".",
                            expectedEffects = "Enter async ResumeTaskAsync step loop"
                        })),
                    new WorkStepDraft(
                        "Step 2 auto-preview cmd",
                        WorkStepKind.Command,
                        TargetPath: ".",
                        OperationId: opIdAuto,
                        ArgumentsJson: JsonSerializer.Serialize(new
                        {
                            executable = cmdExe,
                            arguments = new[] { "/c", "echo", $"s2-{iter}" },
                            workingDirectory = ".",
                            expectedEffects = "Auto-preview during simultaneous cancel + dispose"
                        }))
                ]);

            var raceCoord = new WorkCoordinator(store);
            _ = raceCoord.FileTools.RecordGrant(
                proj.Id,
                WorkCapability.Command,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: opIdStep1,
                taskId: raceTask.Id,
                stepId: raceTask.Steps[0].Id);
            _ = raceCoord.FileTools.RecordGrant(
                proj.Id,
                WorkCapability.Command,
                WorkGrantScopeKind.Once,
                WorkGrantDecision.Allow,
                scopePath: ".",
                operationId: opIdAuto,
                taskId: raceTask.Id,
                stepId: raceTask.Steps[1].Id);

            using var callerCts = new CancellationTokenSource();

            // Invoke ResumeTaskAsync directly so entry guards execute synchronously and ResumeTaskAsync suspends inside try { ... }
            Task<WorkResumeResult> resumeWorker = raceCoord.ResumeTaskAsync(raceTask.Id, callerCts.Token);

            if (iter % 2 == 0)
            {
                var swStep1 = Stopwatch.StartNew();
                while (store.RequireWorkStep(raceTask.Steps[0].Id).Status != WorkStepStatus.Completed &&
                       !resumeWorker.IsCompleted &&
                       swStep1.ElapsedMilliseconds < 3000)
                {
                    Thread.SpinWait(100);
                }
            }

            callerCts.Cancel();
            await raceCoord.DisposeAsync();

            try
            {
                _ = await resumeWorker;
            }
            catch (OperationCanceledException)
            {
                // Expected when callerCts is cancelled; ObjectDisposedException must NEVER escape!
            }

            var postRaceTask = store.RequireWorkTask(raceTask.Id);
            Require(postRaceTask.Status != WorkTaskStatus.Running &&
                    postRaceTask.Status != WorkTaskStatus.Cancelled,
                $"BUG-M4T5-04 iter={iter}: Unexpected task status {postRaceTask.Status} after simultaneous callerCts.Cancel() + DisposeAsync().");

            if (postRaceTask.Status != WorkTaskStatus.Completed)
            {
                await using var recoveryCoord = new WorkCoordinator(store);
                var recovered = await recoveryCoord.ResumeTaskAsync(raceTask.Id, CancellationToken.None);
                Require(recovered.Task.Status == WorkTaskStatus.Completed &&
                        recovered.Task.Steps.All(s => s.Status == WorkStepStatus.Completed && s.ExecutionCount == 1),
                    $"BUG-M4T5-04 iter={iter}: Recovery ResumeTaskAsync did not finish cleanly with ExecutionCount == 1.");
            }
        }

        // --- Part 4 (BUG-M4T5-05..08): Mid-turn CancelTaskAsync Codex non-deadlock, throwing-handler safety, grant/awaiting_approval/trash guards ---
        await using (var coordinator = new WorkCoordinator(store))
        {
            // (a) RunCodexTurnInTaskAsync mid-turn CancelTaskAsync right before modern + legacy requestApproval (< 2s non-deadlock)
            var midCancelCodexTask = store.CreateWorkTask(
                proj.Id,
                null,
                "Mid-Turn Cancel Codex Non-Deadlock Task",
                [new WorkStepDraft("Codex step", WorkStepKind.Command, TargetPath: ".", OperationId: "op-t5u-codex-midcancel")]);

            using (var c2sRead = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None))
            using (var c2sWrite = new AnonymousPipeClientStream(PipeDirection.Out, c2sRead.GetClientHandleAsString()))
            using (var s2cWrite = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None))
            using (var s2cRead = new AnonymousPipeClientStream(PipeDirection.In, s2cWrite.GetClientHandleAsString()))
            {
                var midCancelReplies = new List<string>();
                Task midCancelServer = Task.Run(async () =>
                {
                    using var sr = new StreamReader(c2sRead, Utf8NoBom);
                    await using var sw = new StreamWriter(s2cWrite, Utf8NoBom) { NewLine = "\n", AutoFlush = true };

                    using (var initDoc = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        long id = initDoc.RootElement.GetProperty("id").GetInt64();
                        await sw.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { userAgent = "codex-midcancel/1.0" } }));
                    }
                    _ = await sr.ReadLineAsync(); // initialized

                    using (var thrDoc = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        long id = thrDoc.RootElement.GetProperty("id").GetInt64();
                        await sw.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { thread = new { id = "thr-midcancel" } } }));
                    }

                    using (var turnDoc = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        long id = turnDoc.RootElement.GetProperty("id").GetInt64();
                        await sw.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { turn = new { id = "turn-midcancel" } } }));
                    }

                    // Cancel the WorkTask mid-turn right before emitting modern & legacy approval requests
                    _ = await coordinator.CancelTaskAsync(midCancelCodexTask.Id);

                    await sw.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        id = 701,
                        method = "item/commandExecution/requestApproval",
                        @params = new { threadId = "thr-midcancel", turnId = "turn-midcancel", itemId = "item-701", command = "dotnet test", cwd = wsRoot, reason = "After cancel" }
                    }));
                    using (var rep1 = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        midCancelReplies.Add(rep1.RootElement.GetProperty("result").GetProperty("decision").GetString()!);
                    }

                    await sw.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        id = "leg-702",
                        method = "execCommandApproval",
                        @params = new { conversationId = "thr-midcancel", callId = "call-702", command = new[] { "cmd", "/c", "ver" }, cwd = wsRoot, reason = "Legacy after cancel" }
                    }));
                    using (var rep2 = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        midCancelReplies.Add(rep2.RootElement.GetProperty("result").GetProperty("decision").GetString()!);
                    }

                    await sw.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        method = "turn/completed",
                        @params = new { threadId = "thr-midcancel", turn = new { id = "turn-midcancel", status = "completed" } }
                    }));
                });

                await using var midCancelTransport = new StreamCodexRpcTransport(c2sWrite, s2cRead, leaveOpen: false);
                var midCancelSw = Stopwatch.StartNew();
                var midCancelTurn = await coordinator.RunCodexTurnInTaskAsync(
                    projectId: proj.Id,
                    taskId: midCancelCodexTask.Id,
                    stepId: midCancelCodexTask.Steps[0].Id,
                    transport: midCancelTransport,
                    prompt: "Trigger approval on mid-turn cancelled task")
                    .WaitAsync(TimeSpan.FromSeconds(2));
                await midCancelServer.WaitAsync(TimeSpan.FromSeconds(2));
                midCancelSw.Stop();

                var afterMidCancelTurnTask = store.RequireWorkTask(midCancelCodexTask.Id);
                Require(midCancelSw.Elapsed < TimeSpan.FromSeconds(2) &&
                        midCancelReplies.SequenceEqual(["cancel", "abort"]) &&
                        midCancelTurn.Approvals.Count == 0 &&
                        store.ListWorkApprovals(midCancelCodexTask.Id).Count == 0 &&
                        afterMidCancelTurnTask.Status == WorkTaskStatus.Cancelled &&
                        afterMidCancelTurnTask.History.Last().EventKind == "task_cancelled",
                    $"BUG-M4T5-05/11 (mid-turn CancelTaskAsync): Expected ['cancel','abort'] in <2s with 0 persisted approvals and final event 'task_cancelled', got [{string.Join(",", midCancelReplies)}], lastEvent={afterMidCancelTurnTask.History.LastOrDefault()?.EventKind}.");
            }

            // (b) CodexAppServerClient throwing _approvalHandler safety on modern + legacy approval requests (< 2s non-deadlock)
            using (var tcRead = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None))
            using (var tcWrite = new AnonymousPipeClientStream(PipeDirection.Out, tcRead.GetClientHandleAsString()))
            using (var tsWrite = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.None))
            using (var tsRead = new AnonymousPipeClientStream(PipeDirection.In, tsWrite.GetClientHandleAsString()))
            {
                var throwingHandlerReplies = new List<string>();
                Task throwingServer = Task.Run(async () =>
                {
                    using var sr = new StreamReader(tcRead, Utf8NoBom);
                    await using var sw = new StreamWriter(tsWrite, Utf8NoBom) { NewLine = "\n", AutoFlush = true };

                    using (var initDoc = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        long id = initDoc.RootElement.GetProperty("id").GetInt64();
                        await sw.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { userAgent = "codex-throw/1.0" } }));
                    }
                    _ = await sr.ReadLineAsync(); // initialized

                    using (var thrDoc = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        long id = thrDoc.RootElement.GetProperty("id").GetInt64();
                        await sw.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { thread = new { id = "thr-throw" } } }));
                    }

                    using (var turnDoc = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        long id = turnDoc.RootElement.GetProperty("id").GetInt64();
                        await sw.WriteLineAsync(JsonSerializer.Serialize(new { id, result = new { turn = new { id = "turn-throw" } } }));
                    }

                    await sw.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        id = 801,
                        method = "item/fileChange/requestApproval",
                        @params = new { threadId = "thr-throw", turnId = "turn-throw", itemId = "item-801", grantRoot = wsRoot, reason = "Handler throws modern" }
                    }));
                    using (var rep1 = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        throwingHandlerReplies.Add(rep1.RootElement.GetProperty("result").GetProperty("decision").GetString()!);
                    }

                    await sw.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        id = "leg-802",
                        method = "applyPatchApproval",
                        @params = new { conversationId = "thr-throw", callId = "call-802", grantRoot = wsRoot, reason = "Handler throws legacy" }
                    }));
                    using (var rep2 = JsonDocument.Parse((await sr.ReadLineAsync())!))
                    {
                        throwingHandlerReplies.Add(rep2.RootElement.GetProperty("result").GetProperty("decision").GetString()!);
                    }

                    await sw.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        method = "turn/completed",
                        @params = new { threadId = "thr-throw", turn = new { id = "turn-throw", status = "completed" } }
                    }));
                });

                await using var throwTransport = new StreamCodexRpcTransport(tcWrite, tsRead, leaveOpen: false);
                await using var throwClient = new CodexAppServerClient(
                    throwTransport,
                    approvalHandler: static (_, _) => throw new InvalidOperationException("Simulated approval handler failure"));

                async Task RunThrowingTurnAsync()
                {
                    await throwClient.InitializeAsync(CancellationToken.None);
                    string startedThread = await throwClient.StartThreadAsync(
                        model: null,
                        workingDirectory: wsRoot,
                        approvalPolicy: "untrusted",
                        cancellationToken: CancellationToken.None);
                    object[] inputItems = [new { type = "text", text = "Trigger throwing approval handler", text_elements = Array.Empty<object>() }];
                    await foreach (var _ in throwClient.StreamTurnAsync(
                        threadId: startedThread,
                        inputItems: inputItems,
                        model: null,
                        workingDirectory: wsRoot,
                        approvalPolicy: "untrusted",
                        cancellationToken: CancellationToken.None))
                    {
                    }
                }

                var throwSw = Stopwatch.StartNew();
                await RunThrowingTurnAsync().WaitAsync(TimeSpan.FromSeconds(2));
                await throwingServer.WaitAsync(TimeSpan.FromSeconds(2));
                throwSw.Stop();

                Require(throwSw.Elapsed < TimeSpan.FromSeconds(2) &&
                        throwingHandlerReplies.SequenceEqual(["cancel", "abort"]),
                    $"BUG-M4T5-05 (throwing handler): Expected ['cancel','abort'] in <2s, got [{string.Join(",", throwingHandlerReplies)}] in {throwSw.ElapsedMilliseconds}ms.");
            }

            // --- Part 5 (BUG-M4T5-09..11): Holistic .kittex-trash confinement, AwaitingApproval exits & Cancelled task immutability ---
            var p5Ws = Path.Combine(sandbox, "ws-part5-holistic");
            Directory.CreateDirectory(p5Ws);
            File.WriteAllText(Path.Combine(p5Ws, "secret_trash_p5.txt"), "CANARY_TRASH_P5_SECRET_7788\n", Utf8NoBom);
            File.WriteAllText(Path.Combine(p5Ws, "live_keep_p5.txt"), "LiveKeepBaselineV1\n", Utf8NoBom);
            var p5Proj = store.CreateProject("Part5 Holistic Proj", p5Ws);
            var p5Explorer = new ScopedFileExplorer();
            var p5Preview = new WorkspacePreviewLoader();

            var p5Trashed = p5Explorer.TrashEntry(p5Ws, "secret_trash_p5.txt");
            string p5TrashedPath = p5Trashed.ResultPath ?? "";
            Require(p5Trashed.Trashed && File.Exists(p5TrashedPath), "Part5 TrashEntry did not move file to .kittex-trash.");
            string p5TrashFileName = Path.GetFileName(p5TrashedPath);
            string p5TrashDir = Path.Combine(p5Ws, ScopedFileExplorer.TrashDirectoryName);
            string p5AliasJunc = Path.Combine(p5Ws, "trash_alias_p5");
            CreateDirectoryJunction(p5AliasJunc, p5TrashDir);
            try
            {
                // Preview, Explorer (rename/move/trash/reveal), Import, Relink, and CreateProject trash confinement
                RequireDomainError(
                    () => p5Preview.LoadWorkspacePath(p5Ws, $".kittex-trash/{p5TrashFileName}"),
                    "invalid_argument",
                    "LoadWorkspacePath direct .kittex-trash");
                RequireDomainError(
                    () => p5Preview.LoadWorkspacePath(p5Ws, $"trash_alias_p5/{p5TrashFileName}"),
                    "invalid_argument",
                    "LoadWorkspacePath NTFS junction alias to .kittex-trash");
                RequireDomainError(
                    () => p5Preview.LoadFromPath(p5TrashedPath),
                    "invalid_argument",
                    "LoadFromPath direct .kittex-trash");
                RequireDomainError(
                    () => p5Explorer.RenameEntry(p5Ws, $"trash_alias_p5/{p5TrashFileName}", "stolen.txt"),
                    "invalid_argument",
                    "RenameEntry source via trash_alias_p5");
                RequireDomainError(
                    () => p5Explorer.RenameEntry(p5Ws, "live_keep_p5.txt", ".kittex-trash"),
                    "invalid_rename_target",
                    "RenameEntry target .kittex-trash");
                RequireDomainError(
                    () => p5Explorer.RenameEntry(p5Ws, "live_keep_p5.txt", "trash_alias_p5/injected.txt"),
                    "invalid_rename_target",
                    "RenameEntry target inside trash_alias_p5");
                RequireDomainError(
                    () => p5Explorer.MoveEntry(p5Ws, $"trash_alias_p5/{p5TrashFileName}", "."),
                    "invalid_argument",
                    "MoveEntry out of trash_alias_p5");
                RequireDomainError(
                    () => p5Explorer.MoveEntry(p5Ws, "live_keep_p5.txt", "trash_alias_p5"),
                    "invalid_argument",
                    "MoveEntry into trash_alias_p5");
                RequireDomainError(
                    () => p5Explorer.TrashEntry(p5Ws, $"trash_alias_p5/{p5TrashFileName}"),
                    "invalid_argument",
                    "TrashEntry child inside trash_alias_p5");
                RequireDomainError(
                    () => p5Explorer.RevealEntry(p5Ws, $".kittex-trash/{p5TrashFileName}", launchProcess: false),
                    "invalid_argument",
                    "RevealEntry direct .kittex-trash");
                RequireDomainError(
                    () => p5Explorer.RevealEntry(p5Ws, $"trash_alias_p5/{p5TrashFileName}", launchProcess: false),
                    "invalid_argument",
                    "RevealEntry via trash_alias_p5");

                foreach (var importKind in new[] { AssetLinkKind.ExternalLink, AssetLinkKind.ProjectCopy, AssetLinkKind.LibraryReference })
                {
                    RequireDomainError(
                        () => store.ImportAsset(p5Proj.Id, importKind, p5TrashedPath),
                        "invalid_argument",
                        $"ImportAsset({importKind}) direct .kittex-trash");
                    RequireDomainError(
                        () => store.ImportAsset(p5Proj.Id, importKind, Path.Combine(p5AliasJunc, p5TrashFileName)),
                        "invalid_argument",
                        $"ImportAsset({importKind}) via trash_alias_p5");
                }

                string extValidFile = Path.Combine(sandbox, "p5-ext-valid.txt");
                File.WriteAllText(extValidFile, "CANARY_TRASH_P5_SECRET_7788\n", Utf8NoBom);
                var p5ExtAsset = store.ImportAsset(p5Proj.Id, AssetLinkKind.ExternalLink, extValidFile);
                File.Delete(extValidFile);
                RequireDomainError(
                    () => store.FindRelinkCandidates(p5ExtAsset.Id, p5TrashDir),
                    "invalid_argument",
                    "FindRelinkCandidates on .kittex-trash");
                RequireDomainError(
                    () => store.FindRelinkCandidates(p5ExtAsset.Id, p5AliasJunc),
                    "invalid_argument",
                    "FindRelinkCandidates on trash_alias_p5");
                RequireDomainError(
                    () => store.RelinkExternalAsset(p5ExtAsset.Id, p5TrashedPath),
                    "invalid_argument",
                    "RelinkExternalAsset to .kittex-trash");
                RequireDomainError(
                    () => store.CreateProject("BadRootTrashProj", p5TrashDir),
                    "invalid_argument",
                    "CreateProject with rootPath inside .kittex-trash");
                RequireDomainError(
                    () => store.CreateProject("BadRootAliasProj", p5AliasJunc),
                    "invalid_argument",
                    "CreateProject with rootPath pointing to trash_alias_p5");

                // Unlinking the leaf junction itself via TrashEntry must succeed without touching .kittex-trash contents
                var unlinkAliasRes = p5Explorer.TrashEntry(p5Ws, "trash_alias_p5");
                Require(unlinkAliasRes.Trashed && !Directory.Exists(p5AliasJunc) && File.Exists(p5Trashed.ResultPath),
                    "TrashEntry on leaf junction trash_alias_p5 did not safely unlink junction while preserving trashed file.");
            }
            finally
            {
                if (Directory.Exists(p5AliasJunc))
                    Directory.Delete(p5AliasJunc, recursive: false);
            }

            // BUG-M4T5-10: Preview-cancel, RemoveWorkStep (with orphan staging cleanup), UpdateWorkStep->Note & RecordStepPermissionDenied exits
            var haltedCmdTask = store.CreateWorkTask(
                p5Proj.Id,
                null,
                "Halted Preview Cancel -> Failed",
                [
                    new WorkStepDraft(
                        "Ungranted cmd",
                        WorkStepKind.Command,
                        TargetPath: ".",
                        OperationId: "op-p5-halted-cmd",
                        ArgumentsJson: JsonSerializer.Serialize(new { executable = cmdExe, arguments = new[] { "/c", "echo", "hi" }, workingDirectory = ".", expectedEffects = "Halts for approval" }))
                ]);
            var haltedResume = await coordinator.ResumeTaskAsync(haltedCmdTask.Id);
            Require(haltedResume.Task.Status == WorkTaskStatus.AwaitingApproval && haltedResume.Task.CommandRuns.Count == 1,
                "Expected haltedCmdTask in AwaitingApproval with 1 previewed command.");
            _ = await coordinator.CommandRunner.CancelAsync(haltedResume.Task.CommandRuns[0].CommandRunId);
            Require(store.RequireWorkTask(haltedCmdTask.Id).Status == WorkTaskStatus.Failed,
                "BUG-M4T5-10 (1): Cancelling previewed command on 1-step AwaitingApproval task did not transition task to Failed.");

            _ = coordinator.FileTools.RecordGrant(p5Proj.Id, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var tlPrevTask = store.CreateWorkTask(
                p5Proj.Id,
                null,
                "Task-Level Preview Cancel -> Completed",
                [new WorkStepDraft("Granted step cmd", WorkStepKind.Command, TargetPath: ".", OperationId: "op-p5-tl-step")]);
            var tlOpenPrev = coordinator.CommandRunner.CreatePreview(
                p5Proj.Id, cmdExe, ["/c", "echo", "open-tl"], ".", "Unstarted task-level preview", taskId: tlPrevTask.Id, stepId: null, operationId: "op-p5-tl-open");
            var tlStepPrev = coordinator.CommandRunner.CreatePreview(
                p5Proj.Id, cmdExe, ["/c", "echo", "step-ok"], ".", "Run step 0", taskId: tlPrevTask.Id, stepId: tlPrevTask.Steps[0].Id, operationId: "op-p5-tl-step");
            _ = await coordinator.CommandRunner.RunAsync(tlStepPrev.CommandRunId);
            Require(store.RequireWorkTask(tlPrevTask.Id).Status == WorkTaskStatus.AwaitingApproval,
                "Expected tlPrevTask in AwaitingApproval while task-level previewed command remains open.");
            _ = await coordinator.CommandRunner.CancelAsync(tlOpenPrev.CommandRunId);
            Require(store.RequireWorkTask(tlPrevTask.Id).Status == WorkTaskStatus.Completed,
                "BUG-M4T5-10 (2): Cancelling open task-level previewed command did not transition task to Completed.");

            var remTwoStepTask = store.CreateWorkTask(
                p5Proj.Id,
                null,
                "Remove Halted Write Step -> Completed + Orphan Temp Cleanup",
                [
                    new WorkStepDraft("Step 1 note", WorkStepKind.Note, OperationId: "op-p5-rem-1"),
                    new WorkStepDraft("Step 2 write", WorkStepKind.Write, TargetPath: "live_keep_p5.txt", OperationId: "op-p5-rem-2")
                ]);
            var remStaged = coordinator.FileTools.StageFileChange(
                p5Proj.Id, "live_keep_p5.txt", "StagedBeforeStepRemoval\n", remTwoStepTask.Id, remTwoStepTask.Steps[1].Id, "op-p5-rem-2");
            Require(File.Exists(remStaged.StagingFilePath), "Expected staging temp file before step removal.");
            var remHalted = await coordinator.ResumeTaskAsync(remTwoStepTask.Id);
            Require(remHalted.Task.Status == WorkTaskStatus.AwaitingApproval, "Expected remTwoStepTask in AwaitingApproval.");
            var afterRemCompleted = store.RemoveWorkStep(remTwoStepTask.Steps[1].Id);
            Require(afterRemCompleted.Status == WorkTaskStatus.Completed &&
                    !File.Exists(remStaged.StagingFilePath) &&
                    store.RequireWorkStagedChange(remStaged.Id).Status == WorkStagedChangeStatus.Cancelled,
                "BUG-M4T5-10 (3): RemoveWorkStep on [Completed, AwaitingApproval] did not transition task to Completed and clean up staged artifact.");

            var remSoleStepTask = store.CreateWorkTask(
                p5Proj.Id,
                null,
                "Remove Sole Halted Step -> Pending",
                [new WorkStepDraft("Sole read", WorkStepKind.Read, TargetPath: "live_keep_p5.txt", OperationId: "op-p5-rem-sole")]);
            _ = await coordinator.ResumeTaskAsync(remSoleStepTask.Id);
            Require(store.RequireWorkTask(remSoleStepTask.Id).Status == WorkTaskStatus.AwaitingApproval, "Expected remSoleStepTask in AwaitingApproval.");
            var afterRemSole = store.RemoveWorkStep(remSoleStepTask.Steps[0].Id);
            Require(afterRemSole.Status == WorkTaskStatus.Pending && afterRemSole.Steps.Count == 0,
                "BUG-M4T5-10 (4): RemoveWorkStep on sole AwaitingApproval step did not transition 0-step task to Pending.");

            var noteDemoteTask = store.CreateWorkTask(
                p5Proj.Id,
                null,
                "Update AwaitingApproval -> Note",
                [new WorkStepDraft("Read to convert", WorkStepKind.Read, TargetPath: "live_keep_p5.txt", OperationId: "op-p5-to-note")]);
            _ = await coordinator.ResumeTaskAsync(noteDemoteTask.Id);
            var (demotedStep, demotedTask) = store.UpdateWorkStep(noteDemoteTask.Steps[0].Id, kind: WorkStepKind.Note);
            Require(demotedStep.Status == WorkStepStatus.Pending && demotedTask.Status == WorkTaskStatus.Pending,
                "UpdateWorkStep changing AwaitingApproval step to Note did not reset step & task to Pending.");

            var denyHitTask = store.CreateWorkTask(
                p5Proj.Id,
                null,
                "RecordStepPermissionDenied Exit",
                [new WorkStepDraft("Blocked read", WorkStepKind.Read, TargetPath: "live_keep_p5.txt", OperationId: "op-p5-deny-hit")]);
            _ = await coordinator.ResumeTaskAsync(denyHitTask.Id);
            _ = coordinator.FileTools.RecordGrant(p5Proj.Id, WorkCapability.Read, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Deny, ".");
            RequireDomainError(
                () => coordinator.FileTools.ReadProjectPath(p5Proj.Id, "live_keep_p5.txt", "file", denyHitTask.Id, denyHitTask.Steps[0].Id, "op-p5-deny-hit"),
                "permission_denied",
                "ReadProjectPath hitting project_scope Deny");
            Require(store.RequireWorkTask(denyHitTask.Id).Status == WorkTaskStatus.Failed,
                "RecordStepPermissionDenied on AwaitingApproval step did not exit AwaitingApproval to Failed.");

            // BUG-M4T5-11: Post-cancellation ReconcileTask, UndoCommittedChange, AppendWorkHistoryEvent & repeat-CancelTaskAsync immutability
            _ = coordinator.FileTools.RecordGrant(p5Proj.Id, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            var undoAfterCancelTask = store.CreateWorkTask(
                p5Proj.Id,
                null,
                "Pre-Cancel Commit + Post-Cancel Undo & Reconcile Immutability",
                [
                    new WorkStepDraft("Commit live_keep_p5.txt", WorkStepKind.Write, TargetPath: "live_keep_p5.txt", OperationId: "op-p5-undo-s1"),
                    new WorkStepDraft("Pending step 2", WorkStepKind.Note, OperationId: "op-p5-undo-s2")
                ]);
            var stagedForUndo = coordinator.FileTools.StageFileChange(
                p5Proj.Id, "live_keep_p5.txt", "CommittedBeforeCancelV2\n", undoAfterCancelTask.Id, undoAfterCancelTask.Steps[0].Id, "op-p5-undo-s1");
            _ = coordinator.FileTools.CommitStagedChange(stagedForUndo.Id);
            var cancelledSnap = (await coordinator.CancelTaskAsync(undoAfterCancelTask.Id)).Task;
            int cancelHistoryCount = cancelledSnap.History.Count;
            long cancelUpdatedUtc = cancelledSnap.UpdatedUtc;

            RequireDomainError(
                () => coordinator.ReconcileTask(undoAfterCancelTask.Id),
                "invalid_step_state",
                "ReconcileTask on Cancelled task");
            RequireDomainError(
                () => store.AppendWorkHistoryEvent(undoAfterCancelTask.Id, "illegal_post_cancel", "noop", "Should be rejected"),
                "invalid_step_state",
                "AppendWorkHistoryEvent on Cancelled task");

            var repeatCancel = await coordinator.CancelTaskAsync(undoAfterCancelTask.Id);
            Require(repeatCancel.Task.Status == WorkTaskStatus.Cancelled &&
                    repeatCancel.CancelledStepIds.Count == 0 &&
                    repeatCancel.Task.History.Count == cancelHistoryCount &&
                    repeatCancel.Task.UpdatedUtc == cancelUpdatedUtc,
                "Repeat CancelTaskAsync mutated History.Count or UpdatedUtc on an already-Cancelled task.");

            var undoneAfterCancel = coordinator.FileTools.UndoCommittedChange(stagedForUndo.Id);
            var afterUndoTaskSnap = store.RequireWorkTask(undoAfterCancelTask.Id);
            Require(undoneAfterCancel.Status == "undone" &&
                    File.ReadAllText(Path.Combine(p5Ws, "live_keep_p5.txt"), Utf8NoBom) == "LiveKeepBaselineV1\n" &&
                    afterUndoTaskSnap.Status == WorkTaskStatus.Cancelled &&
                    afterUndoTaskSnap.History.Count == cancelHistoryCount &&
                    afterUndoTaskSnap.UpdatedUtc == cancelUpdatedUtc,
                "BUG-M4T5-11: UndoCommittedChange after task cancellation mutated Cancelled task History or UpdatedUtc.");
        }
    }

    private static string? TryFindDesktopExeForWorkCliCheck()
    {
        string[] seeds = [AppContext.BaseDirectory, Directory.GetCurrentDirectory()];
        string? repoRoot = null;
        foreach (string seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed))
                continue;
            var cur = new DirectoryInfo(Path.GetFullPath(seed));
            while (cur is not null)
            {
                if (File.Exists(Path.Combine(cur.FullName, "Kittex.slnx")))
                {
                    repoRoot = cur.FullName;
                    break;
                }
                cur = cur.Parent;
            }
            if (repoRoot is not null)
                break;
        }

        if (repoRoot is null)
            return null;

        string[] candidates =
        [
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "Kittex.exe"),
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "win-x64", "Kittex.exe"),
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Debug", "net10.0", "Kittex.exe")
        ];

        return candidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    // ==================== Shared Test Helpers ====================

    private sealed class StubSseHandler(string sseBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream")
            };
            return Task.FromResult(response);
        }
    }

    private static async Task WaitUntilProcessExitedAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                    return;
            }
            catch (ArgumentException)
            {
                return;
            }
            catch (InvalidOperationException)
            {
                return;
            }

            await Task.Delay(50);
        }

        try
        {
            using var lingering = Process.GetProcessById(pid);
            if (!lingering.HasExited)
            {
                try
                {
                    lingering.Kill(entireProcessTree: true);
                }
                catch
                {
                }
                throw new InvalidOperationException($"Process PID {pid} was still running after {timeout.TotalSeconds:F1}s.");
            }
        }
        catch (ArgumentException)
        {
        }
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetDirectory)
    {
        string fullJunction = Path.GetFullPath(junctionPath);
        string fullTarget = Path.GetFullPath(targetDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(fullJunction)!);

        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = $"/d /v:off /s /c mklink /J \"{fullJunction}\" \"{fullTarget}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);

        if (proc.ExitCode != 0 || !Directory.Exists(fullJunction))
            throw new InvalidOperationException($"mklink /J failed (exit={proc.ExitCode}): {stdout} {stderr}");
    }

    private static void SafeUnlinkJunction(string junctionPath)
    {
        try
        {
            if (Directory.Exists(junctionPath) &&
                (File.GetAttributes(junctionPath) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(junctionPath, recursive: false);
            }
        }
        catch (Exception)
        {
        }
    }

    private static void SafeCleanupScratchRoot(string rootDir)
    {
        if (!Directory.Exists(rootDir))
            return;

        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                UnlinkReparsePointsRecursively(rootDir);
                Directory.Delete(rootDir, recursive: true);
                return;
            }
            catch when (attempt < 5)
            {
                Thread.Sleep(80);
            }
            catch
            {
            }
        }
    }

    private static void UnlinkReparsePointsRecursively(string dir)
    {
        if (!Directory.Exists(dir))
            return;

        var attrs = File.GetAttributes(dir);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(dir, recursive: false);
            return;
        }

        foreach (string sub in Directory.GetDirectories(dir))
        {
            var subAttrs = File.GetAttributes(sub);
            if ((subAttrs & FileAttributes.ReparsePoint) != 0)
                Directory.Delete(sub, recursive: false);
            else
                UnlinkReparsePointsRecursively(sub);
        }

        foreach (string file in Directory.GetFiles(dir))
        {
            var fAttrs = File.GetAttributes(file);
            if ((fAttrs & FileAttributes.ReparsePoint) != 0)
                File.Delete(file);
        }
    }

    private static void RequireScopeEscape(Action action, string context)
    {
        try
        {
            action();
        }
        catch (WorkspaceScopeException ex) when (ex.ErrorCode == "outside_workspace_scope")
        {
            return;
        }

        throw new InvalidOperationException($"Expected WorkspaceScopeException('outside_workspace_scope') for: {context}");
    }

    private static async Task RequireScopeEscapeAsync(Func<Task> action, string context)
    {
        try
        {
            await action();
        }
        catch (WorkspaceScopeException ex) when (ex.ErrorCode == "outside_workspace_scope")
        {
            return;
        }

        throw new InvalidOperationException($"Expected WorkspaceScopeException('outside_workspace_scope') for: {context}");
    }

    private static void RequireDomainError(Action action, string expectedCode, string context)
    {
        try
        {
            action();
        }
        catch (WorkspaceException ex) when (ex.ErrorCode == expectedCode)
        {
            return;
        }

        throw new InvalidOperationException($"Expected WorkspaceException('{expectedCode}') for: {context}");
    }

    private static async Task RequireDomainErrorAsync(Func<Task> action, string expectedCode, string context)
    {
        try
        {
            await action();
        }
        catch (WorkspaceException ex) when (ex.ErrorCode == expectedCode)
        {
            return;
        }

        throw new InvalidOperationException($"Expected WorkspaceException('{expectedCode}') for: {context}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
