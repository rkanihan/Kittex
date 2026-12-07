namespace Kittex.Core;

public enum WorkTaskStatus
{
    Pending,
    Running,
    AwaitingApproval,
    Paused,
    Completed,
    Cancelled,
    Interrupted,
    Failed
}

public enum WorkStepKind
{
    Read,
    Search,
    Write,
    Command,
    Note
}

public enum WorkStepStatus
{
    Pending,
    AwaitingApproval,
    Running,
    Committing,
    Completed,
    Denied,
    Cancelled,
    Interrupted,
    Failed
}

public enum WorkCapability
{
    Read,
    Search,
    Write,
    Command
}

public enum WorkGrantScopeKind
{
    Once,
    ProjectScope,
    Task
}

public enum WorkGrantDecision
{
    Allow,
    Deny
}

public enum WorkStagedChangeStatus
{
    Staged,
    Committing,
    Committed,
    Denied,
    Undone,
    Cancelled
}

public enum WorkCommandStatus
{
    Previewed,
    Running,
    Completed,
    Failed,
    TimedOut,
    Cancelled,
    Denied,
    Interrupted
}

public enum WorkApprovalSource
{
    CodexNative,
    ProviderTool,
    LocalWork
}

public enum WorkApprovalStatus
{
    Pending,
    Resolved
}

public enum WorkSurfaceMode
{
    Chat,
    Work
}

public sealed record WorkStepDraft(
    string Title,
    WorkStepKind Kind = WorkStepKind.Note,
    string? TargetPath = null,
    string? Description = null,
    string? OperationId = null,
    string? ArgumentsJson = null);

