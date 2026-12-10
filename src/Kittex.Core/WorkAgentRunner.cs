using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

internal sealed record MutationApprovalGateOutcome(
    bool IsPaused,
    bool IsDenied,
    string? GrantId,
    WorkApprovalRecord? PendingApproval);

public sealed class WorkAgentRunner : IAsyncDisposable, IDisposable
{
    private const int MaxSubagentDepth = 4;

    private readonly bool _ownsCoordinator;
    private readonly bool _ownsHttpClient;
    private readonly bool _ownsAutomationRuntime;
    private readonly HttpClient _httpClient;
    private readonly Func<string, string?> _readApiKey;
    private readonly Func<ChatConnection, IWorkModelProvider>? _customProviderFactory;
    private readonly Func<ChatConnection, string?, CancellationToken, Task<ICodexRpcTransport>>? _codexTransportFactory;
    private readonly string? _customCodexExecutablePath;
    private readonly IReadOnlyList<string>? _customCodexArguments;
    private readonly Func<WorkApprovalRecord, CancellationToken, Task<CodexApprovalDecision>>? _interactiveCodexApprovalResolver;
    private readonly ConcurrentDictionary<string, ActiveAgentRunHandle> _activeRuns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveApprovalWaiter> _liveApprovalWaiters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _backgroundTasks = new(StringComparer.Ordinal);
    private readonly object _approvalResolutionGate = new();
    private readonly IDisposable _taskCancellationSubscription;
    private int _disposed;

    public WorkAgentRunner(
        WorkspaceStore store,
        ChatStore? chatStore = null,
        WorkCoordinator? coordinator = null,
        Func<ChatConnection, IWorkModelProvider>? providerFactory = null,
        Func<ChatConnection, string?, CancellationToken, Task<ICodexRpcTransport>>? codexTransportFactory = null,
        HttpClient? httpClient = null,
        Func<string, string?>? readApiKey = null,
        string? customCodexExecutablePath = null,
        IReadOnlyList<string>? customCodexArguments = null,
        Func<WorkApprovalRecord, CancellationToken, Task<CodexApprovalDecision>>? interactiveCodexApprovalResolver = null,
        DocumentWorkerClient? documentWorker = null,
        ConnectorRuntimeManager? connectorRuntime = null,
        M8AutomationRuntime? automationRuntime = null,
        bool ownsAutomationRuntime = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        Store = store;
        ChatStore = chatStore;
        ConnectorRuntime = connectorRuntime;
        if (coordinator is null)
        {
            Coordinator = new WorkCoordinator(store);
            _ownsCoordinator = true;
        }
        else
        {
            Coordinator = coordinator;
            _ownsCoordinator = false;
        }

        if (httpClient is null)
        {
            _httpClient = OriginCredentialGuard.CreateOriginBoundHttpClient();
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }

        if (documentWorker is null)
        {
            DocumentWorker = DocumentIngestionService.Shared.Worker;
            Ingestion = DocumentIngestionService.Shared;
        }
        else
        {
            DocumentWorker = documentWorker;
            Ingestion = new DocumentIngestionService(documentWorker, ownsWorker: false);
        }

        _readApiKey = readApiKey ?? (static _ => null);
        _customProviderFactory = providerFactory;
        _codexTransportFactory = codexTransportFactory;
        _customCodexExecutablePath = customCodexExecutablePath;
        _customCodexArguments = customCodexArguments;
        _interactiveCodexApprovalResolver = interactiveCodexApprovalResolver;

        if (automationRuntime is null)
        {
            AutomationRuntime = new M8AutomationRuntime(Store, Coordinator, _httpClient, _readApiKey);
            _ownsAutomationRuntime = true;
        }
        else
        {
            AutomationRuntime = automationRuntime;
            _ownsAutomationRuntime = ownsAutomationRuntime;
        }

        _taskCancellationSubscription = Coordinator.RegisterTaskCancellationHandler(OnCoordinatorTaskCancelledAsync);
    }

    public WorkspaceStore Store { get; }

    public ChatStore? ChatStore { get; }

    public WorkCoordinator Coordinator { get; }

    public DocumentWorkerClient DocumentWorker { get; }

    public DocumentIngestionService Ingestion { get; }

    public ConnectorRuntimeManager? ConnectorRuntime { get; }

    public M8AutomationRuntime AutomationRuntime { get; }

    public static bool IsZeroStatBinaryArtifactEdit(WorkActivityItemRecord? item) =>
        item is not null &&
        item.Kind == WorkActivityKind.Edit &&
        item.LinesAdded == 0 &&
        item.LinesRemoved == 0 &&
        HasBinaryDocumentExtension(item.TargetPath);

