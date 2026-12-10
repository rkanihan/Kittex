using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kittex.Core;

public sealed record ChatInProgressArtifactTurnRequest(
    string ThreadId,
    string AssistantTurnId,
    ChatConnection Connection,
    IReadOnlyList<ChatTurn> OutboundHistory,
    IChatProvider? FallbackChatProvider = null,
    IWorkModelProvider? ModelProviderOverride = null,
    string? ProjectId = null,
    IReadOnlyList<ChatAttachment>? TurnAttachments = null,
    IReadOnlyList<string>? AssetIds = null,
    IReadOnlyList<string>? LibraryItemIds = null,
    string? TargetArtifactId = null,
    string? SelectionAnchor = null,
    string? SelectedText = null,
    int MaxToolIterations = 12,
    bool EnableAutomationTools = false);

public sealed record ChatArtifactTurnRequest(
    string ThreadId,
    string Prompt,
    ChatConnection? Connection = null,
    string? ConnectionId = null,
    string? ProjectId = null,
    IReadOnlyList<ChatAttachment>? Attachments = null,
    IReadOnlyList<string>? AttachmentPaths = null,
    IReadOnlyList<string>? AssetIds = null,
    IReadOnlyList<string>? LibraryItemIds = null,
    string? TargetArtifactId = null,
    string? SelectionAnchor = null,
    string? SelectedText = null,
    IWorkModelProvider? ModelProviderOverride = null,
    int MaxToolIterations = 12,
    bool EnableAutomationTools = false);

public sealed record ChatArtifactTurnResult(
    string ThreadId,
    string UserTurnId,
    string AssistantTurnId,
    string AssistantText,
    IReadOnlyList<ChatToolCall> ToolCallsExecuted,
    IReadOnlyList<ConversationArtifactCard> ArtifactCards,
    TokenUsage? Usage);

public sealed record ArtifactToolCallOutcome(
    string OutputJson,
    bool IsError,
    ArtifactRecord? Artifact = null,
    ArtifactRevisionRecord? Revision = null,
    ConversationArtifactCard? Card = null,
    string? ScopedRelativePath = null);

public sealed class ChatArtifactCoordinator : IAsyncDisposable, IDisposable
{
    public const string ArtifactNoSandboxLinksInstruction =
        "Never emit fake or inaccessible download URLs such as sandbox:/mnt/data/..., attachment://..., or local file:// links. When you create, revise, or export an artifact, Kittex automatically attaches an interactive artifact card in the conversation that opens directly in Preview.";

