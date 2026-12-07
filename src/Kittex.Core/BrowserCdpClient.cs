using System.Buffers;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed class LaunchedBrowserProcess : IDisposable
{
    private IntPtr _jobHandle;
    private int _disposed;

    public LaunchedBrowserProcess(
        Process process,
        IntPtr jobHandle,
        string executablePath,
        string userDataDirectory,
        string endpointBaseUrl,
        int port,
        string browserVersion)
    {
        ArgumentNullException.ThrowIfNull(process);
        Process = process;
        _jobHandle = jobHandle;
        ExecutablePath = executablePath ?? "";
        UserDataDirectory = userDataDirectory ?? "";
        EndpointBaseUrl = endpointBaseUrl ?? "";
        Port = port;
        BrowserVersion = browserVersion ?? "";
    }

    public Process Process { get; }

    public IntPtr JobHandle => Volatile.Read(ref _jobHandle);

    public string ExecutablePath { get; }

    public string UserDataDirectory { get; }

    public string EndpointBaseUrl { get; }

    public int Port { get; }

    public string BrowserVersion { get; }

    public int? Pid
    {
        get
        {
            try
            {
                return Process.Id;
            }
            catch
            {
                return null;
            }
        }
    }

    public bool IsAlive
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0)
                return false;

            try
            {
                return !Process.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    public void Terminate()
    {
        IntPtr job = Interlocked.Exchange(ref _jobHandle, IntPtr.Zero);
        HostProcessContainment.KillProcessTreeBestEffort(Process, job);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        Terminate();
        try
        {
            Process.Dispose();
        }
        catch
        {
        }
    }
}

public sealed class BrowserCdpClient : IBrowserCdpTransport
{
    public const int MaxCdpMessageBytes = 16 * 1024 * 1024;
    public const int DefaultStartupReadyTimeoutMs = 8_000;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions CdpWireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pendingCommands = new();

    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _receiveLoopCts;
    private Task? _receiveLoopTask;
    private string? _connectedWsUrl;
    private int _nextCommandId;
    private int _disposed;

    public BrowserCdpClient(HttpClient? httpClient = null)
    {
        if (httpClient is null)
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(5)
            };
            _httpClient = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    public bool IsConnected =>
        Volatile.Read(ref _disposed) == 0 &&
        _webSocket is { State: WebSocketState.Open };

    public string? ConnectedWebSocketUrl => _connectedWsUrl;

    // ==================== Loopback Security Guard ====================

