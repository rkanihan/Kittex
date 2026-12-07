using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class WorkspaceLibraryMemoryChecks
{
    private static readonly byte[] CanonicalPng1x1 =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    private static readonly byte[] CanonicalGif1x1 =
    [
        0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00,
        0x01, 0x00, 0x80, 0x00, 0x00, 0xFF, 0xFF, 0xFF,
        0x00, 0x00, 0x00, 0x21, 0xF9, 0x04, 0x01, 0x00,
        0x00, 0x00, 0x00, 0x2C, 0x00, 0x00, 0x00, 0x00,
        0x01, 0x00, 0x01, 0x00, 0x00, 0x02, 0x02, 0x44,
        0x01, 0x00, 0x3B
    ];

    private static readonly byte[] CanonicalBmp2x1 =
    [
        0x42, 0x4D, 0x3E, 0x00, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x36, 0x00, 0x00, 0x00, 0x28, 0x00,
        0x00, 0x00, 0x02, 0x00, 0x00, 0x00, 0x01, 0x00,
        0x00, 0x00, 0x01, 0x00, 0x18, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x08, 0x00, 0x00, 0x00, 0x13, 0x0B,
        0x00, 0x00, 0x13, 0x0B, 0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF,
        0xFF, 0x00, 0x80, 0xFF, 0x00, 0x00
    ];

    private static readonly byte[] CanonicalWebpVp8_1x1 =
    [
        0x52, 0x49, 0x46, 0x46, 0x24, 0x00, 0x00, 0x00,
        0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x38, 0x20,
        0x18, 0x00, 0x00, 0x00, 0x30, 0x01, 0x00, 0x9D,
        0x01, 0x2A, 0x01, 0x00, 0x01, 0x00, 0x02, 0x00,
        0x34, 0x25, 0xA4, 0x00, 0x3, 0x70, 0x00, 0xFE,
        0xFB, 0x94, 0x00, 0x00
    ];

    private static readonly byte[] CanonicalJpeg1x1 =
    [
        0xFF, 0xD8,
        0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x01, 0x00, 0x48, 0x00, 0x48, 0x00, 0x00,
        0xFF, 0xDB, 0x00, 0x43, 0x00,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01,
        0xFF, 0xC0, 0x00, 0x0B, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01, 0x01, 0x11, 0x00,
        0xFF, 0xC4, 0x00, 0x14, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0xFF, 0xC4, 0x00, 0x14, 0x10, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00,
        0x3F,
        0xFF, 0xD9
    ];

    public static async Task RunAsync()
    {
        string suiteRoot = Path.Combine(AppContext.BaseDirectory, "m2-checks-scratch", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(suiteRoot);

        try
        {
            CheckLockingWalAndSchemaV1ToV2Migration(Path.Combine(suiteRoot, "lock-and-migration"));
            CheckProjectsAndThreadScoping(Path.Combine(suiteRoot, "projects-and-threads"));
            await CheckScopedExplorerAndJunctionSafetyAsync(Path.Combine(suiteRoot, "scoped-explorer"));
            CheckCopiesLinksSharedLibraryAndRevisions(Path.Combine(suiteRoot, "library-and-revisions"));
            await CheckPreviewLoaderCacheAndImageHeadersAsync(Path.Combine(suiteRoot, "preview-loader"));
            CheckAnnotationsAndRevisionStaleness(Path.Combine(suiteRoot, "annotations"));
            await CheckScopedFts5SanitizationAndMemoryPurgeAsync(Path.Combine(suiteRoot, "fts-and-memory"));
            CheckCrossProjectLibrarySharingTrial(Path.Combine(suiteRoot, "library-trial"));
            CheckOutboundAssemblerAndFullM4AcceptScenario(Path.Combine(suiteRoot, "outbound-and-accept"));
            await CheckStreamingFirstPageBaselineCapIncrementalFtsAndRenameSyncAsync(Path.Combine(suiteRoot, "m9-files-core-contracts"));
        }
        finally
        {
            SafeCleanupScratchRoot(Path.Combine(AppContext.BaseDirectory, "m2-checks-scratch"));
        }
    }

    private static void CheckLockingWalAndSchemaV1ToV2Migration(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile-lock");
        Directory.CreateDirectory(profileDir);

        using (var activeStore = new WorkspaceStore(profileDir))
        {
            string dbPath = Path.Combine(profileDir, "workspace.db");
            string lockPath = Path.Combine(profileDir, "workspace.db.lock");
            Require(File.Exists(dbPath), "workspace.db was not created in profile directory.");
            Require(File.Exists(lockPath), "workspace.db.lock was not created in profile directory.");
            Require(new FileInfo(lockPath).Length == 0, "workspace.db.lock must be a 0-byte lock file.");

            bool contended = false;
            try
            {
                using var competing = new WorkspaceStore(profileDir);
            }
            catch (IOException)
            {
                contended = true;
            }

            Require(contended, "Competing WorkspaceStore open did not fail with IOException on workspace.db.lock.");
        }

        // Verify lock is cleanly released immediately on Dispose()
        using (var reopenedStore = new WorkspaceStore(profileDir))
        {
            var proj = reopenedStore.CreateProject("Lock Reopen Check");
            Require(reopenedStore.GetActiveProjectId() == proj.Id, "Reopened store did not activate created project.");
        }

        using (var verifyWal = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(profileDir, "workspace.db"),
            Pooling = false
        }.ToString()))
        {
            verifyWal.Open();
            using var cmd = verifyWal.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            string mode = (string)cmd.ExecuteScalar()!;
            Require(string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase), $"Expected WAL journal_mode, got '{mode}'.");

            cmd.CommandText = "PRAGMA user_version;";
            long userVersion = (long)cmd.ExecuteScalar()!;
            Require(userVersion == WorkspaceStore.CurrentSchemaVersion, $"Expected user_version {WorkspaceStore.CurrentSchemaVersion}, got {userVersion}.");
        }

        // Construct a real Schema v1 database and verify automatic WAL-checkpointed backup workspace.db.bak-v1 -> v2 upgrade
        string v1Profile = Path.Combine(sandbox, "profile-v1-upgrade");
        Directory.CreateDirectory(v1Profile);
        string v1DbPath = Path.Combine(v1Profile, "workspace.db");

        using (var v1Conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = v1DbPath,
            Pooling = false
        }.ToString()))
        {
            v1Conn.Open();
            using var setup = v1Conn.CreateCommand();
            setup.CommandText = """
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
                    library_item_id TEXT,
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
                    created_utc INTEGER NOT NULL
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

                INSERT INTO projects VALUES ('proj-v1', 'Legacy V1 Project', NULL, 'Preserve V1 instructions', 1000, 1000);
                INSERT INTO workspace_settings VALUES ('active_project_id', 'proj-v1');
                INSERT INTO project_threads VALUES ('thread-v1', 'proj-v1', 1, 'V1 saved draft', 'V1 Thread', 1005);
                PRAGMA user_version = 1;
                """;
            setup.ExecuteNonQuery();
        }

        string backupPath = v1DbPath + ".bak-v1";
        using (var migrated = new WorkspaceStore(v1Profile))
        {
            Require(File.Exists(backupPath), "Pre-migration backup workspace.db.bak-v1 was not created.");
            var restoredProject = migrated.GetProject("proj-v1");
            Require(restoredProject is not null && restoredProject.Instructions == "Preserve V1 instructions",
                "Migrated v1->v2 WorkspaceStore lost existing project record.");

            var restoredThread = migrated.GetThreadBinding("thread-v1");
            Require(restoredThread is not null && restoredThread.IsPrivate && restoredThread.Draft == "V1 saved draft",
                "Migrated v1->v2 WorkspaceStore lost existing thread binding.");

            var pinned = migrated.PinMemory(MemoryScope.Project, "proj-v1", "Post-upgrade v2 memory", MemorySourceKind.ManualNote, "n1");
            Require(migrated.SearchMemories("Post-upgrade", "proj-v1").Count == 1 && pinned.IsPinned,
                "Migrated v2 store failed to pin and FTS-search memories.");
        }

        using (var checkBackup = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Pooling = false
        }.ToString()))
        {
            checkBackup.Open();
            using var vCmd = checkBackup.CreateCommand();
            vCmd.CommandText = "PRAGMA user_version;";
            Require((long)vCmd.ExecuteScalar()! == 1L, "workspace.db.bak-v1 did not preserve original user_version = 1.");
        }
    }

    private static void CheckProjectsAndThreadScoping(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string rootA = Path.Combine(sandbox, "auto-created-root-a");
        string rootB = Path.Combine(sandbox, "auto-created-root-b");

        const string unicodeInstructions = "Line 1: 🚀 Kittex\nLine 2: 🐱 Offline\r\nLine 3: 漢字";

        using (var store = new WorkspaceStore(profileDir))
        {
            RequireDomainError(
                () => store.CreateProject("   "),
                "project_name_required",
                "Empty project name must be rejected.");

            var rootless = store.CreateProject("Rootless Spec", rootPath: null, instructions: unicodeInstructions, id: "custom-rootless-1");
            Require(rootless.Id == "custom-rootless-1" && rootless.RootPath is null, "Rootless project ID or null RootPath mismatch.");
            Require(rootless.Instructions == unicodeInstructions, "Unicode multiline instructions did not round-trip.");
            Require(store.GetActiveProjectId() == rootless.Id, "Creating project must set active_project_id.");

            var explorer = new ScopedFileExplorer();
            RequireDomainError(
                () => explorer.EnumerateDirectory(rootless.RootPath),
                "project_has_no_root",
                "Explorer on rootless project must fail with project_has_no_root.");

            var projA = store.CreateProject("Project Alpha", rootPath: rootA, instructions: "Alpha instructions");
            Require(Directory.Exists(rootA), "CreateProject must auto-create non-existent rootPath.");
            Require(store.GetActiveProjectId() == projA.Id, "Active project did not advance to Project Alpha.");

            var projB = store.CreateProject("Project Beta", rootPath: rootB, instructions: "Beta instructions");
            Require(store.ListProjects().Count == 3, "Expected 3 projects in ListProjects.");

            RequireDomainError(
                () => store.UpdateProject("missing-project-404", name: "Nope"),
                "project_not_found",
                "UpdateProject on missing ID must throw project_not_found.");

            RequireDomainError(
                () => store.SwitchProject("missing-project-404"),
                "project_not_found",
                "SwitchProject on missing ID must throw project_not_found.");

            RequireDomainError(
                () => store.BindThread("orphan-thread", "missing-project-404", isPrivate: false),
                "project_not_found",
                "BindThread with missing projectId must throw project_not_found.");

            var updatedA = store.UpdateProject(projA.Id, name: "Project Alpha Renamed", instructions: "Updated Alpha rules");
            Require(updatedA.RootPath == projA.RootPath && updatedA.Name == "Project Alpha Renamed",
                "UpdateProject did not preserve omitted rootPath or update name.");

            store.BindThread("th-alpha-1", projA.Id, isPrivate: false, draft: "Alpha draft 1", title: "Alpha Design");
            store.BindThread("th-alpha-priv", projA.Id, isPrivate: true, draft: "Confidential draft", title: "Alpha Secret");
            store.BindThread("th-beta-1", projB.Id, isPrivate: false, draft: "Beta draft 1", title: "Beta Plan");
            store.UpdateThreadDraft("th-alpha-1", "Alpha draft 1 edited");

            var (switchedA, aThreads) = store.SwitchProject(projA.Id);
            Require(switchedA.Id == projA.Id, "SwitchProject returned wrong project.");
            Require(aThreads.Count == 2 && aThreads.Contains("th-alpha-1") && aThreads.Contains("th-alpha-priv") && !aThreads.Contains("th-beta-1"),
                "Project A thread scoping leaked or missed threads.");

            var (_, bThreads) = store.SwitchProject(projB.Id);
            Require(bThreads.Count == 1 && bThreads[0] == "th-beta-1", "Project B thread scoping mismatch.");
        }

        // Cold restart verification
        using (var reopened = new WorkspaceStore(profileDir))
        {
            var rootlessReloaded = reopened.GetProject("custom-rootless-1");
            Require(rootlessReloaded is not null && rootlessReloaded.Instructions == unicodeInstructions,
                "Rootless project instructions did not survive cold restart.");

            var privBinding = reopened.GetThreadBinding("th-alpha-priv");
            Require(privBinding is not null && privBinding.IsPrivate && privBinding.Draft == "Confidential draft",
                "Private thread flag or draft did not survive cold restart.");

            var editedBinding = reopened.GetThreadBinding("th-alpha-1");
            Require(editedBinding is not null && editedBinding.Draft == "Alpha draft 1 edited",
                "Updated thread draft did not survive cold restart.");
        }
    }

    private static async Task CheckScopedExplorerAndJunctionSafetyAsync(string sandbox)
    {
        string workspaceRoot = Path.Combine(sandbox, "workspace");
        string externalSecretDir = Path.Combine(sandbox, "external-secret");
        Directory.CreateDirectory(workspaceRoot);
        Directory.CreateDirectory(externalSecretDir);

        string outsidePreciousFile = Path.Combine(externalSecretDir, "precious_outside.txt");
        File.WriteAllText(outsidePreciousFile, "MUST_NEVER_BE_DELETED_OR_READ");

        string docsDir = Path.Combine(workspaceRoot, "docs");
        string srcDir = Path.Combine(workspaceRoot, "src");
        Directory.CreateDirectory(docsDir);
        Directory.CreateDirectory(srcDir);
        File.WriteAllText(Path.Combine(workspaceRoot, "README.md"), "# Kittex Workspace");
        File.WriteAllText(Path.Combine(docsDir, "architecture.md"), "Architecture notes");
        File.WriteAllText(Path.Combine(srcDir, "DeepNested.cs"), "namespace Demo;");

        string leafJunction = Path.Combine(workspaceRoot, "escaped_junction");
        string nestedJunctionParent = Path.Combine(workspaceRoot, "sub_container");
        Directory.CreateDirectory(nestedJunctionParent);
        string intermediateJunction = Path.Combine(nestedJunctionParent, "bridge_out");

        CreateDirectoryJunction(leafJunction, externalSecretDir);
        CreateDirectoryJunction(intermediateJunction, externalSecretDir);

        ProcessStartInfo? capturedRevealPsi = null;
        var explorer = new ScopedFileExplorer(psi => capturedRevealPsi = psi);

        try
        {
            // 1. Lazy single-level root listing (directories first, no grandchild flattening, skips escaping junction)
            var rootEntries = await explorer.EnumerateDirectoryAsync(workspaceRoot, "");
            Require(rootEntries.Select(e => e.Name).Contains("docs") && rootEntries.Select(e => e.Name).Contains("README.md"),
                "Root listing missed expected immediate entries.");
            Require(!rootEntries.Select(e => e.Name).Contains("DeepNested.cs"),
                "Lazy EnumerateDirectoryAsync must NOT flatten nested subdirectories.");
            Require(!rootEntries.Select(e => e.Name).Contains("escaped_junction"),
                "EnumerateDirectoryAsync must omit child junctions escaping workspace root.");
            Require(rootEntries[0].IsDirectory, "Directories must sort before files.");

            var subEntries = await explorer.EnumerateDirectoryAsync(workspaceRoot, "src");
            Require(subEntries.Count == 1 && subEntries[0].RelativePath == "src/DeepNested.cs",
                $"Expected normalized '/' RelativePath 'src/DeepNested.cs', got '{subEntries[0].RelativePath}'.");

            // 2. Cancelable FilterEntriesAsync + limit + junction skip
            using (var canceledCts = new CancellationTokenSource())
            {
                canceledCts.Cancel();
                bool threwCancel = false;
                try
                {
                    await explorer.FilterEntriesAsync(workspaceRoot, "md", limit: 10, canceledCts.Token);
                }
                catch (OperationCanceledException)
                {
                    threwCancel = true;
                }

                Require(threwCancel, "FilterEntriesAsync must honor CancellationToken.");
            }

            var filteredAll = await explorer.FilterEntriesAsync(workspaceRoot, ".md", limit: 10);
            Require(filteredAll.Count == 2, $"Expected 2 markdown files in filter, got {filteredAll.Count}.");
            Require(!filteredAll.Any(e => e.Name.Contains("precious_outside", StringComparison.OrdinalIgnoreCase)),
                "FilterEntriesAsync leaked external file through NTFS junction!");

            var filteredLimited = await explorer.FilterEntriesAsync(workspaceRoot, ".md", limit: 1);
            Require(filteredLimited.Count == 1, "FilterEntriesAsync did not honor limit=1.");

            // 3. Confinement checks: .., sibling prefix collision, external absolute path, UNC path, ADS stream, leaf junction, intermediate junction
            string siblingPrefixCollision = workspaceRoot + "_evil";
            Directory.CreateDirectory(siblingPrefixCollision);
            File.WriteAllText(Path.Combine(siblingPrefixCollision, "trap.txt"), "sibling");

            RequireScopeEscape(() => explorer.EnumerateDirectory(workspaceRoot, "../external-secret"), "Parent '..' traversal");
            RequireScopeEscape(() => explorer.EnumerateDirectory(workspaceRoot, siblingPrefixCollision), "Sibling prefix directory collision");
            RequireScopeEscape(() => explorer.EnumerateDirectory(workspaceRoot, externalSecretDir), "External rooted path");
            RequireScopeEscape(() => explorer.EnumerateDirectory(workspaceRoot, @"\\192.0.2.1\share\secret"), "UNC network path");
            RequireDomainError(() => explorer.TrashEntry(workspaceRoot, "README.md:ads_stream"), "invalid_argument", "NTFS ADS colon must be rejected.");
            RequireScopeEscape(() => explorer.EnumerateDirectory(workspaceRoot, "escaped_junction"), "Leaf NTFS junction");
            RequireScopeEscape(
                () => explorer.TrashEntry(workspaceRoot, Path.Combine("sub_container", "bridge_out", "precious_outside.txt")),
                "Intermediate NTFS junction traversal");
            RequireScopeEscape(() => explorer.RenameEntry(workspaceRoot, "README.md", "../escaped.md"), "Rename target escaping root");
            RequireScopeEscape(() => explorer.MoveEntry(workspaceRoot, "README.md", "../external-secret"), "Move target escaping root");
            RequireScopeEscape(() => explorer.BuildRevealCommand(workspaceRoot, outsidePreciousFile), "Reveal outside root");

            // 4. Safe file actions inside workspace: rename, move, reveal, trash regular file, trash junction safely
            RequireDomainError(
                () => explorer.RenameEntry(workspaceRoot, "README.md", ScopedFileExplorer.TrashDirectoryName),
                "invalid_rename_target",
                "Renaming a file to reserved .kittex-trash must fail with invalid_rename_target.");
            Require(File.Exists(Path.Combine(workspaceRoot, "README.md")),
                "Failed .kittex-trash rename must leave original file untouched.");

            var renamed = explorer.RenameEntry(workspaceRoot, "README.md", "GUIDE.md");
            Require(File.Exists(Path.Combine(workspaceRoot, "GUIDE.md")) && renamed.Action == "rename", "Rename failed.");

            var moved = explorer.MoveEntry(workspaceRoot, "GUIDE.md", "docs");
            string movedGuidePath = Path.Combine(docsDir, "GUIDE.md");
            Require(File.Exists(movedGuidePath) && moved.Action == "move", "Move into docs/ failed.");

            var revealRes = explorer.RevealEntry(workspaceRoot, "docs/GUIDE.md", launchProcess: true);
            Require(revealRes.RevealExecutable == "explorer.exe" &&
                    revealRes.RevealArguments == $"/select,\"{movedGuidePath}\"" &&
                    capturedRevealPsi is not null,
                "RevealEntry did not build expected explorer.exe /select command or invoke launcher.");

            var trashedRegular = explorer.TrashEntry(workspaceRoot, "docs/GUIDE.md");
            Require(trashedRegular.Trashed && !File.Exists(movedGuidePath), "Trashed regular file still exists at original location.");
            string trashDir = Path.Combine(workspaceRoot, ScopedFileExplorer.TrashDirectoryName);
            Require(Directory.GetFiles(trashDir, "*.meta.json").Length >= 1, "Trash sidecar .meta.json was not written.");

            // Trashing a leaf junction inside workspaceRoot MUST unlink ONLY the junction and leave external target intact!
            var trashedJunction = explorer.TrashEntry(workspaceRoot, "escaped_junction");
            Require(trashedJunction.Trashed && !Directory.Exists(leafJunction), "Leaf junction was not unlinked on TrashEntry.");
            Require(File.Exists(outsidePreciousFile) &&
                    File.ReadAllText(outsidePreciousFile) == "MUST_NEVER_BE_DELETED_OR_READ",
                "CRITICAL: Trashing NTFS junction modified or deleted external target file!");
        }
        finally
        {
            SafeUnlinkJunction(leafJunction);
            SafeUnlinkJunction(intermediateJunction);
        }
    }

    private static void CheckCopiesLinksSharedLibraryAndRevisions(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string externalDir = Path.Combine(sandbox, "external");
        Directory.CreateDirectory(externalDir);

        using var store = new WorkspaceStore(profileDir);
        var p1 = store.CreateProject("Lib Project 1");
        var p2 = store.CreateProject("Lib Project 2");
        var p3 = store.CreateProject("Lib Project 3");

        // Error checks on missing source and unknown library ID
        RequireDomainError(
            () => store.ImportAsset(p1.Id, AssetLinkKind.ProjectCopy, Path.Combine(externalDir, "missing.txt")),
            "file_not_found",
            "Missing source file must throw file_not_found.");

        RequireDomainError(
            () => store.ImportAsset(p1.Id, AssetLinkKind.LibraryReference, libraryItemId: "unknown-lib-999"),
            "library_item_not_found",
            "Unknown libraryItemId must throw library_item_not_found.");

        // 0-byte Unicode/emoji file check
        const string unicodeEmptyName = "子猫_kittex_🌸_empty.txt";
        string zeroBytePath = Path.Combine(externalDir, unicodeEmptyName);
        File.WriteAllBytes(zeroBytePath, []);
        string emptySha = Convert.ToHexStringLower(SHA256.HashData([]));
        var zeroAsset = store.ImportAsset(p1.Id, AssetLinkKind.ProjectCopy, zeroBytePath);
        Require(zeroAsset.FileName == unicodeEmptyName && zeroAsset.CurrentSha256 == emptySha && zeroAsset.ByteLength == 0,
            "0-byte Unicode asset import failed filename or SHA-256 verification.");

        // Shared library deduplication across 3 projects (by content re-import AND by libraryItemId)
        string seedOne = Path.Combine(externalDir, "shared_one.md");
        string seedTwo = Path.Combine(externalDir, "shared_two_identical.md");
        byte[] sharedPayload = Encoding.UTF8.GetBytes("Shared corpus payload — stored physically once!");
        string expectedSharedSha = Convert.ToHexStringLower(SHA256.HashData(sharedPayload));
        File.WriteAllBytes(seedOne, sharedPayload);
        File.WriteAllBytes(seedTwo, sharedPayload);

        var libAssetP1 = store.ImportAsset(p1.Id, AssetLinkKind.LibraryReference, sourcePath: seedOne);
        var libAssetP2ByHash = store.ImportAsset(p2.Id, AssetLinkKind.LibraryReference, sourcePath: seedTwo);
        var libAssetP3ById = store.ImportAsset(p3.Id, AssetLinkKind.LibraryReference, libraryItemId: libAssetP1.LibraryItemId);

        Require(libAssetP1.DisplayLabel == "Shared library" &&
                libAssetP2ByHash.DisplayLabel == "Shared library" &&
                libAssetP3ById.DisplayLabel == "Shared library",
            "Shared library DisplayLabel mismatch.");
        Require(libAssetP1.LibraryItemId is not null &&
                libAssetP1.LibraryItemId == libAssetP2ByHash.LibraryItemId &&
                libAssetP1.LibraryItemId == libAssetP3ById.LibraryItemId,
            "Identical library content did not reuse exact same LibraryItemId across all 3 projects.");

        string expectedBlobPath = Path.Combine(profileDir, "library", expectedSharedSha);
        Require(File.Exists(expectedBlobPath), "Content-addressed blob missing at <profileDir>/library/<sha256>.");
        string[] physicalBlobs = Directory.GetFiles(Path.Combine(profileDir, "library"), "*", SearchOption.AllDirectories);
        Require(physicalBlobs.Length == 1, $"Expected 1 physical library blob, found {physicalBlobs.Length}.");
        Require(store.ListLibraryItems().Count == 1, "Expected exactly 1 LibraryItem row in database.");

        // Mutating a ProjectCopy must never mutate the shared library blob
        var copyAsset = store.ImportAsset(p1.Id, AssetLinkKind.ProjectCopy, sourcePath: seedOne);
        Require(copyAsset.DisplayLabel == "Project copy" && copyAsset.ResolvedPath != expectedBlobPath,
            "Project copy badge or managed path mismatch.");
        File.WriteAllText(copyAsset.ResolvedPath, "Mutated copy bytes");
        string libShaAfterCopyEdit = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(expectedBlobPath)));
        Require(libShaAfterCopyEdit == expectedSharedSha, "Mutating project copy corrupted immutable shared library blob!");

        // ExternalLink revisions, missing detection, scan-dir (skipping junctions), and relinking
        string extLinkedPath = Path.Combine(externalDir, "evolving_spec.txt");
        File.WriteAllText(extLinkedPath, "Revision 1 text");
        var linked = store.ImportAsset(p1.Id, AssetLinkKind.ExternalLink, sourcePath: extLinkedPath);
        Require(linked.DisplayLabel == "External link" && linked.CurrentRevisionNumber == 1 && linked.HealthStatus == AssetHealthStatus.Ok,
            "Initial ExternalLink state mismatch.");

        // Idempotent refresh when unchanged
        var unchanged = store.RefreshAssetStatus(linked.Id);
        Require(unchanged.CurrentRevisionNumber == 1 && unchanged.HealthStatus == AssetHealthStatus.Ok &&
                store.GetAssetRevisions(linked.Id).Count == 1,
            "Unchanged RefreshAssetStatus was not idempotent.");

        // Modify external file -> revision 2
        File.WriteAllText(extLinkedPath, "Revision 2 updated text!");
        var rev2 = store.RefreshAssetStatus(linked.Id);
        Require(rev2.CurrentRevisionNumber == 2 && rev2.HealthStatus == AssetHealthStatus.ModifiedRevision &&
                store.GetAssetRevisions(linked.Id).Count == 2,
            "Modified external file did not advance to revision 2.");

        // Move external file -> missing_external -> scan candidates (skipping junction) -> relink
        string scanArena = Path.Combine(sandbox, "scan-arena");
        string nestedRelocated = Path.Combine(scanArena, "nested");
        string decoyOutsideWithSameBytes = Path.Combine(sandbox, "junction-trap-outside");
        Directory.CreateDirectory(nestedRelocated);
        Directory.CreateDirectory(decoyOutsideWithSameBytes);

        string movedTarget = Path.Combine(nestedRelocated, "relocated_spec.txt");
        File.Move(extLinkedPath, movedTarget);
        File.WriteAllText(Path.Combine(scanArena, "decoy_different.txt"), "Different content");
        File.WriteAllText(Path.Combine(decoyOutsideWithSameBytes, "trap_match.txt"), "Revision 2 updated text!");

        string scanJunction = Path.Combine(scanArena, "junction_to_trap");
        CreateDirectoryJunction(scanJunction, decoyOutsideWithSameBytes);

        try
        {
            var missing = store.RefreshAssetStatus(linked.Id);
            Require(missing.HealthStatus == AssetHealthStatus.MissingExternal &&
                    missing.CurrentSha256 == rev2.CurrentSha256 &&
                    missing.CurrentRevisionNumber == 2,
                "Missing external file did not preserve CurrentSha256 and revision 2.");

            var candidates = store.FindRelinkCandidates(linked.Id, scanArena);
            Require(candidates.Count == 1 &&
                    string.Equals(candidates[0], Path.GetFullPath(movedTarget), StringComparison.OrdinalIgnoreCase),
                $"Expected exactly 1 relink candidate (skipping junction trap), got {candidates.Count}.");

            var relinked = store.RelinkExternalAsset(linked.Id, movedTarget);
            Require(relinked.Id == linked.Id &&
                    relinked.HealthStatus == AssetHealthStatus.Ok &&
                    relinked.CurrentRevisionNumber == 2 &&
                    string.Equals(relinked.ResolvedPath, Path.GetFullPath(movedTarget), StringComparison.OrdinalIgnoreCase),
                "RelinkExternalAsset did not restore Ok status and preserve assetId/revision 2.");

            // Shared library (LibraryReference) & Project copy (ProjectCopy) assets MUST reject relink & candidate scan with invalid_asset_kind
            RequireDomainError(
                () => store.RelinkExternalAsset(libAssetP1.Id, movedTarget),
                "invalid_asset_kind",
                "RelinkExternalAsset on Shared library asset must fail with invalid_asset_kind.");
            RequireDomainError(
                () => store.FindRelinkCandidates(libAssetP1.Id, scanArena),
                "invalid_asset_kind",
                "FindRelinkCandidates on Shared library asset must fail with invalid_asset_kind.");
            RequireDomainError(
                () => store.RelinkExternalAsset(copyAsset.Id, movedTarget),
                "invalid_asset_kind",
                "RelinkExternalAsset on Project copy asset must fail with invalid_asset_kind.");
            RequireDomainError(
                () => store.FindRelinkCandidates(copyAsset.Id, scanArena),
                "invalid_asset_kind",
                "FindRelinkCandidates on Project copy asset must fail with invalid_asset_kind.");
            Require(store.GetAsset(libAssetP1.Id)!.ResolvedPath == expectedBlobPath,
                "Failed relink on Shared library asset mutated its ResolvedPath.");
        }
        finally
        {
            SafeUnlinkJunction(scanJunction);
        }
    }

    private static async Task CheckPreviewLoaderCacheAndImageHeadersAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        var loader = new WorkspacePreviewLoader(maxEntries: 4, maxTotalBytes: 1024 * 1024, maxTextPreviewBytes: 4096);

        // 1. UTF-8 text + LRU cache hit + modification invalidation
        string mdFile = Path.Combine(sandbox, "notes.md");
        File.WriteAllText(mdFile, "# Title\nLine two\nLine three", Encoding.UTF8);

        var cold = await loader.LoadWorkspacePathAsync(sandbox, "notes.md");
        Require(cold.Kind == WorkspacePreviewKind.Text && !cold.FromCache && cold.LineCount == 3 && !cold.Truncated,
            "Cold UTF-8 preview failed.");

        var warm = await loader.LoadWorkspacePathAsync(sandbox, "notes.md");
        Require(warm.Kind == WorkspacePreviewKind.Text && warm.FromCache, "Second preview load did not hit LRU cache.");

        // Mutate file length and timestamp -> cache must invalidate
        File.WriteAllText(mdFile, "# Title\nLine two\nLine three\nLine four added!", Encoding.UTF8);
        File.SetLastWriteTimeUtc(mdFile, DateTime.UtcNow.AddSeconds(2));
        var invalidated = await loader.LoadWorkspacePathAsync(sandbox, "notes.md");
        Require(!invalidated.FromCache && invalidated.LineCount == 4, "Modified file did not invalidate preview cache.");

        // 2. UTF-16 LE BOM, UTF-16 BE BOM, and multi-byte UTF-8 boundary truncation
        string utf16LePath = Path.Combine(sandbox, "utf16le.txt");
        File.WriteAllBytes(utf16LePath, [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("Hello UTF-16 LE 🌸\nSecond line")]);
        var utf16LePrev = loader.LoadFromPath(utf16LePath);
        Require(utf16LePrev.Kind == WorkspacePreviewKind.Text &&
                utf16LePrev.TextContent!.Contains("UTF-16 LE 🌸", StringComparison.Ordinal) &&
                utf16LePrev.LineCount == 2,
            "UTF-16 LE preview failed.");

        string utf16BePath = Path.Combine(sandbox, "utf16be.txt");
        File.WriteAllBytes(utf16BePath, [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes("Hello UTF-16 BE 🚀")]);
        var utf16BePrev = loader.LoadFromPath(utf16BePath);
        Require(utf16BePrev.Kind == WorkspacePreviewKind.Text &&
                utf16BePrev.TextContent == "Hello UTF-16 BE 🚀",
            "UTF-16 BE preview failed.");

        string hugeTextPath = Path.Combine(sandbox, "oversized.txt");
        string repeatedEmojiLine = string.Concat(Enumerable.Repeat("🌸Kittex", 800)) + "\n";
        File.WriteAllText(hugeTextPath, repeatedEmojiLine + repeatedEmojiLine, Encoding.UTF8);
        var truncPrev = loader.LoadFromPath(hugeTextPath);
        Require(truncPrev.Kind == WorkspacePreviewKind.Text && truncPrev.Truncated && !string.IsNullOrEmpty(truncPrev.TextContent),
            "Oversized multi-byte UTF-8 text preview did not truncate cleanly.");

        // 3. Bounded LRU maxEntries=4 eviction + concurrent thread-safety check
        string[] concurrentFiles = new string[6];
        for (int i = 0; i < concurrentFiles.Length; i++)
        {
            string p = Path.Combine(sandbox, $"lru_{i}.txt");
            File.WriteAllText(p, $"Item {i}");
            concurrentFiles[i] = p;
        }

        await Parallel.ForEachAsync(Enumerable.Range(0, 24), async (idx, ct) =>
        {
            string target = concurrentFiles[idx % concurrentFiles.Length];
            var res = await loader.LoadFromPathAsync(target, ct);
            Require(res.Kind == WorkspacePreviewKind.Text, "Concurrent preview load failed.");
        });

        Require(loader.CachedEntryCount <= 4, $"LRU cache exceeded maxEntries=4 (count={loader.CachedEntryCount}).");

        // 4. Authentic PNG, JPEG, GIF (87a & 89a), BMP (bottom-up & top-down negative height), WebP (VP8, VP8L, VP8X)
        byte[] topDownBmp4x3 = (byte[])CanonicalBmp2x1.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(topDownBmp4x3.AsSpan(18, 4), 4);
        BinaryPrimitives.WriteInt32LittleEndian(topDownBmp4x3.AsSpan(22, 4), -3); // Top-down height = -3 -> 3

        // Lossless VP8L 320x240 (width-1 = 319 = 0x13F, height-1 = 239 = 0xEF -> packed = 319 | (239 << 14))
        uint vp8lPacked = 319u | (239u << 14);
        byte[] webpVp8L = new byte[30];
        "RIFF"u8.CopyTo(webpVp8L.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webpVp8L.AsSpan(4, 4), 22);
        "WEBP"u8.CopyTo(webpVp8L.AsSpan(8, 4));
        "VP8L"u8.CopyTo(webpVp8L.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webpVp8L.AsSpan(16, 4), 10);
        webpVp8L[20] = 0x2F;
        BinaryPrimitives.WriteUInt32LittleEndian(webpVp8L.AsSpan(21, 4), vp8lPacked);

        // Extended VP8X 500x300 (width-1 = 499, height-1 = 299)
        byte[] webpVp8X = new byte[30];
        "RIFF"u8.CopyTo(webpVp8X.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webpVp8X.AsSpan(4, 4), 22);
        "WEBP"u8.CopyTo(webpVp8X.AsSpan(8, 4));
        "VP8X"u8.CopyTo(webpVp8X.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(webpVp8X.AsSpan(16, 4), 10);
        webpVp8X[24] = 499 & 0xFF;
        webpVp8X[25] = (499 >> 8) & 0xFF;
        webpVp8X[26] = 0;
        webpVp8X[27] = 299 & 0xFF;
        webpVp8X[28] = (299 >> 8) & 0xFF;
        webpVp8X[29] = 0;

        (string Name, byte[] Bytes, string ExpectedMime, int W, int H)[] validImages =
        [
            ("one.png", CanonicalPng1x1, "image/png", 1, 1),
            ("one.jpg", CanonicalJpeg1x1, "image/jpeg", 1, 1),
            ("one.gif", CanonicalGif1x1, "image/gif", 1, 1),
            ("wide.bmp", CanonicalBmp2x1, "image/bmp", 2, 1),
            ("topdown.bmp", topDownBmp4x3, "image/bmp", 4, 3),
            ("lossy.webp", CanonicalWebpVp8_1x1, "image/webp", 1, 1),
            ("lossless.webp", webpVp8L, "image/webp", 320, 240),
            ("extended.webp", webpVp8X, "image/webp", 500, 300)
        ];

        foreach (var (name, bytes, mime, expectedW, expectedH) in validImages)
        {
            string imgPath = Path.Combine(sandbox, name);
            File.WriteAllBytes(imgPath, bytes);
            var imgPrev = loader.LoadFromPath(imgPath);
            Require(imgPrev.Kind == WorkspacePreviewKind.Image &&
                    imgPrev.MediaType == mime &&
                    imgPrev.ImageWidth == expectedW &&
                    imgPrev.ImageHeight == expectedH,
                $"Image header preview mismatch for {name}: got Kind={imgPrev.Kind}, {imgPrev.ImageWidth}x{imgPrev.ImageHeight}, {imgPrev.MediaType}.");
        }

        // 5. Corrupt/truncated image headers & arbitrary binaries MUST return Unsupported without throwing
        (string Name, byte[] CorruptBytes)[] unsupportedInputs =
        [
            ("trunc.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00]),
            ("zero_dim.gif", [0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x00, 0x00, 0x05, 0x00, 0x00, 0x00, 0x00, 0x3B]),
            ("corrupt.jpg", [0xFF, 0xD8, 0xFF, 0xC0, 0x00, 0x02]),
            ("corrupt.bmp", "BMtruncated"u8.ToArray()),
            ("corrupt.webp", "RIFF\x10\0\0\0WEBPBAD!"u8.ToArray()),
            ("binary.exe", [0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00, 0xFF, 0xFE])
        ];

        foreach (var (name, bytes) in unsupportedInputs)
        {
            string p = Path.Combine(sandbox, name);
            File.WriteAllBytes(p, bytes);
            var unsup = loader.LoadFromPath(p);
            Require(unsup.Kind == WorkspacePreviewKind.Unsupported,
                $"Expected Kind=Unsupported for '{name}', got {unsup.Kind}.");
        }

        RequireScopeEscape(
            () => loader.LoadWorkspacePath(sandbox, "../outside.txt"),
            "LoadWorkspacePath escaping root");
    }

    private static void CheckAnnotationsAndRevisionStaleness(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string filesDir = Path.Combine(sandbox, "files");
        Directory.CreateDirectory(filesDir);

        string sharedMd = Path.Combine(filesDir, "shared_spec.md");
        File.WriteAllText(sharedMd, "0123456789 Kittex Annotation Target");
        string externalNotes = Path.Combine(filesDir, "living_notes.txt");
        File.WriteAllText(externalNotes, "Alpha Beta Gamma");
        string pngPath = Path.Combine(filesDir, "canvas.png");
        File.WriteAllBytes(pngPath, CanonicalPng1x1);

        string p1Id;
        string p2Id;
        string p1LibAssetId;
        string p2LibAssetId;
        string extAssetId;
        string imgAssetId;
        string origRevId;

        using (var store = new WorkspaceStore(profileDir))
        {
            var p1 = store.CreateProject("Annotate P1");
            var p2 = store.CreateProject("Annotate P2");
            p1Id = p1.Id;
            p2Id = p2.Id;

            var lib1 = store.ImportAsset(p1Id, AssetLinkKind.LibraryReference, sourcePath: sharedMd);
            var lib2 = store.ImportAsset(p2Id, AssetLinkKind.LibraryReference, libraryItemId: lib1.LibraryItemId);
            p1LibAssetId = lib1.Id;
            p2LibAssetId = lib2.Id;

            var extAsset = store.ImportAsset(p1Id, AssetLinkKind.ExternalLink, sourcePath: externalNotes);
            extAssetId = extAsset.Id;
            origRevId = extAsset.CurrentRevisionId;

            var imgAsset = store.ImportAsset(p1Id, AssetLinkKind.ProjectCopy, sourcePath: pngPath);
            imgAssetId = imgAsset.Id;

            // Validation failures
            RequireDomainError(
                () => store.SaveTextAnnotation(p1Id, p1LibAssetId, -1, 5, "neg"),
                "invalid_annotation_range",
                "Negative startOffset must fail.");
            RequireDomainError(
                () => store.SaveTextAnnotation(p1Id, p1LibAssetId, 8, 4, "inverted"),
                "invalid_annotation_range",
                "Inverted text range must fail.");
            RequireDomainError(
                () => store.SaveTextAnnotation(p1Id, p1LibAssetId, 0, 500, "past eof"),
                "invalid_annotation_range",
                "endOffset exceeding text length must fail.");
            RequireDomainError(
                () => store.SaveImageAnnotation(p1Id, imgAssetId, new NormalizedRect(-0.1, 0.1, 0.5, 0.5), "neg x"),
                "invalid_image_region",
                "Negative X image region must fail.");
            RequireDomainError(
                () => store.SaveImageAnnotation(p1Id, imgAssetId, new NormalizedRect(0.2, 0.2, 0.0, 0.5), "zero w"),
                "invalid_image_region",
                "Zero-width image region must fail.");
            RequireDomainError(
                () => store.SaveImageAnnotation(p1Id, imgAssetId, new NormalizedRect(0.6, 0.2, 0.6, 0.5), "overflow"),
                "invalid_image_region",
                "X + Width > 1 image region must fail.");

            // Save valid text and image annotations
            var savedLibAnn = store.SaveTextAnnotation(p1Id, p1LibAssetId, 11, 17, "Product name");
            Require(savedLibAnn.SelectedText == "Kittex" && !savedLibAnn.IsStale, "Auto-extracted SelectedText or IsStale mismatch.");

            store.SaveTextAnnotation(p1Id, extAssetId, 0, 5, "First token");
            store.SaveImageAnnotation(p1Id, imgAssetId, new NormalizedRect(0.1, 0.2, 0.5, 0.4), "Diagram header");

            // Project 2 shares the library blob but must see ZERO of Project 1's annotations
            Require(store.ListAnnotations(p2Id, p2LibAssetId).Count == 0,
                "Project 1 annotation leaked into Project 2 on shared library item!");
        }

        // Mutate external file while store is closed, then reopen and verify staleness detection & survival
        File.WriteAllText(externalNotes, "Completely rewritten revision 2 content!");

        using (var reopened = new WorkspaceStore(profileDir))
        {
            var p1Anns = reopened.ListAnnotations(p1Id);
            Require(p1Anns.Count == 3, "Expected all 3 annotations to survive cold restart.");

            var staleExtAnn = p1Anns.Single(a => a.AssetId == extAssetId);
            var freshLibAnn = p1Anns.Single(a => a.AssetId == p1LibAssetId);
            var freshImgAnn = p1Anns.Single(a => a.AssetId == imgAssetId);

            Require(staleExtAnn.IsStale && staleExtAnn.SourceRevisionId == origRevId,
                "Modified external asset annotation was not flagged IsStale=true while retaining SourceRevisionId.");
            Require(!freshLibAnn.IsStale, "Unchanged library asset annotation should remain IsStale=false.");
            Require(!freshImgAnn.IsStale && Math.Abs(freshImgAnn.ImageRegion!.Width - 0.5) < 1e-6,
                "Image annotation did not round-trip normalized region cleanly.");
        }
    }

    private static async Task CheckScopedFts5SanitizationAndMemoryPurgeAsync(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string rootA = Path.Combine(sandbox, "root-a");
        string rootB = Path.Combine(sandbox, "root-b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);

        File.WriteAllText(Path.Combine(rootA, "tokenizer.cs"), "public sealed class PlumBlossomTokenizer_Alpha {}");
        File.WriteAllBytes(Path.Combine(rootA, "binary.dat"), [0x00, 0xFF, 0x00, 0x42, .. Encoding.ASCII.GetBytes("BinaryGhostToken_SkipMe")]);
        File.WriteAllText(Path.Combine(rootB, "other.cs"), "public sealed class VelvetCedarEngine_Beta {}");

        string purgedFact = "EphemeralSecretMemory_Purge9911";
        string keptFact = "RetainedProjectRule_Keep2026";
        string memoryIdToForget;
        string pAId;
        string pBId;

        using (var store = new WorkspaceStore(profileDir))
        {
            var pA = store.CreateProject("Search Scope A", rootPath: rootA);
            var pB = store.CreateProject("Search Scope B", rootPath: rootB);
            pAId = pA.Id;
            pBId = pB.Id;

            await store.IndexProjectAsync(pAId);
            await store.IndexProjectAsync(pBId);

            var hitsA = await store.SearchWorkspaceAsync(pAId, "PlumBlossomTokenizer_Alpha");
            Require(hitsA.Count == 1 && hitsA[0].Snippet.Contains("PlumBlossomTokenizer_Alpha", StringComparison.Ordinal),
                "Workspace FTS5 failed to index root file in Project A.");

            Require((await store.SearchWorkspaceAsync(pAId, "BinaryGhostToken_SkipMe")).Count == 0,
                "Workspace FTS5 indexed a NUL-containing binary file!");

            Require((await store.SearchWorkspaceAsync(pBId, "PlumBlossomTokenizer_Alpha")).Count == 0,
                "Workspace FTS5 leaked Project A hits into Project B!");

            // Hostile FTS5 queries MUST never throw SqliteException
            string[] hostileQueries =
            [
                "\"foo OR (bar*",
                "\"malformed",
                "OR (NEAR(",
                "*** ((( )))",
                "PlumBlossomTokenizer_Alpha\" ) OR \"\" -- '; DROP TABLE workspace_fts;--",
                "   ",
                ""
            ];

            foreach (string hostile in hostileQueries)
            {
                _ = await store.SearchWorkspaceAsync(pAId, hostile);
                _ = store.SearchMemories(hostile, pAId);
            }

            var recoveredHit = await store.SearchWorkspaceAsync(pAId, "\"PlumBlossomTokenizer_Alpha OR (");
            Require(recoveredHit.Count == 1, "Sanitized FTS5 query with trailing operator did not match expected token.");

            // Missing external linked asset must be evicted immediately from workspace_fts upon RefreshAssetStatus (reindex: false)
            string ephemeralExtFile = Path.Combine(sandbox, "ephemeral_fts_ext.md");
            File.WriteAllText(ephemeralExtFile, "VanishingExternalFtsToken_4409");
            var extFtsAsset = store.ImportAsset(pAId, AssetLinkKind.ExternalLink, ephemeralExtFile);
            Require((await store.SearchWorkspaceAsync(pAId, "VanishingExternalFtsToken_4409", reindex: false)).Count == 1,
                "Imported external asset was not indexed in workspace_fts.");
            File.Delete(ephemeralExtFile);
            var refreshedMissing = store.RefreshAssetStatus(extFtsAsset.Id);
            Require(refreshedMissing.HealthStatus == AssetHealthStatus.MissingExternal,
                "Deleted external asset was not marked MissingExternal.");
            Require((await store.SearchWorkspaceAsync(pAId, "VanishingExternalFtsToken_4409", reindex: false)).Count == 0,
                "MissingExternal asset remained as a stale hit in workspace_fts when reindex=false!");

            // Memory validation & lifecycle
            RequireDomainError(
                () => store.PinMemory(MemoryScope.Project, projectId: null, "Fact", MemorySourceKind.ManualNote, "s1"),
                "project_id_required",
                "Project memory without projectId must fail.");
            RequireDomainError(
                () => store.PinMemory(MemoryScope.Personal, projectId: null, "   ", MemorySourceKind.ManualNote, "s1"),
                "memory_fact_required",
                "Blank memory fact must fail.");
            RequireDomainError(
                () => store.PinMemory("personal", null, "Fact", "unknown_kind", "s1"),
                "invalid_source_kind",
                "Invalid source-kind must fail.");

            var memKeep = store.PinMemory("project", pAId, "InitialDraftFact", "note", "note-1", "Design Doc");
            var editedKeep = store.EditMemory(memKeep.Id, keptFact);
            Require(editedKeep.FactText == keptFact &&
                    store.SearchMemories("InitialDraftFact", pAId).Count == 0 &&
                    store.SearchMemories(keptFact, pAId).Count == 1,
                "EditMemory did not atomically update memory_fts.");

            var personalMem = store.PinMemory("personal", null, "ConciseKotlinStylePreference", "turn", "turn-7");
            Require(personalMem.ProjectId is null && store.ListMemories(scope: MemoryScope.Personal).Count == 1,
                "Personal memory scope isolation failed.");

            string jsonExport = store.ExportMemories("json", pAId);
            using (var parsed = JsonDocument.Parse(jsonExport))
            {
                Require(parsed.RootElement.ValueKind == JsonValueKind.Array && jsonExport.Contains(keptFact, StringComparison.Ordinal),
                    "JSON memory export invalid.");
            }

            string mdExport = store.ExportMemories("markdown", pAId);
            Require(mdExport.Contains(keptFact, StringComparison.Ordinal), "Markdown memory export missing kept fact.");

            var doomed = store.PinMemory(MemoryScope.Project, pAId, purgedFact, MemorySourceKind.ManualNote, "n-doom");
            memoryIdToForget = doomed.Id;
            Require(store.ForgetMemory(memoryIdToForget), "ForgetMemory returned false for existing memory.");
            Require(!store.ForgetMemory(memoryIdToForget), "Second ForgetMemory on already-deleted ID should return false.");

            Require(store.ListMemories(pAId).All(m => !m.FactText.Contains(purgedFact, StringComparison.Ordinal)),
                "Forgotten memory remained in ListMemories before restart.");
            Require(store.SearchMemories(purgedFact, pAId).Count == 0,
                "Forgotten memory remained in memory_fts before restart.");
        }

        // Cold restart purge check
        using (var reopened = new WorkspaceStore(profileDir))
        {
            Require(reopened.ListMemories(pAId).Count == 1 &&
                    reopened.ListMemories(pAId)[0].FactText == keptFact,
                "Kept vs forgotten memory state incorrect after cold restart.");
            Require(reopened.SearchMemories(purgedFact, pAId).Count == 0,
                "Forgotten memory reappeared in memory_fts after cold restart!");
            Require((await reopened.SearchWorkspaceAsync(pAId, purgedFact)).Count == 0,
                "Forgotten memory appeared in workspace_fts!");
        }
    }

    private static void CheckOutboundAssemblerAndFullM4AcceptScenario(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string alphaRoot = Path.Combine(sandbox, "alpha-root");
        string betaRoot = Path.Combine(sandbox, "beta-root");
        string externalDir = Path.Combine(sandbox, "external");
        Directory.CreateDirectory(alphaRoot);
        Directory.CreateDirectory(betaRoot);
        Directory.CreateDirectory(externalDir);

        string sharedHandbook = Path.Combine(externalDir, "handbook.md");
        File.WriteAllText(sharedHandbook, "# Shared Handbook\nDeterministic offline workspace rules.");
        string unselectedSecretFile = Path.Combine(alphaRoot, "unselected_secret.md");
        File.WriteAllText(unselectedSecretFile, "UNSELECTED_ASSET_SECRET_PAYLOAD");
        string chartPng = Path.Combine(alphaRoot, "chart.png");
        File.WriteAllBytes(chartPng, CanonicalPng1x1);

        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        var visionWorkConn = chatStore.SaveConnection(new ChatConnection(
            Id: "work-vision",
            DisplayName: "Enterprise OpenAI",
            Model: "gpt-4.1",
            Provider: "openai",
            AccessKind: ConnectionAccessKind.NativeChat,
            BillingKind: BillingProfileKind.WorkApi));

        var textOnlyLocalConn = chatStore.SaveConnection(new ChatConnection(
            Id: "local-text-only",
            DisplayName: "Local Text Runner",
            Model: "llama-text-8b",
            Provider: "compatible",
            AccessKind: ConnectionAccessKind.NativeChat,
            BillingKind: BillingProfileKind.LocalEndpoint,
            EndpointOrigin: "http://127.0.0.1:11434",
            EndpointBaseUrl: "http://127.0.0.1:11434",
            Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Vision: false, Attachments: false)));

        using var wsStore = new WorkspaceStore(profileDir);
        var alpha = wsStore.CreateProject("Alpha", alphaRoot, "ALPHA_SECRET_INSTRUCTIONS_99");
        var beta = wsStore.CreateProject("Beta", betaRoot, "BETA_INSTRUCTIONS");

        var alphaLib = wsStore.ImportAsset(alpha.Id, AssetLinkKind.LibraryReference, sourcePath: sharedHandbook);
        var betaLib = wsStore.ImportAsset(beta.Id, AssetLinkKind.LibraryReference, libraryItemId: alphaLib.LibraryItemId);
        _ = wsStore.ImportAsset(alpha.Id, AssetLinkKind.ProjectCopy, sourcePath: unselectedSecretFile);
        var alphaImg = wsStore.ImportAsset(alpha.Id, AssetLinkKind.ProjectCopy, sourcePath: chartPng);

        Require(betaLib.LibraryItemId == alphaLib.LibraryItemId, "Beta did not share Alpha library item.");

        wsStore.PinMemory(MemoryScope.Project, alpha.Id, "ALPHA_PROJECT_MEMORY_FACT", MemorySourceKind.ManualNote, "n1", "Arch Note");
        var doomedMem = wsStore.PinMemory(MemoryScope.Project, alpha.Id, "FORGOTTEN_SECRET_MEMORY_000", MemorySourceKind.ManualNote, "n2", "Old Note");
        wsStore.PinMemory(MemoryScope.Personal, null, "PERSONAL_STYLE_MEMORY_OPTIN", MemorySourceKind.ConversationTurn, "t1", "Pref Turn");
        wsStore.ForgetMemory(doomedMem.Id);

        var normalThread = chatStore.CreateThread();
        wsStore.BindThread(normalThread.Id, alpha.Id, isPrivate: false, title: "Alpha Normal");

        var privateThread = chatStore.CreateThread();
        wsStore.BindThread(privateThread.Id, alpha.Id, isPrivate: true, title: "Alpha Private");

        // 1. Normal thread WITHOUT personal memory opt-in
        var normalDefault = OutboundContextAssembler.AssembleForThread(
            wsStore,
            chatStore,
            normalThread.Id,
            visionWorkConn.Id,
            "Explain handbook",
            explicitAssetIds: [alphaLib.Id, alphaImg.Id],
            includePersonalMemories: false);

        Require(!normalDefault.IsPrivateThread, "Normal thread reported IsPrivateThread=true.");
        Require(normalDefault.IncludedInstructions == "ALPHA_SECRET_INSTRUCTIONS_99", "Normal thread missed project instructions.");
        Require(normalDefault.IncludedAssets.Count == 2, "Vision model should include both Markdown and PNG assets.");
        Require(normalDefault.IncludedMemories.Count == 1 &&
                normalDefault.IncludedMemories[0].FactText == "ALPHA_PROJECT_MEMORY_FACT",
            "Normal thread with includePersonalMemories=false should include only active project memory.");
        Require(normalDefault.OmittedItems.Any(o => o.ItemKind == "personal_memory"),
            "Excluded personal memory must be documented in OmittedItems.");
        Require(!normalDefault.SerializedPayloadPreview.Contains("FORGOTTEN_SECRET_MEMORY_000", StringComparison.Ordinal),
            "Forgotten memory leaked into normal outbound preview!");
        Require(!normalDefault.SerializedPayloadPreview.Contains("UNSELECTED_ASSET_SECRET_PAYLOAD", StringComparison.Ordinal),
            "Unselected project asset leaked into outbound preview!");
        Require(normalDefault.DestinationLabel.Contains("Work API", StringComparison.Ordinal) &&
                normalDefault.EstimatedBytes > 0 &&
                normalDefault.EstimatedTokens > 0,
            "DestinationLabel or byte/token estimates missing.");

        // 2. Normal thread WITH personal memory opt-in
        var normalWithPersonal = OutboundContextAssembler.AssembleForThread(
            wsStore,
            chatStore,
            normalThread.Id,
            visionWorkConn.Id,
            "Apply personal style",
            explicitAssetIds: [alphaLib.Id],
            includePersonalMemories: true);
        Require(normalWithPersonal.IncludedMemories.Count == 2 &&
                normalWithPersonal.IncludedMemories.Any(m => m.FactText == "PERSONAL_STYLE_MEMORY_OPTIN"),
            "Opt-in personal memory was not included when includePersonalMemories=true.");

        // 3. Text-only connection capability omission check on image asset + image attachment
        var inlinePngAttachment = ChatAttachment.CreateInline("att-img-1", "inline.png", "image/png", ChatAttachmentKind.Image, CanonicalPng1x1);
        var textOnlyPreview = OutboundContextAssembler.AssembleForThread(
            wsStore,
            chatStore,
            normalThread.Id,
            textOnlyLocalConn.Id,
            "Summarize without vision",
            explicitAssetIds: [alphaLib.Id, alphaImg.Id],
            explicitAttachments: [inlinePngAttachment],
            includePersonalMemories: false);

        Require(textOnlyPreview.IncludedAssets.Count == 1 && textOnlyPreview.IncludedAssets[0].Id == alphaLib.Id,
            "Text-only model should retain Markdown asset and omit PNG asset.");
        Require(textOnlyPreview.IncludedAttachments.Count == 0, "Text-only model should omit PNG ChatAttachment.");
        Require(textOnlyPreview.OmittedItems.Count(o => o.Reason.Contains("model_capability_unsupported", StringComparison.Ordinal)) == 2,
            "Both omitted image asset and image attachment must report model_capability_unsupported.");

        // 4. Private thread strict isolation check
        var privPreview = OutboundContextAssembler.AssembleForThread(
            wsStore,
            chatStore,
            privateThread.Id,
            visionWorkConn.Id,
            "Confidential prompt only",
            explicitAssetIds: [alphaLib.Id],
            includePersonalMemories: true);

        Require(privPreview.IsPrivateThread, "Private thread must report IsPrivateThread=true.");
        Require(privPreview.IncludedInstructions is null, "Private thread leaked IncludedInstructions!");
        Require(privPreview.IncludedMemories.Count == 0, "Private thread leaked IncludedMemories!");
        Require(privPreview.IncludedAssets.Count == 1 && privPreview.IncludedAssets[0].Id == alphaLib.Id,
            "Private thread did not include explicitly selected asset.");
        Require(privPreview.OmittedItems.All(o => o.Reason == OutboundContextAssembler.PrivateIsolationReason),
            "Private thread omissions must state PrivateIsolationReason.");
        Require(!privPreview.SerializedPayloadPreview.Contains("ALPHA_SECRET_INSTRUCTIONS_99", StringComparison.Ordinal) &&
                !privPreview.SerializedPayloadPreview.Contains("ALPHA_PROJECT_MEMORY_FACT", StringComparison.Ordinal) &&
                !privPreview.SerializedPayloadPreview.Contains("PERSONAL_STYLE_MEMORY_OPTIN", StringComparison.Ordinal),
            "Private thread leaked confidential instructions or memories into SerializedPayloadPreview!");

        // 5. Cross-project & unbound-thread asset confinement in OutboundContextAssembler (A2)
        string alphaConfidentialPath = Path.Combine(alphaRoot, "alpha_only_secret.md");
        File.WriteAllText(alphaConfidentialPath, "CONFIDENTIAL_ALPHA_ONLY_BLUEPRINT_5544");
        var alphaOnlyAsset = wsStore.ImportAsset(alpha.Id, AssetLinkKind.ProjectCopy, alphaConfidentialPath);

        var betaThread = chatStore.CreateThread();
        wsStore.BindThread(betaThread.Id, beta.Id, isPrivate: false, title: "Beta Thread");
        RequireDomainError(
            () => OutboundContextAssembler.AssembleForThread(
                wsStore,
                chatStore,
                betaThread.Id,
                visionWorkConn.Id,
                "Attempt cross-project attach",
                explicitAssetIds: [alphaOnlyAsset.Id]),
            "asset_not_found",
            "Cross-project asset ID on Beta thread must fail with asset_not_found.");

        var unboundThread = chatStore.CreateThread();
        RequireDomainError(
            () => OutboundContextAssembler.AssembleForThread(
                wsStore,
                chatStore,
                unboundThread.Id,
                visionWorkConn.Id,
                "Attempt unbound-thread attach",
                explicitAssetIds: [alphaOnlyAsset.Id]),
            "asset_not_found",
            "Project asset ID on unbound non-project thread must fail with asset_not_found.");

        var directCrossPreview = OutboundContextAssembler.Assemble(
            project: beta,
            isPrivateThread: false,
            userPrompt: "Direct cross-project call",
            explicitSelectedAssets: [alphaOnlyAsset],
            explicitAttachments: [],
            targetConnection: visionWorkConn,
            candidateMemories: [],
            includePersonalMemories: false);
        Require(directCrossPreview.IncludedAssets.Count == 0 &&
                directCrossPreview.OmittedItems.Any(o => o.ItemKind == "asset" && o.Reason.StartsWith("outside_project_scope:", StringComparison.Ordinal)) &&
                !directCrossPreview.SerializedPayloadPreview.Contains("CONFIDENTIAL_ALPHA_ONLY_BLUEPRINT_5544", StringComparison.Ordinal),
            "OutboundContextAssembler.Assemble did not omit cross-project asset with outside_project_scope.");

        var directUnboundPreview = OutboundContextAssembler.Assemble(
            project: null,
            isPrivateThread: false,
            userPrompt: "Direct null-project call",
            explicitSelectedAssets: [alphaOnlyAsset],
            explicitAttachments: [],
            targetConnection: visionWorkConn,
            candidateMemories: [],
            includePersonalMemories: false);
        Require(directUnboundPreview.IncludedAssets.Count == 0 &&
                directUnboundPreview.OmittedItems.Any(o => o.ItemKind == "asset" && o.Reason.StartsWith("outside_project_scope:", StringComparison.Ordinal)) &&
                !directUnboundPreview.SerializedPayloadPreview.Contains("CONFIDENTIAL_ALPHA_ONLY_BLUEPRINT_5544", StringComparison.Ordinal),
            "OutboundContextAssembler.Assemble did not omit asset when project is null.");
    }

    private static void CheckCrossProjectLibrarySharingTrial(string sandbox)
    {
        string profileDir = Path.Combine(sandbox, "profile");
        string externalDir = Path.Combine(sandbox, "external");
        string alphaRoot = Path.Combine(sandbox, "alpha-ws");
        string betaRoot = Path.Combine(sandbox, "beta-ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(externalDir);
        Directory.CreateDirectory(alphaRoot);
        Directory.CreateDirectory(betaRoot);

        string sharedGuidePath = Path.Combine(externalDir, "shared_guide.md");
        string alphaCopySourcePath = Path.Combine(externalDir, "alpha_local.txt");
        string betaLinkPath = Path.Combine(externalDir, "beta_external.txt");

        byte[] sharedBytes = Encoding.UTF8.GetBytes("# Shared Engineering Guide\nReusable reference across Alpha and Beta.\n");
        File.WriteAllBytes(sharedGuidePath, sharedBytes);
        File.WriteAllText(alphaCopySourcePath, "Isolated Alpha project copy.\n", Encoding.UTF8);
        File.WriteAllText(betaLinkPath, "External Beta linked note.\n", Encoding.UTF8);

        string alphaId;
        string betaId;
        const string alphaNote = "Alpha team verified shared guide updates stay deduplicated.";
        const string crossNote = "Cross-project trial confirmed copies stay isolated while links detect moves.";

        using (var store = new WorkspaceStore(profileDir))
        {
            var alpha = store.CreateProject("Trial Alpha", alphaRoot);
            var beta = store.CreateProject("Trial Beta", betaRoot);
            alphaId = alpha.Id;
            betaId = beta.Id;

            var alphaShared = store.ImportAsset(alpha.Id, AssetLinkKind.LibraryReference, sourcePath: sharedGuidePath);
            Require(!string.IsNullOrWhiteSpace(alphaShared.LibraryItemId), "Shared library import did not produce LibraryItemId.");
            var betaShared = store.ImportAsset(beta.Id, AssetLinkKind.LibraryReference, libraryItemId: alphaShared.LibraryItemId);
            Require(betaShared.LibraryItemId == alphaShared.LibraryItemId, "Second project did not attach identical LibraryItemId.");

            _ = store.ImportAsset(alpha.Id, AssetLinkKind.ProjectCopy, sourcePath: alphaCopySourcePath);
            var betaLinked = store.ImportAsset(beta.Id, AssetLinkKind.ExternalLink, sourcePath: betaLinkPath);

            File.Delete(betaLinkPath);
            var refreshedLink = store.RefreshAssetStatus(betaLinked.Id);
            Require(refreshedLink.HealthStatus == AssetHealthStatus.MissingExternal, "Deleted external link was not marked missing_external.");

            RequireDomainError(
                () => store.RecordLibraryTrialObservation(alpha.Id, "   "),
                "invalid_argument",
                "Blank observation note should fail with invalid_argument");

            var obs1 = store.RecordLibraryTrialObservation(alpha.Id, alphaNote);
            var obs2 = store.RecordLibraryTrialObservation(null, crossNote);
            Require(obs1.EventKind == "user_observation" && obs1.ProjectId == alpha.Id, "Project-scoped trial observation metadata mismatch.");
            Require(obs2.EventKind == "user_observation" && obs2.ProjectId is null, "Cross-project trial observation metadata mismatch.");

            var overview = store.GetLibrarySharingOverview();
            Require(overview.TotalProjects == 2, $"Expected 2 projects in overview, got {overview.TotalProjects}.");
            Require(overview.SharedLibraryOriginalsCount == 1, $"Expected 1 shared library original, got {overview.SharedLibraryOriginalsCount}.");
            Require(overview.CrossProjectSharedOriginalsCount == 1, $"Expected 1 cross-project shared original, got {overview.CrossProjectSharedOriginalsCount}.");
            Require(overview.TotalDeduplicatedBytesSaved == sharedBytes.LongLength, $"Expected saved bytes {sharedBytes.LongLength}, got {overview.TotalDeduplicatedBytesSaved}.");
            Require(overview.ProjectCopyCount == 1, $"Expected 1 project copy, got {overview.ProjectCopyCount}.");
            Require(overview.ExternalLinkCount == 1, $"Expected 1 external link, got {overview.ExternalLinkCount}.");
            Require(overview.MissingExternalCount == 1, $"Expected 1 missing external link, got {overview.MissingExternalCount}.");
            Require(overview.LibraryUsage.Count == 1 &&
                    overview.LibraryUsage[0].ProjectIds.Contains(alpha.Id) &&
                    overview.LibraryUsage[0].ProjectIds.Contains(beta.Id),
                "LibraryUsage did not list both Alpha and Beta projects.");
            Require(overview.TrialEvents.Any(e => e.EventKind == "library_shared_across_projects"), "Missing library_shared_across_projects trial event.");
            Require(overview.TrialEvents.Count(e => e.EventKind == "user_observation") == 2, "Expected 2 user_observation trial events.");

            string mdReport = store.ExportLibraryTrialReport("markdown");
            Require(mdReport.Contains("# Kittex Cross-Project File Sharing, Link & Copy Trial Log", StringComparison.Ordinal) &&
                    mdReport.Contains("Trial Alpha", StringComparison.Ordinal) &&
                    mdReport.Contains("Trial Beta", StringComparison.Ordinal) &&
                    mdReport.Contains(alphaNote, StringComparison.Ordinal) &&
                    mdReport.Contains(crossNote, StringComparison.Ordinal),
                "Markdown library trial report omitted expected project or observation content.");

            string jsonReport = store.ExportLibraryTrialReport("json");
            using var parsed = JsonDocument.Parse(jsonReport);
            Require(parsed.RootElement.GetProperty("totalProjects").GetInt32() == 2 &&
                    parsed.RootElement.GetProperty("crossProjectSharedOriginalsCount").GetInt32() == 1 &&
                    parsed.RootElement.GetProperty("totalDeduplicatedBytesSaved").GetInt64() == sharedBytes.LongLength &&
                    parsed.RootElement.GetProperty("missingExternalCount").GetInt32() == 1,
                "JSON library trial report counts did not match overview.");
        }

        // Cold restart verification for m4-library-trial
        using (var reopened = new WorkspaceStore(profileDir))
        {
            var overview = reopened.GetLibrarySharingOverview();
            Require(overview.TotalProjects == 2 &&
                    overview.SharedLibraryOriginalsCount == 1 &&
                    overview.CrossProjectSharedOriginalsCount == 1 &&
                    overview.TotalDeduplicatedBytesSaved == sharedBytes.LongLength &&
                    overview.ProjectCopyCount == 1 &&
                    overview.ExternalLinkCount == 1 &&
                    overview.MissingExternalCount == 1,
                "Library sharing overview counts did not survive cold restart.");
            Require(overview.LibraryUsage.Single().ProjectIds.Contains(alphaId) &&
                    overview.LibraryUsage.Single().ProjectIds.Contains(betaId),
                "Shared library project usage did not survive cold restart.");
            Require(overview.TrialEvents.Any(e => e.BehaviorSummary == alphaNote) &&
                    overview.TrialEvents.Any(e => e.BehaviorSummary == crossNote),
                "Recorded library trial observations did not survive cold restart.");

            string mdAfterRestart = reopened.ExportLibraryTrialReport("markdown");
            Require(mdAfterRestart.Contains(alphaNote, StringComparison.Ordinal) &&
                    mdAfterRestart.Contains(crossNote, StringComparison.Ordinal),
                "Exported Markdown report lost observations after cold restart.");
        }
    }

    private static async Task CheckStreamingFirstPageBaselineCapIncrementalFtsAndRenameSyncAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "workspace");
        string externalDir = Path.Combine(sandbox, "external-trap");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(externalDir);
        File.WriteAllText(Path.Combine(externalDir, "secret_outside.md"), "OUTSIDE_SECRET_TOKEN_991");

        // 1. Verify MaxEagerBaselineSnapshotFiles == 250 + IndexBatchSize == 250
        Require(WorkFileTools.MaxEagerBaselineSnapshotFiles == 250,
            $"Expected WorkFileTools.MaxEagerBaselineSnapshotFiles == 250, got {WorkFileTools.MaxEagerBaselineSnapshotFiles}.");
        Require(WorkspaceStore.IndexBatchSize == 250,
            $"Expected WorkspaceStore.IndexBatchSize == 250, got {WorkspaceStore.IndexBatchSize}.");

        // Populate 4 directories + 320 root files + .kittex-trash + escaping junction
        string docsDir = Path.Combine(wsRoot, "docs");
        string srcDir = Path.Combine(wsRoot, "src");
        string nestedDir = Path.Combine(srcDir, "sub");
        string archiveDir = Path.Combine(wsRoot, "archive");
        string trashDir = Path.Combine(wsRoot, ScopedFileExplorer.TrashDirectoryName);
        Directory.CreateDirectory(docsDir);
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(archiveDir);
        Directory.CreateDirectory(trashDir);
        File.WriteAllText(Path.Combine(trashDir, "trashed_hidden.md"), "TRASH_HIDDEN_TOKEN_777");

        string junctionEscape = Path.Combine(wsRoot, "aa_escaped_junction");
        CreateDirectoryJunction(junctionEscape, externalDir);

        try
        {
            for (int i = 0; i < 320; i++)
            {
                string fileName = $"file_{i:D4}.md";
                File.WriteAllText(
                    Path.Combine(wsRoot, fileName),
                    $"# Root File {i}\nCommonBatchToken SharedCorpusAlpha UniqueRootToken_{i:D4}\n",
                    Encoding.UTF8);
            }

            for (int i = 0; i < 240; i++)
            {
                string targetFolder = (i % 2 == 0) ? docsDir : nestedDir;
                File.WriteAllText(
                    Path.Combine(targetFolder, $"nested_{i:D4}.md"),
                    $"# Nested Doc {i}\nCommonBatchToken NestedSearchToken_{i:D4} FolderTrackMarker\n",
                    Encoding.UTF8);
            }

            var explorer = new ScopedFileExplorer();

            // Default pageSize == 200 on 323+ entries
            var defaultFirstPage = await explorer.EnumerateDirectoryFirstPageAsync(wsRoot, "");
            Require(defaultFirstPage.Entries.Count == 200 && defaultFirstPage.HasMore,
                $"Expected default EnumerateDirectoryFirstPageAsync pageSize == 200 with HasMore=true, got count={defaultFirstPage.Entries.Count}, hasMore={defaultFirstPage.HasMore}.");

            // 2. EnumerateDirectoryFirstPageAsync: pageSize=40 on 320+ entries returns sorted directories first, omits trash & junction, HasMore=true
            var firstPage = await explorer.EnumerateDirectoryFirstPageAsync(wsRoot, "", pageSize: 40);
            Require(firstPage.Entries.Count == 40 && firstPage.HasMore && firstPage.SampledCount >= 41,
                $"Expected 40 first-page entries with HasMore=true, got count={firstPage.Entries.Count}, hasMore={firstPage.HasMore}, sampled={firstPage.SampledCount}.");
            Require(firstPage.Entries[0].Name == "archive" &&
                    firstPage.Entries[1].Name == "docs" &&
                    firstPage.Entries[2].Name == "src" &&
                    firstPage.Entries.Take(3).All(static e => e.IsDirectory),
                "EnumerateDirectoryFirstPageAsync must sort in-scope directories before files and omit escaping junctions/trash.");
            Require(!firstPage.Entries.Any(e => e.Name.Contains("trash", StringComparison.OrdinalIgnoreCase) ||
                                                e.Name.Contains("junction", StringComparison.OrdinalIgnoreCase)),
                "EnumerateDirectoryFirstPageAsync leaked .kittex-trash or escaping junction.");
            Require(firstPage.Entries[3].Name == "file_0000.md" && firstPage.Entries[4].Name == "file_0001.md",
                $"Expected alphabetical file ordering after directories, got '{firstPage.Entries[3].Name}', '{firstPage.Entries[4].Name}'.");

            using (var preCanceled = new CancellationTokenSource())
            {
                preCanceled.Cancel();
                bool canceled = false;
                try
                {
                    _ = await explorer.EnumerateDirectoryFirstPageAsync(wsRoot, "", pageSize: 20, preCanceled.Token);
                }
                catch (OperationCanceledException)
                {
                    canceled = true;
                }
                Require(canceled, "EnumerateDirectoryFirstPageAsync must honor CancellationToken.");
            }

            using var store = new WorkspaceStore(profileDir);
            var project = store.CreateProject("Large Core Contracts", wsRoot);
            var workTools = new WorkFileTools(store);

            // 3. BuildProjectTree caps eager SHA-256 baseline snapshotting at MaxEagerBaselineSnapshotFiles (250) on 560-file project
            var tree = workTools.BuildProjectTree(project.Id, maxDepth: 4);
            Require(tree.Nodes.Count >= 323, $"Expected >= 323 top-level tree nodes, got {tree.Nodes.Count}.");

            long baselineBlobRowsAfterTree = QueryScalarInt64(
                store.DatabasePath,
                "SELECT COUNT(*) FROM work_revision_blobs;");
            Require(baselineBlobRowsAfterTree <= WorkFileTools.MaxEagerBaselineSnapshotFiles,
                $"BuildProjectTree eagerly snapshotted {baselineBlobRowsAfterTree} blobs, exceeding MaxEagerBaselineSnapshotFiles={WorkFileTools.MaxEagerBaselineSnapshotFiles}.");

            // Lazy baseline capture still works on demand when reading/staging an unsnapshotted file (#315)
            _ = workTools.RecordGrant(project.Id, "read", "project_scope", "allow");
            var readLate = workTools.ReadProjectPath(project.Id, "file_0315.md");
            Require((readLate.Content ?? "").Contains("UniqueRootToken_0315", StringComparison.Ordinal),
                "WorkFileTools.ReadProjectPath failed on file beyond eager snapshot cap.");
            var grant = workTools.RecordGrant(project.Id, "write", "project_scope", "allow");
            var stagedLate = workTools.StageFileChange(
                project.Id,
                "file_0315.md",
                "# Root File 315\nCommonBatchToken SharedCorpusAlpha UniqueRootToken_0315\nUpdated line.\n");
            Require(stagedLate.SourceExists && !string.IsNullOrWhiteSpace(stagedLate.SourceSha256),
                "StageFileChange did not capture lazy source baseline for file beyond eager cap.");
            _ = workTools.CommitStagedChange(stagedLate.Id, grant.Id);

            // 4. Batched IndexProjectAsync (> 2 * IndexBatchSize = 560 files), workspace_fts_meta incremental skip, and top-K SearchWorkspaceAsync
            await store.IndexProjectAsync(project.Id);

            long metaCount = QueryScalarInt64(
                store.DatabasePath,
                $"SELECT COUNT(*) FROM workspace_fts_meta WHERE project_id = '{project.Id}';");
            Require(metaCount == 560, $"Expected 560 indexed rows in workspace_fts_meta, got {metaCount}.");

            // Re-run IndexProjectAsync when files are unchanged -> preserves exact 560 rows via incremental skip
            await store.IndexProjectAsync(project.Id);
            long metaCountSecond = QueryScalarInt64(
                store.DatabasePath,
                $"SELECT COUNT(*) FROM workspace_fts_meta WHERE project_id = '{project.Id}';");
            Require(metaCountSecond == 560, $"Incremental IndexProjectAsync changed row count from 560 to {metaCountSecond}.");

            var topHits = await store.SearchWorkspaceAsync(project.Id, "CommonBatchToken", limit: 15, reindex: false);
            Require(topHits.Count == 15 && topHits.All(static h => !string.IsNullOrWhiteSpace(h.Snippet)),
                $"Top-K SearchWorkspaceAsync(limit: 15) expected 15 hits with snippets, got {topHits.Count}.");

            // 5. File rename, folder rename, file move, and file trash automatically sync workspace_fts + workspace_fts_meta WITHOUT reindexing!
            _ = explorer.RenameEntry(wsRoot, "file_0010.md", "file_0010_renamed.md");
            var renamedFileHits = await store.SearchWorkspaceAsync(project.Id, "UniqueRootToken_0010", limit: 10, reindex: false);
            Require(renamedFileHits.Count == 1 && renamedFileHits[0].AssetId == "file_0010_renamed.md",
                $"File rename did not sync FTS path without reindex: [{string.Join(", ", renamedFileHits.Select(static h => h.AssetId))}].");

            _ = explorer.MoveEntry(wsRoot, "file_0010_renamed.md", "archive");
            var movedFileHits = await store.SearchWorkspaceAsync(project.Id, "UniqueRootToken_0010", limit: 10, reindex: false);
            Require(movedFileHits.Count == 1 && movedFileHits[0].AssetId == "archive/file_0010_renamed.md",
                $"File move did not sync FTS path without reindex: [{string.Join(", ", movedFileHits.Select(static h => h.AssetId))}].");

            // Folder rename: docs -> docs_handbook (120 indexed files inside!)
            _ = explorer.RenameEntry(wsRoot, "docs", "docs_handbook");
            var renamedDirHit = await store.SearchWorkspaceAsync(project.Id, "NestedSearchToken_0004", limit: 10, reindex: false);
            Require(renamedDirHit.Count == 1 && renamedDirHit[0].AssetId == "docs_handbook/nested_0004.md",
                $"Directory rename did not sync nested FTS paths without reindex: [{string.Join(", ", renamedDirHit.Select(static h => h.AssetId))}].");
            var allFolderHits = await store.SearchWorkspaceAsync(project.Id, "FolderTrackMarker", limit: 300, reindex: false);
            Require(!allFolderHits.Any(static h => h.AssetId.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)),
                "Stale 'docs/' FTS entries remained after renaming folder to 'docs_handbook'.");

            // Direct SyncRenamedWorkspacePathInFts & RemoveWorkspacePathFromFts API contract check + TrashEntry auto-removal
            _ = explorer.TrashEntry(wsRoot, "archive/file_0010_renamed.md");
            var trashedHits = await store.SearchWorkspaceAsync(project.Id, "UniqueRootToken_0010", limit: 10, reindex: false);
            Require(trashedHits.Count == 0, "Trashed file still appeared in FTS5 search results before reindex!");

            // 6. Challenger D7 Regressions: Windows Case-Variant FTS5 Rename/Trash, Reparse TrashEntry Removal, & Concurrent Index/Rename Parity
            string modUpperDir = Path.Combine(wsRoot, "src", "Mod_1");
            string modTrashDir = Path.Combine(wsRoot, "src", "Mod_Trash");
            Directory.CreateDirectory(modUpperDir);
            Directory.CreateDirectory(modTrashDir);
            File.WriteAllText(Path.Combine(modUpperDir, "Widget.cs"), "public sealed class Widget {} // AlphaCaseVariantUniqueToken_707\n", Encoding.UTF8);
            File.WriteAllText(Path.Combine(modTrashDir, "Obsolete.cs"), "public sealed class Obsolete {} // BetaCaseVariantTrashToken_808\n", Encoding.UTF8);

            // In-scope directory junction for reparse TrashEntry FTS cleanup check
            string juncTargetDir = Path.Combine(wsRoot, "archive", "junc-real");
            Directory.CreateDirectory(juncTargetDir);
            File.WriteAllText(Path.Combine(juncTargetDir, "junc_doc.md"), "JunctionReparseTrashToken_910\n", Encoding.UTF8);
            string inScopeJunction = Path.Combine(wsRoot, "in_scope_junc");
            CreateDirectoryJunction(inScopeJunction, juncTargetDir);

            // Optional in-scope file symlink check (when OS/Developer Mode allows unprivileged file symlinks)
            string realSymTarget = Path.Combine(wsRoot, "src", "real_sym_target.md");
            File.WriteAllText(realSymTarget, "FileSymlinkReparseTrashToken_911\n", Encoding.UTF8);
            string symFileAlias = Path.Combine(wsRoot, "src", "sym_alias.md");
            bool createdFileSymlink = false;
            try
            {
                _ = File.CreateSymbolicLink(symFileAlias, realSymTarget);
                createdFileSymlink = File.Exists(symFileAlias);
            }
            catch
            {
                createdFileSymlink = false;
            }

            try
            {
                await store.IndexProjectAsync(project.Id);

                // (D7-A) Rename "src/mod_1" (lowercase) -> "mod_2" when NTFS indexed "src/Mod_1/Widget.cs"
                _ = explorer.RenameEntry(wsRoot, "src/mod_1", "mod_2");
                var caseRenameHits = await store.SearchWorkspaceAsync(project.Id, "AlphaCaseVariantUniqueToken_707", limit: 10, reindex: false);
                Require(caseRenameHits.Count == 1 &&
                        string.Equals(caseRenameHits[0].AssetId, "src/mod_2/Widget.cs", StringComparison.OrdinalIgnoreCase) &&
                        !caseRenameHits.Any(static h => h.AssetId.Contains("mod_1", StringComparison.OrdinalIgnoreCase)),
                    $"D7-A case-variant folder rename left ghost FTS5 hits or missed update: [{string.Join(", ", caseRenameHits.Select(static h => h.AssetId))}].");

                // Trash "src/mod_trash" (lowercase) when NTFS indexed "src/Mod_Trash/Obsolete.cs"
                _ = explorer.TrashEntry(wsRoot, "src/mod_trash");
                var caseTrashHits = await store.SearchWorkspaceAsync(project.Id, "BetaCaseVariantTrashToken_808", limit: 10, reindex: false);
                Require(caseTrashHits.Count == 0,
                    $"D7-A case-variant folder trash left ghost FTS5 hits: [{string.Join(", ", caseTrashHits.Select(static h => h.AssetId))}].");

                // (D7-B) TrashEntry on reparse point removes FTS5 entries without deleting real target
                _ = explorer.TrashEntry(wsRoot, "in_scope_junc");
                var juncHitsAfterTrash = await store.SearchWorkspaceAsync(project.Id, "JunctionReparseTrashToken_910", limit: 10, reindex: false);
                Require(!juncHitsAfterTrash.Any(static h => h.AssetId.StartsWith("in_scope_junc/", StringComparison.OrdinalIgnoreCase)) &&
                        File.Exists(Path.Combine(juncTargetDir, "junc_doc.md")),
                    $"D7-B TrashEntry on in-scope junction left ghost FTS5 entries: [{string.Join(", ", juncHitsAfterTrash.Select(static h => h.AssetId))}].");

                if (createdFileSymlink)
                {
                    _ = explorer.TrashEntry(wsRoot, "src/sym_alias.md");
                    var symHitsAfterTrash = await store.SearchWorkspaceAsync(project.Id, "FileSymlinkReparseTrashToken_911", limit: 10, reindex: false);
                    Require(!symHitsAfterTrash.Any(static h => string.Equals(h.AssetId, "src/sym_alias.md", StringComparison.OrdinalIgnoreCase)) &&
                            File.Exists(realSymTarget),
                        "D7-B TrashEntry on in-scope file symlink left ghost FTS5 entry!");
                }

                // (D7-C) Concurrent IndexProjectAsync + RenameEntry / TrashEntry preserves 1-for-1 disk/FTS parity
                DateTime bumpUtc = DateTime.UtcNow.AddMinutes(2);
                for (int i = 20; i < 160; i++)
                {
                    string p = Path.Combine(wsRoot, $"file_{i:D4}.md");
                    if (File.Exists(p))
                        File.SetLastWriteTimeUtc(p, bumpUtc);
                }

                var concurrentIndexTask = store.IndexProjectAsync(project.Id);
                await Task.Delay(5);
                _ = explorer.RenameEntry(wsRoot, "file_0050.md", "file_0050_concurrent.md");
                _ = explorer.TrashEntry(wsRoot, "file_0051.md");
                await concurrentIndexTask;

                var concRenamedHits = await store.SearchWorkspaceAsync(project.Id, "UniqueRootToken_0050", limit: 10, reindex: false);
                Require(concRenamedHits.Count == 1 && concRenamedHits[0].AssetId == "file_0050_concurrent.md",
                    $"D7-C concurrent IndexProjectAsync + RenameEntry desynchronized FTS: [{string.Join(", ", concRenamedHits.Select(static h => h.AssetId))}].");
                var concTrashedHits = await store.SearchWorkspaceAsync(project.Id, "UniqueRootToken_0051", limit: 10, reindex: false);
                Require(concTrashedHits.Count == 0,
                    "D7-C concurrent IndexProjectAsync resurrected trashed file_0051.md in FTS5!");
            }
            finally
            {
                SafeUnlinkJunction(inScopeJunction);
                try { if (File.Exists(symFileAlias)) File.Delete(symFileAlias); } catch { }
            }

            // 7. Challenger Defect 6 Regression: ChatArtifactCoordinator.RewriteOrStripSandboxLinks parenthesized & CommonMark <...> / spaced / balanced-paren URIs
            const string adversarialSandboxMarkdown =
                "See attached report (sandbox:/mnt/data/report.pdf), chart (sandbox:chart.png), " +
                "[Doc](<sandbox:/mnt/data/Q4 Report.docx>), [Trim]( sandbox:/mnt/data/a.pdf ), " +
                "and [Paren](sandbox:/mnt/data/v(1).pdf) plus (attachment://99/Deck.pptx) and (file:///C:/tmp/out.xlsx).";
            string sanitizedMarkdown = ChatArtifactCoordinator.RewriteOrStripSandboxLinks(adversarialSandboxMarkdown);
            Require(!sanitizedMarkdown.Contains("sandbox:", StringComparison.OrdinalIgnoreCase) &&
                    !sanitizedMarkdown.Contains("attachment:", StringComparison.OrdinalIgnoreCase) &&
                    !sanitizedMarkdown.Contains("file:", StringComparison.OrdinalIgnoreCase) &&
                    !sanitizedMarkdown.Contains("/mnt/data/", StringComparison.OrdinalIgnoreCase),
                $"Defect 6 regression: RewriteOrStripSandboxLinks leaked forbidden URI token: '{sanitizedMarkdown}'");
            Require(sanitizedMarkdown.Contains("report.pdf", StringComparison.Ordinal) &&
                    sanitizedMarkdown.Contains("chart.png", StringComparison.Ordinal) &&
                    sanitizedMarkdown.Contains("Doc", StringComparison.Ordinal) &&
                    sanitizedMarkdown.Contains("Trim", StringComparison.Ordinal) &&
                    sanitizedMarkdown.Contains("Paren", StringComparison.Ordinal),
                $"Defect 6 regression: RewriteOrStripSandboxLinks stripped readable labels/filenames: '{sanitizedMarkdown}'");
        }
        finally
        {
            SafeUnlinkJunction(junctionEscape);
        }
    }

    private static long QueryScalarInt64(string dbPath, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar()!);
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
            ?? throw new InvalidOperationException("Failed to launch cmd.exe for mklink /J.");
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(5000);

        if (proc.ExitCode != 0 || !Directory.Exists(fullJunction))
        {
            throw new InvalidOperationException($"mklink /J failed (exit={proc.ExitCode}): {stdout} {stderr}");
        }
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
                Thread.Sleep(75);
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

    private static void RequireDomainError(Action action, string expectedCode, string message)
    {
        try
        {
            action();
        }
        catch (WorkspaceException ex) when (ex.ErrorCode == expectedCode)
        {
            return;
        }

        throw new InvalidOperationException($"{message} (expected ErrorCode='{expectedCode}').");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