    private static readonly Regex MarkdownSandboxLinkRegex = new(
        @"\[(?<label>[^\]]*)\]\(\s*(?:<(?<uri>[\x00-\x20]*(?:(?:sandbox|attachment|file):|/mnt/data/)[^>\r\n]+)>|(?<uri>(?:(?:sandbox|attachment|file):|/mnt/data/)(?:[^\s\(\)]|\([^\s\(\)]*\))+))\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BareSandboxUriRegex = new(
        @"(?<!\w)(?:(?:sandbox|attachment|file):/{0,3}|/mnt/data/)(?:[^\s\(\)\]>""'`]|\([^\s\(\)\]>""'`]*\))+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly WorkspaceStore _workspaceStore;
    private readonly ChatStore _chatStore;
    private readonly DocumentWorkerClient _worker;
    private readonly DocumentIngestionService _ingestion;
    private readonly ConnectorRuntimeManager? _connectorRuntime;
    private readonly Lock _automationInitGate = new();
    private M8AutomationRuntime? _automationRuntime;
    private bool _ownsAutomationRuntime;
    private readonly HttpClient _httpClient;
    private readonly Func<string, string?> _readApiKey;
    private readonly bool _ownsWorker;
    private readonly bool _ownsHttpClient;
    private int _disposed;

    public ChatArtifactCoordinator(
        WorkspaceStore workspaceStore,
        ChatStore chatStore,
        DocumentWorkerClient? worker = null,
        HttpClient? httpClient = null,
        Func<string, string?>? readApiKey = null,
        ConnectorRuntimeManager? connectorRuntime = null,
        M8AutomationRuntime? automationRuntime = null,
        bool ownsAutomationRuntime = false)
    {
        ArgumentNullException.ThrowIfNull(workspaceStore);
        ArgumentNullException.ThrowIfNull(chatStore);

        _workspaceStore = workspaceStore;
        _chatStore = chatStore;
        _connectorRuntime = connectorRuntime;
        _automationRuntime = automationRuntime;
        _ownsAutomationRuntime = automationRuntime is not null && ownsAutomationRuntime;
        if (worker is null)
        {
            _worker = DocumentIngestionService.Shared.Worker;
            _ingestion = DocumentIngestionService.Shared;
            _ownsWorker = false;
        }
        else
        {
            _worker = worker;
            _ingestion = new DocumentIngestionService(worker, ownsWorker: false);
            _ownsWorker = false;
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

        _readApiKey = readApiKey ?? (static _ => null);
    }

    public DocumentWorkerClient Worker => _worker;

    public DocumentIngestionService Ingestion => _ingestion;

    public ConnectorRuntimeManager? ConnectorRuntime => _connectorRuntime;

    public M8AutomationRuntime? AutomationRuntime => _automationRuntime;

    private M8AutomationRuntime GetOrCreateAutomationRuntime()
    {
        lock (_automationInitGate)
        {
            if (_automationRuntime is null)
            {
                _automationRuntime = new M8AutomationRuntime(
                    store: _workspaceStore,
                    coordinator: null,
                    httpClient: _httpClient,
                    readApiKey: _readApiKey);
                _ownsAutomationRuntime = true;
            }

            return _automationRuntime;
        }
    }

    public static bool IsSandboxOrLocalArtifactUri(string? rawUri, out string? fileNameHint)
    {
        fileNameHint = null;
        if (string.IsNullOrWhiteSpace(rawUri))
            return false;

        string trimmed = TrimAsciiControlAndDelimiters(rawUri);
        string? remainder = null;

        if (trimmed.StartsWith("sandbox:", StringComparison.OrdinalIgnoreCase))
            remainder = trimmed["sandbox:".Length..];
        else if (trimmed.StartsWith("attachment:", StringComparison.OrdinalIgnoreCase))
            remainder = trimmed["attachment:".Length..];
        else if (trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            remainder = trimmed["file:".Length..];
        else if (trimmed.StartsWith("/mnt/data/", StringComparison.OrdinalIgnoreCase))
            remainder = trimmed;

        if (remainder is null)
            return false;

        int queryOrFrag = remainder.IndexOfAny(['?', '#']);
        if (queryOrFrag >= 0)
            remainder = remainder[..queryOrFrag];

        try
        {
            remainder = Uri.UnescapeDataString(remainder);
        }
        catch (UriFormatException)
        {
        }

        string normalized = remainder.Replace('\\', '/').TrimEnd('/');
        int lastSlash = normalized.LastIndexOf('/');
        string candidateName = lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
        candidateName = candidateName.Trim().TrimEnd('.', ',', ';', ':');
        if (!string.IsNullOrWhiteSpace(candidateName))
            fileNameHint = candidateName;

        return true;
    }

    private static string TrimAsciiControlAndDelimiters(string value)
    {
        ReadOnlySpan<char> span = value.AsSpan();
        int start = 0;
        int end = span.Length - 1;
        while (start <= end && (span[start] <= 0x20 || span[start] is '<' or '>'))
            start++;
        while (end >= start && (span[end] <= 0x20 || span[end] is '<' or '>'))
            end--;
        return start > end ? string.Empty : span[start..(end + 1)].ToString();
    }

    public static ConversationArtifactCard? MatchArtifactCardForSandboxUri(
        string? rawUri,
        IEnumerable<ConversationArtifactCard>? cards)
    {
        if (cards is null)
            return null;

        var list = cards as IReadOnlyList<ConversationArtifactCard> ?? cards.ToList();
        if (list.Count == 0)
            return null;

        if (IsSandboxOrLocalArtifactUri(rawUri, out string? hint) && !string.IsNullOrWhiteSpace(hint))
        {
            var exactFile = list.LastOrDefault(c =>
                string.Equals(c.FileName, hint, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFileName(c.FileName), hint, StringComparison.OrdinalIgnoreCase));
            if (exactFile is not null)
                return exactFile;

            string hintStem = Path.GetFileNameWithoutExtension(hint);
            string hintExt = Path.GetExtension(hint);
            if (!string.IsNullOrWhiteSpace(hintStem))
            {
                var stemMatch = list.LastOrDefault(c =>
                    string.Equals(Path.GetFileNameWithoutExtension(c.FileName), hintStem, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.Title, hintStem, StringComparison.OrdinalIgnoreCase));
                if (stemMatch is not null)
                    return stemMatch;
            }

            if (!string.IsNullOrWhiteSpace(hintExt))
            {
                var extMatch = list.LastOrDefault(c =>
                    string.Equals(Path.GetExtension(c.FileName), hintExt, StringComparison.OrdinalIgnoreCase));
                if (extMatch is not null)
                    return extMatch;
            }
        }

        return list[^1];
    }

    public static string RewriteOrStripSandboxLinks(
        string? markdownText,
        IReadOnlyList<ConversationArtifactCard>? turnCards = null)
    {
        if (string.IsNullOrEmpty(markdownText))
            return markdownText ?? "";

        string rewritten = MarkdownSandboxLinkRegex.Replace(markdownText, match =>
        {
            string label = match.Groups["label"].Value.Trim();
            string uri = match.Groups["uri"].Value.Trim();
            IsSandboxOrLocalArtifactUri(uri, out string? hint);
            var matchedCard = MatchArtifactCardForSandboxUri(uri, turnCards);

            if (string.IsNullOrWhiteSpace(label) || IsSandboxOrLocalArtifactUri(label, out _))
            {
                return matchedCard?.FileName ?? hint ?? matchedCard?.Title ?? "artifact";
            }

            return label;
        });

        rewritten = BareSandboxUriRegex.Replace(rewritten, match =>
        {
            string uri = match.Value.TrimEnd('.', ',', ';', ':');
            string trailing = match.Value[uri.Length..];
            IsSandboxOrLocalArtifactUri(uri, out string? hint);
            var matchedCard = MatchArtifactCardForSandboxUri(uri, turnCards);
            string replacement = matchedCard?.FileName ?? hint ?? matchedCard?.Title ?? "artifact";
            return replacement + trailing;
        });

        return rewritten;
    }

    public async Task<ChatArtifactTurnResult> RunTurnAsync(
        ChatArtifactTurnRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.ThreadId))
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");

        string threadId = request.ThreadId.Trim();
        if (!_chatStore.ListThreads().Any(t => string.Equals(t.Id, threadId, StringComparison.Ordinal)))
            throw new WorkspaceNotFoundException("thread_not_found", $"Thread '{threadId}' was not found.");

        ChatConnection connection = ResolveConnection(request.Connection, request.ConnectionId);
        string? projectId = ResolveProjectId(threadId, request.ProjectId);

        // Finalize any dangling streaming turn on this thread so one_stream_per_thread never conflicts
        foreach (var dangling in _chatStore.GetTurns(threadId).Where(static t => t.Status == "streaming"))
        {
            try { _chatStore.UpdateReply(dangling.Id, dangling.Text ?? "", "interrupted", dangling.Usage); } catch { }
        }

        // Validate & stage any explicit attachment paths or inline attachments onto the thread
        var stagedAttachments = new List<ChatAttachment>();
        if (request.AttachmentPaths is { Count: > 0 })
        {
            foreach (string rawPath in request.AttachmentPaths)
            {
                if (string.IsNullOrWhiteSpace(rawPath)) continue;
                var validated = await ChatAttachmentValidator.ValidateFileAsync(rawPath.Trim(), cancellationToken).ConfigureAwait(false);
                if (!validated.IsValid || validated.Attachment is null)
                    throw new WorkspaceValidationException("invalid_attachment", validated.Error ?? $"Invalid attachment '{rawPath}'.");
                stagedAttachments.Add(_chatStore.AddDraftAttachment(threadId, validated.Attachment));
            }
        }

        if (request.Attachments is { Count: > 0 })
        {
            foreach (var att in request.Attachments)
            {
                byte[] bytes = await att.ReadBytesAsync(cancellationToken).ConfigureAwait(false);
                var validated = ChatAttachmentValidator.Validate(att.FileName, bytes);
                if (!validated.IsValid || validated.Attachment is null)
                    throw new WorkspaceValidationException("invalid_attachment", validated.Error ?? $"Invalid attachment '{att.FileName}'.");
                stagedAttachments.Add(_chatStore.AddDraftAttachment(threadId, validated.Attachment));
            }
        }

        string effectivePrompt = request.Prompt ?? "";
        var assistantTurn = _chatStore.BeginReply(threadId, effectivePrompt, connection);
        var allTurns = _chatStore.GetTurns(threadId);
        string userTurnId = allTurns.LastOrDefault(static t => t.Role == "user")?.Id ?? "";
        var promptHistory = _chatStore.GetPromptHistory(threadId);

        var latestUserTurn = promptHistory.LastOrDefault(static t => t.Role == "user");
        IReadOnlyList<ChatAttachment> turnAttachments = latestUserTurn is { Attachments.Count: > 0 }
            ? latestUserTurn.Attachments.ToArray()
            : stagedAttachments;

        var outboundHistory = ChatContextInspector.PrepareHistory(connection, promptHistory);
        var executedTools = new List<ChatToolCall>();
        var textSb = new StringBuilder();
        TokenUsage? finalUsage = null;

        try
        {
            var inProgressReq = new ChatInProgressArtifactTurnRequest(
                ThreadId: threadId,
                AssistantTurnId: assistantTurn.Id,
                Connection: connection,
                OutboundHistory: outboundHistory,
                FallbackChatProvider: connection.Provider == "local" ? new ScriptedChatProvider() : null,
                ModelProviderOverride: request.ModelProviderOverride,
                ProjectId: projectId,
                TurnAttachments: turnAttachments,
                AssetIds: request.AssetIds,
                LibraryItemIds: request.LibraryItemIds,
                TargetArtifactId: request.TargetArtifactId,
                SelectionAnchor: request.SelectionAnchor,
                SelectedText: request.SelectedText,
                MaxToolIterations: request.MaxToolIterations,
                EnableAutomationTools: request.EnableAutomationTools);

            await foreach (var ev in ExecuteInProgressReplyAsync(inProgressReq, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(ev.Delta))
                    textSb.Append(ev.Delta);
                if (ev.ToolCall is not null)
                    executedTools.Add(ev.ToolCall);
                if (ev.Usage is not null)
                {
                    finalUsage = new TokenUsage(
                        ev.Usage.InputTokens ?? finalUsage?.InputTokens,
                        ev.Usage.OutputTokens ?? finalUsage?.OutputTokens);
                }
            }

            string finalText = textSb.ToString();
            _chatStore.UpdateReply(assistantTurn.Id, finalText, "complete", finalUsage);
            var cards = _workspaceStore.ListConversationArtifactCards(threadId: threadId, turnId: assistantTurn.Id);

            return new ChatArtifactTurnResult(
                ThreadId: threadId,
                UserTurnId: userTurnId,
                AssistantTurnId: assistantTurn.Id,
                AssistantText: finalText,
                ToolCallsExecuted: executedTools,
                ArtifactCards: cards,
                Usage: finalUsage);
        }
        catch (OperationCanceledException)
        {
            try { _chatStore.UpdateReply(assistantTurn.Id, textSb.ToString(), "interrupted", finalUsage); } catch { }
            throw;
        }
        catch
        {
            try { _chatStore.UpdateReply(assistantTurn.Id, textSb.ToString(), "failed", finalUsage); } catch { }
            throw;
        }
    }

    public async IAsyncEnumerable<StreamEvent> ExecuteInProgressReplyAsync(
        ChatInProgressArtifactTurnRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var binding = _workspaceStore.GetThreadBinding(request.ThreadId);
        bool isPrivate = binding?.IsPrivate ?? false;
        string? projectId = ResolveProjectId(request.ThreadId, request.ProjectId);
        WorkspaceProject? project = !string.IsNullOrWhiteSpace(projectId) ? _workspaceStore.GetProject(projectId!) : null;

        var latestUserTurn = request.OutboundHistory.LastOrDefault(static t => t.Role == "user");
        string userPrompt = latestUserTurn?.Text ?? "";
        var effectiveAttachments = request.TurnAttachments is { Count: > 0 }
            ? request.TurnAttachments
            : (latestUserTurn?.Attachments is { Count: > 0 } turnAtts ? turnAtts.ToArray() : []);

        var preparedOutboundHistory = ChatContextInspector.PrepareHistory(request.Connection, request.OutboundHistory);

        // 1. Local provider: preserve exact ScriptedChatProvider behavior for /disconnect and plain non-artifact demo prompts
        if (string.Equals(request.Connection.Provider, "local", StringComparison.OrdinalIgnoreCase) &&
            !(request.EnableAutomationTools && request.ModelProviderOverride is not null))
        {
            bool isDisconnect = string.Equals(userPrompt.Trim(), ScriptedChatProvider.DisconnectPrompt, StringComparison.OrdinalIgnoreCase);
            bool shouldRunArtifactPipeline = !isDisconnect && ShouldHandleLocalTurnWithArtifacts(
                userPrompt,
                effectiveAttachments,
                request.AssetIds,
                request.LibraryItemIds,
                request.TargetArtifactId);

            if (!shouldRunArtifactPipeline)
            {
                var scriptedFallback = request.FallbackChatProvider ?? new ScriptedChatProvider();
                await foreach (var chunk in scriptedFallback.StreamAsync(request.Connection, preparedOutboundHistory, cancellationToken).ConfigureAwait(false))
                {
                    yield return chunk;
                }
                yield break;
            }

            string localReply = await ArtifactTurnPlanner.ExecuteLocalChatArtifactTurnAsync(
                store: _workspaceStore,
                chatStore: _chatStore,
                ingestion: _ingestion,
                worker: _worker,
                project: project,
                isPrivateThread: isPrivate,
                threadId: request.ThreadId,
                turnId: request.AssistantTurnId,
                userPrompt: userPrompt,
                attachments: effectiveAttachments,
                assetIds: request.AssetIds,
                libraryItemIds: request.LibraryItemIds,
                targetArtifactId: request.TargetArtifactId,
                selectionAnchor: request.SelectionAnchor,
                selectedText: request.SelectedText,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // Stream in responsive chunks
            const int chunkSize = 96;
            for (int offset = 0; offset < localReply.Length; offset += chunkSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string slice = localReply.Substring(offset, Math.Min(chunkSize, localReply.Length - offset));
                yield return new StreamEvent(slice);
            }

            long estIn = Math.Max(8, (Encoding.UTF8.GetByteCount(userPrompt) + 3) / 4);
            long estOut = Math.Max(8, (Encoding.UTF8.GetByteCount(localReply) + 3) / 4);
            yield return new StreamEvent("", new TokenUsage(estIn, estOut));
            yield break;
        }

        // 2. Build ingested structured context for all 8 non-image attachment families, AssetIds, LibraryItemIds, and TargetArtifactId
        var capabilities = ChatContextInspector.GetCapabilities(request.Connection);
        string extraIngestedContext = await BuildSupplementalIngestedContextAsync(
            project: project,
            capabilities: capabilities,
            attachments: effectiveAttachments,
            assetIds: request.AssetIds,
            libraryItemIds: request.LibraryItemIds,
            targetArtifactId: request.TargetArtifactId,
            selectionAnchor: request.SelectionAnchor,
            selectedText: request.SelectedText,
            cancellationToken: cancellationToken,
            threadId: request.ThreadId,
            isPrivateThread: isPrivate).ConfigureAwait(false);

        var enrichedHistory = preparedOutboundHistory.ToArray();
        if (!string.IsNullOrWhiteSpace(extraIngestedContext) && enrichedHistory.Length > 0 && enrichedHistory[^1].Role == "user")
        {
            var last = enrichedHistory[^1];
            enrichedHistory[^1] = last with
            {
                Text = string.IsNullOrWhiteSpace(last.Text)
                    ? extraIngestedContext
                    : $"{extraIngestedContext}\n\n{last.Text}"
            };
        }

        // 3. Resolve IWorkModelProvider if tool-capable; otherwise fall back to IChatProvider.StreamAsync
        bool explicitlyNoTools = string.Equals(request.Connection.Provider, "compatible", StringComparison.OrdinalIgnoreCase) &&
                                 request.Connection.Capabilities is { Tools: false };

        IWorkModelProvider? workProvider = request.ModelProviderOverride
            ?? (request.FallbackChatProvider as IWorkModelProvider)
            ?? (request.FallbackChatProvider is null ? TryCreateDefaultWorkProvider(request.Connection) : null);

        if (workProvider is null || explicitlyNoTools)
        {
            var chatProvider = request.FallbackChatProvider ?? CreateDefaultChatProvider(request.Connection);
            await foreach (var ev in chatProvider.StreamAsync(request.Connection, enrichedHistory, cancellationToken).ConfigureAwait(false))
            {
                yield return ev;
            }
            yield break;
        }

        // 4. Multi-turn tool-capable Chat loop via IWorkModelProvider + ArtifactToolSchemas.All
        var messages = new List<WorkConversationMessage>(enrichedHistory.Length);
        foreach (var turn in enrichedHistory)
        {
            messages.Add(new WorkConversationMessage(turn.Role, turn.Text ?? "", Attachments: turn.Attachments));
        }

        bool hasArtifactTurnContext =
            effectiveAttachments.Count > 0 ||
            (request.AssetIds is { Count: > 0 }) ||
            (request.LibraryItemIds is { Count: > 0 }) ||
            ArtifactTurnPlanner.PromptHasArtifactIntent(userPrompt) ||
            PromptSuggestsArtifactOrReportIntent(userPrompt);

        bool enableBrowserAutomation = !isPrivate && request.EnableAutomationTools;
        string? systemInstructions = BuildChatArtifactSystemInstructions(
            project,
            isPrivate,
            request.TargetArtifactId,
            request.SelectionAnchor,
            hasArtifactTurnContext,
            enableBrowserAutomation);
        int maxIter = Math.Clamp(request.MaxToolIterations, 1, 24);
        long? totalIn = null;
        long? totalOut = null;

        var toolExecutor = new ArtifactToolExecutor(
            store: _workspaceStore,
            chatStore: _chatStore,
            worker: _worker,
            ingestion: _ingestion,
            project: project,
            threadId: request.ThreadId,
            turnId: request.AssistantTurnId,
            taskId: null,
            agentRunId: null,
            authorKind: ArtifactAuthorKind.Model,
            authorLabel: string.IsNullOrWhiteSpace(request.Connection.Model) ? "Kittex Model" : request.Connection.Model,
            turnAttachments: effectiveAttachments,
            isPrivateThread: isPrivate,
            explicitTurnAssetIds: request.AssetIds);

        IReadOnlyDictionary<string, ConnectorDynamicToolBinding>? chatConnectorBindings = null;
        IReadOnlyList<ChatToolDefinition> chatTools = ArtifactToolSchemas.All;
        if (!isPrivate && (_connectorRuntime is not null && project is not null || enableBrowserAutomation))
        {
            IReadOnlyList<ChatToolDefinition> connDefs = [];
            if (_connectorRuntime is not null && project is not null)
            {
                var (discoveredDefs, connBindings) = await _connectorRuntime
                    .BuildProjectDynamicToolsAsync(project.Id, includeMutatingTools: false, cancellationToken)
                    .ConfigureAwait(false);
                connDefs = discoveredDefs;
                chatConnectorBindings = connBindings;
            }

            IReadOnlyList<ChatToolDefinition> browserDefs = enableBrowserAutomation
                ? M8ToolCatalog.GetBrowserToolDefinitions()
                : [];

            if (connDefs.Count > 0 || browserDefs.Count > 0)
            {
                var combined = new List<ChatToolDefinition>(ArtifactToolSchemas.All.Count + connDefs.Count + browserDefs.Count);
                combined.AddRange(ArtifactToolSchemas.All);
                combined.AddRange(connDefs);
                combined.AddRange(browserDefs);
                chatTools = combined;
            }
        }

        for (int iter = 0; iter < maxIter; iter++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var turnText = new StringBuilder();
            var turnReasoning = new StringBuilder();
            List<AnthropicThinkingBlock>? turnThinkingBlocks = null;
            var turnToolCalls = new List<ChatToolCall>();

            await foreach (var ev in workProvider.StreamWorkTurnAsync(
                new WorkModelTurnRequest(
                    Connection: request.Connection,
                    ProjectId: project?.Id ?? "",
                    ProjectRootPath: project?.RootPath,
                    SystemInstructions: systemInstructions ?? "",
                    Messages: messages,
                    Tools: chatTools,
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                    ThreadId: request.ThreadId),
                cancellationToken).ConfigureAwait(false))
            {
                switch (ev.Kind)
                {
                    case WorkModelEventKind.ThinkingDelta:
                        if (ev.ThinkingBlock is not null)
                            (turnThinkingBlocks ??= []).Add(ev.ThinkingBlock);
                        if (!string.IsNullOrEmpty(ev.Delta))
                            turnReasoning.Append(ev.Delta);
                        break;

                    case WorkModelEventKind.TextDelta:
                        if (!string.IsNullOrEmpty(ev.Delta))
                        {
                            turnText.Append(ev.Delta);
                            yield return new StreamEvent(ev.Delta);
                        }
                        break;

                    case WorkModelEventKind.ToolCall:
                        if (ev.ToolCall is not null)
                        {
                            turnToolCalls.Add(ev.ToolCall);
                            yield return new StreamEvent("", ToolCall: ev.ToolCall);
                        }
                        break;

                    case WorkModelEventKind.Usage:
                        if (ev.Usage is not null)
                        {
                            if (ev.Usage.InputTokens.HasValue)
                                totalIn = (totalIn ?? 0L) + ev.Usage.InputTokens.Value;
                            if (ev.Usage.OutputTokens.HasValue)
                                totalOut = (totalOut ?? 0L) + ev.Usage.OutputTokens.Value;
                        }
                        break;

                    case WorkModelEventKind.Error:
                        throw new ProviderException(ProviderErrorKind.RequestRejected, ev.ErrorMessage ?? "Model stream error.");
                }
            }

            if (turnToolCalls.Count == 0)
                break;

            messages.Add(new WorkConversationMessage(
                Role: "assistant",
                Content: turnText.ToString(),
                ReasoningText: turnReasoning.Length > 0 ? turnReasoning.ToString() : null,
                ToolCalls: turnToolCalls,
                ThinkingBlocks: turnThinkingBlocks));

            bool pausedBrowserBatch = false;
            foreach (var tc in turnToolCalls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pausedBrowserBatch)
                {
                    messages.Add(new WorkConversationMessage(
                        Role: "tool",
                        Content: JsonSerializer.Serialize(new
                        {
                            ok = false,
                            errorCode = "session_paused_awaiting_user",
                            message = "Skipped because browser session is awaiting user handoff or submission approval."
                        }),
                        ToolCallId: tc.Id,
                        ToolName: tc.Name,
                        IsError: true));
                    continue;
                }

                if (M8ToolCatalog.IsM8Tool(tc.Name))
                {
                    if (isPrivate)
                    {
                        messages.Add(new WorkConversationMessage(
                            Role: "tool",
                            Content: JsonSerializer.Serialize(new
                            {
                                ok = false,
                                errorCode = "private_thread_isolated",
                                message = OutboundContextAssembler.PrivateIsolationReason
                            }),
                            ToolCallId: tc.Id,
                            ToolName: tc.Name,
                            IsError: true));
                        continue;
                    }

                    if (!enableBrowserAutomation || !M8ToolCatalog.IsBrowserTool(tc.Name))
                    {
                        messages.Add(new WorkConversationMessage(
                            Role: "tool",
                            Content: JsonSerializer.Serialize(new
                            {
                                ok = false,
                                errorCode = "tool_not_permitted_in_chat",
                                message = $"Automation tool '{tc.Name}' is not permitted in Chat mode; switch to Work mode or enable browser automation tools."
                            }),
                            ToolCallId: tc.Id,
                            ToolName: tc.Name,
                            IsError: true));
                        continue;
                    }

                    JsonDocument? bArgsDoc = null;
                    try
                    {
                        bArgsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson);
                        if (bArgsDoc.RootElement.ValueKind != JsonValueKind.Object)
                        {
                            bArgsDoc.Dispose();
                            bArgsDoc = null;
                            messages.Add(new WorkConversationMessage(
                                Role: "tool",
                                Content: JsonSerializer.Serialize(new
                                {
                                    ok = false,
                                    errorCode = "invalid_tool_arguments",
                                    message = "Tool arguments must be a JSON object."
                                }),
                                ToolCallId: tc.Id,
                                ToolName: tc.Name,
                                IsError: true));
                            continue;
                        }
                    }
                    catch (JsonException ex)
                    {
                        bArgsDoc?.Dispose();
                        messages.Add(new WorkConversationMessage(
                            Role: "tool",
                            Content: JsonSerializer.Serialize(new
                            {
                                ok = false,
                                errorCode = "invalid_tool_arguments",
                                message = $"Malformed tool arguments JSON: {ex.Message}"
                            }),
                            ToolCallId: tc.Id,
                            ToolName: tc.Name,
                            IsError: true));
                        continue;
                    }

                    using (bArgsDoc)
                    {
                        var runtime = GetOrCreateAutomationRuntime();
                        var bOut = await runtime.ExecuteModelToolCallAsync(
                            toolName: tc.Name,
                            arguments: bArgsDoc.RootElement,
                            projectId: project?.Id,
                            taskId: null,
                            threadId: request.ThreadId,
                            agentRunId: null,
                            policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                            isPrivateThread: false,
                            ct: cancellationToken).ConfigureAwait(false);

                        messages.Add(new WorkConversationMessage(
                            Role: "tool",
                            Content: bOut.OutputJson,
                            ToolCallId: tc.Id,
                            ToolName: tc.Name,
                            IsError: bOut.IsError || bOut.PausedForApproval));

                        if (bOut.PausedForApproval)
                        {
                            pausedBrowserBatch = true;
                        }
                    }

                    continue;
                }

                if (ConnectorRuntimeManager.IsConnectorDynamicToolName(tc.Name))
                {
                    if (!isPrivate &&
                        _connectorRuntime is not null &&
                        project is not null &&
                        chatConnectorBindings is not null &&
                        chatConnectorBindings.ContainsKey(tc.Name))
                    {
                        var connOut = await _connectorRuntime.ExecuteDynamicToolCallAsync(
                            projectId: project.Id,
                            taskId: null,
                            threadId: request.ThreadId,
                            turnId: request.AssistantTurnId,
                            policy: WorkExecutionPolicy.AutoWithinProjectScope,
                            approvePlan: true,
                            inlineDecision: null,
                            toolCall: tc,
                            prebuiltBindings: chatConnectorBindings,
                            cancellationToken: cancellationToken).ConfigureAwait(false);
                        messages.Add(new WorkConversationMessage(
                            Role: "tool",
                            Content: connOut.OutputJson,
                            ToolCallId: tc.Id,
                            ToolName: tc.Name,
                            IsError: connOut.IsError));
                        continue;
                    }

                    string blockedErrorCode = isPrivate ? "private_thread_isolated" : "tool_not_permitted_in_chat";
                    string blockedMessage = isPrivate
                        ? OutboundContextAssembler.PrivateIsolationReason
                        : $"Connector tool '{tc.Name}' is not permitted in read-only Chat mode; switch to Work mode for permissioned tool execution.";
                    messages.Add(new WorkConversationMessage(
                        Role: "tool",
                        Content: JsonSerializer.Serialize(new { ok = false, errorCode = blockedErrorCode, message = blockedMessage }),
                        ToolCallId: tc.Id,
                        ToolName: tc.Name,
                        IsError: true));
                    continue;
                }

                var outcome = await toolExecutor.ExecuteAsync(tc, cancellationToken).ConfigureAwait(false);
                messages.Add(new WorkConversationMessage(
                    Role: "tool",
                    Content: outcome.OutputJson,
                    ToolCallId: tc.Id,
                    ToolName: tc.Name,
                    IsError: outcome.IsError));
            }
        }

        if (totalIn.HasValue || totalOut.HasValue)
        {
            yield return new StreamEvent("", new TokenUsage(totalIn, totalOut));
        }
    }

