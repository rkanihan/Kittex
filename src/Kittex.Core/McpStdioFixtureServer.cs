using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public static class McpStdioFixtureServer
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> RunAsync(
        string[] args,
        TextReader? inputOverride = null,
        TextWriter? outputOverride = null,
        bool allowProcessExit = true,
        Action<McpCancelledNotificationTrace>? onCancelledNotification = null,
        CancellationToken cancellationToken = default)
    {
        var options = ParseOptions(args);
        if (inputOverride is null)
            Console.InputEncoding = Utf8NoBom;
        if (outputOverride is null)
            Console.OutputEncoding = Utf8NoBom;

        TextReader reader = inputOverride ?? Console.In;
        TextWriter writer = outputOverride ?? Console.Out;

        using var writeLock = new SemaphoreSlim(1, 1);
        using var traceLock = new SemaphoreSlim(1, 1);
        using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var inFlight = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        var runningTasks = new ConcurrentDictionary<string, Task>(StringComparer.Ordinal);

        var engine = new McpFixtureEngine(
            uriSchemeAuthority: "stdio-fixture",
            serverName: "KittexStdioFixture",
            serverVersion: "1.0.0",
            negotiateVersionOverride: options.NegotiateVersion,
            defaultPageSize: options.DefaultPageSize);

        async Task AppendTraceAsync(object traceObj)
        {
            if (string.IsNullOrWhiteSpace(options.TraceFilePath))
                return;

            string jsonLine = JsonSerializer.Serialize(traceObj, McpJsonOptions.Default);
            await traceLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                string full = Path.GetFullPath(options.TraceFilePath);
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                await File.AppendAllTextAsync(full, jsonLine + "\n", Utf8NoBom, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                traceLock.Release();
            }
        }

        async Task WriteJsonLineAsync(object envelope)
        {
            string line = JsonSerializer.Serialize(envelope, McpJsonOptions.Default);
            await writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(line).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                writeLock.Release();
            }
        }

        try
        {
            while (!shutdownCts.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(shutdownCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (line is null)
                    break;

                if (line.Length > 0 && line[0] == '\uFEFF')
                    line = line[1..];

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                JsonDocument doc;
                try
                {
                    doc = JsonDocument.Parse(line);
                }
                catch (JsonException ex)
                {
                    await WriteJsonLineAsync(new
                    {
                        jsonrpc = "2.0",
                        id = (string?)null,
                        error = new { code = -32700, message = $"Parse error: {ex.Message}" }
                    }).ConfigureAwait(false);
                    continue;
                }

                using (doc)
                {
                    JsonElement root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        continue;

                    string method = McpJsonHelpers.GetString(root, "method") ?? "";
                    bool hasId = root.TryGetProperty("id", out JsonElement idProp) &&
                                 idProp.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                    JsonElement? parameters = root.TryGetProperty("params", out JsonElement pEl) ? pEl.Clone() : null;

                    if (!hasId)
                    {
                        // JSON-RPC Notification
                        if (string.Equals(method, "notifications/initialized", StringComparison.Ordinal))
                        {
                            await AppendTraceAsync(new
                            {
                                @event = "initialized",
                                timestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                            }).ConfigureAwait(false);
                        }
                        else if (string.Equals(method, "notifications/cancelled", StringComparison.Ordinal))
                        {
                            string reqIdKey = "";
                            string? reason = null;
                            if (parameters is { ValueKind: JsonValueKind.Object } cp)
                            {
                                if (cp.TryGetProperty("requestId", out var rId))
                                    reqIdKey = McpJsonHelpers.ExtractIdKey(rId);
                                reason = McpJsonHelpers.GetString(cp, "reason");
                            }

                            var trace = new McpCancelledNotificationTrace(
                                reqIdKey,
                                reason,
                                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                            if (!string.IsNullOrEmpty(reqIdKey) && inFlight.TryGetValue(reqIdKey, out var reqCts))
                            {
                                try { reqCts.Cancel(); } catch { }
                            }

                            onCancelledNotification?.Invoke(trace);
                            await AppendTraceAsync(new
                            {
                                @event = "cancelled",
                                requestId = reqIdKey,
                                reason,
                                timestampUtcMs = trace.ReceivedUtcMs
                            }).ConfigureAwait(false);
                        }

                        continue;
                    }

                    JsonElement clonedId = idProp.Clone();
                    string idKey = McpJsonHelpers.ExtractIdKey(clonedId);
                    var reqCtsLocal = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);
                    inFlight[idKey] = reqCtsLocal;
                    string taskKey = $"{idKey}_{Guid.NewGuid():N}";

                    runningTasks[taskKey] = Task.Run(async () =>
                    {
                        using (reqCtsLocal)
                        {
                            try
                            {
                                var outcome = await engine.DispatchRequestAsync(
                                    idKey,
                                    method,
                                    parameters,
                                    AppendTraceAsync,
                                    reqCtsLocal.Token).ConfigureAwait(false);

                                if (outcome.ShouldCrashProcess)
                                {
                                    await AppendTraceAsync(new
                                    {
                                        @event = "crashed",
                                        exitCode = outcome.CrashExitCode,
                                        timestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                                    }).ConfigureAwait(false);

                                    if (allowProcessExit)
                                    {
                                        Environment.Exit(outcome.CrashExitCode);
                                    }

                                    shutdownCts.Cancel();
                                    return;
                                }

                                if (outcome.ErrorCode.HasValue)
                                {
                                    await WriteJsonLineAsync(new
                                    {
                                        jsonrpc = "2.0",
                                        id = clonedId,
                                        error = new
                                        {
                                            code = outcome.ErrorCode.Value,
                                            message = outcome.ErrorMessage ?? "MCP request failed."
                                        }
                                    }).ConfigureAwait(false);
                                }
                                else
                                {
                                    await WriteJsonLineAsync(new
                                    {
                                        jsonrpc = "2.0",
                                        id = clonedId,
                                        result = outcome.Result
                                    }).ConfigureAwait(false);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                await WriteJsonLineAsync(new
                                {
                                    jsonrpc = "2.0",
                                    id = clonedId,
                                    error = new
                                    {
                                        code = -32800,
                                        message = $"Request '{idKey}' was cancelled."
                                    }
                                }).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                await WriteJsonLineAsync(new
                                {
                                    jsonrpc = "2.0",
                                    id = clonedId,
                                    error = new
                                    {
                                        code = -32603,
                                        message = ex.Message
                                    }
                                }).ConfigureAwait(false);
                            }
                            finally
                            {
                                inFlight.TryRemove(idKey, out _);
                                runningTasks.TryRemove(taskKey, out _);
                            }
                        }
                    });
                }
            }
        }
        finally
        {
            shutdownCts.Cancel();
            try
            {
                await Task.WhenAll(runningTasks.Values).WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        return 0;
    }

    private sealed record StdioFixtureOptions(
        string? NegotiateVersion,
        string? TraceFilePath,
        int? DefaultPageSize);

    private static StdioFixtureOptions ParseOptions(string[] args)
    {
        string? negotiateVersion = null;
        string? traceFile = null;
        int? pageSize = null;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (string.Equals(a, "--negotiate-version", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                negotiateVersion = args[++i];
            }
            else if (string.Equals(a, "--trace-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                traceFile = args[++i];
            }
            else if (string.Equals(a, "--page-size", StringComparison.OrdinalIgnoreCase) &&
                     i + 1 < args.Length &&
                     int.TryParse(args[++i], CultureInfo.InvariantCulture, out int ps) &&
                     ps > 0)
            {
                pageSize = ps;
            }
        }

        return new StdioFixtureOptions(negotiateVersion, traceFile, pageSize);
    }
}

// ==================== Loopback Streamable HTTP MCP Server ====================

public sealed class LoopbackMcpHttpServer : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlightRequests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _activeSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<McpCancelledNotificationTrace> _cancelledNotifications = new();
    private readonly ConcurrentQueue<string> _deletedSessionIds = new();
    private readonly McpFixtureEngine _engine;

    private string? _expectedBearerToken;
    private bool _respondWithSse;
    private bool _requireSessionIdAfterInit;
    private int _crashNextStatusCode;
    private int _dropNextConnection;
    private int _malformedSseNext;
    private string? _redirectNextLocation;
    private int _redirectNextStatusCode = 302;
    private int _totalRequests;
    private int _disposed;

    public LoopbackMcpHttpServer(
        string? expectedBearerToken = "mcp-test-bearer-secret",
        string? negotiateVersionOverride = null,
        bool respondWithSse = true,
        bool requireSessionIdAfterInit = true,
        int? defaultPageSize = null)
    {
        _expectedBearerToken = expectedBearerToken;
        _respondWithSse = respondWithSse;
        _requireSessionIdAfterInit = requireSessionIdAfterInit;
        _engine = new McpFixtureEngine(
            uriSchemeAuthority: "http-fixture",
            serverName: "KittexStreamableHttpFixture",
            serverVersion: "1.0.0",
            negotiateVersionOverride: negotiateVersionOverride,
            defaultPageSize: defaultPageSize);

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Origin = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}");
        EndpointUrl = $"{Origin}/mcp";
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public string Origin { get; }

    public string EndpointUrl { get; }

    public int TotalRequests => Volatile.Read(ref _totalRequests);

    public IReadOnlyList<McpCancelledNotificationTrace> CancelledRequests => _cancelledNotifications.ToArray();

    public IReadOnlyList<string> DeletedSessionIds => _deletedSessionIds.ToArray();

    public void SetExpectedBearerToken(string? bearerToken) =>
        Volatile.Write(ref _expectedBearerToken, bearerToken);

    public void SetRespondWithSse(bool useSse) => _respondWithSse = useSse;

    public void InjectStatusErrorNextRequest(int statusCode = 503) =>
        Interlocked.Exchange(ref _crashNextStatusCode, statusCode);

    public void InjectDropConnectionNextRequest() =>
        Interlocked.Exchange(ref _dropNextConnection, 1);

    public void InjectMalformedSseNextRequest() =>
        Interlocked.Exchange(ref _malformedSseNext, 1);

    public void InjectRedirectNextRequest(string locationUrl, int statusCode = 302)
    {
        _redirectNextStatusCode = statusCode;
        Volatile.Write(ref _redirectNextLocation, locationUrl);
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        foreach (var (_, reqCts) in _inFlightRequests)
        {
            try { reqCts.Cancel(); } catch { }
        }

        try { await _acceptLoop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested)
                    break;
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            await using var stream = client.GetStream();

            var parsed = await SimpleLoopbackHttpParser.ReadRequestAsync(stream, _cts.Token).ConfigureAwait(false);
            if (parsed is null)
                return;

            Interlocked.Increment(ref _totalRequests);

            if (Interlocked.Exchange(ref _dropNextConnection, 0) != 0)
            {
                try { client.Client.LingerState = new LingerOption(enable: true, seconds: 0); } catch { }
                return;
            }

            string? redirectLoc = Interlocked.Exchange(ref _redirectNextLocation, null);
            if (!string.IsNullOrEmpty(redirectLoc))
            {
                await SimpleLoopbackHttpParser.WriteResponseAsync(
                    stream,
                    _redirectNextStatusCode,
                    "Found",
                    "text/plain",
                    ReadOnlyMemory<byte>.Empty,
                    [("Location", redirectLoc)]).ConfigureAwait(false);
                return;
            }

            int injectedStatus = Interlocked.Exchange(ref _crashNextStatusCode, 0);
            if (injectedStatus > 0)
            {
                byte[] errBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new { error = "injected_server_fault", status = injectedStatus }));
                await SimpleLoopbackHttpParser.WriteResponseAsync(
                    stream,
                    injectedStatus,
                    "Server Error",
                    "application/json",
                    errBytes).ConfigureAwait(false);
                return;
            }

            // Validate Bearer Token if configured
            string? expectedToken = Volatile.Read(ref _expectedBearerToken);
            if (!string.IsNullOrEmpty(expectedToken))
            {
                parsed.Headers.TryGetValue("Authorization", out string? authHeader);
                string expectedHeader = $"Bearer {expectedToken}";
                if (!string.Equals(authHeader?.Trim(), expectedHeader, StringComparison.Ordinal))
                {
                    byte[] unauth = Utf8NoBom.GetBytes("""{"error":"unauthorized","message":"Missing or invalid Bearer token."}""");
                    await SimpleLoopbackHttpParser.WriteResponseAsync(
                        stream,
                        401,
                        "Unauthorized",
                        "application/json",
                        unauth,
                        [("WWW-Authenticate", "Bearer")]).ConfigureAwait(false);
                    return;
                }
            }

            parsed.Headers.TryGetValue("Mcp-Session-Id", out string? incomingSessionId);

            if (string.Equals(parsed.Method, "DELETE", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrWhiteSpace(incomingSessionId))
                {
                    _activeSessions.TryRemove(incomingSessionId.Trim(), out _);
                    _deletedSessionIds.Enqueue(incomingSessionId.Trim());
                }

                await SimpleLoopbackHttpParser.WriteResponseAsync(
                    stream,
                    200,
                    "OK",
                    "text/plain",
                    ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
                return;
            }

            if (!string.Equals(parsed.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                byte[] methodErr = Utf8NoBom.GetBytes("""{"error":"method_not_allowed"}""");
                await SimpleLoopbackHttpParser.WriteResponseAsync(
                    stream,
                    405,
                    "Method Not Allowed",
                    "application/json",
                    methodErr).ConfigureAwait(false);
                return;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(parsed.Body);
            }
            catch (JsonException ex)
            {
                byte[] parseErr = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = (string?)null,
                    error = new { code = -32700, message = $"Invalid JSON: {ex.Message}" }
                }));
                await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 400, "Bad Request", "application/json", parseErr).ConfigureAwait(false);
                return;
            }

            using (doc)
            {
                var root = doc.RootElement;
                string rpcMethod = McpJsonHelpers.GetString(root, "method") ?? "";
                bool hasId = root.TryGetProperty("id", out JsonElement idProp) &&
                             idProp.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                JsonElement? parameters = root.TryGetProperty("params", out var pEl) ? pEl.Clone() : null;

                bool isInitialize = string.Equals(rpcMethod, "initialize", StringComparison.Ordinal);
                string sessionId;
                if (isInitialize)
                {
                    sessionId = $"sess_{Guid.NewGuid():N}";
                    _activeSessions[sessionId] = true;
                }
                else
                {
                    if (_requireSessionIdAfterInit &&
                        (string.IsNullOrWhiteSpace(incomingSessionId) || !_activeSessions.ContainsKey(incomingSessionId.Trim())))
                    {
                        byte[] expiredBody = Utf8NoBom.GetBytes("""{"error":"session_not_found","message":"MCP session is missing or expired."}""");
                        await SimpleLoopbackHttpParser.WriteResponseAsync(
                            stream,
                            404,
                            "Not Found",
                            "application/json",
                            expiredBody).ConfigureAwait(false);
                        return;
                    }

                    sessionId = incomingSessionId?.Trim() ?? "";
                }

                var extraHeaders = new List<(string Name, string Value)>();
                if (!string.IsNullOrEmpty(sessionId))
                    extraHeaders.Add(("Mcp-Session-Id", sessionId));

                if (!hasId)
                {
                    // Notification -> 202 Accepted with empty body!
                    if (string.Equals(rpcMethod, "notifications/cancelled", StringComparison.Ordinal))
                    {
                        string reqIdKey = "";
                        string? reason = null;
                        if (parameters is { ValueKind: JsonValueKind.Object } cp)
                        {
                            if (cp.TryGetProperty("requestId", out var rId))
                                reqIdKey = McpJsonHelpers.ExtractIdKey(rId);
                            reason = McpJsonHelpers.GetString(cp, "reason");
                        }

                        var trace = new McpCancelledNotificationTrace(
                            reqIdKey,
                            reason,
                            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                        _cancelledNotifications.Enqueue(trace);

                        if (!string.IsNullOrEmpty(reqIdKey) && _inFlightRequests.TryGetValue(reqIdKey, out var reqCts))
                        {
                            try { reqCts.Cancel(); } catch { }
                        }
                    }

                    await SimpleLoopbackHttpParser.WriteResponseAsync(
                        stream,
                        202,
                        "Accepted",
                        "text/plain",
                        ReadOnlyMemory<byte>.Empty,
                        extraHeaders).ConfigureAwait(false);
                    return;
                }

                if (Interlocked.Exchange(ref _malformedSseNext, 0) != 0)
                {
                    byte[] brokenSse = Utf8NoBom.GetBytes("event: message\ndata: {broken-unterminated-json\n\n");
                    await SimpleLoopbackHttpParser.WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        "text/event-stream",
                        brokenSse,
                        extraHeaders).ConfigureAwait(false);
                    return;
                }

                JsonElement clonedId = idProp.Clone();
                string idKey = McpJsonHelpers.ExtractIdKey(clonedId);
                using var reqCtsLocal = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                _inFlightRequests[idKey] = reqCtsLocal;

                object responseEnvelope;
                try
                {
                    var outcome = await _engine.DispatchRequestAsync(
                        idKey,
                        rpcMethod,
                        parameters,
                        traceSink: null,
                        reqCtsLocal.Token).ConfigureAwait(false);

                    if (outcome.ShouldCrashProcess)
                    {
                        // Simulate sudden server crash on HTTP by aborting TCP socket without HTTP response
                        try { client.Client.LingerState = new LingerOption(enable: true, seconds: 0); } catch { }
                        return;
                    }

                    if (outcome.ErrorCode.HasValue)
                    {
                        responseEnvelope = new
                        {
                            jsonrpc = "2.0",
                            id = clonedId,
                            error = new
                            {
                                code = outcome.ErrorCode.Value,
                                message = outcome.ErrorMessage ?? "MCP HTTP request failed."
                            }
                        };
                    }
                    else
                    {
                        responseEnvelope = new
                        {
                            jsonrpc = "2.0",
                            id = clonedId,
                            result = outcome.Result
                        };
                    }
                }
                catch (OperationCanceledException)
                {
                    responseEnvelope = new
                    {
                        jsonrpc = "2.0",
                        id = clonedId,
                        error = new
                        {
                            code = -32800,
                            message = $"Request '{idKey}' was cancelled."
                        }
                    };
                }
                finally
                {
                    _inFlightRequests.TryRemove(idKey, out _);
                }

                string jsonPayload = JsonSerializer.Serialize(responseEnvelope, McpJsonOptions.Default);
                parsed.Headers.TryGetValue("Accept", out string? acceptHeader);
                bool clientAcceptsSse = acceptHeader is null ||
                                        acceptHeader.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);

                if (_respondWithSse && clientAcceptsSse && !isInitialize)
                {
                    var sseBuilder = new StringBuilder();
                    sseBuilder.Append("event: message\n");
                    sseBuilder.Append("data: ").Append(JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        method = "notifications/progress",
                        @params = new { requestId = idKey, progress = 50, total = 100 }
                    }, McpJsonOptions.Default)).Append("\n\n");
                    sseBuilder.Append("event: message\n");
                    sseBuilder.Append("data: ").Append(jsonPayload).Append("\n\n");

                    byte[] sseBytes = Utf8NoBom.GetBytes(sseBuilder.ToString());
                    await SimpleLoopbackHttpParser.WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        "text/event-stream",
                        sseBytes,
                        extraHeaders).ConfigureAwait(false);
                }
                else
                {
                    byte[] jsonBytes = Utf8NoBom.GetBytes(jsonPayload);
                    await SimpleLoopbackHttpParser.WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        "application/json",
                        jsonBytes,
                        extraHeaders).ConfigureAwait(false);
                }
            }
        }
    }
}

