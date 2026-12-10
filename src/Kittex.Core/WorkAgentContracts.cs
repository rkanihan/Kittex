namespace Kittex.Core;

public enum WorkExecutionPolicy
{
    PlanFirst,
    AskBeforeEditsAndCommands,
    AutoWithinProjectScope
}

public enum WorkActivityKind
{
    UserPrompt,
    Thinking,
    PlanUpdated,
    Read,
    Search,
    Edit,
    Command,
    Subagent,
    Approval,
    AssistantMessage,
    Notice
}

public enum WorkAgentRunStatus
{
    Running,
    WaitingApproval,
    Completed,
    Stopped,
    Interrupted,
    Failed
}

public enum WorkDiffPresentationKind
{
    Coding,
    Document,
    Binary
}

public enum WorkDiffLayoutKind
{
    Unified,
    SideBySide
}

public enum WorkDiffLineKind
{
    Unchanged,
    Added,
    Removed,
    Modified
}

public enum WorkModelEventKind
{
    ThinkingDelta,
    TextDelta,
    ToolCall,
    Usage,
    Completed,
    Error
}

public sealed record WorkAgentRunRecord(
    string Id,
    string ProjectId,
    string? TaskId,
    string? ThreadId,
    string? ParentAgentRunId,
    string RoleName,
    string Objective,
    string Provider,
    string ConnectionId,
    string Model,
    WorkExecutionPolicy Policy,
    WorkAgentRunStatus Status,
    string ReasoningTrace,
    string ToolOutputSummary,
    int InputTokens,
    int OutputTokens,
    int TotalTokens,
    string? ErrorCode,
    long StartedUtc,
    long? CompletedUtc,
    long UpdatedUtc);

