using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Kittex.Core;

public sealed partial class WorkspaceStore
{
    private static readonly JsonSerializerOptions WorkJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly ConcurrentDictionary<Func<string, bool>, byte> _taskOrchestrationChecks = new();

    internal object WorkMutationGate { get; } = new();

    internal void RegisterTaskOrchestrationCheck(Func<string, bool> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        _taskOrchestrationChecks[check] = 1;
    }

    internal void UnregisterTaskOrchestrationCheck(Func<string, bool> check)
    {
        if (check is not null)
            _taskOrchestrationChecks.TryRemove(check, out _);
    }

    private bool IsTaskActivelyOrchestrated(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return false;

        string trimmed = taskId.Trim();
        foreach (var (check, _) in _taskOrchestrationChecks)
        {
            if (check(trimmed))
                return true;
        }

        return false;
    }

    public const int MaxRevisionBlobBytes = 4 * 1024 * 1024;

    public string WorkStagingDirectory => Path.Combine(_profileDirectory, "work-staging");

    public string WorkUndoDirectory => Path.Combine(_profileDirectory, "work-undo");

    public string WorkRevisionsDirectory => Path.Combine(_profileDirectory, "work-revisions");

    private void InitializeWorkSchema(SqliteTransaction transaction)
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS work_tasks (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                thread_id TEXT,
                title TEXT NOT NULL,
                status TEXT NOT NULL CHECK(status IN ('pending', 'running', 'awaiting_approval', 'paused', 'completed', 'cancelled', 'interrupted', 'failed')),
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_work_tasks_project ON work_tasks(project_id, updated_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_work_tasks_thread ON work_tasks(thread_id, updated_utc DESC);

            CREATE TABLE IF NOT EXISTS work_steps (
                id TEXT PRIMARY KEY NOT NULL,
                task_id TEXT NOT NULL REFERENCES work_tasks(id) ON DELETE CASCADE,
                ordinal INTEGER NOT NULL CHECK(ordinal >= 1),
                operation_id TEXT NOT NULL,
                kind TEXT NOT NULL CHECK(kind IN ('read', 'search', 'write', 'command', 'note')),
                title TEXT NOT NULL,
                description TEXT NOT NULL DEFAULT '',
                target_path TEXT,
                arguments_json TEXT,
                status TEXT NOT NULL CHECK(status IN ('pending', 'awaiting_approval', 'running', 'committing', 'completed', 'denied', 'cancelled', 'interrupted', 'failed')),
                source_revision_id TEXT,
                source_sha256 TEXT,
                approval_id TEXT,
                staged_change_id TEXT,
                command_run_id TEXT,
                execution_count INTEGER NOT NULL DEFAULT 0 CHECK(execution_count >= 0),
                outcome_summary TEXT NOT NULL DEFAULT '',
                result_sha256 TEXT,
                exit_code INTEGER,
                error_code TEXT,
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_work_steps_task_ordinal ON work_steps(task_id, ordinal ASC);
            CREATE INDEX IF NOT EXISTS idx_work_steps_operation ON work_steps(operation_id);

            CREATE TABLE IF NOT EXISTS work_history_events (
                id TEXT PRIMARY KEY NOT NULL,
                task_id TEXT NOT NULL REFERENCES work_tasks(id) ON DELETE CASCADE,
                step_id TEXT,
                operation_id TEXT,
                event_kind TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT '',
                summary TEXT NOT NULL,
                details_json TEXT,
                created_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_work_history_task ON work_history_events(task_id, created_utc ASC);

            CREATE TABLE IF NOT EXISTS work_grants (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                task_id TEXT,
                step_id TEXT,
                operation_id TEXT,
                scope_kind TEXT NOT NULL CHECK(scope_kind IN ('once', 'project_scope', 'task')),
                capability TEXT NOT NULL CHECK(capability IN ('read', 'search', 'write', 'command')),
                resolved_scope_path TEXT NOT NULL,
                decision TEXT NOT NULL CHECK(decision IN ('allow', 'deny')),
                reason TEXT NOT NULL DEFAULT '',
                consumed INTEGER NOT NULL DEFAULT 0 CHECK(consumed IN (0, 1)),
                revoked INTEGER NOT NULL DEFAULT 0 CHECK(revoked IN (0, 1)),
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_work_grants_project_cap ON work_grants(project_id, capability, revoked, created_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_work_grants_operation ON work_grants(operation_id);
            CREATE INDEX IF NOT EXISTS idx_work_grants_task ON work_grants(project_id, task_id, revoked, created_utc DESC);

            CREATE TABLE IF NOT EXISTS work_staged_changes (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                task_id TEXT,
                step_id TEXT,
                operation_id TEXT NOT NULL,
                target_path TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                staging_file_path TEXT NOT NULL,
                undo_backup_path TEXT,
                source_exists INTEGER NOT NULL CHECK(source_exists IN (0, 1)),
                source_sha256 TEXT,
                source_byte_length INTEGER NOT NULL DEFAULT 0,
                source_revision_id TEXT,
                source_revision_number INTEGER,
                proposed_sha256 TEXT NOT NULL,
                proposed_byte_length INTEGER NOT NULL CHECK(proposed_byte_length >= 0),
                diff_text TEXT NOT NULL,
                status TEXT NOT NULL CHECK(status IN ('staged', 'committing', 'committed', 'denied', 'undone', 'cancelled')),
                committed_sha256 TEXT,
                committed_asset_id TEXT,
                committed_revision_id TEXT,
                committed_revision_number INTEGER,
                grant_id TEXT,
                denial_reason TEXT,
                execution_count INTEGER NOT NULL DEFAULT 0 CHECK(execution_count >= 0),
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_work_staged_project ON work_staged_changes(project_id, created_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_work_staged_task ON work_staged_changes(task_id, created_utc ASC);

            CREATE TABLE IF NOT EXISTS work_approvals (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                task_id TEXT NOT NULL REFERENCES work_tasks(id) ON DELETE CASCADE,
                step_id TEXT,
                operation_id TEXT,
                source TEXT NOT NULL CHECK(source IN ('codex_native', 'provider_tool', 'local_work')),
                request_id_key TEXT NOT NULL,
                kind TEXT NOT NULL CHECK(kind IN ('command_execution', 'file_change')),
                provider_thread_id TEXT,
                provider_turn_id TEXT,
                provider_item_id TEXT,
                command_text TEXT,
                working_directory TEXT,
                grant_root TEXT,
                reason TEXT,
                status TEXT NOT NULL CHECK(status IN ('pending', 'resolved')),
                decision TEXT CHECK(decision IS NULL OR decision IN ('accept', 'accept_for_session', 'decline', 'cancel')),
                created_utc INTEGER NOT NULL,
                resolved_utc INTEGER
            );
            CREATE INDEX IF NOT EXISTS idx_work_approvals_task ON work_approvals(task_id, created_utc ASC);

            CREATE TABLE IF NOT EXISTS work_command_runs (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                task_id TEXT,
                step_id TEXT,
                operation_id TEXT NOT NULL,
                executable TEXT NOT NULL,
                arguments_json TEXT NOT NULL DEFAULT '[]',
                command_display TEXT NOT NULL,
                working_directory TEXT NOT NULL,
                expected_effects TEXT NOT NULL,
                timeout_ms INTEGER NOT NULL CHECK(timeout_ms > 0),
                max_output_bytes INTEGER NOT NULL CHECK(max_output_bytes > 0),
                status TEXT NOT NULL CHECK(status IN ('previewed', 'running', 'completed', 'failed', 'timed_out', 'cancelled', 'denied', 'interrupted')),
                grant_id TEXT,
                pid INTEGER,
                exit_code INTEGER,
                stdout TEXT NOT NULL DEFAULT '',
                stderr TEXT NOT NULL DEFAULT '',
                output_truncated INTEGER NOT NULL DEFAULT 0 CHECK(output_truncated IN (0, 1)),
                timed_out INTEGER NOT NULL DEFAULT 0 CHECK(timed_out IN (0, 1)),
                cancelled INTEGER NOT NULL DEFAULT 0 CHECK(cancelled IN (0, 1)),
                duration_ms INTEGER NOT NULL DEFAULT 0,
                execution_count INTEGER NOT NULL DEFAULT 0 CHECK(execution_count >= 0),
                error_code TEXT,
                created_utc INTEGER NOT NULL,
                started_utc INTEGER,
                completed_utc INTEGER
            );
            CREATE INDEX IF NOT EXISTS idx_work_command_runs_task ON work_command_runs(task_id, created_utc ASC);
            CREATE INDEX IF NOT EXISTS idx_work_command_runs_project ON work_command_runs(project_id, created_utc DESC);

            CREATE TABLE IF NOT EXISTS thread_mode_states (
                thread_id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT,
                active_mode TEXT NOT NULL CHECK(active_mode IN ('chat', 'work')),
                draft TEXT NOT NULL DEFAULT '',
                selection_start INTEGER NOT NULL DEFAULT 0 CHECK(selection_start >= 0),
                selection_end INTEGER NOT NULL DEFAULT 0 CHECK(selection_end >= 0),
                caret_index INTEGER NOT NULL DEFAULT 0 CHECK(caret_index >= 0),
                chat_scroll_offset_y REAL NOT NULL DEFAULT 0,
                work_scroll_offset_y REAL NOT NULL DEFAULT 0,
                selected_task_id TEXT,
                selected_step_id TEXT,
                selected_asset_ids_json TEXT NOT NULL DEFAULT '[]',
                selected_explorer_relative_path TEXT,
                updated_utc INTEGER NOT NULL
            );

            PRAGMA user_version = 3;
            """, transaction);
    }

    private void EnsureAgenticWorkSchema(SqliteTransaction transaction)
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS work_project_policies (
                scope_key TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                thread_id TEXT,
                policy TEXT NOT NULL CHECK(policy IN ('plan_first', 'ask_before_edits_and_commands', 'auto_within_project_scope')),
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_work_policies_project ON work_project_policies(project_id, updated_utc DESC);

            CREATE TABLE IF NOT EXISTS work_agent_runs (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                task_id TEXT REFERENCES work_tasks(id) ON DELETE CASCADE,
                thread_id TEXT,
                parent_agent_run_id TEXT REFERENCES work_agent_runs(id) ON DELETE CASCADE,
                role_name TEXT NOT NULL,
                objective TEXT NOT NULL DEFAULT '',
                provider TEXT NOT NULL DEFAULT '',
                connection_id TEXT NOT NULL DEFAULT '',
                model TEXT NOT NULL DEFAULT '',
                policy TEXT NOT NULL CHECK(policy IN ('plan_first', 'ask_before_edits_and_commands', 'auto_within_project_scope')),
                status TEXT NOT NULL CHECK(status IN ('running', 'waiting_approval', 'completed', 'stopped', 'interrupted', 'failed')),
                reasoning_trace TEXT NOT NULL DEFAULT '',
                tool_output_summary TEXT NOT NULL DEFAULT '',
                input_tokens INTEGER NOT NULL DEFAULT 0,
                output_tokens INTEGER NOT NULL DEFAULT 0,
                total_tokens INTEGER NOT NULL DEFAULT 0,
                error_code TEXT,
                started_utc INTEGER NOT NULL,
                completed_utc INTEGER,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_work_agent_runs_project ON work_agent_runs(project_id, task_id, started_utc ASC);
            CREATE INDEX IF NOT EXISTS idx_work_agent_runs_parent ON work_agent_runs(parent_agent_run_id, started_utc ASC);

            CREATE TABLE IF NOT EXISTS work_activity_items (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                task_id TEXT REFERENCES work_tasks(id) ON DELETE CASCADE,
                thread_id TEXT,
                turn_id TEXT,
                agent_run_id TEXT REFERENCES work_agent_runs(id) ON DELETE SET NULL,
                sequence_order INTEGER NOT NULL DEFAULT 0,
                kind TEXT NOT NULL CHECK(kind IN ('user_prompt', 'thinking', 'plan_updated', 'read', 'search', 'edit', 'command', 'subagent', 'approval', 'assistant_message', 'notice')),
                title TEXT NOT NULL DEFAULT '',
                summary TEXT NOT NULL DEFAULT '',
                body_text TEXT NOT NULL DEFAULT '',
                target_path TEXT,
                lines_added INTEGER NOT NULL DEFAULT 0,
                lines_removed INTEGER NOT NULL DEFAULT 0,
                status TEXT NOT NULL DEFAULT '',
                is_collapsed_by_default INTEGER NOT NULL DEFAULT 1 CHECK(is_collapsed_by_default IN (0, 1)),
                staged_change_id TEXT,
                command_run_id TEXT,
                approval_id TEXT,
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_work_activity_project_task ON work_activity_items(project_id, task_id, sequence_order ASC, created_utc ASC);
            CREATE INDEX IF NOT EXISTS idx_work_activity_project_thread ON work_activity_items(project_id, thread_id, sequence_order ASC, created_utc ASC);

            CREATE TABLE IF NOT EXISTS work_revision_blobs (
                sha256 TEXT PRIMARY KEY NOT NULL,
                byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
                is_utf8_text INTEGER NOT NULL CHECK(is_utf8_text IN (0, 1)),
                storage_rel_path TEXT NOT NULL,
                created_utc INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS work_ui_panel_states (
                scope_key TEXT PRIMARY KEY NOT NULL,
                dock_width REAL NOT NULL DEFAULT 396,
                active_tab TEXT NOT NULL DEFAULT 'tree',
                is_dock_open INTEGER NOT NULL DEFAULT 1 CHECK(is_dock_open IN (0, 1)),
                updated_utc INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS work_agent_checkpoints (
                task_id TEXT PRIMARY KEY NOT NULL REFERENCES work_tasks(id) ON DELETE CASCADE,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                thread_id TEXT,
                agent_run_id TEXT,
                turn_id TEXT,
                messages_json TEXT NOT NULL,
                pending_tool_calls_json TEXT NOT NULL DEFAULT '[]',
                paused_tool_index INTEGER NOT NULL DEFAULT 0,
                round_index INTEGER NOT NULL DEFAULT 0,
                accumulated_assistant_text TEXT NOT NULL DEFAULT '',
                updated_utc INTEGER NOT NULL,
                paused_step_id TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_work_agent_checkpoints_project ON work_agent_checkpoints(project_id, updated_utc DESC);
            """, transaction);

        EnsureWorkAgentCheckpointColumnsIfNeeded(transaction);
        UpgradeWorkGrantsCheckConstraintIfNeeded(transaction);
    }

    private void EnsureWorkAgentCheckpointColumnsIfNeeded(SqliteTransaction transaction)
    {
        bool hasPausedStepId = false;
        using (var infoCmd = Command("PRAGMA table_info(work_agent_checkpoints);", transaction))
        using (var reader = infoCmd.ExecuteReader())
        {
            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), "paused_step_id", StringComparison.OrdinalIgnoreCase))
                {
                    hasPausedStepId = true;
                    break;
                }
            }
        }

        if (!hasPausedStepId)
        {
            Execute("ALTER TABLE work_agent_checkpoints ADD COLUMN paused_step_id TEXT;", transaction);
        }
    }

    private void UpgradeWorkGrantsCheckConstraintIfNeeded(SqliteTransaction transaction)
    {
        string? createSql;
        using (var sqlCmd = Command(
            "SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'work_grants' LIMIT 1;",
            transaction))
        {
            createSql = sqlCmd.ExecuteScalar() as string;
        }

        if (string.IsNullOrWhiteSpace(createSql))
            return;

        if (!createSql.Contains("'task'", StringComparison.OrdinalIgnoreCase))
        {
            Execute("""
                CREATE TABLE work_grants_m10_new (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                    task_id TEXT,
                    step_id TEXT,
                    operation_id TEXT,
                    scope_kind TEXT NOT NULL CHECK(scope_kind IN ('once', 'project_scope', 'task')),
                    capability TEXT NOT NULL CHECK(capability IN ('read', 'search', 'write', 'command')),
                    resolved_scope_path TEXT NOT NULL,
                    decision TEXT NOT NULL CHECK(decision IN ('allow', 'deny')),
                    reason TEXT NOT NULL DEFAULT '',
                    consumed INTEGER NOT NULL DEFAULT 0 CHECK(consumed IN (0, 1)),
                    revoked INTEGER NOT NULL DEFAULT 0 CHECK(revoked IN (0, 1)),
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );

                INSERT INTO work_grants_m10_new (
                    id, project_id, task_id, step_id, operation_id, scope_kind, capability,
                    resolved_scope_path, decision, reason, consumed, revoked, created_utc, updated_utc
                )
                SELECT
                    id, project_id, task_id, step_id, operation_id, scope_kind, capability,
                    resolved_scope_path, decision, reason, consumed, revoked, created_utc, updated_utc
                FROM work_grants
                ORDER BY rowid ASC;

                DROP TABLE work_grants;
                ALTER TABLE work_grants_m10_new RENAME TO work_grants;
                """, transaction);
        }

        Execute("""
            CREATE INDEX IF NOT EXISTS idx_work_grants_project_cap ON work_grants(project_id, capability, revoked, created_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_work_grants_operation ON work_grants(operation_id);
            CREATE INDEX IF NOT EXISTS idx_work_grants_task ON work_grants(project_id, task_id, revoked, created_utc DESC);
            """, transaction);
    }

    // ==================== F11: Work Tasks, Editable Plans & Execution Journal ====================

    public WorkspaceProject RequireProject(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmed = projectId.Trim();
        lock (_gate)
        {
            return GetProjectInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmed}' was not found.");
        }
    }

    public WorkTask CreateWorkTask(
        string projectId,
        string? threadId,
        string title,
        IReadOnlyList<WorkStepDraft>? initialSteps = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        if (string.IsNullOrWhiteSpace(title))
            throw new WorkspaceValidationException("invalid_argument", "Task title is required.");

        string trimmedProjectId = projectId.Trim();
        string trimmedTitle = title.Trim();
        string? normalizedThreadId = string.IsNullOrWhiteSpace(threadId) ? null : threadId.Trim();

        if (initialSteps is not null)
        {
            foreach (var step in initialSteps)
            {
                if (step is null || string.IsNullOrWhiteSpace(step.Title))
                    throw new WorkspaceValidationException("invalid_argument", "Each step in a task plan must have a non-empty title.");
            }
        }

        long now = NowUtcMs();
        string taskId = Guid.NewGuid().ToString("N");

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (GetProjectInternal(trimmedProjectId, transaction) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");

            if (normalizedThreadId is not null)
            {
                var binding = GetThreadBindingInternal(normalizedThreadId, transaction);
                if (binding?.ProjectId is not null &&
                    !string.Equals(binding.ProjectId, trimmedProjectId, StringComparison.Ordinal))
                {
                    throw new WorkspaceValidationException(
                        "invalid_argument",
                        $"Thread '{normalizedThreadId}' belongs to a different project.");
                }
            }

            Execute("""
                INSERT INTO work_tasks (id, project_id, thread_id, title, status, created_utc, updated_utc)
                VALUES ($id, $pid, $tid, $title, 'pending', $created, $updated);
                """, transaction,
                ("$id", taskId),
                ("$pid", trimmedProjectId),
                ("$tid", (object?)normalizedThreadId ?? DBNull.Value),
                ("$title", trimmedTitle),
                ("$created", now),
                ("$updated", now));

            int stepCount = initialSteps?.Count ?? 0;
            for (int i = 0; i < stepCount; i++)
            {
                var draft = initialSteps![i];
                InsertStepInternal(taskId, i + 1, draft, now, transaction);
            }

            AppendWorkHistoryEventInternal(
                taskId: taskId,
                stepId: null,
                operationId: null,
                eventKind: "task_created",
                status: "pending",
                summary: $"Created Work task '{trimmedTitle}' with {stepCount} step(s).",
                detailsJson: null,
                createdUtc: now,
                transaction: transaction);

            var hydrated = GetWorkTaskInternal(taskId, transaction)!;
            transaction.Commit();
            return hydrated;
        }
    }

    public WorkTask? GetWorkTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return null;

        lock (_gate)
        {
            return GetWorkTaskInternal(taskId.Trim(), null);
        }
    }