// ==================== Shared MCP Fixture Engine ====================

internal sealed class McpFixtureEngine
{
    private readonly string _uriAuthority;
    private readonly string _serverName;
    private readonly string _serverVersion;
    private readonly string? _negotiateVersionOverride;
    private readonly int? _defaultPageSize;
    private readonly IReadOnlyList<(McpResourceDefinition Def, string Body)> _resources;

    public McpFixtureEngine(
        string uriSchemeAuthority,
        string serverName,
        string serverVersion,
        string? negotiateVersionOverride = null,
        int? defaultPageSize = null)
    {
        _uriAuthority = uriSchemeAuthority;
        _serverName = serverName;
        _serverVersion = serverVersion;
        _negotiateVersionOverride = negotiateVersionOverride;
        _defaultPageSize = defaultPageSize;

        if (string.Equals(uriSchemeAuthority, "http-fixture", StringComparison.OrdinalIgnoreCase))
        {
            _resources =
            [
                (new McpResourceDefinition(
                    Uri: "mcp://http-fixture/docs/cloud-architecture",
                    Name: "cloud-architecture",
                    Title: "HTTP Cloud Architecture",
                    Description: "Remote Streamable HTTP architecture reference document.",
                    MimeType: "text/markdown",
                    Revision: "http-rev-1"),
                 "# HTTP Cloud Architecture\n\nStreamable HTTP MCP endpoint provides origin-bound authenticated context with session tracking (`http-rev-1`)."),
                (new McpResourceDefinition(
                    Uri: "mcp://http-fixture/docs/incident-runbook",
                    Name: "incident-runbook",
                    Title: "HTTP Incident Runbook",
                    Description: "Operational recovery checklist served over Streamable HTTP.",
                    MimeType: "text/plain",
                    Revision: "http-rev-1"),
                 "Incident Runbook (http-rev-1): 1. Verify bearer auth. 2. Inspect Mcp-Session-Id. 3. Confirm graceful fallback on server fault.")
            ];
        }
        else
        {
            _resources =
            [
                (new McpResourceDefinition(
                    Uri: $"mcp://{uriSchemeAuthority}/docs/architecture-brief",
                    Name: "architecture-brief",
                    Title: "Stdio Architecture Brief",
                    Description: "Local stdio MCP fixture architecture overview.",
                    MimeType: "text/markdown",
                    Revision: "stdio-rev-1"),
                 "# Stdio Architecture Brief\n\nKittex connects local MCP stdio servers inside a Win32 Job Object with negotiated protocol revisions (`stdio-rev-1`)."),
                (new McpResourceDefinition(
                    Uri: $"mcp://{uriSchemeAuthority}/docs/security-checklist",
                    Name: "security-checklist",
                    Title: "Stdio Security Checklist",
                    Description: "Security invariants for local MCP tool and resource routing.",
                    MimeType: "text/plain",
                    Revision: "stdio-rev-1"),
                 "Stdio Security Checklist (stdio-rev-1): Route all MCP tool invocations through Work grants and propagate cancellation.")
            ];
        }
    }

