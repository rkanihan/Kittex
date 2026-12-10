using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Kittex.Core;

namespace Kittex.Desktop;

public partial class MainWindow
{
    private readonly SemaphoreSlim _remoteControlGate = new(1, 1);
    private RemoteControlStore? _remoteControlStore;
    private RemoteControlSessionHost? _remoteControlHost;
    private KittexRemoteControlServer? _remoteControlServer;
    private RemoteControlWindow? _remoteControlWindow;

    internal KittexRemoteControlServer? RemoteControlServerForSelfCheck => _remoteControlServer;
    internal RemoteControlSessionHost? RemoteControlHostForSelfCheck => _remoteControlHost;
    internal RemoteControlWindow? RemoteControlWindowForSelfCheck => _remoteControlWindow;
    internal int? CustomRemoteControlPortForSelfCheck { get; set; }
    internal bool AllowRemoteLoopbackForSelfCheck { get; set; }

    internal async Task StartRemoteControlSubsystemInPhase2Async()
    {
        if (_closing)
            return;

        await _remoteControlGate.WaitAsync();
        try
        {
            if (_closing || _remoteControlServer is not null)
                return;

            await Task.Run(async () =>
            {
                if (_closing)
                    return;

                var secretBridge = new DelegateConnectorSecretStore(
                    readSecret: k => _credentialStore.ReadKey(k),
                    saveSecret: (k, v) => _credentialStore.SaveKey(k, v),
                    removeSecret: k => _credentialStore.RemoveKey(k),
                    hasSecret: k => _credentialStore.HasKey(k));

                var controlStore = new RemoteControlStore(
                    hostOrRemoteProfileDirectory: _profileDirectory,
                    mirrorSecretStore: secretBridge);

                // Strictly lazy: session stores (_remoteChatStore / _remoteWorkspaceStore) stay uninitialized
                // on startup until a peer 44.64.0.24 request arrives or RemoteControlWindow is opened.
                var host = new RemoteControlSessionHost(
                    hostProfileDirectory: _profileDirectory,
                    controlStore: controlStore,
                    secretStore: secretBridge,
                    getHostConnections: ReadHostConnectionsSnapshotForRemote,
                    getHostProjects: ReadHostProjectsSnapshotForRemote,
                    readHostApiKey: ReadHostApiKeyForRemote,
                    httpClient: _http,
                    documentWorker: null,
                    getHostMcpServers: ReadHostMcpServersSnapshotForRemote,
                    getHostProjectMcpBindings: ReadHostProjectMcpBindingsForRemote,
                    getHostPlugins: ReadHostPluginsSnapshotForRemote,
                    getHostProjectPluginBindings: ReadHostProjectPluginBindingsForRemote,
                    getHostModelCatalogs: ReadHostModelCatalogsSnapshotForRemote);

                int configuredPort = CustomRemoteControlPortForSelfCheck ?? controlStore.GetSettings().Port;
                var serverOptions = new RemoteControlServerOptions
                {
                    Port = configuredPort,
                    AllowLoopbackForTests = AllowRemoteLoopbackForSelfCheck
                };

                var server = new KittexRemoteControlServer(
                    sessionHost: host,
                    certificateManager: controlStore.CertificateManager,
                    options: serverOptions);

                _remoteControlStore = controlStore;
                _remoteControlHost = host;
                _remoteControlServer = server;

                try
                {
                    await server.StartAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Non-fatal: RemoteControlServer records fault/port-in-use state without blocking desktop startup.
                }
            });
        }
        catch (Exception)
        {
            // Keep desktop startup resilient even if local profile directory or DPAPI is unavailable.
        }
        finally
        {
            _remoteControlGate.Release();
        }
    }

    private void OpenRemoteSessionsClicked(object? sender, RoutedEventArgs e)
    {
        if (!_ready || _closing)
            return;

        _ = OpenRemoteControlWindowAsync(showWindow: true);
    }

    internal async Task<RemoteControlWindow?> OpenRemoteControlWindowAsync(bool showWindow = true)
    {
        if (_closing)
            return null;

        if (_remoteControlHost is null)
        {
            await StartRemoteControlSubsystemInPhase2Async();
        }

        if (_closing || _remoteControlHost is null)
            return null;

        if (_remoteControlWindow is { } existing)
        {
            await existing.RefreshNowForSelfCheckAsync();
            if (showWindow && existing.IsVisible)
            {
                existing.Activate();
            }
            return existing;
        }

        var remoteWin = new RemoteControlWindow(
            sessionHost: _remoteControlHost,
            server: _remoteControlServer,
            getAllHostProjects: ReadHostProjectsSnapshotForRemote,
            onClosedFocusRestore: OnRemoteControlWindowClosed);

        _remoteControlWindow = remoteWin;

        if (showWindow && IsVisible)
        {
            if (Position.X <= -10000 && Position.Y <= -10000)
            {
                remoteWin.ShowInTaskbar = false;
                remoteWin.ShowActivated = false;
                remoteWin.WindowStartupLocation = WindowStartupLocation.Manual;
                remoteWin.Position = new PixelPoint(-24000, -24000);
            }

            remoteWin.Show(this);
        }
        else
        {
            remoteWin.ForceLayoutForSelfCheck(1040, 700);
        }

        return remoteWin;
    }

