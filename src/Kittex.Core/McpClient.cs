using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

// ==================== Local Stdio MCP Transport ====================

public sealed class McpStdioTransport : IMcpTransport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Process _process;
    private IntPtr _jobHandle;
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _stderrRing = new();
    private readonly Task _stdoutLoop;
    private readonly Task _stderrLoop;
    private string? _negotiatedProtocolVersion;
    private int _closed;
    private int _disposed;

    private McpStdioTransport(Process process, IntPtr jobHandle)
    {
        _process = process;
        _jobHandle = jobHandle;
        ProcessId = process.Id;
        _stdoutLoop = Task.Run(ReadStdoutLoopAsync);
        _stderrLoop = Task.Run(ReadStderrLoopAsync);
    }

    public McpTransportKind Kind => McpTransportKind.Stdio;

    public int? ProcessId { get; }

    public string? SessionId => null;

    public string? NegotiatedProtocolVersion => Volatile.Read(ref _negotiatedProtocolVersion);

    public bool IsConnected
    {
        get
        {
            if (Volatile.Read(ref _closed) != 0)
                return false;
            try { return !_process.HasExited; }
            catch { return false; }
        }
    }

    public IReadOnlyList<string> StderrLines => _stderrRing.ToArray();

    public void SetNegotiatedProtocolVersion(string version) =>
        Volatile.Write(ref _negotiatedProtocolVersion, version);

    public static McpStdioTransport Start(
        string command,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        long maxMemoryBytes = ConnectorProcessContainment.DefaultMaxMemoryBytes)
    {
        if (string.IsNullOrWhiteSpace(command))
            throw new WorkspaceValidationException("invalid_argument", "MCP stdio command is required.");

        var psi = new ProcessStartInfo
        {
            FileName = command.Trim(),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom
        };

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            string fullWorkDir = Path.GetFullPath(workingDirectory.Trim());
            if (Directory.Exists(fullWorkDir))
                psi.WorkingDirectory = fullWorkDir;
        }

        if (arguments is not null)
        {
            foreach (string arg in arguments)
            {
                if (arg is not null)
                    psi.ArgumentList.Add(arg);
            }
        }

        PluginHostExecutableResolver.ConfigureDotnetEnvironment(psi);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        try
        {
            if (!proc.Start())
                throw new WorkspaceValidationException("mcp_transport_error", $"Failed to start MCP stdio server '{command}'.");
        }
        catch (Exception ex) when (ex is not WorkspaceException)
        {
            proc.Dispose();
            throw new WorkspaceValidationException("mcp_transport_error", $"Failed to start MCP stdio server '{command}': {ex.Message}", ex);
        }

        IntPtr jobHandle = ConnectorProcessContainment.TryAssignJobObject(proc, maxMemoryBytes);
        return new McpStdioTransport(proc, jobHandle);
    }

    public static McpStdioTransport StartBuiltInFixtureServer(
        string? negotiateVersion = null,
        string? traceFilePath = null,
        string? executableOverride = null)
    {
        var (fileName, args, _) = PluginHostExecutableResolver.ResolveMcpFixtureServerCommand(
            negotiateVersion: negotiateVersion,
            traceFilePath: traceFilePath,
            executableOverride: executableOverride);
        return Start(fileName, args);
    }

    public async Task<JsonElement> SendRequestAsync(
        string requestId,
        string method,
        JsonElement? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        if (!IsConnected)
            throw new WorkspaceValidationException("mcp_transport_error", "MCP stdio server process is not running.");

        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = tcs;

        var payloadObj = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId,
            ["method"] = method
        };
        if (parameters.HasValue && parameters.Value.ValueKind != JsonValueKind.Undefined)
            payloadObj["params"] = parameters.Value;

        try
        {
            await WriteJsonLineAsync(payloadObj).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _pending.TryRemove(requestId, out _);
            throw new WorkspaceValidationException("mcp_transport_error", $"Failed to write to MCP stdio server: {ex.Message}", ex);
        }

        using var reg = cancellationToken.Register(() =>
        {
            if (_pending.TryRemove(requestId, out var waiter))
                waiter.TrySetCanceled(cancellationToken);
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    public async Task SendNotificationAsync(
        string method,
        JsonElement? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _disposed) != 0)
            return;

        cancellationToken.ThrowIfCancellationRequested();

        var payloadObj = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (parameters.HasValue && parameters.Value.ValueKind != JsonValueKind.Undefined)
            payloadObj["params"] = parameters.Value;

        await WriteJsonLineAsync(payloadObj, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteJsonLineAsync(object envelope, CancellationToken cancellationToken = default)
    {
        string line = JsonSerializer.Serialize(envelope, McpJsonOptions.Default);
        await _stdinLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_process.HasExited)
                throw new WorkspaceValidationException("mcp_transport_error", "MCP stdio server process has exited.");
            await _process.StandardInput.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _stdinLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync()
    {
        try
        {
            while (true)
            {
                string? line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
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
                    FaultAllPending(new WorkspaceValidationException(
                        "mcp_transport_error",
                        $"MCP stdio server emitted malformed JSON output: {ex.Message}",
                        ex));
                    ConnectorProcessContainment.KillProcessTreeBestEffort(_process);
                    return;
                }

                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        continue;

                    if (!root.TryGetProperty("id", out var idEl) ||
                        idEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    {
                        // Server-to-client notification; ignore cleanly.
                        continue;
                    }

                    string idKey = McpJsonHelpers.ExtractIdKey(idEl);
                    if (!_pending.TryRemove(idKey, out var waiter))
                        continue;

                    if (root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
                    {
                        int code = McpJsonHelpers.GetInt32(errEl, "code") ?? -32603;
                        string msg = McpJsonHelpers.GetString(errEl, "message") ?? "MCP server error.";
                        JsonElement? data = errEl.TryGetProperty("data", out var dEl) ? dEl.Clone() : null;
                        waiter.TrySetException(new McpRpcException(code, msg, errorData: data));
                    }
                    else if (root.TryGetProperty("result", out var resEl))
                    {
                        waiter.TrySetResult(resEl.Clone());
                    }
                    else
                    {
                        waiter.TrySetException(new WorkspaceValidationException(
                            "mcp_transport_error",
                            "MCP stdio response missing both 'result' and 'error'."));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            FaultAllPending(new WorkspaceValidationException(
                "mcp_transport_error",
                $"MCP stdio reader faulted: {ex.Message}",
                ex));
        }
        finally
        {
            Interlocked.Exchange(ref _closed, 1);
            int? exitCode = null;
            try { if (_process.HasExited) exitCode = _process.ExitCode; } catch { }
            string stderrSummary = string.Join(" | ", _stderrRing);
            string detail = string.IsNullOrWhiteSpace(stderrSummary)
                ? $"exitCode={exitCode?.ToString() ?? "unknown"}"
                : $"exitCode={exitCode?.ToString() ?? "unknown"}: {stderrSummary}";
            FaultAllPending(new WorkspaceValidationException(
                "mcp_transport_error",
                $"MCP stdio server terminated unexpectedly ({detail})."));
        }
    }

    private async Task ReadStderrLoopAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (_stderrRing.Count >= 24)
                    _stderrRing.TryDequeue(out _);
                _stderrRing.Enqueue(line);
            }
        }
        catch
        {
        }
    }

    private void FaultAllPending(Exception error)
    {
        foreach (var kv in _pending)
        {
            if (_pending.TryRemove(kv.Key, out var waiter))
                waiter.TrySetException(error);
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _ = cancellationToken;
        if (Interlocked.Exchange(ref _closed, 1) != 0)
            return;

        FaultAllPending(new WorkspaceValidationException("mcp_server_disconnected", "MCP stdio server was disconnected."));
        try { _process.StandardInput.Close(); } catch { }

        ConnectorProcessContainment.KillProcessTreeBestEffort(_process);
        try
        {
            using var waitCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            var loopsToWait = new List<Task>(2);
            if (Task.CurrentId != _stdoutLoop.Id)
                loopsToWait.Add(_stdoutLoop);
            if (Task.CurrentId != _stderrLoop.Id)
                loopsToWait.Add(_stderrLoop);
            if (loopsToWait.Count > 0)
                await Task.WhenAll(loopsToWait).WaitAsync(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await DisconnectAsync().ConfigureAwait(false);
        try { _process.Dispose(); } catch { }
        try { _stdinLock.Dispose(); } catch { }
        ConnectorProcessContainment.CloseJobObject(Interlocked.Exchange(ref _jobHandle, IntPtr.Zero));
    }
}

// ==================== Authenticated Streamable HTTP MCP Transport ====================

public sealed class McpStreamableHttpTransport : IMcpTransport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Uri _endpointUri;
    private readonly string _configuredOrigin;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<string?>? _bearerTokenProvider;
    private string? _sessionId;
    private string? _negotiatedProtocolVersion;
    private int _disconnected;
    private int _disposed;

    public McpStreamableHttpTransport(
        string endpointUrl,
        Func<string?>? bearerTokenProvider = null,
        HttpClient? httpClient = null,
        string? configuredOrigin = null)
    {
        if (string.IsNullOrWhiteSpace(endpointUrl) || !Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri))
            throw new WorkspaceValidationException("invalid_endpoint_url", $"Invalid MCP Streamable HTTP endpoint '{endpointUrl}'.");

        try
        {
            _configuredOrigin = string.IsNullOrWhiteSpace(configuredOrigin)
                ? OriginCredentialGuard.NormalizeOrigin(uri)
                : OriginCredentialGuard.NormalizeOrigin(configuredOrigin);
            OriginCredentialGuard.EnsureSameOrigin(_configuredOrigin, uri);
        }
        catch (ProviderException ex)
        {
            throw new WorkspaceValidationException("origin_mismatch", ex.Message, ex);
        }

        _endpointUri = uri;
        _bearerTokenProvider = bearerTokenProvider;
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
    }

    public McpTransportKind Kind => McpTransportKind.StreamableHttp;

    public bool IsConnected => Volatile.Read(ref _disconnected) == 0 && Volatile.Read(ref _disposed) == 0;

    public int? ProcessId => null;

    public string? SessionId => Volatile.Read(ref _sessionId);

    public string? NegotiatedProtocolVersion => Volatile.Read(ref _negotiatedProtocolVersion);

    public string EndpointOrigin => _configuredOrigin;

    public void SetNegotiatedProtocolVersion(string version) =>
        Volatile.Write(ref _negotiatedProtocolVersion, version);

    public async Task<JsonElement> SendRequestAsync(
        string requestId,
        string method,
        JsonElement? parameters = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!IsConnected)
            throw new WorkspaceValidationException("mcp_server_disconnected", "MCP Streamable HTTP transport is disconnected.");

        cancellationToken.ThrowIfCancellationRequested();

        var payloadObj = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["jsonrpc"] = "2.0",
            ["id"] = requestId,
            ["method"] = method
        };
        if (parameters.HasValue && parameters.Value.ValueKind != JsonValueKind.Undefined)
            payloadObj["params"] = parameters.Value;

        string jsonBody = JsonSerializer.Serialize(payloadObj, McpJsonOptions.Default);

        using var request = BuildHttpRequest(HttpMethod.Post, jsonBody);
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException(
                "mcp_transport_error",
                $"MCP Streamable HTTP request failed: {ex.Message}",
                ex);
        }

        using (response)
        {
            InspectRedirectOrThrow(response);
            CaptureSessionIdHeader(response);
            ThrowIfErrorHttpStatus(response.StatusCode);

            string mediaType = response.Content.Headers.ContentType?.MediaType ?? "application/json";
            if (string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                return await ReadSseRpcResponseAsync(response, requestId, cancellationToken).ConfigureAwait(false);
            }

            byte[] bodyBytes;
            try
            {
                bodyBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new WorkspaceValidationException(
                    "mcp_transport_error",
                    $"Failed reading MCP Streamable HTTP response body: {ex.Message}",
                    ex);
            }

            return ParseSingleRpcResponse(bodyBytes, requestId);
        }
    }

    public async Task SendNotificationAsync(
        string method,
        JsonElement? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConnected)
            return;

        cancellationToken.ThrowIfCancellationRequested();

        var payloadObj = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (parameters.HasValue && parameters.Value.ValueKind != JsonValueKind.Undefined)
            payloadObj["params"] = parameters.Value;

        string jsonBody = JsonSerializer.Serialize(payloadObj, McpJsonOptions.Default);
        using var request = BuildHttpRequest(HttpMethod.Post, jsonBody);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException(
                "mcp_transport_error",
                $"MCP Streamable HTTP notification '{method}' failed: {ex.Message}",
                ex);
        }

        using (response)
        {
            InspectRedirectOrThrow(response);
            CaptureSessionIdHeader(response);

            // Per MCP 2025-03-26 Streamable HTTP specification:
            // Notifications return 202 Accepted (or 200 OK / 204 No Content) with an empty body!
            if (response.StatusCode is HttpStatusCode.Accepted or HttpStatusCode.OK or HttpStatusCode.NoContent)
            {
                return;
            }

            ThrowIfErrorHttpStatus(response.StatusCode);
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _disconnected, 1) != 0)
            return;

        string? activeSessionId = Interlocked.Exchange(ref _sessionId, null);
        if (!string.IsNullOrWhiteSpace(activeSessionId))
        {
            try
            {
                using var deleteCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deleteCts.CancelAfter(TimeSpan.FromMilliseconds(500));

                OriginCredentialGuard.EnsureSameOrigin(_configuredOrigin, _endpointUri);
                using var deleteReq = new HttpRequestMessage(HttpMethod.Delete, _endpointUri);
                deleteReq.Headers.TryAddWithoutValidation("Mcp-Session-Id", activeSessionId);
                string? bearer = _bearerTokenProvider?.Invoke();
                if (!string.IsNullOrWhiteSpace(bearer) && ProviderHttp.IsValidKey(bearer))
                {
                    deleteReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                }

                using var resp = await _httpClient.SendAsync(deleteReq, deleteCts.Token).ConfigureAwait(false);
                _ = resp;
            }
            catch
            {
                // Best-effort session DELETE; never fail local disconnect if remote server is down.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await DisconnectAsync().ConfigureAwait(false);
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    private HttpRequestMessage BuildHttpRequest(HttpMethod method, string jsonBody)
    {
        try
        {
            OriginCredentialGuard.EnsureSameOrigin(_configuredOrigin, _endpointUri);
        }
        catch (ProviderException ex)
        {
            throw new WorkspaceValidationException("origin_mismatch", ex.Message, ex);
        }

        var req = new HttpRequestMessage(method, _endpointUri)
        {
            Content = new StringContent(jsonBody, Utf8NoBom, "application/json")
        };

        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        string? bearer = _bearerTokenProvider?.Invoke();
        if (!string.IsNullOrWhiteSpace(bearer))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer.Trim());
        }

        string? sessId = SessionId;
        if (!string.IsNullOrWhiteSpace(sessId))
        {
            req.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessId);
        }

        string? negVer = NegotiatedProtocolVersion;
        if (!string.IsNullOrWhiteSpace(negVer))
        {
            req.Headers.TryAddWithoutValidation("MCP-Protocol-Version", negVer);
        }

        return req;
    }

    private void InspectRedirectOrThrow(HttpResponseMessage response)
    {
        try
        {
            OriginCredentialGuard.InspectResponseRedirect(_configuredOrigin, _endpointUri, response);
        }
        catch (ProviderException ex) when (ex.Kind == ProviderErrorKind.OriginMismatch)
        {
            throw new WorkspaceValidationException("origin_mismatch", ex.Message, ex);
        }
        catch (ProviderException ex)
        {
            throw new WorkspaceValidationException("mcp_transport_error", ex.Message, ex);
        }
    }

    private void CaptureSessionIdHeader(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var values))
        {
            string? first = values.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v));
            if (!string.IsNullOrWhiteSpace(first))
            {
                Volatile.Write(ref _sessionId, first.Trim());
            }
        }
    }

    private static void ThrowIfErrorHttpStatus(HttpStatusCode statusCode)
    {
        int code = (int)statusCode;
        if (code is >= 200 and < 300)
            return;

        if (statusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new WorkspaceValidationException(
                "mcp_auth_failed",
                $"MCP Streamable HTTP server rejected authentication (HTTP {code}).");
        }

        if (statusCode == HttpStatusCode.NotFound)
        {
            throw new WorkspaceValidationException(
                "mcp_session_expired",
                "MCP Streamable HTTP session expired or endpoint was not found (HTTP 404).");
        }

        throw new WorkspaceValidationException(
            "mcp_transport_error",
            $"MCP Streamable HTTP server returned HTTP {code}.");
    }

    private static async Task<JsonElement> ReadSseRpcResponseAsync(
        HttpResponseMessage response,
        string expectedRequestId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var reader = ProviderHttp.CreateEventReader(stream);

            while (await ProviderHttp.ReadEventDataAsync(reader, cancellationToken).ConfigureAwait(false) is { } eventData)
            {
                string trimmed = eventData.Trim();
                if (trimmed.Length == 0)
                    continue;

                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in root.EnumerateArray())
                    {
                        if (TryMatchRpcEnvelope(item, expectedRequestId, out var matched))
                            return matched;
                    }
                }
                else if (root.ValueKind == JsonValueKind.Object)
                {
                    if (TryMatchRpcEnvelope(root, expectedRequestId, out var matched))
                        return matched;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (WorkspaceException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException(
                "mcp_transport_error",
                $"MCP Streamable HTTP SSE stream terminated or emitted malformed JSON: {ex.Message}",
                ex);
        }

        throw new WorkspaceValidationException(
            "mcp_transport_error",
            $"MCP Streamable HTTP SSE stream closed before delivering response for request '{expectedRequestId}'.");
    }

    private static JsonElement ParseSingleRpcResponse(byte[] bodyBytes, string expectedRequestId)
    {
        if (bodyBytes.Length == 0)
        {
            throw new WorkspaceValidationException(
                "mcp_transport_error",
                $"MCP Streamable HTTP server returned an empty body for request '{expectedRequestId}'.");
        }

        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                {
                    if (TryMatchRpcEnvelope(item, expectedRequestId, out var matched))
                        return matched;
                }
            }
            else if (root.ValueKind == JsonValueKind.Object &&
                     TryMatchRpcEnvelope(root, expectedRequestId, out var matched))
            {
                return matched;
            }
        }
        catch (WorkspaceException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new WorkspaceValidationException(
                "mcp_transport_error",
                $"MCP Streamable HTTP server returned malformed JSON: {ex.Message}",
                ex);
        }

        throw new WorkspaceValidationException(
            "mcp_transport_error",
            $"MCP Streamable HTTP response did not match request ID '{expectedRequestId}'.");
    }

    private static bool TryMatchRpcEnvelope(JsonElement envelope, string expectedRequestId, out JsonElement resultElement)
    {
        resultElement = default;
        if (envelope.ValueKind != JsonValueKind.Object)
            return false;

        if (!envelope.TryGetProperty("id", out var idEl) || idEl.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return false;

        string idKey = McpJsonHelpers.ExtractIdKey(idEl);
        if (!string.Equals(idKey, expectedRequestId, StringComparison.Ordinal))
            return false;

        if (envelope.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
        {
            int code = McpJsonHelpers.GetInt32(errEl, "code") ?? -32603;
            string msg = McpJsonHelpers.GetString(errEl, "message") ?? "MCP server error.";
            JsonElement? data = errEl.TryGetProperty("data", out var dEl) ? dEl.Clone() : null;
            throw new McpRpcException(code, msg, errorData: data);
        }

        if (envelope.TryGetProperty("result", out var resEl))
        {
            resultElement = resEl.Clone();
            return true;
        }

        throw new WorkspaceValidationException(
            "mcp_transport_error",
            "MCP JSON-RPC response missing both 'result' and 'error'.");
    }
}

// ==================== MCP Client (Protocol Negotiation, Discovery, Invocation & Cancellation) ====================

public sealed class McpClient : IAsyncDisposable
{
    private readonly IMcpTransport _transport;
    private int _disposed;

    private McpClient(IMcpTransport transport, McpInitializeResult initializeResult)
    {
        _transport = transport;
        InitializeResult = initializeResult;
    }

    public IMcpTransport Transport => _transport;

    public McpInitializeResult InitializeResult { get; }

    public string NegotiatedProtocolVersion => InitializeResult.NegotiatedProtocolVersion;

    public McpImplementationInfo ServerInfo => InitializeResult.ServerInfo;

    public McpServerCapabilities ServerCapabilities => InitializeResult.Capabilities;

    public bool IsConnected => Volatile.Read(ref _disposed) == 0 && _transport.IsConnected;

    public int? ProcessId => _transport.ProcessId;

    public string? SessionId => _transport.SessionId;

    public static async Task<McpClient> ConnectAndInitializeAsync(
        IMcpTransport transport,
        string? requestedProtocolVersion = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transport);
        string requested = string.IsNullOrWhiteSpace(requestedProtocolVersion)
            ? McpProtocolVersions.Latest
            : requestedProtocolVersion.Trim();

        string initReqId = $"init_{Guid.NewGuid():N}";
        var initParams = JsonSerializer.SerializeToElement(new
        {
            protocolVersion = requested,
            capabilities = new
            {
                roots = new { listChanged = false }
            },
            clientInfo = new
            {
                name = "Kittex",
                version = "0.1.0-dev"
            }
        }, McpJsonOptions.Default);

        JsonElement initRes;
        try
        {
            initRes = await transport.SendRequestAsync(initReqId, "initialize", initParams, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        string? negotiated = McpJsonHelpers.GetString(initRes, "protocolVersion");
        if (!McpProtocolVersions.IsSupported(negotiated))
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw new WorkspaceValidationException(
                "unsupported_mcp_protocol_version",
                $"MCP server returned unsupported protocol version '{negotiated ?? "(missing)"}'. Supported versions: {string.Join(", ", McpProtocolVersions.Supported)}.");
        }

        string normVersion = negotiated!.Trim();
        transport.SetNegotiatedProtocolVersion(normVersion);

        string serverName = "UnknownMcpServer";
        string serverVersion = "0.0.0";
        if (initRes.TryGetProperty("serverInfo", out var sInfo) && sInfo.ValueKind == JsonValueKind.Object)
        {
            serverName = McpJsonHelpers.GetString(sInfo, "name") ?? serverName;
            serverVersion = McpJsonHelpers.GetString(sInfo, "version") ?? serverVersion;
        }

        bool hasTools = false;
        bool hasResources = false;
        bool hasPrompts = false;
        string rawCapsJson = "{}";
        if (initRes.TryGetProperty("capabilities", out var capsEl) && capsEl.ValueKind == JsonValueKind.Object)
        {
            rawCapsJson = capsEl.GetRawText();
            hasTools = capsEl.TryGetProperty("tools", out var t) && t.ValueKind == JsonValueKind.Object;
            hasResources = capsEl.TryGetProperty("resources", out var r) && r.ValueKind == JsonValueKind.Object;
            hasPrompts = capsEl.TryGetProperty("prompts", out var p) && p.ValueKind == JsonValueKind.Object;
        }

        string? instructions = McpJsonHelpers.GetString(initRes, "instructions");

        try
        {
            await transport.SendNotificationAsync("notifications/initialized", null, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        var parsedInit = new McpInitializeResult(
            NegotiatedProtocolVersion: normVersion,
            ServerInfo: new McpImplementationInfo(serverName, serverVersion),
            Capabilities: new McpServerCapabilities(hasTools, hasResources, hasPrompts, rawCapsJson),
            Instructions: instructions);

        return new McpClient(transport, parsedInit);
    }

    public async Task<IReadOnlyList<McpToolDefinition>> ListToolsAsync(CancellationToken cancellationToken = default)
    {
        var tools = new List<McpToolDefinition>();
        string? cursor = null;
        for (int page = 0; page < 32; page++)
        {
            JsonElement? reqParams = cursor is null
                ? null
                : JsonSerializer.SerializeToElement(new { cursor }, McpJsonOptions.Default);

            var res = await _transport.SendRequestAsync(
                $"tools_list_{Guid.NewGuid():N}",
                "tools/list",
                reqParams,
                cancellationToken).ConfigureAwait(false);

            if (res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("tools", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    string? name = McpJsonHelpers.GetString(item, "name");
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    string desc = McpJsonHelpers.GetString(item, "description") ?? "";
                    JsonElement schema = item.TryGetProperty("inputSchema", out var sEl) && sEl.ValueKind == JsonValueKind.Object
                        ? sEl.Clone()
                        : McpJsonHelpers.EmptyObjectSchema();
                    tools.Add(new McpToolDefinition(name.Trim(), desc, schema));
                }
            }

            cursor = McpJsonHelpers.GetString(res, "nextCursor");
            if (string.IsNullOrWhiteSpace(cursor))
                break;
        }

        return tools;
    }

    public async Task<McpResourceListPage> ListResourcesPageAsync(
        string? cursor = null,
        int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        JsonElement? reqParams = null;
        if (!string.IsNullOrWhiteSpace(cursor) || pageSize.HasValue)
        {
            reqParams = JsonSerializer.SerializeToElement(new
            {
                cursor = string.IsNullOrWhiteSpace(cursor) ? null : cursor,
                pageSize
            }, McpJsonOptions.Default);
        }

        var res = await _transport.SendRequestAsync(
            $"res_list_{Guid.NewGuid():N}",
            "resources/list",
            reqParams,
            cancellationToken).ConfigureAwait(false);

        var items = new List<McpResourceDefinition>();
        if (res.ValueKind == JsonValueKind.Object &&
            res.TryGetProperty("resources", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string? uri = McpJsonHelpers.GetString(item, "uri");
                if (string.IsNullOrWhiteSpace(uri))
                    continue;
                string name = McpJsonHelpers.GetString(item, "name") ?? uri.Trim();
                string? title = McpJsonHelpers.GetString(item, "title");
                string? desc = McpJsonHelpers.GetString(item, "description");
                string? mime = McpJsonHelpers.GetString(item, "mimeType");
                string? rev = McpJsonHelpers.GetString(item, "revision");
                items.Add(new McpResourceDefinition(uri.Trim(), name, title, desc, mime, rev));
            }
        }

        string? nextCursor = McpJsonHelpers.GetString(res, "nextCursor");
        return new McpResourceListPage(items, string.IsNullOrWhiteSpace(nextCursor) ? null : nextCursor);
    }

    public async Task<IReadOnlyList<McpResourceDefinition>> ListAllResourcesAsync(
        int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        var all = new List<McpResourceDefinition>();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);

        for (int page = 0; page < 64; page++)
        {
            var res = await ListResourcesPageAsync(cursor, pageSize, cancellationToken).ConfigureAwait(false);
            all.AddRange(res.Resources);
            if (string.IsNullOrWhiteSpace(res.NextCursor) || !seenCursors.Add(res.NextCursor))
                break;
            cursor = res.NextCursor;
        }

        return all;
    }

    public async Task<McpResourceReadResult> ReadResourceAsync(
        string resourceUri,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(resourceUri))
            throw new WorkspaceValidationException("invalid_argument", "MCP resource URI is required.");

        var reqParams = JsonSerializer.SerializeToElement(new { uri = resourceUri.Trim() }, McpJsonOptions.Default);
        var res = await _transport.SendRequestAsync(
            $"res_read_{Guid.NewGuid():N}",
            "resources/read",
            reqParams,
            cancellationToken).ConfigureAwait(false);

        var contents = new List<McpResourceContentItem>();
        if (res.ValueKind == JsonValueKind.Object &&
            res.TryGetProperty("contents", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string uri = McpJsonHelpers.GetString(item, "uri") ?? resourceUri.Trim();
                string? mime = McpJsonHelpers.GetString(item, "mimeType");
                string? text = McpJsonHelpers.GetString(item, "text");
                string? blobB64 = McpJsonHelpers.GetString(item, "blob");
                string? rev = McpJsonHelpers.GetString(item, "revision");
                string? title = McpJsonHelpers.GetString(item, "title");
                byte[]? blobBytes = null;
                if (!string.IsNullOrEmpty(blobB64))
                {
                    try { blobBytes = Convert.FromBase64String(blobB64); } catch { }
                }

                contents.Add(new McpResourceContentItem(uri, mime, text, blobBytes, rev, title));
            }
        }

        if (contents.Count == 0)
        {
            throw new WorkspaceNotFoundException("resource_not_found", $"MCP resource '{resourceUri}' returned empty contents.");
        }

        return new McpResourceReadResult(contents);
    }

    public async Task<IReadOnlyList<McpPromptDefinition>> ListPromptsAsync(CancellationToken cancellationToken = default)
    {
        var prompts = new List<McpPromptDefinition>();
        string? cursor = null;
        for (int page = 0; page < 32; page++)
        {
            JsonElement? reqParams = cursor is null
                ? null
                : JsonSerializer.SerializeToElement(new { cursor }, McpJsonOptions.Default);

            var res = await _transport.SendRequestAsync(
                $"prompts_list_{Guid.NewGuid():N}",
                "prompts/list",
                reqParams,
                cancellationToken).ConfigureAwait(false);

            if (res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("prompts", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    string? name = McpJsonHelpers.GetString(item, "name");
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    string? desc = McpJsonHelpers.GetString(item, "description");
                    var argsList = new List<McpPromptArgument>();
                    if (item.TryGetProperty("arguments", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in argsEl.EnumerateArray())
                        {
                            string? argName = McpJsonHelpers.GetString(a, "name");
                            if (string.IsNullOrWhiteSpace(argName))
                                continue;
                            argsList.Add(new McpPromptArgument(
                                argName.Trim(),
                                McpJsonHelpers.GetString(a, "description"),
                                McpJsonHelpers.GetBool(a, "required")));
                        }
                    }

                    prompts.Add(new McpPromptDefinition(name.Trim(), desc, argsList));
                }
            }

            cursor = McpJsonHelpers.GetString(res, "nextCursor");
            if (string.IsNullOrWhiteSpace(cursor))
                break;
        }

        return prompts;
    }

    public async Task<McpPromptGetResult> GetPromptAsync(
        string promptName,
        IReadOnlyDictionary<string, string>? arguments = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(promptName))
            throw new WorkspaceValidationException("invalid_argument", "Prompt name is required.");

        var reqParams = JsonSerializer.SerializeToElement(new
        {
            name = promptName.Trim(),
            arguments = arguments ?? new Dictionary<string, string>()
        }, McpJsonOptions.Default);

        var res = await _transport.SendRequestAsync(
            $"prompts_get_{Guid.NewGuid():N}",
            "prompts/get",
            reqParams,
            cancellationToken).ConfigureAwait(false);

        string? desc = McpJsonHelpers.GetString(res, "description");
        var messages = new List<McpPromptMessage>();
        if (res.ValueKind == JsonValueKind.Object &&
            res.TryGetProperty("messages", out var msgArr) &&
            msgArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in msgArr.EnumerateArray())
            {
                string role = McpJsonHelpers.GetString(m, "role") ?? "user";
                string text = "";
                string contentType = "text";
                if (m.TryGetProperty("content", out var cEl))
                {
                    if (cEl.ValueKind == JsonValueKind.String)
                    {
                        text = cEl.GetString() ?? "";
                    }
                    else if (cEl.ValueKind == JsonValueKind.Object)
                    {
                        contentType = McpJsonHelpers.GetString(cEl, "type") ?? "text";
                        text = McpJsonHelpers.GetString(cEl, "text") ?? "";
                    }
                }

                messages.Add(new McpPromptMessage(role, text, contentType));
            }
        }

        return new McpPromptGetResult(desc, messages);
    }

    public async Task<McpToolCallResult> CallToolAsync(
        string toolName,
        JsonElement? arguments = null,
        CancellationToken cancellationToken = default,
        string cancellationReason = "Cancelled by user",
        Action<string>? onRequestIdAssigned = null)
    {
        if (string.IsNullOrWhiteSpace(toolName))
            throw new WorkspaceValidationException("invalid_argument", "MCP tool name is required.");

        string rpcId = $"rpc_{Guid.NewGuid():N}";
        onRequestIdAssigned?.Invoke(rpcId);

        JsonElement effArgs = arguments is { ValueKind: JsonValueKind.Object } obj
            ? obj
            : JsonSerializer.SerializeToElement(new { }, McpJsonOptions.Default);

        var reqParams = JsonSerializer.SerializeToElement(new
        {
            name = toolName.Trim(),
            arguments = effArgs
        }, McpJsonOptions.Default);

        JsonElement res;
        try
        {
            res = await _transport.SendRequestAsync(rpcId, "tools/call", reqParams, cancellationToken).ConfigureAwait(false);
        }
        catch (McpRpcException rpcEx) when (rpcEx.RpcCode == -32800 && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(rpcEx.Message, rpcEx, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await FlushCancelledNotificationBestEffortAsync(rpcId, cancellationReason).ConfigureAwait(false);
            throw;
        }

        bool isError = McpJsonHelpers.GetBool(res, "isError");
        JsonElement? structured = res.TryGetProperty("structuredContent", out var scEl) &&
                                  scEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? scEl.Clone()
            : null;

        var blocks = new List<McpContentBlock>();
        if (res.ValueKind == JsonValueKind.Object &&
            res.TryGetProperty("content", out var arr) &&
            arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                string type = McpJsonHelpers.GetString(item, "type") ?? "text";
                string? text = McpJsonHelpers.GetString(item, "text");
                string? mime = McpJsonHelpers.GetString(item, "mimeType");
                string? data = McpJsonHelpers.GetString(item, "data");
                string? resUri = null;
                if (item.TryGetProperty("resource", out var resEl) && resEl.ValueKind == JsonValueKind.Object)
                {
                    resUri = McpJsonHelpers.GetString(resEl, "uri");
                    text ??= McpJsonHelpers.GetString(resEl, "text");
                    mime ??= McpJsonHelpers.GetString(resEl, "mimeType");
                }

                blocks.Add(new McpContentBlock(type, text, mime, data, resUri));
            }
        }

        return new McpToolCallResult(blocks, isError, structured);
    }

    public async Task FlushCancelledNotificationBestEffortAsync(string requestId, string reason = "Cancelled by user")
    {
        if (!_transport.IsConnected || string.IsNullOrWhiteSpace(requestId))
            return;

        try
        {
            using var flushCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var cancelParams = JsonSerializer.SerializeToElement(new
            {
                requestId,
                reason
            }, McpJsonOptions.Default);

            await _transport.SendNotificationAsync("notifications/cancelled", cancelParams, flushCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort bounded flush so cancellation never hangs if transport already died.
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default) =>
        await _transport.DisconnectAsync(cancellationToken).ConfigureAwait(false);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        await _transport.DisposeAsync().ConfigureAwait(false);
    }
}

