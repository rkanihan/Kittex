using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kittex.Core;

public sealed class ScriptedWorkAgent
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly WorkAgentRunner _runner;
    private readonly WorkspaceStore _store;
    private readonly WorkCoordinator _coordinator;

    public ScriptedWorkAgent(WorkAgentRunner runner, WorkspaceStore store, WorkCoordinator coordinator)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(coordinator);
        _runner = runner;
        _store = store;
        _coordinator = coordinator;
    }

    public async Task<(string AssistantText, TokenUsage Usage, bool PausedForApproval)> ExecuteAsync(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        ChatConnection connection,
        string effectivePrompt,
        IReadOnlyList<string> validatedMentions,
        WorkExecutionPolicy policy,
        bool approvePlan,
        bool isResume,
        string? inlineDecision,
        WorkAgentRunRecord rootAgentRun,
        string? turnId,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken,
        IReadOnlyList<ChatAttachment>? attachments = null,
        IReadOnlyList<string>? assetIds = null,
        IReadOnlyList<string>? libraryItemIds = null,
        string? targetArtifactId = null,
        string? selectionAnchor = null,
        string? selectedText = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(task);
        cancellationToken.ThrowIfCancellationRequested();

        if (_runner.ConnectorRuntime is not null &&
            ShouldRunScriptedConnectorWorkflow(project, task, effectivePrompt))
        {
            return await ExecuteConnectorWorkFlowAsync(
                project: project,
                task: task,
                threadId: threadId,
                effectivePrompt: effectivePrompt,
                policy: policy,
                approvePlan: approvePlan,
                isResume: isResume,
                inlineDecision: inlineDecision,
                rootAgentRun: rootAgentRun,
                turnId: turnId,
                onProgress: onProgress,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (ShouldRunScriptedM8AutomationWorkflow(
                project,
                task,
                threadId,
                effectivePrompt,
                attachments,
                assetIds,
                libraryItemIds,
                targetArtifactId))
        {
            return await ExecuteM8AutomationWorkFlowAsync(
                project: project,
                task: task,
                threadId: threadId,
                effectivePrompt: effectivePrompt,
                policy: policy,
                approvePlan: approvePlan,
                isResume: isResume,
                inlineDecision: inlineDecision,
                rootAgentRun: rootAgentRun,
                turnId: turnId,
                onProgress: onProgress,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(project.RootPath))
        {
            return ExecuteRootlessGeneralWorkFlow(
                project: project,
                task: task,
                threadId: threadId,
                effectivePrompt: effectivePrompt,
                policy: policy,
                rootAgentRun: rootAgentRun,
                turnId: turnId,
                onProgress: onProgress);
        }

        string canonicalRoot = ScopedFileExplorer.ValidateAndCanonicalizeRoot(project.RootPath);

        // Validate any explicit path tokens in prompt (catching path traversal, junctions, ADS, .kittex-trash)
        var targetFiles = ResolveTargetFiles(project, canonicalRoot, effectivePrompt, validatedMentions);

        // Restore persisted artifact workflow state if resuming a PlanFirst-paused artifact task
        RestoreSavedArtifactTaskContext(
            task,
            ref assetIds,
            ref libraryItemIds,
            ref targetArtifactId,
            ref selectionAnchor,
            ref selectedText,
            out bool wasSavedArtifactTask);

        if (wasSavedArtifactTask ||
            ShouldRunScriptedArtifactWorkflow(effectivePrompt, targetFiles, attachments, assetIds, libraryItemIds, targetArtifactId))
        {
            return await ExecuteArtifactWorkFlowAsync(
                project: project,
                canonicalRoot: canonicalRoot,
                task: task,
                threadId: threadId,
                connection: connection,
                effectivePrompt: effectivePrompt,
                targetFiles: targetFiles,
                policy: policy,
                approvePlan: approvePlan,
                isResume: isResume,
                inlineDecision: inlineDecision,
                rootAgentRun: rootAgentRun,
                turnId: turnId,
                attachments: attachments ?? [],
                assetIds: assetIds,
                libraryItemIds: libraryItemIds,
                targetArtifactId: targetArtifactId,
                selectionAnchor: selectionAnchor,
                selectedText: selectedText,
                onProgress: onProgress,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        string primaryTargetRel = targetFiles[0];
        bool shouldCompareRevisions = PromptRequestsRevisionDiff(effectivePrompt);

        var reasoningSb = new StringBuilder(rootAgentRun.ReasoningTrace);
        var toolSummarySb = new StringBuilder(rootAgentRun.ToolOutputSummary);

        // 1. Emit thinking trace on initial run (or append resume note on resume)
        string thinkingLine = isResume
            ? $"Resuming task '{task.Title}' under policy '{WorkAgentFormatters.FormatExecutionPolicy(policy)}' for {string.Join(", ", targetFiles)}."
            : $"Analyzing prompt objective across {project.Name}: target file(s) [{string.Join(", ", targetFiles)}], policy '{WorkAgentFormatters.FormatExecutionPolicy(policy)}'.";
        AppendLine(reasoningSb, thinkingLine);

        var thinkingActivity = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: isResume ? $"act_think_resume_{Guid.NewGuid():N}" : $"act_think_{task.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: rootAgentRun.Id,
            SequenceOrder: 0,
            Kind: WorkActivityKind.Thinking,
            Title: "Thought for 1s",
            Summary: Truncate(thinkingLine, 96),
            BodyText: reasoningSb.ToString(),
            TargetPath: primaryTargetRel,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "completed",
            IsCollapsedByDefault: true,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: null,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "thinking", Activity: thinkingActivity));

        // 2. Ensure structured plan steps exist on WorkTask (idempotent across --resume)
        task = EnsureStructuredPlanSteps(task, targetFiles, effectivePrompt);
        var planActivity = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: $"act_plan_{task.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: rootAgentRun.Id,
            SequenceOrder: 0,
            Kind: WorkActivityKind.PlanUpdated,
            Title: $"Plan updated ({task.Steps.Count} steps)",
            Summary: string.Join(" -> ", task.Steps.Select(static s => s.Title)),
            BodyText: string.Join("\n", task.Steps.Select(static s => $"{s.Ordinal}. [{WorkFormatters.FormatStepStatus(s.Status)}] {s.Title}")),
            TargetPath: primaryTargetRel,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "completed",
            IsCollapsedByDefault: true,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: null,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "plan_updated", Activity: planActivity, Task: task));

        // 3. Execute Read step(s) if not already completed
        foreach (var readStep in task.Steps.Where(static s => s.Kind == WorkStepKind.Read))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (readStep.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
                continue;

            string readTarget = string.IsNullOrWhiteSpace(readStep.TargetPath) ? primaryTargetRel : readStep.TargetPath!;
            string readGrantId = _runner.EnsureInScopeExplorationGrant(project.Id, WorkCapability.Read, readTarget, task.Id, readStep.Id);

            // Always list root directory as part of exploration
            _ = _coordinator.FileTools.ReadProjectPath(
                projectId: project.Id,
                path: ".",
                mode: "list",
                taskId: task.Id,
                stepId: null);

            string targetFull = Path.Combine(canonicalRoot, readTarget.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(targetFull))
            {
                var readRes = _coordinator.FileTools.ReadProjectPath(
                    projectId: project.Id,
                    path: readTarget,
                    mode: "file",
                    taskId: task.Id,
                    stepId: readStep.Id,
                    explicitGrantId: readGrantId);

                AppendLine(toolSummarySb, $"[read] {readRes.RelativePath} ({readRes.ByteLength} bytes)");
                var readAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_read_{readStep.Id}",
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRun.Id,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Read,
                    Title: $"Read {readRes.RelativePath}",
                    Summary: $"{readRes.ByteLength} bytes",
                    BodyText: Truncate(readRes.Content ?? "", 1024),
                    TargetPath: readRes.RelativePath,
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: "completed",
                    IsCollapsedByDefault: true,
                    StagedChangeId: null,
                    CommandRunId: null,
                    ApprovalId: null,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "read", Activity: readAct));
            }
            else
            {
                var listRes = _coordinator.FileTools.ReadProjectPath(
                    projectId: project.Id,
                    path: ".",
                    mode: "list",
                    taskId: task.Id,
                    stepId: readStep.Id,
                    explicitGrantId: readGrantId);

                AppendLine(toolSummarySb, $"[read-list] . ({listRes.Entries.Count} entries; {readTarget} will be created)");
                var readAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_read_{readStep.Id}",
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRun.Id,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Read,
                    Title: $"Listed workspace root (preparing {readTarget})",
                    Summary: $"{listRes.Entries.Count} workspace entries",
                    BodyText: string.Join("\n", listRes.Entries.Select(static e => e.RelativePath)),
                    TargetPath: ".",
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: "completed",
                    IsCollapsedByDefault: true,
                    StagedChangeId: null,
                    CommandRunId: null,
                    ApprovalId: null,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "read", Activity: readAct));
            }
        }

        // 4. Execute Search step if not already completed
        task = _store.RequireWorkTask(task.Id);
        foreach (var searchStep in task.Steps.Where(static s => s.Kind == WorkStepKind.Search))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (searchStep.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
                continue;

            string query = ExtractSearchKeyword(effectivePrompt, primaryTargetRel);
            string searchGrantId = _runner.EnsureInScopeExplorationGrant(project.Id, WorkCapability.Search, ".", task.Id, searchStep.Id);
            var searchRes = await _coordinator.FileTools.SearchProjectAsync(
                projectId: project.Id,
                query: query,
                pathPrefix: ".",
                taskId: task.Id,
                stepId: searchStep.Id,
                explicitGrantId: searchGrantId,
                limit: 20,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            AppendLine(toolSummarySb, $"[search] '{query}' -> {searchRes.Hits.Count} hit(s)");
            var searchAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_search_{searchStep.Id}",
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootAgentRun.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Search,
                Title: $"Searched '{query}'",
                Summary: $"{searchRes.Hits.Count} match(es)",
                BodyText: searchRes.Hits.Count == 0
                    ? $"No existing occurrences of '{query}'."
                    : string.Join("\n", searchRes.Hits.Select(static h => $"{h.RelativePath}: {h.Snippet}")),
                TargetPath: ".",
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "completed",
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "search", Activity: searchAct));
        }

        // 5. Delegate child exploration/analysis subagent if none delegated for this task yet
        var existingSubagents = _store.ListWorkAgentRuns(project.Id, task.Id)
            .Where(r => string.Equals(r.ParentAgentRunId, rootAgentRun.Id, StringComparison.Ordinal))
            .ToList();
        if (existingSubagents.Count == 0)
        {
            var childRun = await _runner.DelegateSubagentAsync(
                new WorkSubagentRequest(
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    ParentAgentRunId: rootAgentRun.Id,
                    RoleName: "Workspace Analyst",
                    Objective: $"Inspect {primaryTargetRel} structure and verify edit readiness for: {Truncate(effectivePrompt, 120)}",
                    Connection: connection,
                    ConnectionId: connection.Id,
                    Model: connection.Model,
                    Policy: policy,
                    SimulateDurationMs: 0),
                cancellationToken).ConfigureAwait(false);

            AppendLine(toolSummarySb, $"[subagent] {childRun.RoleName} ({childRun.Id}) completed ({childRun.TotalTokens} tokens)");
        }

        // 6. PlanFirst gate BEFORE any file edits or commands
        if (policy == WorkExecutionPolicy.PlanFirst && !_runner.IsPlanApprovedForTask(task.Id, approvePlan, inlineDecision))
        {
            task = _store.RequireWorkTask(task.Id);
            var firstMutatingStep = task.Steps.FirstOrDefault(static s =>
                s.Kind is WorkStepKind.Write or WorkStepKind.Command &&
                s.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled));

            if (inlineDecision is not null &&
                WorkAgentRunner.ParseCliApprovalDecision(inlineDecision).Decision == CodexApprovalDecision.Decline)
            {
                var deniedPlanApproval = _runner.CreateOrGetPendingPlanApproval(project, task, firstMutatingStep?.Id, threadId, turnId, rootAgentRun.Id, onProgress);
                _ = _runner.ResolveApprovalWithGrant(project.Id, deniedPlanApproval.Id, "deny");
                string deniedText = $"Plan for '{task.Title}' was denied before applying file edits or running commands.";
                return (deniedText, BuildUsage(effectivePrompt, deniedText, reasoningSb.ToString()), false);
            }

            var planApproval = _runner.CreateOrGetPendingPlanApproval(project, task, firstMutatingStep?.Id, threadId, turnId, rootAgentRun.Id, onProgress);
            if (firstMutatingStep is not null)
                _store.MarkStepAndTaskAwaitingApproval(task.Id, firstMutatingStep.Id, "Plan ready; awaiting approval before edits and commands.");
            else
                _ = _store.SetWorkTaskStatus(task.Id, WorkTaskStatus.AwaitingApproval, "awaiting_approval", "Plan ready; awaiting approval.");

            string pauseMsg = $"Prepared plan for '{task.Title}' ({task.Steps.Count} steps) and explored {primaryTargetRel}. Approve the plan (approval {planApproval.Id}) to apply edits and run verification.";
            return (pauseMsg, BuildUsage(effectivePrompt, pauseMsg, reasoningSb.ToString()), true);
        }

        // 7. Execute Write step(s) with genuine staged/committed changes, +/− line stats, and revision snapshots
        task = _store.RequireWorkTask(task.Id);
        var editedPaths = new List<string>();
        foreach (var writeStep in task.Steps.Where(static s => s.Kind == WorkStepKind.Write))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (writeStep.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
            {
                if (writeStep.Status == WorkStepStatus.Completed && !string.IsNullOrWhiteSpace(writeStep.TargetPath))
                    editedPaths.Add(writeStep.TargetPath!);
                continue;
            }

            string relTarget = string.IsNullOrWhiteSpace(writeStep.TargetPath) ? primaryTargetRel : writeStep.TargetPath!;

            // Check explicit narrower Deny grant before staging/committing
            var preWriteCheck = _coordinator.FileTools.CheckGrant(
                projectId: project.Id,
                capability: WorkCapability.Write,
                targetPath: relTarget,
                operationId: writeStep.OperationId,
                taskId: task.Id,
                stepId: writeStep.Id);
            if (preWriteCheck.Grant?.Decision == WorkGrantDecision.Deny)
            {
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Write permission is explicitly denied for '{relTarget}'.");
            }

            // Reuse existing staged change on resume if already staged for this step; otherwise stage now
            WorkStagedChange? staged = null;
            if (!string.IsNullOrWhiteSpace(writeStep.StagedChangeId))
            {
                var existingSc = _store.GetWorkStagedChange(writeStep.StagedChangeId);
                if (existingSc is { Status: WorkStagedChangeStatus.Staged })
                    staged = existingSc;
            }

            if (staged is null)
            {
                string proposedContent = BuildProposedFileContent(canonicalRoot, relTarget, effectivePrompt, writeStep.Ordinal);
                staged = _coordinator.FileTools.StageFileChange(
                    projectId: project.Id,
                    path: relTarget,
                    content: proposedContent,
                    taskId: task.Id,
                    stepId: writeStep.Id,
                    operationId: writeStep.OperationId);
            }

            var gateOutcome = _runner.EvaluateMutationApprovalGate(
                project: project,
                task: task,
                step: writeStep,
                capability: WorkCapability.Write,
                targetRelPath: staged.RelativePath,
                operationId: staged.OperationId,
                policy: policy,
                approvePlan: approvePlan,
                inlineDecision: inlineDecision,
                stagedChange: staged,
                commandPreview: null,
                threadId: threadId,
                turnId: turnId,
                agentRunId: rootAgentRun.Id,
                onProgress: onProgress);

            if (gateOutcome.IsPaused)
            {
                string pauseEditMsg = $"Staged edit for '{staged.RelativePath}' and paused awaiting write approval ({gateOutcome.PendingApproval?.Id}).";
                return (pauseEditMsg, BuildUsage(effectivePrompt, pauseEditMsg, reasoningSb.ToString()), true);
            }

            if (gateOutcome.IsDenied)
            {
                AppendLine(toolSummarySb, $"[edit-denied] {staged.RelativePath}");
                var deniedEditAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_edit_{writeStep.Id}",
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRun.Id,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Edit,
                    Title: $"Edit denied: {staged.RelativePath}",
                    Summary: "Denied by approval decision",
                    BodyText: staged.DiffText,
                    TargetPath: staged.RelativePath,
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: "denied",
                    IsCollapsedByDefault: true,
                    StagedChangeId: staged.Id,
                    CommandRunId: null,
                    ApprovalId: gateOutcome.PendingApproval?.Id,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "edit", Activity: deniedEditAct));
                continue;
            }

            var commitRes = _coordinator.FileTools.CommitStagedChange(staged.Id, gateOutcome.GrantId);
            editedPaths.Add(staged.RelativePath);

            var changesAfterCommit = _coordinator.FileTools.GetProjectChangesSummary(project.Id, task.Id);
            var changeItem = changesAfterCommit.Changes.FirstOrDefault(c => string.Equals(c.ChangeId, staged.Id, StringComparison.Ordinal));
            int added = changeItem?.LinesAdded ?? 0;
            int removed = changeItem?.LinesRemoved ?? 0;

            AppendLine(toolSummarySb, $"[edit] {staged.RelativePath} (+{added} -{removed}, rev v{commitRes.RevisionNumber})");
            var editAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_edit_{writeStep.Id}",
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootAgentRun.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Edit,
                Title: $"Edited {staged.RelativePath}",
                Summary: $"+{added} −{removed} (rev v{commitRes.RevisionNumber})",
                BodyText: staged.DiffText,
                TargetPath: staged.RelativePath,
                LinesAdded: added,
                LinesRemoved: removed,
                Status: "completed",
                IsCollapsedByDefault: true,
                StagedChangeId: staged.Id,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "edit", Activity: editAct));
        }

        // If the prompt explicitly asked to create multiple revisions or compare revisions on a brand-new/single-edit file,
        // and only 1 edit occurred on a newly created file (which starts at rev 1), apply a second refinement commit so rev:1 vs rev:2 exists!
        if (shouldCompareRevisions && editedPaths.Count > 0)
        {
            string diffTarget = editedPaths[0];
            var preDiffCheck = _coordinator.FileTools.CompareFileRevisions(project.Id, diffTarget, "baseline", "disk");
            if (preDiffCheck.Revisions.Count < 2 &&
                (policy == WorkExecutionPolicy.AutoWithinProjectScope || _runner.IsPlanApprovedForTask(task.Id, approvePlan, inlineDecision)))
            {
                var (extraStep, _) = _store.AddWorkStep(task.Id, new WorkStepDraft(
                    Title: $"Refine {diffTarget} for revision comparison",
                    Kind: WorkStepKind.Write,
                    TargetPath: diffTarget,
                    Description: "Record second revision snapshot for comparison."));
                string refinedContent = BuildProposedFileContent(canonicalRoot, diffTarget, effectivePrompt + " (revision refinement)", extraStep.Ordinal);
                var extraStaged = _coordinator.FileTools.StageFileChange(project.Id, diffTarget, refinedContent, task.Id, extraStep.Id, extraStep.OperationId);
                string refineGrantId = _runner.EnsureMutationGrantForApprovedFlow(project.Id, WorkCapability.Write, diffTarget, extraStaged.OperationId, task.Id, extraStep.Id, policy);
                var extraCommit = _coordinator.FileTools.CommitStagedChange(extraStaged.Id, refineGrantId);
                var summarySnap = _coordinator.FileTools.GetProjectChangesSummary(project.Id, task.Id);
                var extraItem = summarySnap.Changes.FirstOrDefault(c => c.ChangeId == extraStaged.Id);
                _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_edit_{extraStep.Id}",
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRun.Id,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Edit,
                    Title: $"Edited {diffTarget}",
                    Summary: $"+{extraItem?.LinesAdded ?? 1} −{extraItem?.LinesRemoved ?? 0} (rev v{extraCommit.RevisionNumber})",
                    BodyText: extraStaged.DiffText,
                    TargetPath: diffTarget,
                    LinesAdded: extraItem?.LinesAdded ?? 1,
                    LinesRemoved: extraItem?.LinesRemoved ?? 0,
                    Status: "completed",
                    IsCollapsedByDefault: true,
                    StagedChangeId: extraStaged.Id,
                    CommandRunId: null,
                    ApprovalId: null,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            }
        }

        // 8. Execute bounded verification Command step
        task = _store.RequireWorkTask(task.Id);
        int? lastCommandExitCode = null;
        foreach (var cmdStep in task.Steps.Where(static s => s.Kind == WorkStepKind.Command))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cmdStep.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
            {
                lastCommandExitCode = cmdStep.ExitCode;
                continue;
            }

            var preCmdCheck = _coordinator.FileTools.CheckGrant(
                projectId: project.Id,
                capability: WorkCapability.Command,
                targetPath: ".",
                operationId: cmdStep.OperationId,
                taskId: task.Id,
                stepId: cmdStep.Id);
            if (preCmdCheck.Grant?.Decision == WorkGrantDecision.Deny)
            {
                throw new WorkspaceValidationException(
                    "permission_denied",
                    "Command execution permission is explicitly denied for this workspace.");
            }

            WorkCommandRun? preview = null;
            if (!string.IsNullOrWhiteSpace(cmdStep.CommandRunId))
            {
                var existingCmd = _store.GetWorkCommandRun(cmdStep.CommandRunId);
                if (existingCmd is { Status: WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted })
                    preview = existingCmd;
            }

            if (preview is null)
            {
                string comSpec = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                preview = _coordinator.CommandRunner.CreatePreview(
                    projectId: project.Id,
                    executable: comSpec,
                    arguments: ["/d", "/s", "/c", $"echo Kittex Work verification passed for {primaryTargetRel}"],
                    workingDirectory: ".",
                    expectedEffects: $"Run fast local verification check for {primaryTargetRel}.",
                    timeoutMs: 10_000,
                    maxOutputBytes: 65_536,
                    taskId: task.Id,
                    stepId: cmdStep.Id,
                    operationId: cmdStep.OperationId);
            }

            var gateOutcome = _runner.EvaluateMutationApprovalGate(
                project: project,
                task: task,
                step: cmdStep,
                capability: WorkCapability.Command,
                targetRelPath: ".",
                operationId: preview.OperationId,
                policy: policy,
                approvePlan: approvePlan,
                inlineDecision: inlineDecision,
                stagedChange: null,
                commandPreview: preview,
                threadId: threadId,
                turnId: turnId,
                agentRunId: rootAgentRun.Id,
                onProgress: onProgress);

            if (gateOutcome.IsPaused)
            {
                string pauseCmdMsg = $"Prepared verification command '{preview.CommandDisplay}' and paused awaiting command approval ({gateOutcome.PendingApproval?.Id}).";
                return (pauseCmdMsg, BuildUsage(effectivePrompt, pauseCmdMsg, reasoningSb.ToString()), true);
            }

            if (gateOutcome.IsDenied)
            {
                AppendLine(toolSummarySb, $"[command-denied] {preview.CommandDisplay}");
                var deniedCmdAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_cmd_{cmdStep.Id}",
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRun.Id,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Command,
                    Title: $"Command denied: {Truncate(preview.CommandDisplay, 64)}",
                    Summary: "Denied by approval decision",
                    BodyText: "",
                    TargetPath: ".",
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: "denied",
                    IsCollapsedByDefault: true,
                    StagedChangeId: null,
                    CommandRunId: preview.CommandRunId,
                    ApprovalId: gateOutcome.PendingApproval?.Id,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "command", Activity: deniedCmdAct));
                continue;
            }

            _runner.RegisterAgentCommandRun(rootAgentRun.Id, preview.CommandRunId);
            var completedCmd = await _coordinator.CommandRunner
                .RunForOrchestratorAsync(preview.CommandRunId, gateOutcome.GrantId, cancellationToken)
                .ConfigureAwait(false);
            lastCommandExitCode = completedCmd.ExitCode;

            AppendLine(toolSummarySb, $"[command] {completedCmd.CommandDisplay} -> exit {completedCmd.ExitCode ?? -1}");
            var cmdAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_cmd_{cmdStep.Id}",
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootAgentRun.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Command,
                Title: $"Ran verification check",
                Summary: $"Exit {completedCmd.ExitCode ?? 0}",
                BodyText: string.IsNullOrWhiteSpace(completedCmd.Stdout) ? completedCmd.Stderr : completedCmd.Stdout.Trim(),
                TargetPath: ".",
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: WorkFormatters.FormatCommandStatus(completedCmd.Status),
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: completedCmd.CommandRunId,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "command", Activity: cmdAct));
        }

        // 9. Revision comparison when requested or when target file has >= 2 recorded revisions
        string? revisionComparisonNote = null;
        if (editedPaths.Count > 0)
        {
            string revTarget = editedPaths[0];
            var revCheck = _coordinator.FileTools.CompareFileRevisions(project.Id, revTarget, "baseline", "disk");
            if (shouldCompareRevisions || revCheck.Revisions.Count >= 2)
            {
                string rightSpec = revCheck.Revisions.Count >= 2
                    ? $"rev:{revCheck.Revisions[^1].RevisionNumber}"
                    : "disk";
                var revDiff = _coordinator.FileTools.CompareFileRevisions(project.Id, revTarget, "rev:1", rightSpec);
                revisionComparisonNote = $"Compared {revTarget} {revDiff.LeftLabel}..{revDiff.RightLabel}: +{revDiff.LinesAdded} / −{revDiff.LinesRemoved} lines across {revDiff.Revisions.Count} recorded revision(s).";
                AppendLine(toolSummarySb, $"[compare_revisions] {revisionComparisonNote}");
            }
        }
        else if (shouldCompareRevisions)
        {
            string targetDiskFull = Path.Combine(canonicalRoot, primaryTargetRel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(targetDiskFull))
            {
                var revDiff = _coordinator.FileTools.CompareFileRevisions(project.Id, primaryTargetRel, "baseline", "disk");
                revisionComparisonNote = $"Compared {primaryTargetRel} {revDiff.LeftLabel}..{revDiff.RightLabel}: +{revDiff.LinesAdded} / −{revDiff.LinesRemoved} lines ({revDiff.Revisions.Count} revision(s)).";
                AppendLine(toolSummarySb, $"[compare_revisions] {revisionComparisonNote}");
            }
        }

        var finalChanges = _coordinator.FileTools.GetProjectChangesSummary(project.Id, task.Id);
        var assistantSb = new StringBuilder();
        assistantSb.Append($"Completed Work task '{task.Title}' in {project.Name}. ");
        assistantSb.Append($"Touched {finalChanges.TouchedFilesCount} file(s) (+{finalChanges.TotalLinesAdded} / −{finalChanges.TotalLinesRemoved})");
        if (lastCommandExitCode is not null)
            assistantSb.Append($", verification command exited with code {lastCommandExitCode}");
        assistantSb.Append('.');
        if (!string.IsNullOrWhiteSpace(revisionComparisonNote))
            assistantSb.Append(' ').Append(revisionComparisonNote);

        string assistantText = assistantSb.ToString();
        var usage = BuildUsage(effectivePrompt, assistantText, reasoningSb.ToString() + "\n" + toolSummarySb);

        _ = _store.UpsertWorkAgentRun(rootAgentRun with
        {
            ReasoningTrace = reasoningSb.ToString(),
            ToolOutputSummary = toolSummarySb.ToString(),
            InputTokens = (int)(usage.InputTokens ?? 32),
            OutputTokens = (int)(usage.OutputTokens ?? 32),
            TotalTokens = (int)((usage.InputTokens ?? 32) + (usage.OutputTokens ?? 32)),
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        return (assistantText, usage, false);
    }

    private WorkTask EnsureStructuredPlanSteps(
        WorkTask task,
        IReadOnlyList<string> targetFiles,
        string prompt)
    {
        if (task.Steps.Count > 0)
            return task;

        string primary = targetFiles[0];
        _ = _store.AddWorkStep(task.Id, new WorkStepDraft(
            Title: $"Explore workspace and read {primary}",
            Kind: WorkStepKind.Read,
            TargetPath: primary,
            Description: $"Read {primary} and inspect directory layout."));

        _ = _store.AddWorkStep(task.Id, new WorkStepDraft(
            Title: $"Search workspace context",
            Kind: WorkStepKind.Search,
            TargetPath: ".",
            Description: $"Search project files for relevant context ({Truncate(prompt, 80)})."));

        foreach (string target in targetFiles)
        {
            _ = _store.AddWorkStep(task.Id, new WorkStepDraft(
                Title: $"Update {target}",
                Kind: WorkStepKind.Write,
                TargetPath: target,
                Description: $"Stage and commit changes to {target}."));
        }

        _ = _store.AddWorkStep(task.Id, new WorkStepDraft(
            Title: "Run bounded verification check",
            Kind: WorkStepKind.Command,
            TargetPath: ".",
            Description: "Run fast local verification command and check exit status."));

        return _store.RequireWorkTask(task.Id);
    }

    private List<string> ResolveTargetFiles(
        WorkspaceProject project,
        string canonicalRoot,
        string prompt,
        IReadOnlyList<string> validatedMentions)
    {
        var targets = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string mention in validatedMentions)
        {
            string full = Path.Combine(canonicalRoot, mention.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(full) && seen.Add(mention))
                targets.Add(mention);
        }

        // Scan prompt tokens for explicit relative paths or potential escape attempts
        foreach (string candidate in ScanExplicitPathTokens(prompt))
        {
            var (_, resolved) = WorkFileTools.ResolveWorkScopedPath(canonicalRoot, candidate, allowRootItself: false);
            if (!Directory.Exists(resolved))
            {
                string normRel = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, resolved);
                if (seen.Add(normRel))
                    targets.Add(normRel);
            }
        }

        if (targets.Count > 0)
            return targets;

        // Discover sensible existing text file in project workspace
        var tree = _coordinator.FileTools.BuildProjectTree(project.Id, maxDepth: 4);
        string? discovered = FindFirstEditableFile(tree.Nodes);
        if (!string.IsNullOrWhiteSpace(discovered))
        {
            targets.Add(discovered);
            return targets;
        }

        bool looksLikeCode = prompt.Contains("class ", StringComparison.OrdinalIgnoreCase) ||
                             prompt.Contains("function ", StringComparison.OrdinalIgnoreCase) ||
                             prompt.Contains("code", StringComparison.OrdinalIgnoreCase) ||
                             prompt.Contains(".cs", StringComparison.OrdinalIgnoreCase);
        targets.Add(looksLikeCode ? "App.cs" : "notes.md");
        return targets;
    }

    private static IEnumerable<string> ScanExplicitPathTokens(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            yield break;

        string[] rawTokens = prompt.Split([' ', '\t', '\r', '\n', '"', '\'', '`', '(', ')', '[', ']', '{', '}', ';', ','], StringSplitOptions.RemoveEmptyEntries);
        foreach (string raw in rawTokens)
        {
            string tok = raw.Trim();
            while (tok.Length > 2 && tok[^1] is '.' or '?' or '!' && !tok.EndsWith("..", StringComparison.Ordinal))
                tok = tok[..^1];

            if (tok.StartsWith('@'))
                continue; // Already validated via validatedMentions
            if (tok.Contains("://", StringComparison.Ordinal))
                continue; // URL

            // Check explicit escape patterns (.., .kittex-trash, ADS colons)
            if (tok.StartsWith("../", StringComparison.Ordinal) ||
                tok.StartsWith("..\\", StringComparison.Ordinal) ||
                tok.Contains("/../", StringComparison.Ordinal) ||
                tok.Contains("\\..\\", StringComparison.Ordinal) ||
                tok.Contains(ScopedFileExplorer.TrashDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                (tok.IndexOf(':') > 0 && !(tok.Length >= 3 && char.IsAsciiLetter(tok[0]) && tok[1] == ':' && (tok[2] == '\\' || tok[2] == '/'))))
            {
                yield return tok;
                continue;
            }

            // Explicit relative file token with known extension
            int dotIdx = tok.LastIndexOf('.');
            if (dotIdx > 0 && dotIdx < tok.Length - 1)
            {
                string ext = tok[dotIdx..].ToLowerInvariant();
                if (ext is ".cs" or ".md" or ".txt" or ".json" or ".ts" or ".js" or ".py" or ".html" or ".css" or ".yaml" or ".yml" or ".xml" or ".toml" or ".csv" or ".docx" or ".xlsx" or ".pptx" or ".pdf")
                {
                    yield return tok;
                }
            }
        }
    }

    private static string? FindFirstEditableFile(IReadOnlyList<WorkProjectTreeNode> nodes)
    {
        foreach (var node in nodes)
        {
            if (!node.IsDirectory)
            {
                string ext = Path.GetExtension(node.Name).ToLowerInvariant();
                if (ext is ".cs" or ".md" or ".txt" or ".ts" or ".js" or ".py" or ".json" or ".html" or ".css")
                    return node.RelativePath;
            }
        }

        foreach (var node in nodes)
        {
            if (node.IsDirectory && FindFirstEditableFile(node.Children) is { } nested)
                return nested;
        }

        return nodes.FirstOrDefault(static n => !n.IsDirectory)?.RelativePath;
    }

    private static string BuildProposedFileContent(
        string canonicalRoot,
        string relativePath,
        string prompt,
        int stepOrdinal)
    {
        string fullPath = Path.Combine(canonicalRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        string ext = Path.GetExtension(relativePath).ToLowerInvariant();
        string cleanObjective = prompt.Replace("\r", " ").Replace("\n", " ").Trim();
        if (cleanObjective.Length > 120)
            cleanObjective = cleanObjective[..120].Trim();

        if (!File.Exists(fullPath))
        {
            if (ext is ".md" or ".txt" or ".rst")
            {
                return $"# {Path.GetFileNameWithoutExtension(relativePath)}\n\n{cleanObjective}\n\n- Updated automatically by Kittex Work step #{stepOrdinal}.\n";
            }

            if (ext == ".json")
            {
                return JsonSerializer.Serialize(new
                {
                    name = Path.GetFileNameWithoutExtension(relativePath),
                    summary = cleanObjective,
                    step = stepOrdinal
                }, new JsonSerializerOptions { WriteIndented = true }) + "\n";
            }

            return $"// {relativePath}\n// Objective: {cleanObjective}\npublic static class GeneratedWorkArtifact\n{{\n    public const int StepOrdinal = {stepOrdinal};\n}}\n";
        }

        string existing = File.ReadAllText(fullPath, Utf8NoBom);
        bool useCrlf = existing.Contains("\r\n", StringComparison.Ordinal);
        string nl = useCrlf ? "\r\n" : "\n";
        string[] lines = existing.Replace("\r\n", "\n").Split('\n');

        if (ext is ".md" or ".txt" or ".rst")
        {
            var sb = new StringBuilder();
            // Modify first non-empty prose paragraph or heading subtitle slightly so both +added and -removed can be observed on edits, plus append structured section
            bool modifiedLine = false;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (!modifiedLine && line.Length > 0 && !line.StartsWith('#') && i < lines.Length - 1)
                {
                    sb.Append(line).Append(" (verified)").Append(nl);
                    modifiedLine = true;
                }
                else if (i < lines.Length - 1 || line.Length > 0)
                {
                    sb.Append(line).Append(nl);
                }
            }

            sb.Append(nl)
              .Append($"## Work Update (Step {stepOrdinal})").Append(nl)
              .Append($"- Prompt: {cleanObjective}").Append(nl);
            return sb.ToString();
        }

        if (ext == ".json")
        {
            try
            {
                using var doc = JsonDocument.Parse(existing);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var dict = new Dictionary<string, object?>();
                    foreach (var prop in doc.RootElement.EnumerateObject())
                        dict[prop.Name] = prop.Value.Clone();
                    dict["kittexWorkUpdate"] = cleanObjective;
                    dict["kittexWorkStep"] = stepOrdinal;
                    return JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }) + nl;
                }
            }
            catch (JsonException)
            {
            }
        }

        // Coding file (.cs, .ts, .js, .py, etc.)
        string commentPrefix = ext is ".py" or ".sh" or ".yaml" or ".yml" or ".toml" ? "#" : "//";
        var codeSb = new StringBuilder();
        bool replacedComment = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (!replacedComment && line.TrimStart().StartsWith(commentPrefix, StringComparison.Ordinal))
            {
                codeSb.Append($"{commentPrefix} {cleanObjective} (step {stepOrdinal})").Append(nl);
                replacedComment = true;
            }
            else if (i < lines.Length - 1 || line.Length > 0)
            {
                codeSb.Append(line).Append(nl);
            }
        }

        codeSb.Append($"{commentPrefix} Kittex Work update (step {stepOrdinal}): {cleanObjective}").Append(nl);
        return codeSb.ToString();
    }

    private static string ExtractSearchKeyword(string prompt, string primaryRelPath)
    {
        string baseName = Path.GetFileNameWithoutExtension(primaryRelPath);
        if (!string.IsNullOrWhiteSpace(baseName) && baseName.Length >= 3)
            return baseName;

        foreach (string word in prompt.Split([' ', '\t', '\r', '\n', ',', '.', ';', ':', '(', ')', '@', '/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.Length >= 4 && word.All(char.IsLetterOrDigit))
                return word;
        }

        return "Kittex";
    }

    private static bool PromptRequestsRevisionDiff(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return false;

        return prompt.Contains("revision", StringComparison.OrdinalIgnoreCase) ||
               prompt.Contains("compare", StringComparison.OrdinalIgnoreCase) ||
               prompt.Contains("prior version", StringComparison.OrdinalIgnoreCase) ||
               prompt.Contains("diff", StringComparison.OrdinalIgnoreCase);
    }

    private static TokenUsage BuildUsage(string prompt, string reply, string trace)
    {
        long input = Math.Max(12, (Encoding.UTF8.GetByteCount(prompt ?? "") + 3) / 4 + 16);
        long output = Math.Max(12, (Encoding.UTF8.GetByteCount((reply ?? "") + (trace ?? "")) + 3) / 4);
        return new TokenUsage(input, output);
    }

    private static void AppendLine(StringBuilder sb, string line)
    {
        if (sb.Length > 0)
            sb.AppendLine();
        sb.Append(line);
    }

    private async Task<(string AssistantText, TokenUsage Usage, bool PausedForApproval)> ExecuteArtifactWorkFlowAsync(
        WorkspaceProject project,
        string canonicalRoot,
        WorkTask task,
        string threadId,
        ChatConnection connection,
        string effectivePrompt,
        IReadOnlyList<string> targetFiles,
        WorkExecutionPolicy policy,
        bool approvePlan,
        bool isResume,
        string? inlineDecision,
        WorkAgentRunRecord rootAgentRun,
        string? turnId,
        IReadOnlyList<ChatAttachment> attachments,
        IReadOnlyList<string>? assetIds,
        IReadOnlyList<string>? libraryItemIds,
        string? targetArtifactId,
        string? selectionAnchor,
        string? selectedText,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        string primaryTargetRel = targetFiles[0];
        var reasoningSb = new StringBuilder(rootAgentRun.ReasoningTrace);
        var toolSummarySb = new StringBuilder(rootAgentRun.ToolOutputSummary);

        string thinkingLine = isResume
            ? $"Resuming document artifact task '{task.Title}' under policy '{WorkAgentFormatters.FormatExecutionPolicy(policy)}'."
            : $"Planning isolated document worker artifact workflow in {project.Name} under policy '{WorkAgentFormatters.FormatExecutionPolicy(policy)}'.";
        AppendLine(reasoningSb, thinkingLine);

        var thinkingAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: isResume ? $"act_think_resume_{Guid.NewGuid():N}" : $"act_think_{task.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: rootAgentRun.Id,
            SequenceOrder: 0,
            Kind: WorkActivityKind.Thinking,
            Title: "Thought for 1s",
            Summary: Truncate(thinkingLine, 96),
            BodyText: reasoningSb.ToString(),
            TargetPath: primaryTargetRel,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "completed",
            IsCollapsedByDefault: true,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: null,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "thinking", Activity: thinkingAct));

        // Ensure structured plan steps for artifact task
        if (task.Steps.Count == 0)
        {
            _ = _store.AddWorkStep(task.Id, new WorkStepDraft(
                Title: $"Explore workspace and ingest source context ({primaryTargetRel})",
                Kind: WorkStepKind.Read,
                TargetPath: primaryTargetRel,
                Description: "Inspect workspace entries and extract structured source citations."));

            _ = _store.AddWorkStep(task.Id, new WorkStepDraft(
                Title: "Search workspace context",
                Kind: WorkStepKind.Search,
                TargetPath: ".",
                Description: $"Search project index for '{Truncate(effectivePrompt, 64)}'."));

            string savedContextJson = JsonSerializer.Serialize(new
            {
                scriptedArtifactFlow = true,
                targetArtifactId,
                selectionAnchor,
                selectedText,
                assetIds,
                libraryItemIds
            });
            _ = _store.AddWorkStep(task.Id, new WorkStepDraft(
                Title: "Execute document worker artifact operation",
                Kind: WorkStepKind.Write,
                TargetPath: primaryTargetRel,
                Description: "Create, revise, annotate, or compare versioned document artifacts via isolated worker.",
                ArgumentsJson: savedContextJson));

            task = _store.RequireWorkTask(task.Id);
        }

        var planAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: $"act_plan_{task.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: rootAgentRun.Id,
            SequenceOrder: 0,
            Kind: WorkActivityKind.PlanUpdated,
            Title: $"Plan updated ({task.Steps.Count} steps)",
            Summary: string.Join(" -> ", task.Steps.Select(static s => s.Title)),
            BodyText: string.Join("\n", task.Steps.Select(static s => $"{s.Ordinal}. [{WorkFormatters.FormatStepStatus(s.Status)}] {s.Title}")),
            TargetPath: primaryTargetRel,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "completed",
            IsCollapsedByDefault: true,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: null,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "plan_updated", Activity: planAct, Task: task));

        // Execute Read exploration step
        foreach (var readStep in task.Steps.Where(static s => s.Kind == WorkStepKind.Read))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (readStep.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
                continue;

            string readTarget = string.IsNullOrWhiteSpace(readStep.TargetPath) ? "." : readStep.TargetPath!;
            string readGrantId = _runner.EnsureInScopeExplorationGrant(project.Id, WorkCapability.Read, readTarget, task.Id, readStep.Id);
            var listRes = _coordinator.FileTools.ReadProjectPath(
                projectId: project.Id,
                path: ".",
                mode: "list",
                taskId: task.Id,
                stepId: readStep.Id,
                explicitGrantId: readGrantId);

            string bodyPreview = string.Join("\n", listRes.Entries.Select(static e => e.RelativePath));
            string fullTarget = Path.Combine(canonicalRoot, readTarget.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(fullTarget))
            {
                var ing = await _runner.Ingestion.IngestPathAsync(readTarget, canonicalRoot, renderPagePreviews: false, cancellationToken).ConfigureAwait(false);
                bodyPreview = Truncate(ing.StructuredText, 1200);
            }

            AppendLine(toolSummarySb, $"[artifact_read:explore] {readTarget}");
            var readAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_read_{readStep.Id}",
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootAgentRun.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Read,
                Title: File.Exists(fullTarget) ? $"Ingested {readTarget}" : "Explored workspace directory",
                Summary: $"{listRes.Entries.Count} workspace entries",
                BodyText: bodyPreview,
                TargetPath: readTarget,
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "completed",
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "read", Activity: readAct));
        }

        // Execute Search step
        task = _store.RequireWorkTask(task.Id);
        foreach (var searchStep in task.Steps.Where(static s => s.Kind == WorkStepKind.Search))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (searchStep.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
                continue;

            string query = ExtractSearchKeyword(effectivePrompt, primaryTargetRel);
            string searchGrantId = _runner.EnsureInScopeExplorationGrant(project.Id, WorkCapability.Search, ".", task.Id, searchStep.Id);
            var searchRes = await _coordinator.FileTools.SearchProjectAsync(
                projectId: project.Id,
                query: query,
                pathPrefix: ".",
                taskId: task.Id,
                stepId: searchStep.Id,
                explicitGrantId: searchGrantId,
                limit: 20,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            AppendLine(toolSummarySb, $"[search] '{query}' -> {searchRes.Hits.Count} hit(s)");
            var searchAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_search_{searchStep.Id}",
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootAgentRun.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Search,
                Title: $"Searched '{query}'",
                Summary: $"{searchRes.Hits.Count} match(es)",
                BodyText: searchRes.Hits.Count == 0
                    ? $"No existing occurrences of '{query}'."
                    : string.Join("\n", searchRes.Hits.Select(static h => $"{h.RelativePath}: {h.Snippet}")),
                TargetPath: ".",
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "completed",
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "search", Activity: searchAct));
        }

        // Delegate child analyst subagent once per task
        var existingSubagents = _store.ListWorkAgentRuns(project.Id, task.Id)
            .Where(r => string.Equals(r.ParentAgentRunId, rootAgentRun.Id, StringComparison.Ordinal))
            .ToList();
        if (existingSubagents.Count == 0)
        {
            var childRun = await _runner.DelegateSubagentAsync(
                new WorkSubagentRequest(
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    ParentAgentRunId: rootAgentRun.Id,
                    RoleName: "Document Analyst",
                    Objective: $"Verify document sources and artifact structure for: {Truncate(effectivePrompt, 120)}",
                    Connection: connection,
                    ConnectionId: connection.Id,
                    Model: connection.Model,
                    Policy: policy,
                    SimulateDurationMs: 0),
                cancellationToken).ConfigureAwait(false);
            AppendLine(toolSummarySb, $"[subagent] {childRun.RoleName} ({childRun.Id}) completed ({childRun.TotalTokens} tokens)");
        }

        // Enforce PlanFirst gate BEFORE mutating artifact operations
        task = _store.RequireWorkTask(task.Id);
        var mutatingStep = task.Steps.FirstOrDefault(static s =>
            s.Kind == WorkStepKind.Write &&
            s.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled));

        if (mutatingStep is not null && policy == WorkExecutionPolicy.PlanFirst && !_runner.IsPlanApprovedForTask(task.Id, approvePlan, inlineDecision))
        {
            if (inlineDecision is not null &&
                WorkAgentRunner.ParseCliApprovalDecision(inlineDecision).Decision == CodexApprovalDecision.Decline)
            {
                var deniedPlanApproval = _runner.CreateOrGetPendingPlanApproval(project, task, mutatingStep.Id, threadId, turnId, rootAgentRun.Id, onProgress);
                _ = _runner.ResolveApprovalWithGrant(project.Id, deniedPlanApproval.Id, "deny");
                _store.MarkArtifactWorkStepDeniedOrFailed(mutatingStep.Id, denied: true, "Plan denied before applying artifact mutations.", "permission_denied");
                string deniedText = $"Plan for '{task.Title}' was denied before creating or revising artifacts.";
                return (deniedText, BuildUsage(effectivePrompt, deniedText, reasoningSb.ToString()), false);
            }

            var planApproval = _runner.CreateOrGetPendingPlanApproval(project, task, mutatingStep.Id, threadId, turnId, rootAgentRun.Id, onProgress);
            _store.MarkStepAndTaskAwaitingApproval(task.Id, mutatingStep.Id, "Plan ready; awaiting approval before artifact creation/revision.");
            string pauseMsg = $"Prepared plan for '{task.Title}' ({task.Steps.Count} steps). Approve the plan (approval {planApproval.Id}) to execute artifact operations.";
            return (pauseMsg, BuildUsage(effectivePrompt, pauseMsg, reasoningSb.ToString()), true);
        }

        var existingWorkspaceTargets = targetFiles
            .Where(rel => File.Exists(Path.Combine(canonicalRoot, rel.Replace('/', Path.DirectorySeparatorChar))))
            .ToList();

        var executor = new ArtifactToolExecutor(
            store: _store,
            chatStore: _runner.ChatStore,
            worker: _runner.DocumentWorker,
            ingestion: _runner.Ingestion,
            project: project,
            threadId: threadId,
            turnId: turnId,
            taskId: task.Id,
            agentRunId: rootAgentRun.Id,
            authorKind: ArtifactAuthorKind.WorkAgent,
            authorLabel: "Kittex Work Agent",
            turnAttachments: attachments,
            workCoordinator: _coordinator);

        var (summaryText, emittedCards) = await ArtifactTurnPlanner.RunPlannedArtifactActionsAsync(
            executor: executor,
            store: _store,
            ingestion: _runner.Ingestion,
            project: project,
            threadId: threadId,
            prompt: effectivePrompt,
            attachments: attachments,
            assetIds: assetIds,
            libraryItemIds: libraryItemIds,
            targetArtifactId: targetArtifactId,
            selectionAnchor: selectionAnchor,
            selectedText: selectedText,
            ct: cancellationToken,
            explicitWorkspacePaths: existingWorkspaceTargets).ConfigureAwait(false);

        if (mutatingStep is not null)
        {
            var lastCard = emittedCards.LastOrDefault();
            string? revSha = lastCard is not null
                ? _store.GetArtifactRevision(lastCard.ArtifactId, lastCard.RevisionNumber)?.Sha256
                : null;
            _store.CompleteArtifactWorkStep(mutatingStep.Id, Truncate(summaryText, 160), revSha);
            AppendLine(toolSummarySb, $"[artifact_workflow] {emittedCards.Count} artifact card(s) emitted");

            var editAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_art_{mutatingStep.Id}",
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootAgentRun.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Edit,
                Title: lastCard is not null ? $"{lastCard.ActionLabel} — {lastCard.Title}" : "Executed document artifact workflow",
                Summary: lastCard is not null ? Truncate(lastCard.Summary, 96) : "Completed via DocumentWorker",
                BodyText: summaryText,
                TargetPath: lastCard?.FileName ?? primaryTargetRel,
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "completed",
                IsCollapsedByDefault: false,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "edit", Activity: editAct));
        }

        var usage = BuildUsage(effectivePrompt, summaryText, reasoningSb + "\n" + toolSummarySb);
        _ = _store.UpsertWorkAgentRun(rootAgentRun with
        {
            ReasoningTrace = reasoningSb.ToString(),
            ToolOutputSummary = toolSummarySb.ToString(),
            InputTokens = (int)(usage.InputTokens ?? 32),
            OutputTokens = (int)(usage.OutputTokens ?? 32),
            TotalTokens = (int)((usage.InputTokens ?? 32) + (usage.OutputTokens ?? 32)),
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        return (summaryText, usage, false);
    }

    private static bool ShouldRunScriptedArtifactWorkflow(
        string prompt,
        IReadOnlyList<string> targetFiles,
        IReadOnlyList<ChatAttachment>? attachments,
        IReadOnlyList<string>? assetIds,
        IReadOnlyList<string>? libraryItemIds,
        string? targetArtifactId)
    {
        if (!string.IsNullOrWhiteSpace(targetArtifactId))
            return true;
        if (attachments is { Count: > 0 } || assetIds is { Count: > 0 } || libraryItemIds is { Count: > 0 })
            return true;

        foreach (string target in targetFiles)
        {
            string ext = Path.GetExtension(target).ToLowerInvariant();
            if (ext is ".docx" or ".xlsx" or ".pptx" or ".pdf")
                return true;
        }

        if (string.IsNullOrWhiteSpace(prompt))
            return false;

        string lower = prompt.ToLowerInvariant();
        if (lower.Contains(".docx", StringComparison.Ordinal) ||
            lower.Contains(".xlsx", StringComparison.Ordinal) ||
            lower.Contains(".pptx", StringComparison.Ordinal) ||
            lower.Contains(".pdf", StringComparison.Ordinal) ||
            lower.Contains("word document", StringComparison.Ordinal) ||
            lower.Contains("workbook", StringComparison.Ordinal) ||
            lower.Contains("spreadsheet", StringComparison.Ordinal) ||
            lower.Contains("presentation", StringComparison.Ordinal) ||
            lower.Contains("slide deck", StringComparison.Ordinal) ||
            lower.Contains("tracked change", StringComparison.Ordinal) ||
            lower.Contains("markdown artifact", StringComparison.Ordinal) ||
            lower.Contains("csv artifact", StringComparison.Ordinal) ||
            lower.Contains("text artifact", StringComparison.Ordinal) ||
            lower.Contains("artifact_create", StringComparison.Ordinal) ||
            lower.Contains("artifact_revise", StringComparison.Ordinal) ||
            lower.Contains("artifact_annotate", StringComparison.Ordinal) ||
            lower.Contains("artifact_compare", StringComparison.Ordinal) ||
            lower.Contains("artifact_read", StringComparison.Ordinal) ||
            lower.Contains("artifact_export", StringComparison.Ordinal))
        {
            return true;
        }

        // Bare format tokens when accompanied by document/artifact verbs
        if (lower.Contains("docx", StringComparison.Ordinal) ||
            lower.Contains("xlsx", StringComparison.Ordinal) ||
            lower.Contains("pptx", StringComparison.Ordinal) ||
            lower.Contains(" pdf", StringComparison.Ordinal) ||
            lower.StartsWith("pdf ", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static void RestoreSavedArtifactTaskContext(
        WorkTask task,
        ref IReadOnlyList<string>? assetIds,
        ref IReadOnlyList<string>? libraryItemIds,
        ref string? targetArtifactId,
        ref string? selectionAnchor,
        ref string? selectedText,
        out bool wasSavedArtifactTask)
    {
        wasSavedArtifactTask = false;
        var savedStep = task.Steps.FirstOrDefault(static s => !string.IsNullOrWhiteSpace(s.ArgumentsJson));
        if (savedStep?.ArgumentsJson is null)
            return;

        try
        {
            using var doc = JsonDocument.Parse(savedStep.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("scriptedArtifactFlow", out var flag) ||
                flag.ValueKind != JsonValueKind.True)
            {
                return;
            }

            wasSavedArtifactTask = true;
            if (string.IsNullOrWhiteSpace(targetArtifactId) && root.TryGetProperty("targetArtifactId", out var tid) && tid.ValueKind == JsonValueKind.String)
                targetArtifactId = tid.GetString();
            if (string.IsNullOrWhiteSpace(selectionAnchor) && root.TryGetProperty("selectionAnchor", out var sa) && sa.ValueKind == JsonValueKind.String)
                selectionAnchor = sa.GetString();
            if (string.IsNullOrWhiteSpace(selectedText) && root.TryGetProperty("selectedText", out var st) && st.ValueKind == JsonValueKind.String)
                selectedText = st.GetString();
            if (assetIds is not { Count: > 0 } && root.TryGetProperty("assetIds", out var aids) && aids.ValueKind == JsonValueKind.Array)
                assetIds = aids.EnumerateArray().Where(static x => x.ValueKind == JsonValueKind.String).Select(static x => x.GetString()!).ToArray();
            if (libraryItemIds is not { Count: > 0 } && root.TryGetProperty("libraryItemIds", out var lids) && lids.ValueKind == JsonValueKind.Array)
                libraryItemIds = lids.EnumerateArray().Where(static x => x.ValueKind == JsonValueKind.String).Select(static x => x.GetString()!).ToArray();
        }
        catch (JsonException)
        {
        }
    }

    private bool ShouldRunScriptedConnectorWorkflow(
        WorkspaceProject project,
        WorkTask task,
        string prompt)
    {
        if (task.Steps.Any(static s => ConnectorRuntimeManager.TryParsePendingConnectorToolStep(s.ArgumentsJson, out _, out _, out _, out _)))
            return true;

        bool hasEnabledProviders =
            _store.ListEnabledMcpServersForProject(project.Id).Count > 0 ||
            _store.ListEnabledPluginsForProject(project.Id).Count > 0 ||
            _store.ListEnabledConnectorsForProject(project.Id).Count > 0;

        if (!hasEnabledProviders)
            return false;

        if (string.IsNullOrWhiteSpace(project.RootPath))
            return true;

        if (string.IsNullOrWhiteSpace(prompt))
            return false;

        string lower = prompt.ToLowerInvariant();
        return lower.Contains("mcp://", StringComparison.Ordinal) ||
               lower.Contains("cloud://", StringComparison.Ordinal) ||
               lower.Contains("plugin://", StringComparison.Ordinal) ||
               lower.Contains("mcp ", StringComparison.Ordinal) ||
               lower.Contains(" mcp", StringComparison.Ordinal) ||
               lower.Contains("cloud connector", StringComparison.Ordinal) ||
               lower.Contains("pilot connector", StringComparison.Ordinal) ||
               lower.Contains("isolated plugin", StringComparison.Ordinal);
    }

    private async Task<(string AssistantText, TokenUsage Usage, bool PausedForApproval)> ExecuteConnectorWorkFlowAsync(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        string effectivePrompt,
        WorkExecutionPolicy policy,
        bool approvePlan,
        bool isResume,
        string? inlineDecision,
        WorkAgentRunRecord rootAgentRun,
        string? turnId,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        var runtime = _runner.ConnectorRuntime!;
        var reasoningSb = new StringBuilder(rootAgentRun.ReasoningTrace);
        var toolSummarySb = new StringBuilder(rootAgentRun.ToolOutputSummary);
        var summaryParts = new List<string>();

        string thinkMsg = isResume
            ? $"Resuming external connector & MCP task '{task.Title}' in '{project.Name}'."
            : $"Discovering project-scoped MCP tools/resources, isolated plugins, and cloud connectors in '{project.Name}'.";
        AppendLine(reasoningSb, thinkMsg);

        var thinkAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: isResume ? $"act_think_conn_res_{Guid.NewGuid():N}" : $"act_think_conn_{task.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: rootAgentRun.Id,
            SequenceOrder: 0,
            Kind: WorkActivityKind.Thinking,
            Title: "Thought for 1s",
            Summary: Truncate(thinkMsg, 96),
            BodyText: reasoningSb.ToString(),
            TargetPath: null,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "completed",
            IsCollapsedByDefault: true,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: null,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "thinking", Activity: thinkAct));

        // 1. On resume, drain any pending connector tool steps first.
        if (isResume)
        {
            foreach (var pendingStep in _store.RequireWorkTask(task.Id).Steps)
            {
                if (pendingStep.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
                    continue;

                if (ConnectorRuntimeManager.TryParsePendingConnectorToolStep(
                    pendingStep.ArgumentsJson,
                    out string? kind,
                    out string? provId,
                    out string? toolName,
                    out JsonElement? toolArgs))
                {
                    var resumedRes = string.Equals(kind, "plugin", StringComparison.OrdinalIgnoreCase)
                        ? await runtime.InvokePluginToolThroughWorkAsync(
                            project.Id, provId!, toolName!, toolArgs, task.Id, pendingStep.Id, threadId,
                            policy, approvePlan, inlineDecision, cancellationToken: cancellationToken).ConfigureAwait(false)
                        : await runtime.InvokeMcpToolThroughWorkAsync(
                            project.Id, provId!, toolName!, toolArgs, task.Id, pendingStep.Id, threadId,
                            policy, approvePlan, inlineDecision, cancellationToken: cancellationToken).ConfigureAwait(false);

                    if (resumedRes.PausedForApproval)
                    {
                        string waitText = $"Paused awaiting approval ({resumedRes.PendingApproval?.Id}) for '{toolName}'.";
                        return (waitText, BuildUsage(effectivePrompt, waitText, reasoningSb.ToString()), true);
                    }

                    string outText = resumedRes.ToolResult?.GetCombinedText() ?? resumedRes.Status;
                    summaryParts.Add($"Executed {toolName}: {Truncate(outText, 160)}");
                    AppendLine(toolSummarySb, $"[resumed-{kind}] {toolName} -> {resumedRes.Status}");
                }
            }
        }
        else
        {
            var catalog = await runtime.DiscoverProjectCatalogAsync(project.Id, cancellationToken: cancellationToken).ConfigureAwait(false);

            // Read first discovered MCP or plugin resource if available
            if (catalog.Resources.Count > 0)
            {
                var firstRes = catalog.Resources[0];
                ExternalCitationRecord cite = string.Equals(firstRes.SourceKind, "plugin", StringComparison.OrdinalIgnoreCase)
                    ? await runtime.ReadPluginResourceAndCiteAsync(project.Id, firstRes.ProviderId, firstRes.Uri, threadId, turnId, task.Id, cancellationToken).ConfigureAwait(false)
                    : await runtime.ReadMcpResourceAndCiteAsync(project.Id, firstRes.ProviderId, firstRes.Uri, threadId, turnId, task.Id, cancellationToken).ConfigureAwait(false);

                summaryParts.Add($"Cited [{cite.ProviderLabel} · {cite.Title}] ({cite.ResourceUri})");
                AppendLine(toolSummarySb, $"[cite] {cite.ResourceUri}");
            }

            // Read first cloud file if an active cloud connector is enabled for this project
            var activeConnectors = runtime.ListEnabledConnectorsForProject(project.Id)
                .Where(static c => c.LifecycleState == CloudConnectorLifecycleState.Active)
                .ToList();
            if (activeConnectors.Count > 0)
            {
                var conn = activeConnectors[0];
                var files = await runtime.ListCloudFilesAsync(project.Id, conn.Id, cancellationToken).ConfigureAwait(false);
                if (files.Count > 0)
                {
                    var cloudRead = await runtime.ReadCloudFileAndCiteAsync(
                        project.Id, conn.Id, files[0].FileId, threadId, turnId, task.Id, cancellationToken).ConfigureAwait(false);
                    summaryParts.Add($"Cited cloud file [{cloudRead.Citation.ProviderLabel} · {cloudRead.File.Name} @ {cloudRead.File.RevisionId}]");
                    AppendLine(toolSummarySb, $"[cloud-read] {cloudRead.Citation.ResourceUri}");
                }
            }

            // Invoke first non-crash tool through Work permissions if available
            var candidateTool = catalog.Tools.FirstOrDefault(static t =>
                !t.Name.Contains("crash", StringComparison.OrdinalIgnoreCase) &&
                !t.Name.Contains("slow", StringComparison.OrdinalIgnoreCase));

            if (candidateTool is not null)
            {
                var argsObj = JsonSerializer.SerializeToElement(new
                {
                    message = effectivePrompt,
                    topic = effectivePrompt,
                    text = effectivePrompt
                });

                ConnectorToolExecutionResult callRes = string.Equals(candidateTool.SourceKind, "plugin", StringComparison.OrdinalIgnoreCase)
                    ? await runtime.InvokePluginToolThroughWorkAsync(
                        project.Id, candidateTool.ProviderId, candidateTool.Name, argsObj, task.Id, null, threadId,
                        policy, approvePlan, inlineDecision, cancellationToken: cancellationToken).ConfigureAwait(false)
                    : await runtime.InvokeMcpToolThroughWorkAsync(
                        project.Id, candidateTool.ProviderId, candidateTool.Name, argsObj, task.Id, null, threadId,
                        policy, approvePlan, inlineDecision, cancellationToken: cancellationToken).ConfigureAwait(false);

                if (callRes.PausedForApproval)
                {
                    if (callRes.PendingApproval is { } app)
                    {
                        var appAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                            Id: $"act_app_{app.Id}",
                            ProjectId: project.Id,
                            TaskId: task.Id,
                            ThreadId: threadId,
                            TurnId: turnId,
                            AgentRunId: rootAgentRun.Id,
                            SequenceOrder: 0,
                            Kind: WorkActivityKind.Approval,
                            Title: $"Approve {candidateTool.ProviderLabel} tool '{candidateTool.Name}'",
                            Summary: "Pending approval",
                            BodyText: app.Reason ?? "",
                            TargetPath: app.GrantRoot,
                            LinesAdded: 0,
                            LinesRemoved: 0,
                            Status: "pending",
                            IsCollapsedByDefault: false,
                            StagedChangeId: null,
                            CommandRunId: null,
                            ApprovalId: app.Id,
                            CreatedUtc: 0,
                            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "approval", Activity: appAct));
                    }

                    string pauseText = $"Prepared connector action '{candidateTool.Name}' on '{candidateTool.ProviderLabel}' and paused awaiting approval ({callRes.PendingApproval?.Id}).";
                    return (pauseText, BuildUsage(effectivePrompt, pauseText, reasoningSb.ToString()), true);
                }

                if (callRes.Status == "denied")
                {
                    summaryParts.Add($"Tool '{candidateTool.Name}' was denied by Work permissions.");
                }
                else if (callRes.ToolResult is not null)
                {
                    summaryParts.Add($"Invoked '{candidateTool.Name}': {Truncate(callRes.ToolResult.GetCombinedText(), 160)}");
                }
            }
        }

        string reply = summaryParts.Count > 0
            ? $"Completed connector workflow in '{project.Name}': {string.Join("; ", summaryParts)}."
            : $"Inspected enabled connectors in '{project.Name}' (no active tools or resources discovered).";
        var usage = BuildUsage(effectivePrompt, reply, reasoningSb + "\n" + toolSummarySb);

        _ = _store.UpsertWorkAgentRun(rootAgentRun with
        {
            ReasoningTrace = reasoningSb.ToString(),
            ToolOutputSummary = toolSummarySb.ToString(),
            InputTokens = (int)(usage.InputTokens ?? 24),
            OutputTokens = (int)(usage.OutputTokens ?? 24),
            TotalTokens = (int)((usage.InputTokens ?? 24) + (usage.OutputTokens ?? 24)),
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        return (reply, usage, false);
    }

    // ==================== Milestone 8 Scripted Automation Workflow ====================

    private static readonly Regex QuotedWindowsPathRegex = new(
        @"""(?<path>(?:[A-Za-z]:[\\/]|\\\\)[^""\r\n]+)""|'(?<path2>(?:[A-Za-z]:[\\/]|\\\\)[^'\r\n]+)'",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UnquotedWindowsPathRegex = new(
        @"(?<![\w@])(?<path>(?:[A-Za-z]:[\\/]|\\\\)[^\s""'`<>|;,()\[\]{}]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex HttpUrlTokenRegex = new(
        @"https?://[^\s""'`<>)\]]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex HwndHexTokenRegex = new(
        @"(?:\bhwnd\s*[:=]\s*(?<dec>0x[0-9A-Fa-f]+|\d+)|\b(?<hex>0x[0-9A-Fa-f]{3,16})\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BacktickCodeSpanRegex = new(
        @"`(?<code>[^`\r\n]+)`",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private bool ShouldRunScriptedM8AutomationWorkflow(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        string prompt,
        IReadOnlyList<ChatAttachment>? attachments,
        IReadOnlyList<string>? assetIds,
        IReadOnlyList<string>? libraryItemIds,
        string? targetArtifactId)
    {
        if (task.Steps.Any(static s =>
                M8AutomationRuntime.TryParsePendingM8StepPayload(s.ArgumentsJson, out var p) && p is not null))
        {
            return true;
        }

        if (HasExplicitM8AutomationIntent(project.Id, threadId, prompt))
            return true;

        if (string.IsNullOrWhiteSpace(project.RootPath))
        {
            // Rootless projects have no workspace directory; route non-connector Work prompts through M8 host/browser/UIA automation.
            _ = attachments;
            _ = assetIds;
            _ = libraryItemIds;
            _ = targetArtifactId;
            return true;
        }

        return false;
    }

    private bool HasExplicitM8AutomationIntent(string projectId, string threadId, string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return false;

        string lower = prompt.ToLowerInvariant();

        if (lower.Contains("browser_session", StringComparison.Ordinal) ||
            lower.Contains("browser_navigate", StringComparison.Ordinal) ||
            lower.Contains("browser_inspect", StringComparison.Ordinal) ||
            lower.Contains("browser_click", StringComparison.Ordinal) ||
            lower.Contains("browser_type", StringComparison.Ordinal) ||
            lower.Contains("browser_fill_form", StringComparison.Ordinal) ||
            lower.Contains("browser_scroll", StringComparison.Ordinal) ||
            lower.Contains("browser_screenshot", StringComparison.Ordinal) ||
            lower.Contains("uia_list_windows", StringComparison.Ordinal) ||
            lower.Contains("uia_inspect", StringComparison.Ordinal) ||
            lower.Contains("uia_act", StringComparison.Ordinal) ||
            lower.Contains("screen_capture", StringComparison.Ordinal) ||
            lower.Contains("computer_use", StringComparison.Ordinal) ||
            lower.Contains("host_file", StringComparison.Ordinal) ||
            lower.Contains("run_powershell", StringComparison.Ordinal))
        {
            return true;
        }

        if (lower.Contains("browser session", StringComparison.Ordinal) ||
            lower.Contains("browser tab", StringComparison.Ordinal) ||
            lower.Contains("cdp ", StringComparison.Ordinal) ||
            lower.Contains(" cdp", StringComparison.Ordinal) ||
            lower.Contains("loopback fixture", StringComparison.Ordinal) ||
            lower.Contains("consequential submission", StringComparison.Ordinal) ||
            lower.Contains("manual takeover", StringComparison.Ordinal) ||
            lower.Contains("computer use", StringComparison.Ordinal) ||
            lower.Contains("ui automation", StringComparison.Ordinal) ||
            lower.Contains("uia ", StringComparison.Ordinal) ||
            lower.Contains(" uia", StringComparison.Ordinal) ||
            lower.Contains("screen capture", StringComparison.Ordinal) ||
            lower.Contains("desktop window", StringComparison.Ordinal) ||
            lower.Contains("host file", StringComparison.Ordinal) ||
            lower.Contains("host folder", StringComparison.Ordinal) ||
            lower.Contains("host directory", StringComparison.Ordinal) ||
            lower.Contains("host action", StringComparison.Ordinal) ||
            lower.Contains("powershell", StringComparison.Ordinal) ||
            lower.Contains(".ps1", StringComparison.Ordinal) ||
            lower.Contains("m8-accept", StringComparison.Ordinal) ||
            lower.Contains("m8 automation", StringComparison.Ordinal))
        {
            return true;
        }

        var activeSession = _runner.AutomationRuntime.BrowserSessions.ResolveSessionForContext(null, projectId, threadId);
        if (activeSession is { Status: not BrowserSessionStatus.Disconnected } &&
            (lower.Contains("browser", StringComparison.Ordinal) ||
             lower.Contains("navigate", StringComparison.Ordinal) ||
             lower.Contains("checkout", StringComparison.Ordinal) ||
             lower.Contains("login", StringComparison.Ordinal) ||
             lower.Contains("captcha", StringComparison.Ordinal) ||
             lower.Contains("http://", StringComparison.Ordinal) ||
             lower.Contains("https://", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private async Task<(string AssistantText, TokenUsage Usage, bool PausedForApproval)> ExecuteM8AutomationWorkFlowAsync(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        string effectivePrompt,
        WorkExecutionPolicy policy,
        bool approvePlan,
        bool isResume,
        string? inlineDecision,
        WorkAgentRunRecord rootAgentRun,
        string? turnId,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        if (_store.GetThreadBinding(threadId)?.IsPrivate ?? false)
        {
            throw new WorkspaceValidationException(
                "private_thread_isolated",
                OutboundContextAssembler.PrivateIsolationReason);
        }

        var reasoningSb = new StringBuilder(rootAgentRun.ReasoningTrace);
        var toolSummarySb = new StringBuilder(rootAgentRun.ToolOutputSummary);
        var summaryParts = new List<string>();

        string thinkMsg = isResume
            ? $"Resuming M8 automation workflow '{task.Title}' in '{project.Name}' under policy '{WorkAgentFormatters.FormatExecutionPolicy(policy)}'."
            : $"Planning M8 automation workflow across browser CDP, Windows UIA / Computer Use, host files, and PowerShell in '{project.Name}'.";
        AppendLine(reasoningSb, thinkMsg);

        var thinkAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: isResume ? $"act_think_m8_res_{Guid.NewGuid():N}" : $"act_think_m8_{task.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: rootAgentRun.Id,
            SequenceOrder: 0,
            Kind: WorkActivityKind.Thinking,
            Title: "Thought for 1s",
            Summary: Truncate(thinkMsg, 96),
            BodyText: reasoningSb.ToString(),
            TargetPath: null,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "completed",
            IsCollapsedByDefault: true,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: null,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "thinking", Activity: thinkAct));

        task = EnsureScriptedM8PlanSteps(project, task, threadId, effectivePrompt);
        var planAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: $"act_plan_{task.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: rootAgentRun.Id,
            SequenceOrder: 0,
            Kind: WorkActivityKind.PlanUpdated,
            Title: $"Plan updated ({task.Steps.Count} steps)",
            Summary: string.Join(" -> ", task.Steps.Select(static s => s.Title)),
            BodyText: string.Join("\n", task.Steps.Select(static s => $"{s.Ordinal}. [{WorkFormatters.FormatStepStatus(s.Status)}] {s.Title}")),
            TargetPath: null,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "completed",
            IsCollapsedByDefault: true,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: null,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "plan_updated", Activity: planAct, Task: task));

        foreach (var stepSnapshot in _store.RequireWorkTask(task.Id).Steps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var step = _store.RequireWorkStep(stepSnapshot.Id);
            if (step.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
            {
                if (step.Status == WorkStepStatus.Completed && !string.IsNullOrWhiteSpace(step.OutcomeSummary))
                    summaryParts.Add($"{step.Title}: {Truncate(step.OutcomeSummary, 100)}");
                else if (step.Status == WorkStepStatus.Denied)
                    summaryParts.Add($"{step.Title}: denied (permission_denied)");
                continue;
            }

            if (!M8AutomationRuntime.TryParsePendingM8StepPayload(step.ArgumentsJson, out var m8Payload) ||
                m8Payload is null)
            {
                if (step.Kind == WorkStepKind.Note)
                {
                    _ = _store.MarkStepNoteCompleted(step.Id);
                }

                continue;
            }

            bool isResumingStartedStep = isResume &&
                (step.Status is WorkStepStatus.AwaitingApproval or WorkStepStatus.Interrupted ||
                 !string.IsNullOrWhiteSpace(m8Payload.JournalId) ||
                 !string.IsNullOrWhiteSpace(m8Payload.TraceId) ||
                 !string.IsNullOrWhiteSpace(m8Payload.SessionId) ||
                 !string.IsNullOrWhiteSpace(m8Payload.ApprovalId));

            var (_, isError, paused, pauseMsg) = await _runner.ExecuteOrResumeM8StepCoreAsync(
                project: project,
                taskId: task.Id,
                step: step,
                payload: m8Payload,
                isResumeExistingStep: isResumingStartedStep,
                threadId: threadId,
                turnId: turnId,
                policy: policy,
                approvePlan: approvePlan,
                inlineDecision: inlineDecision,
                rootAgentRunId: rootAgentRun.Id,
                toolSummarySb: toolSummarySb,
                onProgress: onProgress,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (paused)
            {
                string waitText = pauseMsg ?? $"Paused awaiting user approval for '{step.Title}'.";
                var waitUsage = BuildUsage(effectivePrompt, waitText, reasoningSb + "\n" + toolSummarySb);
                _ = _store.UpsertWorkAgentRun(rootAgentRun with
                {
                    ReasoningTrace = reasoningSb.ToString(),
                    ToolOutputSummary = toolSummarySb.ToString(),
                    InputTokens = (int)(waitUsage.InputTokens ?? 24),
                    OutputTokens = (int)(waitUsage.OutputTokens ?? 24),
                    TotalTokens = (int)((waitUsage.InputTokens ?? 24) + (waitUsage.OutputTokens ?? 24)),
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                return (waitText, waitUsage, true);
            }

            var refreshedStep = _store.RequireWorkStep(step.Id);
            if (refreshedStep.Status == WorkStepStatus.Denied)
            {
                summaryParts.Add($"{step.Title}: denied (permission_denied)");
                continue;
            }

            if (isError)
            {
                string errCode = refreshedStep.ErrorCode ?? "m8_step_failed";
                summaryParts.Add($"{step.Title} ({errCode}): {Truncate(refreshedStep.OutcomeSummary ?? "failed", 120)}");
                if (errCode is "unexpected_focus_change" or "user_intervention_detected" or "browser_takeover_active")
                {
                    break;
                }

                continue;
            }

            summaryParts.Add($"{step.Title}: {Truncate(refreshedStep.OutcomeSummary ?? "completed", 120)}");
        }

        string assistantText = summaryParts.Count > 0
            ? $"Completed M8 automation workflow in '{project.Name}': {string.Join("; ", summaryParts)}."
            : $"Completed M8 automation workflow in '{project.Name}'.";
        var usage = BuildUsage(effectivePrompt, assistantText, reasoningSb + "\n" + toolSummarySb);

        _ = _store.UpsertWorkAgentRun(rootAgentRun with
        {
            ReasoningTrace = reasoningSb.ToString(),
            ToolOutputSummary = toolSummarySb.ToString(),
            InputTokens = (int)(usage.InputTokens ?? 28),
            OutputTokens = (int)(usage.OutputTokens ?? 28),
            TotalTokens = (int)((usage.InputTokens ?? 28) + (usage.OutputTokens ?? 28)),
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        return (assistantText, usage, false);
    }

    private WorkTask EnsureScriptedM8PlanSteps(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        string prompt)
    {
        if (task.Steps.Count > 0)
            return task;

        string lower = (prompt ?? "").ToLowerInvariant();
        bool isFullAcceptFlow = lower.Contains("m8-accept", StringComparison.Ordinal);

        bool wantsBrowser = isFullAcceptFlow ||
            lower.Contains("browser", StringComparison.Ordinal) ||
            lower.Contains("cdp", StringComparison.Ordinal) ||
            lower.Contains("loopback fixture", StringComparison.Ordinal) ||
            lower.Contains("checkout", StringComparison.Ordinal) ||
            lower.Contains("/workspace-dashboard", StringComparison.Ordinal) ||
            lower.Contains("/login", StringComparison.Ordinal) ||
            lower.Contains("/captcha", StringComparison.Ordinal) ||
            HttpUrlTokenRegex.IsMatch(prompt ?? "");

        bool wantsUiaOrComputerUse = isFullAcceptFlow ||
            lower.Contains("uia", StringComparison.Ordinal) ||
            lower.Contains("ui automation", StringComparison.Ordinal) ||
            lower.Contains("computer_use", StringComparison.Ordinal) ||
            lower.Contains("computer use", StringComparison.Ordinal) ||
            lower.Contains("screen_capture", StringComparison.Ordinal) ||
            lower.Contains("screen capture", StringComparison.Ordinal) ||
            lower.Contains("desktop window", StringComparison.Ordinal) ||
            HwndHexTokenRegex.IsMatch(prompt ?? "");

        var explicitPaths = ExtractWindowsHostPaths(prompt);
        string? explicitPs1Path = explicitPaths.FirstOrDefault(static p => p.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase));
        var nonScriptHostPaths = explicitPaths
            .Where(static p => !p.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
            .ToList();

        bool wantsPowerShell = isFullAcceptFlow ||
            explicitPs1Path is not null ||
            lower.Contains("powershell", StringComparison.Ordinal) ||
            lower.Contains("run_powershell", StringComparison.Ordinal);

        bool wantsHostFiles = isFullAcceptFlow ||
            lower.Contains("host_file", StringComparison.Ordinal) ||
            lower.Contains("host file", StringComparison.Ordinal) ||
            lower.Contains("host folder", StringComparison.Ordinal) ||
            lower.Contains("host directory", StringComparison.Ordinal) ||
            nonScriptHostPaths.Count > 0;

        // Default fallback when a rootless project runs a generic Work prompt with no specific M8 keyword
        if (!wantsBrowser && !wantsUiaOrComputerUse && !wantsHostFiles && !wantsPowerShell)
        {
            wantsPowerShell = true;
        }

        string defaultHostDir = ResolveDefaultScriptedHostDirectory(project);

        // 1. Browser CDP steps
        if (wantsBrowser)
        {
            var existingSession = _runner.AutomationRuntime.BrowserSessions.ResolveSessionForContext(null, project.Id, threadId);
            if (existingSession is null || existingSession.Status == BrowserSessionStatus.Disconnected)
            {
                bool useLoopback = lower.Contains("loopback", StringComparison.Ordinal) ||
                    (!lower.Contains("live edge", StringComparison.Ordinal) &&
                     !lower.Contains("real browser", StringComparison.Ordinal) &&
                     !lower.Contains("visible edge", StringComparison.Ordinal)) ||
                    string.IsNullOrWhiteSpace(BrowserCdpClient.TryDiscoverChromiumExecutable());

                AddScriptedM8Step(task.Id, M8ToolCatalog.BrowserSession, new
                {
                    action = "launch",
                    profileName = "work-m8",
                    useLoopbackFixture = useLoopback,
                    headless = lower.Contains("headless", StringComparison.Ordinal)
                });
            }

            string navUrl = ResolveScriptedBrowserTargetUrl(prompt, lower, isFullAcceptFlow);
            AddScriptedM8Step(task.Id, M8ToolCatalog.BrowserNavigate, new { url = navUrl });
            AddScriptedM8Step(task.Id, M8ToolCatalog.BrowserInspect, new { captureScreenshot = true });

            if (navUrl.EndsWith("/login", StringComparison.OrdinalIgnoreCase) ||
                lower.Contains("signin", StringComparison.Ordinal) ||
                lower.Contains("sign-in", StringComparison.Ordinal))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.BrowserType, new
                {
                    selector = "input[type='password']",
                    text = "placeholder"
                });
            }
            else if (navUrl.EndsWith("/captcha", StringComparison.OrdinalIgnoreCase) ||
                     lower.Contains("captcha", StringComparison.Ordinal))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.BrowserClick, new
                {
                    selector = ".cf-turnstile"
                });
            }
            else if (navUrl.EndsWith("/checkout", StringComparison.OrdinalIgnoreCase) ||
                     isFullAcceptFlow ||
                     lower.Contains("submit", StringComparison.Ordinal) ||
                     lower.Contains("checkout", StringComparison.Ordinal) ||
                     lower.Contains("consequential", StringComparison.Ordinal))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.BrowserFillForm, new
                {
                    fields = new Dictionary<string, string>
                    {
                        ["item"] = "Kittex Automation Plan",
                        ["quantity"] = "1"
                    },
                    submit = true
                });
            }
            else
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.BrowserScreenshot, new { fullPage = false });
            }
        }

        // 2. Windows UIA / Screen Capture / Computer Use steps
        if (wantsUiaOrComputerUse)
        {
            AddScriptedM8Step(task.Id, M8ToolCatalog.UiaListWindows, new { includeMinimized = false });

            string? hwndToken = ExtractHwndToken(prompt);
            if (!string.IsNullOrWhiteSpace(hwndToken))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.UiaInspect, new
                {
                    hwnd = hwndToken,
                    maxDepth = 4,
                    maxNodes = 120
                });

                if (lower.Contains("uia_act", StringComparison.Ordinal) ||
                    lower.Contains("invoke", StringComparison.Ordinal) ||
                    lower.Contains("toggle", StringComparison.Ordinal))
                {
                    string uiaAct = lower.Contains("toggle", StringComparison.Ordinal) ? "toggle" : "invoke";
                    AddScriptedM8Step(task.Id, M8ToolCatalog.UiaAct, new
                    {
                        hwnd = hwndToken,
                        action = uiaAct
                    });
                }

                if (isFullAcceptFlow ||
                    lower.Contains("computer_use", StringComparison.Ordinal) ||
                    lower.Contains("computer use", StringComparison.Ordinal))
                {
                    AddScriptedM8Step(task.Id, M8ToolCatalog.ComputerUse, new
                    {
                        action = lower.Contains("click", StringComparison.Ordinal) ? "click" : "move",
                        hwnd = hwndToken,
                        x = 24,
                        y = 24,
                        captureScreenshot = true
                    });
                }
            }
            else
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.ScreenCapture, new
                {
                    scope = "display",
                    displayIndex = 0
                });

                if (lower.Contains("computer_use", StringComparison.Ordinal) ||
                    lower.Contains("computer use", StringComparison.Ordinal))
                {
                    AddScriptedM8Step(task.Id, M8ToolCatalog.ComputerUse, new
                    {
                        action = "screenshot",
                        captureScreenshot = true
                    });
                }
            }
        }

        // 3. Host File steps
        if (wantsHostFiles)
        {
            string? explicitExe = nonScriptHostPaths.FirstOrDefault(static p =>
                p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                p.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                p.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));

            string primaryHostPath = nonScriptHostPaths.FirstOrDefault(static p =>
                !p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                ?? Path.Combine(defaultHostDir, $"kittex_m8_{task.Id}.txt");

            if (Directory.Exists(primaryHostPath) && !lower.Contains("list", StringComparison.Ordinal) && !lower.Contains("mkdir", StringComparison.Ordinal))
            {
                defaultHostDir = primaryHostPath;
                primaryHostPath = Path.Combine(primaryHostPath, $"kittex_m8_{task.Id}.txt");
            }

            if (isFullAcceptFlow ||
                (lower.Contains("read", StringComparison.Ordinal) &&
                 lower.Contains("write", StringComparison.Ordinal) &&
                 lower.Contains("execute", StringComparison.Ordinal)))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "write",
                    path = primaryHostPath,
                    content = $"Kittex M8 host file verified ({task.Id}).\n"
                });
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "read",
                    path = primaryHostPath
                });

                string exeTarget = explicitExe ?? Path.Combine(Environment.SystemDirectory, "hostname.exe");
                string exeWorkDir = Path.GetDirectoryName(primaryHostPath) ?? defaultHostDir;
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "execute",
                    path = exeTarget,
                    workingDirectory = Directory.Exists(exeWorkDir) ? exeWorkDir : defaultHostDir
                });
            }
            else if (lower.Contains("delete", StringComparison.Ordinal))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "delete",
                    path = primaryHostPath
                });
            }
            else if (lower.Contains("execute", StringComparison.Ordinal) && explicitExe is not null)
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "execute",
                    path = explicitExe,
                    workingDirectory = Path.GetDirectoryName(explicitExe) ?? defaultHostDir
                });
            }
            else if (lower.Contains("mkdir", StringComparison.Ordinal))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "mkdir",
                    path = primaryHostPath
                });
            }
            else if ((lower.Contains("copy", StringComparison.Ordinal) || lower.Contains("move", StringComparison.Ordinal)) &&
                     nonScriptHostPaths.Count >= 2)
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = lower.Contains("move", StringComparison.Ordinal) ? "move" : "copy",
                    path = nonScriptHostPaths[0],
                    destinationPath = nonScriptHostPaths[1]
                });
            }
            else if (lower.Contains("list", StringComparison.Ordinal))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "list",
                    path = nonScriptHostPaths.FirstOrDefault() ?? defaultHostDir
                });
            }
            else if (lower.Contains("stat", StringComparison.Ordinal))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "stat",
                    path = primaryHostPath
                });
            }
            else if (lower.Contains("read", StringComparison.Ordinal) &&
                     !lower.Contains("write", StringComparison.Ordinal) &&
                     !lower.Contains("create", StringComparison.Ordinal) &&
                     !lower.Contains("update", StringComparison.Ordinal))
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "read",
                    path = primaryHostPath
                });
            }
            else
            {
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "write",
                    path = primaryHostPath,
                    content = $"Kittex M8 host file verified ({task.Id}).\n"
                });
                AddScriptedM8Step(task.Id, M8ToolCatalog.HostFile, new
                {
                    action = "read",
                    path = primaryHostPath
                });
            }
        }

        // 4. PowerShell steps
        if (wantsPowerShell)
        {
            if (!string.IsNullOrWhiteSpace(explicitPs1Path))
            {
                string psDir = Path.GetDirectoryName(explicitPs1Path) ?? defaultHostDir;
                AddScriptedM8Step(task.Id, M8ToolCatalog.RunPowerShell, new
                {
                    scriptPath = explicitPs1Path,
                    workingDirectory = Directory.Exists(psDir) ? psDir : defaultHostDir,
                    expectedEffects = $"Run PowerShell script '{Path.GetFileName(explicitPs1Path)}' and stream output."
                });
            }
            else
            {
                string psCommand = ExtractPowerShellCommandFromPrompt(prompt, lower);
                AddScriptedM8Step(task.Id, M8ToolCatalog.RunPowerShell, new
                {
                    command = psCommand,
                    workingDirectory = defaultHostDir,
                    expectedEffects = "Execute Windows PowerShell verification command and stream stdout/stderr."
                });
            }
        }

        return _store.RequireWorkTask(task.Id);
    }

    private void AddScriptedM8Step<TArgs>(string taskId, string toolName, TArgs argsObject)
    {
        JsonElement el = JsonSerializer.SerializeToElement(argsObject);
        string argsJson = el.GetRawText();
        bool isMutating = M8AutomationRuntime.IsMutatingM8ToolCall(toolName, el);
        WorkStepKind kind = M8AutomationRuntime.ClassifyM8WorkStepKind(toolName, el);
        string title = M8AutomationRuntime.BuildM8StepTitle(toolName, el);
        string? targetHint = el.ValueKind == JsonValueKind.Object
            ? (TryGetStringProp(el, "path") ?? TryGetStringProp(el, "url") ?? TryGetStringProp(el, "scriptPath") ?? TryGetStringProp(el, "workingDirectory") ?? TryGetStringProp(el, "hwnd"))
            : null;

        var payload = new M8PendingStepPayload(
            ToolName: toolName,
            ArgumentsJson: argsJson,
            IsMutating: isMutating,
            ScriptedM8Flow: true);

        _ = _store.AddWorkStep(taskId, new WorkStepDraft(
            Title: title,
            Kind: kind,
            TargetPath: targetHint,
            ArgumentsJson: M8AutomationRuntime.SerializePendingM8StepPayload(payload)));
    }

    private string ResolveDefaultScriptedHostDirectory(WorkspaceProject project)
    {
        if (!string.IsNullOrWhiteSpace(project.RootPath) && Directory.Exists(project.RootPath))
            return ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(project.RootPath));

        var allowedGrant = _store.ListHostAccessGrants(project.Id, includeRevoked: false)
            .FirstOrDefault(static g =>
                g.Decision == WorkGrantDecision.Allow &&
                g.ScopeKind == HostGrantScopeKind.Directory &&
                !string.IsNullOrWhiteSpace(g.ResolvedHostPath) &&
                g.ResolvedHostPath != "*" &&
                Directory.Exists(g.ResolvedHostPath));
        if (allowedGrant is not null)
            return allowedGrant.ResolvedHostPath;

        return Environment.CurrentDirectory;
    }

    private static string ResolveScriptedBrowserTargetUrl(string? prompt, string lower, bool isFullAcceptFlow)
    {
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            var urlMatch = HttpUrlTokenRegex.Match(prompt);
            if (urlMatch.Success)
            {
                return urlMatch.Value.TrimEnd('.', ',', ';');
            }
        }

        if (lower.Contains("/login", StringComparison.Ordinal) ||
            lower.Contains("signin", StringComparison.Ordinal) ||
            lower.Contains("sign-in", StringComparison.Ordinal) ||
            lower.Contains("password", StringComparison.Ordinal))
        {
            return "/login";
        }

        if (lower.Contains("/captcha", StringComparison.Ordinal) ||
            lower.Contains("captcha", StringComparison.Ordinal))
        {
            return "/captcha";
        }

        if (isFullAcceptFlow ||
            lower.Contains("/checkout", StringComparison.Ordinal) ||
            lower.Contains("checkout", StringComparison.Ordinal) ||
            lower.Contains("consequential", StringComparison.Ordinal) ||
            lower.Contains("submit", StringComparison.Ordinal))
        {
            return "/checkout";
        }

        return "/workspace-dashboard";
    }

    private static List<string> ExtractWindowsHostPaths(string? prompt)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(prompt))
            return results;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match m in QuotedWindowsPathRegex.Matches(prompt))
        {
            string val = m.Groups["path"].Success ? m.Groups["path"].Value : m.Groups["path2"].Value;
            val = val.Trim();
            if (val.Length > 0 && seen.Add(val))
                results.Add(val);
        }

        foreach (Match m in UnquotedWindowsPathRegex.Matches(prompt))
        {
            string val = m.Groups["path"].Value.TrimEnd('.', ',', ';', '!', '?');
            if (val.Length > 0 && seen.Add(val))
                results.Add(val);
        }

        return results;
    }

    private static string? ExtractHwndToken(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return null;

        var m = HwndHexTokenRegex.Match(prompt);
        if (!m.Success)
            return null;

        return m.Groups["dec"].Success ? m.Groups["dec"].Value.Trim() : m.Groups["hex"].Value.Trim();
    }

    private static string ExtractPowerShellCommandFromPrompt(string? prompt, string lower)
    {
        if (!string.IsNullOrWhiteSpace(prompt))
        {
            var codeMatch = BacktickCodeSpanRegex.Match(prompt);
            if (codeMatch.Success)
            {
                string candidate = codeMatch.Groups["code"].Value.Trim();
                if (!string.IsNullOrWhiteSpace(candidate) && !M8ToolCatalog.IsM8Tool(candidate))
                    return candidate;
            }
        }

        if (lower.Contains("long-running", StringComparison.Ordinal) ||
            lower.Contains("start-sleep", StringComparison.Ordinal))
        {
            return "Write-Output 'KITTEX_M8_PS_STARTED'; Start-Sleep -Seconds 15; Write-Output 'KITTEX_M8_PS_FINISHED'";
        }

        return "Write-Output 'KITTEX_M8_POWERSHELL_OK'";
    }

    private (string AssistantText, TokenUsage Usage, bool PausedForApproval) ExecuteRootlessGeneralWorkFlow(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        string effectivePrompt,
        WorkExecutionPolicy policy,
        WorkAgentRunRecord rootAgentRun,
        string? turnId,
        Action<WorkLiveStreamUpdate>? onProgress)
    {
        string scopeDesc = WorkspaceStore.IsGeneralWorkProject(project.Id)
            ? "general Work session (no project selected)"
            : $"project '{project.Name}' (no workspace folder configured)";
        string thinkingLine = $"Evaluating Work objective in {scopeDesc} under policy '{WorkAgentFormatters.FormatExecutionPolicy(policy)}'.";

        var reasoningSb = new StringBuilder(rootAgentRun.ReasoningTrace);
        AppendLine(reasoningSb, thinkingLine);

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var thinkingAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: $"act_think_{task.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: rootAgentRun.Id,
            SequenceOrder: 0,
            Kind: WorkActivityKind.Thinking,
            Title: "Thought for 1s",
            Summary: Truncate(thinkingLine, 96),
            BodyText: reasoningSb.ToString(),
            TargetPath: null,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "completed",
            IsCollapsedByDefault: true,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: null,
            CreatedUtc: 0,
            UpdatedUtc: now));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "thinking", Activity: thinkingAct));

        if (task.Steps.Count == 0)
        {
            var (noteStep, _) = _store.AddWorkStep(task.Id, new WorkStepDraft(
                Title: "Analyze objective and prepare Work response",
                Kind: WorkStepKind.Note,
                TargetPath: null,
                Description: Truncate(effectivePrompt, 120)));
            _ = _store.MarkStepNoteCompleted(noteStep.Id);
            task = _store.RequireWorkTask(task.Id);
        }

        _ = _store.UpsertWorkAgentRun(rootAgentRun with
        {
            ReasoningTrace = reasoningSb.ToString(),
            ToolOutputSummary = $"[note] Completed offline demo Work turn in {scopeDesc}.",
            InputTokens = 24,
            OutputTokens = 36,
            TotalTokens = 60,
            UpdatedUtc = now
        });

        string reply = $"Offline scripted demo completed Work objective in {scopeDesc}: \"{Truncate(effectivePrompt, 160)}\". Select an API or Codex model in the composer picker to run live multi-step tool and host execution.";
        return (reply, new TokenUsage(24, 36), false);
    }

    private static string? TryGetStringProp(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static string Truncate(string text, int maxChars) =>
        string.IsNullOrEmpty(text) || text.Length <= maxChars ? (text ?? "") : text[..(maxChars - 3)] + "...";
}
