using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace Kittex.Core;

public sealed class RemoteControlSessionHost : IAsyncDisposable, IDisposable
{
    public const string DefaultPortValue = "47831";
    public const int DefaultPort = 47831;
    public const string ExclusiveAuthorizedIp = "44.64.0.24";

    private static readonly ChatConnection LocalDemoConnection =
        new("local-demo", "Local demo", "Scripted", "local");

    private static readonly JsonSerializerOptions SseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly object _initGate = new();
    private readonly string _hostProfileDirectory;
    private readonly string _remoteProfileDirectory;
    private readonly RemoteControlStore _controlStore;
    private readonly bool _ownsControlStore;
    private readonly IConnectorSecretStore? _secretStore;
    private readonly Func<IReadOnlyList<ChatConnection>>? _getHostConnections;
    private readonly Func<IReadOnlyDictionary<string, ConnectionModelCatalogRecord>>? _getHostModelCatalogs;
    private readonly Func<IReadOnlyList<WorkspaceProject>>? _getHostProjects;
    private readonly Func<string, string?> _readHostApiKey;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<ChatConnection, IChatProvider>? _customChatProviderFactory;
    private readonly Func<ChatConnection, IWorkModelProvider>? _customWorkProviderFactory;
    private readonly DocumentWorkerClient? _documentWorker;
    private readonly Func<IReadOnlyList<McpServerRecord>>? _getHostMcpServers;
    private readonly Func<string, IReadOnlyList<ProjectMcpBindingRecord>>? _getHostProjectMcpBindings;
    private readonly Func<IReadOnlyList<PluginRegistrationRecord>>? _getHostPlugins;
    private readonly Func<string, IReadOnlyList<ProjectPluginBindingRecord>>? _getHostProjectPluginBindings;

    private ChatStore? _remoteChatStore;
    private WorkspaceStore? _remoteWorkspaceStore;
    private WorkCoordinator? _remoteWorkCoordinator;
    private ConnectorRuntimeManager? _remoteConnectorRuntime;
    private ChatArtifactCoordinator? _remoteChatOnlyCoordinator;
    private ChatArtifactCoordinator? _remoteChatCoordinator;
    private WorkAgentRunner? _remoteWorkRunner;
    private volatile bool _sessionStoresInitialized;

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeChatStreams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ActiveWorkStreamRegistration> _activeWorkStreams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _threadUpdatedTimestamps = new(StringComparer.Ordinal);
    private int _disposed;

    public RemoteControlSessionHost(
        string hostProfileDirectory,
        RemoteControlStore? controlStore = null,
        IConnectorSecretStore? secretStore = null,
        Func<IReadOnlyList<ChatConnection>>? getHostConnections = null,
        Func<IReadOnlyList<WorkspaceProject>>? getHostProjects = null,
        Func<string, string?>? readHostApiKey = null,
        HttpClient? httpClient = null,
        Func<ChatConnection, IChatProvider>? customChatProviderFactory = null,
        Func<ChatConnection, IWorkModelProvider>? customWorkProviderFactory = null,
        DocumentWorkerClient? documentWorker = null,
        Func<IReadOnlyList<McpServerRecord>>? getHostMcpServers = null,
        Func<string, IReadOnlyList<ProjectMcpBindingRecord>>? getHostProjectMcpBindings = null,
        Func<IReadOnlyList<PluginRegistrationRecord>>? getHostPlugins = null,
        Func<string, IReadOnlyList<ProjectPluginBindingRecord>>? getHostProjectPluginBindings = null,
        Func<IReadOnlyDictionary<string, ConnectionModelCatalogRecord>>? getHostModelCatalogs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostProfileDirectory);