    public WorkTask RequireWorkTask(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new WorkspaceValidationException("invalid_argument", "Task ID is required.");

        string trimmed = taskId.Trim();
        lock (_gate)
        {
            return GetWorkTaskInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<WorkTask> ListWorkTasks(string projectId, string? threadId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmedProjectId = projectId.Trim();
        string? normalizedThreadId = string.IsNullOrWhiteSpace(threadId) ? null : threadId.Trim();

        lock (_gate)
        {
            if (GetProjectInternal(trimmedProjectId, null) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");

            var taskIds = new List<string>();
            using (var cmd = normalizedThreadId is null
                ? Command("""
                    SELECT id FROM work_tasks
                    WHERE project_id = $pid
                    ORDER BY updated_utc DESC, rowid DESC;
                    """, null, ("$pid", trimmedProjectId))
                : Command("""
                    SELECT id FROM work_tasks
                    WHERE project_id = $pid AND thread_id = $tid
                    ORDER BY updated_utc DESC, rowid DESC;
                    """, null, ("$pid", trimmedProjectId), ("$tid", normalizedThreadId)))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    taskIds.Add(reader.GetString(0));
                }
            }

            var tasks = new List<WorkTask>(taskIds.Count);
            foreach (string id in taskIds)
            {
                if (GetWorkTaskInternal(id, null) is { } task)
                    tasks.Add(task);
            }

            return tasks;
        }
    }

    public WorkTask SetWorkTaskStatus(
        string taskId,
        WorkTaskStatus status,
        string? historyEventKind = null,
        string? historySummary = null,
        string? detailsJson = null)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new WorkspaceValidationException("invalid_argument", "Task ID is required.");

        string trimmedTaskId = taskId.Trim();
        string statusText = WorkFormatters.FormatTaskStatus(status);

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(trimmedTaskId, transaction)
                ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{trimmedTaskId}' was not found.");

            if (taskHeader.Status == WorkTaskStatus.Cancelled)
            {
                var existingCancelled = GetWorkTaskInternal(trimmedTaskId, transaction)!;
                transaction.Commit();
                return existingCancelled;
            }

            Execute("""
                UPDATE work_tasks
                SET status = $status,
                    updated_utc = $updated
                WHERE id = $id AND ($status = 'cancelled' OR status <> 'cancelled');
                """, transaction,
                ("$status", statusText),
                ("$updated", now),
                ("$id", trimmedTaskId));

            if (!string.IsNullOrWhiteSpace(historyEventKind) || !string.IsNullOrWhiteSpace(historySummary))
            {
                AppendWorkHistoryEventInternal(
                    taskId: trimmedTaskId,
                    stepId: null,
                    operationId: null,
                    eventKind: string.IsNullOrWhiteSpace(historyEventKind) ? $"task_{statusText}" : historyEventKind.Trim(),
                    status: statusText,
                    summary: string.IsNullOrWhiteSpace(historySummary) ? $"Task status changed to '{statusText}'." : historySummary.Trim(),
                    detailsJson: detailsJson,
                    createdUtc: now,
                    transaction: transaction);
            }

            var updated = GetWorkTaskInternal(trimmedTaskId, transaction)!;
            transaction.Commit();
            return updated;
        }
    }

    public WorkStep? GetWorkStep(string stepId)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            return null;

        lock (_gate)
        {
            return GetWorkStepInternal(stepId.Trim(), null);
        }
    }

    public WorkStep RequireWorkStep(string stepId)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            throw new WorkspaceValidationException("invalid_argument", "Step ID is required.");

        string trimmed = stepId.Trim();
        lock (_gate)
        {
            return GetWorkStepInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{trimmed}' was not found.");
        }
    }

    public (WorkStep Step, WorkTask Task) AddWorkStep(string taskId, WorkStepDraft draft)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new WorkspaceValidationException("invalid_argument", "Task ID is required.");
        if (draft is null || string.IsNullOrWhiteSpace(draft.Title))
            throw new WorkspaceValidationException("invalid_argument", "Step title is required.");

        string trimmedTaskId = taskId.Trim();

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(trimmedTaskId, transaction)
                ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{trimmedTaskId}' was not found.");

            if (taskHeader.Status == WorkTaskStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot modify steps of cancelled task '{trimmedTaskId}'.");
            }

            int nextOrdinal;
            using (var ordCmd = Command("SELECT COALESCE(MAX(ordinal), 0) + 1 FROM work_steps WHERE task_id = $tid;", transaction, ("$tid", trimmedTaskId)))
            {
                nextOrdinal = Convert.ToInt32(ordCmd.ExecuteScalar()!);
            }

            var createdStep = InsertStepInternal(trimmedTaskId, nextOrdinal, draft, now, transaction);

            WorkTaskStatus nextTaskStatus = taskHeader.Status == WorkTaskStatus.Completed
                ? WorkTaskStatus.Pending
                : taskHeader.Status;
            Execute("""
                UPDATE work_tasks SET status = $status, updated_utc = $updated WHERE id = $id;
                """, transaction,
                ("$status", WorkFormatters.FormatTaskStatus(nextTaskStatus)),
                ("$updated", now),
                ("$id", trimmedTaskId));

            AppendWorkHistoryEventInternal(
                taskId: trimmedTaskId,
                stepId: createdStep.Id,
                operationId: createdStep.OperationId,
                eventKind: "step_added",
                status: WorkFormatters.FormatStepStatus(createdStep.Status),
                summary: $"Added step #{createdStep.Ordinal}: {createdStep.Title}",
                detailsJson: null,
                createdUtc: now,
                transaction: transaction);

            var hydratedTask = GetWorkTaskInternal(trimmedTaskId, transaction)!;
            transaction.Commit();
            return (createdStep, hydratedTask);
        }
    }

    public (WorkStep Step, WorkTask Task) UpdateWorkStep(
        string stepId,
        string? title = null,
        string? description = null,
        string? targetPath = null,
        bool clearTargetPath = false,
        WorkStepKind? kind = null,
        string? argumentsJson = null)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            throw new WorkspaceValidationException("invalid_argument", "Step ID is required.");
        if (title is not null && string.IsNullOrWhiteSpace(title))
            throw new WorkspaceValidationException("invalid_argument", "Step title cannot be empty.");

        string trimmedStepId = stepId.Trim();

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var existing = GetWorkStepInternal(trimmedStepId, transaction)
                ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{trimmedStepId}' was not found.");

            if (GetTaskHeaderInternal(existing.TaskId, transaction) is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot modify step '{trimmedStepId}' while task '{existing.TaskId}' is cancelled.");
            }

            if (existing.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot modify step '{trimmedStepId}' while its status is '{WorkFormatters.FormatStepStatus(existing.Status)}'.");
            }

            string nextTitle = title is not null ? title.Trim() : existing.Title;
            string nextDescription = description is not null ? description.Trim() : existing.Description;
            string? nextTargetPath = clearTargetPath
                ? null
                : (targetPath is not null
                    ? (string.IsNullOrWhiteSpace(targetPath) ? null : targetPath.Trim())
                    : existing.TargetPath);
            WorkStepKind nextKind = kind ?? existing.Kind;
            string? nextArgsJson = argumentsJson ?? existing.ArgumentsJson;
            bool argsChanged = argumentsJson is not null &&
                               !string.Equals(nextArgsJson, existing.ArgumentsJson, StringComparison.Ordinal);
            bool resetNoteStepFromAwaiting = existing.Status == WorkStepStatus.AwaitingApproval &&
                nextKind == WorkStepKind.Note &&
                !ListWorkApprovalsInternal(existing.TaskId, transaction)
                    .Any(a => a.Status == WorkApprovalStatus.Pending &&
                              string.Equals(a.StepId, trimmedStepId, StringComparison.Ordinal));
            WorkStepStatus nextStepStatus = resetNoteStepFromAwaiting ? WorkStepStatus.Pending : existing.Status;

            Execute("""
                UPDATE work_steps
                SET kind = $kind,
                    title = $title,
                    description = $desc,
                    target_path = $targetPath,
                    arguments_json = $argsJson,
                    status = $status,
                    command_run_id = CASE WHEN $clearCmdRun = 1 THEN NULL ELSE command_run_id END,
                    updated_utc = $updated
                WHERE id = $id;
                """, transaction,
                ("$kind", WorkFormatters.FormatStepKind(nextKind)),
                ("$title", nextTitle),
                ("$desc", nextDescription),
                ("$targetPath", (object?)nextTargetPath ?? DBNull.Value),
                ("$argsJson", (object?)nextArgsJson ?? DBNull.Value),
                ("$status", WorkFormatters.FormatStepStatus(nextStepStatus)),
                ("$clearCmdRun", argsChanged ? 1 : 0),
                ("$updated", now),
                ("$id", trimmedStepId));

            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", transaction,
                ("$updated", now),
                ("$tid", existing.TaskId));

            AppendWorkHistoryEventInternal(
                taskId: existing.TaskId,
                stepId: existing.Id,
                operationId: existing.OperationId,
                eventKind: "step_updated",
                status: WorkFormatters.FormatStepStatus(nextStepStatus),
                summary: $"Updated step #{existing.Ordinal}: {nextTitle}",
                detailsJson: null,
                createdUtc: now,
                transaction: transaction);

            if (resetNoteStepFromAwaiting)
            {
                RefreshTaskStatusOutOfAwaitingApprovalInternal(existing.TaskId, now, transaction);
            }

            var updatedStep = GetWorkStepInternal(trimmedStepId, transaction)!;
            var updatedTask = GetWorkTaskInternal(existing.TaskId, transaction)!;
            transaction.Commit();
            return (updatedStep, updatedTask);
        }
    }

    public (IReadOnlyList<WorkStep> Steps, WorkTask Task) ReorderWorkSteps(
        string taskId,
        IReadOnlyList<string> orderedStepIds)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new WorkspaceValidationException("invalid_argument", "Task ID is required.");
        if (orderedStepIds is null || orderedStepIds.Count == 0)
            throw new WorkspaceValidationException("invalid_argument", "Ordered step IDs are required.");

        var normalizedIds = new List<string>(orderedStepIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string rawId in orderedStepIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
                throw new WorkspaceValidationException("invalid_argument", "Step ID list cannot contain blank values.");
            string trimmed = rawId.Trim();
            if (!seen.Add(trimmed))
                throw new WorkspaceValidationException("invalid_argument", $"Duplicate step ID '{trimmed}' in reorder list.");
            normalizedIds.Add(trimmed);
        }

        string trimmedTaskId = taskId.Trim();

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(trimmedTaskId, transaction)
                ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{trimmedTaskId}' was not found.");
            if (taskHeader.Status == WorkTaskStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot modify steps of cancelled task '{trimmedTaskId}'.");
            }

            var currentSteps = ListWorkStepsInternal(trimmedTaskId, transaction);
            var stepMap = currentSteps.ToDictionary(s => s.Id, StringComparer.Ordinal);

            foreach (string id in normalizedIds)
            {
                if (!stepMap.ContainsKey(id))
                    throw new WorkspaceNotFoundException("step_not_found", $"Work step '{id}' was not found in task '{trimmedTaskId}'.");
            }

            if (normalizedIds.Count != currentSteps.Count)
            {
                throw new WorkspaceValidationException(
                    "invalid_argument",
                    $"Reorder list must specify all {currentSteps.Count} step(s) of task '{trimmedTaskId}'.");
            }

            foreach (var step in currentSteps)
            {
                if (step.Status is WorkStepStatus.Running or WorkStepStatus.Committing)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot reorder steps while step '{step.Id}' is actively executing.");
                }
            }

            for (int i = 0; i < normalizedIds.Count; i++)
            {
                Execute("""
                    UPDATE work_steps SET ordinal = $ordinal, updated_utc = $updated WHERE id = $id;
                    """, transaction,
                    ("$ordinal", i + 1),
                    ("$updated", now),
                    ("$id", normalizedIds[i]));
            }

            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid;", transaction,
                ("$updated", now),
                ("$tid", trimmedTaskId));

            AppendWorkHistoryEventInternal(
                taskId: trimmedTaskId,
                stepId: null,
                operationId: null,
                eventKind: "steps_reordered",
                status: "reordered",
                summary: $"Reordered {normalizedIds.Count} step(s).",
                detailsJson: JsonSerializer.Serialize(new { stepIds = normalizedIds }, WorkJsonOptions),
                createdUtc: now,
                transaction: transaction);

            var hydratedTask = GetWorkTaskInternal(trimmedTaskId, transaction)!;
            transaction.Commit();
            return (hydratedTask.Steps, hydratedTask);
        }
    }

    public WorkTask RemoveWorkStep(string stepId)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            throw new WorkspaceValidationException("invalid_argument", "Step ID is required.");

        string trimmedStepId = stepId.Trim();
        var stagingFilesToDelete = new List<string>();
        WorkTask hydratedTask;

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var existing = GetWorkStepInternal(trimmedStepId, transaction)
                ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{trimmedStepId}' was not found.");

            if (GetTaskHeaderInternal(existing.TaskId, transaction) is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot remove step '{trimmedStepId}' while task '{existing.TaskId}' is cancelled.");
            }

            if (existing.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot remove step '{trimmedStepId}' while its status is '{WorkFormatters.FormatStepStatus(existing.Status)}'.");
            }

            using (var activeArtifactCmd = Command("""
                SELECT 1 FROM work_staged_changes WHERE step_id = $sid AND status IN ('committing', 'committed')
                UNION ALL
                SELECT 1 FROM work_command_runs WHERE step_id = $sid AND status IN ('running', 'completed')
                UNION ALL
                SELECT 1 FROM work_approvals WHERE step_id = $sid AND status = 'pending'
                LIMIT 1;
                """, transaction, ("$sid", trimmedStepId)))
            {
                if (activeArtifactCmd.ExecuteScalar() is not null)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot remove step '{trimmedStepId}' while it has active or committed execution artifacts.");
                }
            }

            using (var scPathsCmd = Command("""
                SELECT staging_file_path FROM work_staged_changes
                WHERE step_id = $sid AND status = 'staged';
                """, transaction, ("$sid", trimmedStepId)))
            using (var scReader = scPathsCmd.ExecuteReader())
            {
                while (scReader.Read())
                {
                    if (!scReader.IsDBNull(0) && scReader.GetString(0) is { Length: > 0 } stagingPath)
                        stagingFilesToDelete.Add(stagingPath);
                }
            }

            Execute("""
                UPDATE work_staged_changes
                SET status = 'cancelled',
                    updated_utc = $updated
                WHERE step_id = $sid AND status = 'staged';
                """, transaction, ("$updated", now), ("$sid", trimmedStepId));

            Execute("""
                UPDATE work_command_runs
                SET status = 'cancelled',
                    cancelled = 1,
                    error_code = 'cancelled',
                    completed_utc = COALESCE(completed_utc, $updated)
                WHERE step_id = $sid AND status IN ('previewed', 'interrupted');
                """, transaction, ("$updated", now), ("$sid", trimmedStepId));

            Execute("DELETE FROM work_steps WHERE id = $id;", transaction, ("$id", trimmedStepId));

            var remaining = ListWorkStepsInternal(existing.TaskId, transaction);
            for (int i = 0; i < remaining.Count; i++)
            {
                if (remaining[i].Ordinal != i + 1)
                {
                    Execute("UPDATE work_steps SET ordinal = $ord, updated_utc = $updated WHERE id = $id;",
                        transaction,
                        ("$ord", i + 1),
                        ("$updated", now),
                        ("$id", remaining[i].Id));
                }
            }

            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", transaction,
                ("$updated", now),
                ("$tid", existing.TaskId));

            RecomputeTaskStatusAfterStepRemovalInternal(existing.TaskId, remaining, now, transaction);

            AppendWorkHistoryEventInternal(
                taskId: existing.TaskId,
                stepId: existing.Id,
                operationId: existing.OperationId,
                eventKind: "step_removed",
                status: "removed",
                summary: $"Removed step '{existing.Title}'.",
                detailsJson: null,
                createdUtc: now,
                transaction: transaction);

            hydratedTask = GetWorkTaskInternal(existing.TaskId, transaction)!;
            transaction.Commit();
        }

        DeleteCollectedWorkTempFilesBestEffort(stagingFilesToDelete);
        return hydratedTask;
    }

    public WorkHistoryEvent AppendWorkHistoryEvent(
        string taskId,
        string eventKind,
        string status,
        string summary,
        string? stepId = null,
        string? operationId = null,
        string? detailsJson = null)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new WorkspaceValidationException("invalid_argument", "Task ID is required.");
        if (string.IsNullOrWhiteSpace(eventKind))
            throw new WorkspaceValidationException("invalid_argument", "History event kind is required.");
        if (string.IsNullOrWhiteSpace(summary))
            throw new WorkspaceValidationException("invalid_argument", "History event summary is required.");

        string trimmedTaskId = taskId.Trim();

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(trimmedTaskId, transaction)
                ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{trimmedTaskId}' was not found.");
            if (taskHeader.Status == WorkTaskStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot append history event to cancelled task '{trimmedTaskId}'.");
            }

            var ev = AppendWorkHistoryEventInternal(
                taskId: trimmedTaskId,
                stepId: string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim(),
                operationId: string.IsNullOrWhiteSpace(operationId) ? null : operationId.Trim(),
                eventKind: eventKind.Trim(),
                status: (status ?? "").Trim(),
                summary: summary.Trim(),
                detailsJson: detailsJson,
                createdUtc: now,
                transaction: transaction);

            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid;", transaction,
                ("$updated", now),
                ("$tid", trimmedTaskId));

            transaction.Commit();
            return ev;
        }
    }

    // ==================== F12: Grants & Scoped Read/Search Persistence ====================

    public WorkGrantRecord? GetWorkGrant(string grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
            return null;

        lock (_gate)
        {
            return GetWorkGrantInternal(grantId.Trim(), null);
        }
    }

    public WorkGrantRecord RequireWorkGrant(string grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
            throw new WorkspaceValidationException("invalid_argument", "Grant ID is required.");

        string trimmed = grantId.Trim();
        lock (_gate)
        {
            return GetWorkGrantInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("grant_not_found", $"Grant '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<WorkGrantRecord> ListWorkGrants(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmedProjectId = projectId.Trim();
        lock (_gate)
        {
            if (GetProjectInternal(trimmedProjectId, null) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");

            using var cmd = Command("""
                SELECT id, project_id, task_id, step_id, operation_id, scope_kind, capability,
                       resolved_scope_path, decision, reason, consumed, revoked, created_utc, updated_utc
                FROM work_grants
                WHERE project_id = $pid
                ORDER BY created_utc DESC, rowid DESC;
                """, null, ("$pid", trimmedProjectId));
            using var reader = cmd.ExecuteReader();
            var list = new List<WorkGrantRecord>();
            while (reader.Read())
            {
                list.Add(ReadWorkGrant(reader));
            }

            return list;
        }
    }

    internal List<(long RowId, WorkGrantRecord Grant)> ListUnrevokedProjectGrantsWithRowId(string projectId)
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT rowid, id, project_id, task_id, step_id, operation_id, scope_kind, capability,
                       resolved_scope_path, decision, reason, consumed, revoked, created_utc, updated_utc
                FROM work_grants
                WHERE project_id = $pid AND revoked = 0
                ORDER BY created_utc DESC, rowid DESC;
                """, null, ("$pid", projectId));
            using var reader = cmd.ExecuteReader();
            var list = new List<(long, WorkGrantRecord)>();
            while (reader.Read())
            {
                long rowId = reader.GetInt64(0);
                var grant = new WorkGrantRecord(
                    Id: reader.GetString(1),
                    ProjectId: reader.GetString(2),
                    TaskId: reader.IsDBNull(3) ? null : reader.GetString(3),
                    StepId: reader.IsDBNull(4) ? null : reader.GetString(4),
                    OperationId: reader.IsDBNull(5) ? null : reader.GetString(5),
                    ScopeKind: WorkFormatters.ParseGrantScopeKind(reader.GetString(6)),
                    Capability: WorkFormatters.ParseCapability(reader.GetString(7)),
                    ResolvedScopePath: reader.GetString(8),
                    Decision: WorkFormatters.ParseGrantDecision(reader.GetString(9)),
                    Reason: reader.GetString(10),
                    Consumed: reader.GetInt64(11) != 0,
                    Revoked: reader.GetInt64(12) != 0,
                    CreatedUtc: reader.GetInt64(13),
                    UpdatedUtc: reader.GetInt64(14));
                list.Add((rowId, grant));
            }

            return list;
        }
    }

    internal WorkGrantRecord InsertWorkGrant(
        string projectId,
        string? taskId,
        string? stepId,
        string? operationId,
        WorkGrantScopeKind scopeKind,
        WorkCapability capability,
        string resolvedScopePath,
        WorkGrantDecision decision,
        string? reason)
    {
        long now = NowUtcMs();
        string grantId = Guid.NewGuid().ToString("N");
        string normalizedReason = (reason ?? "").Trim();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (GetProjectInternal(projectId, transaction) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{projectId}' was not found.");

            string? resolvedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
            string? resolvedStepId = string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim();
            string? resolvedOperationId = string.IsNullOrWhiteSpace(operationId) ? null : operationId.Trim();

            WorkStep? linkedStep = null;
            if (resolvedStepId is not null)
            {
                linkedStep = GetWorkStepInternal(resolvedStepId, transaction)
                    ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{resolvedStepId}' was not found.");
                var stepTask = GetTaskHeaderInternal(linkedStep.TaskId, transaction)!;
                if (!string.Equals(stepTask.ProjectId, projectId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Step '{resolvedStepId}' does not belong to project '{projectId}'.");
                if (resolvedTaskId is not null && !string.Equals(resolvedTaskId, linkedStep.TaskId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Step '{resolvedStepId}' does not belong to task '{resolvedTaskId}'.");
                if (stepTask.Status == WorkTaskStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot record grant on step '{resolvedStepId}' while task '{linkedStep.TaskId}' is cancelled.");
                }
                if (linkedStep.Status == WorkStepStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot record grant on cancelled step '{resolvedStepId}'.");
                }
                resolvedTaskId = linkedStep.TaskId;
                resolvedOperationId ??= linkedStep.OperationId;
            }
            else if (resolvedTaskId is not null)
            {
                var header = GetTaskHeaderInternal(resolvedTaskId, transaction)
                    ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{resolvedTaskId}' was not found.");
                if (!string.Equals(header.ProjectId, projectId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Task '{resolvedTaskId}' does not belong to project '{projectId}'.");
                if (header.Status == WorkTaskStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot record grant in cancelled task '{resolvedTaskId}'.");
                }
            }

            if (scopeKind == WorkGrantScopeKind.Once &&
                decision == WorkGrantDecision.Allow &&
                string.IsNullOrWhiteSpace(resolvedOperationId))
            {
                throw new WorkspaceValidationException(
                    "invalid_argument",
                    "An operation ID is required when recording a one-operation allow grant.");
            }

            if (scopeKind == WorkGrantScopeKind.Task &&
                decision == WorkGrantDecision.Allow &&
                string.IsNullOrWhiteSpace(resolvedTaskId))
            {
                throw new WorkspaceValidationException(
                    "invalid_argument",
                    "A task ID is required when recording a task-scoped allow grant.");
            }

            Execute("""
                INSERT INTO work_grants (
                    id, project_id, task_id, step_id, operation_id, scope_kind, capability,
                    resolved_scope_path, decision, reason, consumed, revoked, created_utc, updated_utc
                )
                VALUES (
                    $id, $pid, $tid, $sid, $opId, $scopeKind, $capability,
                    $scopePath, $decision, $reason, 0, 0, $created, $updated
                );
                """, transaction,
                ("$id", grantId),
                ("$pid", projectId),
                ("$tid", (object?)resolvedTaskId ?? DBNull.Value),
                ("$sid", (object?)resolvedStepId ?? DBNull.Value),
                ("$opId", (object?)resolvedOperationId ?? DBNull.Value),
                ("$scopeKind", WorkFormatters.FormatGrantScopeKind(scopeKind)),
                ("$capability", WorkFormatters.FormatCapability(capability)),
                ("$scopePath", resolvedScopePath),
                ("$decision", WorkFormatters.FormatGrantDecision(decision)),
                ("$reason", normalizedReason),
                ("$created", now),
                ("$updated", now));

            if (linkedStep is not null &&
                decision == WorkGrantDecision.Deny &&
                linkedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled))
            {
                string denialSummary = string.IsNullOrWhiteSpace(normalizedReason)
                    ? $"Permission denied for '{WorkFormatters.FormatCapability(capability)}'."
                    : normalizedReason;
                Execute("""
                    UPDATE work_steps
                    SET status = 'denied',
                        approval_id = $gid,
                        error_code = 'permission_denied',
                        outcome_summary = $summary,
                        updated_utc = $updated
                    WHERE id = $sid AND status NOT IN ('completed', 'running', 'committing', 'cancelled');
                    """, transaction,
                    ("$gid", grantId),
                    ("$summary", denialSummary),
                    ("$updated", now),
                    ("$sid", linkedStep.Id));
            }

            if (resolvedTaskId is not null)
            {
                string decisionStr = WorkFormatters.FormatGrantDecision(decision);
                string capStr = WorkFormatters.FormatCapability(capability);
                string scopeStr = WorkFormatters.FormatGrantScopeKind(scopeKind);
                AppendWorkHistoryEventInternal(
                    taskId: resolvedTaskId,
                    stepId: resolvedStepId,
                    operationId: resolvedOperationId,
                    eventKind: decision == WorkGrantDecision.Allow ? "grant_allowed" : "grant_denied",
                    status: decisionStr,
                    summary: $"Recorded {scopeStr} {decisionStr} decision for '{capStr}' on '{resolvedScopePath}'.",
                    detailsJson: JsonSerializer.Serialize(new { grantId, capability = capStr, scopeKind = scopeStr, decision = decisionStr }, WorkJsonOptions),
                    createdUtc: now,
                    transaction: transaction);
                Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid;", transaction,
                    ("$updated", now),
                    ("$tid", resolvedTaskId));
                if (decision == WorkGrantDecision.Deny)
                    RefreshTaskStatusOutOfAwaitingApprovalInternal(resolvedTaskId, now, transaction);
            }

            var record = GetWorkGrantInternal(grantId, transaction)!;
            transaction.Commit();
            return record;
        }
    }

    public WorkGrantRecord RevokeWorkGrant(string grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
            throw new WorkspaceValidationException("invalid_argument", "Grant ID is required.");

        string trimmedGrantId = grantId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var existing = GetWorkGrantInternal(trimmedGrantId, transaction)
                ?? throw new WorkspaceNotFoundException("grant_not_found", $"Grant '{trimmedGrantId}' was not found.");

            Execute("UPDATE work_grants SET revoked = 1, updated_utc = $updated WHERE id = $id;",
                transaction,
                ("$updated", now),
                ("$id", trimmedGrantId));

            if (existing.TaskId is not null &&
                GetTaskHeaderInternal(existing.TaskId, transaction) is { Status: not WorkTaskStatus.Cancelled })
            {
                AppendWorkHistoryEventInternal(
                    taskId: existing.TaskId,
                    stepId: existing.StepId,
                    operationId: existing.OperationId,
                    eventKind: "grant_revoked",
                    status: "revoked",
                    summary: $"Revoked grant '{trimmedGrantId}' for '{WorkFormatters.FormatCapability(existing.Capability)}'.",
                    detailsJson: null,
                    createdUtc: now,
                    transaction: transaction);
            }

            var updated = GetWorkGrantInternal(trimmedGrantId, transaction)!;
            transaction.Commit();
            return updated;
        }
    }

    internal (string? SourceRevisionId, int? SourceRevisionNumber) TryGetExistingAssetRevisionForPath(
        string projectId,
        string canonicalFilePath)
    {
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var existing = FindAssetByResolvedPathInternal(projectId, canonicalFilePath, transaction);
            if (existing is null)
            {
                transaction.Commit();
                return (null, null);
            }

            var refreshed = RefreshAssetInternal(existing, transaction);
            transaction.Commit();
            return (refreshed.CurrentRevisionId, refreshed.CurrentRevisionNumber);
        }
    }

    internal string? CompleteReadOperation(
        string projectId,
        string? taskId,
        string? stepId,
        string operationId,
        string grantId,
        bool consumeOnceGrant,
        string resolvedPath,
        string relativePath,
        string mode,
        string? sha256)
    {
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            WorkStep? step = null;
            string? effectiveTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
            if (!string.IsNullOrWhiteSpace(stepId))
            {
                step = GetWorkStepInternal(stepId.Trim(), transaction)
                    ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{stepId}' was not found.");
                if (step.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot execute step '{step.Id}' while its status is '{WorkFormatters.FormatStepStatus(step.Status)}'.");
                }

                effectiveTaskId = step.TaskId;
            }

            var taskHeader = effectiveTaskId is not null
                ? GetTaskHeaderInternal(effectiveTaskId, transaction)
                : null;
            if (taskHeader is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    step is not null
                        ? $"Cannot execute step '{step.Id}' while task '{step.TaskId}' is cancelled."
                        : $"Cannot execute read operation in task '{effectiveTaskId}' while its status is 'cancelled'.");
            }

            ConsumeOnceGrantIfNeededInternal(grantId, consumeOnceGrant, now, transaction);

            string? sourceRevisionId = null;
            if (mode == "file")
            {
                RecordProjectReadPathInternal(projectId, effectiveTaskId, relativePath, transaction);
                var existingAsset = FindAssetByResolvedPathInternal(projectId, resolvedPath, transaction);
                if (existingAsset is not null)
                {
                    sourceRevisionId = RefreshAssetInternal(existingAsset, transaction).CurrentRevisionId;
                }
            }

            if (step is not null)
            {
                string summary = mode == "list"
                    ? $"Listed directory '{(string.IsNullOrEmpty(relativePath) ? "." : relativePath)}'."
                    : $"Read file '{relativePath}'.";
                Execute("""
                    UPDATE work_steps
                    SET status = 'completed',
                        source_revision_id = COALESCE($srcRevId, source_revision_id),
                        source_sha256 = COALESCE($sha, source_sha256),
                        approval_id = $grantId,
                        execution_count = execution_count + 1,
                        outcome_summary = $summary,
                        result_sha256 = COALESCE($sha, result_sha256),
                        error_code = NULL,
                        updated_utc = $updated
                    WHERE id = $sid AND status <> 'cancelled';
                    """, transaction,
                    ("$srcRevId", (object?)sourceRevisionId ?? DBNull.Value),
                    ("$sha", (object?)sha256 ?? DBNull.Value),
                    ("$grantId", grantId),
                    ("$summary", summary),
                    ("$updated", now),
                    ("$sid", step.Id));
            }

            if (effectiveTaskId is not null && taskHeader is not null && taskHeader.Status != WorkTaskStatus.Cancelled)
            {
                AppendWorkHistoryEventInternal(
                    taskId: effectiveTaskId,
                    stepId: step?.Id,
                    operationId: operationId,
                    eventKind: mode == "list" ? "directory_listed" : "file_read",
                    status: "completed",
                    summary: mode == "list"
                        ? $"Listed '{(string.IsNullOrEmpty(relativePath) ? "." : relativePath)}'."
                        : $"Read '{relativePath}'.",
                    detailsJson: JsonSerializer.Serialize(new { relativePath, mode, sha256, sourceRevisionId, grantId }, WorkJsonOptions),
                    createdUtc: now,
                    transaction: transaction);
                Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", transaction,
                    ("$updated", now),
                    ("$tid", effectiveTaskId));
                RefreshTaskStatusOutOfAwaitingApprovalInternal(effectiveTaskId, now, transaction);
            }

            transaction.Commit();
            return sourceRevisionId;
        }
    }

    internal void CompleteSearchOperation(
        string? taskId,
        string? stepId,
        string operationId,
        string grantId,
        bool consumeOnceGrant,
        string query,
        int hitCount)
    {
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            WorkStep? step = null;
            string? effectiveTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
            if (!string.IsNullOrWhiteSpace(stepId))
            {
                step = GetWorkStepInternal(stepId.Trim(), transaction)
                    ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{stepId}' was not found.");
                if (step.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot execute step '{step.Id}' while its status is '{WorkFormatters.FormatStepStatus(step.Status)}'.");
                }

                effectiveTaskId = step.TaskId;
            }

            var taskHeader = effectiveTaskId is not null
                ? GetTaskHeaderInternal(effectiveTaskId, transaction)
                : null;
            if (taskHeader is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    step is not null
                        ? $"Cannot execute step '{step.Id}' while task '{step.TaskId}' is cancelled."
                        : $"Cannot execute search operation in task '{effectiveTaskId}' while its status is 'cancelled'.");
            }

            ConsumeOnceGrantIfNeededInternal(grantId, consumeOnceGrant, now, transaction);

            if (step is not null)
            {
                Execute("""
                    UPDATE work_steps
                    SET status = 'completed',
                        approval_id = $grantId,
                        execution_count = execution_count + 1,
                        outcome_summary = $summary,
                        error_code = NULL,
                        updated_utc = $updated
                    WHERE id = $sid AND status <> 'cancelled';
                    """, transaction,
                    ("$grantId", grantId),
                    ("$summary", $"Search for '{query}' returned {hitCount} hit(s)."),
                    ("$updated", now),
                    ("$sid", step.Id));
            }

            if (effectiveTaskId is not null && taskHeader is not null && taskHeader.Status != WorkTaskStatus.Cancelled)
            {
                AppendWorkHistoryEventInternal(
                    taskId: effectiveTaskId,
                    stepId: step?.Id,
                    operationId: operationId,
                    eventKind: "project_searched",
                    status: "completed",
                    summary: $"Searched project for '{query}' ({hitCount} hit(s)).",
                    detailsJson: JsonSerializer.Serialize(new { query, hitCount, grantId }, WorkJsonOptions),
                    createdUtc: now,
                    transaction: transaction);
                Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", transaction,
                    ("$updated", now),
                    ("$tid", effectiveTaskId));
                RefreshTaskStatusOutOfAwaitingApprovalInternal(effectiveTaskId, now, transaction);
            }

            transaction.Commit();
        }
    }

    internal void RecordStepPermissionDenied(string? stepId, string operationId, string capability)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            return;

        long now = NowUtcMs();
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var step = GetWorkStepInternal(stepId.Trim(), transaction);
            if (step is null || step.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
            {
                transaction.Commit();
                return;
            }

            var taskHeader = GetTaskHeaderInternal(step.TaskId, transaction);
            if (taskHeader is null || taskHeader.Status == WorkTaskStatus.Cancelled)
            {
                transaction.Commit();
                return;
            }

            Execute("""
                UPDATE work_steps
                SET status = 'denied',
                    error_code = 'permission_denied',
                    outcome_summary = $summary,
                    updated_utc = $updated
                WHERE id = $sid AND status <> 'cancelled';
                """, transaction,
                ("$summary", $"Permission denied for '{capability}'."),
                ("$updated", now),
                ("$sid", step.Id));

            AppendWorkHistoryEventInternal(
                taskId: step.TaskId,
                stepId: step.Id,
                operationId: operationId,
                eventKind: "permission_denied",
                status: "denied",
                summary: $"Blocked '{capability}' on step '{step.Title}' due to denied or missing grant.",
                detailsJson: null,
                createdUtc: now,
                transaction: transaction);

            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';",
                transaction,
                ("$updated", now),
                ("$tid", step.TaskId));
            RefreshTaskStatusOutOfAwaitingApprovalInternal(step.TaskId, now, transaction);

            transaction.Commit();
        }
    }

    internal void RecordStepExecutionFailedAndHaltTask(
        string taskId,
        string? stepId,
        string? operationId,
        string errorCode,
        string errorMessage)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return;

        string trimmedTaskId = taskId.Trim();

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(trimmedTaskId, transaction);
            if (taskHeader is null || taskHeader.Status == WorkTaskStatus.Cancelled)
            {
                transaction.Commit();
                return;
            }

            WorkStep? step = !string.IsNullOrWhiteSpace(stepId)
                ? GetWorkStepInternal(stepId.Trim(), transaction)
                : null;

            if (step is not null &&
                step.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
            {
                Execute("""
                    UPDATE work_steps
                    SET status = 'failed',
                        error_code = $errorCode,
                        outcome_summary = $summary,
                        updated_utc = $updated
                    WHERE id = $sid AND status NOT IN ('completed', 'denied', 'cancelled');
                    """, transaction,
                    ("$errorCode", errorCode),
                    ("$summary", string.IsNullOrWhiteSpace(errorMessage) ? $"Step failed ({errorCode})." : errorMessage),
                    ("$updated", now),
                    ("$sid", step.Id));
            }

            if (taskHeader.Status != WorkTaskStatus.Cancelled)
            {
                Execute("""
                    UPDATE work_tasks
                    SET status = 'failed',
                        updated_utc = $updated
                    WHERE id = $tid AND status <> 'cancelled';
                    """, transaction,
                    ("$updated", now),
                    ("$tid", trimmedTaskId));

                AppendWorkHistoryEventInternal(
                    taskId: trimmedTaskId,
                    stepId: step?.Id,
                    operationId: operationId ?? step?.OperationId,
                    eventKind: "task_halted",
                    status: "failed",
                    summary: $"Task halted on error ({errorCode}): {errorMessage}",
                    detailsJson: JsonSerializer.Serialize(new { errorCode }, WorkJsonOptions),
                    createdUtc: now,
                    transaction: transaction);
            }

            transaction.Commit();
        }
    }

    internal void MarkRunningTaskInterrupted(string taskId, string? stepId = null)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return;

        string trimmedTaskId = taskId.Trim();

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(trimmedTaskId, transaction);
            if (taskHeader is not { Status: WorkTaskStatus.Running })
            {
                transaction.Commit();
                return;
            }

            if (!string.IsNullOrWhiteSpace(stepId))
            {
                var step = GetWorkStepInternal(stepId.Trim(), transaction);
                if (step is { Status: WorkStepStatus.Running })
                {
                    Execute("""
                        UPDATE work_steps
                        SET status = 'interrupted',
                            outcome_summary = 'Step interrupted before completion.',
                            updated_utc = $updated
                        WHERE id = $sid AND status = 'running';
                        """, transaction,
                        ("$updated", now),
                        ("$sid", step.Id));
                }
            }

            Execute("""
                UPDATE work_tasks
                SET status = 'interrupted',
                    updated_utc = $updated
                WHERE id = $tid AND status = 'running';
                """, transaction,
                ("$updated", now),
                ("$tid", trimmedTaskId));

            AppendWorkHistoryEventInternal(
                taskId: trimmedTaskId,
                stepId: string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim(),
                operationId: null,
                eventKind: "task_interrupted",
                status: "interrupted",
                summary: "Task execution interrupted.",
                detailsJson: null,
                createdUtc: now,
                transaction: transaction);

            transaction.Commit();
        }
    }

    // ==================== F13: Staged Changes, Atomic Commit, Deny & Undo ====================

    public WorkStagedChange? GetWorkStagedChange(string stagedChangeId)
    {
        if (string.IsNullOrWhiteSpace(stagedChangeId))
            return null;

        lock (_gate)
        {
            return GetWorkStagedChangeInternal(stagedChangeId.Trim(), null);
        }
    }

    public WorkStagedChange RequireWorkStagedChange(string stagedChangeId)
    {
        if (string.IsNullOrWhiteSpace(stagedChangeId))
            throw new WorkspaceValidationException("invalid_argument", "Staged change ID is required.");

        string trimmed = stagedChangeId.Trim();
        lock (_gate)
        {
            return GetWorkStagedChangeInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("staged_change_not_found", $"Staged change '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<WorkStagedChange> ListWorkStagedChanges(string projectId, string? taskId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmedProjectId = projectId.Trim();
        string? normalizedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();

        lock (_gate)
        {
            if (GetProjectInternal(trimmedProjectId, null) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");

            return ListWorkStagedChangesByProjectOrTaskInternal(trimmedProjectId, normalizedTaskId, null);
        }
    }

    internal WorkStagedChange InsertWorkStagedChange(
        string id,
        string projectId,
        string? taskId,
        string? stepId,
        string operationId,
        string targetPath,
        string relativePath,
        string stagingFilePath,
        bool sourceExists,
        string? sourceSha256,
        long sourceByteLength,
        string? sourceRevisionId,
        int? sourceRevisionNumber,
        string proposedSha256,
        long proposedByteLength,
        string diffText)
    {
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            string? resolvedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
            string? resolvedStepId = string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim();

            if (resolvedStepId is not null)
            {
                var step = GetWorkStepInternal(resolvedStepId, transaction)
                    ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{resolvedStepId}' was not found.");
                var header = GetTaskHeaderInternal(step.TaskId, transaction)!;
                if (!string.Equals(header.ProjectId, projectId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Step '{resolvedStepId}' does not belong to project '{projectId}'.");
                if (resolvedTaskId is not null && !string.Equals(resolvedTaskId, step.TaskId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Step '{resolvedStepId}' does not belong to task '{resolvedTaskId}'.");
                if (step.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot stage changes on step '{step.Id}' while its status is '{WorkFormatters.FormatStepStatus(step.Status)}'.");
                }
                if (header.Status == WorkTaskStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot stage changes on step '{step.Id}' while task '{header.Id}' is cancelled.");
                }

                resolvedTaskId = step.TaskId;
            }
            else if (resolvedTaskId is not null)
            {
                var header = GetTaskHeaderInternal(resolvedTaskId, transaction)
                    ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{resolvedTaskId}' was not found.");
                if (!string.Equals(header.ProjectId, projectId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Task '{resolvedTaskId}' does not belong to project '{projectId}'.");
                if (header.Status == WorkTaskStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot stage changes in task '{resolvedTaskId}' while its status is 'cancelled'.");
                }
            }

            Execute("""
                INSERT INTO work_staged_changes (
                    id, project_id, task_id, step_id, operation_id, target_path, relative_path,
                    staging_file_path, undo_backup_path, source_exists, source_sha256, source_byte_length,
                    source_revision_id, source_revision_number, proposed_sha256, proposed_byte_length,
                    diff_text, status, execution_count, created_utc, updated_utc
                )
                VALUES (
                    $id, $pid, $tid, $sid, $opId, $targetPath, $relPath,
                    $stagingPath, NULL, $srcExists, $srcSha, $srcLen,
                    $srcRevId, $srcRevNum, $propSha, $propLen,
                    $diffText, 'staged', 0, $created, $updated
                );
                """, transaction,
                ("$id", id),
                ("$pid", projectId),
                ("$tid", (object?)resolvedTaskId ?? DBNull.Value),
                ("$sid", (object?)resolvedStepId ?? DBNull.Value),
                ("$opId", operationId),
                ("$targetPath", targetPath),
                ("$relPath", relativePath),
                ("$stagingPath", stagingFilePath),
                ("$srcExists", sourceExists ? 1 : 0),
                ("$srcSha", (object?)sourceSha256 ?? DBNull.Value),
                ("$srcLen", sourceByteLength),
                ("$srcRevId", (object?)sourceRevisionId ?? DBNull.Value),
                ("$srcRevNum", (object?)sourceRevisionNumber ?? DBNull.Value),
                ("$propSha", proposedSha256),
                ("$propLen", proposedByteLength),
                ("$diffText", diffText),
                ("$created", now),
                ("$updated", now));

            if (resolvedStepId is not null)
            {
                Execute("""
                    UPDATE work_steps
                    SET kind = 'write',
                        target_path = COALESCE(target_path, $relPath),
                        status = CASE WHEN status = 'pending' THEN 'awaiting_approval' ELSE status END,
                        source_revision_id = $srcRevId,
                        source_sha256 = $srcSha,
                        staged_change_id = $scId,
                        updated_utc = $updated
                    WHERE id = $sid;
                    """, transaction,
                    ("$relPath", relativePath),
                    ("$srcRevId", (object?)sourceRevisionId ?? DBNull.Value),
                    ("$srcSha", (object?)sourceSha256 ?? DBNull.Value),
                    ("$scId", id),
                    ("$updated", now),
                    ("$sid", resolvedStepId));
            }

            if (resolvedTaskId is not null)
            {
                AppendWorkHistoryEventInternal(
                    taskId: resolvedTaskId,
                    stepId: resolvedStepId,
                    operationId: operationId,
                    eventKind: "file_change_staged",
                    status: "staged",
                    summary: $"Staged file {(sourceExists ? "edit" : "creation")} for '{relativePath}'.",
                    detailsJson: JsonSerializer.Serialize(new { stagedChangeId = id, relativePath, sourceExists, sourceSha256, proposedSha256 }, WorkJsonOptions),
                    createdUtc: now,
                    transaction: transaction);
                Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid;", transaction,
                    ("$updated", now),
                    ("$tid", resolvedTaskId));
            }

            var created = GetWorkStagedChangeInternal(id, transaction)!;
            transaction.Commit();
            return created;
        }
    }

    internal void BeginStagedChangeCommit(
        string stagedChangeId,
        string grantId,
        bool consumeOnceGrant,
        string? undoBackupPath)
    {
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var staged = GetWorkStagedChangeInternal(stagedChangeId, transaction)
                ?? throw new WorkspaceNotFoundException("staged_change_not_found", $"Staged change '{stagedChangeId}' was not found.");

            if (staged.Status == WorkStagedChangeStatus.Committed)
                throw new WorkspaceValidationException("already_committed", $"Staged change '{stagedChangeId}' was already committed.");
            if (staged.Status != WorkStagedChangeStatus.Staged)
                throw new WorkspaceValidationException("invalid_step_state", $"Staged change '{stagedChangeId}' cannot be committed from status '{WorkFormatters.FormatStagedChangeStatus(staged.Status)}'.");

            string? effectiveTaskId = staged.TaskId;
            if (staged.StepId is not null)
            {
                var linkedStep = GetWorkStepInternal(staged.StepId, transaction)
                    ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{staged.StepId}' was not found.");
                if (linkedStep.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Work step '{linkedStep.Id}' is already '{WorkFormatters.FormatStepStatus(linkedStep.Status)}' and cannot be re-executed.");
                }

                effectiveTaskId ??= linkedStep.TaskId;
            }

            if (effectiveTaskId is not null &&
                GetTaskHeaderInternal(effectiveTaskId, transaction) is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot commit staged change '{stagedChangeId}' while task '{effectiveTaskId}' is cancelled.");
            }

            ConsumeOnceGrantIfNeededInternal(grantId, consumeOnceGrant, now, transaction);

            Execute("""
                UPDATE work_staged_changes
                SET status = 'committing',
                    undo_backup_path = $undoPath,
                    grant_id = $grantId,
                    updated_utc = $updated
                WHERE id = $id;
                """, transaction,
                ("$undoPath", (object?)undoBackupPath ?? DBNull.Value),
                ("$grantId", grantId),
                ("$updated", now),
                ("$id", stagedChangeId));

            if (staged.StepId is not null)
            {
                Execute("""
                    UPDATE work_steps
                    SET status = 'committing',
                        target_path = $relPath,
                        source_revision_id = $srcRevId,
                        source_sha256 = $srcSha,
                        approval_id = $grantId,
                        staged_change_id = $scId,
                        updated_utc = $updated
                    WHERE id = $sid;
                    """, transaction,
                    ("$relPath", staged.RelativePath),
                    ("$srcRevId", (object?)staged.SourceRevisionId ?? DBNull.Value),
                    ("$srcSha", (object?)staged.SourceSha256 ?? DBNull.Value),
                    ("$grantId", grantId),
                    ("$scId", staged.Id),
                    ("$updated", now),
                    ("$sid", staged.StepId));
            }

            transaction.Commit();
        }
    }

    internal void RevertCommittingStagedChangeOnIoFailure(string stagedChangeId)
    {
        long now = NowUtcMs();
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var staged = GetWorkStagedChangeInternal(stagedChangeId, transaction);
            if (staged?.Status == WorkStagedChangeStatus.Committing)
            {
                UnconsumeOnceGrantIfNeededInternal(staged.GrantId, now, transaction);

                Execute("""
                    UPDATE work_staged_changes
                    SET status = 'staged',
                        undo_backup_path = NULL,
                        grant_id = NULL,
                        updated_utc = $updated
                    WHERE id = $id;
                    """,
                    transaction, ("$updated", now), ("$id", stagedChangeId));
                if (staged.StepId is not null)
                {
                    Execute("""
                        UPDATE work_steps
                        SET status = 'interrupted',
                            approval_id = NULL,
                            updated_utc = $updated
                        WHERE id = $sid AND status = 'committing';
                        """,
                        transaction, ("$updated", now), ("$sid", staged.StepId));
                }
            }

            transaction.Commit();
        }
    }

    internal (WorkspaceAsset Asset, WorkStagedChange StagedChange) FinalizeStagedChangeCommit(
        string stagedChangeId,
        string canonicalRoot,
        string resolvedTarget,
        string committedSha256,
        string? undoBackupPath,
        string grantId)
    {
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var staged = GetWorkStagedChangeInternal(stagedChangeId, transaction)
                ?? throw new WorkspaceNotFoundException("staged_change_not_found", $"Staged change '{stagedChangeId}' was not found.");

            var syncedAsset = SyncWorkspaceFileAssetAfterWriteInternal(
                projectId: staged.ProjectId,
                canonicalRoot: canonicalRoot,
                canonicalFilePath: resolvedTarget,
                fileNowExists: true,
                priorSourceExists: staged.SourceExists,
                priorSourceSha256: staged.SourceSha256,
                priorSourceByteLength: staged.SourceByteLength,
                transaction: transaction)!;

            Execute("""
                UPDATE work_staged_changes
                SET status = 'committed',
                    undo_backup_path = $undoPath,
                    committed_sha256 = $commSha,
                    committed_asset_id = $assetId,
                    committed_revision_id = $revId,
                    committed_revision_number = $revNum,
                    grant_id = $grantId,
                    execution_count = 1,
                    updated_utc = $updated
                WHERE id = $id;
                """, transaction,
                ("$undoPath", (object?)undoBackupPath ?? DBNull.Value),
                ("$commSha", committedSha256),
                ("$assetId", syncedAsset.Id),
                ("$revId", syncedAsset.CurrentRevisionId),
                ("$revNum", syncedAsset.CurrentRevisionNumber),
                ("$grantId", grantId),
                ("$updated", now),
                ("$id", stagedChangeId));

            WorkStep? linkedStep = staged.StepId is not null
                ? GetWorkStepInternal(staged.StepId, transaction)
                : null;
            string? effectiveTaskId = staged.TaskId ?? linkedStep?.TaskId;

            if (staged.StepId is not null)
            {
                Execute("""
                    UPDATE work_steps
                    SET status = 'completed',
                        target_path = $relPath,
                        source_revision_id = $srcRevId,
                        source_sha256 = $srcSha,
                        approval_id = $grantId,
                        staged_change_id = $scId,
                        execution_count = 1,
                        outcome_summary = $summary,
                        result_sha256 = $commSha,
                        error_code = NULL,
                        updated_utc = $updated
                    WHERE id = $sid;
                    """, transaction,
                    ("$relPath", staged.RelativePath),
                    ("$srcRevId", (object?)staged.SourceRevisionId ?? DBNull.Value),
                    ("$srcSha", (object?)staged.SourceSha256 ?? DBNull.Value),
                    ("$grantId", grantId),
                    ("$scId", staged.Id),
                    ("$summary", $"Committed '{staged.RelativePath}' (revision v{syncedAsset.CurrentRevisionNumber})."),
                    ("$commSha", committedSha256),
                    ("$updated", now),
                    ("$sid", staged.StepId));
            }

            if (effectiveTaskId is not null &&
                GetTaskHeaderInternal(effectiveTaskId, transaction) is { Status: not WorkTaskStatus.Cancelled })
            {
                AppendWorkHistoryEventInternal(
                    taskId: effectiveTaskId,
                    stepId: staged.StepId,
                    operationId: staged.OperationId,
                    eventKind: "file_change_committed",
                    status: "committed",
                    summary: $"Committed '{staged.RelativePath}' as revision v{syncedAsset.CurrentRevisionNumber}.",
                    detailsJson: JsonSerializer.Serialize(new
                    {
                        stagedChangeId,
                        relativePath = staged.RelativePath,
                        committedSha256,
                        assetId = syncedAsset.Id,
                        revisionId = syncedAsset.CurrentRevisionId,
                        revisionNumber = syncedAsset.CurrentRevisionNumber,
                        grantId
                    }, WorkJsonOptions),
                    createdUtc: now,
                    transaction: transaction);
                Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", transaction,
                    ("$updated", now),
                    ("$tid", effectiveTaskId));
                RefreshTaskStatusOutOfAwaitingApprovalInternal(effectiveTaskId, now, transaction);
            }

            var updatedStaged = GetWorkStagedChangeInternal(stagedChangeId, transaction)!;
            transaction.Commit();
            return (syncedAsset, updatedStaged);
        }
    }

    internal WorkDenyResult MarkStagedChangeDenied(string stagedChangeId, string? reason)
    {
        string? normalizedReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var staged = GetWorkStagedChangeInternal(stagedChangeId, transaction)
                ?? throw new WorkspaceNotFoundException("staged_change_not_found", $"Staged change '{stagedChangeId}' was not found.");

            if (staged.Status == WorkStagedChangeStatus.Committed)
                throw new WorkspaceValidationException("already_committed", $"Staged change '{stagedChangeId}' was already committed.");
            if (staged.Status == WorkStagedChangeStatus.Undone)
                throw new WorkspaceValidationException("invalid_step_state", $"Staged change '{stagedChangeId}' was already undone.");
            if (staged.Status == WorkStagedChangeStatus.Committing)
                throw new WorkspaceValidationException("invalid_step_state", $"Staged change '{stagedChangeId}' is currently committing and cannot be denied.");
            if (staged.Status == WorkStagedChangeStatus.Cancelled)
                throw new WorkspaceValidationException("invalid_step_state", $"Staged change '{stagedChangeId}' was cancelled and cannot be denied.");
            if (staged.Status == WorkStagedChangeStatus.Denied)
                throw new WorkspaceValidationException("invalid_step_state", $"Staged change '{stagedChangeId}' was already denied.");

            var linkedStep = staged.StepId is not null
                ? GetWorkStepInternal(staged.StepId, transaction)
                : null;
            string? effectiveTaskId = staged.TaskId ?? linkedStep?.TaskId;
            if (effectiveTaskId is not null &&
                GetTaskHeaderInternal(effectiveTaskId, transaction) is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot deny staged change '{stagedChangeId}' while task '{effectiveTaskId}' is cancelled.");
            }

            Execute("""
                UPDATE work_staged_changes
                SET status = 'denied',
                    denial_reason = $reason,
                    updated_utc = $updated
                WHERE id = $id;
                """, transaction,
                ("$reason", (object?)normalizedReason ?? DBNull.Value),
                ("$updated", now),
                ("$id", stagedChangeId));

            if (linkedStep is not null &&
                linkedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled) &&
                !HasCommittedOrCommittingSiblingStagedChangeInternal(linkedStep.Id, staged.Id, transaction) &&
                (linkedStep.StagedChangeId is null ||
                 string.Equals(linkedStep.StagedChangeId, staged.Id, StringComparison.Ordinal) ||
                 !HasRemainingStagedSiblingInternal(linkedStep.Id, staged.Id, transaction)))
            {
                Execute("""
                    UPDATE work_steps
                    SET status = 'denied',
                        outcome_summary = $summary,
                        error_code = 'permission_denied',
                        updated_utc = $updated
                    WHERE id = $sid AND status NOT IN ('completed', 'running', 'committing', 'cancelled');
                    """, transaction,
                    ("$summary", normalizedReason ?? $"Denied staged change for '{staged.RelativePath}'."),
                    ("$updated", now),
                    ("$sid", linkedStep.Id));
            }

            if (effectiveTaskId is not null &&
                GetTaskHeaderInternal(effectiveTaskId, transaction) is { Status: not WorkTaskStatus.Cancelled })
            {
                AppendWorkHistoryEventInternal(
                    taskId: effectiveTaskId,
                    stepId: staged.StepId,
                    operationId: staged.OperationId,
                    eventKind: "file_change_denied",
                    status: "denied",
                    summary: normalizedReason ?? $"Denied staged change for '{staged.RelativePath}'.",
                    detailsJson: JsonSerializer.Serialize(new { stagedChangeId, relativePath = staged.RelativePath, reason = normalizedReason }, WorkJsonOptions),
                    createdUtc: now,
                    transaction: transaction);
                Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", transaction,
                    ("$updated", now),
                    ("$tid", effectiveTaskId));
                RefreshTaskStatusOutOfAwaitingApprovalInternal(effectiveTaskId, now, transaction);
            }

            transaction.Commit();
            return new WorkDenyResult(stagedChangeId, "denied", staged.StepId, normalizedReason);
        }
    }

    internal WorkUndoResult FinalizeStagedChangeUndo(
        string stagedChangeId,
        string canonicalRoot,
        string resolvedTarget,
        bool restoredExists,
        string? restoredSha256)
    {
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var staged = GetWorkStagedChangeInternal(stagedChangeId, transaction)
                ?? throw new WorkspaceNotFoundException("staged_change_not_found", $"Staged change '{stagedChangeId}' was not found.");

            var syncedAsset = SyncWorkspaceFileAssetAfterWriteInternal(
                projectId: staged.ProjectId,
                canonicalRoot: canonicalRoot,
                canonicalFilePath: resolvedTarget,
                fileNowExists: restoredExists,
                priorSourceExists: false,
                priorSourceSha256: null,
                priorSourceByteLength: 0,
                transaction: transaction,
                allowAutoWorkspaceAssetRemoval: !staged.SourceExists);

            int revisionNumber = syncedAsset?.CurrentRevisionNumber ?? (staged.CommittedRevisionNumber ?? 1);

            Execute("""
                UPDATE work_staged_changes
                SET status = 'undone',
                    undo_backup_path = NULL,
                    updated_utc = $updated
                WHERE id = $id;
                """, transaction,
                ("$updated", now),
                ("$id", stagedChangeId));

            string? effectiveTaskId = staged.TaskId ??
                (staged.StepId is not null ? GetWorkStepInternal(staged.StepId, transaction)?.TaskId : null);
            TryAppendActiveTaskHistoryInternal(
                taskId: effectiveTaskId,
                stepId: staged.StepId,
                operationId: staged.OperationId,
                eventKind: "file_change_undone",
                status: "undone",
                summary: restoredExists
                    ? $"Undid commit on '{staged.RelativePath}', restoring baseline bytes (revision v{revisionNumber})."
                    : $"Undid creation of '{staged.RelativePath}', removing created file.",
                detailsJson: JsonSerializer.Serialize(new { stagedChangeId, relativePath = staged.RelativePath, restoredExists, restoredSha256, revisionNumber }, WorkJsonOptions),
                nowUtc: now,
                transaction: transaction);

            transaction.Commit();
            return new WorkUndoResult(
                StagedChangeId: stagedChangeId,
                Status: "undone",
                TargetPath: resolvedTarget,
                RelativePath: staged.RelativePath,
                RestoredExists: restoredExists,
                RestoredSha256: restoredSha256,
                RevisionNumber: revisionNumber);
        }
    }

    // ==================== F14: Bounded Command Runs ====================

    public WorkCommandRun? GetWorkCommandRun(string commandRunId)
    {
        if (string.IsNullOrWhiteSpace(commandRunId))
            return null;

        lock (_gate)
        {
            return GetWorkCommandRunInternal(commandRunId.Trim(), null);
        }
    }

    public WorkCommandRun RequireWorkCommandRun(string commandRunId)
    {
        if (string.IsNullOrWhiteSpace(commandRunId))
            throw new WorkspaceValidationException("invalid_argument", "Command run ID is required.");

        string trimmed = commandRunId.Trim();
        lock (_gate)
        {
            return GetWorkCommandRunInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("command_run_not_found", $"Command preview/run '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<WorkCommandRun> ListWorkCommandRuns(string projectId, string? taskId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string trimmedProjectId = projectId.Trim();
        string? normalizedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();

        lock (_gate)
        {
            if (GetProjectInternal(trimmedProjectId, null) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{trimmedProjectId}' was not found.");

            return ListWorkCommandRunsByProjectOrTaskInternal(trimmedProjectId, normalizedTaskId, null);
        }
    }

    internal WorkCommandRun InsertWorkCommandPreview(
        string projectId,
        string? taskId,
        string? stepId,
        string? operationId,
        string executable,
        IReadOnlyList<string> arguments,
        string commandDisplay,
        string workingDirectory,
        string expectedEffects,
        int timeoutMs,
        int maxOutputBytes)
    {
        long now = NowUtcMs();
        string commandRunId = Guid.NewGuid().ToString("N");
        string argsJson = JsonSerializer.Serialize(arguments, WorkJsonOptions);

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (GetProjectInternal(projectId, transaction) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{projectId}' was not found.");

            string? resolvedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
            string? resolvedStepId = string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim();
            string? resolvedOperationId = string.IsNullOrWhiteSpace(operationId) ? null : operationId.Trim();

            if (resolvedStepId is not null)
            {
                var step = GetWorkStepInternal(resolvedStepId, transaction)
                    ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{resolvedStepId}' was not found.");
                var header = GetTaskHeaderInternal(step.TaskId, transaction)!;
                if (!string.Equals(header.ProjectId, projectId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Step '{resolvedStepId}' does not belong to project '{projectId}'.");
                if (resolvedTaskId is not null && !string.Equals(resolvedTaskId, step.TaskId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Step '{resolvedStepId}' does not belong to task '{resolvedTaskId}'.");
                if (step.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Work step '{step.Id}' cannot be modified or re-previewed while status is '{WorkFormatters.FormatStepStatus(step.Status)}'.");
                }
                if (header.Status == WorkTaskStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Work step '{step.Id}' cannot be previewed while task '{header.Id}' is cancelled.");
                }

                resolvedTaskId = step.TaskId;
                resolvedOperationId ??= step.OperationId;
            }
            else if (resolvedTaskId is not null)
            {
                var header = GetTaskHeaderInternal(resolvedTaskId, transaction)
                    ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{resolvedTaskId}' was not found.");
                if (!string.Equals(header.ProjectId, projectId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Task '{resolvedTaskId}' does not belong to project '{projectId}'.");
                if (header.Status == WorkTaskStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot create command preview in task '{resolvedTaskId}' while its status is 'cancelled'.");
                }
            }

            resolvedOperationId ??= Guid.NewGuid().ToString("N");

            Execute("""
                INSERT INTO work_command_runs (
                    id, project_id, task_id, step_id, operation_id, executable, arguments_json,
                    command_display, working_directory, expected_effects, timeout_ms, max_output_bytes,
                    status, execution_count, created_utc
                )
                VALUES (
                    $id, $pid, $tid, $sid, $opId, $exe, $argsJson,
                    $cmdDisplay, $workDir, $effects, $timeoutMs, $maxBytes,
                    'previewed', 0, $created
                );
                """, transaction,
                ("$id", commandRunId),
                ("$pid", projectId),
                ("$tid", (object?)resolvedTaskId ?? DBNull.Value),
                ("$sid", (object?)resolvedStepId ?? DBNull.Value),
                ("$opId", resolvedOperationId),
                ("$exe", executable),
                ("$argsJson", argsJson),
                ("$cmdDisplay", commandDisplay),
                ("$workDir", workingDirectory),
                ("$effects", expectedEffects),
                ("$timeoutMs", timeoutMs),
                ("$maxBytes", maxOutputBytes),
                ("$created", now));

            if (resolvedStepId is not null)
            {
                Execute("""
                    UPDATE work_steps
                    SET kind = 'command',
                        target_path = COALESCE(target_path, $workDir),
                        status = CASE WHEN status = 'pending' THEN 'awaiting_approval' ELSE status END,
                        command_run_id = $cmdId,
                        updated_utc = $updated
                    WHERE id = $sid;
                    """, transaction,
                    ("$workDir", workingDirectory),
                    ("$cmdId", commandRunId),
                    ("$updated", now),
                    ("$sid", resolvedStepId));
            }

            if (resolvedTaskId is not null)
            {
                AppendWorkHistoryEventInternal(
                    taskId: resolvedTaskId,
                    stepId: resolvedStepId,
                    operationId: resolvedOperationId,
                    eventKind: "command_previewed",
                    status: "previewed",
                    summary: $"Previewed command '{commandDisplay}' in '{workingDirectory}'.",
                    detailsJson: JsonSerializer.Serialize(new { commandRunId, commandDisplay, workingDirectory, expectedEffects, timeoutMs, maxOutputBytes }, WorkJsonOptions),
                    createdUtc: now,
                    transaction: transaction);
                Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid;", transaction,
                    ("$updated", now),
                    ("$tid", resolvedTaskId));
            }

            var created = GetWorkCommandRunInternal(commandRunId, transaction)!;
            transaction.Commit();
            return created;
        }
    }

    internal WorkCommandRun BeginWorkCommandExecution(
        string commandRunId,
        string grantId,
        bool consumeOnceGrant,
        long startedUtc)
    {
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var run = GetWorkCommandRunInternal(commandRunId, transaction)
                ?? throw new WorkspaceNotFoundException("command_run_not_found", $"Command preview '{commandRunId}' was not found.");

            if (run.Status is not (WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted))
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Command preview '{commandRunId}' cannot be started from status '{WorkFormatters.FormatCommandStatus(run.Status)}'.");
            }

            string? effectiveTaskId = run.TaskId;
            if (run.StepId is not null)
            {
                var linkedStep = GetWorkStepInternal(run.StepId, transaction)
                    ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{run.StepId}' was not found.");
                if (linkedStep.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Work step '{linkedStep.Id}' is already '{WorkFormatters.FormatStepStatus(linkedStep.Status)}' and cannot be re-executed.");
                }

                effectiveTaskId ??= linkedStep.TaskId;
            }

            if (effectiveTaskId is not null &&
                GetTaskHeaderInternal(effectiveTaskId, transaction) is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Command preview '{commandRunId}' cannot be started while task '{effectiveTaskId}' is cancelled.");
            }

            ConsumeOnceGrantIfNeededInternal(grantId, consumeOnceGrant, startedUtc, transaction);

            Execute("""
                UPDATE work_command_runs
                SET status = 'running',
                    grant_id = $grantId,
                    pid = NULL,
                    exit_code = NULL,
                    stdout = '',
                    stderr = '',
                    output_truncated = 0,
                    timed_out = 0,
                    cancelled = 0,
                    duration_ms = 0,
                    execution_count = execution_count + 1,
                    started_utc = $started,
                    completed_utc = NULL,
                    error_code = NULL
                WHERE id = $id;
                """, transaction,
                ("$grantId", grantId),
                ("$started", startedUtc),
                ("$id", commandRunId));

            if (run.StepId is not null)
            {
                Execute("""
                    UPDATE work_steps
                    SET status = 'running',
                        approval_id = $grantId,
                        command_run_id = $cmdId,
                        updated_utc = $updated
                    WHERE id = $sid AND status <> 'cancelled';
                    """, transaction,
                    ("$grantId", grantId),
                    ("$cmdId", commandRunId),
                    ("$updated", startedUtc),
                    ("$sid", run.StepId));
            }

            if (effectiveTaskId is not null && GetTaskHeaderInternal(effectiveTaskId, transaction) is not null)
            {
                Execute("""
                    UPDATE work_tasks
                    SET status = CASE WHEN status IN ('pending', 'awaiting_approval', 'interrupted', 'paused', 'failed', 'completed') THEN 'running' ELSE status END,
                        updated_utc = $updated
                    WHERE id = $tid AND status <> 'cancelled';
                    """, transaction,
                    ("$updated", startedUtc),
                    ("$tid", effectiveTaskId));

                AppendWorkHistoryEventInternal(
                    taskId: effectiveTaskId,
                    stepId: run.StepId,
                    operationId: run.OperationId,
                    eventKind: "command_started",
                    status: "running",
                    summary: $"Started command '{run.CommandDisplay}'.",
                    detailsJson: JsonSerializer.Serialize(new { commandRunId, grantId }, WorkJsonOptions),
                    createdUtc: startedUtc,
                    transaction: transaction);
            }

            var updated = GetWorkCommandRunInternal(commandRunId, transaction)!;
            transaction.Commit();
            return updated;
        }
    }

    internal void UpdateWorkCommandPid(string commandRunId, int pid)
    {
        lock (_gate)
        {
            Execute("UPDATE work_command_runs SET pid = $pid WHERE id = $id;", null, ("$pid", pid), ("$id", commandRunId));
        }
    }

    internal void UpdateRunningCommandOutput(
        string commandRunId,
        string stdout,
        string stderr,
        bool outputTruncated)
    {
        if (string.IsNullOrWhiteSpace(commandRunId))
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            Execute("""
                UPDATE work_command_runs
                SET stdout = $stdout,
                    stderr = $stderr,
                    output_truncated = $truncated
                WHERE id = $id AND status = 'running';
                """, null,
                ("$stdout", stdout ?? ""),
                ("$stderr", stderr ?? ""),
                ("$truncated", outputTruncated ? 1 : 0),
                ("$id", commandRunId.Trim()));
        }
    }

    internal WorkCommandRun MarkCommandPreviewDenied(string commandRunId, string? reason = null)
    {
        long now = NowUtcMs();
        string summary = string.IsNullOrWhiteSpace(reason) ? "Command execution denied by user." : reason.Trim();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var run = GetWorkCommandRunInternal(commandRunId, transaction)
                ?? throw new WorkspaceNotFoundException("command_run_not_found", $"Command preview '{commandRunId}' was not found.");

            if (run.Status == WorkCommandStatus.Denied)
            {
                transaction.Commit();
                return run;
            }

            if (run.Status is not (WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted))
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Command run '{commandRunId}' cannot be denied from status '{WorkFormatters.FormatCommandStatus(run.Status)}'.");
            }

            Execute("""
                UPDATE work_command_runs
                SET status = 'denied',
                    error_code = 'permission_denied',
                    completed_utc = $completed
                WHERE id = $id;
                """, transaction,
                ("$completed", now),
                ("$id", run.CommandRunId));

            if (run.StepId is not null)
            {
                Execute("""
                    UPDATE work_steps
                    SET status = 'denied',
                        outcome_summary = $summary,
                        error_code = 'permission_denied',
                        updated_utc = $updated
                    WHERE id = $sid AND status NOT IN ('completed', 'running', 'committing', 'cancelled');
                    """, transaction,
                    ("$summary", summary),
                    ("$updated", now),
                    ("$sid", run.StepId));
            }

            if (run.TaskId is not null &&
                GetTaskHeaderInternal(run.TaskId, transaction) is { Status: not WorkTaskStatus.Cancelled })
            {
                AppendWorkHistoryEventInternal(
                    taskId: run.TaskId,
                    stepId: run.StepId,
                    operationId: run.OperationId,
                    eventKind: "command_denied",
                    status: "denied",
                    summary: summary,
                    detailsJson: JsonSerializer.Serialize(new { commandRunId = run.CommandRunId, reason = summary }, WorkJsonOptions),
                    createdUtc: now,
                    transaction: transaction);
                Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';",
                    transaction, ("$updated", now), ("$tid", run.TaskId));
                RefreshTaskStatusOutOfAwaitingApprovalInternal(run.TaskId, now, transaction);
            }

            var updated = GetWorkCommandRunInternal(run.CommandRunId, transaction)!;
            transaction.Commit();
            return updated;
        }
    }

    internal WorkCommandRun FinalizeWorkCommandExecution(
        string commandRunId,
        WorkCommandStatus finalStatus,
        int? exitCode,
        string stdout,
        string stderr,
        bool outputTruncated,
        bool timedOut,
        bool cancelled,
        long durationMs,
        string? errorCode,
        long completedUtc,
        bool keepTaskRunningForOrchestrator = false)
    {
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var run = GetWorkCommandRunInternal(commandRunId, transaction)
                ?? throw new WorkspaceNotFoundException("command_run_not_found", $"Command run '{commandRunId}' was not found.");

            var linkedStepSnapshot = run.StepId is not null
                ? GetWorkStepInternal(run.StepId, transaction)
                : null;
            string? effectiveTaskId = run.TaskId ?? linkedStepSnapshot?.TaskId;
            var taskHeader = effectiveTaskId is not null
                ? GetTaskHeaderInternal(effectiveTaskId, transaction)
                : null;
            bool wasAlreadyCancelled = run.Status == WorkCommandStatus.Cancelled ||
                                       taskHeader?.Status == WorkTaskStatus.Cancelled;
            if (wasAlreadyCancelled)
            {
                finalStatus = WorkCommandStatus.Cancelled;
                cancelled = true;
                timedOut = false;
                errorCode = "cancelled";
            }
            else if (finalStatus == WorkCommandStatus.Interrupted)
            {
                cancelled = false;
                timedOut = false;
                errorCode = "interrupted";
                UnconsumeOnceGrantIfNeededInternal(run.GrantId, completedUtc, transaction);
            }

            bool isInterrupted = finalStatus == WorkCommandStatus.Interrupted;
            string statusText = WorkFormatters.FormatCommandStatus(finalStatus);

            Execute("""
                UPDATE work_command_runs
                SET status = $status,
                    grant_id = CASE WHEN $isInterrupted = 1 THEN NULL ELSE grant_id END,
                    execution_count = CASE WHEN $isInterrupted = 1 THEN 0 ELSE execution_count END,
                    exit_code = $exitCode,
                    stdout = $stdout,
                    stderr = $stderr,
                    output_truncated = $truncated,
                    timed_out = $timedOut,
                    cancelled = $cancelled,
                    duration_ms = $durationMs,
                    error_code = $errorCode,
                    completed_utc = $completed
                WHERE id = $id;
                """, transaction,
                ("$status", statusText),
                ("$isInterrupted", isInterrupted ? 1 : 0),
                ("$exitCode", (object?)exitCode ?? DBNull.Value),
                ("$stdout", stdout ?? ""),
                ("$stderr", stderr ?? ""),
                ("$truncated", outputTruncated ? 1 : 0),
                ("$timedOut", timedOut ? 1 : 0),
                ("$cancelled", cancelled ? 1 : 0),
                ("$durationMs", Math.Max(0, durationMs)),
                ("$errorCode", (object?)errorCode ?? DBNull.Value),
                ("$completed", completedUtc),
                ("$id", commandRunId));

            WorkStepStatus stepStatus = finalStatus switch
            {
                WorkCommandStatus.Completed => WorkStepStatus.Completed,
                WorkCommandStatus.Cancelled => WorkStepStatus.Cancelled,
                WorkCommandStatus.Denied => WorkStepStatus.Denied,
                WorkCommandStatus.Interrupted => WorkStepStatus.Interrupted,
                _ => WorkStepStatus.Failed
            };

            string summary = finalStatus switch
            {
                WorkCommandStatus.Completed => $"Command '{run.CommandDisplay}' completed (exit 0).",
                WorkCommandStatus.TimedOut => $"Command '{run.CommandDisplay}' timed out after {run.TimeoutMs} ms.",
                WorkCommandStatus.Cancelled => $"Command '{run.CommandDisplay}' was cancelled.",
                WorkCommandStatus.Interrupted => $"Command '{run.CommandDisplay}' was interrupted before completion.",
                _ => $"Command '{run.CommandDisplay}' failed ({errorCode ?? $"exit {exitCode?.ToString() ?? "unknown"}"})."
            };

            if (run.StepId is not null)
            {
                var linkedStep = GetWorkStepInternal(run.StepId, transaction);
                bool canUpdateStep = linkedStep is not null &&
                    linkedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Committing) &&
                    !(isInterrupted && linkedStep.Status is WorkStepStatus.Denied or WorkStepStatus.Cancelled) &&
                    !(linkedStep.Status == WorkStepStatus.Running &&
                      !string.Equals(linkedStep.CommandRunId, commandRunId, StringComparison.Ordinal)) &&
                    !HasCompletedOrRunningSiblingCommandRunInternal(linkedStep.Id, commandRunId, transaction) &&
                    !(run.Status == WorkCommandStatus.Previewed &&
                      finalStatus == WorkCommandStatus.Cancelled &&
                      linkedStep.CommandRunId is not null &&
                      !string.Equals(linkedStep.CommandRunId, commandRunId, StringComparison.Ordinal) &&
                      HasPreviewedSiblingCommandRunInternal(linkedStep.Id, commandRunId, transaction));

                if (canUpdateStep && linkedStep is not null)
                {
                    if (isInterrupted)
                    {
                        Execute("""
                            UPDATE work_steps
                            SET status = 'interrupted',
                                approval_id = NULL,
                                command_run_id = $cmdId,
                                execution_count = 0,
                                outcome_summary = $summary,
                                exit_code = $exitCode,
                                error_code = 'interrupted',
                                updated_utc = $updated
                            WHERE id = $sid AND status NOT IN ('completed', 'denied', 'cancelled');
                            """, transaction,
                            ("$cmdId", commandRunId),
                            ("$summary", summary),
                            ("$exitCode", (object?)exitCode ?? DBNull.Value),
                            ("$updated", completedUtc),
                            ("$sid", linkedStep.Id));
                    }
                    else
                    {
                        int effectiveExecCount = Math.Max(linkedStep.ExecutionCount, run.ExecutionCount);
                        Execute("""
                            UPDATE work_steps
                            SET status = $stepStatus,
                                command_run_id = $cmdId,
                                execution_count = $execCount,
                                outcome_summary = $summary,
                                exit_code = $exitCode,
                                error_code = $errorCode,
                                updated_utc = $updated
                            WHERE id = $sid AND ($stepStatus = 'cancelled' OR status <> 'cancelled');
                            """, transaction,
                            ("$stepStatus", WorkFormatters.FormatStepStatus(stepStatus)),
                            ("$cmdId", commandRunId),
                            ("$execCount", effectiveExecCount),
                            ("$summary", summary),
                            ("$exitCode", (object?)exitCode ?? DBNull.Value),
                            ("$errorCode", (object?)errorCode ?? DBNull.Value),
                            ("$updated", completedUtc),
                            ("$sid", linkedStep.Id));
                    }
                }
            }

            if (effectiveTaskId is not null &&
                GetTaskHeaderInternal(effectiveTaskId, transaction) is { Status: not WorkTaskStatus.Cancelled } currentHeader)
            {
                string eventKind = finalStatus switch
                {
                    WorkCommandStatus.Completed => "command_completed",
                    WorkCommandStatus.TimedOut => "command_timed_out",
                    WorkCommandStatus.Cancelled => "command_cancelled",
                    WorkCommandStatus.Interrupted => "command_interrupted",
                    _ => "command_failed"
                };

                bool skipDuplicateCancelEvent = wasAlreadyCancelled &&
                    eventKind == "command_cancelled" &&
                    HasCommandCancelledHistoryEventInternal(effectiveTaskId, commandRunId, transaction);

                if (!skipDuplicateCancelEvent)
                {
                    AppendWorkHistoryEventInternal(
                        taskId: effectiveTaskId,
                        stepId: run.StepId,
                        operationId: run.OperationId,
                        eventKind: eventKind,
                        status: statusText,
                        summary: summary,
                        detailsJson: JsonSerializer.Serialize(new { commandRunId, exitCode, timedOut, cancelled, outputTruncated, durationMs, errorCode }, WorkJsonOptions),
                        createdUtc: completedUtc,
                        transaction: transaction);
                }

                if (!keepTaskRunningForOrchestrator &&
                    currentHeader.Status == WorkTaskStatus.Running &&
                    !HasActiveWorkInTaskInternal(effectiveTaskId, transaction))
                {
                    WorkTaskStatus nextTaskStatus = DeriveTaskStatusAfterDirectCommandInternal(
                        effectiveTaskId,
                        finalStatus,
                        transaction);
                    Execute("""
                        UPDATE work_tasks
                        SET status = $status,
                            updated_utc = $updated
                        WHERE id = $tid AND status <> 'cancelled';
                        """, transaction,
                        ("$status", WorkFormatters.FormatTaskStatus(nextTaskStatus)),
                        ("$updated", completedUtc),
                        ("$tid", effectiveTaskId));
                }
                else
                {
                    Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", transaction,
                        ("$updated", completedUtc),
                        ("$tid", effectiveTaskId));
                    if (!keepTaskRunningForOrchestrator)
                    {
                        RefreshTaskStatusOutOfAwaitingApprovalInternal(effectiveTaskId, completedUtc, transaction);
                    }
                }
            }

            var updated = GetWorkCommandRunInternal(commandRunId, transaction)!;
            transaction.Commit();
            return updated;
        }
    }

    internal void RevertCommandExecutionOnStartFailure(
        string commandRunId,
        string errorCode,
        string errorMessage,
        long failedUtc,
        bool keepTaskRunningForOrchestrator = false)
    {
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var run = GetWorkCommandRunInternal(commandRunId, transaction);
            if (run is null)
            {
                transaction.Commit();
                return;
            }

            UnconsumeOnceGrantIfNeededInternal(run.GrantId, failedUtc, transaction);

            int revertedExecCount = Math.Max(0, run.ExecutionCount - 1);
            Execute("""
                UPDATE work_command_runs
                SET status = 'failed',
                    grant_id = NULL,
                    execution_count = $execCount,
                    stderr = $stderr,
                    error_code = $errorCode,
                    completed_utc = $completed
                WHERE id = $id;
                """, transaction,
                ("$execCount", revertedExecCount),
                ("$stderr", errorMessage ?? ""),
                ("$errorCode", errorCode),
                ("$completed", failedUtc),
                ("$id", commandRunId));

            string summary = $"Command '{run.CommandDisplay}' failed to start ({errorCode}).";
            WorkStep? linkedStep = null;
            if (run.StepId is not null)
            {
                linkedStep = GetWorkStepInternal(run.StepId, transaction);
                if (linkedStep is not null &&
                    linkedStep.Status == WorkStepStatus.Running &&
                    string.Equals(linkedStep.CommandRunId, commandRunId, StringComparison.Ordinal))
                {
                    Execute("""
                        UPDATE work_steps
                        SET status = 'failed',
                            approval_id = NULL,
                            outcome_summary = $summary,
                            error_code = $errorCode,
                            updated_utc = $updated
                        WHERE id = $sid AND status <> 'cancelled';
                        """, transaction,
                        ("$summary", summary),
                        ("$errorCode", errorCode),
                        ("$updated", failedUtc),
                        ("$sid", linkedStep.Id));
                }
            }

            string? effectiveTaskId = run.TaskId ?? linkedStep?.TaskId;
            if (effectiveTaskId is not null &&
                GetTaskHeaderInternal(effectiveTaskId, transaction) is { Status: not WorkTaskStatus.Cancelled } currentHeader)
            {
                AppendWorkHistoryEventInternal(
                    taskId: effectiveTaskId,
                    stepId: run.StepId,
                    operationId: run.OperationId,
                    eventKind: "command_failed",
                    status: "failed",
                    summary: summary,
                    detailsJson: JsonSerializer.Serialize(new { commandRunId, errorCode }, WorkJsonOptions),
                    createdUtc: failedUtc,
                    transaction: transaction);

                if (!keepTaskRunningForOrchestrator &&
                    currentHeader.Status == WorkTaskStatus.Running &&
                    !HasActiveWorkInTaskInternal(effectiveTaskId, transaction))
                {
                    Execute("""
                        UPDATE work_tasks
                        SET status = 'failed',
                            updated_utc = $updated
                        WHERE id = $tid AND status <> 'cancelled';
                        """, transaction,
                        ("$updated", failedUtc),
                        ("$tid", effectiveTaskId));
                }
                else
                {
                    Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", transaction,
                        ("$updated", failedUtc),
                        ("$tid", effectiveTaskId));
                    if (!keepTaskRunningForOrchestrator)
                    {
                        RefreshTaskStatusOutOfAwaitingApprovalInternal(effectiveTaskId, failedUtc, transaction);
                    }
                }
            }

            transaction.Commit();
        }
    }

    private bool HasActiveWorkInTaskInternal(string taskId, SqliteTransaction transaction)
    {
        using (var stepCmd = Command("""
            SELECT 1 FROM work_steps
            WHERE task_id = $tid AND status IN ('running', 'committing')
            LIMIT 1;
            """, transaction, ("$tid", taskId)))
        {
            if (stepCmd.ExecuteScalar() is not null)
                return true;
        }

        using (var runCmd = Command("""
            SELECT 1 FROM work_command_runs
            WHERE task_id = $tid AND status = 'running'
            LIMIT 1;
            """, transaction, ("$tid", taskId)))
        {
            if (runCmd.ExecuteScalar() is not null)
                return true;
        }

        using (var scCmd = Command("""
            SELECT 1 FROM work_staged_changes
            WHERE task_id = $tid AND status = 'committing'
            LIMIT 1;
            """, transaction, ("$tid", taskId)))
        {
            if (scCmd.ExecuteScalar() is not null)
                return true;
        }

        return false;
    }

    private bool HasOpenTaskLevelApprovalItemsInternal(string taskId, SqliteTransaction transaction)
    {
        using (var scCmd = Command("""
            SELECT 1 FROM work_staged_changes
            WHERE task_id = $tid AND step_id IS NULL AND status = 'staged'
            LIMIT 1;
            """, transaction, ("$tid", taskId)))
        {
            if (scCmd.ExecuteScalar() is not null)
                return true;
        }

        using (var cmdPreview = Command("""
            SELECT 1 FROM work_command_runs
            WHERE task_id = $tid AND step_id IS NULL AND status = 'previewed'
            LIMIT 1;
            """, transaction, ("$tid", taskId)))
        {
            if (cmdPreview.ExecuteScalar() is not null)
                return true;
        }

        using (var appCmd = Command("""
            SELECT 1 FROM work_approvals
            WHERE task_id = $tid AND status = 'pending'
            LIMIT 1;
            """, transaction, ("$tid", taskId)))
        {
            if (appCmd.ExecuteScalar() is not null)
                return true;
        }

        return false;
    }

    private WorkTaskStatus DeriveTaskStatusAfterDirectCommandInternal(
        string taskId,
        WorkCommandStatus finalStatus,
        SqliteTransaction transaction)
    {
        if (finalStatus == WorkCommandStatus.Interrupted)
            return WorkTaskStatus.Interrupted;

        if (finalStatus is WorkCommandStatus.Failed or WorkCommandStatus.TimedOut or WorkCommandStatus.Denied)
            return WorkTaskStatus.Failed;

        var steps = ListWorkStepsInternal(taskId, transaction);
        bool hasOpenTaskApprovalItems = HasOpenTaskLevelApprovalItemsInternal(taskId, transaction);

        if (finalStatus == WorkCommandStatus.Cancelled)
        {
            if (steps.Any(static s => s.Status == WorkStepStatus.AwaitingApproval) || hasOpenTaskApprovalItems)
                return WorkTaskStatus.AwaitingApproval;
            if (steps.Any(static s => s.Status == WorkStepStatus.Interrupted))
                return WorkTaskStatus.Interrupted;
            if (steps.Any(static s => s.Status == WorkStepStatus.Pending))
                return WorkTaskStatus.Pending;
            if (steps.Count > 0 &&
                steps.All(static s => s.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled) &&
                steps.Any(static s => s.Status == WorkStepStatus.Completed))
            {
                return WorkTaskStatus.Completed;
            }

            return WorkTaskStatus.Paused;
        }

        if (steps.Count > 0 &&
            !hasOpenTaskApprovalItems &&
            steps.All(static s => s.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled) &&
            steps.Any(static s => s.Status == WorkStepStatus.Completed))
        {
            return WorkTaskStatus.Completed;
        }

        if (steps.Any(static s => s.Status == WorkStepStatus.AwaitingApproval) || hasOpenTaskApprovalItems)
            return WorkTaskStatus.AwaitingApproval;

        if (steps.Any(static s => s.Status == WorkStepStatus.Interrupted))
            return WorkTaskStatus.Interrupted;

        return WorkTaskStatus.Pending;
    }

    private bool TryAppendActiveTaskHistoryInternal(
        string? taskId,
        string? stepId,
        string? operationId,
        string eventKind,
        string status,
        string summary,
        string? detailsJson,
        long nowUtc,
        SqliteTransaction transaction,
        bool touchTaskUpdatedUtc = true)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return false;

        if (GetTaskHeaderInternal(taskId, transaction) is not { Status: not WorkTaskStatus.Cancelled })
            return false;

        AppendWorkHistoryEventInternal(
            taskId: taskId,
            stepId: stepId,
            operationId: operationId,
            eventKind: eventKind,
            status: status,
            summary: summary,
            detailsJson: detailsJson,
            createdUtc: nowUtc,
            transaction: transaction);

        if (touchTaskUpdatedUtc)
        {
            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';",
                transaction,
                ("$updated", nowUtc),
                ("$tid", taskId));
        }

        return true;
    }

    private WorkTaskStatus DeriveIdleTaskStatusFromArtifactsInternal(
        string taskId,
        IReadOnlyList<WorkStep> steps,
        SqliteTransaction transaction)
    {
        if (steps.Any(static s => s.Status == WorkStepStatus.AwaitingApproval) ||
            HasOpenTaskLevelApprovalItemsInternal(taskId, transaction))
        {
            return WorkTaskStatus.AwaitingApproval;
        }

        if (steps.Count > 0 &&
            steps.All(static s => s.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
        {
            return steps.Any(static s => s.Status == WorkStepStatus.Completed)
                ? WorkTaskStatus.Completed
                : WorkTaskStatus.Failed;
        }

        if (steps.Any(static s => s.Status == WorkStepStatus.Interrupted))
            return WorkTaskStatus.Interrupted;

        if (steps.Any(static s => s.Status == WorkStepStatus.Failed))
            return WorkTaskStatus.Failed;

        return WorkTaskStatus.Pending;
    }

    private void RefreshTaskStatusOutOfAwaitingApprovalInternal(
        string taskId,
        long updatedUtc,
        SqliteTransaction transaction)
    {
        if (string.IsNullOrWhiteSpace(taskId) || IsTaskActivelyOrchestrated(taskId))
            return;

        if (GetTaskHeaderInternal(taskId, transaction) is not { Status: WorkTaskStatus.AwaitingApproval })
            return;

        if (HasActiveWorkInTaskInternal(taskId, transaction))
            return;

        var steps = ListWorkStepsInternal(taskId, transaction);
        WorkTaskStatus nextStatus = DeriveIdleTaskStatusFromArtifactsInternal(taskId, steps, transaction);
        if (nextStatus == WorkTaskStatus.AwaitingApproval)
            return;

        Execute("""
            UPDATE work_tasks
            SET status = $status,
                updated_utc = $updated
            WHERE id = $tid AND status = 'awaiting_approval';
            """, transaction,
            ("$status", WorkFormatters.FormatTaskStatus(nextStatus)),
            ("$updated", updatedUtc),
            ("$tid", taskId));
    }

    private void RecomputeTaskStatusAfterStepRemovalInternal(
        string taskId,
        IReadOnlyList<WorkStep> remainingSteps,
        long updatedUtc,
        SqliteTransaction transaction)
    {
        if (string.IsNullOrWhiteSpace(taskId) || IsTaskActivelyOrchestrated(taskId))
            return;

        if (GetTaskHeaderInternal(taskId, transaction) is not { } header)
            return;

        if (header.Status is WorkTaskStatus.Cancelled or WorkTaskStatus.Paused or WorkTaskStatus.Running)
            return;

        if (HasActiveWorkInTaskInternal(taskId, transaction))
            return;

        WorkTaskStatus derived = DeriveIdleTaskStatusFromArtifactsInternal(taskId, remainingSteps, transaction);

        if (header.Status == WorkTaskStatus.Pending &&
            derived is not (WorkTaskStatus.Completed or WorkTaskStatus.Failed or WorkTaskStatus.AwaitingApproval))
        {
            return;
        }

        if (derived != header.Status)
        {
            Execute("""
                UPDATE work_tasks
                SET status = $status,
                    updated_utc = $updated
                WHERE id = $tid AND status NOT IN ('cancelled', 'paused');
                """, transaction,
                ("$status", WorkFormatters.FormatTaskStatus(derived)),
                ("$updated", updatedUtc),
                ("$tid", taskId));
        }
    }

    // ==================== F15: Provider-Native Approvals, Reconcile, Cancel & Mode State ====================

    public WorkApprovalRecord? GetWorkApproval(string approvalId)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
            return null;

        lock (_gate)
        {
            return GetWorkApprovalInternal(approvalId.Trim(), null);
        }
    }

    public WorkApprovalRecord RequireWorkApproval(string approvalId)
    {
        if (string.IsNullOrWhiteSpace(approvalId))
            throw new WorkspaceValidationException("invalid_argument", "Approval ID is required.");

        string trimmed = approvalId.Trim();
        lock (_gate)
        {
            return GetWorkApprovalInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("approval_not_found", $"Work approval '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<WorkApprovalRecord> ListWorkApprovals(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new WorkspaceValidationException("invalid_argument", "Task ID is required.");

        string trimmedTaskId = taskId.Trim();
        lock (_gate)
        {
            if (GetTaskHeaderInternal(trimmedTaskId, null) is null)
                throw new WorkspaceNotFoundException("task_not_found", $"Work task '{trimmedTaskId}' was not found.");

            return ListWorkApprovalsInternal(trimmedTaskId, null);
        }
    }

    internal WorkApprovalRecord InsertPendingWorkApproval(
        string projectId,
        string taskId,
        string? stepId,
        WorkApprovalSource source,
        CodexApprovalRequest request)
    {
        string approvalId = Guid.NewGuid().ToString("N");

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(taskId, transaction)
                ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{taskId}' was not found.");
            if (!string.Equals(taskHeader.ProjectId, projectId, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Task '{taskId}' does not belong to project '{projectId}'.");
            if (taskHeader.Status == WorkTaskStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot create approval in cancelled task '{taskId}'.");
            }

            string? resolvedStepId = string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim();
            string? resolvedOperationId = null;
            if (resolvedStepId is not null)
            {
                var step = GetWorkStepInternal(resolvedStepId, transaction)
                    ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{resolvedStepId}' was not found.");
                if (!string.Equals(step.TaskId, taskId, StringComparison.Ordinal))
                    throw new WorkspaceValidationException("invalid_argument", $"Step '{resolvedStepId}' does not belong to task '{taskId}'.");
                if (step.Status == WorkStepStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Cannot create approval on cancelled step '{resolvedStepId}'.");
                }
                resolvedOperationId = step.OperationId;
            }

            string kindStr = WorkFormatters.FormatApprovalKind(request.Kind);
            Execute("""
                INSERT INTO work_approvals (
                    id, project_id, task_id, step_id, operation_id, source, request_id_key, kind,
                    provider_thread_id, provider_turn_id, provider_item_id, command_text,
                    working_directory, grant_root, reason, status, decision, created_utc, resolved_utc
                )
                VALUES (
                    $id, $pid, $tid, $sid, $opId, $source, $reqKey, $kind,
                    $pThread, $pTurn, $pItem, $cmd,
                    $cwd, $grantRoot, $reason, 'pending', NULL, $created, NULL
                );
                """, transaction,
                ("$id", approvalId),
                ("$pid", projectId),
                ("$tid", taskId),
                ("$sid", (object?)resolvedStepId ?? DBNull.Value),
                ("$opId", (object?)resolvedOperationId ?? DBNull.Value),
                ("$source", WorkFormatters.FormatApprovalSource(source)),
                ("$reqKey", request.RequestIdKey ?? ""),
                ("$kind", kindStr),
                ("$pThread", (object?)NullIfEmpty(request.ThreadId) ?? DBNull.Value),
                ("$pTurn", (object?)NullIfEmpty(request.TurnId) ?? DBNull.Value),
                ("$pItem", (object?)NullIfEmpty(request.ItemId) ?? DBNull.Value),
                ("$cmd", (object?)request.Command ?? DBNull.Value),
                ("$cwd", (object?)request.WorkingDirectory ?? DBNull.Value),
                ("$grantRoot", (object?)request.GrantRoot ?? DBNull.Value),
                ("$reason", (object?)request.Reason ?? DBNull.Value),
                ("$created", now));

            string targetDesc = request.Kind == CodexApprovalKind.CommandExecution
                ? (request.Command ?? "(command)")
                : (request.GrantRoot ?? request.Reason ?? "(file change)");
            AppendWorkHistoryEventInternal(
                taskId: taskId,
                stepId: resolvedStepId,
                operationId: resolvedOperationId,
                eventKind: "approval_requested",
                status: "pending",
                summary: $"Provider approval requested ({kindStr}): {targetDesc}",
                detailsJson: JsonSerializer.Serialize(new
                {
                    approvalId,
                    kind = kindStr,
                    requestIdKey = request.RequestIdKey,
                    command = request.Command,
                    workingDirectory = request.WorkingDirectory,
                    grantRoot = request.GrantRoot,
                    reason = request.Reason
                }, WorkJsonOptions),
                createdUtc: now,
                transaction: transaction);

            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid;", transaction,
                ("$updated", now),
                ("$tid", taskId));

            var created = GetWorkApprovalInternal(approvalId, transaction)!;
            transaction.Commit();
            return created;
        }
    }

    internal WorkApprovalRecord ResolveWorkApproval(string approvalId, CodexApprovalDecision decision)
    {
        string decisionStr = WorkFormatters.FormatCodexApprovalDecision(decision);

        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var existing = GetWorkApprovalInternal(approvalId, transaction)
                ?? throw new WorkspaceNotFoundException("approval_not_found", $"Work approval '{approvalId}' was not found.");

            var taskHeader = GetTaskHeaderInternal(existing.TaskId, transaction);
            if (taskHeader is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot resolve approval '{approvalId}' while task '{existing.TaskId}' is cancelled.");
            }

            if (existing.Status == WorkApprovalStatus.Resolved)
            {
                if (existing.Decision == decision)
                {
                    transaction.Commit();
                    return existing;
                }

                string priorDecision = existing.Decision is { } prev
                    ? WorkFormatters.FormatCodexApprovalDecision(prev)
                    : "resolved";
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Work approval '{approvalId}' was already resolved as '{priorDecision}' and cannot be overwritten.");
            }

            Execute("""
                UPDATE work_approvals
                SET status = 'resolved',
                    decision = $decision,
                    resolved_utc = $resolved
                WHERE id = $id;
                """, transaction,
                ("$decision", decisionStr),
                ("$resolved", now),
                ("$id", approvalId));

            if (existing.StepId is not null)
            {
                var linkedStep = GetWorkStepInternal(existing.StepId, transaction);
                if (linkedStep is not null &&
                    linkedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled or WorkStepStatus.Denied))
                {
                    Execute("UPDATE work_steps SET approval_id = $aid, updated_utc = $updated WHERE id = $sid AND status NOT IN ('completed', 'running', 'committing', 'cancelled', 'denied');",
                        transaction,
                        ("$aid", approvalId),
                        ("$updated", now),
                        ("$sid", linkedStep.Id));
                }
            }

            string kindStr = WorkFormatters.FormatApprovalKind(existing.Kind);
            AppendWorkHistoryEventInternal(
                taskId: existing.TaskId,
                stepId: existing.StepId,
                operationId: existing.OperationId,
                eventKind: "approval_resolved",
                status: decisionStr,
                summary: $"Provider approval ({kindStr}) decided: {decisionStr}.",
                detailsJson: JsonSerializer.Serialize(new { approvalId, kind = kindStr, decision = decisionStr }, WorkJsonOptions),
                createdUtc: now,
                transaction: transaction);

            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", transaction,
                ("$updated", now),
                ("$tid", existing.TaskId));
            RefreshTaskStatusOutOfAwaitingApprovalInternal(existing.TaskId, now, transaction);

            var updated = GetWorkApprovalInternal(approvalId, transaction)!;
            transaction.Commit();
            return updated;
        }
    }

    internal (WorkTask Task, IReadOnlyList<string> CancelledStepIds, IReadOnlyList<string> StagingFilesToDelete) FinalizeTaskCancellation(
        string taskId,
        IReadOnlyList<string> commandCancelledStepIds)
    {
        lock (_gate)
        {
            long now = NowUtcMs();
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(taskId, transaction)
                ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{taskId}' was not found.");
            bool wasAlreadyCancelled = taskHeader.Status == WorkTaskStatus.Cancelled;

            var steps = ListWorkStepsInternal(taskId, transaction);
            var commandCancelledSet = new HashSet<string>(commandCancelledStepIds, StringComparer.Ordinal);
            var newlyCancelledStepIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (var step in steps)
            {
                if (step.Status is WorkStepStatus.Running or WorkStepStatus.Committing ||
                    (commandCancelledSet.Contains(step.Id) &&
                     step.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)))
                {
                    Execute("""
                        UPDATE work_steps
                        SET status = 'cancelled',
                            error_code = 'cancelled',
                            outcome_summary = CASE WHEN outcome_summary = '' THEN 'Cancelled by user.' ELSE outcome_summary END,
                            updated_utc = $updated
                        WHERE id = $sid AND status NOT IN ('completed', 'denied');
                        """, transaction,
                        ("$updated", now),
                        ("$sid", step.Id));
                    newlyCancelledStepIds.Add(step.Id);
                }
                else if (!wasAlreadyCancelled &&
                         commandCancelledSet.Contains(step.Id) &&
                         step.Status != WorkStepStatus.Completed &&
                         step.Status != WorkStepStatus.Denied)
                {
                    newlyCancelledStepIds.Add(step.Id);
                }
            }

            var stagedChanges = ListWorkStagedChangesForTaskInternal(taskId, transaction);
            var stagingFilesToDelete = new List<string>();
            foreach (var sc in stagedChanges)
            {
                if (sc.Status is WorkStagedChangeStatus.Staged or WorkStagedChangeStatus.Committing)
                {
                    stagingFilesToDelete.Add(sc.StagingFilePath);
                    if (sc.Status == WorkStagedChangeStatus.Committing)
                    {
                        UnconsumeOnceGrantIfNeededInternal(sc.GrantId, now, transaction);
                        if (!string.IsNullOrWhiteSpace(sc.UndoBackupPath))
                            stagingFilesToDelete.Add(sc.UndoBackupPath);
                    }

                    Execute("""
                        UPDATE work_staged_changes
                        SET status = 'cancelled',
                            undo_backup_path = NULL,
                            grant_id = CASE WHEN status = 'committing' THEN NULL ELSE grant_id END,
                            updated_utc = $updated
                        WHERE id = $id;
                        """,
                        transaction, ("$updated", now), ("$id", sc.Id));
                }
            }

            var cmdRuns = ListWorkCommandRunsForTaskInternal(taskId, transaction);
            foreach (var run in cmdRuns)
            {
                if (run.Status is WorkCommandStatus.Previewed or WorkCommandStatus.Running or WorkCommandStatus.Interrupted)
                {
                    Execute("""
                        UPDATE work_command_runs
                        SET status = 'cancelled',
                            cancelled = 1,
                            error_code = 'cancelled',
                            completed_utc = COALESCE(completed_utc, $updated)
                        WHERE id = $id;
                        """, transaction,
                        ("$updated", now),
                        ("$id", run.CommandRunId));
                }
            }

            var pendingApprovals = ListWorkApprovalsInternal(taskId, transaction)
                .Where(static a => a.Status == WorkApprovalStatus.Pending)
                .ToList();
            foreach (var pendingApproval in pendingApprovals)
            {
                Execute("""
                    UPDATE work_approvals
                    SET status = 'resolved',
                        decision = 'cancel',
                        resolved_utc = $updated
                    WHERE id = $id AND status = 'pending';
                    """, transaction,
                    ("$updated", now),
                    ("$id", pendingApproval.Id));

                if (!wasAlreadyCancelled)
                {
                    string kindStr = WorkFormatters.FormatApprovalKind(pendingApproval.Kind);
                    AppendWorkHistoryEventInternal(
                        taskId: taskId,
                        stepId: pendingApproval.StepId,
                        operationId: pendingApproval.OperationId,
                        eventKind: "approval_resolved",
                        status: "cancel",
                        summary: $"Provider approval ({kindStr}) decided: cancel.",
                        detailsJson: JsonSerializer.Serialize(new { approvalId = pendingApproval.Id, kind = kindStr, decision = "cancel" }, WorkJsonOptions),
                        createdUtc: now,
                        transaction: transaction);
                }
            }

            Execute("DELETE FROM work_agent_checkpoints WHERE task_id = $tid;",
                transaction, ("$tid", taskId));

            Execute("""
                UPDATE work_agent_runs
                SET status = 'stopped',
                    completed_utc = COALESCE(completed_utc, $updated),
                    error_code = COALESCE(error_code, 'cancelled'),
                    updated_utc = $updated
                WHERE task_id = $tid AND status IN ('running', 'waiting_approval');
                """, transaction, ("$updated", now), ("$tid", taskId));

            if (wasAlreadyCancelled)
            {
                var existingCancelledTask = GetWorkTaskInternal(taskId, transaction)!;
                transaction.Commit();
                return (existingCancelledTask, [], stagingFilesToDelete);
            }

            Execute("UPDATE work_tasks SET status = 'cancelled', updated_utc = $updated WHERE id = $tid;",
                transaction, ("$updated", now), ("$tid", taskId));

            var orderedCancelledIds = steps
                .Where(s => newlyCancelledStepIds.Contains(s.Id) && s.Status != WorkStepStatus.Completed)
                .Select(s => s.Id)
                .ToList();

            AppendWorkHistoryEventInternal(
                taskId: taskId,
                stepId: null,
                operationId: null,
                eventKind: "task_cancelled",
                status: "cancelled",
                summary: $"Cancelled task ({orderedCancelledIds.Count} active step(s) stopped).",
                detailsJson: JsonSerializer.Serialize(new { cancelledStepIds = orderedCancelledIds }, WorkJsonOptions),
                createdUtc: now,
                transaction: transaction);

            var updatedTask = GetWorkTaskInternal(taskId, transaction)!;
            transaction.Commit();
            return (updatedTask, orderedCancelledIds, stagingFilesToDelete);
        }
    }

    internal (WorkReconciliationReport Report, IReadOnlyList<string> StagingFilesToDelete) ApplyTaskReconciliation(
        string taskId,
        Func<string?, string, (string CanonicalRoot, string ResolvedPath)> scopedFilePathResolver,
        bool hasActiveTaskCommand)
    {
        long now = NowUtcMs();
        var undoBackupsToDelete = new List<string>();
        WorkReconciliationReport report;
        var stagingFilesToDelete = new List<string>();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(taskId, transaction)
                ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{taskId}' was not found.");
            if (taskHeader.Status == WorkTaskStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot reconcile task '{taskId}' while its status is 'cancelled'.");
            }
            var project = GetProjectInternal(taskHeader.ProjectId, transaction)
                ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{taskHeader.ProjectId}' was not found.");

            var steps = ListWorkStepsInternal(taskId, transaction);
            var stagedList = ListWorkStagedChangesForTaskInternal(taskId, transaction);
            var cmdList = ListWorkCommandRunsForTaskInternal(taskId, transaction);

            var alreadyCompletedStepIds = new List<string>();
            var reconciledFromDiskStepIds = new List<string>();
            var pendingRetryStepIds = new List<string>();
            bool hasInterruptedStep = false;

            foreach (var step in steps)
            {
                if (step.Status == WorkStepStatus.Completed)
                {
                    alreadyCompletedStepIds.Add(step.Id);
                    continue;
                }

                if (step.Status is WorkStepStatus.Denied or WorkStepStatus.Cancelled)
                {
                    continue;
                }

                if (step.Status is WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Interrupted)
                {
                    var matchingStaged = stagedList
                        .Where(sc => sc.Status is not (WorkStagedChangeStatus.Denied or WorkStagedChangeStatus.Cancelled or WorkStagedChangeStatus.Undone) &&
                                     (string.Equals(sc.StepId, step.Id, StringComparison.Ordinal) ||
                                      string.Equals(sc.OperationId, step.OperationId, StringComparison.Ordinal)))
                        .OrderByDescending(sc => sc.Status == WorkStagedChangeStatus.Committed)
                        .ThenByDescending(sc => sc.Status == WorkStagedChangeStatus.Committing)
                        .ThenByDescending(sc => string.Equals(sc.Id, step.StagedChangeId, StringComparison.Ordinal))
                        .ThenByDescending(sc => sc.CreatedUtc)
                        .FirstOrDefault();

                    if (matchingStaged is not null)
                    {
                        bool landed = matchingStaged.Status == WorkStagedChangeStatus.Committed;
                        string? canonicalRoot = null;
                        string? resolvedTarget = null;

                        if (!string.IsNullOrWhiteSpace(project.RootPath))
                        {
                            try
                            {
                                (canonicalRoot, resolvedTarget) = scopedFilePathResolver(project.RootPath, matchingStaged.RelativePath);
                                if (!landed &&
                                    File.Exists(resolvedTarget) &&
                                    (!matchingStaged.SourceExists ||
                                     matchingStaged.CommittedSha256 is not null ||
                                     !string.Equals(matchingStaged.SourceSha256, matchingStaged.ProposedSha256, StringComparison.OrdinalIgnoreCase)))
                                {
                                    var (liveSha, _, _) = ComputeFileSha256AndHeader(resolvedTarget);
                                    string expectedSha = matchingStaged.CommittedSha256 ?? matchingStaged.ProposedSha256;
                                    if (string.Equals(liveSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                                    {
                                        landed = true;
                                    }
                                }
                            }
                            catch (WorkspaceException)
                            {
                            }
                        }

                        if (landed)
                        {
                            string finalSha = matchingStaged.CommittedSha256 ?? matchingStaged.ProposedSha256;
                            WorkspaceAsset? syncedAsset = null;
                            if (canonicalRoot is not null && resolvedTarget is not null && File.Exists(resolvedTarget))
                            {
                                syncedAsset = SyncWorkspaceFileAssetAfterWriteInternal(
                                    projectId: project.Id,
                                    canonicalRoot: canonicalRoot,
                                    canonicalFilePath: resolvedTarget,
                                    fileNowExists: true,
                                    priorSourceExists: matchingStaged.SourceExists,
                                    priorSourceSha256: matchingStaged.SourceSha256,
                                    priorSourceByteLength: matchingStaged.SourceByteLength,
                                    transaction: transaction);
                            }

                            string? resolvedGrantId = matchingStaged.GrantId;
                            if (resolvedGrantId is not null)
                            {
                                Execute(
                                    "UPDATE work_grants SET consumed = 1, updated_utc = $updated WHERE id = $gid AND scope_kind = 'once' AND decision = 'allow' AND revoked = 0 AND consumed = 0;",
                                    transaction,
                                    ("$updated", now),
                                    ("$gid", resolvedGrantId));
                            }
                            else
                            {
                                resolvedGrantId = ResolveAndConsumeReconciledWriteGrantInternal(
                                    projectId: project.Id,
                                    taskId: taskId,
                                    stepId: step.Id,
                                    stepOperationId: step.OperationId,
                                    stagedOperationId: matchingStaged.OperationId,
                                    resolvedTargetPath: resolvedTarget ?? matchingStaged.TargetPath,
                                    nowUtc: now,
                                    transaction: transaction);
                            }

                            Execute("""
                                UPDATE work_staged_changes
                                SET status = 'committed',
                                    committed_sha256 = $commSha,
                                    committed_asset_id = COALESCE($assetId, committed_asset_id),
                                    committed_revision_id = COALESCE($revId, committed_revision_id),
                                    committed_revision_number = COALESCE($revNum, committed_revision_number),
                                    grant_id = COALESCE($grantId, grant_id),
                                    execution_count = 1,
                                    updated_utc = $updated
                                WHERE id = $id;
                                """, transaction,
                                ("$commSha", finalSha),
                                ("$assetId", (object?)syncedAsset?.Id ?? DBNull.Value),
                                ("$revId", (object?)syncedAsset?.CurrentRevisionId ?? DBNull.Value),
                                ("$revNum", (object?)syncedAsset?.CurrentRevisionNumber ?? DBNull.Value),
                                ("$grantId", (object?)resolvedGrantId ?? DBNull.Value),
                                ("$updated", now),
                                ("$id", matchingStaged.Id));

                            Execute("""
                                UPDATE work_steps
                                SET status = 'completed',
                                    target_path = $relPath,
                                    source_revision_id = $srcRevId,
                                    source_sha256 = $srcSha,
                                    approval_id = COALESCE($grantId, approval_id),
                                    staged_change_id = $scId,
                                    execution_count = 1,
                                    result_sha256 = $commSha,
                                    outcome_summary = 'Reconciled completed file write from disk SHA-256.',
                                    error_code = NULL,
                                    updated_utc = $updated
                                WHERE id = $sid;
                                """, transaction,
                                ("$relPath", matchingStaged.RelativePath),
                                ("$srcRevId", (object?)matchingStaged.SourceRevisionId ?? DBNull.Value),
                                ("$srcSha", (object?)matchingStaged.SourceSha256 ?? DBNull.Value),
                                ("$grantId", (object?)resolvedGrantId ?? DBNull.Value),
                                ("$scId", matchingStaged.Id),
                                ("$commSha", finalSha),
                                ("$updated", now),
                                ("$sid", step.Id));

                            AppendWorkHistoryEventInternal(
                                taskId: taskId,
                                stepId: step.Id,
                                operationId: step.OperationId,
                                eventKind: "step_reconciled_from_disk",
                                status: "completed",
                                summary: $"Reconciled landed file change '{matchingStaged.RelativePath}' without re-executing.",
                                detailsJson: JsonSerializer.Serialize(new { stagedChangeId = matchingStaged.Id, committedSha256 = finalSha }, WorkJsonOptions),
                                createdUtc: now,
                                transaction: transaction);

                            stagingFilesToDelete.Add(matchingStaged.StagingFilePath);
                            reconciledFromDiskStepIds.Add(step.Id);
                            continue;
                        }

                        if (matchingStaged.Status == WorkStagedChangeStatus.Committing)
                        {
                            UnconsumeOnceGrantIfNeededInternal(matchingStaged.GrantId, now, transaction);
                            if (!string.IsNullOrWhiteSpace(matchingStaged.UndoBackupPath))
                            {
                                undoBackupsToDelete.Add(matchingStaged.UndoBackupPath);
                            }

                            Execute("""
                                UPDATE work_staged_changes
                                SET status = 'staged',
                                    undo_backup_path = NULL,
                                    grant_id = NULL,
                                    updated_utc = $updated
                                WHERE id = $id;
                                """,
                                transaction, ("$updated", now), ("$id", matchingStaged.Id));
                        }

                        if (step.Status != WorkStepStatus.Interrupted)
                        {
                            Execute("""
                                UPDATE work_steps
                                SET status = 'interrupted',
                                    approval_id = CASE WHEN status = 'committing' THEN NULL ELSE approval_id END,
                                    execution_count = 0,
                                    outcome_summary = 'Interrupted before file write completed.',
                                    updated_utc = $updated
                                WHERE id = $sid;
                                """, transaction,
                                ("$updated", now),
                                ("$sid", step.Id));
                        }

                        hasInterruptedStep = true;
                        pendingRetryStepIds.Add(step.Id);
                        continue;
                    }

                    var matchingCmd = cmdList
                        .Where(c => string.Equals(c.StepId, step.Id, StringComparison.Ordinal) ||
                                    string.Equals(c.OperationId, step.OperationId, StringComparison.Ordinal))
                        .OrderByDescending(c => c.Status == WorkCommandStatus.Completed)
                        .ThenByDescending(c => c.Status == WorkCommandStatus.Running)
                        .ThenByDescending(c => string.Equals(c.CommandRunId, step.CommandRunId, StringComparison.Ordinal))
                        .ThenByDescending(c => c.CreatedUtc)
                        .FirstOrDefault();

                    if (matchingCmd is { Status: WorkCommandStatus.Completed })
                    {
                        Execute("""
                            UPDATE work_steps
                            SET status = 'completed',
                                approval_id = COALESCE($grantId, approval_id),
                                command_run_id = $cmdId,
                                execution_count = 1,
                                exit_code = $exitCode,
                                outcome_summary = 'Reconciled completed command run.',
                                error_code = NULL,
                                updated_utc = $updated
                            WHERE id = $sid;
                            """, transaction,
                            ("$grantId", (object?)matchingCmd.GrantId ?? DBNull.Value),
                            ("$cmdId", matchingCmd.CommandRunId),
                            ("$exitCode", (object?)matchingCmd.ExitCode ?? DBNull.Value),
                            ("$updated", now),
                            ("$sid", step.Id));

                        AppendWorkHistoryEventInternal(
                            taskId: taskId,
                            stepId: step.Id,
                            operationId: step.OperationId,
                            eventKind: "step_reconciled_from_disk",
                            status: "completed",
                            summary: $"Reconciled completed command '{matchingCmd.CommandDisplay}'.",
                            detailsJson: JsonSerializer.Serialize(new { commandRunId = matchingCmd.CommandRunId }, WorkJsonOptions),
                            createdUtc: now,
                            transaction: transaction);

                        reconciledFromDiskStepIds.Add(step.Id);
                        continue;
                    }

                    if (!hasActiveTaskCommand)
                    {
                        if (matchingCmd is { Status: WorkCommandStatus.Running })
                        {
                            UnconsumeOnceGrantIfNeededInternal(matchingCmd.GrantId, now, transaction);
                            Execute("""
                                UPDATE work_command_runs
                                SET status = 'interrupted',
                                    grant_id = NULL,
                                    execution_count = 0,
                                    error_code = 'interrupted',
                                    completed_utc = $updated
                                WHERE id = $id;
                                """,
                                transaction, ("$updated", now), ("$id", matchingCmd.CommandRunId));
                        }

                        if (step.Status != WorkStepStatus.Interrupted)
                        {
                            Execute("""
                                UPDATE work_steps
                                SET status = 'interrupted',
                                    approval_id = NULL,
                                    execution_count = 0,
                                    error_code = 'interrupted',
                                    outcome_summary = 'Step interrupted before completion.',
                                    updated_utc = $updated
                                WHERE id = $sid;
                                """, transaction,
                                ("$updated", now),
                                ("$sid", step.Id));
                        }
                    }

                    hasInterruptedStep = true;
                    pendingRetryStepIds.Add(step.Id);
                    continue;
                }

                if (step.Status is WorkStepStatus.Pending or WorkStepStatus.AwaitingApproval or WorkStepStatus.Failed)
                {
                    pendingRetryStepIds.Add(step.Id);
                }
            }

            WorkTaskStatus nextTaskStatus = taskHeader.Status;
            if (pendingRetryStepIds.Count == 0 &&
                (alreadyCompletedStepIds.Count + reconciledFromDiskStepIds.Count) > 0 &&
                taskHeader.Status is not WorkTaskStatus.Cancelled)
            {
                nextTaskStatus = WorkTaskStatus.Completed;
            }
            else if (hasInterruptedStep && taskHeader.Status is not (WorkTaskStatus.Paused or WorkTaskStatus.Cancelled))
            {
                nextTaskStatus = WorkTaskStatus.Interrupted;
            }

            Execute("UPDATE work_tasks SET status = $status, updated_utc = $updated WHERE id = $tid;",
                transaction,
                ("$status", WorkFormatters.FormatTaskStatus(nextTaskStatus)),
                ("$updated", now),
                ("$tid", taskId));

            AppendWorkHistoryEventInternal(
                taskId: taskId,
                stepId: null,
                operationId: null,
                eventKind: "task_reconciled",
                status: WorkFormatters.FormatTaskStatus(nextTaskStatus),
                summary: $"Reconciled task ({alreadyCompletedStepIds.Count} already completed, {reconciledFromDiskStepIds.Count} reconciled from disk, {pendingRetryStepIds.Count} pending retry).",
                detailsJson: JsonSerializer.Serialize(new
                {
                    alreadyCompletedStepIds,
                    reconciledFromDiskStepIds,
                    pendingRetryStepIds
                }, WorkJsonOptions),
                createdUtc: now,
                transaction: transaction);

            var hydratedTask = GetWorkTaskInternal(taskId, transaction)!;
            transaction.Commit();
            report = new WorkReconciliationReport(
                TaskId: taskId,
                AlreadyCompletedStepIds: alreadyCompletedStepIds,
                ReconciledFromDiskStepIds: reconciledFromDiskStepIds,
                PendingRetryStepIds: pendingRetryStepIds,
                Task: hydratedTask);
        }

        foreach (string undoBackupPath in undoBackupsToDelete)
        {
            WorkFileTools.TryDeleteFileBestEffort(undoBackupPath);
        }

        return (report, stagingFilesToDelete);
    }

    internal bool MarkStepNoteCompleted(string stepId)
    {
        long now = NowUtcMs();
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var step = GetWorkStepInternal(stepId, transaction)
                ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{stepId}' was not found.");

            var taskHeader = GetTaskHeaderInternal(step.TaskId, transaction);
            if (step.Status == WorkStepStatus.Cancelled || taskHeader is { Status: WorkTaskStatus.Cancelled })
            {
                transaction.Commit();
                return false;
            }

            if (step.Status == WorkStepStatus.Completed)
            {
                transaction.Commit();
                return true;
            }

            Execute("""
                UPDATE work_steps
                SET status = 'completed',
                    execution_count = 1,
                    outcome_summary = 'Note step completed.',
                    error_code = NULL,
                    updated_utc = $updated
                WHERE id = $sid AND status <> 'cancelled';
                """, transaction,
                ("$updated", now),
                ("$sid", step.Id));

            AppendWorkHistoryEventInternal(
                taskId: step.TaskId,
                stepId: step.Id,
                operationId: step.OperationId,
                eventKind: "step_completed",
                status: "completed",
                summary: $"Completed note step '{step.Title}'.",
                detailsJson: null,
                createdUtc: now,
                transaction: transaction);

            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';",
                transaction, ("$updated", now), ("$tid", step.TaskId));
            transaction.Commit();
            return true;
        }
    }

    internal void MarkStepAndTaskAwaitingApproval(string taskId, string stepId, string reason)
    {
        long now = NowUtcMs();
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var taskHeader = GetTaskHeaderInternal(taskId, transaction);
            if (taskHeader is null || taskHeader.Status == WorkTaskStatus.Cancelled)
            {
                transaction.Commit();
                return;
            }

            Execute("""
                UPDATE work_steps
                SET status = 'awaiting_approval',
                    outcome_summary = $reason,
                    updated_utc = $updated
                WHERE id = $sid AND status NOT IN ('completed', 'running', 'committing', 'cancelled');
                """, transaction,
                ("$reason", reason),
                ("$updated", now),
                ("$sid", stepId));

            Execute("""
                UPDATE work_tasks
                SET status = 'awaiting_approval',
                    updated_utc = $updated
                WHERE id = $tid AND status <> 'cancelled';
                """, transaction,
                ("$updated", now),
                ("$tid", taskId));

            AppendWorkHistoryEventInternal(
                taskId: taskId,
                stepId: stepId,
                operationId: null,
                eventKind: "awaiting_approval",
                status: "awaiting_approval",
                summary: reason,
                detailsJson: null,
                createdUtc: now,
                transaction: transaction);

            transaction.Commit();
        }
    }

    // ==================== Thread Mode State (m5-mode-switch) ====================

    public ThreadModeState GetThreadModeState(
        string threadId,
        ChatStore? chatStore = null,
        bool requireKnownThread = true)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");

        string trimmedThreadId = threadId.Trim();
        string? chatDraftFallback = null;
        bool existsInChatStore = false;

        if (chatStore is not null)
        {
            var chatThread = chatStore.ListThreads().FirstOrDefault(t => string.Equals(t.Id, trimmedThreadId, StringComparison.Ordinal));
            if (chatThread is not null)
            {
                existsInChatStore = true;
                chatDraftFallback = chatThread.Draft;
            }
        }

        lock (_gate)
        {
            var existingState = GetThreadModeStateInternal(trimmedThreadId, null);
            var binding = GetThreadBindingInternal(trimmedThreadId, null);

            if (existingState is not null)
            {
                if (binding is not null && existingState.ProjectId is null && binding.ProjectId is not null)
                {
                    return existingState with { ProjectId = binding.ProjectId };
                }

                return existingState;
            }

            if (binding is null && !existsInChatStore && requireKnownThread)
            {
                throw new WorkspaceNotFoundException("thread_not_found", $"Thread '{trimmedThreadId}' was not found.");
            }

            if (binding is null && existsInChatStore)
            {
                using var tx = BeginTransaction();
                long nowBind = NowUtcMs();
                Execute("""
                    INSERT INTO project_threads (thread_id, project_id, is_private, draft, title, updated_utc)
                    VALUES ($tid, NULL, 0, $draft, $title, $updated)
                    ON CONFLICT(thread_id) DO NOTHING;
                    """, tx,
                    ("$tid", trimmedThreadId),
                    ("$draft", chatDraftFallback ?? ""),
                    ("$title", ChatStore.DefaultTitle),
                    ("$updated", nowBind));
                binding = GetThreadBindingInternal(trimmedThreadId, tx);
                tx.Commit();
            }

            return new ThreadModeState(
                ThreadId: trimmedThreadId,
                ProjectId: binding?.ProjectId,
                ActiveMode: WorkSurfaceMode.Chat,
                Draft: binding?.Draft ?? chatDraftFallback ?? "",
                SelectionStart: 0,
                SelectionEnd: 0,
                CaretIndex: 0,
                ChatScrollOffsetY: 0,
                WorkScrollOffsetY: 0,
                SelectedTaskId: null,
                SelectedStepId: null,
                SelectedAssetIds: [],
                SelectedExplorerRelativePath: null,
                UpdatedUtc: binding?.UpdatedUtc ?? NowUtcMs());
        }
    }

    public ThreadModeState SaveThreadModeState(
        ThreadModeStateUpdate update,
        ChatStore? chatStore = null,
        bool requireKnownThread = true)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (string.IsNullOrWhiteSpace(update.ThreadId))
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");
        if (update.SelectionStart is < 0)
            throw new WorkspaceValidationException("invalid_argument", "SelectionStart must be non-negative.");
        if (update.SelectionEnd is < 0)
            throw new WorkspaceValidationException("invalid_argument", "SelectionEnd must be non-negative.");
        if (update.CaretIndex is < 0)
            throw new WorkspaceValidationException("invalid_argument", "CaretIndex must be non-negative.");
        if (update.ChatScrollOffsetY is { } chatY && (!double.IsFinite(chatY) || chatY < 0))
            throw new WorkspaceValidationException("invalid_argument", "ChatScrollOffsetY must be a finite non-negative number.");
        if (update.WorkScrollOffsetY is { } workY && (!double.IsFinite(workY) || workY < 0))
            throw new WorkspaceValidationException("invalid_argument", "WorkScrollOffsetY must be a finite non-negative number.");

        string trimmedThreadId = update.ThreadId.Trim();
        string? chatDraftFallback = null;
        bool existsInChatStore = false;

        if (chatStore is not null)
        {
            var chatThread = chatStore.ListThreads().FirstOrDefault(t => string.Equals(t.Id, trimmedThreadId, StringComparison.Ordinal));
            if (chatThread is not null)
            {
                existsInChatStore = true;
                chatDraftFallback = chatThread.Draft;
            }
        }

        long now = NowUtcMs();
        ThreadModeState saved;

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            var existing = GetThreadModeStateInternal(trimmedThreadId, transaction);
            var binding = GetThreadBindingInternal(trimmedThreadId, transaction);

            if (existing is null && binding is null && !existsInChatStore && requireKnownThread)
            {
                throw new WorkspaceNotFoundException("thread_not_found", $"Thread '{trimmedThreadId}' was not found.");
            }

            string? normalizedUpdateProjectId = string.IsNullOrWhiteSpace(update.ProjectId) ? null : update.ProjectId.Trim();
            if (normalizedUpdateProjectId is not null && GetProjectInternal(normalizedUpdateProjectId, transaction) is null)
            {
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{normalizedUpdateProjectId}' was not found.");
            }

            WorkSurfaceMode nextMode = update.ActiveMode ?? existing?.ActiveMode ?? WorkSurfaceMode.Chat;
            string? nextProjectId = normalizedUpdateProjectId ?? existing?.ProjectId ?? binding?.ProjectId;
            string nextDraft = update.Draft ?? existing?.Draft ?? binding?.Draft ?? chatDraftFallback ?? "";
            int nextSelStart = update.SelectionStart ?? existing?.SelectionStart ?? 0;
            int nextSelEnd = update.SelectionEnd ?? existing?.SelectionEnd ?? 0;
            int nextCaret = update.CaretIndex ?? existing?.CaretIndex ?? 0;
            double nextChatScrollY = update.ChatScrollOffsetY ?? existing?.ChatScrollOffsetY ?? 0;
            double nextWorkScrollY = update.WorkScrollOffsetY ?? existing?.WorkScrollOffsetY ?? 0;

            string? nextTaskId = update.ClearSelectedTaskId
                ? null
                : (update.SelectedTaskId is not null
                    ? NullIfEmpty(update.SelectedTaskId)
                    : existing?.SelectedTaskId);

            string? nextStepId = update.ClearSelectedStepId
                ? null
                : (update.SelectedStepId is not null
                    ? NullIfEmpty(update.SelectedStepId)
                    : existing?.SelectedStepId);

            IReadOnlyList<string> nextAssetIds = update.SelectedAssetIds is not null
                ? update.SelectedAssetIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct(StringComparer.Ordinal).ToArray()
                : (existing?.SelectedAssetIds ?? []);

            string? nextExplorerPath = update.ClearSelectedExplorerRelativePath
                ? null
                : (update.SelectedExplorerRelativePath is not null
                    ? NullIfEmpty(update.SelectedExplorerRelativePath)
                    : existing?.SelectedExplorerRelativePath);

            string assetIdsJson = JsonSerializer.Serialize(nextAssetIds, WorkJsonOptions);

            Execute("""
                INSERT INTO thread_mode_states (
                    thread_id, project_id, active_mode, draft, selection_start, selection_end, caret_index,
                    chat_scroll_offset_y, work_scroll_offset_y, selected_task_id, selected_step_id,
                    selected_asset_ids_json, selected_explorer_relative_path, updated_utc
                )
                VALUES (
                    $tid, $pid, $mode, $draft, $selStart, $selEnd, $caret,
                    $chatY, $workY, $taskId, $stepId,
                    $assetIdsJson, $explorerPath, $updated
                )
                ON CONFLICT(thread_id) DO UPDATE SET
                    project_id = excluded.project_id,
                    active_mode = excluded.active_mode,
                    draft = excluded.draft,
                    selection_start = excluded.selection_start,
                    selection_end = excluded.selection_end,
                    caret_index = excluded.caret_index,
                    chat_scroll_offset_y = excluded.chat_scroll_offset_y,
                    work_scroll_offset_y = excluded.work_scroll_offset_y,
                    selected_task_id = excluded.selected_task_id,
                    selected_step_id = excluded.selected_step_id,
                    selected_asset_ids_json = excluded.selected_asset_ids_json,
                    selected_explorer_relative_path = excluded.selected_explorer_relative_path,
                    updated_utc = excluded.updated_utc;
                """, transaction,
                ("$tid", trimmedThreadId),
                ("$pid", (object?)nextProjectId ?? DBNull.Value),
                ("$mode", WorkFormatters.FormatSurfaceMode(nextMode)),
                ("$draft", nextDraft),
                ("$selStart", nextSelStart),
                ("$selEnd", nextSelEnd),
                ("$caret", nextCaret),
                ("$chatY", nextChatScrollY),
                ("$workY", nextWorkScrollY),
                ("$taskId", (object?)nextTaskId ?? DBNull.Value),
                ("$stepId", (object?)nextStepId ?? DBNull.Value),
                ("$assetIdsJson", assetIdsJson),
                ("$explorerPath", (object?)nextExplorerPath ?? DBNull.Value),
                ("$updated", now));

            if (binding is not null)
            {
                if (update.Draft is not null || (normalizedUpdateProjectId is not null && binding.ProjectId != normalizedUpdateProjectId))
                {
                    Execute("""
                        UPDATE project_threads
                        SET draft = $draft,
                            project_id = COALESCE($pid, project_id),
                            updated_utc = $updated
                        WHERE thread_id = $tid;
                        """, transaction,
                        ("$draft", nextDraft),
                        ("$pid", (object?)normalizedUpdateProjectId ?? DBNull.Value),
                        ("$updated", now),
                        ("$tid", trimmedThreadId));
                }
            }
            else if (existsInChatStore)
            {
                Execute("""
                    INSERT INTO project_threads (thread_id, project_id, is_private, draft, title, updated_utc)
                    VALUES ($tid, $pid, 0, $draft, $title, $updated)
                    ON CONFLICT(thread_id) DO UPDATE SET
                        draft = excluded.draft,
                        updated_utc = excluded.updated_utc;
                    """, transaction,
                    ("$tid", trimmedThreadId),
                    ("$pid", (object?)nextProjectId ?? DBNull.Value),
                    ("$draft", nextDraft),
                    ("$title", ChatStore.DefaultTitle),
                    ("$updated", now));
            }

            saved = GetThreadModeStateInternal(trimmedThreadId, transaction)!;
            transaction.Commit();
        }

        if (update.Draft is not null && chatStore is not null && existsInChatStore)
        {
            chatStore.SaveDraft(trimmedThreadId, update.Draft);
        }

        return saved;
    }

    public void DeleteThreadWorkspaceState(string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            return;

        string trimmedThreadId = threadId.Trim();
        lock (_gate)
        {
            using var transaction = BeginTransaction();
            Execute("DELETE FROM thread_mode_states WHERE thread_id = $tid;", transaction, ("$tid", trimmedThreadId));
            Execute("DELETE FROM project_threads WHERE thread_id = $tid;", transaction, ("$tid", trimmedThreadId));
            transaction.Commit();
        }
    }

    // ==================== Internal Transactional Helpers ====================

    private List<string> CollectAndCleanProjectWorkStateInternal(string projectId, SqliteTransaction transaction)
    {
        var tempPaths = new List<string>();
        using (var cmd = Command("""
            SELECT staging_file_path, undo_backup_path
            FROM work_staged_changes
            WHERE project_id = $pid;
            """, transaction, ("$pid", projectId)))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!reader.IsDBNull(0) && reader.GetString(0) is { Length: > 0 } stagingPath)
                    tempPaths.Add(stagingPath);
                if (!reader.IsDBNull(1) && reader.GetString(1) is { Length: > 0 } undoPath)
                    tempPaths.Add(undoPath);
            }
        }

        Execute("""
            UPDATE thread_mode_states
            SET project_id = NULL,
                selected_task_id = NULL,
                selected_step_id = NULL,
                selected_asset_ids_json = '[]',
                selected_explorer_relative_path = NULL
            WHERE project_id = $pid;
            """, transaction, ("$pid", projectId));

        return tempPaths;
    }

    private void DeleteCollectedWorkTempFilesBestEffort(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return;

        string stagingDir = Path.GetFullPath(WorkStagingDirectory);
        string undoDir = Path.GetFullPath(WorkUndoDirectory);

        foreach (string rawPath in paths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            try
            {
                string fullPath = Path.GetFullPath(rawPath);
                if (ScopedFileExplorer.IsSameOrDescendantPath(fullPath, stagingDir) ||
                    ScopedFileExplorer.IsSameOrDescendantPath(fullPath, undoDir))
                {
                    WorkFileTools.TryDeleteFileBestEffort(fullPath);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    private bool HasCommandCancelledHistoryEventInternal(
        string taskId,
        string commandRunId,
        SqliteTransaction transaction)
    {
        using var cmd = Command("""
            SELECT 1 FROM work_history_events
            WHERE task_id = $tid
              AND event_kind = 'command_cancelled'
              AND instr(COALESCE(details_json, ''), $cmdId) > 0
            LIMIT 1;
            """, transaction, ("$tid", taskId), ("$cmdId", commandRunId));
        return cmd.ExecuteScalar() is not null;
    }

    private string? ResolveAndConsumeReconciledWriteGrantInternal(
        string projectId,
        string taskId,
        string stepId,
        string stepOperationId,
        string stagedOperationId,
        string? resolvedTargetPath,
        long nowUtc,
        SqliteTransaction transaction)
    {
        var candidates = new List<(long RowId, WorkGrantRecord Grant)>();
        using (var cmd = Command("""
            SELECT rowid, id, project_id, task_id, step_id, operation_id, scope_kind, capability,
                   resolved_scope_path, decision, reason, consumed, revoked, created_utc, updated_utc
            FROM work_grants
            WHERE project_id = $pid AND capability = 'write' AND revoked = 0
            ORDER BY created_utc DESC, rowid DESC;
            """, transaction, ("$pid", projectId)))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                long rowId = reader.GetInt64(0);
                var grant = new WorkGrantRecord(
                    Id: reader.GetString(1),
                    ProjectId: reader.GetString(2),
                    TaskId: reader.IsDBNull(3) ? null : reader.GetString(3),
                    StepId: reader.IsDBNull(4) ? null : reader.GetString(4),
                    OperationId: reader.IsDBNull(5) ? null : reader.GetString(5),
                    ScopeKind: WorkFormatters.ParseGrantScopeKind(reader.GetString(6)),
                    Capability: WorkFormatters.ParseCapability(reader.GetString(7)),
                    ResolvedScopePath: reader.GetString(8),
                    Decision: WorkFormatters.ParseGrantDecision(reader.GetString(9)),
                    Reason: reader.GetString(10),
                    Consumed: reader.GetInt64(11) != 0,
                    Revoked: reader.GetInt64(12) != 0,
                    CreatedUtc: reader.GetInt64(13),
                    UpdatedUtc: reader.GetInt64(14));
                candidates.Add((rowId, grant));
            }
        }

        if (candidates.Count == 0)
            return null;

        bool CoversTarget(WorkGrantRecord g) =>
            string.IsNullOrWhiteSpace(resolvedTargetPath) ||
            WorkFileTools.IsTargetCoveredByGrantScope(g, resolvedTargetPath);

        var applicableOnce = candidates
            .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.Once &&
                        (string.Equals(c.Grant.OperationId, stepOperationId, StringComparison.Ordinal) ||
                         string.Equals(c.Grant.OperationId, stagedOperationId, StringComparison.Ordinal)) &&
                        CoversTarget(c.Grant) &&
                        (c.Grant.Decision == WorkGrantDecision.Deny ||
                         ((c.Grant.TaskId is null || string.Equals(c.Grant.TaskId, taskId, StringComparison.Ordinal)) &&
                          (c.Grant.StepId is null || string.Equals(c.Grant.StepId, stepId, StringComparison.Ordinal)))))
            .ToList();

        if (applicableOnce.Count > 0)
        {
            if (applicableOnce[0].Grant.Decision == WorkGrantDecision.Deny)
                return null;

            var chosenOnce = applicableOnce
                .Where(c => c.Grant.Decision == WorkGrantDecision.Allow && !c.Grant.Consumed)
                .OrderByDescending(c => string.Equals(c.Grant.StepId, stepId, StringComparison.Ordinal) ? 1 : 0)
                .ThenByDescending(c => string.Equals(c.Grant.TaskId, taskId, StringComparison.Ordinal) ? 1 : 0)
                .ThenByDescending(c => c.Grant.CreatedUtc)
                .ThenByDescending(c => c.RowId)
                .Select(c => c.Grant)
                .FirstOrDefault();

            if (chosenOnce is not null)
            {
                Execute("""
                    UPDATE work_grants
                    SET consumed = 1, updated_utc = $updated
                    WHERE id = $gid AND scope_kind = 'once' AND decision = 'allow' AND revoked = 0 AND consumed = 0;
                    """, transaction, ("$updated", nowUtc), ("$gid", chosenOnce.Id));
                return chosenOnce.Id;
            }
        }

        var bestProjectScope = candidates
            .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.ProjectScope && CoversTarget(c.Grant))
            .OrderByDescending(c =>
                ScopedFileExplorer.TrimTrailingSeparator(
                    ScopedFileExplorer.ResolvePhysicalPathSegmentWise(c.Grant.ResolvedScopePath)).Length)
            .ThenByDescending(c => c.Grant.Decision == WorkGrantDecision.Deny ? 1 : 0)
            .ThenByDescending(c => c.Grant.CreatedUtc)
            .ThenByDescending(c => c.RowId)
            .Select(c => c.Grant)
            .FirstOrDefault();

        return bestProjectScope is { Decision: WorkGrantDecision.Allow } ? bestProjectScope.Id : null;
    }

    private void ConsumeOnceGrantIfNeededInternal(
        string grantId,
        bool consumeOnceGrant,
        long nowUtc,
        SqliteTransaction transaction)
    {
        var grant = GetWorkGrantInternal(grantId, transaction)
            ?? throw new WorkspaceNotFoundException("grant_not_found", $"Grant '{grantId}' was not found.");

        if (grant.Revoked || grant.Decision != WorkGrantDecision.Allow)
            throw new WorkspaceValidationException("permission_denied", $"Grant '{grantId}' is revoked or denied.");

        if (!consumeOnceGrant && grant.ScopeKind != WorkGrantScopeKind.Once)
            return;

        if (grant.ScopeKind == WorkGrantScopeKind.Once)
        {
            int affected = Execute("""
                UPDATE work_grants
                SET consumed = 1, updated_utc = $updated
                WHERE id = $id AND consumed = 0 AND revoked = 0 AND decision = 'allow';
                """, transaction,
                ("$updated", nowUtc),
                ("$id", grantId));

            if (affected != 1)
            {
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"One-operation grant '{grantId}' has already been consumed.");
            }
        }
    }

    private void UnconsumeOnceGrantIfNeededInternal(
        string? grantId,
        long nowUtc,
        SqliteTransaction transaction)
    {
        if (string.IsNullOrWhiteSpace(grantId))
            return;

        Execute("""
            UPDATE work_grants
            SET consumed = 0, updated_utc = $updated
            WHERE id = $id AND scope_kind = 'once' AND decision = 'allow' AND revoked = 0 AND consumed = 1;
            """, transaction,
            ("$updated", nowUtc),
            ("$id", grantId));
    }

    private bool HasCommittedOrCommittingSiblingStagedChangeInternal(
        string stepId,
        string excludedStagedChangeId,
        SqliteTransaction transaction)
    {
        using var cmd = Command("""
            SELECT 1 FROM work_staged_changes
            WHERE step_id = $sid AND id <> $id AND status IN ('committed', 'committing')
            LIMIT 1;
            """, transaction, ("$sid", stepId), ("$id", excludedStagedChangeId));
        return cmd.ExecuteScalar() is not null;
    }

    private bool HasRemainingStagedSiblingInternal(
        string stepId,
        string excludedStagedChangeId,
        SqliteTransaction transaction)
    {
        using var cmd = Command("""
            SELECT 1 FROM work_staged_changes
            WHERE step_id = $sid AND id <> $id AND status = 'staged'
            LIMIT 1;
            """, transaction, ("$sid", stepId), ("$id", excludedStagedChangeId));
        return cmd.ExecuteScalar() is not null;
    }

    private bool HasCompletedOrRunningSiblingCommandRunInternal(
        string stepId,
        string excludedCommandRunId,
        SqliteTransaction transaction)
    {
        using var cmd = Command("""
            SELECT 1 FROM work_command_runs
            WHERE step_id = $sid AND id <> $id AND status IN ('completed', 'running')
            LIMIT 1;
            """, transaction, ("$sid", stepId), ("$id", excludedCommandRunId));
        return cmd.ExecuteScalar() is not null;
    }

    private bool HasPreviewedSiblingCommandRunInternal(
        string stepId,
        string excludedCommandRunId,
        SqliteTransaction transaction)
    {
        using var cmd = Command("""
            SELECT 1 FROM work_command_runs
            WHERE step_id = $sid AND id <> $id AND status = 'previewed'
            LIMIT 1;
            """, transaction, ("$sid", stepId), ("$id", excludedCommandRunId));
        return cmd.ExecuteScalar() is not null;
    }

    private WorkspaceAsset? FindAssetByResolvedPathInternal(
        string projectId,
        string canonicalFullPath,
        SqliteTransaction? transaction)
    {
        var assets = ListAssetsInternal(projectId, transaction);
        var exact = assets.FirstOrDefault(a => ScopedFileExplorer.PathsEqual(a.ResolvedPath, canonicalFullPath));
        if (exact is not null)
            return exact;

        string targetPhysical = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalFullPath);
        return assets.FirstOrDefault(a =>
            ScopedFileExplorer.PathsEqual(
                ScopedFileExplorer.ResolvePhysicalPathSegmentWise(a.ResolvedPath),
                targetPhysical));
    }

    private bool HasAssetAnnotationsOrMemoriesInternal(string assetId, SqliteTransaction transaction)
    {
        using (var annCmd = Command(
            "SELECT 1 FROM annotations WHERE asset_id = $id LIMIT 1;",
            transaction,
            ("$id", assetId)))
        {
            if (annCmd.ExecuteScalar() is not null)
                return true;
        }

        using (var memCmd = Command(
            "SELECT 1 FROM memories WHERE source_kind = 'asset' AND source_id = $id LIMIT 1;",
            transaction,
            ("$id", assetId)))
        {
            if (memCmd.ExecuteScalar() is not null)
                return true;
        }

        return false;
    }

    private bool IsAssetReferencedInThreadModeStatesInternal(string assetId, SqliteTransaction transaction)
    {
        using var cmd = Command("""
            SELECT selected_asset_ids_json
            FROM thread_mode_states
            WHERE instr(selected_asset_ids_json, $id) > 0;
            """, transaction, ("$id", assetId));
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string raw = reader.IsDBNull(0) ? "[]" : reader.GetString(0);
            try
            {
                var parsed = JsonSerializer.Deserialize<string[]>(raw, WorkJsonOptions);
                if (parsed is not null && parsed.Contains(assetId, StringComparer.Ordinal))
                    return true;
            }
            catch (JsonException)
            {
                if (raw.Contains(assetId, StringComparison.Ordinal))
                    return true;
            }
        }

        return false;
    }

    private WorkspaceAsset? SyncWorkspaceFileAssetAfterWriteInternal(
        string projectId,
        string canonicalRoot,
        string canonicalFilePath,
        bool fileNowExists,
        bool priorSourceExists,
        string? priorSourceSha256,
        long priorSourceByteLength,
        SqliteTransaction transaction,
        bool allowAutoWorkspaceAssetRemoval = false)
    {
        long now = NowUtcMs();
        string relPath = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, canonicalFilePath);
        string legacyFileDocKey = $"file:{relPath}";

        string targetPhysical = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalFilePath);
        string rootPhysical = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalRoot);
        string? physicalLegacyFileDocKey = null;
        if (ScopedFileExplorer.IsSameOrDescendantPath(targetPhysical, rootPhysical) &&
            !ScopedFileExplorer.PathsEqual(targetPhysical, rootPhysical))
        {
            string physRel = ScopedFileExplorer.ToNormalizedRelativePath(rootPhysical, targetPhysical);
            string candidateKey = $"file:{physRel}";
            if (!string.Equals(candidateKey, legacyFileDocKey, StringComparison.OrdinalIgnoreCase))
                physicalLegacyFileDocKey = candidateKey;
        }

        var existing = FindAssetByResolvedPathInternal(projectId, canonicalFilePath, transaction);
        if (!fileNowExists)
        {
            Execute(
                "DELETE FROM workspace_fts WHERE project_id = $pid AND doc_key = $docKey;",
                transaction,
                ("$pid", projectId),
                ("$docKey", legacyFileDocKey));
            if (physicalLegacyFileDocKey is not null)
            {
                Execute(
                    "DELETE FROM workspace_fts WHERE project_id = $pid AND doc_key = $docKey;",
                    transaction,
                    ("$pid", projectId),
                    ("$docKey", physicalLegacyFileDocKey));
            }

            if (existing is null)
                return null;

            string managedCopiesPrefix = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(_projectsDirectory)) + Path.DirectorySeparatorChar;
            if (existing.LinkKind == AssetLinkKind.ProjectCopy &&
                !Path.GetFullPath(existing.ResolvedPath).StartsWith(managedCopiesPrefix, StringComparison.OrdinalIgnoreCase) &&
                (allowAutoWorkspaceAssetRemoval || existing.CurrentRevisionNumber == 1) &&
                !HasAssetAnnotationsOrMemoriesInternal(existing.Id, transaction) &&
                !IsAssetReferencedInThreadModeStatesInternal(existing.Id, transaction))
            {
                string assetDocKey = $"asset:{existing.Id}";
                Execute(
                    "DELETE FROM workspace_fts WHERE project_id = $pid AND doc_key = $docKey;",
                    transaction,
                    ("$pid", projectId),
                    ("$docKey", assetDocKey));
                Execute(
                    "DELETE FROM file_revisions WHERE asset_id = $id;",
                    transaction,
                    ("$id", existing.Id));
                Execute(
                    "DELETE FROM assets WHERE id = $id;",
                    transaction,
                    ("$id", existing.Id));
                return null;
            }

            Execute(
                "UPDATE assets SET health_status = 'missing_external', updated_utc = $updated WHERE id = $id;",
                transaction,
                ("$updated", now),
                ("$id", existing.Id));

            var missing = existing with { HealthStatus = AssetHealthStatus.MissingExternal, UpdatedUtc = now };
            IndexSingleAssetInTransaction(missing, transaction);
            return missing;
        }

        var (newSha, newLen, header) = ComputeFileSha256AndHeader(canonicalFilePath);
        TrySaveRevisionBlobFromFileInternal(canonicalFilePath, newSha, newLen, transaction);
        Execute(
            "DELETE FROM workspace_fts WHERE project_id = $pid AND doc_key = $docKey;",
            transaction,
            ("$pid", projectId),
            ("$docKey", legacyFileDocKey));
        if (physicalLegacyFileDocKey is not null)
        {
            Execute(
                "DELETE FROM workspace_fts WHERE project_id = $pid AND doc_key = $docKey;",
                transaction,
                ("$pid", projectId),
                ("$docKey", physicalLegacyFileDocKey));
        }

        if (existing is null)
        {
            string assetId = Guid.NewGuid().ToString("N");
            string fileName = Path.GetFileName(canonicalFilePath);
            string mediaType = WorkspaceFormatters.GuessMediaType(fileName, header);

            if (priorSourceExists &&
                !string.IsNullOrWhiteSpace(priorSourceSha256) &&
                !string.Equals(priorSourceSha256, newSha, StringComparison.OrdinalIgnoreCase))
            {
                string initialRevId = Guid.NewGuid().ToString("N");
                var baselineAsset = new WorkspaceAsset(
                    Id: assetId,
                    ProjectId: projectId,
                    LinkKind: AssetLinkKind.ProjectCopy,
                    DisplayLabel: WorkspaceFormatters.ProjectCopyDisplayLabel,
                    FileName: fileName,
                    MediaType: mediaType,
                    ByteLength: priorSourceByteLength,
                    CurrentSha256: priorSourceSha256,
                    CurrentRevisionNumber: 1,
                    CurrentRevisionId: initialRevId,
                    ResolvedPath: canonicalFilePath,
                    LibraryItemId: null,
                    HealthStatus: AssetHealthStatus.Ok,
                    UpdatedUtc: now);

                InsertAssetAndInitialRevisionInternal(baselineAsset, transaction);
                existing = baselineAsset;
            }
            else
            {
                string revId = Guid.NewGuid().ToString("N");
                var createdAsset = new WorkspaceAsset(
                    Id: assetId,
                    ProjectId: projectId,
                    LinkKind: AssetLinkKind.ProjectCopy,
                    DisplayLabel: WorkspaceFormatters.ProjectCopyDisplayLabel,
                    FileName: fileName,
                    MediaType: mediaType,
                    ByteLength: newLen,
                    CurrentSha256: newSha,
                    CurrentRevisionNumber: 1,
                    CurrentRevisionId: revId,
                    ResolvedPath: canonicalFilePath,
                    LibraryItemId: null,
                    HealthStatus: AssetHealthStatus.Ok,
                    UpdatedUtc: now);

                InsertAssetAndInitialRevisionInternal(createdAsset, transaction);
                IndexSingleAssetInTransaction(createdAsset, transaction);
                return createdAsset;
            }
        }

        if (string.Equals(existing.CurrentSha256, newSha, StringComparison.OrdinalIgnoreCase))
        {
            if (existing.HealthStatus != AssetHealthStatus.Ok || existing.ByteLength != newLen)
            {
                Execute("""
                    UPDATE assets
                    SET health_status = 'ok', byte_length = $len, updated_utc = $updated
                    WHERE id = $id;
                    """, transaction,
                    ("$len", newLen),
                    ("$updated", now),
                    ("$id", existing.Id));
            }

            var sameAsset = existing with { HealthStatus = AssetHealthStatus.Ok, ByteLength = newLen, UpdatedUtc = now };
            SyncAnnotationStalenessInternal(sameAsset.Id, sameAsset.CurrentRevisionId, sameAsset.CurrentSha256, transaction);
            IndexSingleAssetInTransaction(sameAsset, transaction);
            return sameAsset;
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
            ("$sha256", newSha),
            ("$byteLength", newLen),
            ("$recordedPath", canonicalFilePath),
            ("$created", now));

        Execute("""
            UPDATE assets
            SET byte_length = $byteLength,
                current_sha256 = $sha256,
                current_revision_number = $revNum,
                current_revision_id = $revId,
                health_status = 'ok',
                updated_utc = $updated
            WHERE id = $id;
            """, transaction,
            ("$id", existing.Id),
            ("$byteLength", newLen),
            ("$sha256", newSha),
            ("$revNum", nextRevNumber),
            ("$revId", nextRevId),
            ("$updated", now));

        SyncAnnotationStalenessInternal(existing.Id, nextRevId, newSha, transaction);

        var advancedAsset = existing with
        {
            ByteLength = newLen,
            CurrentSha256 = newSha,
            CurrentRevisionNumber = nextRevNumber,
            CurrentRevisionId = nextRevId,
            HealthStatus = AssetHealthStatus.Ok,
            UpdatedUtc = now
        };

        IndexSingleAssetInTransaction(advancedAsset, transaction);
        return advancedAsset;
    }

    private WorkStep InsertStepInternal(
        string taskId,
        int ordinal,
        WorkStepDraft draft,
        long nowUtc,
        SqliteTransaction transaction)
    {
        string stepId = Guid.NewGuid().ToString("N");
        string opId = string.IsNullOrWhiteSpace(draft.OperationId)
            ? Guid.NewGuid().ToString("N")
            : draft.OperationId.Trim();
        string trimmedTitle = draft.Title.Trim();
        string desc = (draft.Description ?? "").Trim();
        string? targetPath = string.IsNullOrWhiteSpace(draft.TargetPath) ? null : draft.TargetPath.Trim();
        string? argsJson = string.IsNullOrWhiteSpace(draft.ArgumentsJson) ? null : draft.ArgumentsJson.Trim();

        Execute("""
            INSERT INTO work_steps (
                id, task_id, ordinal, operation_id, kind, title, description,
                target_path, arguments_json, status, execution_count, outcome_summary,
                created_utc, updated_utc
            )
            VALUES (
                $id, $tid, $ord, $opId, $kind, $title, $desc,
                $targetPath, $argsJson, 'pending', 0, '',
                $created, $updated
            );
            """, transaction,
            ("$id", stepId),
            ("$tid", taskId),
            ("$ord", ordinal),
            ("$opId", opId),
            ("$kind", WorkFormatters.FormatStepKind(draft.Kind)),
            ("$title", trimmedTitle),
            ("$desc", desc),
            ("$targetPath", (object?)targetPath ?? DBNull.Value),
            ("$argsJson", (object?)argsJson ?? DBNull.Value),
            ("$created", nowUtc),
            ("$updated", nowUtc));

        return GetWorkStepInternal(stepId, transaction)!;
    }

    private WorkHistoryEvent AppendWorkHistoryEventInternal(
        string taskId,
        string? stepId,
        string? operationId,
        string eventKind,
        string status,
        string summary,
        string? detailsJson,
        long createdUtc,
        SqliteTransaction transaction)
    {
        string id = Guid.NewGuid().ToString("N");
        Execute("""
            INSERT INTO work_history_events (
                id, task_id, step_id, operation_id, event_kind, status, summary, details_json, created_utc
            )
            VALUES (
                $id, $tid, $sid, $opId, $kind, $status, $summary, $details, $created
            );
            """, transaction,
            ("$id", id),
            ("$tid", taskId),
            ("$sid", (object?)stepId ?? DBNull.Value),
            ("$opId", (object?)operationId ?? DBNull.Value),
            ("$kind", eventKind),
            ("$status", status),
            ("$summary", summary),
            ("$details", (object?)detailsJson ?? DBNull.Value),
            ("$created", createdUtc));

        return new WorkHistoryEvent(id, taskId, stepId, operationId, eventKind, status, summary, detailsJson, createdUtc);
    }

    private sealed record WorkTaskHeader(
        string Id,
        string ProjectId,
        string? ThreadId,
        string Title,
        WorkTaskStatus Status,
        long CreatedUtc,
        long UpdatedUtc);

    private WorkTaskHeader? GetTaskHeaderInternal(string taskId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, thread_id, title, status, created_utc, updated_utc
            FROM work_tasks
            WHERE id = $id;
            """, transaction, ("$id", taskId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        return new WorkTaskHeader(
            Id: reader.GetString(0),
            ProjectId: reader.GetString(1),
            ThreadId: reader.IsDBNull(2) ? null : reader.GetString(2),
            Title: reader.GetString(3),
            Status: WorkFormatters.ParseTaskStatus(reader.GetString(4)),
            CreatedUtc: reader.GetInt64(5),
            UpdatedUtc: reader.GetInt64(6));
    }

    private WorkTask? GetWorkTaskInternal(string taskId, SqliteTransaction? transaction)
    {
        var header = GetTaskHeaderInternal(taskId, transaction);
        if (header is null)
            return null;

        var steps = ListWorkStepsInternal(taskId, transaction);
        var history = ListWorkHistoryEventsInternal(taskId, transaction);
        var approvals = ListWorkApprovalsInternal(taskId, transaction);
        var stagedChanges = ListWorkStagedChangesForTaskInternal(taskId, transaction);
        var commandRuns = ListWorkCommandRunsForTaskInternal(taskId, transaction);

        return new WorkTask(
            Id: header.Id,
            ProjectId: header.ProjectId,
            ThreadId: header.ThreadId,
            Title: header.Title,
            Status: header.Status,
            CreatedUtc: header.CreatedUtc,
            UpdatedUtc: header.UpdatedUtc,
            Steps: steps,
            History: history,
            Approvals: approvals,
            StagedChanges: stagedChanges,
            CommandRuns: commandRuns);
    }

    private WorkStep? GetWorkStepInternal(string stepId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, task_id, ordinal, operation_id, kind, title, description, target_path,
                   arguments_json, status, source_revision_id, source_sha256, approval_id,
                   staged_change_id, command_run_id, execution_count, outcome_summary,
                   result_sha256, exit_code, error_code, created_utc, updated_utc
            FROM work_steps
            WHERE id = $id;
            """, transaction, ("$id", stepId));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadWorkStep(reader) : null;
    }

    private List<WorkStep> ListWorkStepsInternal(string taskId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, task_id, ordinal, operation_id, kind, title, description, target_path,
                   arguments_json, status, source_revision_id, source_sha256, approval_id,
                   staged_change_id, command_run_id, execution_count, outcome_summary,
                   result_sha256, exit_code, error_code, created_utc, updated_utc
            FROM work_steps
            WHERE task_id = $tid
            ORDER BY ordinal ASC, rowid ASC;
            """, transaction, ("$tid", taskId));
        using var reader = cmd.ExecuteReader();
        var list = new List<WorkStep>();
        while (reader.Read())
        {
            list.Add(ReadWorkStep(reader));
        }

        return list;
    }

    private List<WorkHistoryEvent> ListWorkHistoryEventsInternal(string taskId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, task_id, step_id, operation_id, event_kind, status, summary, details_json, created_utc
            FROM work_history_events
            WHERE task_id = $tid
            ORDER BY created_utc ASC, rowid ASC;
            """, transaction, ("$tid", taskId));
        using var reader = cmd.ExecuteReader();
        var list = new List<WorkHistoryEvent>();
        while (reader.Read())
        {
            list.Add(new WorkHistoryEvent(
                Id: reader.GetString(0),
                TaskId: reader.GetString(1),
                StepId: reader.IsDBNull(2) ? null : reader.GetString(2),
                OperationId: reader.IsDBNull(3) ? null : reader.GetString(3),
                EventKind: reader.GetString(4),
                Status: reader.GetString(5),
                Summary: reader.GetString(6),
                DetailsJson: reader.IsDBNull(7) ? null : reader.GetString(7),
                CreatedUtc: reader.GetInt64(8)));
        }

        return list;
    }

    private WorkGrantRecord? GetWorkGrantInternal(string grantId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, step_id, operation_id, scope_kind, capability,
                   resolved_scope_path, decision, reason, consumed, revoked, created_utc, updated_utc
            FROM work_grants
            WHERE id = $id;
            """, transaction, ("$id", grantId));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadWorkGrant(reader) : null;
    }

    private WorkStagedChange? GetWorkStagedChangeInternal(string stagedChangeId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, step_id, operation_id, target_path, relative_path,
                   staging_file_path, undo_backup_path, source_exists, source_sha256, source_byte_length,
                   source_revision_id, source_revision_number, proposed_sha256, proposed_byte_length,
                   diff_text, status, committed_sha256, committed_asset_id, committed_revision_id,
                   committed_revision_number, grant_id, denial_reason, execution_count, created_utc, updated_utc
            FROM work_staged_changes
            WHERE id = $id;
            """, transaction, ("$id", stagedChangeId));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadWorkStagedChange(reader) : null;
    }

    private List<WorkStagedChange> ListWorkStagedChangesForTaskInternal(string taskId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, step_id, operation_id, target_path, relative_path,
                   staging_file_path, undo_backup_path, source_exists, source_sha256, source_byte_length,
                   source_revision_id, source_revision_number, proposed_sha256, proposed_byte_length,
                   diff_text, status, committed_sha256, committed_asset_id, committed_revision_id,
                   committed_revision_number, grant_id, denial_reason, execution_count, created_utc, updated_utc
            FROM work_staged_changes
            WHERE task_id = $tid
            ORDER BY created_utc ASC, rowid ASC;
            """, transaction, ("$tid", taskId));
        using var reader = cmd.ExecuteReader();
        var list = new List<WorkStagedChange>();
        while (reader.Read())
        {
            list.Add(ReadWorkStagedChange(reader));
        }

        return list;
    }

    private List<WorkStagedChange> ListWorkStagedChangesByProjectOrTaskInternal(
        string projectId,
        string? taskId,
        SqliteTransaction? transaction)
    {
        using var cmd = taskId is null
            ? Command("""
                SELECT id, project_id, task_id, step_id, operation_id, target_path, relative_path,
                       staging_file_path, undo_backup_path, source_exists, source_sha256, source_byte_length,
                       source_revision_id, source_revision_number, proposed_sha256, proposed_byte_length,
                       diff_text, status, committed_sha256, committed_asset_id, committed_revision_id,
                       committed_revision_number, grant_id, denial_reason, execution_count, created_utc, updated_utc
                FROM work_staged_changes
                WHERE project_id = $pid
                ORDER BY created_utc DESC, rowid DESC;
                """, transaction, ("$pid", projectId))
            : Command("""
                SELECT id, project_id, task_id, step_id, operation_id, target_path, relative_path,
                       staging_file_path, undo_backup_path, source_exists, source_sha256, source_byte_length,
                       source_revision_id, source_revision_number, proposed_sha256, proposed_byte_length,
                       diff_text, status, committed_sha256, committed_asset_id, committed_revision_id,
                       committed_revision_number, grant_id, denial_reason, execution_count, created_utc, updated_utc
                FROM work_staged_changes
                WHERE project_id = $pid AND task_id = $tid
                ORDER BY created_utc ASC, rowid ASC;
                """, transaction, ("$pid", projectId), ("$tid", taskId));
        using var reader = cmd.ExecuteReader();
        var list = new List<WorkStagedChange>();
        while (reader.Read())
        {
            list.Add(ReadWorkStagedChange(reader));
        }

        return list;
    }

    private WorkCommandRun? GetWorkCommandRunInternal(string commandRunId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, step_id, operation_id, executable, arguments_json,
                   command_display, working_directory, expected_effects, timeout_ms, max_output_bytes,
                   status, grant_id, pid, exit_code, stdout, stderr, output_truncated, timed_out,
                   cancelled, duration_ms, execution_count, error_code, created_utc, started_utc, completed_utc
            FROM work_command_runs
            WHERE id = $id;
            """, transaction, ("$id", commandRunId));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadWorkCommandRun(reader) : null;
    }

    private List<WorkCommandRun> ListWorkCommandRunsForTaskInternal(string taskId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, step_id, operation_id, executable, arguments_json,
                   command_display, working_directory, expected_effects, timeout_ms, max_output_bytes,
                   status, grant_id, pid, exit_code, stdout, stderr, output_truncated, timed_out,
                   cancelled, duration_ms, execution_count, error_code, created_utc, started_utc, completed_utc
            FROM work_command_runs
            WHERE task_id = $tid
            ORDER BY created_utc ASC, rowid ASC;
            """, transaction, ("$tid", taskId));
        using var reader = cmd.ExecuteReader();
        var list = new List<WorkCommandRun>();
        while (reader.Read())
        {
            list.Add(ReadWorkCommandRun(reader));
        }

        return list;
    }

    private List<WorkCommandRun> ListWorkCommandRunsByProjectOrTaskInternal(
        string projectId,
        string? taskId,
        SqliteTransaction? transaction)
    {
        using var cmd = taskId is null
            ? Command("""
                SELECT id, project_id, task_id, step_id, operation_id, executable, arguments_json,
                       command_display, working_directory, expected_effects, timeout_ms, max_output_bytes,
                       status, grant_id, pid, exit_code, stdout, stderr, output_truncated, timed_out,
                       cancelled, duration_ms, execution_count, error_code, created_utc, started_utc, completed_utc
                FROM work_command_runs
                WHERE project_id = $pid
                ORDER BY created_utc DESC, rowid DESC;
                """, transaction, ("$pid", projectId))
            : Command("""
                SELECT id, project_id, task_id, step_id, operation_id, executable, arguments_json,
                       command_display, working_directory, expected_effects, timeout_ms, max_output_bytes,
                       status, grant_id, pid, exit_code, stdout, stderr, output_truncated, timed_out,
                       cancelled, duration_ms, execution_count, error_code, created_utc, started_utc, completed_utc
                FROM work_command_runs
                WHERE project_id = $pid AND task_id = $tid
                ORDER BY created_utc ASC, rowid ASC;
                """, transaction, ("$pid", projectId), ("$tid", taskId));
        using var reader = cmd.ExecuteReader();
        var list = new List<WorkCommandRun>();
        while (reader.Read())
        {
            list.Add(ReadWorkCommandRun(reader));
        }

        return list;
    }

    private WorkApprovalRecord? GetWorkApprovalInternal(string approvalId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, step_id, operation_id, source, request_id_key, kind,
                   provider_thread_id, provider_turn_id, provider_item_id, command_text,
                   working_directory, grant_root, reason, status, decision, created_utc, resolved_utc
            FROM work_approvals
            WHERE id = $id;
            """, transaction, ("$id", approvalId));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadWorkApproval(reader) : null;
    }

    private List<WorkApprovalRecord> ListWorkApprovalsInternal(string taskId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, step_id, operation_id, source, request_id_key, kind,
                   provider_thread_id, provider_turn_id, provider_item_id, command_text,
                   working_directory, grant_root, reason, status, decision, created_utc, resolved_utc
            FROM work_approvals
            WHERE task_id = $tid
            ORDER BY created_utc ASC, rowid ASC;
            """, transaction, ("$tid", taskId));
        using var reader = cmd.ExecuteReader();
        var list = new List<WorkApprovalRecord>();
        while (reader.Read())
        {
            list.Add(ReadWorkApproval(reader));
        }

        return list;
    }

    private ThreadModeState? GetThreadModeStateInternal(string threadId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT thread_id, project_id, active_mode, draft, selection_start, selection_end, caret_index,
                   chat_scroll_offset_y, work_scroll_offset_y, selected_task_id, selected_step_id,
                   selected_asset_ids_json, selected_explorer_relative_path, updated_utc
            FROM thread_mode_states
            WHERE thread_id = $tid;
            """, transaction, ("$tid", threadId));
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
            return null;

        IReadOnlyList<string> assetIds = [];
        string rawAssetsJson = reader.GetString(11);
        if (!string.IsNullOrWhiteSpace(rawAssetsJson))
        {
            try
            {
                assetIds = JsonSerializer.Deserialize<string[]>(rawAssetsJson) ?? [];
            }
            catch (JsonException)
            {
                assetIds = [];
            }
        }

        return new ThreadModeState(
            ThreadId: reader.GetString(0),
            ProjectId: reader.IsDBNull(1) ? null : reader.GetString(1),
            ActiveMode: WorkFormatters.ParseSurfaceMode(reader.GetString(2)),
            Draft: reader.GetString(3),
            SelectionStart: reader.GetInt32(4),
            SelectionEnd: reader.GetInt32(5),
            CaretIndex: reader.GetInt32(6),
            ChatScrollOffsetY: reader.GetDouble(7),
            WorkScrollOffsetY: reader.GetDouble(8),
            SelectedTaskId: reader.IsDBNull(9) ? null : reader.GetString(9),
            SelectedStepId: reader.IsDBNull(10) ? null : reader.GetString(10),
            SelectedAssetIds: assetIds,
            SelectedExplorerRelativePath: reader.IsDBNull(12) ? null : reader.GetString(12),
            UpdatedUtc: reader.GetInt64(13));
    }

    private static WorkStep ReadWorkStep(SqliteDataReader reader) =>
        new(
            Id: reader.GetString(0),
            TaskId: reader.GetString(1),
            Ordinal: reader.GetInt32(2),
            OperationId: reader.GetString(3),
            Kind: WorkFormatters.ParseStepKind(reader.GetString(4)),
            Title: reader.GetString(5),
            Description: reader.GetString(6),
            TargetPath: reader.IsDBNull(7) ? null : reader.GetString(7),
            ArgumentsJson: reader.IsDBNull(8) ? null : reader.GetString(8),
            Status: WorkFormatters.ParseStepStatus(reader.GetString(9)),
            SourceRevisionId: reader.IsDBNull(10) ? null : reader.GetString(10),
            SourceSha256: reader.IsDBNull(11) ? null : reader.GetString(11),
            ApprovalId: reader.IsDBNull(12) ? null : reader.GetString(12),
            StagedChangeId: reader.IsDBNull(13) ? null : reader.GetString(13),
            CommandRunId: reader.IsDBNull(14) ? null : reader.GetString(14),
            ExecutionCount: reader.GetInt32(15),
            OutcomeSummary: reader.GetString(16),
            ResultSha256: reader.IsDBNull(17) ? null : reader.GetString(17),
            ExitCode: reader.IsDBNull(18) ? null : reader.GetInt32(18),
            ErrorCode: reader.IsDBNull(19) ? null : reader.GetString(19),
            CreatedUtc: reader.GetInt64(20),
            UpdatedUtc: reader.GetInt64(21));

    private static WorkGrantRecord ReadWorkGrant(SqliteDataReader reader) =>
        new(
            Id: reader.GetString(0),
            ProjectId: reader.GetString(1),
            TaskId: reader.IsDBNull(2) ? null : reader.GetString(2),
            StepId: reader.IsDBNull(3) ? null : reader.GetString(3),
            OperationId: reader.IsDBNull(4) ? null : reader.GetString(4),
            ScopeKind: WorkFormatters.ParseGrantScopeKind(reader.GetString(5)),
            Capability: WorkFormatters.ParseCapability(reader.GetString(6)),
            ResolvedScopePath: reader.GetString(7),
            Decision: WorkFormatters.ParseGrantDecision(reader.GetString(8)),
            Reason: reader.GetString(9),
            Consumed: reader.GetInt64(10) != 0,
            Revoked: reader.GetInt64(11) != 0,
            CreatedUtc: reader.GetInt64(12),
            UpdatedUtc: reader.GetInt64(13));

    private static WorkStagedChange ReadWorkStagedChange(SqliteDataReader reader) =>
        new(
            Id: reader.GetString(0),
            ProjectId: reader.GetString(1),
            TaskId: reader.IsDBNull(2) ? null : reader.GetString(2),
            StepId: reader.IsDBNull(3) ? null : reader.GetString(3),
            OperationId: reader.GetString(4),
            TargetPath: reader.GetString(5),
            RelativePath: reader.GetString(6),
            StagingFilePath: reader.GetString(7),
            UndoBackupPath: reader.IsDBNull(8) ? null : reader.GetString(8),
            SourceExists: reader.GetInt64(9) != 0,
            SourceSha256: reader.IsDBNull(10) ? null : reader.GetString(10),
            SourceByteLength: reader.GetInt64(11),
            SourceRevisionId: reader.IsDBNull(12) ? null : reader.GetString(12),
            SourceRevisionNumber: reader.IsDBNull(13) ? null : reader.GetInt32(13),
            ProposedSha256: reader.GetString(14),
            ProposedByteLength: reader.GetInt64(15),
            DiffText: reader.GetString(16),
            Status: WorkFormatters.ParseStagedChangeStatus(reader.GetString(17)),
            CommittedSha256: reader.IsDBNull(18) ? null : reader.GetString(18),
            CommittedAssetId: reader.IsDBNull(19) ? null : reader.GetString(19),
            CommittedRevisionId: reader.IsDBNull(20) ? null : reader.GetString(20),
            CommittedRevisionNumber: reader.IsDBNull(21) ? null : reader.GetInt32(21),
            GrantId: reader.IsDBNull(22) ? null : reader.GetString(22),
            DenialReason: reader.IsDBNull(23) ? null : reader.GetString(23),
            ExecutionCount: reader.GetInt32(24),
            CreatedUtc: reader.GetInt64(25),
            UpdatedUtc: reader.GetInt64(26));

    private static WorkCommandRun ReadWorkCommandRun(SqliteDataReader reader)
    {
        IReadOnlyList<string> args = [];
        string rawArgs = reader.GetString(6);
        if (!string.IsNullOrWhiteSpace(rawArgs))
        {
            try
            {
                args = JsonSerializer.Deserialize<string[]>(rawArgs) ?? [];
            }
            catch (JsonException)
            {
                args = [];
            }
        }

        return new WorkCommandRun(
            CommandRunId: reader.GetString(0),
            ProjectId: reader.GetString(1),
            TaskId: reader.IsDBNull(2) ? null : reader.GetString(2),
            StepId: reader.IsDBNull(3) ? null : reader.GetString(3),
            OperationId: reader.GetString(4),
            Executable: reader.GetString(5),
            Arguments: args,
            CommandDisplay: reader.GetString(7),
            WorkingDirectory: reader.GetString(8),
            ExpectedEffects: reader.GetString(9),
            TimeoutMs: reader.GetInt32(10),
            MaxOutputBytes: reader.GetInt32(11),
            Status: WorkFormatters.ParseCommandStatus(reader.GetString(12)),
            GrantId: reader.IsDBNull(13) ? null : reader.GetString(13),
            Pid: reader.IsDBNull(14) ? null : reader.GetInt32(14),
            ExitCode: reader.IsDBNull(15) ? null : reader.GetInt32(15),
            Stdout: reader.GetString(16),
            Stderr: reader.GetString(17),
            OutputTruncated: reader.GetInt64(18) != 0,
            TimedOut: reader.GetInt64(19) != 0,
            Cancelled: reader.GetInt64(20) != 0,
            DurationMs: reader.GetInt64(21),
            ExecutionCount: reader.GetInt32(22),
            ErrorCode: reader.IsDBNull(23) ? null : reader.GetString(23),
            CreatedUtc: reader.GetInt64(24),
            StartedUtc: reader.IsDBNull(25) ? null : reader.GetInt64(25),
            CompletedUtc: reader.IsDBNull(26) ? null : reader.GetInt64(26));
    }

    private static WorkApprovalRecord ReadWorkApproval(SqliteDataReader reader) =>
        new(
            Id: reader.GetString(0),
            ProjectId: reader.GetString(1),
            TaskId: reader.GetString(2),
            StepId: reader.IsDBNull(3) ? null : reader.GetString(3),
            OperationId: reader.IsDBNull(4) ? null : reader.GetString(4),
            Source: WorkFormatters.ParseApprovalSource(reader.GetString(5)),
            RequestIdKey: reader.GetString(6),
            Kind: WorkFormatters.ParseApprovalKind(reader.GetString(7)),
            ProviderThreadId: reader.IsDBNull(8) ? null : reader.GetString(8),
            ProviderTurnId: reader.IsDBNull(9) ? null : reader.GetString(9),
            ProviderItemId: reader.IsDBNull(10) ? null : reader.GetString(10),
            Command: reader.IsDBNull(11) ? null : reader.GetString(11),
            WorkingDirectory: reader.IsDBNull(12) ? null : reader.GetString(12),
            GrantRoot: reader.IsDBNull(13) ? null : reader.GetString(13),
            Reason: reader.IsDBNull(14) ? null : reader.GetString(14),
            Status: WorkFormatters.ParseApprovalStatus(reader.GetString(15)),
            Decision: reader.IsDBNull(16) ? null : WorkFormatters.ParseCodexApprovalDecision(reader.GetString(16)),
            CreatedUtc: reader.GetInt64(17),
            ResolvedUtc: reader.IsDBNull(18) ? null : reader.GetInt64(18));

    private static string? NullIfEmpty(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // ==================== M5 Agentic Work Policies, Runs, Stream, UI State & Revision Blobs ====================

    public WorkExecutionPolicy? TryGetExplicitWorkExecutionPolicy(string projectId, string? threadId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return null;

        string pid = projectId.Trim();
        string? tid = NullIfEmpty(threadId);

        lock (_gate)
        {
            if (tid is not null)
            {
                string threadScopeKey = $"thread:{pid}:{tid}";
                using var threadCmd = Command(
                    "SELECT policy FROM work_project_policies WHERE scope_key = $key LIMIT 1;",
                    null,
                    ("$key", threadScopeKey));
                if (threadCmd.ExecuteScalar() is string rawThreadPolicy && !string.IsNullOrWhiteSpace(rawThreadPolicy))
                    return WorkAgentFormatters.ParseExecutionPolicy(rawThreadPolicy);
            }

            string projectScopeKey = $"project:{pid}";
            using var projCmd = Command(
                "SELECT policy FROM work_project_policies WHERE scope_key = $key LIMIT 1;",
                null,
                ("$key", projectScopeKey));
            if (projCmd.ExecuteScalar() is string rawProjPolicy && !string.IsNullOrWhiteSpace(rawProjPolicy))
                return WorkAgentFormatters.ParseExecutionPolicy(rawProjPolicy);

            return null;
        }
    }

    public int ReconcileOrphanedRunningAgentRuns(string? projectId = null)
    {
        string? pid = NullIfEmpty(projectId);
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            using var runCmd = pid is not null
                ? Command("""
                    UPDATE work_agent_runs
                    SET status = 'interrupted',
                        completed_utc = COALESCE(completed_utc, $now),
                        error_code = COALESCE(error_code, 'interrupted'),
                        updated_utc = $now
                    WHERE project_id = $pid AND status = 'running';
                    """, transaction, ("$now", now), ("$pid", pid))
                : Command("""
                    UPDATE work_agent_runs
                    SET status = 'interrupted',
                        completed_utc = COALESCE(completed_utc, $now),
                        error_code = COALESCE(error_code, 'interrupted'),
                        updated_utc = $now
                    WHERE status = 'running';
                    """, transaction, ("$now", now));

            int count = runCmd.ExecuteNonQuery();

            using var actCmd = pid is not null
                ? Command("""
                    UPDATE work_activity_items
                    SET status = 'interrupted', updated_utc = $now
                    WHERE project_id = $pid AND status = 'running';
                    """, transaction, ("$now", now), ("$pid", pid))
                : Command("""
                    UPDATE work_activity_items
                    SET status = 'interrupted', updated_utc = $now
                    WHERE status = 'running';
                    """, transaction, ("$now", now));
            _ = actCmd.ExecuteNonQuery();

            transaction.Commit();
            return count;
        }
    }

    internal void RecordBaselineFileSnapshotIfMissing(string projectId, string relativePath, string sha256, long byteLength)
    {
        string normRel = NormalizeStoredRelPath(relativePath);
        if (string.IsNullOrWhiteSpace(projectId) || normRel.Length == 0 || normRel == "." || !TryNormalizeSha256Hex(sha256, out string normSha))
            return;

        string key = $"work_file_baseline:{projectId.Trim()}:{normRel}";
        lock (_gate)
        {
            using var checkCmd = Command("SELECT 1 FROM workspace_settings WHERE key = $key LIMIT 1;", null, ("$key", key));
            if (checkCmd.ExecuteScalar() is not null)
                return;

            string valJson = JsonSerializer.Serialize(new { sha256 = normSha, byteLength }, WorkJsonOptions);
            Execute("INSERT OR IGNORE INTO workspace_settings (key, value) VALUES ($key, $val);", null, ("$key", key), ("$val", valJson));
        }
    }

    internal bool TryGetRecordedBaselineFileSnapshot(string projectId, string relativePath, out string sha256, out long byteLength)
    {
        sha256 = "";
        byteLength = 0;
        string normRel = NormalizeStoredRelPath(relativePath);
        if (string.IsNullOrWhiteSpace(projectId) || normRel.Length == 0)
            return false;

        string pid = projectId.Trim();
        string key = $"work_file_baseline:{pid}:{normRel}";

        lock (_gate)
        {
            using (var cmd = Command("SELECT value FROM workspace_settings WHERE key = $key LIMIT 1;", null, ("$key", key)))
            {
                if (cmd.ExecuteScalar() is string rawJson && !string.IsNullOrWhiteSpace(rawJson))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(rawJson);
                        if (doc.RootElement.TryGetProperty("sha256", out var sEl) && sEl.ValueKind == JsonValueKind.String &&
                            TryNormalizeSha256Hex(sEl.GetString(), out string parsedSha))
                        {
                            sha256 = parsedSha;
                            if (doc.RootElement.TryGetProperty("byteLength", out var bEl) && bEl.TryGetInt64(out long parsedLen))
                                byteLength = parsedLen;
                            return true;
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }

            // Also check file_read history events for this project & relative path
            using (var histCmd = Command("""
                SELECT h.details_json
                FROM work_history_events h
                INNER JOIN work_tasks t ON t.id = h.task_id
                WHERE t.project_id = $pid AND h.event_kind = 'file_read' AND h.details_json IS NOT NULL
                ORDER BY h.created_utc ASC, h.rowid ASC;
                """, null, ("$pid", pid)))
            using (var reader = histCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(reader.GetString(0));
                        string? rp = doc.RootElement.TryGetProperty("relativePath", out var rpEl) && rpEl.ValueKind == JsonValueKind.String
                            ? NormalizeStoredRelPath(rpEl.GetString())
                            : null;
                        string? sha = doc.RootElement.TryGetProperty("sha256", out var shaEl) && shaEl.ValueKind == JsonValueKind.String
                            ? shaEl.GetString()
                            : null;
                        if (string.Equals(rp, normRel, StringComparison.OrdinalIgnoreCase) &&
                            TryNormalizeSha256Hex(sha, out string parsedSha))
                        {
                            sha256 = parsedSha;
                            return true;
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }
        }

        return false;
    }

    public WorkExecutionPolicy GetWorkExecutionPolicy(string projectId, string? threadId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string pid = projectId.Trim();
        string? tid = NullIfEmpty(threadId);

        lock (_gate)
        {
            if (GetProjectInternal(pid, null) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");

            if (tid is not null)
            {
                string threadScopeKey = $"thread:{pid}:{tid}";
                using var threadCmd = Command(
                    "SELECT policy FROM work_project_policies WHERE scope_key = $key LIMIT 1;",
                    null,
                    ("$key", threadScopeKey));
                if (threadCmd.ExecuteScalar() is string rawThreadPolicy && !string.IsNullOrWhiteSpace(rawThreadPolicy))
                    return WorkAgentFormatters.ParseExecutionPolicy(rawThreadPolicy);
            }

            string projectScopeKey = $"project:{pid}";
            using var projCmd = Command(
                "SELECT policy FROM work_project_policies WHERE scope_key = $key LIMIT 1;",
                null,
                ("$key", projectScopeKey));
            if (projCmd.ExecuteScalar() is string rawProjPolicy && !string.IsNullOrWhiteSpace(rawProjPolicy))
                return WorkAgentFormatters.ParseExecutionPolicy(rawProjPolicy);

            return WorkExecutionPolicy.AskBeforeEditsAndCommands;
        }
    }

    public void SetWorkExecutionPolicy(string projectId, string policy, string? threadId = null) =>
        SetWorkExecutionPolicy(projectId, WorkAgentFormatters.ParseExecutionPolicy(policy), threadId);

    public void SetWorkExecutionPolicy(string projectId, WorkExecutionPolicy policy, string? threadId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string pid = projectId.Trim();
        string? tid = NullIfEmpty(threadId);
        string formattedPolicy = WorkAgentFormatters.FormatExecutionPolicy(policy);
        string scopeKey = tid is null ? $"project:{pid}" : $"thread:{pid}:{tid}";
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (GetProjectInternal(pid, transaction) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");

            Execute("""
                INSERT INTO work_project_policies (scope_key, project_id, thread_id, policy, updated_utc)
                VALUES ($key, $pid, $tid, $policy, $updated)
                ON CONFLICT(scope_key) DO UPDATE SET
                    policy = excluded.policy,
                    updated_utc = excluded.updated_utc;
                """, transaction,
                ("$key", scopeKey),
                ("$pid", pid),
                ("$tid", (object?)tid ?? DBNull.Value),
                ("$policy", formattedPolicy),
                ("$updated", now));

            transaction.Commit();
        }
    }

    public WorkAgentRunRecord UpsertWorkAgentRun(WorkAgentRunRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.Id))
            throw new WorkspaceValidationException("invalid_argument", "Agent run ID is required.");
        if (string.IsNullOrWhiteSpace(record.ProjectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string id = record.Id.Trim();
        string pid = record.ProjectId.Trim();
        string? tid = NullIfEmpty(record.TaskId);
        string? threadId = NullIfEmpty(record.ThreadId);
        string? parentId = NullIfEmpty(record.ParentAgentRunId);
        string roleName = string.IsNullOrWhiteSpace(record.RoleName) ? "Agent" : record.RoleName.Trim();
        string objective = record.Objective ?? "";
        string provider = record.Provider ?? "";
        string connectionId = record.ConnectionId ?? "";
        string model = record.Model ?? "";
        string policyStr = WorkAgentFormatters.FormatExecutionPolicy(record.Policy);
        string statusStr = WorkAgentFormatters.FormatAgentRunStatus(record.Status);
        string reasoningTrace = record.ReasoningTrace ?? "";
        string toolOutputSummary = record.ToolOutputSummary ?? "";
        int inputTokens = Math.Max(0, record.InputTokens);
        int outputTokens = Math.Max(0, record.OutputTokens);
        int totalTokens = record.TotalTokens > 0 ? record.TotalTokens : (inputTokens + outputTokens);
        string? errorCode = NullIfEmpty(record.ErrorCode);
        long now = NowUtcMs();
        long startedUtc = record.StartedUtc > 0 ? record.StartedUtc : now;
        long updatedUtc = record.UpdatedUtc > 0 ? record.UpdatedUtc : now;
        long? completedUtc = record.CompletedUtc;

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (GetProjectInternal(pid, transaction) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");

            Execute("""
                INSERT INTO work_agent_runs (
                    id, project_id, task_id, thread_id, parent_agent_run_id,
                    role_name, objective, provider, connection_id, model,
                    policy, status, reasoning_trace, tool_output_summary,
                    input_tokens, output_tokens, total_tokens, error_code,
                    started_utc, completed_utc, updated_utc
                )
                VALUES (
                    $id, $pid, $tid, $threadId, $parentId,
                    $role, $obj, $provider, $connId, $model,
                    $policy, $status, $reasoning, $toolOut,
                    $inTok, $outTok, $totTok, $errCode,
                    $started, $completed, $updated
                )
                ON CONFLICT(id) DO UPDATE SET
                    task_id = COALESCE(excluded.task_id, work_agent_runs.task_id),
                    thread_id = COALESCE(excluded.thread_id, work_agent_runs.thread_id),
                    parent_agent_run_id = COALESCE(excluded.parent_agent_run_id, work_agent_runs.parent_agent_run_id),
                    role_name = excluded.role_name,
                    objective = excluded.objective,
                    provider = excluded.provider,
                    connection_id = excluded.connection_id,
                    model = excluded.model,
                    policy = excluded.policy,
                    status = excluded.status,
                    reasoning_trace = excluded.reasoning_trace,
                    tool_output_summary = excluded.tool_output_summary,
                    input_tokens = excluded.input_tokens,
                    output_tokens = excluded.output_tokens,
                    total_tokens = excluded.total_tokens,
                    error_code = excluded.error_code,
                    completed_utc = excluded.completed_utc,
                    updated_utc = excluded.updated_utc;
                """, transaction,
                ("$id", id),
                ("$pid", pid),
                ("$tid", (object?)tid ?? DBNull.Value),
                ("$threadId", (object?)threadId ?? DBNull.Value),
                ("$parentId", (object?)parentId ?? DBNull.Value),
                ("$role", roleName),
                ("$obj", objective),
                ("$provider", provider),
                ("$connId", connectionId),
                ("$model", model),
                ("$policy", policyStr),
                ("$status", statusStr),
                ("$reasoning", reasoningTrace),
                ("$toolOut", toolOutputSummary),
                ("$inTok", inputTokens),
                ("$outTok", outputTokens),
                ("$totTok", totalTokens),
                ("$errCode", (object?)errorCode ?? DBNull.Value),
                ("$started", startedUtc),
                ("$completed", (object?)completedUtc ?? DBNull.Value),
                ("$updated", updatedUtc));

            var saved = GetWorkAgentRunInternal(id, transaction)!;
            transaction.Commit();
            return saved;
        }
    }

    public WorkAgentRunRecord? GetWorkAgentRun(string agentRunId)
    {
        if (string.IsNullOrWhiteSpace(agentRunId))
            return null;

        lock (_gate)
        {
            return GetWorkAgentRunInternal(agentRunId.Trim(), null);
        }
    }

    public IReadOnlyList<WorkAgentRunRecord> ListWorkAgentRuns(string projectId, string? taskId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string pid = projectId.Trim();
        string? tid = NullIfEmpty(taskId);

        lock (_gate)
        {
            if (GetProjectInternal(pid, null) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");

            using var cmd = tid is null
                ? Command("""
                    SELECT id, project_id, task_id, thread_id, parent_agent_run_id,
                           role_name, objective, provider, connection_id, model,
                           policy, status, reasoning_trace, tool_output_summary,
                           input_tokens, output_tokens, total_tokens, error_code,
                           started_utc, completed_utc, updated_utc
                    FROM work_agent_runs
                    WHERE project_id = $pid
                    ORDER BY started_utc ASC, rowid ASC;
                    """, null, ("$pid", pid))
                : Command("""
                    SELECT id, project_id, task_id, thread_id, parent_agent_run_id,
                           role_name, objective, provider, connection_id, model,
                           policy, status, reasoning_trace, tool_output_summary,
                           input_tokens, output_tokens, total_tokens, error_code,
                           started_utc, completed_utc, updated_utc
                    FROM work_agent_runs
                    WHERE project_id = $pid AND task_id = $tid
                    ORDER BY started_utc ASC, rowid ASC;
                    """, null, ("$pid", pid), ("$tid", tid));

            using var reader = cmd.ExecuteReader();
            var list = new List<WorkAgentRunRecord>();
            while (reader.Read())
            {
                list.Add(ReadWorkAgentRun(reader));
            }

            return list;
        }
    }

    public int ReconcileAgenticWorkState(string? projectId = null, string? taskId = null)
    {
        string? pid = NullIfEmpty(projectId);
        string? tid = NullIfEmpty(taskId);
        long now = NowUtcMs();

        lock (_gate)
        {
            using var transaction = BeginTransaction();

            using var runCmd = (pid, tid) switch
            {
                (not null, not null) => Command("""
                    UPDATE work_agent_runs
                    SET status = 'interrupted',
                        completed_utc = COALESCE(completed_utc, $now),
                        error_code = COALESCE(error_code, 'interrupted'),
                        updated_utc = $now
                    WHERE project_id = $pid
                      AND task_id = $tid
                      AND status IN ('running', 'waiting_approval');
                    """, transaction, ("$now", now), ("$pid", pid), ("$tid", tid)),
                (not null, null) => Command("""
                    UPDATE work_agent_runs
                    SET status = 'interrupted',
                        completed_utc = COALESCE(completed_utc, $now),
                        error_code = COALESCE(error_code, 'interrupted'),
                        updated_utc = $now
                    WHERE project_id = $pid
                      AND status IN ('running', 'waiting_approval');
                    """, transaction, ("$now", now), ("$pid", pid)),
                (null, not null) => Command("""
                    UPDATE work_agent_runs
                    SET status = 'interrupted',
                        completed_utc = COALESCE(completed_utc, $now),
                        error_code = COALESCE(error_code, 'interrupted'),
                        updated_utc = $now
                    WHERE task_id = $tid
                      AND status IN ('running', 'waiting_approval');
                    """, transaction, ("$now", now), ("$tid", tid)),
                _ => Command("""
                    UPDATE work_agent_runs
                    SET status = 'interrupted',
                        completed_utc = COALESCE(completed_utc, $now),
                        error_code = COALESCE(error_code, 'interrupted'),
                        updated_utc = $now
                    WHERE status IN ('running', 'waiting_approval');
                    """, transaction, ("$now", now))
            };

            int reconciledRuns = runCmd.ExecuteNonQuery();

            using var actCmd = (pid, tid) switch
            {
                (not null, not null) => Command("""
                    UPDATE work_activity_items
                    SET status = 'interrupted',
                        updated_utc = $now
                    WHERE project_id = $pid
                      AND task_id = $tid
                      AND status = 'running';
                    """, transaction, ("$now", now), ("$pid", pid), ("$tid", tid)),
                (not null, null) => Command("""
                    UPDATE work_activity_items
                    SET status = 'interrupted',
                        updated_utc = $now
                    WHERE project_id = $pid
                      AND status = 'running';
                    """, transaction, ("$now", now), ("$pid", pid)),
                (null, not null) => Command("""
                    UPDATE work_activity_items
                    SET status = 'interrupted',
                        updated_utc = $now
                    WHERE task_id = $tid
                      AND status = 'running';
                    """, transaction, ("$now", now), ("$tid", tid)),
                _ => Command("""
                    UPDATE work_activity_items
                    SET status = 'interrupted',
                        updated_utc = $now
                    WHERE status = 'running';
                    """, transaction, ("$now", now))
            };
            _ = actCmd.ExecuteNonQuery();

            transaction.Commit();
            return reconciledRuns;
        }
    }

    public WorkActivityItemRecord UpsertWorkActivityItem(WorkActivityItemRecord item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (string.IsNullOrWhiteSpace(item.Id))
            throw new WorkspaceValidationException("invalid_argument", "Activity item ID is required.");
        if (string.IsNullOrWhiteSpace(item.ProjectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string id = item.Id.Trim();
        string pid = item.ProjectId.Trim();
        string? tid = NullIfEmpty(item.TaskId);
        string? threadId = NullIfEmpty(item.ThreadId);
        string? turnId = NullIfEmpty(item.TurnId);
        string? agentRunId = NullIfEmpty(item.AgentRunId);
        string kindStr = WorkAgentFormatters.FormatActivityKind(item.Kind);
        string title = item.Title ?? "";
        string summary = item.Summary ?? "";
        string bodyText = item.BodyText ?? "";
        string? targetPath = NullIfEmpty(item.TargetPath);
        int linesAdded = Math.Max(0, item.LinesAdded);
        int linesRemoved = Math.Max(0, item.LinesRemoved);
        string status = item.Status ?? "";
        int collapsed = item.IsCollapsedByDefault ? 1 : 0;
        string? stagedChangeId = NullIfEmpty(item.StagedChangeId);
        string? commandRunId = NullIfEmpty(item.CommandRunId);
        string? approvalId = NullIfEmpty(item.ApprovalId);
        long now = NowUtcMs();
        long createdUtc = item.CreatedUtc > 0 ? item.CreatedUtc : now;
        long updatedUtc = item.UpdatedUtc > 0 ? item.UpdatedUtc : now;

        lock (_gate)
        {
            using var transaction = BeginTransaction();
            if (GetProjectInternal(pid, transaction) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");

            int seq = item.SequenceOrder;
            if (seq <= 0)
            {
                using var existingSeqCmd = Command(
                    "SELECT sequence_order FROM work_activity_items WHERE id = $id LIMIT 1;",
                    transaction,
                    ("$id", id));
                object? existingSeq = existingSeqCmd.ExecuteScalar();
                if (existingSeq is long existingLong && existingLong > 0)
                {
                    seq = (int)existingLong;
                }
                else
                {
                    using var nextSeqCmd = tid is not null
                        ? Command(
                            "SELECT COALESCE(MAX(sequence_order), 0) + 1 FROM work_activity_items WHERE project_id = $pid AND task_id = $tid;",
                            transaction,
                            ("$pid", pid),
                            ("$tid", tid))
                        : Command(
                            "SELECT COALESCE(MAX(sequence_order), 0) + 1 FROM work_activity_items WHERE project_id = $pid;",
                            transaction,
                            ("$pid", pid));
                    seq = Convert.ToInt32(nextSeqCmd.ExecuteScalar());
                }
            }

            Execute("""
                INSERT INTO work_activity_items (
                    id, project_id, task_id, thread_id, turn_id, agent_run_id,
                    sequence_order, kind, title, summary, body_text, target_path,
                    lines_added, lines_removed, status, is_collapsed_by_default,
                    staged_change_id, command_run_id, approval_id,
                    created_utc, updated_utc
                )
                VALUES (
                    $id, $pid, $tid, $threadId, $turnId, $agentRunId,
                    $seq, $kind, $title, $summary, $body, $targetPath,
                    $added, $removed, $status, $collapsed,
                    $scId, $cmdId, $appId,
                    $created, $updated
                )
                ON CONFLICT(id) DO UPDATE SET
                    task_id = COALESCE(excluded.task_id, work_activity_items.task_id),
                    thread_id = COALESCE(excluded.thread_id, work_activity_items.thread_id),
                    turn_id = COALESCE(excluded.turn_id, work_activity_items.turn_id),
                    agent_run_id = COALESCE(excluded.agent_run_id, work_activity_items.agent_run_id),
                    sequence_order = excluded.sequence_order,
                    kind = excluded.kind,
                    title = excluded.title,
                    summary = excluded.summary,
                    body_text = excluded.body_text,
                    target_path = excluded.target_path,
                    lines_added = excluded.lines_added,
                    lines_removed = excluded.lines_removed,
                    status = excluded.status,
                    is_collapsed_by_default = excluded.is_collapsed_by_default,
                    staged_change_id = COALESCE(excluded.staged_change_id, work_activity_items.staged_change_id),
                    command_run_id = COALESCE(excluded.command_run_id, work_activity_items.command_run_id),
                    approval_id = COALESCE(excluded.approval_id, work_activity_items.approval_id),
                    updated_utc = excluded.updated_utc;
                """, transaction,
                ("$id", id),
                ("$pid", pid),
                ("$tid", (object?)tid ?? DBNull.Value),
                ("$threadId", (object?)threadId ?? DBNull.Value),
                ("$turnId", (object?)turnId ?? DBNull.Value),
                ("$agentRunId", (object?)agentRunId ?? DBNull.Value),
                ("$seq", seq),
                ("$kind", kindStr),
                ("$title", title),
                ("$summary", summary),
                ("$body", bodyText),
                ("$targetPath", (object?)targetPath ?? DBNull.Value),
                ("$added", linesAdded),
                ("$removed", linesRemoved),
                ("$status", status),
                ("$collapsed", collapsed),
                ("$scId", (object?)stagedChangeId ?? DBNull.Value),
                ("$cmdId", (object?)commandRunId ?? DBNull.Value),
                ("$appId", (object?)approvalId ?? DBNull.Value),
                ("$created", createdUtc),
                ("$updated", updatedUtc));

            if (item.Kind == WorkActivityKind.Read && targetPath is not null)
            {
                RecordProjectReadPathInternal(pid, tid, targetPath, transaction);
            }

            var saved = GetWorkActivityItemInternal(id, transaction)!;
            transaction.Commit();
            return saved;
        }
    }

    public IReadOnlyList<WorkActivityItemRecord> ListWorkActivityItems(
        string projectId,
        string? taskId = null,
        string? threadId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string pid = projectId.Trim();
        string? tid = NullIfEmpty(taskId);
        string? thId = NullIfEmpty(threadId);

        lock (_gate)
        {
            if (GetProjectInternal(pid, null) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");

            using var cmd = (tid, thId) switch
            {
                (not null, not null) => Command("""
                    SELECT id, project_id, task_id, thread_id, turn_id, agent_run_id,
                           sequence_order, kind, title, summary, body_text, target_path,
                           lines_added, lines_removed, status, is_collapsed_by_default,
                           staged_change_id, command_run_id, approval_id, created_utc, updated_utc
                    FROM work_activity_items
                    WHERE project_id = $pid AND task_id = $tid AND thread_id = $thId
                    ORDER BY sequence_order ASC, created_utc ASC, rowid ASC;
                    """, null, ("$pid", pid), ("$tid", tid), ("$thId", thId)),
                (not null, null) => Command("""
                    SELECT id, project_id, task_id, thread_id, turn_id, agent_run_id,
                           sequence_order, kind, title, summary, body_text, target_path,
                           lines_added, lines_removed, status, is_collapsed_by_default,
                           staged_change_id, command_run_id, approval_id, created_utc, updated_utc
                    FROM work_activity_items
                    WHERE project_id = $pid AND task_id = $tid
                    ORDER BY sequence_order ASC, created_utc ASC, rowid ASC;
                    """, null, ("$pid", pid), ("$tid", tid)),
                (null, not null) => Command("""
                    SELECT id, project_id, task_id, thread_id, turn_id, agent_run_id,
                           sequence_order, kind, title, summary, body_text, target_path,
                           lines_added, lines_removed, status, is_collapsed_by_default,
                           staged_change_id, command_run_id, approval_id, created_utc, updated_utc
                    FROM work_activity_items
                    WHERE project_id = $pid AND thread_id = $thId
                    ORDER BY sequence_order ASC, created_utc ASC, rowid ASC;
                    """, null, ("$pid", pid), ("$thId", thId)),
                _ => Command("""
                    SELECT id, project_id, task_id, thread_id, turn_id, agent_run_id,
                           sequence_order, kind, title, summary, body_text, target_path,
                           lines_added, lines_removed, status, is_collapsed_by_default,
                           staged_change_id, command_run_id, approval_id, created_utc, updated_utc
                    FROM work_activity_items
                    WHERE project_id = $pid
                    ORDER BY sequence_order ASC, created_utc ASC, rowid ASC;
                    """, null, ("$pid", pid))
            };

            using var reader = cmd.ExecuteReader();
            var list = new List<WorkActivityItemRecord>();
            while (reader.Read())
            {
                list.Add(ReadWorkActivityItem(reader));
            }

            return list;
        }
    }

    public static string NormalizeInspectorView(string? rawTab)
    {
        if (string.IsNullOrWhiteSpace(rawTab))
            return "files";

        return rawTab.Trim().ToLowerInvariant() switch
        {
            "preview" or "document-preview" or "document_preview" or "doc_preview" or "doc-preview" => "preview",
            "files" or "explorer" or "tree" or "search" or "library" => "files",
            "changes" or "diff" => "changes",
            "activity" or "agents" or "terminal" => "activity",
            _ => "files"
        };
    }

    internal (WorkGrantDecision? Decision, WorkGrantRecord? Grant) EvaluateConnectorTaskGrant(
        string projectId,
        string? taskId,
        WorkCapability capability,
        string targetVirtualPath)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            return (null, null);

        string resolvedTarget = NormalizeConnectorVirtualScopePath(projectId, targetVirtualPath);
        string? trimmedTaskId = NullIfEmpty(taskId);
        var candidates = ListUnrevokedProjectGrantsWithRowId(projectId.Trim());

        static bool CoversVirtual(WorkGrantRecord g, string target) =>
            ScopedFileExplorer.IsSameOrDescendantPath(target, ScopedFileExplorer.TrimTrailingSeparator(g.ResolvedScopePath));

        // 1. Any matching Task Deny for this non-empty taskId overrides Allow
        if (trimmedTaskId is not null)
        {
            var taskDeny = candidates
                .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.Task &&
                            c.Grant.Capability == capability &&
                            !string.IsNullOrWhiteSpace(c.Grant.TaskId) &&
                            string.Equals(c.Grant.TaskId, trimmedTaskId, StringComparison.Ordinal) &&
                            CoversVirtual(c.Grant, resolvedTarget) &&
                            c.Grant.Decision == WorkGrantDecision.Deny)
                .OrderByDescending(c => c.Grant.CreatedUtc)
                .ThenByDescending(c => c.RowId)
                .Select(c => c.Grant)
                .FirstOrDefault();
            if (taskDeny is not null)
                return (WorkGrantDecision.Deny, taskDeny);
        }

        // 2. Best ProjectScope grant: if Deny, overrides Task Allow
        var bestProjScope = candidates
            .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.ProjectScope &&
                        c.Grant.Capability == capability &&
                        CoversVirtual(c.Grant, resolvedTarget))
            .OrderByDescending(c => ScopedFileExplorer.TrimTrailingSeparator(c.Grant.ResolvedScopePath).Length)
            .ThenByDescending(c => c.Grant.Decision == WorkGrantDecision.Deny ? 1 : 0)
            .ThenByDescending(c => c.Grant.CreatedUtc)
            .ThenByDescending(c => c.RowId)
            .Select(c => c.Grant)
            .FirstOrDefault();

        if (bestProjScope is { Decision: WorkGrantDecision.Deny })
            return (WorkGrantDecision.Deny, bestProjScope);

        // 3. Matching Task Allow (strictly requires non-empty matching taskId)
        if (trimmedTaskId is not null)
        {
            var taskAllow = candidates
                .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.Task &&
                            c.Grant.Capability == capability &&
                            !string.IsNullOrWhiteSpace(c.Grant.TaskId) &&
                            string.Equals(c.Grant.TaskId, trimmedTaskId, StringComparison.Ordinal) &&
                            CoversVirtual(c.Grant, resolvedTarget) &&
                            c.Grant.Decision == WorkGrantDecision.Allow)
                .OrderByDescending(c => ScopedFileExplorer.TrimTrailingSeparator(c.Grant.ResolvedScopePath).Length)
                .ThenByDescending(c => c.Grant.CreatedUtc)
                .ThenByDescending(c => c.RowId)
                .Select(c => c.Grant)
                .FirstOrDefault();
            if (taskAllow is not null)
                return (WorkGrantDecision.Allow, taskAllow);
        }

        return (null, null);
    }

    public WorkAgentCheckpointRecord UpsertWorkAgentCheckpoint(WorkAgentCheckpointRecord checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        if (string.IsNullOrWhiteSpace(checkpoint.TaskId))
            throw new WorkspaceValidationException("invalid_argument", "Checkpoint task ID is required.");
        if (string.IsNullOrWhiteSpace(checkpoint.ProjectId))
            throw new WorkspaceValidationException("invalid_argument", "Checkpoint project ID is required.");

        string tid = checkpoint.TaskId.Trim();
        string pid = checkpoint.ProjectId.Trim();
        string? threadId = NullIfEmpty(checkpoint.ThreadId);
        string? agentRunId = NullIfEmpty(checkpoint.AgentRunId);
        string? turnId = NullIfEmpty(checkpoint.TurnId);
        string? pausedStepId = NullIfEmpty(checkpoint.PausedStepId);
        int pausedIdx = Math.Max(0, checkpoint.PausedToolIndex);
        int roundIdx = Math.Max(0, checkpoint.RoundIndex);
        string accText = checkpoint.AccumulatedAssistantText ?? "";
        long updatedUtc = checkpoint.UpdatedUtc > 0 ? checkpoint.UpdatedUtc : NowUtcMs();

        string messagesJson = SerializeCheckpointMessages(checkpoint.Messages ?? []);
        string pendingToolsJson = SerializeCheckpointToolCalls(checkpoint.PendingToolCalls ?? []);

        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (GetProjectInternal(pid, tx) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");
            if (GetTaskHeaderInternal(tid, tx) is null)
                throw new WorkspaceNotFoundException("task_not_found", $"Work task '{tid}' was not found.");

            Execute("""
                INSERT INTO work_agent_checkpoints (
                    task_id, project_id, thread_id, agent_run_id, turn_id,
                    messages_json, pending_tool_calls_json, paused_tool_index,
                    round_index, accumulated_assistant_text, updated_utc, paused_step_id
                )
                VALUES (
                    $tid, $pid, $threadId, $runId, $turnId,
                    $msgs, $tools, $pausedIdx,
                    $roundIdx, $accText, $updated, $pausedStepId
                )
                ON CONFLICT(task_id) DO UPDATE SET
                    project_id = excluded.project_id,
                    thread_id = excluded.thread_id,
                    agent_run_id = excluded.agent_run_id,
                    turn_id = excluded.turn_id,
                    messages_json = excluded.messages_json,
                    pending_tool_calls_json = excluded.pending_tool_calls_json,
                    paused_tool_index = excluded.paused_tool_index,
                    round_index = excluded.round_index,
                    accumulated_assistant_text = excluded.accumulated_assistant_text,
                    updated_utc = excluded.updated_utc,
                    paused_step_id = excluded.paused_step_id;
                """, tx,
                ("$tid", tid),
                ("$pid", pid),
                ("$threadId", (object?)threadId ?? DBNull.Value),
                ("$runId", (object?)agentRunId ?? DBNull.Value),
                ("$turnId", (object?)turnId ?? DBNull.Value),
                ("$msgs", messagesJson),
                ("$tools", pendingToolsJson),
                ("$pausedIdx", pausedIdx),
                ("$roundIdx", roundIdx),
                ("$accText", accText),
                ("$updated", updatedUtc),
                ("$pausedStepId", (object?)pausedStepId ?? DBNull.Value));

            tx.Commit();
            return new WorkAgentCheckpointRecord(
                TaskId: tid,
                ProjectId: pid,
                ThreadId: threadId,
                AgentRunId: agentRunId,
                TurnId: turnId,
                Messages: checkpoint.Messages ?? [],
                PendingToolCalls: checkpoint.PendingToolCalls ?? [],
                PausedToolIndex: pausedIdx,
                RoundIndex: roundIdx,
                AccumulatedAssistantText: accText,
                UpdatedUtc: updatedUtc,
                PausedStepId: pausedStepId);
        }
    }

    public WorkAgentCheckpointRecord? GetWorkAgentCheckpoint(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return null;

        string tid = taskId.Trim();
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT task_id, project_id, thread_id, agent_run_id, turn_id,
                       messages_json, pending_tool_calls_json, paused_tool_index,
                       round_index, accumulated_assistant_text, updated_utc, paused_step_id
                FROM work_agent_checkpoints
                WHERE task_id = $tid;
                """, null, ("$tid", tid));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;

            return new WorkAgentCheckpointRecord(
                TaskId: reader.GetString(0),
                ProjectId: reader.GetString(1),
                ThreadId: reader.IsDBNull(2) ? null : reader.GetString(2),
                AgentRunId: reader.IsDBNull(3) ? null : reader.GetString(3),
                TurnId: reader.IsDBNull(4) ? null : reader.GetString(4),
                Messages: DeserializeCheckpointMessages(reader.GetString(5)),
                PendingToolCalls: DeserializeCheckpointToolCalls(reader.GetString(6)),
                PausedToolIndex: reader.GetInt32(7),
                RoundIndex: reader.GetInt32(8),
                AccumulatedAssistantText: reader.GetString(9),
                UpdatedUtc: reader.GetInt64(10),
                PausedStepId: reader.IsDBNull(11) ? null : reader.GetString(11));
        }
    }

    public bool DeleteWorkAgentCheckpoint(string taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return false;

        lock (_gate)
        {
            return Execute("DELETE FROM work_agent_checkpoints WHERE task_id = $tid;", null, ("$tid", taskId.Trim())) > 0;
        }
    }

    private sealed record CheckpointAttachmentDto(
        string Id,
        string FileName,
        string MediaType,
        string Kind,
        long ByteLength,
        string Sha256,
        string? StoragePath);

    private sealed record CheckpointMessageDto(
        string Role,
        string Content,
        string? ReasoningText,
        IReadOnlyList<ChatToolCall>? ToolCalls,
        string? ToolCallId,
        string? ToolName,
        bool IsError,
        IReadOnlyList<CheckpointAttachmentDto>? Attachments,
        IReadOnlyList<AnthropicThinkingBlock>? ThinkingBlocks);

    private static string SerializeCheckpointMessages(IReadOnlyList<WorkConversationMessage> messages)
    {
        var dtos = new List<CheckpointMessageDto>(messages.Count);
        foreach (var m in messages)
        {
            List<CheckpointAttachmentDto>? attDtos = null;
            if (m.Attachments.Count > 0)
            {
                attDtos = new List<CheckpointAttachmentDto>(m.Attachments.Count);
                foreach (var a in m.Attachments)
                {
                    attDtos.Add(new CheckpointAttachmentDto(
                        a.Id,
                        a.FileName,
                        a.MediaType,
                        ChatStoreFormatAttachmentKind(a.Kind),
                        a.ByteLength,
                        a.Sha256,
                        a.StoragePath));
                }
            }

            dtos.Add(new CheckpointMessageDto(
                Role: m.Role ?? "",
                Content: m.Content ?? "",
                ReasoningText: m.ReasoningText,
                ToolCalls: m.ToolCalls,
                ToolCallId: m.ToolCallId,
                ToolName: m.ToolName,
                IsError: m.IsError,
                Attachments: attDtos,
                ThinkingBlocks: m.ThinkingBlocks));
        }

        return JsonSerializer.Serialize(dtos, WorkJsonOptions);
    }

    private static IReadOnlyList<WorkConversationMessage> DeserializeCheckpointMessages(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            var dtos = JsonSerializer.Deserialize<List<CheckpointMessageDto>>(json, WorkJsonOptions);
            if (dtos is null || dtos.Count == 0)
                return [];

            var list = new List<WorkConversationMessage>(dtos.Count);
            foreach (var d in dtos)
            {
                AttachmentList attachments = AttachmentList.Empty;
                if (d.Attachments is { Count: > 0 })
                {
                    var attList = new List<ChatAttachment>(d.Attachments.Count);
                    foreach (var a in d.Attachments)
                    {
                        attList.Add(new ChatAttachment(
                            a.Id ?? "",
                            a.FileName ?? "",
                            a.MediaType ?? "application/octet-stream",
                            ChatStoreParseAttachmentKind(a.Kind),
                            a.ByteLength,
                            a.Sha256 ?? "")
                        {
                            StoragePath = a.StoragePath ?? ""
                        });
                    }

                    attachments = new AttachmentList(attList);
                }

                list.Add(new WorkConversationMessage(
                    Role: d.Role ?? "",
                    Content: d.Content ?? "",
                    ReasoningText: d.ReasoningText,
                    ToolCalls: d.ToolCalls,
                    ToolCallId: d.ToolCallId,
                    ToolName: d.ToolName,
                    IsError: d.IsError,
                    Attachments: attachments,
                    ThinkingBlocks: d.ThinkingBlocks));
            }

            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string SerializeCheckpointToolCalls(IReadOnlyList<ChatToolCall> calls) =>
        JsonSerializer.Serialize(calls, WorkJsonOptions);

    private static IReadOnlyList<ChatToolCall> DeserializeCheckpointToolCalls(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<ChatToolCall>>(json, WorkJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string ChatStoreFormatAttachmentKind(ChatAttachmentKind kind) => kind switch
    {
        ChatAttachmentKind.Image => "image",
        ChatAttachmentKind.Pdf => "pdf",
        _ => "text"
    };

    private static ChatAttachmentKind ChatStoreParseAttachmentKind(string? kind) => (kind ?? "").Trim().ToLowerInvariant() switch
    {
        "image" => ChatAttachmentKind.Image,
        "pdf" => ChatAttachmentKind.Pdf,
        _ => ChatAttachmentKind.Text
    };

    public WorkUiPanelState? GetWorkUiPanelState(string scopeKey)
    {
        if (string.IsNullOrWhiteSpace(scopeKey))
            return null;

        string key = scopeKey.Trim();
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT scope_key, dock_width, active_tab, is_dock_open, updated_utc
                FROM work_ui_panel_states
                WHERE scope_key = $key;
                """, null, ("$key", key));
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                return null;

            double rawWidth = reader.GetDouble(1);
            double clampedWidth = double.IsNaN(rawWidth) || double.IsInfinity(rawWidth) || rawWidth <= 0
                ? 396.0
                : Math.Clamp(rawWidth, 240.0, 1400.0);

            return new WorkUiPanelState(
                ScopeKey: reader.GetString(0),
                DockWidth: clampedWidth,
                ActiveTab: NormalizeInspectorView(reader.GetString(2)),
                IsDockOpen: reader.GetInt64(3) != 0,
                UpdatedUtc: reader.GetInt64(4));
        }
    }

    public WorkUiPanelState UpsertWorkUiPanelState(WorkUiPanelState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (string.IsNullOrWhiteSpace(state.ScopeKey))
            throw new WorkspaceValidationException("invalid_argument", "UI panel scope key is required.");

        string key = state.ScopeKey.Trim();
        double dockWidth = double.IsNaN(state.DockWidth) || double.IsInfinity(state.DockWidth) || state.DockWidth <= 0
            ? 396.0
            : Math.Clamp(state.DockWidth, 240.0, 1400.0);
        string activeTab = NormalizeInspectorView(state.ActiveTab);
        int isOpen = state.IsDockOpen ? 1 : 0;
        long now = state.UpdatedUtc > 0 ? state.UpdatedUtc : NowUtcMs();

        lock (_gate)
        {
            Execute("""
                INSERT INTO work_ui_panel_states (scope_key, dock_width, active_tab, is_dock_open, updated_utc)
                VALUES ($key, $width, $tab, $open, $updated)
                ON CONFLICT(scope_key) DO UPDATE SET
                    dock_width = excluded.dock_width,
                    active_tab = excluded.active_tab,
                    is_dock_open = excluded.is_dock_open,
                    updated_utc = excluded.updated_utc;
                """, null,
                ("$key", key),
                ("$width", dockWidth),
                ("$tab", activeTab),
                ("$open", isOpen),
                ("$updated", now));

            return new WorkUiPanelState(key, dockWidth, activeTab, state.IsDockOpen, now);
        }
    }

    public void SaveRevisionBlob(string sha256, ReadOnlySpan<byte> bytes, bool isUtf8Text)
    {
        if (bytes.Length > MaxRevisionBlobBytes)
            return;

        string normSha = NormalizeOrComputeSha256(sha256, bytes);
        lock (_gate)
        {
            SaveRevisionBlobInternal(normSha, bytes, isUtf8Text, null);
        }
    }

    public bool HasRevisionBlob(string sha256)
    {
        if (!TryNormalizeSha256Hex(sha256, out string normSha))
            return false;

        lock (_gate)
        {
            using var cmd = Command(
                "SELECT storage_rel_path FROM work_revision_blobs WHERE sha256 = $sha LIMIT 1;",
                null,
                ("$sha", normSha));
            if (cmd.ExecuteScalar() is not string relPath || string.IsNullOrWhiteSpace(relPath))
                return false;

            string fullPath = ResolveRevisionBlobFullPath(relPath, normSha);
            return File.Exists(fullPath);
        }
    }

    public bool TryReadRevisionBlob(string sha256, out byte[] bytes, out bool isUtf8Text)
    {
        bytes = [];
        isUtf8Text = true;
        if (!TryNormalizeSha256Hex(sha256, out string normSha))
            return false;

        string? relPath = null;
        bool dbUtf8 = true;
        lock (_gate)
        {
            using var cmd = Command(
                "SELECT storage_rel_path, is_utf8_text FROM work_revision_blobs WHERE sha256 = $sha LIMIT 1;",
                null,
                ("$sha", normSha));
            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                relPath = reader.GetString(0);
                dbUtf8 = reader.GetInt64(1) != 0;
            }
        }

        string fullPath = ResolveRevisionBlobFullPath(relPath, normSha);
        if (!File.Exists(fullPath))
            return false;

        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > MaxRevisionBlobBytes)
                return false;

            byte[] buffer = new byte[(int)fs.Length];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = fs.Read(buffer, offset, buffer.Length - offset);
                if (read == 0)
                    break;
                offset += read;
            }

            bytes = offset == buffer.Length ? buffer : buffer[..offset];
            isUtf8Text = relPath is not null ? dbUtf8 : WorkDiffEngine.IsUtf8Text(bytes);
            return true;
        }
        catch (Exception)
        {
            bytes = [];
            return false;
        }
    }

    public WorkChangesSummary GetProjectChangesSummary(string projectId, string? taskId = null) =>
        new WorkFileTools(this).GetProjectChangesSummary(projectId, taskId);

    public WorkChangeMutationResult ApplyStagedChangeById(string projectId, string changeId, string? grantId = null) =>
        new WorkFileTools(this).ApplyStagedChangeById(projectId, changeId, grantId);

    public WorkBatchChangeMutationResult ApplyAllStagedChanges(string projectId, string? taskId = null, string? grantId = null) =>
        new WorkFileTools(this).ApplyAllStagedChanges(projectId, taskId, grantId);

    public WorkChangeMutationResult RevertChangeById(string projectId, string changeId) =>
        new WorkFileTools(this).RevertChangeById(projectId, changeId);

    public WorkBatchChangeMutationResult RevertAllChanges(string projectId, string? taskId = null) =>
        new WorkFileTools(this).RevertAllChanges(projectId, taskId);

    public WorkRevisionDiffResult CompareFileRevisions(
        string projectId,
        string relativePath,
        string leftSpec,
        string rightSpec,
        WorkDiffPresentationKind? presentationOverride = null,
        WorkDiffLayoutKind layout = WorkDiffLayoutKind.Unified) =>
        new WorkFileTools(this).CompareFileRevisions(projectId, relativePath, leftSpec, rightSpec, presentationOverride, layout);

    public WorkProjectTreeResult BuildProjectTree(
        string projectId,
        string? taskId = null,
        string? relativeSubpath = null,
        string? filter = null,
        int maxDepth = 6) =>
        new WorkFileTools(this).BuildProjectTree(projectId, taskId, relativeSubpath, filter, maxDepth);

    public (string MentionToken, string UpdatedDraft, int NewCaretIndex) InsertProjectMention(
        string projectId,
        string relativePath,
        string currentDraft,
        int caretIndex) =>
        new WorkFileTools(this).InsertProjectMention(projectId, relativePath, currentDraft, caretIndex);

    internal WorkspaceAsset? FindAssetByWorkspacePath(string projectId, string canonicalFullPath)
    {
        lock (_gate)
        {
            return FindAssetByResolvedPathInternal(projectId, canonicalFullPath, null);
        }
    }

    internal HashSet<string> ListReadRelativePaths(string projectId, string? taskId = null)
    {
        var readSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(projectId))
            return readSet;

        string pid = projectId.Trim();
        string? tid = NullIfEmpty(taskId);

        lock (_gate)
        {
            string settingKey = tid is null ? $"work_read_paths:{pid}" : $"work_read_paths:{pid}:{tid}";
            using (var setCmd = Command(
                "SELECT value FROM workspace_settings WHERE key = $key LIMIT 1;",
                null,
                ("$key", settingKey)))
            {
                if (setCmd.ExecuteScalar() is string rawJson && !string.IsNullOrWhiteSpace(rawJson))
                {
                    try
                    {
                        string[]? stored = JsonSerializer.Deserialize<string[]>(rawJson, WorkJsonOptions);
                        if (stored is not null)
                        {
                            foreach (string p in stored)
                            {
                                string norm = NormalizeStoredRelPath(p);
                                if (norm.Length > 0)
                                    readSet.Add(norm);
                            }
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }

            using (var histCmd = tid is null
                ? Command("""
                    SELECT h.details_json
                    FROM work_history_events h
                    INNER JOIN work_tasks t ON t.id = h.task_id
                    WHERE t.project_id = $pid AND h.event_kind = 'file_read' AND h.details_json IS NOT NULL;
                    """, null, ("$pid", pid))
                : Command("""
                    SELECT details_json
                    FROM work_history_events
                    WHERE task_id = $tid AND event_kind = 'file_read' AND details_json IS NOT NULL;
                    """, null, ("$tid", tid)))
            using (var reader = histCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    string json = reader.GetString(0);
                    try
                    {
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty("relativePath", out var rpEl) &&
                            rpEl.ValueKind == JsonValueKind.String)
                        {
                            string norm = NormalizeStoredRelPath(rpEl.GetString());
                            if (norm.Length > 0)
                                readSet.Add(norm);
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }

            using (var stepCmd = tid is null
                ? Command("""
                    SELECT s.target_path
                    FROM work_steps s
                    INNER JOIN work_tasks t ON t.id = s.task_id
                    WHERE t.project_id = $pid AND s.kind = 'read' AND s.status = 'completed' AND s.target_path IS NOT NULL;
                    """, null, ("$pid", pid))
                : Command("""
                    SELECT target_path
                    FROM work_steps
                    WHERE task_id = $tid AND kind = 'read' AND status = 'completed' AND target_path IS NOT NULL;
                    """, null, ("$tid", tid)))
            using (var stepReader = stepCmd.ExecuteReader())
            {
                while (stepReader.Read())
                {
                    string norm = NormalizeStoredRelPath(stepReader.GetString(0));
                    if (norm.Length > 0 && norm != ".")
                        readSet.Add(norm);
                }
            }

            using (var actCmd = tid is null
                ? Command("""
                    SELECT target_path
                    FROM work_activity_items
                    WHERE project_id = $pid AND kind = 'read' AND target_path IS NOT NULL;
                    """, null, ("$pid", pid))
                : Command("""
                    SELECT target_path
                    FROM work_activity_items
                    WHERE project_id = $pid AND task_id = $tid AND kind = 'read' AND target_path IS NOT NULL;
                    """, null, ("$pid", pid), ("$tid", tid)))
            using (var actReader = actCmd.ExecuteReader())
            {
                while (actReader.Read())
                {
                    string norm = NormalizeStoredRelPath(actReader.GetString(0));
                    if (norm.Length > 0 && norm != ".")
                        readSet.Add(norm);
                }
            }
        }

        return readSet;
    }

    private void RecordProjectReadPathInternal(
        string projectId,
        string? taskId,
        string? relativePath,
        SqliteTransaction transaction)
    {
        string norm = NormalizeStoredRelPath(relativePath);
        if (norm.Length == 0 || norm == ".")
            return;

        AppendReadPathSettingKeyInternal($"work_read_paths:{projectId}", norm, transaction);
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            AppendReadPathSettingKeyInternal($"work_read_paths:{projectId}:{taskId.Trim()}", norm, transaction);
        }
    }

    private void AppendReadPathSettingKeyInternal(string key, string normRelPath, SqliteTransaction transaction)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = Command("SELECT value FROM workspace_settings WHERE key = $key LIMIT 1;", transaction, ("$key", key)))
        {
            if (cmd.ExecuteScalar() is string existingJson && !string.IsNullOrWhiteSpace(existingJson))
            {
                try
                {
                    string[]? arr = JsonSerializer.Deserialize<string[]>(existingJson, WorkJsonOptions);
                    if (arr is not null)
                    {
                        foreach (string item in arr)
                        {
                            if (!string.IsNullOrWhiteSpace(item))
                                set.Add(NormalizeStoredRelPath(item));
                        }
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        if (!set.Add(normRelPath))
            return;

        string updatedJson = JsonSerializer.Serialize(set.OrderBy(static x => x, StringComparer.OrdinalIgnoreCase).ToArray(), WorkJsonOptions);
        Execute("""
            INSERT INTO workspace_settings (key, value)
            VALUES ($key, $val)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """, transaction, ("$key", key), ("$val", updatedJson));
    }

    private void TrySaveRevisionBlobFromFileInternal(
        string filePath,
        string sha256,
        long byteLength,
        SqliteTransaction? transaction)
    {
        if (byteLength < 0 || byteLength > MaxRevisionBlobBytes || !File.Exists(filePath))
            return;

        if (!TryNormalizeSha256Hex(sha256, out string normSha))
            return;

        string blobFullPath = Path.Combine(WorkRevisionsDirectory, $"{normSha}.blob");
        if (File.Exists(blobFullPath))
        {
            using var checkCmd = Command(
                "SELECT 1 FROM work_revision_blobs WHERE sha256 = $sha LIMIT 1;",
                transaction,
                ("$sha", normSha));
            if (checkCmd.ExecuteScalar() is not null)
                return;
        }

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > MaxRevisionBlobBytes)
                return;

            byte[] bytes = new byte[(int)fs.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = fs.Read(bytes, offset, bytes.Length - offset);
                if (read == 0)
                    break;
                offset += read;
            }

            ReadOnlySpan<byte> slice = bytes.AsSpan(0, offset);
            SaveRevisionBlobInternal(normSha, slice, WorkDiffEngine.IsUtf8Text(slice), transaction);
        }
        catch (Exception)
        {
        }
    }

    private void SaveRevisionBlobInternal(
        string normalizedSha256,
        ReadOnlySpan<byte> bytes,
        bool isUtf8Text,
        SqliteTransaction? transaction)
    {
        if (bytes.Length > MaxRevisionBlobBytes)
            return;

        Directory.CreateDirectory(WorkRevisionsDirectory);
        string storageRelPath = $"work-revisions/{normalizedSha256}.blob";
        string fullBlobPath = Path.Combine(WorkRevisionsDirectory, $"{normalizedSha256}.blob");

        if (!File.Exists(fullBlobPath))
        {
            string tempBlobPath = $"{fullBlobPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var fs = new FileStream(tempBlobPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }

                File.Move(tempBlobPath, fullBlobPath, overwrite: true);
            }
            finally
            {
                WorkFileTools.TryDeleteFileBestEffort(tempBlobPath);
            }
        }

        long now = NowUtcMs();
        Execute("""
            INSERT OR IGNORE INTO work_revision_blobs (sha256, byte_length, is_utf8_text, storage_rel_path, created_utc)
            VALUES ($sha, $len, $utf8, $relPath, $created);
            """, transaction,
            ("$sha", normalizedSha256),
            ("$len", (long)bytes.Length),
            ("$utf8", isUtf8Text ? 1 : 0),
            ("$relPath", storageRelPath),
            ("$created", now));
    }

    private string ResolveRevisionBlobFullPath(string? storageRelPath, string normalizedSha256)
    {
        if (!string.IsNullOrWhiteSpace(storageRelPath))
        {
            string candidate = Path.GetFullPath(Path.Combine(
                _profileDirectory,
                storageRelPath.Replace('/', Path.DirectorySeparatorChar)));
            string revRoot = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(WorkRevisionsDirectory)) + Path.DirectorySeparatorChar;
            if (candidate.StartsWith(revRoot, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }

        return Path.Combine(WorkRevisionsDirectory, $"{normalizedSha256}.blob");
    }

    private static string NormalizeOrComputeSha256(string? sha256, ReadOnlySpan<byte> bytes)
    {
        if (TryNormalizeSha256Hex(sha256, out string norm))
            return norm;

        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static bool TryNormalizeSha256Hex(string? sha256, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(sha256))
            return false;

        string trimmed = sha256.Trim().ToLowerInvariant();
        if (trimmed.Length != 64)
            return false;

        foreach (char c in trimmed)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
            if (!isHex)
                return false;
        }

        normalized = trimmed;
        return true;
    }

    private static string NormalizeStoredRelPath(string? path) =>
        (path ?? "").Trim().Replace('\\', '/').TrimStart('/');

    private WorkAgentRunRecord? GetWorkAgentRunInternal(string agentRunId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, thread_id, parent_agent_run_id,
                   role_name, objective, provider, connection_id, model,
                   policy, status, reasoning_trace, tool_output_summary,
                   input_tokens, output_tokens, total_tokens, error_code,
                   started_utc, completed_utc, updated_utc
            FROM work_agent_runs
            WHERE id = $id;
            """, transaction, ("$id", agentRunId));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadWorkAgentRun(reader) : null;
    }

    private WorkActivityItemRecord? GetWorkActivityItemInternal(string activityId, SqliteTransaction? transaction)
    {
        using var cmd = Command("""
            SELECT id, project_id, task_id, thread_id, turn_id, agent_run_id,
                   sequence_order, kind, title, summary, body_text, target_path,
                   lines_added, lines_removed, status, is_collapsed_by_default,
                   staged_change_id, command_run_id, approval_id, created_utc, updated_utc
            FROM work_activity_items
            WHERE id = $id;
            """, transaction, ("$id", activityId));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadWorkActivityItem(reader) : null;
    }

    private static WorkAgentRunRecord ReadWorkAgentRun(SqliteDataReader reader) =>
        new(
            Id: reader.GetString(0),
            ProjectId: reader.GetString(1),
            TaskId: reader.IsDBNull(2) ? null : reader.GetString(2),
            ThreadId: reader.IsDBNull(3) ? null : reader.GetString(3),
            ParentAgentRunId: reader.IsDBNull(4) ? null : reader.GetString(4),
            RoleName: reader.GetString(5),
            Objective: reader.GetString(6),
            Provider: reader.GetString(7),
            ConnectionId: reader.GetString(8),
            Model: reader.GetString(9),
            Policy: WorkAgentFormatters.ParseExecutionPolicy(reader.GetString(10)),
            Status: WorkAgentFormatters.ParseAgentRunStatus(reader.GetString(11)),
            ReasoningTrace: reader.GetString(12),
            ToolOutputSummary: reader.GetString(13),
            InputTokens: reader.GetInt32(14),
            OutputTokens: reader.GetInt32(15),
            TotalTokens: reader.GetInt32(16),
            ErrorCode: reader.IsDBNull(17) ? null : reader.GetString(17),
            StartedUtc: reader.GetInt64(18),
            CompletedUtc: reader.IsDBNull(19) ? null : reader.GetInt64(19),
            UpdatedUtc: reader.GetInt64(20));

    private static WorkActivityItemRecord ReadWorkActivityItem(SqliteDataReader reader) =>
        new(
            Id: reader.GetString(0),
            ProjectId: reader.GetString(1),
            TaskId: reader.IsDBNull(2) ? null : reader.GetString(2),
            ThreadId: reader.IsDBNull(3) ? null : reader.GetString(3),
            TurnId: reader.IsDBNull(4) ? null : reader.GetString(4),
            AgentRunId: reader.IsDBNull(5) ? null : reader.GetString(5),
            SequenceOrder: reader.GetInt32(6),
            Kind: WorkAgentFormatters.ParseActivityKind(reader.GetString(7)),
            Title: reader.GetString(8),
            Summary: reader.GetString(9),
            BodyText: reader.GetString(10),
            TargetPath: reader.IsDBNull(11) ? null : reader.GetString(11),
            LinesAdded: reader.GetInt32(12),
            LinesRemoved: reader.GetInt32(13),
            Status: reader.GetString(14),
            IsCollapsedByDefault: reader.GetInt64(15) != 0,
            StagedChangeId: reader.IsDBNull(16) ? null : reader.GetString(16),
            CommandRunId: reader.IsDBNull(17) ? null : reader.GetString(17),
            ApprovalId: reader.IsDBNull(18) ? null : reader.GetString(18),
            CreatedUtc: reader.GetInt64(19),
            UpdatedUtc: reader.GetInt64(20));
}
