using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kittex.Core;

public enum ConnectorDynamicToolKind
{
    McpTool,
    PluginTool,
    McpReadResource,
    ConnectorReadFile,
    ConnectorWriteFile
}

public sealed record ConnectorDynamicToolBinding(
    string SanitizedToolName,
    ConnectorDynamicToolKind Kind,
    string? ProviderId = null,
    string? ProviderLabel = null,
    string? RawToolName = null);

public sealed record ConnectorToolExecutionResult(
    string Status,
    bool IsError,
    bool PausedForApproval,
    string TaskId,
    WorkStep Step,
    McpToolCallResult? ToolResult = null,
    WorkApprovalRecord? PendingApproval = null,
    string? GrantId = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public sealed record ConnectorDynamicToolDispatchOutcome(
    string OutputJson,
    bool IsError,
    bool PausedForApproval,
    string? PauseMessage = null,
    WorkApprovalRecord? PendingApproval = null,
    ExternalCitationRecord? Citation = null,
    ConnectorWritebackResult? Writeback = null);

public sealed partial class ConnectorRuntimeManager : IAsyncDisposable, IDisposable
{
    [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidDynamicToolNameRegex();

    private readonly WorkspaceStore _store;
    private readonly IConnectorSecretStore _secretStore;
    private readonly WorkCoordinator? _coordinator;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly McpServerManager _mcpServers;
    private readonly PluginHostManager _plugins;
    private readonly PilotCloudFileConnectorClient _cloudConnector;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, InFlightConnectorOperation>> _inFlightByTask =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _cancelledTaskTimestamps = new(StringComparer.Ordinal);
    private readonly IDisposable? _coordinatorCancelRegistration;
    private int _disposed;

    public ConnectorRuntimeManager(
        WorkspaceStore store,
        IConnectorSecretStore? secretStore = null,
        WorkCoordinator? coordinator = null,
        HttpClient? httpClient = null,
        string? pluginHostExecutableOverride = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _secretStore = secretStore ?? new InMemoryConnectorSecretStore();
        _coordinator = coordinator;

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

        _mcpServers = new McpServerManager(_store, _secretStore, _httpClient);
        _plugins = new PluginHostManager(_store, pluginHostExecutableOverride);
        _cloudConnector = new PilotCloudFileConnectorClient(_store, _secretStore, _httpClient);
        _coordinatorCancelRegistration = _coordinator?.RegisterTaskCancellationHandler(
            (tid, ct) => CancelTaskOperationsAsync(tid, ct));
    }

    public WorkspaceStore Store => _store;

    public IConnectorSecretStore SecretStore => _secretStore;

    public WorkCoordinator? Coordinator => _coordinator;

    public McpServerManager McpServers => _mcpServers;

    public PluginHostManager Plugins => _plugins;

    public PilotCloudFileConnectorClient CloudConnector => _cloudConnector;

    // ==================== 1. MCP Server Lifecycle & Resilience ====================

    public McpServerRecord SaveMcpServer(
        string? id,
        string displayName,
        McpTransportKind transportKind,
        string? command = null,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        string? endpointUrl = null,
        string? bearerToken = null,
        string? requestedProtocolVersion = null,
        string? projectId = null,
        bool? enableInProject = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var saved = _mcpServers.SaveServer(
            id: id,
            displayName: displayName,
            transportKind: transportKind,
            command: command,
            arguments: arguments,
            workingDirectory: workingDirectory,
            endpointUrl: endpointUrl,
            bearerToken: bearerToken,
            requestedProtocolVersion: requestedProtocolVersion);

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            _store.SetProjectMcpBinding(projectId, saved.Id, isEnabled: enableInProject ?? true);
        }

        return saved;
    }

    public Task<McpServerRecord> ConnectMcpServerAsync(
        string serverId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _mcpServers.ConnectServerAsync(serverId, cancellationToken);
    }

    public Task<McpServerRecord> DisconnectMcpServerAsync(
        string serverId,
        bool markRevoked = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _mcpServers.DisconnectServerAsync(serverId, markRevoked, cancellationToken);
    }

    public async Task<McpServerRecord> CrashMcpServerAsync(
        string serverId,
        int exitCode = 137,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var server = _store.RequireMcpServer(serverId);

        if (server.Status == McpServerStatus.Connected && !_mcpServers.HasSessionEntry(server.Id) &&
            server.TransportKind == McpTransportKind.Stdio)
        {
            try
            {
                await _mcpServers.ConnectServerAsync(server.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (WorkspaceException)
            {
                return _store.RequireMcpServer(server.Id);
            }
        }

        var activeClient = _mcpServers.TryGetActiveClient(server.Id);
        if (activeClient is not null && server.TransportKind == McpTransportKind.Stdio)
        {
            try
            {
                var crashArgs = JsonSerializer.SerializeToElement(new { exitCode }, McpJsonOptions.Default);
                using var crashCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                crashCts.CancelAfter(TimeSpan.FromSeconds(3));
                _ = await _mcpServers.CallServerToolDirectAsync(server.Id, "crash_server", crashArgs, crashCts.Token).ConfigureAwait(false);
            }
            catch (WorkspaceException)
            {
                // Expected when stdio server exits mid-RPC with exitCode (137).
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            try
            {
                await activeClient.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        return _store.UpdateMcpServerConnectionState(
            serverId: server.Id,
            status: McpServerStatus.Faulted,
            clearLastPid: true,
            lastErrorCode: "mcp_transport_error",
            lastErrorMessage: $"MCP server '{server.DisplayName}' terminated unexpectedly (exitCode={exitCode}).");
    }

    private async Task<McpServerRecord> EnsureMcpServerLiveOrThrowAsync(
        string serverId,
        CancellationToken cancellationToken)
    {
        var server = _store.RequireMcpServer(serverId);
        if (server.Status is McpServerStatus.Disconnected or McpServerStatus.Revoked)
        {
            throw new WorkspaceValidationException(
                "mcp_server_disconnected",
                $"MCP server '{server.DisplayName}' is disconnected.");
        }

        if (server.Status == McpServerStatus.AuthRequired)
        {
            throw new WorkspaceValidationException(
                server.LastErrorCode ?? "mcp_auth_failed",
                server.LastErrorMessage ?? $"MCP server '{server.DisplayName}' requires authentication.");
        }

        if (server.Status == McpServerStatus.Faulted)
        {
            throw new WorkspaceValidationException(
                server.LastErrorCode ?? "mcp_transport_error",
                server.LastErrorMessage ?? $"MCP server '{server.DisplayName}' is faulted and must be reconnected.");
        }

        if (!_mcpServers.HasSessionEntry(server.Id))
        {
            // Re-hydrate live transport when SQLite state is 'connected' across separate CLI invocations/restarts.
            server = await _mcpServers.ConnectServerAsync(server.Id, cancellationToken).ConfigureAwait(false);
        }
        else if (!_mcpServers.HasActiveSession(server.Id))
        {
            // Mid-session stdio crash: delegate to McpServerManager (RequireLiveClientOrThrow -> Faulted + mcp_transport_error).
            _ = await _mcpServers.DiscoverServerCatalogAsync(server.Id, forceRefresh: true, cancellationToken).ConfigureAwait(false);
        }

        return server;
    }

    // ==================== 2. Plugin Manifest & Isolated Host Lifecycle ====================

    public PluginManifestDocument InspectPluginManifestFile(string manifestPath) =>
        _plugins.InspectManifestFile(manifestPath);

    public PluginManifestDocument InspectPluginManifestJson(string manifestJson, string? manifestPath = null) =>
        _plugins.InspectManifestJson(manifestJson, manifestPath);

    public (PluginRegistrationRecord Registration, PluginManifestDocument Manifest) RegisterPluginFromFile(string manifestPath) =>
        _plugins.RegisterPluginFromFile(manifestPath);

    public (PluginRegistrationRecord Registration, PluginManifestDocument Manifest) RegisterPluginFromJson(
        string manifestJson,
        string? manifestPath = null) =>
        _plugins.RegisterPluginFromJson(manifestJson, manifestPath);

    public Task<PluginRuntimeStatusSnapshot> EnablePluginInProjectAsync(
        string projectId,
        string pluginId,
        IReadOnlyList<string>? approvedCapabilities = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _plugins.EnablePluginInProjectAsync(projectId, pluginId, approvedCapabilities, cancellationToken);
    }

    public Task<PluginRuntimeStatusSnapshot> DisablePluginAsync(
        string pluginId,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _plugins.DisablePluginAsync(pluginId, projectId, cancellationToken);
    }

    public async Task<PluginRuntimeStatusSnapshot> CrashPluginHostAsync(
        string pluginId,
        string faultKind = "crash_exit",
        int exitCode = 137,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var reg = _store.RequirePluginRegistration(pluginId);

        if (reg.Status == PluginStatus.Enabled && !_plugins.IsHostRunning(reg.Id))
        {
            var enabledProject = _store.ListProjects()
                .FirstOrDefault(p => _store.IsPluginEnabledForProject(p.Id, reg.Id));
            if (enabledProject is not null)
            {
                var binding = _store.GetProjectPluginBinding(enabledProject.Id, reg.Id);
                await _plugins.EnablePluginInProjectAsync(
                    enabledProject.Id,
                    reg.Id,
                    binding?.ApprovedCapabilities,
                    cancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            await _plugins.CrashPluginHostAsync(reg.Id, faultKind, exitCode, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkspaceException ex) when (ex.ErrorCode == "plugin_host_crashed")
        {
            // Expected when isolated worker exits abruptly with exitCode.
        }

        return _plugins.GetPluginStatus(reg.Id);
    }

    private async Task EnsurePluginRunningIfEnabledAsync(
        string projectId,
        string pluginId,
        CancellationToken cancellationToken)
    {
        var project = _store.RequireProject(projectId);
        var reg = _store.RequirePluginRegistration(pluginId);
        if (!_store.IsPluginEnabledForProject(project.Id, reg.Id))
        {
            throw new WorkspaceValidationException(
                "plugin_not_enabled_for_project",
                $"Plugin '{reg.DisplayName}' is not enabled for project '{project.Name}'.");
        }

        if (reg.Status == PluginStatus.Faulted)
        {
            throw new WorkspaceValidationException(
                "plugin_host_crashed",
                reg.LastErrorMessage ?? $"Isolated plugin host for '{reg.DisplayName}' crashed and must be re-enabled.");
        }

        if (reg.Status == PluginStatus.Disabled)
        {
            throw new WorkspaceValidationException(
                "plugin_not_running",
                $"Isolated plugin host for '{reg.DisplayName}' is disabled.");
        }

        if (!_plugins.IsHostRunning(reg.Id))
        {
            var binding = _store.GetProjectPluginBinding(project.Id, reg.Id);
            await _plugins.EnablePluginInProjectAsync(
                project.Id,
                reg.Id,
                binding?.ApprovedCapabilities,
                cancellationToken).ConfigureAwait(false);
        }
    }

    // ==================== 3. Project-Scoped Discovery, Resource Citation & Prompts ====================

    public IReadOnlyList<CloudConnectorRecord> ListEnabledConnectorsForProject(string projectId) =>
        _store.ListEnabledConnectorsForProject(projectId);

    public async Task<ProjectMcpCatalog> DiscoverProjectCatalogAsync(
        string projectId,
        string? serverIdFilter = null,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var project = _store.RequireProject(projectId);

        var enabledServers = _store.ListEnabledMcpServersForProject(project.Id);
        var enabledPlugins = _store.ListEnabledPluginsForProject(project.Id);

        if (!string.IsNullOrWhiteSpace(serverIdFilter))
        {
            var targetServer = _store.RequireMcpServer(serverIdFilter);
            if (!_store.IsMcpServerEnabledForProject(project.Id, targetServer.Id))
            {
                throw new WorkspaceValidationException(
                    "mcp_not_enabled_for_project",
                    $"MCP server '{targetServer.DisplayName}' is not enabled for project '{project.Name}'.");
            }

            await EnsureMcpServerLiveOrThrowAsync(targetServer.Id, cancellationToken).ConfigureAwait(false);
            var singleSnap = await _mcpServers.DiscoverServerCatalogAsync(targetServer.Id, forceRefresh, cancellationToken).ConfigureAwait(false);
            return BuildCatalogFromSingleServer(project.Id, targetServer, singleSnap);
        }

        var tools = new List<DiscoveredMcpTool>();
        var resources = new List<DiscoveredMcpResource>();
        var prompts = new List<DiscoveredMcpPrompt>();

        foreach (var server in enabledServers)
        {
            if (server.Status != McpServerStatus.Connected)
                continue;

            try
            {
                await EnsureMcpServerLiveOrThrowAsync(server.Id, cancellationToken).ConfigureAwait(false);
                var snap = await _mcpServers.DiscoverServerCatalogAsync(server.Id, forceRefresh, cancellationToken).ConfigureAwait(false);
                string sourceKind = server.TransportKind == McpTransportKind.Stdio ? "mcp_stdio" : "mcp_http";

                foreach (var t in snap.Tools)
                {
                    tools.Add(new DiscoveredMcpTool(
                        SourceKind: sourceKind,
                        ProviderId: server.Id,
                        ProviderLabel: server.DisplayName,
                        Name: t.Name,
                        Description: t.Description,
                        InputSchema: t.InputSchema,
                        NegotiatedProtocolVersion: snap.NegotiatedProtocolVersion));
                }

                foreach (var r in snap.Resources)
                {
                    resources.Add(new DiscoveredMcpResource(
                        SourceKind: sourceKind,
                        ProviderId: server.Id,
                        ProviderLabel: server.DisplayName,
                        Uri: r.Uri,
                        Name: r.Name,
                        Title: r.Title ?? r.Name,
                        Description: r.Description,
                        MediaType: r.MimeType ?? "text/plain",
                        Revision: r.Revision));
                }

                foreach (var p in snap.Prompts)
                {
                    prompts.Add(new DiscoveredMcpPrompt(
                        SourceKind: sourceKind,
                        ProviderId: server.Id,
                        ProviderLabel: server.DisplayName,
                        Name: p.Name,
                        Description: p.Description ?? "",
                        Arguments: p.Arguments
                            .Select(static a => new DiscoveredMcpPromptArgument(a.Name, a.Description, a.Required))
                            .ToArray()));
                }
            }
            catch (WorkspaceException)
            {
                // Faulted/disconnected server state is updated in SQLite; keep remaining enabled providers responsive.
            }
        }

        foreach (var plugin in enabledPlugins)
        {
            if (plugin.Status != PluginStatus.Enabled)
                continue;

            try
            {
                await EnsurePluginRunningIfEnabledAsync(project.Id, plugin.Id, cancellationToken).ConfigureAwait(false);
                var binding = _store.GetProjectPluginBinding(project.Id, plugin.Id);
                var approvedSet = new HashSet<string>(
                    binding?.ApprovedCapabilities ?? plugin.RequestedCapabilities,
                    StringComparer.OrdinalIgnoreCase);

                var pluginSnap = await _plugins.DiscoverPluginAsync(project.Id, plugin.Id, cancellationToken).ConfigureAwait(false);

                if (approvedSet.Contains(PluginCapabilities.Tools))
                {
                    foreach (var t in pluginSnap.Tools)
                    {
                        tools.Add(new DiscoveredMcpTool(
                            SourceKind: "plugin",
                            ProviderId: plugin.Id,
                            ProviderLabel: plugin.DisplayName,
                            Name: t.Name,
                            Description: t.Description,
                            InputSchema: t.InputSchema,
                            NegotiatedProtocolVersion: PluginManifestReader.CanonicalSchemaVersion));
                    }
                }

                if (approvedSet.Contains(PluginCapabilities.Resources))
                {
                    foreach (var r in pluginSnap.Resources)
                    {
                        resources.Add(new DiscoveredMcpResource(
                            SourceKind: "plugin",
                            ProviderId: plugin.Id,
                            ProviderLabel: plugin.DisplayName,
                            Uri: r.Uri,
                            Name: r.Name,
                            Title: r.Title ?? r.Name,
                            Description: r.Description,
                            MediaType: r.MimeType ?? "text/plain",
                            Revision: r.Revision));
                    }
                }

                if (approvedSet.Contains(PluginCapabilities.Prompts))
                {
                    foreach (var p in pluginSnap.Prompts)
                    {
                        prompts.Add(new DiscoveredMcpPrompt(
                            SourceKind: "plugin",
                            ProviderId: plugin.Id,
                            ProviderLabel: plugin.DisplayName,
                            Name: p.Name,
                            Description: p.Description ?? "",
                            Arguments: p.Arguments
                                .Select(static a => new DiscoveredMcpPromptArgument(a.Name, a.Description, a.Required))
                                .ToArray()));
                    }
                }
            }
            catch (WorkspaceException)
            {
                // Crashed plugin host state is updated in SQLite; keep remaining enabled providers responsive.
            }
        }

        var refreshedServers = _store.ListEnabledMcpServersForProject(project.Id);
        var refreshedPlugins = _store.ListEnabledPluginsForProject(project.Id);

        return new ProjectMcpCatalog(
            ProjectId: project.Id,
            Tools: tools,
            Resources: resources,
            Prompts: prompts,
            EnabledServers: refreshedServers,
            EnabledPlugins: refreshedPlugins);
    }

    private static ProjectMcpCatalog BuildCatalogFromSingleServer(
        string projectId,
        McpServerRecord server,
        McpServerCatalogSnapshot snap)
    {
        string sourceKind = server.TransportKind == McpTransportKind.Stdio ? "mcp_stdio" : "mcp_http";
        var tools = snap.Tools.Select(t => new DiscoveredMcpTool(
            SourceKind: sourceKind,
            ProviderId: server.Id,
            ProviderLabel: server.DisplayName,
            Name: t.Name,
            Description: t.Description,
            InputSchema: t.InputSchema,
            NegotiatedProtocolVersion: snap.NegotiatedProtocolVersion)).ToArray();

        var resources = snap.Resources.Select(r => new DiscoveredMcpResource(
            SourceKind: sourceKind,
            ProviderId: server.Id,
            ProviderLabel: server.DisplayName,
            Uri: r.Uri,
            Name: r.Name,
            Title: r.Title ?? r.Name,
            Description: r.Description,
            MediaType: r.MimeType ?? "text/plain",
            Revision: r.Revision)).ToArray();

        var prompts = snap.Prompts.Select(p => new DiscoveredMcpPrompt(
            SourceKind: sourceKind,
            ProviderId: server.Id,
            ProviderLabel: server.DisplayName,
            Name: p.Name,
            Description: p.Description ?? "",
            Arguments: p.Arguments
                .Select(static a => new DiscoveredMcpPromptArgument(a.Name, a.Description, a.Required))
                .ToArray())).ToArray();

        return new ProjectMcpCatalog(
            ProjectId: projectId,
            Tools: tools,
            Resources: resources,
            Prompts: prompts,
            EnabledServers: [server],
            EnabledPlugins: []);
    }

    public async Task<ExternalCitationRecord> ReadMcpResourceAndCiteAsync(
        string projectId,
        string serverId,
        string resourceUri,
        string? threadId = null,
        string? turnId = null,
        string? taskId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var project = _store.RequireProject(projectId);
        var server = _store.RequireMcpServer(serverId);
        if (!_store.IsMcpServerEnabledForProject(project.Id, server.Id))
        {
            throw new WorkspaceValidationException(
                "mcp_not_enabled_for_project",
                $"MCP server '{server.DisplayName}' is not enabled for project '{project.Name}'.");
        }

        await EnsureMcpServerLiveOrThrowAsync(server.Id, cancellationToken).ConfigureAwait(false);
        return await _mcpServers.ReadResourceAndCiteAsync(
            projectId: project.Id,
            serverId: server.Id,
            resourceUri: resourceUri,
            threadId: threadId,
            turnId: turnId,
            taskId: taskId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<ExternalCitationRecord> ReadPluginResourceAndCiteAsync(
        string projectId,
        string pluginId,
        string resourceUri,
        string? threadId = null,
        string? turnId = null,
        string? taskId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await EnsurePluginRunningIfEnabledAsync(projectId, pluginId, cancellationToken).ConfigureAwait(false);
        return await _plugins.ReadPluginResourceAndCiteAsync(
            projectId: projectId,
            pluginId: pluginId,
            resourceUri: resourceUri,
            threadId: threadId,
            turnId: turnId,
            taskId: taskId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<McpPromptGetResult> GetProjectPromptAsync(
        string projectId,
        string providerId,
        string promptName,
        IReadOnlyDictionary<string, string>? arguments = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var project = _store.RequireProject(projectId);
        if (string.IsNullOrWhiteSpace(providerId))
            throw new WorkspaceValidationException("invalid_argument", "MCP server ID or plugin ID is required.");

        string trimmedProvider = providerId.Trim();
        if (_store.GetMcpServer(trimmedProvider) is { } server)
        {
            if (!_store.IsMcpServerEnabledForProject(project.Id, server.Id))
            {
                throw new WorkspaceValidationException(
                    "mcp_not_enabled_for_project",
                    $"MCP server '{server.DisplayName}' is not enabled for project '{project.Name}'.");
            }

            await EnsureMcpServerLiveOrThrowAsync(server.Id, cancellationToken).ConfigureAwait(false);
            return await _mcpServers.GetServerPromptAsync(
                project.Id,
                server.Id,
                promptName,
                arguments,
                cancellationToken).ConfigureAwait(false);
        }

        if (_store.GetPluginRegistration(trimmedProvider) is { } plugin)
        {
            await EnsurePluginRunningIfEnabledAsync(project.Id, plugin.Id, cancellationToken).ConfigureAwait(false);
            return await _plugins.GetPluginPromptAsync(
                project.Id,
                plugin.Id,
                promptName,
                arguments,
                cancellationToken).ConfigureAwait(false);
        }

        throw new WorkspaceNotFoundException("mcp_server_not_found", $"MCP server or plugin '{trimmedProvider}' was not found.");
    }

    // ==================== 4. Pilot Cloud-File Connector Facade ====================

    public CloudConnectorRecord SaveCloudConnector(
        string? id,
        string displayName,
        string endpointBaseUrl,
        string? authorizationEndpoint = null,
        string? tokenEndpoint = null,
        string? revocationEndpoint = null,
        string? clientId = null,
        string? projectId = null,
        bool? enableInProject = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var saved = _store.SaveCloudConnector(
            id: id,
            displayName: displayName,
            endpointBaseUrl: endpointBaseUrl,
            authorizationEndpoint: authorizationEndpoint,
            tokenEndpoint: tokenEndpoint,
            revocationEndpoint: revocationEndpoint,
            clientId: clientId);

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            _store.SetProjectConnectorBinding(projectId, saved.Id, isEnabled: enableInProject ?? true);
        }

        return saved;
    }

    public PendingOAuthSession BeginConnectorConsentFlow(
        string connectorId,
        IReadOnlyList<string>? requestedScopes = null,
        string? redirectUri = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var connector = _store.RequireCloudConnector(connectorId);
        PurgePendingOAuthSecretsForConnector(connector.Id, cancelInMemorySession: true);
        var session = _cloudConnector.BeginConsentFlow(connector.Id, requestedScopes, redirectUri);
        SavePendingOAuthSessionToVault(session);
        return session;
    }

    public CloudConnectorRecord CancelConnectorConsentFlow(string sessionId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new WorkspaceNotFoundException("oauth_session_not_found", "OAuth session ID is required.");

        string trimmed = sessionId.Trim();
        var livePending = _cloudConnector.GetPendingConsentSession(trimmed);
        var stored = TakePendingOAuthSessionFromVault(trimmed);
        string? resolvedConnectorId = livePending?.ConnectorId ?? stored?.ConnectorId;
        if (!string.IsNullOrWhiteSpace(resolvedConnectorId))
        {
            RemovePendingOAuthConnectorPointer(resolvedConnectorId!);
        }

        if (livePending is not null)
        {
            return _cloudConnector.CancelConsentFlow(trimmed);
        }

        if (stored is null)
            throw new WorkspaceNotFoundException("oauth_session_not_found", $"Pending OAuth session '{trimmed}' was not found.");

        var current = _store.RequireCloudConnector(stored.ConnectorId);
        if (current.LifecycleState == CloudConnectorLifecycleState.ConsentPending)
        {
            var restored = stored.PreviousLifecycleState == CloudConnectorLifecycleState.ConsentPending
                ? CloudConnectorLifecycleState.Disconnected
                : stored.PreviousLifecycleState;
            return _store.UpdateCloudConnectorState(
                connectorId: current.Id,
                lifecycleState: restored,
                grantedScopes: stored.PreviousGrantedScopes);
        }

        return current;
    }

    public async Task<CloudConnectorRecord> CompleteConnectorConsentFlowAsync(
        string sessionId,
        string authorizationCode,
        string? returnedState,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new WorkspaceNotFoundException("oauth_session_not_found", "Pending OAuth consent session ID is required.");

        string trimmed = sessionId.Trim();
        if (_cloudConnector.GetPendingConsentSession(trimmed) is { } livePending)
        {
            RemovePendingOAuthSessionFromVault(trimmed);
            RemovePendingOAuthConnectorPointer(livePending.ConnectorId);
            return await _cloudConnector.CompleteConsentFlowAsync(trimmed, authorizationCode, returnedState, cancellationToken).ConfigureAwait(false);
        }

        // Cross-process single-shot CLI session continuation via encrypted secret vault:
        var stored = TakePendingOAuthSessionFromVault(trimmed)
            ?? throw new WorkspaceNotFoundException(
                "oauth_session_not_found",
                $"Pending OAuth consent session '{trimmed}' was not found or has already completed.");

        RemovePendingOAuthConnectorPointer(stored.ConnectorId);
        return await CompleteStoredOAuthConsentAsync(stored, authorizationCode, returnedState, cancellationToken).ConfigureAwait(false);
    }

    public CloudConnectorRecord EnsureConnectorScopes(string connectorId, IEnumerable<string> requiredScopes)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _cloudConnector.EnsureScopes(connectorId, requiredScopes);
    }

    public async Task<CloudConnectorRecord> DisconnectCloudConnectorAsync(
        string connectorId,
        bool markRevoked = true,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var connector = _store.RequireCloudConnector(connectorId);
        PurgePendingOAuthSecretsForConnector(connector.Id, cancelInMemorySession: false);
        return await _cloudConnector.DisconnectConnectorAsync(connector.Id, markRevoked, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> RemoveCloudConnectorAsync(
        string connectorId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(connectorId))
            return false;

        string trimmed = connectorId.Trim();
        PurgePendingOAuthSecretsForConnector(trimmed, cancelInMemorySession: true);
        if (_store.GetCloudConnector(trimmed) is not null)
        {
            await _cloudConnector.DisconnectConnectorAsync(trimmed, markRevoked: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            try { _secretStore.RemoveSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(trimmed)); } catch { }
        }

        return _store.DeleteCloudConnector(trimmed);
    }

    public bool RemoveCloudConnector(string connectorId) =>
        RemoveCloudConnectorAsync(connectorId).GetAwaiter().GetResult();

    public void PurgePendingOAuthSecretsForConnector(string connectorId, bool cancelInMemorySession = false)
    {
        if (string.IsNullOrWhiteSpace(connectorId))
            return;

        string trimmedId = connectorId.Trim();
        string pointerKey = GetPendingOAuthConnectorKey(trimmedId);
        string? oldSessionId = null;
        try { oldSessionId = _secretStore.ReadSecret(pointerKey); } catch { }
        if (!string.IsNullOrWhiteSpace(oldSessionId))
        {
            string trimmedSid = oldSessionId.Trim();
            RemovePendingOAuthSessionFromVault(trimmedSid);
            if (cancelInMemorySession && _cloudConnector.GetPendingConsentSession(trimmedSid) is not null)
            {
                try { _cloudConnector.CancelConsentFlow(trimmedSid); } catch { }
            }
        }

        RemovePendingOAuthConnectorPointer(trimmedId);
    }

    private sealed record VaultPendingOAuthEnvelope(
        string ConnectorId,
        string State,
        string CodeVerifier,
        string RedirectUri,
        string[] RequestedScopes,
        string PreviousState,
        string[] PreviousScopes,
        long BaseCredentialRevision = 0);

    private static string GetPendingOAuthVaultKey(string sessionId) => $"oauth-pending:{sessionId.Trim()}";

    private static string GetPendingOAuthConnectorKey(string connectorId) => $"oauth-pending-connector:{connectorId.Trim()}";

    private void SavePendingOAuthSessionToVault(PendingOAuthSession session)
    {
        var env = new VaultPendingOAuthEnvelope(
            ConnectorId: session.ConnectorId,
            State: session.State,
            CodeVerifier: session.CodeVerifier,
            RedirectUri: session.RedirectUri,
            RequestedScopes: session.RequestedScopes.ToArray(),
            PreviousState: ConnectorFormatters.FormatConnectorLifecycleState(session.PreviousLifecycleState),
            PreviousScopes: session.PreviousGrantedScopes.ToArray(),
            BaseCredentialRevision: session.BaseCredentialRevision);
        byte[] utf8 = JsonSerializer.SerializeToUtf8Bytes(env);
        try
        {
            string encoded = ConnectorSecretCodec.ToBase64Url(utf8);
            if (ConnectorSecretCodec.IsCredentialStoreSafeAscii(encoded))
            {
                _secretStore.SaveSecret(GetPendingOAuthVaultKey(session.SessionId), encoded);
                string trimmedSid = session.SessionId.Trim();
                if (ConnectorSecretCodec.IsCredentialStoreSafeAscii(trimmedSid))
                    _secretStore.SaveSecret(GetPendingOAuthConnectorKey(session.ConnectorId), trimmedSid);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
        }
    }

    private void RemovePendingOAuthSessionFromVault(string sessionId)
    {
        try { _secretStore.RemoveSecret(GetPendingOAuthVaultKey(sessionId)); } catch { }
    }

    private void RemovePendingOAuthConnectorPointer(string connectorId)
    {
        try { _secretStore.RemoveSecret(GetPendingOAuthConnectorKey(connectorId)); } catch { }
    }

    private PendingOAuthSession? TakePendingOAuthSessionFromVault(string sessionId)
    {
        string key = GetPendingOAuthVaultKey(sessionId);
        string? raw = _secretStore.ReadSecret(key);
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        _secretStore.RemoveSecret(key);
        if (!ConnectorSecretCodec.TryFromBase64Url(raw, out byte[] bytes))
            return null;

        try
        {
            var env = JsonSerializer.Deserialize<VaultPendingOAuthEnvelope>(bytes);
            if (env is null || string.IsNullOrWhiteSpace(env.ConnectorId) || string.IsNullOrWhiteSpace(env.CodeVerifier))
                return null;

            RemovePendingOAuthConnectorPointer(env.ConnectorId);

            return new PendingOAuthSession(
                SessionId: sessionId,
                ConnectorId: env.ConnectorId,
                RequestedScopes: env.RequestedScopes ?? [],
                State: env.State ?? "",
                CodeVerifier: env.CodeVerifier,
                CodeChallenge: "",
                RedirectUri: env.RedirectUri ?? "http://127.0.0.1/oauth/callback",
                AuthorizationUrl: "",
                CreatedUtcMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                PreviousLifecycleState: ConnectorFormatters.ParseConnectorLifecycleState(env.PreviousState ?? "disconnected"),
                PreviousGrantedScopes: env.PreviousScopes ?? [],
                BaseCredentialRevision: env.BaseCredentialRevision);
        }
        catch
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<CloudConnectorRecord> CompleteStoredOAuthConsentAsync(
        PendingOAuthSession session,
        string authorizationCode,
        string? returnedState,
        CancellationToken cancellationToken)
    {
        var connector = _store.RequireCloudConnector(session.ConnectorId);
        if (connector.LifecycleState == CloudConnectorLifecycleState.Revoked ||
            connector.CredentialRevision != session.BaseCredentialRevision)
        {
            throw new WorkspaceNotFoundException(
                "oauth_session_not_found",
                $"Pending OAuth consent session '{session.SessionId}' is no longer valid because the connector was disconnected or updated.");
        }

        byte[] expectedState = Encoding.ASCII.GetBytes(session.State ?? "");
        byte[] actualState = Encoding.ASCII.GetBytes((returnedState ?? "").Trim());
        bool stateMatches = expectedState.Length > 0 &&
                            expectedState.Length == actualState.Length &&
                            CryptographicOperations.FixedTimeEquals(expectedState, actualState);

        if (!stateMatches)
        {
            if (connector.LifecycleState == CloudConnectorLifecycleState.ConsentPending)
            {
                _store.UpdateCloudConnectorState(
                    connectorId: connector.Id,
                    lifecycleState: CloudConnectorLifecycleState.Disconnected,
                    lastErrorCode: "oauth_state_mismatch",
                    lastErrorMessage: "OAuth callback state did not match the initiated consent session.");
            }

            throw new WorkspaceValidationException(
                "oauth_state_mismatch",
                "OAuth callback state parameter did not match the pending consent session.");
        }

        if (string.IsNullOrWhiteSpace(authorizationCode))
            throw new WorkspaceValidationException("oauth_invalid_code", "Authorization code is required to complete OAuth consent.");

        if (!Uri.TryCreate(connector.TokenEndpoint, UriKind.Absolute, out var tokenUri))
            throw new WorkspaceValidationException("invalid_endpoint_url", $"Invalid OAuth token endpoint '{connector.TokenEndpoint}'.");

        try
        {
            OriginCredentialGuard.EnsureSameOrigin(connector.EndpointOrigin, tokenUri);
        }
        catch (ProviderException ex)
        {
            throw new WorkspaceValidationException("origin_mismatch", ex.Message, ex);
        }

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = authorizationCode.Trim(),
            ["redirect_uri"] = session.RedirectUri,
            ["client_id"] = connector.ClientId,
            ["code_verifier"] = session.CodeVerifier
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, tokenUri) { Content = form };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException("connector_transport_error", $"Failed exchanging OAuth authorization code: {ex.Message}", ex);
        }

        using (resp)
        {
            try
            {
                OriginCredentialGuard.InspectResponseRedirect(connector.EndpointOrigin, tokenUri, resp);
            }
            catch (ProviderException ex)
            {
                throw new WorkspaceValidationException("origin_mismatch", ex.Message, ex);
            }

            byte[] body = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new WorkspaceValidationException(
                    "oauth_token_exchange_failed",
                    $"OAuth token exchange failed (HTTP {(int)resp.StatusCode}).");
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException ex)
            {
                throw new WorkspaceValidationException("oauth_token_exchange_failed", "OAuth token endpoint returned invalid JSON.", ex);
            }

            using (doc)
            {
                var root = doc.RootElement;
                string? accessToken = McpJsonHelpers.GetString(root, "access_token") ?? McpJsonHelpers.GetString(root, "accessToken");
                if (string.IsNullOrWhiteSpace(accessToken))
                    throw new WorkspaceValidationException("oauth_token_exchange_failed", "OAuth token endpoint did not return an access_token.");

                string? refreshToken = McpJsonHelpers.GetString(root, "refresh_token") ?? McpJsonHelpers.GetString(root, "refreshToken");
                string tokenType = McpJsonHelpers.GetString(root, "token_type") ?? "Bearer";
                long? expiresUtcMs = McpJsonHelpers.GetInt32(root, "expires_in") is > 0 and int expSec
                    ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (expSec * 1000L)
                    : null;

                string? rawScope = McpJsonHelpers.GetString(root, "scope");
                IReadOnlyList<string> grantedScopes = !string.IsNullOrWhiteSpace(rawScope)
                    ? PilotCloudScopes.ValidateAndNormalizeScopes([rawScope], defaultToRead: false)
                    : session.RequestedScopes;

                if (connector.LifecycleState == CloudConnectorLifecycleState.Active && session.PreviousGrantedScopes.Count > 0)
                {
                    grantedScopes = ConnectorScopeConsentRequiredException.NormalizeScopeList(
                        session.PreviousGrantedScopes.Concat(grantedScopes));
                }

                string accountLabel = McpJsonHelpers.GetString(root, "account_label")
                                      ?? McpJsonHelpers.GetString(root, "account")
                                      ?? connector.AccountLabel
                                      ?? "pilot-user@example.com";

                string encodedBundle = ConnectorSecretCodec.EncodeOAuthBundle(new ConnectorOAuthSecretBundle(
                    AccessToken: accessToken,
                    RefreshToken: refreshToken,
                    TokenType: tokenType,
                    ExpiresUtcMs: expiresUtcMs));
                _secretStore.SaveSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(connector.Id), encodedBundle);

                return _store.UpdateCloudConnectorState(
                    connectorId: connector.Id,
                    lifecycleState: CloudConnectorLifecycleState.Active,
                    grantedScopes: grantedScopes,
                    accountLabel: accountLabel,
                    incrementCredentialRevision: true,
                    lastErrorCode: null,
                    lastErrorMessage: null);
            }
        }
    }

    public Task<IReadOnlyList<CloudFileSummary>> ListCloudFilesAsync(
        string projectId,
        string connectorId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _cloudConnector.ListCloudFilesAsync(projectId, connectorId, cancellationToken);
    }

    public Task<CloudFileReadResult> ReadCloudFileAndCiteAsync(
        string projectId,
        string connectorId,
        string fileId,
        string? threadId = null,
        string? turnId = null,
        string? taskId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _cloudConnector.ReadCloudFileAndCiteAsync(
            projectId,
            connectorId,
            fileId,
            threadId,
            turnId,
            taskId,
            cancellationToken);
    }

    public Task<ConnectorWritebackResult> StageOrWriteBackCloudTextAsync(
        string projectId,
        string connectorId,
        string fileId,
        string baseRevisionId,
        string proposedText,
        string? citationId = null,
        string? taskId = null,
        string? stepId = null,
        string? explicitGrantId = null,
        bool approveImmediately = false,
        string? approvalDecision = null,
        WorkExecutionPolicy? policyOverride = null,
        bool planAlreadyApproved = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        bool effPlanApproved = planAlreadyApproved || (!string.IsNullOrWhiteSpace(taskId) && HasApprovedPlanForTask(taskId));
        string? effExplicitGrantId = explicitGrantId;
        if (string.IsNullOrWhiteSpace(effExplicitGrantId) &&
            string.IsNullOrWhiteSpace(approvalDecision) &&
            !string.IsNullOrWhiteSpace(taskId) &&
            !string.IsNullOrWhiteSpace(projectId) &&
            !string.IsNullOrWhiteSpace(connectorId))
        {
            var taskEval = _store.EvaluateConnectorTaskGrant(
                projectId,
                taskId,
                WorkCapability.Write,
                _store.GetCloudWriteGrantPath(projectId, connectorId, fileId));
            if (taskEval is { Decision: WorkGrantDecision.Allow, Grant: not null })
                effExplicitGrantId = taskEval.Grant.Id;
        }

        return _cloudConnector.StageOrWriteBackTextAsync(
            projectId: projectId,
            connectorId: connectorId,
            fileId: fileId,
            baseRevisionId: baseRevisionId,
            proposedText: proposedText,
            citationId: citationId,
            taskId: taskId,
            stepId: stepId,
            explicitGrantId: effExplicitGrantId,
            approveImmediately: approveImmediately,
            approvalDecision: approvalDecision,
            policyOverride: policyOverride,
            planAlreadyApproved: effPlanApproved,
            cancellationToken: cancellationToken);
    }

    public Task<ConnectorWritebackResult> StageOrWriteBackCloudFileAsync(
        string projectId,
        string connectorId,
        string fileId,
        string baseRevisionId,
        ReadOnlyMemory<byte> proposedBytes,
        string? citationId = null,
        string? taskId = null,
        string? stepId = null,
        string? explicitGrantId = null,
        bool approveImmediately = false,
        string? approvalDecision = null,
        WorkExecutionPolicy? policyOverride = null,
        bool planAlreadyApproved = false,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        bool effPlanApproved = planAlreadyApproved || (!string.IsNullOrWhiteSpace(taskId) && HasApprovedPlanForTask(taskId));
        string? effExplicitGrantId = explicitGrantId;
        if (string.IsNullOrWhiteSpace(effExplicitGrantId) &&
            string.IsNullOrWhiteSpace(approvalDecision) &&
            !string.IsNullOrWhiteSpace(taskId) &&
            !string.IsNullOrWhiteSpace(projectId) &&
            !string.IsNullOrWhiteSpace(connectorId))
        {
            var taskEval = _store.EvaluateConnectorTaskGrant(
                projectId,
                taskId,
                WorkCapability.Write,
                _store.GetCloudWriteGrantPath(projectId, connectorId, fileId));
            if (taskEval is { Decision: WorkGrantDecision.Allow, Grant: not null })
                effExplicitGrantId = taskEval.Grant.Id;
        }

        return _cloudConnector.StageOrWriteBackAsync(
            projectId: projectId,
            connectorId: connectorId,
            fileId: fileId,
            baseRevisionId: baseRevisionId,
            proposedBytes: proposedBytes,
            citationId: citationId,
            taskId: taskId,
            stepId: stepId,
            explicitGrantId: effExplicitGrantId,
            approveImmediately: approveImmediately,
            approvalDecision: approvalDecision,
            policyOverride: policyOverride,
            planAlreadyApproved: effPlanApproved,
            cancellationToken: cancellationToken);
    }

    public Task<ConnectorWritebackResult> CommitApprovedWritebackAsync(
        string writebackId,
        string? grantId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _cloudConnector.CommitApprovedWritebackAsync(writebackId, grantId, cancellationToken);
    }

    // ==================== 5. Work-Gated Tool Invocation & End-to-End Task Cancellation ====================

    public async Task CancelTaskOperationsAsync(string taskId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return;

        string trimmed = taskId.Trim();
        _cancelledTaskTimestamps[trimmed] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (_cancelledTaskTimestamps.Count > 256)
        {
            foreach (var stale in _cancelledTaskTimestamps
                .OrderBy(static kv => kv.Value)
                .Take(Math.Max(1, _cancelledTaskTimestamps.Count - 192)))
            {
                _cancelledTaskTimestamps.TryRemove(stale.Key, out _);
            }
        }

        if (_inFlightByTask.TryGetValue(trimmed, out var operations))
        {
            var completionTasks = new List<Task>();
            foreach (var kv in operations)
            {
                try { kv.Value.Cts.Cancel(); } catch { }
                completionTasks.Add(kv.Value.Completion.Task);
            }

            if (completionTasks.Count > 0)
            {
                try
                {
                    using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    waitCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
                    await Task.WhenAll(completionTasks).WaitAsync(waitCts.Token).ConfigureAwait(false);
                    await Task.Delay(40, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort wait so notifications/cancelled flush finishes before returning.
                }
            }
        }
    }

    public async Task<ConnectorToolExecutionResult> InvokeMcpToolThroughWorkAsync(
        string projectId,
        string serverId,
        string toolName,
        JsonElement? arguments = null,
        string? taskId = null,
        string? stepId = null,
        string? threadId = null,
        WorkExecutionPolicy? policyOverride = null,
        bool approvePlan = false,
        string? approvalDecision = null,
        string? explicitGrantId = null,
        Action<string>? onRequestIdAssigned = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(toolName))
            throw new WorkspaceValidationException("invalid_argument", "MCP tool name is required.");

        string trimmedTool = toolName.Trim();
        var project = _store.RequireProject(projectId);
        var server = _store.RequireMcpServer(serverId);

        if (!_store.IsMcpServerEnabledForProject(project.Id, server.Id))
        {
            throw new WorkspaceValidationException(
                "mcp_not_enabled_for_project",
                $"MCP server '{server.DisplayName}' is not enabled for project '{project.Name}'.");
        }

        server = await EnsureMcpServerLiveOrThrowAsync(server.Id, cancellationToken).ConfigureAwait(false);

        string targetVirtualPath = _store.GetMcpToolGrantPath(project.Id, server.Id, trimmedTool);
        string serverScopePath = _store.GetMcpServerGrantRoot(project.Id, server.Id);
        string stepPayloadJson = BuildPendingConnectorToolStepJson("mcp", server.Id, trimmedTool, arguments);

        var (effTaskId, effStep, createdDedicatedTask) = EnsureConnectorToolWorkStep(
            projectId: project.Id,
            taskId: taskId,
            stepId: stepId,
            threadId: threadId,
            stepTitle: $"MCP tool: {server.DisplayName}.{trimmedTool}",
            targetUri: $"mcp://{server.Id}/tools/{trimmedTool}",
            argumentsJson: stepPayloadJson);

        var gate = AuthorizeConnectorToolStep(
            project: project,
            taskId: effTaskId,
            step: effStep,
            threadId: threadId,
            requestPrefix: $"mcp:{server.Id}:{trimmedTool}",
            providerLabel: server.DisplayName,
            toolName: trimmedTool,
            targetVirtualPath: targetVirtualPath,
            providerScopePath: serverScopePath,
            policyOverride: policyOverride,
            approvePlan: approvePlan,
            approvalDecision: approvalDecision,
            explicitGrantId: explicitGrantId);

        if (gate.DeniedResult is not null)
        {
            if (createdDedicatedTask)
                TryUpdateDedicatedTaskTerminalStatus(effTaskId, WorkTaskStatus.Failed, "task_failed", gate.DeniedResult.ErrorMessage ?? "MCP tool denied.");
            return gate.DeniedResult;
        }

        if (gate.PausedResult is not null)
            return gate.PausedResult;

        _store.TransitionConnectorWorkStep(
            stepId: effStep.Id,
            status: WorkStepStatus.Running,
            outcomeSummary: $"Invoking MCP tool '{trimmedTool}' on '{server.DisplayName}'…",
            historyEventKind: "mcp_tool_running",
            approvalOrGrantId: gate.GrantId);

        using var opScope = RegisterInFlightTaskOperation(effTaskId, cancellationToken);
        try
        {
            var result = await _mcpServers.CallServerToolDirectAsync(
                serverId: server.Id,
                toolName: trimmedTool,
                arguments: arguments,
                cancellationToken: opScope.Token,
                onRequestIdAssigned: onRequestIdAssigned).ConfigureAwait(false);

            string combinedText = result.GetCombinedText();
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(combinedText)));
            WorkStepStatus finalStepStatus = result.IsError ? WorkStepStatus.Failed : WorkStepStatus.Completed;
            var updatedStep = _store.TransitionConnectorWorkStep(
                stepId: effStep.Id,
                status: finalStepStatus,
                outcomeSummary: result.IsError
                    ? $"MCP tool '{trimmedTool}' returned an error: {TruncateOneLine(combinedText, 120)}"
                    : $"Completed MCP tool '{trimmedTool}' ({combinedText.Length} chars).",
                resultSha256: sha256,
                errorCode: result.IsError ? "mcp_tool_error" : null,
                incrementExecutionCount: true,
                historyEventKind: result.IsError ? "mcp_tool_failed" : "mcp_tool_completed",
                approvalOrGrantId: gate.GrantId);

            if (createdDedicatedTask)
            {
                TryUpdateDedicatedTaskTerminalStatus(
                    effTaskId,
                    result.IsError ? WorkTaskStatus.Failed : WorkTaskStatus.Completed,
                    result.IsError ? "task_failed" : "task_completed",
                    updatedStep.OutcomeSummary);
            }

            return new ConnectorToolExecutionResult(
                Status: result.IsError ? "failed" : "completed",
                IsError: result.IsError,
                PausedForApproval: false,
                TaskId: effTaskId,
                Step: updatedStep,
                ToolResult: result,
                GrantId: gate.GrantId,
                ErrorCode: result.IsError ? "mcp_tool_error" : null,
                ErrorMessage: result.IsError ? combinedText : null);
        }
        catch (OperationCanceledException oce) when (opScope.Token.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            _store.TransitionConnectorWorkStep(
                stepId: effStep.Id,
                status: WorkStepStatus.Cancelled,
                outcomeSummary: $"Cancelled MCP tool '{trimmedTool}' on '{server.DisplayName}'.",
                errorCode: "cancelled",
                historyEventKind: "mcp_tool_cancelled",
                approvalOrGrantId: gate.GrantId);

            TryMarkTaskCancelledIfRequested(effTaskId, createdDedicatedTask);
            throw new OperationCanceledException($"MCP tool '{trimmedTool}' was cancelled.", oce,
                cancellationToken.IsCancellationRequested ? cancellationToken : opScope.Token);
        }
        catch (WorkspaceException ex)
        {
            _store.TransitionConnectorWorkStep(
                stepId: effStep.Id,
                status: WorkStepStatus.Failed,
                outcomeSummary: ex.Message,
                errorCode: ex.ErrorCode,
                incrementExecutionCount: true,
                historyEventKind: "mcp_tool_failed",
                approvalOrGrantId: gate.GrantId);

            if (createdDedicatedTask)
                TryUpdateDedicatedTaskTerminalStatus(effTaskId, WorkTaskStatus.Failed, "task_failed", ex.Message);
            throw;
        }
    }

    public async Task<ConnectorToolExecutionResult> InvokePluginToolThroughWorkAsync(
        string projectId,
        string pluginId,
        string toolName,
        JsonElement? arguments = null,
        string? taskId = null,
        string? stepId = null,
        string? threadId = null,
        WorkExecutionPolicy? policyOverride = null,
        bool approvePlan = false,
        string? approvalDecision = null,
        string? explicitGrantId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(toolName))
            throw new WorkspaceValidationException("invalid_argument", "Plugin tool name is required.");

        string trimmedTool = toolName.Trim();
        var project = _store.RequireProject(projectId);
        var reg = _store.RequirePluginRegistration(pluginId);

        await EnsurePluginRunningIfEnabledAsync(project.Id, reg.Id, cancellationToken).ConfigureAwait(false);
        var binding = _store.GetProjectPluginBinding(project.Id, reg.Id);
        if (binding is null || !binding.IsEnabled ||
            !binding.ApprovedCapabilities.Contains(PluginCapabilities.Tools, StringComparer.OrdinalIgnoreCase))
        {
            throw new WorkspaceValidationException(
                "capability_not_granted",
                $"Plugin '{reg.DisplayName}' does not have approved capability '{PluginCapabilities.Tools}' in project '{project.Name}'.");
        }

        string pluginScopePath = _store.GetPluginGrantRoot(project.Id, reg.Id);
        string targetVirtualPath = _store.GetPluginToolGrantPath(project.Id, reg.Id, trimmedTool);
        string stepPayloadJson = BuildPendingConnectorToolStepJson("plugin", reg.Id, trimmedTool, arguments);

        var (effTaskId, effStep, createdDedicatedTask) = EnsureConnectorToolWorkStep(
            projectId: project.Id,
            taskId: taskId,
            stepId: stepId,
            threadId: threadId,
            stepTitle: $"Plugin tool: {reg.DisplayName}.{trimmedTool}",
            targetUri: $"plugin://{reg.Id}/tools/{trimmedTool}",
            argumentsJson: stepPayloadJson);

        var gate = AuthorizeConnectorToolStep(
            project: project,
            taskId: effTaskId,
            step: effStep,
            threadId: threadId,
            requestPrefix: $"mcp:plugin:{reg.Id}:{trimmedTool}",
            providerLabel: reg.DisplayName,
            toolName: trimmedTool,
            targetVirtualPath: targetVirtualPath,
            providerScopePath: pluginScopePath,
            policyOverride: policyOverride,
            approvePlan: approvePlan,
            approvalDecision: approvalDecision,
            explicitGrantId: explicitGrantId);

        if (gate.DeniedResult is not null)
        {
            if (createdDedicatedTask)
                TryUpdateDedicatedTaskTerminalStatus(effTaskId, WorkTaskStatus.Failed, "task_failed", gate.DeniedResult.ErrorMessage ?? "Plugin tool denied.");
            return gate.DeniedResult;
        }

        if (gate.PausedResult is not null)
            return gate.PausedResult;

        _store.TransitionConnectorWorkStep(
            stepId: effStep.Id,
            status: WorkStepStatus.Running,
            outcomeSummary: $"Invoking isolated plugin tool '{trimmedTool}' on '{reg.DisplayName}'…",
            historyEventKind: "plugin_tool_running",
            approvalOrGrantId: gate.GrantId);

        using var opScope = RegisterInFlightTaskOperation(effTaskId, cancellationToken);
        try
        {
            var result = await _plugins.CallPluginToolAsync(
                projectId: project.Id,
                pluginId: reg.Id,
                toolName: trimmedTool,
                arguments: arguments,
                cancellationToken: opScope.Token).ConfigureAwait(false);

            string combinedText = result.GetCombinedText();
            string sha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(combinedText)));
            WorkStepStatus finalStepStatus = result.IsError ? WorkStepStatus.Failed : WorkStepStatus.Completed;
            var updatedStep = _store.TransitionConnectorWorkStep(
                stepId: effStep.Id,
                status: finalStepStatus,
                outcomeSummary: result.IsError
                    ? $"Plugin tool '{trimmedTool}' returned an error: {TruncateOneLine(combinedText, 120)}"
                    : $"Completed plugin tool '{trimmedTool}' ({combinedText.Length} chars).",
                resultSha256: sha256,
                errorCode: result.IsError ? "plugin_tool_error" : null,
                incrementExecutionCount: true,
                historyEventKind: result.IsError ? "plugin_tool_failed" : "plugin_tool_completed",
                approvalOrGrantId: gate.GrantId);

            if (createdDedicatedTask)
            {
                TryUpdateDedicatedTaskTerminalStatus(
                    effTaskId,
                    result.IsError ? WorkTaskStatus.Failed : WorkTaskStatus.Completed,
                    result.IsError ? "task_failed" : "task_completed",
                    updatedStep.OutcomeSummary);
            }

            return new ConnectorToolExecutionResult(
                Status: result.IsError ? "failed" : "completed",
                IsError: result.IsError,
                PausedForApproval: false,
                TaskId: effTaskId,
                Step: updatedStep,
                ToolResult: result,
                GrantId: gate.GrantId,
                ErrorCode: result.IsError ? "plugin_tool_error" : null,
                ErrorMessage: result.IsError ? combinedText : null);
        }
        catch (OperationCanceledException oce) when (opScope.Token.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            _store.TransitionConnectorWorkStep(
                stepId: effStep.Id,
                status: WorkStepStatus.Cancelled,
                outcomeSummary: $"Cancelled plugin tool '{trimmedTool}' on '{reg.DisplayName}'.",
                errorCode: "cancelled",
                historyEventKind: "plugin_tool_cancelled",
                approvalOrGrantId: gate.GrantId);

            TryMarkTaskCancelledIfRequested(effTaskId, createdDedicatedTask);
            throw new OperationCanceledException($"Plugin tool '{trimmedTool}' was cancelled.", oce,
                cancellationToken.IsCancellationRequested ? cancellationToken : opScope.Token);
        }
        catch (WorkspaceException ex)
        {
            _store.TransitionConnectorWorkStep(
                stepId: effStep.Id,
                status: WorkStepStatus.Failed,
                outcomeSummary: ex.Message,
                errorCode: ex.ErrorCode,
                incrementExecutionCount: true,
                historyEventKind: "plugin_tool_failed",
                approvalOrGrantId: gate.GrantId);

            if (createdDedicatedTask)
                TryUpdateDedicatedTaskTerminalStatus(effTaskId, WorkTaskStatus.Failed, "task_failed", ex.Message);
            throw;
        }
    }

    // ==================== 6. Dynamic Tool Advertisement & Dispatch (Work & Codex) ====================

    public static bool IsConnectorDynamicToolName(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            return false;

        string trimmed = toolName.Trim();
        return trimmed.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("plugin__", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "mcp_read_resource", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "connector_read_file", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "connector_write_file", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<(IReadOnlyList<ChatToolDefinition> Definitions, IReadOnlyDictionary<string, ConnectorDynamicToolBinding> Bindings)> BuildProjectDynamicToolsAsync(
        string projectId,
        bool includeMutatingTools = true,
        CancellationToken cancellationToken = default)
    {
        var definitions = new List<ChatToolDefinition>();
        var bindings = new Dictionary<string, ConnectorDynamicToolBinding>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(projectId) || _store.GetProject(projectId) is null)
            return (definitions, bindings);

        var catalog = await DiscoverProjectCatalogAsync(projectId, cancellationToken: cancellationToken).ConfigureAwait(false);
        var enabledConnectors = _store.ListEnabledConnectorsForProject(projectId)
            .Where(static c => c.LifecycleState == CloudConnectorLifecycleState.Active)
            .ToList();

        if (includeMutatingTools)
        {
            foreach (var tool in catalog.Tools)
            {
                bool isPlugin = string.Equals(tool.SourceKind, "plugin", StringComparison.OrdinalIgnoreCase);
                string prefix = isPlugin ? "plugin" : "mcp";
                string candidateName = EnsureUniqueSanitizedToolName(
                    ConnectorFormatters.SanitizeToolIdentifier(prefix, tool.ProviderId, tool.Name),
                    bindings);

                string schemaJson = tool.InputSchema.ValueKind == JsonValueKind.Object
                    ? tool.InputSchema.GetRawText()
                    : """{"type":"object","properties":{}}""";

                definitions.Add(new ChatToolDefinition(
                    Name: candidateName,
                    Description: $"[{tool.ProviderLabel}] {tool.Description}".Trim(),
                    ParametersJsonSchema: schemaJson));

                bindings[candidateName] = new ConnectorDynamicToolBinding(
                    SanitizedToolName: candidateName,
                    Kind: isPlugin ? ConnectorDynamicToolKind.PluginTool : ConnectorDynamicToolKind.McpTool,
                    ProviderId: tool.ProviderId,
                    ProviderLabel: tool.ProviderLabel,
                    RawToolName: tool.Name);
            }
        }

        if (catalog.Resources.Count > 0 || (catalog.EnabledServers?.Count ?? 0) > 0)
        {
            const string mcpReadName = "mcp_read_resource";
            definitions.Add(new ChatToolDefinition(
                Name: mcpReadName,
                Description: "Read and source-cite an external resource from an enabled MCP server or plugin in the current project.",
                ParametersJsonSchema: """{"type":"object","properties":{"serverId":{"type":"string","description":"Enabled MCP server or plugin ID"},"uri":{"type":"string","description":"Resource URI to read"}},"required":["serverId","uri"]}"""));
            bindings[mcpReadName] = new ConnectorDynamicToolBinding(mcpReadName, ConnectorDynamicToolKind.McpReadResource);
        }

        if (enabledConnectors.Count > 0)
        {
            const string cloudReadName = "connector_read_file";
            definitions.Add(new ChatToolDefinition(
                Name: cloudReadName,
                Description: "Read and source-cite a remote file from an enabled cloud connector in the current project.",
                ParametersJsonSchema: """{"type":"object","properties":{"connectorId":{"type":"string","description":"Enabled cloud connector ID"},"fileId":{"type":"string","description":"Remote file ID"}},"required":["connectorId","fileId"]}"""));
            bindings[cloudReadName] = new ConnectorDynamicToolBinding(cloudReadName, ConnectorDynamicToolKind.ConnectorReadFile);

            if (includeMutatingTools)
            {
                const string cloudWriteName = "connector_write_file";
                definitions.Add(new ChatToolDefinition(
                    Name: cloudWriteName,
                    Description: "Propose or write back a conflict-safe revision to a cloud connector file using If-Match optimistic concurrency.",
                    ParametersJsonSchema: """{"type":"object","properties":{"connectorId":{"type":"string"},"fileId":{"type":"string"},"baseRevisionId":{"type":"string"},"content":{"type":"string"},"citationId":{"type":"string"}},"required":["connectorId","fileId","baseRevisionId","content"]}"""));
                bindings[cloudWriteName] = new ConnectorDynamicToolBinding(cloudWriteName, ConnectorDynamicToolKind.ConnectorWriteFile);
            }
        }

        return (definitions, bindings);
    }

    public async Task<ConnectorDynamicToolDispatchOutcome> ExecuteDynamicToolCallAsync(
        string projectId,
        string? taskId,
        string? threadId,
        string? turnId,
        WorkExecutionPolicy policy,
        bool approvePlan,
        string? inlineDecision,
        ChatToolCall toolCall,
        IReadOnlyDictionary<string, ConnectorDynamicToolBinding>? prebuiltBindings = null,
        CancellationToken cancellationToken = default)
    {
        string rawName = (toolCall.Name ?? "").Trim();
        IReadOnlyDictionary<string, ConnectorDynamicToolBinding> bindings = prebuiltBindings
            ?? (await BuildProjectDynamicToolsAsync(projectId, includeMutatingTools: true, cancellationToken).ConfigureAwait(false)).Bindings;

        JsonDocument argsDoc;
        try
        {
            argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson);
            if (argsDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                argsDoc.Dispose();
                return new ConnectorDynamicToolDispatchOutcome(
                    JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_tool_arguments", message = "Tool arguments must be a JSON object." }),
                    IsError: true,
                    PausedForApproval: false);
            }
        }
        catch (JsonException ex)
        {
            return new ConnectorDynamicToolDispatchOutcome(
                JsonSerializer.Serialize(new { ok = false, errorCode = "invalid_tool_arguments", message = $"Malformed tool JSON: {ex.Message}" }),
                IsError: true,
                PausedForApproval: false);
        }

        using (argsDoc)
        {
            var root = argsDoc.RootElement;
            if (!bindings.TryGetValue(rawName, out var bound))
            {
                return new ConnectorDynamicToolDispatchOutcome(
                    JsonSerializer.Serialize(new { ok = false, errorCode = "unknown_tool", message = $"Connector tool '{rawName}' is not enabled in project '{projectId}'." }),
                    IsError: true,
                    PausedForApproval: false);
            }

            try
            {
                switch (bound.Kind)
                {
                    case ConnectorDynamicToolKind.McpTool:
                    {
                        var exec = await InvokeMcpToolThroughWorkAsync(
                            projectId: projectId,
                            serverId: bound.ProviderId!,
                            toolName: bound.RawToolName!,
                            arguments: root.Clone(),
                            taskId: taskId,
                            threadId: threadId,
                            policyOverride: policy,
                            approvePlan: approvePlan,
                            approvalDecision: inlineDecision,
                            cancellationToken: cancellationToken).ConfigureAwait(false);

                        if (exec.PausedForApproval)
                        {
                            return new ConnectorDynamicToolDispatchOutcome(
                                JsonSerializer.Serialize(new { ok = false, errorCode = "approval_required", approvalId = exec.PendingApproval?.Id }),
                                IsError: false,
                                PausedForApproval: true,
                                PauseMessage: $"Paused awaiting approval before invoking MCP tool '{bound.RawToolName}' ({exec.PendingApproval?.Id}).",
                                PendingApproval: exec.PendingApproval);
                        }

                        if (exec.Status == "denied")
                        {
                            return new ConnectorDynamicToolDispatchOutcome(
                                JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = exec.ErrorMessage ?? "MCP tool execution denied." }),
                                IsError: true,
                                PausedForApproval: false);
                        }

                        string text = exec.ToolResult?.GetCombinedText() ?? "";
                        return new ConnectorDynamicToolDispatchOutcome(
                            JsonSerializer.Serialize(new
                            {
                                ok = !exec.IsError,
                                providerId = bound.ProviderId,
                                tool = bound.RawToolName,
                                isError = exec.IsError,
                                text
                            }),
                            IsError: exec.IsError,
                            PausedForApproval: false);
                    }

                    case ConnectorDynamicToolKind.PluginTool:
                    {
                        var exec = await InvokePluginToolThroughWorkAsync(
                            projectId: projectId,
                            pluginId: bound.ProviderId!,
                            toolName: bound.RawToolName!,
                            arguments: root.Clone(),
                            taskId: taskId,
                            threadId: threadId,
                            policyOverride: policy,
                            approvePlan: approvePlan,
                            approvalDecision: inlineDecision,
                            cancellationToken: cancellationToken).ConfigureAwait(false);

                        if (exec.PausedForApproval)
                        {
                            return new ConnectorDynamicToolDispatchOutcome(
                                JsonSerializer.Serialize(new { ok = false, errorCode = "approval_required", approvalId = exec.PendingApproval?.Id }),
                                IsError: false,
                                PausedForApproval: true,
                                PauseMessage: $"Paused awaiting approval before invoking plugin tool '{bound.RawToolName}' ({exec.PendingApproval?.Id}).",
                                PendingApproval: exec.PendingApproval);
                        }

                        if (exec.Status == "denied")
                        {
                            return new ConnectorDynamicToolDispatchOutcome(
                                JsonSerializer.Serialize(new { ok = false, errorCode = "permission_denied", message = exec.ErrorMessage ?? "Plugin tool execution denied." }),
                                IsError: true,
                                PausedForApproval: false);
                        }

                        string text = exec.ToolResult?.GetCombinedText() ?? "";
                        return new ConnectorDynamicToolDispatchOutcome(
                            JsonSerializer.Serialize(new
                            {
                                ok = !exec.IsError,
                                providerId = bound.ProviderId,
                                tool = bound.RawToolName,
                                isError = exec.IsError,
                                text
                            }),
                            IsError: exec.IsError,
                            PausedForApproval: false);
                    }

                    case ConnectorDynamicToolKind.McpReadResource:
                    {
                        string providerId = McpJsonHelpers.GetString(root, "serverId")
                                            ?? McpJsonHelpers.GetString(root, "providerId")
                                            ?? "";
                        string uri = McpJsonHelpers.GetString(root, "uri") ?? "";
                        ExternalCitationRecord cite = _store.GetPluginRegistration(providerId) is not null
                            ? await ReadPluginResourceAndCiteAsync(projectId, providerId, uri, threadId, turnId, taskId, cancellationToken).ConfigureAwait(false)
                            : await ReadMcpResourceAndCiteAsync(projectId, providerId, uri, threadId, turnId, taskId, cancellationToken).ConfigureAwait(false);

                        byte[] bytes = _store.ReadExternalCitationBytes(cite.Id);
                        string content = WorkDiffEngine.TryDecodeDiffText(bytes, out string decoded) ? decoded : cite.Excerpt;
                        return new ConnectorDynamicToolDispatchOutcome(
                            JsonSerializer.Serialize(new
                            {
                                ok = true,
                                citationId = cite.Id,
                                providerLabel = cite.ProviderLabel,
                                resourceUri = cite.ResourceUri,
                                remoteRevisionId = cite.RemoteRevisionId,
                                title = cite.Title,
                                sha256 = cite.ContentSha256,
                                content
                            }),
                            IsError: false,
                            PausedForApproval: false,
                            Citation: cite);
                    }

                    case ConnectorDynamicToolKind.ConnectorReadFile:
                    {
                        string connectorId = McpJsonHelpers.GetString(root, "connectorId") ?? "";
                        string fileId = McpJsonHelpers.GetString(root, "fileId") ?? "";
                        var readRes = await ReadCloudFileAndCiteAsync(
                            projectId, connectorId, fileId, threadId, turnId, taskId, cancellationToken).ConfigureAwait(false);
                        return new ConnectorDynamicToolDispatchOutcome(
                            JsonSerializer.Serialize(new
                            {
                                ok = true,
                                citationId = readRes.Citation.Id,
                                providerLabel = readRes.Citation.ProviderLabel,
                                resourceUri = readRes.Citation.ResourceUri,
                                revisionId = readRes.File.RevisionId,
                                fileName = readRes.File.Name,
                                sha256 = readRes.Citation.ContentSha256,
                                content = readRes.TextPreview
                            }),
                            IsError: false,
                            PausedForApproval: false,
                            Citation: readRes.Citation);
                    }

                    case ConnectorDynamicToolKind.ConnectorWriteFile:
                    {
                        string connectorId = McpJsonHelpers.GetString(root, "connectorId") ?? "";
                        string fileId = McpJsonHelpers.GetString(root, "fileId") ?? "";
                        string baseRevisionId = McpJsonHelpers.GetString(root, "baseRevisionId") ?? "";
                        string content = McpJsonHelpers.GetString(root, "content") ?? "";
                        string? citationId = McpJsonHelpers.GetString(root, "citationId");

                        string? effWriteDecision = inlineDecision;
                        if (string.IsNullOrWhiteSpace(effWriteDecision) &&
                            policy == WorkExecutionPolicy.PlanFirst &&
                            !approvePlan &&
                            !string.IsNullOrWhiteSpace(taskId) &&
                            HasDeclinedPlanForTask(taskId))
                        {
                            effWriteDecision = "deny";
                        }

                        var wbRes = await StageOrWriteBackCloudTextAsync(
                            projectId: projectId,
                            connectorId: connectorId,
                            fileId: fileId,
                            baseRevisionId: baseRevisionId,
                            proposedText: content,
                            citationId: citationId,
                            taskId: taskId,
                            approvalDecision: effWriteDecision,
                            policyOverride: policy,
                            planAlreadyApproved: approvePlan || (!string.IsNullOrWhiteSpace(taskId) && HasApprovedPlanForTask(taskId)),
                            cancellationToken: cancellationToken).ConfigureAwait(false);

                        if (wbRes.Status == "awaiting_approval")
                        {
                            return new ConnectorDynamicToolDispatchOutcome(
                                JsonSerializer.Serialize(new { ok = false, errorCode = "approval_required", writebackId = wbRes.Record.Id, approvalId = wbRes.PendingApproval?.Id }),
                                IsError: false,
                                PausedForApproval: true,
                                PauseMessage: $"Staged cloud write-back '{wbRes.Record.Title}' and paused awaiting approval ({wbRes.PendingApproval?.Id}).",
                                PendingApproval: wbRes.PendingApproval,
                                Writeback: wbRes);
                        }

                        return new ConnectorDynamicToolDispatchOutcome(
                            JsonSerializer.Serialize(new
                            {
                                ok = wbRes.Status is "committed" or "conflict_preserved",
                                status = wbRes.Status,
                                writebackId = wbRes.Record.Id,
                                conflictDetected = wbRes.ConflictDetected,
                                resultingRevisionId = wbRes.Record.ResultingRevisionId,
                                conflictRemoteRevisionId = wbRes.Record.ConflictRemoteRevisionId,
                                conflictArtifactId = wbRes.Record.ConflictArtifactId,
                                summary = wbRes.Record.Summary
                            }),
                            IsError: wbRes.Status == "denied" || wbRes.Status == "failed",
                            PausedForApproval: false,
                            Citation: wbRes.UpdatedCitation,
                            Writeback: wbRes);
                    }

                    default:
                        return new ConnectorDynamicToolDispatchOutcome(
                            JsonSerializer.Serialize(new { ok = false, errorCode = "unknown_tool", message = $"Unsupported connector tool '{rawName}'." }),
                            IsError: true,
                            PausedForApproval: false);
                }
            }
            catch (WorkspaceException ex)
            {
                return new ConnectorDynamicToolDispatchOutcome(
                    JsonSerializer.Serialize(new
                    {
                        ok = false,
                        errorCode = ex.ErrorCode,
                        message = ex.Message
                    }),
                    IsError: true,
                    PausedForApproval: false);
            }
        }
    }

    internal static bool TryParsePendingConnectorToolStep(
        string? rawArgumentsJson,
        out string? connectorToolKind,
        out string? providerId,
        out string? toolName,
        out JsonElement? toolArguments)
    {
        connectorToolKind = null;
        providerId = null;
        toolName = null;
        toolArguments = null;

        if (string.IsNullOrWhiteSpace(rawArgumentsJson))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(rawArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            connectorToolKind = McpJsonHelpers.GetString(root, "connectorToolKind");
            providerId = McpJsonHelpers.GetString(root, "providerId");
            toolName = McpJsonHelpers.GetString(root, "toolName");
            if (string.IsNullOrWhiteSpace(connectorToolKind) ||
                string.IsNullOrWhiteSpace(providerId) ||
                string.IsNullOrWhiteSpace(toolName))
            {
                return false;
            }

            if (root.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object)
                toolArguments = argsEl.Clone();

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ==================== Private Authorization & Cancellation Helpers ====================

    private static string BuildPendingConnectorToolStepJson(
        string connectorToolKind,
        string providerId,
        string toolName,
        JsonElement? arguments)
    {
        return JsonSerializer.Serialize(new
        {
            connectorToolKind,
            providerId,
            toolName,
            arguments = arguments is { ValueKind: JsonValueKind.Object } obj
                ? obj
                : JsonSerializer.SerializeToElement(new { })
        });
    }

    private (string TaskId, WorkStep Step, bool CreatedDedicatedTask) EnsureConnectorToolWorkStep(
        string projectId,
        string? taskId,
        string? stepId,
        string? threadId,
        string stepTitle,
        string targetUri,
        string argumentsJson)
    {
        if (!string.IsNullOrWhiteSpace(stepId))
        {
            var existingStep = _store.RequireWorkStep(stepId);
            var existingTask = _store.RequireWorkTask(existingStep.TaskId);
            if (!string.Equals(existingTask.ProjectId, projectId, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Step '{stepId}' does not belong to project '{projectId}'.");
            if (existingTask.Status == WorkTaskStatus.Cancelled)
                throw new WorkspaceValidationException("invalid_step_state", $"Cannot execute tool step in cancelled task '{existingTask.Id}'.");
            return (existingTask.Id, existingStep, false);
        }

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var existingTask = _store.RequireWorkTask(taskId);
            if (!string.Equals(existingTask.ProjectId, projectId, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Task '{taskId}' does not belong to project '{projectId}'.");
            if (existingTask.Status == WorkTaskStatus.Cancelled)
                throw new WorkspaceValidationException("invalid_step_state", $"Cannot execute tool step in cancelled task '{existingTask.Id}'.");

            var (addedStep, _) = _store.AddWorkStep(existingTask.Id, new WorkStepDraft(
                Title: stepTitle,
                Kind: WorkStepKind.Command,
                TargetPath: targetUri,
                Description: $"Invoke {stepTitle}",
                ArgumentsJson: argumentsJson));
            return (existingTask.Id, addedStep, false);
        }

        var createdTask = _store.CreateWorkTask(
            projectId: projectId,
            threadId: threadId,
            title: stepTitle,
            initialSteps:
            [
                new WorkStepDraft(
                    Title: stepTitle,
                    Kind: WorkStepKind.Command,
                    TargetPath: targetUri,
                    Description: $"Invoke {stepTitle}",
                    ArgumentsJson: argumentsJson)
            ]);

        return (createdTask.Id, createdTask.Steps[0], true);
    }

    private (string? GrantId, ConnectorToolExecutionResult? PausedResult, ConnectorToolExecutionResult? DeniedResult) AuthorizeConnectorToolStep(
        WorkspaceProject project,
        string taskId,
        WorkStep step,
        string? threadId,
        string requestPrefix,
        string providerLabel,
        string toolName,
        string targetVirtualPath,
        string providerScopePath,
        WorkExecutionPolicy? policyOverride,
        bool approvePlan,
        string? approvalDecision,
        string? explicitGrantId)
    {
        // 1. Check active Deny and Task grants first (always honored across all policies, including AutoWithinProjectScope).
        var taskGrantEval = _store.EvaluateConnectorTaskGrant(
            projectId: project.Id,
            taskId: taskId,
            capability: WorkCapability.Command,
            targetVirtualPath: targetVirtualPath);

        if (taskGrantEval is { Decision: WorkGrantDecision.Deny, Grant: not null } taskPreDeny)
        {
            var deniedStep = _store.TransitionConnectorWorkStep(
                stepId: step.Id,
                status: WorkStepStatus.Denied,
                outcomeSummary: $"Tool '{toolName}' on '{providerLabel}' blocked by active deny grant.",
                errorCode: "permission_denied",
                historyEventKind: "mcp_tool_denied",
                approvalOrGrantId: taskPreDeny.Grant.Id);

            return (
                null,
                null,
                new ConnectorToolExecutionResult(
                    Status: "denied",
                    IsError: true,
                    PausedForApproval: false,
                    TaskId: taskId,
                    Step: deniedStep,
                    GrantId: taskPreDeny.Grant.Id,
                    ErrorCode: "permission_denied",
                    ErrorMessage: $"Permission denied for tool '{toolName}' on '{providerLabel}'."));
        }

        if (string.IsNullOrWhiteSpace(explicitGrantId) &&
            string.IsNullOrWhiteSpace(approvalDecision) &&
            taskGrantEval is { Decision: WorkGrantDecision.Allow, Grant: not null })
        {
            explicitGrantId = taskGrantEval.Grant.Id;
        }

        var preCheck = _store.CheckAndConsumeConnectorWorkGrant(
            projectId: project.Id,
            capability: WorkCapability.Command,
            targetVirtualPath: targetVirtualPath,
            operationId: step.OperationId,
            explicitGrantId: explicitGrantId,
            taskId: taskId,
            stepId: step.Id,
            consumeOnce: false);

        if (preCheck.Grant is { Decision: WorkGrantDecision.Deny } preDeny)
        {
            var deniedStep = _store.TransitionConnectorWorkStep(
                stepId: step.Id,
                status: WorkStepStatus.Denied,
                outcomeSummary: $"Tool '{toolName}' on '{providerLabel}' blocked by active deny grant.",
                errorCode: "permission_denied",
                historyEventKind: "mcp_tool_denied",
                approvalOrGrantId: preDeny.Id);

            return (
                null,
                null,
                new ConnectorToolExecutionResult(
                    Status: "denied",
                    IsError: true,
                    PausedForApproval: false,
                    TaskId: taskId,
                    Step: deniedStep,
                    GrantId: preDeny.Id,
                    ErrorCode: "permission_denied",
                    ErrorMessage: $"Permission denied for tool '{toolName}' on '{providerLabel}'."));
        }

        // 2. Apply explicit inline decision if passed.
        if (!string.IsNullOrWhiteSpace(approvalDecision))
        {
            var parsedDecision = WorkFormatters.ParseGrantDecision(approvalDecision);
            if (parsedDecision == WorkGrantDecision.Deny)
            {
                var recordedDeny = _store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Command,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Deny,
                    virtualScopePath: targetVirtualPath,
                    operationId: step.OperationId,
                    taskId: taskId,
                    stepId: step.Id,
                    reason: $"User denied tool '{toolName}' on '{providerLabel}'.");

                var deniedStep = _store.TransitionConnectorWorkStep(
                    stepId: step.Id,
                    status: WorkStepStatus.Denied,
                    outcomeSummary: $"Denied tool '{toolName}' on '{providerLabel}'.",
                    errorCode: "permission_denied",
                    historyEventKind: "mcp_tool_denied",
                    approvalOrGrantId: recordedDeny.Id);

                return (
                    null,
                    null,
                    new ConnectorToolExecutionResult(
                        Status: "denied",
                        IsError: true,
                        PausedForApproval: false,
                        TaskId: taskId,
                        Step: deniedStep,
                        GrantId: recordedDeny.Id,
                        ErrorCode: "permission_denied",
                        ErrorMessage: $"User denied invoking '{toolName}' on '{providerLabel}'."));
            }

            var scopeKind = WorkFormatters.TryInferScopeKindFromDecision(approvalDecision) ?? WorkGrantScopeKind.Once;
            string allowScopePath = scopeKind is WorkGrantScopeKind.ProjectScope or WorkGrantScopeKind.Task
                ? providerScopePath
                : targetVirtualPath;

            var recordedAllow = _store.RecordConnectorWorkGrant(
                projectId: project.Id,
                capability: WorkCapability.Command,
                scopeKind: scopeKind,
                decision: WorkGrantDecision.Allow,
                virtualScopePath: allowScopePath,
                operationId: scopeKind == WorkGrantScopeKind.Once ? step.OperationId : null,
                taskId: taskId,
                stepId: step.Id,
                reason: $"Approved tool '{toolName}' on '{providerLabel}'.");
            explicitGrantId ??= recordedAllow.Id;
        }

        var effPolicy = policyOverride ?? _store.GetWorkExecutionPolicy(project.Id, threadId);

        // 3. Enforce PlanFirst gate if no explicit/prior grant is present and plan is not yet approved.
        if (effPolicy == WorkExecutionPolicy.PlanFirst &&
            string.IsNullOrWhiteSpace(explicitGrantId) &&
            !preCheck.Allowed &&
            !approvePlan &&
            !HasApprovedPlanForTask(taskId))
        {
            if (HasDeclinedPlanForTask(taskId))
            {
                var deniedPlanStep = _store.TransitionConnectorWorkStep(
                    stepId: step.Id,
                    status: WorkStepStatus.Denied,
                    outcomeSummary: "Plan approval denied by user decision.",
                    errorCode: "permission_denied",
                    historyEventKind: "plan_denied");

                return (
                    null,
                    null,
                    new ConnectorToolExecutionResult(
                        Status: "denied",
                        IsError: true,
                        PausedForApproval: false,
                        TaskId: taskId,
                        Step: deniedPlanStep,
                        ErrorCode: "permission_denied",
                        ErrorMessage: "User denied plan approval."));
            }

            var existingPlan = _store.ListWorkApprovals(taskId)
                .FirstOrDefault(static a => a.Status == WorkApprovalStatus.Pending && a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase));

            var planApproval = existingPlan ?? _store.CreateConnectorWorkApproval(
                projectId: project.Id,
                taskId: taskId,
                stepId: step.Id,
                requestIdKey: $"plan:{taskId}",
                kind: CodexApprovalKind.CommandExecution,
                commandOrTarget: $"{providerLabel}:{toolName}",
                grantRoot: _store.GetConnectorProjectGrantRoot(project.Id),
                reason: $"Approve Work plan before invoking '{toolName}' on '{providerLabel}'.",
                threadId: threadId);

            var awaitingStep = _store.TransitionConnectorWorkStep(
                stepId: step.Id,
                status: WorkStepStatus.AwaitingApproval,
                outcomeSummary: planApproval.Reason ?? "Awaiting Work plan approval.",
                historyEventKind: "connector_approval_pending",
                approvalOrGrantId: planApproval.Id);

            return (
                null,
                new ConnectorToolExecutionResult(
                    Status: "awaiting_approval",
                    IsError: false,
                    PausedForApproval: true,
                    TaskId: taskId,
                    Step: awaitingStep,
                    PendingApproval: planApproval),
                null);
        }

        // 4. Consume matching Once grant or verify ProjectScope grant.
        var grantCheck = _store.CheckAndConsumeConnectorWorkGrant(
            projectId: project.Id,
            capability: WorkCapability.Command,
            targetVirtualPath: targetVirtualPath,
            operationId: step.OperationId,
            explicitGrantId: explicitGrantId,
            taskId: taskId,
            stepId: step.Id,
            consumeOnce: true);

        if (grantCheck.Allowed)
            return (grantCheck.Grant?.Id, null, null);

        if (effPolicy == WorkExecutionPolicy.AutoWithinProjectScope ||
            (effPolicy == WorkExecutionPolicy.PlanFirst && (approvePlan || HasApprovedPlanForTask(taskId))))
        {
            var autoScope = effPolicy == WorkExecutionPolicy.AutoWithinProjectScope
                ? WorkGrantScopeKind.ProjectScope
                : WorkGrantScopeKind.Once;
            string autoPath = autoScope == WorkGrantScopeKind.ProjectScope ? providerScopePath : targetVirtualPath;

            var autoGrant = _store.RecordConnectorWorkGrant(
                projectId: project.Id,
                capability: WorkCapability.Command,
                scopeKind: autoScope,
                decision: WorkGrantDecision.Allow,
                virtualScopePath: autoPath,
                operationId: autoScope == WorkGrantScopeKind.Once ? step.OperationId : null,
                taskId: taskId,
                stepId: step.Id,
                reason: effPolicy == WorkExecutionPolicy.AutoWithinProjectScope
                    ? "Auto-within-project-scope connector tool grant."
                    : "Approved task plan connector tool grant.");

            if (autoScope == WorkGrantScopeKind.Once)
            {
                _ = _store.CheckAndConsumeConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Command,
                    targetVirtualPath: targetVirtualPath,
                    operationId: step.OperationId,
                    explicitGrantId: autoGrant.Id,
                    taskId: taskId,
                    stepId: step.Id,
                    consumeOnce: true);
            }

            return (autoGrant.Id, null, null);
        }

        // 5. AskBeforeEditsAndCommands: pause and record inline approval request.
        string reqIdKey = $"{requestPrefix}:{step.OperationId}";
        var existingPending = _store.ListWorkApprovals(taskId)
            .FirstOrDefault(a => a.Status == WorkApprovalStatus.Pending && string.Equals(a.RequestIdKey, reqIdKey, StringComparison.Ordinal));

        var pendingApproval = existingPending ?? _store.CreateConnectorWorkApproval(
            projectId: project.Id,
            taskId: taskId,
            stepId: step.Id,
            requestIdKey: reqIdKey,
            kind: CodexApprovalKind.CommandExecution,
            commandOrTarget: $"{providerLabel}:{toolName}",
            grantRoot: targetVirtualPath,
            reason: $"Approve invoking tool '{toolName}' on '{providerLabel}'.",
            threadId: threadId);

        var pausedStep = _store.RequireWorkStep(step.Id);
        return (
            null,
            new ConnectorToolExecutionResult(
                Status: "awaiting_approval",
                IsError: false,
                PausedForApproval: true,
                TaskId: taskId,
                Step: pausedStep,
                PendingApproval: pendingApproval),
            null);
    }

    private bool HasApprovedPlanForTask(string taskId) =>
        _store.ListWorkApprovals(taskId).Any(static a =>
            a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase) &&
            a.Status == WorkApprovalStatus.Resolved &&
            a.Decision is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession);

    private bool HasDeclinedPlanForTask(string taskId) =>
        _store.ListWorkApprovals(taskId)
            .Select(static (a, idx) => (Approval: a, Index: idx))
            .Where(static x => x.Approval.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static x => x.Approval.CreatedUtc)
            .ThenByDescending(static x => x.Index)
            .Select(static x => x.Approval)
            .FirstOrDefault() is { Status: WorkApprovalStatus.Resolved, Decision: CodexApprovalDecision.Decline };

    private InFlightOperationScope RegisterInFlightTaskOperation(string taskId, CancellationToken callerToken)
    {
        var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string opKey = Guid.NewGuid().ToString("N");
        var entry = new InFlightConnectorOperation(linkedCts, completion);

        var taskBag = _inFlightByTask.GetOrAdd(taskId, static _ => new ConcurrentDictionary<string, InFlightConnectorOperation>(StringComparer.Ordinal));
        taskBag[opKey] = entry;

        if (_cancelledTaskTimestamps.ContainsKey(taskId) ||
            _store.GetWorkTask(taskId)?.Status == WorkTaskStatus.Cancelled)
        {
            try { linkedCts.Cancel(); } catch { }
        }

        // Poll SQLite task status lightly while in-flight so WorkCoordinator.CancelTaskAsync(taskId) also cancels MCP calls immediately.
        var watcherCts = CancellationTokenSource.CreateLinkedTokenSource(linkedCts.Token);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!watcherCts.Token.IsCancellationRequested)
                {
                    await Task.Delay(50, watcherCts.Token).ConfigureAwait(false);
                    if (_cancelledTaskTimestamps.ContainsKey(taskId) ||
                        _store.GetWorkTask(taskId)?.Status == WorkTaskStatus.Cancelled)
                    {
                        try { linkedCts.Cancel(); } catch { }
                        break;
                    }
                }
            }
            catch
            {
            }
        });

        return new InFlightOperationScope(linkedCts, watcherCts, completion, () =>
        {
            if (_inFlightByTask.TryGetValue(taskId, out var bag))
            {
                bag.TryRemove(opKey, out _);
                if (bag.IsEmpty)
                    _inFlightByTask.TryRemove(taskId, out _);
            }
        });
    }

    private void TryMarkTaskCancelledIfRequested(string taskId, bool createdDedicatedTask)
    {
        try
        {
            if (createdDedicatedTask || _cancelledTaskTimestamps.ContainsKey(taskId))
            {
                var current = _store.GetWorkTask(taskId);
                if (current is not null && current.Status != WorkTaskStatus.Cancelled)
                {
                    _ = _store.SetWorkTaskStatus(taskId, WorkTaskStatus.Cancelled, "task_cancelled", "Cancelled connector tool operation.");
                }
            }
        }
        catch
        {
        }
    }

    private void TryUpdateDedicatedTaskTerminalStatus(string taskId, WorkTaskStatus status, string eventKind, string summary)
    {
        try
        {
            var current = _store.GetWorkTask(taskId);
            if (current is not null && current.Status != WorkTaskStatus.Cancelled)
            {
                _ = _store.SetWorkTaskStatus(taskId, status, eventKind, summary);
            }
        }
        catch
        {
        }
    }

    private static string EnsureUniqueSanitizedToolName(
        string baseName,
        Dictionary<string, ConnectorDynamicToolBinding> existing)
    {
        string candidate = ValidDynamicToolNameRegex().IsMatch(baseName)
            ? baseName
            : ConnectorFormatters.SanitizeToolIdentifier("mcp", "srv", baseName);

        if (!existing.ContainsKey(candidate))
            return candidate;

        for (int suffix = 2; suffix < 1000; suffix++)
        {
            string tag = $"_{suffix}";
            int maxPrefix = 64 - tag.Length;
            string trimmed = candidate.Length > maxPrefix ? candidate[..maxPrefix] : candidate;
            string numbered = $"{trimmed}{tag}";
            if (!existing.ContainsKey(numbered))
                return numbered;
        }

        return candidate;
    }

    private static string TruncateOneLine(string text, int maxChars)
    {
        string flat = (text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        return flat.Length <= maxChars ? flat : flat[..(maxChars - 3)] + "...";
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _coordinatorCancelRegistration?.Dispose(); } catch { }

        foreach (var (_, taskBag) in _inFlightByTask)
        {
            foreach (var (_, op) in taskBag)
            {
                try { op.Cts.Cancel(); } catch { }
            }
        }

        _inFlightByTask.Clear();
        _cancelledTaskTimestamps.Clear();

        try { await _mcpServers.DisposeAsync().ConfigureAwait(false); } catch { }
        try { await _plugins.DisposeAsync().ConfigureAwait(false); } catch { }
        try { _cloudConnector.Dispose(); } catch { }

        if (_ownsHttpClient)
        {
            try { _httpClient.Dispose(); } catch { }
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private sealed record InFlightConnectorOperation(
        CancellationTokenSource Cts,
        TaskCompletionSource Completion);

    private sealed class InFlightOperationScope(
        CancellationTokenSource linkedCts,
        CancellationTokenSource watcherCts,
        TaskCompletionSource completion,
        Action unregister) : IDisposable
    {
        private int _disposed;

        public CancellationToken Token => linkedCts.Token;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try { unregister(); } catch { }
            try { watcherCts.Cancel(); } catch { }
            completion.TrySetResult();
            try { watcherCts.Dispose(); } catch { }
            try { linkedCts.Dispose(); } catch { }
        }
    }
}