// ==================== Persistent MCP Server Session & Vault Manager ====================

public sealed record McpServerCatalogSnapshot(
    string ServerId,
    string ServerLabel,
    McpTransportKind TransportKind,
    string NegotiatedProtocolVersion,
    IReadOnlyList<McpToolDefinition> Tools,
    IReadOnlyList<McpResourceDefinition> Resources,
    IReadOnlyList<McpPromptDefinition> Prompts);

public sealed class McpServerManager : IAsyncDisposable, IDisposable
{
    private readonly WorkspaceStore _store;
    private readonly IConnectorSecretStore _secretStore;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, McpClient> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, McpServerCatalogSnapshot> _catalogCache = new(StringComparer.Ordinal);
    private int _disposed;

    public McpServerManager(
        WorkspaceStore store,
        IConnectorSecretStore? secretStore = null,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _secretStore = secretStore ?? new InMemoryConnectorSecretStore();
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
    }

    public WorkspaceStore Store => _store;

    public IConnectorSecretStore SecretStore => _secretStore;

    public bool HasSessionEntry(string serverId) =>
        !string.IsNullOrWhiteSpace(serverId) &&
        _sessions.ContainsKey(serverId.Trim());

    public bool HasActiveSession(string serverId) =>
        !string.IsNullOrWhiteSpace(serverId) &&
        _sessions.TryGetValue(serverId.Trim(), out var client) &&
        client.IsConnected;

