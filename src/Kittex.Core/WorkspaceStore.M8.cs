using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Kittex.Core;

public sealed partial class WorkspaceStore
{
    public string AutomationSnapshotsDirectory => Path.Combine(_profileDirectory, "automation-snapshots");

    public string HostStagingDirectory => Path.Combine(_profileDirectory, "host-staging");

    public string HostUndoDirectory => Path.Combine(_profileDirectory, "host-undo");

    private void EnsureM8AutomationSchema(SqliteTransaction transaction)
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS browser_sessions (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                thread_id TEXT,
                profile_name TEXT NOT NULL,
                user_data_dir TEXT NOT NULL,
                browser_executable TEXT NOT NULL DEFAULT '',
                cdp_endpoint_url TEXT NOT NULL,
                cdp_port INTEGER NOT NULL CHECK(cdp_port >= 0),
                browser_pid INTEGER,
                is_managed_process INTEGER NOT NULL DEFAULT 1 CHECK(is_managed_process IN (0, 1)),
                status TEXT NOT NULL DEFAULT 'disconnected' CHECK(status IN (
                    'disconnected', 'connected', 'takeover_active', 'awaiting_user_handoff',
                    'awaiting_submission_approval', 'stopped', 'faulted')),
                active_tab_id TEXT,
                active_url TEXT NOT NULL DEFAULT '',
                active_title TEXT NOT NULL DEFAULT '',
                takeover_reason TEXT,
                pending_approval_id TEXT,
                pending_submission_json TEXT,
                last_snapshot_png_rel_path TEXT,
                last_snapshot_sha256 TEXT,
                last_error_code TEXT,
                last_error_message TEXT,
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_browser_sessions_project ON browser_sessions(project_id, updated_utc DESC);

            CREATE TABLE IF NOT EXISTS browser_navigation_history (
                id TEXT PRIMARY KEY NOT NULL,
                session_id TEXT NOT NULL REFERENCES browser_sessions(id) ON DELETE CASCADE,
                tab_id TEXT NOT NULL,
                ordinal INTEGER NOT NULL CHECK(ordinal >= 1),
                url TEXT NOT NULL,
                title TEXT NOT NULL DEFAULT '',
                transition_kind TEXT NOT NULL DEFAULT 'navigate',
                dom_summary TEXT NOT NULL DEFAULT '',
                snapshot_png_rel_path TEXT,
                snapshot_sha256 TEXT,
                sensitive_kind TEXT NOT NULL DEFAULT 'none' CHECK(sensitive_kind IN (
                    'none', 'signin', 'captcha', 'two_factor', 'consequential_submit')),
                created_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_browser_nav_session ON browser_navigation_history(session_id, ordinal ASC);

            CREATE TABLE IF NOT EXISTS computer_use_grants (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                thread_id TEXT,
                task_id TEXT,
                scope_kind TEXT NOT NULL CHECK(scope_kind IN ('once', 'task', 'app_window', 'process_executable', 'full_desktop')),
                decision TEXT NOT NULL CHECK(decision IN ('allow', 'deny')),
                process_name TEXT NOT NULL DEFAULT '',
                executable_path TEXT NOT NULL DEFAULT '',
                window_title_pattern TEXT NOT NULL DEFAULT '',
                hwnd_hex TEXT NOT NULL DEFAULT '',
                operation_id TEXT,
                consumed INTEGER NOT NULL DEFAULT 0 CHECK(consumed IN (0, 1)),
                revoked INTEGER NOT NULL DEFAULT 0 CHECK(revoked IN (0, 1)),
                reason TEXT NOT NULL DEFAULT '',
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_cu_grants_project ON computer_use_grants(project_id, revoked, created_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_cu_grants_task ON computer_use_grants(project_id, task_id, revoked, created_utc DESC);

            CREATE TABLE IF NOT EXISTS computer_use_traces (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                task_id TEXT,
                thread_id TEXT,
                agent_run_id TEXT,
                action_kind TEXT NOT NULL,
                hierarchy_tier INTEGER NOT NULL DEFAULT 5 CHECK(hierarchy_tier BETWEEN 1 AND 5),
                target_process_name TEXT NOT NULL DEFAULT '',
                target_window_title TEXT NOT NULL DEFAULT '',
                target_hwnd_hex TEXT NOT NULL DEFAULT '',
                logical_x INTEGER,
                logical_y INTEGER,
                physical_x INTEGER,
                physical_y INTEGER,
                dpi_scale REAL NOT NULL DEFAULT 1.0,
                control_name TEXT NOT NULL DEFAULT '',
                control_type TEXT NOT NULL DEFAULT '',
                automation_id TEXT NOT NULL DEFAULT '',
                screenshot_png_rel_path TEXT,
                screenshot_sha256 TEXT,
                indicator_visible INTEGER NOT NULL DEFAULT 0 CHECK(indicator_visible IN (0, 1)),
                status TEXT NOT NULL CHECK(status IN (
                    'running', 'completed', 'paused_focus_changed', 'paused_user_intervened',
                    'awaiting_approval', 'denied', 'stopped', 'interrupted', 'failed')),
                error_code TEXT,
                summary TEXT NOT NULL DEFAULT '',
                details_json TEXT NOT NULL DEFAULT '{}',
                created_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_cu_traces_project_task ON computer_use_traces(project_id, task_id, created_utc ASC);

            CREATE TABLE IF NOT EXISTS host_access_policies (
                scope_key TEXT PRIMARY KEY NOT NULL,
                project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                thread_id TEXT,
                mode TEXT NOT NULL CHECK(mode IN ('scoped_grants', 'elevated_full_access')),
                warning_acknowledged INTEGER NOT NULL DEFAULT 0 CHECK(warning_acknowledged IN (0, 1)),
                updated_utc INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS host_access_grants (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                thread_id TEXT,
                task_id TEXT,
                scope_kind TEXT NOT NULL CHECK(scope_kind IN ('once', 'task', 'directory', 'elevated_full_access')),
                capability TEXT NOT NULL CHECK(capability IN ('read', 'write', 'organize', 'delete', 'execute', 'powershell')),
                decision TEXT NOT NULL CHECK(decision IN ('allow', 'deny')),
                resolved_host_path TEXT NOT NULL,
                operation_id TEXT,
                destructive_confirmed INTEGER NOT NULL DEFAULT 0 CHECK(destructive_confirmed IN (0, 1)),
                consumed INTEGER NOT NULL DEFAULT 0 CHECK(consumed IN (0, 1)),
                revoked INTEGER NOT NULL DEFAULT 0 CHECK(revoked IN (0, 1)),
                reason TEXT NOT NULL DEFAULT '',
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_host_grants_project ON host_access_grants(project_id, capability, revoked, created_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_host_grants_task ON host_access_grants(project_id, task_id, capability, revoked, created_utc DESC);

            CREATE TABLE IF NOT EXISTS host_action_journal (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                task_id TEXT,
                step_id TEXT,
                thread_id TEXT,
                operation_id TEXT NOT NULL,
                category TEXT NOT NULL CHECK(category IN ('host_file', 'powershell')),
                action_kind TEXT NOT NULL,
                target_path TEXT NOT NULL DEFAULT '',
                secondary_path TEXT,
                working_directory TEXT NOT NULL DEFAULT '',
                command_text TEXT NOT NULL DEFAULT '',
                expected_effects TEXT NOT NULL DEFAULT '',
                is_destructive INTEGER NOT NULL DEFAULT 0 CHECK(is_destructive IN (0, 1)),
                grant_id TEXT,
                approval_id TEXT,
                staging_path TEXT,
                undo_backup_path TEXT,
                pid INTEGER,
                exit_code INTEGER,
                stdout TEXT NOT NULL DEFAULT '',
                stderr TEXT NOT NULL DEFAULT '',
                output_truncated INTEGER NOT NULL DEFAULT 0 CHECK(output_truncated IN (0, 1)),
                source_sha256 TEXT,
                result_sha256 TEXT,
                status TEXT NOT NULL CHECK(status IN (
                    'previewed', 'awaiting_approval', 'awaiting_destructive_confirm', 'running',
                    'completed', 'denied', 'blocked_guard', 'cancelled', 'stopped', 'timed_out', 'failed', 'interrupted')),
                error_code TEXT,
                summary TEXT NOT NULL DEFAULT '',
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_host_journal_project_task ON host_action_journal(project_id, task_id, created_utc ASC);

            CREATE TABLE IF NOT EXISTS voice_input_settings (
                profile_key TEXT PRIMARY KEY NOT NULL,
                selected_device_id TEXT NOT NULL DEFAULT 'default',
                selected_device_name TEXT NOT NULL DEFAULT 'System default microphone',
                transcription_mode TEXT NOT NULL DEFAULT 'local' CHECK(transcription_mode IN ('local', 'provider')),
                provider_connection_id TEXT,
                disclosure_acknowledged_local INTEGER NOT NULL DEFAULT 0 CHECK(disclosure_acknowledged_local IN (0, 1)),
                disclosure_acknowledged_provider INTEGER NOT NULL DEFAULT 0 CHECK(disclosure_acknowledged_provider IN (0, 1)),
                silence_timeout_ms INTEGER NOT NULL DEFAULT 8000 CHECK(silence_timeout_ms >= 250),
                max_record_ms INTEGER NOT NULL DEFAULT 60000 CHECK(max_record_ms >= 500),
                updated_utc INTEGER NOT NULL
            );
            """, transaction);

        UpgradeM8GrantTablesIfNeeded(transaction);
    }

    private void UpgradeM8GrantTablesIfNeeded(SqliteTransaction transaction)
    {
        string? cuSql;
        using (var cuCmd = Command(
            "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'computer_use_grants' LIMIT 1;",
            transaction))
        {
            cuSql = cuCmd.ExecuteScalar() as string;
        }

        if (!string.IsNullOrWhiteSpace(cuSql) && !cuSql.Contains("'task'", StringComparison.OrdinalIgnoreCase))
        {
            Execute("""
                CREATE TABLE computer_use_grants_m10_new (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                    thread_id TEXT,
                    task_id TEXT,
                    scope_kind TEXT NOT NULL CHECK(scope_kind IN ('once', 'task', 'app_window', 'process_executable', 'full_desktop')),
                    decision TEXT NOT NULL CHECK(decision IN ('allow', 'deny')),
                    process_name TEXT NOT NULL DEFAULT '',
                    executable_path TEXT NOT NULL DEFAULT '',
                    window_title_pattern TEXT NOT NULL DEFAULT '',
                    hwnd_hex TEXT NOT NULL DEFAULT '',
                    operation_id TEXT,
                    consumed INTEGER NOT NULL DEFAULT 0 CHECK(consumed IN (0, 1)),
                    revoked INTEGER NOT NULL DEFAULT 0 CHECK(revoked IN (0, 1)),
                    reason TEXT NOT NULL DEFAULT '',
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );

                INSERT INTO computer_use_grants_m10_new (
                    id, project_id, thread_id, task_id, scope_kind, decision,
                    process_name, executable_path, window_title_pattern, hwnd_hex,
                    operation_id, consumed, revoked, reason, created_utc, updated_utc
                )
                SELECT
                    id, project_id, thread_id, task_id, scope_kind, decision,
                    process_name, executable_path, window_title_pattern, hwnd_hex,
                    operation_id, consumed, revoked, reason, created_utc, updated_utc
                FROM computer_use_grants
                ORDER BY rowid ASC;

                DROP TABLE computer_use_grants;
                ALTER TABLE computer_use_grants_m10_new RENAME TO computer_use_grants;
                """, transaction);
        }

        Execute("""
            CREATE INDEX IF NOT EXISTS idx_cu_grants_project ON computer_use_grants(project_id, revoked, created_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_cu_grants_task ON computer_use_grants(project_id, task_id, revoked, created_utc DESC);
            """, transaction);

        string? hostSql;
        using (var hostCmd = Command(
            "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'host_access_grants' LIMIT 1;",
            transaction))
        {
            hostSql = hostCmd.ExecuteScalar() as string;
        }

        if (!string.IsNullOrWhiteSpace(hostSql) && !hostSql.Contains("'task'", StringComparison.OrdinalIgnoreCase))
        {
            Execute("""
                CREATE TABLE host_access_grants_m10_new (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                    thread_id TEXT,
                    task_id TEXT,
                    scope_kind TEXT NOT NULL CHECK(scope_kind IN ('once', 'task', 'directory', 'elevated_full_access')),
                    capability TEXT NOT NULL CHECK(capability IN ('read', 'write', 'organize', 'delete', 'execute', 'powershell')),
                    decision TEXT NOT NULL CHECK(decision IN ('allow', 'deny')),
                    resolved_host_path TEXT NOT NULL,
                    operation_id TEXT,
                    destructive_confirmed INTEGER NOT NULL DEFAULT 0 CHECK(destructive_confirmed IN (0, 1)),
                    consumed INTEGER NOT NULL DEFAULT 0 CHECK(consumed IN (0, 1)),
                    revoked INTEGER NOT NULL DEFAULT 0 CHECK(revoked IN (0, 1)),
                    reason TEXT NOT NULL DEFAULT '',
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );

                INSERT INTO host_access_grants_m10_new (
                    id, project_id, thread_id, task_id, scope_kind, capability, decision,
                    resolved_host_path, operation_id, destructive_confirmed,
                    consumed, revoked, reason, created_utc, updated_utc
                )
                SELECT
                    id, project_id, thread_id, task_id, scope_kind, capability, decision,
                    resolved_host_path, operation_id, destructive_confirmed,
                    consumed, revoked, reason, created_utc, updated_utc
                FROM host_access_grants
                ORDER BY rowid ASC;

                DROP TABLE host_access_grants;
                ALTER TABLE host_access_grants_m10_new RENAME TO host_access_grants;
                """, transaction);
        }

        Execute("""
            CREATE INDEX IF NOT EXISTS idx_host_grants_project ON host_access_grants(project_id, capability, revoked, created_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_host_grants_task ON host_access_grants(project_id, task_id, capability, revoked, created_utc DESC);
            """, transaction);
    }

    // ==================== Snapshot Blob Persistence ====================

    public (string RelativePath, string Sha256Hex) SaveAutomationSnapshotPng(ReadOnlySpan<byte> pngBytes, string prefix = "snap")
    {
        if (pngBytes.IsEmpty)
            throw new WorkspaceValidationException("invalid_argument", "Snapshot PNG payload must not be empty.");

        string safePrefix = ConnectorFormatters.SanitizeSlug(prefix, "snap");
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(pngBytes));
        string snapshotsDir = AutomationSnapshotsDirectory;
        Directory.CreateDirectory(snapshotsDir);

        string fileName = $"{safePrefix}_{sha256}.png";
        string fullPath = Path.Combine(snapshotsDir, fileName);
        if (!File.Exists(fullPath))
        {
            string staging = Path.Combine(snapshotsDir, $"{fileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var fs = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(pngBytes);
                    fs.Flush(flushToDisk: false);
                }

                File.Move(staging, fullPath, overwrite: true);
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

        return ($"automation-snapshots/{fileName}", sha256);
    }

    public byte[] ReadAutomationSnapshotBytes(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new WorkspaceValidationException("invalid_argument", "Automation snapshot path is required.");

        string raw = relativePath.Trim();
        if (raw.IndexOf('\0') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Automation snapshot path contains invalid NUL characters.");

        if (raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal))
            throw new WorkspaceScopeException("UNC paths are not permitted for automation snapshots.");

        int colonScanStart = raw.Length >= 2 && char.IsAsciiLetter(raw[0]) && raw[1] == ':' ? 2 : 0;
        if (raw.IndexOf(':', colonScanStart) >= 0)
            throw new WorkspaceScopeException("Alternate data streams or invalid colons are not permitted in automation snapshot paths.");

        string canonicalSnapshotsDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(AutomationSnapshotsDirectory));
        string fullPath;
        try
        {
            if (Path.IsPathRooted(raw))
            {
                fullPath = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(raw));
            }
            else if (raw.StartsWith("automation-snapshots/", StringComparison.OrdinalIgnoreCase) ||
                     raw.StartsWith("automation-snapshots\\", StringComparison.OrdinalIgnoreCase))
            {
                fullPath = ScopedFileExplorer.TrimTrailingSeparator(
                    Path.GetFullPath(Path.Combine(_profileDirectory, raw.Replace('/', Path.DirectorySeparatorChar))));
            }
            else
            {
                fullPath = ScopedFileExplorer.TrimTrailingSeparator(
                    Path.GetFullPath(Path.Combine(canonicalSnapshotsDir, raw.Replace('/', Path.DirectorySeparatorChar))));
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid automation snapshot path '{relativePath}'.", ex);
        }

        if (!ScopedFileExplorer.IsSameOrDescendantPath(fullPath, canonicalSnapshotsDir) ||
            ScopedFileExplorer.PathsEqual(fullPath, canonicalSnapshotsDir))
        {
            throw new WorkspaceScopeException("Automation snapshot path resolves outside the automation-snapshots directory.");
        }

        string physicalSnapshotsDir = Directory.Exists(canonicalSnapshotsDir)
            ? ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalSnapshotsDir)
            : canonicalSnapshotsDir;
        string physicalTarget = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(fullPath);
        if (!ScopedFileExplorer.IsSameOrDescendantPath(physicalTarget, physicalSnapshotsDir) &&
            !ScopedFileExplorer.IsSameOrDescendantPath(physicalTarget, canonicalSnapshotsDir))
        {
            throw new WorkspaceScopeException("Automation snapshot path escapes the automation-snapshots directory via reparse point.");
        }

        if (!File.Exists(fullPath))
            throw new WorkspaceNotFoundException("snapshot_not_found", $"Automation snapshot '{relativePath}' was not found.");

        return File.ReadAllBytes(fullPath);
    }

    // ==================== Rootless / Unbound Approval FK Helper ====================

    public WorkTask? EnsureWorkTaskForAutomation(string? projectId, string? taskId, string? threadId, string defaultTitle)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return null;

        string trimmedProjectId = projectId.Trim();
        string? normalizedThreadId = NormalizeNullableM8(threadId);
        string effectiveTitle = string.IsNullOrWhiteSpace(defaultTitle) ? "Automation task" : defaultTitle.Trim();

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var existing = RequireWorkTask(taskId);
            if (!string.Equals(existing.ProjectId, trimmedProjectId, StringComparison.Ordinal))
            {
                throw new WorkspaceValidationException(
                    "invalid_argument",
                    $"Work task '{existing.Id}' does not belong to project '{trimmedProjectId}'.");
            }

            return existing;
        }

        _ = RequireProject(trimmedProjectId);

        if (normalizedThreadId is not null)
        {
            var binding = GetThreadBinding(normalizedThreadId);
            if (binding?.ProjectId is not null && !string.Equals(binding.ProjectId, trimmedProjectId, StringComparison.Ordinal))
            {
                normalizedThreadId = null;
            }
        }

        var candidates = normalizedThreadId is not null
            ? ListWorkTasks(trimmedProjectId, normalizedThreadId)
            : ListWorkTasks(trimmedProjectId);

        var openTask = candidates.FirstOrDefault(static t =>
            t.Status is WorkTaskStatus.Running or WorkTaskStatus.AwaitingApproval or WorkTaskStatus.Pending or WorkTaskStatus.Paused or WorkTaskStatus.Interrupted);
        if (openTask is not null)
            return openTask;

        return CreateWorkTask(projectId: trimmedProjectId, threadId: normalizedThreadId, title: effectiveTitle);
    }

    // ==================== Browser Session & Navigation History CRUD ====================

    public BrowserSessionRecord UpsertBrowserSession(BrowserSessionRecord session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(session.Id))
            throw new WorkspaceValidationException("invalid_argument", "Browser session ID is required.");
        if (string.IsNullOrWhiteSpace(session.ProfileName))
            throw new WorkspaceValidationException("invalid_argument", "Browser profile name is required.");
        if (string.IsNullOrWhiteSpace(session.CdpEndpointUrl))
            throw new WorkspaceValidationException("invalid_argument", "Browser CDP endpoint URL is required.");
        if (session.CdpPort < 0)
            throw new WorkspaceValidationException("invalid_argument", "Browser CDP port must be non-negative.");

        string id = session.Id.Trim();
        string? normProjectId = NormalizeNullableM8(session.ProjectId);
        string? normThreadId = NormalizeNullableM8(session.ThreadId);
        long now = NowUtcMs();
        long created = session.CreatedUtc > 0 ? session.CreatedUtc : now;
        long updated = session.UpdatedUtc > 0 ? session.UpdatedUtc : now;

        lock (_gate)
        {
            using var tx = BeginTransaction();
            EnsureProjectExistsIfSpecifiedInternal(normProjectId, tx);

            Execute("""
                INSERT INTO browser_sessions (
                    id, project_id, thread_id, profile_name, user_data_dir, browser_executable,
                    cdp_endpoint_url, cdp_port, browser_pid, is_managed_process, status,
                    active_tab_id, active_url, active_title, takeover_reason,
                    pending_approval_id, pending_submission_json,
                    last_snapshot_png_rel_path, last_snapshot_sha256,
                    last_error_code, last_error_message, created_utc, updated_utc
                )
                VALUES (
                    $id, $pid, $tid, $profile, $dataDir, $exe,
                    $endpoint, $port, $bpid, $managed, $status,
                    $tabId, $url, $title, $takeoverReason,
                    $pendingAppId, $pendingSubJson,
                    $snapRel, $snapSha,
                    $errCode, $errMsg, $created, $updated
                )
                ON CONFLICT(id) DO UPDATE SET
                    project_id = excluded.project_id,
                    thread_id = excluded.thread_id,
                    profile_name = excluded.profile_name,
                    user_data_dir = excluded.user_data_dir,
                    browser_executable = excluded.browser_executable,
                    cdp_endpoint_url = excluded.cdp_endpoint_url,
                    cdp_port = excluded.cdp_port,
                    browser_pid = excluded.browser_pid,
                    is_managed_process = excluded.is_managed_process,
                    status = excluded.status,
                    active_tab_id = excluded.active_tab_id,
                    active_url = excluded.active_url,
                    active_title = excluded.active_title,
                    takeover_reason = excluded.takeover_reason,
                    pending_approval_id = excluded.pending_approval_id,
                    pending_submission_json = excluded.pending_submission_json,
                    last_snapshot_png_rel_path = excluded.last_snapshot_png_rel_path,
                    last_snapshot_sha256 = excluded.last_snapshot_sha256,
                    last_error_code = excluded.last_error_code,
                    last_error_message = excluded.last_error_message,
                    updated_utc = excluded.updated_utc;
                """, tx,
                ("$id", id),
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$tid", (object?)normThreadId ?? DBNull.Value),
                ("$profile", session.ProfileName.Trim()),
                ("$dataDir", session.UserDataDir ?? ""),
                ("$exe", session.BrowserExecutable ?? ""),
                ("$endpoint", session.CdpEndpointUrl.Trim()),
                ("$port", session.CdpPort),
                ("$bpid", (object?)session.BrowserPid ?? DBNull.Value),
                ("$managed", session.IsManagedProcess ? 1 : 0),
                ("$status", M8AutomationFormatters.FormatBrowserSessionStatus(session.Status)),
                ("$tabId", (object?)NormalizeNullableM8(session.ActiveTabId) ?? DBNull.Value),
                ("$url", session.ActiveUrl ?? ""),
                ("$title", session.ActiveTitle ?? ""),
                ("$takeoverReason", (object?)NormalizeNullableM8(session.TakeoverReason) ?? DBNull.Value),
                ("$pendingAppId", (object?)NormalizeNullableM8(session.PendingApprovalId) ?? DBNull.Value),
                ("$pendingSubJson", (object?)NormalizeNullableM8(session.PendingSubmissionJson) ?? DBNull.Value),
                ("$snapRel", (object?)NormalizeNullableM8(session.LastSnapshotPngRelPath) ?? DBNull.Value),
                ("$snapSha", (object?)NormalizeNullableM8(session.LastSnapshotSha256) ?? DBNull.Value),
                ("$errCode", (object?)NormalizeNullableM8(session.LastErrorCode) ?? DBNull.Value),
                ("$errMsg", (object?)NormalizeNullableM8(session.LastErrorMessage) ?? DBNull.Value),
                ("$created", created),
                ("$updated", updated));

            var saved = GetBrowserSessionInternal(id, tx)!;
            tx.Commit();
            return saved;
        }
    }

    public BrowserSessionRecord? GetBrowserSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        lock (_gate)
        {
            return GetBrowserSessionInternal(sessionId.Trim(), null);
        }
    }

    public BrowserSessionRecord RequireBrowserSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new WorkspaceValidationException("invalid_argument", "Browser session ID is required.");

        string trimmed = sessionId.Trim();
        lock (_gate)
        {
            return GetBrowserSessionInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("session_not_found", $"Browser session '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<BrowserSessionRecord> ListBrowserSessions(string? projectId = null, string? threadId = null)
    {
        string? normProjectId = NormalizeNullableM8(projectId);
        string? normThreadId = NormalizeNullableM8(threadId);

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, project_id, thread_id, profile_name, user_data_dir, browser_executable,
                       cdp_endpoint_url, cdp_port, browser_pid, is_managed_process, status,
                       active_tab_id, active_url, active_title, takeover_reason,
                       pending_approval_id, pending_submission_json,
                       last_snapshot_png_rel_path, last_snapshot_sha256,
                       last_error_code, last_error_message, created_utc, updated_utc
                FROM browser_sessions
                WHERE ($pid IS NULL OR project_id = $pid)
                  AND ($tid IS NULL OR thread_id = $tid)
                ORDER BY updated_utc DESC, rowid DESC;
                """, null,
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$tid", (object?)normThreadId ?? DBNull.Value));

            using var reader = cmd.ExecuteReader();
            var list = new List<BrowserSessionRecord>();
            while (reader.Read())
                list.Add(ReadBrowserSessionRow(reader));
            return list;
        }
    }

    public BrowserNavigationEntryRecord AppendBrowserNavigationEntry(BrowserNavigationEntryRecord entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.SessionId))
            throw new WorkspaceValidationException("invalid_argument", "Browser session ID is required for navigation history.");
        if (string.IsNullOrWhiteSpace(entry.TabId))
            throw new WorkspaceValidationException("invalid_argument", "Browser tab ID is required for navigation history.");
        if (string.IsNullOrWhiteSpace(entry.Url))
            throw new WorkspaceValidationException("invalid_argument", "Navigation URL is required.");

        string id = string.IsNullOrWhiteSpace(entry.Id) ? $"bnav_{Guid.NewGuid():N}" : entry.Id.Trim();
        string sessionId = entry.SessionId.Trim();
        string tabId = entry.TabId.Trim();
        long created = entry.CreatedUtc > 0 ? entry.CreatedUtc : NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (GetBrowserSessionInternal(sessionId, tx) is null)
                throw new WorkspaceNotFoundException("session_not_found", $"Browser session '{sessionId}' was not found.");

            int ordinal = entry.Ordinal;
            if (ordinal <= 0)
            {
                using var maxCmd = Command(
                    "SELECT COALESCE(MAX(ordinal), 0) FROM browser_navigation_history WHERE session_id = $sid;",
                    tx,
                    ("$sid", sessionId));
                ordinal = Convert.ToInt32(maxCmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) + 1;
            }

            Execute("""
                INSERT INTO browser_navigation_history (
                    id, session_id, tab_id, ordinal, url, title, transition_kind,
                    dom_summary, snapshot_png_rel_path, snapshot_sha256, sensitive_kind, created_utc
                )
                VALUES (
                    $id, $sid, $tabId, $ord, $url, $title, $kind,
                    $dom, $snapRel, $snapSha, $sens, $created
                );
                """, tx,
                ("$id", id),
                ("$sid", sessionId),
                ("$tabId", tabId),
                ("$ord", ordinal),
                ("$url", entry.Url.Trim()),
                ("$title", entry.Title ?? ""),
                ("$kind", string.IsNullOrWhiteSpace(entry.TransitionKind) ? "navigate" : entry.TransitionKind.Trim()),
                ("$dom", entry.DomSummary ?? ""),
                ("$snapRel", (object?)NormalizeNullableM8(entry.SnapshotPngRelPath) ?? DBNull.Value),
                ("$snapSha", (object?)NormalizeNullableM8(entry.SnapshotSha256) ?? DBNull.Value),
                ("$sens", M8AutomationFormatters.FormatBrowserSensitiveKind(entry.SensitiveKind)),
                ("$created", created));

            var saved = new BrowserNavigationEntryRecord(
                Id: id,
                SessionId: sessionId,
                TabId: tabId,
                Ordinal: ordinal,
                Url: entry.Url.Trim(),
                Title: entry.Title ?? "",
                TransitionKind: string.IsNullOrWhiteSpace(entry.TransitionKind) ? "navigate" : entry.TransitionKind.Trim(),
                DomSummary: entry.DomSummary ?? "",
                SnapshotPngRelPath: NormalizeNullableM8(entry.SnapshotPngRelPath),
                SnapshotSha256: NormalizeNullableM8(entry.SnapshotSha256),
                SensitiveKind: entry.SensitiveKind,
                CreatedUtc: created);

            tx.Commit();
            return saved;
        }
    }

    public IReadOnlyList<BrowserNavigationEntryRecord> ListBrowserNavigationHistory(
        string sessionId,
        string? tabId = null,
        int limit = 100)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new WorkspaceValidationException("invalid_argument", "Browser session ID is required.");

        string trimmedSessionId = sessionId.Trim();
        string? normTabId = NormalizeNullableM8(tabId);
        int clampedLimit = Math.Clamp(limit, 1, 2000);

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, session_id, tab_id, ordinal, url, title, transition_kind,
                       dom_summary, snapshot_png_rel_path, snapshot_sha256, sensitive_kind, created_utc
                FROM browser_navigation_history
                WHERE session_id = $sid
                  AND ($tabId IS NULL OR tab_id = $tabId)
                ORDER BY ordinal ASC, rowid ASC
                LIMIT $limit;
                """, null,
                ("$sid", trimmedSessionId),
                ("$tabId", (object?)normTabId ?? DBNull.Value),
                ("$limit", clampedLimit));

            using var reader = cmd.ExecuteReader();
            var list = new List<BrowserNavigationEntryRecord>();
            while (reader.Read())
                list.Add(ReadBrowserNavigationRow(reader));
            return list;
        }
    }

    // ==================== Computer Use Grants & Traces CRUD ====================

    public ComputerUseGrantRecord RecordComputerUseGrant(ComputerUseGrantRecord grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        string id = string.IsNullOrWhiteSpace(grant.Id) ? $"cug_{Guid.NewGuid():N}" : grant.Id.Trim();
        string? normProjectId = NormalizeNullableM8(grant.ProjectId);
        string? normThreadId = NormalizeNullableM8(grant.ThreadId);
        string? normTaskId = NormalizeNullableM8(grant.TaskId);
        string? normOpId = NormalizeNullableM8(grant.OperationId);
        if (grant.ScopeKind == ComputerUseGrantScopeKind.Task &&
            grant.Decision == ComputerUseGrantDecision.Allow &&
            string.IsNullOrWhiteSpace(normTaskId))
        {
            throw new WorkspaceValidationException("invalid_argument", "A task ID is required when recording a task-scoped Computer Use grant.");
        }
        string normExePath = string.IsNullOrWhiteSpace(grant.ExecutablePath)
            ? ""
            : ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(grant.ExecutablePath.Trim()));
        long now = NowUtcMs();
        long created = grant.CreatedUtc > 0 ? grant.CreatedUtc : now;
        long updated = grant.UpdatedUtc > 0 ? grant.UpdatedUtc : now;

        lock (_gate)
        {
            using var tx = BeginTransaction();
            EnsureProjectExistsIfSpecifiedInternal(normProjectId, tx);

            Execute("""
                INSERT INTO computer_use_grants (
                    id, project_id, thread_id, task_id, scope_kind, decision,
                    process_name, executable_path, window_title_pattern, hwnd_hex,
                    operation_id, consumed, revoked, reason, created_utc, updated_utc
                )
                VALUES (
                    $id, $pid, $tid, $taskId, $scope, $decision,
                    $proc, $exe, $titlePat, $hwnd,
                    $opId, $consumed, $revoked, $reason, $created, $updated
                )
                ON CONFLICT(id) DO UPDATE SET
                    decision = excluded.decision,
                    consumed = excluded.consumed,
                    revoked = excluded.revoked,
                    reason = excluded.reason,
                    updated_utc = excluded.updated_utc;
                """, tx,
                ("$id", id),
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$tid", (object?)normThreadId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value),
                ("$scope", M8AutomationFormatters.FormatComputerUseGrantScopeKind(grant.ScopeKind)),
                ("$decision", M8AutomationFormatters.FormatComputerUseGrantDecision(grant.Decision)),
                ("$proc", (grant.ProcessName ?? "").Trim()),
                ("$exe", normExePath),
                ("$titlePat", (grant.WindowTitlePattern ?? "").Trim()),
                ("$hwnd", (grant.HwndHex ?? "").Trim()),
                ("$opId", (object?)normOpId ?? DBNull.Value),
                ("$consumed", grant.Consumed ? 1 : 0),
                ("$revoked", grant.Revoked ? 1 : 0),
                ("$reason", grant.Reason ?? ""),
                ("$created", created),
                ("$updated", updated));

            var saved = GetComputerUseGrantInternal(id, tx)!;
            tx.Commit();
            return saved;
        }
    }

    public IReadOnlyList<ComputerUseGrantRecord> ListComputerUseGrants(string? projectId = null, bool includeRevoked = false)
    {
        string? normProjectId = NormalizeNullableM8(projectId);

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, project_id, thread_id, task_id, scope_kind, decision,
                       process_name, executable_path, window_title_pattern, hwnd_hex,
                       operation_id, consumed, revoked, reason, created_utc, updated_utc
                FROM computer_use_grants
                WHERE ($pid IS NULL OR project_id = $pid OR project_id IS NULL)
                  AND ($incRev = 1 OR revoked = 0)
                ORDER BY created_utc DESC, rowid DESC;
                """, null,
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$incRev", includeRevoked ? 1 : 0));

            using var reader = cmd.ExecuteReader();
            var list = new List<ComputerUseGrantRecord>();
            while (reader.Read())
                list.Add(ReadComputerUseGrantRow(reader));
            return list;
        }
    }

    public ComputerUseGrantRecord RevokeComputerUseGrant(string grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
            throw new WorkspaceValidationException("invalid_argument", "Computer Use grant ID is required.");

        string trimmed = grantId.Trim();
        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (GetComputerUseGrantInternal(trimmed, tx) is null)
                throw new WorkspaceNotFoundException("grant_not_found", $"Computer Use grant '{trimmed}' was not found.");

            long now = NowUtcMs();
            Execute("UPDATE computer_use_grants SET revoked = 1, updated_utc = $now WHERE id = $id;",
                tx, ("$now", now), ("$id", trimmed));
            var updated = GetComputerUseGrantInternal(trimmed, tx)!;
            tx.Commit();
            return updated;
        }
    }

    public (ComputerUseGrantDecision? Decision, ComputerUseGrantRecord? MatchedGrant) EvaluateAndConsumeComputerUseGrant(
        string? projectId,
        string? threadId,
        long hwnd,
        string processName,
        string executablePath,
        string? operationId = null,
        string? taskId = null)
    {
        string? normProjectId = NormalizeNullableM8(projectId);
        string? normThreadId = NormalizeNullableM8(threadId);
        string? normOpId = NormalizeNullableM8(operationId);
        string? normTaskId = NormalizeNullableM8(taskId);
        string targetHwndHex = M8AutomationFormatters.FormatHwndHex(hwnd);
        string targetProc = (processName ?? "").Trim();
        string targetExe = string.IsNullOrWhiteSpace(executablePath)
            ? ""
            : ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(executablePath.Trim()));

        lock (_gate)
        {
            using var tx = BeginTransaction();
            using var cmd = Command("""
                SELECT id, project_id, thread_id, task_id, scope_kind, decision,
                       process_name, executable_path, window_title_pattern, hwnd_hex,
                       operation_id, consumed, revoked, reason, created_utc, updated_utc
                FROM computer_use_grants
                WHERE revoked = 0
                  AND (($pid IS NULL AND project_id IS NULL) OR ($pid IS NOT NULL AND (project_id = $pid OR project_id IS NULL)))
                ORDER BY created_utc DESC, rowid DESC;
                """, tx, ("$pid", (object?)normProjectId ?? DBNull.Value));

            var grants = new List<ComputerUseGrantRecord>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    grants.Add(ReadComputerUseGrantRow(reader));
            }

            var matching = new List<ComputerUseGrantRecord>();
            foreach (var g in grants)
            {
                if (g.ThreadId is not null && !string.Equals(g.ThreadId, normThreadId, StringComparison.Ordinal))
                    continue;

                if (g.ScopeKind == ComputerUseGrantScopeKind.Task &&
                    (string.IsNullOrWhiteSpace(normTaskId) ||
                     string.IsNullOrWhiteSpace(g.TaskId) ||
                     !string.Equals(g.TaskId, normTaskId, StringComparison.Ordinal)))
                {
                    continue;
                }

                if (g.ScopeKind == ComputerUseGrantScopeKind.Once && g.Decision == ComputerUseGrantDecision.Allow && g.Consumed)
                    continue;

                if (g.ScopeKind == ComputerUseGrantScopeKind.Once &&
                    g.OperationId is not null &&
                    normOpId is not null &&
                    !string.Equals(g.OperationId, normOpId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (DoesComputerUseGrantCoverTarget(g, targetHwndHex, targetProc, targetExe))
                    matching.Add(g);
            }

            // Deny ALWAYS takes precedence over Allow (including Task and FullDesktop)
            var deny = matching.FirstOrDefault(static g => g.Decision == ComputerUseGrantDecision.Deny);
            if (deny is not null)
            {
                tx.Commit();
                return (ComputerUseGrantDecision.Deny, deny);
            }

            // Prefer operation-bound Once grant first, else Task/persistent scope, else general Once grant
            var allow = matching.FirstOrDefault(g => g.ScopeKind == ComputerUseGrantScopeKind.Once && g.OperationId is not null && string.Equals(g.OperationId, normOpId, StringComparison.Ordinal))
                ?? matching.FirstOrDefault(static g => g.ScopeKind != ComputerUseGrantScopeKind.Once)
                ?? matching.FirstOrDefault(static g => g.ScopeKind == ComputerUseGrantScopeKind.Once);

            if (allow is null)
            {
                tx.Commit();
                return (null, null);
            }

            if (allow.ScopeKind == ComputerUseGrantScopeKind.Once)
            {
                long now = NowUtcMs();
                Execute("UPDATE computer_use_grants SET consumed = 1, updated_utc = $now WHERE id = $id;",
                    tx, ("$now", now), ("$id", allow.Id));
                allow = GetComputerUseGrantInternal(allow.Id, tx)!;
            }

            tx.Commit();
            return (ComputerUseGrantDecision.Allow, allow);
        }
    }

    public ComputerUseTraceRecord UpsertComputerUseTrace(ComputerUseTraceRecord trace)
    {
        ArgumentNullException.ThrowIfNull(trace);
        if (string.IsNullOrWhiteSpace(trace.ActionKind))
            throw new WorkspaceValidationException("invalid_argument", "Computer Use trace action kind is required.");
        if (string.IsNullOrWhiteSpace(trace.Status))
            throw new WorkspaceValidationException("invalid_argument", "Computer Use trace status is required.");

        string id = string.IsNullOrWhiteSpace(trace.Id) ? $"cut_{Guid.NewGuid():N}" : trace.Id.Trim();
        string? normProjectId = NormalizeNullableM8(trace.ProjectId);
        string? normTaskId = NormalizeNullableM8(trace.TaskId);
        string? normThreadId = NormalizeNullableM8(trace.ThreadId);
        string? normAgentRunId = NormalizeNullableM8(trace.AgentRunId);
        int tier = Math.Clamp(trace.HierarchyTier, 1, 5);
        double dpi = double.IsFinite(trace.DpiScale) && trace.DpiScale > 0 ? trace.DpiScale : 1.0;
        long created = trace.CreatedUtc > 0 ? trace.CreatedUtc : NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            EnsureProjectExistsIfSpecifiedInternal(normProjectId, tx);

            Execute("""
                INSERT INTO computer_use_traces (
                    id, project_id, task_id, thread_id, agent_run_id,
                    action_kind, hierarchy_tier,
                    target_process_name, target_window_title, target_hwnd_hex,
                    logical_x, logical_y, physical_x, physical_y, dpi_scale,
                    control_name, control_type, automation_id,
                    screenshot_png_rel_path, screenshot_sha256,
                    indicator_visible, status, error_code, summary, details_json, created_utc
                )
                VALUES (
                    $id, $pid, $taskId, $tid, $runId,
                    $action, $tier,
                    $proc, $title, $hwnd,
                    $lx, $ly, $px, $py, $dpi,
                    $ctrlName, $ctrlType, $autoId,
                    $snapRel, $snapSha,
                    $ind, $status, $err, $summary, $details, $created
                )
                ON CONFLICT(id) DO UPDATE SET
                    task_id = COALESCE(excluded.task_id, computer_use_traces.task_id),
                    target_process_name = excluded.target_process_name,
                    target_window_title = excluded.target_window_title,
                    target_hwnd_hex = excluded.target_hwnd_hex,
                    logical_x = excluded.logical_x,
                    logical_y = excluded.logical_y,
                    physical_x = excluded.physical_x,
                    physical_y = excluded.physical_y,
                    dpi_scale = excluded.dpi_scale,
                    control_name = excluded.control_name,
                    control_type = excluded.control_type,
                    automation_id = excluded.automation_id,
                    screenshot_png_rel_path = COALESCE(excluded.screenshot_png_rel_path, computer_use_traces.screenshot_png_rel_path),
                    screenshot_sha256 = COALESCE(excluded.screenshot_sha256, computer_use_traces.screenshot_sha256),
                    indicator_visible = excluded.indicator_visible,
                    status = excluded.status,
                    error_code = excluded.error_code,
                    summary = excluded.summary,
                    details_json = excluded.details_json;
                """, tx,
                ("$id", id),
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value),
                ("$tid", (object?)normThreadId ?? DBNull.Value),
                ("$runId", (object?)normAgentRunId ?? DBNull.Value),
                ("$action", trace.ActionKind.Trim()),
                ("$tier", tier),
                ("$proc", trace.TargetProcessName ?? ""),
                ("$title", trace.TargetWindowTitle ?? ""),
                ("$hwnd", trace.TargetHwndHex ?? ""),
                ("$lx", (object?)trace.LogicalX ?? DBNull.Value),
                ("$ly", (object?)trace.LogicalY ?? DBNull.Value),
                ("$px", (object?)trace.PhysicalX ?? DBNull.Value),
                ("$py", (object?)trace.PhysicalY ?? DBNull.Value),
                ("$dpi", dpi),
                ("$ctrlName", trace.ControlName ?? ""),
                ("$ctrlType", trace.ControlType ?? ""),
                ("$autoId", trace.AutomationId ?? ""),
                ("$snapRel", (object?)NormalizeNullableM8(trace.ScreenshotPngRelPath) ?? DBNull.Value),
                ("$snapSha", (object?)NormalizeNullableM8(trace.ScreenshotSha256) ?? DBNull.Value),
                ("$ind", trace.IndicatorVisible ? 1 : 0),
                ("$status", trace.Status.Trim()),
                ("$err", (object?)NormalizeNullableM8(trace.ErrorCode) ?? DBNull.Value),
                ("$summary", trace.Summary ?? ""),
                ("$details", string.IsNullOrWhiteSpace(trace.DetailsJson) ? "{}" : trace.DetailsJson),
                ("$created", created));

            var saved = GetComputerUseTraceInternal(id, tx)!;
            tx.Commit();
            return saved;
        }
    }

    public IReadOnlyList<ComputerUseTraceRecord> ListComputerUseTraces(
        string? projectId = null,
        string? taskId = null,
        int limit = 200)
    {
        string? normProjectId = NormalizeNullableM8(projectId);
        string? normTaskId = NormalizeNullableM8(taskId);
        int clampedLimit = Math.Clamp(limit, 1, 2000);

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, project_id, task_id, thread_id, agent_run_id,
                       action_kind, hierarchy_tier,
                       target_process_name, target_window_title, target_hwnd_hex,
                       logical_x, logical_y, physical_x, physical_y, dpi_scale,
                       control_name, control_type, automation_id,
                       screenshot_png_rel_path, screenshot_sha256,
                       indicator_visible, status, error_code, summary, details_json, created_utc
                FROM computer_use_traces
                WHERE ($pid IS NULL OR project_id = $pid)
                  AND ($taskId IS NULL OR task_id = $taskId)
                ORDER BY created_utc ASC, rowid ASC
                LIMIT $limit;
                """, null,
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value),
                ("$limit", clampedLimit));

            using var reader = cmd.ExecuteReader();
            var list = new List<ComputerUseTraceRecord>();
            while (reader.Read())
                list.Add(ReadComputerUseTraceRow(reader));
            return list;
        }
    }

    // ==================== Host Access Policies, Grants & Journal CRUD ====================

    public HostAccessPolicyRecord GetHostAccessPolicy(string? projectId, string? threadId = null)
    {
        string? normProjectId = NormalizeNullableM8(projectId);
        string? normThreadId = NormalizeNullableM8(threadId);

        lock (_gate)
        {
            return GetHostAccessPolicyInternal(normProjectId, normThreadId, null);
        }
    }

    public HostAccessPolicyRecord SetHostAccessPolicy(
        string? projectId,
        string? threadId,
        HostAccessMode mode,
        bool warningAcknowledged)
    {
        if (mode == HostAccessMode.ElevatedFullAccess && !warningAcknowledged)
        {
            throw new WorkspaceValidationException(
                "elevated_warning_required",
                "Acknowledge the elevated full-access warning before enabling ElevatedFullAccess.");
        }

        string? normProjectId = NormalizeNullableM8(projectId);
        string? normThreadId = NormalizeNullableM8(threadId);
        string scopeKey = BuildHostPolicyScopeKey(normProjectId, normThreadId);
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            EnsureProjectExistsIfSpecifiedInternal(normProjectId, tx);

            Execute("""
                INSERT INTO host_access_policies (scope_key, project_id, thread_id, mode, warning_acknowledged, updated_utc)
                VALUES ($key, $pid, $tid, $mode, $ack, $now)
                ON CONFLICT(scope_key) DO UPDATE SET
                    mode = excluded.mode,
                    warning_acknowledged = excluded.warning_acknowledged,
                    updated_utc = excluded.updated_utc;
                """, tx,
                ("$key", scopeKey),
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$tid", (object?)normThreadId ?? DBNull.Value),
                ("$mode", M8AutomationFormatters.FormatHostAccessMode(mode)),
                ("$ack", warningAcknowledged ? 1 : 0),
                ("$now", now));

            var saved = new HostAccessPolicyRecord(scopeKey, normProjectId, normThreadId, mode, warningAcknowledged, now);
            tx.Commit();
            return saved;
        }
    }

    public HostAccessGrantRecord RecordHostAccessGrant(HostAccessGrantRecord grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        string id = string.IsNullOrWhiteSpace(grant.Id) ? $"hag_{Guid.NewGuid():N}" : grant.Id.Trim();
        string? normProjectId = NormalizeNullableM8(grant.ProjectId);
        string? normThreadId = NormalizeNullableM8(grant.ThreadId);
        string? normTaskId = NormalizeNullableM8(grant.TaskId);
        string? normOpId = NormalizeNullableM8(grant.OperationId);
        if (grant.ScopeKind == HostGrantScopeKind.Task &&
            grant.Decision == WorkGrantDecision.Allow &&
            string.IsNullOrWhiteSpace(normTaskId))
        {
            throw new WorkspaceValidationException("invalid_argument", "A task ID is required when recording a task-scoped host access grant.");
        }

        // Task-scoped grants NEVER persist DestructiveConfirmed; destructive actions always require per-action confirmation.
        bool effDestructiveConfirmed = grant.DestructiveConfirmed && grant.ScopeKind != HostGrantScopeKind.Task;

        string resolvedPath;
        if (grant.ScopeKind == HostGrantScopeKind.ElevatedFullAccess &&
            (string.IsNullOrWhiteSpace(grant.ResolvedHostPath) || grant.ResolvedHostPath.Trim() == "*"))
        {
            resolvedPath = "*";
        }
        else
        {
            if (string.IsNullOrWhiteSpace(grant.ResolvedHostPath))
                throw new WorkspaceValidationException("invalid_argument", "Resolved host path is required for host access grant.");
            resolvedPath = grant.ResolvedHostPath.Trim() == "*"
                ? "*"
                : ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(grant.ResolvedHostPath.Trim()));
        }

        long now = NowUtcMs();
        long created = grant.CreatedUtc > 0 ? grant.CreatedUtc : now;
        long updated = grant.UpdatedUtc > 0 ? grant.UpdatedUtc : now;

        lock (_gate)
        {
            using var tx = BeginTransaction();
            EnsureProjectExistsIfSpecifiedInternal(normProjectId, tx);

            Execute("""
                INSERT INTO host_access_grants (
                    id, project_id, thread_id, task_id, scope_kind, capability, decision,
                    resolved_host_path, operation_id, destructive_confirmed,
                    consumed, revoked, reason, created_utc, updated_utc
                )
                VALUES (
                    $id, $pid, $tid, $taskId, $scope, $cap, $decision,
                    $path, $opId, $destConfirmed,
                    $consumed, $revoked, $reason, $created, $updated
                )
                ON CONFLICT(id) DO UPDATE SET
                    decision = excluded.decision,
                    destructive_confirmed = excluded.destructive_confirmed,
                    consumed = excluded.consumed,
                    revoked = excluded.revoked,
                    reason = excluded.reason,
                    updated_utc = excluded.updated_utc;
                """, tx,
                ("$id", id),
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$tid", (object?)normThreadId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value),
                ("$scope", M8AutomationFormatters.FormatHostGrantScopeKind(grant.ScopeKind)),
                ("$cap", M8AutomationFormatters.FormatHostCapability(grant.Capability)),
                ("$decision", WorkFormatters.FormatGrantDecision(grant.Decision)),
                ("$path", resolvedPath),
                ("$opId", (object?)normOpId ?? DBNull.Value),
                ("$destConfirmed", effDestructiveConfirmed ? 1 : 0),
                ("$consumed", grant.Consumed ? 1 : 0),
                ("$revoked", grant.Revoked ? 1 : 0),
                ("$reason", grant.Reason ?? ""),
                ("$created", created),
                ("$updated", updated));

            var saved = GetHostAccessGrantInternal(id, tx)!;
            tx.Commit();
            return saved;
        }
    }

    public IReadOnlyList<HostAccessGrantRecord> ListHostAccessGrants(string? projectId = null, bool includeRevoked = false)
    {
        string? normProjectId = NormalizeNullableM8(projectId);

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, project_id, thread_id, task_id, scope_kind, capability, decision,
                       resolved_host_path, operation_id, destructive_confirmed,
                       consumed, revoked, reason, created_utc, updated_utc
                FROM host_access_grants
                WHERE ($pid IS NULL OR project_id = $pid OR project_id IS NULL)
                  AND ($incRev = 1 OR revoked = 0)
                ORDER BY created_utc DESC, rowid DESC;
                """, null,
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$incRev", includeRevoked ? 1 : 0));

            using var reader = cmd.ExecuteReader();
            var list = new List<HostAccessGrantRecord>();
            while (reader.Read())
                list.Add(ReadHostAccessGrantRow(reader));
            return list;
        }
    }