    private void OnRemoteControlWindowClosed()
    {
        _remoteControlWindow = null;
        if (_closing || !IsVisible)
            return;

        if (RemoteControlRailButton is { IsVisible: true, IsEnabled: true, Focusable: true })
        {
            RemoteControlRailButton.Focus();
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closing && IsVisible && RemoteControlRailButton is { IsVisible: true, IsEnabled: true, Focusable: true })
                {
                    RemoteControlRailButton.Focus();
                }
            }, DispatcherPriority.Input);
        }
    }

    private async Task DisposeRemoteControlSubsystemAsync()
    {
        if (_remoteControlWindow is { } openWin)
        {
            _remoteControlWindow = null;
            try
            {
                if (Dispatcher.UIThread.CheckAccess())
                    openWin.Close();
                else
                    await Dispatcher.UIThread.InvokeAsync(openWin.Close);
            }
            catch (Exception)
            {
            }
        }

        await _remoteControlGate.WaitAsync();
        KittexRemoteControlServer? server;
        RemoteControlSessionHost? host;
        RemoteControlStore? store;
        try
        {
            server = _remoteControlServer;
            host = _remoteControlHost;
            store = _remoteControlStore;

            _remoteControlServer = null;
            _remoteControlHost = null;
            _remoteControlStore = null;
        }
        finally
        {
            _remoteControlGate.Release();
        }

        if (server is not null)
        {
            try
            {
                await server.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }

        if (host is not null)
        {
            try
            {
                await host.DisposeAsync();
            }
            catch (Exception)
            {
            }
        }

        try
        {
            store?.Dispose();
        }
        catch (Exception)
        {
        }
    }

    // ==================== Thread-Safe Host Bridge Readers ====================

    private T ReadHostStoresThreadSafe<T>(Func<ChatStore?, WorkspaceStore?, T> reader, T fallback)
    {
        if (_closing)
            return fallback;

        bool acquired = false;
        try
        {
            acquired = _storageGate.Wait(TimeSpan.FromSeconds(5));
            if (!acquired || _closing)
                return fallback;

            return reader(_store, _workspaceStore);
        }
        catch (Exception)
        {
            return fallback;
        }
        finally
        {
            if (acquired)
                _storageGate.Release();
        }
    }

    private IReadOnlyList<ChatConnection> ReadHostConnectionsSnapshotForRemote() =>
        ReadHostStoresThreadSafe(
            static (chat, _) => chat?.ListConnections() ?? [],
            fallback: []);

    private IReadOnlyDictionary<string, ConnectionModelCatalogRecord> ReadHostModelCatalogsSnapshotForRemote() =>
        ReadHostStoresThreadSafe(
            static (chat, _) => chat?.ListConnectionModelCatalogs() ?? new Dictionary<string, ConnectionModelCatalogRecord>(StringComparer.Ordinal),
            fallback: new Dictionary<string, ConnectionModelCatalogRecord>(StringComparer.Ordinal));

    private IReadOnlyList<WorkspaceProject> ReadHostProjectsSnapshotForRemote() =>
        ReadHostStoresThreadSafe(
            static (_, ws) => ws?.ListProjects() ?? [],
            fallback: []);

    private string? ReadHostApiKeyForRemote(string connectionId)
    {
        if (_closing || string.IsNullOrWhiteSpace(connectionId))
            return null;

        try
        {
            return _credentialStore.ReadKey(connectionId.Trim());
        }
        catch (Exception)
        {
            return null;
        }
    }

    private IReadOnlyList<McpServerRecord> ReadHostMcpServersSnapshotForRemote() =>
        ReadHostStoresThreadSafe(
            static (_, ws) => ws?.ListMcpServers() ?? [],
            fallback: []);

    private IReadOnlyList<ProjectMcpBindingRecord> ReadHostProjectMcpBindingsForRemote(string projectId) =>
        string.IsNullOrWhiteSpace(projectId)
            ? []
            : ReadHostStoresThreadSafe(
                (_, ws) => ws?.ListProjectMcpBindings(projectId) ?? [],
                fallback: []);

    private IReadOnlyList<PluginRegistrationRecord> ReadHostPluginsSnapshotForRemote() =>
        ReadHostStoresThreadSafe(
            static (_, ws) => ws?.ListPluginRegistrations() ?? [],
            fallback: []);

    private IReadOnlyList<ProjectPluginBindingRecord> ReadHostProjectPluginBindingsForRemote(string projectId) =>
        string.IsNullOrWhiteSpace(projectId)
            ? []
            : ReadHostStoresThreadSafe(
                (_, ws) => ws?.ListProjectPluginBindings(projectId) ?? [],
                fallback: []);
}