    public sealed record EngineDispatchOutcome(
        JsonElement? Result = null,
        int? ErrorCode = null,
        string? ErrorMessage = null,
        bool ShouldCrashProcess = false,
        int CrashExitCode = 137);

    public async Task<EngineDispatchOutcome> DispatchRequestAsync(
        string requestId,
        string method,
        JsonElement? parameters,
        Func<object, Task>? traceSink,
        CancellationToken cancellationToken)
    {
        switch (method)
        {
            case "initialize":
            {
                string clientRequested = parameters is { ValueKind: JsonValueKind.Object } p
                    ? (McpJsonHelpers.GetString(p, "protocolVersion") ?? McpProtocolVersions.Latest)
                    : McpProtocolVersions.Latest;

                string negotiated;
                if (!string.IsNullOrWhiteSpace(_negotiateVersionOverride))
                {
                    string ov = _negotiateVersionOverride.Trim();
                    negotiated = string.Equals(ov, "unsupported", StringComparison.OrdinalIgnoreCase)
                        ? "2020-01-01"
                        : ov;
                }
                else
                {
                    negotiated = McpProtocolVersions.IsSupported(clientRequested)
                        ? clientRequested.Trim()
                        : McpProtocolVersions.Latest;
                }

                var initResult = JsonSerializer.SerializeToElement(new
                {
                    protocolVersion = negotiated,
                    capabilities = new
                    {
                        tools = new { listChanged = false },
                        resources = new { subscribe = false, listChanged = false },
                        prompts = new { listChanged = false }
                    },
                    serverInfo = new
                    {
                        name = _serverName,
                        version = _serverVersion
                    },
                    instructions = $"Connected to {_serverName} ({_uriAuthority})."
                }, McpJsonOptions.Default);

                return new EngineDispatchOutcome(Result: initResult);
            }

            case "ping":
            {
                return new EngineDispatchOutcome(Result: JsonSerializer.SerializeToElement(new { }, McpJsonOptions.Default));
            }

            case "tools/list":
            {
                var tools = new object[]
                {
                    new
                    {
                        name = "echo_context",
                        description = "Echoes a context message back with provider metadata.",
                        inputSchema = McpJsonHelpers.ParseSchema("""
                            {"type":"object","properties":{"message":{"type":"string","description":"Message to echo"}},"required":["message"]}
                            """)
                    },
                    new
                    {
                        name = "analyze_notes",
                        description = "Generates a structured Markdown brief for a given topic.",
                        inputSchema = McpJsonHelpers.ParseSchema("""
                            {"type":"object","properties":{"topic":{"type":"string","description":"Topic to analyze"}},"required":["topic"]}
                            """)
                    },
                    new
                    {
                        name = "slow_cancellable_op",
                        description = "Runs a cooperative long-running operation that responds to notifications/cancelled.",
                        inputSchema = McpJsonHelpers.ParseSchema("""
                            {"type":"object","properties":{"delayMs":{"type":"integer"},"label":{"type":"string"}}}
                            """)
                    },
                    new
                    {
                        name = "crash_server",
                        description = "Simulates an immediate server crash for resilience verification.",
                        inputSchema = McpJsonHelpers.ParseSchema("""
                            {"type":"object","properties":{"exitCode":{"type":"integer"}}}
                            """)
                    }
                };

                return new EngineDispatchOutcome(
                    Result: JsonSerializer.SerializeToElement(new { tools }, McpJsonOptions.Default));
            }

            case "tools/call":
            {
                if (parameters is not { ValueKind: JsonValueKind.Object } callParams)
                    return new EngineDispatchOutcome(ErrorCode: -32602, ErrorMessage: "Missing tools/call params.");

                string toolName = McpJsonHelpers.GetString(callParams, "name") ?? "";
                JsonElement args = callParams.TryGetProperty("arguments", out var aEl) && aEl.ValueKind == JsonValueKind.Object
                    ? aEl
                    : default;

                switch (toolName)
                {
                    case "echo_context":
                    {
                        string msg = McpJsonHelpers.GetString(args, "message") ?? "(empty)";
                        var res = JsonSerializer.SerializeToElement(new
                        {
                            content = new[]
                            {
                                new { type = "text", text = $"[{_serverName}] Echo: {msg}" }
                            },
                            isError = false
                        }, McpJsonOptions.Default);
                        return new EngineDispatchOutcome(Result: res);
                    }

                    case "analyze_notes":
                    {
                        string topic = McpJsonHelpers.GetString(args, "topic") ?? "General";
                        string markdown = $"## Analysis: {topic}\n\n- Source: `{_serverName}`\n- Key takeaway: Scoped analysis completed for **{topic}**.";
                        var res = JsonSerializer.SerializeToElement(new
                        {
                            content = new[]
                            {
                                new { type = "text", text = markdown }
                            },
                            isError = false
                        }, McpJsonOptions.Default);
                        return new EngineDispatchOutcome(Result: res);
                    }

                    case "slow_cancellable_op":
                    {
                        int delayMs = Math.Clamp(McpJsonHelpers.GetInt32(args, "delayMs") ?? 5000, 10, 60_000);
                        string label = McpJsonHelpers.GetString(args, "label") ?? "slow-op";
                        if (traceSink is not null)
                        {
                            await traceSink(new
                            {
                                @event = "tool_started",
                                requestId,
                                tool = toolName,
                                label,
                                delayMs,
                                timestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                            }).ConfigureAwait(false);
                        }

                        await Task.Delay(delayMs, cancellationToken).ConfigureAwait(false);

                        if (traceSink is not null)
                        {
                            await traceSink(new
                            {
                                @event = "tool_completed",
                                requestId,
                                tool = toolName,
                                label,
                                timestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                            }).ConfigureAwait(false);
                        }

                        var res = JsonSerializer.SerializeToElement(new
                        {
                            content = new[]
                            {
                                new { type = "text", text = $"Completed {label} after {delayMs} ms." }
                            },
                            isError = false
                        }, McpJsonOptions.Default);
                        return new EngineDispatchOutcome(Result: res);
                    }

                    case "crash_server":
                    {
                        int code = McpJsonHelpers.GetInt32(args, "exitCode") ?? 137;
                        return new EngineDispatchOutcome(ShouldCrashProcess: true, CrashExitCode: code);
                    }

                    default:
                        return new EngineDispatchOutcome(ErrorCode: -32601, ErrorMessage: $"Unknown MCP tool '{toolName}'.");
                }
            }

            case "resources/list":
            {
                int offset = 0;
                int pageSize = _defaultPageSize ?? _resources.Count;
                if (parameters is { ValueKind: JsonValueKind.Object } rp)
                {
                    if (McpJsonHelpers.GetString(rp, "cursor") is { Length: > 0 } curStr &&
                        int.TryParse(curStr, CultureInfo.InvariantCulture, out int parsedOffset) &&
                        parsedOffset >= 0)
                    {
                        offset = parsedOffset;
                    }

                    if (McpJsonHelpers.GetInt32(rp, "pageSize") is > 0 and int explicitPs)
                    {
                        pageSize = explicitPs;
                    }
                }

                var slice = _resources.Skip(offset).Take(pageSize).Select(r => new
                {
                    uri = r.Def.Uri,
                    name = r.Def.Name,
                    title = r.Def.Title,
                    description = r.Def.Description,
                    mimeType = r.Def.MimeType,
                    revision = r.Def.Revision
                }).ToArray();

                string? nextCursor = offset + slice.Length < _resources.Count
                    ? (offset + slice.Length).ToString(CultureInfo.InvariantCulture)
                    : null;

                return new EngineDispatchOutcome(
                    Result: JsonSerializer.SerializeToElement(new
                    {
                        resources = slice,
                        nextCursor
                    }, McpJsonOptions.Default));
            }

            case "resources/read":
            {
                string uri = parameters is { ValueKind: JsonValueKind.Object } rp
                    ? (McpJsonHelpers.GetString(rp, "uri") ?? "")
                    : "";

                var match = _resources.FirstOrDefault(r => string.Equals(r.Def.Uri, uri, StringComparison.Ordinal));
                if (match.Def is null)
                {
                    return new EngineDispatchOutcome(ErrorCode: -32002, ErrorMessage: $"MCP resource '{uri}' not found.");
                }

                if (traceSink is not null)
                {
                    await traceSink(new
                    {
                        @event = "resource_read",
                        requestId,
                        uri,
                        timestampUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    }).ConfigureAwait(false);
                }

                var res = JsonSerializer.SerializeToElement(new
                {
                    contents = new[]
                    {
                        new
                        {
                            uri = match.Def.Uri,
                            title = match.Def.Title,
                            mimeType = match.Def.MimeType ?? "text/plain",
                            revision = match.Def.Revision,
                            text = match.Body
                        }
                    }
                }, McpJsonOptions.Default);
                return new EngineDispatchOutcome(Result: res);
            }

            case "prompts/list":
            {
                var prompts = new object[]
                {
                    new
                    {
                        name = "code_review_brief",
                        description = "Structured code review prompt focused on a specific subsystem.",
                        arguments = new[]
                        {
                            new { name = "focus", description = "Subsystem or risk area to focus on", required = true }
                        }
                    },
                    new
                    {
                        name = "release_summary",
                        description = "Drafts a concise milestone release summary.",
                        arguments = new[]
                        {
                            new { name = "milestone", description = "Milestone identifier", required = true }
                        }
                    }
                };

                return new EngineDispatchOutcome(
                    Result: JsonSerializer.SerializeToElement(new { prompts }, McpJsonOptions.Default));
            }

            case "prompts/get":
            {
                string name = parameters is { ValueKind: JsonValueKind.Object } pp
                    ? (McpJsonHelpers.GetString(pp, "name") ?? "")
                    : "";
                JsonElement args = parameters is { ValueKind: JsonValueKind.Object } pp2 &&
                                   pp2.TryGetProperty("arguments", out var aEl) &&
                                   aEl.ValueKind == JsonValueKind.Object
                    ? aEl
                    : default;

                if (string.Equals(name, "code_review_brief", StringComparison.Ordinal))
                {
                    string focus = McpJsonHelpers.GetString(args, "focus") ?? "security and correctness";
                    return new EngineDispatchOutcome(
                        Result: JsonSerializer.SerializeToElement(new
                        {
                            description = $"Code review brief for {focus}",
                            messages = new[]
                            {
                                new
                                {
                                    role = "user",
                                    content = new { type = "text", text = $"Review the active project changes with a focus on {focus}." }
                                }
                            }
                        }, McpJsonOptions.Default));
                }

                if (string.Equals(name, "release_summary", StringComparison.Ordinal))
                {
                    string milestone = McpJsonHelpers.GetString(args, "milestone") ?? "M7";
                    return new EngineDispatchOutcome(
                        Result: JsonSerializer.SerializeToElement(new
                        {
                            description = $"Release summary prompt for {milestone}",
                            messages = new[]
                            {
                                new
                                {
                                    role = "user",
                                    content = new { type = "text", text = $"Summarize completed deliverables and verification evidence for {milestone}." }
                                }
                            }
                        }, McpJsonOptions.Default));
                }

                return new EngineDispatchOutcome(ErrorCode: -32602, ErrorMessage: $"Unknown prompt '{name}'.");
            }

            default:
                return new EngineDispatchOutcome(ErrorCode: -32601, ErrorMessage: $"Method '{method}' not found.");
        }
    }
}