    public McpClient? TryGetActiveClient(string serverId) =>
        !string.IsNullOrWhiteSpace(serverId) &&
        _sessions.TryGetValue(serverId.Trim(), out var client) &&
        client.IsConnected
            ? client
            : null;

    public McpServerCatalogSnapshot? TryGetCachedCatalog(string serverId) =>
        !string.IsNullOrWhiteSpace(serverId) && _catalogCache.TryGetValue(serverId.Trim(), out var snap)
            ? snap
            : null;

    public McpServerRecord SaveServer(
        string? id,
        string displayName,
        McpTransportKind transportKind,
        string? command = null,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        string? endpointUrl = null,
        string? bearerToken = null,
        string? requestedProtocolVersion = null)
    {
        bool hasNewSecret = !string.IsNullOrWhiteSpace(bearerToken);
        string? encodedSecret = hasNewSecret
            ? ConnectorSecretCodec.EncodeBearerToken(bearerToken!)
            : null;

        var saved = _store.SaveMcpServer(
            id: id,
            displayName: displayName,
            transportKind: transportKind,
            command: command,
            arguments: arguments,
            workingDirectory: workingDirectory,
            endpointUrl: endpointUrl,
            requestedProtocolVersion: requestedProtocolVersion,
            incrementCredentialRevision: hasNewSecret);

        if (encodedSecret is not null)
        {
            _secretStore.SaveSecret(ConnectorSecretCodec.GetMcpAuthKeyId(saved.Id), encodedSecret);
        }

        return saved;
    }

