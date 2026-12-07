using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public sealed record LoopbackCapabilities(
    bool Text = true,
    bool Streaming = true,
    bool Vision = false,
    bool Attachments = false,
    bool Tools = false,
    bool Citations = false,
    bool Audio = false);

public sealed record RecordedRequest(
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> Headers,
    string Body,
    string? AuthorizationHeader);

public sealed record LoopbackRawResponse(
    int StatusCode,
    string ContentType,
    byte[] BodyBytes,
    IReadOnlyList<(string Name, string Value)>? ExtraHeaders = null,
    bool CloseWithoutContentLength = false);

public sealed class LoopbackOpenAiServer : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoopTask;
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private readonly Lock _configLock = new();

    private IReadOnlyList<string> _models = ["local-kittex-model"];
    private LoopbackCapabilities _capabilities = new();
    private IReadOnlyList<string> _streamTokens = ["Hello ", "from ", "loopback!"];
    private int? _forcedStatusCode;
    private string? _forcedErrorType;
    private string? _forcedErrorCode;
    private string? _forcedErrorMessage;
    private string? _redirectLocation;
    private Func<RecordedRequest, LoopbackRawResponse?>? _customResponder;
    private int _chunkDelayMs;
    private bool _disposed;

    public LoopbackOpenAiServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Origin = $"http://127.0.0.1:{Port}";
        BaseUrl = Origin;
        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public int Port { get; }
    public string Origin { get; }
    public string BaseUrl { get; }

    public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

    public void ClearRequests()
    {
        while (_requests.TryDequeue(out _))
        {
        }
    }

    public void ConfigureModelsAndCapabilities(
        IReadOnlyList<string>? models = null,
        LoopbackCapabilities? capabilities = null)
    {
        lock (_configLock)
        {
            if (models is not null)
            {
                _models = models.ToArray();
            }

            if (capabilities is not null)
            {
                _capabilities = capabilities;
            }
        }
    }

    public void ConfigureStreamReply(IReadOnlyList<string> tokens, int chunkDelayMs = 0)
    {
        lock (_configLock)
        {
            _streamTokens = tokens.ToArray();
            _chunkDelayMs = Math.Max(0, chunkDelayMs);
            _forcedStatusCode = null;
            _redirectLocation = null;
        }
    }

    public void ConfigureNormalResponses()
    {
        lock (_configLock)
        {
            _forcedStatusCode = null;
            _forcedErrorType = null;
            _forcedErrorCode = null;
            _forcedErrorMessage = null;
            _redirectLocation = null;
            _customResponder = null;
        }
    }

    public void ConfigureCustomResponder(Func<RecordedRequest, LoopbackRawResponse?>? responder)
    {
        lock (_configLock)
        {
            _customResponder = responder;
        }
    }

    public void ConfigureHttpError(
        int statusCode,
        string errorType = "api_error",
        string errorCode = "api_error",
        string message = "Simulated provider error")
    {
        lock (_configLock)
        {
            _forcedStatusCode = statusCode;
            _forcedErrorType = errorType;
            _forcedErrorCode = errorCode;
            _forcedErrorMessage = message;
            _redirectLocation = null;
        }
    }

    public void ConfigureRedirect(int statusCode, string redirectLocation)
    {
        if (statusCode is not (301 or 302 or 303 or 307 or 308))
        {
            throw new ArgumentOutOfRangeException(nameof(statusCode), "Redirect status code must be 3xx.");
        }

        lock (_configLock)
        {
            _forcedStatusCode = statusCode;
            _redirectLocation = redirectLocation;
            _forcedErrorType = null;
            _forcedErrorCode = null;
            _forcedErrorMessage = null;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        var clientTasks = new List<Task>();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                clientTasks.RemoveAll(static t => t.IsCompleted);
                clientTasks.Add(HandleClientAsync(client, cancellationToken));
            }
        }
        finally
        {
            try
            {
                await Task.WhenAll(clientTasks).ConfigureAwait(false);
            }
            catch
            {
                // Ignore client tasks cancelled during shutdown.
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            client.NoDelay = true;
            await using var stream = client.GetStream();
            try
            {
                var parsed = await ReadHttpRequestAsync(stream, cancellationToken).ConfigureAwait(false);
                if (parsed is null)
                {
                    return;
                }

                _requests.Enqueue(parsed);
                await WriteHttpResponseAsync(stream, parsed, cancellationToken).ConfigureAwait(false);
                try
                {
                    client.Client.Shutdown(SocketShutdown.Send);
                }
                catch
                {
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
            }
            catch (SocketException)
            {
            }
        }
    }

    private static async Task<RecordedRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var headerBuffer = new MemoryStream();
        var oneByte = new byte[1];
        var matchState = 0; // tracks \r\n\r\n

        while (headerBuffer.Length < 65536)
        {
            var read = await stream.ReadAsync(oneByte.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                if (headerBuffer.Length == 0)
                {
                    return null;
                }

                break;
            }

            var b = oneByte[0];
            headerBuffer.WriteByte(b);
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
            {
                break;
            }
        }

        var headerText = Encoding.ASCII.GetString(headerBuffer.GetBuffer(), 0, (int)headerBuffer.Length);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        var requestLineParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestLineParts.Length < 2)
        {
            return null;
        }

        var method = requestLineParts[0].Trim().ToUpperInvariant();
        var path = requestLineParts[1].Trim();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colonIdx = lines[i].IndexOf(':');
            if (colonIdx > 0)
            {
                var key = lines[i][..colonIdx].Trim();
                var value = lines[i][(colonIdx + 1)..].Trim();
                headers[key] = value;
            }
        }

        var body = string.Empty;
        if (headers.TryGetValue("Transfer-Encoding", out var transferEncoding) &&
            transferEncoding.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            body = await ReadChunkedBodyAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        else if (headers.TryGetValue("Content-Length", out var contentLengthRaw) &&
                 int.TryParse(contentLengthRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var contentLength) &&
                 contentLength > 0)
        {
            var bodyBytes = new byte[contentLength];
            var offset = 0;
            while (offset < contentLength)
            {
                var read = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            body = Encoding.UTF8.GetString(bodyBytes, 0, offset);
        }

        headers.TryGetValue("Authorization", out var authHeader);
        return new RecordedRequest(method, path, headers, body, authHeader);
    }

    private static async Task<string> ReadChunkedBodyAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var bodyBuffer = new MemoryStream();
        while (true)
        {
            var sizeLine = await ReadAsciiLineAsync(stream, cancellationToken).ConfigureAwait(false);
            if (sizeLine is null)
            {
                break;
            }

            var semi = sizeLine.IndexOf(';');
            var hexPart = (semi >= 0 ? sizeLine[..semi] : sizeLine).Trim();
            if (!int.TryParse(hexPart, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var chunkSize) || chunkSize <= 0)
            {
                // Consume trailing CRLF after 0-chunk
                await ReadAsciiLineAsync(stream, cancellationToken).ConfigureAwait(false);
                break;
            }

            var chunk = new byte[chunkSize];
            var offset = 0;
            while (offset < chunkSize)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(offset, chunkSize - offset), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            bodyBuffer.Write(chunk, 0, offset);
            await ReadAsciiLineAsync(stream, cancellationToken).ConfigureAwait(false); // trailing CRLF
        }

        return Encoding.UTF8.GetString(bodyBuffer.GetBuffer(), 0, (int)bodyBuffer.Length);
    }

    private static async Task<string?> ReadAsciiLineAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        using var line = new MemoryStream();
        var b = new byte[1];
        while (line.Length < 4096)
        {
            var read = await stream.ReadAsync(b.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return line.Length == 0 ? null : Encoding.ASCII.GetString(line.GetBuffer(), 0, (int)line.Length);
            }

            if (b[0] == (byte)'\n')
            {
                var len = (int)line.Length;
                var buf = line.GetBuffer();
                if (len > 0 && buf[len - 1] == (byte)'\r')
                {
                    len--;
                }

                return Encoding.ASCII.GetString(buf, 0, len);
            }

            line.WriteByte(b[0]);
        }

        return Encoding.ASCII.GetString(line.GetBuffer(), 0, (int)line.Length);
    }

    private async Task WriteHttpResponseAsync(NetworkStream stream, RecordedRequest request, CancellationToken cancellationToken)
    {
        IReadOnlyList<string> models;
        LoopbackCapabilities capabilities;
        IReadOnlyList<string> streamTokens;
        int? forcedStatus;
        string? forcedErrorType;
        string? forcedErrorCode;
        string? forcedErrorMessage;
        string? redirectLocation;
        Func<RecordedRequest, LoopbackRawResponse?>? customResponder;
        int chunkDelayMs;

        lock (_configLock)
        {
            models = _models;
            capabilities = _capabilities;
            streamTokens = _streamTokens;
            forcedStatus = _forcedStatusCode;
            forcedErrorType = _forcedErrorType;
            forcedErrorCode = _forcedErrorCode;
            forcedErrorMessage = _forcedErrorMessage;
            redirectLocation = _redirectLocation;
            customResponder = _customResponder;
            chunkDelayMs = _chunkDelayMs;
        }

        if (customResponder?.Invoke(request) is { } customResp)
        {
            var customPhrase = customResp.StatusCode switch
            {
                200 => "OK",
                301 => "Moved Permanently",
                302 => "Found",
                303 => "See Other",
                307 => "Temporary Redirect",
                308 => "Permanent Redirect",
                400 => "Bad Request",
                401 => "Unauthorized",
                402 => "Payment Required",
                403 => "Forbidden",
                404 => "Not Found",
                429 => "Too Many Requests",
                500 => "Internal Server Error",
                _ => "Response"
            };

            var sb = new StringBuilder();
            sb.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {customResp.StatusCode} {customPhrase}\r\n");
            if (!string.IsNullOrWhiteSpace(customResp.ContentType))
            {
                sb.Append(CultureInfo.InvariantCulture, $"Content-Type: {customResp.ContentType}\r\n");
            }

            if (customResp.ExtraHeaders is not null)
            {
                foreach (var (hName, hVal) in customResp.ExtraHeaders)
                {
                    sb.Append(CultureInfo.InvariantCulture, $"{hName}: {hVal}\r\n");
                }
            }

            if (!customResp.CloseWithoutContentLength)
            {
                sb.Append(CultureInfo.InvariantCulture, $"Content-Length: {customResp.BodyBytes.Length}\r\n");
            }

            sb.Append("Cache-Control: no-cache\r\n");
            sb.Append("Connection: close\r\n\r\n");

            var hdrBytes = Utf8NoBom.GetBytes(sb.ToString());
            await stream.WriteAsync(hdrBytes, cancellationToken).ConfigureAwait(false);
            if (customResp.BodyBytes.Length > 0)
            {
                await stream.WriteAsync(customResp.BodyBytes, cancellationToken).ConfigureAwait(false);
            }

            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (forcedStatus is not null && redirectLocation is not null)
        {
            var statusPhrase = forcedStatus.Value switch
            {
                301 => "Moved Permanently",
                302 => "Found",
                303 => "See Other",
                307 => "Temporary Redirect",
                308 => "Permanent Redirect",
                _ => "Redirect"
            };
            var header = $"HTTP/1.1 {forcedStatus.Value} {statusPhrase}\r\n" +
                         $"Location: {redirectLocation}\r\n" +
                         "Content-Length: 0\r\n" +
                         "Connection: close\r\n\r\n";
            var headerBytes = Utf8NoBom.GetBytes(header);
            await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        if (forcedStatus is not null)
        {
            var statusPhrase = forcedStatus.Value switch
            {
                401 => "Unauthorized",
                402 => "Payment Required",
                403 => "Forbidden",
                404 => "Not Found",
                429 => "Too Many Requests",
                _ => "Error"
            };

            var errorJson = JsonSerializer.Serialize(new
            {
                error = new
                {
                    message = forcedErrorMessage ?? "Simulated error",
                    type = forcedErrorType ?? "api_error",
                    code = forcedErrorCode ?? "api_error"
                }
            });

            await WriteJsonResponseAsync(stream, forcedStatus.Value, statusPhrase, errorJson, cancellationToken).ConfigureAwait(false);
            return;
        }

        var cleanPath = request.Path.Split('?', 2)[0].TrimEnd('/');
        if (string.IsNullOrEmpty(cleanPath))
        {
            cleanPath = "/";
        }

        var capObj = new
        {
            text = capabilities.Text,
            streaming = capabilities.Streaming,
            vision = capabilities.Vision,
            attachments = capabilities.Attachments,
            tools = capabilities.Tools,
            citations = capabilities.Citations,
            audio = capabilities.Audio
        };

        if (request.Method == "GET" &&
            (cleanPath.Equals("/v1/capabilities", StringComparison.OrdinalIgnoreCase) ||
             cleanPath.Equals("/capabilities", StringComparison.OrdinalIgnoreCase)))
        {
            var json = JsonSerializer.Serialize(capObj);
            await WriteJsonResponseAsync(stream, 200, "OK", json, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Method == "GET" &&
            (cleanPath.Equals("/v1/models", StringComparison.OrdinalIgnoreCase) ||
             cleanPath.Equals("/models", StringComparison.OrdinalIgnoreCase) ||
             cleanPath.Equals("/v1beta/models", StringComparison.OrdinalIgnoreCase)))
        {
            var modelItems = models.Select(id => new
            {
                id,
                name = $"models/{id}",
                @object = "model",
                owned_by = "loopback",
                capabilities = capObj,
                supportedGenerationMethods = new[] { "generateContent", "streamGenerateContent" }
            }).ToArray();

            var json = JsonSerializer.Serialize(new
            {
                @object = "list",
                data = modelItems,
                models = modelItems,
                capabilities = capObj
            });
            await WriteJsonResponseAsync(stream, 200, "OK", json, cancellationToken).ConfigureAwait(false);
            return;
        }

        var wantsStream = RequestsStreaming(request);
        var modelId = models.Count > 0 ? models[0] : "local-kittex-model";

        if (request.Method == "POST" &&
            (cleanPath.Equals("/v1/responses", StringComparison.OrdinalIgnoreCase) ||
             cleanPath.Equals("/responses", StringComparison.OrdinalIgnoreCase)))
        {
            if (wantsStream)
            {
                await WriteResponsesSseAsync(stream, modelId, streamTokens, chunkDelayMs, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var fullText = string.Concat(streamTokens);
                var json = JsonSerializer.Serialize(new
                {
                    id = "resp_loopback_1",
                    @object = "response",
                    model = modelId,
                    status = "completed",
                    output_text = fullText,
                    output = new[]
                    {
                        new
                        {
                            type = "message",
                            role = "assistant",
                            content = new[]
                            {
                                new { type = "output_text", text = fullText }
                            }
                        }
                    }
                });
                await WriteJsonResponseAsync(stream, 200, "OK", json, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        if (request.Method == "POST" &&
            (cleanPath.Equals("/v1/chat/completions", StringComparison.OrdinalIgnoreCase) ||
             cleanPath.Equals("/chat/completions", StringComparison.OrdinalIgnoreCase) ||
             cleanPath.Contains("generateContent", StringComparison.OrdinalIgnoreCase)))
        {
            if (wantsStream)
            {
                await WriteChatCompletionsSseAsync(stream, modelId, streamTokens, chunkDelayMs, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var fullText = string.Concat(streamTokens);
                var json = JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-loopback-1",
                    @object = "chat.completion",
                    model = modelId,
                    choices = new[]
                    {
                        new
                        {
                            index = 0,
                            message = new { role = "assistant", content = fullText },
                            finish_reason = "stop"
                        }
                    },
                    usage = new { prompt_tokens = 12, completion_tokens = streamTokens.Count * 2, total_tokens = 12 + (streamTokens.Count * 2) }
                });
                await WriteJsonResponseAsync(stream, 200, "OK", json, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        await WriteJsonResponseAsync(
            stream,
            404,
            "Not Found",
            JsonSerializer.Serialize(new { error = new { message = $"Unknown route: {request.Method} {request.Path}", code = "not_found" } }),
            cancellationToken).ConfigureAwait(false);
    }

    private static bool RequestsStreaming(RecordedRequest request)
    {
        if (request.Path.Contains("streamGenerateContent", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(request.Body))
        {
            return true;
        }

        try
        {
            using var doc = JsonDocument.Parse(request.Body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("stream", out var streamProp))
            {
                if (streamProp.ValueKind == JsonValueKind.False)
                {
                    return false;
                }

                if (streamProp.ValueKind == JsonValueKind.True)
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
        }

        return true;
    }

    private static async Task WriteChatCompletionsSseAsync(
        NetworkStream stream,
        string modelId,
        IReadOnlyList<string> tokens,
        int chunkDelayMs,
        CancellationToken cancellationToken)
    {
        const string sseHeaders =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/event-stream; charset=utf-8\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Connection: close\r\n\r\n";

        await stream.WriteAsync(Utf8NoBom.GetBytes(sseHeaders), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < tokens.Count; i++)
        {
            if (chunkDelayMs > 0)
            {
                await Task.Delay(chunkDelayMs, cancellationToken).ConfigureAwait(false);
            }

            var chunkPayload = JsonSerializer.Serialize(new
            {
                id = "chatcmpl-loopback-1",
                @object = "chat.completion.chunk",
                model = modelId,
                choices = new[]
                {
                    new
                    {
                        index = 0,
                        delta = i == 0
                            ? (object)new { role = "assistant", content = tokens[i] }
                            : new { content = tokens[i] },
                        finish_reason = (string?)null
                    }
                }
            });

            var frame = $"data: {chunkPayload}\n\n";
            await stream.WriteAsync(Utf8NoBom.GetBytes(frame), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        var stopPayload = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-loopback-1",
            @object = "chat.completion.chunk",
            model = modelId,
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new { },
                    finish_reason = "stop"
                }
            },
            usage = new { prompt_tokens = 10, completion_tokens = tokens.Count, total_tokens = 10 + tokens.Count }
        });

        var doneFrames = $"data: {stopPayload}\n\ndata: [DONE]\n\n";
        await stream.WriteAsync(Utf8NoBom.GetBytes(doneFrames), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteResponsesSseAsync(
        NetworkStream stream,
        string modelId,
        IReadOnlyList<string> tokens,
        int chunkDelayMs,
        CancellationToken cancellationToken)
    {
        const string sseHeaders =
            "HTTP/1.1 200 OK\r\n" +
            "Content-Type: text/event-stream; charset=utf-8\r\n" +
            "Cache-Control: no-cache\r\n" +
            "Connection: close\r\n\r\n";

        await stream.WriteAsync(Utf8NoBom.GetBytes(sseHeaders), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        foreach (var token in tokens)
        {
            if (chunkDelayMs > 0)
            {
                await Task.Delay(chunkDelayMs, cancellationToken).ConfigureAwait(false);
            }

            var deltaJson = JsonSerializer.Serialize(new
            {
                type = "response.output_text.delta",
                delta = token
            });
            var frame = $"event: response.output_text.delta\ndata: {deltaJson}\n\n";
            await stream.WriteAsync(Utf8NoBom.GetBytes(frame), cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        var fullText = string.Concat(tokens);
        var completedJson = JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new
            {
                id = "resp_loopback_1",
                model = modelId,
                status = "completed",
                output_text = fullText
            }
        });
        var tail = $"event: response.completed\ndata: {completedJson}\n\ndata: [DONE]\n\n";
        await stream.WriteAsync(Utf8NoBom.GetBytes(tail), cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task WriteJsonResponseAsync(
        NetworkStream stream,
        int statusCode,
        string statusPhrase,
        string jsonBody,
        CancellationToken cancellationToken)
    {
        var bodyBytes = Utf8NoBom.GetBytes(jsonBody);
        var header = $"HTTP/1.1 {statusCode} {statusPhrase}\r\n" +
                     "Content-Type: application/json; charset=utf-8\r\n" +
                     $"Content-Length: {bodyBytes.Length}\r\n" +
                     "Connection: close\r\n\r\n";
        var headerBytes = Utf8NoBom.GetBytes(header);
        await stream.WriteAsync(headerBytes, cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            _listener.Stop();
        }
        catch
        {
        }

        try
        {
            await _acceptLoopTask.ConfigureAwait(false);
        }
        catch
        {
        }

        _cts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