// ==================== Minimal Pure-BCL HTTP/1.1 Loopback Parser ====================

internal sealed record ParsedLoopbackHttpRequest(
    string Method,
    string RawTarget,
    string Path,
    string QueryString,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body);

internal static class SimpleLoopbackHttpParser
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<ParsedLoopbackHttpRequest?> ReadRequestAsync(Stream stream, CancellationToken cancellationToken)
    {
        var headerBytes = new List<byte>(1024);
        byte[] one = new byte[1];
        int matchState = 0; // looking for \r\n\r\n

        while (headerBytes.Count < 64 * 1024)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(one.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }

            if (read == 0)
                return null;

            byte b = one[0];
            headerBytes.Add(b);

            matchState = (matchState, b) switch
            {
                (0, (byte)'\r') => 1,
                (1, (byte)'\n') => 2,
                (2, (byte)'\r') => 3,
                (3, (byte)'\n') => 4,
                (_, (byte)'\r') => 1,
                _ => 0
            };

            if (matchState == 4)
                break;
        }

        if (matchState != 4)
            return null;

        string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
        string[] lines = headerText.Split(["\r\n"], StringSplitOptions.None);
        if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
            return null;

        string[] reqParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (reqParts.Length < 2)
            return null;

        string method = reqParts[0].Trim().ToUpperInvariant();
        string rawTarget = reqParts[1].Trim();
        int qIdx = rawTarget.IndexOf('?');
        string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        string query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : "";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            string line = lines[i];
            if (string.IsNullOrEmpty(line))
                break;

            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                string key = line[..colon].Trim();
                string val = line[(colon + 1)..].Trim();
                headers[key] = val;
            }
        }

        int contentLength = 0;
        if (headers.TryGetValue("Content-Length", out string? clRaw) &&
            int.TryParse(clRaw, CultureInfo.InvariantCulture, out int parsedLen) &&
            parsedLen > 0)
        {
            contentLength = Math.Min(parsedLen, 8 * 1024 * 1024);
        }

        byte[] body = contentLength == 0 ? [] : new byte[contentLength];
        int offset = 0;
        while (offset < contentLength)
        {
            int n = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), cancellationToken).ConfigureAwait(false);
            if (n == 0)
                break;
            offset += n;
        }

        if (offset < body.Length)
            Array.Resize(ref body, offset);

        return new ParsedLoopbackHttpRequest(method, rawTarget, path, query, headers, body);
    }

    public static async Task WriteResponseAsync(
        Stream stream,
        int statusCode,
        string reasonPhrase,
        string contentType,
        ReadOnlyMemory<byte> body,
        IEnumerable<(string Name, string Value)>? extraHeaders = null)
    {
        var sb = new StringBuilder(256);
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n"));
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"Content-Type: {contentType}\r\n"));
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"Content-Length: {body.Length}\r\n"));
        sb.Append("Connection: close\r\n");
        if (extraHeaders is not null)
        {
            foreach (var (name, val) in extraHeaders)
            {
                sb.Append(name).Append(": ").Append(val).Append("\r\n");
            }
        }

        sb.Append("\r\n");
        byte[] headerBytes = Utf8NoBom.GetBytes(sb.ToString());
        try
        {
            await stream.WriteAsync(headerBytes).ConfigureAwait(false);
            if (!body.IsEmpty)
                await stream.WriteAsync(body).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public static Dictionary<string, string> ParseQueryOrForm(string raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw))
            return dict;

        string trimmed = raw.TrimStart('?');
        foreach (string pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq >= 0)
            {
                string k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
                string v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                dict[k] = v;
            }
            else
            {
                dict[Uri.UnescapeDataString(pair.Replace('+', ' '))] = "";
            }
        }

        return dict;
    }
}
