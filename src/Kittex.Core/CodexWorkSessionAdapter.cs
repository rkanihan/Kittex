using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed class CodexWorkSessionAdapter
{
    private readonly WorkspaceStore _store;
    private readonly WorkCoordinator _coordinator;
    private readonly ChatStore? _chatStore;
    private readonly DocumentWorkerClient _worker;
    private readonly DocumentIngestionService _ingestion;
    private readonly ConnectorRuntimeManager? _connectorRuntime;
    private readonly Func<ChatConnection, string?, CancellationToken, Task<ICodexRpcTransport>> _transportFactory;
    private readonly Func<WorkApprovalRecord, CancellationToken, Task<CodexApprovalDecision>>? _interactiveApprovalResolver;

    public CodexWorkSessionAdapter(
        WorkspaceStore store,
        WorkCoordinator coordinator,
        ChatStore? chatStore = null,
        Func<ChatConnection, string?, CancellationToken, Task<ICodexRpcTransport>>? transportFactory = null,
        string? customExecutablePath = null,
        IReadOnlyList<string>? customArguments = null,
        Func<WorkApprovalRecord, CancellationToken, Task<CodexApprovalDecision>>? interactiveApprovalResolver = null,
        DocumentWorkerClient? documentWorker = null,
        DocumentIngestionService? ingestion = null,
        ConnectorRuntimeManager? connectorRuntime = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(coordinator);
        _store = store;
        _coordinator = coordinator;
        _chatStore = chatStore;
        _worker = documentWorker ?? DocumentIngestionService.Shared.Worker;
        _ingestion = ingestion ?? (documentWorker is not null ? new DocumentIngestionService(documentWorker, ownsWorker: false) : DocumentIngestionService.Shared);
        _connectorRuntime = connectorRuntime;
        _interactiveApprovalResolver = interactiveApprovalResolver;
        _transportFactory = transportFactory ?? ((_, workDir, _) =>
            Task.FromResult<ICodexRpcTransport>(CodexProcessTransport.Start(
                customExecutablePath: customExecutablePath,
                workingDirectory: workDir,
                arguments: customArguments)));
    }

    public async Task<(string AssistantText, TokenUsage? Usage, bool PausedForApproval)> ExecuteTurnAsync(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        ChatConnection connection,
        string prompt,
        string? systemInstructions,
        WorkExecutionPolicy policy,
        bool approvePlan,
        string? inlineDecision,
        WorkAgentRunRecord rootAgentRun,
        string? turnId,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken,
        IReadOnlyList<ChatAttachment>? turnAttachments = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(rootAgentRun);
        cancellationToken.ThrowIfCancellationRequested();

        if (connection.LifecycleState == SessionLifecycleState.QuotaExhausted)
        {
            throw new ProviderException(
                ProviderErrorKind.QuotaExhausted,
                $"Subscription allowance on “{connection.DisplayName}” is exhausted. Paid API fallback is paused until you explicitly select a paid API connection.");
        }

        if (connection.LifecycleState != SessionLifecycleState.Active)
        {
            throw new ProviderException(
                ProviderErrorKind.SessionInactive,
                $"Connection “{connection.DisplayName}” is {ChatStore.FormatLifecycleState(connection.LifecycleState)}. Sign in or reactivate before starting a Codex Work turn.");
        }

        if (task.Status == WorkTaskStatus.Cancelled)
        {
            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Cannot execute Codex Work turn in task '{task.Id}' while its status is 'cancelled'.");
        }

        string? workingDir = string.IsNullOrWhiteSpace(project.RootPath)
            ? null
            : ScopedFileExplorer.ValidateAndCanonicalizeRoot(project.RootPath);

        if (workingDir is not null && !string.IsNullOrWhiteSpace(prompt))
        {
            var mentionPaths = WorkAgentRunner.ParseAndValidatePromptMentions(project, prompt);
            foreach (string rel in mentionPaths)
            {
                var readCheck = _coordinator.FileTools.CheckGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Read,
                    targetPath: rel,
                    taskId: task.Id);
                if (readCheck.Grant?.Decision == WorkGrantDecision.Deny)
                {
                    throw new WorkspaceValidationException(
                        "permission_denied",
                        $"Read permission is explicitly denied for '{rel}'.");
                }
            }
        }

        string effectiveModel = string.IsNullOrWhiteSpace(connection.Model) ? "gpt-5-codex" : connection.Model.Trim();

        CodexApprovalDecision? parsedInlineDecision = null;
        if (!string.IsNullOrWhiteSpace(inlineDecision))
        {
            parsedInlineDecision = WorkAgentRunner.ParseCliApprovalDecision(inlineDecision).Decision;
        }

        await using var transport = await _transportFactory(connection, workingDir, cancellationToken).ConfigureAwait(false);

        var reasoningBuilder = new StringBuilder(rootAgentRun.ReasoningTrace);
        var toolSummaryBuilder = new StringBuilder(rootAgentRun.ToolOutputSummary);
        var assistantBuilder = new StringBuilder();
        TokenUsage? latestUsage = null;
        string? thinkingActivityId = null;
        var itemActivityIds = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var itemStepIds = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        bool pausedForApproval = false;
        WorkspaceException? scopeEscapeFailure = null;

        bool isPrivateThread = _store.GetThreadBinding(threadId)?.IsPrivate ?? false;
        IReadOnlyDictionary<string, ConnectorDynamicToolBinding>? connectorToolBindings = null;
        IReadOnlyList<ChatToolDefinition> advertisedDynamicTools = ArtifactToolSchemas.All;
        if (!isPrivateThread && _connectorRuntime is not null)
        {
            var (connDefs, connBindings) = await _connectorRuntime
                .BuildProjectDynamicToolsAsync(project.Id, includeMutatingTools: true, cancellationToken)
                .ConfigureAwait(false);
            connectorToolBindings = connBindings;
            if (connDefs.Count > 0)
            {
                var combinedTools = new List<ChatToolDefinition>(ArtifactToolSchemas.All.Count + connDefs.Count);
                combinedTools.AddRange(ArtifactToolSchemas.All);
                combinedTools.AddRange(connDefs);
                advertisedDynamicTools = combinedTools;
            }
        }

        var artifactExecutor = new ArtifactToolExecutor(
            store: _store,
            chatStore: _chatStore,
            worker: _worker,
            ingestion: _ingestion,
            project: project,
            threadId: threadId,
            turnId: turnId,
            taskId: task.Id,
            agentRunId: rootAgentRun.Id,
            authorKind: ArtifactAuthorKind.WorkAgent,
            authorLabel: string.IsNullOrWhiteSpace(connection.Model) ? "Codex Work Agent" : connection.Model,
            turnAttachments: turnAttachments,
            workCoordinator: _coordinator);

        await using var client = new CodexAppServerClient(
            transport: transport,
            approvalHandler: async (approvalReq, ct) =>
            {
                return await HandlePolicyRoutedCodexApprovalAsync(
                    project: project,
                    task: task,
                    threadId: threadId,
                    turnId: turnId,
                    rootAgentRun: rootAgentRun,
                    policy: policy,
                    approvePlan: approvePlan,
                    parsedInlineDecision: parsedInlineDecision,
                    request: approvalReq,
                    onScopeFailure: ex => scopeEscapeFailure ??= ex,
                    onPaused: () => pausedForApproval = true,
                    onProgress: onProgress,
                    cancellationToken: ct).ConfigureAwait(false);
            },
            rateLimitsObserver: limits =>
            {
                if (limits.IsQuotaExhausted && _chatStore is not null)
                {
                    try
                    {
                        _chatStore.UpdateConnectionLifecycle(connection.Id, SessionLifecycleState.QuotaExhausted);
                    }
                    catch
                    {
                    }
                }
            },
            dynamicToolHandler: async (toolReq, ct) =>
            {
                return await HandleCodexDynamicToolCallAsync(
                    project: project,
                    task: task,
                    threadId: threadId,
                    turnId: turnId,
                    rootAgentRun: rootAgentRun,
                    policy: policy,
                    approvePlan: approvePlan,
                    parsedInlineDecision: parsedInlineDecision,
                    inlineDecisionRaw: inlineDecision,
                    artifactExecutor: artifactExecutor,
                    connectorToolBindings: connectorToolBindings,
                    toolSummaryBuilder: toolSummaryBuilder,
                    request: toolReq,
                    onPaused: () => pausedForApproval = true,
                    onProgress: onProgress,
                    cancellationToken: ct).ConfigureAwait(false);
            });

        await client.InitializeAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            var account = await client.ReadAccountAsync(refreshToken: false, cancellationToken).ConfigureAwait(false);
            if (!account.IsSignedIn && account.RequiresOpenaiAuth)
            {
                throw new ProviderException(
                    ProviderErrorKind.SessionInactive,
                    "ChatGPT sign-in is required in the Codex app server before starting a Work turn.");
            }
        }
        catch (ProviderServiceException ex) when (ex.Kind == ProviderErrorKind.RequestRejected)
        {
            // Minimal RPC transports that do not implement account/read proceed to rateLimits/thread.
        }

        CodexRateLimitsSnapshot? rateLimits = null;
        try
        {
            rateLimits = await client.ReadRateLimitsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ProviderServiceException)
        {
        }

        if (rateLimits is { IsQuotaExhausted: true })
        {
            if (_chatStore is not null)
            {
                try { _chatStore.UpdateConnectionLifecycle(connection.Id, SessionLifecycleState.QuotaExhausted); } catch { }
            }

            throw new ProviderException(
                ProviderErrorKind.QuotaExhausted,
                $"Codex subscription allowance is exhausted ({rateLimits.FormatSummary()}). Paid API fallback is paused until you explicitly switch to an API key connection.");
        }

        string codexApprovalPolicy = "untrusted";
        string effectiveDeveloperInstructions = string.IsNullOrWhiteSpace(systemInstructions)
            ? ChatArtifactCoordinator.ArtifactNoSandboxLinksInstruction
            : systemInstructions.Contains("sandbox:", StringComparison.OrdinalIgnoreCase)
                ? systemInstructions
                : $"{systemInstructions}\n{ChatArtifactCoordinator.ArtifactNoSandboxLinksInstruction}";

        string codexThreadId = await client.StartThreadAsync(
            model: effectiveModel,
            workingDirectory: workingDir,
            developerInstructions: effectiveDeveloperInstructions,
            approvalPolicy: codexApprovalPolicy,
            sandboxMode: workingDir is not null ? "workspace-write" : "read-only",
            cancellationToken: cancellationToken,
            dynamicTools: advertisedDynamicTools).ConfigureAwait(false);

        object[] inputItems =
        [
            new
            {
                type = "text",
                text = prompt,
                text_elements = Array.Empty<object>()
            }
        ];

        void HandleServerNotification(string method, JsonElement payload)
        {
            try
            {
                switch (method)
                {
                    case "item/reasoning/summaryTextDelta":
                    case "item/reasoning/textDelta":
                    case "reasoning/delta":
                    {
                        string? delta = TryGetPropString(payload, "delta") ?? TryGetPropString(payload, "text");
                        if (!string.IsNullOrEmpty(delta))
                        {
                            reasoningBuilder.Append(delta);
                            thinkingActivityId ??= $"act_think_{Guid.NewGuid():N}";
                            var savedThink = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                                Id: thinkingActivityId,
                                ProjectId: project.Id,
                                TaskId: task.Id,
                                ThreadId: threadId,
                                TurnId: turnId,
                                AgentRunId: rootAgentRun.Id,
                                SequenceOrder: 0,
                                Kind: WorkActivityKind.Thinking,
                                Title: "Thinking",
                                Summary: TruncateOneLine(reasoningBuilder.ToString(), 96),
                                BodyText: reasoningBuilder.ToString(),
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
                            onProgress?.Invoke(new WorkLiveStreamUpdate(
                                project.Id, task.Id, threadId, rootAgentRun.Id, "thinking_delta", delta, Activity: savedThink));
                        }
                        break;
                    }

                    case "item/started":
                    case "item/updated":
                    case "item/completed":
                    {
                        if (!payload.TryGetProperty("item", out var itemEl) || itemEl.ValueKind != JsonValueKind.Object)
                            break;

                        string itemId = TryGetPropString(itemEl, "id") ?? Guid.NewGuid().ToString("N");
                        string itemType = TryGetPropString(itemEl, "type") ?? "";
                        bool isCompleted = method == "item/completed";

                        if (string.Equals(itemType, "reasoning", StringComparison.OrdinalIgnoreCase))
                        {
                            string extracted = ExtractReasoningItemText(itemEl);
                            if (!string.IsNullOrWhiteSpace(extracted) && reasoningBuilder.Length == 0)
                                reasoningBuilder.Append(extracted);

                            if (reasoningBuilder.Length > 0)
                            {
                                thinkingActivityId ??= $"act_think_{Guid.NewGuid():N}";
                                var savedThink = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                                    Id: thinkingActivityId,
                                    ProjectId: project.Id,
                                    TaskId: task.Id,
                                    ThreadId: threadId,
                                    TurnId: turnId,
                                    AgentRunId: rootAgentRun.Id,
                                    SequenceOrder: 0,
                                    Kind: WorkActivityKind.Thinking,
                                    Title: "Thought through workspace plan",
                                    Summary: TruncateOneLine(reasoningBuilder.ToString(), 96),
                                    BodyText: reasoningBuilder.ToString(),
                                    TargetPath: null,
                                    LinesAdded: 0,
                                    LinesRemoved: 0,
                                    Status: isCompleted ? "completed" : "running",
                                    IsCollapsedByDefault: true,
                                    StagedChangeId: null,
                                    CommandRunId: null,
                                    ApprovalId: null,
                                    CreatedUtc: 0,
                                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                                onProgress?.Invoke(new WorkLiveStreamUpdate(
                                    project.Id, task.Id, threadId, rootAgentRun.Id, "activity", Activity: savedThink));
                            }
                        }
                        else if (string.Equals(itemType, "commandExecution", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(itemType, "command", StringComparison.OrdinalIgnoreCase))
                        {
                            string cmdText = TryGetPropString(itemEl, "command") ?? "codex command";
                            string output = TryGetPropString(itemEl, "aggregatedOutput")
                                ?? TryGetPropString(itemEl, "output")
                                ?? TryGetPropString(itemEl, "stdout")
                                ?? "";
                            int? exitCode = itemEl.TryGetProperty("exitCode", out var ecEl) && ecEl.ValueKind == JsonValueKind.Number && ecEl.TryGetInt32(out int ec)
                                ? ec
                                : null;
                            string itemStatus = TryGetPropString(itemEl, "status") ?? (isCompleted ? "completed" : "running");

                            if (!itemStepIds.TryGetValue(itemId, out string? stepId))
                            {
                                var (step, _) = _store.AddWorkStep(task.Id, new WorkStepDraft(
                                    Title: $"Run command: {TruncateOneLine(cmdText, 60)}",
                                    Kind: WorkStepKind.Command,
                                    TargetPath: ".",
                                    Description: cmdText));
                                stepId = step.Id;
                                itemStepIds[itemId] = stepId;
                            }

                            string actId = itemActivityIds.GetOrAdd(itemId, static k => $"act_cmd_{k}");
                            var savedAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                                Id: actId,
                                ProjectId: project.Id,
                                TaskId: task.Id,
                                ThreadId: threadId,
                                TurnId: turnId,
                                AgentRunId: rootAgentRun.Id,
                                SequenceOrder: 0,
                                Kind: WorkActivityKind.Command,
                                Title: $"Command: {TruncateOneLine(cmdText, 72)}",
                                Summary: exitCode is not null ? $"Exit {exitCode}" : itemStatus,
                                BodyText: output,
                                TargetPath: ".",
                                LinesAdded: 0,
                                LinesRemoved: 0,
                                Status: isCompleted ? (exitCode is null or 0 ? "completed" : "failed") : "running",
                                IsCollapsedByDefault: true,
                                StagedChangeId: null,
                                CommandRunId: null,
                                ApprovalId: null,
                                CreatedUtc: 0,
                                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

                            if (isCompleted)
                            {
                                AppendLineCompact(toolSummaryBuilder, $"[command] {cmdText} -> exit {exitCode ?? 0}");
                                CompleteStepBestEffort(stepId, $"Codex command finished (exit {exitCode ?? 0}).");
                            }

                            onProgress?.Invoke(new WorkLiveStreamUpdate(
                                project.Id, task.Id, threadId, rootAgentRun.Id, "activity", Activity: savedAct));
                        }
                        else if (string.Equals(itemType, "fileChange", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(itemType, "patch", StringComparison.OrdinalIgnoreCase))
                        {
                            var (relPath, diffText, added, removed) = ExtractFileChangeDetails(project, itemEl);
                            if (!itemStepIds.TryGetValue(itemId, out string? stepId))
                            {
                                var (step, _) = _store.AddWorkStep(task.Id, new WorkStepDraft(
                                    Title: $"Edit {relPath}",
                                    Kind: WorkStepKind.Write,
                                    TargetPath: relPath,
                                    Description: $"Apply file changes to {relPath}"));
                                stepId = step.Id;
                                itemStepIds[itemId] = stepId;
                            }

                            bool isZeroBinaryArtifact = added == 0 && removed == 0 && WorkAgentRunner.HasBinaryDocumentExtension(relPath);
                            WorkActivityItemRecord? savedAct = null;
                            if (!isZeroBinaryArtifact)
                            {
                                string actId = itemActivityIds.GetOrAdd(itemId, static k => $"act_edit_{k}");
                                savedAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                                    Id: actId,
                                    ProjectId: project.Id,
                                    TaskId: task.Id,
                                    ThreadId: threadId,
                                    TurnId: turnId,
                                    AgentRunId: rootAgentRun.Id,
                                    SequenceOrder: 0,
                                    Kind: WorkActivityKind.Edit,
                                    Title: $"Edited {relPath}",
                                    Summary: $"+{added} −{removed}",
                                    BodyText: diffText,
                                    TargetPath: relPath,
                                    LinesAdded: added,
                                    LinesRemoved: removed,
                                    Status: isCompleted ? "completed" : "running",
                                    IsCollapsedByDefault: true,
                                    StagedChangeId: null,
                                    CommandRunId: null,
                                    ApprovalId: null,
                                    CreatedUtc: 0,
                                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                            }

                            if (isCompleted)
                            {
                                AppendLineCompact(toolSummaryBuilder, $"[edit] {relPath} (+{added} -{removed})");
                                CompleteStepBestEffort(stepId, $"Codex edited '{relPath}' (+{added} -{removed}).");
                                TrySyncCodexArtifactCardBestEffort(project, task.Id, threadId, turnId, rootAgentRun.Id, relPath);
                            }

                            if (savedAct is not null)
                            {
                                onProgress?.Invoke(new WorkLiveStreamUpdate(
                                    project.Id, task.Id, threadId, rootAgentRun.Id, "activity", Activity: savedAct));
                            }
                        }
                        break;
                    }
                }
            }
            catch
            {
            }
        }

        await foreach (var ev in client.StreamTurnAsync(
            threadId: codexThreadId,
            inputItems: inputItems,
            model: effectiveModel,
            workingDirectory: workingDir,
            approvalPolicy: codexApprovalPolicy,
            onApprovalResolved: null,
            cancellationToken: cancellationToken,
            onNotification: HandleServerNotification,
            thinkingEffort: connection.ThinkingEffort).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(ev.Delta))
            {
                assistantBuilder.Append(ev.Delta);
                onProgress?.Invoke(new WorkLiveStreamUpdate(
                    project.Id, task.Id, threadId, rootAgentRun.Id, "text_delta", ev.Delta));
            }

            if (ev.Usage is not null)
            {
                latestUsage = new TokenUsage(
                    ev.Usage.InputTokens ?? latestUsage?.InputTokens,
                    ev.Usage.OutputTokens ?? latestUsage?.OutputTokens);
            }
        }

        if (scopeEscapeFailure is not null)
            throw scopeEscapeFailure;

        if (thinkingActivityId is not null)
        {
            _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                Id: thinkingActivityId,
                ProjectId: project.Id,
                TaskId: task.Id,
                ThreadId: threadId,
                TurnId: turnId,
                AgentRunId: rootAgentRun.Id,
                SequenceOrder: 0,
                Kind: WorkActivityKind.Thinking,
                Title: "Thought through workspace plan",
                Summary: TruncateOneLine(reasoningBuilder.ToString(), 96),
                BodyText: reasoningBuilder.ToString(),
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

        int inTok = (int)Math.Clamp(latestUsage?.InputTokens ?? EstimateTokens(prompt), 1, int.MaxValue);
        int outTok = (int)Math.Clamp(latestUsage?.OutputTokens ?? EstimateTokens(assistantBuilder.ToString()), 1, int.MaxValue);
        _ = _store.UpsertWorkAgentRun(rootAgentRun with
        {
            ReasoningTrace = reasoningBuilder.ToString(),
            ToolOutputSummary = toolSummaryBuilder.ToString(),
            InputTokens = inTok,
            OutputTokens = outTok,
            TotalTokens = inTok + outTok,
            UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        });

        return (assistantBuilder.ToString(), new TokenUsage(inTok, outTok), pausedForApproval);
    }

    private async Task<CodexApprovalDecision> HandlePolicyRoutedCodexApprovalAsync(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        string? turnId,
        WorkAgentRunRecord rootAgentRun,
        WorkExecutionPolicy policy,
        bool approvePlan,
        CodexApprovalDecision? parsedInlineDecision,
        CodexApprovalRequest request,
        Action<WorkspaceException> onScopeFailure,
        Action onPaused,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        WorkCapability capability = request.Kind == CodexApprovalKind.CommandExecution
            ? WorkCapability.Command
            : WorkCapability.Write;

        string targetInput = request.Kind == CodexApprovalKind.CommandExecution
            ? (string.IsNullOrWhiteSpace(request.WorkingDirectory) ? "." : request.WorkingDirectory!)
            : (string.IsNullOrWhiteSpace(request.GrantRoot) ? "." : request.GrantRoot!);

        // 1. Unconditional workspace scope & escape validation across all policies
        try
        {
            if (!string.IsNullOrWhiteSpace(project.RootPath))
            {
                _ = WorkFileTools.ResolveWorkScopedPath(project.RootPath, targetInput, allowRootItself: true);
                if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
                    _ = WorkFileTools.ResolveWorkScopedPath(project.RootPath, request.WorkingDirectory, allowRootItself: true);
                if (!string.IsNullOrWhiteSpace(request.GrantRoot))
                    _ = WorkFileTools.ResolveWorkScopedPath(project.RootPath, request.GrantRoot, allowRootItself: true);
            }
        }
        catch (WorkspaceException scopeEx)
        {
            onScopeFailure(scopeEx);
            _ = await _coordinator.HandleCodexApprovalInTaskAsync(
                projectId: project.Id,
                taskId: task.Id,
                stepId: null,
                request: request,
                decisionResolver: static (_, _) => Task.FromResult(CodexApprovalDecision.Decline),
                fallbackDecision: CodexApprovalDecision.Decline,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return CodexApprovalDecision.Decline;
        }

        // 2. Check narrower explicit Deny grants in work_grants
        if (!string.IsNullOrWhiteSpace(project.RootPath))
        {
            var grantCheck = _coordinator.FileTools.CheckGrant(
                projectId: project.Id,
                capability: capability,
                targetPath: targetInput,
                taskId: task.Id);
            if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
            {
                _ = await _coordinator.HandleCodexApprovalInTaskAsync(
                    projectId: project.Id,
                    taskId: task.Id,
                    stepId: null,
                    request: request,
                    decisionResolver: static (_, _) => Task.FromResult(CodexApprovalDecision.Decline),
                    fallbackDecision: CodexApprovalDecision.Decline,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
                return CodexApprovalDecision.Decline;
            }
        }

        // 3. AutoWithinProjectScope auto-approves verified in-scope operations
        if (policy == WorkExecutionPolicy.AutoWithinProjectScope)
        {
            if (!string.IsNullOrWhiteSpace(project.RootPath))
            {
                _ = _coordinator.FileTools.RecordGrant(
                    projectId: project.Id,
                    capability: capability,
                    scopeKind: WorkGrantScopeKind.ProjectScope,
                    decision: WorkGrantDecision.Allow,
                    scopePath: ".",
                    taskId: task.Id,
                    reason: "Auto within project scope (Codex)");
            }

            WorkApprovalRecord? captured = null;
            var decision = await _coordinator.HandleCodexApprovalInTaskAsync(
                projectId: project.Id,
                taskId: task.Id,
                stepId: null,
                request: request,
                decisionResolver: (pending, _) =>
                {
                    captured = pending;
                    return Task.FromResult(CodexApprovalDecision.AcceptForSession);
                },
                fallbackDecision: CodexApprovalDecision.AcceptForSession,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (captured is not null)
                EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, captured, "approved", onProgress);

            return decision;
        }

        // 4. PlanFirst / AskBeforeEditsAndCommands
        if (parsedInlineDecision is { } explicitDecision)
        {
            WorkApprovalRecord? captured = null;
            var decision = await _coordinator.HandleCodexApprovalInTaskAsync(
                projectId: project.Id,
                taskId: task.Id,
                stepId: null,
                request: request,
                decisionResolver: (pending, _) =>
                {
                    captured = pending;
                    return Task.FromResult(explicitDecision);
                },
                fallbackDecision: explicitDecision,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(project.RootPath))
            {
                RecordGrantForCodexDecision(project.Id, task.Id, capability, targetInput, explicitDecision, request.RequestIdKey);
            }

            if (captured is not null)
            {
                string st = explicitDecision is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession ? "approved" : "denied";
                EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, captured, st, onProgress);
            }

            return decision;
        }

        if (policy == WorkExecutionPolicy.PlanFirst && approvePlan)
        {
            var decision = await _coordinator.HandleCodexApprovalInTaskAsync(
                projectId: project.Id,
                taskId: task.Id,
                stepId: null,
                request: request,
                decisionResolver: static (_, _) => Task.FromResult(CodexApprovalDecision.Accept),
                fallbackDecision: CodexApprovalDecision.Accept,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return decision;
        }

        if (policy == WorkExecutionPolicy.AskBeforeEditsAndCommands && !string.IsNullOrWhiteSpace(project.RootPath))
        {
            var existingGrant = _coordinator.FileTools.CheckGrant(project.Id, capability, targetInput, taskId: task.Id);
            if (existingGrant.Allowed)
            {
                return await _coordinator.HandleCodexApprovalInTaskAsync(
                    projectId: project.Id,
                    taskId: task.Id,
                    stepId: null,
                    request: request,
                    decisionResolver: static (_, _) => Task.FromResult(CodexApprovalDecision.Accept),
                    fallbackDecision: CodexApprovalDecision.Accept,
                    cancellationToken: cancellationToken).ConfigureAwait(false);
            }
        }

        if (_interactiveApprovalResolver is not null)
        {
            return await _coordinator.HandleCodexApprovalInTaskAsync(
                projectId: project.Id,
                taskId: task.Id,
                stepId: null,
                request: request,
                decisionResolver: async (pending, ct) =>
                {
                    EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, pending, "pending", onProgress);
                    var resolved = await _interactiveApprovalResolver(pending, ct).ConfigureAwait(false);
                    string st = resolved is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession ? "approved" : "denied";
                    EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, pending, st, onProgress);
                    return resolved;
                },
                fallbackDecision: CodexApprovalDecision.Decline,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        // Headless pause: record pending approval so work-terminal --action attention surfaces it cleanly
        var pendingRecord = _coordinator.CreatePendingApproval(
            projectId: project.Id,
            taskId: task.Id,
            stepId: null,
            request: request,
            source: WorkApprovalSource.CodexNative);
        EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, pendingRecord, "pending", onProgress);
        _ = _store.SetWorkTaskStatus(task.Id, WorkTaskStatus.AwaitingApproval, "awaiting_approval", "Awaiting Codex native approval.");
        onPaused();
        return CodexApprovalDecision.Decline;
    }

    private void RecordGrantForCodexDecision(
        string projectId,
        string taskId,
        WorkCapability capability,
        string targetPath,
        CodexApprovalDecision decision,
        string requestIdKey)
    {
        string opId = $"codex_{requestIdKey}_{Guid.NewGuid():N}";
        switch (decision)
        {
            case CodexApprovalDecision.Accept:
                _ = _coordinator.FileTools.RecordGrant(
                    projectId, capability, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                    scopePath: targetPath, operationId: opId, taskId: taskId, reason: "Approved Codex action once");
                break;
            case CodexApprovalDecision.AcceptForSession:
                _ = _coordinator.FileTools.RecordGrant(
                    projectId, capability, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow,
                    scopePath: ".", taskId: taskId, reason: "Approved Codex action for project");
                break;
            case CodexApprovalDecision.Decline:
                _ = _coordinator.FileTools.RecordGrant(
                    projectId, capability, WorkGrantScopeKind.Once, WorkGrantDecision.Deny,
                    scopePath: targetPath, operationId: opId, taskId: taskId, reason: "Denied Codex action");
                break;
        }
    }

    private void EmitApprovalActivity(
        string projectId,
        string taskId,
        string threadId,
        string? turnId,
        string agentRunId,
        WorkApprovalRecord approval,
        string status,
        Action<WorkLiveStreamUpdate>? onProgress)
    {
        var saved = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
            Id: $"act_app_{approval.Id}",
            ProjectId: projectId,
            TaskId: taskId,
            ThreadId: threadId,
            TurnId: turnId,
            AgentRunId: agentRunId,
            SequenceOrder: 0,
            Kind: WorkActivityKind.Approval,
            Title: $"Codex approval ({WorkAgentRunner.FormatCliApprovalKind(approval)})",
            Summary: status,
            BodyText: approval.Reason ?? approval.Command ?? approval.GrantRoot ?? "",
            TargetPath: approval.GrantRoot,
            LinesAdded: 0,
            LinesRemoved: 0,
            Status: status,
            IsCollapsedByDefault: false,
            StagedChangeId: null,
            CommandRunId: null,
            ApprovalId: approval.Id,
            CreatedUtc: 0,
            UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        onProgress?.Invoke(new WorkLiveStreamUpdate(projectId, taskId, threadId, agentRunId, "approval", Activity: saved));
    }

    private async Task<CodexDynamicToolCallResult> HandleCodexDynamicToolCallAsync(
        WorkspaceProject project,
        WorkTask task,
        string threadId,
        string? turnId,
        WorkAgentRunRecord rootAgentRun,
        WorkExecutionPolicy policy,
        bool approvePlan,
        CodexApprovalDecision? parsedInlineDecision,
        string? inlineDecisionRaw,
        ArtifactToolExecutor artifactExecutor,
        IReadOnlyDictionary<string, ConnectorDynamicToolBinding>? connectorToolBindings,
        StringBuilder toolSummaryBuilder,
        CodexDynamicToolCallRequest request,
        Action onPaused,
        Action<WorkLiveStreamUpdate>? onProgress,
        CancellationToken cancellationToken)
    {
        if (!ArtifactToolExecutor.IsArtifactToolName(request.ToolName))
        {
            bool isPrivateThread = _store.GetThreadBinding(threadId)?.IsPrivate ?? false;
            if (ConnectorRuntimeManager.IsConnectorDynamicToolName(request.ToolName))
            {
                if (isPrivateThread)
                {
                    string isolatedOut = JsonSerializer.Serialize(new
                    {
                        ok = false,
                        errorCode = "private_thread_isolated",
                        errorMessage = OutboundContextAssembler.PrivateIsolationReason,
                        message = OutboundContextAssembler.PrivateIsolationReason
                    }, DocumentWorkerProtocol.JsonOptions);
                    return new CodexDynamicToolCallResult(isolatedOut, Success: false);
                }

                if (_connectorRuntime is not null)
                {
                    var connRes = await _connectorRuntime.ExecuteDynamicToolCallAsync(
                        projectId: project.Id,
                        taskId: task.Id,
                        threadId: threadId,
                        turnId: turnId,
                        policy: policy,
                        approvePlan: approvePlan,
                        inlineDecision: inlineDecisionRaw,
                        toolCall: new ChatToolCall(request.CallId, request.ToolName, request.ArgumentsJson),
                        prebuiltBindings: connectorToolBindings,
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    if (connRes.PausedForApproval)
                    {
                        if (connRes.PendingApproval is { } pendingApp)
                            EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, pendingApp, "pending", onProgress);
                        onPaused();
                        return new CodexDynamicToolCallResult(connRes.OutputJson, Success: false);
                    }

                    AppendLineCompact(toolSummaryBuilder, $"[{request.ToolName}] -> {(connRes.IsError ? "failed" : "completed")}");
                    return new CodexDynamicToolCallResult(connRes.OutputJson, Success: !connRes.IsError);
                }
            }

            string unsupportedOut = JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "unknown_tool",
                errorMessage = $"Unsupported Codex dynamic tool '{request.ToolName}'.",
                message = $"Unsupported Codex dynamic tool '{request.ToolName}'."
            }, DocumentWorkerProtocol.JsonOptions);
            return new CodexDynamicToolCallResult(unsupportedOut, Success: false);
        }

        string normName = request.ToolName.Trim().ToLowerInvariant();
        JsonDocument argsDoc;
        try
        {
            argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(request.ArgumentsJson) ? "{}" : request.ArgumentsJson);
            if (argsDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                argsDoc.Dispose();
                string badArgs = JsonSerializer.Serialize(new
                {
                    ok = false,
                    errorCode = "invalid_tool_arguments",
                    errorMessage = "Tool arguments must be a JSON object.",
                    message = "Tool arguments must be a JSON object."
                }, DocumentWorkerProtocol.JsonOptions);
                return new CodexDynamicToolCallResult(badArgs, Success: false);
            }
        }
        catch (JsonException jex)
        {
            string badJson = JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "invalid_tool_arguments",
                errorMessage = jex.Message,
                message = jex.Message
            }, DocumentWorkerProtocol.JsonOptions);
            return new CodexDynamicToolCallResult(badJson, Success: false);
        }

        using (argsDoc)
        {
            var argsRoot = argsDoc.RootElement;
            bool isMutating = ArtifactToolExecutor.IsMutatingArtifactToolCall(normName, argsRoot, _store);
            bool isExport = normName == "artifact_export";
            string scopedTargetRel = ".";

            // 1. Pre-validate scoped paths & explicit Deny grants before creating approvals or mutating state
            try
            {
                if (normName == "artifact_read")
                {
                    if (TryGetPropString(argsRoot, "path") is { Length: > 0 } readPath)
                        (_, _, scopedTargetRel) = artifactExecutor.ResolveAndAuthorizeScopedPath(readPath, WorkCapability.Read);
                    else if (TryGetPropString(argsRoot, "assetId") is { Length: > 0 } readAssetId)
                        _ = artifactExecutor.EnsureAssetNotReadDenied(readAssetId);
                }
                else if (normName == "artifact_revise")
                {
                    if (TryGetPropString(argsRoot, "sourcePath") is { Length: > 0 } srcPath)
                        (_, _, scopedTargetRel) = artifactExecutor.ResolveAndAuthorizeScopedPath(srcPath, WorkCapability.Read);
                    else if (TryGetPropString(argsRoot, "sourceAssetId") is { Length: > 0 } srcAssetId)
                        _ = artifactExecutor.EnsureAssetNotReadDenied(srcAssetId);
                }
                else if (isExport)
                {
                    string? outPath = TryGetPropString(argsRoot, "outputPath") ?? TryGetPropString(argsRoot, "destinationPath");
                    if (!string.IsNullOrWhiteSpace(outPath))
                        (_, _, scopedTargetRel) = artifactExecutor.ResolveAndAuthorizeScopedPath(outPath, WorkCapability.Write);
                }
            }
            catch (WorkspaceException wex)
            {
                string errJson = JsonSerializer.Serialize(new
                {
                    ok = false,
                    errorCode = wex.ErrorCode,
                    errorMessage = wex.Message,
                    message = wex.Message
                }, DocumentWorkerProtocol.JsonOptions);
                return new CodexDynamicToolCallResult(errJson, Success: false);
            }

            // 2. Enforce PlanFirst on mutating artifact tools
            if (policy == WorkExecutionPolicy.PlanFirst && isMutating && !approvePlan)
            {
                if (parsedInlineDecision == CodexApprovalDecision.Decline)
                {
                    string deniedJson = JsonSerializer.Serialize(new
                    {
                        ok = false,
                        errorCode = "permission_denied",
                        errorMessage = $"Plan approval denied for '{normName}'.",
                        message = $"Plan approval denied for '{normName}'."
                    }, DocumentWorkerProtocol.JsonOptions);
                    return new CodexDynamicToolCallResult(deniedJson, Success: false);
                }

                if (parsedInlineDecision is not (CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession))
                {
                    var (pausedStep, _) = _store.AddWorkStep(task.Id, new WorkStepDraft(
                        Title: $"Artifact action: {normName}",
                        Kind: WorkStepKind.Write,
                        TargetPath: scopedTargetRel,
                        Description: $"[paused_artifact_tool:{normName}] {request.ArgumentsJson}"));

                    var planApprovalReq = new CodexApprovalRequest(
                        RequestIdKey: $"plan:codex_art:{task.Id}:{request.CallId}",
                        Kind: CodexApprovalKind.FileChange,
                        ThreadId: threadId,
                        TurnId: turnId ?? "",
                        ItemId: request.CallId,
                        Command: null,
                        WorkingDirectory: project.RootPath,
                        Reason: $"Approve Work plan before executing '{normName}'.",
                        GrantRoot: scopedTargetRel);

                    var pendingPlan = _coordinator.CreatePendingApproval(
                        projectId: project.Id,
                        taskId: task.Id,
                        stepId: pausedStep.Id,
                        request: planApprovalReq,
                        source: WorkApprovalSource.ProviderTool);
                    EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, pendingPlan, "pending", onProgress);
                    _ = _store.SetWorkTaskStatus(task.Id, WorkTaskStatus.AwaitingApproval, "awaiting_plan_approval", $"Awaiting plan approval before '{normName}'.");
                    onPaused();

                    string pauseJson = JsonSerializer.Serialize(new
                    {
                        ok = false,
                        errorCode = "plan_approval_required",
                        errorMessage = $"Paused awaiting plan approval before executing '{normName}'.",
                        message = $"Paused awaiting plan approval before executing '{normName}'."
                    }, DocumentWorkerProtocol.JsonOptions);
                    return new CodexDynamicToolCallResult(pauseJson, Success: false);
                }
            }

            // 3. Enforce AskBeforeEditsAndCommands on artifact_export
            if (policy == WorkExecutionPolicy.AskBeforeEditsAndCommands && isExport && !string.IsNullOrWhiteSpace(project.RootPath))
            {
                var grantCheck = _coordinator.FileTools.CheckGrant(project.Id, WorkCapability.Write, scopedTargetRel, taskId: task.Id);
                if (!grantCheck.Allowed)
                {
                    if (parsedInlineDecision == CodexApprovalDecision.Decline)
                    {
                        string deniedJson = JsonSerializer.Serialize(new
                        {
                            ok = false,
                            errorCode = "permission_denied",
                            errorMessage = $"Write approval denied for '{scopedTargetRel}'.",
                            message = $"Write approval denied for '{scopedTargetRel}'."
                        }, DocumentWorkerProtocol.JsonOptions);
                        return new CodexDynamicToolCallResult(deniedJson, Success: false);
                    }

                    if (parsedInlineDecision is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession)
                    {
                        RecordGrantForCodexDecision(project.Id, task.Id, WorkCapability.Write, scopedTargetRel, parsedInlineDecision.Value, request.CallId);
                    }
                    else if (_interactiveApprovalResolver is not null)
                    {
                        var writeReq = new CodexApprovalRequest(
                            RequestIdKey: $"write:codex_art:{request.CallId}",
                            Kind: CodexApprovalKind.FileChange,
                            ThreadId: threadId,
                            TurnId: turnId ?? "",
                            ItemId: request.CallId,
                            Command: null,
                            WorkingDirectory: project.RootPath,
                            Reason: $"Export artifact to '{scopedTargetRel}'.",
                            GrantRoot: scopedTargetRel);
                        var pendingWrite = _coordinator.CreatePendingApproval(project.Id, task.Id, null, writeReq, WorkApprovalSource.ProviderTool);
                        EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, pendingWrite, "pending", onProgress);
                        var interactiveDec = await _interactiveApprovalResolver(pendingWrite, cancellationToken).ConfigureAwait(false);
                        string st = interactiveDec is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession ? "approved" : "denied";
                        EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, pendingWrite, st, onProgress);
                        RecordGrantForCodexDecision(project.Id, task.Id, WorkCapability.Write, scopedTargetRel, interactiveDec, request.CallId);
                        if (interactiveDec is not (CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession))
                        {
                            string deniedJson = JsonSerializer.Serialize(new
                            {
                                ok = false,
                                errorCode = "permission_denied",
                                errorMessage = $"Write approval denied for '{scopedTargetRel}'.",
                                message = $"Write approval denied for '{scopedTargetRel}'."
                            }, DocumentWorkerProtocol.JsonOptions);
                            return new CodexDynamicToolCallResult(deniedJson, Success: false);
                        }
                    }
                    else
                    {
                        var (pausedExportStep, _) = _store.AddWorkStep(task.Id, new WorkStepDraft(
                            Title: $"Export artifact to {scopedTargetRel}",
                            Kind: WorkStepKind.Write,
                            TargetPath: scopedTargetRel,
                            Description: $"[paused_artifact_tool:{normName}] {request.ArgumentsJson}"));
                        var writeReq = new CodexApprovalRequest(
                            RequestIdKey: $"write:codex_art:{request.CallId}",
                            Kind: CodexApprovalKind.FileChange,
                            ThreadId: threadId,
                            TurnId: turnId ?? "",
                            ItemId: request.CallId,
                            Command: null,
                            WorkingDirectory: project.RootPath,
                            Reason: $"Approve write access to export '{scopedTargetRel}'.",
                            GrantRoot: scopedTargetRel);
                        var pendingWrite = _coordinator.CreatePendingApproval(project.Id, task.Id, pausedExportStep.Id, writeReq, WorkApprovalSource.ProviderTool);
                        EmitApprovalActivity(project.Id, task.Id, threadId, turnId, rootAgentRun.Id, pendingWrite, "pending", onProgress);
                        _ = _store.SetWorkTaskStatus(task.Id, WorkTaskStatus.AwaitingApproval, "awaiting_approval", $"Awaiting write approval for '{scopedTargetRel}'.");
                        onPaused();

                        string pauseJson = JsonSerializer.Serialize(new
                        {
                            ok = false,
                            errorCode = "write_approval_required",
                            errorMessage = $"Paused awaiting write approval for '{scopedTargetRel}'.",
                            message = $"Paused awaiting write approval for '{scopedTargetRel}'."
                        }, DocumentWorkerProtocol.JsonOptions);
                        return new CodexDynamicToolCallResult(pauseJson, Success: false);
                    }
                }
            }

            // 4. Execute artifact tool via ArtifactToolExecutor
            var (execStep, _) = _store.AddWorkStep(task.Id, new WorkStepDraft(
                Title: $"Artifact tool: {normName}",
                Kind: isMutating ? WorkStepKind.Write : WorkStepKind.Read,
                TargetPath: scopedTargetRel,
                Description: $"Codex dynamic tool '{normName}'"));

            var outcome = await artifactExecutor.ExecuteAsync(
                new ChatToolCall(request.CallId, normName, request.ArgumentsJson),
                cancellationToken).ConfigureAwait(false);

            string effectiveTarget = outcome.ScopedRelativePath ?? outcome.Artifact?.FileName ?? scopedTargetRel;
            string statusStr = outcome.IsError ? "failed" : "completed";
            bool suppressMutatingEditNoise = normName is "artifact_create" or "artifact_revise" or "artifact_annotate" or "artifact_export";

            AppendLineCompact(toolSummaryBuilder, $"[{normName}] {effectiveTarget} -> {statusStr}");
            if (!outcome.IsError)
                CompleteStepBestEffort(execStep.Id, $"Completed '{normName}' ({effectiveTarget}).");

            if (!suppressMutatingEditNoise || outcome.IsError)
            {
                var savedAct = _store.UpsertWorkActivityItem(new WorkActivityItemRecord(
                    Id: $"act_cdx_art_{request.CallId}_{Guid.NewGuid():N}",
                    ProjectId: project.Id,
                    TaskId: task.Id,
                    ThreadId: threadId,
                    TurnId: turnId,
                    AgentRunId: rootAgentRun.Id,
                    SequenceOrder: 0,
                    Kind: outcome.IsError ? WorkActivityKind.Notice : WorkActivityKind.Read,
                    Title: outcome.Card?.ActionLabel ?? $"Artifact {normName}",
                    Summary: outcome.Card?.Summary ?? statusStr,
                    BodyText: TruncateOneLine(outcome.OutputJson, 400),
                    TargetPath: effectiveTarget,
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Status: statusStr,
                    IsCollapsedByDefault: true,
                    StagedChangeId: null,
                    CommandRunId: null,
                    ApprovalId: null,
                    CreatedUtc: 0,
                    UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

                onProgress?.Invoke(new WorkLiveStreamUpdate(project.Id, task.Id, threadId, rootAgentRun.Id, "activity", Activity: savedAct));
            }

            return new CodexDynamicToolCallResult(outcome.OutputJson, Success: !outcome.IsError);
        }
    }

    private void CompleteStepBestEffort(string stepId, string summary)
    {
        try
        {
            _store.CompleteArtifactWorkStep(stepId, summary);
        }
        catch
        {
        }
    }

    private void TrySyncCodexArtifactCardBestEffort(
        WorkspaceProject project,
        string taskId,
        string threadId,
        string? turnId,
        string agentRunId,
        string relPath)
    {
        if (string.IsNullOrWhiteSpace(project.RootPath) || string.IsNullOrWhiteSpace(relPath))
            return;

        string ext = Path.GetExtension(relPath).ToLowerInvariant();
        if (ext is not (".docx" or ".xlsx" or ".pptx" or ".pdf" or ".md" or ".markdown" or ".csv" or ".tsv" or ".json" or ".jsonl" or ".xml" or ".yaml" or ".yml" or ".toml" or ".txt" or ".cs"))
            return;

        try
        {
            var (_, fullPath) = WorkFileTools.ResolveWorkScopedPath(project.RootPath, relPath, allowRootItself: false);
            if (!File.Exists(fullPath))
                return;

            byte[] bytes = File.ReadAllBytes(fullPath);
            string fname = Path.GetFileName(fullPath);
            if (!ArtifactFormatters.TryDetectArtifactFormat(fname, "", bytes, out var format))
                return;

            var existing = _store.ListArtifacts(projectId: project.Id, threadId: threadId)
                .FirstOrDefault(a => a.SourcePath is not null && ScopedFileExplorer.PathsEqual(a.SourcePath, fullPath));

            ArtifactRecord art;
            ArtifactRevisionRecord rev;
            string actionLabel;
            if (existing is null)
            {
                (art, rev) = _store.CreateArtifact(
                    format: format,
                    title: Path.GetFileNameWithoutExtension(fname),
                    fileName: fname,
                    bytes: bytes,
                    authorKind: ArtifactAuthorKind.WorkAgent,
                    authorLabel: "Codex Work Agent",
                    operationKind: "create",
                    changeSummary: $"Created '{relPath}' during Codex Work turn.",
                    projectId: project.Id,
                    threadId: threadId,
                    taskId: taskId,
                    turnId: turnId,
                    agentRunId: agentRunId,
                    sourcePath: fullPath);
                actionLabel = $"Created {ArtifactFormatters.FormatBadgeLabel(format)} · v1";
            }
            else
            {
                (art, rev) = _store.AddArtifactRevision(
                    artifactId: existing.Id,
                    bytes: bytes,
                    authorKind: ArtifactAuthorKind.WorkAgent,
                    authorLabel: "Codex Work Agent",
                    operationKind: "revise",
                    changeSummary: $"Updated '{relPath}' during Codex Work turn.",
                    turnId: turnId,
                    agentRunId: agentRunId);
                actionLabel = $"Revised {ArtifactFormatters.FormatBadgeLabel(format)} · v{rev.RevisionNumber}";
            }

            _ = _store.AddConversationArtifactCard(
                threadId: threadId,
                artifact: art,
                revision: rev,
                actionLabel: actionLabel,
                summary: rev.ChangeSummary,
                turnId: turnId,
                projectId: project.Id,
                taskId: taskId,
                agentRunId: agentRunId);
        }
        catch
        {
        }
    }

    private static string ExtractReasoningItemText(JsonElement itemEl)
    {
        var sb = new StringBuilder();
        if (itemEl.TryGetProperty("summary", out var summaryEl))
        {
            if (summaryEl.ValueKind == JsonValueKind.String)
            {
                sb.Append(summaryEl.GetString());
            }
            else if (summaryEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in summaryEl.EnumerateArray())
                {
                    if (p.ValueKind == JsonValueKind.String)
                        sb.AppendLine(p.GetString());
                    else if (TryGetPropString(p, "text") is { Length: > 0 } t)
                        sb.AppendLine(t);
                }
            }
        }

        if (sb.Length == 0 && TryGetPropString(itemEl, "text") is { Length: > 0 } rawText)
            sb.Append(rawText);

        return sb.ToString().Trim();
    }

    private static (string RelPath, string DiffText, int Added, int Removed) ExtractFileChangeDetails(
        WorkspaceProject project,
        JsonElement itemEl)
    {
        string relPath = TryGetPropString(itemEl, "path") ?? "workspace-file";
        string diffText = TryGetPropString(itemEl, "diff") ?? "";
        int added = 0;
        int removed = 0;

        if (itemEl.TryGetProperty("changes", out var changesEl) &&
            changesEl.ValueKind == JsonValueKind.Array &&
            changesEl.GetArrayLength() > 0)
        {
            var first = changesEl[0];
            relPath = TryGetPropString(first, "path") ?? relPath;
            diffText = TryGetPropString(first, "diff") ?? diffText;
        }

        if (itemEl.TryGetProperty("linesAdded", out var la) && la.ValueKind == JsonValueKind.Number && la.TryGetInt32(out int parsedA))
            added = parsedA;
        if (itemEl.TryGetProperty("linesRemoved", out var lr) && lr.ValueKind == JsonValueKind.Number && lr.TryGetInt32(out int parsedR))
            removed = parsedR;

        if (added == 0 && removed == 0 && !string.IsNullOrEmpty(diffText))
        {
            foreach (string line in diffText.Split('\n'))
            {
                if (line.StartsWith('+') && !line.StartsWith("+++", StringComparison.Ordinal))
                    added++;
                else if (line.StartsWith('-') && !line.StartsWith("---", StringComparison.Ordinal))
                    removed++;
            }
        }

        if (!string.IsNullOrWhiteSpace(project.RootPath))
        {
            try
            {
                var (root, resolved) = WorkFileTools.ResolveWorkScopedPath(project.RootPath, relPath, allowRootItself: false);
                relPath = ScopedFileExplorer.ToNormalizedRelativePath(root, resolved);
            }
            catch
            {
            }
        }

        return (relPath, diffText, added, removed);
    }

    private static string? TryGetPropString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var prop) &&
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static string TruncateOneLine(string text, int maxLen)
    {
        string single = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= maxLen ? single : single[..(maxLen - 3)] + "...";
    }

    private static void AppendLineCompact(StringBuilder sb, string line)
    {
        if (sb.Length > 0)
            sb.AppendLine();
        sb.Append(line);
    }

    private static int EstimateTokens(string? text) =>
        string.IsNullOrEmpty(text) ? 8 : Math.Max(4, (Encoding.UTF8.GetByteCount(text) + 3) / 4);
}
