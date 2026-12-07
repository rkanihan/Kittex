using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed class WorkCoordinator : IAsyncDisposable, IDisposable
{
    private readonly bool _ownsCommandRunner;
    private readonly Func<string, bool> _taskOrchestrationDelegate;
    private readonly ConcurrentDictionary<string, byte> _pausedTaskIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<CancellationTokenSource, string> _runningTaskTokens = new();
    private readonly ConcurrentDictionary<TaskCompletionSource, string> _inFlightTaskCancels = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<CodexApprovalDecision>> _liveApprovalWaiters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, Func<string, CancellationToken, Task>> _taskCancellationHandlers = new();
    private Func<WorkspaceProject, WorkTask, WorkStep, CancellationToken, Task<(bool Handled, bool Executed, bool Halted)>>? _m8StepResumeHandler;
    private int _disposed;

    public WorkCoordinator(
        WorkspaceStore store,
        WorkFileTools? fileTools = null,
        WorkCommandRunner? commandRunner = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        Store = store;
        FileTools = fileTools ?? new WorkFileTools(store);
        if (commandRunner is null)
        {
            CommandRunner = new WorkCommandRunner(store, FileTools);
            _ownsCommandRunner = true;
        }
        else
        {
            CommandRunner = commandRunner;
            _ownsCommandRunner = false;
        }

        _taskOrchestrationDelegate = IsTaskActivelyResuming;
        Store.RegisterTaskOrchestrationCheck(_taskOrchestrationDelegate);
        CommandRunner.SetTaskOrchestrationCheck(_taskOrchestrationDelegate);
    }

    public WorkspaceStore Store { get; }

    public WorkFileTools FileTools { get; }

    public WorkCommandRunner CommandRunner { get; }

    public IDisposable RegisterTaskCancellationHandler(Func<string, CancellationToken, Task> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var id = Guid.NewGuid();
        _taskCancellationHandlers[id] = handler;
        return new CancellationHandlerSubscription(_taskCancellationHandlers, id);
    }

    internal void SetM8StepResumeHandler(
        Func<WorkspaceProject, WorkTask, WorkStep, CancellationToken, Task<(bool Handled, bool Executed, bool Halted)>>? handler)
    {
        Volatile.Write(ref _m8StepResumeHandler, handler);
    }

    internal void ClearM8StepResumeHandler(
        Func<WorkspaceProject, WorkTask, WorkStep, CancellationToken, Task<(bool Handled, bool Executed, bool Halted)>> handler)
    {
        Interlocked.CompareExchange(ref _m8StepResumeHandler, null, handler);
    }

    private async Task NotifyTaskCancellationHandlersAsync(string taskId, CancellationToken cancellationToken)
    {
        foreach (var (_, handler) in _taskCancellationHandlers)
        {
            try
            {
                await handler(taskId, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort external operation cancellation hook; never block task cancellation.
            }
        }
    }

    private sealed class CancellationHandlerSubscription(
        ConcurrentDictionary<Guid, Func<string, CancellationToken, Task>> map,
        Guid id) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                map.TryRemove(id, out _);
            }
        }
    }

    // ==================== Task Pause & Cancel (m5-plan, m5-cancel) ====================

    public WorkTask PauseTask(string taskId)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var task = Store.RequireWorkTask(taskId);

        if (task.Status is WorkTaskStatus.Completed or WorkTaskStatus.Cancelled)
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Cannot pause task '{task.Id}' while its status is '{WorkFormatters.FormatTaskStatus(task.Status)}'.");
        }

        _pausedTaskIds[task.Id] = 1;
        var updated = Store.SetWorkTaskStatus(
            taskId: task.Id,
            status: WorkTaskStatus.Paused,
            historyEventKind: "task_paused",
            historySummary: "Task paused at step boundary.");
        if (updated.Status == WorkTaskStatus.Cancelled)
        {
            _pausedTaskIds.TryRemove(task.Id, out _);
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Cannot pause task '{task.Id}' while its status is 'cancelled'.");
        }

        return updated;
    }

    public async Task<WorkCancelResult> CancelTaskAsync(
        string taskId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var task = Store.RequireWorkTask(taskId);

        var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _inFlightTaskCancels[cancelTcs] = task.Id;

        try
        {
            _pausedTaskIds.TryRemove(task.Id, out _);
            var preCancelCompletionTasks = CommandRunner.BeginCancelTaskCommands(task.Id);
            SignalRunningTaskTokens(task.Id);
            if (!_taskCancellationHandlers.IsEmpty)
            {
                await NotifyTaskCancellationHandlersAsync(task.Id, cancellationToken).ConfigureAwait(false);
            }

            var (stoppedProcess, cmdCancelledStepIds) = await CommandRunner
                .CompleteCancelTaskCommandsAsync(task.Id, preCancelCompletionTasks, cancellationToken)
                .ConfigureAwait(false);

            WorkTask updatedTask;
            IReadOnlyList<string> cancelledStepIds;
            IReadOnlyList<string> stagingFilesToDelete;

            lock (Store.WorkMutationGate)
            {
                (updatedTask, cancelledStepIds, stagingFilesToDelete) = Store.FinalizeTaskCancellation(
                    task.Id,
                    cmdCancelledStepIds);

                foreach (string stagingFile in stagingFilesToDelete)
                {
                    WorkFileTools.TryDeleteFileBestEffort(stagingFile);
                }
            }

            SignalRunningTaskTokens(task.Id);
            if (!_taskCancellationHandlers.IsEmpty)
            {
                await NotifyTaskCancellationHandlersAsync(task.Id, cancellationToken).ConfigureAwait(false);
                updatedTask = Store.RequireWorkTask(task.Id);
            }

            if (CommandRunner.HasActiveCommandForTask(task.Id))
            {
                var (lateStopped, _) = await CommandRunner
                    .CancelTaskCommandsAsync(task.Id, cancellationToken)
                    .ConfigureAwait(false);
                if (lateStopped)
                {
                    stoppedProcess = true;
                    updatedTask = Store.RequireWorkTask(task.Id);
                }
            }

            foreach (var approval in updatedTask.Approvals)
            {
                if (_liveApprovalWaiters.TryRemove(approval.Id, out var waiter))
                {
                    waiter.TrySetResult(approval.Decision ?? CodexApprovalDecision.Cancel);
                }
            }

            return new WorkCancelResult(updatedTask, cancelledStepIds, stoppedProcess);
        }
        finally
        {
            _inFlightTaskCancels.TryRemove(cancelTcs, out _);
            cancelTcs.TrySetResult();
        }
    }

    // ==================== Crash Reconciliation & At-Most-Once Resume (m5-resume) ====================

    public WorkReconciliationReport ReconcileTask(string taskId)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var task = Store.RequireWorkTask(taskId);
        if (task.Status == WorkTaskStatus.Cancelled)
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Cannot reconcile task '{task.Id}' while its status is 'cancelled'.");
        }

        lock (Store.WorkMutationGate)
        {
            _ = Store.ReconcileOrphanedM8State(task.ProjectId, task.Id);
            ReconcileCompletedOrExecutedM8StepsBeforeTaskReconciliation(task);

            var (report, stagingFilesToDelete) = Store.ApplyTaskReconciliation(
                taskId: task.Id,
                scopedFilePathResolver: static (root, relPath) =>
                    WorkFileTools.ResolveWorkScopedPath(root, relPath, allowRootItself: false),
                hasActiveTaskCommand: CommandRunner.HasActiveCommandForTask(task.Id));

            foreach (string stagingFile in stagingFilesToDelete)
            {
                WorkFileTools.TryDeleteFileBestEffort(stagingFile);
            }

            if (report.Task.Status != WorkTaskStatus.AwaitingApproval)
            {
                _ = Store.ReconcileAgenticWorkState(report.Task.ProjectId, report.Task.Id);
            }
            else
            {
                _ = Store.ReconcileOrphanedRunningAgentRuns(report.Task.ProjectId);
            }

            _ = Store.ReconcileOrphanedM8State(report.Task.ProjectId, report.Task.Id);
            return report;
        }
    }

    private void ReconcileCompletedOrExecutedM8StepsBeforeTaskReconciliation(WorkTask task)
    {
        var currentTask = Store.RequireWorkTask(task.Id);
        IReadOnlyList<HostActionJournalRecord>? journals = null;
        IReadOnlyList<ComputerUseTraceRecord>? traces = null;

        foreach (var step in currentTask.Steps)
        {
            if (step.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
                continue;

            if (step.ExecutionCount >= 1)
            {
                _ = Store.TransitionConnectorWorkStep(
                    stepId: step.Id,
                    status: WorkStepStatus.Completed,
                    outcomeSummary: string.IsNullOrWhiteSpace(step.OutcomeSummary)
                        ? "Reconciled step with ExecutionCount >= 1 without re-executing."
                        : step.OutcomeSummary,
                    resultSha256: step.ResultSha256,
                    incrementExecutionCount: false,
                    historyEventKind: "step_reconciled_at_most_once");
                continue;
            }

            journals ??= Store.ListHostActionJournal(task.ProjectId, task.Id, limit: 200);
            M8AutomationRuntime.TryParsePendingM8StepPayload(step.ArgumentsJson, out var m8Payload);

            var completedJournal = journals.FirstOrDefault(j =>
                string.Equals(j.Status, "completed", StringComparison.OrdinalIgnoreCase) &&
                (string.Equals(j.StepId, step.Id, StringComparison.Ordinal) ||
                 string.Equals(j.OperationId, step.OperationId, StringComparison.Ordinal) ||
                 (!string.IsNullOrWhiteSpace(m8Payload?.JournalId) && string.Equals(j.Id, m8Payload.JournalId, StringComparison.Ordinal))));

            if (completedJournal is not null)
            {
                _ = Store.TransitionConnectorWorkStep(
                    stepId: step.Id,
                    status: WorkStepStatus.Completed,
                    outcomeSummary: string.IsNullOrWhiteSpace(completedJournal.Summary)
                        ? $"Reconciled completed host {completedJournal.ActionKind} action."
                        : completedJournal.Summary,
                    resultSha256: completedJournal.ResultSha256 ?? completedJournal.SourceSha256,
                    incrementExecutionCount: true,
                    historyEventKind: "m8_host_step_reconciled",
                    approvalOrGrantId: completedJournal.GrantId);
                continue;
            }

            if (!string.IsNullOrWhiteSpace(m8Payload?.TraceId))
            {
                traces ??= Store.ListComputerUseTraces(task.ProjectId, task.Id, limit: 200);
                var completedTrace = traces.FirstOrDefault(t =>
                    string.Equals(t.Id, m8Payload.TraceId, StringComparison.Ordinal) &&
                    string.Equals(t.Status, "completed", StringComparison.OrdinalIgnoreCase));
                if (completedTrace is not null)
                {
                    _ = Store.TransitionConnectorWorkStep(
                        stepId: step.Id,
                        status: WorkStepStatus.Completed,
                        outcomeSummary: completedTrace.Summary,
                        resultSha256: completedTrace.ScreenshotSha256,
                        incrementExecutionCount: true,
                        historyEventKind: "m8_cu_step_reconciled");
                }
            }
        }
    }

    public async Task<WorkResumeResult> ResumeTaskAsync(
        string taskId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var initialTask = Store.RequireWorkTask(taskId);
        if (initialTask.Status == WorkTaskStatus.Cancelled)
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Cannot resume task '{initialTask.Id}' while its status is 'cancelled'.");
        }

        string trimmedTaskId = initialTask.Id;
        _pausedTaskIds.TryRemove(trimmedTaskId, out _);

        using var taskRunCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _runningTaskTokens[taskRunCts] = trimmedTaskId;

        WorkReconciliationReport? reconciliation = null;
        var executedStepIds = new List<string>();
        var skippedStepIds = new List<string>();
        string? haltedStepId = null;
        WorkStep? activeStep = null;

        try
        {
            if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
            {
                await WaitForInFlightTaskCancelsAsync(trimmedTaskId).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                var earlyCancelledTask = Store.RequireWorkTask(trimmedTaskId);
                if (earlyCancelledTask.Status == WorkTaskStatus.Cancelled)
                {
                    string? earlyHaltedId = earlyCancelledTask.Steps
                        .FirstOrDefault(static s => s.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied))
                        ?.Id;
                    return new WorkResumeResult(
                        Reconciliation: BuildFallbackReconciliationReport(earlyCancelledTask),
                        ExecutedStepIds: executedStepIds,
                        SkippedStepIds: skippedStepIds,
                        HaltedStepId: earlyHaltedId,
                        Task: earlyCancelledTask);
                }

                if (Volatile.Read(ref _disposed) != 0 || taskRunCts.IsCancellationRequested)
                {
                    Store.MarkRunningTaskInterrupted(trimmedTaskId, null);
                    var earlyInterruptedTask = Store.RequireWorkTask(trimmedTaskId);
                    string? earlyHaltedId = earlyInterruptedTask.Steps
                        .FirstOrDefault(static s => s.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                        ?.Id;
                    return new WorkResumeResult(
                        Reconciliation: BuildFallbackReconciliationReport(earlyInterruptedTask),
                        ExecutedStepIds: executedStepIds,
                        SkippedStepIds: skippedStepIds,
                        HaltedStepId: earlyHaltedId,
                        Task: earlyInterruptedTask);
                }
            }

            reconciliation = ReconcileTask(trimmedTaskId);
            var project = Store.RequireProject(reconciliation.Task.ProjectId);

            bool hasRemainingWork = reconciliation.Task.Steps.Any(
                s => s.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled));

            if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
            {
                haltedStepId = reconciliation.Task.Steps
                    .FirstOrDefault(static s => s.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied))
                    ?.Id;
            }
            else if (hasRemainingWork)
            {
                var runningTask = Store.SetWorkTaskStatus(
                    trimmedTaskId,
                    WorkTaskStatus.Running,
                    historyEventKind: "task_resumed",
                    historySummary: "Resumed task execution after reconciliation.");
                if (runningTask.Status == WorkTaskStatus.Cancelled)
                {
                    haltedStepId = runningTask.Steps
                        .FirstOrDefault(static s => s.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied))
                        ?.Id;
                }
            }

            if (haltedStepId is null)
            {
                foreach (var stepSnapshot in reconciliation.Task.Steps)
                {
                    if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                    {
                        haltedStepId = stepSnapshot.Id;
                        break;
                    }

                    if (_pausedTaskIds.TryRemove(trimmedTaskId, out _))
                    {
                        if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                        {
                            haltedStepId = stepSnapshot.Id;
                            break;
                        }

                        Store.SetWorkTaskStatus(
                            trimmedTaskId,
                            WorkTaskStatus.Paused,
                            historyEventKind: "task_paused",
                            historySummary: $"Task paused before step #{stepSnapshot.Ordinal} ('{stepSnapshot.Title}').");
                        haltedStepId = stepSnapshot.Id;
                        break;
                    }

                    var step = Store.RequireWorkStep(stepSnapshot.Id);
                    if (step.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
                    {
                        if (step.Status == WorkStepStatus.Cancelled &&
                            IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                        {
                            haltedStepId = step.Id;
                            break;
                        }

                        skippedStepIds.Add(step.Id);
                        continue;
                    }

                    if (step.ExecutionCount >= 1)
                    {
                        _ = Store.TransitionConnectorWorkStep(
                            stepId: step.Id,
                            status: WorkStepStatus.Completed,
                            outcomeSummary: string.IsNullOrWhiteSpace(step.OutcomeSummary)
                                ? "Skipped re-execution because step already executed once."
                                : step.OutcomeSummary,
                            resultSha256: step.ResultSha256,
                            incrementExecutionCount: false,
                            historyEventKind: "step_at_most_once_guard");
                        skippedStepIds.Add(step.Id);
                        continue;
                    }

                    if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                    {
                        haltedStepId = step.Id;
                        break;
                    }

                    activeStep = step;

                    if (Volatile.Read(ref _m8StepResumeHandler) is { } m8Handler)
                    {
                        var (m8Handled, m8Executed, m8Halted) = await m8Handler(
                            project,
                            reconciliation.Task,
                            step,
                            taskRunCts.Token).ConfigureAwait(false);
                        if (m8Handled)
                        {
                            if (m8Executed)
                                executedStepIds.Add(step.Id);
                            if (m8Halted)
                                haltedStepId = step.Id;
                            activeStep = null;
                            if (haltedStepId is not null)
                                break;
                            continue;
                        }
                    }

                    switch (step.Kind)
                    {
                        case WorkStepKind.Note:
                        {
                            if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken) ||
                                !Store.MarkStepNoteCompleted(step.Id))
                            {
                                haltedStepId = step.Id;
                                break;
                            }

                            executedStepIds.Add(step.Id);
                            break;
                        }

                        case WorkStepKind.Read:
                        {
                            var (readPath, readMode, maxBytes) = ParseReadStepArguments(step);
                            var grantCheck = FileTools.CheckGrant(
                                projectId: project.Id,
                                capability: WorkCapability.Read,
                                targetPath: readPath,
                                operationId: step.OperationId,
                                allowReadForSearch: false,
                                taskId: trimmedTaskId,
                                stepId: step.Id);

                            if (!grantCheck.Allowed || grantCheck.Grant is null)
                            {
                                if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                                {
                                    haltedStepId = step.Id;
                                    break;
                                }

                                if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                                {
                                    Store.RecordStepPermissionDenied(step.Id, step.OperationId, "read");
                                    Store.SetWorkTaskStatus(trimmedTaskId, WorkTaskStatus.Failed, "task_halted", $"Halted: read denied on '{readPath}'.");
                                }
                                else
                                {
                                    Store.MarkStepAndTaskAwaitingApproval(
                                        trimmedTaskId,
                                        step.Id,
                                        $"Awaiting read grant for '{readPath}'.");
                                }

                                haltedStepId = step.Id;
                                break;
                            }

                            if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                            {
                                haltedStepId = step.Id;
                                break;
                            }

                            FileTools.ReadProjectPath(
                                projectId: project.Id,
                                path: readPath,
                                mode: readMode,
                                taskId: trimmedTaskId,
                                stepId: step.Id,
                                operationId: step.OperationId,
                                explicitGrantId: grantCheck.Grant.Id,
                                maxBytes: maxBytes);

                            executedStepIds.Add(step.Id);
                            break;
                        }

                        case WorkStepKind.Search:
                        {
                            var (searchQuery, searchPrefix, searchLimit) = ParseSearchStepArguments(step);
                            var grantCheck = FileTools.CheckGrant(
                                projectId: project.Id,
                                capability: WorkCapability.Search,
                                targetPath: searchPrefix,
                                operationId: step.OperationId,
                                allowReadForSearch: true,
                                taskId: trimmedTaskId,
                                stepId: step.Id);

                            if (!grantCheck.Allowed || grantCheck.Grant is null)
                            {
                                if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                                {
                                    haltedStepId = step.Id;
                                    break;
                                }

                                if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                                {
                                    Store.RecordStepPermissionDenied(step.Id, step.OperationId, "search");
                                    Store.SetWorkTaskStatus(trimmedTaskId, WorkTaskStatus.Failed, "task_halted", $"Halted: search denied on '{searchPrefix}'.");
                                }
                                else
                                {
                                    Store.MarkStepAndTaskAwaitingApproval(
                                        trimmedTaskId,
                                        step.Id,
                                        $"Awaiting search grant for '{searchPrefix}'.");
                                }

                                haltedStepId = step.Id;
                                break;
                            }

                            if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                            {
                                haltedStepId = step.Id;
                                break;
                            }

                            await FileTools.SearchProjectAsync(
                                projectId: project.Id,
                                query: searchQuery,
                                pathPrefix: searchPrefix,
                                taskId: trimmedTaskId,
                                stepId: step.Id,
                                operationId: step.OperationId,
                                explicitGrantId: grantCheck.Grant.Id,
                                limit: searchLimit,
                                cancellationToken: taskRunCts.Token).ConfigureAwait(false);

                            executedStepIds.Add(step.Id);
                            break;
                        }

                        case WorkStepKind.Write:
                        {
                            if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                            {
                                haltedStepId = step.Id;
                                break;
                            }

                            var staged = FindOrAutoStageStepChange(project.Id, trimmedTaskId, step);
                            if (staged is null)
                            {
                                if (!IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                                {
                                    Store.MarkStepAndTaskAwaitingApproval(
                                        trimmedTaskId,
                                        step.Id,
                                        $"Awaiting staged diff and write approval for step '{step.Title}'.");
                                }

                                haltedStepId = step.Id;
                                break;
                            }

                            var grantCheck = FileTools.CheckGrant(
                                projectId: project.Id,
                                capability: WorkCapability.Write,
                                targetPath: staged.RelativePath,
                                operationId: staged.OperationId,
                                allowReadForSearch: false,
                                taskId: staged.TaskId ?? trimmedTaskId,
                                stepId: staged.StepId ?? step.Id);

                            if (!grantCheck.Allowed || grantCheck.Grant is null)
                            {
                                if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                                {
                                    haltedStepId = step.Id;
                                    break;
                                }

                                if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                                {
                                    Store.RecordStepPermissionDenied(step.Id, staged.OperationId, "write");
                                    Store.SetWorkTaskStatus(trimmedTaskId, WorkTaskStatus.Failed, "task_halted", $"Halted: write denied on '{staged.RelativePath}'.");
                                }
                                else
                                {
                                    Store.MarkStepAndTaskAwaitingApproval(
                                        trimmedTaskId,
                                        step.Id,
                                        $"Awaiting write grant for '{staged.RelativePath}'.");
                                }

                                haltedStepId = step.Id;
                                break;
                            }

                            if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                            {
                                haltedStepId = step.Id;
                                break;
                            }

                            FileTools.CommitStagedChange(staged.Id, grantCheck.Grant.Id);
                            executedStepIds.Add(step.Id);
                            break;
                        }

                        case WorkStepKind.Command:
                        {
                            if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                            {
                                haltedStepId = step.Id;
                                break;
                            }

                            var preview = FindOrAutoCreateCommandPreview(project.Id, trimmedTaskId, step);
                            if (preview is null)
                            {
                                if (!IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                                {
                                    Store.MarkStepAndTaskAwaitingApproval(
                                        trimmedTaskId,
                                        step.Id,
                                        $"Awaiting command preview and approval for step '{step.Title}'.");
                                }

                                haltedStepId = step.Id;
                                break;
                            }

                            var grantCheck = FileTools.CheckGrant(
                                projectId: project.Id,
                                capability: WorkCapability.Command,
                                targetPath: preview.WorkingDirectory,
                                operationId: preview.OperationId,
                                allowReadForSearch: false,
                                taskId: preview.TaskId ?? trimmedTaskId,
                                stepId: preview.StepId ?? step.Id);

                            if (!grantCheck.Allowed || grantCheck.Grant is null)
                            {
                                if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                                {
                                    haltedStepId = step.Id;
                                    break;
                                }

                                if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                                {
                                    Store.RecordStepPermissionDenied(step.Id, preview.OperationId, "command");
                                    Store.SetWorkTaskStatus(trimmedTaskId, WorkTaskStatus.Failed, "task_halted", $"Halted: command denied for '{preview.CommandDisplay}'.");
                                }
                                else
                                {
                                    Store.MarkStepAndTaskAwaitingApproval(
                                        trimmedTaskId,
                                        step.Id,
                                        $"Awaiting command grant for '{preview.CommandDisplay}'.");
                                }

                                haltedStepId = step.Id;
                                break;
                            }

                            if (IsTaskCancelledOrStopping(trimmedTaskId, taskRunCts, cancellationToken))
                            {
                                haltedStepId = step.Id;
                                break;
                            }

                            var cmdResult = await CommandRunner
                                .RunForOrchestratorAsync(preview.CommandRunId, grantCheck.Grant.Id, taskRunCts.Token)
                                .ConfigureAwait(false);

                            if (cmdResult.Status == WorkCommandStatus.Completed)
                            {
                                executedStepIds.Add(step.Id);
                            }
                            else
                            {
                                haltedStepId = step.Id;

                                if (cancellationToken.IsCancellationRequested)
                                {
                                    Store.MarkRunningTaskInterrupted(trimmedTaskId, step.Id);
                                    throw new OperationCanceledException(cancellationToken);
                                }

                                if (cmdResult.Cancelled ||
                                    cmdResult.Status == WorkCommandStatus.Interrupted ||
                                    taskRunCts.IsCancellationRequested ||
                                    Volatile.Read(ref _disposed) != 0 ||
                                    HasInFlightTaskCancel(trimmedTaskId))
                                {
                                    await WaitForInFlightTaskCancelsAsync(trimmedTaskId).ConfigureAwait(false);
                                    if (cancellationToken.IsCancellationRequested)
                                    {
                                        Store.MarkRunningTaskInterrupted(trimmedTaskId, step.Id);
                                        throw new OperationCanceledException(cancellationToken);
                                    }

                                    var latestAfterStop = Store.RequireWorkTask(trimmedTaskId);
                                    if (latestAfterStop.Status == WorkTaskStatus.Cancelled)
                                    {
                                        break;
                                    }

                                    if (cmdResult.Status == WorkCommandStatus.Interrupted ||
                                        Volatile.Read(ref _disposed) != 0 ||
                                        (taskRunCts.IsCancellationRequested && !cmdResult.Cancelled))
                                    {
                                        Store.MarkRunningTaskInterrupted(trimmedTaskId, step.Id);
                                        break;
                                    }
                                }

                                var haltedTaskStatus = cmdResult.Cancelled
                                    ? WorkTaskStatus.Cancelled
                                    : WorkTaskStatus.Failed;
                                if (Store.RequireWorkTask(trimmedTaskId).Status != WorkTaskStatus.Cancelled)
                                {
                                    Store.SetWorkTaskStatus(
                                        trimmedTaskId,
                                        haltedTaskStatus,
                                        historyEventKind: "task_halted",
                                        historySummary: $"Task halted at command step '{step.Title}' ({WorkFormatters.FormatCommandStatus(cmdResult.Status)}).");
                                }
                            }

                            break;
                        }
                    }

                    activeStep = null;

                    if (haltedStepId is not null)
                        break;
                }
            }

            if (!cancellationToken.IsCancellationRequested &&
                (taskRunCts.IsCancellationRequested || HasInFlightTaskCancel(trimmedTaskId)))
            {
                await WaitForInFlightTaskCancelsAsync(trimmedTaskId).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            var finalTask = Store.RequireWorkTask(trimmedTaskId);
            if (haltedStepId is not null &&
                finalTask.Status == WorkTaskStatus.Running &&
                (Volatile.Read(ref _disposed) != 0 || taskRunCts.IsCancellationRequested))
            {
                Store.MarkRunningTaskInterrupted(trimmedTaskId, haltedStepId);
                finalTask = Store.RequireWorkTask(trimmedTaskId);
            }
            else if (haltedStepId is null && finalTask.Status != WorkTaskStatus.Cancelled)
            {
                finalTask = Store.SetWorkTaskStatus(
                    trimmedTaskId,
                    WorkTaskStatus.Completed,
                    historyEventKind: "task_completed",
                    historySummary: $"Completed task '{finalTask.Title}'.");
            }

            return new WorkResumeResult(
                Reconciliation: reconciliation,
                ExecutedStepIds: executedStepIds,
                SkippedStepIds: skippedStepIds,
                HaltedStepId: haltedStepId,
                Task: finalTask);
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            await WaitForInFlightTaskCancelsAsync(trimmedTaskId).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                Store.MarkRunningTaskInterrupted(trimmedTaskId, activeStep?.Id ?? haltedStepId);
                throw new OperationCanceledException(cancellationToken);
            }

            var taskAfterDispose = Store.RequireWorkTask(trimmedTaskId);
            if (taskAfterDispose.Status != WorkTaskStatus.Cancelled)
            {
                Store.MarkRunningTaskInterrupted(trimmedTaskId, activeStep?.Id ?? haltedStepId);
                taskAfterDispose = Store.RequireWorkTask(trimmedTaskId);
            }

            return new WorkResumeResult(
                Reconciliation: reconciliation ?? BuildFallbackReconciliationReport(taskAfterDispose),
                ExecutedStepIds: executedStepIds,
                SkippedStepIds: skippedStepIds,
                HaltedStepId: activeStep?.Id ?? haltedStepId,
                Task: taskAfterDispose);
        }
        catch (WorkspaceException ex)
        {
            if (!cancellationToken.IsCancellationRequested &&
                (taskRunCts.IsCancellationRequested ||
                 HasInFlightTaskCancel(trimmedTaskId) ||
                 Store.GetWorkTask(trimmedTaskId) is { Status: WorkTaskStatus.Cancelled }))
            {
                await WaitForInFlightTaskCancelsAsync(trimmedTaskId).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                var taskAfterCancel = Store.RequireWorkTask(trimmedTaskId);
                if (taskAfterCancel.Status == WorkTaskStatus.Cancelled)
                {
                    return new WorkResumeResult(
                        Reconciliation: reconciliation ?? BuildFallbackReconciliationReport(taskAfterCancel),
                        ExecutedStepIds: executedStepIds,
                        SkippedStepIds: skippedStepIds,
                        HaltedStepId: activeStep?.Id ?? haltedStepId,
                        Task: taskAfterCancel);
                }
            }

            Store.RecordStepExecutionFailedAndHaltTask(
                taskId: trimmedTaskId,
                stepId: activeStep?.Id,
                operationId: activeStep?.OperationId,
                errorCode: ex.ErrorCode,
                errorMessage: ex.Message);
            throw;
        }
        catch (OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                Store.MarkRunningTaskInterrupted(trimmedTaskId, activeStep?.Id ?? haltedStepId);
                throw;
            }

            await WaitForInFlightTaskCancelsAsync(trimmedTaskId).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested)
            {
                Store.MarkRunningTaskInterrupted(trimmedTaskId, activeStep?.Id ?? haltedStepId);
                throw;
            }

            var taskAfterInternalCancel = Store.RequireWorkTask(trimmedTaskId);
            if (taskAfterInternalCancel.Status == WorkTaskStatus.Cancelled)
            {
                return new WorkResumeResult(
                    Reconciliation: reconciliation ?? BuildFallbackReconciliationReport(taskAfterInternalCancel),
                    ExecutedStepIds: executedStepIds,
                    SkippedStepIds: skippedStepIds,
                    HaltedStepId: activeStep?.Id ?? haltedStepId,
                    Task: taskAfterInternalCancel);
            }

            Store.MarkRunningTaskInterrupted(trimmedTaskId, activeStep?.Id ?? haltedStepId);
            var taskAfterInterrupt = Store.RequireWorkTask(trimmedTaskId);
            return new WorkResumeResult(
                Reconciliation: reconciliation ?? BuildFallbackReconciliationReport(taskAfterInterrupt),
                ExecutedStepIds: executedStepIds,
                SkippedStepIds: skippedStepIds,
                HaltedStepId: activeStep?.Id ?? haltedStepId,
                Task: taskAfterInterrupt);
        }
        finally
        {
            _runningTaskTokens.TryRemove(taskRunCts, out _);
        }
    }

    // ==================== Codex Provider-Native Approvals Bridge (m5-approvals) ====================

    public WorkApprovalRecord CreatePendingApproval(
        string projectId,
        string taskId,
        string? stepId,
        CodexApprovalRequest request,
        WorkApprovalSource source = WorkApprovalSource.CodexNative)
    {
        ArgumentNullException.ThrowIfNull(request);
        var project = Store.RequireProject(projectId);
        var task = Store.RequireWorkTask(taskId);
        if (!string.Equals(task.ProjectId, project.Id, StringComparison.Ordinal))
            throw new WorkspaceValidationException("invalid_argument", $"Task '{task.Id}' does not belong to project '{project.Id}'.");

        var pending = Store.InsertPendingWorkApproval(project.Id, task.Id, stepId, source, request);
        _liveApprovalWaiters[pending.Id] = new TaskCompletionSource<CodexApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        return pending;
    }

    public async Task<CodexApprovalDecision> WaitForApprovalDecisionAsync(
        string approvalId,
        CancellationToken cancellationToken = default)
    {
        var existing = Store.RequireWorkApproval(approvalId);
        if (existing.Status == WorkApprovalStatus.Resolved && existing.Decision is { } resolvedDecision)
            return resolvedDecision;

        var waiter = _liveApprovalWaiters.GetOrAdd(
            existing.Id,
            static _ => new TaskCompletionSource<CodexApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously));

        var recheck = Store.RequireWorkApproval(existing.Id);
        if (recheck.Status == WorkApprovalStatus.Resolved && recheck.Decision is { } racedDecision)
        {
            _liveApprovalWaiters.TryRemove(existing.Id, out _);
            return racedDecision;
        }

        return await waiter.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<CodexApprovalDecision> HandleCodexApprovalInTaskAsync(
        string projectId,
        string taskId,
        string? stepId,
        CodexApprovalRequest request,
        Func<WorkApprovalRecord, CancellationToken, Task<CodexApprovalDecision>>? decisionResolver = null,
        CodexApprovalDecision fallbackDecision = CodexApprovalDecision.Decline,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        WorkApprovalRecord pending;
        try
        {
            pending = CreatePendingApproval(projectId, taskId, stepId, request, WorkApprovalSource.CodexNative);
        }
        catch (WorkspaceValidationException ex) when (ex.ErrorCode == "invalid_step_state")
        {
            return CodexApprovalDecision.Cancel;
        }

        try
        {
            CodexApprovalDecision decision = decisionResolver is not null
                ? await decisionResolver(pending, cancellationToken).ConfigureAwait(false)
                : fallbackDecision;

            var latest = Store.RequireWorkApproval(pending.Id);
            if (latest.Status == WorkApprovalStatus.Resolved && latest.Decision is { } existingDecision)
            {
                decision = existingDecision;
            }
            else
            {
                try
                {
                    Store.ResolveWorkApproval(pending.Id, decision);
                }
                catch (WorkspaceValidationException ex) when (ex.ErrorCode == "invalid_step_state")
                {
                    decision = CodexApprovalDecision.Cancel;
                }
            }

            if (_liveApprovalWaiters.TryRemove(pending.Id, out var waiter))
                waiter.TrySetResult(decision);

            return decision;
        }
        catch (OperationCanceledException)
        {
            try
            {
                var latest = Store.GetWorkApproval(pending.Id);
                if (latest is { Status: WorkApprovalStatus.Pending })
                {
                    Store.ResolveWorkApproval(pending.Id, CodexApprovalDecision.Cancel);
                }
            }
            catch (Exception)
            {
            }

            if (_liveApprovalWaiters.TryRemove(pending.Id, out var cancelWaiter))
                cancelWaiter.TrySetResult(CodexApprovalDecision.Cancel);

            throw;
        }
        finally
        {
            _liveApprovalWaiters.TryRemove(pending.Id, out _);
        }
    }

    public WorkApprovalRecord DecideApproval(string approvalId, string decision) =>
        DecideApproval(approvalId, WorkFormatters.ParseCodexApprovalDecision(decision));

    public WorkApprovalRecord DecideApproval(string approvalId, CodexApprovalDecision decision)
    {
        var existing = Store.RequireWorkApproval(approvalId);
        var updated = Store.ResolveWorkApproval(existing.Id, decision);
        if (_liveApprovalWaiters.TryRemove(existing.Id, out var waiter))
        {
            waiter.TrySetResult(decision);
        }

        return updated;
    }

    public IReadOnlyList<WorkApprovalRecord> ListApprovals(string taskId) =>
        Store.ListWorkApprovals(taskId);

    public async Task<CodexWorkTurnResult> RunCodexTurnInTaskAsync(
        string projectId,
        string taskId,
        string? stepId,
        ICodexRpcTransport transport,
        string prompt,
        Func<WorkApprovalRecord, CancellationToken, Task<CodexApprovalDecision>>? decisionResolver = null,
        CodexApprovalDecision defaultDecision = CodexApprovalDecision.Decline,
        string? model = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(transport);

        if (string.IsNullOrWhiteSpace(prompt))
            throw new WorkspaceValidationException("invalid_argument", "Codex turn prompt is required.");

        var project = Store.RequireProject(projectId);
        var task = Store.RequireWorkTask(taskId);
        if (!string.Equals(task.ProjectId, project.Id, StringComparison.Ordinal))
            throw new WorkspaceValidationException("invalid_argument", $"Task '{task.Id}' does not belong to project '{project.Id}'.");
        if (task.Status == WorkTaskStatus.Cancelled)
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Cannot execute Codex turn in task '{task.Id}' while its status is 'cancelled'.");
        }

        string? normalizedStepId = null;
        if (!string.IsNullOrWhiteSpace(stepId))
        {
            var step = Store.RequireWorkStep(stepId);
            if (!string.Equals(step.TaskId, task.Id, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Step '{step.Id}' does not belong to task '{task.Id}'.");
            if (step.Status == WorkStepStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot execute Codex turn on cancelled step '{step.Id}'.");
            }
            normalizedStepId = step.Id;
        }

        string? workingDir = string.IsNullOrWhiteSpace(project.RootPath)
            ? null
            : ScopedFileExplorer.ValidateAndCanonicalizeRoot(project.RootPath);

        var turnApprovalIds = new ConcurrentQueue<string>();

        await using var client = new CodexAppServerClient(
            transport: transport,
            approvalHandler: async (request, ct) =>
            {
                string? capturedId = null;
                var resolved = await HandleCodexApprovalInTaskAsync(
                    projectId: project.Id,
                    taskId: task.Id,
                    stepId: normalizedStepId,
                    request: request,
                    decisionResolver: async (pendingRec, innerCt) =>
                    {
                        capturedId = pendingRec.Id;
                        return decisionResolver is not null
                            ? await decisionResolver(pendingRec, innerCt).ConfigureAwait(false)
                            : defaultDecision;
                    },
                    fallbackDecision: defaultDecision,
                    cancellationToken: ct).ConfigureAwait(false);

                if (capturedId is not null)
                    turnApprovalIds.Enqueue(capturedId);

                return resolved;
            });

        var assistantText = new StringBuilder();
        TokenUsage? latestUsage = null;
        string? codexThreadId = null;

        try
        {
            await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            codexThreadId = await client.StartThreadAsync(
                model: model,
                workingDirectory: workingDir,
                approvalPolicy: "untrusted",
                cancellationToken: cancellationToken).ConfigureAwait(false);

            object[] inputItems =
            [
                new
                {
                    type = "text",
                    text = prompt,
                    text_elements = Array.Empty<object>()
                }
            ];

            await foreach (var ev in client.StreamTurnAsync(
                threadId: codexThreadId,
                inputItems: inputItems,
                model: model,
                workingDirectory: workingDir,
                approvalPolicy: "untrusted",
                cancellationToken: cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(ev.Delta))
                    assistantText.Append(ev.Delta);
                if (ev.Usage is not null)
                    latestUsage = ev.Usage;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            int approvalCount = new HashSet<string>(turnApprovalIds, StringComparer.Ordinal).Count;
            try
            {
                if (Store.GetWorkTask(task.Id) is { Status: not WorkTaskStatus.Cancelled })
                {
                    Store.AppendWorkHistoryEvent(
                        taskId: task.Id,
                        eventKind: "codex_turn_failed",
                        status: "failed",
                        summary: $"Codex turn failed: {ex.Message}",
                        stepId: normalizedStepId,
                        detailsJson: JsonSerializer.Serialize(new
                        {
                            codexThreadId,
                            approvalCount,
                            errorType = ex.GetType().Name,
                            errorMessage = ex.Message
                        }));
                }
            }
            catch (Exception)
            {
            }

            throw;
        }

        var idSet = new HashSet<string>(turnApprovalIds, StringComparer.Ordinal);
        var allTaskApprovals = Store.ListWorkApprovals(task.Id);
        var turnApprovals = allTaskApprovals.Where(a => idSet.Contains(a.Id)).ToList();

        if (Store.GetWorkTask(task.Id) is { Status: not WorkTaskStatus.Cancelled })
        {
            try
            {
                Store.AppendWorkHistoryEvent(
                    taskId: task.Id,
                    eventKind: "codex_turn_completed",
                    status: "completed",
                    summary: $"Completed Codex turn ({turnApprovals.Count} approval request(s) handled).",
                    stepId: normalizedStepId,
                    detailsJson: JsonSerializer.Serialize(new
                    {
                        codexThreadId,
                        approvalCount = turnApprovals.Count
                    }));
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "invalid_step_state")
            {
            }
        }

        var updatedTask = Store.RequireWorkTask(task.Id);
        return new CodexWorkTurnResult(
            AssistantText: assistantText.ToString(),
            Approvals: turnApprovals,
            Task: updatedTask,
            Usage: latestUsage);
    }

    public async Task<CodexWorkTurnResult> RunCodexTurnInTaskAsync(
        string projectId,
        string taskId,
        string? stepId,
        string codexExecutablePath,
        IReadOnlyList<string>? codexArguments,
        string prompt,
        CodexApprovalDecision decision,
        string? model = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (string.IsNullOrWhiteSpace(codexExecutablePath))
            throw new WorkspaceValidationException("invalid_argument", "Codex executable path is required.");
        if (string.IsNullOrWhiteSpace(prompt))
            throw new WorkspaceValidationException("invalid_argument", "Codex turn prompt is required.");

        var project = Store.RequireProject(projectId);
        var task = Store.RequireWorkTask(taskId);
        if (!string.Equals(task.ProjectId, project.Id, StringComparison.Ordinal))
            throw new WorkspaceValidationException("invalid_argument", $"Task '{task.Id}' does not belong to project '{project.Id}'.");
        if (task.Status == WorkTaskStatus.Cancelled)
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Cannot execute Codex turn in task '{task.Id}' while its status is 'cancelled'.");
        }

        string? workingDir = string.IsNullOrWhiteSpace(project.RootPath)
            ? null
            : ScopedFileExplorer.ValidateAndCanonicalizeRoot(project.RootPath);

        await using var transport = CodexProcessTransport.Start(
            customExecutablePath: codexExecutablePath.Trim(),
            workingDirectory: workingDir,
            arguments: codexArguments);

        return await RunCodexTurnInTaskAsync(
            projectId: project.Id,
            taskId: taskId,
            stepId: stepId,
            transport: transport,
            prompt: prompt,
            decisionResolver: null,
            defaultDecision: decision,
            model: model,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    // ==================== Chat <-> Work Mode Switch State (m5-mode-switch) ====================

    public ThreadModeState GetThreadModeState(
        string threadId,
        ChatStore? chatStore = null,
        bool requireKnownThread = true) =>
        Store.GetThreadModeState(threadId, chatStore, requireKnownThread);

    public ThreadModeState SwitchThreadModeState(
        ThreadModeStateUpdate update,
        ChatStore? chatStore = null,
        bool requireKnownThread = true) =>
        Store.SaveThreadModeState(update, chatStore, requireKnownThread);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var (cts, _) in _runningTaskTokens)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        _taskCancellationHandlers.Clear();
        Store.UnregisterTaskOrchestrationCheck(_taskOrchestrationDelegate);

        if (_ownsCommandRunner)
        {
            await CommandRunner.DisposeAsync().ConfigureAwait(false);
        }
        else
        {
            CommandRunner.SetTaskOrchestrationCheck(null);
        }
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();

    // ==================== Task Cancellation Synchronization Helpers ====================

    private bool IsTaskActivelyResuming(string taskId)
    {
        foreach (var (_, runningTaskId) in _runningTaskTokens)
        {
            if (string.Equals(runningTaskId, taskId, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private void SignalRunningTaskTokens(string taskId)
    {
        foreach (var (cts, runningTaskId) in _runningTaskTokens)
        {
            if (string.Equals(runningTaskId, taskId, StringComparison.Ordinal))
            {
                try
                {
                    cts.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private bool HasInFlightTaskCancel(string taskId)
    {
        foreach (var (_, cancellingTaskId) in _inFlightTaskCancels)
        {
            if (string.Equals(cancellingTaskId, taskId, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private async Task WaitForInFlightTaskCancelsAsync(string taskId)
    {
        while (true)
        {
            var pending = _inFlightTaskCancels
                .Where(kvp => string.Equals(kvp.Value, taskId, StringComparison.Ordinal))
                .Select(static kvp => kvp.Key.Task)
                .ToArray();
            if (pending.Length == 0)
                return;

            await Task.WhenAll(pending).ConfigureAwait(false);
        }
    }

    private bool IsTaskCancelledOrStopping(
        string taskId,
        CancellationTokenSource taskRunCts,
        CancellationToken externalCancellationToken)
    {
        externalCancellationToken.ThrowIfCancellationRequested();
        return taskRunCts.IsCancellationRequested ||
               HasInFlightTaskCancel(taskId) ||
               Store.RequireWorkTask(taskId).Status == WorkTaskStatus.Cancelled;
    }

    private static WorkReconciliationReport BuildFallbackReconciliationReport(WorkTask task) =>
        new(
            TaskId: task.Id,
            AlreadyCompletedStepIds: task.Steps
                .Where(static s => s.Status == WorkStepStatus.Completed)
                .Select(static s => s.Id)
                .ToList(),
            ReconciledFromDiskStepIds: [],
            PendingRetryStepIds: [],
            Task: task);

    // ==================== Step Argument Parsing Helpers ====================

    private static (string Path, string Mode, int MaxBytes) ParseReadStepArguments(WorkStep step)
    {
        string path = string.IsNullOrWhiteSpace(step.TargetPath) ? "." : step.TargetPath.Trim();
        string? mode = null;
        int maxBytes = WorkFileTools.DefaultMaxReadBytes;

        if (!string.IsNullOrWhiteSpace(step.ArgumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(step.ArgumentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetJsonString(doc.RootElement, "path") is { Length: > 0 } p)
                        path = p;
                    if (TryGetJsonString(doc.RootElement, "mode") is { Length: > 0 } m)
                        mode = m;
                    if (doc.RootElement.TryGetProperty("maxBytes", out var mb) && mb.TryGetInt32(out int parsedMax) && parsedMax > 0)
                        maxBytes = parsedMax;
                }
            }
            catch (JsonException)
            {
            }
        }

        mode ??= path is "." or "./" or ".\\" ? "list" : "file";
        return (path, mode, maxBytes);
    }

    private static (string Query, string PathPrefix, int Limit) ParseSearchStepArguments(WorkStep step)
    {
        string? query = null;
        string prefix = string.IsNullOrWhiteSpace(step.TargetPath) ? "." : step.TargetPath.Trim();
        int limit = 50;

        if (!string.IsNullOrWhiteSpace(step.ArgumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(step.ArgumentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (TryGetJsonString(doc.RootElement, "query") is { Length: > 0 } q)
                        query = q;
                    if (TryGetJsonString(doc.RootElement, "pathPrefix") is { Length: > 0 } pp)
                        prefix = pp;
                    if (doc.RootElement.TryGetProperty("limit", out var lim) && lim.TryGetInt32(out int parsedLim) && parsedLim > 0)
                        limit = parsedLim;
                }
            }
            catch (JsonException)
            {
            }
        }

        query ??= !string.IsNullOrWhiteSpace(step.Description) ? step.Description.Trim() : step.Title.Trim();
        return (query, prefix, limit);
    }

    private WorkStagedChange? FindOrAutoStageStepChange(
        string projectId,
        string taskId,
        WorkStep step)
    {
        var stagedList = Store.ListWorkStagedChanges(projectId, taskId);
        var existing = stagedList
            .Where(sc => sc.Status == WorkStagedChangeStatus.Staged &&
                         (string.Equals(sc.StepId, step.Id, StringComparison.Ordinal) ||
                          string.Equals(sc.OperationId, step.OperationId, StringComparison.Ordinal)))
            .OrderByDescending(sc => sc.CreatedUtc)
            .FirstOrDefault();

        if (existing is not null)
            return existing;

        if (string.IsNullOrWhiteSpace(step.ArgumentsJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(step.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            string? targetPath = TryGetJsonString(doc.RootElement, "path")
                                 ?? TryGetJsonString(doc.RootElement, "targetPath")
                                 ?? step.TargetPath;
            if (string.IsNullOrWhiteSpace(targetPath))
                return null;

            if (TryGetJsonString(doc.RootElement, "contentBase64") is { } b64)
            {
                byte[] bytes = Convert.FromBase64String(b64);
                return FileTools.StageFileChangeBytes(projectId, targetPath, bytes, taskId, step.Id, step.OperationId);
            }

            if (doc.RootElement.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String)
            {
                return FileTools.StageFileChange(projectId, targetPath, contentEl.GetString() ?? "", taskId, step.Id, step.OperationId);
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
        }

        return null;
    }

    private WorkCommandRun? FindOrAutoCreateCommandPreview(
        string projectId,
        string taskId,
        WorkStep step)
    {
        var runs = Store.ListWorkCommandRuns(projectId, taskId);
        var existing = runs
            .Where(r => r.Status is WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted &&
                        !(r.Status == WorkCommandStatus.Interrupted &&
                          step.CommandRunId is null &&
                          string.Equals(r.StepId, step.Id, StringComparison.Ordinal)) &&
                        (string.Equals(r.StepId, step.Id, StringComparison.Ordinal) ||
                         string.Equals(r.OperationId, step.OperationId, StringComparison.Ordinal)))
            .OrderByDescending(r => string.Equals(r.CommandRunId, step.CommandRunId, StringComparison.Ordinal))
            .ThenByDescending(r => r.Status == WorkCommandStatus.Previewed)
            .ThenByDescending(r => r.CreatedUtc)
            .FirstOrDefault();

        if (existing is not null)
            return existing;

        if (string.IsNullOrWhiteSpace(step.ArgumentsJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(step.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            string? executable = TryGetJsonString(doc.RootElement, "executable");
            string? expectedEffects = TryGetJsonString(doc.RootElement, "expectedEffects");
            if (string.IsNullOrWhiteSpace(executable) || string.IsNullOrWhiteSpace(expectedEffects))
                return null;

            string? workingDir = TryGetJsonString(doc.RootElement, "workingDirectory")
                                 ?? TryGetJsonString(doc.RootElement, "workingDir")
                                 ?? step.TargetPath;

            List<string>? args = null;
            if (doc.RootElement.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
            {
                args = argsEl.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString() ?? "")
                    .ToList();
            }

            int timeoutMs = doc.RootElement.TryGetProperty("timeoutMs", out var tEl) && tEl.TryGetInt32(out int parsedT)
                ? parsedT
                : WorkCommandRunner.DefaultTimeoutMs;

            int maxOut = doc.RootElement.TryGetProperty("maxOutputBytes", out var mEl) && mEl.TryGetInt32(out int parsedM)
                ? parsedM
                : WorkCommandRunner.DefaultMaxOutputBytes;

            return CommandRunner.CreatePreview(
                projectId: projectId,
                executable: executable,
                arguments: args,
                workingDirectory: workingDir,
                expectedEffects: expectedEffects,
                timeoutMs: timeoutMs,
                maxOutputBytes: maxOut,
                taskId: taskId,
                stepId: step.Id,
                operationId: step.OperationId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? TryGetJsonString(JsonElement obj, string propName)
    {
        if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }
}