    internal async Task<string> BuildSupplementalIngestedContextAsync(
        WorkspaceProject? project,
        ModelCapabilities capabilities,
        IReadOnlyList<ChatAttachment>? attachments,
        IReadOnlyList<string>? assetIds,
        IReadOnlyList<string>? libraryItemIds,
        string? targetArtifactId,
        string? selectionAnchor,
        string? selectedText,
        CancellationToken cancellationToken,
        string? threadId = null,
        bool isPrivateThread = false)
    {
        var sb = new StringBuilder();

        // Extract structured [Source: ...] citations across all 8 non-image attachment families
        _ = capabilities;
        if (attachments is { Count: > 0 })
        {
            int totalChars = 0;
            const int maxTotalAttachmentContextChars = 28_000;
            foreach (var att in attachments)
            {
                if (att.Kind == ChatAttachmentKind.Image)
                    continue;
                if (totalChars >= maxTotalAttachmentContextChars)
                    break;

                var ingested = await _ingestion.IngestAttachmentAsync(att, cancellationToken).ConfigureAwait(false);
                int budget = Math.Min(8_000, maxTotalAttachmentContextChars - totalChars);
                string snippet = Truncate(ingested.StructuredText, budget);
                sb.AppendLine($"[Ingested attachment: {att.FileName}]");
                sb.AppendLine(snippet);
                sb.AppendLine();
                totalChars += snippet.Length;
            }
        }

        if (assetIds is { Count: > 0 })
        {
            foreach (string rawId in assetIds)
            {
                if (string.IsNullOrWhiteSpace(rawId)) continue;
                string trimmedAssetId = rawId.Trim();
                if (project is null)
                {
                    throw new WorkspaceNotFoundException(
                        "asset_not_found",
                        $"Project asset '{trimmedAssetId}' cannot be accessed in an unbound or private Chat thread.");
                }

                var ingested = await _ingestion.IngestAssetAsync(_workspaceStore, trimmedAssetId, project.Id, cancellationToken).ConfigureAwait(false);
                sb.AppendLine($"[Ingested project asset ({trimmedAssetId}): {ingested.FileName}]");
                sb.AppendLine(Truncate(ingested.StructuredText, 12_000));
                sb.AppendLine();
            }
        }

        if (libraryItemIds is { Count: > 0 })
        {
            foreach (string rawLibId in libraryItemIds)
            {
                if (string.IsNullOrWhiteSpace(rawLibId)) continue;
                var ingested = await _ingestion.IngestLibraryItemAsync(_workspaceStore, rawLibId.Trim(), cancellationToken).ConfigureAwait(false);
                sb.AppendLine($"[Ingested shared library item ({rawLibId.Trim()}): {ingested.FileName}]");
                sb.AppendLine(Truncate(ingested.StructuredText, 12_000));
                sb.AppendLine();
            }
        }

        if (!string.IsNullOrWhiteSpace(targetArtifactId) && _workspaceStore.GetArtifact(targetArtifactId) is { } targetArt)
        {
            byte[] artBytes = _workspaceStore.ReadArtifactRevisionBytes(targetArt.Id);
            var ingested = await _ingestion.IngestBytesAsync(targetArt.FileName, targetArt.MediaType, artBytes, renderPagePreviews: false, cancellationToken).ConfigureAwait(false);
            sb.AppendLine($"[Target Artifact: {targetArt.Id} · {targetArt.Title} ({targetArt.FileName}, v{targetArt.CurrentRevisionNumber})]");
            if (!string.IsNullOrWhiteSpace(selectionAnchor))
                sb.AppendLine($"[Selected Anchor: {selectionAnchor}]");
            if (!string.IsNullOrWhiteSpace(selectedText))
                sb.AppendLine($"[Selected Excerpt: {selectedText}]");
            sb.AppendLine(Truncate(ingested.StructuredText, 10_000));
            sb.AppendLine();
        }

        _ = isPrivateThread;
        if (project is not null && !string.IsNullOrWhiteSpace(threadId))
        {
            string trimmedThreadId = threadId.Trim();
            var threadCitations = _workspaceStore.ListExternalCitations(project.Id, trimmedThreadId)
                .Where(c => !string.IsNullOrWhiteSpace(c.ThreadId) &&
                            string.Equals(c.ThreadId, trimmedThreadId, StringComparison.Ordinal))
                .Take(8)
                .ToList();
            foreach (var cite in threadCitations)
            {
                string revTag = string.IsNullOrWhiteSpace(cite.RemoteRevisionId) ? "" : $" @ {cite.RemoteRevisionId}";
                sb.AppendLine($"[External Citation: {cite.ProviderLabel} · {cite.Title} ({cite.ResourceUri}{revTag})]");
                byte[] citeBytes = [];
                try { citeBytes = _workspaceStore.ReadExternalCitationBytes(cite.Id); } catch { }
                string citeText = citeBytes.Length > 0 && WorkDiffEngine.TryDecodeDiffText(citeBytes, out string decoded)
                    ? Truncate(decoded, 8_000)
                    : cite.Excerpt;
                sb.AppendLine(citeText);
                sb.AppendLine();
            }
        }

        return sb.ToString().Trim();
    }

    private static bool ShouldHandleLocalTurnWithArtifacts(
        string prompt,
        IReadOnlyList<ChatAttachment> attachments,
        IReadOnlyList<string>? assetIds,
        IReadOnlyList<string>? libraryItemIds,
        string? targetArtifactId)
    {
        if (!string.IsNullOrWhiteSpace(targetArtifactId))
            return true;
        if (assetIds is { Count: > 0 } || libraryItemIds is { Count: > 0 })
            return true;
        if (attachments.Count > 0 &&
            attachments.All(static a => a.Kind != ChatAttachmentKind.Image) &&
            attachments.Any(static a => a.Kind is ChatAttachmentKind.Pdf or ChatAttachmentKind.Text))
        {
            return true;
        }

        return ArtifactTurnPlanner.PromptHasArtifactIntent(prompt);
    }

    private static bool PromptSuggestsArtifactOrReportIntent(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return false;

        string lower = prompt.ToLowerInvariant();
        if (lower.Contains("sandbox:", StringComparison.Ordinal) ||
            lower.Contains("<artifact", StringComparison.Ordinal) ||
            lower.Contains("download link", StringComparison.Ordinal))
        {
            return true;
        }

        bool hasCreationVerb = lower.Contains("create ", StringComparison.Ordinal) ||
                               lower.Contains("generate ", StringComparison.Ordinal) ||
                               lower.Contains("draft ", StringComparison.Ordinal) ||
                               lower.Contains("write ", StringComparison.Ordinal) ||
                               lower.Contains("export ", StringComparison.Ordinal) ||
                               lower.Contains("build ", StringComparison.Ordinal) ||
                               lower.Contains("produce ", StringComparison.Ordinal);

        bool hasArtifactNoun = lower.Contains("report", StringComparison.Ordinal) ||
                               lower.Contains("document", StringComparison.Ordinal) ||
                               lower.Contains("brief", StringComparison.Ordinal) ||
                               lower.Contains("memo", StringComparison.Ordinal) ||
                               lower.Contains("whitepaper", StringComparison.Ordinal) ||
                               lower.Contains("proposal", StringComparison.Ordinal) ||
                               lower.Contains("analysis", StringComparison.Ordinal);

        return hasCreationVerb && hasArtifactNoun;
    }

    internal static string? BuildChatArtifactSystemInstructions(
        WorkspaceProject? project,
        bool isPrivate,
        string? targetArtifactId,
        string? selectionAnchor,
        bool hasArtifactTurnContext = false,
        bool enableAutomationTools = false)
    {
        // Send explicit artifact tool instructions whenever a project, target artifact, attachment, or artifact-intent prompt is active,
        // keeping plain non-artifact loopback self-checks concise and clean.
        if (project is null && string.IsNullOrWhiteSpace(targetArtifactId) && !hasArtifactTurnContext && !enableAutomationTools)
            return null;

        var sb = new StringBuilder();
        sb.AppendLine("You can read, create, revise, compare, annotate, and export versioned documents using the `artifact_*` tools (`artifact_read`, `artifact_create`, `artifact_revise`, `artifact_compare`, `artifact_annotate`, `artifact_export`). Cite ingested sources as `[Source: <file>#<anchor>]`.");
        sb.AppendLine("When creating or revising documents, reports, spreadsheets, presentations, or PDFs, invoke `artifact_create` or `artifact_revise` directly instead of outputting raw `<artifact_markdown>` or pseudo-XML wrapper tags.");
        sb.AppendLine(ArtifactNoSandboxLinksInstruction);
        if (!isPrivate && enableAutomationTools)
        {
            sb.AppendLine("Browser tools (`browser_session`, `browser_navigate`, `browser_inspect`, `browser_click`, `browser_type`, `browser_fill_form`, `browser_scroll`, `browser_screenshot`) are enabled for this conversation; yield immediately when manual takeover, sensitive sign-in/CAPTCHA handoff, or consequential submission approval is active.");
        }
        if (!isPrivate && !string.IsNullOrWhiteSpace(project?.Instructions))
        {
            sb.AppendLine(project.Instructions);
        }

        if (!string.IsNullOrWhiteSpace(targetArtifactId))
        {
            sb.AppendLine($"Target artifactId: {targetArtifactId}" + (!string.IsNullOrWhiteSpace(selectionAnchor) ? $" (anchor: {selectionAnchor})" : ""));
        }

        return sb.ToString().Trim();
    }