    public async Task<McpServerRecord> ConnectServerAsync(
        string serverId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var server = _store.RequireMcpServer(serverId);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_sessions.TryRemove(server.Id, out var oldClient))
            {
                await oldClient.DisposeAsync().ConfigureAwait(false);
            }

            _catalogCache.TryRemove(server.Id, out _);

            IMcpTransport transport;
            if (server.TransportKind == McpTransportKind.Stdio)
            {
                transport = McpStdioTransport.Start(
                    server.Command ?? throw new WorkspaceValidationException("invalid_argument", "MCP stdio server is missing command."),
                    server.Arguments,
                    server.WorkingDirectory);
            }
            else
            {
                string endpointUrl = server.EndpointUrl
                    ?? throw new WorkspaceValidationException("invalid_argument", "MCP Streamable HTTP server is missing endpoint URL.");
                string keyId = ConnectorSecretCodec.GetMcpAuthKeyId(server.Id);
                transport = new McpStreamableHttpTransport(
                    endpointUrl: endpointUrl,
                    bearerTokenProvider: () => ConnectorSecretCodec.DecodeBearerToken(_secretStore.ReadSecret(keyId)),
                    httpClient: _httpClient,
                    configuredOrigin: server.EndpointOrigin);
            }

            McpClient connected;
            try
            {
                connected = await McpClient.ConnectAndInitializeAsync(
                    transport,
                    server.RequestedProtocolVersion,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (WorkspaceException ex)
            {
                var targetStatus = ex.ErrorCode == "mcp_auth_failed"
                    ? McpServerStatus.AuthRequired
                    : McpServerStatus.Faulted;

                _store.UpdateMcpServerConnectionState(
                    serverId: server.Id,
                    status: targetStatus,
                    clearLastPid: true,
                    lastErrorCode: ex.ErrorCode,
                    lastErrorMessage: ex.Message);
                throw;
            }

            _sessions[server.Id] = connected;
            return _store.UpdateMcpServerConnectionState(
                serverId: server.Id,
                status: McpServerStatus.Connected,
                negotiatedProtocolVersion: connected.NegotiatedProtocolVersion,
                serverName: connected.ServerInfo.Name,
                serverVersion: connected.ServerInfo.Version,
                capabilitiesJson: connected.ServerCapabilities.RawJson,
                lastPid: connected.ProcessId,
                clearLastPid: !connected.ProcessId.HasValue,
                lastErrorCode: null,
                lastErrorMessage: null);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<McpServerRecord> DisconnectServerAsync(
        string serverId,
        bool markRevoked = false,
        CancellationToken cancellationToken = default)
    {
        var server = _store.RequireMcpServer(serverId);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _catalogCache.TryRemove(server.Id, out _);
            if (_sessions.TryRemove(server.Id, out var activeClient))
            {
                await activeClient.DisposeAsync().ConfigureAwait(false);
            }

            _secretStore.RemoveSecret(ConnectorSecretCodec.GetMcpAuthKeyId(server.Id));

            return _store.UpdateMcpServerConnectionState(
                serverId: server.Id,
                status: markRevoked ? McpServerStatus.Revoked : McpServerStatus.Disconnected,
                clearNegotiatedMetadata: true,
                clearLastPid: true,
                lastErrorCode: null,
                lastErrorMessage: null,
                incrementCredentialRevision: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<McpServerCatalogSnapshot> DiscoverServerCatalogAsync(
        string serverId,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        var server = _store.RequireMcpServer(serverId);
        if (server.Status is McpServerStatus.Disconnected or McpServerStatus.Revoked)
        {
            throw new WorkspaceValidationException(
                "mcp_server_disconnected",
                $"MCP server '{server.DisplayName}' is disconnected.");
        }

        if (!forceRefresh && _catalogCache.TryGetValue(server.Id, out var cached) && HasActiveSession(server.Id))
            return cached;

        var client = RequireLiveClientOrThrow(server);
        try
        {
            var tools = client.ServerCapabilities.Tools
                ? await client.ListToolsAsync(cancellationToken).ConfigureAwait(false)
                : [];
            var resources = client.ServerCapabilities.Resources
                ? await client.ListAllResourcesAsync(cancellationToken: cancellationToken).ConfigureAwait(false)
                : [];
            var prompts = client.ServerCapabilities.Prompts
                ? await client.ListPromptsAsync(cancellationToken).ConfigureAwait(false)
                : [];

            var snapshot = new McpServerCatalogSnapshot(
                ServerId: server.Id,
                ServerLabel: server.DisplayName,
                TransportKind: server.TransportKind,
                NegotiatedProtocolVersion: client.NegotiatedProtocolVersion,
                Tools: tools,
                Resources: resources,
                Prompts: prompts);
            _catalogCache[server.Id] = snapshot;
            return snapshot;
        }
        catch (WorkspaceException ex)
        {
            await HandleSessionFaultAsync(server.Id, client, ex).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<ExternalCitationRecord> ReadResourceAndCiteAsync(
        string projectId,
        string serverId,
        string resourceUri,
        string? threadId = null,
        string? turnId = null,
        string? taskId = null,
        CancellationToken cancellationToken = default)
    {
        var project = _store.RequireProject(projectId);
        var server = _store.RequireMcpServer(serverId);
        if (!_store.IsMcpServerEnabledForProject(project.Id, server.Id))
        {
            throw new WorkspaceValidationException(
                "mcp_not_enabled_for_project",
                $"MCP server '{server.DisplayName}' is not enabled for project '{project.Name}'.");
        }

        if (server.Status is McpServerStatus.Disconnected or McpServerStatus.Revoked)
        {
            throw new WorkspaceValidationException(
                "mcp_server_disconnected",
                $"MCP server '{server.DisplayName}' is disconnected.");
        }

        var client = RequireLiveClientOrThrow(server);
        McpResourceReadResult readResult;
        try
        {
            readResult = await client.ReadResourceAsync(resourceUri, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            await HandleSessionFaultAsync(server.Id, client, ex).ConfigureAwait(false);
            throw;
        }

        var primary = readResult.Contents[0];
        byte[] contentBytes = primary.GetBytesUtf8();
        string title = !string.IsNullOrWhiteSpace(primary.Title) ? primary.Title! : primary.Uri;
        if (string.Equals(title, primary.Uri, StringComparison.Ordinal) &&
            _catalogCache.TryGetValue(server.Id, out var snap))
        {
            var matchedDef = snap.Resources.FirstOrDefault(r => string.Equals(r.Uri, primary.Uri, StringComparison.Ordinal));
            if (matchedDef is not null)
                title = matchedDef.Title ?? matchedDef.Name;
        }

        var sourceKind = server.TransportKind == McpTransportKind.Stdio
            ? ExternalCitationSourceKind.McpStdio
            : ExternalCitationSourceKind.McpHttp;

        return _store.UpsertExternalCitation(
            projectId: project.Id,
            sourceKind: sourceKind,
            providerId: server.Id,
            providerLabel: server.DisplayName,
            resourceUri: primary.Uri,
            title: title,
            mediaType: primary.MimeType ?? "text/plain",
            contentBytes: contentBytes,
            remoteItemId: primary.Uri,
            remoteRevisionId: primary.Revision,
            threadId: threadId,
            turnId: turnId,
            taskId: taskId);
    }

    public async Task<McpPromptGetResult> GetServerPromptAsync(
        string projectId,
        string serverId,
        string promptName,
        IReadOnlyDictionary<string, string>? arguments = null,
        CancellationToken cancellationToken = default)
    {
        var project = _store.RequireProject(projectId);
        var server = _store.RequireMcpServer(serverId);
        if (!_store.IsMcpServerEnabledForProject(project.Id, server.Id))
        {
            throw new WorkspaceValidationException(
                "mcp_not_enabled_for_project",
                $"MCP server '{server.DisplayName}' is not enabled for project '{project.Name}'.");
        }

        if (server.Status is McpServerStatus.Disconnected or McpServerStatus.Revoked)
        {
            throw new WorkspaceValidationException(
                "mcp_server_disconnected",
                $"MCP server '{server.DisplayName}' is disconnected.");
        }

        var client = RequireLiveClientOrThrow(server);
        try
        {
            return await client.GetPromptAsync(promptName, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            await HandleSessionFaultAsync(server.Id, client, ex).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<McpToolCallResult> CallServerToolDirectAsync(
        string serverId,
        string toolName,
        JsonElement? arguments = null,
        CancellationToken cancellationToken = default,
        Action<string>? onRequestIdAssigned = null)
    {
        var server = _store.RequireMcpServer(serverId);
        if (server.Status is McpServerStatus.Disconnected or McpServerStatus.Revoked)
        {
            throw new WorkspaceValidationException(
                "mcp_server_disconnected",
                $"MCP server '{server.DisplayName}' is disconnected.");
        }

        var client = RequireLiveClientOrThrow(server);
        try
        {
            return await client.CallToolAsync(
                toolName,
                arguments,
                cancellationToken,
                onRequestIdAssigned: onRequestIdAssigned).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            await HandleSessionFaultAsync(server.Id, client, ex).ConfigureAwait(false);
            throw;
        }
    }

    private McpClient RequireLiveClientOrThrow(McpServerRecord server)
    {
        if (_sessions.TryGetValue(server.Id, out var client))
        {
            if (client.IsConnected)
                return client;

            _sessions.TryRemove(server.Id, out _);
            _catalogCache.TryRemove(server.Id, out _);
            _store.UpdateMcpServerConnectionState(
                serverId: server.Id,
                status: McpServerStatus.Faulted,
                clearLastPid: true,
                lastErrorCode: "mcp_transport_error",
                lastErrorMessage: $"MCP server '{server.DisplayName}' connection closed unexpectedly.");
            throw new WorkspaceValidationException(
                "mcp_transport_error",
                $"MCP server '{server.DisplayName}' connection is no longer active.");
        }

        throw new WorkspaceValidationException(
            "mcp_server_disconnected",
            $"MCP server '{server.DisplayName}' has no active session. Connect the server before invoking operations.");
    }

    private async Task HandleSessionFaultAsync(string serverId, McpClient faultedClient, WorkspaceException ex)
    {
        if (ex.ErrorCode is "mcp_auth_failed" or "mcp_session_expired" or "mcp_transport_error")
        {
            _catalogCache.TryRemove(serverId, out _);
            if (_sessions.TryGetValue(serverId, out var current) && ReferenceEquals(current, faultedClient))
            {
                _sessions.TryRemove(serverId, out _);
                await faultedClient.DisposeAsync().ConfigureAwait(false);
            }

            var newStatus = ex.ErrorCode == "mcp_auth_failed"
                ? McpServerStatus.AuthRequired
                : McpServerStatus.Faulted;

            _store.UpdateMcpServerConnectionState(
                serverId: serverId,
                status: newStatus,
                clearLastPid: true,
                lastErrorCode: ex.ErrorCode,
                lastErrorMessage: ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var kv in _sessions)
        {
            if (_sessions.TryRemove(kv.Key, out var client))
            {
                try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }

        _catalogCache.Clear();
        _gate.Dispose();
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