    public HostAccessGrantRecord RevokeHostAccessGrant(string grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
            throw new WorkspaceValidationException("invalid_argument", "Host access grant ID is required.");

        string trimmed = grantId.Trim();
        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (GetHostAccessGrantInternal(trimmed, tx) is null)
                throw new WorkspaceNotFoundException("grant_not_found", $"Host access grant '{trimmed}' was not found.");

            long now = NowUtcMs();
            Execute("UPDATE host_access_grants SET revoked = 1, updated_utc = $now WHERE id = $id;",
                tx, ("$now", now), ("$id", trimmed));
            var updated = GetHostAccessGrantInternal(trimmed, tx)!;
            tx.Commit();
            return updated;
        }
    }

    public (WorkGrantDecision? Decision, HostAccessGrantRecord? MatchedGrant) EvaluateAndConsumeHostAccessGrant(
        string? projectId,
        string? threadId,
        HostCapability capability,
        string resolvedHostPath,
        string? operationId = null,
        string? taskId = null)
    {
        if (string.IsNullOrWhiteSpace(resolvedHostPath))
            throw new WorkspaceValidationException("invalid_argument", "Resolved host path is required.");

        string? normProjectId = NormalizeNullableM8(projectId);
        string? normThreadId = NormalizeNullableM8(threadId);
        string? normOpId = NormalizeNullableM8(operationId);
        string? normTaskId = NormalizeNullableM8(taskId);
        string canonicalTarget = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(resolvedHostPath.Trim()));
        string physicalTarget = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalTarget);

        lock (_gate)
        {
            using var tx = BeginTransaction();
            using var cmd = Command("""
                SELECT id, project_id, thread_id, task_id, scope_kind, capability, decision,
                       resolved_host_path, operation_id, destructive_confirmed,
                       consumed, revoked, reason, created_utc, updated_utc
                FROM host_access_grants
                WHERE revoked = 0
                  AND capability = $cap
                  AND (($pid IS NULL AND project_id IS NULL) OR ($pid IS NOT NULL AND (project_id = $pid OR project_id IS NULL)))
                ORDER BY created_utc DESC, rowid DESC;
                """, tx,
                ("$cap", M8AutomationFormatters.FormatHostCapability(capability)),
                ("$pid", (object?)normProjectId ?? DBNull.Value));

            var grants = new List<HostAccessGrantRecord>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    grants.Add(ReadHostAccessGrantRow(reader));
            }

            var matching = new List<HostAccessGrantRecord>();
            foreach (var g in grants)
            {
                if (g.ThreadId is not null && !string.Equals(g.ThreadId, normThreadId, StringComparison.Ordinal))
                    continue;

                if (g.ScopeKind == HostGrantScopeKind.Task &&
                    (string.IsNullOrWhiteSpace(normTaskId) ||
                     string.IsNullOrWhiteSpace(g.TaskId) ||
                     !string.Equals(g.TaskId, normTaskId, StringComparison.Ordinal)))
                {
                    continue;
                }

                if (g.ScopeKind == HostGrantScopeKind.Once && g.Decision == WorkGrantDecision.Allow && g.Consumed)
                    continue;

                if (g.ScopeKind == HostGrantScopeKind.Once &&
                    g.OperationId is not null &&
                    normOpId is not null &&
                    !string.Equals(g.OperationId, normOpId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (DoesHostGrantCoverTarget(g, canonicalTarget, physicalTarget))
                    matching.Add(g);
            }

            // Deny ALWAYS takes precedence over Allow AND over Task/Directory/ElevatedFullAccess!
            var deny = matching.FirstOrDefault(static g => g.Decision == WorkGrantDecision.Deny);
            if (deny is not null)
            {
                tx.Commit();
                return (WorkGrantDecision.Deny, deny);
            }

            var allow = matching.FirstOrDefault(g => g.ScopeKind == HostGrantScopeKind.Once && g.OperationId is not null && string.Equals(g.OperationId, normOpId, StringComparison.Ordinal))
                ?? matching.FirstOrDefault(static g => g.ScopeKind == HostGrantScopeKind.Task)
                ?? matching.FirstOrDefault(static g => g.ScopeKind == HostGrantScopeKind.Directory)
                ?? matching.FirstOrDefault(static g => g.ScopeKind == HostGrantScopeKind.ElevatedFullAccess)
                ?? matching.FirstOrDefault(static g => g.ScopeKind == HostGrantScopeKind.Once);

            if (allow is not null)
            {
                if (allow.ScopeKind == HostGrantScopeKind.Once)
                {
                    long now = NowUtcMs();
                    Execute("UPDATE host_access_grants SET consumed = 1, updated_utc = $now WHERE id = $id;",
                        tx, ("$now", now), ("$id", allow.Id));
                    allow = GetHostAccessGrantInternal(allow.Id, tx)!;
                }

                tx.Commit();
                return (WorkGrantDecision.Allow, allow);
            }

            var policy = GetHostAccessPolicyInternal(normProjectId, normThreadId, tx);
            if (policy.Mode == HostAccessMode.ElevatedFullAccess && policy.WarningAcknowledged)
            {
                var synthetic = new HostAccessGrantRecord(
                    Id: $"policy_{policy.ScopeKey}",
                    ProjectId: normProjectId,
                    ThreadId: normThreadId,
                    TaskId: null,
                    ScopeKind: HostGrantScopeKind.ElevatedFullAccess,
                    Capability: capability,
                    Decision: WorkGrantDecision.Allow,
                    ResolvedHostPath: "*",
                    OperationId: normOpId,
                    DestructiveConfirmed: false,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Allowed by acknowledged ElevatedFullAccess policy.",
                    CreatedUtc: policy.UpdatedUtc,
                    UpdatedUtc: policy.UpdatedUtc);
                tx.Commit();
                return (WorkGrantDecision.Allow, synthetic);
            }

            tx.Commit();
            return (null, null);
        }
    }

    public HostActionJournalRecord UpsertHostActionJournal(HostActionJournalRecord entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.Category))
            throw new WorkspaceValidationException("invalid_argument", "Host action journal category is required.");
        if (string.IsNullOrWhiteSpace(entry.ActionKind))
            throw new WorkspaceValidationException("invalid_argument", "Host action journal action kind is required.");
        if (string.IsNullOrWhiteSpace(entry.Status))
            throw new WorkspaceValidationException("invalid_argument", "Host action journal status is required.");

        string id = string.IsNullOrWhiteSpace(entry.Id) ? $"haj_{Guid.NewGuid():N}" : entry.Id.Trim();
        string opId = string.IsNullOrWhiteSpace(entry.OperationId) ? $"op_{Guid.NewGuid():N}" : entry.OperationId.Trim();
        string? normProjectId = NormalizeNullableM8(entry.ProjectId);
        string? normTaskId = NormalizeNullableM8(entry.TaskId);
        string? normStepId = NormalizeNullableM8(entry.StepId);
        string? normThreadId = NormalizeNullableM8(entry.ThreadId);
        long now = NowUtcMs();
        long created = entry.CreatedUtc > 0 ? entry.CreatedUtc : now;
        long updated = entry.UpdatedUtc > 0 ? entry.UpdatedUtc : now;

        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (normProjectId is not null && GetProjectInternal(normProjectId, tx) is null)
            {
                // If an unbound/invalid projectId was supplied during a blocked guard audit log, throw project_not_found cleanly
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{normProjectId}' was not found.");
            }

            Execute("""
                INSERT INTO host_action_journal (
                    id, project_id, task_id, step_id, thread_id, operation_id,
                    category, action_kind, target_path, secondary_path,
                    working_directory, command_text, expected_effects, is_destructive,
                    grant_id, approval_id, staging_path, undo_backup_path,
                    pid, exit_code, stdout, stderr, output_truncated,
                    source_sha256, result_sha256, status, error_code, summary,
                    created_utc, updated_utc
                )
                VALUES (
                    $id, $pid, $taskId, $stepId, $tid, $opId,
                    $cat, $action, $target, $sec,
                    $cwd, $cmd, $effects, $dest,
                    $grantId, $appId, $staging, $undo,
                    $procPid, $exitCode, $stdout, $stderr, $trunc,
                    $srcSha, $resSha, $status, $err, $summary,
                    $created, $updated
                )
                ON CONFLICT(id) DO UPDATE SET
                    task_id = COALESCE(excluded.task_id, host_action_journal.task_id),
                    step_id = COALESCE(excluded.step_id, host_action_journal.step_id),
                    grant_id = COALESCE(excluded.grant_id, host_action_journal.grant_id),
                    approval_id = COALESCE(excluded.approval_id, host_action_journal.approval_id),
                    staging_path = COALESCE(excluded.staging_path, host_action_journal.staging_path),
                    undo_backup_path = COALESCE(excluded.undo_backup_path, host_action_journal.undo_backup_path),
                    pid = COALESCE(excluded.pid, host_action_journal.pid),
                    exit_code = excluded.exit_code,
                    stdout = excluded.stdout,
                    stderr = excluded.stderr,
                    output_truncated = excluded.output_truncated,
                    source_sha256 = COALESCE(excluded.source_sha256, host_action_journal.source_sha256),
                    result_sha256 = COALESCE(excluded.result_sha256, host_action_journal.result_sha256),
                    status = excluded.status,
                    error_code = excluded.error_code,
                    summary = excluded.summary,
                    updated_utc = excluded.updated_utc;
                """, tx,
                ("$id", id),
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value),
                ("$stepId", (object?)normStepId ?? DBNull.Value),
                ("$tid", (object?)normThreadId ?? DBNull.Value),
                ("$opId", opId),
                ("$cat", entry.Category.Trim()),
                ("$action", entry.ActionKind.Trim()),
                ("$target", entry.TargetPath ?? ""),
                ("$sec", (object?)NormalizeNullableM8(entry.SecondaryPath) ?? DBNull.Value),
                ("$cwd", entry.WorkingDirectory ?? ""),
                ("$cmd", entry.CommandText ?? ""),
                ("$effects", entry.ExpectedEffects ?? ""),
                ("$dest", entry.IsDestructive ? 1 : 0),
                ("$grantId", (object?)NormalizeNullableM8(entry.GrantId) ?? DBNull.Value),
                ("$appId", (object?)NormalizeNullableM8(entry.ApprovalId) ?? DBNull.Value),
                ("$staging", (object?)NormalizeNullableM8(entry.StagingPath) ?? DBNull.Value),
                ("$undo", (object?)NormalizeNullableM8(entry.UndoBackupPath) ?? DBNull.Value),
                ("$procPid", (object?)entry.Pid ?? DBNull.Value),
                ("$exitCode", (object?)entry.ExitCode ?? DBNull.Value),
                ("$stdout", entry.Stdout ?? ""),
                ("$stderr", entry.Stderr ?? ""),
                ("$trunc", entry.OutputTruncated ? 1 : 0),
                ("$srcSha", (object?)NormalizeNullableM8(entry.SourceSha256) ?? DBNull.Value),
                ("$resSha", (object?)NormalizeNullableM8(entry.ResultSha256) ?? DBNull.Value),
                ("$status", entry.Status.Trim()),
                ("$err", (object?)NormalizeNullableM8(entry.ErrorCode) ?? DBNull.Value),
                ("$summary", entry.Summary ?? ""),
                ("$created", created),
                ("$updated", updated));

            var saved = GetHostActionJournalInternal(id, tx)!;
            tx.Commit();
            return saved;
        }
    }

    public HostActionJournalRecord? GetHostActionJournal(string journalId)
    {
        if (string.IsNullOrWhiteSpace(journalId))
            return null;

        lock (_gate)
        {
            return GetHostActionJournalInternal(journalId.Trim(), null);
        }
    }

    public HostActionJournalRecord RequireHostActionJournal(string journalId)
    {
        if (string.IsNullOrWhiteSpace(journalId))
            throw new WorkspaceValidationException("invalid_argument", "Host action journal ID is required.");

        string trimmed = journalId.Trim();
        lock (_gate)
        {
            return GetHostActionJournalInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("journal_not_found", $"Host action journal '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<HostActionJournalRecord> ListHostActionJournal(
        string? projectId = null,
        string? taskId = null,
        string? category = null,
        int limit = 200)
    {
        string? normProjectId = NormalizeNullableM8(projectId);
        string? normTaskId = NormalizeNullableM8(taskId);
        string? normCategory = NormalizeNullableM8(category);
        int clampedLimit = Math.Clamp(limit, 1, 2000);

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, project_id, task_id, step_id, thread_id, operation_id,
                       category, action_kind, target_path, secondary_path,
                       working_directory, command_text, expected_effects, is_destructive,
                       grant_id, approval_id, staging_path, undo_backup_path,
                       pid, exit_code, stdout, stderr, output_truncated,
                       source_sha256, result_sha256, status, error_code, summary,
                       created_utc, updated_utc
                FROM host_action_journal
                WHERE ($pid IS NULL OR project_id = $pid)
                  AND ($taskId IS NULL OR task_id = $taskId)
                  AND ($cat IS NULL OR category = $cat)
                ORDER BY created_utc ASC, rowid ASC
                LIMIT $limit;
                """, null,
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value),
                ("$cat", (object?)normCategory ?? DBNull.Value),
                ("$limit", clampedLimit));

            using var reader = cmd.ExecuteReader();
            var list = new List<HostActionJournalRecord>();
            while (reader.Read())
                list.Add(ReadHostActionJournalRow(reader));
            return list;
        }
    }

    // ==================== Voice Settings & Crash Reconciliation ====================

    public VoiceInputSettingsRecord GetVoiceInputSettings(string profileKey = "default")
    {
        string key = string.IsNullOrWhiteSpace(profileKey) ? "default" : profileKey.Trim();

        lock (_gate)
        {
            return GetVoiceInputSettingsInternal(key, null);
        }
    }

    public VoiceInputSettingsRecord UpsertVoiceInputSettings(VoiceInputSettingsRecord settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string key = string.IsNullOrWhiteSpace(settings.ProfileKey) ? "default" : settings.ProfileKey.Trim();
        string deviceId = string.IsNullOrWhiteSpace(settings.SelectedDeviceId) ? "default" : settings.SelectedDeviceId.Trim();
        string deviceName = string.IsNullOrWhiteSpace(settings.SelectedDeviceName) ? "System default microphone" : settings.SelectedDeviceName.Trim();
        int silenceMs = Math.Clamp(settings.SilenceTimeoutMs, 250, 300_000);
        int maxRecordMs = Math.Clamp(settings.MaxRecordMs, 500, 600_000);
        long now = settings.UpdatedUtc > 0 ? settings.UpdatedUtc : NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            Execute("""
                INSERT INTO voice_input_settings (
                    profile_key, selected_device_id, selected_device_name,
                    transcription_mode, provider_connection_id,
                    disclosure_acknowledged_local, disclosure_acknowledged_provider,
                    silence_timeout_ms, max_record_ms, updated_utc
                )
                VALUES (
                    $key, $devId, $devName,
                    $mode, $connId,
                    $ackLocal, $ackProv,
                    $silenceMs, $maxMs, $now
                )
                ON CONFLICT(profile_key) DO UPDATE SET
                    selected_device_id = excluded.selected_device_id,
                    selected_device_name = excluded.selected_device_name,
                    transcription_mode = excluded.transcription_mode,
                    provider_connection_id = excluded.provider_connection_id,
                    disclosure_acknowledged_local = excluded.disclosure_acknowledged_local,
                    disclosure_acknowledged_provider = excluded.disclosure_acknowledged_provider,
                    silence_timeout_ms = excluded.silence_timeout_ms,
                    max_record_ms = excluded.max_record_ms,
                    updated_utc = excluded.updated_utc;
                """, tx,
                ("$key", key),
                ("$devId", deviceId),
                ("$devName", deviceName),
                ("$mode", M8AutomationFormatters.FormatVoiceTranscriptionMode(settings.TranscriptionMode)),
                ("$connId", (object?)NormalizeNullableM8(settings.ProviderConnectionId) ?? DBNull.Value),
                ("$ackLocal", settings.DisclosureAcknowledgedLocal ? 1 : 0),
                ("$ackProv", settings.DisclosureAcknowledgedProvider ? 1 : 0),
                ("$silenceMs", silenceMs),
                ("$maxMs", maxRecordMs),
                ("$now", now));

            var saved = GetVoiceInputSettingsInternal(key, tx);
            tx.Commit();
            return saved;
        }
    }

    public int ReconcileOrphanedM8State(
        string? projectId = null,
        string? taskId = null,
        Func<int, bool>? isProcessAlive = null)
    {
        string? normProjectId = NormalizeNullableM8(projectId);
        string? normTaskId = NormalizeNullableM8(taskId);
        var aliveCheck = isProcessAlive ?? ConnectorProcessContainment.IsOsProcessAlive;
        int count = 0;

        lock (_gate)
        {
            long now = NowUtcMs();
            using var tx = BeginTransaction();

            // 1. Stale running host_action_journal rows whose PID is absent or dead -> interrupted
            var runningJournalIds = new List<(string Id, int? Pid)>();
            using (var cmd = Command("""
                SELECT id, pid
                FROM host_action_journal
                WHERE status = 'running'
                  AND ($pid IS NULL OR project_id = $pid)
                  AND ($taskId IS NULL OR task_id = $taskId);
                """, tx,
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value)))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    runningJournalIds.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt32(1)));
                }
            }

            foreach (var (jId, procPid) in runningJournalIds)
            {
                if (procPid is { } p && aliveCheck(p))
                    continue;

                count += Execute("""
                    UPDATE host_action_journal
                    SET status = 'interrupted',
                        error_code = COALESCE(error_code, 'interrupted'),
                        summary = CASE WHEN summary = '' THEN 'Interrupted before completion.' ELSE summary END,
                        updated_utc = $now
                    WHERE id = $id AND status = 'running';
                    """, tx, ("$now", now), ("$id", jId));
            }

            // 2. Stale running computer_use_traces -> interrupted
            count += Execute("""
                UPDATE computer_use_traces
                SET status = 'interrupted',
                    error_code = COALESCE(error_code, 'interrupted'),
                    summary = CASE WHEN summary = '' THEN 'Interrupted before completion.' ELSE summary END
                WHERE status = 'running'
                  AND ($pid IS NULL OR project_id = $pid)
                  AND ($taskId IS NULL OR task_id = $taskId);
                """, tx,
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value));

            // 3. Dead-PID browser_sessions in connected / takeover_active -> disconnected
            var activeSessions = new List<(string Id, int? BrowserPid)>();
            using (var bCmd = Command("""
                SELECT id, browser_pid
                FROM browser_sessions
                WHERE status IN ('connected', 'takeover_active')
                  AND ($pid IS NULL OR project_id = $pid);
                """, tx, ("$pid", (object?)normProjectId ?? DBNull.Value)))
            using (var reader = bCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    activeSessions.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt32(1)));
                }
            }

            foreach (var (sid, bPid) in activeSessions)
            {
                if (bPid is { } pidVal && !aliveCheck(pidVal))
                {
                    count += Execute("""
                        UPDATE browser_sessions
                        SET status = 'disconnected',
                            last_error_code = 'browser_process_exited',
                            last_error_message = 'Managed browser process is no longer running.',
                            updated_utc = $now
                        WHERE id = $id AND status IN ('connected', 'takeover_active');
                        """, tx, ("$now", now), ("$id", sid));
                }
            }

            tx.Commit();
            return count;
        }
    }

    public int MarkRunningM8EntriesStopped(string reason = "emergency_stop", string? projectId = null, string? taskId = null)
    {
        string? normProjectId = NormalizeNullableM8(projectId);
        string? normTaskId = NormalizeNullableM8(taskId);
        string safeCode = string.IsNullOrWhiteSpace(reason) ? "emergency_stop" : reason.Trim();

        lock (_gate)
        {
            if (_disposed)
                return 0;

            long now = NowUtcMs();
            using var tx = BeginTransaction();
            int changed = 0;

            changed += Execute("""
                UPDATE host_action_journal
                SET status = 'stopped',
                    error_code = $code,
                    summary = 'Stopped by user emergency stop.',
                    updated_utc = $now
                WHERE status = 'running'
                  AND ($pid IS NULL OR project_id = $pid)
                  AND ($taskId IS NULL OR task_id = $taskId);
                """, tx,
                ("$code", safeCode),
                ("$now", now),
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value));

            changed += Execute("""
                UPDATE computer_use_traces
                SET status = 'stopped',
                    error_code = $code,
                    indicator_visible = 0,
                    summary = 'Stopped by user emergency stop.'
                WHERE status = 'running'
                  AND ($pid IS NULL OR project_id = $pid)
                  AND ($taskId IS NULL OR task_id = $taskId);
                """, tx,
                ("$code", safeCode),
                ("$pid", (object?)normProjectId ?? DBNull.Value),
                ("$taskId", (object?)normTaskId ?? DBNull.Value));

            tx.Commit();
            return changed;
        }
    }

    // ==================== Internal Mirrored PowerShell Command Run Sync ====================

    internal WorkCommandRun? SyncMirroredPowerShellCommandRun(
        string commandRunId,
        WorkCommandStatus status,
        int? pid,
        int? exitCode,
        string stdout,
        string stderr,
        bool outputTruncated,
        bool timedOut,
        bool cancelled,
        long durationMs,
        string? errorCode,
        string? grantId,
        long? startedUtc = null,
        long? completedUtc = null,
        bool incrementExecutionCount = false)
    {
        if (string.IsNullOrWhiteSpace(commandRunId))
            return null;

        string trimmedId = commandRunId.Trim();
        lock (_gate)
        {
            if (_disposed)
                return null;

            using var tx = BeginTransaction();
            var existing = GetWorkCommandRunInternal(trimmedId, tx);
            if (existing is null)
            {
                tx.Commit();
                return null;
            }

            string statusText = WorkFormatters.FormatCommandStatus(status);
            Execute("""
                UPDATE work_command_runs
                SET status = $status,
                    grant_id = COALESCE($grantId, grant_id),
                    pid = COALESCE($pid, pid),
                    exit_code = $exitCode,
                    stdout = $stdout,
                    stderr = $stderr,
                    output_truncated = $trunc,
                    timed_out = $timedOut,
                    cancelled = $cancelled,
                    duration_ms = $duration,
                    execution_count = execution_count + $incExec,
                    error_code = $err,
                    started_utc = COALESCE($started, started_utc),
                    completed_utc = COALESCE($completed, completed_utc)
                WHERE id = $id;
                """, tx,
                ("$status", statusText),
                ("$grantId", (object?)NormalizeNullableM8(grantId) ?? DBNull.Value),
                ("$pid", (object?)pid ?? DBNull.Value),
                ("$exitCode", (object?)exitCode ?? DBNull.Value),
                ("$stdout", stdout ?? ""),
                ("$stderr", stderr ?? ""),
                ("$trunc", outputTruncated ? 1 : 0),
                ("$timedOut", timedOut ? 1 : 0),
                ("$cancelled", cancelled ? 1 : 0),
                ("$duration", Math.Max(0, durationMs)),
                ("$incExec", incrementExecutionCount ? 1 : 0),
                ("$err", (object?)NormalizeNullableM8(errorCode) ?? DBNull.Value),
                ("$started", (object?)startedUtc ?? DBNull.Value),
                ("$completed", (object?)completedUtc ?? DBNull.Value),
                ("$id", trimmedId));

            var updated = GetWorkCommandRunInternal(trimmedId, tx);
            tx.Commit();
            return updated;
        }
    }

    internal HostActionJournalRecord? FindHostActionJournalByOperationId(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId))
            return null;

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, project_id, task_id, step_id, thread_id, operation_id,
                       category, action_kind, target_path, secondary_path,
                       working_directory, command_text, expected_effects, is_destructive,
                       grant_id, approval_id, staging_path, undo_backup_path,
                       pid, exit_code, stdout, stderr, output_truncated,
                       source_sha256, result_sha256, status, error_code, summary,
                       created_utc, updated_utc
                FROM host_action_journal
                WHERE operation_id = $opId
                ORDER BY created_utc DESC, rowid DESC
                LIMIT 1;
                """, null, ("$opId", operationId.Trim()));
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? ReadHostActionJournalRow(reader) : null;
        }
    }

    // ==================== Private Row Readers & Matching Helpers ====================

    private void EnsureProjectExistsIfSpecifiedInternal(string? projectId, SqliteTransaction? tx)
    {
        if (projectId is not null && GetProjectInternal(projectId, tx) is null)
            throw new WorkspaceNotFoundException("project_not_found", $"Project '{projectId}' was not found.");
    }

    private BrowserSessionRecord? GetBrowserSessionInternal(string id, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, project_id, thread_id, profile_name, user_data_dir, browser_executable,
                   cdp_endpoint_url, cdp_port, browser_pid, is_managed_process, status,
                   active_tab_id, active_url, active_title, takeover_reason,
                   pending_approval_id, pending_submission_json,
                   last_snapshot_png_rel_path, last_snapshot_sha256,
                   last_error_code, last_error_message, created_utc, updated_utc
            FROM browser_sessions
            WHERE id = $id;
            """, tx, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadBrowserSessionRow(reader) : null;
    }

    private ComputerUseGrantRecord? GetComputerUseGrantInternal(string id, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, project_id, thread_id, task_id, scope_kind, decision,
                   process_name, executable_path, window_title_pattern, hwnd_hex,
                   operation_id, consumed, revoked, reason, created_utc, updated_utc
            FROM computer_use_grants
            WHERE id = $id;
            """, tx, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadComputerUseGrantRow(reader) : null;
    }

    private ComputerUseTraceRecord? GetComputerUseTraceInternal(string id, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, thread_id, agent_run_id,
                   action_kind, hierarchy_tier,
                   target_process_name, target_window_title, target_hwnd_hex,
                   logical_x, logical_y, physical_x, physical_y, dpi_scale,
                   control_name, control_type, automation_id,
                   screenshot_png_rel_path, screenshot_sha256,
                   indicator_visible, status, error_code, summary, details_json, created_utc
            FROM computer_use_traces
            WHERE id = $id;
            """, tx, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadComputerUseTraceRow(reader) : null;
    }

    private HostAccessPolicyRecord GetHostAccessPolicyInternal(string? projectId, string? threadId, SqliteTransaction? tx)
    {
        if (threadId is not null)
        {
            string threadKey = BuildHostPolicyScopeKey(projectId, threadId);
            if (TryReadHostPolicyByKeyInternal(threadKey, tx) is { } threadPolicy)
                return threadPolicy;
        }

        string projectKey = BuildHostPolicyScopeKey(projectId, null);
        if (TryReadHostPolicyByKeyInternal(projectKey, tx) is { } projPolicy)
            return projPolicy;

        if (projectId is not null)
        {
            string globalKey = BuildHostPolicyScopeKey(null, null);
            if (TryReadHostPolicyByKeyInternal(globalKey, tx) is { } globalPolicy)
                return globalPolicy;
        }

        return new HostAccessPolicyRecord(
            ScopeKey: BuildHostPolicyScopeKey(projectId, threadId),
            ProjectId: projectId,
            ThreadId: threadId,
            Mode: HostAccessMode.ScopedGrants,
            WarningAcknowledged: false,
            UpdatedUtc: 0);
    }

    private HostAccessPolicyRecord? TryReadHostPolicyByKeyInternal(string scopeKey, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT scope_key, project_id, thread_id, mode, warning_acknowledged, updated_utc
            FROM host_access_policies
            WHERE scope_key = $key;
            """, tx, ("$key", scopeKey));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        return new HostAccessPolicyRecord(
            ScopeKey: reader.GetString(0),
            ProjectId: reader.IsDBNull(1) ? null : reader.GetString(1),
            ThreadId: reader.IsDBNull(2) ? null : reader.GetString(2),
            Mode: M8AutomationFormatters.ParseHostAccessMode(reader.GetString(3)),
            WarningAcknowledged: reader.GetInt64(4) != 0,
            UpdatedUtc: reader.GetInt64(5));
    }

    private HostAccessGrantRecord? GetHostAccessGrantInternal(string id, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, project_id, thread_id, task_id, scope_kind, capability, decision,
                   resolved_host_path, operation_id, destructive_confirmed,
                   consumed, revoked, reason, created_utc, updated_utc
            FROM host_access_grants
            WHERE id = $id;
            """, tx, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadHostAccessGrantRow(reader) : null;
    }

    private HostActionJournalRecord? GetHostActionJournalInternal(string id, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, step_id, thread_id, operation_id,
                   category, action_kind, target_path, secondary_path,
                   working_directory, command_text, expected_effects, is_destructive,
                   grant_id, approval_id, staging_path, undo_backup_path,
                   pid, exit_code, stdout, stderr, output_truncated,
                   source_sha256, result_sha256, status, error_code, summary,
                   created_utc, updated_utc
            FROM host_action_journal
            WHERE id = $id;
            """, tx, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadHostActionJournalRow(reader) : null;
    }

    private VoiceInputSettingsRecord GetVoiceInputSettingsInternal(string profileKey, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT profile_key, selected_device_id, selected_device_name,
                   transcription_mode, provider_connection_id,
                   disclosure_acknowledged_local, disclosure_acknowledged_provider,
                   silence_timeout_ms, max_record_ms, updated_utc
            FROM voice_input_settings
            WHERE profile_key = $key;
            """, tx, ("$key", profileKey));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return new VoiceInputSettingsRecord(
                ProfileKey: profileKey,
                SelectedDeviceId: "default",
                SelectedDeviceName: "System default microphone",
                TranscriptionMode: VoiceTranscriptionMode.Local,
                ProviderConnectionId: null,
                DisclosureAcknowledgedLocal: false,
                DisclosureAcknowledgedProvider: false,
                SilenceTimeoutMs: 8000,
                MaxRecordMs: 60000,
                UpdatedUtc: 0);
        }

        return new VoiceInputSettingsRecord(
            ProfileKey: reader.GetString(0),
            SelectedDeviceId: reader.GetString(1),
            SelectedDeviceName: reader.GetString(2),
            TranscriptionMode: M8AutomationFormatters.ParseVoiceTranscriptionMode(reader.GetString(3)),
            ProviderConnectionId: reader.IsDBNull(4) ? null : reader.GetString(4),
            DisclosureAcknowledgedLocal: reader.GetInt64(5) != 0,
            DisclosureAcknowledgedProvider: reader.GetInt64(6) != 0,
            SilenceTimeoutMs: reader.GetInt32(7),
            MaxRecordMs: reader.GetInt32(8),
            UpdatedUtc: reader.GetInt64(9));
    }

    private static bool DoesComputerUseGrantCoverTarget(
        ComputerUseGrantRecord grant,
        string targetHwndHex,
        string targetProcessName,
        string targetExePath)
    {
        switch (grant.ScopeKind)
        {
            case ComputerUseGrantScopeKind.FullDesktop:
                return true;

            case ComputerUseGrantScopeKind.ProcessExecutable:
                if (!string.IsNullOrWhiteSpace(grant.ExecutablePath) && !string.IsNullOrWhiteSpace(targetExePath))
                {
                    return ScopedFileExplorer.PathsEqual(grant.ExecutablePath, targetExePath);
                }

                if (!string.IsNullOrWhiteSpace(grant.ProcessName) && !string.IsNullOrWhiteSpace(targetProcessName))
                {
                    return ProcessNamesMatch(grant.ProcessName, targetProcessName);
                }

                return false;

            case ComputerUseGrantScopeKind.AppWindow:
                bool hasHwnd = !string.IsNullOrWhiteSpace(grant.HwndHex);
                bool hasProc = !string.IsNullOrWhiteSpace(grant.ProcessName);
                if (!hasHwnd && !hasProc)
                    return false;
                if (hasHwnd && !HwndHexEquals(grant.HwndHex, targetHwndHex))
                    return false;
                if (hasProc && !string.IsNullOrWhiteSpace(targetProcessName) && !ProcessNamesMatch(grant.ProcessName, targetProcessName))
                    return false;
                return true;

            case ComputerUseGrantScopeKind.Task:
                if (!string.IsNullOrWhiteSpace(grant.ExecutablePath) && !string.IsNullOrWhiteSpace(targetExePath))
                    return ScopedFileExplorer.PathsEqual(grant.ExecutablePath, targetExePath);
                if (!string.IsNullOrWhiteSpace(grant.ProcessName) &&
                    !string.Equals(grant.ProcessName.Trim(), "*", StringComparison.Ordinal))
                {
                    return !string.IsNullOrWhiteSpace(targetProcessName) && ProcessNamesMatch(grant.ProcessName, targetProcessName);
                }
                if (!string.IsNullOrWhiteSpace(grant.HwndHex))
                    return HwndHexEquals(grant.HwndHex, targetHwndHex);
                return true;

            case ComputerUseGrantScopeKind.Once:
                if (!string.IsNullOrWhiteSpace(grant.HwndHex) && !HwndHexEquals(grant.HwndHex, targetHwndHex))
                    return false;
                if (!string.IsNullOrWhiteSpace(grant.ExecutablePath) &&
                    !string.IsNullOrWhiteSpace(targetExePath) &&
                    !ScopedFileExplorer.PathsEqual(grant.ExecutablePath, targetExePath))
                {
                    return false;
                }
                if (!string.IsNullOrWhiteSpace(grant.ProcessName) &&
                    !string.IsNullOrWhiteSpace(targetProcessName) &&
                    !ProcessNamesMatch(grant.ProcessName, targetProcessName))
                {
                    return false;
                }
                return true;

            default:
                return false;
        }
    }

    private static bool DoesHostGrantCoverTarget(
        HostAccessGrantRecord grant,
        string canonicalTarget,
        string physicalTarget)
    {
        if (grant.ResolvedHostPath == "*")
            return grant.ScopeKind is HostGrantScopeKind.ElevatedFullAccess or HostGrantScopeKind.Once or HostGrantScopeKind.Task;

        string grantRoot = ScopedFileExplorer.TrimTrailingSeparator(grant.ResolvedHostPath);
        string physicalGrantRoot = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(grantRoot);

        if (grant.Decision == WorkGrantDecision.Deny)
        {
            return ScopedFileExplorer.IsSameOrDescendantPath(canonicalTarget, grantRoot) ||
                   ScopedFileExplorer.IsSameOrDescendantPath(physicalTarget, grantRoot) ||
                   ScopedFileExplorer.IsSameOrDescendantPath(physicalTarget, physicalGrantRoot);
        }

        if (grant.ScopeKind == HostGrantScopeKind.ElevatedFullAccess)
            return true;

        bool lexicalMatch = ScopedFileExplorer.IsSameOrDescendantPath(canonicalTarget, grantRoot);
        if (!lexicalMatch)
            return false;

        // Ensure a reparse point inside a granted directory cannot silently escape to an ungranted target folder
        bool physicalStaysInside =
            ScopedFileExplorer.IsSameOrDescendantPath(physicalTarget, physicalGrantRoot) ||
            ScopedFileExplorer.IsSameOrDescendantPath(physicalTarget, grantRoot);
        return physicalStaysInside;
    }

    private static bool HwndHexEquals(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;
        try
        {
            return M8AutomationFormatters.ParseHwnd(left) == M8AutomationFormatters.ParseHwnd(right);
        }
        catch
        {
            return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool ProcessNamesMatch(string left, string right)
    {
        static string StripExe(string s) =>
            s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? s[..^4] : s;

        return string.Equals(StripExe(left.Trim()), StripExe(right.Trim()), StringComparison.OrdinalIgnoreCase);
    }

    private static string BuildHostPolicyScopeKey(string? projectId, string? threadId)
    {
        string p = projectId ?? "__rootless__";
        return threadId is null ? $"project:{p}" : $"thread:{p}:{threadId}";
    }

    private static string? NormalizeNullableM8(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static BrowserSessionRecord ReadBrowserSessionRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        ProjectId: r.IsDBNull(1) ? null : r.GetString(1),
        ThreadId: r.IsDBNull(2) ? null : r.GetString(2),
        ProfileName: r.GetString(3),
        UserDataDir: r.GetString(4),
        BrowserExecutable: r.GetString(5),
        CdpEndpointUrl: r.GetString(6),
        CdpPort: r.GetInt32(7),
        BrowserPid: r.IsDBNull(8) ? null : r.GetInt32(8),
        IsManagedProcess: r.GetInt64(9) != 0,
        Status: M8AutomationFormatters.ParseBrowserSessionStatus(r.GetString(10)),
        ActiveTabId: r.IsDBNull(11) ? null : r.GetString(11),
        ActiveUrl: r.GetString(12),
        ActiveTitle: r.GetString(13),
        TakeoverReason: r.IsDBNull(14) ? null : r.GetString(14),
        PendingApprovalId: r.IsDBNull(15) ? null : r.GetString(15),
        PendingSubmissionJson: r.IsDBNull(16) ? null : r.GetString(16),
        LastSnapshotPngRelPath: r.IsDBNull(17) ? null : r.GetString(17),
        LastSnapshotSha256: r.IsDBNull(18) ? null : r.GetString(18),
        LastErrorCode: r.IsDBNull(19) ? null : r.GetString(19),
        LastErrorMessage: r.IsDBNull(20) ? null : r.GetString(20),
        CreatedUtc: r.GetInt64(21),
        UpdatedUtc: r.GetInt64(22));

    private static BrowserNavigationEntryRecord ReadBrowserNavigationRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        SessionId: r.GetString(1),
        TabId: r.GetString(2),
        Ordinal: r.GetInt32(3),
        Url: r.GetString(4),
        Title: r.GetString(5),
        TransitionKind: r.GetString(6),
        DomSummary: r.GetString(7),
        SnapshotPngRelPath: r.IsDBNull(8) ? null : r.GetString(8),
        SnapshotSha256: r.IsDBNull(9) ? null : r.GetString(9),
        SensitiveKind: M8AutomationFormatters.ParseBrowserSensitiveKind(r.GetString(10)),
        CreatedUtc: r.GetInt64(11));

    private static ComputerUseGrantRecord ReadComputerUseGrantRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        ProjectId: r.IsDBNull(1) ? null : r.GetString(1),
        ThreadId: r.IsDBNull(2) ? null : r.GetString(2),
        TaskId: r.IsDBNull(3) ? null : r.GetString(3),
        ScopeKind: M8AutomationFormatters.ParseComputerUseGrantScopeKind(r.GetString(4)),
        Decision: M8AutomationFormatters.ParseComputerUseGrantDecision(r.GetString(5)),
        ProcessName: r.GetString(6),
        ExecutablePath: r.GetString(7),
        WindowTitlePattern: r.GetString(8),
        HwndHex: r.GetString(9),
        OperationId: r.IsDBNull(10) ? null : r.GetString(10),
        Consumed: r.GetInt64(11) != 0,
        Revoked: r.GetInt64(12) != 0,
        Reason: r.GetString(13),
        CreatedUtc: r.GetInt64(14),
        UpdatedUtc: r.GetInt64(15));

    private static ComputerUseTraceRecord ReadComputerUseTraceRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        ProjectId: r.IsDBNull(1) ? null : r.GetString(1),
        TaskId: r.IsDBNull(2) ? null : r.GetString(2),
        ThreadId: r.IsDBNull(3) ? null : r.GetString(3),
        AgentRunId: r.IsDBNull(4) ? null : r.GetString(4),
        ActionKind: r.GetString(5),
        HierarchyTier: r.GetInt32(6),
        TargetProcessName: r.GetString(7),
        TargetWindowTitle: r.GetString(8),
        TargetHwndHex: r.GetString(9),
        LogicalX: r.IsDBNull(10) ? null : r.GetInt32(10),
        LogicalY: r.IsDBNull(11) ? null : r.GetInt32(11),
        PhysicalX: r.IsDBNull(12) ? null : r.GetInt32(12),
        PhysicalY: r.IsDBNull(13) ? null : r.GetInt32(13),
        DpiScale: r.GetDouble(14),
        ControlName: r.GetString(15),
        ControlType: r.GetString(16),
        AutomationId: r.GetString(17),
        ScreenshotPngRelPath: r.IsDBNull(18) ? null : r.GetString(18),
        ScreenshotSha256: r.IsDBNull(19) ? null : r.GetString(19),
        IndicatorVisible: r.GetInt64(20) != 0,
        Status: r.GetString(21),
        ErrorCode: r.IsDBNull(22) ? null : r.GetString(22),
        Summary: r.GetString(23),
        DetailsJson: r.GetString(24),
        CreatedUtc: r.GetInt64(25));

    private static HostAccessGrantRecord ReadHostAccessGrantRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        ProjectId: r.IsDBNull(1) ? null : r.GetString(1),
        ThreadId: r.IsDBNull(2) ? null : r.GetString(2),
        TaskId: r.IsDBNull(3) ? null : r.GetString(3),
        ScopeKind: M8AutomationFormatters.ParseHostGrantScopeKind(r.GetString(4)),
        Capability: M8AutomationFormatters.ParseHostCapability(r.GetString(5)),
        Decision: WorkFormatters.ParseGrantDecision(r.GetString(6)),
        ResolvedHostPath: r.GetString(7),
        OperationId: r.IsDBNull(8) ? null : r.GetString(8),
        DestructiveConfirmed: r.GetInt64(9) != 0,
        Consumed: r.GetInt64(10) != 0,
        Revoked: r.GetInt64(11) != 0,
        Reason: r.GetString(12),
        CreatedUtc: r.GetInt64(13),
        UpdatedUtc: r.GetInt64(14));

    private static HostActionJournalRecord ReadHostActionJournalRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        ProjectId: r.IsDBNull(1) ? null : r.GetString(1),
        TaskId: r.IsDBNull(2) ? null : r.GetString(2),
        StepId: r.IsDBNull(3) ? null : r.GetString(3),
        ThreadId: r.IsDBNull(4) ? null : r.GetString(4),
        OperationId: r.GetString(5),
        Category: r.GetString(6),
        ActionKind: r.GetString(7),
        TargetPath: r.GetString(8),
        SecondaryPath: r.IsDBNull(9) ? null : r.GetString(9),
        WorkingDirectory: r.GetString(10),
        CommandText: r.GetString(11),
        ExpectedEffects: r.GetString(12),
        IsDestructive: r.GetInt64(13) != 0,
        GrantId: r.IsDBNull(14) ? null : r.GetString(14),
        ApprovalId: r.IsDBNull(15) ? null : r.GetString(15),
        StagingPath: r.IsDBNull(16) ? null : r.GetString(16),
        UndoBackupPath: r.IsDBNull(17) ? null : r.GetString(17),
        Pid: r.IsDBNull(18) ? null : r.GetInt32(18),
        ExitCode: r.IsDBNull(19) ? null : r.GetInt32(19),
        Stdout: r.GetString(20),
        Stderr: r.GetString(21),
        OutputTruncated: r.GetInt64(22) != 0,
        SourceSha256: r.IsDBNull(23) ? null : r.GetString(23),
        ResultSha256: r.IsDBNull(24) ? null : r.GetString(24),
        Status: r.GetString(25),
        ErrorCode: r.IsDBNull(26) ? null : r.GetString(26),
        Summary: r.GetString(27),
        CreatedUtc: r.GetInt64(28),
        UpdatedUtc: r.GetInt64(29));
}