    private ChatConnection ResolveConnection(ChatConnection? explicitConn, string? connectionId)
    {
        if (explicitConn is not null)
            return explicitConn;

        if (string.IsNullOrWhiteSpace(connectionId) ||
            string.Equals(connectionId.Trim(), "local", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(connectionId.Trim(), "local-demo", StringComparison.OrdinalIgnoreCase))
        {
            return new ChatConnection("local-demo", "Local demo", "Scripted", "local");
        }

        return _chatStore.GetConnection(connectionId.Trim())
            ?? throw new WorkspaceNotFoundException("connection_not_found", $"Connection '{connectionId}' was not found.");
    }

    private string? ResolveProjectId(string threadId, string? explicitProjectId)
    {
        if (!string.IsNullOrWhiteSpace(explicitProjectId))
        {
            var proj = _workspaceStore.RequireProject(explicitProjectId.Trim());
            return proj.Id;
        }

        var binding = _workspaceStore.GetThreadBinding(threadId);
        if (binding is null || binding.IsPrivate)
            return null;

        return binding.ProjectId;
    }

    private IWorkModelProvider? TryCreateDefaultWorkProvider(ChatConnection connection) =>
        (connection.Provider ?? "").Trim().ToLowerInvariant() switch
        {
            "openai" => new OpenAiChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "anthropic" => new AnthropicChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "gemini" => new GeminiChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "deepseek" or "grok" or "compatible" => new OpenAiCompatibleChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            _ => null
        };

    private IChatProvider CreateDefaultChatProvider(ChatConnection connection) =>
        (connection.Provider ?? "").Trim().ToLowerInvariant() switch
        {
            "openai" => new OpenAiChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "anthropic" => new AnthropicChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "gemini" => new GeminiChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "deepseek" or "grok" or "compatible" => new OpenAiCompatibleChatProvider(_httpClient, () => _readApiKey(connection.Id)),
            "local" => new ScriptedChatProvider(),
            _ => throw new ProviderException(ProviderErrorKind.RequestRejected, $"Unsupported chat provider '{connection.Provider}'.")
        };

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "\n...[truncated]...";

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_ownsWorker)
            await _worker.DisposeAsync().ConfigureAwait(false);
        if (_ownsAutomationRuntime && _automationRuntime is not null)
            await _automationRuntime.DisposeAsync().ConfigureAwait(false);
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}

// ==================== Shared Model-Callable Artifact Tool Executor ====================

public sealed class ArtifactToolExecutor
{
    private readonly WorkspaceStore _store;
    private readonly ChatStore? _chatStore;
    private readonly DocumentWorkerClient _worker;
    private readonly DocumentIngestionService _ingestion;
    private readonly WorkspaceProject? _project;
    private readonly WorkFileTools _fileTools;
    private readonly string _threadId;
    private readonly string? _turnId;
    private readonly string? _taskId;
    private readonly string? _agentRunId;
    private readonly ArtifactAuthorKind _authorKind;
    private readonly string _authorLabel;
    private readonly IReadOnlyList<ChatAttachment> _turnAttachments;
    private readonly bool _isPrivateThread;
    private readonly HashSet<string> _explicitTurnAssetIds;

