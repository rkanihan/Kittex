using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Kittex.Core;

public sealed partial class WorkspaceStore : IDisposable
{
    public const int CurrentSchemaVersion = 3;
    public const string GeneralWorkProjectId = "__kittex_general_work__";
    public const int MaxIndexableFileBytes = 2 * 1024 * 1024;
    public const int IndexBatchSize = 250;
    private const string ActiveProjectSettingKey = "active_project_id";

    private static readonly ConcurrentDictionary<WorkspaceStore, byte> OpenStores = new();

    private static readonly JsonSerializerOptions MemoryExportJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly HashSet<string> FtsOperatorWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "AND", "OR", "NOT", "NEAR"
    };

    private readonly object _gate = new();
    private readonly List<ActiveFtsScanTracker> _activeFtsScans = [];
    private readonly string _profileDirectory;
    private readonly string _databasePath;
    private readonly string _libraryDirectory;
    private readonly string _projectsDirectory;
    private readonly FileStream _profileLock;
    private readonly SqliteConnection _connection;
    private bool _disposed;

    public WorkspaceStore(string profileDirectoryOrDatabasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileDirectoryOrDatabasePath);

        string fullInput = Path.GetFullPath(profileDirectoryOrDatabasePath.Trim());
        bool treatAsDbFile = !Directory.Exists(fullInput) &&
            (fullInput.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
             fullInput.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase));

        if (treatAsDbFile)
        {
            _databasePath = fullInput;
            _profileDirectory = Path.GetDirectoryName(fullInput)
                ?? throw new ArgumentException("Database path must reside in a valid directory.", nameof(profileDirectoryOrDatabasePath));
        }
        else
        {
            _profileDirectory = Path.TrimEndingDirectorySeparator(fullInput);
            _databasePath = Path.Combine(_profileDirectory, "workspace.db");
        }

        Directory.CreateDirectory(_profileDirectory);
        _libraryDirectory = Path.Combine(_profileDirectory, "library");
        _projectsDirectory = Path.Combine(_profileDirectory, "projects");

        _profileLock = File.Open(_databasePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            ForeignKeys = true,
            Pooling = false,
            DefaultTimeout = 2
        }.ToString());

        try
        {
            _connection.Open();
            Initialize();
            OpenStores[this] = 1;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public static WorkspaceStore Open(string profileDirectory) => new(profileDirectory);

    public string ProfileDirectory => _profileDirectory;

    public string DatabasePath => _databasePath;

    public string LibraryDirectory => _libraryDirectory;

    public void Dispose()
    {
        OpenStores.TryRemove(this, out _);
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                _connection.Dispose();
            }
            finally
            {
                _profileLock.Dispose();
            }
        }
    }

    private void Initialize()
    {
        Execute("PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA busy_timeout = 2000; PRAGMA foreign_keys = ON;", null);

        using var versionCmd = Command("PRAGMA user_version;", null);
        long version = (long)versionCmd.ExecuteScalar()!;
        if (version > CurrentSchemaVersion)
        {
            throw new InvalidOperationException("This workspace database requires a newer version of Kittex.");
        }

        if (version is > 0 and < CurrentSchemaVersion)
        {
            CreatePreMigrationBackup(_databasePath, version);
        }

        using var transaction = BeginTransaction();
        if (version == 0)
        {
            Execute("""
                CREATE TABLE workspace_settings (
                    key TEXT PRIMARY KEY NOT NULL,
                    value TEXT NOT NULL
                );

                CREATE TABLE projects (
                    id TEXT PRIMARY KEY NOT NULL,
                    name TEXT NOT NULL,
                    root_path TEXT,
                    instructions TEXT NOT NULL DEFAULT '',
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );
                CREATE INDEX idx_projects_updated ON projects(updated_utc DESC);

                CREATE TABLE project_threads (
                    thread_id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                    is_private INTEGER NOT NULL DEFAULT 0 CHECK(is_private IN (0, 1)),
                    draft TEXT NOT NULL DEFAULT '',
                    title TEXT NOT NULL DEFAULT '',
                    updated_utc INTEGER NOT NULL
                );
                CREATE INDEX idx_project_threads_project ON project_threads(project_id, updated_utc DESC);

                CREATE TABLE library_items (
                    id TEXT PRIMARY KEY NOT NULL,
                    file_name TEXT NOT NULL,
                    media_type TEXT NOT NULL,
                    byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
                    sha256 TEXT NOT NULL UNIQUE,
                    blob_path TEXT NOT NULL,
                    created_utc INTEGER NOT NULL
                );

                CREATE TABLE assets (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                    link_kind TEXT NOT NULL CHECK(link_kind IN ('project_copy', 'external_link', 'library_reference')),
                    display_label TEXT NOT NULL,
                    file_name TEXT NOT NULL,
                    media_type TEXT NOT NULL,
                    byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
                    current_sha256 TEXT NOT NULL,
                    current_revision_number INTEGER NOT NULL CHECK(current_revision_number >= 1),
                    current_revision_id TEXT NOT NULL,
                    resolved_path TEXT NOT NULL,
                    library_item_id TEXT REFERENCES library_items(id),
                    health_status TEXT NOT NULL CHECK(health_status IN ('ok', 'modified_revision', 'missing_external')),
                    updated_utc INTEGER NOT NULL
                );
                CREATE INDEX idx_assets_project ON assets(project_id, updated_utc DESC);

                CREATE TABLE file_revisions (
                    id TEXT PRIMARY KEY NOT NULL,
                    asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                    revision_number INTEGER NOT NULL CHECK(revision_number >= 1),
                    sha256 TEXT NOT NULL,
                    byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
                    recorded_path TEXT NOT NULL,
                    created_utc INTEGER NOT NULL,
                    UNIQUE(asset_id, revision_number)
                );
                CREATE INDEX idx_file_revisions_asset ON file_revisions(asset_id, revision_number ASC);

                CREATE TABLE annotations (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                    asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                    target_kind TEXT NOT NULL CHECK(target_kind IN ('text_range', 'image_region')),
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
                    is_stale INTEGER NOT NULL DEFAULT 0 CHECK(is_stale IN (0, 1)),
                    created_utc INTEGER NOT NULL
                );
                CREATE INDEX idx_annotations_project_asset ON annotations(project_id, asset_id, created_utc ASC);
                """, transaction);
        }

        if (version < 2)
        {
            Execute("""
                CREATE TABLE IF NOT EXISTS memories (
                    id TEXT PRIMARY KEY NOT NULL,
                    scope TEXT NOT NULL CHECK(scope IN ('project', 'personal')),
                    project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                    fact_text TEXT NOT NULL,
                    source_kind TEXT NOT NULL CHECK(source_kind IN ('turn', 'asset', 'annotation', 'note')),
                    source_id TEXT NOT NULL,
                    source_label TEXT NOT NULL DEFAULT '',
                    is_pinned INTEGER NOT NULL DEFAULT 1 CHECK(is_pinned IN (0, 1)),
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL,
                    CHECK((scope = 'project' AND project_id IS NOT NULL) OR (scope = 'personal' AND project_id IS NULL))
                );
                CREATE INDEX IF NOT EXISTS idx_memories_scope_project ON memories(scope, project_id, updated_utc DESC);

                CREATE VIRTUAL TABLE IF NOT EXISTS workspace_fts USING fts5(
                    project_id UNINDEXED,
                    asset_id UNINDEXED,
                    doc_key UNINDEXED,
                    title,
                    content,
                    tokenize = 'unicode61'
                );

                CREATE VIRTUAL TABLE IF NOT EXISTS memory_fts USING fts5(
                    memory_id UNINDEXED,
                    scope UNINDEXED,
                    project_id UNINDEXED,
                    fact_text,
                    source_label,
                    tokenize = 'unicode61'
                );

                DELETE FROM memory_fts;
                INSERT INTO memory_fts(memory_id, scope, project_id, fact_text, source_label)
                SELECT id, scope, COALESCE(project_id, ''), fact_text, source_label FROM memories;

                PRAGMA user_version = 2;
                """, transaction);
        }

        Execute("""
            CREATE TABLE IF NOT EXISTS library_trial_events (
                id TEXT PRIMARY KEY NOT NULL,
                event_kind TEXT NOT NULL,
                project_id TEXT,
                project_name TEXT NOT NULL DEFAULT '',
                file_name TEXT NOT NULL DEFAULT '',
                link_mode_label TEXT NOT NULL DEFAULT '',
                behavior_summary TEXT NOT NULL,
                created_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_library_trial_events_created ON library_trial_events(created_utc DESC);

            CREATE TABLE IF NOT EXISTS workspace_fts_meta (
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                doc_key TEXT NOT NULL,
                fts_rowid INTEGER NOT NULL,
                byte_length INTEGER NOT NULL,
                last_write_utc_ticks INTEGER NOT NULL,
                PRIMARY KEY (project_id, doc_key)
            );
            CREATE INDEX IF NOT EXISTS idx_workspace_fts_meta_project ON workspace_fts_meta(project_id);
            """, transaction);

        if (version < 3)
        {
            InitializeWorkSchema(transaction);
        }

        EnsureAgenticWorkSchema(transaction);
        EnsureArtifactSchema(transaction);
        EnsureConnectorSchema(transaction);
        EnsureM8AutomationSchema(transaction);

        transaction.Commit();
    }

    private void CreatePreMigrationBackup(string databasePath, long fromVersion)
    {
        string backupPath = string.Create(CultureInfo.InvariantCulture, $"{databasePath}.bak-v{fromVersion}");
        if (File.Exists(backupPath))
            File.Delete(backupPath);
        if (File.Exists(backupPath + "-wal"))
            File.Delete(backupPath + "-wal");
        if (File.Exists(backupPath + "-shm"))
            File.Delete(backupPath + "-shm");

        Execute("PRAGMA wal_checkpoint(TRUNCATE);", null);
        using var backupConnection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Pooling = false
        }.ToString());
        backupConnection.Open();
        _connection.BackupDatabase(backupConnection);
    }

    // ==================== F4: Projects & Thread Scoping ====================

    public WorkspaceProject CreateProject(
        string name,
        string? rootPath = null,
        string? instructions = null,
        string? id = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new WorkspaceValidationException("project_name_required", "Project name is required.");
        }

        string trimmedName = name.Trim();
        string projectId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id.Trim();
        string? normalizedRoot = NormalizeOptionalRootPath(rootPath, autoCreate: true);
        string normalizedInstructions = instructions ?? "";
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (GetProjectInternal(projectId, transaction) is not null)
            {
                throw new WorkspaceValidationException(
                    "project_already_exists",
                    $"A project with ID '{projectId}' already exists.");
            }

            Execute("""
                INSERT INTO projects (id, name, root_path, instructions, created_utc, updated_utc)
                VALUES ($id, $name, $rootPath, $instructions, $created, $updated);
                """, transaction,
                ("$id", projectId),
                ("$name", trimmedName),
                ("$rootPath", (object?)normalizedRoot ?? DBNull.Value),
                ("$instructions", normalizedInstructions),
                ("$created", now),
                ("$updated", now));

            SetSettingInternal(ActiveProjectSettingKey, projectId, transaction);
            transaction.Commit();

            return new WorkspaceProject(projectId, trimmedName, normalizedRoot, normalizedInstructions, now, now);
        }
    }

    public WorkspaceProject UpdateProject(
        string projectId,
        string? name = null,
        string? rootPath = null,
        string? instructions = null,
        bool clearRootPath = false)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        }

        if (name is not null && string.IsNullOrWhiteSpace(name))
        {
            throw new WorkspaceValidationException("project_name_required", "Project name must not be empty.");
        }

        string trimmedId = projectId.Trim();
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var existing = GetProjectInternal(trimmedId, transaction)
                ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedId}' was not found.");

            string updatedName = name is not null ? name.Trim() : existing.Name;
            string? updatedRoot = clearRootPath
                ? null
                : rootPath is not null
                    ? NormalizeOptionalRootPath(rootPath, autoCreate: true)
                    : existing.RootPath;
            string updatedInstructions = instructions ?? existing.Instructions;
            long now = NowUtcMs();

            Execute("""
                UPDATE projects
                SET name = $name,
                    root_path = $rootPath,
                    instructions = $instructions,
                    updated_utc = $updated
                WHERE id = $id;
                """, transaction,
                ("$id", trimmedId),
                ("$name", updatedName),
                ("$rootPath", (object?)updatedRoot ?? DBNull.Value),
                ("$instructions", updatedInstructions),
                ("$updated", now));

            transaction.Commit();
            return new WorkspaceProject(trimmedId, updatedName, updatedRoot, updatedInstructions, existing.CreatedUtc, now);
        }
    }

    public WorkspaceProject? GetProject(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return null;

        lock (_gate)
        {
            return GetProjectInternal(projectId.Trim(), null);
        }
    }

    public static bool IsGeneralWorkProject(string? projectId) =>
        !string.IsNullOrWhiteSpace(projectId) &&
        string.Equals(projectId.Trim(), GeneralWorkProjectId, StringComparison.Ordinal);

    public WorkspaceProject EnsureGeneralWorkScopeProject()
    {
        lock (_gate)
        {
            if (GetProjectInternal(GeneralWorkProjectId, null) is { } existing)
                return existing;

            long now = NowUtcMs();
            Execute("""
                INSERT OR IGNORE INTO projects (id, name, root_path, instructions, created_utc, updated_utc)
                VALUES ($id, 'General Work', NULL, '', $created, $updated);
                """, null,
                ("$id", GeneralWorkProjectId),
                ("$created", now),
                ("$updated", now));

            return GetProjectInternal(GeneralWorkProjectId, null)
                ?? new WorkspaceProject(GeneralWorkProjectId, "General Work", null, "", now, now);
        }
    }

    public IReadOnlyList<WorkspaceProject> ListProjects()
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, name, root_path, instructions, created_utc, updated_utc
                FROM projects
                WHERE id != '__kittex_general_work__'
                ORDER BY created_utc ASC, rowid ASC;
                """, null);
            using var reader = cmd.ExecuteReader();
            var list = new List<WorkspaceProject>();
            while (reader.Read())
            {
                list.Add(ReadProject(reader));
            }

            return list;
        }
    }

    public string? GetActiveProjectId()
    {
        lock (_gate)
        {
            return GetSettingInternal(ActiveProjectSettingKey, null);
        }
    }

    public WorkspaceProject? GetActiveProject()
    {
        lock (_gate)
        {
            string? activeId = GetSettingInternal(ActiveProjectSettingKey, null);
            return string.IsNullOrWhiteSpace(activeId) ? null : GetProjectInternal(activeId, null);
        }
    }

    public (WorkspaceProject Project, IReadOnlyList<string> ThreadIds) SwitchProject(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        }

        string trimmedId = projectId.Trim();
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var project = GetProjectInternal(trimmedId, transaction)
                ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedId}' was not found.");

            SetSettingInternal(ActiveProjectSettingKey, trimmedId, transaction);
            var threadIds = ListProjectThreadIdsInternal(trimmedId, transaction);
            transaction.Commit();
            return (project, threadIds);
        }
    }

    public bool DeleteProject(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return false;

        string trimmedId = projectId.Trim();
        List<string> workTempFilesToDelete;
        int deleted;

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            workTempFilesToDelete = CollectAndCleanProjectWorkStateInternal(trimmedId, transaction);
            Execute("DELETE FROM workspace_fts_meta WHERE project_id = $pid;", transaction, ("$pid", trimmedId));
            Execute("DELETE FROM workspace_fts WHERE project_id = $pid;", transaction, ("$pid", trimmedId));
            Execute("DELETE FROM memory_fts WHERE project_id = $pid;", transaction, ("$pid", trimmedId));
            deleted = Execute("DELETE FROM projects WHERE id = $pid;", transaction, ("$pid", trimmedId));

            if (deleted > 0 && string.Equals(GetSettingInternal(ActiveProjectSettingKey, transaction), trimmedId, StringComparison.Ordinal))
            {
                Execute("DELETE FROM workspace_settings WHERE key = $key;", transaction, ("$key", ActiveProjectSettingKey));
            }

            transaction.Commit();
        }

        if (deleted > 0)
        {
            DeleteCollectedWorkTempFilesBestEffort(workTempFilesToDelete);
        }

        return deleted > 0;
    }

    public ProjectThreadBinding BindThread(
        string threadId,
        string? projectId,
        bool isPrivate = false,
        string? draft = null,
        string? title = null)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");
        }

        string trimmedThreadId = threadId.Trim();
        string? normalizedProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (normalizedProjectId is not null && GetProjectInternal(normalizedProjectId, transaction) is null)
            {
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{normalizedProjectId}' was not found.");
            }

            var existing = GetThreadBindingInternal(trimmedThreadId, transaction);
            string effectiveDraft = draft ?? existing?.Draft ?? "";
            string effectiveTitle = title ?? existing?.Title ?? ChatStore.DefaultTitle;

            Execute("""
                INSERT INTO project_threads (thread_id, project_id, is_private, draft, title, updated_utc)
                VALUES ($tid, $pid, $priv, $draft, $title, $updated)
                ON CONFLICT(thread_id) DO UPDATE SET
                    project_id = excluded.project_id,
                    is_private = excluded.is_private,
                    draft = excluded.draft,
                    title = excluded.title,
                    updated_utc = excluded.updated_utc;
                """, transaction,
                ("$tid", trimmedThreadId),
                ("$pid", (object?)normalizedProjectId ?? DBNull.Value),
                ("$priv", isPrivate ? 1 : 0),
                ("$draft", effectiveDraft),
                ("$title", effectiveTitle),
                ("$updated", now));

            transaction.Commit();
            return new ProjectThreadBinding(trimmedThreadId, normalizedProjectId, isPrivate, effectiveDraft, effectiveTitle, now);
        }
    }

    public ProjectThreadBinding UpdateThreadDraft(string threadId, string draft)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");

        string trimmedThreadId = threadId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var existing = GetThreadBindingInternal(trimmedThreadId, transaction)
                ?? throw new WorkspaceNotFoundException("thread_not_found", $"Thread '{trimmedThreadId}' was not found.");

            string normalizedDraft = draft ?? "";
            Execute("""
                UPDATE project_threads SET draft = $draft, updated_utc = $updated WHERE thread_id = $tid;
                """, transaction,
                ("$tid", trimmedThreadId),
                ("$draft", normalizedDraft),
                ("$updated", now));

            transaction.Commit();
            return existing with { Draft = normalizedDraft, UpdatedUtc = now };
        }
    }

    public ProjectThreadBinding? GetThreadBinding(string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            return null;

        lock (_gate)
        {
            return GetThreadBindingInternal(threadId.Trim(), null);
        }
    }

    public IReadOnlyList<string> ListProjectThreadIds(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmedId = projectId.Trim();
        lock (_gate)
        {
            if (GetProjectInternal(trimmedId, null) is null)
            {
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedId}' was not found.");
            }

            return ListProjectThreadIdsInternal(trimmedId, null);
        }
    }

    public IReadOnlyList<ProjectThreadBinding> ListProjectThreads(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmedId = projectId.Trim();
        lock (_gate)
        {
            if (GetProjectInternal(trimmedId, null) is null)
            {
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedId}' was not found.");
            }

            using var cmd = Command("""
                SELECT thread_id, project_id, is_private, draft, title, updated_utc
                FROM project_threads
                WHERE project_id = $pid
                ORDER BY updated_utc DESC, rowid DESC;
                """, null, ("$pid", trimmedId));
            using var reader = cmd.ExecuteReader();
            var result = new List<ProjectThreadBinding>();
            while (reader.Read())
            {
                result.Add(ReadThreadBinding(reader));
            }

            return result;
        }
    }

    // ==================== F6 & F7: Copies, External Links, Library & Revisions ====================

    public WorkspaceAsset ImportAsset(
        string projectId,
        string mode,
        string? sourcePath = null,
        string? libraryItemId = null) =>
        ImportAsset(projectId, WorkspaceFormatters.ParseLinkKind(mode), sourcePath, libraryItemId);

    public WorkspaceAsset ImportAsset(
        string projectId,
        AssetLinkKind linkKind,
        string? sourcePath = null,
        string? libraryItemId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
        {
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        }

        string trimmedProjectId = projectId.Trim();
        string displayLabel = WorkspaceFormatters.GetDisplayLabel(linkKind);

        // Case 1: Attach an existing shared LibraryItem by libraryItemId with zero byte duplication
        if (linkKind == AssetLinkKind.LibraryReference && !string.IsNullOrWhiteSpace(libraryItemId))
        {
            string trimmedLibId = libraryItemId.Trim();
            lock (_gate)
            {
                using var transaction = BeginTransaction();
                var projectRecord = GetProjectInternal(trimmedProjectId, transaction)
                    ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");

                var libItem = GetLibraryItemByIdInternal(trimmedLibId, transaction)
                    ?? throw new WorkspaceNotFoundException("library_item_not_found", $"Library item '{trimmedLibId}' was not found.");

                if (!File.Exists(libItem.BlobPath))
                {
                    throw new WorkspaceNotFoundException("file_not_found", $"Library blob '{libItem.BlobPath}' is missing.");
                }

                // If this project already references this exact shared library item, return the existing asset cleanly without duplicating rows
                using (var dupCmd = Command("""
                    SELECT id, project_id, link_kind, display_label, file_name, media_type, byte_length,
                           current_sha256, current_revision_number, current_revision_id, resolved_path,
                           library_item_id, health_status, updated_utc
                    FROM assets
                    WHERE project_id = $pid AND library_item_id = $libId
                    LIMIT 1;
                    """, transaction, ("$pid", trimmedProjectId), ("$libId", libItem.Id)))
                using (var dupReader = dupCmd.ExecuteReader())
                {
                    if (dupReader.Read())
                    {
                        var existingShared = ReadAsset(dupReader);
                        transaction.Commit();
                        return existingShared;
                    }
                }

                string assetId = Guid.NewGuid().ToString("N");
                string revisionId = Guid.NewGuid().ToString("N");
                long now = NowUtcMs();

                var asset = new WorkspaceAsset(
                    Id: assetId,
                    ProjectId: trimmedProjectId,
                    LinkKind: AssetLinkKind.LibraryReference,
                    DisplayLabel: displayLabel,
                    FileName: libItem.FileName,
                    MediaType: libItem.MediaType,
                    ByteLength: libItem.ByteLength,
                    CurrentSha256: libItem.Sha256,
                    CurrentRevisionNumber: 1,
                    CurrentRevisionId: revisionId,
                    ResolvedPath: libItem.BlobPath,
                    LibraryItemId: libItem.Id,
                    HealthStatus: AssetHealthStatus.Ok,
                    UpdatedUtc: now);

                InsertAssetAndInitialRevisionInternal(asset, transaction);
                TrySaveRevisionBlobFromFileInternal(libItem.BlobPath, libItem.Sha256, libItem.ByteLength, transaction);
                IndexSingleAssetInTransaction(asset, transaction);
                int sharedProjectCount = CountDistinctProjectsForLibraryItemInternal(libItem.Id, transaction);
                RecordTrialEventInternal(
                    eventKind: sharedProjectCount >= 2 ? "library_shared_across_projects" : "library_attached",
                    projectId: projectRecord.Id,
                    projectName: projectRecord.Name,
                    fileName: libItem.FileName,
                    linkModeLabel: displayLabel,
                    behaviorSummary: sharedProjectCount >= 2
                        ? $"Shared original referenced across {sharedProjectCount} projects with 0 duplicate bytes (sha256 {libItem.Sha256[..12]}…)."
                        : $"Attached reusable library original to {projectRecord.Name}.",
                    createdUtc: now,
                    transaction: transaction);
                transaction.Commit();
                return asset;
            }
        }

        // Case 2: Import from sourcePath (ProjectCopy, ExternalLink, or LibraryReference)
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new WorkspaceValidationException("invalid_argument", "Source file path is required.");
        }

        string fullSourcePath;
        try
        {
            fullSourcePath = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(StripSurroundingQuotes(sourcePath)));
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid source path '{sourcePath}'.", ex);
        }

        if (ScopedFileExplorer.ContainsTrashDirectorySegment(fullSourcePath))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot import or link internal workspace trash ('.kittex-trash') entries.");
        }

        if (Directory.Exists(fullSourcePath))
        {
            throw new WorkspaceValidationException("invalid_argument", $"Source path '{fullSourcePath}' is a directory, not a file.");
        }

        if (!File.Exists(fullSourcePath))
        {
            throw new WorkspaceNotFoundException("file_not_found", $"Source file '{fullSourcePath}' does not exist.");
        }

        string fileName = Path.GetFileName(fullSourcePath);
        var (sha256, byteLength, headerSample) = ComputeFileSha256AndHeader(fullSourcePath);
        string mediaType = ChatAttachmentValidator.TryGetOfficeOpenXmlMediaType(fileName)
            ?? WorkspaceFormatters.GuessMediaType(fileName, headerSample);

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var projectRecord = GetProjectInternal(trimmedProjectId, transaction)
                ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");

            string assetId = Guid.NewGuid().ToString("N");
            string revisionId = Guid.NewGuid().ToString("N");
            long now = NowUtcMs();
            string resolvedPath;
            string? resolvedLibraryId = null;

            switch (linkKind)
            {
                case AssetLinkKind.ProjectCopy:
                {
                    string copiesDir = Path.Combine(_projectsDirectory, trimmedProjectId, "copies");
                    Directory.CreateDirectory(copiesDir);
                    string safeName = ScopedFileExplorer.SanitizeFileNameSegment(fileName);
                    resolvedPath = Path.Combine(copiesDir, $"{assetId}_{safeName}");
                    CopyFileAtomically(fullSourcePath, resolvedPath);
                    break;
                }

                case AssetLinkKind.ExternalLink:
                {
                    resolvedPath = fullSourcePath;
                    break;
                }

                case AssetLinkKind.LibraryReference:
                {
                    Directory.CreateDirectory(_libraryDirectory);
                    string blobPath = Path.Combine(_libraryDirectory, sha256);
                    if (!File.Exists(blobPath))
                    {
                        CopyFileAtomically(fullSourcePath, blobPath);
                    }

                    var existingLib = GetLibraryItemBySha256Internal(sha256, transaction);
                    if (existingLib is not null)
                    {
                        resolvedLibraryId = existingLib.Id;
                        resolvedPath = existingLib.BlobPath;
                        if (!File.Exists(resolvedPath))
                        {
                            CopyFileAtomically(fullSourcePath, resolvedPath);
                        }
                    }
                    else
                    {
                        string newLibId = Guid.NewGuid().ToString("N");
                        Execute("""
                            INSERT INTO library_items (id, file_name, media_type, byte_length, sha256, blob_path, created_utc)
                            VALUES ($id, $fileName, $mediaType, $byteLength, $sha256, $blobPath, $created);
                            """, transaction,
                            ("$id", newLibId),
                            ("$fileName", fileName),
                            ("$mediaType", mediaType),
                            ("$byteLength", byteLength),
                            ("$sha256", sha256),
                            ("$blobPath", blobPath),
                            ("$created", now));

                        resolvedLibraryId = newLibId;
                        resolvedPath = blobPath;
                    }

                    break;
                }

                default:
                    throw new ArgumentOutOfRangeException(nameof(linkKind));
            }

            var createdAsset = new WorkspaceAsset(
                Id: assetId,
                ProjectId: trimmedProjectId,
                LinkKind: linkKind,
                DisplayLabel: displayLabel,
                FileName: fileName,
                MediaType: mediaType,
                ByteLength: byteLength,
                CurrentSha256: sha256,
                CurrentRevisionNumber: 1,
                CurrentRevisionId: revisionId,
                ResolvedPath: resolvedPath,
                LibraryItemId: resolvedLibraryId,
                HealthStatus: AssetHealthStatus.Ok,
                UpdatedUtc: now);

            InsertAssetAndInitialRevisionInternal(createdAsset, transaction);
            TrySaveRevisionBlobFromFileInternal(resolvedPath, sha256, byteLength, transaction);
            IndexSingleAssetInTransaction(createdAsset, transaction);

            string trialEventKind = linkKind switch
            {
                AssetLinkKind.ProjectCopy => "project_copy_imported",
                AssetLinkKind.ExternalLink => "external_link_created",
                _ => "library_original_imported"
            };
            int sharedCount = resolvedLibraryId is not null
                ? CountDistinctProjectsForLibraryItemInternal(resolvedLibraryId, transaction)
                : 0;
            string trialSummary = linkKind switch
            {
                AssetLinkKind.ProjectCopy =>
                    $"Created isolated project copy ({byteLength:N0} bytes) in {projectRecord.Name}; external edits will not mutate this copy.",
                AssetLinkKind.ExternalLink =>
                    $"Linked external file in place ({fullSourcePath}); tracks external edits and detects moves.",
                _ when sharedCount >= 2 =>
                    $"Deduplicated into shared library and referenced across {sharedCount} projects with 0 extra bytes.",
                _ =>
                    $"Stored content-addressed original in shared library (sha256 {sha256[..12]}…)."
            };
            RecordTrialEventInternal(
                trialEventKind,
                projectRecord.Id,
                projectRecord.Name,
                fileName,
                displayLabel,
                trialSummary,
                now,
                transaction);

            transaction.Commit();
            return createdAsset;
        }
    }

    public WorkspaceAsset? GetAsset(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            return null;

        lock (_gate)
        {
            return GetAssetInternal(assetId.Trim(), null);
        }
    }

    public IReadOnlyList<WorkspaceAsset> ListAssets(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmedId = projectId.Trim();
        lock (_gate)
        {
            if (GetProjectInternal(trimmedId, null) is null)
            {
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedId}' was not found.");
            }

            using var cmd = Command("""
                SELECT id, project_id, link_kind, display_label, file_name, media_type, byte_length,
                       current_sha256, current_revision_number, current_revision_id, resolved_path,
                       library_item_id, health_status, updated_utc
                FROM assets
                WHERE project_id = $pid
                ORDER BY rowid ASC;
                """, null, ("$pid", trimmedId));
            using var reader = cmd.ExecuteReader();
            var assets = new List<WorkspaceAsset>();
            while (reader.Read())
            {
                assets.Add(ReadAsset(reader));
            }

            return assets;
        }
    }

    public LibraryItem? GetLibraryItem(string libraryItemId)
    {
        if (string.IsNullOrWhiteSpace(libraryItemId))
            return null;

        lock (_gate)
        {
            return GetLibraryItemByIdInternal(libraryItemId.Trim(), null);
        }
    }

    public IReadOnlyList<LibraryItem> ListLibraryItems()
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, file_name, media_type, byte_length, sha256, blob_path, created_utc
                FROM library_items
                ORDER BY created_utc ASC, rowid ASC;
                """, null);
            using var reader = cmd.ExecuteReader();
            var list = new List<LibraryItem>();
            while (reader.Read())
            {
                list.Add(ReadLibraryItem(reader));
            }

            return list;
        }
    }

    public IReadOnlyList<FileRevision> GetAssetRevisions(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            throw new WorkspaceValidationException("invalid_argument", "Asset ID is required.");

        string trimmedAssetId = assetId.Trim();
        lock (_gate)
        {
            if (GetAssetInternal(trimmedAssetId, null) is null)
            {
                throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{trimmedAssetId}' was not found.");
            }

            return GetAssetRevisionsInternal(trimmedAssetId, null);
        }
    }

    public WorkspaceAsset RefreshAssetStatus(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            throw new WorkspaceValidationException("invalid_argument", "Asset ID is required.");

        string trimmedAssetId = assetId.Trim();
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var existing = GetAssetInternal(trimmedAssetId, transaction)
                ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{trimmedAssetId}' was not found.");

            var updated = RefreshAssetInternal(existing, transaction);
            if (updated.HealthStatus != existing.HealthStatus ||
                updated.CurrentRevisionNumber != existing.CurrentRevisionNumber)
            {
                var proj = GetProjectInternal(updated.ProjectId, transaction);
                string projName = proj?.Name ?? updated.ProjectId;
                string summary = updated.HealthStatus == AssetHealthStatus.MissingExternal
                    ? $"Detected moved or missing external file ({existing.ResolvedPath}); ready to relink."
                    : $"Detected external edit and advanced to v{updated.CurrentRevisionNumber} (prior annotations flagged stale).";
                RecordTrialEventInternal(
                    updated.HealthStatus == AssetHealthStatus.MissingExternal ? "external_link_missing" : "external_link_revised",
                    updated.ProjectId,
                    projName,
                    updated.FileName,
                    updated.DisplayLabel,
                    summary,
                    NowUtcMs(),
                    transaction);
            }
            transaction.Commit();
            return updated;
        }
    }

    public IReadOnlyList<string> FindRelinkCandidates(
        string assetId,
        string searchDirectory,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(assetId))
            throw new WorkspaceValidationException("invalid_argument", "Asset ID is required.");
        if (string.IsNullOrWhiteSpace(searchDirectory))
            throw new WorkspaceValidationException("invalid_argument", "Search directory is required.");

        WorkspaceAsset asset;
        lock (_gate)
        {
            asset = GetAssetInternal(assetId.Trim(), null)
                ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{assetId}' was not found.");
            if (asset.LinkKind != AssetLinkKind.ExternalLink)
            {
                throw new WorkspaceValidationException(
                    "invalid_asset_kind",
                    "Only external linked assets can be relinked.");
            }
        }

        string canonicalSearchRoot;
        try
        {
            canonicalSearchRoot = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(StripSurroundingQuotes(searchDirectory)));
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid search directory '{searchDirectory}'.", ex);
        }

        if (ScopedFileExplorer.ContainsTrashDirectorySegment(canonicalSearchRoot))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot scan internal workspace trash ('.kittex-trash') for relink candidates.");
        }

        if (!Directory.Exists(canonicalSearchRoot))
        {
            throw new WorkspaceNotFoundException(
                "directory_not_found",
                $"Search directory '{canonicalSearchRoot}' does not exist.");
        }

        var candidates = new List<string>();
        var pendingDirs = new Stack<DirectoryInfo>();
        pendingDirs.Push(new DirectoryInfo(canonicalSearchRoot));

        while (pendingDirs.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = pendingDirs.Pop();

            IEnumerable<FileSystemInfo> children;
            try
            {
                children = dir.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly);
            }
            catch (Exception)
            {
                continue;
            }

            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.Equals(child.Name, ScopedFileExplorer.TrashDirectoryName, StringComparison.OrdinalIgnoreCase))
                    continue;

                FileAttributes attrs;
                try
                {
                    attrs = child.Attributes;
                }
                catch (Exception)
                {
                    continue;
                }

                // Skip symlinks and NTFS directory junctions to prevent loops or out-of-tree scans
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    continue;

                if ((attrs & FileAttributes.Directory) != 0 && child is DirectoryInfo subDir)
                {
                    pendingDirs.Push(subDir);
                    continue;
                }

                if (child is FileInfo fi)
                {
                    try
                    {
                        if (fi.Length != asset.ByteLength)
                            continue;

                        var (fileSha, _, _) = ComputeFileSha256AndHeader(fi.FullName);
                        if (string.Equals(fileSha, asset.CurrentSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            candidates.Add(ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(fi.FullName)));
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        candidates.Sort(StringComparer.OrdinalIgnoreCase);
        return candidates;
    }

    public WorkspaceAsset RelinkExternalAsset(string assetId, string newPath)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            throw new WorkspaceValidationException("invalid_argument", "Asset ID is required.");
        if (string.IsNullOrWhiteSpace(newPath))
            throw new WorkspaceValidationException("invalid_argument", "New file path is required.");

        string trimmedAssetId = assetId.Trim();
        lock (_gate)
        {
            var precheck = GetAssetInternal(trimmedAssetId, null)
                ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{trimmedAssetId}' was not found.");
            if (precheck.LinkKind != AssetLinkKind.ExternalLink)
            {
                throw new WorkspaceValidationException(
                    "invalid_asset_kind",
                    "Only external linked assets can be relinked.");
            }
        }

        string fullNewPath;
        try
        {
            fullNewPath = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(StripSurroundingQuotes(newPath)));
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid target file path '{newPath}'.", ex);
        }

        if (ScopedFileExplorer.ContainsTrashDirectorySegment(fullNewPath))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot relink external asset to internal workspace trash ('.kittex-trash') entries.");
        }

        if (Directory.Exists(fullNewPath) || !File.Exists(fullNewPath))
        {
            throw new WorkspaceNotFoundException("file_not_found", $"Target file '{fullNewPath}' does not exist.");
        }

        var (newSha256, newLength, headerSample) = ComputeFileSha256AndHeader(fullNewPath);
        string newFileName = Path.GetFileName(fullNewPath);
        string newMediaType = WorkspaceFormatters.GuessMediaType(newFileName, headerSample);

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var existing = GetAssetInternal(trimmedAssetId, transaction)
                ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{trimmedAssetId}' was not found.");
            if (existing.LinkKind != AssetLinkKind.ExternalLink)
            {
                throw new WorkspaceValidationException(
                    "invalid_asset_kind",
                    "Only external linked assets can be relinked.");
            }

            long now = NowUtcMs();
            if (string.Equals(newSha256, existing.CurrentSha256, StringComparison.OrdinalIgnoreCase))
            {
                Execute("""
                    UPDATE assets
                    SET file_name = $fileName,
                        media_type = $mediaType,
                        byte_length = $byteLength,
                        resolved_path = $resolvedPath,
                        health_status = 'ok',
                        updated_utc = $updated
                    WHERE id = $id;
                    """, transaction,
                    ("$id", existing.Id),
                    ("$fileName", newFileName),
                    ("$mediaType", newMediaType),
                    ("$byteLength", newLength),
                    ("$resolvedPath", fullNewPath),
                    ("$updated", now));

                SyncAnnotationStalenessInternal(existing.Id, existing.CurrentRevisionId, existing.CurrentSha256, transaction);

                var restored = existing with
                {
                    FileName = newFileName,
                    MediaType = newMediaType,
                    ByteLength = newLength,
                    ResolvedPath = fullNewPath,
                    HealthStatus = AssetHealthStatus.Ok,
                    UpdatedUtc = now
                };

                IndexSingleAssetInTransaction(restored, transaction);
                var projOk = GetProjectInternal(restored.ProjectId, transaction);
                RecordTrialEventInternal(
                    "external_link_relinked",
                    restored.ProjectId,
                    projOk?.Name ?? restored.ProjectId,
                    restored.FileName,
                    restored.DisplayLabel,
                    $"Relinked moved external file to {fullNewPath} with matching SHA-256 (revision v{restored.CurrentRevisionNumber} preserved).",
                    now,
                    transaction);
                transaction.Commit();
                return restored;
            }

            // Relinked file has modified content: advance revision and flag prior annotations stale
            int nextRevNum = existing.CurrentRevisionNumber + 1;
            string nextRevId = Guid.NewGuid().ToString("N");

            Execute("""
                INSERT INTO file_revisions (id, asset_id, revision_number, sha256, byte_length, recorded_path, created_utc)
                VALUES ($id, $assetId, $revNum, $sha256, $byteLength, $recordedPath, $created);
                """, transaction,
                ("$id", nextRevId),
                ("$assetId", existing.Id),
                ("$revNum", nextRevNum),
                ("$sha256", newSha256),
                ("$byteLength", newLength),
                ("$recordedPath", fullNewPath),
                ("$created", now));

            Execute("""
                UPDATE assets
                SET file_name = $fileName,
                    media_type = $mediaType,
                    byte_length = $byteLength,
                    current_sha256 = $sha256,
                    current_revision_number = $revNum,
                    current_revision_id = $revId,
                    resolved_path = $resolvedPath,
                    health_status = 'modified_revision',
                    updated_utc = $updated
                WHERE id = $id;
                """, transaction,
                ("$id", existing.Id),
                ("$fileName", newFileName),
                ("$mediaType", newMediaType),
                ("$byteLength", newLength),
                ("$sha256", newSha256),
                ("$revNum", nextRevNum),
                ("$revId", nextRevId),
                ("$resolvedPath", fullNewPath),
                ("$updated", now));

            SyncAnnotationStalenessInternal(existing.Id, nextRevId, newSha256, transaction);

            var modified = existing with
            {
                FileName = newFileName,
                MediaType = newMediaType,
                ByteLength = newLength,
                CurrentSha256 = newSha256,
                CurrentRevisionNumber = nextRevNum,
                CurrentRevisionId = nextRevId,
                ResolvedPath = fullNewPath,
                HealthStatus = AssetHealthStatus.ModifiedRevision,
                UpdatedUtc = now
            };

            IndexSingleAssetInTransaction(modified, transaction);
            var projMod = GetProjectInternal(modified.ProjectId, transaction);
            RecordTrialEventInternal(
                "external_link_relinked_revised",
                modified.ProjectId,
                projMod?.Name ?? modified.ProjectId,
                modified.FileName,
                modified.DisplayLabel,
                $"Relinked external file to {fullNewPath} with updated content (advanced to v{modified.CurrentRevisionNumber}; prior annotations flagged stale).",
                now,
                transaction);
            transaction.Commit();
            return modified;
        }
    }

    public bool RemoveAsset(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId))
            return false;

        string trimmedId = assetId.Trim();
        WorkspaceAsset? existing;
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            existing = GetAssetInternal(trimmedId, transaction);
            if (existing is null)
            {
                transaction.Commit();
                return false;
            }

            var proj = GetProjectInternal(existing.ProjectId, transaction);
            Execute(
                "DELETE FROM workspace_fts WHERE project_id = $pid AND doc_key = $docKey;",
                transaction,
                ("$pid", existing.ProjectId),
                ("$docKey", $"asset:{existing.Id}"));
            Execute("DELETE FROM assets WHERE id = $id;", transaction, ("$id", existing.Id));

            string detachDetail = existing.LinkKind switch
            {
                AssetLinkKind.ProjectCopy => "Removed isolated project copy from project.",
                AssetLinkKind.ExternalLink => "Detached external link without modifying external file on disk.",
                _ => "Detached shared library reference while preserving shared library original."
            };
            RecordTrialEventInternal(
                "asset_removed",
                existing.ProjectId,
                proj?.Name ?? existing.ProjectId,
                existing.FileName,
                existing.DisplayLabel,
                detachDetail,
                NowUtcMs(),
                transaction);
            transaction.Commit();
        }

        if (existing.LinkKind == AssetLinkKind.ProjectCopy)
        {
            try
            {
                string fullResolved = Path.GetFullPath(existing.ResolvedPath);
                string projectsPrefix = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(_projectsDirectory)) + Path.DirectorySeparatorChar;
                if (fullResolved.StartsWith(projectsPrefix, StringComparison.OrdinalIgnoreCase) && File.Exists(fullResolved))
                    File.Delete(fullResolved);
            }
            catch (Exception)
            {
            }
        }

        return true;
    }

    public LibraryTrialEvent RecordLibraryTrialObservation(string? projectId, string observationNote)
    {
        if (string.IsNullOrWhiteSpace(observationNote))
            throw new WorkspaceValidationException("invalid_argument", "Observation note is required.");

        string trimmedNote = observationNote.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            WorkspaceProject? proj = !string.IsNullOrWhiteSpace(projectId)
                ? GetProjectInternal(projectId.Trim(), transaction)
                : null;
            string projName = proj?.Name ?? "(Cross-project)";
            var created = RecordTrialEventInternal(
                "user_observation",
                proj?.Id,
                projName,
                fileName: "",
                linkModeLabel: "User note",
                behaviorSummary: trimmedNote,
                createdUtc: now,
                transaction: transaction);
            transaction.Commit();
            return created;
        }
    }

    public LibrarySharingOverview GetLibrarySharingOverview(int maxEvents = 80)
    {
        lock (_gate)
        {
            var projects = ListProjectsInternal(null);
            var projectNameMap = projects.ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
            var libItems = ListLibraryItemsInternal(null);

            int copyCount = 0;
            int externalLinkCount = 0;
            int missingExternalCount = 0;
            var libProjectRefs = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            string managedCopiesPrefix = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(_projectsDirectory)) + Path.DirectorySeparatorChar;

            using (var assetCmd = Command("""
                SELECT project_id, link_kind, library_item_id, health_status, resolved_path
                FROM assets
                ORDER BY rowid ASC;
                """, null))
            using (var reader = assetCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    string pid = reader.GetString(0);
                    string linkKind = reader.GetString(1);
                    string? libId = reader.IsDBNull(2) ? null : reader.GetString(2);
                    string health = reader.GetString(3);
                    string resolvedPath = reader.GetString(4);

                    if (linkKind == "project_copy")
                    {
                        if (!string.IsNullOrWhiteSpace(resolvedPath) &&
                            Path.GetFullPath(resolvedPath).StartsWith(managedCopiesPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            copyCount++;
                        }
                    }
                    else if (linkKind == "external_link")
                    {
                        externalLinkCount++;
                        if (health == "missing_external")
                            missingExternalCount++;
                    }
                    else if (linkKind == "library_reference" && !string.IsNullOrWhiteSpace(libId))
                    {
                        if (!libProjectRefs.TryGetValue(libId, out var list))
                        {
                            list = [];
                            libProjectRefs[libId] = list;
                        }
                        if (!list.Contains(pid, StringComparer.Ordinal))
                            list.Add(pid);
                    }
                }
            }

            var usages = new List<LibraryItemUsage>(libItems.Count);
            int sharedAcrossMultipleCount = 0;
            long totalSavedBytes = 0;

            foreach (var item in libItems)
            {
                libProjectRefs.TryGetValue(item.Id, out var pids);
                IReadOnlyList<string> projIds = pids ?? [];
                IReadOnlyList<string> projNames = projIds
                    .Select(id => projectNameMap.GetValueOrDefault(id, id))
                    .ToArray();

                long saved = projIds.Count > 1 ? item.ByteLength * (projIds.Count - 1L) : 0L;
                if (projIds.Count > 1)
                {
                    sharedAcrossMultipleCount++;
                    totalSavedBytes += saved;
                }

                usages.Add(new LibraryItemUsage(item, projIds, projNames, saved));
            }

            var events = new List<LibraryTrialEvent>();
            using (var evCmd = Command("""
                SELECT id, event_kind, project_id, project_name, file_name, link_mode_label, behavior_summary, created_utc
                FROM library_trial_events
                ORDER BY created_utc DESC, rowid DESC
                LIMIT $limit;
                """, null, ("$limit", Math.Clamp(maxEvents, 1, 500))))
            using (var evReader = evCmd.ExecuteReader())
            {
                while (evReader.Read())
                {
                    events.Add(new LibraryTrialEvent(
                        Id: evReader.GetString(0),
                        EventKind: evReader.GetString(1),
                        ProjectId: evReader.IsDBNull(2) ? null : evReader.GetString(2),
                        ProjectName: evReader.GetString(3),
                        FileName: evReader.GetString(4),
                        LinkModeLabel: evReader.GetString(5),
                        BehaviorSummary: evReader.GetString(6),
                        CreatedUtc: evReader.GetInt64(7)));
                }
            }

            return new LibrarySharingOverview(
                TotalProjects: projects.Count,
                SharedLibraryOriginalsCount: libItems.Count,
                CrossProjectSharedOriginalsCount: sharedAcrossMultipleCount,
                TotalDeduplicatedBytesSaved: totalSavedBytes,
                ProjectCopyCount: copyCount,
                ExternalLinkCount: externalLinkCount,
                MissingExternalCount: missingExternalCount,
                LibraryUsage: usages,
                TrialEvents: events);
        }
    }

    public string ExportLibraryTrialReport(string format)
    {
        string norm = (format ?? "markdown").Trim().ToLowerInvariant();
        var overview = GetLibrarySharingOverview(maxEvents: 200);
        if (norm == "json")
        {
            return JsonSerializer.Serialize(overview, MemoryExportJsonOptions);
        }

        var sb = new StringBuilder();
        sb.AppendLine("# Kittex Cross-Project File Sharing, Link & Copy Trial Log");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Projects observed:** {overview.TotalProjects}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Shared library originals:** {overview.SharedLibraryOriginalsCount} ({overview.CrossProjectSharedOriginalsCount} shared across 2+ projects)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Deduplicated bytes saved:** {overview.TotalDeduplicatedBytesSaved:N0} B");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Isolated project copies:** {overview.ProjectCopyCount}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **External links:** {overview.ExternalLinkCount} ({overview.MissingExternalCount} awaiting relink)");
        sb.AppendLine();

        if (overview.LibraryUsage.Count > 0)
        {
            sb.AppendLine("## Shared Library Originals");
            foreach (var usage in overview.LibraryUsage)
            {
                string projectsList = usage.ProjectNames.Count == 0
                    ? "(unattached)"
                    : string.Join(", ", usage.ProjectNames);
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"- **{usage.Item.FileName}** ({usage.Item.ByteLength:N0} B, sha256 `{usage.Item.Sha256[..12]}…`) — Projects: {projectsList} · Saved {usage.SavedDuplicateBytes:N0} B");
            }
            sb.AppendLine();
        }

        sb.AppendLine("## Recorded Link, Copy & Sharing Events");
        if (overview.TrialEvents.Count == 0)
        {
            sb.AppendLine("- _(No events recorded yet)_");
        }
        else
        {
            foreach (var ev in overview.TrialEvents)
            {
                var ts = DateTimeOffset.FromUnixTimeMilliseconds(ev.CreatedUtc).ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
                string filePart = string.IsNullOrWhiteSpace(ev.FileName) ? "" : $" `{ev.FileName}` ·";
                sb.AppendLine($"- **{ts}** · [{ev.LinkModeLabel}] **{ev.ProjectName}** ·{filePart} {ev.BehaviorSummary}");
            }
        }

        return sb.ToString();
    }

    // ==================== F8: Annotations ====================

    public WorkspaceAnnotation SaveTextAnnotation(
        string projectId,
        string assetId,
        int startOffset,
        int endOffset,
        string note,
        string? selectedText = null) =>
        SaveAnnotation(
            projectId: projectId,
            assetId: assetId,
            targetKind: AnnotationTargetKind.TextRange,
            note: note,
            startOffset: startOffset,
            endOffset: endOffset,
            selectedText: selectedText,
            imageRegion: null);

    public WorkspaceAnnotation SaveImageAnnotation(
        string projectId,
        string assetId,
        NormalizedRect imageRegion,
        string note) =>
        SaveAnnotation(
            projectId: projectId,
            assetId: assetId,
            targetKind: AnnotationTargetKind.ImageRegion,
            note: note,
            startOffset: null,
            endOffset: null,
            selectedText: null,
            imageRegion: imageRegion);

    public WorkspaceAnnotation SaveAnnotation(
        string projectId,
        string assetId,
        AnnotationTargetKind targetKind,
        string note,
        int? startOffset = null,
        int? endOffset = null,
        string? selectedText = null,
        NormalizedRect? imageRegion = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        if (string.IsNullOrWhiteSpace(assetId))
            throw new WorkspaceValidationException("invalid_argument", "Asset ID is required.");

        string trimmedProjectId = projectId.Trim();
        string trimmedAssetId = assetId.Trim();
        string normalizedNote = note ?? "";

        if (targetKind == AnnotationTargetKind.TextRange)
        {
            if (startOffset is null || endOffset is null || startOffset.Value < 0 || endOffset.Value <= startOffset.Value)
            {
                throw new WorkspaceValidationException(
                    "invalid_annotation_range",
                    "Text annotation requires 0 <= startOffset < endOffset.");
            }
        }
        else if (targetKind == AnnotationTargetKind.ImageRegion)
        {
            ValidateNormalizedImageRegion(imageRegion);
        }
        else
        {
            throw new WorkspaceValidationException("invalid_argument", $"Unsupported annotation target kind '{targetKind}'.");
        }

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            _ = GetProjectInternal(trimmedProjectId, transaction)
                ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");

            var existingAsset = GetAssetInternal(trimmedAssetId, transaction);
            if (existingAsset is null || !string.Equals(existingAsset.ProjectId, trimmedProjectId, StringComparison.Ordinal))
            {
                throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{trimmedAssetId}' was not found in project '{trimmedProjectId}'.");
            }

            var currentAsset = RefreshAssetInternal(existingAsset, transaction);
            if (ScopedFileExplorer.ContainsTrashDirectorySegment(currentAsset.ResolvedPath))
            {
                throw new WorkspaceValidationException("invalid_argument", "Cannot annotate internal workspace trash entries.");
            }

            if (currentAsset.HealthStatus == AssetHealthStatus.MissingExternal || !File.Exists(currentAsset.ResolvedPath))
            {
                throw new WorkspaceNotFoundException("file_not_found", $"Asset file '{currentAsset.FileName}' is missing on disk.");
            }

            string? resolvedSelectedText = selectedText;
            if (targetKind == AnnotationTargetKind.TextRange)
            {
                if (!WorkspacePreviewLoader.TryReadFileText(currentAsset.ResolvedPath, maxBytes: 16 * 1024 * 1024, out string assetText, out _))
                {
                    throw new WorkspaceValidationException(
                        "invalid_annotation_range",
                        $"Asset '{currentAsset.FileName}' is not a readable UTF-8/UTF-16 text file.");
                }

                int start = startOffset!.Value;
                int end = endOffset!.Value;
                if (end > assetText.Length)
                {
                    throw new WorkspaceValidationException(
                        "invalid_annotation_range",
                        $"Text annotation range [{start}..{end}] exceeds document length ({assetText.Length}).");
                }

                resolvedSelectedText ??= assetText[start..end];
            }

            string annotationId = Guid.NewGuid().ToString("N");
            long now = NowUtcMs();
            string storageKind = WorkspaceFormatters.FormatAnnotationStorageKind(targetKind);

            Execute("""
                INSERT INTO annotations (
                    id, project_id, asset_id, target_kind, start_offset, end_offset, selected_text,
                    region_x, region_y, region_width, region_height, note, source_revision_id, source_sha256, is_stale, created_utc
                )
                VALUES (
                    $id, $projectId, $assetId, $targetKind, $startOffset, $endOffset, $selectedText,
                    $rx, $ry, $rw, $rh, $note, $sourceRevId, $sourceSha256, 0, $created
                );
                """, transaction,
                ("$id", annotationId),
                ("$projectId", trimmedProjectId),
                ("$assetId", trimmedAssetId),
                ("$targetKind", storageKind),
                ("$startOffset", targetKind == AnnotationTargetKind.TextRange ? startOffset!.Value : DBNull.Value),
                ("$endOffset", targetKind == AnnotationTargetKind.TextRange ? endOffset!.Value : DBNull.Value),
                ("$selectedText", targetKind == AnnotationTargetKind.TextRange && resolvedSelectedText is not null ? resolvedSelectedText : DBNull.Value),
                ("$rx", targetKind == AnnotationTargetKind.ImageRegion ? imageRegion!.X : DBNull.Value),
                ("$ry", targetKind == AnnotationTargetKind.ImageRegion ? imageRegion!.Y : DBNull.Value),
                ("$rw", targetKind == AnnotationTargetKind.ImageRegion ? imageRegion!.Width : DBNull.Value),
                ("$rh", targetKind == AnnotationTargetKind.ImageRegion ? imageRegion!.Height : DBNull.Value),
                ("$note", normalizedNote),
                ("$sourceRevId", currentAsset.CurrentRevisionId),
                ("$sourceSha256", currentAsset.CurrentSha256),
                ("$created", now));

            transaction.Commit();

            return new WorkspaceAnnotation(
                Id: annotationId,
                ProjectId: trimmedProjectId,
                AssetId: trimmedAssetId,
                TargetKind: targetKind,
                StartOffset: targetKind == AnnotationTargetKind.TextRange ? startOffset : null,
                EndOffset: targetKind == AnnotationTargetKind.TextRange ? endOffset : null,
                SelectedText: targetKind == AnnotationTargetKind.TextRange ? resolvedSelectedText : null,
                ImageRegion: targetKind == AnnotationTargetKind.ImageRegion ? imageRegion : null,
                Note: normalizedNote,
                SourceRevisionId: currentAsset.CurrentRevisionId,
                SourceSha256: currentAsset.CurrentSha256,
                IsStale: false,
                CreatedUtc: now);
        }
    }

    public IReadOnlyList<WorkspaceAnnotation> ListAnnotations(
        string projectId,
        string? assetId = null,
        bool refreshAssets = true)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmedProjectId = projectId.Trim();
        string? trimmedAssetId = string.IsNullOrWhiteSpace(assetId) ? null : assetId.Trim();

        lock (_gate)
        {
            if (GetProjectInternal(trimmedProjectId, null) is null)
            {
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");
            }

            if (refreshAssets)
            {
                using var tx = BeginTransaction();
                if (trimmedAssetId is not null)
                {
                    var targetAsset = GetAssetInternal(trimmedAssetId, tx);
                    if (targetAsset is not null && string.Equals(targetAsset.ProjectId, trimmedProjectId, StringComparison.Ordinal))
                    {
                        RefreshAssetInternal(targetAsset, tx);
                    }
                }
                else
                {
                    var projectAssets = ListAssetsInternal(trimmedProjectId, tx);
                    foreach (var asset in projectAssets)
                    {
                        RefreshAssetInternal(asset, tx);
                    }
                }

                tx.Commit();
            }

            string sql = trimmedAssetId is null
                ? """
                  SELECT a.id, a.project_id, a.asset_id, a.target_kind, a.start_offset, a.end_offset, a.selected_text,
                         a.region_x, a.region_y, a.region_width, a.region_height, a.note, a.source_revision_id,
                         a.source_sha256, a.is_stale, a.created_utc,
                         s.current_revision_id, s.current_sha256
                  FROM annotations a
                  JOIN assets s ON s.id = a.asset_id
                  WHERE a.project_id = $projectId
                  ORDER BY a.created_utc ASC, a.rowid ASC;
                  """
                : """
                  SELECT a.id, a.project_id, a.asset_id, a.target_kind, a.start_offset, a.end_offset, a.selected_text,
                         a.region_x, a.region_y, a.region_width, a.region_height, a.note, a.source_revision_id,
                         a.source_sha256, a.is_stale, a.created_utc,
                         s.current_revision_id, s.current_sha256
                  FROM annotations a
                  JOIN assets s ON s.id = a.asset_id
                  WHERE a.project_id = $projectId AND a.asset_id = $assetId
                  ORDER BY a.created_utc ASC, a.rowid ASC;
                  """;

            using var cmd = trimmedAssetId is null
                ? Command(sql, null, ("$projectId", trimmedProjectId))
                : Command(sql, null, ("$projectId", trimmedProjectId), ("$assetId", trimmedAssetId));

            using var reader = cmd.ExecuteReader();
            var list = new List<WorkspaceAnnotation>();
            while (reader.Read())
            {
                list.Add(ReadAnnotation(reader));
            }

            return list;
        }
    }

    public bool DeleteAnnotation(string annotationId)
    {
        if (string.IsNullOrWhiteSpace(annotationId))
            return false;

        lock (_gate)
        {
            return Execute("DELETE FROM annotations WHERE id = $id;", null, ("$id", annotationId.Trim())) > 0;
        }
    }

    // ==================== F9: Scoped SQLite FTS5 Search ====================

    public void IndexProject(string projectId) =>
        IndexProjectAsync(projectId, CancellationToken.None).GetAwaiter().GetResult();

    public Task IndexProjectAsync(string projectId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmedProjectId = projectId.Trim();
        WorkspaceProject project;
        IReadOnlyList<WorkspaceAsset> projectAssets;
        Dictionary<string, (long FtsRowId, long ByteLength, long LastWriteUtcTicks)> existingMeta;
        bool hasUntrackedLegacyRows = false;
        var scanTracker = new ActiveFtsScanTracker { ProjectId = trimmedProjectId };

        lock (_gate)
        {
            project = GetProjectInternal(trimmedProjectId, null)
                ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");
            projectAssets = ListAssetsInternal(trimmedProjectId, null);
            existingMeta = LoadProjectFtsMetaInternal(trimmedProjectId, null);
            if (existingMeta.Count == 0)
            {
                using var legacyCmd = Command(
                    "SELECT 1 FROM workspace_fts WHERE project_id = $pid LIMIT 1;",
                    null,
                    ("$pid", trimmedProjectId));
                hasUntrackedLegacyRows = legacyCmd.ExecuteScalar() is not null;
            }

            _activeFtsScans.Add(scanTracker);
        }

        return Task.Run(() =>
        {
            try
            {
            cancellationToken.ThrowIfCancellationRequested();

            var batch = new List<(string FullPath, string AssetId, string DocKey, string Title, string Content, long ByteLength, long LastWriteUtcTicks)>(IndexBatchSize);
            var indexedPhysicalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDocKeys = new HashSet<string>(StringComparer.Ordinal);
            bool clearedLegacyRows = !hasUntrackedLegacyRows;
            long nowUtcTicks = DateTime.UtcNow.Ticks;
            long racyThresholdTicks = TimeSpan.FromMilliseconds(35).Ticks;

            void FlushBatch()
            {
                if (batch.Count == 0 && clearedLegacyRows)
                    return;

                cancellationToken.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    if (_disposed || GetProjectInternal(trimmedProjectId, null) is null)
                    {
                        batch.Clear();
                        return;
                    }

                    using var tx = BeginTransaction();
                    if (!clearedLegacyRows)
                    {
                        Execute("DELETE FROM workspace_fts WHERE project_id = $pid;", tx, ("$pid", trimmedProjectId));
                        clearedLegacyRows = true;
                    }

                    if (batch.Count > 0)
                    {
                        ApplyFtsUpsertBatchInternal(trimmedProjectId, batch, existingMeta, scanTracker, tx);
                    }

                    tx.Commit();
                }

                batch.Clear();
            }

            foreach (var asset in projectAssets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(asset.ResolvedPath) || ScopedFileExplorer.ContainsTrashDirectorySegment(asset.ResolvedPath))
                    continue;

                try
                {
                    var fi = new FileInfo(asset.ResolvedPath);
                    long byteLen = fi.Length;
                    if (byteLen > MaxIndexableFileBytes)
                        continue;

                    string fullAssetPath = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(asset.ResolvedPath));
                    long lastWriteTicks = fi.LastWriteTimeUtc.Ticks;
                    string docKey = $"asset:{asset.Id}";

                    if (!hasUntrackedLegacyRows &&
                        existingMeta.TryGetValue(docKey, out var meta) &&
                        meta.ByteLength == byteLen &&
                        meta.LastWriteUtcTicks == lastWriteTicks &&
                        Math.Abs(nowUtcTicks - lastWriteTicks) > racyThresholdTicks)
                    {
                        seenDocKeys.Add(docKey);
                        indexedPhysicalPaths.Add(fullAssetPath);
                        continue;
                    }

                    if ((WorkspacePreviewLoader.TryReadFileText(asset.ResolvedPath, MaxIndexableFileBytes, out string text, out _) ||
                         DocumentIngestionService.TryExtractPlainTextForFtsIndex(asset.ResolvedPath, asset.FileName, asset.MediaType, MaxIndexableFileBytes, out text)) &&
                        !string.IsNullOrWhiteSpace(text))
                    {
                        seenDocKeys.Add(docKey);
                        indexedPhysicalPaths.Add(fullAssetPath);
                        batch.Add((fullAssetPath, asset.Id, docKey, asset.FileName, text, byteLen, lastWriteTicks));
                        if (batch.Count >= IndexBatchSize)
                            FlushBatch();
                    }
                }
                catch (Exception)
                {
                }
            }

            if (!string.IsNullOrWhiteSpace(project.RootPath) && Directory.Exists(project.RootPath))
            {
                string canonicalRoot = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(project.RootPath));
                string physicalRoot = ScopedFileExplorer.ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
                var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    physicalRoot,
                    Path.Combine(physicalRoot, ScopedFileExplorer.TrashDirectoryName)
                };
                var pending = new Stack<string>();
                pending.Push(canonicalRoot);

                var enumOptions = new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = false,
                    ReturnSpecialDirectories = false,
                    AttributesToSkip = 0
                };

                while (pending.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string currentDir = pending.Pop();

                    IEnumerable<(string FullPath, string Name, FileAttributes Attrs, long Length, long LastWriteTicks)> children;
                    try
                    {
                        children = new FileSystemEnumerable<(string FullPath, string Name, FileAttributes Attrs, long Length, long LastWriteTicks)>(
                            currentDir,
                            static (ref FileSystemEntry entry) => (
                                entry.ToFullPath(),
                                entry.FileName.ToString(),
                                entry.Attributes,
                                entry.IsDirectory ? 0L : entry.Length,
                                entry.LastWriteTimeUtc.Ticks),
                            enumOptions);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    foreach (var child in children)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (string.Equals(child.Name, ScopedFileExplorer.TrashDirectoryName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        if ((child.Attrs & FileAttributes.ReparsePoint) != 0 &&
                            !ScopedFileExplorer.IsReparsePointInScope(child.FullPath, child.Attrs, canonicalRoot, physicalRoot))
                        {
                            continue;
                        }

                        string childFull = ScopedFileExplorer.TrimTrailingSeparator(child.FullPath);
                        if ((child.Attrs & FileAttributes.Directory) != 0)
                        {
                            string physSub = ScopedFileExplorer.ResolvePhysicalPathOrSelf(childFull, isDirectory: true);
                            if (visitedDirs.Add(physSub))
                                pending.Push(childFull);
                            continue;
                        }

                        if (!indexedPhysicalPaths.Add(childFull))
                            continue;

                        if (child.Length > MaxIndexableFileBytes)
                            continue;

                        string relPath = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, childFull);
                        string docKey = $"file:{relPath}";

                        if (!hasUntrackedLegacyRows &&
                            existingMeta.TryGetValue(docKey, out var meta) &&
                            meta.ByteLength == child.Length &&
                            meta.LastWriteUtcTicks == child.LastWriteTicks &&
                            Math.Abs(nowUtcTicks - child.LastWriteTicks) > racyThresholdTicks)
                        {
                            seenDocKeys.Add(docKey);
                            continue;
                        }

                        try
                        {
                            if ((WorkspacePreviewLoader.TryReadFileText(childFull, MaxIndexableFileBytes, out string text, out _) ||
                                 DocumentIngestionService.TryExtractPlainTextForFtsIndex(childFull, child.Name, WorkspaceFormatters.GuessMediaType(child.Name), MaxIndexableFileBytes, out text)) &&
                                !string.IsNullOrWhiteSpace(text))
                            {
                                seenDocKeys.Add(docKey);
                                batch.Add((childFull, relPath, docKey, child.Name, text, child.Length, child.LastWriteTicks));
                                if (batch.Count >= IndexBatchSize)
                                    FlushBatch();
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }
                }
            }

            FlushBatch();

            if (existingMeta.Count > 0)
            {
                var stale = new List<(string DocKey, long PreScanRowId, long PreScanTicks)>();
                foreach (var kv in existingMeta)
                {
                    if (!seenDocKeys.Contains(kv.Key))
                        stale.Add((kv.Key, kv.Value.FtsRowId, kv.Value.LastWriteUtcTicks));
                }

                for (int offset = 0; offset < stale.Count; offset += IndexBatchSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = Math.Min(IndexBatchSize, stale.Count - offset);
                    lock (_gate)
                    {
                        if (_disposed || GetProjectInternal(trimmedProjectId, null) is null)
                            return;

                        using var tx = BeginTransaction();
                        using var verifyMetaCmd = _connection.CreateCommand();
                        verifyMetaCmd.Transaction = tx;
                        verifyMetaCmd.CommandText = """
                            SELECT fts_rowid, last_write_utc_ticks
                            FROM workspace_fts_meta
                            WHERE project_id = $pid AND doc_key = $docKey;
                            """;
                        verifyMetaCmd.Parameters.AddWithValue("$pid", trimmedProjectId);
                        var verifyDocKeyParam = verifyMetaCmd.Parameters.Add("$docKey", SqliteType.Text);

                        using var delFtsCmd = _connection.CreateCommand();
                        delFtsCmd.Transaction = tx;
                        delFtsCmd.CommandText = "DELETE FROM workspace_fts WHERE rowid = $rowId;";
                        var rowIdParam = delFtsCmd.Parameters.Add("$rowId", SqliteType.Integer);

                        using var delMetaCmd = _connection.CreateCommand();
                        delMetaCmd.Transaction = tx;
                        delMetaCmd.CommandText = "DELETE FROM workspace_fts_meta WHERE project_id = $pid AND doc_key = $docKey;";
                        delMetaCmd.Parameters.AddWithValue("$pid", trimmedProjectId);
                        var docKeyParam = delMetaCmd.Parameters.Add("$docKey", SqliteType.Text);

                        for (int i = 0; i < count; i++)
                        {
                            var (docKey, preScanRowId, preScanTicks) = stale[offset + i];
                            if (IsDocKeyInvalidatedByConcurrentMutation(scanTracker, docKey))
                                continue;

                            verifyDocKeyParam.Value = docKey;
                            long liveRowId;
                            long liveTicks;
                            using (var reader = verifyMetaCmd.ExecuteReader())
                            {
                                if (!reader.Read())
                                    continue;
                                liveRowId = reader.GetInt64(0);
                                liveTicks = reader.GetInt64(1);
                            }

                            if (liveRowId != preScanRowId || liveTicks != preScanTicks)
                                continue;

                            rowIdParam.Value = liveRowId;
                            delFtsCmd.ExecuteNonQuery();

                            docKeyParam.Value = docKey;
                            delMetaCmd.ExecuteNonQuery();
                        }

                        tx.Commit();
                    }
                }
            }
            }
            finally
            {
                lock (_gate)
                {
                    _activeFtsScans.Remove(scanTracker);
                }
            }
        }, cancellationToken);
    }

    public void SyncRenamedWorkspacePathInFts(
        string projectId,
        string oldRelativePath,
        string newRelativePath,
        bool isDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string pid = projectId.Trim();
        string oldRel = (oldRelativePath ?? "").Trim().Replace('\\', '/').Trim('/');
        string newRel = (newRelativePath ?? "").Trim().Replace('\\', '/').Trim('/');
        if (oldRel.Length == 0 || newRel.Length == 0 || string.Equals(oldRel, newRel, StringComparison.Ordinal))
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            var project = GetProjectInternal(pid, null)
                ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");

            using var tx = BeginTransaction();
            SyncRenamedWorkspacePathInFtsInternal(project, oldRel, newRel, isDirectory, tx);
            tx.Commit();
        }
    }

    public void RemoveWorkspacePathFromFts(
        string projectId,
        string oldRelativePath,
        bool isDirectory = false)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return;

        string pid = projectId.Trim();
        string oldRel = (oldRelativePath ?? "").Trim().Replace('\\', '/').Trim('/');
        if (oldRel.Length == 0)
            return;

        lock (_gate)
        {
            if (_disposed || GetProjectInternal(pid, null) is null)
                return;

            using var tx = BeginTransaction();
            RemoveWorkspacePathFromFtsInternal(pid, oldRel, isDirectory, tx);
            tx.Commit();
        }
    }

    internal static void NotifyExplorerPathRenamedOrMoved(
        string canonicalRoot,
        string oldRelativePath,
        string newRelativePath,
        bool isDirectory)
    {
        foreach (var store in OpenStores.Keys)
        {
            try
            {
                store.TrySyncExplorerPathByRoot(canonicalRoot, oldRelativePath, newRelativePath, isDirectory, isRemove: false);
            }
            catch
            {
            }
        }
    }

    internal static void NotifyExplorerPathRemoved(
        string canonicalRoot,
        string oldRelativePath,
        bool isDirectory)
    {
        foreach (var store in OpenStores.Keys)
        {
            try
            {
                store.TrySyncExplorerPathByRoot(canonicalRoot, oldRelativePath, "", isDirectory, isRemove: true);
            }
            catch
            {
            }
        }
    }

    private void TrySyncExplorerPathByRoot(
        string canonicalRoot,
        string oldRelativePath,
        string newRelativePath,
        bool isDirectory,
        bool isRemove)
    {
        string oldRel = (oldRelativePath ?? "").Trim().Replace('\\', '/').Trim('/');
        string newRel = (newRelativePath ?? "").Trim().Replace('\\', '/').Trim('/');
        if (oldRel.Length == 0)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            var matchingProjects = ListProjectsInternal(null)
                .Where(p => !string.IsNullOrWhiteSpace(p.RootPath) &&
                            ScopedFileExplorer.PathsEqual(p.RootPath!, canonicalRoot))
                .ToList();
            if (matchingProjects.Count == 0)
                return;

            using var tx = BeginTransaction();
            foreach (var proj in matchingProjects)
            {
                if (isRemove)
                {
                    RemoveWorkspacePathFromFtsInternal(proj.Id, oldRel, isDirectory, tx);
                }
                else if (newRel.Length > 0 && !string.Equals(oldRel, newRel, StringComparison.Ordinal))
                {
                    SyncRenamedWorkspacePathInFtsInternal(proj, oldRel, newRel, isDirectory, tx);
                }
            }

            tx.Commit();
        }
    }

    public IReadOnlyList<FtsSearchHit> SearchWorkspace(
        string projectId,
        string? query,
        int limit = 25,
        bool reindex = false) =>
        SearchWorkspaceAsync(projectId, query, limit, reindex, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    public async Task<IReadOnlyList<FtsSearchHit>> SearchWorkspaceAsync(
        string projectId,
        string? query,
        int limit = 25,
        bool reindex = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        if (limit <= 0)
            throw new WorkspaceValidationException("invalid_argument", "Search limit must be positive.");

        string trimmedProjectId = projectId.Trim();
        lock (_gate)
        {
            if (GetProjectInternal(trimmedProjectId, null) is null)
            {
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");
            }
        }

        if (reindex)
        {
            await IndexProjectAsync(trimmedProjectId, cancellationToken).ConfigureAwait(false);
        }

        string? sanitizedMatch = SanitizeFts5Query(query);
        if (sanitizedMatch is null)
            return [];

        lock (_gate)
        {
            using var cmd = Command("""
                WITH top_hits AS (
                    SELECT rowid, bm25(workspace_fts) AS score
                    FROM workspace_fts
                    WHERE workspace_fts MATCH $match AND project_id = $projectId
                    ORDER BY score ASC
                    LIMIT $limit
                )
                SELECT workspace_fts.project_id,
                       workspace_fts.asset_id,
                       workspace_fts.title,
                       snippet(workspace_fts, 4, '', '', '…', 24),
                       top_hits.score
                FROM workspace_fts
                INNER JOIN top_hits ON workspace_fts.rowid = top_hits.rowid
                WHERE workspace_fts MATCH $match
                ORDER BY top_hits.score ASC;
                """, null,
                ("$match", sanitizedMatch),
                ("$projectId", trimmedProjectId),
                ("$limit", limit));

            using var reader = cmd.ExecuteReader();
            var hits = new List<FtsSearchHit>();
            while (reader.Read())
            {
                hits.Add(new FtsSearchHit(
                    ProjectId: reader.GetString(0),
                    AssetId: reader.GetString(1),
                    Title: reader.GetString(2),
                    Snippet: reader.GetString(3),
                    Rank: reader.GetDouble(4)));
            }

            return hits;
        }
    }

    // ==================== F9: Source-Backed Memory & Atomic Forget Purge ====================

    public MemoryRecord PinMemory(
        string scope,
        string? projectId,
        string factText,
        string sourceKind,
        string sourceId,
        string? sourceLabel = null) =>
        PinMemory(
            WorkspaceFormatters.ParseMemoryScope(scope),
            projectId,
            factText,
            WorkspaceFormatters.ParseMemorySourceKind(sourceKind),
            sourceId,
            sourceLabel);

    public MemoryRecord PinMemory(
        MemoryScope scope,
        string? projectId,
        string factText,
        MemorySourceKind sourceKind,
        string sourceId,
        string? sourceLabel = null)
    {
        if (string.IsNullOrWhiteSpace(factText))
        {
            throw new WorkspaceValidationException("memory_fact_required", "Pinned memory fact text must not be empty.");
        }

        if (string.IsNullOrWhiteSpace(sourceId))
        {
            throw new WorkspaceValidationException("invalid_argument", "Memory source ID is required.");
        }

        string? normalizedProjectId = null;
        if (scope == MemoryScope.Project)
        {
            if (string.IsNullOrWhiteSpace(projectId))
            {
                throw new WorkspaceValidationException(
                    "project_id_required",
                    "Project ID is required when pinning a project-scoped memory.");
            }

            normalizedProjectId = projectId.Trim();
        }

        string trimmedFact = factText.Trim();
        string trimmedSourceId = sourceId.Trim();
        string formattedScope = WorkspaceFormatters.FormatMemoryScope(scope);
        string formattedSourceKind = WorkspaceFormatters.FormatMemorySourceKind(sourceKind);
        string effectiveLabel = string.IsNullOrWhiteSpace(sourceLabel)
            ? $"{formattedSourceKind}:{trimmedSourceId}"
            : sourceLabel.Trim();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (normalizedProjectId is not null && GetProjectInternal(normalizedProjectId, transaction) is null)
            {
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{normalizedProjectId}' was not found.");
            }

            string memoryId = Guid.NewGuid().ToString("N");
            long now = NowUtcMs();

            Execute("""
                INSERT INTO memories (
                    id, scope, project_id, fact_text, source_kind, source_id, source_label, is_pinned, created_utc, updated_utc
                )
                VALUES (
                    $id, $scope, $projectId, $factText, $sourceKind, $sourceId, $sourceLabel, 1, $created, $updated
                );
                """, transaction,
                ("$id", memoryId),
                ("$scope", formattedScope),
                ("$projectId", (object?)normalizedProjectId ?? DBNull.Value),
                ("$factText", trimmedFact),
                ("$sourceKind", formattedSourceKind),
                ("$sourceId", trimmedSourceId),
                ("$sourceLabel", effectiveLabel),
                ("$created", now),
                ("$updated", now));

            Execute("""
                INSERT INTO memory_fts (memory_id, scope, project_id, fact_text, source_label)
                VALUES ($id, $scope, $projectId, $factText, $sourceLabel);
                """, transaction,
                ("$id", memoryId),
                ("$scope", formattedScope),
                ("$projectId", normalizedProjectId ?? ""),
                ("$factText", trimmedFact),
                ("$sourceLabel", effectiveLabel));

            transaction.Commit();

            return new MemoryRecord(
                Id: memoryId,
                Scope: scope,
                ProjectId: normalizedProjectId,
                FactText: trimmedFact,
                SourceKind: sourceKind,
                SourceId: trimmedSourceId,
                SourceLabel: effectiveLabel,
                IsPinned: true,
                CreatedUtc: now,
                UpdatedUtc: now);
        }
    }

    public MemoryRecord EditMemory(string memoryId, string newFactText, string? newSourceLabel = null)
    {
        if (string.IsNullOrWhiteSpace(memoryId))
            throw new WorkspaceValidationException("invalid_argument", "Memory ID is required.");
        if (string.IsNullOrWhiteSpace(newFactText))
            throw new WorkspaceValidationException("memory_fact_required", "Memory fact text must not be empty.");

        string trimmedId = memoryId.Trim();
        string trimmedFact = newFactText.Trim();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var existing = GetMemoryInternal(trimmedId, transaction)
                ?? throw new WorkspaceNotFoundException("memory_not_found", $"Memory '{trimmedId}' was not found.");

            string updatedLabel = string.IsNullOrWhiteSpace(newSourceLabel) ? existing.SourceLabel : newSourceLabel.Trim();
            long now = NowUtcMs();

            Execute("""
                UPDATE memories
                SET fact_text = $factText,
                    source_label = $sourceLabel,
                    updated_utc = $updated
                WHERE id = $id;
                """, transaction,
                ("$id", trimmedId),
                ("$factText", trimmedFact),
                ("$sourceLabel", updatedLabel),
                ("$updated", now));

            Execute("DELETE FROM memory_fts WHERE memory_id = $id;", transaction, ("$id", trimmedId));
            Execute("""
                INSERT INTO memory_fts (memory_id, scope, project_id, fact_text, source_label)
                VALUES ($id, $scope, $projectId, $factText, $sourceLabel);
                """, transaction,
                ("$id", trimmedId),
                ("$scope", WorkspaceFormatters.FormatMemoryScope(existing.Scope)),
                ("$projectId", existing.ProjectId ?? ""),
                ("$factText", trimmedFact),
                ("$sourceLabel", updatedLabel));

            transaction.Commit();

            return existing with
            {
                FactText = trimmedFact,
                SourceLabel = updatedLabel,
                UpdatedUtc = now
            };
        }
    }

    public bool ForgetMemory(string memoryId)
    {
        if (string.IsNullOrWhiteSpace(memoryId))
            throw new WorkspaceValidationException("invalid_argument", "Memory ID is required.");

        string trimmedId = memoryId.Trim();
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            Execute("DELETE FROM memory_fts WHERE memory_id = $id;", transaction, ("$id", trimmedId));
            int deleted = Execute("DELETE FROM memories WHERE id = $id;", transaction, ("$id", trimmedId));
            transaction.Commit();
            return deleted > 0;
        }
    }

    public MemoryRecord? GetMemory(string memoryId)
    {
        if (string.IsNullOrWhiteSpace(memoryId))
            return null;

        lock (_gate)
        {
            return GetMemoryInternal(memoryId.Trim(), null);
        }
    }

    public IReadOnlyList<MemoryRecord> ListMemories(string? projectId = null, MemoryScope? scope = null)
    {
        string? trimmedProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();

        lock (_gate)
        {
            var (whereClause, parameters) = BuildMemoryFilterClause("m", trimmedProjectId, scope);
            using var cmd = Command($"""
                SELECT m.id, m.scope, m.project_id, m.fact_text, m.source_kind, m.source_id, m.source_label,
                       m.is_pinned, m.created_utc, m.updated_utc
                FROM memories m
                {whereClause}
                ORDER BY m.updated_utc DESC, m.rowid DESC;
                """, null, parameters);

            using var reader = cmd.ExecuteReader();
            var list = new List<MemoryRecord>();
            while (reader.Read())
            {
                list.Add(ReadMemory(reader));
            }

            return list;
        }
    }

    public IReadOnlyList<MemoryRecord> SearchMemories(
        string? query,
        string? projectId = null,
        MemoryScope? scope = null,
        int limit = 50)
    {
        if (limit <= 0)
            throw new WorkspaceValidationException("invalid_argument", "Search limit must be positive.");

        string? sanitizedMatch = SanitizeFts5Query(query);
        if (sanitizedMatch is null)
            return [];

        string? trimmedProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        lock (_gate)
        {
            var (filterWhere, filterParams) = BuildMemoryFilterClause("m", trimmedProjectId, scope);
            string extraCondition = filterWhere.Length == 0
                ? ""
                : "AND " + filterWhere["WHERE ".Length..];

            var allParams = new List<(string Name, object Value)>(filterParams.Length + 2)
            {
                ("$match", sanitizedMatch),
                ("$limit", limit)
            };
            allParams.AddRange(filterParams);

            using var cmd = Command($"""
                SELECT m.id, m.scope, m.project_id, m.fact_text, m.source_kind, m.source_id, m.source_label,
                       m.is_pinned, m.created_utc, m.updated_utc
                FROM memory_fts
                JOIN memories m ON m.id = memory_fts.memory_id
                WHERE memory_fts MATCH $match {extraCondition}
                ORDER BY bm25(memory_fts) ASC
                LIMIT $limit;
                """, null, [.. allParams]);

            using var reader = cmd.ExecuteReader();
            var matches = new List<MemoryRecord>();
            while (reader.Read())
            {
                matches.Add(ReadMemory(reader));
            }

            return matches;
        }
    }

    public string ExportMemories(string format, string? projectId = null, MemoryScope? scope = null)
    {
        if (string.IsNullOrWhiteSpace(format))
            throw new WorkspaceValidationException("invalid_argument", "Export format is required.");

        string normalizedFormat = WorkspaceFormatters.NormalizeToken(format);
        if (normalizedFormat is not ("json" or "markdown" or "md"))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Unsupported memory export format '{format}'. Expected 'json' or 'markdown'.");
        }

        var items = ListMemories(projectId, scope);
        if (normalizedFormat == "json")
        {
            var payload = items.Select(static m => new
            {
                id = m.Id,
                scope = WorkspaceFormatters.FormatMemoryScope(m.Scope),
                projectId = m.ProjectId,
                factText = m.FactText,
                sourceKind = WorkspaceFormatters.FormatMemorySourceKind(m.SourceKind),
                sourceId = m.SourceId,
                sourceLabel = m.SourceLabel,
                isPinned = m.IsPinned,
                createdUtc = m.CreatedUtc,
                updatedUtc = m.UpdatedUtc
            }).ToArray();

            return JsonSerializer.Serialize(payload, MemoryExportJsonOptions);
        }

        var sb = new StringBuilder();
        sb.AppendLine("# Kittex Source-Backed Memories");
        sb.AppendLine();
        if (items.Count == 0)
        {
            sb.AppendLine("_No memories matched the selected scope._");
            return sb.ToString();
        }

        foreach (var item in items)
        {
            string scopeBadge = item.Scope == MemoryScope.Project
                ? $"Project (`{item.ProjectId}`)"
                : "Personal";
            string sourceBadge = $"{WorkspaceFormatters.FormatMemorySourceKind(item.SourceKind)} · {item.SourceLabel} (`{item.SourceId}`)";
            sb.AppendLine($"- **{scopeBadge}**: {item.FactText}");
            sb.AppendLine($"  - Source: {sourceBadge}");
        }

        return sb.ToString();
    }

    public static string? SanitizeFts5Query(string? rawQuery)
    {
        if (string.IsNullOrWhiteSpace(rawQuery))
            return null;

        var rawTokens = new List<(string Term, bool HasPrefixStar)>();
        var current = new StringBuilder();

        for (int i = 0; i < rawQuery.Length; i++)
        {
            char c = rawQuery[i];
            if (char.IsLetterOrDigit(c) || c == '_')
            {
                if (current.Length < 256)
                    current.Append(c);
                if (rawTokens.Count >= 64)
                    break;
            }
            else
            {
                if (current.Length > 0)
                {
                    string term = current.ToString();
                    bool prefixStar = c == '*' && term.All(char.IsLetterOrDigit);
                    rawTokens.Add((term, prefixStar));
                    current.Clear();
                }
            }
        }

        if (current.Length > 0 && rawTokens.Count < 64)
        {
            rawTokens.Add((current.ToString(), HasPrefixStar: false));
        }

        if (rawTokens.Count == 0)
            return null;

        bool sawExplicitOr = rawTokens.Any(static t => string.Equals(t.Term, "OR", StringComparison.OrdinalIgnoreCase));
        var contentTokens = rawTokens
            .Where(static t => !FtsOperatorWords.Contains(t.Term))
            .ToList();

        // If the entire query consisted only of FTS operator words (e.g. "OR (NEAR("), treat them as safe quoted literals.
        var effectiveTokens = contentTokens.Count > 0 ? contentTokens : rawTokens;
        string separator = sawExplicitOr && effectiveTokens.Count > 1 ? " OR " : " ";

        var sb = new StringBuilder();
        for (int i = 0; i < effectiveTokens.Count; i++)
        {
            if (i > 0)
                sb.Append(separator);

            var (term, hasPrefixStar) = effectiveTokens[i];
            sb.Append('"').Append(term).Append('"');
            if (hasPrefixStar)
                sb.Append('*');
        }

        return sb.ToString();
    }

    // ==================== Private Helpers ====================

    private static void ValidateNormalizedImageRegion(NormalizedRect? rect)
    {
        if (rect is null ||
            !double.IsFinite(rect.X) ||
            !double.IsFinite(rect.Y) ||
            !double.IsFinite(rect.Width) ||
            !double.IsFinite(rect.Height) ||
            rect.X < 0.0 || rect.X > 1.0 ||
            rect.Y < 0.0 || rect.Y > 1.0 ||
            rect.Width <= 0.0 ||
            rect.Height <= 0.0 ||
            rect.X + rect.Width > 1.0001 ||
            rect.Y + rect.Height > 1.0001)
        {
            throw new WorkspaceValidationException(
                "invalid_image_region",
                "Image annotation region must lie within normalized [0, 1] bounds with positive width and height.");
        }
    }

    private static (string WhereClause, (string Name, object Value)[] Parameters) BuildMemoryFilterClause(
        string alias,
        string? projectId,
        MemoryScope? scope)
    {
        if (scope == MemoryScope.Personal)
        {
            return ($"WHERE {alias}.scope = 'personal'", []);
        }

        if (scope == MemoryScope.Project)
        {
            if (projectId is not null)
            {
                return ($"WHERE {alias}.scope = 'project' AND {alias}.project_id = $projectId", [("$projectId", projectId)]);
            }

            return ($"WHERE {alias}.scope = 'project'", []);
        }

        if (projectId is not null)
        {
            return ($"WHERE {alias}.scope = 'project' AND {alias}.project_id = $projectId", [("$projectId", projectId)]);
        }

        return ("", []);
    }

    private WorkspaceAsset RefreshAssetInternal(WorkspaceAsset existing, SqliteTransaction transaction)
    {
        long now = NowUtcMs();
        if (!File.Exists(existing.ResolvedPath) || ScopedFileExplorer.ContainsTrashDirectorySegment(existing.ResolvedPath))
        {
            WorkspaceAsset missing = existing;
            if (existing.HealthStatus != AssetHealthStatus.MissingExternal)
            {
                Execute("""
                    UPDATE assets SET health_status = 'missing_external', updated_utc = $updated WHERE id = $id;
                    """, transaction, ("$id", existing.Id), ("$updated", now));
                missing = existing with { HealthStatus = AssetHealthStatus.MissingExternal, UpdatedUtc = now };
            }

            IndexSingleAssetInTransaction(missing, transaction);
            return missing;
        }

        var (diskSha256, diskLength, _) = ComputeFileSha256AndHeader(existing.ResolvedPath);
        TrySaveRevisionBlobFromFileInternal(existing.ResolvedPath, diskSha256, diskLength, transaction);
        if (string.Equals(diskSha256, existing.CurrentSha256, StringComparison.OrdinalIgnoreCase))
        {
            if (existing.HealthStatus != AssetHealthStatus.Ok || existing.ByteLength != diskLength)
            {
                Execute("""
                    UPDATE assets
                    SET health_status = 'ok', byte_length = $byteLength, updated_utc = $updated
                    WHERE id = $id;
                    """, transaction,
                    ("$id", existing.Id),
                    ("$byteLength", diskLength),
                    ("$updated", now));

                SyncAnnotationStalenessInternal(existing.Id, existing.CurrentRevisionId, existing.CurrentSha256, transaction);
                var restored = existing with
                {
                    HealthStatus = AssetHealthStatus.Ok,
                    ByteLength = diskLength,
                    UpdatedUtc = now
                };
                IndexSingleAssetInTransaction(restored, transaction);
                return restored;
            }

            return existing;
        }

        int nextRevNumber = existing.CurrentRevisionNumber + 1;
        string nextRevId = Guid.NewGuid().ToString("N");

        Execute("""
            INSERT INTO file_revisions (id, asset_id, revision_number, sha256, byte_length, recorded_path, created_utc)
            VALUES ($id, $assetId, $revNum, $sha256, $byteLength, $recordedPath, $created);
            """, transaction,
            ("$id", nextRevId),
            ("$assetId", existing.Id),
            ("$revNum", nextRevNumber),
            ("$sha256", diskSha256),
            ("$byteLength", diskLength),
            ("$recordedPath", existing.ResolvedPath),
            ("$created", now));

        Execute("""
            UPDATE assets
            SET byte_length = $byteLength,
                current_sha256 = $sha256,
                current_revision_number = $revNum,
                current_revision_id = $revId,
                health_status = 'modified_revision',
                updated_utc = $updated
            WHERE id = $id;
            """, transaction,
            ("$id", existing.Id),
            ("$byteLength", diskLength),
            ("$sha256", diskSha256),
            ("$revNum", nextRevNumber),
            ("$revId", nextRevId),
            ("$updated", now));

        SyncAnnotationStalenessInternal(existing.Id, nextRevId, diskSha256, transaction);

        var updated = existing with
        {
            ByteLength = diskLength,
            CurrentSha256 = diskSha256,
            CurrentRevisionNumber = nextRevNumber,
            CurrentRevisionId = nextRevId,
            HealthStatus = AssetHealthStatus.ModifiedRevision,
            UpdatedUtc = now
        };

        IndexSingleAssetInTransaction(updated, transaction);
        return updated;
    }

    private void SyncAnnotationStalenessInternal(
        string assetId,
        string currentRevisionId,
        string currentSha256,
        SqliteTransaction transaction)
    {
        Execute("""
            UPDATE annotations
            SET is_stale = CASE
                WHEN source_revision_id = $revId AND lower(source_sha256) = lower($sha256) THEN 0
                ELSE 1
            END
            WHERE asset_id = $assetId;
            """, transaction,
            ("$assetId", assetId),
            ("$revId", currentRevisionId),
            ("$sha256", currentSha256));
    }

    private void InsertAssetAndInitialRevisionInternal(WorkspaceAsset asset, SqliteTransaction transaction)
    {
        Execute("""
            INSERT INTO assets (
                id, project_id, link_kind, display_label, file_name, media_type, byte_length,
                current_sha256, current_revision_number, current_revision_id, resolved_path,
                library_item_id, health_status, updated_utc
            )
            VALUES (
                $id, $projectId, $linkKind, $displayLabel, $fileName, $mediaType, $byteLength,
                $sha256, $revNum, $revId, $resolvedPath,
                $libraryItemId, $healthStatus, $updated
            );
            """, transaction,
            ("$id", asset.Id),
            ("$projectId", asset.ProjectId),
            ("$linkKind", WorkspaceFormatters.FormatLinkKind(asset.LinkKind)),
            ("$displayLabel", asset.DisplayLabel),
            ("$fileName", asset.FileName),
            ("$mediaType", asset.MediaType),
            ("$byteLength", asset.ByteLength),
            ("$sha256", asset.CurrentSha256),
            ("$revNum", asset.CurrentRevisionNumber),
            ("$revId", asset.CurrentRevisionId),
            ("$resolvedPath", asset.ResolvedPath),
            ("$libraryItemId", (object?)asset.LibraryItemId ?? DBNull.Value),
            ("$healthStatus", WorkspaceFormatters.FormatHealthStatus(asset.HealthStatus)),
            ("$updated", asset.UpdatedUtc));

        Execute("""
            INSERT INTO file_revisions (id, asset_id, revision_number, sha256, byte_length, recorded_path, created_utc)
            VALUES ($id, $assetId, $revNum, $sha256, $byteLength, $recordedPath, $created);
            """, transaction,
            ("$id", asset.CurrentRevisionId),
            ("$assetId", asset.Id),
            ("$revNum", asset.CurrentRevisionNumber),
            ("$sha256", asset.CurrentSha256),
            ("$byteLength", asset.ByteLength),
            ("$recordedPath", asset.ResolvedPath),
            ("$created", asset.UpdatedUtc));
    }

    private void IndexSingleAssetInTransaction(WorkspaceAsset asset, SqliteTransaction transaction)
    {
        string docKey = $"asset:{asset.Id}";
        long? oldRowId = null;
        using (var findMeta = Command(
            "SELECT fts_rowid FROM workspace_fts_meta WHERE project_id = $pid AND doc_key = $docKey;",
            transaction,
            ("$pid", asset.ProjectId),
            ("$docKey", docKey)))
        {
            if (findMeta.ExecuteScalar() is long existingRowId)
                oldRowId = existingRowId;
        }

        if (oldRowId.HasValue)
        {
            Execute("DELETE FROM workspace_fts WHERE rowid = $rowId;", transaction, ("$rowId", oldRowId.Value));
            Execute(
                "DELETE FROM workspace_fts_meta WHERE project_id = $pid AND doc_key = $docKey;",
                transaction,
                ("$pid", asset.ProjectId),
                ("$docKey", docKey));
        }
        else
        {
            Execute(
                "DELETE FROM workspace_fts WHERE project_id = $pid AND doc_key = $docKey;",
                transaction,
                ("$pid", asset.ProjectId),
                ("$docKey", docKey));
        }

        if (!File.Exists(asset.ResolvedPath) ||
            asset.ByteLength > MaxIndexableFileBytes ||
            ScopedFileExplorer.ContainsTrashDirectorySegment(asset.ResolvedPath))
        {
            return;
        }

        if ((WorkspacePreviewLoader.TryReadFileText(asset.ResolvedPath, MaxIndexableFileBytes, out string text, out _) ||
             DocumentIngestionService.TryExtractPlainTextForFtsIndex(asset.ResolvedPath, asset.FileName, asset.MediaType, MaxIndexableFileBytes, out text)) &&
            !string.IsNullOrWhiteSpace(text))
        {
            long lastWriteTicks = 0;
            long byteLen = asset.ByteLength;
            try
            {
                var fi = new FileInfo(asset.ResolvedPath);
                lastWriteTicks = fi.LastWriteTimeUtc.Ticks;
                byteLen = fi.Length;
            }
            catch
            {
            }

            Execute("""
                INSERT INTO workspace_fts (project_id, asset_id, doc_key, title, content)
                VALUES ($pid, $aid, $docKey, $title, $content);
                """, transaction,
                ("$pid", asset.ProjectId),
                ("$aid", asset.Id),
                ("$docKey", docKey),
                ("$title", asset.FileName),
                ("$content", text));

            using var lastIdCmd = Command("SELECT last_insert_rowid();", transaction);
            long newRowId = Convert.ToInt64(lastIdCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            Execute("""
                INSERT INTO workspace_fts_meta (project_id, doc_key, fts_rowid, byte_length, last_write_utc_ticks)
                VALUES ($pid, $docKey, $rowId, $len, $ticks)
                ON CONFLICT(project_id, doc_key) DO UPDATE SET
                    fts_rowid = excluded.fts_rowid,
                    byte_length = excluded.byte_length,
                    last_write_utc_ticks = excluded.last_write_utc_ticks;
                """, transaction,
                ("$pid", asset.ProjectId),
                ("$docKey", docKey),
                ("$rowId", newRowId),
                ("$len", byteLen),
                ("$ticks", lastWriteTicks));
        }
    }

    private Dictionary<string, (long FtsRowId, long ByteLength, long LastWriteUtcTicks)> LoadProjectFtsMetaInternal(
        string projectId,
        SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT doc_key, fts_rowid, byte_length, last_write_utc_ticks
            FROM workspace_fts_meta
            WHERE project_id = $pid;
            """, transaction, ("$pid", projectId));
        using var reader = cmd.ExecuteReader();
        var dict = new Dictionary<string, (long, long, long)>(StringComparer.Ordinal);
        while (reader.Read())
        {
            dict[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }

        return dict;
    }

    private void ApplyFtsUpsertBatchInternal(
        string projectId,
        List<(string FullPath, string AssetId, string DocKey, string Title, string Content, long ByteLength, long LastWriteUtcTicks)> batch,
        Dictionary<string, (long FtsRowId, long ByteLength, long LastWriteUtcTicks)> existingMeta,
        ActiveFtsScanTracker scanTracker,
        SqliteTransaction tx)
    {
        using var lookupLiveMetaCmd = _connection.CreateCommand();
        lookupLiveMetaCmd.Transaction = tx;
        lookupLiveMetaCmd.CommandText = "SELECT fts_rowid FROM workspace_fts_meta WHERE project_id = $pid AND doc_key = $docKey;";
        lookupLiveMetaCmd.Parameters.AddWithValue("$pid", projectId);
        var lookupKeyParam = lookupLiveMetaCmd.Parameters.Add("$docKey", SqliteType.Text);

        using var delOldFtsCmd = _connection.CreateCommand();
        delOldFtsCmd.Transaction = tx;
        delOldFtsCmd.CommandText = "DELETE FROM workspace_fts WHERE rowid = $rowId;";
        var delRowIdParam = delOldFtsCmd.Parameters.Add("$rowId", SqliteType.Integer);

        using var insFtsCmd = _connection.CreateCommand();
        insFtsCmd.Transaction = tx;
        insFtsCmd.CommandText = """
            INSERT INTO workspace_fts (project_id, asset_id, doc_key, title, content)
            VALUES ($pid, $aid, $docKey, $title, $content);
            """;
        insFtsCmd.Parameters.AddWithValue("$pid", projectId);
        var aidParam = insFtsCmd.Parameters.Add("$aid", SqliteType.Text);
        var docKeyParam = insFtsCmd.Parameters.Add("$docKey", SqliteType.Text);
        var titleParam = insFtsCmd.Parameters.Add("$title", SqliteType.Text);
        var contentParam = insFtsCmd.Parameters.Add("$content", SqliteType.Text);

        using var lastRowIdCmd = _connection.CreateCommand();
        lastRowIdCmd.Transaction = tx;
        lastRowIdCmd.CommandText = "SELECT last_insert_rowid();";

        using var upsertMetaCmd = _connection.CreateCommand();
        upsertMetaCmd.Transaction = tx;
        upsertMetaCmd.CommandText = """
            INSERT INTO workspace_fts_meta (project_id, doc_key, fts_rowid, byte_length, last_write_utc_ticks)
            VALUES ($pid, $docKey, $rowId, $len, $ticks)
            ON CONFLICT(project_id, doc_key) DO UPDATE SET
                fts_rowid = excluded.fts_rowid,
                byte_length = excluded.byte_length,
                last_write_utc_ticks = excluded.last_write_utc_ticks;
            """;
        upsertMetaCmd.Parameters.AddWithValue("$pid", projectId);
        var metaKeyParam = upsertMetaCmd.Parameters.Add("$docKey", SqliteType.Text);
        var metaRowIdParam = upsertMetaCmd.Parameters.Add("$rowId", SqliteType.Integer);
        var metaLenParam = upsertMetaCmd.Parameters.Add("$len", SqliteType.Integer);
        var metaTicksParam = upsertMetaCmd.Parameters.Add("$ticks", SqliteType.Integer);

        foreach (var item in batch)
        {
            if (IsDocKeyInvalidatedByConcurrentMutation(scanTracker, item.DocKey) || !File.Exists(item.FullPath))
                continue;

            lookupKeyParam.Value = item.DocKey;
            if (lookupLiveMetaCmd.ExecuteScalar() is long liveOldRowId)
            {
                delRowIdParam.Value = liveOldRowId;
                delOldFtsCmd.ExecuteNonQuery();
            }

            aidParam.Value = item.AssetId;
            docKeyParam.Value = item.DocKey;
            titleParam.Value = item.Title;
            contentParam.Value = item.Content;
            insFtsCmd.ExecuteNonQuery();

            long newRowId = Convert.ToInt64(lastRowIdCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            metaKeyParam.Value = item.DocKey;
            metaRowIdParam.Value = newRowId;
            metaLenParam.Value = item.ByteLength;
            metaTicksParam.Value = item.LastWriteUtcTicks;
            upsertMetaCmd.ExecuteNonQuery();

            existingMeta[item.DocKey] = (newRowId, item.ByteLength, item.LastWriteUtcTicks);
        }
    }

    private void SyncRenamedWorkspacePathInFtsInternal(
        WorkspaceProject project,
        string oldRel,
        string newRel,
        bool isDirectory,
        SqliteTransaction tx)
    {
        string pid = project.Id;
        bool treatAsDir = isDirectory;
        if (!treatAsDir && !string.IsNullOrWhiteSpace(project.RootPath))
        {
            string candidateFull = Path.Combine(project.RootPath, newRel.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(candidateFull))
                treatAsDir = true;
        }

        RecordConcurrentFtsPathInvalidationUnderGate(pid, oldRel, treatAsDir);
        RecordConcurrentFtsPathInvalidationUnderGate(pid, newRel, treatAsDir);

        string exactOldKey = $"file:{oldRel}";
        string oldPrefix = $"file:{oldRel}/";
        string exactNewKey = $"file:{newRel}";

        var allProjectMeta = new List<(string DocKey, long RowId, long ByteLen, long Ticks)>();
        using (var scanMetaCmd = Command("""
            SELECT doc_key, fts_rowid, byte_length, last_write_utc_ticks
            FROM workspace_fts_meta
            WHERE project_id = $pid;
            """, tx, ("$pid", pid)))
        using (var metaReader = scanMetaCmd.ExecuteReader())
        {
            while (metaReader.Read())
            {
                allProjectMeta.Add((
                    metaReader.GetString(0),
                    metaReader.GetInt64(1),
                    metaReader.GetInt64(2),
                    metaReader.GetInt64(3)));
            }
        }

        var entriesToMove = new List<(string OldDocKey, string NewRel, string NewDocKey, string NewTitle, long OldRowId, long ByteLen, long Ticks, string? PreloadedContent)>();
        foreach (var m in allProjectMeta)
        {
            if (!treatAsDir && string.Equals(m.DocKey, exactOldKey, StringComparison.OrdinalIgnoreCase))
            {
                entriesToMove.Add((m.DocKey, newRel, exactNewKey, Path.GetFileName(newRel), m.RowId, m.ByteLen, m.Ticks, null));
            }
            else if (m.DocKey.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string suffix = m.DocKey[oldPrefix.Length..];
                string mappedRel = $"{newRel}/{suffix}";
                entriesToMove.Add((m.DocKey, mappedRel, $"file:{mappedRel}", Path.GetFileName(mappedRel), m.RowId, m.ByteLen, m.Ticks, null));
            }
        }

        // Fallback for any legacy untracked workspace_fts rows without workspace_fts_meta entries
        if (entriesToMove.Count == 0)
        {
            using var ftsScanCmd = Command(
                "SELECT rowid, doc_key, content FROM workspace_fts WHERE project_id = $pid;",
                tx,
                ("$pid", pid));
            using var ftsReader = ftsScanCmd.ExecuteReader();
            while (ftsReader.Read())
            {
                long ftsRowId = ftsReader.GetInt64(0);
                string ftsDocKey = ftsReader.GetString(1);
                string ftsContent = ftsReader.GetString(2);
                if (!treatAsDir && string.Equals(ftsDocKey, exactOldKey, StringComparison.OrdinalIgnoreCase))
                {
                    entriesToMove.Add((ftsDocKey, newRel, exactNewKey, Path.GetFileName(newRel), ftsRowId, 0L, 0L, ftsContent));
                }
                else if (ftsDocKey.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    string suffix = ftsDocKey[oldPrefix.Length..];
                    string mappedRel = $"{newRel}/{suffix}";
                    entriesToMove.Add((ftsDocKey, mappedRel, $"file:{mappedRel}", Path.GetFileName(mappedRel), ftsRowId, 0L, 0L, ftsContent));
                }
            }
        }

        foreach (var entry in entriesToMove)
        {
            string? content = entry.PreloadedContent;
            if (content is null)
            {
                using var readFts = Command("SELECT content FROM workspace_fts WHERE rowid = $rowId;", tx, ("$rowId", entry.OldRowId));
                content = readFts.ExecuteScalar() as string;
            }

            Execute("DELETE FROM workspace_fts WHERE rowid = $rowId;", tx, ("$rowId", entry.OldRowId));
            Execute(
                "DELETE FROM workspace_fts_meta WHERE project_id = $pid AND doc_key = $docKey;",
                tx,
                ("$pid", pid),
                ("$docKey", entry.OldDocKey));

            // Remove any stale row (including case-variant) already sitting at NewDocKey
            foreach (var existingTarget in allProjectMeta)
            {
                if (!string.Equals(existingTarget.DocKey, entry.OldDocKey, StringComparison.Ordinal) &&
                    string.Equals(existingTarget.DocKey, entry.NewDocKey, StringComparison.OrdinalIgnoreCase))
                {
                    Execute("DELETE FROM workspace_fts WHERE rowid = $rowId;", tx, ("$rowId", existingTarget.RowId));
                    Execute("DELETE FROM workspace_fts_meta WHERE project_id = $pid AND doc_key = $docKey;", tx, ("$pid", pid), ("$docKey", existingTarget.DocKey));
                }
            }

            if (string.IsNullOrWhiteSpace(content))
                continue;

            long ticks = entry.Ticks;
            long byteLen = entry.ByteLen;
            if (!string.IsNullOrWhiteSpace(project.RootPath))
            {
                string diskPath = Path.Combine(project.RootPath, entry.NewRel.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                    if (File.Exists(diskPath))
                    {
                        var fi = new FileInfo(diskPath);
                        ticks = fi.LastWriteTimeUtc.Ticks;
                        byteLen = fi.Length;
                    }
                }
                catch
                {
                }
            }

            Execute("""
                INSERT INTO workspace_fts (project_id, asset_id, doc_key, title, content)
                VALUES ($pid, $aid, $docKey, $title, $content);
                """, tx,
                ("$pid", pid),
                ("$aid", entry.NewRel),
                ("$docKey", entry.NewDocKey),
                ("$title", entry.NewTitle),
                ("$content", content));

            using var lastIdCmd = Command("SELECT last_insert_rowid();", tx);
            long newRowId = Convert.ToInt64(lastIdCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            Execute("""
                INSERT INTO workspace_fts_meta (project_id, doc_key, fts_rowid, byte_length, last_write_utc_ticks)
                VALUES ($pid, $docKey, $rowId, $len, $ticks)
                ON CONFLICT(project_id, doc_key) DO UPDATE SET
                    fts_rowid = excluded.fts_rowid,
                    byte_length = excluded.byte_length,
                    last_write_utc_ticks = excluded.last_write_utc_ticks;
                """, tx,
                ("$pid", pid),
                ("$docKey", entry.NewDocKey),
                ("$rowId", newRowId),
                ("$len", byteLen),
                ("$ticks", ticks));
        }
    }

    private void RemoveWorkspacePathFromFtsInternal(
        string projectId,
        string oldRel,
        bool isDirectory,
        SqliteTransaction tx)
    {
        RecordConcurrentFtsPathInvalidationUnderGate(projectId, oldRel, isDirectory);

        string exactKey = $"file:{oldRel}";
        string oldPrefix = $"file:{oldRel}/";
        var toDelete = new List<(string DocKey, long RowId, bool HasMetaRow)>();

        using (var metaCmd = Command("""
            SELECT doc_key, fts_rowid
            FROM workspace_fts_meta
            WHERE project_id = $pid;
            """, tx, ("$pid", projectId)))
        using (var reader = metaCmd.ExecuteReader())
        {
            while (reader.Read())
            {
                string matchedKey = reader.GetString(0);
                if ((!isDirectory && string.Equals(matchedKey, exactKey, StringComparison.OrdinalIgnoreCase)) ||
                    matchedKey.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    toDelete.Add((matchedKey, reader.GetInt64(1), true));
                }
            }
        }

        if (toDelete.Count == 0)
        {
            using var ftsCmd = Command(
                "SELECT rowid, doc_key FROM workspace_fts WHERE project_id = $pid;",
                tx,
                ("$pid", projectId));
            using var ftsReader = ftsCmd.ExecuteReader();
            while (ftsReader.Read())
            {
                long ftsRowId = ftsReader.GetInt64(0);
                string matchedKey = ftsReader.GetString(1);
                if ((!isDirectory && string.Equals(matchedKey, exactKey, StringComparison.OrdinalIgnoreCase)) ||
                    matchedKey.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    toDelete.Add((matchedKey, ftsRowId, false));
                }
            }
        }

        foreach (var (docKey, rowId, hasMetaRow) in toDelete)
        {
            Execute("DELETE FROM workspace_fts WHERE rowid = $rowId;", tx, ("$rowId", rowId));
            if (hasMetaRow)
            {
                Execute("DELETE FROM workspace_fts_meta WHERE project_id = $pid AND doc_key = $docKey;", tx, ("$pid", projectId), ("$docKey", docKey));
            }
        }
    }

    private void RecordConcurrentFtsPathInvalidationUnderGate(string projectId, string relPath, bool isDirectory)
    {
        if (_activeFtsScans.Count == 0 || string.IsNullOrWhiteSpace(relPath))
            return;

        string exactKey = $"file:{relPath}";
        string prefix = $"file:{relPath}/";
        foreach (var scan in _activeFtsScans)
        {
            if (!string.Equals(scan.ProjectId, projectId, StringComparison.Ordinal))
                continue;

            if (!isDirectory)
                scan.ExactDocKeys.Add(exactKey);
            scan.DocKeyPrefixes.Add(prefix);
        }
    }

    private static bool IsDocKeyInvalidatedByConcurrentMutation(ActiveFtsScanTracker tracker, string docKey)
    {
        if (tracker.ExactDocKeys.Contains(docKey))
            return true;

        for (int i = 0; i < tracker.DocKeyPrefixes.Count; i++)
        {
            if (docKey.StartsWith(tracker.DocKeyPrefixes[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private sealed class ActiveFtsScanTracker
    {
        public required string ProjectId { get; init; }
        public HashSet<string> ExactDocKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> DocKeyPrefixes { get; } = [];
    }

    private WorkspaceProject? GetProjectInternal(string id, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, name, root_path, instructions, created_utc, updated_utc
            FROM projects
            WHERE id = $id;
            """, transaction, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadProject(reader) : null;
    }

    private ProjectThreadBinding? GetThreadBindingInternal(string threadId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT thread_id, project_id, is_private, draft, title, updated_utc
            FROM project_threads
            WHERE thread_id = $tid;
            """, transaction, ("$tid", threadId));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadThreadBinding(reader) : null;
    }

    private List<string> ListProjectThreadIdsInternal(string projectId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT thread_id
            FROM project_threads
            WHERE project_id = $pid
            ORDER BY updated_utc DESC, rowid DESC;
            """, transaction, ("$pid", projectId));
        using var reader = cmd.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
        {
            ids.Add(reader.GetString(0));
        }

        return ids;
    }

    private LibraryItem? GetLibraryItemByIdInternal(string id, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, file_name, media_type, byte_length, sha256, blob_path, created_utc
            FROM library_items
            WHERE id = $id;
            """, transaction, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadLibraryItem(reader) : null;
    }

    private LibraryItem? GetLibraryItemBySha256Internal(string sha256, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, file_name, media_type, byte_length, sha256, blob_path, created_utc
            FROM library_items
            WHERE sha256 = $sha256;
            """, transaction, ("$sha256", sha256));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadLibraryItem(reader) : null;
    }

    private WorkspaceAsset? GetAssetInternal(string id, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, link_kind, display_label, file_name, media_type, byte_length,
                   current_sha256, current_revision_number, current_revision_id, resolved_path,
                   library_item_id, health_status, updated_utc
            FROM assets
            WHERE id = $id;
            """, transaction, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadAsset(reader) : null;
    }

    private List<WorkspaceAsset> ListAssetsInternal(string projectId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, link_kind, display_label, file_name, media_type, byte_length,
                   current_sha256, current_revision_number, current_revision_id, resolved_path,
                   library_item_id, health_status, updated_utc
            FROM assets
            WHERE project_id = $pid
            ORDER BY rowid ASC;
            """, transaction, ("$pid", projectId));
        using var reader = cmd.ExecuteReader();
        var list = new List<WorkspaceAsset>();
        while (reader.Read())
        {
            list.Add(ReadAsset(reader));
        }

        return list;
    }

    private List<FileRevision> GetAssetRevisionsInternal(string assetId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, asset_id, revision_number, sha256, byte_length, recorded_path, created_utc
            FROM file_revisions
            WHERE asset_id = $aid
            ORDER BY revision_number ASC;
            """, transaction, ("$aid", assetId));
        using var reader = cmd.ExecuteReader();
        var list = new List<FileRevision>();
        while (reader.Read())
        {
            list.Add(new FileRevision(
                Id: reader.GetString(0),
                AssetId: reader.GetString(1),
                RevisionNumber: reader.GetInt32(2),
                Sha256: reader.GetString(3),
                ByteLength: reader.GetInt64(4),
                RecordedPath: reader.GetString(5),
                CreatedUtc: reader.GetInt64(6)));
        }

        return list;
    }

    private MemoryRecord? GetMemoryInternal(string id, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, scope, project_id, fact_text, source_kind, source_id, source_label,
                   is_pinned, created_utc, updated_utc
            FROM memories
            WHERE id = $id;
            """, transaction, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadMemory(reader) : null;
    }

    private string? GetSettingInternal(string key, SqliteTransaction? transaction)
    {
        using var cmd = Command("SELECT value FROM workspace_settings WHERE key = $key;", transaction, ("$key", key));
        return cmd.ExecuteScalar() as string;
    }

    private void SetSettingInternal(string key, string value, SqliteTransaction transaction)
    {
        Execute("""
            INSERT INTO workspace_settings (key, value) VALUES ($key, $val)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """, transaction, ("$key", key), ("$val", value));
    }

    private static WorkspaceProject ReadProject(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Name: reader.GetString(1),
        RootPath: reader.IsDBNull(2) ? null : reader.GetString(2),
        Instructions: reader.GetString(3),
        CreatedUtc: reader.GetInt64(4),
        UpdatedUtc: reader.GetInt64(5));

    private static ProjectThreadBinding ReadThreadBinding(SqliteDataReader reader) => new(
        ThreadId: reader.GetString(0),
        ProjectId: reader.IsDBNull(1) ? null : reader.GetString(1),
        IsPrivate: reader.GetInt64(2) != 0,
        Draft: reader.GetString(3),
        Title: reader.GetString(4),
        UpdatedUtc: reader.GetInt64(5));

    private static LibraryItem ReadLibraryItem(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        FileName: reader.GetString(1),
        MediaType: reader.GetString(2),
        ByteLength: reader.GetInt64(3),
        Sha256: reader.GetString(4),
        BlobPath: reader.GetString(5),
        CreatedUtc: reader.GetInt64(6));

    private static WorkspaceAsset ReadAsset(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        ProjectId: reader.GetString(1),
        LinkKind: WorkspaceFormatters.ParseLinkKind(reader.GetString(2)),
        DisplayLabel: reader.GetString(3),
        FileName: reader.GetString(4),
        MediaType: reader.GetString(5),
        ByteLength: reader.GetInt64(6),
        CurrentSha256: reader.GetString(7),
        CurrentRevisionNumber: reader.GetInt32(8),
        CurrentRevisionId: reader.GetString(9),
        ResolvedPath: reader.GetString(10),
        LibraryItemId: reader.IsDBNull(11) ? null : reader.GetString(11),
        HealthStatus: WorkspaceFormatters.ParseHealthStatus(reader.GetString(12)),
        UpdatedUtc: reader.GetInt64(13));

    private static WorkspaceAnnotation ReadAnnotation(SqliteDataReader reader)
    {
        var kind = WorkspaceFormatters.ParseAnnotationKind(reader.GetString(3));
        int? startOffset = reader.IsDBNull(4) ? null : reader.GetInt32(4);
        int? endOffset = reader.IsDBNull(5) ? null : reader.GetInt32(5);
        string? selectedText = reader.IsDBNull(6) ? null : reader.GetString(6);

        NormalizedRect? region = null;
        if (kind == AnnotationTargetKind.ImageRegion &&
            !reader.IsDBNull(7) && !reader.IsDBNull(8) && !reader.IsDBNull(9) && !reader.IsDBNull(10))
        {
            region = new NormalizedRect(
                X: reader.GetDouble(7),
                Y: reader.GetDouble(8),
                Width: reader.GetDouble(9),
                Height: reader.GetDouble(10));
        }

        string sourceRevisionId = reader.GetString(12);
        string sourceSha256 = reader.GetString(13);
        bool storedStale = reader.GetInt64(14) != 0;
        string currentAssetRevId = reader.GetString(16);
        string currentAssetSha256 = reader.GetString(17);

        bool effectiveStale = storedStale ||
            !string.Equals(sourceRevisionId, currentAssetRevId, StringComparison.Ordinal) ||
            !string.Equals(sourceSha256, currentAssetSha256, StringComparison.OrdinalIgnoreCase);

        return new WorkspaceAnnotation(
            Id: reader.GetString(0),
            ProjectId: reader.GetString(1),
            AssetId: reader.GetString(2),
            TargetKind: kind,
            StartOffset: startOffset,
            EndOffset: endOffset,
            SelectedText: selectedText,
            ImageRegion: region,
            Note: reader.GetString(11),
            SourceRevisionId: sourceRevisionId,
            SourceSha256: sourceSha256,
            IsStale: effectiveStale,
            CreatedUtc: reader.GetInt64(15));
    }

    private static MemoryRecord ReadMemory(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Scope: WorkspaceFormatters.ParseMemoryScope(reader.GetString(1)),
        ProjectId: reader.IsDBNull(2) ? null : reader.GetString(2),
        FactText: reader.GetString(3),
        SourceKind: WorkspaceFormatters.ParseMemorySourceKind(reader.GetString(4)),
        SourceId: reader.GetString(5),
        SourceLabel: reader.GetString(6),
        IsPinned: reader.GetInt64(7) != 0,
        CreatedUtc: reader.GetInt64(8),
        UpdatedUtc: reader.GetInt64(9));

    private static string? NormalizeOptionalRootPath(string? rootPath, bool autoCreate)
    {
        string cleaned = StripSurroundingQuotes(rootPath);
        if (string.IsNullOrWhiteSpace(cleaned))
            return null;

        if (cleaned.IndexOf('\0') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Workspace root path contains invalid characters.");

        string canonical;
        try
        {
            canonical = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(cleaned));
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid workspace root path '{rootPath}'.", ex);
        }

        if (File.Exists(canonical) && !Directory.Exists(canonical))
        {
            throw new WorkspaceValidationException("not_a_directory", $"Workspace root path '{canonical}' is an existing file, not a directory.");
        }

        if (ScopedFileExplorer.ContainsTrashDirectorySegment(canonical))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot use internal workspace trash ('.kittex-trash') as a workspace root.");
        }

        if (autoCreate && !Directory.Exists(canonical))
        {
            Directory.CreateDirectory(canonical);
        }

        return canonical;
    }

    public static string StripSurroundingQuotes(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        string trimmed = path.Trim();
        if (trimmed.Length >= 2 &&
            ((trimmed[0] == '"' && trimmed[^1] == '"') ||
             (trimmed[0] == '\'' && trimmed[^1] == '\'')))
        {
            return trimmed[1..^1].Trim();
        }

        return trimmed;
    }

    private List<WorkspaceProject> ListProjectsInternal(SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, name, root_path, instructions, created_utc, updated_utc
            FROM projects
            ORDER BY created_utc ASC, rowid ASC;
            """, transaction);
        using var reader = cmd.ExecuteReader();
        var list = new List<WorkspaceProject>();
        while (reader.Read())
            list.Add(ReadProject(reader));
        return list;
    }

    private List<LibraryItem> ListLibraryItemsInternal(SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, file_name, media_type, byte_length, sha256, blob_path, created_utc
            FROM library_items
            ORDER BY created_utc ASC, rowid ASC;
            """, transaction);
        using var reader = cmd.ExecuteReader();
        var list = new List<LibraryItem>();
        while (reader.Read())
            list.Add(ReadLibraryItem(reader));
        return list;
    }

    private int CountDistinctProjectsForLibraryItemInternal(string libraryItemId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT COUNT(DISTINCT project_id)
            FROM assets
            WHERE library_item_id = $libId;
            """, transaction, ("$libId", libraryItemId));
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    private LibraryTrialEvent RecordTrialEventInternal(
        string eventKind,
        string? projectId,
        string projectName,
        string fileName,
        string linkModeLabel,
        string behaviorSummary,
        long createdUtc,
        SqliteTransaction? transaction)
    {
        string id = Guid.NewGuid().ToString("N");
        Execute("""
            INSERT INTO library_trial_events (id, event_kind, project_id, project_name, file_name, link_mode_label, behavior_summary, created_utc)
            VALUES ($id, $kind, $pid, $pname, $fname, $label, $summary, $created);
            """, transaction,
            ("$id", id),
            ("$kind", eventKind),
            ("$pid", (object?)projectId ?? DBNull.Value),
            ("$pname", projectName ?? ""),
            ("$fname", fileName ?? ""),
            ("$label", linkModeLabel ?? ""),
            ("$summary", behaviorSummary ?? ""),
            ("$created", createdUtc));
        return new LibraryTrialEvent(id, eventKind, projectId, projectName ?? "", fileName ?? "", linkModeLabel ?? "", behaviorSummary ?? "", createdUtc);
    }

    internal static (string Sha256, long ByteLength, byte[] HeaderSample) ComputeFileSha256AndHeader(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = fs.Length;
            int headerLen = (int)Math.Min(length, 64);
            byte[] header = headerLen == 0 ? [] : new byte[headerLen];
            int offset = 0;
            while (offset < headerLen)
            {
                int read = fs.Read(header, offset, headerLen - offset);
                if (read == 0)
                    break;
                offset += read;
            }

            if (offset < header.Length)
                Array.Resize(ref header, offset);

            fs.Position = 0;
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(fs));
            return (sha256, length, header);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new WorkspaceNotFoundException("file_not_found", $"File '{filePath}' does not exist.", ex);
        }
    }

    private static void CopyFileAtomically(string sourceFilePath, string destinationFilePath)
    {
        string dir = Path.GetDirectoryName(destinationFilePath)!;
        Directory.CreateDirectory(dir);
        string staging = $"{destinationFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var src = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var dst = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: false);
            }

            File.Move(staging, destinationFilePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(staging))
                    File.Delete(staging);
            }
            catch (IOException)
            {
            }
        }
    }

    private static long NowUtcMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private SqliteTransaction BeginTransaction()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _connection.BeginTransaction(deferred: false);
    }

    private int Execute(string sql, SqliteTransaction? transaction, params (string Name, object Value)[] parameters)
    {
        using var command = Command(sql, transaction, parameters);
        return command.ExecuteNonQuery();
    }

    private SqliteCommand Command(string sql, SqliteTransaction? transaction, params (string Name, object Value)[] parameters)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}