    public static bool HasBinaryDocumentExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        string ext = Path.GetExtension(path.Trim());
        return ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".docx", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".xlsx", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".pptx", StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatCliApprovalKind(WorkApprovalRecord approval)
    {
        ArgumentNullException.ThrowIfNull(approval);
        if (approval.Source == WorkApprovalSource.CodexNative)
            return "codex_native";
        if (approval.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase))
            return "plan";
        if (approval.RequestIdKey.StartsWith("browser_handoff:", StringComparison.OrdinalIgnoreCase))
            return "browser_handoff";
        if (approval.RequestIdKey.StartsWith("browser_submit:", StringComparison.OrdinalIgnoreCase))
            return "browser_submit";
        if (approval.RequestIdKey.StartsWith("computer_use:", StringComparison.OrdinalIgnoreCase))
            return "computer_use";
        if (approval.RequestIdKey.StartsWith("host_file:", StringComparison.OrdinalIgnoreCase))
            return "host_file";
        if (approval.RequestIdKey.StartsWith("host_destructive:", StringComparison.OrdinalIgnoreCase))
            return "host_destructive";
        if (approval.RequestIdKey.StartsWith("powershell:", StringComparison.OrdinalIgnoreCase))
            return "powershell";
        if (approval.RequestIdKey.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase) ||
            approval.RequestIdKey.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
            return "mcp";
        if (approval.RequestIdKey.StartsWith("cloud_write:", StringComparison.OrdinalIgnoreCase))
            return "cloud_write";
        return approval.Kind == CodexApprovalKind.CommandExecution ? "command" : "write";
    }

    public static (CodexApprovalDecision Decision, string NormalizedCliDecision) ParseCliApprovalDecision(string rawDecision)
    {
        if (string.IsNullOrWhiteSpace(rawDecision))
            throw new WorkspaceValidationException("invalid_argument", "Approval decision is required.");

        return WorkspaceFormatters.NormalizeToken(rawDecision) switch
        {
            "allowonce" or "accept" or "approve" or "once" => (CodexApprovalDecision.Accept, "allow_once"),
            "confirm" or "confirmdestructive" => (CodexApprovalDecision.Accept, "confirm_destructive"),
            "allowtask" or "task" or "taskscope" or "allowfortask" or "allowforthistask" => (CodexApprovalDecision.AcceptForSession, "allow_task"),
            "allowproject" or "acceptforsession" or "acceptsession" => (CodexApprovalDecision.AcceptForSession, "allow_project"),
            "allowapp" or "processexecutable" => (CodexApprovalDecision.AcceptForSession, "allow_app"),
            "allowwindow" or "appwindow" => (CodexApprovalDecision.AcceptForSession, "allow_window"),
            "allowfulldesktop" or "fulldesktop" => (CodexApprovalDecision.AcceptForSession, "allow_full_desktop"),
            "allowdirectory" or "allowfolder" or "directory" => (CodexApprovalDecision.AcceptForSession, "allow_directory"),
            "deny" or "decline" or "reject" => (CodexApprovalDecision.Decline, "deny"),
            _ => throw new WorkspaceValidationException(
                "invalid_argument",
                $"Unsupported approval decision '{rawDecision}'. Expected 'allow_once', 'confirm_destructive', 'allow_task', 'allow_project', 'allow_app', 'allow_window', 'allow_full_desktop', 'allow_directory', or 'deny'.")
        };
    }

    public bool HasLiveApprovalWaiter(string? approvalId) =>
        !string.IsNullOrWhiteSpace(approvalId) && _liveApprovalWaiters.ContainsKey(approvalId.Trim());

    public bool TrySubmitLiveApprovalDecision(
        string projectId,
        string approvalId,
        string rawDecision,
        out (WorkApprovalRecord Approval, string NormalizedDecision, string? GrantId) resolved)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (string.IsNullOrWhiteSpace(approvalId))
        {
            resolved = default;
            return false;
        }

        var project = Store.RequireProject(projectId);
        _ = ParseCliApprovalDecision(rawDecision);

        string trimmedId = approvalId.Trim();
        if (!_liveApprovalWaiters.TryRemove(trimmedId, out var waiter))
        {
            resolved = default;
            return false;
        }

        if (!string.Equals(waiter.ProjectId, project.Id, StringComparison.Ordinal))
        {
            _liveApprovalWaiters.TryAdd(trimmedId, waiter);
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Approval '{trimmedId}' does not belong to project '{project.Id}'.");
        }

        try
        {
            resolved = ResolveApprovalWithGrant(project.Id, trimmedId, rawDecision);
        }
        catch
        {
            if (Store.GetWorkApproval(trimmedId) is { Status: WorkApprovalStatus.Pending })
            {
                _liveApprovalWaiters.TryAdd(trimmedId, waiter);
            }

            throw;
        }

        waiter.Tcs.TrySetResult(resolved);
        return true;
    }

    private Task OnCoordinatorTaskCancelledAsync(string taskId, CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        if (string.IsNullOrWhiteSpace(taskId))
            return Task.CompletedTask;

        foreach (var (_, handle) in _activeRuns)
        {
            if (string.Equals(handle.TaskId, taskId, StringComparison.Ordinal))
            {
                handle.StopRequested = true;
                try { handle.Cts.Cancel(); } catch { }
            }
        }

        foreach (var (appId, waiter) in _liveApprovalWaiters)
        {
            if (string.Equals(waiter.TaskId, taskId, StringComparison.Ordinal) &&
                _liveApprovalWaiters.TryRemove(appId, out var removed))
            {
                removed.Tcs.TrySetCanceled();
            }
        }

        try
        {
            Store.DeleteWorkAgentCheckpoint(taskId);
        }
        catch
        {
        }

        return Task.CompletedTask;
    }

    public WorkReconciliationReport? ReconcileProjectOrTask(string projectId, string? taskId = null)
    {
        var project = Store.RequireProject(projectId);
        _ = Store.ReconcileAgenticWorkState(project.Id, taskId);
        _ = Store.ReconcileOrphanedM8State(project.Id, taskId);

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var t = Store.RequireWorkTask(taskId);
            if (t.Status != WorkTaskStatus.Cancelled)
                return Coordinator.ReconcileTask(t.Id);
            return null;
        }

        WorkReconciliationReport? lastReport = null;
        foreach (var t in Store.ListWorkTasks(project.Id))
        {
            if (t.Status is WorkTaskStatus.Running or WorkTaskStatus.Interrupted)
            {
                lastReport = Coordinator.ReconcileTask(t.Id);
            }
        }

        return lastReport;
    }

    public async Task<WorkPromptRunResult> RunPromptAsync(
        WorkPromptRequest request,
        Action<WorkLiveStreamUpdate>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var project = string.IsNullOrWhiteSpace(request.ProjectId)
            ? Store.EnsureGeneralWorkScopeProject()
            : Store.RequireProject(request.ProjectId);

        if (!string.IsNullOrWhiteSpace(request.InlineDecision))
        {
            _ = ParseCliApprovalDecision(request.InlineDecision);
        }

        bool isResume = request.Resume || (request.ApprovePlan && string.IsNullOrWhiteSpace(request.Prompt));
        if (!isResume && string.IsNullOrWhiteSpace(request.Prompt))
        {
            throw new WorkspaceValidationException("invalid_argument", "Work prompt text is required unless '--resume' is specified.");
        }

        // Resolve connection
        ChatConnection connection = ResolveConnection(request);

        // Resolve or create thread and bind to project
        string threadId = ResolveOrCreateThread(project.Id, request.ThreadId, request.TaskId);

        // Resolve or create WorkTask
        WorkTask task;
        if (!string.IsNullOrWhiteSpace(request.TaskId))
        {
            task = Store.RequireWorkTask(request.TaskId);
            if (!string.Equals(task.ProjectId, project.Id, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Task '{task.Id}' does not belong to project '{project.Id}'.");
            if (task.Status == WorkTaskStatus.Cancelled)
                throw new WorkspaceValidationException("invalid_step_state", $"Cannot execute prompt in cancelled task '{task.Id}'.");

            if (isResume && task.Status is WorkTaskStatus.Interrupted or WorkTaskStatus.Running)
            {
                task = Coordinator.ReconcileTask(task.Id).Task;
            }
        }
        else if (isResume)
        {
            var latestTask = Store.ListWorkTasks(project.Id, threadId).FirstOrDefault()
                ?? Store.ListWorkTasks(project.Id).FirstOrDefault()
                ?? throw new WorkspaceNotFoundException("task_not_found", $"No existing Work task found to resume in project '{project.Id}'.");
            task = latestTask.Status is WorkTaskStatus.Interrupted or WorkTaskStatus.Running
                ? Coordinator.ReconcileTask(latestTask.Id).Task
                : latestTask;
        }
        else
        {
            string title = BuildTaskTitleFromPrompt(request.Prompt!);
            task = Store.CreateWorkTask(project.Id, threadId, title);
        }

        // Resolve policy (without creating hidden thread overrides when --policy is passed per-prompt)
        WorkExecutionPolicy policy;
        if (request.Policy is { } explicitPolicy)
        {
            policy = explicitPolicy;
        }
        else if (isResume)
        {
            var priorRoot = Store.ListWorkAgentRuns(project.Id, task.Id)
                .LastOrDefault(static r => r.ParentAgentRunId is null);
            policy = Store.TryGetExplicitWorkExecutionPolicy(project.Id, threadId)
                ?? priorRoot?.Policy
                ?? Store.GetWorkExecutionPolicy(project.Id, threadId);
        }
        else
        {
            policy = Store.GetWorkExecutionPolicy(project.Id, threadId);
        }

        // If --approve-plan was passed, resolve any pending plan approval on this task
        if (request.ApprovePlan)
        {
            foreach (var pendingPlan in Store.ListWorkApprovals(task.Id)
                .Where(static a => a.Status == WorkApprovalStatus.Pending && a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase)))
            {
                _ = ResolveApprovalWithGrant(project.Id, pendingPlan.Id, "allow_once");
            }
        }

        // Determine effective prompt text
        string priorPrompt = ExtractPriorTaskPrompt(project.Id, task, threadId);
        string effectivePrompt = !string.IsNullOrWhiteSpace(request.Prompt)
            ? request.Prompt!.Trim()
            : priorPrompt;
        bool isDuplicateResumePrompt = isResume &&
                                       !string.IsNullOrWhiteSpace(request.Prompt) &&
                                       string.Equals(request.Prompt.Trim(), priorPrompt.Trim(), StringComparison.Ordinal);
        string? newTurnPrompt = isDuplicateResumePrompt ? null : request.Prompt;

        // Validate @relative/path mentions unconditionally before running any provider or scripted step
        var validatedMentions = ParseAndValidatePromptMentions(project, request.Prompt ?? effectivePrompt);

        // Persist user/assistant ChatTurn in ChatStore when available
        string? turnId = null;
        ChatTurn? streamingReplyTurn = null;
        if (ChatStore is not null)
        {
            streamingReplyTurn = BeginOrResumeChatTurn(threadId, newTurnPrompt, effectivePrompt, connection, isResume);
            turnId = streamingReplyTurn.Id;
        }

        IReadOnlyList<ChatAttachment>? effectiveAttachments = request.Attachments;
        if ((effectiveAttachments is null || effectiveAttachments.Count == 0) && ChatStore is not null)
        {
            var latestUserTurn = ChatStore.GetPromptHistory(threadId).LastOrDefault(static t => t.Role == "user");
            if (latestUserTurn is { Attachments.Count: > 0 })
            {
                effectiveAttachments = latestUserTurn.Attachments.ToArray();
            }
        }

        // Record user_prompt activity when a new prompt is sent (never duplicating an already-recorded task prompt on resume)
        if (!string.IsNullOrWhiteSpace(newTurnPrompt))
        {
            var userAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_prompt_{Guid.NewGuid():N}",
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: null,
                SequenceOrder: 0,
                Kind: WorkActivityKind.UserPrompt,
                Title: "User prompt",
                Summary: TruncateLine(newTurnPrompt!, 96),
                BodyText: newTurnPrompt!,
                TargetPath: validatedMentions.FirstOrDefault(),
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "completed",
                IsCollapsedByDefault: false,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, null, "user_prompt", Activity: userAct));
        }

        // Reuse existing root WorkAgentRunRecord on resume so multi-approval turns stay on a single continuous agent run
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        WorkAgentRunRecord? reusableRootRun = isResume
            ? Store.ListWorkAgentRuns(project.Id, task.Id)
                .LastOrDefault(static r =>
                    r.ParentAgentRunId is null &&
                    r.Status is WorkAgentRunStatus.WaitingApproval or WorkAgentRunStatus.Interrupted or WorkAgentRunStatus.Running)
            : null;

        WorkAgentRunRecord rootRun = reusableRootRun is not null
            ? Store.UpsertWorkAgentRun(reusableRootRun with
            {
                ThreadId = threadId,
                Provider = connection.Provider,
                ConnectionId = connection.Id,
                Model = connection.Model,
                Policy = policy,
                Status = WorkAgentRunStatus.Running,
                ErrorCode = null,
                CompletedUtc = null,
                UpdatedUtc = now
            })
            : Store.UpsertWorkAgentRun(new WorkAgentRunRecord(
                Id: $"agent_{Guid.NewGuid():N}",
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                ParentAgentRunId: null,
                RoleName: "Primary Work Agent",
                Objective: effectivePrompt,
                Provider: connection.Provider,
                ConnectionId: connection.Id,
                Model: connection.Model,
                Policy: policy,
                Status: WorkAgentRunStatus.Running,
                ReasoningTrace: "",
                ToolOutputSummary: "",
                InputTokens: 0,
                OutputTokens: 0,
                TotalTokens: 0,
                ErrorCode: null,
                StartedUtc: now,
                CompletedUtc: null,
                UpdatedUtc: now));

        using var rootCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var rootHandle = new ActiveAgentRunHandle
        {
            AgentRunId = rootRun.Id,
            ProjectId = project.Id,
            TaskId = task.Id,
            ParentAgentRunId = null,
            Cts = rootCts,
            ToolFilter = request.ToolFilter
        };
        _activeRuns[rootRun.Id] = rootHandle;

        _ = Store.SetWorkTaskStatus(task.Id, WorkTaskStatus.Running);
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootRun.Id, "agent_started", AgentRun: rootRun));

        try
        {
            string systemInstructions = BuildSystemInstructions(
                project: project,
                threadId: threadId,
                connection: connection,
                userPrompt: effectivePrompt,
                explicitMentionRelPaths: validatedMentions,
                explicitAttachments: effectiveAttachments,
                taskId: task.Id);

            string extraArtifactContext = await BuildSupplementalWorkArtifactContextAsync(
                project: project,
                connection: connection,
                request: request,
                effectiveAttachments: effectiveAttachments,
                taskId: task.Id,
                cancellationToken: rootCts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(extraArtifactContext))
            {
                systemInstructions = string.IsNullOrWhiteSpace(systemInstructions)
                    ? extraArtifactContext
                    : $"{systemInstructions}\n\n{extraArtifactContext}";
            }

            string assistantText;
            string streamedAssistantText = "";
            TokenUsage? usage;
            bool pausedForApproval;

            if (string.Equals(connection.Provider, "local", StringComparison.OrdinalIgnoreCase))
            {
                var scripted = new ScriptedWorkAgent(this, Store, Coordinator);
                bool scriptedResume = isResume;
                var currentRun = rootRun;
                var currentTask = task;
                HashSet<string>? preResolvedSeenIds = null;
                while (true)
                {
                    var res = await scripted.ExecuteAsync(
                        project: project,
                        task: currentTask,
                        threadId: threadId,
                        connection: connection,
                        effectivePrompt: effectivePrompt,
                        validatedMentions: validatedMentions,
                        policy: policy,
                        approvePlan: request.ApprovePlan,
                        isResume: scriptedResume,
                        inlineDecision: request.InlineDecision,
                        rootAgentRun: currentRun,
                        turnId: turnId,
                        onProgress: onProgress,
                        cancellationToken: rootCts.Token,
                        attachments: effectiveAttachments,
                        assetIds: request.AssetIds,
                        libraryItemIds: request.LibraryItemIds,
                        targetArtifactId: request.TargetArtifactId,
                        selectionAnchor: request.SelectionAnchor,
                        selectedText: request.SelectedText).ConfigureAwait(false);
                    assistantText = res.AssistantText;
                    usage = res.Usage;
                    pausedForApproval = res.PausedForApproval;

                    if (!pausedForApproval)
                    {
                        streamedAssistantText = assistantText;
                        break;
                    }

                    if (!request.WaitForLiveApproval)
                        break;

                    var allTaskApprovals = Store.ListWorkApprovals(task.Id);
                    var pendingApp = allTaskApprovals
                        .FirstOrDefault(static a => a.Status == WorkApprovalStatus.Pending);

                    WorkApprovalRecord? effectiveResolvedApp;
                    if (pendingApp is not null)
                    {
                        var (resolvedApp, _, _) = await AwaitLiveApprovalDecisionAsync(
                            project.Id,
                            task.Id,
                            threadId,
                            rootRun.Id,
                            pendingApp,
                            onProgress,
                            rootCts.Token).ConfigureAwait(false);
                        effectiveResolvedApp = resolvedApp;
                    }
                    else
                    {
                        var preResolved = allTaskApprovals
                            .LastOrDefault(a =>
                                a.Status == WorkApprovalStatus.Resolved &&
                                (preResolvedSeenIds is null || !preResolvedSeenIds.Contains(a.Id)));
                        if (preResolved is null)
                            break;

                        (preResolvedSeenIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(preResolved.Id);
                        effectiveResolvedApp = preResolved;
                    }

                    currentTask = Store.RequireWorkTask(task.Id);
                    currentRun = Store.GetWorkAgentRun(rootRun.Id) ?? currentRun;
                    if (effectiveResolvedApp.Decision == CodexApprovalDecision.Decline &&
                        effectiveResolvedApp.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase))
                    {
                        assistantText = $"Plan for '{currentTask.Title}' was denied before applying file edits or running commands.";
                        streamedAssistantText = assistantText;
                        pausedForApproval = false;
                        break;
                    }

                    scriptedResume = true;
                }
            }
            else if (string.Equals(connection.Provider, "codex", StringComparison.OrdinalIgnoreCase))
            {
                Func<WorkApprovalRecord, CancellationToken, Task<CodexApprovalDecision>>? effectiveCodexResolver =
                    _interactiveCodexApprovalResolver ??
                    (request.WaitForLiveApproval
                        ? async (app, ct) =>
                        {
                            var (resolvedApp, _, _) = await AwaitLiveApprovalDecisionAsync(
                                project.Id, task.Id, threadId, rootRun.Id, app, onProgress, ct).ConfigureAwait(false);
                            return resolvedApp.Decision ?? CodexApprovalDecision.Decline;
                        }
                        : null);

                var codexAdapter = new CodexWorkSessionAdapter(
                    store: Store,
                    coordinator: Coordinator,
                    chatStore: ChatStore,
                    transportFactory: _codexTransportFactory,
                    customExecutablePath: _customCodexExecutablePath,
                    customArguments: _customCodexArguments,
                    interactiveApprovalResolver: effectiveCodexResolver,
                    documentWorker: DocumentWorker,
                    ingestion: Ingestion,
                    connectorRuntime: ConnectorRuntime);

                var res = await codexAdapter.ExecuteTurnAsync(
                    project: project,
                    task: task,
                    threadId: threadId,
                    connection: connection,
                    prompt: effectivePrompt,
                    systemInstructions: systemInstructions,
                    policy: policy,
                    approvePlan: request.ApprovePlan,
                    inlineDecision: request.InlineDecision,
                    rootAgentRun: rootRun,
                    turnId: turnId,
                    onProgress: onProgress,
                    cancellationToken: rootCts.Token,
                    turnAttachments: effectiveAttachments).ConfigureAwait(false);
                assistantText = res.AssistantText;
                usage = res.Usage;
                pausedForApproval = res.PausedForApproval;
                if (!pausedForApproval)
                    streamedAssistantText = assistantText;
            }
            else
            {
                var res = await ExecuteModelProviderLoopAsync(
                    project: project,
                    task: task,
                    threadId: threadId,
                    connection: connection,
                    effectivePrompt: effectivePrompt,
                    systemInstructions: systemInstructions,
                    policy: policy,
                    approvePlan: request.ApprovePlan,
                    isResume: isResume,
                    waitForLiveApproval: request.WaitForLiveApproval,
                    inlineDecision: request.InlineDecision,
                    maxIterations: Math.Clamp(request.MaxToolIterations, 1, 64),
                    rootAgentRun: rootRun,
                    turnId: turnId,
                    onProgress: onProgress,
                    turnAttachments: effectiveAttachments,
                    cancellationToken: rootCts.Token,
                    toolFilter: request.ToolFilter).ConfigureAwait(false);
                assistantText = res.AssistantText;
                streamedAssistantText = res.StreamedAssistantText;
                usage = res.Usage;
                pausedForApproval = res.PausedForApproval;
            }

            long completedTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var latestRun = Store.GetWorkAgentRun(rootRun.Id) ?? rootRun;

            if (pausedForApproval)
            {
                var waitingRun = Store.UpsertWorkAgentRun(latestRun with
                {
                    Status = WorkAgentRunStatus.WaitingApproval,
                    UpdatedUtc = completedTs
                });
                _ = Store.SetWorkTaskStatus(task.Id, WorkTaskStatus.AwaitingApproval);

                if (ChatStore is not null && streamingReplyTurn is not null)
                {
                    // Never persist synthetic pauseSummaryText as a completed assistant message in ChatStore
                    TryFinishChatReply(streamingReplyTurn.Id, streamedAssistantText, "interrupted", usage);
                }

                onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, waitingRun.Id, "awaiting_approval", AgentRun: waitingRun));
                string callerText = !string.IsNullOrWhiteSpace(streamedAssistantText) ? streamedAssistantText : assistantText;
                return BuildPromptRunResult(project.Id, threadId, task.Id, policy, waitingRun.Id, turnId, callerText, usage);
            }

            Store.DeleteWorkAgentCheckpoint(task.Id);

            // Emit assistant_message activity
            var assistantAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_reply_{Guid.NewGuid():N}",
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootRun.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.AssistantMessage,
                Title: "Assistant response",
                Summary: TruncateLine(assistantText, 96),
                BodyText: assistantText,
                TargetPath: null,
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "completed",
                IsCollapsedByDefault: false,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: completedTs));

            if (ChatStore is not null && streamingReplyTurn is not null)
            {
                TryFinishChatReply(streamingReplyTurn.Id, assistantText, "complete", usage);
            }

            int finalIn = latestRun.InputTokens > 0 ? latestRun.InputTokens : (int)(usage?.InputTokens ?? 16);
            int finalOut = latestRun.OutputTokens > 0 ? latestRun.OutputTokens : (int)(usage?.OutputTokens ?? 16);
            var completedRun = Store.UpsertWorkAgentRun(latestRun with
            {
                Status = WorkAgentRunStatus.Completed,
                InputTokens = finalIn,
                OutputTokens = finalOut,
                TotalTokens = finalIn + finalOut,
                CompletedUtc = completedTs,
                UpdatedUtc = completedTs
            });

            var refreshedTask = Store.RequireWorkTask(task.Id);
            bool allStepsDenied = refreshedTask.Steps.Count > 0 &&
                                  refreshedTask.Steps.All(static s => s.Status == WorkStepStatus.Denied);
            WorkTaskStatus finalTaskStatus = allStepsDenied ? WorkTaskStatus.Failed : WorkTaskStatus.Completed;
            _ = Store.SetWorkTaskStatus(task.Id, finalTaskStatus,
                finalTaskStatus == WorkTaskStatus.Completed ? "task_completed" : "task_failed",
                finalTaskStatus == WorkTaskStatus.Completed ? "Completed Work prompt." : "All Work steps were denied.");

            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, completedRun.Id, "completed", assistantText, assistantAct, completedRun));
            return BuildPromptRunResult(project.Id, threadId, task.Id, policy, completedRun.Id, turnId, assistantText, new TokenUsage(finalIn, finalOut));
        }
        catch (OperationCanceledException) when (rootHandle.StopRequested)
        {
            if (ConnectorRuntime is not null)
                await ConnectorRuntime.CancelTaskOperationsAsync(task.Id, CancellationToken.None).ConfigureAwait(false);
            await AutomationRuntime.CancelTaskAutomationAsync(task.Id, CancellationToken.None).ConfigureAwait(false);

            long stopTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            CancelPendingApprovalsAndCheckpointForStoppedTask(project.Id, task.Id, stopTs);
            var latestRun = Store.GetWorkAgentRun(rootRun.Id) ?? rootRun;
            var stoppedRun = Store.UpsertWorkAgentRun(latestRun with
            {
                Status = WorkAgentRunStatus.Stopped,
                ErrorCode = "stopped",
                CompletedUtc = stopTs,
                UpdatedUtc = stopTs
            });
            if (Store.GetWorkTask(task.Id)?.Status != WorkTaskStatus.Cancelled)
            {
                _ = Store.SetWorkTaskStatus(task.Id, WorkTaskStatus.Paused, "task_paused", "Agent run stopped by user.");
            }
            if (ChatStore is not null && streamingReplyTurn is not null)
                TryFinishChatReply(streamingReplyTurn.Id, "", "interrupted", null);
            return BuildPromptRunResult(project.Id, threadId, task.Id, policy, stoppedRun.Id, turnId, "Stopped by user.", null);
        }
        catch (OperationCanceledException)
        {
            if (ConnectorRuntime is not null)
                await ConnectorRuntime.CancelTaskOperationsAsync(task.Id, CancellationToken.None).ConfigureAwait(false);
            await AutomationRuntime.CancelTaskAutomationAsync(task.Id, CancellationToken.None).ConfigureAwait(false);

            long intTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var latestRun = Store.GetWorkAgentRun(rootRun.Id) ?? rootRun;
            _ = Store.UpsertWorkAgentRun(latestRun with
            {
                Status = WorkAgentRunStatus.Interrupted,
                ErrorCode = "interrupted",
                CompletedUtc = intTs,
                UpdatedUtc = intTs
            });
            _ = Store.SetWorkTaskStatus(task.Id, WorkTaskStatus.Interrupted, "task_interrupted", "Work prompt was interrupted.");
            if (ChatStore is not null && streamingReplyTurn is not null)
                TryFinishChatReply(streamingReplyTurn.Id, "", "interrupted", null);
            throw;
        }
        catch (Exception ex)
        {
            long failTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string errCode = ClassifyExceptionErrorCode(ex);
            var latestRun = Store.GetWorkAgentRun(rootRun.Id) ?? rootRun;
            _ = Store.UpsertWorkAgentRun(latestRun with
            {
                Status = WorkAgentRunStatus.Failed,
                ErrorCode = errCode,
                CompletedUtc = failTs,
                UpdatedUtc = failTs
            });
            _ = Store.SetWorkTaskStatus(task.Id, WorkTaskStatus.Failed, "task_failed", $"Work run failed ({errCode}): {ex.Message}");
            if (ChatStore is not null && streamingReplyTurn is not null)
                TryFinishChatReply(streamingReplyTurn.Id, "", "failed", null);
            throw;
        }
        finally
        {
            _activeRuns.TryRemove(rootRun.Id, out _);
        }
    }

    public WorkAgentRunRecord StartSubagentInBackground(WorkSubagentRequest request)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(request);

        var prepared = InitializeSubagentRun(request, CancellationToken.None);
        var bgTask = ExecuteInitializedSubagentAsync(prepared, request, isBackgroundFireAndForget: true, CancellationToken.None);
        _backgroundTasks[prepared.InitialRecord.Id] = bgTask;
        _ = bgTask.ContinueWith(
            t =>
            {
                _ = t.Exception;
                _backgroundTasks.TryRemove(prepared.InitialRecord.Id, out _);
            },
            TaskScheduler.Default);

        return prepared.InitialRecord;
    }

    public Task<WorkAgentRunRecord> DelegateSubagentAsync(
        WorkSubagentRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var prepared = InitializeSubagentRun(request, cancellationToken);
        return ExecuteInitializedSubagentAsync(prepared, request, isBackgroundFireAndForget: false, cancellationToken);
    }

    private (WorkAgentRunRecord InitialRecord, ActiveAgentRunHandle Handle, WorkspaceProject Project, ChatConnection Connection, string? TaskId, string? ThreadId) InitializeSubagentRun(
        WorkSubagentRequest request,
        CancellationToken callerToken)
    {
        if (request.SimulateDurationMs < 0)
            throw new WorkspaceValidationException("invalid_argument", "simulateDurationMs cannot be negative.");
        if (string.IsNullOrWhiteSpace(request.Objective))
            throw new WorkspaceValidationException("invalid_argument", "Subagent objective must not be empty or whitespace.");
        if (request.RoleName is not null && string.IsNullOrWhiteSpace(request.RoleName))
            throw new WorkspaceValidationException("invalid_argument", "Subagent role name must not be whitespace.");

        var project = string.IsNullOrWhiteSpace(request.ProjectId)
            ? Store.EnsureGeneralWorkScopeProject()
            : Store.RequireProject(request.ProjectId);
        var subMentions = ParseAndValidatePromptMentions(project, request.Objective);
        if (!string.IsNullOrWhiteSpace(project.RootPath))
        {
            ValidateSubagentObjectiveScopeTokens(project.RootPath, request.Objective);
        }

        WorkAgentRunRecord? parentRun = null;
        if (!string.IsNullOrWhiteSpace(request.ParentAgentRunId))
        {
            parentRun = Store.GetWorkAgentRun(request.ParentAgentRunId)
                ?? throw new WorkspaceNotFoundException("agent_run_not_found", $"Parent agent run '{request.ParentAgentRunId}' was not found.");
            if (!string.Equals(parentRun.ProjectId, project.Id, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Parent agent run '{parentRun.Id}' does not belong to project '{project.Id}'.");

            int depth = CountAncestorDepth(project.Id, parentRun);
            if (depth >= MaxSubagentDepth)
                throw new WorkspaceValidationException("invalid_argument", $"Maximum subagent nesting depth ({MaxSubagentDepth}) exceeded.");
        }

        WorkTask? resolvedTask = null;
        if (!string.IsNullOrWhiteSpace(request.TaskId))
        {
            resolvedTask = Store.RequireWorkTask(request.TaskId);
            if (!string.Equals(resolvedTask.ProjectId, project.Id, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Task '{resolvedTask.Id}' does not belong to project '{project.Id}'.");
        }
        else if (!string.IsNullOrWhiteSpace(parentRun?.TaskId))
        {
            resolvedTask = Store.GetWorkTask(parentRun.TaskId);
        }

        string? taskId = resolvedTask?.Id ?? parentRun?.TaskId;
        EnsureMentionsNotReadDenied(project, subMentions, taskId);
        string? threadId = !string.IsNullOrWhiteSpace(request.ThreadId)
            ? request.ThreadId!.Trim()
            : (parentRun?.ThreadId ?? resolvedTask?.ThreadId);
        if (threadId is null)
        {
            var projThreads = Store.ListProjectThreadIds(project.Id);
            if (projThreads.Count == 1)
                threadId = projThreads[0];
        }

        ChatConnection connection = ResolveSubagentConnection(request, parentRun);
        WorkExecutionPolicy policy = request.Policy
            ?? Store.TryGetExplicitWorkExecutionPolicy(project.Id, threadId)
            ?? parentRun?.Policy
            ?? Store.GetWorkExecutionPolicy(project.Id, threadId);

        string roleName = string.IsNullOrWhiteSpace(request.RoleName) ? "Specialist" : request.RoleName.Trim();
        string objective = request.Objective.Trim();

        CancellationTokenSource linkedCts;
        if (parentRun is not null && _activeRuns.TryGetValue(parentRun.Id, out var parentHandle))
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, parentHandle.Cts.Token);
        }
        else
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string subagentId = $"subagent_{Guid.NewGuid():N}";
        var initial = Store.UpsertWorkAgentRun(new WorkAgentRunRecord(
            Id: subagentId,
            ProjectId: project.Id,
            TaskId: taskId,
            ThreadId: threadId,
            ParentAgentRunId: parentRun?.Id,
            RoleName: roleName,
            Objective: objective,
            Provider: connection.Provider,
            ConnectionId: connection.Id,
            Model: connection.Model,
            Policy: policy,
            Status: WorkAgentRunStatus.Running,
            ReasoningTrace: $"[{roleName}] Starting delegated objective: {objective}",
            ToolOutputSummary: "",
            InputTokens: 0,
            OutputTokens: 0,
            TotalTokens: 0,
            ErrorCode: null,
            StartedUtc: now,
            CompletedUtc: null,
            UpdatedUtc: now));

        var handle = new ActiveAgentRunHandle
        {
            AgentRunId = initial.Id,
            ProjectId = project.Id,
            TaskId = taskId,
            ParentAgentRunId = parentRun?.Id,
            Cts = linkedCts
        };
        _activeRuns[initial.Id] = handle;

        _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: $"act_sub_{initial.Id}",
            ProjectId: project.Id,
            TaskId: taskId,
            ThreadId: threadId,
            TurnId: null,
            AgentRunId: initial.Id,
            SequenceOrder: 0,
            Kind: WorkActivityKind.Subagent,
            Title: $"Subagent · {roleName}",
            Summary: TruncateLine(objective, 88),
            BodyText: initial.ReasoningTrace,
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

        return (initial, handle, project, connection, taskId, threadId);
    }

    private async Task<WorkAgentRunRecord> ExecuteInitializedSubagentAsync(
        (WorkAgentRunRecord InitialRecord, ActiveAgentRunHandle Handle, WorkspaceProject Project, ChatConnection Connection, string? TaskId, string? ThreadId) prepared,
        WorkSubagentRequest request,
        bool isBackgroundFireAndForget,
        CancellationToken callerToken)
    {
        var (initial, handle, project, connection, taskId, threadId) = prepared;
        var ct = handle.Cts.Token;

        try
        {
            if (request.SimulateDurationMs > 0)
            {
                await Task.Delay(request.SimulateDurationMs, ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();

            // Check if stopped externally in SQLite during execution
            if (Store.GetWorkAgentRun(initial.Id) is { Status: WorkAgentRunStatus.Stopped } externalStopped)
                return externalStopped;

            string reasoningTrace;
            string toolSummary;
            int inputTokens;
            int outputTokens;

            if (!string.Equals(connection.Provider, "local", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(connection.Provider, "codex", StringComparison.OrdinalIgnoreCase))
            {
                var subMentions = ParseAndValidatePromptMentions(project, initial.Objective);
                string sysInstructions = BuildSystemInstructions(
                    project,
                    threadId,
                    connection,
                    initial.Objective,
                    explicitMentionRelPaths: subMentions,
                    taskId: taskId);
                var provider = ResolveModelProvider(connection);
                var subMessages = new List<WorkConversationMessage>
                {
                    new("user", initial.Objective)
                };
                var thinkSb = new StringBuilder();
                var textSb = new StringBuilder();
                long? subIn = null;
                long? subOut = null;

                await foreach (var ev in provider.StreamWorkTurnAsync(
                    new WorkModelTurnRequest(
                        Connection: connection,
                        ProjectId: project.Id,
                        ProjectRootPath: project.RootPath,
                        SystemInstructions: sysInstructions,
                        Messages: subMessages,
                        Tools: [],
                        Policy: initial.Policy,
                        ThreadId: threadId,
                        TaskId: taskId,
                        AgentRunId: initial.Id),
                    ct).ConfigureAwait(false))
                {
                    if (ev.Kind == WorkModelEventKind.ThinkingDelta)
                        thinkSb.Append(ev.Delta);
                    else if (ev.Kind == WorkModelEventKind.TextDelta)
                        textSb.Append(ev.Delta);
                    else if (ev.Kind == WorkModelEventKind.Usage && ev.Usage is not null)
                    {
                        if (ev.Usage.InputTokens.HasValue)
                            subIn = ev.Usage.InputTokens;
                        if (ev.Usage.OutputTokens.HasValue)
                            subOut = ev.Usage.OutputTokens;
                    }
                }

                reasoningTrace = thinkSb.Length > 0
                    ? thinkSb.ToString()
                    : $"[{initial.RoleName}] Evaluated objective: {initial.Objective}";
                toolSummary = textSb.Length > 0
                    ? textSb.ToString()
                    : $"[{initial.RoleName}] Completed analysis.";
                inputTokens = (int)Math.Max(8, subIn ?? EstimateTokens(initial.Objective));
                outputTokens = (int)Math.Max(8, subOut ?? EstimateTokens(reasoningTrace + toolSummary));
            }
            else
            {
                // Deterministic local workspace inspection for subagent
                var treeSummary = new StringBuilder();
                if (!string.IsNullOrWhiteSpace(project.RootPath) && Directory.Exists(project.RootPath))
                {
                    var tree = Coordinator.FileTools.BuildProjectTree(project.Id, taskId, maxDepth: 2);
                    int fileCount = CountTreeFiles(tree.Nodes);
                    treeSummary.Append($"Inspected {fileCount} workspace file(s) in '{project.Name}' for '{initial.Objective}'.");
                }
                else
                {
                    treeSummary.Append($"Evaluated objective '{initial.Objective}' in '{project.Name}'.");
                }

                reasoningTrace = $"[{initial.RoleName}] Decomposed objective '{initial.Objective}' and verified scoped workspace state.";
                toolSummary = treeSummary.ToString();
                inputTokens = Math.Max(16, EstimateTokens(initial.Objective) + 12);
                outputTokens = Math.Max(18, EstimateTokens(reasoningTrace + toolSummary));
            }

            if (handle.StopRequested || Store.GetWorkAgentRun(initial.Id)?.Status == WorkAgentRunStatus.Stopped)
            {
                return MarkSubagentStopped(initial, handle);
            }

            long doneUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var completed = Store.UpsertWorkAgentRun(initial with
            {
                Status = WorkAgentRunStatus.Completed,
                ReasoningTrace = reasoningTrace,
                ToolOutputSummary = toolSummary,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                TotalTokens = inputTokens + outputTokens,
                CompletedUtc = doneUtc,
                UpdatedUtc = doneUtc
            });

            _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_sub_{initial.Id}",
                ProjectId: project.Id,
                TaskId: taskId,
                ThreadId: threadId,
                TurnId: null,
                AgentRunId: initial.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Subagent,
                Title: $"Subagent · {initial.RoleName}",
                Summary: $"Completed ({completed.TotalTokens} tokens)",
                BodyText: $"{completed.ReasoningTrace}\n{completed.ToolOutputSummary}".Trim(),
                TargetPath: null,
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "completed",
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: initial.StartedUtc,
                UpdatedUtc: doneUtc));

            return completed;
        }
        catch (OperationCanceledException) when (handle.StopRequested || !callerToken.IsCancellationRequested)
        {
            return MarkSubagentStopped(initial, handle);
        }
        catch (OperationCanceledException)
        {
            long intUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var interrupted = Store.UpsertWorkAgentRun(initial with
            {
                Status = WorkAgentRunStatus.Interrupted,
                ErrorCode = "interrupted",
                CompletedUtc = intUtc,
                UpdatedUtc = intUtc
            });
            _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_sub_{initial.Id}",
                ProjectId: project.Id,
                TaskId: taskId,
                ThreadId: threadId,
                TurnId: null,
                AgentRunId: initial.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Subagent,
                Title: $"Subagent · {initial.RoleName}",
                Summary: "Interrupted",
                BodyText: initial.ReasoningTrace,
                TargetPath: null,
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "interrupted",
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: initial.StartedUtc,
                UpdatedUtc: intUtc));
            if (isBackgroundFireAndForget)
                return interrupted;
            throw;
        }
        catch (Exception ex)
        {
            long failUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string code = ClassifyExceptionErrorCode(ex);
            var failed = Store.UpsertWorkAgentRun(initial with
            {
                Status = WorkAgentRunStatus.Failed,
                ErrorCode = code,
                CompletedUtc = failUtc,
                UpdatedUtc = failUtc
            });
            if (isBackgroundFireAndForget)
                return failed;
            throw;
        }
        finally
        {
            _activeRuns.TryRemove(initial.Id, out _);
            handle.Cts.Dispose();
        }
    }

    private WorkAgentRunRecord MarkSubagentStopped(WorkAgentRunRecord initial, ActiveAgentRunHandle handle)
    {
        _ = handle;
        long stopUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var current = Store.GetWorkAgentRun(initial.Id) ?? initial;
        var stopped = current.Status == WorkAgentRunStatus.Stopped
            ? current
            : Store.UpsertWorkAgentRun(current with
            {
                Status = WorkAgentRunStatus.Stopped,
                ErrorCode = "stopped",
                CompletedUtc = current.CompletedUtc ?? stopUtc,
                UpdatedUtc = stopUtc
            });

        try
        {
            _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_sub_{initial.Id}",
                ProjectId: initial.ProjectId,
                TaskId: initial.TaskId,
                ThreadId: initial.ThreadId,
                TurnId: null,
                AgentRunId: initial.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Subagent,
                Title: $"Subagent · {initial.RoleName}",
                Summary: "Stopped",
                BodyText: stopped.ReasoningTrace,
                TargetPath: null,
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: "stopped",
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: initial.StartedUtc,
                UpdatedUtc: stopUtc));
        }
        catch
        {
        }

        return stopped;
    }

    public async Task<bool> StopAgentRunAsync(string agentRunId)
    {
        if (string.IsNullOrWhiteSpace(agentRunId))
            return false;

        var existing = Store.GetWorkAgentRun(agentRunId.Trim());
        if (existing is null)
            return false;

        var (stopped, _, _) = await StopAgentRunDetailedAsync(existing.Id).ConfigureAwait(false);
        return stopped;
    }

    public async Task<(bool Stopped, WorkAgentRunRecord Target, IReadOnlyList<string> StoppedDescendantIds)> StopAgentRunDetailedAsync(
        string agentRunId)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (string.IsNullOrWhiteSpace(agentRunId))
            throw new WorkspaceValidationException("invalid_argument", "Agent run ID is required.");

        string trimmedId = agentRunId.Trim();
        var target = Store.GetWorkAgentRun(trimmedId)
            ?? throw new WorkspaceNotFoundException("agent_run_not_found", $"Agent run '{trimmedId}' was not found.");

        var allProjectRuns = Store.ListWorkAgentRuns(target.ProjectId);
        var byParent = new Dictionary<string, List<WorkAgentRunRecord>>(StringComparer.Ordinal);
        foreach (var r in allProjectRuns)
        {
            if (!string.IsNullOrWhiteSpace(r.ParentAgentRunId))
            {
                if (!byParent.TryGetValue(r.ParentAgentRunId!, out var children))
                {
                    children = [];
                    byParent[r.ParentAgentRunId!] = children;
                }

                children.Add(r);
            }
        }

        var descendants = new List<WorkAgentRunRecord>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { target.Id };
        var queue = new Queue<string>();
        queue.Enqueue(target.Id);

        while (queue.Count > 0)
        {
            string currentId = queue.Dequeue();
            if (byParent.TryGetValue(currentId, out var kids))
            {
                foreach (var kid in kids)
                {
                    if (visited.Add(kid.Id))
                    {
                        descendants.Add(kid);
                        queue.Enqueue(kid.Id);
                    }
                }
            }
        }

        var subtree = new List<WorkAgentRunRecord>(1 + descendants.Count) { target };
        subtree.AddRange(descendants);

        var commandIdsToStop = new HashSet<string>(StringComparer.Ordinal);

        // 1. Signal in-process CancellationTokenSources for target and descendants ONLY (never parent or siblings)
        foreach (var node in subtree)
        {
            if (_activeRuns.TryGetValue(node.Id, out var activeHandle))
            {
                activeHandle.StopRequested = true;
                foreach (string cmdId in activeHandle.CommandRunIds.Keys)
                    commandIdsToStop.Add(cmdId);
                try
                {
                    activeHandle.Cts.Cancel();
                }
                catch
                {
                }
            }
        }

        foreach (var (appId, waiter) in _liveApprovalWaiters)
        {
            if (visited.Contains(waiter.AgentRunId) &&
                _liveApprovalWaiters.TryRemove(appId, out var removed))
            {
                removed.Tcs.TrySetCanceled();
            }
        }

        // Also discover any command runs linked via work_activity_items to nodes in this subtree
        var activities = Store.ListWorkActivityItems(target.ProjectId, target.TaskId);
        foreach (var act in activities)
        {
            if (act.AgentRunId is not null &&
                visited.Contains(act.AgentRunId) &&
                !string.IsNullOrWhiteSpace(act.CommandRunId))
            {
                commandIdsToStop.Add(act.CommandRunId!);
            }
        }

        // 2. Stop child command processes spawned by the stopped subtree (in-process + cross-process PID fallback)
        foreach (string cmdRunId in commandIdsToStop)
        {
            await StopCommandRunWithCrossProcessFallbackAsync(cmdRunId).ConfigureAwait(false);
        }

        if (target.ParentAgentRunId is null && !string.IsNullOrWhiteSpace(target.TaskId))
        {
            if (ConnectorRuntime is not null)
            {
                await ConnectorRuntime.CancelTaskOperationsAsync(target.TaskId).ConfigureAwait(false);
            }

            await AutomationRuntime.CancelTaskAutomationAsync(target.TaskId).ConfigureAwait(false);
        }

        // 3. Persist Stopped status on target & active descendants
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (target.ParentAgentRunId is null && !string.IsNullOrWhiteSpace(target.TaskId))
        {
            CancelPendingApprovalsAndCheckpointForStoppedTask(target.ProjectId, target.TaskId, now);
            if (Store.GetWorkTask(target.TaskId) is { Status: WorkTaskStatus.AwaitingApproval })
            {
                _ = Store.SetWorkTaskStatus(target.TaskId!, WorkTaskStatus.Paused, "task_paused", "Agent run stopped by user.");
            }
        }

        bool anyChanged = false;
        var stoppedDescendantIds = new List<string>();

        WorkAgentRunRecord updatedTarget = target;
        if (target.Status is WorkAgentRunStatus.Running or WorkAgentRunStatus.WaitingApproval)
        {
            updatedTarget = Store.UpsertWorkAgentRun(target with
            {
                Status = WorkAgentRunStatus.Stopped,
                ErrorCode = "stopped",
                CompletedUtc = target.CompletedUtc ?? now,
                UpdatedUtc = now
            });
            anyChanged = true;
        }

        foreach (var desc in descendants)
        {
            var latestDesc = Store.GetWorkAgentRun(desc.Id) ?? desc;
            if (latestDesc.Status is WorkAgentRunStatus.Running or WorkAgentRunStatus.WaitingApproval)
            {
                _ = Store.UpsertWorkAgentRun(latestDesc with
                {
                    Status = WorkAgentRunStatus.Stopped,
                    ErrorCode = "stopped",
                    CompletedUtc = latestDesc.CompletedUtc ?? now,
                    UpdatedUtc = now
                });
                stoppedDescendantIds.Add(desc.Id);
                anyChanged = true;
            }
            else if (latestDesc.Status == WorkAgentRunStatus.Stopped && desc.Status != WorkAgentRunStatus.Stopped)
            {
                stoppedDescendantIds.Add(desc.Id);
                anyChanged = true;
            }
        }

        // Mark running activity items owned by stopped runs as stopped
        foreach (var act in Store.ListWorkActivityItems(target.ProjectId, target.TaskId))
        {
            if (act.AgentRunId is not null &&
                visited.Contains(act.AgentRunId) &&
                string.Equals(act.Status, "running", StringComparison.OrdinalIgnoreCase))
            {
                _ = Store.UpsertWorkActivityItem(act with
                {
                    Status = "stopped",
                    Summary = "Stopped",
                    UpdatedUtc = now
                });
            }
        }

        updatedTarget = Store.GetWorkAgentRun(target.Id) ?? updatedTarget;
        return (anyChanged || updatedTarget.Status == WorkAgentRunStatus.Stopped, updatedTarget, stoppedDescendantIds);
    }

    private void CancelPendingApprovalsAndCheckpointForStoppedTask(string projectId, string? taskId, long now)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return;

        try
        {
            Store.DeleteWorkAgentCheckpoint(taskId);
        }
        catch
        {
        }

        foreach (var pendingApp in Store.ListWorkApprovals(taskId)
                     .Where(static a => a.Status == WorkApprovalStatus.Pending)
                     .ToList())
        {
            try
            {
                _ = Coordinator.DecideApproval(pendingApp.Id, CodexApprovalDecision.Cancel);
            }
            catch
            {
            }
        }

        foreach (var act in Store.ListWorkActivityItems(projectId, taskId))
        {
            if (act.Kind == WorkActivityKind.Approval &&
                string.Equals(act.Status, "pending", StringComparison.OrdinalIgnoreCase))
            {
                _ = Store.UpsertWorkActivityItem(act with
                {
                    Status = "stopped",
                    Summary = "Cancelled (agent stopped)",
                    UpdatedUtc = now
                });
            }
        }
    }

    public async Task<(WorkCommandRun Run, bool StoppedProcess)> StopCommandRunWithCrossProcessFallbackAsync(
        string commandRunId,
        CancellationToken cancellationToken = default)
    {
        var existing = Store.RequireWorkCommandRun(commandRunId);
        if (AutomationRuntime.PowerShellRunner.GetLiveSnapshot(existing.CommandRunId) is { IsRunning: true })
        {
            _ = await AutomationRuntime.PowerShellRunner
                .StopAsync(existing.CommandRunId, "stopped", cancellationToken)
                .ConfigureAwait(false);
            return (Store.RequireWorkCommandRun(existing.CommandRunId), true);
        }

        int? recordedPid = existing.Pid;
        bool killedByPid = false;

        var cancelRes = await Coordinator.CommandRunner.CancelAsync(existing.CommandRunId, cancellationToken).ConfigureAwait(false);
        if (!cancelRes.StoppedProcess && recordedPid is int pid && pid > 0)
        {
            killedByPid = TryKillProcessTreeByPid(pid);
        }

        return (cancelRes.CommandRun, cancelRes.StoppedProcess || killedByPid);
    }

    private static bool TryKillProcessTreeByPid(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                return true;
            }
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }

        return false;
    }

    public (WorkApprovalRecord Approval, string NormalizedDecision, string? GrantId) ResolveApprovalWithGrant(
        string projectId,
        string approvalId,
        string rawDecision)
    {
        lock (_approvalResolutionGate)
        {
            return ResolveApprovalWithGrantLocked(projectId, approvalId, rawDecision);
        }
    }

    private (WorkApprovalRecord Approval, string NormalizedDecision, string? GrantId) ResolveApprovalWithGrantLocked(
        string projectId,
        string approvalId,
        string rawDecision)
    {
        var project = Store.RequireProject(projectId);
        var existing = Store.RequireWorkApproval(approvalId);
        if (!string.Equals(existing.ProjectId, project.Id, StringComparison.Ordinal))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Approval '{existing.Id}' does not belong to project '{project.Id}'.");
        }

        var (codexDecision, normalizedDecision) = ParseCliApprovalDecision(rawDecision);
        if (existing.Status == WorkApprovalStatus.Resolved && existing.Decision == codexDecision)
        {
            return (existing, normalizedDecision, null);
        }

        var resolved = Coordinator.DecideApproval(existing.Id, codexDecision);

        string? grantId = null;
        string reqKey = existing.RequestIdKey ?? "";

        if (reqKey.StartsWith("mcp:", StringComparison.OrdinalIgnoreCase) ||
            reqKey.StartsWith("plugin:", StringComparison.OrdinalIgnoreCase))
        {
            var linkedStep = !string.IsNullOrWhiteSpace(existing.StepId) ? Store.GetWorkStep(existing.StepId) : null;
            string opId = linkedStep?.OperationId ?? existing.OperationId ?? $"mcp_op_{existing.Id}";
            string projectGrantRoot = Store.GetConnectorProjectGrantRoot(project.Id);
            string targetVirtualPath;
            string providerScopePath;

            if (ConnectorRuntimeManager.TryParsePendingConnectorToolStep(
                    linkedStep?.ArgumentsJson,
                    out string? connKind,
                    out string? provId,
                    out string? toolName,
                    out _) &&
                !string.IsNullOrWhiteSpace(provId) &&
                !string.IsNullOrWhiteSpace(toolName))
            {
                if (string.Equals(connKind, "plugin", StringComparison.OrdinalIgnoreCase))
                {
                    providerScopePath = Store.GetPluginGrantRoot(project.Id, provId!);
                    targetVirtualPath = Store.GetPluginToolGrantPath(project.Id, provId!, toolName!);
                }
                else
                {
                    providerScopePath = Store.GetMcpServerGrantRoot(project.Id, provId!);
                    targetVirtualPath = Store.GetMcpToolGrantPath(project.Id, provId!, toolName!);
                }
            }
            else if (!string.IsNullOrWhiteSpace(existing.GrantRoot))
            {
                targetVirtualPath = existing.GrantRoot!;
                string? parentDir = Path.GetDirectoryName(existing.GrantRoot!);
                providerScopePath = !string.IsNullOrWhiteSpace(parentDir) &&
                                    ScopedFileExplorer.IsSameOrDescendantPath(parentDir, projectGrantRoot)
                    ? parentDir
                    : projectGrantRoot;
            }
            else if (TryResolveMcpOrPluginGrantPathsFromRequestKey(project.Id, reqKey, out string? parsedRoot, out string? parsedTarget))
            {
                providerScopePath = parsedRoot!;
                targetVirtualPath = parsedTarget!;
            }
            else
            {
                providerScopePath = projectGrantRoot;
                targetVirtualPath = projectGrantRoot;
            }

            if (codexDecision == CodexApprovalDecision.Accept)
            {
                grantId = Store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Command,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: targetVirtualPath,
                    operationId: opId,
                    taskId: existing.TaskId,
                    stepId: linkedStep?.Id ?? existing.StepId,
                    reason: "Approved MCP/plugin tool execution once").Id;
            }
            else if (codexDecision == CodexApprovalDecision.AcceptForSession)
            {
                bool isTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
                grantId = Store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Command,
                    scopeKind: isTaskScope ? WorkGrantScopeKind.Task : WorkGrantScopeKind.ProjectScope,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: providerScopePath,
                    taskId: existing.TaskId,
                    stepId: linkedStep?.Id ?? existing.StepId,
                    reason: isTaskScope ? "Approved MCP/plugin tools for task" : "Approved MCP/plugin tools for project").Id;
            }
            else
            {
                grantId = Store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Command,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Deny,
                    virtualScopePath: targetVirtualPath,
                    operationId: opId,
                    taskId: existing.TaskId,
                    stepId: linkedStep?.Id ?? existing.StepId,
                    reason: "Denied MCP/plugin tool execution").Id;

                if (linkedStep is not null &&
                    linkedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                {
                    _ = Store.TransitionConnectorWorkStep(
                        stepId: linkedStep.Id,
                        status: WorkStepStatus.Denied,
                        outcomeSummary: "Denied by user approval decision.",
                        errorCode: "permission_denied",
                        historyEventKind: "mcp_tool_denied",
                        approvalOrGrantId: grantId);
                }
            }
        }
        else if (reqKey.StartsWith("cloud_write:", StringComparison.OrdinalIgnoreCase))
        {
            string wbId = reqKey["cloud_write:".Length..];
            var wb = Store.GetConnectorWritebackRecord(wbId);
            string? effStepId = wb?.StepId ?? existing.StepId;
            var linkedStep = !string.IsNullOrWhiteSpace(effStepId) ? Store.GetWorkStep(effStepId) : null;
            string opId = linkedStep?.OperationId ?? existing.OperationId ?? $"cloud_write_op_{existing.Id}";
            string targetVirtualPath = wb is not null
                ? Store.GetCloudWriteGrantPath(project.Id, wb.ConnectorId, wb.RemoteItemId)
                : (!string.IsNullOrWhiteSpace(existing.GrantRoot)
                    ? existing.GrantRoot!
                    : Store.GetConnectorProjectGrantRoot(project.Id));
            string connectorScopePath = wb is not null
                ? Store.GetCloudConnectorGrantRoot(project.Id, wb.ConnectorId)
                : Store.GetConnectorProjectGrantRoot(project.Id);

            if (codexDecision == CodexApprovalDecision.Accept)
            {
                grantId = Store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Write,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: targetVirtualPath,
                    operationId: opId,
                    taskId: existing.TaskId,
                    stepId: effStepId,
                    reason: "Approved cloud write-back once").Id;

                if (wb is not null)
                    _ = Store.UpdateConnectorWritebackRecord(wb.Id, wb.Status, grantId: grantId);
            }
            else if (codexDecision == CodexApprovalDecision.AcceptForSession)
            {
                bool isTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
                grantId = Store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Write,
                    scopeKind: isTaskScope ? WorkGrantScopeKind.Task : WorkGrantScopeKind.ProjectScope,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: connectorScopePath,
                    taskId: existing.TaskId,
                    stepId: effStepId,
                    reason: isTaskScope ? "Approved cloud write-backs for task" : "Approved cloud write-backs for project").Id;

                if (wb is not null)
                    _ = Store.UpdateConnectorWritebackRecord(wb.Id, wb.Status, grantId: grantId);
            }
            else
            {
                grantId = Store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Write,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Deny,
                    virtualScopePath: targetVirtualPath,
                    operationId: opId,
                    taskId: existing.TaskId,
                    stepId: effStepId,
                    reason: "Denied cloud write-back").Id;

                if (wb is { Status: ConnectorWritebackStatus.Staged or ConnectorWritebackStatus.AwaitingApproval })
                {
                    _ = Store.UpdateConnectorWritebackRecord(
                        wb.Id,
                        ConnectorWritebackStatus.Denied,
                        grantId: grantId,
                        summary: "Write-back denied by user approval decision.");
                }

                if (linkedStep is not null &&
                    linkedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                {
                    _ = Store.TransitionConnectorWorkStep(
                        stepId: linkedStep.Id,
                        status: WorkStepStatus.Denied,
                        outcomeSummary: "Denied cloud write-back by user approval decision.",
                        errorCode: "permission_denied",
                        historyEventKind: "connector_writeback_denied",
                        approvalOrGrantId: grantId);
                }
            }
        }
        else if (IsM8ApprovalRequestKey(reqKey))
        {
            grantId = ResolveM8ApprovalGrant(project, existing, reqKey, codexDecision, normalizedDecision);
        }
        else if (string.IsNullOrWhiteSpace(project.RootPath) &&
                 reqKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase))
        {
            string planOpId = $"plan_op_{existing.TaskId}";
            string virtualRoot = Store.GetConnectorProjectGrantRoot(project.Id);
            if (codexDecision == CodexApprovalDecision.Accept)
            {
                grantId = Store.RecordConnectorWorkGrant(
                    project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                    virtualScopePath: virtualRoot, operationId: planOpId, taskId: existing.TaskId, stepId: existing.StepId, reason: "Approved rootless task plan").Id;
            }
            else if (codexDecision == CodexApprovalDecision.AcceptForSession)
            {
                bool isTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
                var scopeKind = isTaskScope ? WorkGrantScopeKind.Task : WorkGrantScopeKind.ProjectScope;
                string reasonText = isTaskScope ? "Approved rootless task plan" : "Approved rootless project plan";
                grantId = Store.RecordConnectorWorkGrant(
                    project.Id, WorkCapability.Command, scopeKind, WorkGrantDecision.Allow,
                    virtualScopePath: virtualRoot, taskId: existing.TaskId, reason: reasonText).Id;
                _ = Store.RecordConnectorWorkGrant(
                    project.Id, WorkCapability.Write, scopeKind, WorkGrantDecision.Allow,
                    virtualScopePath: virtualRoot, taskId: existing.TaskId, reason: reasonText);
            }
            else
            {
                grantId = Store.RecordConnectorWorkGrant(
                    project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Deny,
                    virtualScopePath: virtualRoot, operationId: planOpId, taskId: existing.TaskId, stepId: existing.StepId, reason: "Denied rootless task plan").Id;
            }
        }
        else if (!string.IsNullOrWhiteSpace(project.RootPath))
        {
            if (reqKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase))
            {
                string planOpId = $"plan_op_{existing.TaskId}";
                if (codexDecision == CodexApprovalDecision.Accept)
                {
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                        scopePath: ".", operationId: planOpId, taskId: existing.TaskId, stepId: existing.StepId, reason: "Approved task plan").Id;
                }
                else if (codexDecision == CodexApprovalDecision.AcceptForSession)
                {
                    bool isTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
                    var scopeKind = isTaskScope ? WorkGrantScopeKind.Task : WorkGrantScopeKind.ProjectScope;
                    string reasonText = isTaskScope ? "Approved task plan" : "Approved project plan";
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Write, scopeKind, WorkGrantDecision.Allow,
                        scopePath: ".", taskId: existing.TaskId, reason: reasonText).Id;
                    _ = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Command, scopeKind, WorkGrantDecision.Allow,
                        scopePath: ".", taskId: existing.TaskId, reason: reasonText);
                }
                else
                {
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Deny,
                        scopePath: ".", operationId: planOpId, taskId: existing.TaskId, stepId: existing.StepId, reason: "Denied task plan").Id;
                }
            }
            else if (reqKey.StartsWith("write:", StringComparison.OrdinalIgnoreCase))
            {
                string scId = reqKey["write:".Length..];
                var sc = Store.GetWorkStagedChange(scId);
                string scopePath = sc?.RelativePath ?? existing.GrantRoot ?? ".";
                string opId = sc?.OperationId ?? existing.OperationId ?? $"write_op_{existing.Id}";
                if (codexDecision == CodexApprovalDecision.Accept)
                {
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                        scopePath: scopePath, operationId: opId, taskId: existing.TaskId, stepId: sc?.StepId ?? existing.StepId, reason: "Approved edit once").Id;
                }
                else if (codexDecision == CodexApprovalDecision.AcceptForSession)
                {
                    bool isTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Write,
                        isTaskScope ? WorkGrantScopeKind.Task : WorkGrantScopeKind.ProjectScope,
                        WorkGrantDecision.Allow,
                        scopePath: ".", taskId: existing.TaskId, stepId: sc?.StepId ?? existing.StepId,
                        reason: isTaskScope ? "Approved edits for task" : "Approved edits for project").Id;
                }
                else
                {
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Deny,
                        scopePath: scopePath, operationId: opId, taskId: existing.TaskId, stepId: sc?.StepId ?? existing.StepId, reason: "Denied edit").Id;
                    if (sc is { Status: WorkStagedChangeStatus.Staged })
                        _ = Coordinator.FileTools.DenyStagedChange(sc.Id, "Denied by user approval decision.");
                }
            }
            else if (reqKey.StartsWith("command:", StringComparison.OrdinalIgnoreCase))
            {
                string cmdId = reqKey["command:".Length..];
                var cmdRun = Store.GetWorkCommandRun(cmdId);
                string opId = cmdRun?.OperationId ?? existing.OperationId ?? $"cmd_op_{existing.Id}";
                if (codexDecision == CodexApprovalDecision.Accept)
                {
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                        scopePath: ".", operationId: opId, taskId: existing.TaskId, stepId: cmdRun?.StepId ?? existing.StepId, reason: "Approved command once").Id;
                }
                else if (codexDecision == CodexApprovalDecision.AcceptForSession)
                {
                    bool isTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Command,
                        isTaskScope ? WorkGrantScopeKind.Task : WorkGrantScopeKind.ProjectScope,
                        WorkGrantDecision.Allow,
                        scopePath: ".", taskId: existing.TaskId, stepId: cmdRun?.StepId ?? existing.StepId,
                        reason: isTaskScope ? "Approved commands for task" : "Approved commands for project").Id;
                }
                else
                {
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, WorkCapability.Command, WorkGrantScopeKind.Once, WorkGrantDecision.Deny,
                        scopePath: ".", operationId: opId, taskId: existing.TaskId, stepId: cmdRun?.StepId ?? existing.StepId, reason: "Denied command").Id;
                    if (cmdRun is { Status: WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted })
                        _ = Store.MarkCommandPreviewDenied(cmdRun.CommandRunId, "Denied by user approval decision.");
                }
            }
            else
            {
                WorkCapability cap = existing.Kind == CodexApprovalKind.CommandExecution ? WorkCapability.Command : WorkCapability.Write;
                string opId = existing.OperationId ?? $"native_op_{existing.Id}";
                string scopePath = string.IsNullOrWhiteSpace(existing.GrantRoot) ? "." : existing.GrantRoot!;
                try
                {
                    _ = WorkFileTools.ResolveWorkScopedPath(project.RootPath, scopePath, allowRootItself: true);
                }
                catch
                {
                    scopePath = ".";
                }

                if (codexDecision == CodexApprovalDecision.Accept)
                {
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, cap, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                        scopePath: scopePath, operationId: opId, taskId: existing.TaskId, stepId: existing.StepId, reason: "Approved native request once").Id;
                }
                else if (codexDecision == CodexApprovalDecision.AcceptForSession)
                {
                    bool isTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, cap,
                        isTaskScope ? WorkGrantScopeKind.Task : WorkGrantScopeKind.ProjectScope,
                        WorkGrantDecision.Allow,
                        scopePath: ".", taskId: existing.TaskId, stepId: existing.StepId,
                        reason: isTaskScope ? "Approved native requests for task" : "Approved native requests for project").Id;
                }
                else
                {
                    grantId = Coordinator.FileTools.RecordGrant(
                        project.Id, cap, WorkGrantScopeKind.Once, WorkGrantDecision.Deny,
                        scopePath: scopePath, operationId: opId, taskId: existing.TaskId, stepId: existing.StepId, reason: "Denied native request").Id;
                }
            }
        }

        if (codexDecision == CodexApprovalDecision.Decline)
        {
            if (!string.IsNullOrWhiteSpace(existing.StepId) &&
                Store.GetWorkStep(existing.StepId) is { } deniedStep &&
                deniedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
            {
                _ = Store.TransitionConnectorWorkStep(
                    stepId: deniedStep.Id,
                    status: WorkStepStatus.Denied,
                    outcomeSummary: "Denied by user approval decision.",
                    errorCode: "permission_denied",
                    incrementExecutionCount: false,
                    historyEventKind: "step_denied",
                    approvalOrGrantId: grantId);
            }

            if (!string.IsNullOrWhiteSpace(existing.TaskId) &&
                !_activeRuns.Values.Any(h => string.Equals(h.TaskId, existing.TaskId, StringComparison.Ordinal)) &&
                Store.ListWorkApprovals(existing.TaskId).All(static a => a.Status != WorkApprovalStatus.Pending) &&
                Store.GetWorkTask(existing.TaskId) is { Status: WorkTaskStatus.AwaitingApproval } idleDeniedTask)
            {
                bool allStepsDenied = idleDeniedTask.Steps.Count > 0 &&
                                      idleDeniedTask.Steps.All(static s => s.Status == WorkStepStatus.Denied);
                _ = Store.SetWorkTaskStatus(
                    idleDeniedTask.Id,
                    allStepsDenied ? WorkTaskStatus.Failed : WorkTaskStatus.Paused,
                    allStepsDenied ? "task_failed" : "task_paused",
                    "Approval denied by user.");
            }
        }

        // Update any linked approval activity item
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var act in Store.ListWorkActivityItems(project.Id, existing.TaskId))
        {
            if (string.Equals(act.ApprovalId, existing.Id, StringComparison.Ordinal))
            {
                _ = Store.UpsertWorkActivityItem(act with
                {
                    Status = "resolved",
                    Summary = $"Resolved ({normalizedDecision})",
                    UpdatedUtc = now
                });
            }
        }

        return (resolved, normalizedDecision, grantId);
    }

    private bool TryResolveMcpOrPluginGrantPathsFromRequestKey(
        string projectId,
        string reqKey,
        out string? providerRoot,
        out string? targetPath)
    {
        providerRoot = null;
        targetPath = null;
        if (string.IsNullOrWhiteSpace(reqKey))
            return false;

        string[] parts = reqKey.Split(':');
        if (parts.Length >= 5 &&
            string.Equals(parts[0], "mcp", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(parts[1], "plugin", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(parts[2]) &&
            !string.IsNullOrWhiteSpace(parts[3]))
        {
            providerRoot = Store.GetPluginGrantRoot(projectId, parts[2]);
            targetPath = Store.GetPluginToolGrantPath(projectId, parts[2], parts[3]);
            return true;
        }

        if (parts.Length >= 4 &&
            string.Equals(parts[0], "plugin", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(parts[1]) &&
            !string.IsNullOrWhiteSpace(parts[2]))
        {
            providerRoot = Store.GetPluginGrantRoot(projectId, parts[1]);
            targetPath = Store.GetPluginToolGrantPath(projectId, parts[1], parts[2]);
            return true;
        }

        if (parts.Length >= 4 &&
            string.Equals(parts[0], "mcp", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(parts[1]) &&
            !string.IsNullOrWhiteSpace(parts[2]))
        {
            providerRoot = Store.GetMcpServerGrantRoot(projectId, parts[1]);
            targetPath = Store.GetMcpToolGrantPath(projectId, parts[1], parts[2]);
            return true;
        }

        return false;
    }

    public string BuildSystemInstructions(
        WorkspaceProject project,
        string? threadId,
        ChatConnection connection,
        string userPrompt,
        IReadOnlyList<string>? explicitMentionRelPaths = null,
        IReadOnlyList<ChatAttachment>? explicitAttachments = null,
        string? taskId = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(connection);

        IReadOnlyList<string> effectiveMentions = explicitMentionRelPaths
            ?? (!string.IsNullOrWhiteSpace(project.RootPath) && !string.IsNullOrWhiteSpace(userPrompt)
                ? ParseAndValidatePromptMentions(project, userPrompt)
                : []);
        EnsureMentionsNotReadDenied(project, effectiveMentions, taskId);

        var binding = !string.IsNullOrWhiteSpace(threadId) ? Store.GetThreadBinding(threadId) : null;
        bool isPrivateThread = binding?.IsPrivate ?? false;

        var explicitAssets = new List<WorkspaceAsset>();
        if (effectiveMentions.Count > 0 && !string.IsNullOrWhiteSpace(project.RootPath))
        {
            string canonicalRoot = ScopedFileExplorer.ValidateAndCanonicalizeRoot(project.RootPath);
            foreach (string rel in effectiveMentions)
            {
                string full = Path.Combine(canonicalRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                if (Store.FindAssetByWorkspacePath(project.Id, full) is { } asset)
                    explicitAssets.Add(asset);
            }
        }

        var candidateMemories = new List<MemoryRecord>();
        candidateMemories.AddRange(Store.ListMemories(project.Id, MemoryScope.Project));
        candidateMemories.AddRange(Store.ListMemories(projectId: null, scope: MemoryScope.Personal));

        var assembled = OutboundContextAssembler.Assemble(
            project: project,
            isPrivateThread: isPrivateThread,
            userPrompt: userPrompt ?? "",
            explicitSelectedAssets: explicitAssets,
            explicitAttachments: explicitAttachments ?? [],
            targetConnection: connection,
            candidateMemories: candidateMemories,
            includePersonalMemories: !isPrivateThread);

        var sb = new StringBuilder();
        bool hasWorkspaceRoot = !string.IsNullOrWhiteSpace(project.RootPath);
        if (hasWorkspaceRoot)
        {
            sb.AppendLine("You are Kittex Work Agent operating inside a scoped local project workspace.");
            sb.AppendLine("Use structured Work tools (`update_plan`, `read_file`, `list_directory`, `search_project`, `edit_file`, `run_command`, `delegate_subagent`, `compare_revisions`) and document artifact tools (`artifact_read`, `artifact_create`, `artifact_revise`, `artifact_compare`, `artifact_annotate`, `artifact_export`) to inspect files, create or revise Office/PDF/text artifacts, apply scoped edits, and run verification checks.");
        }
        else if (WorkspaceStore.IsGeneralWorkProject(project.Id))
        {
            sb.AppendLine("You are Kittex Work Agent operating without a project workspace folder.");
            sb.AppendLine("Use `update_plan`, `delegate_subagent`, document artifact tools (`artifact_read`, `artifact_create`, `artifact_revise`, `artifact_compare`, `artifact_annotate`, `artifact_export`), and available host/automation tools (`host_file`, `run_powershell`, `browser_*`, `uia_*`, `computer_use`, `screen_capture`) or connector tools to complete the user's request.");
        }
        else
        {
            sb.AppendLine($"You are Kittex Work Agent operating in project '{project.Name}' (no workspace folder configured).");
            sb.AppendLine("Use `update_plan`, `delegate_subagent`, document artifact tools (`artifact_read`, `artifact_create`, `artifact_revise`, `artifact_compare`, `artifact_annotate`, `artifact_export`), and available host/automation tools (`host_file`, `run_powershell`, `browser_*`, `uia_*`, `computer_use`, `screen_capture`) or connector tools to complete the user's request.");
        }
        if (!isPrivateThread)
        {
            sb.AppendLine(LeastPrivilegeToolHierarchy.SystemPromptGuidance);
        }
        sb.AppendLine(ChatArtifactCoordinator.ArtifactNoSandboxLinksInstruction);
        sb.AppendLine("When the user asks to receive, attach, package, or download any file in the conversation or remote session (including .zip/.7z/.tar.gz archives, images, SVG/PNG/JPEG, audio/video, binaries, or existing documents), call `artifact_create` with `sourcePath` pointing to that file (or `contentBase64` + `fileName`) so Kittex attaches an exact byte-for-byte downloadable artifact card.");

        if (!string.IsNullOrWhiteSpace(assembled.IncludedInstructions))
        {
            sb.AppendLine();
            sb.AppendLine("Project instructions:");
            sb.AppendLine(assembled.IncludedInstructions);
        }

        if (assembled.IncludedMemories.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Pinned workspace memories:");
            foreach (var mem in assembled.IncludedMemories)
            {
                sb.Append("- ").AppendLine(mem.FactText);
            }
        }

        if (effectiveMentions.Count > 0 && !string.IsNullOrWhiteSpace(project.RootPath))
        {
            string canonicalRoot = ScopedFileExplorer.ValidateAndCanonicalizeRoot(project.RootPath);
            sb.AppendLine();
            sb.AppendLine("Explicitly @-mentioned workspace files:");
            foreach (string rel in effectiveMentions)
            {
                string full = Path.Combine(canonicalRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full) && WorkspacePreviewLoader.TryReadFileText(full, maxBytes: 8 * 1024, out string excerpt, out _))
                {
                    sb.AppendLine($"--- @{rel} ---");
                    sb.AppendLine(excerpt);
                }
                else if (File.Exists(full) &&
                         DocumentIngestionService.TryExtractBoundedAssetExcerpt(
                             full,
                             Path.GetFileName(full),
                             ChatAttachmentValidator.TryGetOfficeOpenXmlMediaType(full) ?? "",
                             maxChars: 6 * 1024,
                             out string docExcerpt))
                {
                    sb.AppendLine($"--- @{rel} ---");
                    sb.AppendLine(docExcerpt);
                }
                else
                {
                    sb.AppendLine($"- @{rel}");
                }
            }
        }

        return sb.ToString().Trim();
    }

    private async Task<string> BuildSupplementalWorkArtifactContextAsync(
        WorkspaceProject project,
        ChatConnection connection,
        WorkPromptRequest request,
        IReadOnlyList<ChatAttachment>? effectiveAttachments,
        string? taskId,
        CancellationToken cancellationToken)
    {
        _ = connection;
        var sb = new StringBuilder();

        if (effectiveAttachments is { Count: > 0 })
        {
            int totalChars = 0;
            const int maxTotalAttachmentContextChars = 28_000;
            foreach (var att in effectiveAttachments)
            {
                if (att.Kind == ChatAttachmentKind.Image)
                    continue;
                if (totalChars >= maxTotalAttachmentContextChars)
                    break;

                var ingested = await Ingestion.IngestAttachmentAsync(att, cancellationToken).ConfigureAwait(false);
                int budget = Math.Min(8_000, maxTotalAttachmentContextChars - totalChars);
                string snippet = TruncateBlock(ingested.StructuredText, budget);
                sb.AppendLine($"[Ingested attachment: {att.FileName}]");
                sb.AppendLine(snippet);
                sb.AppendLine();
                totalChars += snippet.Length;
            }
        }

        if (request.AssetIds is { Count: > 0 })
        {
            foreach (string rawId in request.AssetIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                string trimmedAssetId = rawId.Trim();
                if (Store.GetAsset(trimmedAssetId) is { } asset)
                {
                    DocumentIngestionService.EnsureAssetReadPermitted(Store, asset, project.Id, taskId);
                }

                var ingested = await Ingestion.IngestAssetAsync(Store, trimmedAssetId, project.Id, cancellationToken).ConfigureAwait(false);
                sb.AppendLine($"[Ingested project asset ({trimmedAssetId}): {ingested.FileName}]");
                sb.AppendLine(TruncateBlock(ingested.StructuredText, 10_000));
                sb.AppendLine();
            }
        }

        if (request.LibraryItemIds is { Count: > 0 })
        {
            foreach (string rawLibId in request.LibraryItemIds)
            {
                if (string.IsNullOrWhiteSpace(rawLibId)) continue;
                var ingested = await Ingestion.IngestLibraryItemAsync(Store, rawLibId.Trim(), cancellationToken).ConfigureAwait(false);
                sb.AppendLine($"[Ingested shared library item ({rawLibId.Trim()}): {ingested.FileName}]");
                sb.AppendLine(TruncateBlock(ingested.StructuredText, 10_000));
                sb.AppendLine();
            }
        }

        if (!string.IsNullOrWhiteSpace(request.TargetArtifactId) && Store.GetArtifact(request.TargetArtifactId) is { } targetArt)
        {
            byte[] artBytes = Store.ReadArtifactRevisionBytes(targetArt.Id);
            var ingested = await Ingestion.IngestBytesAsync(targetArt.FileName, targetArt.MediaType, artBytes, renderPagePreviews: false, cancellationToken).ConfigureAwait(false);
            sb.AppendLine($"[Target Artifact: {targetArt.Id} · {targetArt.Title} ({targetArt.FileName}, v{targetArt.CurrentRevisionNumber})]");
            if (!string.IsNullOrWhiteSpace(request.SelectionAnchor))
                sb.AppendLine($"[Selected Anchor: {request.SelectionAnchor}]");
            if (!string.IsNullOrWhiteSpace(request.SelectedText))
                sb.AppendLine($"[Selected Excerpt: {request.SelectedText}]");
            sb.AppendLine(TruncateBlock(ingested.StructuredText, 10_000));
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            bool isPrivateReqThread = !string.IsNullOrWhiteSpace(request.ThreadId) &&
                                      (Store.GetThreadBinding(request.ThreadId)?.IsPrivate ?? false);
            var taskCitations = Store.ListExternalCitations(project.Id)
                .Where(c => string.Equals(c.TaskId, taskId, StringComparison.Ordinal) &&
                            (!isPrivateReqThread ||
                             (!string.IsNullOrWhiteSpace(request.ThreadId) &&
                              !string.IsNullOrWhiteSpace(c.ThreadId) &&
                              string.Equals(c.ThreadId, request.ThreadId.Trim(), StringComparison.Ordinal))))
                .Take(8)
                .ToList();
            if (taskCitations.Count > 0)
            {
                sb.AppendLine("[Cited External Resources]");
                foreach (var cite in taskCitations)
                {
                    string revTag = string.IsNullOrWhiteSpace(cite.RemoteRevisionId) ? "" : $" @ {cite.RemoteRevisionId}";
                    sb.AppendLine($"- [{cite.ProviderLabel} · {cite.Title}] ({cite.ResourceUri}{revTag}, sha256={cite.ContentSha256[..12]}): {cite.Excerpt}");
                }
                sb.AppendLine();
            }
        }

        return sb.ToString().Trim();
    }

    private static string TruncateBlock(string text, int maxChars) =>
        string.IsNullOrEmpty(text) || text.Length <= maxChars ? (text ?? "") : text[..maxChars] + "\n...[truncated]...";

    private void EnsureMentionsNotReadDenied(
        WorkspaceProject project,
        IReadOnlyList<string>? mentionRelPaths,
        string? taskId = null)
    {
        if (mentionRelPaths is not { Count: > 0 } || string.IsNullOrWhiteSpace(project.RootPath))
            return;

        foreach (string rel in mentionRelPaths)
        {
            var check = Coordinator.FileTools.CheckGrant(
                projectId: project.Id,
                capability: WorkCapability.Read,
                targetPath: rel,
                taskId: taskId);
            if (check.Grant?.Decision == WorkGrantDecision.Deny)
            {
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Read permission is explicitly denied for '{rel}'.");
            }
        }
    }

    public static IReadOnlyList<string> ParseAndValidatePromptMentions(WorkspaceProject project, string? prompt)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(prompt))
            return [];

        var rawMentions = ExtractRawMentions(prompt);
        if (rawMentions.Count == 0)
            return [];

        if (string.IsNullOrWhiteSpace(project.RootPath))
            return [];

        var normalized = new List<string>(rawMentions.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawMention in rawMentions)
        {
            if (ScopedFileExplorer.ContainsTrashDirectorySegment(rawMention))
            {
                throw new WorkspaceScopeException("Work @-mentions cannot target internal workspace trash ('.kittex-trash').");
            }

            string canonicalRoot;
            string resolved;
            try
            {
                (canonicalRoot, resolved) = WorkFileTools.ResolveWorkScopedPath(
                    project.RootPath,
                    rawMention,
                    allowRootItself: false);
            }
            catch (WorkspaceValidationException ex) when (ex.Message.Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceScopeException(ex.Message, ex);
            }

            string rel = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, resolved);
            if (seen.Add(rel))
                normalized.Add(rel);
        }

        return normalized;
    }

    private static List<string> ExtractRawMentions(string text)
    {
        var list = new List<string>();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '@')
                continue;

            bool validStart = i == 0 || char.IsWhiteSpace(text[i - 1]) || text[i - 1] is '(' or '[' or '{' or '"' or '\'' or ',' or ';';
            if (!validStart || i + 1 >= text.Length)
                continue;

            int start = i + 1;
            int end = start;
            while (end < text.Length &&
                   !char.IsWhiteSpace(text[end]) &&
                   text[end] is not (',' or ';' or ')' or ']' or '}' or '"' or '\'' or '`'))
            {
                end++;
            }

            if (end <= start)
                continue;

            string token = text[start..end];
            while (token.Length > 1 && token[^1] is '.' or '?' or '!' && !token.EndsWith("..", StringComparison.Ordinal))
            {
                token = token[..^1];
            }

            if (token.Length > 0)
            {
                list.Add(token);
                i = end - 1;
            }
        }

        return list;
    }

    // ==================== Multi-Turn IWorkModelProvider Loop ====================

    private async Task<(string AssistantText, string StreamedAssistantText, TokenUsage? Usage, bool PausedForApproval)> ExecuteModelProviderLoopAsync(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        ChatConnection connection,
        string effectivePrompt,
        string systemInstructions,
        WorkExecutionPolicy policy,
        bool approvePlan,
        bool isResume,
        bool waitForLiveApproval,
        string? inlineDecision,
        int maxIterations,
        WorkAgentRunRecord rootAgentRun,
        string? turnId,
        Action<WorkLiveStreamUpdate>? onProgress,
        IReadOnlyList<ChatAttachment>? turnAttachments,
        CancellationToken cancellationToken,
        Func<string, bool>? toolFilter = null)
    {
        var provider = ResolveModelProvider(connection);
        bool hasWorkspaceRoot = !string.IsNullOrWhiteSpace(project.RootPath);
        var baseTools = BuildWorkToolDefinitions(hasWorkspaceRoot);
        bool isPrivateThread = Store.GetThreadBinding(threadId)?.IsPrivate ?? false;
        IReadOnlyDictionary<string, ConnectorDynamicToolBinding>? connectorToolBindings = null;
        IReadOnlyList<ChatToolDefinition> tools = baseTools;
        if (!isPrivateThread)
        {
            var m8Defs = M8ToolCatalog.GetAllWorkAutomationToolDefinitions();
            IReadOnlyList<ChatToolDefinition> dynDefs = [];
            if (ConnectorRuntime is not null)
            {
                var (discoveredDefs, dynBindings) = await ConnectorRuntime
                    .BuildProjectDynamicToolsAsync(project.Id, includeMutatingTools: true, cancellationToken)
                    .ConfigureAwait(false);
                dynDefs = discoveredDefs;
                connectorToolBindings = dynBindings;
            }

            var combined = new List<ChatToolDefinition>(baseTools.Count + m8Defs.Count + dynDefs.Count);
            combined.AddRange(baseTools);
            combined.AddRange(m8Defs);
            combined.AddRange(dynDefs);
            tools = combined;
        }

        if (toolFilter is not null)
        {
            tools = tools.Where(t => toolFilter(t.Name)).ToList();
        }

        var reasoningSb = new StringBuilder(rootAgentRun.ReasoningTrace);
        var toolSummarySb = new StringBuilder(rootAgentRun.ToolOutputSummary);
        var assistantSb = new StringBuilder();
        var streamedTextSb = new StringBuilder();
        long baseIn = rootAgentRun.InputTokens;
        long baseOut = rootAgentRun.OutputTokens;
        long totalIn = 0;
        long totalOut = 0;

        WorkAgentCheckpointRecord? checkpoint = isResume ? Store.GetWorkAgentCheckpoint(task.Id) : null;
        List<WorkConversationMessage> messages;
        int startIteration = 0;

        if (checkpoint is not null)
        {
            messages = checkpoint.Messages.ToList();
            if (!string.IsNullOrEmpty(checkpoint.AccumulatedAssistantText))
                streamedTextSb.Append(checkpoint.AccumulatedAssistantText);

            var pendingCalls = checkpoint.PendingToolCalls;
            int pausedIdx = Math.Clamp(checkpoint.PausedToolIndex, 0, Math.Max(0, pendingCalls.Count - 1));
            startIteration = checkpoint.RoundIndex + 1;

            if (pendingCalls.Count > 0 && checkpoint.PausedToolIndex < pendingCalls.Count)
            {
                for (int toolIdx = pausedIdx; toolIdx < pendingCalls.Count; toolIdx++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var tc = pendingCalls[toolIdx];
                    bool isResumingPausedSlot = toolIdx == pausedIdx;

                    var (outJson, isErr, stillPaused, pauseMsg) = await ExecuteOrAwaitToolCallInLoopAsync(
                        project: project,
                        taskId: task.Id,
                        threadId: threadId,
                        turnId: turnId,
                        connection: connection,
                        policy: policy,
                        approvePlan: approvePlan,
                        waitForLiveApproval: waitForLiveApproval,
                        inlineDecision: inlineDecision,
                        rootAgentRunId: rootAgentRun.Id,
                        roundIndex: checkpoint.RoundIndex,
                        toolIndex: toolIdx,
                        roundToolCalls: pendingCalls,
                        messages: messages,
                        streamedAssistantText: streamedTextSb.ToString(),
                        isResumingExistingPausedStep: isResumingPausedSlot,
                        checkpointPausedStepId: isResumingPausedSlot ? checkpoint.PausedStepId : null,
                        turnAttachments: turnAttachments,
                        connectorToolBindings: connectorToolBindings,
                        toolSummarySb: toolSummarySb,
                        onProgress: onProgress,
                        cancellationToken: cancellationToken,
                        toolFilter: toolFilter).ConfigureAwait(false);

                    if (stillPaused)
                    {
                        int inP = (int)Math.Max(8, baseIn + totalIn > 0 ? baseIn + totalIn : EstimateTokens(effectivePrompt));
                        int outP = (int)Math.Max(8, baseOut + totalOut > 0 ? baseOut + totalOut : EstimateTokens(reasoningSb.ToString()));
                        var curRun = Store.GetWorkAgentRun(rootAgentRun.Id) ?? rootAgentRun;
                        _ = Store.UpsertWorkAgentRun(curRun with
                        {
                            ReasoningTrace = reasoningSb.ToString(),
                            ToolOutputSummary = toolSummarySb.ToString(),
                            InputTokens = inP,
                            OutputTokens = outP,
                            TotalTokens = inP + outP,
                            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                        });
                        return (pauseMsg ?? "Paused awaiting user approval.", streamedTextSb.ToString(), new TokenUsage(inP, outP), true);
                    }

                    messages.Add(new WorkConversationMessage(
                        Role: "tool",
                        Content: outJson,
                        ToolCallId: tc.Id,
                        ToolName: tc.Name,
                        IsError: isErr));
                }

                Store.DeleteWorkAgentCheckpoint(task.Id);
            }
        }
        else
        {
            // Fallback for legacy/manual steps created without a model-loop checkpoint
            var resumedOutputs = new List<string>();
            if (isResume)
            {
                bool pausedAgain = await DrainApprovedPendingStepArtifactsAsync(
                    project, task, threadId, turnId, connection, rootAgentRun.Id, policy, approvePlan, inlineDecision,
                    turnAttachments, toolSummarySb, resumedOutputs, onProgress, cancellationToken).ConfigureAwait(false);
                if (pausedAgain)
                {
                    int inP = (int)Math.Max(8, baseIn + totalIn);
                    int outP = (int)Math.Max(8, baseOut + totalOut);
                    string pausedText = "Paused awaiting remaining approval decision.";
                    return (pausedText, streamedTextSb.ToString(), new TokenUsage(inP, outP), true);
                }
            }

            messages = BuildInitialModelMessages(connection, threadId, effectivePrompt, isResume, resumedOutputs, turnAttachments);
        }

        int loopLimit = Math.Max(maxIterations, startIteration + maxIterations);
        for (int iteration = startIteration; iteration < loopLimit; iteration++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var turnThinking = new StringBuilder();
            List<AnthropicThinkingBlock>? turnThinkingBlocks = null;
            var turnText = new StringBuilder();
            var turnToolCalls = new List<ChatToolCall>();
            long? turnIn = null;
            long? turnOut = null;
            string thinkingActId = $"act_think_{rootAgentRun.Id}_{iteration}";

            await foreach (var ev in provider.StreamWorkTurnAsync(
                new WorkModelTurnRequest(
                    Connection: connection,
                    ProjectId: project.Id,
                    ProjectRootPath: project.RootPath,
                    SystemInstructions: systemInstructions,
                    Messages: messages,
                    Tools: tools,
                    Policy: policy,
                    ThreadId: threadId,
                    TaskId: task.Id,
                    AgentRunId: rootAgentRun.Id),
                cancellationToken).ConfigureAwait(false))
            {
                switch (ev.Kind)
                {
                    case WorkModelEventKind.ThinkingDelta:
                        if (ev.ThinkingBlock is not null)
                            (turnThinkingBlocks ??= []).Add(ev.ThinkingBlock);
                        if (!string.IsNullOrEmpty(ev.Delta))
                        {
                            turnThinking.Append(ev.Delta);
                            var savedThink = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                                Id: thinkingActId,
                                ProjectId: project.Id,
                                TaskId: task.Id,
                                ThreadId: threadId,
                                TurnId: turnId,
                                AgentRunId: rootAgentRun.Id,
                                SequenceOrder: 0,
                                Kind: WorkActivityKind.Thinking,
                                Title: "Thinking",
                                Summary: TruncateLine(turnThinking.ToString(), 96),
                                BodyText: turnThinking.ToString(),
                                TargetPath: null,
                                LinesAdded: 0,
                                LinesRemoved: 0,
                                Status: "running",
                                IsCollapsedByDefault: true,
                                StagedChangeId: null,
                                CommandRunId: null,
                                ApprovalId: null,
                                CreatedUtc: 0,
                                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "thinking_delta", ev.Delta, Activity: savedThink));
                        }
                        break;

                    case WorkModelEventKind.TextDelta:
                        if (!string.IsNullOrEmpty(ev.Delta))
                        {
                            turnText.Append(ev.Delta);
                            streamedTextSb.Append(ev.Delta);
                            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "text_delta", ev.Delta));
                        }
                        break;

                    case WorkModelEventKind.ToolCall:
                        if (ev.ToolCall is not null)
                            turnToolCalls.Add(ev.ToolCall);
                        break;

                    case WorkModelEventKind.Usage:
                        if (ev.Usage is not null)
                        {
                            if (ev.Usage.InputTokens.HasValue)
                                turnIn = ev.Usage.InputTokens;
                            if (ev.Usage.OutputTokens.HasValue)
                                turnOut = ev.Usage.OutputTokens;
                        }
                        break;

                    case WorkModelEventKind.Error:
                        throw new ProviderException(ProviderErrorKind.RequestRejected, ev.ErrorMessage ?? "Model stream error.");
                }
            }

            totalIn += turnIn.GetValueOrDefault();
            totalOut += turnOut.GetValueOrDefault();

            if (turnThinking.Length > 0)
            {
                AppendLine(reasoningSb, turnThinking.ToString());
                _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: thinkingActId,
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRun.Id,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Thinking,
                    Title: "Thought through step",
                    Summary: TruncateLine(turnThinking.ToString(), 96),
                    BodyText: turnThinking.ToString(),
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
            }

            if (turnToolCalls.Count == 0)
            {
                assistantSb.Append(turnText);
                break;
            }

            messages.Add(new WorkConversationMessage(
                Role: "assistant",
                Content: turnText.ToString(),
                ReasoningText: turnThinking.Length > 0 ? turnThinking.ToString() : null,
                ToolCalls: turnToolCalls,
                ThinkingBlocks: turnThinkingBlocks));

            bool pausedOnTool = false;
            string pauseSummaryText = "";

            for (int toolIdx = 0; toolIdx < turnToolCalls.Count; toolIdx++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var toolCall = turnToolCalls[toolIdx];
                var execOutcome = await ExecuteOrAwaitToolCallInLoopAsync(
                    project: project,
                    taskId: task.Id,
                    threadId: threadId,
                    turnId: turnId,
                    connection: connection,
                    policy: policy,
                    approvePlan: approvePlan,
                    waitForLiveApproval: waitForLiveApproval,
                    inlineDecision: inlineDecision,
                    rootAgentRunId: rootAgentRun.Id,
                    roundIndex: iteration,
                    toolIndex: toolIdx,
                    roundToolCalls: turnToolCalls,
                    messages: messages,
                    streamedAssistantText: streamedTextSb.ToString(),
                    isResumingExistingPausedStep: false,
                    checkpointPausedStepId: null,
                    turnAttachments: turnAttachments,
                    connectorToolBindings: connectorToolBindings,
                    toolSummarySb: toolSummarySb,
                    onProgress: onProgress,
                    cancellationToken: cancellationToken,
                    toolFilter: toolFilter).ConfigureAwait(false);

                if (execOutcome.PausedForApproval)
                {
                    pausedOnTool = true;
                    pauseSummaryText = execOutcome.PauseMessage ?? "Paused awaiting user approval.";
                    break;
                }

                messages.Add(new WorkConversationMessage(
                    Role: "tool",
                    Content: execOutcome.OutputJson,
                    ToolCallId: toolCall.Id,
                    ToolName: toolCall.Name,
                    IsError: execOutcome.IsError));
            }

            if (pausedOnTool)
            {
                int inP = (int)Math.Max(8, baseIn + totalIn > 0 ? baseIn + totalIn : EstimateTokens(effectivePrompt));
                int outP = (int)Math.Max(8, baseOut + totalOut > 0 ? baseOut + totalOut : EstimateTokens(reasoningSb.ToString()));
                var curRun = Store.GetWorkAgentRun(rootAgentRun.Id) ?? rootAgentRun;
                _ = Store.UpsertWorkAgentRun(curRun with
                {
                    ReasoningTrace = reasoningSb.ToString(),
                    ToolOutputSummary = toolSummarySb.ToString(),
                    InputTokens = inP,
                    OutputTokens = outP,
                    TotalTokens = inP + outP,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                });
                return (pauseSummaryText, streamedTextSb.ToString(), new TokenUsage(inP, outP), true);
            }
        }

        if (assistantSb.Length == 0 && maxIterations >= 16 && messages.Count > 0 && messages[^1].Role == "tool")
        {
            cancellationToken.ThrowIfCancellationRequested();
            var synthMessages = new List<WorkConversationMessage>(messages.Count + 1);
            synthMessages.AddRange(messages);
            synthMessages.Add(new WorkConversationMessage(
                Role: "user",
                Content: "Tool budget reached. Please provide a thorough final summary and answer now based on all the files and outputs inspected so far."));

            var synthText = new StringBuilder();
            long? synthIn = null;
            long? synthOut = null;
            await foreach (var ev in provider.StreamWorkTurnAsync(
                new WorkModelTurnRequest(
                    Connection: connection,
                    ProjectId: project.Id,
                    ProjectRootPath: project.RootPath,
                    SystemInstructions: systemInstructions,
                    Messages: synthMessages,
                    Tools: [],
                    Policy: policy,
                    ThreadId: threadId,
                    TaskId: task.Id,
                    AgentRunId: rootAgentRun.Id),
                cancellationToken).ConfigureAwait(false))
            {
                switch (ev.Kind)
                {
                    case WorkModelEventKind.TextDelta:
                        if (!string.IsNullOrEmpty(ev.Delta))
                        {
                            synthText.Append(ev.Delta);
                            streamedTextSb.Append(ev.Delta);
                            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "text_delta", ev.Delta));
                        }
                        break;
                    case WorkModelEventKind.Usage:
                        if (ev.Usage is not null)
                        {
                            if (ev.Usage.InputTokens.HasValue) synthIn = ev.Usage.InputTokens;
                            if (ev.Usage.OutputTokens.HasValue) synthOut = ev.Usage.OutputTokens;
                        }
                        break;
                }
            }

            totalIn += synthIn.GetValueOrDefault();
            totalOut += synthOut.GetValueOrDefault();
            if (synthText.Length > 0)
            {
                assistantSb.Append(synthText);
            }
        }

        if (assistantSb.Length == 0 && streamedTextSb.Length > 0)
        {
            assistantSb.Append(streamedTextSb);
        }

        if (assistantSb.Length == 0)
        {
            var changes = !string.IsNullOrWhiteSpace(project.RootPath)
                ? Coordinator.FileTools.GetProjectChangesSummary(project.Id, task.Id)
                : new WorkChangesSummary(project.Id, WorkDiffPresentationKind.Coding, 0, 0, 0, []);
            assistantSb.Append($"Completed Work turn ({changes.TouchedFilesCount} touched file(s), +{changes.TotalLinesAdded} / −{changes.TotalLinesRemoved}).");
        }

        int finalInTok = (int)Math.Max(8, baseIn + totalIn > 0 ? baseIn + totalIn : EstimateTokens(effectivePrompt));
        int finalOutTok = (int)Math.Max(8, baseOut + totalOut > 0 ? baseOut + totalOut : EstimateTokens(assistantSb.ToString()));
        var finalRunBase = Store.GetWorkAgentRun(rootAgentRun.Id) ?? rootAgentRun;
        _ = Store.UpsertWorkAgentRun(finalRunBase with
        {
            ReasoningTrace = reasoningSb.ToString(),
            ToolOutputSummary = toolSummarySb.ToString(),
            InputTokens = finalInTok,
            OutputTokens = finalOutTok,
            TotalTokens = finalInTok + finalOutTok,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        return (assistantSb.ToString(), assistantSb.ToString(), new TokenUsage(finalInTok, finalOutTok), false);
    }

    private async Task<(WorkApprovalRecord Approval, string NormalizedDecision, string? GrantId)> AwaitLiveApprovalDecisionAsync(
        string projectId,
        string taskId,
        string threadId,
        string rootAgentRunId,
        WorkApprovalRecord pendingApproval,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<(WorkApprovalRecord Approval, string NormalizedDecision, string? GrantId)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var waiter = new LiveApprovalWaiter(pendingApproval.Id, projectId, taskId, rootAgentRunId, tcs);
        _liveApprovalWaiters[pendingApproval.Id] = waiter;

        (WorkApprovalRecord Approval, string NormalizedDecision, string? GrantId) result;
        try
        {
            long waitTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (Store.GetWorkAgentRun(rootAgentRunId) is { } runBeforeWait)
            {
                var waitingRun = Store.UpsertWorkAgentRun(runBeforeWait with
                {
                    Status = WorkAgentRunStatus.WaitingApproval,
                    UpdatedUtc = waitTs
                });
                _ = Store.SetWorkTaskStatus(taskId, WorkTaskStatus.AwaitingApproval);
                onProgress?.Invoke(new WorkLiveStreamUpdate(projectId, taskId, threadId, waitingRun.Id, "waiting_approval", AgentRun: waitingRun));
            }

            // Guard against race if approval was already resolved in SQLite right before waiter registration
            if (!tcs.Task.IsCompleted &&
                Store.GetWorkApproval(pendingApproval.Id) is { Status: WorkApprovalStatus.Resolved } alreadyResolved)
            {
                string norm = alreadyResolved.Decision == CodexApprovalDecision.Decline ? "deny" : "allow_once";
                result = (alreadyResolved, norm, null);
            }
            else
            {
                result = await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _liveApprovalWaiters.TryRemove(pendingApproval.Id, out _);
        }

        long resumeTs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (Store.GetWorkAgentRun(rootAgentRunId) is { } runAfterWait)
        {
            var resumedRun = Store.UpsertWorkAgentRun(runAfterWait with
            {
                Status = WorkAgentRunStatus.Running,
                ErrorCode = null,
                CompletedUtc = null,
                UpdatedUtc = resumeTs
            });
            _ = Store.SetWorkTaskStatus(taskId, WorkTaskStatus.Running);
            onProgress?.Invoke(new WorkLiveStreamUpdate(projectId, taskId, threadId, resumedRun.Id, "agent_resumed", AgentRun: resumedRun));
        }

        return result;
    }

    private async Task<(string OutputJson, bool IsError, bool PausedForApproval, string? PauseMessage)> ExecuteOrAwaitToolCallInLoopAsync(
        WorkspaceProject project,
        string taskId,
        string threadId,
        string? turnId,
        ChatConnection connection,
        WorkExecutionPolicy policy,
        bool approvePlan,
        bool waitForLiveApproval,
        string? inlineDecision,
        string rootAgentRunId,
        int roundIndex,
        int toolIndex,
        IReadOnlyList<ChatToolCall> roundToolCalls,
        List<WorkConversationMessage> messages,
        string streamedAssistantText,
        bool isResumingExistingPausedStep,
        string? checkpointPausedStepId,
        IReadOnlyList<ChatAttachment>? turnAttachments,
        IReadOnlyDictionary<string, ConnectorDynamicToolBinding>? connectorToolBindings,
        StringBuilder toolSummarySb,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken,
        Func<string, bool>? toolFilter = null)
    {
        var toolCall = roundToolCalls[toolIndex];
        Func<string, bool>? effFilter = toolFilter
            ?? (_activeRuns.TryGetValue(rootAgentRunId, out var runHandle) ? runHandle.ToolFilter : null);
        if (effFilter is not null && !effFilter(toolCall.Name))
        {
            string blockedMessage = $"Tool '{toolCall.Name}' is disabled by the host Remote Control Capability Ceiling.";
            if (isResumingExistingPausedStep)
            {
                var taskSnap = Store.RequireWorkTask(taskId);
                var existingStep = (!string.IsNullOrWhiteSpace(checkpointPausedStepId)
                        ? taskSnap.Steps.FirstOrDefault(s => string.Equals(s.Id, checkpointPausedStepId, StringComparison.Ordinal))
                        : null)
                    ?? FindPausedStepForCheckpoint(taskSnap);
                if (existingStep is not null &&
                    existingStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                {
                    _ = Store.TransitionConnectorWorkStep(
                        stepId: existingStep.Id,
                        status: WorkStepStatus.Denied,
                        outcomeSummary: blockedMessage,
                        errorCode: "capability_ceiling_exceeded",
                        incrementExecutionCount: false,
                        historyEventKind: "capability_ceiling_blocked");
                }
            }

            AppendLine(toolSummarySb, $"[{toolCall.Name}:denied] {blockedMessage}");
            return (JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "capability_ceiling_exceeded",
                message = blockedMessage
            }), true, false, null);
        }

        (string OutputJson, bool IsError, bool PausedForApproval, string? PauseMessage) outcome;
        string? pausedStepId = null;

        try
        {
            if (isResumingExistingPausedStep)
            {
                var currentTask = Store.RequireWorkTask(taskId);
                var pausedStep = (!string.IsNullOrWhiteSpace(checkpointPausedStepId)
                        ? currentTask.Steps.FirstOrDefault(s => string.Equals(s.Id, checkpointPausedStepId, StringComparison.Ordinal))
                        : null)
                    ?? FindPausedStepForCheckpoint(currentTask);
                pausedStepId = pausedStep?.Id;
                if (pausedStep is not null)
                {
                    outcome = await ResumePausedToolCallStepAsync(
                        project: project,
                        taskId: taskId,
                        pausedStep: pausedStep,
                        toolCall: toolCall,
                        threadId: threadId,
                        turnId: turnId,
                        connection: connection,
                        policy: policy,
                        approvePlan: approvePlan,
                        inlineDecision: inlineDecision,
                        rootAgentRunId: rootAgentRunId,
                        turnAttachments: turnAttachments,
                        connectorToolBindings: connectorToolBindings,
                        toolSummarySb: toolSummarySb,
                        onProgress: onProgress,
                        cancellationToken: cancellationToken,
                        toolFilter: effFilter).ConfigureAwait(false);
                }
                else
                {
                    outcome = await ExecuteModelToolCallAsync(
                        project: project,
                        taskId: taskId,
                        threadId: threadId,
                        turnId: turnId,
                        connection: connection,
                        policy: policy,
                        approvePlan: approvePlan,
                        inlineDecision: inlineDecision,
                        rootAgentRunId: rootAgentRunId,
                        toolCall: toolCall,
                        turnAttachments: turnAttachments,
                        connectorToolBindings: connectorToolBindings,
                        toolSummarySb: toolSummarySb,
                        onProgress: onProgress,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (outcome.PausedForApproval)
                    {
                        pausedStepId = FindPausedStepForCheckpoint(Store.RequireWorkTask(taskId))?.Id;
                    }
                }
            }
            else
            {
                outcome = await ExecuteModelToolCallAsync(
                    project: project,
                    taskId: taskId,
                    threadId: threadId,
                    turnId: turnId,
                    connection: connection,
                    policy: policy,
                    approvePlan: approvePlan,
                    inlineDecision: inlineDecision,
                    rootAgentRunId: rootAgentRunId,
                    toolCall: toolCall,
                    turnAttachments: turnAttachments,
                    connectorToolBindings: connectorToolBindings,
                    toolSummarySb: toolSummarySb,
                    onProgress: onProgress,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                if (outcome.PausedForApproval)
                {
                    pausedStepId = FindPausedStepForCheckpoint(Store.RequireWorkTask(taskId))?.Id;
                }
            }
        }
        catch (Exception ex) when (IsRecoverableToolFilesystemOrOsException(ex) && !cancellationToken.IsCancellationRequested)
        {
            outcome = FormatRecoverableToolOsException(toolCall.Name, ex, toolSummarySb);
        }

        HashSet<string>? consumedPreResolvedIds = null;
        while (outcome.PausedForApproval)
        {
            if (string.IsNullOrWhiteSpace(pausedStepId))
            {
                pausedStepId = FindPausedStepForCheckpoint(Store.RequireWorkTask(taskId))?.Id;
            }

            _ = Store.UpsertWorkAgentCheckpoint(new WorkAgentCheckpointRecord(
                TaskId: taskId,
                ProjectId: project.Id,
                ThreadId: threadId,
                AgentRunId: rootAgentRunId,
                TurnId: turnId,
                Messages: messages.ToArray(),
                PendingToolCalls: roundToolCalls.ToArray(),
                PausedToolIndex: toolIndex,
                RoundIndex: roundIndex,
                AccumulatedAssistantText: streamedAssistantText,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PausedStepId: pausedStepId));

            if (!waitForLiveApproval)
                return outcome;

            var pendingApp = FindPendingApprovalForStepOrTask(taskId, pausedStepId);
            if (pendingApp is not null)
            {
                _ = await AwaitLiveApprovalDecisionAsync(
                    projectId: project.Id,
                    taskId: taskId,
                    threadId: threadId,
                    rootAgentRunId: rootAgentRunId,
                    pendingApproval: pendingApp,
                    onProgress: onProgress,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var preResolved = FindLatestResolvedApprovalForStepOrTask(taskId, pausedStepId, consumedPreResolvedIds);
                if (preResolved is null)
                    return outcome;

                (consumedPreResolvedIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(preResolved.Id);
                if (preResolved.Decision == CodexApprovalDecision.Cancel)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (JsonSerializer.Serialize(new { ok = false, errorCode = "cancelled", message = "Approval cancelled." }), true, false, null);
                }
            }

            var currentTask = Store.RequireWorkTask(taskId);
            var stepToResume = (!string.IsNullOrWhiteSpace(pausedStepId)
                    ? currentTask.Steps.FirstOrDefault(s => string.Equals(s.Id, pausedStepId, StringComparison.Ordinal))
                    : null)
                ?? FindPausedStepForCheckpoint(currentTask);

            if (stepToResume is null)
            {
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "User denied action." }), true, false, null);
            }

            pausedStepId = stepToResume.Id;
            try
            {
                outcome = await ResumePausedToolCallStepAsync(
                    project: project,
                    taskId: taskId,
                    pausedStep: stepToResume,
                    toolCall: toolCall,
                    threadId: threadId,
                    turnId: turnId,
                    connection: connection,
                    policy: policy,
                    approvePlan: approvePlan,
                    inlineDecision: inlineDecision,
                    rootAgentRunId: rootAgentRunId,
                    turnAttachments: turnAttachments,
                    connectorToolBindings: connectorToolBindings,
                    toolSummarySb: toolSummarySb,
                    onProgress: onProgress,
                    cancellationToken: cancellationToken,
                    toolFilter: effFilter).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsRecoverableToolFilesystemOrOsException(ex) && !cancellationToken.IsCancellationRequested)
            {
                outcome = FormatRecoverableToolOsException(toolCall.Name, ex, toolSummarySb);
            }
        }

        return outcome;
    }

    private static bool IsRecoverableToolFilesystemOrOsException(Exception ex) =>
        ex is not OperationCanceledException &&
        ex is (UnauthorizedAccessException
            or System.Security.SecurityException
            or DirectoryNotFoundException
            or FileNotFoundException
            or DriveNotFoundException
            or PathTooLongException
            or IOException
            or System.ComponentModel.Win32Exception);

    private static (string OutputJson, bool IsError, bool PausedForApproval, string? PauseMessage) FormatRecoverableToolOsException(
        string? toolName,
        Exception ex,
        StringBuilder toolSummarySb)
    {
        string errorCode = ex switch
        {
            UnauthorizedAccessException or System.Security.SecurityException => "access_denied",
            DirectoryNotFoundException => "directory_not_found",
            FileNotFoundException or DriveNotFoundException => "file_not_found",
            PathTooLongException => "path_too_long",
            _ => "io_error"
        };
        string msg = string.IsNullOrWhiteSpace(ex.Message) ? $"Tool '{toolName}' failed ({errorCode})." : ex.Message;
        AppendLine(toolSummarySb, $"[{toolName}:error] {msg}");
        return (JsonSerializer.Serialize(new { ok = false, errorCode, message = msg }), true, false, null);
    }

    private static WorkStep? FindPausedStepForCheckpoint(WorkTask currentTask)
    {
        var indexedApprovals = currentTask.Approvals
            .Select(static (a, idx) => (Approval: a, Index: idx))
            .Where(static x => !string.IsNullOrWhiteSpace(x.Approval.StepId))
            .ToList();

        var latestPending = indexedApprovals
            .Where(static x => x.Approval.Status == WorkApprovalStatus.Pending)
            .OrderByDescending(static x => x.Approval.CreatedUtc)
            .ThenByDescending(static x => x.Index)
            .Select(static x => x.Approval)
            .FirstOrDefault();

        string? targetStepId = latestPending?.StepId
            ?? indexedApprovals
                .OrderByDescending(static x => x.Approval.CreatedUtc)
                .ThenByDescending(static x => x.Index)
                .Select(static x => x.Approval.StepId)
                .FirstOrDefault();

        if (!string.IsNullOrWhiteSpace(targetStepId))
        {
            var byApproval = currentTask.Steps.FirstOrDefault(s => string.Equals(s.Id, targetStepId, StringComparison.Ordinal));
            if (byApproval is not null)
                return byApproval;
        }

        return currentTask.Steps.LastOrDefault(static s => s.Status == WorkStepStatus.AwaitingApproval)
            ?? currentTask.Steps.LastOrDefault();
    }

    private WorkApprovalRecord? FindPendingApprovalForStepOrTask(string taskId, string? stepId)
    {
        var pending = Store.ListWorkApprovals(taskId)
            .Where(static a => a.Status == WorkApprovalStatus.Pending)
            .ToList();
        if (pending.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(stepId))
        {
            var byStep = pending.LastOrDefault(a => string.Equals(a.StepId, stepId, StringComparison.Ordinal));
            if (byStep is not null)
                return byStep;
        }

        return pending[^1];
    }

    private WorkApprovalRecord? FindLatestResolvedApprovalForStepOrTask(
        string taskId,
        string? stepId,
        HashSet<string>? excludeIds)
    {
        var resolved = Store.ListWorkApprovals(taskId)
            .Where(a => a.Status == WorkApprovalStatus.Resolved && (excludeIds is null || !excludeIds.Contains(a.Id)))
            .ToList();
        if (resolved.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(stepId))
        {
            var byStep = resolved.LastOrDefault(a => string.Equals(a.StepId, stepId, StringComparison.Ordinal));
            if (byStep is not null)
                return byStep;
        }

        return resolved[^1];
    }

    private async Task<(string OutputJson, bool IsError, bool PausedForApproval, string? PauseMessage)> ResumePausedToolCallStepAsync(
        WorkspaceProject project,
        string taskId,
        WorkStep pausedStep,
        ChatToolCall toolCall,
        string threadId,
        string? turnId,
        ChatConnection connection,
        WorkExecutionPolicy policy,
        bool approvePlan,
        string? inlineDecision,
        string rootAgentRunId,
        IReadOnlyList<ChatAttachment>? turnAttachments,
        IReadOnlyDictionary<string, ConnectorDynamicToolBinding>? connectorToolBindings,
        StringBuilder toolSummarySb,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken,
        Func<string, bool>? toolFilter = null)
    {
        var latestStep = Store.GetWorkStep(pausedStep.Id) ?? pausedStep;
        Func<string, bool>? effFilter = toolFilter
            ?? (_activeRuns.TryGetValue(rootAgentRunId, out var runHandle) ? runHandle.ToolFilter : null);
        if (effFilter is not null && !effFilter(toolCall.Name))
        {
            string blockedMessage = $"Tool '{toolCall.Name}' is disabled by the host Remote Control Capability Ceiling.";
            if (latestStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
            {
                _ = Store.TransitionConnectorWorkStep(
                    stepId: latestStep.Id,
                    status: WorkStepStatus.Denied,
                    outcomeSummary: blockedMessage,
                    errorCode: "capability_ceiling_exceeded",
                    incrementExecutionCount: false,
                    historyEventKind: "capability_ceiling_blocked");
            }

            AppendLine(toolSummarySb, $"[{toolCall.Name}:denied] {blockedMessage}");
            return (JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "capability_ceiling_exceeded",
                message = blockedMessage
            }), true, false, null);
        }

        if (latestStep.Status == WorkStepStatus.Denied)
        {
            string denyMsg = string.IsNullOrWhiteSpace(latestStep.OutcomeSummary)
                ? $"User denied '{toolCall.Name}'."
                : latestStep.OutcomeSummary;
            AppendLine(toolSummarySb, $"[{toolCall.Name}:denied] {latestStep.Title}");
            return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = denyMsg }), true, false, null);
        }

        if (latestStep.Status == WorkStepStatus.Completed || latestStep.ExecutionCount >= 1)
        {
            if (latestStep.Status != WorkStepStatus.Completed)
            {
                _ = Store.TransitionConnectorWorkStep(
                    stepId: latestStep.Id,
                    status: WorkStepStatus.Completed,
                    outcomeSummary: string.IsNullOrWhiteSpace(latestStep.OutcomeSummary) ? "Completed." : latestStep.OutcomeSummary,
                    resultSha256: latestStep.ResultSha256,
                    incrementExecutionCount: false,
                    historyEventKind: "step_at_most_once_guard");
            }

            return (JsonSerializer.Serialize(new { ok = true, reconciled = true, summary = latestStep.OutcomeSummary }), false, false, null);
        }

        if (!string.IsNullOrWhiteSpace(inlineDecision))
        {
            var pendingForResume = FindPendingApprovalForStepOrTask(taskId, latestStep.Id);
            if (pendingForResume is not null)
            {
                _ = ResolveApprovalWithGrant(project.Id, pendingForResume.Id, inlineDecision);
                latestStep = Store.GetWorkStep(latestStep.Id) ?? latestStep;
                if (latestStep.Status == WorkStepStatus.Denied)
                {
                    string inlineDenyMsg = string.IsNullOrWhiteSpace(latestStep.OutcomeSummary)
                        ? $"User denied '{toolCall.Name}'."
                        : latestStep.OutcomeSummary;
                    AppendLine(toolSummarySb, $"[{toolCall.Name}:denied] {latestStep.Title}");
                    return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = inlineDenyMsg }), true, false, null);
                }
            }
        }

        var taskApprovals = Store.ListWorkApprovals(taskId);
        if (policy == WorkExecutionPolicy.PlanFirst &&
            IsPlanDeclinedForTask(taskId, approvePlan, inlineDecision))
        {
            EnsureInlinePlanDenialRecordedIfNeeded(project, taskId, latestStep.Id, threadId, turnId, rootAgentRunId, inlineDecision, onProgress);
            _ = Store.TransitionConnectorWorkStep(
                stepId: latestStep.Id,
                status: WorkStepStatus.Denied,
                outcomeSummary: "Plan approval denied by user decision.",
                errorCode: "permission_denied",
                incrementExecutionCount: false,
                historyEventKind: "plan_denied");
            AppendLine(toolSummarySb, $"[{toolCall.Name}:denied] Plan denied");
            return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "User denied plan approval." }), true, false, null);
        }

        string toolName = (toolCall.Name ?? "").Trim().ToLowerInvariant();
        using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson);
        var root = argsDoc.RootElement;

        if (M8ToolCatalog.IsM8Tool(toolName))
        {
            if (!M8AutomationRuntime.TryParsePendingM8StepPayload(latestStep.ArgumentsJson, out var m8Payload) || m8Payload is null)
            {
                m8Payload = new M8PendingStepPayload(
                    ToolName: toolName,
                    ArgumentsJson: string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson,
                    IsMutating: M8AutomationRuntime.IsMutatingM8ToolCall(toolName, root),
                    ScriptedM8Flow: false);
            }

            return await ExecuteOrResumeM8StepCoreAsync(
                project: project,
                taskId: taskId,
                step: latestStep,
                payload: m8Payload,
                isResumeExistingStep: true,
                threadId: threadId,
                turnId: turnId,
                policy: policy,
                approvePlan: approvePlan,
                inlineDecision: inlineDecision,
                rootAgentRunId: rootAgentRunId,
                toolSummarySb: toolSummarySb,
                onProgress: onProgress,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        if (toolName == "edit_file")
        {
            string path = GetJsonString(root, "path") ?? GetJsonString(root, "relativePath") ?? latestStep.TargetPath ?? "";
            string content = GetJsonString(root, "content") ?? "";

            if (policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(taskId, approvePlan, inlineDecision))
            {
                var planApp = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), latestStep.Id, threadId, turnId, rootAgentRunId, onProgress);
                Store.MarkStepAndTaskAwaitingApproval(taskId, latestStep.Id, "Plan ready; awaiting approval before edits.");
                return ("", false, true, $"Prepared plan and paused before editing '{path}' (approval {planApp.Id}).");
            }

            WorkStagedChange? sc = !string.IsNullOrWhiteSpace(latestStep.StagedChangeId)
                ? Store.GetWorkStagedChange(latestStep.StagedChangeId)
                : null;

            if (sc is { Status: WorkStagedChangeStatus.Denied })
            {
                AppendLine(toolSummarySb, $"[edit_file:denied] {sc.RelativePath}");
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "User denied edit." }), true, false, null);
            }

            if (sc is { Status: WorkStagedChangeStatus.Committed })
            {
                return (JsonSerializer.Serialize(new { ok = true, relativePath = sc.RelativePath, revisionNumber = sc.CommittedRevisionNumber ?? 1 }), false, false, null);
            }

            if (sc is null)
            {
                sc = Coordinator.FileTools.StageFileChange(project.Id, path, content, taskId, latestStep.Id, latestStep.OperationId);
                latestStep = Store.RequireWorkStep(latestStep.Id);
            }

            var declinedStepApproval = taskApprovals.LastOrDefault(a =>
                a.Status == WorkApprovalStatus.Resolved &&
                a.Decision == CodexApprovalDecision.Decline &&
                string.Equals(a.StepId, latestStep.Id, StringComparison.Ordinal));
            if (declinedStepApproval is not null)
            {
                if (sc.Status == WorkStagedChangeStatus.Staged)
                    _ = Coordinator.FileTools.DenyStagedChange(sc.Id, "Denied by user approval decision.");
                AppendLine(toolSummarySb, $"[edit_file:denied] {sc.RelativePath}");
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"User denied edit to '{sc.RelativePath}'." }), true, false, null);
            }

            var gate = EvaluateMutationApprovalGate(
                project, Store.RequireWorkTask(taskId), latestStep, WorkCapability.Write, sc.RelativePath, sc.OperationId,
                policy, approvePlan, inlineDecision, sc, null, threadId, turnId, rootAgentRunId, onProgress);

            if (gate.IsPaused)
                return ("", false, true, $"Staged edit for '{sc.RelativePath}' and paused awaiting approval ({gate.PendingApproval?.Id}).");
            if (gate.IsDenied)
            {
                AppendLine(toolSummarySb, $"[edit_file:denied] {sc.RelativePath}");
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"User denied edit to '{sc.RelativePath}'." }), true, false, null);
            }

            var commit = Coordinator.FileTools.CommitStagedChange(sc.Id, gate.GrantId);
            var changes = Coordinator.FileTools.GetProjectChangesSummary(project.Id, taskId);
            var chItem = changes.Changes.FirstOrDefault(c => c.ChangeId == sc.Id);
            int added = chItem?.LinesAdded ?? 0;
            int removed = chItem?.LinesRemoved ?? 0;

            var editAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_edit_{latestStep.Id}",
                ProjectId: project.Id,
                TaskId: taskId,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootAgentRunId,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Edit,
                Title: $"Edited {sc.RelativePath}",
                Summary: $"+{added} −{removed} (rev v{commit.RevisionNumber})",
                BodyText: sc.DiffText,
                TargetPath: sc.RelativePath,
                LinesAdded: added,
                LinesRemoved: removed,
                Status: "completed",
                IsCollapsedByDefault: true,
                StagedChangeId: sc.Id,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "edit", Activity: editAct));
            AppendLine(toolSummarySb, $"[edit_file] {sc.RelativePath} (+{added} -{removed})");
            return (JsonSerializer.Serialize(new { ok = true, relativePath = sc.RelativePath, revisionNumber = commit.RevisionNumber, linesAdded = added, linesRemoved = removed }), false, false, null);
        }

        if (toolName == "run_command")
        {
            string executable = GetJsonString(root, "executable") ?? GetJsonString(root, "command") ?? "";
            var cmdArgs = new List<string>();
            if (root.TryGetProperty("arguments", out var argsArr) && argsArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in argsArr.EnumerateArray())
                {
                    if (a.ValueKind == JsonValueKind.String)
                        cmdArgs.Add(a.GetString() ?? "");
                }
            }

            string workDir = GetJsonString(root, "workingDirectory") ?? latestStep.TargetPath ?? ".";
            string effects = GetJsonString(root, "expectedEffects") ?? $"Execute {executable}";
            int timeoutMs = Math.Clamp(GetJsonInt(root, "timeoutMs") ?? WorkCommandRunner.DefaultTimeoutMs, 100, WorkCommandRunner.MaxAllowedTimeoutMs);

            if (policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(taskId, approvePlan, inlineDecision))
            {
                var planApp = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), latestStep.Id, threadId, turnId, rootAgentRunId, onProgress);
                Store.MarkStepAndTaskAwaitingApproval(taskId, latestStep.Id, "Plan ready; awaiting approval before running command.");
                return ("", false, true, $"Prepared plan and paused before running '{executable}' (approval {planApp.Id}).");
            }

            WorkCommandRun? preview = !string.IsNullOrWhiteSpace(latestStep.CommandRunId)
                ? Store.GetWorkCommandRun(latestStep.CommandRunId)
                : null;

            if (preview is { Status: WorkCommandStatus.Denied })
            {
                AppendLine(toolSummarySb, $"[run_command:denied] {preview.CommandDisplay}");
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "User denied command execution." }), true, false, null);
            }

            if (preview is null)
            {
                preview = Coordinator.CommandRunner.CreatePreview(
                    project.Id, executable, cmdArgs, workDir, effects, timeoutMs,
                    WorkCommandRunner.DefaultMaxOutputBytes, taskId, latestStep.Id, latestStep.OperationId);
                latestStep = Store.RequireWorkStep(latestStep.Id);
            }

            var declinedCmdApproval = taskApprovals.LastOrDefault(a =>
                a.Status == WorkApprovalStatus.Resolved &&
                a.Decision == CodexApprovalDecision.Decline &&
                string.Equals(a.StepId, latestStep.Id, StringComparison.Ordinal));
            if (declinedCmdApproval is not null)
            {
                if (preview.Status is WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted)
                    _ = Store.MarkCommandPreviewDenied(preview.CommandRunId, "Denied by user approval decision.");
                AppendLine(toolSummarySb, $"[run_command:denied] {preview.CommandDisplay}");
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "User denied command execution." }), true, false, null);
            }

            var gate = EvaluateMutationApprovalGate(
                project, Store.RequireWorkTask(taskId), latestStep, WorkCapability.Command, workDir, preview.OperationId,
                policy, approvePlan, inlineDecision, null, preview, threadId, turnId, rootAgentRunId, onProgress);

            if (gate.IsPaused)
                return ("", false, true, $"Previewed command '{preview.CommandDisplay}' and paused awaiting approval ({gate.PendingApproval?.Id}).");
            if (gate.IsDenied)
            {
                AppendLine(toolSummarySb, $"[run_command:denied] {preview.CommandDisplay}");
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "User denied command execution." }), true, false, null);
            }

            RegisterAgentCommandRun(rootAgentRunId, preview.CommandRunId);
            var completedCmd = await Coordinator.CommandRunner
                .RunForOrchestratorAsync(preview.CommandRunId, gate.GrantId, cancellationToken)
                .ConfigureAwait(false);

            var cmdAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: $"act_cmd_{latestStep.Id}",
                ProjectId: project.Id,
                TaskId: taskId,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootAgentRunId,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Command,
                Title: $"Command: {TruncateLine(completedCmd.CommandDisplay, 64)}",
                Summary: $"Exit {completedCmd.ExitCode ?? 0}",
                BodyText: string.IsNullOrWhiteSpace(completedCmd.Stdout) ? completedCmd.Stderr : completedCmd.Stdout,
                TargetPath: workDir,
                LinesAdded: 0,
                LinesRemoved: 0,
                Status: WorkFormatters.FormatCommandStatus(completedCmd.Status),
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: completedCmd.CommandRunId,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "command", Activity: cmdAct));
            AppendLine(toolSummarySb, $"[run_command] {completedCmd.CommandDisplay} -> exit {completedCmd.ExitCode ?? 0}");
            return (JsonSerializer.Serialize(new
            {
                ok = completedCmd.ExitCode == 0,
                exitCode = completedCmd.ExitCode,
                stdout = completedCmd.Stdout,
                stderr = completedCmd.Stderr,
                outputTruncated = completedCmd.OutputTruncated
            }), completedCmd.ExitCode != 0, false, null);
        }

        if (ArtifactToolExecutor.IsArtifactToolName(toolName))
        {
            var declinedArtApproval = taskApprovals.LastOrDefault(a =>
                a.Status == WorkApprovalStatus.Resolved &&
                a.Decision == CodexApprovalDecision.Decline &&
                string.Equals(a.StepId, latestStep.Id, StringComparison.Ordinal));
            if (declinedArtApproval is not null)
            {
                Store.MarkArtifactWorkStepDeniedOrFailed(latestStep.Id, denied: true, "Denied by user approval decision.", "permission_denied");
                AppendLine(toolSummarySb, $"[{toolName}:denied] {latestStep.Title}");
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"User denied '{toolName}'." }), true, false, null);
            }

            if (policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(taskId, approvePlan, inlineDecision))
            {
                var planApp = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), latestStep.Id, threadId, turnId, rootAgentRunId, onProgress);
                Store.MarkStepAndTaskAwaitingApproval(taskId, latestStep.Id, $"Plan ready; awaiting approval before '{toolName}'.");
                return ("", false, true, $"Prepared plan and paused before '{toolName}' (approval {planApp.Id}).");
            }

            bool isPrivateResume = Store.GetThreadBinding(threadId)?.IsPrivate ?? false;
            if (toolName == "artifact_create" &&
                (GetJsonString(root, "sourcePath") ?? GetJsonString(root, "path")) is { Length: > 0 } resumeCreateSrc &&
                !isPrivateResume &&
                !resumeCreateSrc.Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase) &&
                !(effFilter is not null && !effFilter(M8ToolCatalog.HostFile)))
            {
                bool isExternalOrRootless = string.IsNullOrWhiteSpace(project.RootPath);
                if (!isExternalOrRootless)
                {
                    try
                    {
                        _ = WorkFileTools.ResolveWorkScopedPath(project.RootPath, resumeCreateSrc, allowRootItself: false);
                    }
                    catch (WorkspaceScopeException)
                    {
                        isExternalOrRootless = true;
                    }
                }

                if (isExternalOrRootless)
                {
                    return await AttachHostFileAsArtifactStepAsync(
                        project: project,
                        taskId: taskId,
                        step: latestStep,
                        root: root,
                        rawHostPath: resumeCreateSrc,
                        threadId: threadId,
                        turnId: turnId,
                        connection: connection,
                        policy: policy,
                        approvePlan: approvePlan,
                        inlineDecision: inlineDecision,
                        rootAgentRunId: rootAgentRunId,
                        toolSummarySb: toolSummarySb,
                        onProgress: onProgress,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
            }

            if (toolName == "artifact_export" && !string.IsNullOrWhiteSpace(latestStep.TargetPath))
            {
                var exportGate = EvaluateMutationApprovalGate(
                    project, Store.RequireWorkTask(taskId), latestStep, WorkCapability.Write, latestStep.TargetPath!, latestStep.OperationId,
                    policy, approvePlan, inlineDecision, null, null, threadId, turnId, rootAgentRunId, onProgress);
                if (exportGate.IsPaused)
                    return ("", false, true, $"Paused awaiting write approval before exporting artifact to '{latestStep.TargetPath}' ({exportGate.PendingApproval?.Id}).");
                if (exportGate.IsDenied)
                {
                    Store.MarkArtifactWorkStepDeniedOrFailed(latestStep.Id, denied: true, $"Denied export to '{latestStep.TargetPath}'.", "permission_denied");
                    return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"User denied exporting to '{latestStep.TargetPath}'." }), true, false, null);
                }
            }

            var artExecutor = new ArtifactToolExecutor(
                store: Store,
                chatStore: ChatStore,
                worker: DocumentWorker,
                ingestion: Ingestion,
                project: project,
                threadId: threadId,
                turnId: turnId,
                taskId: taskId,
                agentRunId: rootAgentRunId,
                authorKind: ArtifactAuthorKind.WorkAgent,
                authorLabel: string.IsNullOrWhiteSpace(connection.Model) ? "Work Agent" : connection.Model,
                turnAttachments: turnAttachments,
                workCoordinator: Coordinator);

            var outcome = await artExecutor.ExecuteAsync(toolCall, cancellationToken).ConfigureAwait(false);
            if (outcome.IsError)
                Store.MarkArtifactWorkStepDeniedOrFailed(latestStep.Id, denied: false, TruncateLine(outcome.OutputJson, 120), "artifact_tool_error");
            else
                Store.CompleteArtifactWorkStep(latestStep.Id, outcome.Card?.Summary ?? latestStep.Title, outcome.Revision?.Sha256);

            AppendLine(toolSummarySb, $"[{toolName}] {outcome.Artifact?.Id ?? latestStep.TargetPath ?? "ok"}");
            return (outcome.OutputJson, outcome.IsError, false, null);
        }

        if (ConnectorRuntime is not null && ConnectorRuntimeManager.IsConnectorDynamicToolName(toolCall.Name))
        {
            if (ConnectorRuntimeManager.TryParsePendingConnectorToolStep(
                    latestStep.ArgumentsJson,
                    out string? connKind,
                    out string? providerId,
                    out string? pendingConnTool,
                    out JsonElement? pendingConnArgs))
            {
                ConnectorToolExecutionResult resumedConn = string.Equals(connKind, "plugin", StringComparison.OrdinalIgnoreCase)
                    ? await ConnectorRuntime.InvokePluginToolThroughWorkAsync(
                        projectId: project.Id,
                        pluginId: providerId!,
                        toolName: pendingConnTool!,
                        arguments: pendingConnArgs,
                        taskId: taskId,
                        stepId: latestStep.Id,
                        threadId: threadId,
                        policyOverride: policy,
                        approvePlan: approvePlan,
                        approvalDecision: inlineDecision,
                        cancellationToken: cancellationToken).ConfigureAwait(false)
                    : await ConnectorRuntime.InvokeMcpToolThroughWorkAsync(
                        projectId: project.Id,
                        serverId: providerId!,
                        toolName: pendingConnTool!,
                        arguments: pendingConnArgs,
                        taskId: taskId,
                        stepId: latestStep.Id,
                        threadId: threadId,
                        policyOverride: policy,
                        approvePlan: approvePlan,
                        approvalDecision: inlineDecision,
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                if (resumedConn.PausedForApproval)
                {
                    if (resumedConn.PendingApproval is { } app)
                    {
                        var appAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                            Id: $"act_app_{app.Id}",
                            ProjectId: project.Id,
                            TaskId: taskId,
                            ThreadId: threadId,
                            TurnId: turnId,
                            AgentRunId: rootAgentRunId,
                            SequenceOrder: 0,
                            Kind: WorkActivityKind.Approval,
                            Title: $"Approve connector action ({FormatCliApprovalKind(app)})",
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
                        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "approval", Activity: appAct));
                    }

                    return ("", false, true, "Paused awaiting connector approval.");
                }

                if (resumedConn.Status == "denied")
                {
                    return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"User denied '{pendingConnTool}'." }), true, false, null);
                }

                string combinedOut = resumedConn.ToolResult?.GetCombinedText() ?? "";
                var mcpAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_mcp_{latestStep.Id}",
                    ProjectId: project.Id,
                    TaskId: taskId,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRunId,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Command,
                    Title: latestStep.Title,
                    Summary: resumedConn.IsError ? "Tool error" : "Completed",
                    BodyText: TruncateBlock(combinedOut, 2048),
                    TargetPath: latestStep.TargetPath,
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: resumedConn.IsError ? "failed" : "completed",
                    IsCollapsedByDefault: true,
                    StagedChangeId: null,
                    CommandRunId: null,
                    ApprovalId: null,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "activity", Activity: mcpAct));
                AppendLine(toolSummarySb, $"[{toolCall.Name}] {(resumedConn.IsError ? "error" : "ok")}");
                return (JsonSerializer.Serialize(new { ok = !resumedConn.IsError, output = combinedOut }), resumedConn.IsError, false, null);
            }

            var pendingWb = Store.ListConnectorWritebackRecords(project.Id)
                .FirstOrDefault(w => string.Equals(w.StepId, latestStep.Id, StringComparison.Ordinal));
            if (pendingWb is not null)
            {
                if (pendingWb.Status == ConnectorWritebackStatus.Denied)
                {
                    return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "Cloud write-back was denied." }), true, false, null);
                }

                if (policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(taskId, approvePlan, inlineDecision))
                {
                    var planApp = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), latestStep.Id, threadId, turnId, rootAgentRunId, onProgress);
                    Store.MarkStepAndTaskAwaitingApproval(taskId, latestStep.Id, "Plan ready; awaiting approval before cloud write-back.");
                    return ("", false, true, $"Paused awaiting plan approval ({planApp.Id}).");
                }

                string targetVirtual = Store.GetCloudWriteGrantPath(project.Id, pendingWb.ConnectorId, pendingWb.RemoteItemId);
                string? effGrantId = pendingWb.GrantId;
                if (string.IsNullOrWhiteSpace(effGrantId))
                {
                    var taskGrantEval = Store.EvaluateConnectorTaskGrant(project.Id, taskId, WorkCapability.Write, targetVirtual);
                    if (taskGrantEval is { Decision: WorkGrantDecision.Allow, Grant: not null })
                        effGrantId = taskGrantEval.Grant.Id;
                }

                var grantCheck = Store.CheckAndConsumeConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Write,
                    targetVirtualPath: targetVirtual,
                    operationId: latestStep.OperationId,
                    explicitGrantId: effGrantId,
                    taskId: taskId,
                    stepId: latestStep.Id,
                    consumeOnce: false);

                if (grantCheck.Grant is { Decision: WorkGrantDecision.Deny })
                {
                    return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "Cloud write-back was denied." }), true, false, null);
                }

                if (!grantCheck.Allowed)
                {
                    if (policy == WorkExecutionPolicy.AutoWithinProjectScope ||
                        (policy == WorkExecutionPolicy.PlanFirst && IsPlanApprovedForTask(taskId, approvePlan, inlineDecision)))
                    {
                        var autoGrant = Store.RecordConnectorWorkGrant(
                            projectId: project.Id,
                            capability: WorkCapability.Write,
                            scopeKind: WorkGrantScopeKind.Once,
                            decision: WorkGrantDecision.Allow,
                            virtualScopePath: targetVirtual,
                            operationId: latestStep.OperationId,
                            taskId: taskId,
                            stepId: latestStep.Id,
                            reason: "Approved cloud write-back on resume");
                        _ = Store.UpdateConnectorWritebackRecord(pendingWb.Id, pendingWb.Status, grantId: autoGrant.Id);
                    }
                    else
                    {
                        return ("", false, true, "Paused awaiting cloud write-back approval.");
                    }
                }
                else if (string.IsNullOrWhiteSpace(pendingWb.GrantId) && grantCheck.Grant is not null)
                {
                    _ = Store.UpdateConnectorWritebackRecord(pendingWb.Id, pendingWb.Status, grantId: grantCheck.Grant.Id);
                }

                var committedWb = await ConnectorRuntime.CommitApprovedWritebackAsync(pendingWb.Id, cancellationToken: cancellationToken).ConfigureAwait(false);
                var wbAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_wb_{latestStep.Id}",
                    ProjectId: project.Id,
                    TaskId: taskId,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRunId,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Edit,
                    Title: $"Cloud write-back: {committedWb.Record.Title}",
                    Summary: committedWb.ConflictDetected ? "Conflict preserved (both versions saved)" : $"Committed ({committedWb.Record.ResultingRevisionId})",
                    BodyText: committedWb.Record.DiffText,
                    TargetPath: committedWb.Record.ResourceUri,
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: "completed",
                    IsCollapsedByDefault: false,
                    StagedChangeId: null,
                    CommandRunId: null,
                    ApprovalId: null,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "edit", Activity: wbAct));
                AppendLine(toolSummarySb, $"[{toolCall.Name}] {committedWb.Status}");
                return (JsonSerializer.Serialize(new
                {
                    ok = true,
                    writebackId = committedWb.Record.Id,
                    status = committedWb.Status,
                    resultingRevisionId = committedWb.Record.ResultingRevisionId,
                    conflictDetected = committedWb.ConflictDetected
                }), false, false, null);
            }

            return await ExecuteModelToolCallAsync(
                project, taskId, threadId, turnId, connection, policy, approvePlan, inlineDecision,
                rootAgentRunId, toolCall, turnAttachments, connectorToolBindings, toolSummarySb, onProgress, cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteModelToolCallAsync(
            project, taskId, threadId, turnId, connection, policy, approvePlan, inlineDecision,
            rootAgentRunId, toolCall, turnAttachments, connectorToolBindings, toolSummarySb, onProgress, cancellationToken).ConfigureAwait(false);
    }

    private async Task<(string OutputJson, bool IsError, bool PausedForApproval, string? PauseMessage)> ExecuteModelToolCallAsync(
        WorkspaceProject project,
        string taskId,
        string threadId,
        string? turnId,
        ChatConnection connection,
        WorkExecutionPolicy policy,
        bool approvePlan,
        string? inlineDecision,
        string rootAgentRunId,
        ChatToolCall toolCall,
        IReadOnlyList<ChatAttachment>? turnAttachments,
        IReadOnlyDictionary<string, ConnectorDynamicToolBinding>? connectorToolBindings,
        StringBuilder toolSummarySb,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        JsonDocument argsDoc;
        try
        {
            argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson);
            if (argsDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                argsDoc.Dispose();
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_tool_arguments", message = "Tool arguments must be a JSON object." }), true, false, null);
            }
        }
        catch (JsonException ex)
        {
            return (JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_tool_arguments", message = $"Malformed tool JSON: {ex.Message}" }), true, false, null);
        }

        using (argsDoc)
        {
            var root = argsDoc.RootElement;
            string toolName = (toolCall.Name ?? "").Trim().ToLowerInvariant();

            switch (toolName)
            {
                case "update_plan":
                {
                    var task = Store.RequireWorkTask(taskId);
                    if (root.TryGetProperty("steps", out var stepsEl) && stepsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var sEl in stepsEl.EnumerateArray())
                        {
                            string? stepTitle = GetJsonString(sEl, "title");
                            if (string.IsNullOrWhiteSpace(stepTitle))
                                continue;
                            string? kindRaw = GetJsonString(sEl, "kind");
                            WorkStepKind kind = ParseModelPlanStepKind(kindRaw);
                            string? targetPath = GetJsonString(sEl, "targetPath") ?? GetJsonString(sEl, "path");
                            var (createdStep, _) = Store.AddWorkStep(task.Id, new WorkStepDraft(stepTitle, kind, targetPath));
                            if (string.Equals(GetJsonString(sEl, "status"), "completed", StringComparison.OrdinalIgnoreCase) && kind == WorkStepKind.Note)
                            {
                                _ = Store.MarkStepNoteCompleted(createdStep.Id);
                            }
                        }
                    }

                    task = Store.RequireWorkTask(taskId);
                    var planAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_plan_{taskId}",
                        ProjectId: project.Id,
                        TaskId: taskId,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: rootAgentRunId,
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
                    onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "plan_updated", Activity: planAct, Task: task));
                    AppendLine(toolSummarySb, $"[update_plan] {task.Steps.Count} step(s)");
                    return (JsonSerializer.Serialize(new { ok = true, stepCount = task.Steps.Count }), false, false, null);
                }

                case "read_file":
                {
                    if (string.IsNullOrWhiteSpace(project.RootPath))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "no_workspace_folder", message = "No project workspace folder is configured for this session. Use host_file, run_powershell, browser_*, or artifact_* tools instead." }), true, false, null);

                    string path = GetJsonString(root, "path") ?? GetJsonString(root, "relativePath") ?? "";
                    if (string.IsNullOrWhiteSpace(path))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_argument", message = "path is required." }), true, false, null);

                    var (step, _) = Store.AddWorkStep(taskId, new WorkStepDraft($"Read {path}", WorkStepKind.Read, path));
                    string grantId = EnsureInScopeExplorationGrant(project.Id, WorkCapability.Read, path, taskId, step.Id);
                    int maxBytes = GetJsonInt(root, "maxBytes") ?? WorkFileTools.DefaultMaxReadBytes;
                    var res = Coordinator.FileTools.ReadProjectPath(project.Id, path, "file", taskId, step.Id, explicitGrantId: grantId, maxBytes: maxBytes);

                    var act = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_read_{step.Id}",
                        ProjectId: project.Id,
                        TaskId: taskId,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: rootAgentRunId,
                        SequenceOrder: 0,
                        Kind: WorkActivityKind.Read,
                        Title: $"Read {res.RelativePath}",
                        Summary: $"{res.ByteLength} bytes",
                        BodyText: TruncateLine(res.Content ?? "", 1024),
                        TargetPath: res.RelativePath,
                        LinesAdded: 0,
                        LinesRemoved: 0,
                        Status: "completed",
                        IsCollapsedByDefault: true,
                        StagedChangeId: null,
                        CommandRunId: null,
                        ApprovalId: null,
                        CreatedUtc: 0,
                        UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "read", Activity: act));
                    AppendLine(toolSummarySb, $"[read_file] {res.RelativePath}");
                    return (JsonSerializer.Serialize(new { ok = true, relativePath = res.RelativePath, content = res.Content, byteLength = res.ByteLength, sha256 = res.Sha256, truncated = res.Truncated }), false, false, null);
                }

                case "list_directory":
                {
                    if (string.IsNullOrWhiteSpace(project.RootPath))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "no_workspace_folder", message = "No project workspace folder is configured for this session. Use host_file (action='list'), run_powershell, browser_*, or artifact_* tools instead." }), true, false, null);

                    string path = GetJsonString(root, "path") ?? ".";
                    var (step, _) = Store.AddWorkStep(taskId, new WorkStepDraft($"List {path}", WorkStepKind.Read, path));
                    string grantId = EnsureInScopeExplorationGrant(project.Id, WorkCapability.Read, path, taskId, step.Id);
                    var res = Coordinator.FileTools.ReadProjectPath(project.Id, path, "list", taskId, step.Id, explicitGrantId: grantId);
                    var act = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_list_{step.Id}",
                        ProjectId: project.Id,
                        TaskId: taskId,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: rootAgentRunId,
                        SequenceOrder: 0,
                        Kind: WorkActivityKind.Read,
                        Title: $"Listed {path}",
                        Summary: $"{res.Entries.Count} entries",
                        BodyText: string.Join("\n", res.Entries.Select(static e => e.RelativePath)),
                        TargetPath: path,
                        LinesAdded: 0,
                        LinesRemoved: 0,
                        Status: "completed",
                        IsCollapsedByDefault: true,
                        StagedChangeId: null,
                        CommandRunId: null,
                        ApprovalId: null,
                        CreatedUtc: 0,
                        UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "read", Activity: act));
                    AppendLine(toolSummarySb, $"[list_directory] {path} ({res.Entries.Count} entries)");
                    return (JsonSerializer.Serialize(new { ok = true, entries = res.Entries.Select(static e => new { e.Name, e.RelativePath, e.IsDirectory, e.ByteLength }) }), false, false, null);
                }

                case "search_project":
                {
                    if (string.IsNullOrWhiteSpace(project.RootPath))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "no_workspace_folder", message = "No project workspace folder is configured for this session. Use host_file, run_powershell, or artifact_* tools instead." }), true, false, null);

                    string query = GetJsonString(root, "query") ?? "";
                    if (string.IsNullOrWhiteSpace(query))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_argument", message = "query is required." }), true, false, null);
                    string prefix = GetJsonString(root, "pathPrefix") ?? ".";
                    int limit = GetJsonInt(root, "limit") ?? 25;
                    var (step, _) = Store.AddWorkStep(taskId, new WorkStepDraft($"Search '{query}'", WorkStepKind.Search, prefix));
                    string grantId = EnsureInScopeExplorationGrant(project.Id, WorkCapability.Search, prefix, taskId, step.Id);
                    var res = await Coordinator.FileTools.SearchProjectAsync(project.Id, query, prefix, taskId, step.Id, explicitGrantId: grantId, limit: limit, cancellationToken: cancellationToken).ConfigureAwait(false);
                    var act = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_search_{step.Id}",
                        ProjectId: project.Id,
                        TaskId: taskId,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: rootAgentRunId,
                        SequenceOrder: 0,
                        Kind: WorkActivityKind.Search,
                        Title: $"Searched '{query}'",
                        Summary: $"{res.Hits.Count} hit(s)",
                        BodyText: string.Join("\n", res.Hits.Select(static h => $"{h.RelativePath}: {h.Snippet}")),
                        TargetPath: prefix,
                        LinesAdded: 0,
                        LinesRemoved: 0,
                        Status: "completed",
                        IsCollapsedByDefault: true,
                        StagedChangeId: null,
                        CommandRunId: null,
                        ApprovalId: null,
                        CreatedUtc: 0,
                        UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "search", Activity: act));
                    AppendLine(toolSummarySb, $"[search_project] '{query}' ({res.Hits.Count} hits)");
                    return (JsonSerializer.Serialize(new { ok = true, hits = res.Hits.Select(static h => new { h.RelativePath, h.Snippet }) }), false, false, null);
                }

                case "edit_file":
                {
                    if (string.IsNullOrWhiteSpace(project.RootPath))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "no_workspace_folder", message = "No project workspace folder is configured for this session. Use host_file, run_powershell, or artifact_* tools instead." }), true, false, null);

                    string path = GetJsonString(root, "path") ?? GetJsonString(root, "relativePath") ?? "";
                    string content = GetJsonString(root, "content") ?? "";
                    if (string.IsNullOrWhiteSpace(path))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_argument", message = "path is required." }), true, false, null);

                    // Unconditional scope validation (propagates outside_workspace_scope / invalid_argument on escape)
                    _ = WorkFileTools.ResolveWorkScopedPath(project.RootPath, path, allowRootItself: false);

                    var task = Store.RequireWorkTask(taskId);
                    var (step, _) = Store.AddWorkStep(taskId, new WorkStepDraft($"Edit {path}", WorkStepKind.Write, path));

                    if (policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(taskId, approvePlan, inlineDecision))
                    {
                        if (IsPlanDeclinedForTask(taskId, approvePlan, inlineDecision))
                        {
                            EnsureInlinePlanDenialRecordedIfNeeded(project, taskId, step.Id, threadId, turnId, rootAgentRunId, inlineDecision, onProgress);
                            _ = Store.TransitionConnectorWorkStep(
                                stepId: step.Id,
                                status: WorkStepStatus.Denied,
                                outcomeSummary: "Plan approval denied before applying file edits.",
                                errorCode: "permission_denied",
                                incrementExecutionCount: false,
                                historyEventKind: "plan_denied");
                            AppendLine(toolSummarySb, $"[edit_file:denied] Plan denied ({path})");
                            return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "Plan approval was denied." }), true, false, null);
                        }

                        var planApp = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), step.Id, threadId, turnId, rootAgentRunId, onProgress);
                        Store.MarkStepAndTaskAwaitingApproval(taskId, step.Id, "Plan ready; awaiting approval before edits.");
                        return ("", false, true, $"Prepared plan and paused before editing '{path}' (approval {planApp.Id}).");
                    }

                    var preCheck = Coordinator.FileTools.CheckGrant(project.Id, WorkCapability.Write, path, step.OperationId, taskId: taskId, stepId: step.Id);
                    if (preCheck.Grant?.Decision == WorkGrantDecision.Deny)
                        throw new WorkspaceValidationException("permission_denied", $"Write permission is explicitly denied for '{path}'.");

                    var staged = Coordinator.FileTools.StageFileChange(project.Id, path, content, taskId, step.Id, step.OperationId);
                    var gate = EvaluateMutationApprovalGate(
                        project, Store.RequireWorkTask(taskId), step, WorkCapability.Write, staged.RelativePath, staged.OperationId,
                        policy, approvePlan, inlineDecision, staged, null, threadId, turnId, rootAgentRunId, onProgress);

                    if (gate.IsPaused)
                        return ("", false, true, $"Staged edit for '{staged.RelativePath}' and paused awaiting approval ({gate.PendingApproval?.Id}).");

                    if (gate.IsDenied)
                    {
                        AppendLine(toolSummarySb, $"[edit_file:denied] {staged.RelativePath}");
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"User denied edit to '{staged.RelativePath}'." }), true, false, null);
                    }

                    var commit = Coordinator.FileTools.CommitStagedChange(staged.Id, gate.GrantId);
                    var changes = Coordinator.FileTools.GetProjectChangesSummary(project.Id, taskId);
                    var chItem = changes.Changes.FirstOrDefault(c => c.ChangeId == staged.Id);
                    int added = chItem?.LinesAdded ?? 0;
                    int removed = chItem?.LinesRemoved ?? 0;

                    var editAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_edit_{step.Id}",
                        ProjectId: project.Id,
                        TaskId: taskId,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: rootAgentRunId,
                        SequenceOrder: 0,
                        Kind: WorkActivityKind.Edit,
                        Title: $"Edited {staged.RelativePath}",
                        Summary: $"+{added} −{removed} (rev v{commit.RevisionNumber})",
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
                    onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "edit", Activity: editAct));
                    AppendLine(toolSummarySb, $"[edit_file] {staged.RelativePath} (+{added} -{removed})");
                    _ = task;
                    return (JsonSerializer.Serialize(new { ok = true, relativePath = staged.RelativePath, revisionNumber = commit.RevisionNumber, linesAdded = added, linesRemoved = removed }), false, false, null);
                }

                case "run_command":
                {
                    if (string.IsNullOrWhiteSpace(project.RootPath))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "no_workspace_folder", message = "No project workspace folder is configured for this session. Use run_powershell instead." }), true, false, null);

                    string executable = GetJsonString(root, "executable") ?? GetJsonString(root, "command") ?? "";
                    if (string.IsNullOrWhiteSpace(executable))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_argument", message = "executable is required." }), true, false, null);

                    var cmdArgs = new List<string>();
                    if (root.TryGetProperty("arguments", out var argsArr) && argsArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in argsArr.EnumerateArray())
                        {
                            if (a.ValueKind == JsonValueKind.String)
                                cmdArgs.Add(a.GetString() ?? "");
                        }
                    }

                    string workDir = GetJsonString(root, "workingDirectory") ?? ".";
                    string effects = GetJsonString(root, "expectedEffects") ?? $"Execute {executable}";
                    int timeoutMs = Math.Clamp(GetJsonInt(root, "timeoutMs") ?? WorkCommandRunner.DefaultTimeoutMs, 100, WorkCommandRunner.MaxAllowedTimeoutMs);

                    _ = WorkFileTools.ResolveWorkScopedPath(project.RootPath, workDir, allowRootItself: true);
                    var (step, _) = Store.AddWorkStep(taskId, new WorkStepDraft($"Run {executable}", WorkStepKind.Command, workDir));

                    if (policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(taskId, approvePlan, inlineDecision))
                    {
                        if (IsPlanDeclinedForTask(taskId, approvePlan, inlineDecision))
                        {
                            EnsureInlinePlanDenialRecordedIfNeeded(project, taskId, step.Id, threadId, turnId, rootAgentRunId, inlineDecision, onProgress);
                            _ = Store.TransitionConnectorWorkStep(
                                stepId: step.Id,
                                status: WorkStepStatus.Denied,
                                outcomeSummary: "Plan approval denied before running command.",
                                errorCode: "permission_denied",
                                incrementExecutionCount: false,
                                historyEventKind: "plan_denied");
                            AppendLine(toolSummarySb, $"[run_command:denied] Plan denied ({executable})");
                            return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "Plan approval was denied." }), true, false, null);
                        }

                        var planApp = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), step.Id, threadId, turnId, rootAgentRunId, onProgress);
                        Store.MarkStepAndTaskAwaitingApproval(taskId, step.Id, "Plan ready; awaiting approval before running command.");
                        return ("", false, true, $"Prepared plan and paused before running '{executable}' (approval {planApp.Id}).");
                    }

                    var preCmdCheck = Coordinator.FileTools.CheckGrant(project.Id, WorkCapability.Command, workDir, step.OperationId, taskId: taskId, stepId: step.Id);
                    if (preCmdCheck.Grant?.Decision == WorkGrantDecision.Deny)
                        throw new WorkspaceValidationException("permission_denied", $"Command execution is explicitly denied in '{workDir}'.");

                    var preview = Coordinator.CommandRunner.CreatePreview(
                        project.Id, executable, cmdArgs, workDir, effects, timeoutMs,
                        WorkCommandRunner.DefaultMaxOutputBytes, taskId, step.Id, step.OperationId);

                    var gate = EvaluateMutationApprovalGate(
                        project, Store.RequireWorkTask(taskId), step, WorkCapability.Command, workDir, preview.OperationId,
                        policy, approvePlan, inlineDecision, null, preview, threadId, turnId, rootAgentRunId, onProgress);

                    if (gate.IsPaused)
                        return ("", false, true, $"Previewed command '{preview.CommandDisplay}' and paused awaiting approval ({gate.PendingApproval?.Id}).");

                    if (gate.IsDenied)
                    {
                        AppendLine(toolSummarySb, $"[run_command:denied] {preview.CommandDisplay}");
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "User denied command execution." }), true, false, null);
                    }

                    RegisterAgentCommandRun(rootAgentRunId, preview.CommandRunId);
                    var completedCmd = await Coordinator.CommandRunner
                        .RunForOrchestratorAsync(preview.CommandRunId, gate.GrantId, cancellationToken)
                        .ConfigureAwait(false);

                    var cmdAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_cmd_{step.Id}",
                        ProjectId: project.Id,
                        TaskId: taskId,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: rootAgentRunId,
                        SequenceOrder: 0,
                        Kind: WorkActivityKind.Command,
                        Title: $"Command: {TruncateLine(completedCmd.CommandDisplay, 64)}",
                        Summary: $"Exit {completedCmd.ExitCode ?? 0}",
                        BodyText: string.IsNullOrWhiteSpace(completedCmd.Stdout) ? completedCmd.Stderr : completedCmd.Stdout,
                        TargetPath: workDir,
                        LinesAdded: 0,
                        LinesRemoved: 0,
                        Status: WorkFormatters.FormatCommandStatus(completedCmd.Status),
                        IsCollapsedByDefault: true,
                        StagedChangeId: null,
                        CommandRunId: completedCmd.CommandRunId,
                        ApprovalId: null,
                        CreatedUtc: 0,
                        UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "command", Activity: cmdAct));
                    AppendLine(toolSummarySb, $"[run_command] {completedCmd.CommandDisplay} -> exit {completedCmd.ExitCode ?? 0}");
                    return (JsonSerializer.Serialize(new
                    {
                        ok = completedCmd.ExitCode == 0,
                        exitCode = completedCmd.ExitCode,
                        stdout = completedCmd.Stdout,
                        stderr = completedCmd.Stderr,
                        outputTruncated = completedCmd.OutputTruncated
                    }), completedCmd.ExitCode != 0, false, null);
                }

                case "delegate_subagent":
                {
                    string role = GetJsonString(root, "roleName") ?? GetJsonString(root, "role") ?? "Specialist";
                    string objective = GetJsonString(root, "objective") ?? "";
                    if (string.IsNullOrWhiteSpace(objective))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_argument", message = "objective is required." }), true, false, null);

                    string? subModel = GetJsonString(root, "model");
                    var subConn = !string.IsNullOrWhiteSpace(subModel) ? connection with { Model = subModel } : connection;
                    var subRun = await DelegateSubagentAsync(
                        new WorkSubagentRequest(
                            ProjectId: project.Id,
                            TaskId: taskId,
                            ThreadId: threadId,
                            ParentAgentRunId: rootAgentRunId,
                            RoleName: role,
                            Objective: objective,
                            Connection: subConn,
                            ConnectionId: subConn.Id,
                            Model: subConn.Model,
                            Policy: policy),
                        cancellationToken).ConfigureAwait(false);
                    AppendLine(toolSummarySb, $"[delegate_subagent] {subRun.RoleName} ({subRun.Id})");
                    return (JsonSerializer.Serialize(new
                    {
                        ok = true,
                        agentRunId = subRun.Id,
                        status = WorkAgentFormatters.FormatAgentRunStatus(subRun.Status),
                        summary = subRun.ToolOutputSummary,
                        totalTokens = subRun.TotalTokens
                    }), false, false, null);
                }

                case "compare_revisions":
                {
                    if (string.IsNullOrWhiteSpace(project.RootPath))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "no_workspace_folder", message = "No project workspace folder is configured for this session." }), true, false, null);

                    string path = GetJsonString(root, "path") ?? GetJsonString(root, "relativePath") ?? "";
                    if (string.IsNullOrWhiteSpace(path))
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_argument", message = "path is required." }), true, false, null);
                    _ = EnsureInScopeExplorationGrant(project.Id, WorkCapability.Read, path, taskId, stepId: null);
                    string left = GetJsonString(root, "left") ?? "baseline";
                    string right = GetJsonString(root, "right") ?? "disk";
                    var layout = WorkAgentFormatters.ParseDiffLayoutKind(GetJsonString(root, "layout"));
                    var pres = WorkAgentFormatters.ParseOptionalDiffPresentationKind(GetJsonString(root, "presentation"));
                    var diff = Coordinator.FileTools.CompareFileRevisions(project.Id, path, left, right, pres, layout);
                    AppendLine(toolSummarySb, $"[compare_revisions] {diff.RelativePath} ({diff.LeftLabel}..{diff.RightLabel}: +{diff.LinesAdded} -{diff.LinesRemoved})");
                    return (JsonSerializer.Serialize(new
                    {
                        ok = true,
                        relativePath = diff.RelativePath,
                        linesAdded = diff.LinesAdded,
                        linesRemoved = diff.LinesRemoved,
                        revisionsCount = diff.Revisions.Count,
                        unifiedDiffText = diff.UnifiedDiffText
                    }), false, false, null);
                }

                case var artTool when ArtifactToolExecutor.IsArtifactToolName(artTool):
                {
                    bool isPrivateThread = Store.GetThreadBinding(threadId)?.IsPrivate ?? false;
                    var artExecutor = new ArtifactToolExecutor(
                        store: Store,
                        chatStore: ChatStore,
                        worker: DocumentWorker,
                        ingestion: Ingestion,
                        project: project,
                        threadId: threadId,
                        turnId: turnId,
                        taskId: taskId,
                        agentRunId: rootAgentRunId,
                        authorKind: ArtifactAuthorKind.WorkAgent,
                        authorLabel: string.IsNullOrWhiteSpace(connection.Model) ? "Work Agent" : connection.Model,
                        turnAttachments: turnAttachments,
                        workCoordinator: Coordinator,
                        isPrivateThread: isPrivateThread);

                    // Pre-validate scoped filesystem paths; if artifact_read targets a host path outside workspace (or when no workspace root is configured)
                    // and host_file is enabled on a non-private thread, route through host_file read with full host safety & approval gating.
                    string? scopedRelPath = null;
                    try
                    {
                        if (artTool == "artifact_read" &&
                            string.IsNullOrWhiteSpace(GetJsonString(root, "artifactId")) &&
                            GetJsonString(root, "path") is { Length: > 0 } readPath)
                        {
                            try
                            {
                                var (_, _, rel) = artExecutor.ResolveAndAuthorizeScopedPath(readPath, WorkCapability.Read);
                                scopedRelPath = rel;
                            }
                            catch (WorkspaceScopeException) when (
                                !isPrivateThread &&
                                !readPath.Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase) &&
                                !(_activeRuns.TryGetValue(rootAgentRunId, out var runH) && runH.ToolFilter is { } tf && !tf(M8ToolCatalog.HostFile)))
                            {
                                string hostReadArgs = JsonSerializer.Serialize(new { action = "read", path = readPath });
                                var hostReadPayload = new M8PendingStepPayload(
                                    ToolName: M8ToolCatalog.HostFile,
                                    ArgumentsJson: hostReadArgs,
                                    IsMutating: false,
                                    ScriptedM8Flow: false);
                                var (hostStep, _) = Store.AddWorkStep(
                                    taskId,
                                    new WorkStepDraft(
                                        Title: $"Host file read: {readPath}",
                                        Kind: WorkStepKind.Read,
                                        TargetPath: readPath,
                                        ArgumentsJson: M8AutomationRuntime.SerializePendingM8StepPayload(hostReadPayload)));
                                return await ExecuteOrResumeM8StepCoreAsync(
                                    project: project,
                                    taskId: taskId,
                                    step: hostStep,
                                    payload: hostReadPayload,
                                    isResumeExistingStep: false,
                                    threadId: threadId,
                                    turnId: turnId,
                                    policy: policy,
                                    approvePlan: approvePlan,
                                    inlineDecision: inlineDecision,
                                    rootAgentRunId: rootAgentRunId,
                                    toolSummarySb: toolSummarySb,
                                    onProgress: onProgress,
                                    cancellationToken: cancellationToken).ConfigureAwait(false);
                            }
                        }
                        else if (artTool == "artifact_create" &&
                                 (GetJsonString(root, "sourcePath") ?? GetJsonString(root, "path")) is { Length: > 0 } createSrcPath)
                        {
                            try
                            {
                                var (_, _, rel) = artExecutor.ResolveAndAuthorizeScopedPath(createSrcPath, WorkCapability.Read);
                                scopedRelPath = rel;
                            }
                            catch (WorkspaceScopeException) when (
                                !isPrivateThread &&
                                !createSrcPath.Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase) &&
                                !(_activeRuns.TryGetValue(rootAgentRunId, out var runHCreate) && runHCreate.ToolFilter is { } tfCreate && !tfCreate(M8ToolCatalog.HostFile)))
                            {
                                string savedHostCreateArgs = JsonSerializer.Serialize(new
                                {
                                    artifactTool = artTool,
                                    argumentsJson = string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson
                                });
                                var (hostArtStep, _) = Store.AddWorkStep(
                                    taskId,
                                    new WorkStepDraft(
                                        Title: $"Attach artifact from '{Path.GetFileName(createSrcPath)}'",
                                        Kind: WorkStepKind.Write,
                                        TargetPath: createSrcPath,
                                        ArgumentsJson: savedHostCreateArgs));

                                if (policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(taskId, approvePlan, inlineDecision))
                                {
                                    if (IsPlanDeclinedForTask(taskId, approvePlan, inlineDecision))
                                    {
                                        EnsureInlinePlanDenialRecordedIfNeeded(project, taskId, hostArtStep.Id, threadId, turnId, rootAgentRunId, inlineDecision, onProgress);
                                        Store.MarkArtifactWorkStepDeniedOrFailed(hostArtStep.Id, denied: true, "Plan denied before attaching host artifact.", "permission_denied");
                                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "Plan approval was denied." }), true, false, null);
                                    }

                                    var planApp = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), hostArtStep.Id, threadId, turnId, rootAgentRunId, onProgress);
                                    Store.MarkStepAndTaskAwaitingApproval(taskId, hostArtStep.Id, $"Plan ready; awaiting approval before '{artTool}'.");
                                    return ("", false, true, $"Prepared plan and paused before '{artTool}' (approval {planApp.Id}).");
                                }

                                return await AttachHostFileAsArtifactStepAsync(
                                    project: project,
                                    taskId: taskId,
                                    step: hostArtStep,
                                    root: root,
                                    rawHostPath: createSrcPath,
                                    threadId: threadId,
                                    turnId: turnId,
                                    connection: connection,
                                    policy: policy,
                                    approvePlan: approvePlan,
                                    inlineDecision: inlineDecision,
                                    rootAgentRunId: rootAgentRunId,
                                    toolSummarySb: toolSummarySb,
                                    onProgress: onProgress,
                                    cancellationToken: cancellationToken).ConfigureAwait(false);
                            }
                        }
                        else if (artTool == "artifact_revise" &&
                                 string.IsNullOrWhiteSpace(GetJsonString(root, "artifactId")) &&
                                 GetJsonString(root, "sourcePath") is { Length: > 0 } srcPath)
                        {
                            var (_, _, rel) = artExecutor.ResolveAndAuthorizeScopedPath(srcPath, WorkCapability.Read);
                            scopedRelPath = rel;
                        }
                        else if (artTool == "artifact_export" && GetJsonString(root, "outputPath") is { Length: > 0 } outPath)
                        {
                            var (_, _, rel) = artExecutor.ResolveAndAuthorizeScopedPath(outPath, WorkCapability.Write);
                            scopedRelPath = rel;
                        }
                    }
                    catch (WorkspaceException ex)
                    {
                        AppendLine(toolSummarySb, $"[{artTool}:error] {ex.Message}");
                        return (JsonSerializer.Serialize(new
                        {
                            ok = false,
                            errorCode = ex.ErrorCode,
                            message = ex.Message
                        }), true, false, null);
                    }

                    bool isMutating = ArtifactToolExecutor.IsMutatingArtifactToolCall(artTool, root, Store);
                    WorkStepKind stepKind = isMutating ? WorkStepKind.Write : WorkStepKind.Read;
                    string stepTitle = BuildArtifactStepTitle(artTool, root, scopedRelPath);
                    string savedStepArgs = JsonSerializer.Serialize(new
                    {
                        artifactTool = artTool,
                        argumentsJson = string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson
                    });
                    var (step, _) = Store.AddWorkStep(taskId, new WorkStepDraft(stepTitle, stepKind, scopedRelPath, ArgumentsJson: savedStepArgs));

                    if (!isMutating && scopedRelPath is not null)
                    {
                        _ = EnsureInScopeExplorationGrant(project.Id, WorkCapability.Read, scopedRelPath, taskId, step.Id);
                    }

                    if (isMutating && policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(taskId, approvePlan, inlineDecision))
                    {
                        if (IsPlanDeclinedForTask(taskId, approvePlan, inlineDecision))
                        {
                            EnsureInlinePlanDenialRecordedIfNeeded(project, taskId, step.Id, threadId, turnId, rootAgentRunId, inlineDecision, onProgress);
                            Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: true, "Plan denied before executing artifact mutation.", "permission_denied");
                            AppendLine(toolSummarySb, $"[{artTool}:denied] Plan denied");
                            return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "Plan approval was denied." }), true, false, null);
                        }

                        var planApp = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), step.Id, threadId, turnId, rootAgentRunId, onProgress);
                        Store.MarkStepAndTaskAwaitingApproval(taskId, step.Id, $"Plan ready; awaiting approval before '{artTool}'.");
                        return ("", false, true, $"Prepared plan and paused before '{artTool}' (approval {planApp.Id}).");
                    }

                    if (artTool == "artifact_export" && scopedRelPath is not null)
                    {
                        var exportGate = EvaluateMutationApprovalGate(
                            project, Store.RequireWorkTask(taskId), step, WorkCapability.Write, scopedRelPath, step.OperationId,
                            policy, approvePlan, inlineDecision, null, null, threadId, turnId, rootAgentRunId, onProgress);
                        if (exportGate.IsPaused)
                            return ("", false, true, $"Paused awaiting write approval before exporting artifact to '{scopedRelPath}' ({exportGate.PendingApproval?.Id}).");
                        if (exportGate.IsDenied)
                        {
                            Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: true, $"Denied export to '{scopedRelPath}'.", "permission_denied");
                            AppendLine(toolSummarySb, $"[artifact_export:denied] {scopedRelPath}");
                            return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"User denied exporting to '{scopedRelPath}'." }), true, false, null);
                        }
                    }

                    var outcome = await artExecutor.ExecuteAsync(toolCall, cancellationToken).ConfigureAwait(false);
                    if (outcome.IsError)
                    {
                        Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: false, TruncateLine(outcome.OutputJson, 120), "artifact_tool_error");
                    }
                    else
                    {
                        Store.CompleteArtifactWorkStep(step.Id, outcome.Card?.Summary ?? stepTitle, outcome.Revision?.Sha256);
                    }

                    bool suppressMutatingEditNoise = artTool is "artifact_create" or "artifact_revise" or "artifact_annotate" or "artifact_export";
                    if (!suppressMutatingEditNoise || outcome.IsError)
                    {
                        var actKind = outcome.IsError ? WorkActivityKind.Notice : WorkActivityKind.Read;
                        var act = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                            Id: $"act_art_{step.Id}",
                            ProjectId: project.Id,
                            TaskId: taskId,
                            ThreadId: threadId,
                            TurnId: turnId,
                            AgentRunId: rootAgentRunId,
                            SequenceOrder: 0,
                            Kind: actKind,
                            Title: stepTitle,
                            Summary: outcome.Card is not null
                                ? $"{outcome.Card.ActionLabel}: {TruncateLine(outcome.Card.Summary, 72)}"
                                : (outcome.IsError ? "Artifact tool error" : "Completed"),
                            BodyText: TruncateBlock(outcome.OutputJson, 2048),
                            TargetPath: scopedRelPath ?? outcome.Artifact?.FileName,
                            LinesAdded: 0,
                            LinesRemoved: 0,
                            Status: outcome.IsError ? "failed" : "completed",
                            IsCollapsedByDefault: true,
                            StagedChangeId: null,
                            CommandRunId: null,
                            ApprovalId: null,
                            CreatedUtc: 0,
                            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, outcome.IsError ? "notice" : "read", Activity: act));
                    }

                    AppendLine(toolSummarySb, $"[{artTool}] {outcome.Artifact?.Id ?? scopedRelPath ?? "ok"}");
                    return (outcome.OutputJson, outcome.IsError, false, null);
                }

                case var m8Tool when M8ToolCatalog.IsM8Tool(m8Tool):
                {
                    bool isPrivateThread = Store.GetThreadBinding(threadId)?.IsPrivate ?? false;
                    if (isPrivateThread)
                    {
                        return (JsonSerializer.Serialize(new
                        {
                            ok = false,
                            tool = m8Tool,
                            errorCode = "private_thread_isolated",
                            message = OutboundContextAssembler.PrivateIsolationReason
                        }), true, false, null);
                    }

                    bool isMutatingM8 = M8AutomationRuntime.IsMutatingM8ToolCall(m8Tool, root);
                    WorkStepKind m8StepKind = M8AutomationRuntime.ClassifyM8WorkStepKind(m8Tool, root);
                    string m8StepTitle = M8AutomationRuntime.BuildM8StepTitle(m8Tool, root);
                    string? m8TargetHint = GetJsonString(root, "path")
                        ?? GetJsonString(root, "url")
                        ?? GetJsonString(root, "scriptPath")
                        ?? GetJsonString(root, "workingDirectory")
                        ?? GetJsonString(root, "hwnd");

                    string rawArgsText = string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson;
                    var initialPayload = new M8PendingStepPayload(
                        ToolName: m8Tool,
                        ArgumentsJson: rawArgsText,
                        IsMutating: isMutatingM8,
                        ScriptedM8Flow: false);

                    var (step, _) = Store.AddWorkStep(
                        taskId,
                        new WorkStepDraft(
                            Title: m8StepTitle,
                            Kind: m8StepKind,
                            TargetPath: m8TargetHint,
                            ArgumentsJson: M8AutomationRuntime.SerializePendingM8StepPayload(initialPayload)));

                    return await ExecuteOrResumeM8StepCoreAsync(
                        project: project,
                        taskId: taskId,
                        step: step,
                        payload: initialPayload,
                        isResumeExistingStep: false,
                        threadId: threadId,
                        turnId: turnId,
                        policy: policy,
                        approvePlan: approvePlan,
                        inlineDecision: inlineDecision,
                        rootAgentRunId: rootAgentRunId,
                        toolSummarySb: toolSummarySb,
                        onProgress: onProgress,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                default:
                {
                    bool isPrivateThread = Store.GetThreadBinding(threadId)?.IsPrivate ?? false;
                    if (ConnectorRuntimeManager.IsConnectorDynamicToolName(toolCall.Name))
                    {
                        if (isPrivateThread)
                        {
                            return (JsonSerializer.Serialize(new
                            {
                                ok = false,
                                errorCode = "private_thread_isolated",
                                message = OutboundContextAssembler.PrivateIsolationReason
                            }), true, false, null);
                        }

                        if (ConnectorRuntime is not null)
                        {
                            var connOutcome = await ConnectorRuntime.ExecuteDynamicToolCallAsync(
                                projectId: project.Id,
                                taskId: taskId,
                                threadId: threadId,
                                turnId: turnId,
                                policy: policy,
                                approvePlan: approvePlan,
                                inlineDecision: inlineDecision,
                                toolCall: toolCall,
                                prebuiltBindings: connectorToolBindings,
                                cancellationToken: cancellationToken).ConfigureAwait(false);

                            if (connOutcome.PausedForApproval)
                            {
                                if (connOutcome.PendingApproval is { } app)
                                {
                                    var appAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                                        Id: $"act_app_{app.Id}",
                                        ProjectId: project.Id,
                                        TaskId: taskId,
                                        ThreadId: threadId,
                                        TurnId: turnId,
                                        AgentRunId: rootAgentRunId,
                                        SequenceOrder: 0,
                                        Kind: WorkActivityKind.Approval,
                                        Title: $"Approve connector action ({FormatCliApprovalKind(app)})",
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
                                    onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "approval", Activity: appAct));
                                }

                                return ("", false, true, connOutcome.PauseMessage ?? "Paused awaiting connector approval.");
                            }

                            var connAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                                Id: $"act_conn_{Guid.NewGuid():N}",
                                ProjectId: project.Id,
                                TaskId: taskId,
                                ThreadId: threadId,
                                TurnId: turnId,
                                AgentRunId: rootAgentRunId,
                                SequenceOrder: 0,
                                Kind: connOutcome.Citation is not null ? WorkActivityKind.Read : WorkActivityKind.Command,
                                Title: connOutcome.Citation is not null
                                    ? $"Cited {connOutcome.Citation.ProviderLabel} · {connOutcome.Citation.Title}"
                                    : $"Connector tool: {toolCall.Name}",
                                Summary: connOutcome.IsError ? "Failed" : "Completed",
                                BodyText: TruncateBlock(connOutcome.OutputJson, 2048),
                                TargetPath: connOutcome.Citation?.ResourceUri ?? connOutcome.Writeback?.Record.ResourceUri,
                                LinesAdded: 0,
                                LinesRemoved: 0,
                                Status: connOutcome.IsError ? "failed" : "completed",
                                IsCollapsedByDefault: true,
                                StagedChangeId: null,
                                CommandRunId: null,
                                ApprovalId: null,
                                CreatedUtc: 0,
                                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "activity", Activity: connAct));
                            AppendLine(toolSummarySb, $"[{toolCall.Name}] {(connOutcome.IsError ? "error" : "ok")}");
                            return (connOutcome.OutputJson, connOutcome.IsError, false, null);
                        }
                    }

                    return (JsonSerializer.Serialize(new { ok = false, errorCode = "unknown_tool", message = $"Unsupported Work tool '{toolCall.Name}'." }), true, false, null);
                }
            }
        }
    }

    private async Task<(string OutputJson, bool IsError, bool PausedForApproval, string? PauseMessage)> AttachHostFileAsArtifactStepAsync(
        WorkspaceProject project,
        string taskId,
        WorkStep step,
        JsonElement root,
        string rawHostPath,
        string threadId,
        string? turnId,
        ChatConnection connection,
        WorkExecutionPolicy policy,
        bool approvePlan,
        string? inlineDecision,
        string rootAgentRunId,
        StringBuilder toolSummarySb,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        const long MaxRawArtifactBytes = 256L * 1024 * 1024;
        bool planApproved = IsPlanApprovedForTask(taskId, approvePlan, inlineDecision);

        HostActionOutcome statOutcome;
        try
        {
            statOutcome = await AutomationRuntime.HostFiles.ExecuteAsync(
                action: "stat",
                path: rawHostPath,
                projectId: project.Id,
                taskId: taskId,
                stepId: step.Id,
                threadId: threadId,
                policy: policy,
                pauseOnMissingGrant: true,
                planApproved: planApproved,
                ct: cancellationToken).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: ex.ErrorCode == "permission_denied", ex.Message, ex.ErrorCode);
            AppendLine(toolSummarySb, $"[artifact_create:error] {ex.Message}");
            return (JsonSerializer.Serialize(new { ok = false, errorCode = ex.ErrorCode, message = ex.Message }), true, false, null);
        }

        if (statOutcome.PausedForApproval)
        {
            if (statOutcome.PendingApproval is { } pendingApp && !string.IsNullOrWhiteSpace(inlineDecision))
            {
                var (resolvedApp, _, grantId) = ResolveApprovalWithGrant(project.Id, pendingApp.Id, inlineDecision);
                if (resolvedApp.Decision == CodexApprovalDecision.Decline)
                {
                    Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: true, "Denied host read access for artifact attachment.", "permission_denied");
                    return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "User denied host read access." }), true, false, null);
                }

                statOutcome = await AutomationRuntime.HostFiles.ResumeApprovedJournalAsync(
                    statOutcome.Journal.Id,
                    grantId,
                    destructiveConfirmed: false,
                    ct: cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (statOutcome.PendingApproval is { } app)
                {
                    var appAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_app_{app.Id}",
                        ProjectId: project.Id,
                        TaskId: taskId,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: rootAgentRunId,
                        SequenceOrder: 0,
                        Kind: WorkActivityKind.Approval,
                        Title: BuildM8ApprovalCardTitle(app),
                        Summary: "Pending approval",
                        BodyText: app.Reason ?? statOutcome.Summary,
                        TargetPath: app.GrantRoot ?? statOutcome.Journal.TargetPath,
                        LinesAdded: 0,
                        LinesRemoved: 0,
                        Status: "pending",
                        IsCollapsedByDefault: false,
                        StagedChangeId: null,
                        CommandRunId: null,
                        ApprovalId: app.Id,
                        CreatedUtc: 0,
                        UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "approval", Activity: appAct));
                }

                Store.MarkStepAndTaskAwaitingApproval(taskId, step.Id, statOutcome.Summary);
                return ("", false, true, statOutcome.Summary);
            }
        }

        if (!statOutcome.Ok)
        {
            string errCode = statOutcome.ErrorCode ?? "io_error";
            Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: errCode == "permission_denied", statOutcome.Summary, errCode);
            AppendLine(toolSummarySb, $"[artifact_create:error] {statOutcome.Summary}");
            return (JsonSerializer.Serialize(new { ok = false, errorCode = errCode, message = statOutcome.Summary }), true, false, null);
        }

        string resolvedTarget = statOutcome.Journal.TargetPath;
        if (!File.Exists(resolvedTarget))
        {
            string msg = $"Host file '{resolvedTarget}' does not exist or is a directory.";
            Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: false, msg, "file_not_found");
            return (JsonSerializer.Serialize(new { ok = false, errorCode = "file_not_found", message = msg }), true, false, null);
        }

        var fi = new FileInfo(resolvedTarget);
        if (fi.Length > MaxRawArtifactBytes)
        {
            string msg = $"Host file '{resolvedTarget}' ({fi.Length} bytes) exceeds the 256 MB artifact limit.";
            Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: false, msg, "file_too_large");
            return (JsonSerializer.Serialize(new { ok = false, errorCode = "file_too_large", message = msg }), true, false, null);
        }

        byte[] rawBytes = await File.ReadAllBytesAsync(resolvedTarget, cancellationToken).ConfigureAwait(false);
        string? rawFormat = GetJsonString(root, "format");
        string? reqFileName = GetJsonString(root, "fileName");
        string? reqTitle = GetJsonString(root, "title");
        string effectiveFileName = !string.IsNullOrWhiteSpace(reqFileName) ? reqFileName.Trim() : Path.GetFileName(resolvedTarget);
        string effectiveTitle = !string.IsNullOrWhiteSpace(reqTitle)
            ? reqTitle.Trim()
            : (Path.GetFileNameWithoutExtension(effectiveFileName) is { Length: > 0 } stem ? stem : effectiveFileName);

        ArtifactFormat detectedFormat;
        if (!string.IsNullOrWhiteSpace(rawFormat))
        {
            detectedFormat = ArtifactFormatters.ParseArtifactFormat(rawFormat);
        }
        else if (!ArtifactFormatters.TryDetectArtifactFormat(
                     effectiveFileName,
                     WorkspaceFormatters.GuessMediaType(effectiveFileName, rawBytes.AsSpan(0, Math.Min(64, rawBytes.Length))),
                     rawBytes,
                     out detectedFormat))
        {
            detectedFormat = ArtifactFormat.PlainText;
        }

        string rawSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(rawBytes));
        string attachSummary = $"Attached '{Path.GetFileName(effectiveFileName)}' ({rawBytes.Length:N0} bytes).";
        string authorLbl = string.IsNullOrWhiteSpace(connection.Model) ? "Work Agent" : connection.Model;

        var (artifact, revision) = Store.CreateArtifact(
            format: detectedFormat,
            title: effectiveTitle,
            fileName: effectiveFileName,
            bytes: rawBytes,
            authorKind: ArtifactAuthorKind.WorkAgent,
            authorLabel: authorLbl,
            operationKind: "create",
            changeSummary: attachSummary,
            projectId: project.Id,
            threadId: threadId,
            taskId: taskId,
            turnId: turnId,
            agentRunId: rootAgentRunId,
            sourcePath: resolvedTarget,
            sourceSha256: rawSha);

        string extBadge = Path.GetExtension(artifact.FileName).TrimStart('.').ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(extBadge))
            extBadge = ArtifactFormatters.FormatBadgeLabel(detectedFormat);
        var card = Store.AddConversationArtifactCard(
            threadId: threadId,
            artifact: artifact,
            revision: revision,
            actionLabel: $"Attached {extBadge} · v1",
            summary: attachSummary,
            turnId: turnId,
            projectId: project.Id,
            taskId: taskId,
            agentRunId: rootAgentRunId);

        Store.CompleteArtifactWorkStep(step.Id, attachSummary, revision.Sha256);
        AppendLine(toolSummarySb, $"[artifact_create] {artifact.Id} ({artifact.FileName}, {revision.ByteLength} bytes)");

        string json = JsonSerializer.Serialize(new
        {
            ok = true,
            artifactId = artifact.Id,
            revisionId = revision.Id,
            revisionNumber = revision.RevisionNumber,
            fileName = artifact.FileName,
            format = ArtifactFormatters.FormatArtifactFormat(artifact.Format),
            mediaType = artifact.MediaType,
            sha256 = revision.Sha256,
            byteLength = revision.ByteLength,
            summary = attachSummary,
            cardId = card.Id
        });
        return (json, false, false, null);
    }

    private async Task<bool> DrainApprovedPendingStepArtifactsAsync(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        string? turnId,
        ChatConnection connection,
        string agentRunId,
        WorkExecutionPolicy policy,
        bool approvePlan,
        string? inlineDecision,
        IReadOnlyList<ChatAttachment>? turnAttachments,
        StringBuilder toolSummarySb,
        List<string> resumedOutputs,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        var currentTask = Store.RequireWorkTask(task.Id);
        foreach (var step in currentTask.Steps)
        {
            if (step.Status is WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled)
                continue;

            if (step.ExecutionCount >= 1)
            {
                _ = Store.TransitionConnectorWorkStep(
                    stepId: step.Id,
                    status: WorkStepStatus.Completed,
                    outcomeSummary: string.IsNullOrWhiteSpace(step.OutcomeSummary) ? "Completed." : step.OutcomeSummary,
                    resultSha256: step.ResultSha256,
                    incrementExecutionCount: false,
                    historyEventKind: "step_at_most_once_guard");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(step.ArgumentsJson) &&
                TryParsePendingArtifactStepPayload(step.ArgumentsJson!, out string? pendingArtTool, out string? pendingArtArgsJson) &&
                !string.IsNullOrWhiteSpace(pendingArtTool))
            {
                if (policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(task.Id, approvePlan, inlineDecision))
                    return true;

                if (!string.IsNullOrWhiteSpace(step.TargetPath) && string.Equals(pendingArtTool, "artifact_export", StringComparison.OrdinalIgnoreCase))
                {
                    var exportGate = EvaluateMutationApprovalGate(
                        project, currentTask, step, WorkCapability.Write, step.TargetPath!, step.OperationId,
                        policy, approvePlan, inlineDecision, null, null, threadId, turnId, agentRunId, onProgress);
                    if (exportGate.IsPaused)
                        return true;
                    if (exportGate.IsDenied)
                    {
                        Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: true, $"Denied export to '{step.TargetPath}'.", "permission_denied");
                        resumedOutputs.Add($"Export to '{step.TargetPath}' was denied.");
                        continue;
                    }
                }

                var artExecutor = new ArtifactToolExecutor(
                    store: Store,
                    chatStore: ChatStore,
                    worker: DocumentWorker,
                    ingestion: Ingestion,
                    project: project,
                    threadId: threadId,
                    turnId: turnId,
                    taskId: task.Id,
                    agentRunId: agentRunId,
                    authorKind: ArtifactAuthorKind.WorkAgent,
                    authorLabel: string.IsNullOrWhiteSpace(connection.Model) ? "Work Agent" : connection.Model,
                    turnAttachments: turnAttachments,
                    workCoordinator: Coordinator);

                var resumedOutcome = await artExecutor.ExecuteAsync(
                    new ChatToolCall($"resumed_{step.Id}", pendingArtTool!, pendingArtArgsJson ?? "{}"),
                    cancellationToken).ConfigureAwait(false);

                if (resumedOutcome.IsError)
                {
                    Store.MarkArtifactWorkStepDeniedOrFailed(step.Id, denied: false, TruncateLine(resumedOutcome.OutputJson, 120), "artifact_tool_error");
                }
                else
                {
                    Store.CompleteArtifactWorkStep(step.Id, resumedOutcome.Card?.Summary ?? step.Title, resumedOutcome.Revision?.Sha256);
                }

                string normPendingTool = pendingArtTool!.Trim().ToLowerInvariant();
                bool suppressResumedEditNoise = normPendingTool is "artifact_create" or "artifact_revise" or "artifact_annotate" or "artifact_export";
                if (!suppressResumedEditNoise || resumedOutcome.IsError)
                {
                    _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_art_{step.Id}",
                        ProjectId: project.Id,
                        TaskId: task.Id,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: agentRunId,
                        SequenceOrder: 0,
                        Kind: resumedOutcome.IsError ? WorkActivityKind.Notice : WorkActivityKind.Read,
                        Title: step.Title,
                        Summary: resumedOutcome.Card is not null
                            ? $"{resumedOutcome.Card.ActionLabel}: {TruncateLine(resumedOutcome.Card.Summary, 72)}"
                            : (resumedOutcome.IsError ? "Artifact tool error" : "Completed"),
                        BodyText: TruncateBlock(resumedOutcome.OutputJson, 2048),
                        TargetPath: step.TargetPath ?? resumedOutcome.Artifact?.FileName,
                        LinesAdded: 0,
                        LinesRemoved: 0,
                        Status: resumedOutcome.IsError ? "failed" : "completed",
                        IsCollapsedByDefault: true,
                        StagedChangeId: null,
                        CommandRunId: null,
                        ApprovalId: null,
                        CreatedUtc: 0,
                        UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                }

                AppendLine(toolSummarySb, $"[resumed-{pendingArtTool}] {resumedOutcome.Artifact?.Id ?? step.TargetPath ?? "ok"}");
                resumedOutputs.Add($"Executed '{pendingArtTool}': {resumedOutcome.OutputJson}");
                continue;
            }

            // Drain approved pending MCP/plugin tool steps BEFORE the RootPath guard so rootless projects work identically!
            if (ConnectorRuntime is not null &&
                ConnectorRuntimeManager.TryParsePendingConnectorToolStep(
                    step.ArgumentsJson,
                    out string? connKind,
                    out string? providerId,
                    out string? pendingConnTool,
                    out JsonElement? pendingConnArgs))
            {
                ConnectorToolExecutionResult resumedConn = string.Equals(connKind, "plugin", StringComparison.OrdinalIgnoreCase)
                    ? await ConnectorRuntime.InvokePluginToolThroughWorkAsync(
                        projectId: project.Id,
                        pluginId: providerId!,
                        toolName: pendingConnTool!,
                        arguments: pendingConnArgs,
                        taskId: task.Id,
                        stepId: step.Id,
                        threadId: threadId,
                        policyOverride: policy,
                        approvePlan: approvePlan,
                        approvalDecision: inlineDecision,
                        cancellationToken: cancellationToken).ConfigureAwait(false)
                    : await ConnectorRuntime.InvokeMcpToolThroughWorkAsync(
                        projectId: project.Id,
                        serverId: providerId!,
                        toolName: pendingConnTool!,
                        arguments: pendingConnArgs,
                        taskId: task.Id,
                        stepId: step.Id,
                        threadId: threadId,
                        policyOverride: policy,
                        approvePlan: approvePlan,
                        approvalDecision: inlineDecision,
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                if (resumedConn.PausedForApproval)
                    return true;

                if (resumedConn.Status == "denied")
                {
                    resumedOutputs.Add($"Tool '{pendingConnTool}' was denied.");
                    continue;
                }

                string combinedOut = resumedConn.ToolResult?.GetCombinedText() ?? "";
                _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_mcp_{step.Id}",
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: agentRunId,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Command,
                    Title: step.Title,
                    Summary: resumedConn.IsError ? "Tool error" : "Completed",
                    BodyText: TruncateBlock(combinedOut, 2048),
                    TargetPath: step.TargetPath,
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: resumedConn.IsError ? "failed" : "completed",
                    IsCollapsedByDefault: true,
                    StagedChangeId: null,
                    CommandRunId: null,
                    ApprovalId: null,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                AppendLine(toolSummarySb, $"[resumed-mcp] {pendingConnTool}");
                resumedOutputs.Add($"Executed '{pendingConnTool}': {combinedOut}");
                continue;
            }

            // Drain approved pending cloud write-back steps BEFORE the RootPath guard so rootless projects work identically!
            if (ConnectorRuntime is not null && step.Kind == WorkStepKind.Write)
            {
                var pendingWb = Store.ListConnectorWritebackRecords(project.Id)
                    .FirstOrDefault(w =>
                        string.Equals(w.StepId, step.Id, StringComparison.Ordinal) &&
                        w.Status is ConnectorWritebackStatus.Staged or ConnectorWritebackStatus.AwaitingApproval);

                if (pendingWb is not null)
                {
                    if (policy == WorkExecutionPolicy.PlanFirst && !IsPlanApprovedForTask(task.Id, approvePlan, inlineDecision))
                        return true;

                    if (!string.IsNullOrWhiteSpace(inlineDecision) && !string.IsNullOrWhiteSpace(pendingWb.ApprovalId))
                    {
                        var existingApp = Store.GetWorkApproval(pendingWb.ApprovalId);
                        if (existingApp is { Status: WorkApprovalStatus.Pending })
                        {
                            var (resolvedApp, _, _) = ResolveApprovalWithGrant(project.Id, existingApp.Id, inlineDecision);
                            if (resolvedApp.Decision == CodexApprovalDecision.Decline)
                            {
                                resumedOutputs.Add($"Cloud write-back to '{pendingWb.Title}' was denied.");
                                continue;
                            }
                        }
                    }

                    string targetVirtual = Store.GetCloudWriteGrantPath(project.Id, pendingWb.ConnectorId, pendingWb.RemoteItemId);
                    string? effDrainWbGrantId = pendingWb.GrantId;
                    if (string.IsNullOrWhiteSpace(effDrainWbGrantId))
                    {
                        var taskWbEval = Store.EvaluateConnectorTaskGrant(project.Id, task.Id, WorkCapability.Write, targetVirtual);
                        if (taskWbEval is { Decision: WorkGrantDecision.Allow, Grant: not null })
                            effDrainWbGrantId = taskWbEval.Grant.Id;
                    }
                    var grantCheck = Store.CheckAndConsumeConnectorWorkGrant(
                        projectId: project.Id,
                        capability: WorkCapability.Write,
                        targetVirtualPath: targetVirtual,
                        operationId: step.OperationId,
                        explicitGrantId: effDrainWbGrantId,
                        taskId: task.Id,
                        stepId: step.Id,
                        consumeOnce: false);

                    if (grantCheck.Grant is { Decision: WorkGrantDecision.Deny })
                    {
                        resumedOutputs.Add($"Cloud write-back to '{pendingWb.Title}' was denied.");
                        continue;
                    }

                    if (!grantCheck.Allowed)
                    {
                        if (policy == WorkExecutionPolicy.AutoWithinProjectScope ||
                            (policy == WorkExecutionPolicy.PlanFirst && IsPlanApprovedForTask(task.Id, approvePlan, inlineDecision)))
                        {
                            var autoGrant = Store.RecordConnectorWorkGrant(
                                projectId: project.Id,
                                capability: WorkCapability.Write,
                                scopeKind: WorkGrantScopeKind.Once,
                                decision: WorkGrantDecision.Allow,
                                virtualScopePath: targetVirtual,
                                operationId: step.OperationId,
                                taskId: task.Id,
                                stepId: step.Id,
                                reason: "Approved cloud write-back on resume");
                            _ = Store.UpdateConnectorWritebackRecord(pendingWb.Id, pendingWb.Status, grantId: autoGrant.Id);
                        }
                        else
                        {
                            return true;
                        }
                    }

                    var committedWb = await ConnectorRuntime
                        .CommitApprovedWritebackAsync(pendingWb.Id, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_wb_{step.Id}",
                        ProjectId: project.Id,
                        TaskId: task.Id,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: agentRunId,
                        SequenceOrder: 0,
                        Kind: WorkActivityKind.Edit,
                        Title: $"Cloud write-back: {committedWb.Record.Title}",
                        Summary: committedWb.ConflictDetected ? "Conflict preserved (both versions saved)" : $"Committed ({committedWb.Record.ResultingRevisionId})",
                        BodyText: committedWb.Record.DiffText,
                        TargetPath: committedWb.Record.ResourceUri,
                        LinesAdded: 0,
                        LinesRemoved: 0,
                        Status: "completed",
                        IsCollapsedByDefault: false,
                        StagedChangeId: null,
                        CommandRunId: null,
                        ApprovalId: null,
                        CreatedUtc: 0,
                        UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    AppendLine(toolSummarySb, $"[resumed-cloud-write] {committedWb.Record.Title} -> {committedWb.Status}");
                    resumedOutputs.Add($"Completed cloud write-back for '{committedWb.Record.Title}' ({committedWb.Status}).");
                    continue;
                }
            }

            // Drain approved pending M8 automation steps BEFORE the RootPath guard so rootless projects work identically!
            if (M8AutomationRuntime.TryParsePendingM8StepPayload(step.ArgumentsJson, out var m8Pending) &&
                m8Pending is not null)
            {
                var (m8OutJson, m8IsError, m8Paused, _) = await ExecuteOrResumeM8StepCoreAsync(
                    project: project,
                    taskId: task.Id,
                    step: step,
                    payload: m8Pending,
                    isResumeExistingStep: true,
                    threadId: threadId,
                    turnId: turnId,
                    policy: policy,
                    approvePlan: approvePlan,
                    inlineDecision: inlineDecision,
                    rootAgentRunId: agentRunId,
                    toolSummarySb: toolSummarySb,
                    onProgress: onProgress,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (m8Paused)
                    return true;

                resumedOutputs.Add(m8IsError
                    ? $"Automation step '{m8Pending.ToolName}' returned error: {m8OutJson}"
                    : $"Executed '{m8Pending.ToolName}': {m8OutJson}");
                continue;
            }

            if (string.IsNullOrWhiteSpace(project.RootPath))
                continue;

            if (step.Kind == WorkStepKind.Write && !string.IsNullOrWhiteSpace(step.StagedChangeId))
            {
                var sc = Store.GetWorkStagedChange(step.StagedChangeId);
                if (sc is { Status: WorkStagedChangeStatus.Staged })
                {
                    var gate = EvaluateMutationApprovalGate(
                        project, currentTask, step, WorkCapability.Write, sc.RelativePath, sc.OperationId,
                        policy, approvePlan, inlineDecision, sc, null, threadId, turnId, agentRunId, onProgress);
                    if (gate.IsPaused)
                        return true;
                    if (gate.IsDenied)
                    {
                        resumedOutputs.Add($"Edit to {sc.RelativePath} was denied.");
                        continue;
                    }

                    var commit = Coordinator.FileTools.CommitStagedChange(sc.Id, gate.GrantId);
                    var changes = Coordinator.FileTools.GetProjectChangesSummary(project.Id, task.Id);
                    var item = changes.Changes.FirstOrDefault(c => c.ChangeId == sc.Id);
                    int added = item?.LinesAdded ?? 0;
                    int removed = item?.LinesRemoved ?? 0;
                    _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_edit_{step.Id}",
                        ProjectId: project.Id,
                        TaskId: task.Id,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: agentRunId,
                        SequenceOrder: 0,
                        Kind: WorkActivityKind.Edit,
                        Title: $"Edited {sc.RelativePath}",
                        Summary: $"+{added} −{removed} (rev v{commit.RevisionNumber})",
                        BodyText: sc.DiffText,
                        TargetPath: sc.RelativePath,
                        LinesAdded: added,
                        LinesRemoved: removed,
                        Status: "completed",
                        IsCollapsedByDefault: true,
                        StagedChangeId: sc.Id,
                        CommandRunId: null,
                        ApprovalId: null,
                        CreatedUtc: 0,
                        UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    AppendLine(toolSummarySb, $"[resumed-edit] {sc.RelativePath} (+{added} -{removed})");
                    resumedOutputs.Add($"Committed staged edit to '{sc.RelativePath}' (revision v{commit.RevisionNumber}, +{added} / -{removed}).");
                }
            }
            else if (step.Kind == WorkStepKind.Command && !string.IsNullOrWhiteSpace(step.CommandRunId))
            {
                var cmd = Store.GetWorkCommandRun(step.CommandRunId);
                if (cmd is { Status: WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted })
                {
                    var gate = EvaluateMutationApprovalGate(
                        project, currentTask, step, WorkCapability.Command, ".", cmd.OperationId,
                        policy, approvePlan, inlineDecision, null, cmd, threadId, turnId, agentRunId, onProgress);
                    if (gate.IsPaused)
                        return true;
                    if (gate.IsDenied)
                    {
                        resumedOutputs.Add($"Command '{cmd.CommandDisplay}' was denied.");
                        continue;
                    }

                    RegisterAgentCommandRun(agentRunId, cmd.CommandRunId);
                    var ran = await Coordinator.CommandRunner
                        .RunForOrchestratorAsync(cmd.CommandRunId, gate.GrantId, cancellationToken)
                        .ConfigureAwait(false);
                    _ = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                        Id: $"act_cmd_{step.Id}",
                        ProjectId: project.Id,
                        TaskId: task.Id,
                        ThreadId: threadId,
                        TurnId: turnId,
                        AgentRunId: agentRunId,
                        SequenceOrder: 0,
                        Kind: WorkActivityKind.Command,
                        Title: $"Command: {TruncateLine(ran.CommandDisplay, 64)}",
                        Summary: $"Exit {ran.ExitCode ?? 0}",
                        BodyText: ran.Stdout,
                        TargetPath: ".",
                        LinesAdded: 0,
                        LinesRemoved: 0,
                        Status: WorkFormatters.FormatCommandStatus(ran.Status),
                        IsCollapsedByDefault: true,
                        StagedChangeId: null,
                        CommandRunId: ran.CommandRunId,
                        ApprovalId: null,
                        CreatedUtc: 0,
                        UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    AppendLine(toolSummarySb, $"[resumed-command] {ran.CommandDisplay} -> exit {ran.ExitCode ?? 0}");
                    resumedOutputs.Add($"Executed command '{ran.CommandDisplay}' (exit {ran.ExitCode ?? 0}): {ran.Stdout.Trim()}");
                }
            }
        }

        return false;
    }

    // ==================== Internal Policy & Grant Helpers ====================

    internal string EnsureInScopeExplorationGrant(
        string projectId,
        WorkCapability capability,
        string targetPath,
        string? taskId,
        string? stepId)
    {
        var check = Coordinator.FileTools.CheckGrant(
            projectId: projectId,
            capability: capability,
            targetPath: targetPath,
            taskId: taskId,
            stepId: stepId);

        if (check.Grant?.Decision == WorkGrantDecision.Deny)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"{WorkFormatters.FormatCapability(capability)} permission is explicitly denied for '{targetPath}'.");
        }

        if (check.Allowed && check.Grant is not null)
            return check.Grant.Id;

        _ = Coordinator.FileTools.RecordGrant(
            projectId: projectId,
            capability: capability,
            scopeKind: WorkGrantScopeKind.ProjectScope,
            decision: WorkGrantDecision.Allow,
            scopePath: ".",
            taskId: taskId,
            reason: "Auto in-scope workspace exploration");

        var recheck = Coordinator.FileTools.CheckGrant(
            projectId: projectId,
            capability: capability,
            targetPath: targetPath,
            taskId: taskId,
            stepId: stepId);

        if (!recheck.Allowed || recheck.Grant is null)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"{WorkFormatters.FormatCapability(capability)} permission is denied for '{targetPath}'.");
        }

        return recheck.Grant.Id;
    }

    internal string EnsureMutationGrantForApprovedFlow(
        string projectId,
        WorkCapability capability,
        string targetPath,
        string operationId,
        string? taskId,
        string? stepId,
        WorkExecutionPolicy policy)
    {
        var check = Coordinator.FileTools.CheckGrant(
            projectId: projectId,
            capability: capability,
            targetPath: targetPath,
            operationId: operationId,
            taskId: taskId,
            stepId: stepId);

        if (check.Grant?.Decision == WorkGrantDecision.Deny)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"{WorkFormatters.FormatCapability(capability)} permission is explicitly denied for '{targetPath}'.");
        }

        if (check.Allowed && check.Grant is not null)
            return check.Grant.Id;

        var scopeKind = policy == WorkExecutionPolicy.AutoWithinProjectScope
            ? WorkGrantScopeKind.ProjectScope
            : WorkGrantScopeKind.Once;
        string scopePath = scopeKind == WorkGrantScopeKind.ProjectScope ? "." : targetPath;

        var created = Coordinator.FileTools.RecordGrant(
            projectId: projectId,
            capability: capability,
            scopeKind: scopeKind,
            decision: WorkGrantDecision.Allow,
            scopePath: scopePath,
            operationId: scopeKind == WorkGrantScopeKind.Once ? operationId : null,
            taskId: taskId,
            stepId: stepId,
            reason: policy == WorkExecutionPolicy.AutoWithinProjectScope
                ? "Auto within project scope"
                : "Approved task plan execution");

        var recheck = Coordinator.FileTools.CheckGrant(
            projectId: projectId,
            capability: capability,
            targetPath: targetPath,
            operationId: operationId,
            explicitGrantId: created.Id,
            taskId: taskId,
            stepId: stepId);

        if (!recheck.Allowed || recheck.Grant is null)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"{WorkFormatters.FormatCapability(capability)} permission is denied for '{targetPath}'.");
        }

        return recheck.Grant.Id;
    }

    internal bool IsPlanApprovedForTask(string taskId, bool approvePlanFlag, string? inlineDecision)
    {
        if (approvePlanFlag)
            return true;

        if (!string.IsNullOrWhiteSpace(inlineDecision))
        {
            var (dec, _) = ParseCliApprovalDecision(inlineDecision);
            if (dec is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession)
                return true;
        }

        return Store.ListWorkApprovals(taskId).Any(static a =>
            a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase) &&
            a.Status == WorkApprovalStatus.Resolved &&
            a.Decision is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession);
    }

    internal bool IsPlanDeclinedForTask(string taskId, bool approvePlanFlag, string? inlineDecision)
    {
        if (approvePlanFlag)
            return false;

        if (!string.IsNullOrWhiteSpace(inlineDecision))
        {
            var (dec, _) = ParseCliApprovalDecision(inlineDecision);
            if (dec == CodexApprovalDecision.Decline)
                return true;
            if (dec is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession)
                return false;
        }

        var latestPlanApp = Store.ListWorkApprovals(taskId)
            .Select(static (a, idx) => (Approval: a, Index: idx))
            .Where(static x => x.Approval.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static x => x.Approval.CreatedUtc)
            .ThenByDescending(static x => x.Index)
            .Select(static x => x.Approval)
            .FirstOrDefault();

        return latestPlanApp is { Status: WorkApprovalStatus.Resolved, Decision: CodexApprovalDecision.Decline };
    }

    private void EnsureInlinePlanDenialRecordedIfNeeded(
        WorkspaceProject project,
        string taskId,
        string? stepId,
        string threadId,
        string? turnId,
        string rootAgentRunId,
        string? inlineDecision,
        Action<WorkLiveStreamUpdate>? onProgress)
    {
        bool alreadyHasDeclinedPlan = Store.ListWorkApprovals(taskId).Any(static a =>
            a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase) &&
            a.Status == WorkApprovalStatus.Resolved &&
            a.Decision == CodexApprovalDecision.Decline);
        if (alreadyHasDeclinedPlan)
            return;

        if (!string.IsNullOrWhiteSpace(inlineDecision) &&
            ParseCliApprovalDecision(inlineDecision).Decision == CodexApprovalDecision.Decline)
        {
            var deniedPlan = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), stepId, threadId, turnId, rootAgentRunId, onProgress);
            _ = ResolveApprovalWithGrant(project.Id, deniedPlan.Id, "deny");
        }
    }

    internal WorkApprovalRecord CreateOrGetPendingPlanApproval(
        WorkspaceProject project,
        WorkTask task,
        string? stepId,
        string threadId,
        string? turnId,
        string agentRunId,
        Action<WorkLiveStreamUpdate>? onProgress)
    {
        var existingPending = Store.ListWorkApprovals(task.Id)
            .FirstOrDefault(static a => a.Status == WorkApprovalStatus.Pending && a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase));
        if (existingPending is not null)
            return existingPending;

        var approval = Coordinator.CreatePendingApproval(
            projectId: project.Id,
            taskId: task.Id,
            stepId: stepId,
            request: new CodexApprovalRequest(
                RequestIdKey: $"plan:{task.Id}",
                Kind: CodexApprovalKind.FileChange,
                ThreadId: threadId,
                TurnId: turnId ?? "",
                ItemId: stepId ?? "",
                Command: null,
                WorkingDirectory: project.RootPath,
                Reason: $"Approve {task.Steps.Count}-step Work plan for '{task.Title}' before applying edits or running commands.",
                GrantRoot: "."),
            source: WorkApprovalSource.LocalWork);

        var act = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: $"act_app_{approval.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: agentRunId,
            SequenceOrder: 0,
            Kind: WorkActivityKind.Approval,
            Title: "Plan approval required",
            Summary: "Pending plan approval",
            BodyText: approval.Reason ?? "",
            TargetPath: ".",
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "pending",
            IsCollapsedByDefault: false,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: approval.Id,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, agentRunId, "approval", Activity: act));
        return approval;
    }

    internal MutationApprovalGateOutcome EvaluateMutationApprovalGate(
        WorkspaceProject project,
        WorkTask task,
        WorkStep step,
        WorkCapability capability,
        string targetRelPath,
        string operationId,
        WorkExecutionPolicy policy,
        bool approvePlan,
        string? inlineDecision,
        WorkStagedChange? stagedChange,
        WorkCommandRun? commandPreview,
        string threadId,
        string? turnId,
        string agentRunId,
        Action<WorkLiveStreamUpdate>? onProgress)
    {
        // 1. Check explicit grants first (honors narrower Deny grants AND previously resolved Once / ProjectScope Allow grants!)
        var check = Coordinator.FileTools.CheckGrant(
            projectId: project.Id,
            capability: capability,
            targetPath: targetRelPath,
            operationId: operationId,
            taskId: task.Id,
            stepId: step.Id);

        if (check.Grant?.Decision == WorkGrantDecision.Deny)
        {
            if (stagedChange is { Status: WorkStagedChangeStatus.Staged })
                _ = Coordinator.FileTools.DenyStagedChange(stagedChange.Id, "Denied by workspace grant.");
            if (commandPreview is { Status: WorkCommandStatus.Previewed or WorkCommandStatus.Interrupted })
                _ = Store.MarkCommandPreviewDenied(commandPreview.CommandRunId, "Denied by workspace grant.");

            throw new WorkspaceValidationException(
                "permission_denied",
                $"{WorkFormatters.FormatCapability(capability)} permission is explicitly denied for '{targetRelPath}'.");
        }

        if (check.Allowed && check.Grant is not null)
        {
            return new MutationApprovalGateOutcome(false, false, check.Grant.Id, null);
        }

        // 2. AutoWithinProjectScope or approved PlanFirst flow
        if (policy == WorkExecutionPolicy.AutoWithinProjectScope ||
            (policy == WorkExecutionPolicy.PlanFirst && IsPlanApprovedForTask(task.Id, approvePlan, inlineDecision)))
        {
            string grantId = EnsureMutationGrantForApprovedFlow(
                project.Id, capability, targetRelPath, operationId, task.Id, step.Id, policy);
            return new MutationApprovalGateOutcome(false, false, grantId, null);
        }

        // 3. AskBeforeEditsAndCommands (or unapproved PlanFirst fallback)
        string reqKey = capability == WorkCapability.Command
            ? $"command:{commandPreview?.CommandRunId ?? operationId}"
            : $"write:{stagedChange?.Id ?? operationId}";

        var existingPending = Store.ListWorkApprovals(task.Id)
            .FirstOrDefault(a => a.Status == WorkApprovalStatus.Pending && string.Equals(a.RequestIdKey, reqKey, StringComparison.Ordinal));

        var approval = existingPending ?? Coordinator.CreatePendingApproval(
            projectId: project.Id,
            taskId: task.Id,
            stepId: step.Id,
            request: new CodexApprovalRequest(
                RequestIdKey: reqKey,
                Kind: capability == WorkCapability.Command ? CodexApprovalKind.CommandExecution : CodexApprovalKind.FileChange,
                ThreadId: threadId,
                TurnId: turnId ?? "",
                ItemId: step.Id,
                Command: commandPreview?.CommandDisplay,
                WorkingDirectory: commandPreview?.WorkingDirectory ?? project.RootPath,
                Reason: capability == WorkCapability.Command
                    ? $"Approve running command '{commandPreview?.CommandDisplay}'."
                    : $"Approve writing changes to '{targetRelPath}'.",
                GrantRoot: targetRelPath),
            source: WorkApprovalSource.LocalWork);

        var act = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: $"act_app_{approval.Id}",
            ProjectId: project.Id,
            TaskId: task.Id,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: agentRunId,
            SequenceOrder: 0,
            Kind: WorkActivityKind.Approval,
            Title: capability == WorkCapability.Command ? $"Approve command" : $"Approve edit: {targetRelPath}",
            Summary: "Pending approval",
            BodyText: approval.Reason ?? "",
            TargetPath: targetRelPath,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: "pending",
            IsCollapsedByDefault: false,
            StagedChangeId: stagedChange?.Id,
            CommandRunId: commandPreview?.CommandRunId,
            ApprovalId: approval.Id,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, agentRunId, "approval", Activity: act));

        // If --inline-decision was supplied on work-prompt, resolve immediately in-line!
        if (!string.IsNullOrWhiteSpace(inlineDecision))
        {
            var (resolvedApp, _, grantId) = ResolveApprovalWithGrant(project.Id, approval.Id, inlineDecision);
            if (resolvedApp.Decision == CodexApprovalDecision.Decline)
                return new MutationApprovalGateOutcome(false, true, grantId, resolvedApp);

            return new MutationApprovalGateOutcome(false, false, grantId, resolvedApp);
        }

        Store.MarkStepAndTaskAwaitingApproval(
            task.Id,
            step.Id,
            approval.Reason ?? "Awaiting inline approval before executing mutation.");
        return new MutationApprovalGateOutcome(true, false, null, approval);
    }

    public void RegisterAgentCommandRun(string agentRunId, string commandRunId)
    {
        if (_activeRuns.TryGetValue(agentRunId, out var handle))
        {
            handle.CommandRunIds[commandRunId] = 1;
        }
    }

    private IWorkModelProvider ResolveModelProvider(ChatConnection connection)
    {
        if (_customProviderFactory is not null)
            return _customProviderFactory(connection);

        return (connection.Provider ?? "").Trim().ToLowerInvariant() switch
        {
            "openai" => new OpenAiChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "anthropic" => new AnthropicChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "gemini" => new GeminiChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "deepseek" or "grok" or "compatible" => new OpenAiCompatibleChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "claude-code" => throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                "Claude Code connections open as an external workspace handoff in Anthropic's official client."),
            _ => throw new ProviderException(
                ProviderErrorKind.RequestRejected,
                $"Unsupported Work model provider '{connection.Provider}'.")
        };
    }

    private ChatConnection ResolveConnection(WorkPromptRequest request)
    {
        if (request.Connection is not null)
        {
            return !string.IsNullOrWhiteSpace(request.Model)
                ? request.Connection with { Model = request.Model.Trim() }
                : request.Connection;
        }

        if (!string.IsNullOrWhiteSpace(request.ConnectionId))
        {
            string cid = request.ConnectionId.Trim();
            if (string.Equals(cid, "local", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(cid, "local-work", StringComparison.OrdinalIgnoreCase))
            {
                return new ChatConnection(
                    Id: "local-work",
                    DisplayName: "Local Scripted Work Agent",
                    Model: string.IsNullOrWhiteSpace(request.Model) ? "kittex-scripted-work-v1" : request.Model.Trim(),
                    Provider: "local");
            }

            if (ChatStore is null)
                throw new WorkspaceNotFoundException("connection_not_found", $"Connection '{cid}' was not found.");

            var saved = ChatStore.GetConnection(cid)
                ?? throw new WorkspaceNotFoundException("connection_not_found", $"Connection '{cid}' was not found.");
            return !string.IsNullOrWhiteSpace(request.Model)
                ? saved with { Model = request.Model.Trim() }
                : saved;
        }

        // On --resume without --connection-id, check prior root agent run on the task to preserve provider/connection!
        if (!string.IsNullOrWhiteSpace(request.TaskId) && ChatStore is not null)
        {
            var priorRoot = Store.ListWorkAgentRuns(request.ProjectId, request.TaskId)
                .LastOrDefault(static r => r.ParentAgentRunId is null);
            if (priorRoot is not null &&
                !string.IsNullOrWhiteSpace(priorRoot.ConnectionId) &&
                !string.Equals(priorRoot.Provider, "local", StringComparison.OrdinalIgnoreCase) &&
                ChatStore.GetConnection(priorRoot.ConnectionId) is { } restoredConn)
            {
                return !string.IsNullOrWhiteSpace(request.Model)
                    ? restoredConn with { Model = request.Model.Trim() }
                    : restoredConn;
            }
        }

        return new ChatConnection(
            Id: "local-work",
            DisplayName: "Local Scripted Work Agent",
            Model: string.IsNullOrWhiteSpace(request.Model) ? "kittex-scripted-work-v1" : request.Model.Trim(),
            Provider: "local");
    }

    private ChatConnection ResolveSubagentConnection(WorkSubagentRequest request, WorkAgentRunRecord? parentRun)
    {
        if (request.Connection is not null)
        {
            return !string.IsNullOrWhiteSpace(request.Model)
                ? request.Connection with { Model = request.Model.Trim() }
                : request.Connection;
        }

        if (!string.IsNullOrWhiteSpace(request.ConnectionId))
        {
            string cid = request.ConnectionId.Trim();
            if (!string.Equals(cid, "local", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(cid, "local-work", StringComparison.OrdinalIgnoreCase) &&
                ChatStore?.GetConnection(cid) is { } saved)
            {
                return !string.IsNullOrWhiteSpace(request.Model)
                    ? saved with { Model = request.Model.Trim() }
                    : saved;
            }
        }

        if (parentRun is not null &&
            !string.Equals(parentRun.Provider, "local", StringComparison.OrdinalIgnoreCase) &&
            ChatStore?.GetConnection(parentRun.ConnectionId) is { } parentConn)
        {
            return !string.IsNullOrWhiteSpace(request.Model)
                ? parentConn with { Model = request.Model.Trim() }
                : parentConn;
        }

        string provider = parentRun?.Provider is { Length: > 0 } p ? p : "local";
        string connId = parentRun?.ConnectionId is { Length: > 0 } pc ? pc : "local-work";
        string model = !string.IsNullOrWhiteSpace(request.Model)
            ? request.Model.Trim()
            : (parentRun?.Model is { Length: > 0 } pm ? pm : "kittex-scripted-subagent-v1");
        return new ChatConnection(connId, "Subagent Connection", model, provider);
    }

    private string ResolveOrCreateThread(string projectId, string? requestedThreadId, string? taskId)
    {
        bool isGeneral = WorkspaceStore.IsGeneralWorkProject(projectId);
        string? bindProjectId = isGeneral ? null : projectId;

        if (!string.IsNullOrWhiteSpace(requestedThreadId))
        {
            string tid = requestedThreadId.Trim();
            var existingBinding = Store.GetThreadBinding(tid);
            if (existingBinding is null)
            {
                if (ChatStore is not null && !ChatStore.ListThreads().Any(t => string.Equals(t.Id, tid, StringComparison.Ordinal)))
                {
                    throw new WorkspaceNotFoundException("thread_not_found", $"Thread '{tid}' was not found.");
                }

                _ = Store.BindThread(tid, bindProjectId, isPrivate: false);
            }
            else if (!isGeneral &&
                     existingBinding.ProjectId is not null &&
                     !string.Equals(existingBinding.ProjectId, projectId, StringComparison.Ordinal))
            {
                throw new WorkspaceValidationException("invalid_argument", $"Thread '{tid}' belongs to a different project.");
            }
            else if (!isGeneral && existingBinding.ProjectId is null)
            {
                _ = Store.BindThread(tid, projectId, existingBinding.IsPrivate, existingBinding.Draft, existingBinding.Title);
            }

            return tid;
        }

        if (!string.IsNullOrWhiteSpace(taskId) && Store.GetWorkTask(taskId) is { ThreadId: { Length: > 0 } taskThreadId })
        {
            return taskThreadId;
        }

        if (!isGeneral)
        {
            var existingThreads = Store.ListProjectThreadIds(projectId);
            if (existingThreads.Count > 0)
            {
                string candidate = existingThreads[0];
                if (ChatStore is null || ChatStore.ListThreads().Any(t => string.Equals(t.Id, candidate, StringComparison.Ordinal)))
                    return candidate;
            }
        }

        string createdThreadId = ChatStore is not null
            ? ChatStore.CreateThread().Id
            : $"thread_{Guid.NewGuid():N}";
        _ = Store.BindThread(createdThreadId, bindProjectId, isPrivate: false);
        return createdThreadId;
    }

    private ChatTurn BeginOrResumeChatTurn(
        string threadId,
        string? rawPrompt,
        string effectivePrompt,
        ChatConnection connection,
        bool isResume)
    {
        var turns = ChatStore!.GetTurns(threadId);
        foreach (var dangling in turns.Where(static t => t.Status == "streaming"))
        {
            TryFinishChatReply(dangling.Id, dangling.Text, "interrupted", dangling.Usage);
        }

        if (!string.IsNullOrWhiteSpace(rawPrompt))
        {
            return ChatStore.BeginReply(threadId, rawPrompt, connection);
        }

        if (isResume && ChatStore.GetTurns(threadId).Any(static t => t.Role == "user"))
        {
            return ChatStore.BeginRegeneration(threadId, connection);
        }

        return ChatStore.BeginReply(threadId, effectivePrompt, connection);
    }

    private void TryFinishChatReply(string turnId, string text, string status, TokenUsage? usage)
    {
        try
        {
            ChatStore?.UpdateReply(turnId, text ?? "", status, usage);
        }
        catch
        {
        }
    }

    private List<WorkConversationMessage> BuildInitialModelMessages(
        ChatConnection connection,
        string threadId,
        string effectivePrompt,
        bool isResume,
        List<string> resumedOutputs,
        IReadOnlyList<ChatAttachment>? turnAttachments = null)
    {
        var capabilities = ChatContextInspector.GetCapabilities(connection);
        var compatibleTurnAttachments = turnAttachments is { Count: > 0 }
            ? turnAttachments
                .Where(att => ChatContextInspector.CheckAttachmentCompatibility(connection, capabilities, att) is null)
                .ToArray()
            : [];

        var list = new List<WorkConversationMessage>();
        if (ChatStore is not null)
        {
            var history = ChatStore.GetPromptHistory(threadId);
            var preparedHistory = ChatContextInspector.PrepareHistory(connection, history);
            foreach (var turn in preparedHistory)
            {
                list.Add(new WorkConversationMessage(turn.Role, turn.Text ?? "", Attachments: turn.Attachments));
            }
        }

        if (list.Count == 0)
        {
            AttachmentList inlineAtts = compatibleTurnAttachments.Length > 0
                ? new AttachmentList(compatibleTurnAttachments)
                : default;
            list.Add(new WorkConversationMessage("user", effectivePrompt, Attachments: inlineAtts));
        }
        else if (compatibleTurnAttachments.Length > 0 && list[^1].Role == "user" && list[^1].Attachments.Count == 0)
        {
            list[^1] = list[^1] with { Attachments = new AttachmentList(compatibleTurnAttachments) };
        }

        if (isResume && resumedOutputs.Count > 0)
        {
            list.Add(new WorkConversationMessage(
                "user",
                $"Approved actions have been executed:\n{string.Join("\n", resumedOutputs)}\nContinue and summarize the result."));
        }

        return list;
    }

    private string ExtractPriorTaskPrompt(string projectId, WorkTask task, string threadId)
    {
        var promptAct = Store.ListWorkActivityItems(projectId, task.Id)
            .LastOrDefault(static a => a.Kind == WorkActivityKind.UserPrompt);
        if (promptAct is not null && !string.IsNullOrWhiteSpace(promptAct.BodyText))
            return promptAct.BodyText;

        if (ChatStore is not null)
        {
            var lastUserTurn = ChatStore.GetTurns(threadId).LastOrDefault(static t => t.Role == "user");
            if (lastUserTurn is not null && !string.IsNullOrWhiteSpace(lastUserTurn.Text))
                return lastUserTurn.Text;
        }

        return task.Title;
    }

    private WorkPromptRunResult BuildPromptRunResult(
        string projectId,
        string threadId,
        string taskId,
        WorkExecutionPolicy policy,
        string rootAgentRunId,
        string? turnId,
        string assistantText,
        TokenUsage? usage)
    {
        var task = Store.RequireWorkTask(taskId);
        var activities = Store.ListWorkActivityItems(projectId, taskId)
            .Where(static a => !IsZeroStatBinaryArtifactEdit(a))
            .ToList();
        var subagents = Store.ListWorkAgentRuns(projectId, taskId)
            .Where(static r => r.ParentAgentRunId is not null)
            .ToList();
        var changes = !string.IsNullOrWhiteSpace(Store.RequireProject(projectId).RootPath)
            ? Coordinator.FileTools.GetProjectChangesSummary(projectId, taskId)
            : new WorkChangesSummary(projectId, WorkDiffPresentationKind.Coding, 0, 0, 0, []);
        var pendingApprovals = Store.ListWorkApprovals(taskId)
            .Where(static a => a.Status == WorkApprovalStatus.Pending)
            .ToList();
        var artifactCards = Store.ListConversationArtifactCards(projectId: projectId, taskId: taskId);

        return new WorkPromptRunResult(
            ProjectId: projectId,
            ThreadId: threadId,
            TaskId: taskId,
            TaskStatus: task.Status,
            Policy: policy,
            RootAgentRunId: rootAgentRunId,
            TurnId: turnId,
            AssistantText: assistantText,
            Task: task,
            Activities: activities,
            Subagents: subagents,
            ChangesSummary: changes,
            PendingApprovals: pendingApprovals,
            Usage: usage,
            ArtifactCards: artifactCards);
    }

    internal static WorkStepKind ParseModelPlanStepKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return WorkStepKind.Note;

        return WorkspaceFormatters.NormalizeToken(kind) switch
        {
            "read" or "list" or "inspect" or "explore" or "research" or "browse" or "fetch" => WorkStepKind.Read,
            "search" or "find" or "query" or "grep" => WorkStepKind.Search,
            "write" or "edit" or "stage" or "create" or "modify" or "update" or "patch" or "delete" => WorkStepKind.Write,
            "command" or "exec" or "execute" or "run" or "shell" or "powershell" or "test" or "build" or "verify" => WorkStepKind.Command,
            _ => WorkStepKind.Note
        };
    }

    private static IReadOnlyList<ChatToolDefinition> BuildWorkToolDefinitions(bool hasWorkspaceRoot = true) =>
        hasWorkspaceRoot
            ? [
                new("update_plan", "Create or update structured Work task steps.",
                    """{"type":"object","properties":{"steps":{"type":"array","items":{"type":"object","properties":{"title":{"type":"string"},"kind":{"type":"string","enum":["read","search","write","command","note"]},"targetPath":{"type":"string"},"status":{"type":"string"}},"required":["title"]}}},"required":["steps"]}"""),
                new("read_file", "Read a UTF-8 file inside the scoped project workspace.",
                    """{"type":"object","properties":{"path":{"type":"string"},"maxBytes":{"type":"integer"}},"required":["path"]}"""),
                new("list_directory", "List entries inside a scoped workspace directory.",
                    """{"type":"object","properties":{"path":{"type":"string"}}}"""),
                new("search_project", "Search workspace files for text or symbols.",
                    """{"type":"object","properties":{"query":{"type":"string"},"pathPrefix":{"type":"string"},"limit":{"type":"integer"}},"required":["query"]}"""),
                new("edit_file", "Stage and apply UTF-8 content to a file inside the scoped workspace.",
                    """{"type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"]}"""),
                new("run_command", "Run a bounded verification command inside the workspace.",
                    """{"type":"object","properties":{"executable":{"type":"string"},"arguments":{"type":"array","items":{"type":"string"}},"workingDirectory":{"type":"string"},"expectedEffects":{"type":"string"},"timeoutMs":{"type":"integer"}},"required":["executable"]}"""),
                new("delegate_subagent", "Delegate a focused sub-objective to a child subagent.",
                    """{"type":"object","properties":{"roleName":{"type":"string"},"objective":{"type":"string"},"model":{"type":"string"}},"required":["objective"]}"""),
                new("compare_revisions", "Compare two recorded file revisions or baseline/disk.",
                    """{"type":"object","properties":{"path":{"type":"string"},"left":{"type":"string"},"right":{"type":"string"},"layout":{"type":"string"},"presentation":{"type":"string"}},"required":["path"]}"""),
                .. ArtifactToolSchemas.All
            ]
            : [
                new("update_plan", "Create or update structured Work task steps.",
                    """{"type":"object","properties":{"steps":{"type":"array","items":{"type":"object","properties":{"title":{"type":"string"},"kind":{"type":"string","enum":["read","search","write","command","note"]},"targetPath":{"type":"string"},"status":{"type":"string"}},"required":["title"]}}},"required":["steps"]}"""),
                new("delegate_subagent", "Delegate a focused sub-objective to a child subagent.",
                    """{"type":"object","properties":{"roleName":{"type":"string"},"objective":{"type":"string"},"model":{"type":"string"}},"required":["objective"]}"""),
                .. ArtifactToolSchemas.All
            ];

    private static string BuildArtifactStepTitle(string toolName, JsonElement root, string? scopedRelPath)
    {
        string? title = GetJsonString(root, "title");
        string? artId = GetJsonString(root, "artifactId");
        string? fmt = GetJsonString(root, "format");
        string target = scopedRelPath ?? title ?? artId ?? fmt ?? "artifact";
        return toolName switch
        {
            "artifact_read" => $"Read artifact {target}",
            "artifact_create" => $"Create {fmt ?? "document"} artifact: {title ?? "Untitled"}",
            "artifact_revise" => $"Revise artifact {target}",
            "artifact_compare" => $"Compare revisions of {target}",
            "artifact_annotate" => $"Annotate {target}",
            "artifact_export" => $"Export artifact to {scopedRelPath ?? GetJsonString(root, "outputPath") ?? "file"}",
            _ => $"Run {toolName}"
        };
    }

    private static bool TryParsePendingArtifactStepPayload(
        string rawJson,
        out string? toolName,
        out string? argumentsJson)
    {
        toolName = null;
        argumentsJson = null;
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            toolName = GetJsonString(doc.RootElement, "artifactTool");
            argumentsJson = GetJsonString(doc.RootElement, "argumentsJson");
            return !string.IsNullOrWhiteSpace(toolName);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private int CountAncestorDepth(string projectId, WorkAgentRunRecord parent)
    {
        var map = Store.ListWorkAgentRuns(projectId).ToDictionary(static r => r.Id, StringComparer.Ordinal);
        int depth = 1;
        string? cur = parent.ParentAgentRunId;
        while (!string.IsNullOrWhiteSpace(cur) && map.TryGetValue(cur, out var anc) && depth <= MaxSubagentDepth + 1)
        {
            depth++;
            cur = anc.ParentAgentRunId;
        }

        return depth;
    }

    private static void ValidateSubagentObjectiveScopeTokens(string rootPath, string objective)
    {
        foreach (string raw in objective.Split([' ', '\t', '\r', '\n', '"', '\'', '`', '(', ')', '[', ']', '{', '}', ';', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            string tok = raw.Trim();
            while (tok.Length > 2 && tok[^1] is '.' or '?' or '!' && !tok.EndsWith("..", StringComparison.Ordinal))
                tok = tok[..^1];
            if (tok.StartsWith('@') || tok.Contains("://", StringComparison.Ordinal))
                continue;
            if (tok.StartsWith("../", StringComparison.Ordinal) ||
                tok.StartsWith("..\\", StringComparison.Ordinal) ||
                tok.Contains("/../", StringComparison.Ordinal) ||
                tok.Contains("\\..\\", StringComparison.Ordinal) ||
                tok.Contains(ScopedFileExplorer.TrashDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                _ = WorkFileTools.ResolveWorkScopedPath(rootPath, tok, allowRootItself: false);
            }
        }
    }

    private static int CountTreeFiles(IReadOnlyList<WorkProjectTreeNode> nodes)
    {
        int total = 0;
        foreach (var n in nodes)
        {
            if (n.IsDirectory)
                total += CountTreeFiles(n.Children);
            else
                total++;
        }

        return total;
    }

    private static string ClassifyExceptionErrorCode(Exception ex) => ex switch
    {
        WorkspaceException wsEx => wsEx.ErrorCode,
        ProviderServiceException pEx => pEx.Kind switch
        {
            ProviderErrorKind.QuotaExhausted => "quota_exhausted",
            ProviderErrorKind.InvalidKey => "authentication_failed",
            ProviderErrorKind.OriginMismatch => "origin_mismatch",
            ProviderErrorKind.SessionInactive => "session_inactive",
            ProviderErrorKind.UnsupportedContent => "unsupported_content",
            ProviderErrorKind.ContextTooLarge => "context_too_large",
            ProviderErrorKind.Unavailable => "provider_unavailable",
            _ => "request_rejected"
        },
        OpenAiChatException oEx => oEx.Category switch
        {
            OpenAiChatError.QuotaExhausted => "quota_exhausted",
            OpenAiChatError.Unauthorized => "authentication_failed",
            OpenAiChatError.UnsupportedContent => "unsupported_content",
            OpenAiChatError.ModelNotFound => "model_not_found",
            OpenAiChatError.Unavailable or OpenAiChatError.Transport => "provider_unavailable",
            _ => "request_rejected"
        },
        _ => "agent_execution_failed"
    };

    private static string BuildTaskTitleFromPrompt(string prompt)
    {
        string single = (prompt ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        if (single.Length == 0)
            return "Work task";
        return single.Length <= 72 ? single : single[..69].TrimEnd() + "...";
    }

    private static string? GetJsonString(JsonElement obj, string name)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String)
            return p.GetString();
        return null;
    }

    private static int? GetJsonInt(JsonElement obj, string name)
    {
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v))
            return v;
        return null;
    }

    private static string TruncateLine(string text, int maxLen)
    {
        string single = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= maxLen ? single : single[..(maxLen - 3)] + "...";
    }

    private static void AppendLine(StringBuilder sb, string line)
    {
        if (sb.Length > 0)
            sb.AppendLine();
        sb.Append(line);
    }

    private static int EstimateTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 8 : Math.Max(4, (Encoding.UTF8.GetByteCount(text) + 3) / 4);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _taskCancellationSubscription.Dispose();

        foreach (var (_, handle) in _activeRuns)
        {
            handle.StopRequested = true;
            try { handle.Cts.Cancel(); } catch { }
        }

        foreach (var (appId, _) in _liveApprovalWaiters)
        {
            if (_liveApprovalWaiters.TryRemove(appId, out var removed))
            {
                removed.Tcs.TrySetCanceled();
            }
        }

        var bg = _backgroundTasks.Values.ToArray();
        if (bg.Length > 0)
        {
            try
            {
                await Task.WhenAll(bg).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (_ownsAutomationRuntime)
            await AutomationRuntime.DisposeAsync().ConfigureAwait(false);
        if (_ownsCoordinator)
            await Coordinator.DisposeAsync().ConfigureAwait(false);
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    // ==================== M8 Approval Resolution & Step Execution Helpers ====================

    private static bool IsM8ApprovalRequestKey(string? reqKey) =>
        !string.IsNullOrWhiteSpace(reqKey) &&
        (reqKey.StartsWith("browser_handoff:", StringComparison.OrdinalIgnoreCase) ||
         reqKey.StartsWith("browser_submit:", StringComparison.OrdinalIgnoreCase) ||
         reqKey.StartsWith("computer_use:", StringComparison.OrdinalIgnoreCase) ||
         reqKey.StartsWith("host_file:", StringComparison.OrdinalIgnoreCase) ||
         reqKey.StartsWith("host_destructive:", StringComparison.OrdinalIgnoreCase) ||
         reqKey.StartsWith("powershell:", StringComparison.OrdinalIgnoreCase));

    private string? ResolveM8ApprovalGrant(
        WorkspaceProject project,
        WorkApprovalRecord existing,
        string reqKey,
        CodexApprovalDecision codexDecision,
        string normalizedDecision)
    {
        var linkedStep = !string.IsNullOrWhiteSpace(existing.StepId) ? Store.GetWorkStep(existing.StepId) : null;
        string virtualProjectRoot = Store.GetConnectorProjectGrantRoot(project.Id);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (reqKey.StartsWith("browser_handoff:", StringComparison.OrdinalIgnoreCase))
        {
            string sessionId = reqKey["browser_handoff:".Length..].Trim();
            string opId = linkedStep?.OperationId ?? existing.OperationId ?? $"browser_handoff_{existing.Id}";

            if (codexDecision == CodexApprovalDecision.Decline)
            {
                string denyGrantId = Store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Command,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Deny,
                    virtualScopePath: virtualProjectRoot,
                    operationId: opId,
                    taskId: existing.TaskId,
                    stepId: linkedStep?.Id ?? existing.StepId,
                    reason: "Denied browser user handoff").Id;

                if (!string.IsNullOrWhiteSpace(sessionId) && Store.GetBrowserSession(sessionId) is { } bs)
                {
                    _ = Store.UpsertBrowserSession(bs with
                    {
                        Status = bs.Status == BrowserSessionStatus.Disconnected
                            ? BrowserSessionStatus.Disconnected
                            : BrowserSessionStatus.Connected,
                        TakeoverReason = null,
                        PendingApprovalId = null,
                        LastErrorCode = "permission_denied",
                        LastErrorMessage = "Browser user handoff was denied.",
                        UpdatedUtc = now
                    });
                }

                if (linkedStep is not null &&
                    linkedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                {
                    _ = Store.TransitionConnectorWorkStep(
                        stepId: linkedStep.Id,
                        status: WorkStepStatus.Denied,
                        outcomeSummary: "Denied sensitive browser handoff by user decision.",
                        errorCode: "permission_denied",
                        incrementExecutionCount: false,
                        historyEventKind: "browser_handoff_denied",
                        approvalOrGrantId: denyGrantId);
                }

                return denyGrantId;
            }

            bool isHandoffTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
            return Store.RecordConnectorWorkGrant(
                projectId: project.Id,
                capability: WorkCapability.Command,
                scopeKind: isHandoffTaskScope
                    ? WorkGrantScopeKind.Task
                    : (codexDecision == CodexApprovalDecision.AcceptForSession
                        ? WorkGrantScopeKind.ProjectScope
                        : WorkGrantScopeKind.Once),
                decision: WorkGrantDecision.Allow,
                virtualScopePath: virtualProjectRoot,
                operationId: codexDecision == CodexApprovalDecision.AcceptForSession ? null : opId,
                taskId: existing.TaskId,
                stepId: linkedStep?.Id ?? existing.StepId,
                reason: $"Approved browser handoff ({normalizedDecision})").Id;
        }

        if (reqKey.StartsWith("browser_submit:", StringComparison.OrdinalIgnoreCase))
        {
            string rest = reqKey["browser_submit:".Length..];
            int colonIdx = rest.IndexOf(':');
            string sessionId = (colonIdx >= 0 ? rest[..colonIdx] : rest).Trim();
            string opId = linkedStep?.OperationId ?? existing.OperationId ?? $"browser_submit_{existing.Id}";

            if (codexDecision == CodexApprovalDecision.Decline)
            {
                string denyGrantId = Store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Command,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Deny,
                    virtualScopePath: virtualProjectRoot,
                    operationId: opId,
                    taskId: existing.TaskId,
                    stepId: linkedStep?.Id ?? existing.StepId,
                    reason: "Denied consequential browser submission").Id;

                if (!string.IsNullOrWhiteSpace(sessionId) && Store.GetBrowserSession(sessionId) is not null)
                {
                    _ = AutomationRuntime.BrowserSessions
                        .DenySubmissionAsync(sessionId, "Denied by user approval decision.")
                        .GetAwaiter()
                        .GetResult();
                }

                if (linkedStep is not null &&
                    linkedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                {
                    _ = Store.TransitionConnectorWorkStep(
                        stepId: linkedStep.Id,
                        status: WorkStepStatus.Denied,
                        outcomeSummary: "Denied consequential browser submission.",
                        errorCode: "permission_denied",
                        incrementExecutionCount: false,
                        historyEventKind: "browser_submit_denied",
                        approvalOrGrantId: denyGrantId);
                }

                return denyGrantId;
            }

            return Store.RecordConnectorWorkGrant(
                projectId: project.Id,
                capability: WorkCapability.Command,
                scopeKind: WorkGrantScopeKind.Once,
                decision: WorkGrantDecision.Allow,
                virtualScopePath: virtualProjectRoot,
                operationId: opId,
                taskId: existing.TaskId,
                stepId: linkedStep?.Id ?? existing.StepId,
                reason: $"Approved consequential browser submission ({normalizedDecision})").Id;
        }

        if (reqKey.StartsWith("computer_use:", StringComparison.OrdinalIgnoreCase))
        {
            string traceId = reqKey["computer_use:".Length..].Trim();
            var trace = !string.IsNullOrWhiteSpace(traceId) ? AutomationRuntime.ComputerUse.GetTrace(traceId) : null;

            if (codexDecision == CodexApprovalDecision.Decline)
            {
                string? denyGrantId = null;
                if (trace is not null)
                {
                    denyGrantId = AutomationRuntime.ComputerUse.RecordDecisionGrantForTrace(
                        trace.Id,
                        ComputerUseGrantScopeKind.Once,
                        ComputerUseGrantDecision.Deny,
                        "Denied Computer Use / UIA permission prompt.").Id;
                }
                else
                {
                    denyGrantId = Store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                        Id: $"cug_{Guid.NewGuid():N}",
                        ProjectId: project.Id,
                        ThreadId: null,
                        TaskId: existing.TaskId,
                        ScopeKind: ComputerUseGrantScopeKind.Once,
                        Decision: ComputerUseGrantDecision.Deny,
                        ProcessName: "",
                        ExecutablePath: "",
                        WindowTitlePattern: "",
                        HwndHex: "",
                        OperationId: linkedStep?.OperationId ?? existing.OperationId,
                        Consumed: false,
                        Revoked: false,
                        Reason: "Denied Computer Use / UIA permission prompt.",
                        CreatedUtc: now,
                        UpdatedUtc: now)).Id;
                }

                if (linkedStep is not null &&
                    linkedStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                {
                    _ = Store.TransitionConnectorWorkStep(
                        stepId: linkedStep.Id,
                        status: WorkStepStatus.Denied,
                        outcomeSummary: "Denied Computer Use / UIA permission by user decision.",
                        errorCode: "permission_denied",
                        incrementExecutionCount: false,
                        historyEventKind: "computer_use_denied",
                        approvalOrGrantId: denyGrantId);
                }

                return denyGrantId;
            }

            ComputerUseGrantScopeKind cuScope = normalizedDecision switch
            {
                "allow_task" when !string.IsNullOrWhiteSpace(existing.TaskId) => ComputerUseGrantScopeKind.Task,
                "allow_window" => ComputerUseGrantScopeKind.AppWindow,
                "allow_app" or "allow_project" => ComputerUseGrantScopeKind.ProcessExecutable,
                "allow_full_desktop" => ComputerUseGrantScopeKind.FullDesktop,
                _ => ComputerUseGrantScopeKind.Once
            };

            if (trace is not null)
            {
                if (cuScope is ComputerUseGrantScopeKind.ProcessExecutable or ComputerUseGrantScopeKind.AppWindow &&
                    string.IsNullOrWhiteSpace(trace.TargetHwndHex) &&
                    string.IsNullOrWhiteSpace(trace.TargetProcessName))
                {
                    cuScope = ComputerUseGrantScopeKind.FullDesktop;
                }

                return AutomationRuntime.ComputerUse.RecordDecisionGrantForTrace(
                    trace.Id,
                    cuScope,
                    ComputerUseGrantDecision.Allow,
                    $"Approved Computer Use ({normalizedDecision})").Id;
            }

            return Store.RecordComputerUseGrant(new ComputerUseGrantRecord(
                Id: $"cug_{Guid.NewGuid():N}",
                ProjectId: project.Id,
                ThreadId: null,
                TaskId: existing.TaskId,
                ScopeKind: cuScope switch
                {
                    ComputerUseGrantScopeKind.Once => ComputerUseGrantScopeKind.Once,
                    ComputerUseGrantScopeKind.Task => ComputerUseGrantScopeKind.Task,
                    _ => ComputerUseGrantScopeKind.FullDesktop
                },
                Decision: ComputerUseGrantDecision.Allow,
                ProcessName: "",
                ExecutablePath: existing.GrantRoot ?? "",
                WindowTitlePattern: "",
                HwndHex: "",
                OperationId: cuScope == ComputerUseGrantScopeKind.Once ? (linkedStep?.OperationId ?? existing.OperationId) : null,
                Consumed: false,
                Revoked: false,
                Reason: $"Approved Computer Use ({normalizedDecision})",
                CreatedUtc: now,
                UpdatedUtc: now)).Id;
        }

        bool isPsKey = reqKey.StartsWith("powershell:", StringComparison.OrdinalIgnoreCase);
        bool isHostFileKey = reqKey.StartsWith("host_file:", StringComparison.OrdinalIgnoreCase);
        bool isDestructiveKey = reqKey.StartsWith("host_destructive:", StringComparison.OrdinalIgnoreCase);

        if (isPsKey || isHostFileKey || isDestructiveKey)
        {
            string journalId = (isPsKey
                ? reqKey["powershell:".Length..]
                : isDestructiveKey
                    ? reqKey["host_destructive:".Length..]
                    : reqKey["host_file:".Length..]).Trim();
            var journal = !string.IsNullOrWhiteSpace(journalId) ? Store.GetHostActionJournal(journalId) : null;
            bool isPowerShellJournal = isPsKey ||
                                       (isDestructiveKey && string.Equals(journal?.Category, "powershell", StringComparison.OrdinalIgnoreCase));

            if (isPowerShellJournal)
            {
                string? effStepId = journal?.StepId ?? existing.StepId;
                var psStep = !string.IsNullOrWhiteSpace(effStepId) ? Store.GetWorkStep(effStepId) : linkedStep;
                string targetDir = !string.IsNullOrWhiteSpace(journal?.WorkingDirectory)
                    ? journal!.WorkingDirectory
                    : (!string.IsNullOrWhiteSpace(existing.GrantRoot) ? existing.GrantRoot! : "*");
                string opId = journal?.OperationId ?? psStep?.OperationId ?? existing.OperationId ?? $"ps_op_{existing.Id}";

                if (codexDecision == CodexApprovalDecision.Decline)
                {
                    string denyGrantId = Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                        Id: $"hag_{Guid.NewGuid():N}",
                        ProjectId: project.Id,
                        ThreadId: journal?.ThreadId,
                        TaskId: existing.TaskId,
                        ScopeKind: HostGrantScopeKind.Once,
                        Capability: HostCapability.PowerShell,
                        Decision: WorkGrantDecision.Deny,
                        ResolvedHostPath: targetDir,
                        OperationId: opId,
                        DestructiveConfirmed: false,
                        Consumed: false,
                        Revoked: false,
                        Reason: "Denied PowerShell execution by user decision.",
                        CreatedUtc: now,
                        UpdatedUtc: now)).Id;

                    if (journal is not null)
                    {
                        _ = AutomationRuntime.PowerShellRunner.DenyPendingJournal(journal.Id, "Denied by user approval decision.");
                    }

                    if (psStep is not null &&
                        psStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                    {
                        _ = Store.TransitionConnectorWorkStep(
                            stepId: psStep.Id,
                            status: WorkStepStatus.Denied,
                            outcomeSummary: "Denied PowerShell execution by user decision.",
                            errorCode: "permission_denied",
                            incrementExecutionCount: false,
                            historyEventKind: "powershell_denied",
                            approvalOrGrantId: denyGrantId);
                    }

                    return denyGrantId;
                }

                // Stage-1 folder approvals (isDestructiveKey == false) NEVER confirm destructive execution unless explicit confirm_destructive was passed.
                bool confirmPsOp = isDestructiveKey || normalizedDecision == "confirm_destructive";
                bool isPsTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
                if (isPsTaskScope || normalizedDecision is "allow_directory" or "allow_project")
                {
                    string grantDir = targetDir == "*"
                        ? (!string.IsNullOrWhiteSpace(project.RootPath)
                            ? project.RootPath
                            : (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\"))
                        : targetDir;
                    var psScopeKind = isPsTaskScope ? HostGrantScopeKind.Task : HostGrantScopeKind.Directory;
                    var dirGrant = Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                        Id: $"hag_{Guid.NewGuid():N}",
                        ProjectId: project.Id,
                        ThreadId: journal?.ThreadId,
                        TaskId: existing.TaskId,
                        ScopeKind: psScopeKind,
                        Capability: HostCapability.PowerShell,
                        Decision: WorkGrantDecision.Allow,
                        ResolvedHostPath: grantDir,
                        OperationId: null,
                        DestructiveConfirmed: false,
                        Consumed: false,
                        Revoked: false,
                        Reason: isPsTaskScope
                            ? $"Approved PowerShell execution in '{grantDir}' for task."
                            : $"Approved PowerShell execution in folder '{grantDir}'.",
                        CreatedUtc: now,
                        UpdatedUtc: now));

                    if (confirmPsOp)
                    {
                        return Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                            Id: $"hag_{Guid.NewGuid():N}",
                            ProjectId: project.Id,
                            ThreadId: journal?.ThreadId,
                            TaskId: existing.TaskId,
                            ScopeKind: HostGrantScopeKind.Once,
                            Capability: HostCapability.PowerShell,
                            Decision: WorkGrantDecision.Allow,
                            ResolvedHostPath: targetDir,
                            OperationId: opId,
                            DestructiveConfirmed: true,
                            Consumed: false,
                            Revoked: false,
                            Reason: "Confirmed destructive PowerShell command once.",
                            CreatedUtc: now,
                            UpdatedUtc: now)).Id;
                    }

                    return dirGrant.Id;
                }

                return Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: $"hag_{Guid.NewGuid():N}",
                    ProjectId: project.Id,
                    ThreadId: journal?.ThreadId,
                    TaskId: existing.TaskId,
                    ScopeKind: HostGrantScopeKind.Once,
                    Capability: HostCapability.PowerShell,
                    Decision: WorkGrantDecision.Allow,
                    ResolvedHostPath: targetDir,
                    OperationId: opId,
                    DestructiveConfirmed: confirmPsOp,
                    Consumed: false,
                    Revoked: false,
                    Reason: $"Approved PowerShell execution ({normalizedDecision}).",
                    CreatedUtc: now,
                    UpdatedUtc: now)).Id;
            }

            string? hostEffStepId = journal?.StepId ?? existing.StepId;
            var hostStep = !string.IsNullOrWhiteSpace(hostEffStepId) ? Store.GetWorkStep(hostEffStepId) : linkedStep;
            HostCapability cap = M8AutomationRuntime.MapHostFileCapability(journal?.ActionKind);
            string targetPath = !string.IsNullOrWhiteSpace(journal?.TargetPath)
                ? journal!.TargetPath
                : (!string.IsNullOrWhiteSpace(existing.GrantRoot) ? existing.GrantRoot! : "*");
            string hostOpId = journal?.OperationId ?? hostStep?.OperationId ?? existing.OperationId ?? $"host_op_{existing.Id}";

            if (codexDecision == CodexApprovalDecision.Decline)
            {
                string denyGrantId = Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: $"hag_{Guid.NewGuid():N}",
                    ProjectId: project.Id,
                    ThreadId: journal?.ThreadId,
                    TaskId: existing.TaskId,
                    ScopeKind: HostGrantScopeKind.Once,
                    Capability: cap,
                    Decision: WorkGrantDecision.Deny,
                    ResolvedHostPath: targetPath,
                    OperationId: hostOpId,
                    DestructiveConfirmed: false,
                    Consumed: false,
                    Revoked: false,
                    Reason: "Denied host file action by user decision.",
                    CreatedUtc: now,
                    UpdatedUtc: now)).Id;

                if (journal is not null)
                {
                    _ = AutomationRuntime.HostFiles.DenyPendingJournal(journal.Id, "Denied by user approval decision.");
                }

                if (hostStep is not null &&
                    hostStep.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                {
                    _ = Store.TransitionConnectorWorkStep(
                        stepId: hostStep.Id,
                        status: WorkStepStatus.Denied,
                        outcomeSummary: "Denied host file action by user decision.",
                        errorCode: "permission_denied",
                        incrementExecutionCount: false,
                        historyEventKind: "host_file_denied",
                        approvalOrGrantId: denyGrantId);
                }

                return denyGrantId;
            }

            // Stage-1 folder approvals (isDestructiveKey == false) NEVER confirm destructive execution unless explicit confirm_destructive was passed.
            bool confirmForThisOp = isDestructiveKey || normalizedDecision == "confirm_destructive";

            bool isHostTaskScope = normalizedDecision == "allow_task" && !string.IsNullOrWhiteSpace(existing.TaskId);
            if (isHostTaskScope || normalizedDecision is "allow_directory" or "allow_project")
            {
                string dirRoot = !string.IsNullOrWhiteSpace(existing.GrantRoot)
                    ? existing.GrantRoot!
                    : (Path.GetDirectoryName(targetPath) ?? targetPath);
                if (dirRoot == "*")
                {
                    dirRoot = !string.IsNullOrWhiteSpace(project.RootPath)
                        ? project.RootPath
                        : (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
                }

                var hostScopeKind = isHostTaskScope ? HostGrantScopeKind.Task : HostGrantScopeKind.Directory;
                var dirGrant = Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: $"hag_{Guid.NewGuid():N}",
                    ProjectId: project.Id,
                    ThreadId: journal?.ThreadId,
                    TaskId: existing.TaskId,
                    ScopeKind: hostScopeKind,
                    Capability: cap,
                    Decision: WorkGrantDecision.Allow,
                    ResolvedHostPath: dirRoot,
                    OperationId: null,
                    DestructiveConfirmed: false, // Task & Directory grants NEVER bypass future destructive confirmations
                    Consumed: false,
                    Revoked: false,
                    Reason: isHostTaskScope
                        ? $"Approved host {M8AutomationFormatters.FormatHostCapability(cap)} in '{dirRoot}' for task."
                        : $"Approved host {M8AutomationFormatters.FormatHostCapability(cap)} for folder '{dirRoot}'.",
                    CreatedUtc: now,
                    UpdatedUtc: now));

                if (!string.IsNullOrWhiteSpace(journal?.SecondaryPath))
                {
                    string secDir = Path.GetDirectoryName(journal!.SecondaryPath!) ?? journal.SecondaryPath!;
                    if (!ScopedFileExplorer.PathsEqual(secDir, dirRoot))
                    {
                        _ = Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                            Id: $"hag_{Guid.NewGuid():N}",
                            ProjectId: project.Id,
                            ThreadId: journal.ThreadId,
                            TaskId: existing.TaskId,
                            ScopeKind: hostScopeKind,
                            Capability: cap,
                            Decision: WorkGrantDecision.Allow,
                            ResolvedHostPath: secDir,
                            OperationId: null,
                            DestructiveConfirmed: false,
                            Consumed: false,
                            Revoked: false,
                            Reason: isHostTaskScope
                                ? $"Approved host {M8AutomationFormatters.FormatHostCapability(cap)} destination '{secDir}' for task."
                                : $"Approved host {M8AutomationFormatters.FormatHostCapability(cap)} for destination folder '{secDir}'.",
                            CreatedUtc: now,
                            UpdatedUtc: now));
                    }
                }

                if (confirmForThisOp)
                {
                    return Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                        Id: $"hag_{Guid.NewGuid():N}",
                        ProjectId: project.Id,
                        ThreadId: journal?.ThreadId,
                        TaskId: existing.TaskId,
                        ScopeKind: HostGrantScopeKind.Once,
                        Capability: cap,
                        Decision: WorkGrantDecision.Allow,
                        ResolvedHostPath: targetPath,
                        OperationId: hostOpId,
                        DestructiveConfirmed: true,
                        Consumed: false,
                        Revoked: false,
                        Reason: "Confirmed destructive host action once.",
                        CreatedUtc: now,
                        UpdatedUtc: now)).Id;
                }

                return dirGrant.Id;
            }

            if (!string.IsNullOrWhiteSpace(journal?.SecondaryPath))
            {
                _ = Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                    Id: $"hag_{Guid.NewGuid():N}",
                    ProjectId: project.Id,
                    ThreadId: journal!.ThreadId,
                    TaskId: existing.TaskId,
                    ScopeKind: HostGrantScopeKind.Once,
                    Capability: cap,
                    Decision: WorkGrantDecision.Allow,
                    ResolvedHostPath: journal.SecondaryPath!,
                    OperationId: hostOpId,
                    DestructiveConfirmed: confirmForThisOp,
                    Consumed: false,
                    Revoked: false,
                    Reason: $"Approved host {M8AutomationFormatters.FormatHostCapability(cap)} destination once.",
                    CreatedUtc: now,
                    UpdatedUtc: now));
            }

            return Store.RecordHostAccessGrant(new HostAccessGrantRecord(
                Id: $"hag_{Guid.NewGuid():N}",
                ProjectId: project.Id,
                ThreadId: journal?.ThreadId,
                TaskId: existing.TaskId,
                ScopeKind: HostGrantScopeKind.Once,
                Capability: cap,
                Decision: WorkGrantDecision.Allow,
                ResolvedHostPath: targetPath,
                OperationId: hostOpId,
                DestructiveConfirmed: confirmForThisOp,
                Consumed: false,
                Revoked: false,
                Reason: $"Approved host {M8AutomationFormatters.FormatHostCapability(cap)} ({normalizedDecision}).",
                CreatedUtc: now,
                UpdatedUtc: now)).Id;
        }

        return null;
    }

    internal async Task<(string OutputJson, bool IsError, bool PausedForApproval, string? PauseMessage)> ExecuteOrResumeM8StepCoreAsync(
        WorkspaceProject project,
        string taskId,
        WorkStep step,
        M8PendingStepPayload payload,
        bool isResumeExistingStep,
        string threadId,
        string? turnId,
        WorkExecutionPolicy policy,
        bool approvePlan,
        string? inlineDecision,
        string rootAgentRunId,
        StringBuilder toolSummarySb,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken,
        Func<string, bool>? toolFilter = null)
    {
        Func<string, bool>? effFilter = toolFilter
            ?? (_activeRuns.TryGetValue(rootAgentRunId, out var activeHandle) ? activeHandle.ToolFilter : null);
        if (effFilter is not null && !effFilter(payload.ToolName))
        {
            string blockedMessage = $"Tool '{payload.ToolName}' is disabled by the host Remote Control Capability Ceiling.";
            if (step.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
            {
                _ = Store.TransitionConnectorWorkStep(
                    stepId: step.Id,
                    status: WorkStepStatus.Denied,
                    outcomeSummary: blockedMessage,
                    errorCode: "capability_ceiling_exceeded",
                    incrementExecutionCount: false,
                    historyEventKind: "m8_capability_ceiling_blocked");
            }

            EmitM8StepActivity(
                projectId: project.Id,
                taskId: taskId,
                threadId: threadId,
                turnId: turnId,
                agentRunId: rootAgentRunId,
                step: step,
                toolName: payload.ToolName,
                summary: blockedMessage,
                bodyText: "",
                status: "denied",
                commandRunId: null,
                approvalId: null,
                onProgress: onProgress);
            AppendLine(toolSummarySb, $"[{payload.ToolName}:denied] {blockedMessage}");
            return (JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "capability_ceiling_exceeded",
                message = blockedMessage
            }), true, false, null);
        }

        if (step.ExecutionCount >= 1)
        {
            _ = Store.TransitionConnectorWorkStep(
                stepId: step.Id,
                status: WorkStepStatus.Completed,
                outcomeSummary: string.IsNullOrWhiteSpace(step.OutcomeSummary) ? "Already executed once." : step.OutcomeSummary,
                resultSha256: step.ResultSha256,
                incrementExecutionCount: false,
                historyEventKind: "m8_step_at_most_once");
            return (JsonSerializer.Serialize(new { ok = true, alreadyExecuted = true, summary = step.OutcomeSummary }), false, false, null);
        }

        bool planApproved = IsPlanApprovedForTask(taskId, approvePlan, inlineDecision);

        // 1. PlanFirst gate for mutating M8 actions before execution
        if (payload.IsMutating && policy == WorkExecutionPolicy.PlanFirst && !planApproved)
        {
            if (IsPlanDeclinedForTask(taskId, approvePlan, inlineDecision))
            {
                EnsureInlinePlanDenialRecordedIfNeeded(project, taskId, step.Id, threadId, turnId, rootAgentRunId, inlineDecision, onProgress);
                _ = Store.TransitionConnectorWorkStep(
                    step.Id,
                    WorkStepStatus.Denied,
                    "Plan approval denied before executing automation action.",
                    errorCode: "permission_denied",
                    incrementExecutionCount: false,
                    historyEventKind: "m8_plan_denied");
                AppendLine(toolSummarySb, $"[{payload.ToolName}:denied] Plan denied");
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = "Plan approval was denied." }), true, false, null);
            }

            var planApp = CreateOrGetPendingPlanApproval(project, Store.RequireWorkTask(taskId), step.Id, threadId, turnId, rootAgentRunId, onProgress);
            Store.MarkStepAndTaskAwaitingApproval(taskId, step.Id, $"Plan ready; awaiting approval before '{payload.ToolName}'.");
            return ("", false, true, $"Prepared plan and paused before '{payload.ToolName}' (approval {planApp.Id}).");
        }

        // 2. If resuming an existing paused step, inspect its pending/resolved approval first
        string? resolvedGrantId = null;
        bool consumedInlineDecisionForStep = false;
        if (isResumeExistingStep)
        {
            var taskApprovals = Store.ListWorkApprovals(taskId);
            var pendingApp = taskApprovals.FirstOrDefault(a =>
                a.Status == WorkApprovalStatus.Pending &&
                (string.Equals(a.StepId, step.Id, StringComparison.Ordinal) ||
                 (!string.IsNullOrWhiteSpace(payload.ApprovalId) && string.Equals(a.Id, payload.ApprovalId, StringComparison.Ordinal))));

            if (pendingApp is not null)
            {
                if (!string.IsNullOrWhiteSpace(inlineDecision))
                {
                    consumedInlineDecisionForStep = true;
                    var (resolvedApp, _, grantId) = ResolveApprovalWithGrant(project.Id, pendingApp.Id, inlineDecision);
                    resolvedGrantId = grantId;
                    if (resolvedApp.Decision == CodexApprovalDecision.Decline)
                    {
                        EmitM8StepActivity(project.Id, taskId, threadId, turnId, rootAgentRunId, step, payload.ToolName, "Denied by approval decision", "", "denied", null, resolvedApp.Id, onProgress);
                        AppendLine(toolSummarySb, $"[{payload.ToolName}:denied] {step.Title}");
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"User denied '{payload.ToolName}'." }), true, false, null);
                    }
                }
                else
                {
                    Store.MarkStepAndTaskAwaitingApproval(taskId, step.Id, pendingApp.Reason ?? $"Awaiting approval for '{payload.ToolName}'.");
                    return ("", false, true, $"Paused awaiting approval ({pendingApp.Id}) for '{payload.ToolName}'.");
                }
            }

            var declinedApp = taskApprovals.LastOrDefault(a =>
                a.Status == WorkApprovalStatus.Resolved &&
                a.Decision == CodexApprovalDecision.Decline &&
                (string.Equals(a.StepId, step.Id, StringComparison.Ordinal) ||
                 (!string.IsNullOrWhiteSpace(payload.ApprovalId) && string.Equals(a.Id, payload.ApprovalId, StringComparison.Ordinal))));

            if (declinedApp is not null)
            {
                if (step.Status is not (WorkStepStatus.Completed or WorkStepStatus.Denied or WorkStepStatus.Cancelled))
                {
                    _ = Store.TransitionConnectorWorkStep(
                        step.Id,
                        WorkStepStatus.Denied,
                        "Denied by user approval decision.",
                        errorCode: "permission_denied",
                        incrementExecutionCount: false,
                        historyEventKind: "m8_step_denied");
                }

                AppendLine(toolSummarySb, $"[{payload.ToolName}:denied] {step.Title}");
                return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"Action '{payload.ToolName}' was denied." }), true, false, null);
            }
        }

        // 3. Execute initial tool call or resume paused journal/trace/session
        M8WorkToolExecutionOutcome outcome;
        if (isResumeExistingStep &&
            (!string.IsNullOrWhiteSpace(payload.JournalId) ||
             !string.IsNullOrWhiteSpace(payload.TraceId) ||
             !string.IsNullOrWhiteSpace(payload.SessionId)))
        {
            outcome = await AutomationRuntime.ResumePendingM8StepAsync(
                project: project,
                task: Store.RequireWorkTask(taskId),
                step: step,
                pending: payload,
                threadId: threadId,
                agentRunId: rootAgentRunId,
                policy: policy,
                planApproved: planApproved,
                explicitGrantId: resolvedGrantId,
                ct: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payload.ArgumentsJson) ? "{}" : payload.ArgumentsJson);
            outcome = await AutomationRuntime.ExecuteModelToolForWorkStepAsync(
                toolName: payload.ToolName,
                arguments: argsDoc.RootElement,
                projectId: project.Id,
                taskId: taskId,
                stepId: step.Id,
                threadId: threadId,
                agentRunId: rootAgentRunId,
                policy: policy,
                isPrivateThread: false,
                planApproved: planApproved,
                ct: cancellationToken).ConfigureAwait(false);
        }

        // 4. Handle inline approval or pause if the tool paused for approval / handoff / destructive confirm
        if (outcome.PausedForApproval)
        {
            var updatedPayload = payload with
            {
                JournalId = outcome.JournalId ?? payload.JournalId,
                TraceId = outcome.TraceId ?? payload.TraceId,
                SessionId = outcome.SessionId ?? payload.SessionId,
                ApprovalId = outcome.PendingApproval?.Id ?? payload.ApprovalId
            };
            _ = Store.UpdateWorkStep(step.Id, argumentsJson: M8AutomationRuntime.SerializePendingM8StepPayload(updatedPayload));

            if (outcome.PendingApproval is { } app)
            {
                var appAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_app_{app.Id}",
                    ProjectId: project.Id,
                    TaskId: taskId,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRunId,
                    SequenceOrder: 0,
                    Kind: WorkActivityKind.Approval,
                    Title: BuildM8ApprovalCardTitle(app),
                    Summary: "Pending approval",
                    BodyText: app.Reason ?? outcome.Summary,
                    TargetPath: app.GrantRoot ?? outcome.TargetPath,
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: "pending",
                    IsCollapsedByDefault: false,
                    StagedChangeId: null,
                    CommandRunId: outcome.CommandRunId,
                    ApprovalId: app.Id,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "approval", Activity: appAct));

                // If --inline-decision was passed on work-prompt (and not already consumed on Stage-1 or mismatched against a Stage-2 destructive confirm), resolve inline!
                bool canApplyInlineToApp =
                    !consumedInlineDecisionForStep &&
                    !string.IsNullOrWhiteSpace(inlineDecision) &&
                    (!app.RequestIdKey.StartsWith("host_destructive:", StringComparison.OrdinalIgnoreCase) ||
                     ParseCliApprovalDecision(inlineDecision!).NormalizedCliDecision is "confirm_destructive" or "allow_once" or "deny");

                if (canApplyInlineToApp)
                {
                    var (inlineResolved, _, inlineGrantId) = ResolveApprovalWithGrant(project.Id, app.Id, inlineDecision!);
                    if (inlineResolved.Decision == CodexApprovalDecision.Decline)
                    {
                        EmitM8StepActivity(project.Id, taskId, threadId, turnId, rootAgentRunId, step, payload.ToolName, "Denied by approval decision", outcome.DiffText ?? "", "denied", outcome.CommandRunId, app.Id, onProgress);
                        AppendLine(toolSummarySb, $"[{payload.ToolName}:denied] {step.Title}");
                        return (JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = $"User denied '{payload.ToolName}'." }), true, false, null);
                    }

                    outcome = await AutomationRuntime.ResumePendingM8StepAsync(
                        project: project,
                        task: Store.RequireWorkTask(taskId),
                        step: Store.RequireWorkStep(step.Id),
                        pending: updatedPayload,
                        threadId: threadId,
                        agentRunId: rootAgentRunId,
                        policy: policy,
                        planApproved: true,
                        explicitGrantId: inlineGrantId,
                        ct: cancellationToken).ConfigureAwait(false);

                    if (outcome.PausedForApproval)
                    {
                        var secondPayload = updatedPayload with
                        {
                            JournalId = outcome.JournalId ?? updatedPayload.JournalId,
                            TraceId = outcome.TraceId ?? updatedPayload.TraceId,
                            SessionId = outcome.SessionId ?? updatedPayload.SessionId,
                            ApprovalId = outcome.PendingApproval?.Id ?? updatedPayload.ApprovalId
                        };
                        _ = Store.UpdateWorkStep(step.Id, argumentsJson: M8AutomationRuntime.SerializePendingM8StepPayload(secondPayload));
                        if (outcome.PendingApproval is { } secondApp)
                        {
                            var secondAct = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                                Id: $"act_app_{secondApp.Id}",
                                ProjectId: project.Id,
                                TaskId: taskId,
                                ThreadId: threadId,
                                TurnId: turnId,
                                AgentRunId: rootAgentRunId,
                                SequenceOrder: 0,
                                Kind: WorkActivityKind.Approval,
                                Title: BuildM8ApprovalCardTitle(secondApp),
                                Summary: "Pending approval",
                                BodyText: secondApp.Reason ?? outcome.Summary,
                                TargetPath: secondApp.GrantRoot ?? outcome.TargetPath,
                                LinesAdded: 0,
                                LinesRemoved: 0,
                                Status: "pending",
                                IsCollapsedByDefault: false,
                                StagedChangeId: null,
                                CommandRunId: outcome.CommandRunId,
                                ApprovalId: secondApp.Id,
                                CreatedUtc: 0,
                                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                            onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, taskId, threadId, rootAgentRunId, "approval", Activity: secondAct));
                        }

                        Store.MarkStepAndTaskAwaitingApproval(taskId, step.Id, outcome.Summary);
                        return ("", false, true, outcome.Summary);
                    }
                }
                else
                {
                    Store.MarkStepAndTaskAwaitingApproval(taskId, step.Id, outcome.Summary);
                    return ("", false, true, outcome.Summary);
                }
            }
            else
            {
                Store.MarkStepAndTaskAwaitingApproval(taskId, step.Id, outcome.Summary);
                return ("", false, true, outcome.Summary);
            }
        }

        if (!string.IsNullOrWhiteSpace(outcome.CommandRunId))
        {
            RegisterAgentCommandRun(rootAgentRunId, outcome.CommandRunId!);
        }

        // Persist updated journalId/traceId/sessionId on step so cold-restart reconciliation links cleanly
        var finalPayload = payload with
        {
            JournalId = outcome.JournalId ?? payload.JournalId,
            TraceId = outcome.TraceId ?? payload.TraceId,
            SessionId = outcome.SessionId ?? payload.SessionId
        };
        if (Store.GetWorkStep(step.Id) is { Status: not (WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled) })
        {
            try { _ = Store.UpdateWorkStep(step.Id, argumentsJson: M8AutomationRuntime.SerializePendingM8StepPayload(finalPayload)); } catch { }
        }

        if (outcome.IsDenied)
        {
            _ = Store.TransitionConnectorWorkStep(
                stepId: step.Id,
                status: WorkStepStatus.Denied,
                outcomeSummary: outcome.Summary,
                errorCode: "permission_denied",
                incrementExecutionCount: false,
                historyEventKind: "m8_step_denied");
            EmitM8StepActivity(project.Id, taskId, threadId, turnId, rootAgentRunId, step, payload.ToolName, outcome.Summary, outcome.DiffText ?? outcome.OutputJson, "denied", outcome.CommandRunId, null, onProgress);
            AppendLine(toolSummarySb, $"[{payload.ToolName}:denied] {outcome.Summary}");
            return (outcome.OutputJson, true, false, null);
        }

        if (outcome.IsError)
        {
            _ = Store.TransitionConnectorWorkStep(
                stepId: step.Id,
                status: WorkStepStatus.Failed,
                outcomeSummary: outcome.Summary,
                errorCode: outcome.ErrorCode ?? "m8_tool_failed",
                incrementExecutionCount: false,
                historyEventKind: "m8_step_failed");
            EmitM8StepActivity(project.Id, taskId, threadId, turnId, rootAgentRunId, step, payload.ToolName, outcome.Summary, outcome.OutputJson, "failed", outcome.CommandRunId, null, onProgress);
            AppendLine(toolSummarySb, $"[{payload.ToolName}:error] {outcome.ErrorCode ?? "failed"}");
            return (outcome.OutputJson, true, false, null);
        }

        _ = Store.TransitionConnectorWorkStep(
            stepId: step.Id,
            status: WorkStepStatus.Completed,
            outcomeSummary: outcome.Summary,
            resultSha256: outcome.ResultSha256,
            incrementExecutionCount: true,
            historyEventKind: "m8_step_completed");

        EmitM8StepActivity(
            project.Id,
            taskId,
            threadId,
            turnId,
            rootAgentRunId,
            step,
            payload.ToolName,
            outcome.Summary,
            outcome.DiffText ?? TruncateBlock(outcome.OutputJson, 2048),
            "completed",
            outcome.CommandRunId,
            null,
            onProgress);
        AppendLine(toolSummarySb, $"[{payload.ToolName}] {TruncateLine(outcome.Summary, 96)}");
        return (outcome.OutputJson, false, false, null);
    }

    private static string BuildM8ApprovalCardTitle(WorkApprovalRecord app) =>
        FormatCliApprovalKind(app) switch
        {
            "browser_handoff" => "Browser user handoff required",
            "browser_submit" => "Review consequential browser submission",
            "computer_use" => "Approve desktop application control",
            "host_destructive" => "Confirm destructive host action",
            "host_file" => "Approve host folder access",
            "powershell" => "Approve PowerShell execution",
            _ => "Approve automation action"
        };

    private void EmitM8StepActivity(
        string projectId,
        string taskId,
        string threadId,
        string? turnId,
        string agentRunId,
        WorkStep step,
        string toolName,
        string summary,
        string bodyText,
        string status,
        string? commandRunId,
        string? approvalId,
        Action<WorkLiveStreamUpdate>? onProgress)
    {
        WorkActivityKind actKind = step.Kind switch
        {
            WorkStepKind.Write => WorkActivityKind.Edit,
            WorkStepKind.Read => WorkActivityKind.Read,
            _ => WorkActivityKind.Command
        };

        var act = Store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: $"act_m8_{step.Id}",
            ProjectId: projectId,
            TaskId: taskId,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: agentRunId,
            SequenceOrder: 0,
            Kind: actKind,
            Title: step.Title,
            Summary: TruncateLine(summary, 96),
            BodyText: TruncateBlock(bodyText, 2048),
            TargetPath: step.TargetPath,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: status,
            IsCollapsedByDefault: status == "completed",
            StagedChangeId: null,
            CommandRunId: commandRunId,
            ApprovalId: approvalId,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        string streamKind = actKind switch
        {
            WorkActivityKind.Edit => "edit",
            WorkActivityKind.Read => "read",
            _ => "command"
        };
        onProgress?.Invoke(new WorkLiveStreamUpdate(projectId, taskId, threadId, agentRunId, streamKind, Activity: act));
        _ = toolName;
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();

    private sealed record LiveApprovalWaiter(
        string ApprovalId,
        string ProjectId,
        string TaskId,
        string AgentRunId,
        TaskCompletionSource<(WorkApprovalRecord Approval, string NormalizedDecision, string? GrantId)> Tcs);

    private sealed class ActiveAgentRunHandle
    {
        public required string AgentRunId { get; init; }
        public required string ProjectId { get; init; }
        public string? TaskId { get; init; }
        public string? ParentAgentRunId { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public Func<string, bool>? ToolFilter { get; init; }
        public ConcurrentDictionary<string, byte> CommandRunIds { get; } = new(StringComparer.Ordinal);
        public volatile bool StopRequested;
    }
}