public sealed record WorkActivityItemRecord(
    string Id,
    string ProjectId,
    string? TaskId,
    string? ThreadId,
    string? TurnId,
    string? AgentRunId,
    int SequenceOrder,
    WorkActivityKind Kind,
    string Title,
    string Summary,
    string BodyText,
    string? TargetPath,
    int LinesAdded,
    int LinesRemoved,
    string Status,
    bool IsCollapsedByDefault,
    string? StagedChangeId,
    string? CommandRunId,
    string? ApprovalId,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record WorkUiPanelState(
    string ScopeKey,
    double DockWidth,
    string ActiveTab,
    bool IsDockOpen,
    long UpdatedUtc);

public sealed record WorkRevisionBlobRecord(
    string Sha256,
    long ByteLength,
    bool IsUtf8Text,
    string StorageRelPath,
    long CreatedUtc);

public sealed record WorkRevisionSnapshotInfo(
    int RevisionNumber,
    string Sha256,
    long ByteLength,
    bool HasSnapshot,
    long CreatedUtc = 0);

public sealed record WorkSideBySideRow(
    int? LeftLineNumber,
    string LeftText,
    int? RightLineNumber,
    string RightText,
    WorkDiffLineKind Kind);

public sealed record WorkRevisionDiffResult(
    string RelativePath,
    WorkDiffPresentationKind PresentationKind,
    WorkDiffLayoutKind Layout,
    string LeftLabel,
    string RightLabel,
    int? LeftRevisionNumber,
    int? RightRevisionNumber,
    string LeftSha256,
    string RightSha256,
    int LinesAdded,
    int LinesRemoved,
    string UnifiedDiffText,
    IReadOnlyList<WorkSideBySideRow> SideBySideRows,
    string DocumentReadableDiffText,
    IReadOnlyList<WorkRevisionSnapshotInfo> Revisions,
    bool LeftExists = true,
    bool RightExists = true,
    int ParagraphsChanged = 0,
    int WordsAdded = 0,
    int WordsRemoved = 0);

public sealed record WorkChangedFileItem(
    string ChangeId,
    string RelativePath,
    string Status,
    string ChangeKind,
    int LinesAdded,
    int LinesRemoved,
    int? SourceRevisionNumber,
    int? CommittedRevisionNumber,
    string? SourceSha256 = null,
    string? TargetSha256 = null,
    long UpdatedUtc = 0);

public sealed record WorkChangesSummary(
    string ProjectId,
    WorkDiffPresentationKind ProjectKind,
    int TouchedFilesCount,
    int TotalLinesAdded,
    int TotalLinesRemoved,
    IReadOnlyList<WorkChangedFileItem> Changes);

public sealed record WorkChangeMutationResult(
    bool Succeeded,
    string ChangeId,
    string RelativePath,
    string Status,
    string? ErrorCode,
    string? ErrorMessage,
    int? RevisionNumber,
    WorkChangesSummary? Summary = null);

public sealed record WorkBatchChangeMutationResult(
    bool Succeeded,
    IReadOnlyList<WorkChangeMutationResult> Results,
    WorkChangesSummary Summary);

public sealed record WorkProjectTreeNode(
    string Name,
    string RelativePath,
    bool IsDirectory,
    bool WasRead,
    string ChangeState,
    int LinesAdded,
    int LinesRemoved,
    IReadOnlyList<WorkProjectTreeNode> Children,
    long ByteLength = 0);

public sealed record WorkProjectTreeResult(
    string ProjectId,
    string RootPath,
    IReadOnlyList<WorkProjectTreeNode> Nodes);

public sealed record WorkProjectFilePreview(
    string RelativePath,
    string PreviewKind,
    string TextPreview,
    long ByteLength,
    string Sha256,
    bool IsTruncated,
    string MediaType = "application/octet-stream");

public sealed record WorkCommandLiveSnapshot(
    string CommandRunId,
    string StdoutText,
    string StderrText,
    bool StdoutTruncated,
    bool StderrTruncated,
    bool OutputTruncated,
    bool IsRunning,
    int? Pid,
    int? ExitCode,
    WorkCommandStatus Status,
    string Executable = "",
    string CommandDisplay = "",
    string WorkingDirectory = "");

public sealed record WorkCommandLiveDelta(
    string CommandRunId,
    string StreamName,
    string DeltaText,
    bool Truncated);

public sealed record WorkPendingAttentionItem(
    string Id,
    string Kind,
    string Status,
    string? TargetPath,
    string? Command,
    string? Reason,
    string? TaskId = null,
    string? StepId = null,
    string? OperationId = null);

public sealed record AnthropicThinkingBlock(
    string Type,
    string? Thinking = null,
    string? Signature = null,
    string? Data = null);

public sealed record WorkConversationMessage(
    string Role,
    string Content,
    string? ReasoningText = null,
    IReadOnlyList<ChatToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null,
    bool IsError = false,
    AttachmentList Attachments = default,
    IReadOnlyList<AnthropicThinkingBlock>? ThinkingBlocks = null);

public sealed record WorkModelTurnRequest(
    ChatConnection Connection,
    string ProjectId,
    string? ProjectRootPath,
    string SystemInstructions,
    IReadOnlyList<WorkConversationMessage> Messages,
    IReadOnlyList<ChatToolDefinition> Tools,
    WorkExecutionPolicy Policy = WorkExecutionPolicy.AskBeforeEditsAndCommands,
    string? ThreadId = null,
    string? TaskId = null,
    string? AgentRunId = null);

public sealed record WorkModelStreamEvent(
    WorkModelEventKind Kind,
    string Delta = "",
    ChatToolCall? ToolCall = null,
    TokenUsage? Usage = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    AnthropicThinkingBlock? ThinkingBlock = null);

public interface IWorkModelProvider
{
    IAsyncEnumerable<WorkModelStreamEvent> StreamWorkTurnAsync(
        WorkModelTurnRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record WorkPromptRequest(
    string ProjectId,
    string? Prompt = null,
    string? ThreadId = null,
    string? TaskId = null,
    ChatConnection? Connection = null,
    string? ConnectionId = null,
    string? Model = null,
    WorkExecutionPolicy? Policy = null,
    bool ApprovePlan = false,
    bool Resume = false,
    string? InlineDecision = null,
    int MaxToolIterations = 48,
    IReadOnlyList<ChatAttachment>? Attachments = null,
    IReadOnlyList<string>? AssetIds = null,
    IReadOnlyList<string>? LibraryItemIds = null,
    string? TargetArtifactId = null,
    string? SelectionAnchor = null,
    string? SelectedText = null,
    bool WaitForLiveApproval = false,
    Func<string, bool>? ToolFilter = null);

public sealed record WorkAgentCheckpointRecord(
    string TaskId,
    string ProjectId,
    string? ThreadId,
    string? AgentRunId,
    string? TurnId,
    IReadOnlyList<WorkConversationMessage> Messages,
    IReadOnlyList<ChatToolCall> PendingToolCalls,
    int PausedToolIndex,
    int RoundIndex,
    string AccumulatedAssistantText,
    long UpdatedUtc,
    string? PausedStepId = null);

public sealed record WorkPromptRunResult(
    string ProjectId,
    string ThreadId,
    string TaskId,
    WorkTaskStatus TaskStatus,
    WorkExecutionPolicy Policy,
    string RootAgentRunId,
    string? TurnId,
    string AssistantText,
    WorkTask Task,
    IReadOnlyList<WorkActivityItemRecord> Activities,
    IReadOnlyList<WorkAgentRunRecord> Subagents,
    WorkChangesSummary ChangesSummary,
    IReadOnlyList<WorkApprovalRecord> PendingApprovals,
    TokenUsage? Usage = null,
    IReadOnlyList<ConversationArtifactCard>? ArtifactCards = null);

public sealed record WorkSubagentRequest(
    string ProjectId,
    string? TaskId = null,
    string? ThreadId = null,
    string? ParentAgentRunId = null,
    string RoleName = "Specialist",
    string Objective = "",
    ChatConnection? Connection = null,
    string? ConnectionId = null,
    string? Model = null,
    WorkExecutionPolicy? Policy = null,
    int SimulateDurationMs = 0);

public sealed record WorkLiveStreamUpdate(
    string ProjectId,
    string? TaskId,
    string? ThreadId,
    string? AgentRunId,
    string EventType,
    string? DeltaText = null,
    WorkActivityItemRecord? Activity = null,
    WorkAgentRunRecord? AgentRun = null,
    WorkTask? Task = null,
    WorkCommandLiveDelta? CommandDelta = null);

public static class WorkAgentFormatters
{
    public static string FormatExecutionPolicy(WorkExecutionPolicy policy) => policy switch
    {
        WorkExecutionPolicy.PlanFirst => "plan_first",
        WorkExecutionPolicy.AskBeforeEditsAndCommands => "ask_before_edits_and_commands",
        WorkExecutionPolicy.AutoWithinProjectScope => "auto_within_project_scope",
        _ => throw new ArgumentOutOfRangeException(nameof(policy))
    };

    public static WorkExecutionPolicy ParseExecutionPolicy(string policy)
    {
        if (string.IsNullOrWhiteSpace(policy))
            throw new WorkspaceValidationException("invalid_argument", "Work execution policy is required.");

        return WorkspaceFormatters.NormalizeToken(policy) switch
        {
            "planfirst" => WorkExecutionPolicy.PlanFirst,
            "askbeforeeditsandcommands" => WorkExecutionPolicy.AskBeforeEditsAndCommands,
            "autowithinprojectscope" => WorkExecutionPolicy.AutoWithinProjectScope,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported Work execution policy '{policy}'.")
        };
    }

    public static string FormatActivityKind(WorkActivityKind kind) => kind switch
    {
        WorkActivityKind.UserPrompt => "user_prompt",
        WorkActivityKind.Thinking => "thinking",
        WorkActivityKind.PlanUpdated => "plan_updated",
        WorkActivityKind.Read => "read",
        WorkActivityKind.Search => "search",
        WorkActivityKind.Edit => "edit",
        WorkActivityKind.Command => "command",
        WorkActivityKind.Subagent => "subagent",
        WorkActivityKind.Approval => "approval",
        WorkActivityKind.AssistantMessage => "assistant_message",
        WorkActivityKind.Notice => "notice",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static WorkActivityKind ParseActivityKind(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            throw new WorkspaceValidationException("invalid_argument", "Work activity kind is required.");

        return WorkspaceFormatters.NormalizeToken(kind) switch
        {
            "userprompt" => WorkActivityKind.UserPrompt,
            "thinking" => WorkActivityKind.Thinking,
            "planupdated" => WorkActivityKind.PlanUpdated,
            "read" => WorkActivityKind.Read,
            "search" => WorkActivityKind.Search,
            "edit" => WorkActivityKind.Edit,
            "command" => WorkActivityKind.Command,
            "subagent" => WorkActivityKind.Subagent,
            "approval" => WorkActivityKind.Approval,
            "assistantmessage" => WorkActivityKind.AssistantMessage,
            "notice" => WorkActivityKind.Notice,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported Work activity kind '{kind}'.")
        };
    }

    public static string FormatAgentRunStatus(WorkAgentRunStatus status) => status switch
    {
        WorkAgentRunStatus.Running => "running",
        WorkAgentRunStatus.WaitingApproval => "waiting_approval",
        WorkAgentRunStatus.Completed => "completed",
        WorkAgentRunStatus.Stopped => "stopped",
        WorkAgentRunStatus.Interrupted => "interrupted",
        WorkAgentRunStatus.Failed => "failed",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static WorkAgentRunStatus ParseAgentRunStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
            throw new WorkspaceValidationException("invalid_argument", "Agent run status is required.");

        return WorkspaceFormatters.NormalizeToken(status) switch
        {
            "running" => WorkAgentRunStatus.Running,
            "waitingapproval" or "awaitingapproval" => WorkAgentRunStatus.WaitingApproval,
            "completed" => WorkAgentRunStatus.Completed,
            "stopped" or "cancelled" or "canceled" => WorkAgentRunStatus.Stopped,
            "interrupted" => WorkAgentRunStatus.Interrupted,
            "failed" => WorkAgentRunStatus.Failed,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported agent run status '{status}'.")
        };
    }

    public static string FormatDiffPresentationKind(WorkDiffPresentationKind kind) => kind switch
    {
        WorkDiffPresentationKind.Coding => "coding",
        WorkDiffPresentationKind.Document => "document",
        WorkDiffPresentationKind.Binary => "binary",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static WorkDiffPresentationKind ParseDiffPresentationKind(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            throw new WorkspaceValidationException("invalid_argument", "Diff presentation kind is required.");

        return WorkspaceFormatters.NormalizeToken(kind) switch
        {
            "coding" or "code" => WorkDiffPresentationKind.Coding,
            "document" or "doc" or "prose" => WorkDiffPresentationKind.Document,
            "binary" => WorkDiffPresentationKind.Binary,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported diff presentation kind '{kind}'.")
        };
    }

    public static WorkDiffPresentationKind? ParseOptionalDiffPresentationKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return null;

        string normalized = WorkspaceFormatters.NormalizeToken(kind);
        if (normalized == "auto")
            return null;

        return ParseDiffPresentationKind(kind);
    }

    public static string FormatDiffLayoutKind(WorkDiffLayoutKind layout) => layout switch
    {
        WorkDiffLayoutKind.Unified => "unified",
        WorkDiffLayoutKind.SideBySide => "side_by_side",
        _ => throw new ArgumentOutOfRangeException(nameof(layout))
    };

    public static WorkDiffLayoutKind ParseDiffLayoutKind(string? layout)
    {
        if (string.IsNullOrWhiteSpace(layout))
            return WorkDiffLayoutKind.Unified;

        return WorkspaceFormatters.NormalizeToken(layout) switch
        {
            "unified" => WorkDiffLayoutKind.Unified,
            "sidebyside" or "split" => WorkDiffLayoutKind.SideBySide,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported diff layout '{layout}'.")
        };
    }

    public static string FormatDiffLineKind(WorkDiffLineKind kind) => kind switch
    {
        WorkDiffLineKind.Unchanged => "unchanged",
        WorkDiffLineKind.Added => "added",
        WorkDiffLineKind.Removed => "removed",
        WorkDiffLineKind.Modified => "modified",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static WorkDiffLineKind ParseDiffLineKind(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            throw new WorkspaceValidationException("invalid_argument", "Diff line kind is required.");

        return WorkspaceFormatters.NormalizeToken(kind) switch
        {
            "unchanged" => WorkDiffLineKind.Unchanged,
            "added" => WorkDiffLineKind.Added,
            "removed" => WorkDiffLineKind.Removed,
            "modified" => WorkDiffLineKind.Modified,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported diff line kind '{kind}'.")
        };
    }
}