public sealed record WorkStep(
    string Id,
    string TaskId,
    int Ordinal,
    string OperationId,
    WorkStepKind Kind,
    string Title,
    string Description,
    string? TargetPath,
    string? ArgumentsJson,
    WorkStepStatus Status,
    string? SourceRevisionId,
    string? SourceSha256,
    string? ApprovalId,
    string? StagedChangeId,
    string? CommandRunId,
    int ExecutionCount,
    string OutcomeSummary,
    string? ResultSha256,
    int? ExitCode,
    string? ErrorCode,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record WorkHistoryEvent(
    string Id,
    string TaskId,
    string? StepId,
    string? OperationId,
    string EventKind,
    string Status,
    string Summary,
    string? DetailsJson,
    long CreatedUtc);

public sealed record WorkGrantRecord(
    string Id,
    string ProjectId,
    string? TaskId,
    string? StepId,
    string? OperationId,
    WorkGrantScopeKind ScopeKind,
    WorkCapability Capability,
    string ResolvedScopePath,
    WorkGrantDecision Decision,
    string Reason,
    bool Consumed,
    bool Revoked,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record WorkGrantCheckResult(
    bool Allowed,
    WorkGrantRecord? Grant,
    string ResolvedTargetPath);

public sealed record WorkStagedChange(
    string Id,
    string ProjectId,
    string? TaskId,
    string? StepId,
    string OperationId,
    string TargetPath,
    string RelativePath,
    string StagingFilePath,
    string? UndoBackupPath,
    bool SourceExists,
    string? SourceSha256,
    long SourceByteLength,
    string? SourceRevisionId,
    int? SourceRevisionNumber,
    string ProposedSha256,
    long ProposedByteLength,
    string DiffText,
    WorkStagedChangeStatus Status,
    string? CommittedSha256,
    string? CommittedAssetId,
    string? CommittedRevisionId,
    int? CommittedRevisionNumber,
    string? GrantId,
    string? DenialReason,
    int ExecutionCount,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record WorkDiffInspection(
    WorkStagedChange StagedChange,
    bool LiveMatchesSource,
    bool LiveExists,
    string? LiveSha256);

public sealed record WorkCommitResult(
    string StagedChangeId,
    string Status,
    string TargetPath,
    string RelativePath,
    string? SourceSha256,
    string CommittedSha256,
    string AssetId,
    string RevisionId,
    int RevisionNumber,
    int ExecutionCount,
    string GrantId);

public sealed record WorkDenyResult(
    string StagedChangeId,
    string Status,
    string? StepId,
    string? Reason);

public sealed record WorkUndoResult(
    string StagedChangeId,
    string Status,
    string TargetPath,
    string RelativePath,
    bool RestoredExists,
    string? RestoredSha256,
    int RevisionNumber);

public sealed record WorkReadResult(
    string Path,
    string RelativePath,
    string Mode,
    string? Content,
    IReadOnlyList<ExplorerEntry> Entries,
    long ByteLength,
    string? Sha256,
    bool Truncated,
    string? SourceRevisionId,
    string OperationId,
    string? StepId,
    string GrantId);

public sealed record WorkSearchHit(
    string ProjectId,
    string RelativePath,
    string FullPath,
    string? AssetId,
    string Title,
    string Snippet,
    double Rank,
    string? Sha256);

public sealed record WorkSearchResult(
    string Query,
    string ResolvedPathPrefix,
    IReadOnlyList<WorkSearchHit> Hits,
    string OperationId,
    string? StepId,
    string GrantId);

public sealed record WorkCommandRun(
    string CommandRunId,
    string ProjectId,
    string? TaskId,
    string? StepId,
    string OperationId,
    string Executable,
    IReadOnlyList<string> Arguments,
    string CommandDisplay,
    string WorkingDirectory,
    string ExpectedEffects,
    int TimeoutMs,
    int MaxOutputBytes,
    WorkCommandStatus Status,
    string? GrantId,
    int? Pid,
    int? ExitCode,
    string Stdout,
    string Stderr,
    bool OutputTruncated,
    bool TimedOut,
    bool Cancelled,
    long DurationMs,
    int ExecutionCount,
    string? ErrorCode,
    long CreatedUtc,
    long? StartedUtc,
    long? CompletedUtc)
{
    public string Id => CommandRunId;
}

public sealed record WorkCommandStartResult(
    string CommandRunId,
    int Pid,
    string Status,
    WorkCommandRun CommandRun);

public sealed record WorkCommandStatusResult(
    WorkCommandRun CommandRun,
    bool IsRunning);

public sealed record WorkCommandCancelResult(
    WorkCommandRun CommandRun,
    bool StoppedProcess);

public sealed record WorkApprovalRecord(
    string Id,
    string ProjectId,
    string TaskId,
    string? StepId,
    string? OperationId,
    WorkApprovalSource Source,
    string RequestIdKey,
    CodexApprovalKind Kind,
    string? ProviderThreadId,
    string? ProviderTurnId,
    string? ProviderItemId,
    string? Command,
    string? WorkingDirectory,
    string? GrantRoot,
    string? Reason,
    WorkApprovalStatus Status,
    CodexApprovalDecision? Decision,
    long CreatedUtc,
    long? ResolvedUtc);

public sealed record WorkTask(
    string Id,
    string ProjectId,
    string? ThreadId,
    string Title,
    WorkTaskStatus Status,
    long CreatedUtc,
    long UpdatedUtc,
    IReadOnlyList<WorkStep> Steps,
    IReadOnlyList<WorkHistoryEvent> History,
    IReadOnlyList<WorkApprovalRecord> Approvals,
    IReadOnlyList<WorkStagedChange> StagedChanges,
    IReadOnlyList<WorkCommandRun> CommandRuns);

public sealed record WorkCancelResult(
    WorkTask Task,
    IReadOnlyList<string> CancelledStepIds,
    bool StoppedProcess);

public sealed record WorkReconciliationReport(
    string TaskId,
    IReadOnlyList<string> AlreadyCompletedStepIds,
    IReadOnlyList<string> ReconciledFromDiskStepIds,
    IReadOnlyList<string> PendingRetryStepIds,
    WorkTask Task);

public sealed record WorkResumeResult(
    WorkReconciliationReport Reconciliation,
    IReadOnlyList<string> ExecutedStepIds,
    IReadOnlyList<string> SkippedStepIds,
    string? HaltedStepId,
    WorkTask Task);

public sealed record CodexWorkTurnResult(
    string AssistantText,
    IReadOnlyList<WorkApprovalRecord> Approvals,
    WorkTask Task,
    TokenUsage? Usage = null);

public sealed record ThreadModeState(
    string ThreadId,
    string? ProjectId,
    WorkSurfaceMode ActiveMode,
    string Draft,
    int SelectionStart,
    int SelectionEnd,
    int CaretIndex,
    double ChatScrollOffsetY,
    double WorkScrollOffsetY,
    string? SelectedTaskId,
    string? SelectedStepId,
    IReadOnlyList<string> SelectedAssetIds,
    string? SelectedExplorerRelativePath,
    long UpdatedUtc);

public sealed record ThreadModeStateUpdate(
    string ThreadId,
    WorkSurfaceMode? ActiveMode = null,
    string? ProjectId = null,
    string? Draft = null,
    int? SelectionStart = null,
    int? SelectionEnd = null,
    int? CaretIndex = null,
    double? ChatScrollOffsetY = null,
    double? WorkScrollOffsetY = null,
    string? SelectedTaskId = null,
    bool ClearSelectedTaskId = false,
    string? SelectedStepId = null,
    bool ClearSelectedStepId = false,
    IReadOnlyList<string>? SelectedAssetIds = null,
    string? SelectedExplorerRelativePath = null,
    bool ClearSelectedExplorerRelativePath = false);

public static class WorkFormatters
{
    public static string FormatTaskStatus(WorkTaskStatus status) => status switch
    {
        WorkTaskStatus.Pending => "pending",
        WorkTaskStatus.Running => "running",
        WorkTaskStatus.AwaitingApproval => "awaiting_approval",
        WorkTaskStatus.Paused => "paused",
        WorkTaskStatus.Completed => "completed",
        WorkTaskStatus.Cancelled => "cancelled",
        WorkTaskStatus.Interrupted => "interrupted",
        WorkTaskStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static WorkTaskStatus ParseTaskStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
            throw new WorkspaceValidationException("invalid_argument", "Task status is required.");

        return WorkspaceFormatters.NormalizeToken(status) switch
        {
            "pending" => WorkTaskStatus.Pending,
            "running" => WorkTaskStatus.Running,
            "awaitingapproval" => WorkTaskStatus.AwaitingApproval,
            "paused" => WorkTaskStatus.Paused,
            "completed" => WorkTaskStatus.Completed,
            "cancelled" or "canceled" => WorkTaskStatus.Cancelled,
            "interrupted" => WorkTaskStatus.Interrupted,
            "failed" => WorkTaskStatus.Failed,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported task status '{status}'.")
        };
    }

    public static string FormatStepKind(WorkStepKind kind) => kind switch
    {
        WorkStepKind.Read => "read",
        WorkStepKind.Search => "search",
        WorkStepKind.Write => "write",
        WorkStepKind.Command => "command",
        WorkStepKind.Note => "note",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static WorkStepKind ParseStepKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return WorkStepKind.Note;

        return WorkspaceFormatters.NormalizeToken(kind) switch
        {
            "read" or "list" => WorkStepKind.Read,
            "search" => WorkStepKind.Search,
            "write" or "edit" or "stage" => WorkStepKind.Write,
            "command" or "exec" or "run" => WorkStepKind.Command,
            "note" or "plan" => WorkStepKind.Note,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported step kind '{kind}'.")
        };
    }

    public static string FormatStepStatus(WorkStepStatus status) => status switch
    {
        WorkStepStatus.Pending => "pending",
        WorkStepStatus.AwaitingApproval => "awaiting_approval",
        WorkStepStatus.Running => "running",
        WorkStepStatus.Committing => "committing",
        WorkStepStatus.Completed => "completed",
        WorkStepStatus.Denied => "denied",
        WorkStepStatus.Cancelled => "cancelled",
        WorkStepStatus.Interrupted => "interrupted",
        WorkStepStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static WorkStepStatus ParseStepStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
            throw new WorkspaceValidationException("invalid_argument", "Step status is required.");

        return WorkspaceFormatters.NormalizeToken(status) switch
        {
            "pending" => WorkStepStatus.Pending,
            "awaitingapproval" => WorkStepStatus.AwaitingApproval,
            "running" => WorkStepStatus.Running,
            "committing" => WorkStepStatus.Committing,
            "completed" => WorkStepStatus.Completed,
            "denied" => WorkStepStatus.Denied,
            "cancelled" or "canceled" => WorkStepStatus.Cancelled,
            "interrupted" => WorkStepStatus.Interrupted,
            "failed" => WorkStepStatus.Failed,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported step status '{status}'.")
        };
    }

    public static string FormatCapability(WorkCapability capability) => capability switch
    {
        WorkCapability.Read => "read",
        WorkCapability.Search => "search",
        WorkCapability.Write => "write",
        WorkCapability.Command => "command",
        _ => throw new ArgumentOutOfRangeException(nameof(capability))
    };

    public static WorkCapability ParseCapability(string capability)
    {
        if (string.IsNullOrWhiteSpace(capability))
            throw new WorkspaceValidationException("invalid_argument", "Grant capability is required.");

        return WorkspaceFormatters.NormalizeToken(capability) switch
        {
            "read" => WorkCapability.Read,
            "search" => WorkCapability.Search,
            "write" => WorkCapability.Write,
            "command" => WorkCapability.Command,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported capability '{capability}'.")
        };
    }

    public static string FormatGrantScopeKind(WorkGrantScopeKind scopeKind) => scopeKind switch
    {
        WorkGrantScopeKind.Once => "once",
        WorkGrantScopeKind.ProjectScope => "project_scope",
        WorkGrantScopeKind.Task => "task",
        _ => throw new ArgumentOutOfRangeException(nameof(scopeKind))
    };

    public static WorkGrantScopeKind ParseGrantScopeKind(string scopeKind)
    {
        if (string.IsNullOrWhiteSpace(scopeKind))
            throw new WorkspaceValidationException("invalid_argument", "Grant scope kind is required.");

        return WorkspaceFormatters.NormalizeToken(scopeKind) switch
        {
            "once" or "oneoperation" or "single" => WorkGrantScopeKind.Once,
            "projectscope" or "project" or "scoped" => WorkGrantScopeKind.ProjectScope,
            "task" or "allowtask" or "taskscope" => WorkGrantScopeKind.Task,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported grant scope kind '{scopeKind}'.")
        };
    }

    public static WorkGrantScopeKind? TryInferScopeKindFromDecision(string? rawDecision)
    {
        if (string.IsNullOrWhiteSpace(rawDecision))
            return null;

        return WorkspaceFormatters.NormalizeToken(rawDecision) switch
        {
            "allowonce" => WorkGrantScopeKind.Once,
            "allowprojectscope" or "allowproject" => WorkGrantScopeKind.ProjectScope,
            "allowtask" or "task" => WorkGrantScopeKind.Task,
            _ => null
        };
    }

    public static string FormatGrantDecision(WorkGrantDecision decision) => decision switch
    {
        WorkGrantDecision.Allow => "allow",
        WorkGrantDecision.Deny => "deny",
        _ => throw new ArgumentOutOfRangeException(nameof(decision))
    };

    public static WorkGrantDecision ParseGrantDecision(string decision)
    {
        if (string.IsNullOrWhiteSpace(decision))
            throw new WorkspaceValidationException("invalid_argument", "Grant decision is required.");

        return WorkspaceFormatters.NormalizeToken(decision) switch
        {
            "allow" or "allowonce" or "allowtask" or "allowprojectscope" or "allowproject" or "accept" or "approve" => WorkGrantDecision.Allow,
            "deny" or "decline" or "reject" => WorkGrantDecision.Deny,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported grant decision '{decision}'.")
        };
    }

    public static string FormatStagedChangeStatus(WorkStagedChangeStatus status) => status switch
    {
        WorkStagedChangeStatus.Staged => "staged",
        WorkStagedChangeStatus.Committing => "committing",
        WorkStagedChangeStatus.Committed => "committed",
        WorkStagedChangeStatus.Denied => "denied",
        WorkStagedChangeStatus.Undone => "undone",
        WorkStagedChangeStatus.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static WorkStagedChangeStatus ParseStagedChangeStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
            throw new WorkspaceValidationException("invalid_argument", "Staged change status is required.");

        return WorkspaceFormatters.NormalizeToken(status) switch
        {
            "staged" => WorkStagedChangeStatus.Staged,
            "committing" => WorkStagedChangeStatus.Committing,
            "committed" => WorkStagedChangeStatus.Committed,
            "denied" => WorkStagedChangeStatus.Denied,
            "undone" => WorkStagedChangeStatus.Undone,
            "cancelled" or "canceled" => WorkStagedChangeStatus.Cancelled,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported staged change status '{status}'.")
        };
    }

    public static string FormatCommandStatus(WorkCommandStatus status) => status switch
    {
        WorkCommandStatus.Previewed => "previewed",
        WorkCommandStatus.Running => "running",
        WorkCommandStatus.Completed => "completed",
        WorkCommandStatus.Failed => "failed",
        WorkCommandStatus.TimedOut => "timed_out",
        WorkCommandStatus.Cancelled => "cancelled",
        WorkCommandStatus.Denied => "denied",
        WorkCommandStatus.Interrupted => "interrupted",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static WorkCommandStatus ParseCommandStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
            throw new WorkspaceValidationException("invalid_argument", "Command status is required.");

        return WorkspaceFormatters.NormalizeToken(status) switch
        {
            "previewed" => WorkCommandStatus.Previewed,
            "running" => WorkCommandStatus.Running,
            "completed" => WorkCommandStatus.Completed,
            "failed" => WorkCommandStatus.Failed,
            "timedout" => WorkCommandStatus.TimedOut,
            "cancelled" or "canceled" => WorkCommandStatus.Cancelled,
            "denied" => WorkCommandStatus.Denied,
            "interrupted" => WorkCommandStatus.Interrupted,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported command status '{status}'.")
        };
    }

    public static string FormatApprovalSource(WorkApprovalSource source) => source switch
    {
        WorkApprovalSource.CodexNative => "codex_native",
        WorkApprovalSource.ProviderTool => "provider_tool",
        WorkApprovalSource.LocalWork => "local_work",
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    public static WorkApprovalSource ParseApprovalSource(string source)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new WorkspaceValidationException("invalid_argument", "Approval source is required.");

        return WorkspaceFormatters.NormalizeToken(source) switch
        {
            "codexnative" or "codex" => WorkApprovalSource.CodexNative,
            "providertool" or "provider" => WorkApprovalSource.ProviderTool,
            "localwork" or "local" => WorkApprovalSource.LocalWork,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported approval source '{source}'.")
        };
    }

    public static string FormatApprovalKind(CodexApprovalKind kind) => kind switch
    {
        CodexApprovalKind.CommandExecution => "command_execution",
        CodexApprovalKind.FileChange => "file_change",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static CodexApprovalKind ParseApprovalKind(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            throw new WorkspaceValidationException("invalid_argument", "Approval kind is required.");

        return WorkspaceFormatters.NormalizeToken(kind) switch
        {
            "commandexecution" or "command" => CodexApprovalKind.CommandExecution,
            "filechange" or "file" => CodexApprovalKind.FileChange,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported approval kind '{kind}'.")
        };
    }

    public static string FormatApprovalStatus(WorkApprovalStatus status) => status switch
    {
        WorkApprovalStatus.Pending => "pending",
        WorkApprovalStatus.Resolved => "resolved",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static WorkApprovalStatus ParseApprovalStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
            throw new WorkspaceValidationException("invalid_argument", "Approval status is required.");

        return WorkspaceFormatters.NormalizeToken(status) switch
        {
            "pending" => WorkApprovalStatus.Pending,
            "resolved" or "decided" => WorkApprovalStatus.Resolved,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported approval status '{status}'.")
        };
    }

    public static string FormatCodexApprovalDecision(CodexApprovalDecision decision) => decision switch
    {
        CodexApprovalDecision.Accept => "accept",
        CodexApprovalDecision.AcceptForSession => "accept_for_session",
        CodexApprovalDecision.Decline => "decline",
        CodexApprovalDecision.Cancel => "cancel",
        _ => throw new ArgumentOutOfRangeException(nameof(decision))
    };

    public static CodexApprovalDecision ParseCodexApprovalDecision(string decision)
    {
        if (string.IsNullOrWhiteSpace(decision))
            throw new WorkspaceValidationException("invalid_argument", "Approval decision is required.");

        return WorkspaceFormatters.NormalizeToken(decision) switch
        {
            "accept" or "approve" or "approved" => CodexApprovalDecision.Accept,
            "acceptforsession" or "acceptsession" or "approvedforsession" => CodexApprovalDecision.AcceptForSession,
            "decline" or "deny" or "denied" => CodexApprovalDecision.Decline,
            "cancel" or "abort" => CodexApprovalDecision.Cancel,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported approval decision '{decision}'.")
        };
    }

    public static string FormatSurfaceMode(WorkSurfaceMode mode) => mode switch
    {
        WorkSurfaceMode.Chat => "chat",
        WorkSurfaceMode.Work => "work",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static WorkSurfaceMode ParseSurfaceMode(string mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            throw new WorkspaceValidationException("invalid_argument", "Surface mode is required.");

        return WorkspaceFormatters.NormalizeToken(mode) switch
        {
            "chat" => WorkSurfaceMode.Chat,
            "work" => WorkSurfaceMode.Work,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported surface mode '{mode}'.")
        };
    }

    public static string FormatExecutionPolicy(WorkExecutionPolicy policy) =>
        WorkAgentFormatters.FormatExecutionPolicy(policy);

    public static WorkExecutionPolicy ParseExecutionPolicy(string policy) =>
        WorkAgentFormatters.ParseExecutionPolicy(policy);

    public static string FormatActivityKind(WorkActivityKind kind) =>
        WorkAgentFormatters.FormatActivityKind(kind);

    public static WorkActivityKind ParseActivityKind(string kind) =>
        WorkAgentFormatters.ParseActivityKind(kind);

    public static string FormatAgentRunStatus(WorkAgentRunStatus status) =>
        WorkAgentFormatters.FormatAgentRunStatus(status);

    public static WorkAgentRunStatus ParseAgentRunStatus(string status) =>
        WorkAgentFormatters.ParseAgentRunStatus(status);

    public static string FormatDiffPresentationKind(WorkDiffPresentationKind kind) =>
        WorkAgentFormatters.FormatDiffPresentationKind(kind);

    public static WorkDiffPresentationKind ParseDiffPresentationKind(string kind) =>
        WorkAgentFormatters.ParseDiffPresentationKind(kind);

    public static string FormatDiffLayoutKind(WorkDiffLayoutKind layout) =>
        WorkAgentFormatters.FormatDiffLayoutKind(layout);

    public static WorkDiffLayoutKind ParseDiffLayoutKind(string? layout) =>
        WorkAgentFormatters.ParseDiffLayoutKind(layout);

    public static string FormatDiffLineKind(WorkDiffLineKind kind) =>
        WorkAgentFormatters.FormatDiffLineKind(kind);

    public static WorkDiffLineKind ParseDiffLineKind(string kind) =>
        WorkAgentFormatters.ParseDiffLineKind(kind);
}