    public static bool IsLoopbackHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) &&
        (string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase));

    public static Uri ValidateAndNormalizeLoopbackHttpEndpoint(string rawEndpoint)
    {
        if (string.IsNullOrWhiteSpace(rawEndpoint))
            throw new WorkspaceValidationException("invalid_argument", "Browser CDP endpoint URL is required.");

        string trimmed = rawEndpoint.Trim();
        if (trimmed.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Browser CDP endpoint URL contains invalid characters.");

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "http://" + trimmed;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new WorkspaceValidationException("invalid_argument", $"Invalid browser CDP endpoint URL '{rawEndpoint}'.");

        if (!string.IsNullOrEmpty(uri.UserInfo) || !IsLoopbackHost(uri.Host))
        {
            throw new WorkspaceValidationException(
                "cdp_non_loopback_refused",
                $"Refusing non-loopback CDP endpoint '{rawEndpoint}'. Only 127.0.0.1 and localhost are permitted.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Unsupported CDP HTTP endpoint scheme '{uri.Scheme}'. Expected 'http://127.0.0.1:<port>' or 'http://localhost:<port>'.");
        }

        if (uri.Port is < 1 or > 65535)
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Browser CDP endpoint '{rawEndpoint}' must specify a valid TCP port (1-65535).");
        }

        string normalizedHost = uri.Host.ToLowerInvariant();
        return new Uri(string.Create(CultureInfo.InvariantCulture, $"http://{normalizedHost}:{uri.Port}"));
    }

    public static Uri ValidateAndNormalizeLoopbackWsEndpoint(string rawWsUrl)
    {
        if (string.IsNullOrWhiteSpace(rawWsUrl))
            throw new WorkspaceValidationException("invalid_argument", "Browser CDP WebSocket debugger URL is required.");

        string trimmed = rawWsUrl.Trim();
        if (trimmed.AsSpan().IndexOfAny('\0', '\r', '\n') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Browser CDP WebSocket URL contains invalid characters.");

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new WorkspaceValidationException("invalid_argument", $"Invalid browser CDP WebSocket URL '{rawWsUrl}'.");

        if (!string.IsNullOrEmpty(uri.UserInfo) || !IsLoopbackHost(uri.Host))
        {
            throw new WorkspaceValidationException(
                "cdp_non_loopback_refused",
                $"Refusing non-loopback CDP WebSocket endpoint '{rawWsUrl}'. Only 127.0.0.1 and localhost are permitted.");
        }

        if (!string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Unsupported CDP WebSocket scheme '{uri.Scheme}'. Expected 'ws://127.0.0.1:<port>/...' or 'ws://localhost:<port>/...'.");
        }

        if (uri.Port is < 1 or > 65535)
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Browser CDP WebSocket URL '{rawWsUrl}' must specify a valid TCP port (1-65535).");
        }

        return uri;
    }

    // ==================== Browser Discovery & Launch ====================

    public static string? TryDiscoverChromiumExecutable(string? explicitExecutablePath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitExecutablePath))
        {
            string cleaned = WorkspaceStore.StripSurroundingQuotes(explicitExecutablePath);
            if (string.IsNullOrWhiteSpace(cleaned))
                throw new WorkspaceValidationException("invalid_argument", "Explicit browser executable path cannot be empty.");

            string fullExplicit = Path.GetFullPath(cleaned);
            if (File.Exists(fullExplicit))
                return fullExplicit;

            throw new WorkspaceNotFoundException(
                "browser_executable_not_found",
                $"Specified Chromium/Edge executable '{fullExplicit}' was not found.");
        }

        var candidates = new List<string>(8);

        void AddCandidate(string? baseDir, string rel1, string rel2, string rel3, string exe)
        {
            if (!string.IsNullOrWhiteSpace(baseDir))
            {
                candidates.Add(Path.Combine(baseDir.Trim(), rel1, rel2, rel3, exe));
            }
        }

        // Exact discovery priority per SPEC.md §4.1:
        // 1. %ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe
        // 2. %ProgramFiles%\Microsoft\Edge\Application\msedge.exe
        // 3. %LocalAppData%\Microsoft\Edge\Application\msedge.exe
        // 4. %ProgramFiles%\Google\Chrome\Application\chrome.exe
        // 5. %LocalAppData%\Google\Chrome\Application\chrome.exe
        string pfX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string? envPfX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");
        string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string? envPfW6432 = Environment.GetEnvironmentVariable("ProgramW6432");
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        AddCandidate(pfX86, "Microsoft", "Edge", "Application", "msedge.exe");
        AddCandidate(envPfX86, "Microsoft", "Edge", "Application", "msedge.exe");
        AddCandidate(pf64, "Microsoft", "Edge", "Application", "msedge.exe");
        AddCandidate(envPfW6432, "Microsoft", "Edge", "Application", "msedge.exe");
        AddCandidate(localAppData, "Microsoft", "Edge", "Application", "msedge.exe");

        AddCandidate(pf64, "Google", "Chrome", "Application", "chrome.exe");
        AddCandidate(envPfW6432, "Google", "Chrome", "Application", "chrome.exe");
        AddCandidate(pfX86, "Google", "Chrome", "Application", "chrome.exe");
        AddCandidate(localAppData, "Google", "Chrome", "Application", "chrome.exe");

        foreach (string candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate))
                    return Path.GetFullPath(candidate);
            }
            catch
            {
            }
        }

        return null;
    }

    public static int ReserveEphemeralLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public static async Task<LaunchedBrowserProcess> LaunchDedicatedBrowserProcessAsync(
        string storeProfileDirectory,
        string profileName,
        string? explicitExecutablePath = null,
        int? explicitPort = null,
        bool headless = false,
        string? userDataDirOverride = null,
        int readyTimeoutMs = DefaultStartupReadyTimeoutMs,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(storeProfileDirectory))
            throw new WorkspaceValidationException("invalid_argument", "Store profile directory is required to launch a dedicated browser profile.");

        ct.ThrowIfCancellationRequested();

        string? executablePath = TryDiscoverChromiumExecutable(explicitExecutablePath);
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            throw new WorkspaceNotFoundException(
                "browser_not_found",
                "Could not discover a local Microsoft Edge or Google Chrome installation for CDP browser control.");
        }

        string safeProfileId = ConnectorFormatters.SanitizeSlug(profileName, "default");
        string userDataDir = !string.IsNullOrWhiteSpace(userDataDirOverride)
            ? Path.GetFullPath(userDataDirOverride.Trim())
            : Path.GetFullPath(Path.Combine(storeProfileDirectory.Trim(), "browser-profiles", safeProfileId));

        Directory.CreateDirectory(userDataDir);

        int port = explicitPort is > 0 ? explicitPort.Value : ReserveEphemeralLoopbackPort();
        if (port is < 1 or > 65535)
            throw new WorkspaceValidationException("invalid_argument", $"Invalid CDP port '{port}'.");

        string endpointBaseUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}");

        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            CreateNoWindow = headless,
            WorkingDirectory = userDataDir
        };

        psi.ArgumentList.Add($"--user-data-dir={userDataDir}");
        psi.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"--remote-debugging-port={port}"));
        psi.ArgumentList.Add("--remote-allow-origins=*");
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        psi.ArgumentList.Add("--disable-features=msEdgeSidebarV2,msHub");
        psi.ArgumentList.Add("--disable-background-mode");
        if (headless)
        {
            psi.ArgumentList.Add("--headless=new");
            psi.ArgumentList.Add("--disable-gpu");
        }
        psi.ArgumentList.Add("--new-window");
        psi.ArgumentList.Add("about:blank");

        Process proc;
        try
        {
            proc = Process.Start(psi)
                ?? throw new WorkspaceValidationException("browser_launch_failed", $"Failed to start browser process '{executablePath}'.");
        }
        catch (Win32Exception ex)
        {
            throw new WorkspaceValidationException(
                "browser_launch_failed",
                $"Failed to launch Chromium/Edge executable '{executablePath}': {ex.Message}",
                ex);
        }

        // Omit maxMemoryBytes for Chromium/Edge multi-process sandbox & GPU pools per SPEC.md §4.1
        IntPtr jobHandle = HostProcessContainment.TryAssignKillOnCloseJob(proc, maxMemoryBytes: null);
        var launched = new LaunchedBrowserProcess(proc, jobHandle, executablePath, userDataDir, endpointBaseUrl, port, "");

        try
        {
            string browserVersion = await PollForCdpVersionReadyAsync(endpointBaseUrl, proc, Math.Clamp(readyTimeoutMs, 500, 30_000), ct)
                .ConfigureAwait(false);
            return new LaunchedBrowserProcess(proc, jobHandle, executablePath, userDataDir, endpointBaseUrl, port, browserVersion);
        }
        catch
        {
            launched.Dispose();
            throw;
        }
    }

    private static async Task<string> PollForCdpVersionReadyAsync(
        string endpointBaseUrl,
        Process browserProcess,
        int timeoutMs,
        CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromMilliseconds(500)
        };
        using var pollHttp = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMilliseconds(1200)
        };

        var sw = Stopwatch.StartNew();
        string versionUrl = $"{endpointBaseUrl}/json/version";
        Exception? lastException = null;

        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                using var response = await pollHttp.GetAsync(versionUrl, ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(json);
                    string browserName = doc.RootElement.TryGetProperty("Browser", out var bProp) && bProp.ValueKind == JsonValueKind.String
                        ? bProp.GetString() ?? "Chromium"
                        : "Chromium";
                    return browserName;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastException = ex;
            }

            bool exited = false;
            int exitCode = 0;
            try
            {
                if (browserProcess.HasExited)
                {
                    exited = true;
                    exitCode = browserProcess.ExitCode;
                }
            }
            catch
            {
            }

            if (exited)
            {
                throw new WorkspaceValidationException(
                    "browser_launch_failed",
                    $"Browser process exited (code {exitCode}) before CDP endpoint '{endpointBaseUrl}' became ready.",
                    lastException);
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        throw new WorkspaceValidationException(
            "browser_cdp_timeout",
            $"Timed out after {timeoutMs} ms waiting for CDP endpoint '{versionUrl}' to accept connections.",
            lastException);
    }

    // ==================== HTTP Target Management (IBrowserCdpTransport) ====================

    public async Task<string> GetBrowserVersionAsync(string endpointBaseUrl, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var baseUri = ValidateAndNormalizeLoopbackHttpEndpoint(endpointBaseUrl);
        var versionUri = new Uri(baseUri, "/json/version");

        using var response = await SendHttpProtectedAsync(HttpMethod.Get, versionUri, ct).ConfigureAwait(false);
        EnsureCdpHttpSuccess(response, versionUri);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("Browser", out var bProp) && bProp.ValueKind == JsonValueKind.String)
            return bProp.GetString() ?? "Chromium";

        return "Chromium";
    }

    public async Task<IReadOnlyList<BrowserTabInfo>> ListTabsAsync(string endpointBaseUrl, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var baseUri = ValidateAndNormalizeLoopbackHttpEndpoint(endpointBaseUrl);
        var listUri = new Uri(baseUri, "/json/list");

        using var response = await SendHttpProtectedAsync(HttpMethod.Get, listUri, ct).ConfigureAwait(false);
        EnsureCdpHttpSuccess(response, listUri);
        string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            return [];

        var pageTabs = new List<BrowserTabInfo>();
        var fallbackTargets = new List<BrowserTabInfo>();
        string? connectedWs = _connectedWsUrl;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            string? targetType = GetJsonString(item, "type");
            var parsed = ParseTabInfoElement(item, isActive: false);
            if (string.IsNullOrWhiteSpace(parsed.TabId))
                continue;

            if (!string.IsNullOrWhiteSpace(parsed.WebSocketDebuggerUrl))
            {
                _ = ValidateAndNormalizeLoopbackWsEndpoint(parsed.WebSocketDebuggerUrl);
            }

            if (string.IsNullOrWhiteSpace(targetType) ||
                string.Equals(targetType, "page", StringComparison.OrdinalIgnoreCase))
            {
                pageTabs.Add(parsed);
            }
            else if (!string.IsNullOrWhiteSpace(parsed.WebSocketDebuggerUrl))
            {
                fallbackTargets.Add(parsed);
            }
        }

        var chosen = pageTabs.Count > 0 ? pageTabs : fallbackTargets;
        if (chosen.Count == 0)
            return [];

        int activeIdx = 0;
        if (!string.IsNullOrWhiteSpace(connectedWs))
        {
            int matched = chosen.FindIndex(t => string.Equals(t.WebSocketDebuggerUrl, connectedWs, StringComparison.OrdinalIgnoreCase));
            if (matched >= 0)
                activeIdx = matched;
        }

        var normalized = new List<BrowserTabInfo>(chosen.Count);
        for (int i = 0; i < chosen.Count; i++)
        {
            normalized.Add(chosen[i] with { IsActive = i == activeIdx });
        }

        return normalized;
    }

    public async Task<BrowserTabInfo> OpenNewTabAsync(string endpointBaseUrl, string? url, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var baseUri = ValidateAndNormalizeLoopbackHttpEndpoint(endpointBaseUrl);
        string targetUrl = string.IsNullOrWhiteSpace(url) ? "about:blank" : url.Trim();
        string relativeQuery = $"/json/new?{Uri.EscapeDataString(targetUrl)}";
        var newTabUri = new Uri(baseUri, relativeQuery);

        // Modern Chromium/Edge v111+ requires PUT /json/new?<encodedUrl>; fall back to GET only on 404/405.
        HttpResponseMessage response = await SendHttpProtectedAsync(HttpMethod.Put, newTabUri, ct).ConfigureAwait(false);
        try
        {
            if (response.StatusCode is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound)
            {
                response.Dispose();
                response = await SendHttpProtectedAsync(HttpMethod.Get, newTabUri, ct).ConfigureAwait(false);
            }

            EnsureCdpHttpSuccess(response, newTabUri);
            string body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var tab = ParseTabInfoElement(doc.RootElement, isActive: true);
            if (!string.IsNullOrWhiteSpace(tab.WebSocketDebuggerUrl))
            {
                _ = ValidateAndNormalizeLoopbackWsEndpoint(tab.WebSocketDebuggerUrl);
            }

            return tab;
        }
        finally
        {
            response.Dispose();
        }
    }

    public async Task ActivateTabAsync(string endpointBaseUrl, string tabId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(tabId))
            throw new WorkspaceValidationException("invalid_argument", "Browser tab ID is required.");

        var baseUri = ValidateAndNormalizeLoopbackHttpEndpoint(endpointBaseUrl);
        var activateUri = new Uri(baseUri, $"/json/activate/{Uri.EscapeDataString(tabId.Trim())}");

        HttpResponseMessage response = await SendHttpProtectedAsync(HttpMethod.Get, activateUri, ct).ConfigureAwait(false);
        try
        {
            if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                response.Dispose();
                response = await SendHttpProtectedAsync(HttpMethod.Put, activateUri, ct).ConfigureAwait(false);
            }

            EnsureCdpHttpSuccess(response, activateUri);
        }
        finally
        {
            response.Dispose();
        }
    }

    public async Task CloseTabAsync(string endpointBaseUrl, string tabId, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(tabId))
            throw new WorkspaceValidationException("invalid_argument", "Browser tab ID is required.");

        var baseUri = ValidateAndNormalizeLoopbackHttpEndpoint(endpointBaseUrl);
        var closeUri = new Uri(baseUri, $"/json/close/{Uri.EscapeDataString(tabId.Trim())}");

        HttpResponseMessage response = await SendHttpProtectedAsync(HttpMethod.Get, closeUri, ct).ConfigureAwait(false);
        try
        {
            if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
            {
                response.Dispose();
                response = await SendHttpProtectedAsync(HttpMethod.Put, closeUri, ct).ConfigureAwait(false);
            }

            EnsureCdpHttpSuccess(response, closeUri);
        }
        finally
        {
            response.Dispose();
        }
    }

    // ==================== Multiplexed WebSocket JSON-RPC ====================

    public async Task ConnectTabWebSocketAsync(string webSocketDebuggerUrl, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        var wsUri = ValidateAndNormalizeLoopbackWsEndpoint(webSocketDebuggerUrl);

        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (_webSocket is { State: WebSocketState.Open } &&
                string.Equals(_connectedWsUrl, wsUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await DisconnectWebSocketInternalAsync().ConfigureAwait(false);

            var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            try
            {
                await socket.ConnectAsync(wsUri, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                socket.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                socket.Dispose();
                throw new WorkspaceValidationException(
                    "cdp_websocket_connect_failed",
                    $"Failed to connect to CDP WebSocket '{wsUri}': {ex.Message}",
                    ex);
            }

            var loopCts = new CancellationTokenSource();
            _webSocket = socket;
            _connectedWsUrl = wsUri.AbsoluteUri;
            _receiveLoopCts = loopCts;
            _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(socket, loopCts.Token), CancellationToken.None);
        }
        finally
        {
            _connectGate.Release();
        }

        // Enable core CDP domains immediately upon tab attachment
        _ = await SendCdpCommandAsync("Page.enable", null, ct).ConfigureAwait(false);
        _ = await SendCdpCommandAsync("Runtime.enable", null, ct).ConfigureAwait(false);
        _ = await SendCdpCommandAsync("DOM.enable", null, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> SendCdpCommandAsync(string method, object? parameters, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(method))
            throw new WorkspaceValidationException("invalid_argument", "CDP method name is required.");

        var socket = _webSocket;
        if (socket is not { State: WebSocketState.Open })
        {
            throw new WorkspaceValidationException(
                "cdp_not_connected",
                $"Cannot send CDP command '{method}' because no active tab WebSocket is connected.");
        }

        ct.ThrowIfCancellationRequested();

        int id = Interlocked.Increment(ref _nextCommandId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingCommands[id] = tcs;

        try
        {
            byte[] payloadBytes = SerializeCdpRequest(id, method.Trim(), parameters);
            if (payloadBytes.Length > MaxCdpMessageBytes)
            {
                throw new WorkspaceValidationException(
                    "cdp_payload_too_large",
                    $"Outbound CDP request '{method}' ({payloadBytes.Length} bytes) exceeds 16 MiB limit.");
            }

            await _sendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (socket.State != WebSocketState.Open)
                {
                    throw new WorkspaceValidationException(
                        "cdp_not_connected",
                        $"CDP WebSocket closed before sending '{method}'.");
                }

                await socket.SendAsync(payloadBytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }

            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _pendingCommands.TryRemove(id, out _);
        }
    }

    // ==================== Cancellable Character-by-Character Input ====================

    public Task<int> TypeTextOverCdpAsync(
        string text,
        Func<bool>? shouldAbortBeforeChar = null,
        CancellationToken ct = default) =>
        TypeTextOverCdpAsync(this, text, shouldAbortBeforeChar, ct);

    public static async Task<int> TypeTextOverCdpAsync(
        IBrowserCdpTransport transport,
        string text,
        Func<bool>? shouldAbortBeforeChar = null,
        CancellationToken ct = default)
    {
        var (typedCount, _) = await TypeTextOverCdpDetailedAsync(
            transport,
            text,
            shouldAbortBeforeChar is null ? null : () => shouldAbortBeforeChar() ? "aborted" : null,
            ct).ConfigureAwait(false);
        return typedCount;
    }

    public static async Task<(int TypedCount, string? AbortReason)> TypeTextOverCdpDetailedAsync(
        IBrowserCdpTransport transport,
        string text,
        Func<string?>? checkAbortReasonBeforeChar,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        if (string.IsNullOrEmpty(text))
            return (0, null);

        int typedCount = 0;
        for (int i = 0; i < text.Length; i++)
        {
            // Check cancellation & takeover/stop state BEFORE every single character
            ct.ThrowIfCancellationRequested();
            if (checkAbortReasonBeforeChar is not null)
            {
                string? abortReason = checkAbortReasonBeforeChar();
                if (!string.IsNullOrEmpty(abortReason))
                {
                    return (typedCount, abortReason);
                }
            }

            char ch = text[i];
            if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                continue;
            }

            if (ch is '\n' or '\r')
            {
                _ = await transport.SendCdpCommandAsync(
                    "Input.dispatchKeyEvent",
                    new
                    {
                        type = "keyDown",
                        key = "Enter",
                        code = "Enter",
                        windowsVirtualKeyCode = 13,
                        nativeVirtualKeyCode = 13,
                        text = "\r",
                        unmodifiedText = "\r"
                    },
                    ct).ConfigureAwait(false);

                _ = await transport.SendCdpCommandAsync(
                    "Input.dispatchKeyEvent",
                    new
                    {
                        type = "keyUp",
                        key = "Enter",
                        code = "Enter",
                        windowsVirtualKeyCode = 13,
                        nativeVirtualKeyCode = 13
                    },
                    ct).ConfigureAwait(false);
            }
            else
            {
                string charStr = ch.ToString();
                _ = await transport.SendCdpCommandAsync(
                    "Input.dispatchKeyEvent",
                    new
                    {
                        type = "keyDown",
                        key = charStr,
                        text = charStr,
                        unmodifiedText = charStr
                    },
                    ct).ConfigureAwait(false);

                _ = await transport.SendCdpCommandAsync(
                    "Input.dispatchKeyEvent",
                    new
                    {
                        type = "keyUp",
                        key = charStr
                    },
                    ct).ConfigureAwait(false);
            }

            typedCount++;
        }

        return (typedCount, null);
    }

    // ==================== Receive Loop & Cleanup ====================

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken loopCt)
    {
        byte[] chunkBuffer = ArrayPool<byte>.Shared.Rent(65_536);
        using var messageBuffer = new MemoryStream(65_536);
        Exception? fault = null;

        try
        {
            while (!loopCt.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                messageBuffer.SetLength(0);
                WebSocketReceiveResult result;

                do
                {
                    result = await socket.ReceiveAsync(chunkBuffer, loopCt).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        return;
                    }

                    if (result.Count > 0)
                    {
                        if (messageBuffer.Length + result.Count > MaxCdpMessageBytes)
                        {
                            throw new WorkspaceValidationException(
                                "cdp_payload_too_large",
                                $"Inbound CDP WebSocket frame exceeded {MaxCdpMessageBytes} bytes (16 MiB).");
                        }

                        messageBuffer.Write(chunkBuffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text && messageBuffer.Length > 0)
                {
                    if (messageBuffer.TryGetBuffer(out ArraySegment<byte> seg))
                    {
                        DispatchInboundCdpFrame(seg.AsSpan());
                    }
                    else
                    {
                        DispatchInboundCdpFrame(messageBuffer.ToArray());
                    }
                }
            }
        }
        catch (OperationCanceledException) when (loopCt.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            fault = ex;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunkBuffer);
            FailAllPendingCommands(fault);
        }
    }

    private void DispatchInboundCdpFrame(ReadOnlySpan<byte> utf8Json)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8Json.ToArray());
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            if (!root.TryGetProperty("id", out var idProp) || !idProp.TryGetInt32(out int id))
            {
                // CDP asynchronous event notification (e.g. Page.loadEventFired)
                return;
            }

            if (!_pendingCommands.TryRemove(id, out var tcs))
                return;

            if (root.TryGetProperty("error", out var errorProp) && errorProp.ValueKind == JsonValueKind.Object)
            {
                string errMsg = GetJsonString(errorProp, "message") ?? "CDP command failed.";
                string? errData = GetJsonString(errorProp, "data");
                string fullMsg = string.IsNullOrWhiteSpace(errData) ? errMsg : $"{errMsg} ({errData})";
                tcs.TrySetException(new WorkspaceValidationException("cdp_command_failed", fullMsg));
                return;
            }

            if (root.TryGetProperty("result", out var resultProp))
            {
                tcs.TrySetResult(resultProp.Clone());
            }
            else
            {
                using var emptyDoc = JsonDocument.Parse("{}");
                tcs.TrySetResult(emptyDoc.RootElement.Clone());
            }
        }
    }

    private void FailAllPendingCommands(Exception? cause)
    {
        var ex = cause as WorkspaceException
            ?? new WorkspaceValidationException(
                "cdp_connection_closed",
                cause is not null
                    ? $"CDP WebSocket connection closed unexpectedly: {cause.Message}"
                    : "CDP WebSocket connection closed.",
                cause);

        foreach (var (id, _) in _pendingCommands)
        {
            if (_pendingCommands.TryRemove(id, out var tcs))
            {
                tcs.TrySetException(ex);
            }
        }
    }

    private async Task DisconnectWebSocketInternalAsync()
    {
        var loopCts = Interlocked.Exchange(ref _receiveLoopCts, null);
        var socket = Interlocked.Exchange(ref _webSocket, null);
        var loopTask = Interlocked.Exchange(ref _receiveLoopTask, null);
        _connectedWsUrl = null;

        if (loopCts is not null)
        {
            try
            {
                await loopCts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (socket is not null)
        {
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closing", closeCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
            finally
            {
                socket.Dispose();
            }
        }

        if (loopTask is not null)
        {
            try
            {
                await loopTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        loopCts?.Dispose();
        FailAllPendingCommands(null);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await DisconnectWebSocketInternalAsync().ConfigureAwait(false);

        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        _connectGate.Dispose();
        _sendGate.Dispose();
    }

    // ==================== Private Helpers ====================

    private async Task<HttpResponseMessage> SendHttpProtectedAsync(HttpMethod method, Uri uri, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, uri);
        try
        {
            return await _httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException(
                "cdp_endpoint_unreachable",
                $"Failed to reach loopback CDP endpoint '{uri.GetLeftPart(UriPartial.Authority)}': {ex.Message}",
                ex);
        }
    }

    private static void EnsureCdpHttpSuccess(HttpResponseMessage response, Uri uri)
    {
        if (response.IsSuccessStatusCode)
            return;

        throw new WorkspaceValidationException(
            "cdp_http_error",
            $"CDP endpoint '{uri.PathAndQuery}' returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
    }

    private static byte[] SerializeCdpRequest(int id, string method, object? parameters)
    {
        using var ms = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(ms))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            if (parameters is null)
            {
                writer.WriteStartObject();
                writer.WriteEndObject();
            }
            else if (parameters is JsonElement je)
            {
                je.WriteTo(writer);
            }
            else
            {
                JsonSerializer.Serialize(writer, parameters, parameters.GetType(), CdpWireJsonOptions);
            }
            writer.WriteEndObject();
        }

        return ms.ToArray();
    }

    private static BrowserTabInfo ParseTabInfoElement(JsonElement el, bool isActive)
    {
        string id = GetJsonString(el, "id") ?? GetJsonString(el, "targetId") ?? "";
        string url = GetJsonString(el, "url") ?? "about:blank";
        string title = GetJsonString(el, "title") ?? "";
        string wsUrl = GetJsonString(el, "webSocketDebuggerUrl") ?? "";
        return new BrowserTabInfo(id, url, title, wsUrl, isActive);
    }

    private static string? GetJsonString(JsonElement obj, string propName)
    {
        if (obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(propName, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }
}