    public ArtifactToolExecutor(
        WorkspaceStore store,
        ChatStore? chatStore,
        DocumentWorkerClient worker,
        DocumentIngestionService ingestion,
        WorkspaceProject? project,
        string threadId,
        string? turnId,
        string? taskId,
        string? agentRunId,
        ArtifactAuthorKind authorKind,
        string authorLabel,
        IReadOnlyList<ChatAttachment>? turnAttachments = null,
        WorkCoordinator? workCoordinator = null,
        bool isPrivateThread = false,
        IReadOnlyList<string>? explicitTurnAssetIds = null)
    {
        _store = store;
        _chatStore = chatStore;
        _worker = worker;
        _ingestion = ingestion;
        _project = project;
        _fileTools = workCoordinator?.FileTools ?? new WorkFileTools(store);
        _threadId = threadId;
        _turnId = turnId;
        _taskId = taskId;
        _agentRunId = agentRunId;
        _authorKind = authorKind;
        _authorLabel = authorLabel;
        _turnAttachments = turnAttachments ?? [];
        _isPrivateThread = isPrivateThread;
        _explicitTurnAssetIds = new HashSet<string>(
            (explicitTurnAssetIds ?? []).Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()),
            StringComparer.Ordinal);
    }

    public static bool IsArtifactToolName(string? toolName) =>
        (toolName ?? "").Trim().ToLowerInvariant() is
            "artifact_read" or
            "artifact_create" or
            "artifact_revise" or
            "artifact_compare" or
            "artifact_annotate" or
            "artifact_export";

    public static bool IsMutatingArtifactToolCall(string? toolName, JsonElement argsRoot, WorkspaceStore store)
    {
        string norm = (toolName ?? "").Trim().ToLowerInvariant();
        if (norm is "artifact_create" or "artifact_revise" or "artifact_export")
            return true;

        if (norm == "artifact_annotate")
        {
            bool embedExplicitFalse = argsRoot.ValueKind == JsonValueKind.Object &&
                                      argsRoot.TryGetProperty("embedInDocument", out var eEl) &&
                                      eEl.ValueKind == JsonValueKind.False;
            if (embedExplicitFalse)
                return false;

            string? artId = GetStr(argsRoot, "artifactId");
            if (!string.IsNullOrWhiteSpace(artId) && store.GetArtifact(artId) is { Format: ArtifactFormat.Pdf })
                return true;
        }

        return false;
    }

    public (string CanonicalRoot, string FullPath, string RelativePath) ResolveAndAuthorizeScopedPath(
        string rawPath,
        WorkCapability requiredCapability,
        string? stepId = null,
        string? operationId = null)
    {
        if (_isPrivateThread || _project is null || string.IsNullOrWhiteSpace(_project.RootPath))
        {
            throw new WorkspaceScopeException(
                "Filesystem paths cannot be accessed by model artifact tools when no non-private project workspace root is active.");
        }

        string canonicalRoot;
        string resolvedFull;
        try
        {
            (canonicalRoot, resolvedFull) = WorkFileTools.ResolveWorkScopedPath(
                _project.RootPath,
                rawPath,
                allowRootItself: false);
        }
        catch (WorkspaceValidationException ex) when (ex.Message.Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceScopeException(ex.Message, ex);
        }

        string relPath = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, resolvedFull);

        var grantCheck = _fileTools.CheckGrant(
            projectId: _project.Id,
            capability: requiredCapability,
            targetPath: relPath,
            operationId: operationId,
            taskId: _taskId,
            stepId: stepId);
        if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"{WorkFormatters.FormatCapability(requiredCapability)} permission is explicitly denied for '{relPath}'.");
        }

        return (canonicalRoot, resolvedFull, relPath);
    }

    public async Task<ArtifactToolCallOutcome> ExecuteAsync(
        ChatToolCall toolCall,
        CancellationToken cancellationToken = default)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                doc.Dispose();
                return ErrorOutcome("invalid_tool_arguments", "Tool arguments must be a JSON object.");
            }
        }
        catch (JsonException ex)
        {
            return ErrorOutcome("invalid_tool_arguments", $"Malformed tool arguments JSON: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            string name = (toolCall.Name ?? "").Trim().ToLowerInvariant();

            try
            {
                return name switch
                {
                    "artifact_read" => await ExecuteReadAsync(root, cancellationToken).ConfigureAwait(false),
                    "artifact_create" => await ExecuteCreateAsync(root, cancellationToken).ConfigureAwait(false),
                    "artifact_revise" => await ExecuteReviseAsync(root, cancellationToken).ConfigureAwait(false),
                    "artifact_compare" => await ExecuteCompareAsync(root, cancellationToken).ConfigureAwait(false),
                    "artifact_annotate" => await ExecuteAnnotateAsync(root, cancellationToken).ConfigureAwait(false),
                    "artifact_export" => ExecuteExport(root),
                    _ => ErrorOutcome("unknown_tool", $"Unsupported artifact tool '{toolCall.Name}'.")
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (WorkspaceException ex)
            {
                return ErrorOutcome(ex.ErrorCode, ex.Message);
            }
        }
    }

    private async Task<ArtifactToolCallOutcome> ExecuteReadAsync(JsonElement root, CancellationToken ct)
    {
        string? artifactId = GetStr(root, "artifactId");
        int? revNum = GetInt(root, "revisionNumber");
        string? rawPath = GetStr(root, "path");
        string? assetId = GetStr(root, "assetId");
        string? attachmentId = GetStr(root, "attachmentId");
        string? libraryItemId = GetStr(root, "libraryItemId");

        IngestedDocumentResult ingested;
        string? scopedRel = null;

        if (!string.IsNullOrWhiteSpace(artifactId))
        {
            var art = _store.RequireArtifact(artifactId);
            byte[] bytes = _store.ReadArtifactRevisionBytes(art.Id, revNum);
            ingested = await _ingestion.IngestBytesAsync(art.FileName, art.MediaType, bytes, renderPagePreviews: false, ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(rawPath))
        {
            var (_, fullPath, relPath) = ResolveAndAuthorizeScopedPath(rawPath, WorkCapability.Read);
            scopedRel = relPath;
            if (!File.Exists(fullPath))
                throw new WorkspaceNotFoundException("file_not_found", $"File '{relPath}' does not exist.");
            byte[] bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            string fname = Path.GetFileName(fullPath);
            ingested = await _ingestion.IngestBytesAsync(fname, WorkspaceFormatters.GuessMediaType(fname, bytes.AsSpan(0, Math.Min(64, bytes.Length))), bytes, false, ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(assetId))
        {
            EnsureAssetNotReadDenied(assetId);
            ingested = await _ingestion.IngestAssetAsync(_store, assetId, _project!.Id, ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(libraryItemId))
        {
            ingested = await _ingestion.IngestLibraryItemAsync(_store, libraryItemId, ct).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(attachmentId))
        {
            var att = ResolveAttachmentById(attachmentId);
            ingested = await _ingestion.IngestAttachmentAsync(att, ct).ConfigureAwait(false);
        }
        else
        {
            return ErrorOutcome("invalid_argument", "artifact_read requires artifactId, path, assetId, attachmentId, or libraryItemId.");
        }

        string json = JsonSerializer.Serialize(new
        {
            ok = true,
            fileName = ingested.FileName,
            format = ArtifactFormatters.FormatArtifactFormat(ingested.Format),
            mediaType = ingested.MediaType,
            byteLength = ingested.ByteLength,
            sha256 = ingested.Sha256,
            structuredText = ingested.StructuredText,
            citations = ingested.Citations
        }, DocumentWorkerProtocol.JsonOptions);

        return new ArtifactToolCallOutcome(json, IsError: false, ScopedRelativePath: scopedRel);
    }

    private async Task<ArtifactToolCallOutcome> ExecuteCreateAsync(JsonElement root, CancellationToken ct)
    {
        const long MaxRawArtifactBytes = 256L * 1024 * 1024;
        string? rawFormat = GetStr(root, "format");
        string? title = GetStr(root, "title");
        string? fileName = GetStr(root, "fileName");
        string? sourcePath = GetStr(root, "sourcePath") ?? GetStr(root, "path");
        string? contentBase64 = GetStr(root, "contentBase64");

        if (!string.IsNullOrWhiteSpace(sourcePath) || !string.IsNullOrWhiteSpace(contentBase64))
        {
            byte[] rawBytes;
            string effectiveFileName;
            string? resolvedFullSource = null;
            string? scopedRel = null;

            if (!string.IsNullOrWhiteSpace(sourcePath))
            {
                var (_, fullPath, relPath) = ResolveAndAuthorizeScopedPath(sourcePath, WorkCapability.Read);
                scopedRel = relPath;
                resolvedFullSource = fullPath;
                if (!File.Exists(fullPath))
                    throw new WorkspaceNotFoundException("file_not_found", $"Source file '{relPath}' does not exist.");

                var fi = new FileInfo(fullPath);
                if (fi.Length > MaxRawArtifactBytes)
                    return ErrorOutcome("file_too_large", $"Source file '{relPath}' ({fi.Length} bytes) exceeds the 256 MB artifact limit.");

                rawBytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
                effectiveFileName = !string.IsNullOrWhiteSpace(fileName) ? fileName.Trim() : Path.GetFileName(fullPath);
            }
            else
            {
                try
                {
                    rawBytes = Convert.FromBase64String(contentBase64!);
                }
                catch (FormatException ex)
                {
                    return ErrorOutcome("invalid_argument", $"Invalid contentBase64 payload: {ex.Message}");
                }

                if (rawBytes.LongLength > MaxRawArtifactBytes)
                    return ErrorOutcome("file_too_large", $"Decoded contentBase64 ({rawBytes.LongLength} bytes) exceeds the 256 MB artifact limit.");

                effectiveFileName = !string.IsNullOrWhiteSpace(fileName)
                    ? fileName.Trim()
                    : (!string.IsNullOrWhiteSpace(title) ? $"{title.Trim()}.bin" : "artifact.bin");
            }

            string effectiveTitle = !string.IsNullOrWhiteSpace(title)
                ? title.Trim()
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
            var (rawArtifact, rawRevision) = _store.CreateArtifact(
                format: detectedFormat,
                title: effectiveTitle,
                fileName: effectiveFileName,
                bytes: rawBytes,
                authorKind: _authorKind,
                authorLabel: _authorLabel,
                operationKind: "create",
                changeSummary: attachSummary,
                projectId: _project?.Id,
                threadId: _threadId,
                taskId: _taskId,
                turnId: _turnId,
                agentRunId: _agentRunId,
                sourcePath: resolvedFullSource,
                sourceSha256: resolvedFullSource is not null ? rawSha : null);

            string extBadge = Path.GetExtension(rawArtifact.FileName).TrimStart('.').ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(extBadge))
                extBadge = ArtifactFormatters.FormatBadgeLabel(detectedFormat);
            var rawCard = _store.AddConversationArtifactCard(
                threadId: _threadId,
                artifact: rawArtifact,
                revision: rawRevision,
                actionLabel: $"Attached {extBadge} · v1",
                summary: attachSummary,
                turnId: _turnId,
                projectId: _project?.Id,
                taskId: _taskId,
                agentRunId: _agentRunId);

            string rawJson = JsonSerializer.Serialize(new
            {
                ok = true,
                artifactId = rawArtifact.Id,
                revisionId = rawRevision.Id,
                revisionNumber = rawRevision.RevisionNumber,
                fileName = rawArtifact.FileName,
                format = ArtifactFormatters.FormatArtifactFormat(rawArtifact.Format),
                mediaType = rawArtifact.MediaType,
                sha256 = rawRevision.Sha256,
                byteLength = rawRevision.ByteLength,
                summary = attachSummary,
                cardId = rawCard.Id
            }, DocumentWorkerProtocol.JsonOptions);

            return new ArtifactToolCallOutcome(rawJson, IsError: false, Artifact: rawArtifact, Revision: rawRevision, Card: rawCard, ScopedRelativePath: scopedRel);
        }

        if (string.IsNullOrWhiteSpace(rawFormat) || string.IsNullOrWhiteSpace(title))
            return ErrorOutcome("invalid_argument", "artifact_create requires 'format' and 'title' (or 'sourcePath' / 'contentBase64').");

        var format = ArtifactFormatters.ParseArtifactFormat(rawFormat);
        string? content = GetStr(root, "content");
        JsonElement? spec = root.TryGetProperty("spec", out var specEl) && specEl.ValueKind != JsonValueKind.Null ? specEl : null;

        var built = await _worker.CreateArtifactAsync(format, title.Trim(), fileName, content, spec, ct).ConfigureAwait(false);
        var (artifact, revision) = _store.CreateArtifact(
            format: format,
            title: title.Trim(),
            fileName: ArtifactFormatters.EnsureFileNameForFormat(fileName, title.Trim(), format),
            bytes: built.ArtifactBytes,
            authorKind: _authorKind,
            authorLabel: _authorLabel,
            operationKind: "create",
            changeSummary: built.Summary,
            projectId: _project?.Id,
            threadId: _threadId,
            taskId: _taskId,
            turnId: _turnId,
            agentRunId: _agentRunId,
            pagePreviewPngs: built.PagePreviewPngs);

        var card = _store.AddConversationArtifactCard(
            threadId: _threadId,
            artifact: artifact,
            revision: revision,
            actionLabel: $"Created {ArtifactFormatters.FormatBadgeLabel(format)} · v1",
            summary: built.Summary,
            turnId: _turnId,
            projectId: _project?.Id,
            taskId: _taskId,
            agentRunId: _agentRunId);

        string json = JsonSerializer.Serialize(new
        {
            ok = true,
            artifactId = artifact.Id,
            revisionId = revision.Id,
            revisionNumber = revision.RevisionNumber,
            fileName = artifact.FileName,
            format = ArtifactFormatters.FormatArtifactFormat(artifact.Format),
            sha256 = revision.Sha256,
            byteLength = revision.ByteLength,
            summary = built.Summary,
            cardId = card.Id
        }, DocumentWorkerProtocol.JsonOptions);

        return new ArtifactToolCallOutcome(json, IsError: false, Artifact: artifact, Revision: revision, Card: card);
    }

    private async Task<ArtifactToolCallOutcome> ExecuteReviseAsync(JsonElement root, CancellationToken ct)
    {
        string? artifactId = GetStr(root, "artifactId");
        string? sourcePath = GetStr(root, "sourcePath");
        string? sourceAssetId = GetStr(root, "sourceAssetId");
        string? sourceAttachmentId = GetStr(root, "sourceAttachmentId");
        string? sourceLibraryItemId = GetStr(root, "sourceLibraryItemId");
        string? changeSummary = GetStr(root, "changeSummary");
        string? content = GetStr(root, "content");
        JsonElement? operations = root.TryGetProperty("operations", out var opsEl) && opsEl.ValueKind != JsonValueKind.Null
            ? opsEl
            : null;

        ArtifactRecord targetArtifact;
        string? scopedRel = null;

        if (!string.IsNullOrWhiteSpace(artifactId))
        {
            targetArtifact = _store.RequireArtifact(artifactId);
        }
        else if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            var (_, fullPath, relPath) = ResolveAndAuthorizeScopedPath(sourcePath, WorkCapability.Read);
            scopedRel = relPath;
            if (!File.Exists(fullPath))
                throw new WorkspaceNotFoundException("file_not_found", $"Source file '{relPath}' does not exist.");
            byte[] srcBytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            string fname = Path.GetFileName(fullPath);
            string media = ChatAttachmentValidator.TryGetOfficeOpenXmlMediaType(fname) ?? WorkspaceFormatters.GuessMediaType(fname, srcBytes);
            (targetArtifact, _) = _store.EnsureArtifactFromSource(_project?.Id, _threadId, fname, media, srcBytes, sourcePath: fullPath);
        }
        else if (!string.IsNullOrWhiteSpace(sourceAssetId))
        {
            var asset = EnsureAssetNotReadDenied(sourceAssetId);
            byte[] srcBytes = await File.ReadAllBytesAsync(asset.ResolvedPath, ct).ConfigureAwait(false);
            (targetArtifact, _) = _store.EnsureArtifactFromSource(_project!.Id, _threadId, asset.FileName, asset.MediaType, srcBytes, sourceAssetId: asset.Id, sourcePath: asset.ResolvedPath);
        }
        else if (!string.IsNullOrWhiteSpace(sourceLibraryItemId))
        {
            var libItem = _store.GetLibraryItem(sourceLibraryItemId)
                ?? throw new WorkspaceNotFoundException("library_item_not_found", $"Library item '{sourceLibraryItemId}' was not found.");
            byte[] srcBytes = await File.ReadAllBytesAsync(libItem.BlobPath, ct).ConfigureAwait(false);
            (targetArtifact, _) = _store.EnsureArtifactFromSource(_project?.Id, _threadId, libItem.FileName, libItem.MediaType, srcBytes, sourcePath: libItem.BlobPath);
        }
        else if (!string.IsNullOrWhiteSpace(sourceAttachmentId))
        {
            var att = ResolveAttachmentById(sourceAttachmentId);
            byte[] srcBytes = await att.ReadBytesAsync(ct).ConfigureAwait(false);
            (targetArtifact, _) = _store.EnsureArtifactFromSource(_project?.Id, _threadId, att.FileName, att.MediaType, srcBytes);
        }
        else
        {
            return ErrorOutcome("invalid_argument", "artifact_revise requires artifactId, sourcePath, sourceAssetId, sourceAttachmentId, or sourceLibraryItemId.");
        }

        byte[] baseBytes = _store.ReadArtifactRevisionBytes(targetArtifact.Id);
        var revised = await _worker.ReviseArtifactAsync(
            targetArtifact.Format,
            targetArtifact.Title,
            targetArtifact.FileName,
            baseBytes,
            content,
            operations,
            ct).ConfigureAwait(false);

        if (revised.UnsupportedEdit is { IsSupported: false } unsupported)
        {
            string unsupportedJson = JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = "unsupported_artifact_edit",
                message = unsupported.Summary,
                unsupportedReasons = unsupported.Reasons,
                artifactId = targetArtifact.Id,
                preservedRevisionNumber = targetArtifact.CurrentRevisionNumber
            }, DocumentWorkerProtocol.JsonOptions);
            return new ArtifactToolCallOutcome(unsupportedJson, IsError: true, Artifact: targetArtifact);
        }

        string effectiveSummary = string.IsNullOrWhiteSpace(changeSummary) ? revised.Summary : changeSummary.Trim();
        var (updatedArtifact, newRevision) = _store.AddArtifactRevision(
            artifactId: targetArtifact.Id,
            bytes: revised.ArtifactBytes,
            authorKind: _authorKind,
            authorLabel: _authorLabel,
            operationKind: "revise",
            changeSummary: effectiveSummary,
            turnId: _turnId,
            agentRunId: _agentRunId,
            pagePreviewPngs: revised.PagePreviewPngs);

        var card = _store.AddConversationArtifactCard(
            threadId: _threadId,
            artifact: updatedArtifact,
            revision: newRevision,
            actionLabel: $"Revised {ArtifactFormatters.FormatBadgeLabel(updatedArtifact.Format)} · v{newRevision.RevisionNumber}",
            summary: effectiveSummary,
            turnId: _turnId,
            projectId: _project?.Id,
            taskId: _taskId,
            agentRunId: _agentRunId);

        string json = JsonSerializer.Serialize(new
        {
            ok = true,
            artifactId = updatedArtifact.Id,
            revisionId = newRevision.Id,
            revisionNumber = newRevision.RevisionNumber,
            sha256 = newRevision.Sha256,
            byteLength = newRevision.ByteLength,
            summary = effectiveSummary,
            cardId = card.Id
        }, DocumentWorkerProtocol.JsonOptions);

        return new ArtifactToolCallOutcome(json, IsError: false, updatedArtifact, newRevision, card, scopedRel);
    }

    private async Task<ArtifactToolCallOutcome> ExecuteCompareAsync(JsonElement root, CancellationToken ct)
    {
        string? artifactId = GetStr(root, "artifactId");
        if (string.IsNullOrWhiteSpace(artifactId))
            return ErrorOutcome("invalid_argument", "artifact_compare requires 'artifactId'.");

        var artifact = _store.RequireArtifact(artifactId);
        int rightRev = GetInt(root, "rightRevision") ?? artifact.CurrentRevisionNumber;
        int leftRev = GetInt(root, "leftRevision") ?? Math.Max(1, rightRev - 1);

        byte[] leftBytes = _store.ReadArtifactRevisionBytes(artifact.Id, leftRev);
        byte[] rightBytes = _store.ReadArtifactRevisionBytes(artifact.Id, rightRev);

        var cmp = await _worker.CompareRevisionsAsync(
            artifact.Id,
            artifact.Format,
            artifact.FileName,
            leftRev,
            leftBytes,
            rightRev,
            rightBytes,
            ct).ConfigureAwait(false);

        string json = JsonSerializer.Serialize(new
        {
            ok = true,
            comparison = cmp
        }, DocumentWorkerProtocol.JsonOptions);

        return new ArtifactToolCallOutcome(json, IsError: false, Artifact: artifact);
    }

    private async Task<ArtifactToolCallOutcome> ExecuteAnnotateAsync(JsonElement root, CancellationToken ct)
    {
        string? artifactId = GetStr(root, "artifactId");
        string? rawKind = GetStr(root, "anchorKind");
        string? anchorRef = GetStr(root, "anchorRef");
        string? note = GetStr(root, "note");

        if (string.IsNullOrWhiteSpace(artifactId) ||
            string.IsNullOrWhiteSpace(rawKind) ||
            string.IsNullOrWhiteSpace(anchorRef) ||
            string.IsNullOrWhiteSpace(note))
        {
            return ErrorOutcome("invalid_argument", "artifact_annotate requires artifactId, anchorKind, anchorRef, and note.");
        }

        var artifact = _store.RequireArtifact(artifactId);
        var anchorKind = ArtifactFormatters.ParseAnchorKind(rawKind);
        int targetRevNum = GetInt(root, "revisionNumber") ?? artifact.CurrentRevisionNumber;
        string? selectedText = GetStr(root, "selectedText");

        ArtifactRect? rect = null;
        if (root.TryGetProperty("rect", out var rEl) && rEl.ValueKind == JsonValueKind.Object)
        {
            rect = new ArtifactRect(
                GetDouble(rEl, "x") ?? 72.0,
                GetDouble(rEl, "y") ?? 660.0,
                GetDouble(rEl, "width") ?? 220.0,
                GetDouble(rEl, "height") ?? 36.0);
        }

        bool embedPdf = artifact.Format == ArtifactFormat.Pdf &&
                        (!root.TryGetProperty("embedInDocument", out var embEl) || embEl.ValueKind != JsonValueKind.False);

        ArtifactRevisionRecord activeRevision = _store.RequireArtifactRevision(artifact.Id, targetRevNum);

        if (embedPdf)
        {
            byte[] basePdfBytes = _store.ReadArtifactRevisionBytes(artifact.Id, targetRevNum);
            int pageNum = ParsePageNumberFromAnchor(anchorRef);
            var effectiveRect = rect ?? new ArtifactRect(72.0, 640.0, 240.0, 34.0);
            var pdfOps = JsonSerializer.SerializeToElement(new
            {
                addAnnotation = new
                {
                    pageNumber = pageNum,
                    contents = note.Trim(),
                    author = _authorLabel,
                    subtype = "Text",
                    x = effectiveRect.X,
                    y = effectiveRect.Y,
                    width = effectiveRect.Width,
                    height = effectiveRect.Height
                }
            }, DocumentWorkerProtocol.JsonOptions);

            var revisedPdf = await _worker.ReviseArtifactAsync(
                ArtifactFormat.Pdf,
                artifact.Title,
                artifact.FileName,
                basePdfBytes,
                content: null,
                operations: pdfOps,
                cancellationToken: ct).ConfigureAwait(false);

            if (revisedPdf.UnsupportedEdit is null)
            {
                (artifact, activeRevision) = _store.AddArtifactRevision(
                    artifactId: artifact.Id,
                    bytes: revisedPdf.ArtifactBytes,
                    authorKind: _authorKind,
                    authorLabel: _authorLabel,
                    operationKind: "annotate",
                    changeSummary: $"Embedded PDF annotation on page {pageNum}: {TruncateShort(note.Trim(), 64)}",
                    turnId: _turnId,
                    agentRunId: _agentRunId,
                    pagePreviewPngs: revisedPdf.PagePreviewPngs);
                targetRevNum = activeRevision.RevisionNumber;
                rect = effectiveRect;
            }
        }

        var annotation = _store.AddArtifactAnnotation(
            artifactId: artifact.Id,
            anchorKind: anchorKind,
            anchorRef: anchorRef.Trim(),
            note: note.Trim(),
            revisionNumber: targetRevNum,
            selectedText: selectedText,
            rect: rect,
            author: _authorLabel);

        var card = _store.AddConversationArtifactCard(
            threadId: _threadId,
            artifact: artifact,
            revision: activeRevision,
            actionLabel: $"Annotated {ArtifactFormatters.FormatBadgeLabel(artifact.Format)} · v{activeRevision.RevisionNumber}",
            summary: $"{anchorRef.Trim()}: {TruncateShort(note.Trim(), 80)}",
            turnId: _turnId,
            projectId: _project?.Id,
            taskId: _taskId,
            agentRunId: _agentRunId);

        string json = JsonSerializer.Serialize(new
        {
            ok = true,
            annotationId = annotation.Id,
            artifactId = artifact.Id,
            revisionNumber = activeRevision.RevisionNumber,
            embeddedInPdf = embedPdf,
            cardId = card.Id
        }, DocumentWorkerProtocol.JsonOptions);

        return new ArtifactToolCallOutcome(json, IsError: false, artifact, activeRevision, card);
    }

    private ArtifactToolCallOutcome ExecuteExport(JsonElement root)
    {
        string? artifactId = GetStr(root, "artifactId");
        string? rawOutputPath = GetStr(root, "outputPath");
        if (string.IsNullOrWhiteSpace(artifactId) || string.IsNullOrWhiteSpace(rawOutputPath))
            return ErrorOutcome("invalid_argument", "artifact_export requires 'artifactId' and 'outputPath'.");

        var (_, fullPath, relPath) = ResolveAndAuthorizeScopedPath(rawOutputPath, WorkCapability.Write);
        int? revNum = GetInt(root, "revisionNumber");
        bool allowOverwrite = root.TryGetProperty("allowOverwriteOriginal", out var ao) && ao.ValueKind == JsonValueKind.True;

        var (exportedPath, byteLen, sha256, warnings) = _store.ExportArtifactRevision(
            artifactId,
            revNum,
            fullPath,
            allowOverwriteOriginal: allowOverwrite);

        var artifact = _store.RequireArtifact(artifactId);
        var rev = _store.RequireArtifactRevision(artifact.Id, revNum);

        string json = JsonSerializer.Serialize(new
        {
            ok = true,
            artifactId = artifact.Id,
            revisionNumber = rev.RevisionNumber,
            exportedPath,
            relativePath = relPath,
            byteLength = byteLen,
            sha256,
            warnings
        }, DocumentWorkerProtocol.JsonOptions);

        return new ArtifactToolCallOutcome(json, IsError: false, artifact, rev, ScopedRelativePath: relPath);
    }

    public WorkspaceAsset EnsureAssetNotReadDenied(string assetId)
    {
        string trimmed = (assetId ?? "").Trim();
        if (_project is null)
        {
            throw new WorkspaceNotFoundException(
                "asset_not_found",
                $"Asset '{trimmed}' cannot be accessed when no project workspace is active.");
        }

        if (_isPrivateThread && !_explicitTurnAssetIds.Contains(trimmed))
        {
            throw new WorkspaceNotFoundException(
                "asset_not_found",
                $"Asset '{trimmed}' was not explicitly selected for this private thread.");
        }

        var asset = _store.GetAsset(trimmed)
            ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{trimmed}' was not found.");
        if (!string.Equals(asset.ProjectId, _project.Id, StringComparison.Ordinal))
        {
            throw new WorkspaceNotFoundException(
                "asset_not_found",
                $"Asset '{trimmed}' does not belong to project '{_project.Id}'.");
        }

        DocumentIngestionService.EnsureAssetReadPermitted(_store, asset, _project.Id, _taskId);
        return asset;
    }

    private ChatAttachment ResolveAttachmentById(string attachmentId)
    {
        string trimmed = attachmentId.Trim();
        var match = _turnAttachments.FirstOrDefault(a => string.Equals(a.Id, trimmed, StringComparison.Ordinal) ||
                                                         string.Equals(a.FileName, trimmed, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
            return match;

        if (_chatStore is not null)
        {
            foreach (var t in _chatStore.GetTurns(_threadId))
            {
                var found = t.Attachments.FirstOrDefault(a => string.Equals(a.Id, trimmed, StringComparison.Ordinal) ||
                                                              string.Equals(a.FileName, trimmed, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                    return found;
            }
        }

        throw new WorkspaceNotFoundException("attachment_not_found", $"Attachment '{attachmentId}' was not found on thread '{_threadId}'.");
    }

    private static int ParsePageNumberFromAnchor(string anchorRef)
    {
        string digits = new string(anchorRef.TakeWhile(static c => c != '@').Where(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p >= 1 ? p : 1;
    }

    private static ArtifactToolCallOutcome ErrorOutcome(string code, string message) =>
        new(JsonSerializer.Serialize(new { ok = false, errorCode = code, errorMessage = message, message }, DocumentWorkerProtocol.JsonOptions), IsError: true);

    private static string? GetStr(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int? GetInt(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)
            ? v
            : null;

    private static double? GetDouble(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double v)
            ? v
            : null;

    private static string TruncateShort(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}

// ==================== Deterministic Offline Artifact Planner (Shared by Local Chat & ScriptedWorkAgent) ====================

internal static class ArtifactTurnPlanner
{
    private static readonly Regex QuotedSpanRegex = new(@"[""']([^""']{1,120})[""']", RegexOptions.Compiled);
    private static readonly Regex CellRefRegex = new(@"\b(?:([A-Za-z0-9_]+)!)?\$?([A-Z]{1,3})\$?([1-9][0-9]{0,3})\b", RegexOptions.Compiled);
    private static readonly Regex SlideNumRegex = new(@"\bslide\s*#?(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PageNumRegex = new(@"\bpage\s*#?(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ParaNumRegex = new(@"\b(?:paragraph|para|#p)\s*#?(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static bool PromptHasArtifactIntent(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return false;

        string lower = prompt.ToLowerInvariant();
        bool mentionsFormat = lower.Contains(".docx", StringComparison.Ordinal) ||
                              lower.Contains(".xlsx", StringComparison.Ordinal) ||
                              lower.Contains(".pptx", StringComparison.Ordinal) ||
                              lower.Contains(".pdf", StringComparison.Ordinal) ||
                              lower.Contains(".csv", StringComparison.Ordinal) ||
                              lower.Contains("docx", StringComparison.Ordinal) ||
                              lower.Contains("word document", StringComparison.Ordinal) ||
                              lower.Contains("xlsx", StringComparison.Ordinal) ||
                              lower.Contains("workbook", StringComparison.Ordinal) ||
                              lower.Contains("spreadsheet", StringComparison.Ordinal) ||
                              lower.Contains("pptx", StringComparison.Ordinal) ||
                              lower.Contains("presentation", StringComparison.Ordinal) ||
                              lower.Contains("slide deck", StringComparison.Ordinal) ||
                              lower.Contains("pdf", StringComparison.Ordinal) ||
                              lower.Contains("artifact", StringComparison.Ordinal) ||
                              lower.Contains("markdown artifact", StringComparison.Ordinal) ||
                              lower.Contains("csv artifact", StringComparison.Ordinal);

        if (mentionsFormat)
            return true;

        bool mentionsArtifactVerb = (lower.Contains("tracked change", StringComparison.Ordinal) ||
                                     lower.Contains("annotate", StringComparison.Ordinal) ||
                                     lower.Contains("compare revision", StringComparison.Ordinal)) &&
                                    (lower.Contains("document", StringComparison.Ordinal) ||
                                     lower.Contains("paragraph", StringComparison.Ordinal) ||
                                     lower.Contains("slide", StringComparison.Ordinal) ||
                                     lower.Contains("page", StringComparison.Ordinal) ||
                                     lower.Contains("sheet", StringComparison.Ordinal));
        return mentionsArtifactVerb;
    }

    public static async Task<string> ExecuteLocalChatArtifactTurnAsync(
        WorkspaceStore store,
        ChatStore? chatStore,
        DocumentIngestionService ingestion,
        DocumentWorkerClient worker,
        WorkspaceProject? project,
        bool isPrivateThread,
        string threadId,
        string? turnId,
        string userPrompt,
        IReadOnlyList<ChatAttachment> attachments,
        IReadOnlyList<string>? assetIds,
        IReadOnlyList<string>? libraryItemIds,
        string? targetArtifactId,
        string? selectionAnchor,
        string? selectedText,
        CancellationToken cancellationToken)
    {
        var executor = new ArtifactToolExecutor(
            store: store,
            chatStore: chatStore,
            worker: worker,
            ingestion: ingestion,
            project: project,
            threadId: threadId,
            turnId: turnId,
            taskId: null,
            agentRunId: null,
            authorKind: ArtifactAuthorKind.Model,
            authorLabel: "Kittex Local Model",
            turnAttachments: attachments,
            isPrivateThread: isPrivateThread,
            explicitTurnAssetIds: assetIds);

        var (summary, _) = await RunPlannedArtifactActionsAsync(
            executor,
            store,
            ingestion,
            project,
            threadId,
            userPrompt,
            attachments,
            assetIds,
            libraryItemIds,
            targetArtifactId,
            selectionAnchor,
            selectedText,
            cancellationToken).ConfigureAwait(false);

        return summary;
    }

    public static async Task<(string SummaryText, List<ConversationArtifactCard> EmittedCards)> RunPlannedArtifactActionsAsync(
        ArtifactToolExecutor executor,
        WorkspaceStore store,
        DocumentIngestionService ingestion,
        WorkspaceProject? project,
        string threadId,
        string prompt,
        IReadOnlyList<ChatAttachment> attachments,
        IReadOnlyList<string>? assetIds,
        IReadOnlyList<string>? libraryItemIds,
        string? targetArtifactId,
        string? selectionAnchor,
        string? selectedText,
        CancellationToken ct,
        IReadOnlyList<string>? explicitWorkspacePaths = null)
    {
        var sb = new StringBuilder();
        var cards = new List<ConversationArtifactCard>();
        var ingestedSources = new List<(string Label, IngestedDocumentResult Ingested, string? AssetId, string? LibraryId, string? AttachmentId, string? Path)>();

        // 1. Ingest all explicit attachments, project assets, library items, and @-mentioned or explicit workspace files
        foreach (var att in attachments)
        {
            if (att.Kind == ChatAttachmentKind.Image) continue;
            var ing = await ingestion.IngestAttachmentAsync(att, ct).ConfigureAwait(false);
            ingestedSources.Add((att.FileName, ing, null, null, att.Id, null));
        }

        if (assetIds is { Count: > 0 })
        {
            foreach (string aid in assetIds.Where(static s => !string.IsNullOrWhiteSpace(s)))
            {
                string trimmedAid = aid.Trim();
                if (project is null)
                {
                    throw new WorkspaceNotFoundException(
                        "asset_not_found",
                        $"Project asset '{trimmedAid}' cannot be accessed in an unbound or private Chat thread.");
                }

                _ = executor.EnsureAssetNotReadDenied(trimmedAid);
                var ing = await ingestion.IngestAssetAsync(store, trimmedAid, project.Id, ct).ConfigureAwait(false);
                ingestedSources.Add((ing.FileName, ing, trimmedAid, null, null, null));
            }
        }

        if (libraryItemIds is { Count: > 0 })
        {
            foreach (string lid in libraryItemIds.Where(static s => !string.IsNullOrWhiteSpace(s)))
            {
                var ing = await ingestion.IngestLibraryItemAsync(store, lid.Trim(), ct).ConfigureAwait(false);
                ingestedSources.Add((ing.FileName, ing, null, lid.Trim(), null, null));
            }
        }

        if (project?.RootPath is { Length: > 0 })
        {
            var seenWorkspaceRels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidateRels = new List<string>();
            candidateRels.AddRange(WorkAgentRunner.ParseAndValidatePromptMentions(project, prompt));
            if (explicitWorkspacePaths is { Count: > 0 })
                candidateRels.AddRange(explicitWorkspacePaths);

            foreach (string candidateRel in candidateRels)
            {
                var (_, fullPath, relPath) = executor.ResolveAndAuthorizeScopedPath(candidateRel, WorkCapability.Read);
                if (seenWorkspaceRels.Add(relPath) && File.Exists(fullPath))
                {
                    var ing = await ingestion.IngestPathAsync(relPath, project.RootPath, renderPagePreviews: false, ct).ConfigureAwait(false);
                    ingestedSources.Add((ing.FileName, ing, null, null, null, relPath));
                }
            }
        }

        if (ingestedSources.Count > 0)
        {
            sb.AppendLine($"Ingested {ingestedSources.Count} source document(s) with structured citations:");
            foreach (var src in ingestedSources)
            {
                var topCitations = src.Ingested.Citations.Take(4).Select(static c => $"{c.FormattedTag} {c.Excerpt}").ToList();
                sb.AppendLine($"- **{src.Ingested.FileName}** ({ArtifactFormatters.FormatBadgeLabel(src.Ingested.Format)}, {src.Ingested.Citations.Count} anchors): {string.Join(" | ", topCitations)}");
            }
            sb.AppendLine();
        }

        string lower = (prompt ?? "").ToLowerInvariant();

        // Check if prompt attempts a scoped path escape on export/read/revise
        foreach (string escapeCandidate in ScanPathCandidates(prompt ?? ""))
        {
            if (escapeCandidate.Contains("..", StringComparison.Ordinal) ||
                escapeCandidate.Contains(ScopedFileExplorer.TrashDirectoryName, StringComparison.OrdinalIgnoreCase) ||
                (escapeCandidate.IndexOf(':') > 1))
            {
                _ = executor.ResolveAndAuthorizeScopedPath(escapeCandidate, WorkCapability.Read);
            }
        }

        bool wantsCreate = lower.Contains("create ", StringComparison.Ordinal) ||
                           lower.Contains("generate ", StringComparison.Ordinal) ||
                           lower.Contains("draft ", StringComparison.Ordinal) ||
                           lower.Contains("build ", StringComparison.Ordinal) ||
                           lower.Contains("produce ", StringComparison.Ordinal) ||
                           lower.Contains("make a ", StringComparison.Ordinal) ||
                           lower.Contains("new ", StringComparison.Ordinal);

        bool wantsRevise = !string.IsNullOrWhiteSpace(targetArtifactId) ||
                           lower.Contains("revise", StringComparison.Ordinal) ||
                           lower.Contains("edit ", StringComparison.Ordinal) ||
                           lower.Contains("update ", StringComparison.Ordinal) ||
                           lower.Contains("modify", StringComparison.Ordinal) ||
                           lower.Contains("replace ", StringComparison.Ordinal) ||
                           lower.Contains("change ", StringComparison.Ordinal) ||
                           lower.Contains("tracked change", StringComparison.Ordinal) ||
                           lower.Contains("recalculate", StringComparison.Ordinal);

        bool wantsAnnotate = lower.Contains("annotate", StringComparison.Ordinal) ||
                             lower.Contains("add annotation", StringComparison.Ordinal) ||
                             lower.Contains("add a note", StringComparison.Ordinal) ||
                             lower.Contains("attach an anchored annotation", StringComparison.Ordinal);

        bool wantsCompare = lower.Contains("compare", StringComparison.Ordinal);

        ArtifactFormat? detectedFormat = InferRequestedFormat(lower);
        ArtifactRecord? activeArtifact = !string.IsNullOrWhiteSpace(targetArtifactId)
            ? store.GetArtifact(targetArtifactId!)
            : null;

        if (activeArtifact is null && !wantsCreate)
        {
            var threadArtifacts = store.ListArtifacts(projectId: project?.Id, threadId: threadId);
            activeArtifact = detectedFormat.HasValue
                ? threadArtifacts.FirstOrDefault(a => a.Format == detectedFormat.Value)
                : threadArtifacts.FirstOrDefault();
        }

        // 2. Create artifact when requested (or when neither existing artifact nor ingested source matches)
        if (wantsCreate && string.IsNullOrWhiteSpace(targetArtifactId) &&
            (activeArtifact is null || (!lower.Contains("existing", StringComparison.Ordinal) && !lower.Contains("revise", StringComparison.Ordinal))))
        {
            var fmt = detectedFormat ?? ingestedSources.FirstOrDefault().Ingested?.Format ?? ArtifactFormat.Markdown;
            string title = ExtractTitleFromPrompt(prompt ?? "", fmt);
            object createArgs = BuildRichCreateArguments(fmt, title, prompt ?? "", ingestedSources.Select(static x => x.Ingested).ToList());
            var createOutcome = await executor.ExecuteAsync(
                new ChatToolCall($"call_create_{Guid.NewGuid():N}", "artifact_create", JsonSerializer.Serialize(createArgs, DocumentWorkerProtocol.JsonOptions)),
                ct).ConfigureAwait(false);

            if (createOutcome.Artifact is not null)
            {
                activeArtifact = createOutcome.Artifact;
                if (createOutcome.Card is not null) cards.Add(createOutcome.Card);
                sb.AppendLine($"Created **{activeArtifact.Title}** (`{activeArtifact.FileName}`, `{activeArtifact.Id}`, v1) via isolated document worker.");
            }
        }

        // 3. Revise existing artifact or fork ingested source into v1 + v2
        if (wantsRevise && (activeArtifact is not null || ingestedSources.Count > 0))
        {
            string? sourceAssetId = null;
            string? sourceLibId = null;
            string? sourceAttId = null;
            string? sourcePath = null;
            ArtifactFormat targetFmt = activeArtifact?.Format ?? ArtifactFormat.Markdown;

            if (activeArtifact is null)
            {
                var matchingSrc = detectedFormat.HasValue
                    ? ingestedSources.FirstOrDefault(s => s.Ingested.Format == detectedFormat.Value)
                    : ingestedSources[0];
                if (matchingSrc.Ingested is null)
                    matchingSrc = ingestedSources[0];

                targetFmt = matchingSrc.Ingested.Format;
                sourceAssetId = matchingSrc.AssetId;
                sourceLibId = matchingSrc.LibraryId;
                sourceAttId = matchingSrc.AttachmentId;
                sourcePath = matchingSrc.Path;
            }

            byte[]? currentBytes = activeArtifact is not null ? store.ReadArtifactRevisionBytes(activeArtifact.Id) : null;
            var reviseArgs = BuildRichReviseArguments(
                targetFmt,
                activeArtifact?.Id,
                sourcePath,
                sourceAssetId,
                sourceAttId,
                sourceLibId,
                prompt ?? "",
                selectionAnchor,
                selectedText,
                currentBytes);

            var revOutcome = await executor.ExecuteAsync(
                new ChatToolCall($"call_revise_{Guid.NewGuid():N}", "artifact_revise", JsonSerializer.Serialize(reviseArgs, DocumentWorkerProtocol.JsonOptions)),
                ct).ConfigureAwait(false);

            if (revOutcome.IsError)
            {
                sb.AppendLine($"Unsupported edit blocked safely (original preserved): {revOutcome.OutputJson}");
            }
            else if (revOutcome.Artifact is not null && revOutcome.Revision is not null)
            {
                activeArtifact = revOutcome.Artifact;
                if (revOutcome.Card is not null) cards.Add(revOutcome.Card);
                sb.AppendLine($"Revised **{activeArtifact.Title}** (`{activeArtifact.Id}`) to **v{revOutcome.Revision.RevisionNumber}** ({revOutcome.Revision.ChangeSummary}).");
            }
        }

        // 4. Annotate artifact when requested
        if (wantsAnnotate && activeArtifact is not null)
        {
            var (anchorKind, anchorRef) = ResolveAnnotationAnchor(activeArtifact.Format, prompt ?? "", selectionAnchor);
            string noteText = ExtractQuotedSpans(prompt ?? "").LastOrDefault()
                ?? $"Anchored review note on {anchorRef}";

            var annArgs = new
            {
                artifactId = activeArtifact.Id,
                anchorKind = ArtifactFormatters.FormatAnchorKind(anchorKind),
                anchorRef,
                note = noteText,
                selectedText,
                embedInDocument = activeArtifact.Format == ArtifactFormat.Pdf
            };

            var annOutcome = await executor.ExecuteAsync(
                new ChatToolCall($"call_annotate_{Guid.NewGuid():N}", "artifact_annotate", JsonSerializer.Serialize(annArgs, DocumentWorkerProtocol.JsonOptions)),
                ct).ConfigureAwait(false);

            if (annOutcome.Artifact is not null)
            {
                activeArtifact = annOutcome.Artifact;
                if (annOutcome.Card is not null) cards.Add(annOutcome.Card);
                sb.AppendLine($"Attached `{ArtifactFormatters.FormatAnchorKind(anchorKind)}` annotation at `{anchorRef}` on **{activeArtifact.Title}** (v{activeArtifact.CurrentRevisionNumber}).");
            }
        }

        // 5. Compare revisions when requested
        if (wantsCompare && activeArtifact is not null && activeArtifact.CurrentRevisionNumber >= 2)
        {
            var cmpArgs = new
            {
                artifactId = activeArtifact.Id,
                leftRevision = 1,
                rightRevision = activeArtifact.CurrentRevisionNumber
            };
            var cmpOutcome = await executor.ExecuteAsync(
                new ChatToolCall($"call_compare_{Guid.NewGuid():N}", "artifact_compare", JsonSerializer.Serialize(cmpArgs, DocumentWorkerProtocol.JsonOptions)),
                ct).ConfigureAwait(false);
            sb.AppendLine($"Revision comparison (`v1` -> `v{activeArtifact.CurrentRevisionNumber}`): {cmpOutcome.OutputJson}");
        }

        if (sb.Length == 0)
        {
            sb.Append("Processed artifact request.");
        }

        return (sb.ToString().Trim(), cards);
    }

    private static ArtifactFormat? InferRequestedFormat(string lower)
    {
        if (lower.Contains("docx", StringComparison.Ordinal) || lower.Contains("word document", StringComparison.Ordinal))
            return ArtifactFormat.Docx;
        if (lower.Contains("xlsx", StringComparison.Ordinal) || lower.Contains("workbook", StringComparison.Ordinal) || lower.Contains("spreadsheet", StringComparison.Ordinal) || lower.Contains("excel", StringComparison.Ordinal))
            return ArtifactFormat.Xlsx;
        if (lower.Contains("pptx", StringComparison.Ordinal) || lower.Contains("presentation", StringComparison.Ordinal) || lower.Contains("slide", StringComparison.Ordinal) || lower.Contains("powerpoint", StringComparison.Ordinal))
            return ArtifactFormat.Pptx;
        if (lower.Contains("pdf", StringComparison.Ordinal))
            return ArtifactFormat.Pdf;
        if (lower.Contains("csv", StringComparison.Ordinal))
            return ArtifactFormat.Csv;
        if (lower.Contains("json", StringComparison.Ordinal) || lower.Contains("yaml", StringComparison.Ordinal) || lower.Contains("xml", StringComparison.Ordinal) || lower.Contains("structured", StringComparison.Ordinal))
            return ArtifactFormat.StructuredText;
        if (lower.Contains("markdown", StringComparison.Ordinal) || lower.Contains(".md", StringComparison.Ordinal))
            return ArtifactFormat.Markdown;
        if (lower.Contains("plain text", StringComparison.Ordinal) || lower.Contains(".txt", StringComparison.Ordinal))
            return ArtifactFormat.PlainText;
        return null;
    }

    private static string ExtractTitleFromPrompt(string prompt, ArtifactFormat format)
    {
        var quoted = ExtractQuotedSpans(prompt);
        if (quoted.Count > 0 && quoted[0].Length is >= 3 and <= 72 && !quoted[0].Contains('/'))
            return quoted[0];

        return format switch
        {
            ArtifactFormat.Docx => "Executive Operations Brief",
            ArtifactFormat.Xlsx => "Quarterly Financial Forecast",
            ArtifactFormat.Pptx => "Architecture & Product Deck",
            ArtifactFormat.Pdf => "Paginated Architecture Summary",
            ArtifactFormat.Csv => "Operational Metrics Dataset",
            ArtifactFormat.StructuredText => "Service Configuration Spec",
            ArtifactFormat.Markdown => "Engineering Design Summary",
            _ => "Workspace Text Artifact"
        };
    }

    private static object BuildRichCreateArguments(
        ArtifactFormat format,
        string title,
        string prompt,
        IReadOnlyList<IngestedDocumentResult> contextDocs)
    {
        string fmtStr = ArtifactFormatters.FormatArtifactFormat(format);
        string contextNote = contextDocs.Count > 0
            ? $"Synthesized from {string.Join(", ", contextDocs.Select(static d => d.FileName))}."
            : $"Generated from prompt: {TruncateOneLine(prompt, 120)}";

        return format switch
        {
            ArtifactFormat.Docx => new
            {
                format = fmtStr,
                title,
                spec = new
                {
                    title,
                    paragraphs = new object[]
                    {
                        new { text = title, styleId = "Title" },
                        new { text = "1. Strategic Context", styleId = "Heading1" },
                        new
                        {
                            styleId = "Normal",
                            runs = new object[]
                            {
                                new { text = "Baseline assessment: ", bold = true, colorHex = "83475A" },
                                new { text = contextNote, italic = false }
                            }
                        },
                        new { text = "2. Actionable Recommendations", styleId = "Heading2" },
                        new { text = "Maintain isolated worker execution with deterministic verification.", styleId = "ListParagraph", bullet = true },
                        new { text = "Preserve untouched styles and original source files on every revision.", styleId = "ListParagraph", bullet = true }
                    },
                    tables = new object[]
                    {
                        new
                        {
                            headers = new[] { "Workstream", "Owner", "Target" },
                            rows = new[]
                            {
                                new[] { "Worker Isolation", "Core Platform", "100% Enforced" },
                                new[] { "Document Preview", "Desktop UI", "Interactive v1..vN" }
                            }
                        }
                    }
                }
            },

            ArtifactFormat.Xlsx => new
            {
                format = fmtStr,
                title,
                spec = new
                {
                    sheets = new object[]
                    {
                        new
                        {
                            name = "Summary",
                            cells = new object[]
                            {
                                new { cellRef = "A1", value = "Quarter", dataType = "string" },
                                new { cellRef = "B1", value = "Revenue", dataType = "string" },
                                new { cellRef = "C1", value = "Expense", dataType = "string" },
                                new { cellRef = "D1", value = "Net", dataType = "string" },
                                new { cellRef = "A2", value = "Q1", dataType = "string" },
                                new { cellRef = "B2", value = "1250" },
                                new { cellRef = "C2", value = "800" },
                                new { cellRef = "D2", formula = "B2-C2" },
                                new { cellRef = "A3", value = "Q2", dataType = "string" },
                                new { cellRef = "B3", value = "1520" },
                                new { cellRef = "C3", value = "860" },
                                new { cellRef = "D3", formula = "B3-C3" },
                                new { cellRef = "A4", value = "Q3", dataType = "string" },
                                new { cellRef = "B4", formula = "Inputs!B2" },
                                new { cellRef = "C4", value = "910" },
                                new { cellRef = "D4", formula = "B4-C4" },
                                new { cellRef = "A5", value = "Total", dataType = "string" },
                                new { cellRef = "B5", formula = "SUM(B2:B4)" },
                                new { cellRef = "C5", formula = "SUM(C2:C4)" },
                                new { cellRef = "D5", formula = "SUM(D2:D4)" }
                            },
                            charts = new object[]
                            {
                                new
                                {
                                    title = $"{title} Chart",
                                    chartKind = "bar",
                                    categoryFormula = "Summary!$A$2:$A$4",
                                    series = new object[]
                                    {
                                        new { name = "Revenue", valuesFormula = "Summary!$B$2:$B$4" },
                                        new { name = "Net", valuesFormula = "Summary!$D$2:$D$4" }
                                    }
                                }
                            }
                        },
                        new
                        {
                            name = "Inputs",
                            cells = new object[]
                            {
                                new { cellRef = "A1", value = "Parameter", dataType = "string" },
                                new { cellRef = "B1", value = "Amount", dataType = "string" },
                                new { cellRef = "A2", value = "Projected Q3 Revenue", dataType = "string" },
                                new { cellRef = "B2", value = "1840" }
                            }
                        }
                    }
                }
            },

            ArtifactFormat.Pptx => new
            {
                format = fmtStr,
                title,
                spec = new
                {
                    slides = new object[]
                    {
                        new
                        {
                            title,
                            bullets = new[] { contextNote, "Versioned artifact workflow across Chat and Work" },
                            notes = "Slide 1 speaker notes: set context and goals."
                        },
                        new
                        {
                            title = "Architecture & Visual Diagram",
                            bullets = new[] { "Isolated on-demand worker process", "Independent verification readers" },
                            notes = "Slide 2 speaker notes: walk through placed diagram asset.",
                            includeDiagram = true
                        },
                        new
                        {
                            title = "Next Steps & Export Readiness",
                            bullets = new[] { "Compare revisions before export", "Preserve untouched slides and source files" },
                            notes = "Slide 3 speaker notes: review sign-off checklist."
                        }
                    }
                }
            },

            ArtifactFormat.Pdf => new
            {
                format = fmtStr,
                title,
                spec = new
                {
                    pages = new object[]
                    {
                        new
                        {
                            heading = $"{title} — Overview",
                            lines = new[]
                            {
                                contextNote,
                                "Status: Draft Baseline Ready",
                                "Generated via ISO 32000-1 PDF 1.7 engine with PNG page previews."
                            }
                        },
                        new
                        {
                            heading = $"{title} — Verification & Controls",
                            lines = new[]
                            {
                                "Supports page replacement, anchored /Annot notes, and WinAnsi text edits.",
                                "Detects unsupported encrypted or reflow-breaking edits before saving."
                            }
                        }
                    }
                }
            },

            ArtifactFormat.Csv => new
            {
                format = fmtStr,
                title,
                content = "Metric,Baseline,Target,Status\nLatencyMs,18.5,12.0,On Track\nAvailabilityPct,99.90,99.98,Verified\n"
            },

            ArtifactFormat.StructuredText => new
            {
                format = fmtStr,
                title,
                content = JsonSerializer.Serialize(new
                {
                    title,
                    summary = contextNote,
                    version = 1,
                    controls = new { workerIsolated = true, preserveOriginals = true }
                }, new JsonSerializerOptions { WriteIndented = true }) + "\n"
            },

            _ => new
            {
                format = fmtStr,
                title,
                content = format == ArtifactFormat.Markdown
                    ? $"# {title}\n\n{contextNote}\n\n## Key Points\n\n- Versioned artifact revision v1\n- Ready for interactive Document Preview inspection\n"
                    : $"{title}\n{contextNote}\n"
            }
        };
    }

    private static object BuildRichReviseArguments(
        ArtifactFormat format,
        string? artifactId,
        string? sourcePath,
        string? sourceAssetId,
        string? sourceAttachmentId,
        string? sourceLibraryItemId,
        string prompt,
        string? selectionAnchor,
        string? selectedText,
        byte[]? existingBytes)
    {
        string lower = prompt.ToLowerInvariant();
        var quoted = ExtractQuotedSpans(prompt);

        object operations = format switch
        {
            ArtifactFormat.Docx => BuildDocxReviseOps(prompt, selectionAnchor, selectedText, quoted, existingBytes),
            ArtifactFormat.Xlsx => BuildXlsxReviseOps(prompt, selectionAnchor, quoted),
            ArtifactFormat.Pptx => BuildPptxReviseOps(prompt, selectionAnchor, quoted),
            ArtifactFormat.Pdf => BuildPdfReviseOps(lower, prompt, selectionAnchor, selectedText, quoted, existingBytes),
            ArtifactFormat.Csv => new
            {
                cellUpdates = new[] { new { row = 1, columnIndex = 1, value = ExtractFirstNumberToken(prompt) ?? "24.0" } }
            },
            ArtifactFormat.StructuredText => new
            {
                setKeys = new Dictionary<string, object> { ["updatedBy"] = "Kittex Model", ["revisionNote"] = TruncateOneLine(prompt, 80) }
            },
            _ => new
            {
                appendText = $"\nRevised: {TruncateOneLine(prompt, 120)}\n"
            }
        };

        return new
        {
            artifactId,
            sourcePath,
            sourceAssetId,
            sourceAttachmentId,
            sourceLibraryItemId,
            changeSummary = $"Applied model revision for: {TruncateOneLine(prompt, 80)}",
            operations
        };
    }

    private static object BuildDocxReviseOps(
        string prompt,
        string? selectionAnchor,
        string? selectedText,
        List<string> quoted,
        byte[]? existingBytes)
    {
        int targetIdx = 2;
        if (!string.IsNullOrWhiteSpace(selectionAnchor))
        {
            string digits = new string(selectionAnchor.Where(char.IsAsciiDigit).ToArray());
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 1)
                targetIdx = parsed - 1;
        }
        else if (ParaNumRegex.Match(prompt) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int pNum) && pNum >= 1)
        {
            targetIdx = pNum - 1;
        }

        string existingParaText = "";
        if (existingBytes is { Length: > 0 })
        {
            try
            {
                var rep = IndependentDocxReader.Inspect(existingBytes);
                if (rep.Paragraphs.Count > 0)
                {
                    targetIdx = Math.Clamp(targetIdx, 0, rep.Paragraphs.Count - 1);
                    existingParaText = rep.Paragraphs[targetIdx].PlainText;
                }
            }
            catch { }
        }

        string newText;
        if (quoted.Count >= 2 && existingParaText.Contains(quoted[0], StringComparison.OrdinalIgnoreCase))
        {
            newText = existingParaText.Replace(quoted[0], quoted[1], StringComparison.OrdinalIgnoreCase);
        }
        else if (quoted.Count >= 1)
        {
            newText = existingParaText.Length > 0 ? $"{existingParaText} ({quoted[^1]})" : quoted[^1];
        }
        else
        {
            newText = existingParaText.Length > 0
                ? $"{existingParaText} [Updated with verified Q4 figures]"
                : $"Updated paragraph: {TruncateOneLine(prompt, 100)}";
        }

        return new
        {
            paragraphEdits = new[]
            {
                new
                {
                    paragraphIndex = targetIdx,
                    matchText = !string.IsNullOrWhiteSpace(selectedText) ? selectedText : null,
                    newText,
                    trackChanges = true,
                    author = "Kittex Model"
                }
            }
        };
    }

    private static object BuildXlsxReviseOps(string prompt, string? selectionAnchor, List<string> quoted)
    {
        string sheet = "";
        string cell = "B2";
        if (!string.IsNullOrWhiteSpace(selectionAnchor))
        {
            if (selectionAnchor.Contains('!'))
            {
                int bang = selectionAnchor.IndexOf('!');
                sheet = selectionAnchor[..bang].Trim('\'');
                cell = selectionAnchor[(bang + 1)..];
            }
            else
            {
                cell = selectionAnchor;
            }
        }
        else if (CellRefRegex.Match(prompt) is { Success: true } m)
        {
            sheet = m.Groups[1].Value;
            cell = m.Groups[2].Value + m.Groups[3].Value;
        }

        string newVal = quoted.FirstOrDefault(static q => q.StartsWith('='))
            ?? ExtractLastNumberToken(prompt)
            ?? "2400";

        return new
        {
            cellUpdates = new[]
            {
                new { sheetName = sheet, cellRef = cell, value = newVal }
            }
        };
    }

    private static object BuildPptxReviseOps(string prompt, string? selectionAnchor, List<string> quoted)
    {
        int slideNum = 2;
        if (!string.IsNullOrWhiteSpace(selectionAnchor))
        {
            string digits = new string(selectionAnchor.TakeWhile(static c => c != ':').Where(char.IsAsciiDigit).ToArray());
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int s) && s >= 1)
                slideNum = s;
        }
        else if (SlideNumRegex.Match(prompt) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int sm) && sm >= 1)
        {
            slideNum = sm;
        }

        string newTitle = quoted.Count > 0 ? quoted[0] : $"Updated Slide {slideNum} — Revised Key Takeaways";
        string newBody = quoted.Count > 1 ? quoted[1] : $"Targeted update applied to Slide {slideNum}: {TruncateOneLine(prompt, 80)}";

        return new
        {
            slideEdits = new[]
            {
                new
                {
                    slideNumber = slideNum,
                    newTitle,
                    newBullets = new[] { newBody, "Untouched slides preserved with identical layout coordinates" }
                }
            }
        };
    }

    private static object BuildPdfReviseOps(
        string lower,
        string prompt,
        string? selectionAnchor,
        string? selectedText,
        List<string> quoted,
        byte[]? existingBytes)
    {
        int pageNum = 1;
        if (!string.IsNullOrWhiteSpace(selectionAnchor))
        {
            string digits = new string(selectionAnchor.TakeWhile(static c => c != '@').Where(char.IsAsciiDigit).ToArray());
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p >= 1)
                pageNum = p;
        }
        else if (PageNumRegex.Match(prompt) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int pm) && pm >= 1)
        {
            pageNum = pm;
        }

        if (lower.Contains("replace page", StringComparison.Ordinal))
        {
            string replacementHeading = quoted.Count > 0 ? quoted[0] : $"Replaced Page {pageNum}";
            return new
            {
                replacePage = new
                {
                    pageNumber = pageNum,
                    heading = replacementHeading,
                    lines = new[]
                    {
                        $"Replacement page {pageNum} generated via conversational PDF tool.",
                        TruncateOneLine(prompt, 72)
                    }
                }
            };
        }

        if (lower.Contains("reflow", StringComparison.Ordinal))
        {
            return new
            {
                editText = new { pageNumber = pageNum, findText = "Draft", replaceText = "Line 1\nLine 2 multi-paragraph reflow" }
            };
        }

        string findSpan = !string.IsNullOrWhiteSpace(selectedText) ? selectedText! : (quoted.Count >= 2 ? quoted[0] : "Draft");
        string replaceSpan = quoted.Count >= 2 ? quoted[1] : (quoted.Count == 1 ? quoted[0] : "Final Approved");

        if (existingBytes is { Length: > 0 } && string.IsNullOrWhiteSpace(selectedText) && quoted.Count < 2)
        {
            try
            {
                var pdfRep = IndependentPdfReader.Inspect(existingBytes);
                if (pageNum >= 1 && pageNum <= pdfRep.Pages.Count)
                {
                    string pageText = pdfRep.Pages[pageNum - 1].ExtractedText;
                    string? firstLine = pageText.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(firstLine) && !pageText.Contains(findSpan, StringComparison.Ordinal))
                    {
                        string[] words = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (words.Length > 0)
                        {
                            findSpan = words[^1];
                            replaceSpan = "Verified";
                        }
                    }
                }
            }
            catch { }
        }

        return new
        {
            editText = new
            {
                pageNumber = pageNum,
                findText = findSpan,
                replaceText = replaceSpan
            }
        };
    }

    private static (ArtifactAnchorKind Kind, string AnchorRef) ResolveAnnotationAnchor(
        ArtifactFormat format,
        string prompt,
        string? selectionAnchor)
    {
        if (!string.IsNullOrWhiteSpace(selectionAnchor))
        {
            var inferredKind = format switch
            {
                ArtifactFormat.Docx => ArtifactAnchorKind.Paragraph,
                ArtifactFormat.Xlsx => ArtifactAnchorKind.Cell,
                ArtifactFormat.Pptx => ArtifactAnchorKind.Slide,
                ArtifactFormat.Pdf => ArtifactAnchorKind.Page,
                _ => ArtifactAnchorKind.LineRange
            };
            return (inferredKind, selectionAnchor.Trim());
        }

        return format switch
        {
            ArtifactFormat.Docx => (ArtifactAnchorKind.Paragraph, ParaNumRegex.Match(prompt) is { Success: true } pm ? $"p{pm.Groups[1].Value}" : "p1"),
            ArtifactFormat.Xlsx => (ArtifactAnchorKind.Cell, CellRefRegex.Match(prompt) is { Success: true } cm ? cm.Value : "Summary!B2"),
            ArtifactFormat.Pptx => (ArtifactAnchorKind.Slide, SlideNumRegex.Match(prompt) is { Success: true } sm ? $"slide{sm.Groups[1].Value}" : "slide1"),
            ArtifactFormat.Pdf => (ArtifactAnchorKind.Page, PageNumRegex.Match(prompt) is { Success: true } pgm ? $"page{pgm.Groups[1].Value}" : "page1"),
            _ => (ArtifactAnchorKind.LineRange, "L1-L3")
        };
    }

    private static List<string> ExtractQuotedSpans(string text)
    {
        var list = new List<string>();
        foreach (Match m in QuotedSpanRegex.Matches(text))
        {
            if (m.Groups[1].Value is { Length: > 0 } val)
                list.Add(val);
        }
        return list;
    }

    private static string? ExtractFirstNumberToken(string text)
    {
        foreach (string tok in text.Split([' ', ',', ';', '(', ')', '$', '%'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                return tok;
        }
        return null;
    }

    private static string? ExtractLastNumberToken(string text)
    {
        string? last = null;
        foreach (string tok in text.Split([' ', ',', ';', '(', ')', '$', '%'], StringSplitOptions.RemoveEmptyEntries))
        {
            // Ignore slide/page numbers like "2" if larger numbers exist
            if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                last = tok;
        }
        return last;
    }

    private static IEnumerable<string> ScanPathCandidates(string prompt)
    {
        foreach (string raw in prompt.Split([' ', '\t', '\r', '\n', '"', '\'', '`', '(', ')'], StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = raw.TrimEnd('.', ',', ';');
            if (trimmed.Contains("..", StringComparison.Ordinal) ||
                trimmed.Contains(ScopedFileExplorer.TrashDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                yield return trimmed;
            }
        }
    }

    private static string TruncateOneLine(string text, int max)
    {
        string clean = (text ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= max ? clean : clean[..(max - 1)] + "…";
    }
}
