using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kittex.Core;

public sealed record RemoteControlServerOptions
{
    public int Port { get; init; } = RemoteControlSessionHost.DefaultPort;
    public int MaxRequestBodyBytes { get; init; } = 4 * 1024 * 1024;
    public int MaxHeaderBytes { get; init; } = 32 * 1024;
    public TimeSpan TlsHandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan RequestHeadersTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public int AuthFailureThreshold { get; init; } = 5;
    public TimeSpan AuthFailureWindow { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan InitialLockoutDuration { get; init; } = TimeSpan.FromSeconds(2);
    internal bool AllowLoopbackForTests { get; init; } = false;
    internal IPAddress? SimulatedPeerAddressForTests { get; init; } = null;
}

public sealed class KittexRemoteControlServer : IAsyncDisposable, IDisposable
{
    public static readonly IPAddress AuthorizedRemoteIp = IPAddress.Parse(RemoteControlSessionHost.ExclusiveAuthorizedIp);
    public const string ServerVersion = "0.1.0-dev";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    private readonly object _lifecycleGate = new();
    private readonly object _certGate = new();
    private readonly RemoteControlSessionHost _sessionHost;
    private readonly RemoteCertificateManager _certificateManager;
    private readonly RemoteControlServerOptions _options;
    private readonly RemoteAuthRateLimiter _rateLimiter;

    private TcpListener? _listener;
    private CancellationTokenSource? _acceptLoopCts;
    private Task? _acceptLoopTask;
    private X509Certificate2? _currentCertificate;
    private string _currentCertFingerprint = "";
    private long _loadedCertificateRevision = -1;

    private readonly ConcurrentDictionary<Guid, Task> _inFlightClients = new();
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeSseTokens = new();
    private readonly List<X509Certificate2> _retiredCertificates = [];
    private int _activeSseConnections;
    private volatile RemoteServerLifecycleState _state = RemoteServerLifecycleState.Stopped;
    private int? _boundPort;
    private string _statusMessage = "Stopped.";
    private int _disposed;

    public KittexRemoteControlServer(
        RemoteControlSessionHost sessionHost,
        RemoteCertificateManager? certificateManager = null,
        RemoteControlServerOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(sessionHost);
        _sessionHost = sessionHost;
        _certificateManager = certificateManager ?? sessionHost.ControlStore.CertificateManager;
        _options = options ?? new RemoteControlServerOptions();
        _rateLimiter = new RemoteAuthRateLimiter(
            failureThreshold: _options.AuthFailureThreshold,
            failureWindow: _options.AuthFailureWindow,
            initialLockoutDuration: _options.InitialLockoutDuration);
    }

    public RemoteServerLifecycleState State => _state;

    public int? BoundPort => _boundPort;

    public string StatusMessage => _statusMessage;

    public event Action<RemoteServerStatusSnapshot>? StatusChanged;

    public static IPAddress NormalizePeerAddress(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lifecycleGate)
        {
            if (_state == RemoteServerLifecycleState.Listening && _listener is not null)
                return Task.CompletedTask;

            _state = RemoteServerLifecycleState.Starting;
            _statusMessage = $"Starting Remote Control TLS listener on TCP {_options.Port}…";
        }

        NotifyStatusChanged();

        try
        {
            _ = EnsureCertificateFresh();
        }
        catch (Exception ex)
        {
            lock (_lifecycleGate)
            {
                _state = RemoteServerLifecycleState.Faulted;
                _boundPort = null;
                _statusMessage = $"Failed to initialize Remote Control TLS certificate: {ex.Message}";
            }

            NotifyStatusChanged();
            throw;
        }

        TcpListener? listener = null;
        try
        {
            listener = CreateDualModeOrIpv4Listener(_options.Port);
            listener.Start();
        }
        catch (SocketException sockEx) when (sockEx.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            try { listener?.Stop(); } catch { }

            lock (_lifecycleGate)
            {
                _listener = null;
                _boundPort = null;
                _state = RemoteServerLifecycleState.PortInUse;
                _statusMessage = $"TCP port {_options.Port} is already bound by another Kittex instance.";
            }

            try
            {
                _sessionHost.ControlStore.RecordAuditEvent(
                    "listener_port_in_use",
                    "local",
                    _statusMessage);
            }
            catch
            {
            }

            NotifyStatusChanged();
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            try { listener?.Stop(); } catch { }

            lock (_lifecycleGate)
            {
                _listener = null;
                _boundPort = null;
                _state = RemoteServerLifecycleState.Faulted;
                _statusMessage = $"Failed to bind TCP port {_options.Port}: {ex.Message}";
            }

            NotifyStatusChanged();
            throw;
        }

        int actualPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        var loopCts = new CancellationTokenSource();

        lock (_lifecycleGate)
        {
            _listener = listener;
            _boundPort = actualPort;
            _acceptLoopCts = loopCts;
            _state = RemoteServerLifecycleState.Listening;
            _statusMessage = $"Always on · TCP {actualPort} · TLS 1.3 · Authorized peer: {AuthorizedRemoteIp}";
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(listener, loopCts.Token), CancellationToken.None);
        }

        try
        {
            _sessionHost.ControlStore.RecordAuditEvent(
                "listener_started",
                "local",
                $"Remote Control TLS listener active on TCP {actualPort} (authorized peer: {AuthorizedRemoteIp}).");
        }
        catch
        {
        }

        NotifyStatusChanged();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        TcpListener? listener;
        CancellationTokenSource? loopCts;
        Task? loopTask;

        lock (_lifecycleGate)
        {
            listener = _listener;
            loopCts = _acceptLoopCts;
            loopTask = _acceptLoopTask;

            _listener = null;
            _acceptLoopCts = null;
            _acceptLoopTask = null;
            _boundPort = null;
            _state = RemoteServerLifecycleState.Stopped;
            _statusMessage = "Stopped.";
        }

        foreach (var (_, sseCts) in _activeSseTokens)
        {
            try { sseCts.Cancel(); } catch { }
        }
        _activeSseTokens.Clear();

        if (loopCts is not null)
        {
            try { loopCts.Cancel(); } catch { }
        }

        if (listener is not null)
        {
            try { listener.Stop(); } catch { }
        }

        if (loopTask is not null)
        {
            try { await loopTask.WaitAsync(cancellationToken).ConfigureAwait(false); } catch { }
        }