        string fullHostDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(hostProfileDirectory.Trim()));
        if (string.Equals(Path.GetFileName(fullHostDir), "remote-control", StringComparison.OrdinalIgnoreCase))
        {
            _remoteProfileDirectory = fullHostDir;
            _hostProfileDirectory = Path.GetDirectoryName(fullHostDir) ?? fullHostDir;
        }
        else
        {
            _hostProfileDirectory = fullHostDir;
            _remoteProfileDirectory = Path.Combine(_hostProfileDirectory, "remote-control");
        }

        Directory.CreateDirectory(_remoteProfileDirectory);

        _secretStore = secretStore;
        if (controlStore is null)
        {
            _controlStore = new RemoteControlStore(_hostProfileDirectory, mirrorSecretStore: secretStore);
            _ownsControlStore = true;
        }
        else
        {
            _controlStore = controlStore;
            _ownsControlStore = false;
        }

        _getHostConnections = getHostConnections;
        _getHostProjects = getHostProjects;
        _readHostApiKey = readHostApiKey ?? (static _ => null);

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

        _customChatProviderFactory = customChatProviderFactory;
        _customWorkProviderFactory = customWorkProviderFactory;
        _documentWorker = documentWorker;
        _getHostMcpServers = getHostMcpServers;
        _getHostProjectMcpBindings = getHostProjectMcpBindings;
        _getHostPlugins = getHostPlugins;
        _getHostProjectPluginBindings = getHostProjectPluginBindings;
        _getHostModelCatalogs = getHostModelCatalogs;
    }

    public string HostProfileDirectory => _hostProfileDirectory;

    public string RemoteProfileDirectory => _remoteProfileDirectory;

    public RemoteControlStore ControlStore => _controlStore;

    public bool AreSessionStoresInitialized => _sessionStoresInitialized;

    public event Action<RemoteLiveEvent>? LiveEventPublished;

    internal ChatStore GetIsolatedChatStoreForTests()
    {
        EnsureIsolatedStores();
        return _remoteChatStore!;
    }

    internal WorkspaceStore GetIsolatedWorkspaceStoreForTests()
    {
        EnsureIsolatedStores();
        return _remoteWorkspaceStore!;
    }

    // ==================== Connections & Shared Projects Bridge ====================

    public IReadOnlyList<RemoteConnectionSummaryDto> ListAvailableConnections()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EnsureIsolatedStores();

        var synced = SyncAndCollectHostConnections();
        var hostCatalogs = TryReadHostModelCatalogs();
        var remoteCatalogs = _remoteChatStore!.ListConnectionModelCatalogs();

        var results = new List<RemoteConnectionSummaryDto>(synced.Count);
        foreach (var conn in synced)
        {
            results.Add(BuildConnectionSummaryDto(conn, hostCatalogs, remoteCatalogs));
        }

        return results;
    }

    public RemoteConnectionSummaryDto UpdateRemoteConnectionSelection(
        string connectionId,
        string? model,
        string? thinkingEffort)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(connectionId))
            throw new WorkspaceValidationException("invalid_argument", "Connection ID is required.");

        EnsureIsolatedStores();
        var synced = SyncAndCollectHostConnections();
        string targetId = connectionId.Trim();
        var found = synced.FirstOrDefault(c => string.Equals(c.Id, targetId, StringComparison.Ordinal))
            ?? throw new WorkspaceNotFoundException("connection_not_found", $"Connection '{targetId}' was not found.");

        if (string.Equals(found.Provider, "local", StringComparison.OrdinalIgnoreCase))
        {
            string localModel = string.IsNullOrWhiteSpace(model) ? "Scripted" : model.Trim();
            var updatedLocal = found with { Model = localModel, ThinkingEffort = ThinkingEffort.Default };
            return BuildConnectionSummaryDto(updatedLocal, TryReadHostModelCatalogs(), _remoteChatStore!.ListConnectionModelCatalogs());
        }

        string nextModel = !string.IsNullOrWhiteSpace(model) ? model.Trim() : found.Model;
        if (nextModel.Any(static c => !char.IsAsciiLetterOrDigit(c) && !".:_-/".Contains(c)))
        {
            throw new WorkspaceValidationException("invalid_argument", "Enter a valid model ID without spaces.");
        }

        ThinkingEffort requestedEffort = found.ThinkingEffort;
        if (!string.IsNullOrWhiteSpace(thinkingEffort))
        {
            if (!ThinkingEffortFormatters.TryParseWireValue(thinkingEffort, out var parsedEffort))
                throw new WorkspaceValidationException("invalid_argument", $"Unsupported thinking effort '{thinkingEffort}'.");
            requestedEffort = parsedEffort;
        }

        var normalizedEffort = ProviderModelCatalog.NormalizeThinkingEffort(found.Provider, nextModel, requestedEffort);
        if (!string.IsNullOrWhiteSpace(nextModel))
        {
            var existingCat = _remoteChatStore!.GetConnectionModelCatalog(found.Id)?.Models ?? [];
            if (!existingCat.Contains(nextModel, StringComparer.Ordinal))
            {
                var nextCat = new[] { nextModel }.Concat(existingCat).Distinct(StringComparer.Ordinal).ToArray();
                _ = _remoteChatStore.SaveConnectionModelCatalog(found.Id, found.Provider, nextCat);
            }
        }

        var persisted = _remoteChatStore!.UpdateConnectionModelAndThinking(found.Id, nextModel, normalizedEffort);
        return BuildConnectionSummaryDto(persisted, TryReadHostModelCatalogs(), _remoteChatStore.ListConnectionModelCatalogs());
    }

    public async Task<RemoteConnectionSummaryDto> RefreshRemoteConnectionCatalogAsync(
        string connectionId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(connectionId))
            throw new WorkspaceValidationException("invalid_argument", "Connection ID is required.");

        EnsureIsolatedStores();
        var synced = SyncAndCollectHostConnections();
        string targetId = connectionId.Trim();
        var conn = synced.FirstOrDefault(c => string.Equals(c.Id, targetId, StringComparison.Ordinal))
            ?? throw new WorkspaceNotFoundException("connection_not_found", $"Connection '{targetId}' was not found.");

        if (conn.Provider is not ("local" or "claude-code" or "codex") &&
            conn.AccessKind != ConnectionAccessKind.ExternalHandoff)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));

            IReadOnlyList<string> discovered;
            if (conn.Provider == "compatible")
            {
                string? optionalKey = ResolveHostApiKey(conn.Id);
                var compat = new OpenAiCompatibleChatProvider(_httpClient, () => optionalKey);
                var probe = await compat.ProbeEndpointAsync(conn, timeout.Token, probeCapabilitiesEndpoint: true).ConfigureAwait(false);
                conn = _remoteChatStore!.UpdateConnectionCapabilities(conn.Id, probe.Capabilities);
                discovered = probe.Models;
            }
            else
            {
                string? apiKey = ResolveHostApiKey(conn.Id);
                string? normOrigin = !string.IsNullOrWhiteSpace(conn.EndpointOrigin)
                    ? conn.EndpointOrigin
                    : (!string.IsNullOrWhiteSpace(conn.EndpointBaseUrl)
                        ? OriginCredentialGuard.NormalizeOrigin(conn.EndpointBaseUrl)
                        : null);
                discovered = await ProviderModelCatalog.ListAsync(
                    _httpClient,
                    conn.Provider,
                    apiKey,
                    timeout.Token,
                    conn.WorkspaceId,
                    conn.EndpointBaseUrl,
                    normOrigin).ConfigureAwait(false);
            }

            _ = _remoteChatStore!.SaveConnectionModelCatalog(conn.Id, conn.Provider, discovered);
        }

        return BuildConnectionSummaryDto(conn, TryReadHostModelCatalogs(), _remoteChatStore!.ListConnectionModelCatalogs());
    }

    public IReadOnlyList<RemoteProjectSummaryDto> ListSharedProjects()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EnsureIsolatedStores();

        var shared = SyncAndCollectSharedProjects();
        var results = new List<RemoteProjectSummaryDto>(shared.Count);
        foreach (var proj in shared)
        {
            bool hasRoot = !string.IsNullOrWhiteSpace(proj.RootPath);
            string? rootName = hasRoot
                ? Path.GetFileName(ScopedFileExplorer.TrimTrailingSeparator(proj.RootPath!))
                : null;
            if (hasRoot && string.IsNullOrWhiteSpace(rootName))
                rootName = proj.RootPath;

            results.Add(new RemoteProjectSummaryDto(
                Id: proj.Id,
                Name: proj.Name,
                HasRootPath: hasRoot,
                RootName: rootName,
                UpdatedUtcMs: proj.UpdatedUtc));
        }

        return results;
    }

    // ==================== Isolated Thread CRUD & Inspection ====================

    public RemoteThreadSummaryDto CreateRemoteThread(
        string? title = null,
        string? projectId = null,
        RemoteSessionMode mode = RemoteSessionMode.Chat)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EnsureIsolatedStores();

        string? normalizedProjectId = string.IsNullOrWhiteSpace(projectId) ? null : projectId.Trim();
        if (normalizedProjectId is not null)
        {
            _ = RequireSharedProject(normalizedProjectId);
        }

        var chatStore = _remoteChatStore!;
        var wsStore = _remoteWorkspaceStore!;

        var created = chatStore.CreateThread();
        string effectiveTitle = ChatStore.DefaultTitle;
        if (!string.IsNullOrWhiteSpace(title))
        {
            effectiveTitle = title.Trim();
            chatStore.RenameThread(created.Id, effectiveTitle);
        }

        _ = wsStore.BindThread(created.Id, normalizedProjectId, isPrivate: false, title: effectiveTitle);
        _ = wsStore.SaveThreadModeState(
            new ThreadModeStateUpdate(
                ThreadId: created.Id,
                ActiveMode: mode == RemoteSessionMode.Work ? WorkSurfaceMode.Work : WorkSurfaceMode.Chat,
                ProjectId: normalizedProjectId),
            chatStore,
            requireKnownThread: false);

        long now = NowUtcMs();
        _threadUpdatedTimestamps[created.Id] = now;

        var summary = BuildThreadSummary(created.Id, chatStore.ListThreads().First(t => t.Id == created.Id));
        PublishLiveEvent("threads_changed", created.Id, null, new { action = "created", thread = summary });
        return summary;
    }

    public IReadOnlyList<RemoteThreadSummaryDto> ListRemoteThreads()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EnsureIsolatedStores();
        _ = SyncAndCollectSharedProjects();

        var threads = _remoteChatStore!.ListThreads();
        var summaries = new List<RemoteThreadSummaryDto>(threads.Count);
        foreach (var thread in threads)
        {
            summaries.Add(BuildThreadSummary(thread.Id, thread));
        }

        return summaries
            .OrderByDescending(static t => t.UpdatedUtcMs)
            .ToList();
    }

    public RemoteThreadDetail GetRemoteThreadDetail(string threadId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(threadId))
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");

        EnsureIsolatedStores();
        _ = SyncAndCollectSharedProjects();

        string trimmedId = threadId.Trim();
        var chatThread = _remoteChatStore!.ListThreads()
            .FirstOrDefault(t => string.Equals(t.Id, trimmedId, StringComparison.Ordinal))
            ?? throw new WorkspaceNotFoundException("thread_not_found", $"Remote thread '{trimmedId}' was not found.");

        var summary = BuildThreadSummary(trimmedId, chatThread);
        var turns = _remoteChatStore.GetTurns(trimmedId);
        var latestTask = FindLatestTaskForThread(trimmedId, summary.ProjectId);

        IReadOnlyList<WorkActivityItemRecord> activities = [];
        IReadOnlyList<WorkApprovalRecord> pendingApprovals = [];

        if (latestTask is not null)
        {
            try
            {
                activities = _remoteWorkspaceStore!.ListWorkActivityItems(latestTask.ProjectId, latestTask.Id);
            }
            catch
            {
                activities = [];
            }

            pendingApprovals = latestTask.Approvals
                .Where(static a => a.Status == WorkApprovalStatus.Pending)
                .ToList();
        }
        else if (!string.IsNullOrWhiteSpace(summary.ProjectId) && _remoteWorkspaceStore!.GetProject(summary.ProjectId!) is not null)
        {
            try
            {
                activities = _remoteWorkspaceStore.ListWorkActivityItems(summary.ProjectId!, threadId: trimmedId);
            }
            catch
            {
                activities = [];
            }
        }
        else if (_remoteWorkspaceStore!.GetProject(WorkspaceStore.GeneralWorkProjectId) is not null)
        {
            try
            {
                activities = _remoteWorkspaceStore.ListWorkActivityItems(WorkspaceStore.GeneralWorkProjectId, threadId: trimmedId);
            }
            catch
            {
                activities = [];
            }
        }

        var artifacts = _remoteWorkspaceStore!.ListConversationArtifactCards(threadId: trimmedId);
        return new RemoteThreadDetail(
            Thread: summary,
            Turns: turns,
            Task: latestTask,
            Activities: activities,
            PendingApprovals: pendingApprovals,
            Artifacts: artifacts);
    }

    public async Task<bool> DeleteRemoteThreadAsync(string threadId, string actor = "host")
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(threadId))
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");

        EnsureIsolatedStores();
        string trimmedId = threadId.Trim();
        bool existed = _remoteChatStore!.ListThreads().Any(t => string.Equals(t.Id, trimmedId, StringComparison.Ordinal));
        if (!existed)
            return false;

        _ = await StopRemoteRunAsync(trimmedId, actor).ConfigureAwait(false);

        DeleteTasksForThread(trimmedId);
        _remoteWorkspaceStore!.DeleteThreadWorkspaceState(trimmedId);
        _remoteChatStore.DeleteThread(trimmedId);
        _threadUpdatedTimestamps.TryRemove(trimmedId, out _);

        _controlStore.RecordAuditEvent(
            "thread_deleted",
            actor,
            $"Deleted isolated remote thread '{trimmedId}'.");
        PublishLiveEvent("threads_changed", trimmedId, null, new { action = "deleted", threadId = trimmedId });
        return true;
    }

    public async Task ClearAllRemoteHistoryAsync(string actor = "host")
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EnsureIsolatedStores();

        foreach (var thread in _remoteChatStore!.ListThreads().ToList())
        {
            _ = await StopRemoteRunAsync(thread.Id, actor).ConfigureAwait(false);
            DeleteTasksForThread(thread.Id);
            _remoteWorkspaceStore!.DeleteThreadWorkspaceState(thread.Id);
            _remoteChatStore.DeleteThread(thread.Id);
        }

        _threadUpdatedTimestamps.Clear();
        _controlStore.RecordAuditEvent(
            "history_cleared",
            actor,
            "Cleared all isolated remote session threads and history.");
        PublishLiveEvent("threads_changed", null, null, new { action = "cleared" });
    }

    // ==================== Streaming Chat & Work ====================

    public PreparedRemoteChatExecution PrepareRemoteChat(string threadId, RemoteChatStreamRequest request)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(threadId))
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");
        if (string.IsNullOrWhiteSpace(request.Prompt))
            throw new WorkspaceValidationException("invalid_argument", "Chat prompt is required.");

        EnsureIsolatedStores();
        string trimmedThreadId = threadId.Trim();
        if (!_remoteChatStore!.ListThreads().Any(t => string.Equals(t.Id, trimmedThreadId, StringComparison.Ordinal)))
        {
            throw new WorkspaceNotFoundException("thread_not_found", $"Remote thread '{trimmedThreadId}' was not found.");
        }

        var binding = _remoteWorkspaceStore!.GetThreadBinding(trimmedThreadId);
        string? effectiveProjectId = !string.IsNullOrWhiteSpace(request.ProjectId)
            ? request.ProjectId.Trim()
            : binding?.ProjectId;

        if (!string.IsNullOrWhiteSpace(effectiveProjectId))
        {
            _ = RequireSharedProject(effectiveProjectId!);
            if (!string.Equals(binding?.ProjectId, effectiveProjectId, StringComparison.Ordinal))
            {
                _ = _remoteWorkspaceStore.BindThread(trimmedThreadId, effectiveProjectId, isPrivate: false);
            }
        }

        var connection = ResolveRemoteConnection(request.ConnectionId, request.Model, request.ThinkingEffort);
        var settings = _controlStore.GetSettings();

        return new PreparedRemoteChatExecution(
            ThreadId: trimmedThreadId,
            Prompt: request.Prompt,
            Connection: connection,
            ProjectId: effectiveProjectId,
            TargetArtifactId: string.IsNullOrWhiteSpace(request.TargetArtifactId) ? null : request.TargetArtifactId.Trim(),
            CapabilityCeiling: settings.CapabilityCeiling);
    }

    public async IAsyncEnumerable<RemoteSseEvent> StreamPreparedChatAsync(
        PreparedRemoteChatExecution prepared,
        string peerIp = ExclusiveAuthorizedIp,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        EnsureIsolatedStores();

        var chatStore = _remoteChatStore!;
        var wsStore = _remoteWorkspaceStore!;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (_activeChatStreams.TryRemove(prepared.ThreadId, out var priorCts))
        {
            try { priorCts.Cancel(); } catch { }
        }
        _activeChatStreams[prepared.ThreadId] = linkedCts;

        foreach (var dangling in chatStore.GetTurns(prepared.ThreadId).Where(static t => t.Status == "streaming"))
        {
            try { chatStore.UpdateReply(dangling.Id, dangling.Text ?? "", "interrupted", dangling.Usage); } catch { }
        }

        _ = wsStore.SaveThreadModeState(
            new ThreadModeStateUpdate(
                ThreadId: prepared.ThreadId,
                ActiveMode: WorkSurfaceMode.Chat,
                ProjectId: prepared.ProjectId),
            chatStore,
            requireKnownThread: false);

        var assistantTurn = chatStore.BeginReply(prepared.ThreadId, prepared.Prompt, prepared.Connection);
        var allTurns = chatStore.GetTurns(prepared.ThreadId);
        string userTurnId = allTurns.LastOrDefault(static t => t.Role == "user")?.Id ?? "";
        var promptHistory = chatStore.GetPromptHistory(prepared.ThreadId);
        var outboundHistory = ChatContextInspector.PrepareHistory(prepared.Connection, promptHistory);

        _threadUpdatedTimestamps[prepared.ThreadId] = NowUtcMs();

        var startedPayload = new
        {
            threadId = prepared.ThreadId,
            assistantTurnId = assistantTurn.Id,
            connectionId = prepared.Connection.Id,
            model = prepared.Connection.Model
        };
        PublishLiveEvent("turn_started", prepared.ThreadId, null, startedPayload);
        yield return SerializeSse("turn_started", startedPayload);

        var coordinator = prepared.CapabilityCeiling == RemoteCapabilityCeiling.ChatOnly
            ? _remoteChatOnlyCoordinator!
            : _remoteChatCoordinator!;
        bool enableAutomationTools = prepared.CapabilityCeiling == RemoteCapabilityCeiling.FullHostControl;

        IChatProvider? fallbackProvider = _customChatProviderFactory?.Invoke(prepared.Connection)
            ?? (string.Equals(prepared.Connection.Provider, "local", StringComparison.OrdinalIgnoreCase)
                ? new ScriptedChatProvider()
                : null);
        IWorkModelProvider? workProviderOverride = _customWorkProviderFactory?.Invoke(prepared.Connection);

        var inProgressReq = new ChatInProgressArtifactTurnRequest(
            ThreadId: prepared.ThreadId,
            AssistantTurnId: assistantTurn.Id,
            Connection: prepared.Connection,
            OutboundHistory: outboundHistory,
            FallbackChatProvider: fallbackProvider,
            ModelProviderOverride: workProviderOverride,
            ProjectId: prepared.ProjectId,
            TargetArtifactId: prepared.TargetArtifactId,
            EnableAutomationTools: enableAutomationTools);

        var textSb = new StringBuilder();
        TokenUsage? finalUsage = null;
        RemoteSseEvent? terminalErrorEvent = null;
        bool completedNormally = false;

        var channel = Channel.CreateUnbounded<RemoteSseEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        var producerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var ev in coordinator.ExecuteInProgressReplyAsync(inProgressReq, linkedCts.Token).ConfigureAwait(false))
                {
                    if (!string.IsNullOrEmpty(ev.Delta))
                    {
                        textSb.Append(ev.Delta);
                        _threadUpdatedTimestamps[prepared.ThreadId] = NowUtcMs();
                        var deltaObj = new { delta = ev.Delta };
                        PublishLiveEvent("text_delta", prepared.ThreadId, null, new { threadId = prepared.ThreadId, delta = ev.Delta });
                        channel.Writer.TryWrite(SerializeSse("text_delta", deltaObj));
                    }

                    if (ev.ToolCall is not null)
                    {
                        var tcObj = new
                        {
                            id = ev.ToolCall.Id,
                            name = ev.ToolCall.Name,
                            argumentsJson = ev.ToolCall.ArgumentsJson
                        };
                        PublishLiveEvent("tool_call", prepared.ThreadId, null, tcObj);
                        channel.Writer.TryWrite(SerializeSse("tool_call", tcObj));
                    }

                    if (ev.Usage is not null)
                    {
                        finalUsage = new TokenUsage(
                            ev.Usage.InputTokens ?? finalUsage?.InputTokens,
                            ev.Usage.OutputTokens ?? finalUsage?.OutputTokens);
                    }
                }

                string finalText = textSb.ToString();
                chatStore.UpdateReply(assistantTurn.Id, finalText, "complete", finalUsage);
                _threadUpdatedTimestamps[prepared.ThreadId] = NowUtcMs();

                var cards = wsStore.ListConversationArtifactCards(threadId: prepared.ThreadId, turnId: assistantTurn.Id);
                var artifactDtos = new List<object>(cards.Count);
                foreach (var card in cards)
                {
                    var artRec = wsStore.GetArtifact(card.ArtifactId);
                    var artDto = new
                    {
                        artifactId = card.ArtifactId,
                        title = card.Title,
                        fileName = card.FileName,
                        format = ArtifactFormatters.FormatArtifactFormat(card.Format),
                        mediaType = artRec?.MediaType ?? WorkspaceFormatters.GuessMediaType(card.FileName),
                        byteLength = artRec?.ByteLength ?? 0L,
                        revisionNumber = card.RevisionNumber
                    };
                    artifactDtos.Add(artDto);
                    PublishLiveEvent("artifact_created", prepared.ThreadId, null, artDto);
                    channel.Writer.TryWrite(SerializeSse("artifact_created", artDto));
                }

                var completedObj = new
                {
                    threadId = prepared.ThreadId,
                    userTurnId,
                    assistantTurnId = assistantTurn.Id,
                    assistantText = finalText,
                    usage = new
                    {
                        inputTokens = finalUsage?.InputTokens ?? 0,
                        outputTokens = finalUsage?.OutputTokens ?? 0
                    },
                    artifacts = artifactDtos
                };
                completedNormally = true;
                PublishLiveEvent("chat_completed", prepared.ThreadId, null, completedObj);
                channel.Writer.TryWrite(SerializeSse("completed", completedObj));
            }
            catch (OperationCanceledException)
            {
                try { chatStore.UpdateReply(assistantTurn.Id, textSb.ToString(), "interrupted", finalUsage); } catch { }
                var errObj = new { code = "cancelled", message = "Remote chat stream was cancelled." };
                terminalErrorEvent = SerializeSse("error", errObj);
                PublishLiveEvent("run_cancelled", prepared.ThreadId, null, errObj);
            }
            catch (Exception ex)
            {
                try { chatStore.UpdateReply(assistantTurn.Id, textSb.ToString(), "failed", finalUsage); } catch { }
                string code = MapExceptionCode(ex);
                var errObj = new { code, message = ex.Message };
                terminalErrorEvent = SerializeSse("error", errObj);
                PublishLiveEvent("chat_error", prepared.ThreadId, null, errObj);
            }
            finally
            {
                if (_activeChatStreams.TryGetValue(prepared.ThreadId, out var current) && ReferenceEquals(current, linkedCts))
                {
                    _activeChatStreams.TryRemove(prepared.ThreadId, out _);
                }
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var sse in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return sse;
            }

            await producerTask.ConfigureAwait(false);
        }
        finally
        {
            try { linkedCts.Cancel(); } catch { }
            try { _ = await Task.WhenAny(producerTask, Task.Delay(1500)).ConfigureAwait(false); } catch { }

            if (_activeChatStreams.TryGetValue(prepared.ThreadId, out var current) && ReferenceEquals(current, linkedCts))
            {
                _activeChatStreams.TryRemove(prepared.ThreadId, out _);
            }
        }

        if (terminalErrorEvent is not null)
        {
            yield return terminalErrorEvent;
        }

        if (completedNormally)
        {
            _controlStore.RecordAuditEvent(
                "remote_chat_turn",
                peerIp,
                $"Completed remote Chat turn on thread '{prepared.ThreadId}' ({prepared.Connection.Id}).");
        }

        yield return SerializeSse("done", new { ok = terminalErrorEvent is null });
    }

    public PreparedRemoteWorkExecution PrepareRemoteWork(string threadId, RemoteWorkStreamRequest request)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(threadId))
            throw new WorkspaceValidationException("invalid_argument", "Thread ID is required.");

        var settings = _controlStore.GetSettings();
        if (settings.CapabilityCeiling == RemoteCapabilityCeiling.ChatOnly)
        {
            throw new WorkspaceValidationException(
                "capability_ceiling_exceeded",
                "Remote Work execution is disabled because the host Capability Ceiling is set to 'Chat only'.");
        }

        EnsureIsolatedStores();
        string trimmedThreadId = threadId.Trim();
        if (!_remoteChatStore!.ListThreads().Any(t => string.Equals(t.Id, trimmedThreadId, StringComparison.Ordinal)))
        {
            throw new WorkspaceNotFoundException("thread_not_found", $"Remote thread '{trimmedThreadId}' was not found.");
        }

        var binding = _remoteWorkspaceStore!.GetThreadBinding(trimmedThreadId);
        string? effectiveProjectId = !string.IsNullOrWhiteSpace(request.ProjectId)
            ? request.ProjectId.Trim()
            : binding?.ProjectId;

        WorkspaceProject project;
        if (string.IsNullOrWhiteSpace(effectiveProjectId) || WorkspaceStore.IsGeneralWorkProject(effectiveProjectId))
        {
            project = _remoteWorkspaceStore.EnsureGeneralWorkScopeProject();
        }
        else
        {
            project = RequireSharedProject(effectiveProjectId);
            if (!string.Equals(binding?.ProjectId, project.Id, StringComparison.Ordinal))
            {
                _ = _remoteWorkspaceStore.BindThread(trimmedThreadId, project.Id, isPrivate: false);
            }
        }

        bool isResume = request.Resume || (request.ApprovePlan && string.IsNullOrWhiteSpace(request.Prompt));
        if (!isResume && string.IsNullOrWhiteSpace(request.Prompt))
        {
            throw new WorkspaceValidationException("invalid_argument", "Work prompt text is required unless resume is true.");
        }

        WorkExecutionPolicy policy = !string.IsNullOrWhiteSpace(request.Policy)
            ? WorkAgentFormatters.ParseExecutionPolicy(request.Policy)
            : WorkExecutionPolicy.AskBeforeEditsAndCommands;

        var connection = ResolveRemoteConnection(request.ConnectionId, request.Model, request.ThinkingEffort);
        Func<string, bool>? toolFilter = settings.CapabilityCeiling == RemoteCapabilityCeiling.WorkspaceWork
            ? static toolName => !M8ToolCatalog.IsM8Tool(toolName)
            : null;

        return new PreparedRemoteWorkExecution(
            ThreadId: trimmedThreadId,
            ProjectId: project.Id,
            TaskId: string.IsNullOrWhiteSpace(request.TaskId) ? null : request.TaskId.Trim(),
            Prompt: request.Prompt,
            Connection: connection,
            Policy: policy,
            ApprovePlan: request.ApprovePlan,
            Resume: request.Resume,
            WaitForLiveApproval: request.WaitForLiveApproval ?? true,
            ToolFilter: toolFilter,
            ApprovalPolicy: settings.ApprovalPolicy);
    }

    public async IAsyncEnumerable<RemoteSseEvent> StreamPreparedWorkAsync(
        PreparedRemoteWorkExecution prepared,
        string peerIp = ExclusiveAuthorizedIp,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prepared);
        EnsureIsolatedStores();

        var wsStore = _remoteWorkspaceStore!;
        var workRunner = _remoteWorkRunner!;
        var workCoordinator = _remoteWorkCoordinator!;

        _ = wsStore.SaveThreadModeState(
            new ThreadModeStateUpdate(
                ThreadId: prepared.ThreadId,
                ActiveMode: WorkSurfaceMode.Work,
                ProjectId: WorkspaceStore.IsGeneralWorkProject(prepared.ProjectId) ? null : prepared.ProjectId),
            _remoteChatStore,
            requireKnownThread: false);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var channel = Channel.CreateUnbounded<RemoteSseEvent>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false
        });

        string streamKey = $"{prepared.ThreadId}:{Guid.NewGuid():N}";
        var registration = new ActiveWorkStreamRegistration(prepared.ThreadId, prepared.ProjectId, linkedCts, channel.Writer);
        _activeWorkStreams[streamKey] = registration;

        var emittedApprovalIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        var trackedCommandRunIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        void EmitPendingApprovalsForTask(string? taskId)
        {
            if (string.IsNullOrWhiteSpace(taskId))
                return;

            registration.TaskId = taskId;
            bool requiresHost = _controlStore.GetSettings().ApprovalPolicy == RemoteApprovalPolicy.RequireHostApproval;
            IReadOnlyList<WorkApprovalRecord> approvals;
            try
            {
                approvals = wsStore.ListWorkApprovals(taskId);
            }
            catch
            {
                return;
            }

            foreach (var app in approvals)
            {
                if (app.Status != WorkApprovalStatus.Pending)
                    continue;
                if (!emittedApprovalIds.TryAdd(app.Id, 1))
                    continue;

                var appPayload = new
                {
                    approvalId = app.Id,
                    projectId = app.ProjectId,
                    taskId = app.TaskId,
                    kind = WorkAgentRunner.FormatCliApprovalKind(app),
                    command = app.Command,
                    workingDirectory = app.WorkingDirectory,
                    grantRoot = app.GrantRoot,
                    reason = app.Reason,
                    requiresHostApproval = requiresHost
                };
                PublishLiveEvent("approval_required", prepared.ThreadId, taskId, appPayload);
                channel.Writer.TryWrite(SerializeSse("approval_required", appPayload));
            }
        }

        void OnCommandLiveOutput(object? sender, WorkCommandLiveDelta delta)
        {
            if (string.IsNullOrEmpty(delta.DeltaText))
                return;

            bool belongs = trackedCommandRunIds.ContainsKey(delta.CommandRunId);
            if (!belongs && !string.IsNullOrWhiteSpace(registration.TaskId))
            {
                try
                {
                    var cmdRun = wsStore.GetWorkCommandRun(delta.CommandRunId);
                    if (cmdRun is not null && string.Equals(cmdRun.TaskId, registration.TaskId, StringComparison.Ordinal))
                    {
                        trackedCommandRunIds[delta.CommandRunId] = 1;
                        belongs = true;
                    }
                }
                catch
                {
                }
            }

            if (belongs)
            {
                var cmdPayload = new
                {
                    commandRunId = delta.CommandRunId,
                    stream = delta.StreamName,
                    delta = delta.DeltaText
                };
                PublishLiveEvent("command_delta", prepared.ThreadId, registration.TaskId, cmdPayload);
                channel.Writer.TryWrite(SerializeSse("command_delta", cmdPayload));
            }
        }

        void OnPowerShellLiveOutput(WorkCommandLiveOutputDelta delta) =>
            OnCommandLiveOutput(null, delta.ToWorkCommandLiveDelta());

        workCoordinator.CommandRunner.LiveOutputReceived += OnCommandLiveOutput;
        workRunner.AutomationRuntime.PowerShellRunner.LiveOutputReceived += OnPowerShellLiveOutput;

        _threadUpdatedTimestamps[prepared.ThreadId] = NowUtcMs();
        var startedPayload = new
        {
            threadId = prepared.ThreadId,
            projectId = prepared.ProjectId,
            prompt = prepared.Prompt ?? ""
        };
        PublishLiveEvent("task_started", prepared.ThreadId, prepared.TaskId, startedPayload);
        yield return SerializeSse("task_started", startedPayload);

        RemoteSseEvent? terminalErrorEvent = null;
        bool completedNormally = false;

        var producerTask = Task.Run(async () =>
        {
            try
            {
                var workReq = new WorkPromptRequest(
                    ProjectId: prepared.ProjectId,
                    Prompt: prepared.Prompt,
                    ThreadId: prepared.ThreadId,
                    TaskId: prepared.TaskId,
                    Connection: prepared.Connection,
                    ConnectionId: prepared.Connection.Id,
                    Model: prepared.Connection.Model,
                    Policy: prepared.Policy,
                    ApprovePlan: prepared.ApprovePlan,
                    Resume: prepared.Resume,
                    WaitForLiveApproval: prepared.WaitForLiveApproval,
                    ToolFilter: prepared.ToolFilter);

                var runResult = await workRunner.RunPromptAsync(
                    workReq,
                    onProgress: update =>
                    {
                        _threadUpdatedTimestamps[prepared.ThreadId] = NowUtcMs();
                        if (!string.IsNullOrWhiteSpace(update.TaskId))
                            registration.TaskId = update.TaskId;

                        if (update.Activity?.CommandRunId is { Length: > 0 } actCmdId)
                            trackedCommandRunIds[actCmdId] = 1;

                        switch (update.EventType)
                        {
                            case "thinking_delta":
                                if (!string.IsNullOrEmpty(update.DeltaText))
                                {
                                    var thinkObj = new { delta = update.DeltaText, agentRunId = update.AgentRunId };
                                    PublishLiveEvent("thinking_delta", prepared.ThreadId, update.TaskId, thinkObj);
                                    channel.Writer.TryWrite(SerializeSse("thinking_delta", thinkObj));
                                }
                                break;

                            case "text_delta":
                                if (!string.IsNullOrEmpty(update.DeltaText))
                                {
                                    var txtObj = new { delta = update.DeltaText, agentRunId = update.AgentRunId };
                                    PublishLiveEvent("text_delta", prepared.ThreadId, update.TaskId, txtObj);
                                    channel.Writer.TryWrite(SerializeSse("text_delta", txtObj));
                                }
                                break;

                            case "waiting_approval":
                            case "awaiting_approval":
                                EmitPendingApprovalsForTask(update.TaskId);
                                break;

                            default:
                                if (update.Activity is { } act)
                                {
                                    var actObj = MapActivityDto(act);
                                    PublishLiveEvent("activity", prepared.ThreadId, update.TaskId, actObj);
                                    channel.Writer.TryWrite(SerializeSse("activity", actObj));
                                }
                                break;
                        }

                        if (update.CommandDelta is { } cd && !string.IsNullOrEmpty(cd.DeltaText))
                        {
                            var cdObj = new
                            {
                                commandRunId = cd.CommandRunId,
                                stream = cd.StreamName,
                                delta = cd.DeltaText
                            };
                            channel.Writer.TryWrite(SerializeSse("command_delta", cdObj));
                        }
                    },
                    cancellationToken: linkedCts.Token).ConfigureAwait(false);

                registration.TaskId = runResult.TaskId;
                EmitPendingApprovalsForTask(runResult.TaskId);

                var artifactDtos = new List<object>();
                foreach (var c in (runResult.ArtifactCards ?? []))
                {
                    var artRec = wsStore.GetArtifact(c.ArtifactId);
                    var artDto = new
                    {
                        artifactId = c.ArtifactId,
                        title = c.Title,
                        fileName = c.FileName,
                        format = ArtifactFormatters.FormatArtifactFormat(c.Format),
                        mediaType = artRec?.MediaType ?? WorkspaceFormatters.GuessMediaType(c.FileName),
                        byteLength = artRec?.ByteLength ?? 0L,
                        revisionNumber = c.RevisionNumber
                    };
                    artifactDtos.Add(artDto);
                    PublishLiveEvent("artifact_created", prepared.ThreadId, runResult.TaskId, artDto);
                    channel.Writer.TryWrite(SerializeSse("artifact_created", artDto));
                }

                bool requiresHost = _controlStore.GetSettings().ApprovalPolicy == RemoteApprovalPolicy.RequireHostApproval;
                var pendingApprovalDtos = runResult.PendingApprovals
                    .Select(a => MapApprovalDto(a, requiresHost))
                    .ToArray();

                var completedObj = new
                {
                    threadId = runResult.ThreadId,
                    projectId = runResult.ProjectId,
                    taskId = runResult.TaskId,
                    taskStatus = WorkFormatters.FormatTaskStatus(runResult.TaskStatus),
                    assistantText = runResult.AssistantText,
                    steps = runResult.Task.Steps.Select(static s => new
                    {
                        id = s.Id,
                        ordinal = s.Ordinal,
                        kind = WorkFormatters.FormatStepKind(s.Kind),
                        title = s.Title,
                        status = WorkFormatters.FormatStepStatus(s.Status),
                        targetPath = s.TargetPath,
                        outcomeSummary = s.OutcomeSummary,
                        errorCode = s.ErrorCode
                    }).ToArray(),
                    changesSummary = new
                    {
                        touchedFilesCount = runResult.ChangesSummary.TouchedFilesCount,
                        totalLinesAdded = runResult.ChangesSummary.TotalLinesAdded,
                        totalLinesRemoved = runResult.ChangesSummary.TotalLinesRemoved,
                        changes = runResult.ChangesSummary.Changes.Select(static ch => new
                        {
                            changeId = ch.ChangeId,
                            relativePath = ch.RelativePath,
                            status = ch.Status,
                            changeKind = ch.ChangeKind,
                            linesAdded = ch.LinesAdded,
                            linesRemoved = ch.LinesRemoved
                        }).ToArray()
                    },
                    pendingApprovals = pendingApprovalDtos,
                    artifacts = artifactDtos
                };

                completedNormally = true;
                PublishLiveEvent("work_completed", prepared.ThreadId, runResult.TaskId, completedObj);
                channel.Writer.TryWrite(SerializeSse("completed", completedObj));
            }
            catch (OperationCanceledException)
            {
                var errObj = new { code = "cancelled", message = "Remote Work run was cancelled." };
                terminalErrorEvent = SerializeSse("error", errObj);
                PublishLiveEvent("run_cancelled", prepared.ThreadId, registration.TaskId, errObj);
            }
            catch (Exception ex)
            {
                string code = MapExceptionCode(ex);
                var errObj = new { code, message = ex.Message };
                terminalErrorEvent = SerializeSse("error", errObj);
                PublishLiveEvent("work_error", prepared.ThreadId, registration.TaskId, errObj);
            }
            finally
            {
                workCoordinator.CommandRunner.LiveOutputReceived -= OnCommandLiveOutput;
                workRunner.AutomationRuntime.PowerShellRunner.LiveOutputReceived -= OnPowerShellLiveOutput;
                _activeWorkStreams.TryRemove(streamKey, out _);
                channel.Writer.TryComplete();
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var sse in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return sse;
            }

            await producerTask.ConfigureAwait(false);
        }
        finally
        {
            try { linkedCts.Cancel(); } catch { }
            try { _ = await Task.WhenAny(producerTask, Task.Delay(1500)).ConfigureAwait(false); } catch { }

            workCoordinator.CommandRunner.LiveOutputReceived -= OnCommandLiveOutput;
            workRunner.AutomationRuntime.PowerShellRunner.LiveOutputReceived -= OnPowerShellLiveOutput;
            _activeWorkStreams.TryRemove(streamKey, out _);
        }

        if (terminalErrorEvent is not null)
        {
            yield return terminalErrorEvent;
        }

        if (completedNormally)
        {
            _controlStore.RecordAuditEvent(
                "remote_work_turn",
                peerIp,
                $"Completed remote Work stream on thread '{prepared.ThreadId}' (project '{prepared.ProjectId}').");
        }

        yield return SerializeSse("done", new { ok = terminalErrorEvent is null });
    }

    // ==================== Approvals, Cancellation & Artifacts ====================

    public IReadOnlyList<WorkApprovalRecord> ListPendingApprovals(bool onlySharedProjects = false)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        EnsureIsolatedStores();
        var sharedProjects = SyncAndCollectSharedProjects();
        HashSet<string>? sharedProjectIds = onlySharedProjects
            ? new HashSet<string>(sharedProjects.Select(static p => p.Id), StringComparer.Ordinal)
            : null;

        var wsStore = _remoteWorkspaceStore!;
        var pending = new List<WorkApprovalRecord>();
        var projectsToScan = new List<WorkspaceProject>(wsStore.ListProjects());
        if (wsStore.GetProject(WorkspaceStore.GeneralWorkProjectId) is { } generalProj)
        {
            projectsToScan.Add(generalProj);
        }

        foreach (var proj in projectsToScan)
        {
            if (sharedProjectIds is not null &&
                !WorkspaceStore.IsGeneralWorkProject(proj.Id) &&
                !sharedProjectIds.Contains(proj.Id))
            {
                continue;
            }

            foreach (var task in wsStore.ListWorkTasks(proj.Id))
            {
                foreach (var app in task.Approvals)
                {
                    if (app.Status == WorkApprovalStatus.Pending)
                    {
                        pending.Add(app);
                    }
                }
            }
        }

        return pending
            .OrderBy(static a => a.CreatedUtc)
            .ToList();
    }

    public Task<RemoteApprovalResolutionResult> ResolveApprovalFromHostAsync(
        string approvalId,
        string decision,
        string? projectId = null) =>
        ResolveApprovalAsync(approvalId, decision, fromHost: true, projectId: projectId);

    public Task<RemoteApprovalResolutionResult> ResolveApprovalAsync(
        string approvalId,
        string decision,
        bool fromHost,
        string? projectId = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(approvalId))
            throw new WorkspaceValidationException("invalid_argument", "Approval ID is required.");
        if (string.IsNullOrWhiteSpace(decision))
            throw new WorkspaceValidationException("invalid_argument", "Approval decision is required.");

        var (_, normalizedDecision) = WorkAgentRunner.ParseCliApprovalDecision(decision);
        if (!fromHost)
        {
            var settings = _controlStore.GetSettings();
            if (settings.ApprovalPolicy == RemoteApprovalPolicy.RequireHostApproval &&
                !string.Equals(normalizedDecision, "deny", StringComparison.Ordinal))
            {
                _controlStore.RecordAuditEvent(
                    "approval_blocked_host_required",
                    ExclusiveAuthorizedIp,
                    $"Blocked remote '{normalizedDecision}' on approval '{approvalId.Trim()}' because RequireHostApproval is active.");
                throw new WorkspaceValidationException(
                    "host_approval_required",
                    "Host policy requires approvals to be granted locally in the Kittex Remote Sessions window on Windows.");
            }
        }

        EnsureIsolatedStores();
        string trimmedApprovalId = approvalId.Trim();
        var existing = _remoteWorkspaceStore!.GetWorkApproval(trimmedApprovalId)
            ?? throw new WorkspaceNotFoundException("approval_not_found", $"Approval '{trimmedApprovalId}' was not found.");

        string effectiveProjectId = !string.IsNullOrWhiteSpace(projectId)
            ? projectId.Trim()
            : existing.ProjectId;

        if (!fromHost)
        {
            if (!string.IsNullOrWhiteSpace(existing.ProjectId) &&
                !WorkspaceStore.IsGeneralWorkProject(existing.ProjectId))
            {
                _ = RequireSharedProject(existing.ProjectId);
            }

            if (!string.IsNullOrWhiteSpace(effectiveProjectId) &&
                !WorkspaceStore.IsGeneralWorkProject(effectiveProjectId) &&
                !string.Equals(effectiveProjectId, existing.ProjectId, StringComparison.Ordinal))
            {
                _ = RequireSharedProject(effectiveProjectId);
            }
        }

        if (!_remoteWorkRunner!.TrySubmitLiveApprovalDecision(effectiveProjectId, existing.Id, decision, out var resolved))
        {
            resolved = _remoteWorkRunner.ResolveApprovalWithGrant(effectiveProjectId, existing.Id, decision);
        }

        string resolvedBy = fromHost ? "host" : "remote";
        var resolvedEventPayload = new
        {
            approvalId = resolved.Approval.Id,
            decision = resolved.NormalizedDecision,
            resolvedBy
        };

        var sseEvent = SerializeSse("approval_resolved", resolvedEventPayload);
        foreach (var (_, activeWork) in _activeWorkStreams)
        {
            if (string.Equals(activeWork.TaskId, resolved.Approval.TaskId, StringComparison.Ordinal) ||
                string.Equals(activeWork.ProjectId, resolved.Approval.ProjectId, StringComparison.Ordinal))
            {
                activeWork.ChannelWriter.TryWrite(sseEvent);
            }
        }

        var parentTask = _remoteWorkspaceStore.GetWorkTask(resolved.Approval.TaskId);
        if (!string.IsNullOrWhiteSpace(parentTask?.ThreadId))
        {
            _threadUpdatedTimestamps[parentTask!.ThreadId!] = NowUtcMs();
        }

        PublishLiveEvent("approval_resolved", parentTask?.ThreadId, resolved.Approval.TaskId, resolvedEventPayload);
        _controlStore.RecordAuditEvent(
            "approval_resolved",
            fromHost ? "host" : ExclusiveAuthorizedIp,
            $"Approval '{resolved.Approval.Id}' resolved as '{resolved.NormalizedDecision}' by {resolvedBy}.");

        return Task.FromResult(new RemoteApprovalResolutionResult(
            Approval: resolved.Approval,
            NormalizedDecision: resolved.NormalizedDecision,
            GrantId: resolved.GrantId,
            ResolvedBy: resolvedBy));
    }

    public async Task<bool> StopRemoteRunAsync(string threadOrTaskId, string actor = "host")
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(threadOrTaskId))
            throw new WorkspaceValidationException("invalid_argument", "Thread or task ID is required.");

        EnsureIsolatedStores();
        string trimmedId = threadOrTaskId.Trim();
        bool cancelledAny = false;
        string? affectedThreadId = null;
        string? affectedTaskId = null;

        if (_activeChatStreams.TryRemove(trimmedId, out var chatCts))
        {
            affectedThreadId = trimmedId;
            cancelledAny = true;
            try { chatCts.Cancel(); } catch { }
        }

        foreach (var (_, workReg) in _activeWorkStreams)
        {
            if (string.Equals(workReg.ThreadId, trimmedId, StringComparison.Ordinal) ||
                string.Equals(workReg.TaskId, trimmedId, StringComparison.Ordinal))
            {
                affectedThreadId ??= workReg.ThreadId;
                affectedTaskId ??= workReg.TaskId;
                cancelledAny = true;
                try { workReg.Cts.Cancel(); } catch { }
            }
        }

        var wsStore = _remoteWorkspaceStore!;
        var targetTasks = new List<WorkTask>();
        if (wsStore.GetWorkTask(trimmedId) is { } directTask)
        {
            targetTasks.Add(directTask);
        }
        else
        {
            var projectsToScan = new List<WorkspaceProject>(wsStore.ListProjects());
            if (wsStore.GetProject(WorkspaceStore.GeneralWorkProjectId) is { } generalProj)
                projectsToScan.Add(generalProj);

            foreach (var proj in projectsToScan)
            {
                foreach (var t in wsStore.ListWorkTasks(proj.Id, trimmedId))
                {
                    if (t.Status is WorkTaskStatus.Running or WorkTaskStatus.AwaitingApproval or WorkTaskStatus.Pending or WorkTaskStatus.Paused)
                    {
                        targetTasks.Add(t);
                    }
                }
            }
        }

        foreach (var task in targetTasks)
        {
            affectedTaskId ??= task.Id;
            affectedThreadId ??= task.ThreadId;

            foreach (var run in wsStore.ListWorkAgentRuns(task.ProjectId, task.Id))
            {
                if (run.Status is WorkAgentRunStatus.Running or WorkAgentRunStatus.WaitingApproval)
                {
                    try
                    {
                        _ = await _remoteWorkRunner!.StopAgentRunAsync(run.Id).ConfigureAwait(false);
                        cancelledAny = true;
                    }
                    catch
                    {
                    }
                }
            }

            if (task.Status != WorkTaskStatus.Cancelled && task.Status != WorkTaskStatus.Completed)
            {
                try
                {
                    _ = await _remoteWorkCoordinator!.CancelTaskAsync(task.Id).ConfigureAwait(false);
                    cancelledAny = true;
                }
                catch
                {
                }
            }
        }

        if (cancelledAny)
        {
            if (!string.IsNullOrWhiteSpace(affectedThreadId))
                _threadUpdatedTimestamps[affectedThreadId!] = NowUtcMs();

            _controlStore.RecordAuditEvent(
                "run_stopped",
                actor,
                $"Stopped remote run '{trimmedId}'.");
            PublishLiveEvent("run_cancelled", affectedThreadId ?? trimmedId, affectedTaskId, new
            {
                id = trimmedId,
                threadId = affectedThreadId,
                taskId = affectedTaskId,
                cancelledBy = actor
            });
        }

        return cancelledAny;
    }

    public byte[] ReadRemoteArtifactBytes(string artifactId, out ArtifactRecord artifact, bool fromHost = true)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(artifactId))
            throw new WorkspaceValidationException("invalid_argument", "Artifact ID is required.");

        EnsureIsolatedStores();
        string trimmedId = artifactId.Trim();
        artifact = _remoteWorkspaceStore!.RequireArtifact(trimmedId);

        if (!fromHost)
        {
            string? checkProjectId = artifact.ProjectId;
            if (string.IsNullOrWhiteSpace(checkProjectId) && !string.IsNullOrWhiteSpace(artifact.ThreadId))
            {
                checkProjectId = _remoteWorkspaceStore.GetThreadBinding(artifact.ThreadId!)?.ProjectId;
            }

            if (!string.IsNullOrWhiteSpace(checkProjectId) &&
                !WorkspaceStore.IsGeneralWorkProject(checkProjectId!))
            {
                _ = RequireSharedProject(checkProjectId!);
            }
        }

        return _remoteWorkspaceStore.ReadArtifactRevisionBytes(artifact.Id);
    }

    // ==================== Disposal ====================

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var (_, chatCts) in _activeChatStreams)
        {
            try { chatCts.Cancel(); } catch { }
        }
        _activeChatStreams.Clear();

        foreach (var (_, workReg) in _activeWorkStreams)
        {
            try { workReg.Cts.Cancel(); } catch { }
        }
        _activeWorkStreams.Clear();

        WorkAgentRunner? workRunner;
        ChatArtifactCoordinator? chatCoord;
        ChatArtifactCoordinator? chatOnlyCoord;
        ConnectorRuntimeManager? connRuntime;
        WorkCoordinator? workCoord;
        WorkspaceStore? wsStore;
        ChatStore? chatStore;

        lock (_initGate)
        {
            workRunner = _remoteWorkRunner;
            chatCoord = _remoteChatCoordinator;
            chatOnlyCoord = _remoteChatOnlyCoordinator;
            connRuntime = _remoteConnectorRuntime;
            workCoord = _remoteWorkCoordinator;
            wsStore = _remoteWorkspaceStore;
            chatStore = _remoteChatStore;

            _remoteWorkRunner = null;
            _remoteChatCoordinator = null;
            _remoteChatOnlyCoordinator = null;
            _remoteConnectorRuntime = null;
            _remoteWorkCoordinator = null;
            _remoteWorkspaceStore = null;
            _remoteChatStore = null;
            _sessionStoresInitialized = false;
        }

        if (workRunner is not null)
        {
            try { await workRunner.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (chatCoord is not null)
        {
            try { await chatCoord.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (chatOnlyCoord is not null)
        {
            try { await chatOnlyCoord.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (connRuntime is not null)
        {
            try { await connRuntime.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        if (workCoord is not null)
        {
            try { await workCoord.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        try { wsStore?.Dispose(); } catch { }
        try { chatStore?.Dispose(); } catch { }

        if (_ownsHttpClient)
        {
            try { _httpClient.Dispose(); } catch { }
        }

        if (_ownsControlStore)
        {
            try { _controlStore.Dispose(); } catch { }
        }
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();

    // ==================== Private Initialization & Sync Helpers ====================

    private void EnsureIsolatedStores()
    {
        if (_sessionStoresInitialized)
            return;

        lock (_initGate)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_sessionStoresInitialized)
                return;

            Directory.CreateDirectory(_remoteProfileDirectory);

            var chatStore = new ChatStore(Path.Combine(_remoteProfileDirectory, "conversations.db"));
            var wsStore = new WorkspaceStore(_remoteProfileDirectory);
            var workCoord = new WorkCoordinator(wsStore);
            var connectorSecretBridge = CreateIsolatedConnectorSecretBridge(_secretStore);
            var connectorRuntime = new ConnectorRuntimeManager(
                store: wsStore,
                secretStore: connectorSecretBridge,
                coordinator: workCoord,
                httpClient: _httpClient);

            var chatOnlyCoord = new ChatArtifactCoordinator(
                workspaceStore: wsStore,
                chatStore: chatStore,
                worker: _documentWorker,
                httpClient: _httpClient,
                readApiKey: ResolveHostApiKey,
                connectorRuntime: null);

            var chatCoord = new ChatArtifactCoordinator(
                workspaceStore: wsStore,
                chatStore: chatStore,
                worker: _documentWorker,
                httpClient: _httpClient,
                readApiKey: ResolveHostApiKey,
                connectorRuntime: connectorRuntime);

            var workRunner = new WorkAgentRunner(
                store: wsStore,
                chatStore: chatStore,
                coordinator: workCoord,
                providerFactory: _customWorkProviderFactory,
                httpClient: _httpClient,
                readApiKey: ResolveHostApiKey,
                documentWorker: _documentWorker,
                connectorRuntime: connectorRuntime);

            _remoteChatStore = chatStore;
            _remoteWorkspaceStore = wsStore;
            _remoteWorkCoordinator = workCoord;
            _remoteConnectorRuntime = connectorRuntime;
            _remoteChatOnlyCoordinator = chatOnlyCoord;
            _remoteChatCoordinator = chatCoord;
            _remoteWorkRunner = workRunner;
            _sessionStoresInitialized = true;
        }
    }

    private static IConnectorSecretStore CreateIsolatedConnectorSecretBridge(IConnectorSecretStore? hostSecretStore)
    {
        var remoteOverlay = new InMemoryConnectorSecretStore();
        return new DelegateConnectorSecretStore(
            readSecret: keyId => remoteOverlay.ReadSecret(keyId) ?? hostSecretStore?.ReadSecret(keyId),
            saveSecret: (keyId, encoded) => remoteOverlay.SaveSecret(keyId, encoded),
            removeSecret: keyId => remoteOverlay.RemoveSecret(keyId),
            hasSecret: keyId => remoteOverlay.HasSecret(keyId) || (hostSecretStore?.HasSecret(keyId) ?? false));
    }

    private string? ResolveHostApiKey(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
            return null;

        return _readHostApiKey(connectionId.Trim());
    }

    private List<ChatConnection> SyncAndCollectHostConnections()
    {
        var chatStore = _remoteChatStore!;
        var list = new List<ChatConnection> { LocalDemoConnection };
        var seen = new HashSet<string>(StringComparer.Ordinal) { LocalDemoConnection.Id };

        IReadOnlyList<ChatConnection> hostConnections = [];
        if (_getHostConnections is not null)
        {
            try
            {
                hostConnections = _getHostConnections() ?? [];
            }
            catch
            {
                hostConnections = [];
            }
        }
        else
        {
            hostConnections = chatStore.ListConnections();
        }

        foreach (var conn in hostConnections)
        {
            if (string.IsNullOrWhiteSpace(conn.Id) ||
                string.Equals(conn.Id, LocalDemoConnection.Id, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(conn.Provider, "local", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!seen.Add(conn.Id))
                continue;

            var existingRemote = chatStore.GetConnection(conn.Id);
            string effectiveModel = existingRemote is { Model.Length: > 0 } ? existingRemote.Model : conn.Model;
            ThinkingEffort effectiveEffort = existingRemote is not null
                ? ProviderModelCatalog.NormalizeThinkingEffort(conn.Provider, effectiveModel, existingRemote.ThinkingEffort)
                : conn.ThinkingEffort;

            var effectiveConn = conn with
            {
                Model = effectiveModel,
                ThinkingEffort = effectiveEffort
            };

            if (effectiveConn.Provider is "openai" or "anthropic" or "gemini" or "deepseek" or "grok" or "compatible" or "codex" or "claude-code")
            {
                try
                {
                    _ = chatStore.SaveConnection(effectiveConn);
                }
                catch
                {
                    try
                    {
                        chatStore.DeleteConnection(effectiveConn.Id);
                        _ = chatStore.SaveConnection(effectiveConn);
                    }
                    catch
                    {
                    }
                }
            }

            list.Add(effectiveConn);
        }

        return list;
    }

    private bool IsConnectionReadyForRemoteExecution(ChatConnection conn)
    {
        if (string.Equals(conn.Provider, "local", StringComparison.OrdinalIgnoreCase))
            return true;

        if (conn.AccessKind == ConnectionAccessKind.ExternalHandoff ||
            conn.LifecycleState != SessionLifecycleState.Active)
        {
            return false;
        }

        if (_customChatProviderFactory is not null || _customWorkProviderFactory is not null)
            return true;

        if (string.Equals(conn.Provider, "codex", StringComparison.OrdinalIgnoreCase))
            return true;

        if (string.Equals(conn.Provider, "compatible", StringComparison.OrdinalIgnoreCase) &&
            conn.BillingKind == BillingProfileKind.LocalEndpoint)
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(ResolveHostApiKey(conn.Id));
    }

    private ChatConnection ResolveRemoteConnection(string? connectionId, string? modelOverride, string? thinkingEffortOverride)
    {
        var available = SyncAndCollectHostConnections();
        string targetId = string.IsNullOrWhiteSpace(connectionId) ? LocalDemoConnection.Id : connectionId.Trim();

        var found = available.FirstOrDefault(c => string.Equals(c.Id, targetId, StringComparison.Ordinal))
            ?? throw new WorkspaceNotFoundException("connection_not_found", $"Connection '{targetId}' was not found.");

        if (found.AccessKind == ConnectionAccessKind.ExternalHandoff ||
            found.LifecycleState != SessionLifecycleState.Active)
        {
            throw new WorkspaceValidationException(
                "connection_not_ready",
                $"Connection '{found.DisplayName}' is not active for remote execution.");
        }

        var resolved = found;
        if (!string.IsNullOrWhiteSpace(modelOverride))
        {
            resolved = resolved with { Model = modelOverride.Trim() };
        }

        if (!string.IsNullOrWhiteSpace(thinkingEffortOverride) &&
            ThinkingEffortFormatters.TryParseWireValue(thinkingEffortOverride, out var effort))
        {
            resolved = resolved with { ThinkingEffort = effort };
        }

        return resolved;
    }

    private List<WorkspaceProject> SyncAndCollectSharedProjects()
    {
        var wsStore = _remoteWorkspaceStore!;
        var settings = _controlStore.GetSettings();

        IReadOnlyList<WorkspaceProject> sourceProjects;
        if (_getHostProjects is not null)
        {
            try
            {
                sourceProjects = _getHostProjects() ?? [];
            }
            catch
            {
                sourceProjects = [];
            }
        }
        else
        {
            sourceProjects = wsStore.ListProjects();
        }

        HashSet<string>? explicitSet = settings.AutoShareProjects
            ? null
            : new HashSet<string>(settings.SharedProjectIds, StringComparer.Ordinal);

        var shared = new List<WorkspaceProject>();
        foreach (var hp in sourceProjects)
        {
            if (explicitSet is not null && !explicitSet.Contains(hp.Id))
                continue;

            WorkspaceProject syncedProj;
            var existing = wsStore.GetProject(hp.Id);
            if (existing is null)
            {
                try
                {
                    syncedProj = wsStore.CreateProject(hp.Name, hp.RootPath, hp.Instructions, id: hp.Id);
                }
                catch
                {
                    syncedProj = wsStore.CreateProject(hp.Name, rootPath: null, instructions: hp.Instructions, id: hp.Id);
                }
            }
            else if (!string.Equals(existing.Name, hp.Name, StringComparison.Ordinal) ||
                     !string.Equals(existing.RootPath, hp.RootPath, StringComparison.Ordinal) ||
                     !string.Equals(existing.Instructions, hp.Instructions, StringComparison.Ordinal))
            {
                try
                {
                    syncedProj = wsStore.UpdateProject(
                        hp.Id,
                        name: hp.Name,
                        rootPath: hp.RootPath,
                        instructions: hp.Instructions,
                        clearRootPath: string.IsNullOrWhiteSpace(hp.RootPath));
                }
                catch
                {
                    syncedProj = existing;
                }
            }
            else
            {
                syncedProj = existing;
            }

            shared.Add(syncedProj);
        }

        SyncSharedConnectors(wsStore, shared);
        return shared;
    }

    private void SyncSharedConnectors(WorkspaceStore wsStore, IReadOnlyList<WorkspaceProject> sharedProjects)
    {
        if (sharedProjects.Count == 0)
            return;

        if (_getHostMcpServers is not null)
        {
            try
            {
                var servers = _getHostMcpServers() ?? [];
                foreach (var srv in servers)
                {
                    try
                    {
                        _ = wsStore.SaveMcpServer(
                            id: srv.Id,
                            displayName: srv.DisplayName,
                            transportKind: srv.TransportKind,
                            command: srv.Command,
                            arguments: srv.Arguments,
                            workingDirectory: srv.WorkingDirectory,
                            endpointUrl: srv.EndpointUrl,
                            requestedProtocolVersion: srv.RequestedProtocolVersion);
                        _ = wsStore.UpdateMcpServerConnectionState(
                            serverId: srv.Id,
                            status: srv.Status,
                            negotiatedProtocolVersion: srv.NegotiatedProtocolVersion,
                            serverName: srv.ServerName,
                            serverVersion: srv.ServerVersion,
                            capabilitiesJson: srv.CapabilitiesJson);
                    }
                    catch
                    {
                    }
                }

                if (_getHostProjectMcpBindings is not null)
                {
                    foreach (var proj in sharedProjects)
                    {
                        foreach (var binding in _getHostProjectMcpBindings(proj.Id) ?? [])
                        {
                            try
                            {
                                _ = wsStore.SetProjectMcpBinding(proj.Id, binding.ServerId, binding.IsEnabled);
                            }
                            catch
                            {
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        if (_getHostPlugins is not null)
        {
            try
            {
                var plugins = _getHostPlugins() ?? [];
                foreach (var pl in plugins)
                {
                    try
                    {
                        _ = wsStore.SavePluginRegistration(
                            id: pl.Id,
                            manifestPath: pl.ManifestPath,
                            schemaVersion: pl.SchemaVersion,
                            displayName: pl.DisplayName,
                            version: pl.Version,
                            description: pl.Description,
                            publisherName: pl.PublisherName,
                            publisherDomain: pl.PublisherDomain,
                            publisherVerified: pl.PublisherVerified,
                            publisherContact: pl.PublisherContact,
                            entryKind: pl.EntryKind,
                            entryTarget: pl.EntryTarget,
                            requestedCapabilities: pl.RequestedCapabilities,
                            manifestJson: pl.ManifestJson,
                            manifestSha256: pl.ManifestSha256);
                        _ = wsStore.UpdatePluginRuntimeState(pl.Id, pl.Status);
                    }
                    catch
                    {
                    }
                }

                if (_getHostProjectPluginBindings is not null)
                {
                    foreach (var proj in sharedProjects)
                    {
                        foreach (var binding in _getHostProjectPluginBindings(proj.Id) ?? [])
                        {
                            try
                            {
                                _ = wsStore.SetProjectPluginBinding(
                                    proj.Id,
                                    binding.PluginId,
                                    binding.IsEnabled,
                                    binding.ApprovedCapabilities);
                            }
                            catch
                            {
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }
    }

    private WorkspaceProject RequireSharedProject(string projectId)
    {
        string trimmed = projectId.Trim();
        var shared = SyncAndCollectSharedProjects();
        var matched = shared.FirstOrDefault(p => string.Equals(p.Id, trimmed, StringComparison.Ordinal));
        if (matched is null)
        {
            throw new WorkspaceValidationException(
                "project_not_shared",
                $"Project '{trimmed}' is not shared with Remote Control.");
        }

        return matched;
    }

    private RemoteThreadSummaryDto BuildThreadSummary(string threadId, ChatThread chatThread)
    {
        var wsStore = _remoteWorkspaceStore!;
        var chatStore = _remoteChatStore!;

        var binding = wsStore.GetThreadBinding(threadId);
        string? projectId = binding?.ProjectId;
        string? projectName = !string.IsNullOrWhiteSpace(projectId)
            ? wsStore.GetProject(projectId!)?.Name
            : null;

        WorkTask? latestTask = FindLatestTaskForThread(threadId, projectId);
        if (projectId is null && latestTask is not null && !WorkspaceStore.IsGeneralWorkProject(latestTask.ProjectId))
        {
            projectId = latestTask.ProjectId;
            projectName = wsStore.GetProject(projectId)?.Name;
        }
        else if (WorkspaceStore.IsGeneralWorkProject(projectId))
        {
            projectId = null;
            projectName = null;
        }

        string mode = "chat";
        try
        {
            var modeState = wsStore.GetThreadModeState(threadId, chatStore, requireKnownThread: false);
            if (modeState.ActiveMode == WorkSurfaceMode.Work || latestTask is not null)
                mode = "work";
        }
        catch
        {
            if (latestTask is not null)
                mode = "work";
        }

        var turns = chatStore.GetTurns(threadId);
        var lastTurn = turns.LastOrDefault();
        string? connectionId = lastTurn?.ConnectionId;
        string? model = lastTurn?.Model;

        int pendingApprovals = latestTask?.Approvals.Count(static a => a.Status == WorkApprovalStatus.Pending) ?? 0;
        bool hasActiveWorkStream = _activeWorkStreams.Values.Any(w => string.Equals(w.ThreadId, threadId, StringComparison.Ordinal));

        string liveStatus;
        if (_activeChatStreams.ContainsKey(threadId))
        {
            liveStatus = "streaming";
        }
        else if (pendingApprovals > 0 || latestTask?.Status == WorkTaskStatus.AwaitingApproval)
        {
            liveStatus = "waiting_approval";
        }
        else if (hasActiveWorkStream || latestTask?.Status == WorkTaskStatus.Running)
        {
            liveStatus = "running";
        }
        else if (latestTask is not null)
        {
            liveStatus = WorkFormatters.FormatTaskStatus(latestTask.Status);
        }
        else if (lastTurn is not null)
        {
            liveStatus = lastTurn.Status switch
            {
                "streaming" => "streaming",
                "complete" => "completed",
                var other => other
            };
        }
        else
        {
            liveStatus = "idle";
        }

        long updatedUtcMs = binding?.UpdatedUtc ?? 0;
        if (latestTask is not null && latestTask.UpdatedUtc > updatedUtcMs)
            updatedUtcMs = latestTask.UpdatedUtc;
        if (_threadUpdatedTimestamps.TryGetValue(threadId, out long memTs) && memTs > updatedUtcMs)
            updatedUtcMs = memTs;
        if (updatedUtcMs <= 0)
            updatedUtcMs = NowUtcMs();

        return new RemoteThreadSummaryDto(
            Id: threadId,
            Title: chatThread.Title,
            Mode: mode,
            ProjectId: projectId,
            ProjectName: projectName,
            ConnectionId: connectionId,
            Model: model,
            LiveStatus: liveStatus,
            LatestTaskId: latestTask?.Id,
            PendingApprovalCount: pendingApprovals,
            UpdatedUtcMs: updatedUtcMs);
    }

    private WorkTask? FindLatestTaskForThread(string threadId, string? boundProjectId)
    {
        var wsStore = _remoteWorkspaceStore!;
        if (!string.IsNullOrWhiteSpace(boundProjectId) && wsStore.GetProject(boundProjectId!) is not null)
        {
            var boundTask = wsStore.ListWorkTasks(boundProjectId!, threadId).FirstOrDefault();
            if (boundTask is not null)
                return boundTask;
        }

        WorkTask? latest = null;
        var projectsToScan = new List<WorkspaceProject>(wsStore.ListProjects());
        if (wsStore.GetProject(WorkspaceStore.GeneralWorkProjectId) is { } generalProj)
            projectsToScan.Add(generalProj);

        foreach (var proj in projectsToScan)
        {
            var candidate = wsStore.ListWorkTasks(proj.Id, threadId).FirstOrDefault();
            if (candidate is not null && (latest is null || candidate.UpdatedUtc > latest.UpdatedUtc))
            {
                latest = candidate;
            }
        }

        return latest;
    }

    private void DeleteTasksForThread(string threadId)
    {
        var wsStore = _remoteWorkspaceStore!;
        var projectsToScan = new List<WorkspaceProject>(wsStore.ListProjects());
        if (wsStore.GetProject(WorkspaceStore.GeneralWorkProjectId) is { } generalProj)
            projectsToScan.Add(generalProj);

        foreach (var proj in projectsToScan)
        {
            foreach (var task in wsStore.ListWorkTasks(proj.Id, threadId))
            {
                if (task.Status is not (WorkTaskStatus.Completed or WorkTaskStatus.Cancelled))
                {
                    try { _ = _remoteWorkCoordinator!.CancelTaskAsync(task.Id).GetAwaiter().GetResult(); } catch { }
                }
            }
        }
    }

    private void PublishLiveEvent(string eventName, string? threadId, string? taskId, object payload)
    {
        var handler = LiveEventPublished;
        if (handler is null)
            return;

        var ev = new RemoteLiveEvent(eventName, threadId, taskId, payload, NowUtcMs());
        try
        {
            handler(ev);
        }
        catch
        {
        }
    }

    private static RemoteSseEvent SerializeSse(string eventName, object payload) =>
        new(eventName, JsonSerializer.Serialize(payload, SseJsonOptions));

    private static object MapActivityDto(WorkActivityItemRecord act) => new
    {
        id = act.Id,
        kind = WorkAgentFormatters.FormatActivityKind(act.Kind),
        title = act.Title,
        summary = act.Summary,
        bodyText = act.BodyText,
        status = act.Status,
        targetPath = act.TargetPath,
        linesAdded = act.LinesAdded,
        linesRemoved = act.LinesRemoved,
        approvalId = act.ApprovalId,
        commandRunId = act.CommandRunId,
        stagedChangeId = act.StagedChangeId
    };

    internal static object MapApprovalDto(WorkApprovalRecord app, bool requiresHostApproval) => new
    {
        id = app.Id,
        approvalId = app.Id,
        projectId = app.ProjectId,
        taskId = app.TaskId,
        stepId = app.StepId,
        kind = WorkAgentRunner.FormatCliApprovalKind(app),
        command = app.Command,
        workingDirectory = app.WorkingDirectory,
        grantRoot = app.GrantRoot,
        reason = app.Reason,
        status = app.Status == WorkApprovalStatus.Pending ? "pending" : "resolved",
        requiresHostApproval,
        createdUtcMs = app.CreatedUtc
    };

    private IReadOnlyDictionary<string, ConnectionModelCatalogRecord> TryReadHostModelCatalogs()
    {
        if (_getHostModelCatalogs is null)
            return new Dictionary<string, ConnectionModelCatalogRecord>(StringComparer.Ordinal);

        try
        {
            return _getHostModelCatalogs() ?? new Dictionary<string, ConnectionModelCatalogRecord>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, ConnectionModelCatalogRecord>(StringComparer.Ordinal);
        }
    }

    private RemoteConnectionSummaryDto BuildConnectionSummaryDto(
        ChatConnection conn,
        IReadOnlyDictionary<string, ConnectionModelCatalogRecord> hostCatalogs,
        IReadOnlyDictionary<string, ConnectionModelCatalogRecord> remoteCatalogs)
    {
        if (string.Equals(conn.Provider, "local", StringComparison.OrdinalIgnoreCase))
        {
            string[] localModels = ["Scripted", "offline-demo"];
            var emptyMap = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
            {
                ["Scripted"] = [],
                ["offline-demo"] = []
            };
            return new RemoteConnectionSummaryDto(
                Id: conn.Id,
                DisplayName: conn.DisplayName,
                Provider: conn.Provider,
                Model: string.IsNullOrWhiteSpace(conn.Model) ? "Scripted" : conn.Model,
                ThinkingEffort: "default",
                AccessKind: FormatAccessKindWire(conn.AccessKind),
                IsReady: true,
                AccountLabel: conn.DisplayName,
                DestinationLabel: null,
                AvailableModels: localModels,
                SupportedThinkingEfforts: [],
                ModelThinkingEfforts: emptyMap);
        }

        remoteCatalogs.TryGetValue(conn.Id, out var remoteCat);
        hostCatalogs.TryGetValue(conn.Id, out var hostCat);

        IReadOnlyList<string>? discovered = null;
        if (remoteCat is { Models.Count: > 0 } && hostCat is { Models.Count: > 0 })
        {
            discovered = remoteCat.Models.Concat(hostCat.Models).Distinct(StringComparer.Ordinal).ToArray();
        }
        else if (remoteCat is { Models.Count: > 0 })
        {
            discovered = remoteCat.Models;
        }
        else if (hostCat is { Models.Count: > 0 })
        {
            discovered = hostCat.Models;
        }

        var availableModels = ProviderModelCatalog.MergeAvailableModels(conn, discovered);
        var modelEfforts = new Dictionary<string, IReadOnlyList<string>>(availableModels.Count + 1, StringComparer.Ordinal);
        foreach (string modelId in availableModels)
        {
            modelEfforts[modelId] = ProviderModelCatalog.GetSupportedThinkingEfforts(conn.Provider, modelId)
                .Select(ThinkingEffortFormatters.FormatWireValue)
                .ToArray();
        }

        var currentSupported = ProviderModelCatalog.GetSupportedThinkingEfforts(conn.Provider, conn.Model)
            .Select(ThinkingEffortFormatters.FormatWireValue)
            .ToArray();
        var normalizedEffort = ProviderModelCatalog.NormalizeThinkingEffort(conn.Provider, conn.Model, conn.ThinkingEffort);

        string providerLabel = conn.Provider switch
        {
            "openai" => "OpenAI API",
            "anthropic" => "Anthropic API",
            "gemini" => "Gemini API",
            "deepseek" => "DeepSeek API",
            "grok" => "xAI Grok API",
            "compatible" => "Compatible endpoint",
            "codex" => "OpenAI Codex",
            "claude-code" => "Claude Code",
            _ => "Local demo"
        };
        string baseAccount = string.Equals(conn.DisplayName, providerLabel, StringComparison.Ordinal)
            ? conn.DisplayName
            : $"{conn.DisplayName} · {providerLabel}";
        string accountLabel = $"{baseAccount} · {ExternalClientManager.GetRouteBadge(conn.AccessKind)}";
        string destinationLabel = DestinationSwitchInspector.FormatDataDestinationLabel(conn);

        return new RemoteConnectionSummaryDto(
            Id: conn.Id,
            DisplayName: conn.DisplayName,
            Provider: conn.Provider,
            Model: conn.Model,
            ThinkingEffort: ThinkingEffortFormatters.FormatWireValue(normalizedEffort),
            AccessKind: FormatAccessKindWire(conn.AccessKind),
            IsReady: IsConnectionReadyForRemoteExecution(conn),
            AccountLabel: accountLabel,
            DestinationLabel: destinationLabel,
            AvailableModels: availableModels,
            SupportedThinkingEfforts: currentSupported,
            ModelThinkingEfforts: modelEfforts);
    }

    private static string FormatAccessKindWire(ConnectionAccessKind kind) => kind switch
    {
        ConnectionAccessKind.NativeChat => "native_chat",
        ConnectionAccessKind.SubscriptionSession => "subscription_session",
        ConnectionAccessKind.ExternalHandoff => "external_handoff",
        _ => "native_chat"
    };

    private static string MapExceptionCode(Exception ex) => ex switch
    {
        WorkspaceException wex => wex.ErrorCode,
        ProviderServiceException pex => pex.Kind.ToString().ToLowerInvariant(),
        _ => "internal_error"
    };

    private static long NowUtcMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private sealed class ActiveWorkStreamRegistration(
        string threadId,
        string projectId,
        CancellationTokenSource cts,
        ChannelWriter<RemoteSseEvent> channelWriter)
    {
        public string ThreadId { get; } = threadId;
        public string ProjectId { get; } = projectId;
        public volatile string? TaskId;
        public CancellationTokenSource Cts { get; } = cts;
        public ChannelWriter<RemoteSseEvent> ChannelWriter { get; } = channelWriter;
    }
}

public sealed record PreparedRemoteChatExecution(
    string ThreadId,
    string Prompt,
    ChatConnection Connection,
    string? ProjectId,
    string? TargetArtifactId,
    RemoteCapabilityCeiling CapabilityCeiling);

public sealed record PreparedRemoteWorkExecution(
    string ThreadId,
    string ProjectId,
    string? TaskId,
    string? Prompt,
    ChatConnection Connection,
    WorkExecutionPolicy Policy,
    bool ApprovePlan,
    bool Resume,
    bool WaitForLiveApproval,
    Func<string, bool>? ToolFilter,
    RemoteApprovalPolicy ApprovalPolicy);