        var clientTasks = _inFlightClients.Values.ToArray();
        if (clientTasks.Length > 0)
        {
            try
            {
                using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                drainCts.CancelAfter(TimeSpan.FromSeconds(2));
                await Task.WhenAll(clientTasks).WaitAsync(drainCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        loopCts?.Dispose();
        NotifyStatusChanged();
    }

    public RemoteServerStatusSnapshot GetStatusSnapshot()
    {
        var settings = _sessionHost.ControlStore.GetSettings();
        if (Volatile.Read(ref _disposed) == 0 && settings.CertificateRevision != Volatile.Read(ref _loadedCertificateRevision))
        {
            try { _ = EnsureCertificateFresh(); } catch { }
        }

        return new RemoteServerStatusSnapshot(
            State: _state,
            ConfiguredPort: _options.Port > 0 ? _options.Port : settings.Port,
            BoundPort: _boundPort,
            AuthorizedPeerIp: RemoteControlStore.ExclusiveAuthorizedPeerIp,
            TlsProtocolSummary: "TLS 1.3 / 1.2",
            CertificateFingerprint: settings.CertificateFingerprintSha256,
            CertificateNotAfterUtcMs: settings.CertificateNotAfterUtcMs,
            TokenHint: settings.TokenHint,
            TokenRevision: settings.TokenRevision,
            CapabilityCeiling: settings.CapabilityCeiling,
            ApprovalPolicy: settings.ApprovalPolicy,
            AutoShareProjects: settings.AutoShareProjects,
            SharedProjectIds: settings.SharedProjectIds,
            ActiveSseConnections: Math.Max(0, Volatile.Read(ref _activeSseConnections)),
            StatusMessage: _statusMessage,
            UpdatedUtcMs: settings.UpdatedUtcMs);
    }

    public Task RotateServerCertificateLiveAsync()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var (newCert, settings) = _sessionHost.ControlStore.RotateServerCertificate("host");
        string fp = RemoteCertificateManager.ComputeCertificateFingerprint(newCert);

        lock (_certGate)
        {
            if (_currentCertificate is not null)
            {
                RetireCertificateLocked(_currentCertificate);
            }

            _currentCertificate = newCert;
            _currentCertFingerprint = fp;
            _loadedCertificateRevision = settings.CertificateRevision;
        }

        NotifyStatusChanged();
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await StopAsync().ConfigureAwait(false);

        lock (_certGate)
        {
            try { _currentCertificate?.Dispose(); } catch { }
            _currentCertificate = null;

            foreach (var retired in _retiredCertificates)
            {
                try { retired.Dispose(); } catch { }
            }
            _retiredCertificates.Clear();
        }
    }

    public void Dispose() =>
        DisposeAsync().AsTask().GetAwaiter().GetResult();

    // ==================== Accept Loop & Pre-TLS Peer Enforcement ====================

    private static TcpListener CreateDualModeOrIpv4Listener(int port)
    {
        if (Socket.OSSupportsIPv6)
        {
            try
            {
                var ipv6Listener = new TcpListener(IPAddress.IPv6Any, port);
                ipv6Listener.Server.DualMode = true;
                return ipv6Listener;
            }
            catch
            {
            }
        }

        return new TcpListener(IPAddress.Any, port);
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken serverToken)
    {
        while (!serverToken.IsCancellationRequested)
        {
            TcpClient? tcpClient = null;
            try
            {
                tcpClient = await listener.AcceptTcpClientAsync(serverToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (serverToken.IsCancellationRequested)
            {
                tcpClient?.Dispose();
                break;
            }
            catch (ObjectDisposedException)
            {
                tcpClient?.Dispose();
                break;
            }
            catch (SocketException) when (serverToken.IsCancellationRequested)
            {
                tcpClient?.Dispose();
                break;
            }
            catch
            {
                tcpClient?.Dispose();
                if (serverToken.IsCancellationRequested)
                    break;
                try { await Task.Delay(50, serverToken).ConfigureAwait(false); } catch { break; }
                continue;
            }

            var clientId = Guid.NewGuid();
            var clientTask = Task.Run(() => HandleAcceptedClientAsync(tcpClient, serverToken), CancellationToken.None);
            _inFlightClients[clientId] = clientTask;
            _ = clientTask.ContinueWith(
                t =>
                {
                    _ = t.Exception;
                    _inFlightClients.TryRemove(clientId, out _);
                },
                TaskScheduler.Default);
        }
    }

    private async Task HandleAcceptedClientAsync(TcpClient tcpClient, CancellationToken serverToken)
    {
        // 1. STRICT Pre-TLS Exclusive Peer Check (44.64.0.24)
        IPAddress rawPeer;
        try
        {
            rawPeer = _options.SimulatedPeerAddressForTests
                ?? (tcpClient.Client.RemoteEndPoint as IPEndPoint)?.Address
                ?? IPAddress.None;
        }
        catch
        {
            try { tcpClient.Dispose(); } catch { }
            return;
        }

        IPAddress peerIp = NormalizePeerAddress(rawPeer);
        bool allowed = peerIp.Equals(AuthorizedRemoteIp) ||
                       (_options.AllowLoopbackForTests && IPAddress.IsLoopback(peerIp));

        if (!allowed)
        {
            try { tcpClient.Client.LingerState = new LingerOption(enable: true, seconds: 0); } catch { }
            try { tcpClient.Client.Close(0); } catch { }
            try { tcpClient.Dispose(); } catch { }

            try
            {
                _sessionHost.ControlStore.RecordAuditEvent(
                    "peer_ip_rejected",
                    peerIp.ToString(),
                    $"Dropped unauthorized TCP connection from {peerIp} before TLS handshake.");
            }
            catch
            {
            }

            return;
        }

        string peerIpString = peerIp.ToString();

        using (tcpClient)
        {
            try { tcpClient.NoDelay = true; } catch { }

            X509Certificate2 serverCert;
            try
            {
                serverCert = EnsureCertificateFresh();
            }
            catch
            {
                return;
            }

            await using var sslStream = new SslStream(tcpClient.GetStream(), leaveInnerStreamOpen: false);

            // 2. TLS 1.3 / 1.2 Handshake
            try
            {
                using var hsCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                hsCts.CancelAfter(_options.TlsHandshakeTimeout);

                var sslOptions = new SslServerAuthenticationOptions
                {
                    ServerCertificate = serverCert,
                    ClientCertificateRequired = false,
                    EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                };

                await sslStream.AuthenticateAsServerAsync(sslOptions, hsCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException or SocketException)
            {
                if (!serverToken.IsCancellationRequested)
                {
                    try
                    {
                        _sessionHost.ControlStore.RecordAuditEvent(
                            "tls_handshake_failed",
                            peerIpString,
                            $"TLS handshake from {peerIpString} failed: {ex.GetType().Name}.");
                    }
                    catch
                    {
                    }
                }

                return;
            }

            string negotiatedTlsLabel = FormatNegotiatedTlsProtocol(sslStream.SslProtocol);

            // 3. Parse HTTP/1.1 Request & Dispatch
            ParsedHttpRequest? request;
            try
            {
                using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
                hdrCts.CancelAfter(_options.RequestHeadersTimeout);
                var parseResult = await ReadHttpRequestAsync(sslStream, _options.MaxHeaderBytes, _options.MaxRequestBodyBytes, hdrCts.Token)
                    .ConfigureAwait(false);

                if (parseResult.ErrorStatusCode.HasValue)
                {
                    await WriteJsonErrorAsync(
                        sslStream,
                        parseResult.ErrorStatusCode.Value,
                        parseResult.ErrorStatusReason ?? "Bad Request",
                        parseResult.ErrorCode ?? "bad_request",
                        parseResult.ErrorMessage ?? "Malformed HTTP request.",
                        extraHeaders: null,
                        serverToken).ConfigureAwait(false);
                    return;
                }

                request = parseResult.Request;
                if (request is null)
                    return;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            await DispatchRequestAsync(tcpClient.Client, sslStream, request, peerIpString, negotiatedTlsLabel, serverToken).ConfigureAwait(false);
        }
    }

    // ==================== HTTP Request Routing & Endpoints ====================

    private async Task DispatchRequestAsync(
        Socket clientSocket,
        SslStream sslStream,
        ParsedHttpRequest request,
        string peerIp,
        string negotiatedTlsLabel,
        CancellationToken serverToken)
    {
        try
        {
            if (string.Equals(request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                await WriteEmptyResponseAsync(sslStream, 204, "No Content", extraHeaders: null, serverToken).ConfigureAwait(false);
                return;
            }

            // Unauthenticated static Web Console shell (still pre-TLS locked to 44.64.0.24)
            if (string.Equals(request.Method, "GET", StringComparison.OrdinalIgnoreCase))
            {
                if (request.Path is "/" or "/index.html")
                {
                    byte[] htmlBytes = Utf8NoBom.GetBytes(RemoteWebConsoleAssets.HtmlDocument);
                    var cspHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["Content-Security-Policy"] = RemoteWebConsoleAssets.ContentSecurityPolicyHeaderValue
                    };
                    await WriteResponseBytesAsync(
                        sslStream,
                        statusCode: 200,
                        reasonPhrase: "OK",
                        contentType: "text/html; charset=utf-8",
                        body: htmlBytes,
                        extraHeaders: cspHeaders,
                        serverToken).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(request.Path, "/favicon.ico", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteEmptyResponseAsync(sslStream, 204, "No Content", extraHeaders: null, serverToken).ConfigureAwait(false);
                    return;
                }
            }

            if (!request.Path.StartsWith("/api/v1/remote/", StringComparison.Ordinal))
            {
                await WriteJsonErrorAsync(sslStream, 404, "Not Found", "route_not_found", $"Endpoint '{request.Path}' was not found.", null, serverToken)
                    .ConfigureAwait(false);
                return;
            }

            // Bearer authentication + rate limiting on all /api/v1/remote/* routes
            if (_rateLimiter.IsRateLimited(peerIp, out int retryAfterSec))
            {
                try
                {
                    _sessionHost.ControlStore.RecordAuditEvent(
                        "auth_rate_limited",
                        peerIp,
                        $"Rate-limited bearer authentication attempt from {peerIp} (Retry-After={retryAfterSec}s).");
                }
                catch
                {
                }

                var rateHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Retry-After"] = retryAfterSec.ToString(CultureInfo.InvariantCulture)
                };
                await WriteJsonErrorAsync(
                    sslStream,
                    429,
                    "Too Many Requests",
                    "rate_limited",
                    $"Too many failed authentication attempts. Retry after {retryAfterSec} second(s).",
                    rateHeaders,
                    serverToken).ConfigureAwait(false);
                return;
            }

            string? extractedBearer = TryExtractBearerToken(request.Headers);
            if (!_sessionHost.ControlStore.VerifyBearerTokenConstantTime(extractedBearer))
            {
                _rateLimiter.RecordFailure(peerIp, out _, out _);
                try
                {
                    _sessionHost.ControlStore.RecordAuditEvent(
                        "auth_failed",
                        peerIp,
                        $"Rejected invalid or missing bearer token on '{request.Method} {request.Path}'.");
                }
                catch
                {
                }

                var authHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["WWW-Authenticate"] = "Bearer realm=\"KittexRemoteControl\""
                };
                await WriteJsonErrorAsync(
                    sslStream,
                    401,
                    "Unauthorized",
                    "unauthorized",
                    "Valid 'Authorization: Bearer ktx_rc_...' header is required.",
                    authHeaders,
                    serverToken).ConfigureAwait(false);
                return;
            }

            _rateLimiter.RecordSuccess(peerIp);

            string subPath = request.Path["/api/v1/remote".Length..]; // starts with '/'
            string method = request.Method.ToUpperInvariant();

            // 1. GET /api/v1/remote/status
            if (method == "GET" && subPath == "/status")
            {
                var settings = _sessionHost.ControlStore.GetSettings();
                var payload = new
                {
                    ok = true,
                    server = new
                    {
                        state = RemoteControlFormatters.FormatServerLifecycleState(_state),
                        port = _boundPort ?? settings.Port,
                        authorizedPeerIp = RemoteControlStore.ExclusiveAuthorizedPeerIp,
                        tlsProtocol = negotiatedTlsLabel,
                        certificateFingerprint = settings.CertificateFingerprintSha256,
                        capabilityCeiling = RemoteControlFormatters.FormatCapabilityCeiling(settings.CapabilityCeiling),
                        approvalPolicy = RemoteControlFormatters.FormatApprovalPolicy(settings.ApprovalPolicy),
                        activeSseConnections = Math.Max(0, Volatile.Read(ref _activeSseConnections)),
                        version = ServerVersion
                    }
                };
                await WriteJsonResponseAsync(sslStream, 200, "OK", payload, serverToken).ConfigureAwait(false);
                return;
            }

            // 2. GET /api/v1/remote/connections
            if (method == "GET" && subPath == "/connections")
            {
                var connections = _sessionHost.ListAvailableConnections();
                await WriteJsonResponseAsync(sslStream, 200, "OK", new { ok = true, connections }, serverToken).ConfigureAwait(false);
                return;
            }

            // 2b. POST /api/v1/remote/connections/select
            if (method == "POST" && subPath == "/connections/select")
            {
                var body = DeserializeJsonBody<SelectConnectionModelBodyDto>(request.Body);
                var updated = _sessionHost.UpdateRemoteConnectionSelection(
                    body.ConnectionId ?? "",
                    body.Model,
                    body.ThinkingEffort);
                var connections = _sessionHost.ListAvailableConnections();
                await WriteJsonResponseAsync(sslStream, 200, "OK", new { ok = true, connection = updated, connections }, serverToken).ConfigureAwait(false);
                return;
            }

            // 2c. POST /api/v1/remote/connections/refresh
            if (method == "POST" && subPath == "/connections/refresh")
            {
                var body = DeserializeJsonBody<RefreshConnectionCatalogBodyDto>(request.Body);
                var updated = await _sessionHost.RefreshRemoteConnectionCatalogAsync(
                    body.ConnectionId ?? "",
                    serverToken).ConfigureAwait(false);
                var connections = _sessionHost.ListAvailableConnections();
                await WriteJsonResponseAsync(sslStream, 200, "OK", new { ok = true, connection = updated, connections }, serverToken).ConfigureAwait(false);
                return;
            }

            // 3. GET /api/v1/remote/projects
            if (method == "GET" && subPath == "/projects")
            {
                var projects = _sessionHost.ListSharedProjects();
                await WriteJsonResponseAsync(sslStream, 200, "OK", new { ok = true, projects }, serverToken).ConfigureAwait(false);
                return;
            }

            // 4. GET /api/v1/remote/threads
            if (method == "GET" && subPath == "/threads")
            {
                var threads = _sessionHost.ListRemoteThreads();
                await WriteJsonResponseAsync(sslStream, 200, "OK", new { ok = true, threads }, serverToken).ConfigureAwait(false);
                return;
            }

            // 5. POST /api/v1/remote/threads
            if (method == "POST" && subPath == "/threads")
            {
                CreateThreadBodyDto? dto = request.Body.Length == 0
                    ? new CreateThreadBodyDto(null, null, null)
                    : DeserializeJsonBody<CreateThreadBodyDto>(request.Body);

                RemoteSessionMode mode = !string.IsNullOrWhiteSpace(dto?.Mode)
                    ? RemoteControlFormatters.ParseSessionMode(dto!.Mode)
                    : RemoteSessionMode.Chat;

                var created = _sessionHost.CreateRemoteThread(dto?.Title, dto?.ProjectId, mode);
                await WriteJsonResponseAsync(sslStream, 201, "Created", new { ok = true, thread = created }, serverToken).ConfigureAwait(false);
                return;
            }

            // 7. POST /api/v1/remote/threads/clear
            if (method == "POST" && subPath == "/threads/clear")
            {
                await _sessionHost.ClearAllRemoteHistoryAsync(peerIp).ConfigureAwait(false);
                await WriteJsonResponseAsync(sslStream, 200, "OK", new { ok = true, cleared = true }, serverToken).ConfigureAwait(false);
                return;
            }

            // 11. GET /api/v1/remote/approvals
            if (method == "GET" && subPath == "/approvals")
            {
                bool requiresHost = _sessionHost.ControlStore.GetSettings().ApprovalPolicy == RemoteApprovalPolicy.RequireHostApproval;
                var pending = _sessionHost.ListPendingApprovals(onlySharedProjects: true)
                    .Select(a => RemoteControlSessionHost.MapApprovalDto(a, requiresHost))
                    .ToArray();
                await WriteJsonResponseAsync(sslStream, 200, "OK", new { ok = true, approvals = pending }, serverToken).ConfigureAwait(false);
                return;
            }

            // Segment-based dynamic routes
            string[] segments = subPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < segments.Length; i++)
            {
                segments[i] = SafeUnescapeSegment(segments[i]);
            }

            // /threads/{id} | /threads/{id}/messages | /threads/{id}/chat | /threads/{id}/work
            if (segments.Length == 2 && segments[0] == "threads" && method == "DELETE")
            {
                string threadId = segments[1];
                bool deleted = await _sessionHost.DeleteRemoteThreadAsync(threadId, peerIp).ConfigureAwait(false);
                if (!deleted)
                {
                    await WriteJsonErrorAsync(sslStream, 404, "Not Found", "thread_not_found", $"Remote thread '{threadId}' was not found.", null, serverToken)
                        .ConfigureAwait(false);
                    return;
                }

                await WriteJsonResponseAsync(sslStream, 200, "OK", new { ok = true, deleted = true, threadId }, serverToken).ConfigureAwait(false);
                return;
            }

            if (segments.Length == 3 && segments[0] == "threads")
            {
                string threadId = segments[1];
                string action = segments[2];

                // 8. GET /api/v1/remote/threads/{id}/messages
                if (method == "GET" && action == "messages")
                {
                    var detail = _sessionHost.GetRemoteThreadDetail(threadId);
                    bool requiresHost = _sessionHost.ControlStore.GetSettings().ApprovalPolicy == RemoteApprovalPolicy.RequireHostApproval;

                    var turnsDto = detail.Turns.Select(static t => new
                    {
                        id = t.Id,
                        role = t.Role,
                        text = t.Text,
                        connectionId = t.ConnectionId,
                        model = t.Model,
                        status = t.Status,
                        provider = t.Provider,
                        usage = t.Usage is null ? null : new { inputTokens = t.Usage.InputTokens, outputTokens = t.Usage.OutputTokens }
                    }).ToArray();

                    object? taskDto = detail.Task is null ? null : new
                    {
                        id = detail.Task.Id,
                        projectId = detail.Task.ProjectId,
                        threadId = detail.Task.ThreadId,
                        title = detail.Task.Title,
                        status = WorkFormatters.FormatTaskStatus(detail.Task.Status),
                        createdUtcMs = detail.Task.CreatedUtc,
                        updatedUtcMs = detail.Task.UpdatedUtc,
                        steps = detail.Task.Steps.Select(static s => new
                        {
                            id = s.Id,
                            ordinal = s.Ordinal,
                            kind = WorkFormatters.FormatStepKind(s.Kind),
                            title = s.Title,
                            status = WorkFormatters.FormatStepStatus(s.Status),
                            targetPath = s.TargetPath,
                            outcomeSummary = s.OutcomeSummary,
                            errorCode = s.ErrorCode
                        }).ToArray()
                    };

                    var activitiesDto = detail.Activities.Select(static a => new
                    {
                        id = a.Id,
                        kind = WorkAgentFormatters.FormatActivityKind(a.Kind),
                        title = a.Title,
                        summary = a.Summary,
                        bodyText = a.BodyText,
                        status = a.Status,
                        targetPath = a.TargetPath,
                        linesAdded = a.LinesAdded,
                        linesRemoved = a.LinesRemoved,
                        approvalId = a.ApprovalId,
                        commandRunId = a.CommandRunId,
                        stagedChangeId = a.StagedChangeId,
                        updatedUtcMs = a.UpdatedUtc
                    }).ToArray();

                    var approvalsDto = detail.PendingApprovals
                        .Select(a => RemoteControlSessionHost.MapApprovalDto(a, requiresHost))
                        .ToArray();

                    var artifactsDto = detail.Artifacts.Select(static c => new
                    {
                        artifactId = c.ArtifactId,
                        revisionId = c.RevisionId,
                        revisionNumber = c.RevisionNumber,
                        title = c.Title,
                        fileName = c.FileName,
                        format = ArtifactFormatters.FormatArtifactFormat(c.Format),
                        summary = c.Summary
                    }).ToArray();

                    await WriteJsonResponseAsync(sslStream, 200, "OK", new
                    {
                        ok = true,
                        thread = detail.Thread,
                        turns = turnsDto,
                        task = taskDto,
                        activities = activitiesDto,
                        pendingApprovals = approvalsDto,
                        artifacts = artifactsDto
                    }, serverToken).ConfigureAwait(false);
                    return;
                }

                // 9. POST /api/v1/remote/threads/{id}/chat (SSE)
                if (method == "POST" && action == "chat")
                {
                    var chatReq = DeserializeJsonBody<RemoteChatStreamRequest>(request.Body);
                    var prepared = _sessionHost.PrepareRemoteChat(threadId, chatReq);
                    await StreamSseResponseAsync(
                        clientSocket,
                        sslStream,
                        ct => _sessionHost.StreamPreparedChatAsync(prepared, peerIp, ct),
                        serverToken).ConfigureAwait(false);
                    return;
                }

                // 10. POST /api/v1/remote/threads/{id}/work (SSE)
                if (method == "POST" && action == "work")
                {
                    var workReq = DeserializeJsonBody<RemoteWorkStreamRequest>(request.Body);
                    var prepared = _sessionHost.PrepareRemoteWork(threadId, workReq);
                    await StreamSseResponseAsync(
                        clientSocket,
                        sslStream,
                        ct => _sessionHost.StreamPreparedWorkAsync(prepared, peerIp, ct),
                        serverToken).ConfigureAwait(false);
                    return;
                }
            }

            // 12. POST /api/v1/remote/approvals/{id}/resolve
            if (segments.Length == 3 && segments[0] == "approvals" && segments[2] == "resolve" && method == "POST")
            {
                string approvalId = segments[1];
                var body = DeserializeJsonBody<ResolveApprovalBodyDto>(request.Body);
                var resolved = await _sessionHost.ResolveApprovalAsync(
                    approvalId: approvalId,
                    decision: body.Decision ?? "",
                    fromHost: false,
                    projectId: body.ProjectId).ConfigureAwait(false);

                await WriteJsonResponseAsync(sslStream, 200, "OK", new
                {
                    ok = true,
                    approvalId = resolved.Approval.Id,
                    status = "resolved",
                    decision = resolved.NormalizedDecision,
                    grantId = resolved.GrantId
                }, serverToken).ConfigureAwait(false);
                return;
            }

            // 13. POST /api/v1/remote/tasks/{id}/cancel
            if (segments.Length == 3 && segments[0] == "tasks" && segments[2] == "cancel" && method == "POST")
            {
                string targetId = segments[1];
                bool cancelled = await _sessionHost.StopRemoteRunAsync(targetId, peerIp).ConfigureAwait(false);
                await WriteJsonResponseAsync(sslStream, 200, "OK", new
                {
                    ok = true,
                    cancelled,
                    id = targetId
                }, serverToken).ConfigureAwait(false);
                return;
            }

            // 14. GET /api/v1/remote/artifacts/{id}/download
            if (segments.Length == 3 && segments[0] == "artifacts" && segments[2] == "download" && method == "GET")
            {
                string artifactId = segments[1];
                byte[] artifactBytes = _sessionHost.ReadRemoteArtifactBytes(artifactId, out var artifact, fromHost: false);
                string safeAsciiName = SanitizeHeaderFileName(artifact.FileName);
                var dlHeaders = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["Content-Disposition"] = $"attachment; filename=\"{safeAsciiName}\"",
                    ["X-Kittex-Sha256"] = artifact.CurrentSha256
                };

                await WriteResponseBytesAsync(
                    sslStream,
                    statusCode: 200,
                    reasonPhrase: "OK",
                    contentType: string.IsNullOrWhiteSpace(artifact.MediaType) ? "application/octet-stream" : artifact.MediaType,
                    body: artifactBytes,
                    extraHeaders: dlHeaders,
                    serverToken).ConfigureAwait(false);
                return;
            }

            await WriteJsonErrorAsync(
                sslStream,
                404,
                "Not Found",
                "route_not_found",
                $"Endpoint '{request.Method} {request.Path}' was not found.",
                null,
                serverToken).ConfigureAwait(false);
        }
        catch (WorkspaceNotFoundException notFoundEx)
        {
            await TryWriteJsonErrorBestEffortAsync(sslStream, 404, "Not Found", notFoundEx.ErrorCode, notFoundEx.Message, serverToken)
                .ConfigureAwait(false);
        }
        catch (WorkspaceScopeException scopeEx)
        {
            await TryWriteJsonErrorBestEffortAsync(sslStream, 403, "Forbidden", scopeEx.ErrorCode, scopeEx.Message, serverToken)
                .ConfigureAwait(false);
        }
        catch (WorkspaceValidationException valEx)
        {
            bool isForbidden = valEx.ErrorCode is
                "capability_ceiling_exceeded" or
                "host_approval_required" or
                "project_not_shared" or
                "permission_denied" or
                "blocked_protected_path" or
                "blocked_protected_command" or
                "blocked_unc_path" or
                "blocked_ads_path";
            int status = isForbidden ? 403 : 400;
            string reason = isForbidden ? "Forbidden" : "Bad Request";
            await TryWriteJsonErrorBestEffortAsync(sslStream, status, reason, valEx.ErrorCode, valEx.Message, serverToken)
                .ConfigureAwait(false);
        }
        catch (JsonException jsonEx)
        {
            await TryWriteJsonErrorBestEffortAsync(sslStream, 400, "Bad Request", "invalid_json", $"Invalid JSON request body: {jsonEx.Message}", serverToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (IOException or SocketException or ObjectDisposedException))
        {
            await TryWriteJsonErrorBestEffortAsync(sslStream, 500, "Internal Server Error", "internal_error", ex.Message, serverToken)
                .ConfigureAwait(false);
        }
    }

    private async Task StreamSseResponseAsync(
        Socket clientSocket,
        SslStream sslStream,
        Func<CancellationToken, IAsyncEnumerable<RemoteSseEvent>> streamFactory,
        CancellationToken serverToken)
    {
        var sseId = Guid.NewGuid();
        using var sseCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(sseCts.Token);
        using var writeGate = new SemaphoreSlim(1, 1);
        _activeSseTokens[sseId] = sseCts;
        Interlocked.Increment(ref _activeSseConnections);
        NotifyStatusChanged();

        Task? monitorTask = null;
        try
        {
            var headerSb = new StringBuilder(384);
            headerSb.Append("HTTP/1.1 200 OK\r\n");
            headerSb.Append("Content-Type: text/event-stream; charset=utf-8\r\n");
            headerSb.Append("Cache-Control: no-cache, no-store\r\n");
            headerSb.Append("X-Accel-Buffering: no\r\n");
            headerSb.Append("X-Content-Type-Options: nosniff\r\n");
            headerSb.Append("X-Frame-Options: DENY\r\n");
            headerSb.Append("Referrer-Policy: no-referrer\r\n");
            headerSb.Append("Connection: close\r\n\r\n");

            byte[] headerBytes = Encoding.ASCII.GetBytes(headerSb.ToString());
            await writeGate.WaitAsync(sseCts.Token).ConfigureAwait(false);
            try
            {
                await sslStream.WriteAsync(headerBytes, sseCts.Token).ConfigureAwait(false);
                await sslStream.FlushAsync(sseCts.Token).ConfigureAwait(false);
            }
            finally
            {
                writeGate.Release();
            }

            monitorTask = Task.Run(
                () => MonitorSseClientDisconnectAsync(clientSocket, sslStream, writeGate, sseCts, monitorCts.Token),
                CancellationToken.None);

            await foreach (var ev in streamFactory(sseCts.Token).WithCancellation(sseCts.Token).ConfigureAwait(false))
            {
                string cleanEvent = SanitizeSseToken(ev.EventName);
                string cleanData = (ev.DataJson ?? "{}").Replace("\r", "", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
                string frame = $"event: {cleanEvent}\ndata: {cleanData}\n\n";
                byte[] frameBytes = Utf8NoBom.GetBytes(frame);

                await writeGate.WaitAsync(sseCts.Token).ConfigureAwait(false);
                try
                {
                    await sslStream.WriteAsync(frameBytes, sseCts.Token).ConfigureAwait(false);
                    await sslStream.FlushAsync(sseCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    writeGate.Release();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            try { sseCts.Cancel(); } catch { }
        }
        finally
        {
            try { monitorCts.Cancel(); } catch { }
            if (monitorTask is not null)
            {
                try { await monitorTask.ConfigureAwait(false); } catch { }
            }

            _activeSseTokens.TryRemove(sseId, out _);
            Interlocked.Decrement(ref _activeSseConnections);
            NotifyStatusChanged();
        }
    }

    private static async Task MonitorSseClientDisconnectAsync(
        Socket clientSocket,
        SslStream sslStream,
        SemaphoreSlim writeGate,
        CancellationTokenSource sseCts,
        CancellationToken monitorToken)
    {
        byte[] heartbeatBytes = ": keepalive\n\n"u8.ToArray();
        int ticksSinceHeartbeat = 0;

        try
        {
            while (!monitorToken.IsCancellationRequested)
            {
                await Task.Delay(150, monitorToken).ConfigureAwait(false);
                if (IsSocketDisconnected(clientSocket))
                {
                    try { sseCts.Cancel(); } catch { }
                    return;
                }

                ticksSinceHeartbeat++;
                if (ticksSinceHeartbeat >= 10) // ~1.5s periodic SSE comment heartbeat
                {
                    ticksSinceHeartbeat = 0;
                    await writeGate.WaitAsync(monitorToken).ConfigureAwait(false);
                    try
                    {
                        await sslStream.WriteAsync(heartbeatBytes, monitorToken).ConfigureAwait(false);
                        await sslStream.FlushAsync(monitorToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        writeGate.Release();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (monitorToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            try { sseCts.Cancel(); } catch { }
        }
    }

    private static bool IsSocketDisconnected(Socket socket)
    {
        try
        {
            if (!socket.Connected)
                return true;

            if (socket.Poll(0, SelectMode.SelectRead) && socket.Available == 0)
                return true;

            return false;
        }
        catch (SocketException)
        {
            return true;
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    // ==================== HTTP/1.1 Parser & Response Writers ====================

    private static async Task<HttpParseOutcome> ReadHttpRequestAsync(
        Stream stream,
        int maxHeaderBytes,
        int maxBodyBytes,
        CancellationToken ct)
    {
        byte[] scratch = new byte[4096];
        using var headerAcc = new MemoryStream(1024);
        int headerEndIndex = -1;

        while (headerEndIndex < 0)
        {
            int read = await stream.ReadAsync(scratch, ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (headerAcc.Length == 0)
                    return new HttpParseOutcome(null, null, null, null, null);
                return new HttpParseOutcome(null, 400, "Bad Request", "bad_request", "Incomplete HTTP request headers.");
            }

            headerAcc.Write(scratch, 0, read);
            byte[] buf = headerAcc.GetBuffer();
            int len = (int)headerAcc.Length;
            headerEndIndex = FindDoubleCrlf(buf.AsSpan(0, len));

            if (headerEndIndex < 0 && len > maxHeaderBytes)
            {
                return new HttpParseOutcome(null, 431, "Request Header Fields Too Large", "headers_too_large", $"HTTP headers exceed {maxHeaderBytes} bytes.");
            }
        }

        if (headerEndIndex > maxHeaderBytes)
        {
            return new HttpParseOutcome(null, 431, "Request Header Fields Too Large", "headers_too_large", $"HTTP headers exceed {maxHeaderBytes} bytes.");
        }

        byte[] rawBuf = headerAcc.GetBuffer();
        int totalReadSoFar = (int)headerAcc.Length;
        int bodyStartOffset = headerEndIndex + 4;
        int initialBodyCount = totalReadSoFar - bodyStartOffset;

        string headerText = Encoding.ASCII.GetString(rawBuf, 0, headerEndIndex);
        string[] lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
        {
            return new HttpParseOutcome(null, 400, "Bad Request", "bad_request", "Missing HTTP request line.");
        }

        string[] reqParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (reqParts.Length != 3)
        {
            return new HttpParseOutcome(null, 400, "Bad Request", "bad_request", "Malformed HTTP request line.");
        }

        string method = reqParts[0].Trim();
        string rawTarget = reqParts[1].Trim();
        string version = reqParts[2].Trim();

        if (version is not ("HTTP/1.1" or "HTTP/1.0") || !rawTarget.StartsWith('/'))
        {
            return new HttpParseOutcome(null, 400, "Bad Request", "bad_request", "Unsupported HTTP version or request target.");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (line.Length == 0)
                continue;

            int colon = line.IndexOf(':');
            if (colon <= 0)
            {
                return new HttpParseOutcome(null, 400, "Bad Request", "bad_request", "Malformed HTTP header line.");
            }

            string hName = line[..colon].Trim();
            string hVal = line[(colon + 1)..].Trim();
            if (headers.TryGetValue(hName, out string? prev))
                headers[hName] = $"{prev}, {hVal}";
            else
                headers[hName] = hVal;
        }

        int qIdx = rawTarget.IndexOf('?');
        string rawPath = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        string queryString = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : "";

        byte[] initialBodySlice = initialBodyCount > 0
            ? rawBuf.AsSpan(bodyStartOffset, initialBodyCount).ToArray()
            : [];

        bool isChunked = headers.TryGetValue("Transfer-Encoding", out string? te) &&
                         te.Contains("chunked", StringComparison.OrdinalIgnoreCase);

        byte[] bodyBytes;
        if (isChunked)
        {
            var chunkOutcome = await ReadChunkedBodyAsync(stream, initialBodySlice, maxBodyBytes, ct).ConfigureAwait(false);
            if (chunkOutcome.ErrorStatusCode.HasValue)
                return new HttpParseOutcome(null, chunkOutcome.ErrorStatusCode, chunkOutcome.Reason, chunkOutcome.Code, chunkOutcome.Message);
            bodyBytes = chunkOutcome.Body!;
        }
        else if (headers.TryGetValue("Content-Length", out string? clRaw))
        {
            if (!long.TryParse(clRaw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long contentLength) || contentLength < 0)
            {
                return new HttpParseOutcome(null, 400, "Bad Request", "bad_request", "Invalid Content-Length header.");
            }

            if (contentLength > maxBodyBytes)
            {
                return new HttpParseOutcome(null, 413, "Payload Too Large", "payload_too_large", $"Request body exceeds maximum size of {maxBodyBytes} bytes.");
            }

            int expectedLen = (int)contentLength;
            bodyBytes = new byte[expectedLen];
            int copied = Math.Min(expectedLen, initialBodySlice.Length);
            if (copied > 0)
                Buffer.BlockCopy(initialBodySlice, 0, bodyBytes, 0, copied);

            while (copied < expectedLen)
            {
                int r = await stream.ReadAsync(bodyBytes.AsMemory(copied, expectedLen - copied), ct).ConfigureAwait(false);
                if (r == 0)
                {
                    return new HttpParseOutcome(null, 400, "Bad Request", "bad_request", "Unexpected EOF while reading HTTP request body.");
                }

                copied += r;
            }
        }
        else
        {
            bodyBytes = [];
        }

        return new HttpParseOutcome(
            new ParsedHttpRequest(method, rawPath, queryString, version, headers, bodyBytes),
            null,
            null,
            null,
            null);
    }

    private static async Task<(byte[]? Body, int? ErrorStatusCode, string? Reason, string? Code, string? Message)> ReadChunkedBodyAsync(
        Stream stream,
        byte[] initialBytes,
        int maxBodyBytes,
        CancellationToken ct)
    {
        var reader = new BufferedSocketByteReader(stream, initialBytes);
        using var output = new MemoryStream();

        while (true)
        {
            string? sizeLine = await reader.ReadAsciiLineAsync(maxLineLen: 256, ct).ConfigureAwait(false);
            if (sizeLine is null)
                return (null, 400, "Bad Request", "bad_request", "Malformed chunked transfer encoding.");

            int semi = sizeLine.IndexOf(';');
            string hexPart = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
            if (!long.TryParse(hexPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long chunkSize) || chunkSize < 0)
            {
                return (null, 400, "Bad Request", "bad_request", "Invalid hex chunk size.");
            }

            if (chunkSize == 0)
            {
                // Drain trailing CRLF / trailer headers up to empty line
                while (true)
                {
                    string? trailer = await reader.ReadAsciiLineAsync(maxLineLen: 2048, ct).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(trailer))
                        break;
                }

                return (output.ToArray(), null, null, null, null);
            }

            if (chunkSize < 0 || chunkSize > maxBodyBytes || output.Length > maxBodyBytes - chunkSize)
            {
                return (null, 413, "Payload Too Large", "payload_too_large", $"Chunked request body exceeds maximum size of {maxBodyBytes} bytes.");
            }

            byte[] chunkData = new byte[(int)chunkSize];
            bool ok = await reader.ReadExactAsync(chunkData, ct).ConfigureAwait(false);
            if (!ok)
                return (null, 400, "Bad Request", "bad_request", "Unexpected EOF inside chunk payload.");

            output.Write(chunkData, 0, chunkData.Length);

            byte[] crlf = new byte[2];
            if (!await reader.ReadExactAsync(crlf, ct).ConfigureAwait(false) || crlf[0] != (byte)'\r' || crlf[1] != (byte)'\n')
            {
                return (null, 400, "Bad Request", "bad_request", "Missing CRLF after chunk payload.");
            }
        }
    }

    private static int FindDoubleCrlf(ReadOnlySpan<byte> buffer)
    {
        for (int i = 0; i <= buffer.Length - 4; i++)
        {
            if (buffer[i] == (byte)'\r' &&
                buffer[i + 1] == (byte)'\n' &&
                buffer[i + 2] == (byte)'\r' &&
                buffer[i + 3] == (byte)'\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static T DeserializeJsonBody<T>(byte[] body)
    {
        if (body.Length == 0)
            throw new JsonException("Request body must not be empty.");

        return JsonSerializer.Deserialize<T>(body, ApiJsonOptions)
            ?? throw new JsonException("Request JSON evaluated to null.");
    }

    private static Task WriteJsonResponseAsync<TPayload>(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        TPayload payload,
        CancellationToken ct)
    {
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(payload, ApiJsonOptions);
        return WriteResponseBytesAsync(
            stream,
            statusCode,
            reasonPhrase,
            "application/json; charset=utf-8",
            jsonBytes,
            extraHeaders: null,
            ct);
    }

    private static Task WriteJsonErrorAsync(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        string errorCode,
        string message,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        var envelope = new
        {
            ok = false,
            errorCode,
            error = new
            {
                code = errorCode,
                message
            }
        };
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(envelope, ApiJsonOptions);
        return WriteResponseBytesAsync(
            stream,
            statusCode,
            reasonPhrase,
            "application/json; charset=utf-8",
            jsonBytes,
            extraHeaders,
            ct);
    }

    private static async Task TryWriteJsonErrorBestEffortAsync(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        string errorCode,
        string message,
        CancellationToken ct)
    {
        try
        {
            await WriteJsonErrorAsync(stream, statusCode, reasonPhrase, errorCode, message, extraHeaders: null, ct)
                .ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static Task WriteEmptyResponseAsync(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct) =>
        WriteResponseBytesAsync(stream, statusCode, reasonPhrase, contentType: null, body: [], extraHeaders, ct);

    private static async Task WriteResponseBytesAsync(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        string? contentType,
        byte[] body,
        IReadOnlyDictionary<string, string>? extraHeaders,
        CancellationToken ct)
    {
        var sb = new StringBuilder(384);
        sb.Append("HTTP/1.1 ")
          .Append(statusCode.ToString(CultureInfo.InvariantCulture))
          .Append(' ')
          .Append(reasonPhrase)
          .Append("\r\n");

        if (!string.IsNullOrWhiteSpace(contentType))
        {
            sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
        }

        sb.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("X-Content-Type-Options: nosniff\r\n");
        sb.Append("X-Frame-Options: DENY\r\n");
        sb.Append("Referrer-Policy: no-referrer\r\n");
        sb.Append("Cache-Control: no-store\r\n");

        if (extraHeaders is not null)
        {
            foreach (var (k, v) in extraHeaders)
            {
                sb.Append(k).Append(": ").Append(v).Append("\r\n");
            }
        }

        sb.Append("Connection: close\r\n\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }

        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    // ==================== Certificate Reload & Utility Helpers ====================

    private X509Certificate2 EnsureCertificateFresh()
    {
        var settings = _sessionHost.ControlStore.GetSettings();
        lock (_certGate)
        {
            if (_currentCertificate is not null &&
                _loadedCertificateRevision == settings.CertificateRevision &&
                string.Equals(_currentCertFingerprint, settings.CertificateFingerprintSha256, StringComparison.OrdinalIgnoreCase))
            {
                return _currentCertificate;
            }

            var loaded = _certificateManager.LoadOrCreateServerCertificate(out string fp);
            if (_currentCertificate is not null)
            {
                RetireCertificateLocked(_currentCertificate);
            }

            _currentCertificate = loaded;
            _currentCertFingerprint = fp;
            _loadedCertificateRevision = settings.CertificateRevision;
            return _currentCertificate;
        }
    }

    private void RetireCertificateLocked(X509Certificate2 oldCert)
    {
        _retiredCertificates.Add(oldCert);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            catch
            {
            }

            lock (_certGate)
            {
                if (_retiredCertificates.Remove(oldCert))
                {
                    try { oldCert.Dispose(); } catch { }
                }
            }
        });
    }

    private void NotifyStatusChanged()
    {
        var handler = StatusChanged;
        if (handler is null)
            return;

        try
        {
            var snap = GetStatusSnapshot();
            handler(snap);
        }
        catch
        {
        }
    }

    private static string? TryExtractBearerToken(IReadOnlyDictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Authorization", out string? rawAuth) || string.IsNullOrWhiteSpace(rawAuth))
            return null;

        const string prefix = "Bearer ";
        string trimmed = rawAuth.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;

        string candidate = trimmed[prefix.Length..].Trim();
        return candidate.Length == 0 ? null : candidate;
    }

    private static string FormatNegotiatedTlsProtocol(SslProtocols protocol) => protocol switch
    {
        SslProtocols.Tls13 => "TLS 1.3",
        SslProtocols.Tls12 => "TLS 1.2",
        _ => "TLS 1.3"
    };

    private static string SafeUnescapeSegment(string raw)
    {
        try
        {
            return Uri.UnescapeDataString(raw);
        }
        catch (UriFormatException)
        {
            return raw;
        }
    }

    private static string SanitizeHeaderFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return "artifact.bin";

        var sb = new StringBuilder(fileName.Length);
        foreach (char c in fileName.Trim())
        {
            if (c is >= ' ' and <= '~' && c is not ('"' or '\\' or '/' or ';' or '\r' or '\n'))
                sb.Append(c);
            else
                sb.Append('_');
        }

        string res = sb.ToString().Trim();
        return res.Length == 0 ? "artifact.bin" : res;
    }

    private static string SanitizeSseToken(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "message";

        var sb = new StringBuilder(name.Length);
        foreach (char c in name.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')
                sb.Append(c);
        }

        return sb.Length > 0 ? sb.ToString() : "message";
    }

    // ==================== Private Request DTOs & Byte Reader ====================

    private sealed record ParsedHttpRequest(
        string Method,
        string Path,
        string QueryString,
        string HttpVersion,
        IReadOnlyDictionary<string, string> Headers,
        byte[] Body);

    private sealed record HttpParseOutcome(
        ParsedHttpRequest? Request,
        int? ErrorStatusCode,
        string? ErrorStatusReason,
        string? ErrorCode,
        string? ErrorMessage);

    private sealed record CreateThreadBodyDto(
        string? Title,
        string? ProjectId,
        string? Mode);

    private sealed record ResolveApprovalBodyDto(
        string? Decision,
        string? ProjectId);

    private sealed record SelectConnectionModelBodyDto(
        string? ConnectionId,
        string? Model,
        string? ThinkingEffort);

    private sealed record RefreshConnectionCatalogBodyDto(
        string? ConnectionId);

    private sealed class BufferedSocketByteReader
    {
        private readonly Stream _stream;
        private byte[] _buf;
        private int _pos;
        private int _len;

        public BufferedSocketByteReader(Stream stream, byte[] initialBytes)
        {
            _stream = stream;
            if (initialBytes.Length > 0)
            {
                _buf = new byte[Math.Max(4096, initialBytes.Length)];
                Buffer.BlockCopy(initialBytes, 0, _buf, 0, initialBytes.Length);
                _len = initialBytes.Length;
            }
            else
            {
                _buf = new byte[4096];
                _len = 0;
            }
        }

        public async Task<string?> ReadAsciiLineAsync(int maxLineLen, CancellationToken ct)
        {
            using var lineMs = new MemoryStream(64);
            while (true)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await _stream.ReadAsync(_buf, ct).ConfigureAwait(false);
                    if (_len == 0)
                        return null;
                }

                byte b = _buf[_pos++];
                if (b == (byte)'\n')
                {
                    byte[] arr = lineMs.ToArray();
                    int trimLen = arr.Length > 0 && arr[^1] == (byte)'\r' ? arr.Length - 1 : arr.Length;
                    return Encoding.ASCII.GetString(arr, 0, trimLen);
                }

                lineMs.WriteByte(b);
                if (lineMs.Length > maxLineLen)
                    return null;
            }
        }

        public async Task<bool> ReadExactAsync(byte[] destination, CancellationToken ct)
        {
            int offset = 0;
            while (offset < destination.Length)
            {
                int avail = _len - _pos;
                if (avail > 0)
                {
                    int toCopy = Math.Min(avail, destination.Length - offset);
                    Buffer.BlockCopy(_buf, _pos, destination, offset, toCopy);
                    _pos += toCopy;
                    offset += toCopy;
                }
                else
                {
                    _pos = 0;
                    _len = await _stream.ReadAsync(_buf, ct).ConfigureAwait(false);
                    if (_len == 0)
                        return false;
                }
            }

            return true;
        }
    }
}
