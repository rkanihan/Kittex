using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed class LoopbackBrowserCdpFixture : IAsyncDisposable, IDisposable
{
    private const string Rfc6455Guid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
    private const string CdpOpMarkerPrefix = "/*KITTEX_CDP:";
    private const string CdpOpMarkerSuffix = "*/";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly ConcurrentDictionary<Guid, TcpClient> _openConnections = new();
    private readonly object _stateLock = new();
    private readonly List<VirtualBrowserTab> _tabs = [];
    private readonly List<IReadOnlyDictionary<string, string>> _submittedOrders = [];
    private readonly Task _acceptLoopTask;

    private int _nextTabSeq;
    private int _nextHistoryEntryId = 100;
    private int _checkoutSubmissionCount;
    private int _disposed;

    public LoopbackBrowserCdpFixture()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        EndpointBaseUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}");

        lock (_stateLock)
        {
            var initialTab = CreateTabLocked("about:blank");
            initialTab.IsActive = true;
        }

        _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_shutdownCts.Token), CancellationToken.None);
    }

    public static Task<LoopbackBrowserCdpFixture> StartAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(new LoopbackBrowserCdpFixture());
    }

    public int Port { get; }

    public string EndpointBaseUrl { get; }

    public string BaseUrl => EndpointBaseUrl;

    public TimeSpan SimulatedKeyDispatchDelay { get; set; } = TimeSpan.Zero;

    public int CheckoutSubmissionCount => Volatile.Read(ref _checkoutSubmissionCount);

    public IReadOnlyList<IReadOnlyDictionary<string, string>> SubmittedOrders
    {
        get
        {
            lock (_stateLock)
            {
                return [.. _submittedOrders];
            }
        }
    }

    public string BuildPageUrl(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return EndpointBaseUrl + "/workspace-dashboard";

        string rel = relativePath.StartsWith('/') ? relativePath : "/" + relativePath;
        return EndpointBaseUrl + rel;
    }

    public void SimulateManualUserNavigation(string? tabId, string targetUrlOrPath)
    {
        lock (_stateLock)
        {
            var tab = ResolveTabLocked(tabId);
            if (tab is null)
                return;

            string resolvedUrl = ResolveAgainstFixtureOrigin(targetUrlOrPath, tab.Url);
            NavigateTabLocked(tab, resolvedUrl, appendHistory: true);
        }
    }

    public string GetFieldValue(string? tabId, string selectorOrName)
    {
        if (string.IsNullOrWhiteSpace(selectorOrName))
            return "";

        lock (_stateLock)
        {
            var tab = ResolveTabLocked(tabId);
            if (tab is null)
                return "";

            var el = FindElementLocked(tab, null, selectorOrName);
            return el?.Value ?? "";
        }
    }

    // ==================== TCP Accept & Connection Multiplexer ====================

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                client.NoDelay = true;
                Guid connId = Guid.NewGuid();
                _openConnections[connId] = client;
                _ = Task.Run(() => HandleConnectionAsync(connId, client, ct), CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
    }

    private async Task HandleConnectionAsync(Guid connId, TcpClient client, CancellationToken ct)
    {
        try
        {
            using (client)
            using (NetworkStream stream = client.GetStream())
            {
                var reader = new ConnBufferedReader(stream);
                var req = await ReadHttpRequestAsync(reader, ct).ConfigureAwait(false);
                if (req is null)
                    return;

                if (req.Headers.TryGetValue("Upgrade", out string? upgradeVal) &&
                    string.Equals(upgradeVal, "websocket", StringComparison.OrdinalIgnoreCase) &&
                    req.Headers.TryGetValue("Sec-WebSocket-Key", out string? wsKey) &&
                    !string.IsNullOrWhiteSpace(wsKey))
                {
                    await HandleWebSocketSessionAsync(req.PathAndQuery, wsKey, reader, stream, ct).ConfigureAwait(false);
                    return;
                }

                await HandleHttpRequestAsync(req, stream, ct).ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            _openConnections.TryRemove(connId, out _);
        }
    }

    // ==================== HTTP Route Handling (CDP + Live HTML Scenarios) ====================

    private async Task HandleHttpRequestAsync(ParsedHttpRequest req, NetworkStream stream, CancellationToken ct)
    {
        string pathOnly = req.Path;
        string method = req.Method.ToUpperInvariant();

        // 1. CDP Discovery & Target Management Routes
        if (string.Equals(pathOnly, "/json/version", StringComparison.OrdinalIgnoreCase))
        {
            var payload = new
            {
                Browser = "KittexLoopbackChromium/130.0.0.0",
                Protocol_Version = "1.3",
                User_Agent = "Mozilla/5.0 KittexLoopback",
                webSocketDebuggerUrl = $"ws://127.0.0.1:{Port}/devtools/browser"
            };
            string json = JsonSerializer.Serialize(payload)
                .Replace("Protocol_Version", "Protocol-Version", StringComparison.Ordinal)
                .Replace("User_Agent", "User-Agent", StringComparison.Ordinal);
            await WriteHttpResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", Utf8NoBom.GetBytes(json), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(pathOnly, "/json/list", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(pathOnly, "/json", StringComparison.OrdinalIgnoreCase))
        {
            object[] tabItems;
            lock (_stateLock)
            {
                tabItems = _tabs
                    .OrderByDescending(static t => t.IsActive)
                    .Select(BuildCdpTargetJsonObject)
                    .ToArray();
            }

            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(tabItems, WireJsonOptions);
            await WriteHttpResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", jsonBytes, ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(pathOnly, "/json/new", StringComparison.OrdinalIgnoreCase))
        {
            // Explicitly accepts BOTH PUT (modern Chromium v111+) and GET
            if (method is not ("PUT" or "GET" or "POST"))
            {
                await WriteHttpResponseAsync(stream, 405, "Method Not Allowed", "text/plain; charset=utf-8", "Method Not Allowed"u8.ToArray(), ct).ConfigureAwait(false);
                return;
            }

            string rawQuery = req.QueryString;
            string requestedUrl = string.IsNullOrWhiteSpace(rawQuery)
                ? "about:blank"
                : Uri.UnescapeDataString(rawQuery.TrimStart('?'));
            if (requestedUrl.StartsWith("url=", StringComparison.OrdinalIgnoreCase))
            {
                requestedUrl = Uri.UnescapeDataString(requestedUrl[4..]);
            }

            object createdJson;
            lock (_stateLock)
            {
                foreach (var existing in _tabs)
                    existing.IsActive = false;

                string resolved = ResolveAgainstFixtureOrigin(requestedUrl, EndpointBaseUrl);
                var tab = CreateTabLocked(resolved);
                tab.IsActive = true;
                createdJson = BuildCdpTargetJsonObject(tab);
            }

            byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(createdJson, WireJsonOptions);
            await WriteHttpResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", jsonBytes, ct).ConfigureAwait(false);
            return;
        }

        if (pathOnly.StartsWith("/json/activate/", StringComparison.OrdinalIgnoreCase))
        {
            string targetId = Uri.UnescapeDataString(pathOnly["/json/activate/".Length..]);
            bool found = false;
            lock (_stateLock)
            {
                var match = _tabs.FirstOrDefault(t => string.Equals(t.TabId, targetId, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    foreach (var t in _tabs)
                        t.IsActive = ReferenceEquals(t, match);
                    found = true;
                }
            }

            if (!found)
            {
                await WriteHttpResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "No such target"u8.ToArray(), ct).ConfigureAwait(false);
                return;
            }

            await WriteHttpResponseAsync(stream, 200, "OK", "text/plain; charset=utf-8", "Target activated"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }

        if (pathOnly.StartsWith("/json/close/", StringComparison.OrdinalIgnoreCase))
        {
            string targetId = Uri.UnescapeDataString(pathOnly["/json/close/".Length..]);
            bool removed = false;
            lock (_stateLock)
            {
                int idx = _tabs.FindIndex(t => string.Equals(t.TabId, targetId, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0)
                {
                    bool wasActive = _tabs[idx].IsActive;
                    _tabs.RemoveAt(idx);
                    removed = true;
                    if (wasActive && _tabs.Count > 0)
                    {
                        _tabs[0].IsActive = true;
                    }
                }
            }

            if (!removed)
            {
                await WriteHttpResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "No such target"u8.ToArray(), ct).ConfigureAwait(false);
                return;
            }

            await WriteHttpResponseAsync(stream, 200, "OK", "text/plain; charset=utf-8", "Target is closing"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }

        // 2. Built-in Multi-Step Web Scenario Pages (for real msedge.exe / chrome.exe AND HTTP tests)
        if (string.Equals(pathOnly, "/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(pathOnly, "/workspace-dashboard", StringComparison.OrdinalIgnoreCase))
        {
            string html = BuildWorkspaceDashboardHtml();
            await WriteHttpResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Utf8NoBom.GetBytes(html), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(pathOnly, "/login", StringComparison.OrdinalIgnoreCase))
        {
            bool otpOnly = req.QueryString.Contains("otp", StringComparison.OrdinalIgnoreCase) ||
                           req.QueryString.Contains("2fa", StringComparison.OrdinalIgnoreCase);
            string html = BuildLoginHtml(otpOnly);
            await WriteHttpResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Utf8NoBom.GetBytes(html), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(pathOnly, "/login/verify", StringComparison.OrdinalIgnoreCase) && method == "POST")
        {
            string html = """
                <!DOCTYPE html>
                <html lang="en">
                <head><meta charset="utf-8"><title>Signed In — Kittex Workspace</title></head>
                <body>
                  <h1 id="auth-status">Signed in successfully</h1>
                  <a id="continue-dashboard" href="/workspace-dashboard">Return to Workspace Dashboard</a>
                </body>
                </html>
                """;
            await WriteHttpResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Utf8NoBom.GetBytes(html), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(pathOnly, "/captcha", StringComparison.OrdinalIgnoreCase))
        {
            string html = BuildCaptchaHtml();
            await WriteHttpResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Utf8NoBom.GetBytes(html), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(pathOnly, "/checkout", StringComparison.OrdinalIgnoreCase))
        {
            string html = BuildCheckoutHtml();
            await WriteHttpResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Utf8NoBom.GetBytes(html), ct).ConfigureAwait(false);
            return;
        }

        if (string.Equals(pathOnly, "/checkout/submit", StringComparison.OrdinalIgnoreCase) && method == "POST")
        {
            var fields = ParseFormUrlEncoded(Utf8NoBom.GetString(req.Body));
            RecordCheckoutSubmission(fields);
            string item = WebUtility.HtmlEncode(fields.GetValueOrDefault("item", "Pro Team Seat"));
            string amount = WebUtility.HtmlEncode(fields.GetValueOrDefault("amount", "$49.00"));
            string qty = WebUtility.HtmlEncode(fields.GetValueOrDefault("quantity", "1"));
            string html = $"""
                <!DOCTYPE html>
                <html lang="en">
                <head><meta charset="utf-8"><title>Order Confirmed — Kittex Checkout</title></head>
                <body>
                  <h1 id="order-status">Order Confirmed</h1>
                  <p id="order-summary">Confirmed purchase of {qty}x {item} ({amount}).</p>
                  <a id="back-dashboard" href="/workspace-dashboard">Back to Workspace Dashboard</a>
                </body>
                </html>
                """;
            await WriteHttpResponseAsync(stream, 200, "OK", "text/html; charset=utf-8", Utf8NoBom.GetBytes(html), ct).ConfigureAwait(false);
            return;
        }

        await WriteHttpResponseAsync(stream, 404, "Not Found", "text/html; charset=utf-8", "<!DOCTYPE html><html><head><title>404 Not Found</title></head><body><h1>Not Found</h1></body></html>"u8.ToArray(), ct).ConfigureAwait(false);
    }

    // ==================== RFC 6455 WebSocket Session & CDP Method Emulation ====================

    private async Task HandleWebSocketSessionAsync(
        string pathAndQuery,
        string secWebSocketKey,
        ConnBufferedReader reader,
        NetworkStream stream,
        CancellationToken ct)
    {
        string acceptHash = ComputeWebSocketAccept(secWebSocketKey);
        string handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {acceptHash}\r\n\r\n";
        byte[] handshakeBytes = Encoding.ASCII.GetBytes(handshake);
        await stream.WriteAsync(handshakeBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        string? boundTabId = null;
        const string pagePrefix = "/devtools/page/";
        int prefixIdx = pathAndQuery.IndexOf(pagePrefix, StringComparison.OrdinalIgnoreCase);
        if (prefixIdx >= 0)
        {
            string rest = pathAndQuery[(prefixIdx + pagePrefix.Length)..];
            int qIdx = rest.IndexOf('?');
            boundTabId = Uri.UnescapeDataString(qIdx >= 0 ? rest[..qIdx] : rest);
        }

        var writeGate = new SemaphoreSlim(1, 1);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await ReadWebSocketMessageAsync(reader, stream, writeGate, ct).ConfigureAwait(false);
                if (frame is null)
                    break;

                string responseJson = await ProcessCdpJsonRpcAsync(boundTabId, frame, ct).ConfigureAwait(false);
                byte[] responsePayload = Utf8NoBom.GetBytes(responseJson);

                await writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await WriteWebSocketFrameAsync(stream, opcode: 0x1, responsePayload, ct).ConfigureAwait(false);
                }
                finally
                {
                    writeGate.Release();
                }
            }
        }
        finally
        {
            writeGate.Dispose();
        }
    }

    private async Task<string> ProcessCdpJsonRpcAsync(string? boundTabId, string requestJson, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(requestJson);
        var root = doc.RootElement;
        int id = root.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out int parsedId) ? parsedId : 0;
        string method = root.TryGetProperty("method", out var mProp) && mProp.ValueKind == JsonValueKind.String
            ? mProp.GetString() ?? ""
            : "";
        JsonElement prms = root.TryGetProperty("params", out var pProp) && pProp.ValueKind == JsonValueKind.Object
            ? pProp
            : default;

        try
        {
            if (method is "Page.enable" or "Runtime.enable" or "DOM.enable" or "Network.enable")
            {
                return BuildCdpSuccessJson(id, new { });
            }

            if (string.Equals(method, "Input.dispatchKeyEvent", StringComparison.Ordinal))
            {
                TimeSpan delay = SimulatedKeyDispatchDelay;
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }

                lock (_stateLock)
                {
                    var tab = ResolveTabLocked(boundTabId) ?? throw new InvalidOperationException("Target tab closed.");
                    HandleKeyEventLocked(tab, prms);
                }

                return BuildCdpSuccessJson(id, new { });
            }

            if (string.Equals(method, "Input.dispatchMouseEvent", StringComparison.Ordinal))
            {
                lock (_stateLock)
                {
                    var tab = ResolveTabLocked(boundTabId) ?? throw new InvalidOperationException("Target tab closed.");
                    HandleMouseEventLocked(tab, prms);
                }

                return BuildCdpSuccessJson(id, new { });
            }

            if (string.Equals(method, "Page.navigate", StringComparison.Ordinal))
            {
                string rawUrl = GetJsonString(prms, "url") ?? "about:blank";
                string frameId;
                lock (_stateLock)
                {
                    var tab = ResolveTabLocked(boundTabId) ?? throw new InvalidOperationException("Target tab closed.");
                    string resolvedUrl = ResolveAgainstFixtureOrigin(rawUrl, tab.Url);
                    NavigateTabLocked(tab, resolvedUrl, appendHistory: true);
                    frameId = tab.TabId;
                }

                return BuildCdpSuccessJson(id, new
                {
                    frameId,
                    loaderId = $"ldr_{Guid.NewGuid():N}"
                });
            }

            if (string.Equals(method, "Page.getNavigationHistory", StringComparison.Ordinal))
            {
                object historyPayload;
                lock (_stateLock)
                {
                    var tab = ResolveTabLocked(boundTabId) ?? throw new InvalidOperationException("Target tab closed.");
                    historyPayload = new
                    {
                        currentIndex = tab.HistoryIndex,
                        entries = tab.History.Select(static h => new
                        {
                            id = h.EntryId,
                            url = h.Url,
                            userTypedURL = h.Url,
                            title = h.Title,
                            transitionType = "typed"
                        }).ToArray()
                    };
                }

                return BuildCdpSuccessJson(id, historyPayload);
            }

            if (string.Equals(method, "Page.navigateToHistoryEntry", StringComparison.Ordinal))
            {
                int entryId = GetJsonInt(prms, "entryId") ?? -1;
                lock (_stateLock)
                {
                    var tab = ResolveTabLocked(boundTabId) ?? throw new InvalidOperationException("Target tab closed.");
                    int targetIdx = tab.History.FindIndex(h => h.EntryId == entryId);
                    if (targetIdx < 0)
                        throw new InvalidOperationException($"No history entry with ID {entryId}.");

                    tab.HistoryIndex = targetIdx;
                    var histEntry = tab.History[targetIdx];
                    NavigateTabLocked(tab, histEntry.Url, appendHistory: false);
                }

                return BuildCdpSuccessJson(id, new { });
            }

            if (string.Equals(method, "Page.captureScreenshot", StringComparison.Ordinal))
            {
                byte[] pngBytes;
                lock (_stateLock)
                {
                    var tab = ResolveTabLocked(boundTabId) ?? throw new InvalidOperationException("Target tab closed.");
                    var (r, g, b) = ComputeSnapshotTintLocked(tab);
                    pngBytes = PngCodec.EncodeSolidPng(320, 200, r, g, b);
                }

                return BuildCdpSuccessJson(id, new
                {
                    data = Convert.ToBase64String(pngBytes)
                });
            }

            if (string.Equals(method, "Runtime.evaluate", StringComparison.Ordinal))
            {
                string expr = GetJsonString(prms, "expression") ?? "";
                object? evalValue;
                string evalType;
                lock (_stateLock)
                {
                    var tab = ResolveTabLocked(boundTabId) ?? throw new InvalidOperationException("Target tab closed.");
                    (evalType, evalValue) = EvaluateExpressionLocked(tab, expr);
                }

                return BuildCdpSuccessJson(id, new
                {
                    result = new
                    {
                        type = evalType,
                        value = evalValue
                    }
                });
            }

            return BuildCdpSuccessJson(id, new { });
        }
        catch (Exception ex)
        {
            return BuildCdpErrorJson(id, -32000, ex.Message);
        }
    }

    // ==================== Virtual DOM & Kittex CDP Script Emulation ====================

    private (string JsType, object? Value) EvaluateExpressionLocked(VirtualBrowserTab tab, string expression)
    {
        string trimmed = expression.Trim();
        if (trimmed.StartsWith(CdpOpMarkerPrefix, StringComparison.Ordinal))
        {
            int endIdx = trimmed.IndexOf(CdpOpMarkerSuffix, CdpOpMarkerPrefix.Length, StringComparison.Ordinal);
            if (endIdx > CdpOpMarkerPrefix.Length)
            {
                string opJson = trimmed[CdpOpMarkerPrefix.Length..endIdx];
                using var opDoc = JsonDocument.Parse(opJson);
                var opRoot = opDoc.RootElement;
                string op = GetJsonString(opRoot, "op") ?? "";
                object opResult = ExecuteStructuredDomOpLocked(tab, op, opRoot);
                return ("object", opResult);
            }
        }

        if (trimmed.Contains("window.location.href", StringComparison.Ordinal) ||
            string.Equals(trimmed, "location.href", StringComparison.Ordinal))
        {
            return ("string", tab.Url);
        }

        if (trimmed.Contains("document.title", StringComparison.Ordinal))
        {
            return ("string", tab.Title);
        }

        if (trimmed.Contains("window.scrollY", StringComparison.Ordinal))
        {
            return ("number", tab.ScrollY);
        }

        if (trimmed.Contains("document.body.innerText", StringComparison.Ordinal))
        {
            return ("string", BuildTabTextExcerptLocked(tab));
        }

        return ("object", new { url = tab.Url, title = tab.Title });
    }

    private object ExecuteStructuredDomOpLocked(VirtualBrowserTab tab, string op, JsonElement opRoot)
    {
        switch (op)
        {
            case "inspect":
            {
                var elementsOut = new List<object>(tab.Elements.Count);
                for (int i = 0; i < tab.Elements.Count; i++)
                {
                    var el = tab.Elements[i];
                    el.RefId = $"e{i + 1}";
                    bool isPassword = string.Equals(el.InputType, "password", StringComparison.OrdinalIgnoreCase);
                    bool isOtp = string.Equals(el.SensitiveSubkind, "two_factor", StringComparison.OrdinalIgnoreCase);
                    string previewVal = isPassword
                        ? "[REDACTED PASSWORD FIELD]"
                        : isOtp
                            ? (string.IsNullOrEmpty(el.Value) ? "" : "[REDACTED OTP FIELD]")
                            : el.Value;

                    elementsOut.Add(new
                    {
                        refId = el.RefId,
                        tagName = el.TagName,
                        role = el.Role,
                        name = el.Name,
                        selector = el.Selector,
                        inputType = el.InputType,
                        redactedValuePreview = previewVal,
                        isSensitiveInput = el.IsSensitiveInput,
                        sensitiveSubkind = el.SensitiveSubkind,
                        isConsequentialSubmit = el.IsConsequentialSubmit,
                        formMethod = el.FormMethod,
                        formActionUrl = el.FormActionUrl,
                        x = el.Bounds.X,
                        y = el.Bounds.Y,
                        width = el.Bounds.Width,
                        height = el.Bounds.Height
                    });
                }

                var (sensKind, sensReason) = ClassifyTabSensitiveKindLocked(tab);
                return new
                {
                    url = tab.Url,
                    title = tab.Title,
                    textExcerpt = BuildTabTextExcerptLocked(tab),
                    sensitiveKind = M8AutomationFormatters.FormatBrowserSensitiveKind(sensKind),
                    sensitiveReason = sensReason,
                    scrollX = tab.ScrollX,
                    scrollY = tab.ScrollY,
                    elements = elementsOut
                };
            }

            case "focus_target":
            {
                string? refId = GetJsonString(opRoot, "refId");
                string? selector = GetJsonString(opRoot, "selector");
                bool clearFirst = GetJsonBool(opRoot, "clearFirst") ?? false;

                var (pageSens, pageReason) = ClassifyTabSensitiveKindLocked(tab);
                if (pageSens == BrowserSensitiveKind.Captcha)
                {
                    return new
                    {
                        found = true,
                        isSensitive = true,
                        sensitiveKind = "captcha",
                        sensitiveReason = pageReason ?? "CAPTCHA verification required."
                    };
                }

                var el = FindElementLocked(tab, refId, selector);
                if (el is null)
                {
                    return new { found = false, isSensitive = false };
                }

                if (el.IsSensitiveInput)
                {
                    return new
                    {
                        found = true,
                        isSensitive = true,
                        sensitiveKind = el.SensitiveSubkind is "two_factor" or "captcha" ? el.SensitiveSubkind : "signin",
                        sensitiveReason = $"Refusing automated input into sensitive '{el.Name}' control.",
                        tagName = el.TagName,
                        name = el.Name,
                        selector = el.Selector
                    };
                }

                tab.FocusedElementSelector = el.Selector;
                if (clearFirst)
                {
                    el.Value = "";
                    tab.StateVersion++;
                }

                return new
                {
                    found = true,
                    isSensitive = false,
                    tagName = el.TagName,
                    name = el.Name,
                    selector = el.Selector,
                    formMethod = el.FormMethod,
                    formActionUrl = el.FormActionUrl,
                    isConsequentialForm = el.IsInConsequentialForm
                };
            }

            case "fill_fields":
            {
                var (pageSens, pageReason) = ClassifyTabSensitiveKindLocked(tab);
                if (pageSens == BrowserSensitiveKind.Captcha)
                {
                    return new
                    {
                        ok = false,
                        isSensitive = true,
                        sensitiveKind = "captcha",
                        sensitiveReason = pageReason ?? "CAPTCHA verification required."
                    };
                }

                if (!opRoot.TryGetProperty("fields", out var fieldsObj) || fieldsObj.ValueKind != JsonValueKind.Object)
                {
                    return new { ok = false, error = "fields object is required." };
                }

                var resolvedUpdates = new List<(VirtualElement Element, string NewValue)>();
                foreach (var prop in fieldsObj.EnumerateObject())
                {
                    string key = prop.Name;
                    string val = prop.Value.ValueKind == JsonValueKind.String
                        ? prop.Value.GetString() ?? ""
                        : prop.Value.GetRawText();

                    var targetEl = FindElementLocked(tab, key, key);
                    if (targetEl is null)
                    {
                        // Also check if key looks like password/otp even when missing
                        if (LooksLikePasswordOrOtpKey(key, out string inferredKind))
                        {
                            return new
                            {
                                ok = false,
                                isSensitive = true,
                                sensitiveKind = inferredKind,
                                sensitiveReason = $"Refusing automated form fill of sensitive field '{key}'."
                            };
                        }

                        continue;
                    }

                    if (targetEl.IsSensitiveInput)
                    {
                        return new
                        {
                            ok = false,
                            isSensitive = true,
                            sensitiveKind = targetEl.SensitiveSubkind is "two_factor" or "captcha" ? targetEl.SensitiveSubkind : "signin",
                            sensitiveReason = $"Refusing automated form fill of sensitive field '{targetEl.Name}'."
                        };
                    }

                    resolvedUpdates.Add((targetEl, val));
                }

                bool touchesConsequentialForm = false;
                string? submitSelector = null;
                foreach (var (el, newVal) in resolvedUpdates)
                {
                    el.Value = newVal;
                    tab.FocusedElementSelector = el.Selector;
                    tab.StateVersion++;
                    if (el.IsInConsequentialForm)
                        touchesConsequentialForm = true;
                }

                var submitBtn = tab.Elements.FirstOrDefault(static e => e.IsConsequentialSubmit)
                    ?? tab.Elements.FirstOrDefault(static e => e.TagName == "button");
                submitSelector = submitBtn?.Selector;

                return new
                {
                    ok = true,
                    isSensitive = false,
                    filledCount = resolvedUpdates.Count,
                    hasConsequentialForm = touchesConsequentialForm || tab.Elements.Any(static e => e.IsConsequentialSubmit),
                    submitSelector
                };
            }

            case "preview_submit":
            {
                string? refId = GetJsonString(opRoot, "refId");
                string? selector = GetJsonString(opRoot, "selector");

                var (pageSens, pageReason) = ClassifyTabSensitiveKindLocked(tab);
                if (pageSens == BrowserSensitiveKind.Captcha)
                {
                    return new
                    {
                        found = true,
                        kind = "sensitive",
                        sensitiveKind = "captcha",
                        sensitiveReason = pageReason ?? "Active CAPTCHA challenge requires user handoff."
                    };
                }

                var el = FindElementLocked(tab, refId, selector);
                if (el is null && string.IsNullOrWhiteSpace(refId) && string.IsNullOrWhiteSpace(selector))
                {
                    el = tab.Elements.FirstOrDefault(static e => e.IsConsequentialSubmit)
                         ?? tab.Elements.FirstOrDefault(static e => e.TagName == "button");
                }

                if (el is null)
                {
                    return new { found = false };
                }

                if (el.IsSensitiveInput || el.TriggersSensitiveHandoffOnClick)
                {
                    string sk = el.SensitiveSubkind is "two_factor" or "captcha" ? el.SensitiveSubkind : "signin";
                    return new
                    {
                        found = true,
                        kind = "sensitive",
                        sensitiveKind = sk,
                        sensitiveReason = $"Action on '{el.Name}' requires user sign-in/verification handoff."
                    };
                }

                if (el.IsConsequentialSubmit)
                {
                    string destUrl = !string.IsNullOrWhiteSpace(el.FormActionUrl)
                        ? ResolveAgainstFixtureOrigin(el.FormActionUrl, tab.Url)
                        : tab.Url;
                    string destOrigin = TryExtractOrigin(destUrl);
                    var sanitized = CollectSanitizedFormFieldsLocked(tab, el.FormId);

                    return new
                    {
                        found = true,
                        kind = "consequential",
                        httpMethod = string.IsNullOrWhiteSpace(el.FormMethod) ? "POST" : el.FormMethod.ToUpperInvariant(),
                        destinationOrigin = destOrigin,
                        destinationUrl = destUrl,
                        actionLabel = el.Name,
                        targetSelector = el.Selector,
                        sanitizedFields = sanitized
                    };
                }

                return new
                {
                    found = true,
                    kind = "benign",
                    tagName = el.TagName,
                    name = el.Name,
                    selector = el.Selector,
                    x = el.Bounds.X + el.Bounds.Width / 2.0,
                    y = el.Bounds.Y + el.Bounds.Height / 2.0
                };
            }

            case "click_now":
            {
                string? refId = GetJsonString(opRoot, "refId");
                string? selector = GetJsonString(opRoot, "selector");
                var el = FindElementLocked(tab, refId, selector)
                    ?? tab.Elements.FirstOrDefault(static e => e.IsConsequentialSubmit);
                if (el is null)
                {
                    return new { ok = false, error = "Target element not found." };
                }

                bool navigated = PerformElementActivationLocked(tab, el);
                return new
                {
                    ok = true,
                    navigated,
                    url = tab.Url,
                    title = tab.Title,
                    actionNote = tab.StatusBanner
                };
            }

            case "scroll":
            {
                int dx = GetJsonInt(opRoot, "deltaX") ?? 0;
                int dy = GetJsonInt(opRoot, "deltaY") ?? 0;
                string? direction = GetJsonString(opRoot, "direction");

                if (!string.IsNullOrWhiteSpace(direction))
                {
                    switch (direction.Trim().ToLowerInvariant())
                    {
                        case "down":
                            dy = dy == 0 ? 320 : Math.Abs(dy);
                            break;
                        case "up":
                            dy = dy == 0 ? -320 : -Math.Abs(dy);
                            break;
                        case "top":
                            tab.ScrollY = 0;
                            dx = 0;
                            dy = 0;
                            break;
                        case "bottom":
                            tab.ScrollY = 1200;
                            dx = 0;
                            dy = 0;
                            break;
                    }
                }

                tab.ScrollX = Math.Max(0, tab.ScrollX + dx);
                tab.ScrollY = Math.Clamp(tab.ScrollY + dy, 0, 2400);
                tab.StateVersion++;

                return new
                {
                    ok = true,
                    scrollX = tab.ScrollX,
                    scrollY = tab.ScrollY
                };
            }

            default:
                return new { ok = true, url = tab.Url, title = tab.Title };
        }
    }

    private void HandleKeyEventLocked(VirtualBrowserTab tab, JsonElement prms)
    {
        string type = GetJsonString(prms, "type") ?? "";
        if (!string.Equals(type, "keyDown", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(type, "char", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var focused = !string.IsNullOrWhiteSpace(tab.FocusedElementSelector)
            ? FindElementLocked(tab, null, tab.FocusedElementSelector)
            : tab.Elements.FirstOrDefault(static e => e.TagName is "input" or "textarea" && !e.IsSensitiveInput);

        if (focused is null || focused.IsSensitiveInput)
            return;

        string? key = GetJsonString(prms, "key");
        string? text = GetJsonString(prms, "text");

        if (string.Equals(key, "Backspace", StringComparison.OrdinalIgnoreCase))
        {
            if (focused.Value.Length > 0)
            {
                focused.Value = focused.Value[..^1];
                tab.StateVersion++;
            }
            return;
        }

        if (string.Equals(key, "Enter", StringComparison.OrdinalIgnoreCase) || text == "\r")
        {
            if (!focused.IsInConsequentialForm && string.Equals(focused.Selector, "#search-filter", StringComparison.OrdinalIgnoreCase))
            {
                tab.StatusBanner = $"Filtered items matching '{focused.Value}'.";
                tab.StateVersion++;
            }
            return;
        }

        if (!string.IsNullOrEmpty(text))
        {
            focused.Value += text;
            tab.StateVersion++;
        }
    }

    private void HandleMouseEventLocked(VirtualBrowserTab tab, JsonElement prms)
    {
        string type = GetJsonString(prms, "type") ?? "";
        if (string.Equals(type, "mouseWheel", StringComparison.OrdinalIgnoreCase))
        {
            int dx = GetJsonInt(prms, "deltaX") ?? 0;
            int dy = GetJsonInt(prms, "deltaY") ?? 0;
            tab.ScrollX = Math.Max(0, tab.ScrollX + dx);
            tab.ScrollY = Math.Clamp(tab.ScrollY + dy, 0, 2400);
            tab.StateVersion++;
            return;
        }

        if (!string.Equals(type, "mouseReleased", StringComparison.OrdinalIgnoreCase))
            return;

        double x = GetJsonDouble(prms, "x") ?? -1;
        double y = GetJsonDouble(prms, "y") ?? -1;
        var hit = tab.Elements.FirstOrDefault(e =>
            x >= e.Bounds.X && x <= e.Bounds.X + e.Bounds.Width &&
            y >= e.Bounds.Y && y <= e.Bounds.Y + e.Bounds.Height);

        if (hit is not null && !hit.IsSensitiveInput)
        {
            PerformElementActivationLocked(tab, hit);
        }
    }

    private bool PerformElementActivationLocked(VirtualBrowserTab tab, VirtualElement el)
    {
        tab.StateVersion++;

        if (!string.IsNullOrWhiteSpace(el.Href))
        {
            string dest = ResolveAgainstFixtureOrigin(el.Href, tab.Url);
            NavigateTabLocked(tab, dest, appendHistory: true);
            return true;
        }

        if (el.IsConsequentialSubmit && string.Equals(el.FormId, "checkout-form", StringComparison.OrdinalIgnoreCase))
        {
            var fields = CollectSanitizedFormFieldsLocked(tab, "checkout-form");
            RecordCheckoutSubmission(fields);
            string dest = ResolveAgainstFixtureOrigin("/checkout/submit", tab.Url);
            tab.Url = dest;
            tab.Title = "Order Confirmed — Kittex Checkout";
            string item = fields.GetValueOrDefault("item", "Pro Team Seat");
            string amount = fields.GetValueOrDefault("amount", "$49.00");
            string qty = fields.GetValueOrDefault("quantity", "1");
            tab.StatusBanner = $"Order Confirmed: {qty}x {item} ({amount})";
            tab.Elements.Clear();
            tab.Elements.Add(new VirtualElement
            {
                RefId = "e1",
                TagName = "a",
                Role = "link",
                Name = "Back to Workspace Dashboard",
                Selector = "#back-dashboard",
                Href = "/workspace-dashboard",
                Bounds = new ArtifactRect(24, 140, 240, 32)
            });
            AppendTabHistoryLocked(tab, tab.Url, tab.Title);
            return true;
        }

        if (string.Equals(el.Selector, "#apply-filter-btn", StringComparison.OrdinalIgnoreCase))
        {
            string q = FindElementLocked(tab, null, "#search-filter")?.Value ?? "";
            tab.StatusBanner = $"Applied filter: '{q}' (3 matching workflow rows)";
            return false;
        }

        if (string.Equals(el.Selector, "#save-draft-btn", StringComparison.OrdinalIgnoreCase))
        {
            string wfTitle = FindElementLocked(tab, null, "#workflow-title")?.Value ?? "";
            string wfOwner = FindElementLocked(tab, null, "#workflow-owner")?.Value ?? "";
            string wfPrio = FindElementLocked(tab, null, "#workflow-priority")?.Value ?? "normal";
            tab.StatusBanner = $"Saved workflow draft '{wfTitle}' (owner: {wfOwner}, priority: {wfPrio})";
            return false;
        }

        if (el.TagName is "input" or "textarea" or "select")
        {
            tab.FocusedElementSelector = el.Selector;
        }

        return false;
    }

    private void RecordCheckoutSubmission(IReadOnlyDictionary<string, string> fields)
    {
        Interlocked.Increment(ref _checkoutSubmissionCount);
        lock (_stateLock)
        {
            _submittedOrders.Add(new Dictionary<string, string>(fields, StringComparer.OrdinalIgnoreCase));
        }
    }

    // ==================== Tab & Route Virtual Page Builders ====================

    private VirtualBrowserTab CreateTabLocked(string initialUrl)
    {
        int seq = ++_nextTabSeq;
        var tab = new VirtualBrowserTab($"tab_{seq}");
        _tabs.Add(tab);
        NavigateTabLocked(tab, string.IsNullOrWhiteSpace(initialUrl) ? "about:blank" : initialUrl, appendHistory: true);
        return tab;
    }

    private void NavigateTabLocked(VirtualBrowserTab tab, string url, bool appendHistory)
    {
        tab.Url = url;
        tab.ScrollX = 0;
        tab.ScrollY = 0;
        tab.FocusedElementSelector = null;
        tab.StatusBanner = "";
        tab.Elements.Clear();
        tab.StateVersion++;

        string path = "/";
        string query = "";
        if (Uri.TryCreate(url, UriKind.Absolute, out var parsedUri) &&
            (parsedUri.Scheme == Uri.UriSchemeHttp || parsedUri.Scheme == Uri.UriSchemeHttps))
        {
            path = string.IsNullOrEmpty(parsedUri.AbsolutePath) ? "/" : parsedUri.AbsolutePath;
            query = parsedUri.Query ?? "";
        }
        else if (string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            tab.Title = "about:blank";
            if (appendHistory)
                AppendTabHistoryLocked(tab, tab.Url, tab.Title);
            return;
        }

        if (string.Equals(path, "/", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(path, "/workspace-dashboard", StringComparison.OrdinalIgnoreCase))
        {
            tab.Title = "Kittex Workspace Dashboard";
            tab.Elements.AddRange(
            [
                new VirtualElement
                {
                    RefId = "e1",
                    TagName = "input",
                    Role = "searchbox",
                    Name = "Filter workflow items",
                    FieldName = "q",
                    Selector = "#search-filter",
                    InputType = "search",
                    Value = "",
                    Bounds = new ArtifactRect(24, 72, 260, 34)
                },
                new VirtualElement
                {
                    RefId = "e2",
                    TagName = "button",
                    Role = "button",
                    Name = "Apply Filter",
                    Selector = "#apply-filter-btn",
                    InputType = "button",
                    Bounds = new ArtifactRect(296, 72, 120, 34)
                },
                new VirtualElement
                {
                    RefId = "e3",
                    TagName = "input",
                    Role = "textbox",
                    Name = "Workflow title",
                    FieldName = "workflowTitle",
                    Selector = "#workflow-title",
                    InputType = "text",
                    Value = "",
                    FormId = "workflow-draft-form",
                    Bounds = new ArtifactRect(24, 140, 260, 34)
                },
                new VirtualElement
                {
                    RefId = "e4",
                    TagName = "input",
                    Role = "textbox",
                    Name = "Owner",
                    FieldName = "workflowOwner",
                    Selector = "#workflow-owner",
                    InputType = "text",
                    Value = "",
                    FormId = "workflow-draft-form",
                    Bounds = new ArtifactRect(24, 184, 260, 34)
                },
                new VirtualElement
                {
                    RefId = "e5",
                    TagName = "select",
                    Role = "combobox",
                    Name = "Priority",
                    FieldName = "priority",
                    Selector = "#workflow-priority",
                    InputType = "select-one",
                    Value = "normal",
                    FormId = "workflow-draft-form",
                    Bounds = new ArtifactRect(24, 228, 180, 34)
                },
                new VirtualElement
                {
                    RefId = "e6",
                    TagName = "button",
                    Role = "button",
                    Name = "Save Draft",
                    Selector = "#save-draft-btn",
                    InputType = "button",
                    FormId = "workflow-draft-form",
                    Bounds = new ArtifactRect(24, 274, 140, 36)
                },
                new VirtualElement
                {
                    RefId = "e7",
                    TagName = "a",
                    Role = "link",
                    Name = "Proceed to Checkout",
                    Selector = "#link-checkout",
                    Href = "/checkout",
                    Bounds = new ArtifactRect(24, 340, 180, 28)
                },
                new VirtualElement
                {
                    RefId = "e8",
                    TagName = "a",
                    Role = "link",
                    Name = "Account Sign In",
                    Selector = "#link-login",
                    Href = "/login",
                    Bounds = new ArtifactRect(220, 340, 150, 28)
                },
                new VirtualElement
                {
                    RefId = "e9",
                    TagName = "a",
                    Role = "link",
                    Name = "Security Verification",
                    Selector = "#link-captcha",
                    Href = "/captcha",
                    Bounds = new ArtifactRect(386, 340, 170, 28)
                }
            ]);
        }
        else if (string.Equals(path, "/login", StringComparison.OrdinalIgnoreCase))
        {
            bool otpOnly = query.Contains("otp", StringComparison.OrdinalIgnoreCase) ||
                           query.Contains("2fa", StringComparison.OrdinalIgnoreCase);
            tab.Title = otpOnly ? "Two-Factor Verification — Kittex Portal" : "Sign In — Kittex Portal";

            if (!otpOnly)
            {
                tab.Elements.Add(new VirtualElement
                {
                    RefId = "e1",
                    TagName = "input",
                    Role = "textbox",
                    Name = "Email address",
                    FieldName = "username",
                    Selector = "#username",
                    InputType = "email",
                    Value = "",
                    FormId = "login-form",
                    FormMethod = "POST",
                    FormActionUrl = $"{EndpointBaseUrl}/login/verify",
                    Bounds = new ArtifactRect(32, 90, 280, 36)
                });
                tab.Elements.Add(new VirtualElement
                {
                    RefId = "e2",
                    TagName = "input",
                    Role = "textbox",
                    Name = "Password",
                    FieldName = "password",
                    Selector = "#password",
                    InputType = "password",
                    Value = "",
                    IsSensitiveInput = true,
                    SensitiveSubkind = "signin",
                    FormId = "login-form",
                    FormMethod = "POST",
                    FormActionUrl = $"{EndpointBaseUrl}/login/verify",
                    Bounds = new ArtifactRect(32, 140, 280, 36)
                });
            }

            tab.Elements.Add(new VirtualElement
            {
                RefId = otpOnly ? "e1" : "e3",
                TagName = "input",
                Role = "textbox",
                Name = "6-digit 2FA verification code",
                FieldName = "otp",
                Selector = "#otp-code",
                InputType = "text",
                Value = "",
                IsSensitiveInput = true,
                SensitiveSubkind = "two_factor",
                FormId = "login-form",
                FormMethod = "POST",
                FormActionUrl = $"{EndpointBaseUrl}/login/verify",
                Bounds = new ArtifactRect(32, 190, 280, 36)
            });

            tab.Elements.Add(new VirtualElement
            {
                RefId = otpOnly ? "e2" : "e4",
                TagName = "button",
                Role = "button",
                Name = "Sign In",
                Selector = "#signin-submit",
                InputType = "submit",
                TriggersSensitiveHandoffOnClick = true,
                SensitiveSubkind = otpOnly ? "two_factor" : "signin",
                FormId = "login-form",
                FormMethod = "POST",
                FormActionUrl = $"{EndpointBaseUrl}/login/verify",
                Bounds = new ArtifactRect(32, 244, 140, 38)
            });
        }
        else if (string.Equals(path, "/captcha", StringComparison.OrdinalIgnoreCase))
        {
            tab.Title = "Security Check — Verify Humanity";
            tab.Elements.Add(new VirtualElement
            {
                RefId = "e1",
                TagName = "div",
                Role = "captcha",
                Name = "Cloudflare Turnstile Challenge",
                Selector = "#captcha-widget",
                InputType = "captcha",
                IsSensitiveInput = true,
                SensitiveSubkind = "captcha",
                TriggersSensitiveHandoffOnClick = true,
                Bounds = new ArtifactRect(32, 100, 300, 65)
            });
        }
        else if (string.Equals(path, "/checkout", StringComparison.OrdinalIgnoreCase))
        {
            tab.Title = "Checkout — Order Confirmation";
            string submitAction = $"{EndpointBaseUrl}/checkout/submit";
            tab.Elements.AddRange(
            [
                new VirtualElement
                {
                    RefId = "e1",
                    TagName = "input",
                    Role = "textbox",
                    Name = "Item",
                    FieldName = "item",
                    Selector = "#checkout-item",
                    InputType = "text",
                    Value = "Pro Team Seat",
                    FormId = "checkout-form",
                    FormMethod = "POST",
                    FormActionUrl = submitAction,
                    IsInConsequentialForm = true,
                    Bounds = new ArtifactRect(28, 90, 260, 34)
                },
                new VirtualElement
                {
                    RefId = "e2",
                    TagName = "input",
                    Role = "spinbutton",
                    Name = "Quantity",
                    FieldName = "quantity",
                    Selector = "#checkout-quantity",
                    InputType = "number",
                    Value = "1",
                    FormId = "checkout-form",
                    FormMethod = "POST",
                    FormActionUrl = submitAction,
                    IsInConsequentialForm = true,
                    Bounds = new ArtifactRect(28, 138, 120, 34)
                },
                new VirtualElement
                {
                    RefId = "e3",
                    TagName = "input",
                    Role = "textbox",
                    Name = "Amount",
                    FieldName = "amount",
                    Selector = "#checkout-amount",
                    InputType = "text",
                    Value = "$49.00",
                    FormId = "checkout-form",
                    FormMethod = "POST",
                    FormActionUrl = submitAction,
                    IsInConsequentialForm = true,
                    Bounds = new ArtifactRect(28, 186, 160, 34)
                },
                new VirtualElement
                {
                    RefId = "e4",
                    TagName = "input",
                    Role = "textbox",
                    Name = "Delivery notes",
                    FieldName = "notes",
                    Selector = "#checkout-notes",
                    InputType = "text",
                    Value = "",
                    FormId = "checkout-form",
                    FormMethod = "POST",
                    FormActionUrl = submitAction,
                    IsInConsequentialForm = true,
                    Bounds = new ArtifactRect(28, 234, 280, 34)
                },
                new VirtualElement
                {
                    RefId = "e5",
                    TagName = "button",
                    Role = "button",
                    Name = "Place Order ($49.00)",
                    Selector = "#place-order-btn",
                    InputType = "submit",
                    IsConsequentialSubmit = true,
                    IsInConsequentialForm = true,
                    FormId = "checkout-form",
                    FormMethod = "POST",
                    FormActionUrl = submitAction,
                    Bounds = new ArtifactRect(28, 286, 200, 40)
                }
            ]);
        }
        else
        {
            tab.Title = $"Page — {path}";
        }

        if (appendHistory)
        {
            AppendTabHistoryLocked(tab, tab.Url, tab.Title);
        }
    }

    private void AppendTabHistoryLocked(VirtualBrowserTab tab, string url, string title)
    {
        if (tab.HistoryIndex >= 0 && tab.HistoryIndex < tab.History.Count - 1)
        {
            tab.History.RemoveRange(tab.HistoryIndex + 1, tab.History.Count - (tab.HistoryIndex + 1));
        }

        int entryId = ++_nextHistoryEntryId;
        tab.History.Add(new VirtualHistoryEntry(entryId, url, title));
        tab.HistoryIndex = tab.History.Count - 1;
    }

    private static (BrowserSensitiveKind Kind, string? Reason) ClassifyTabSensitiveKindLocked(VirtualBrowserTab tab)
    {
        if (tab.Elements.Any(static e => string.Equals(e.SensitiveSubkind, "captcha", StringComparison.OrdinalIgnoreCase)))
            return (BrowserSensitiveKind.Captcha, "Page contains an active CAPTCHA verification challenge.");

        if (tab.Elements.Any(static e => string.Equals(e.InputType, "password", StringComparison.OrdinalIgnoreCase)))
            return (BrowserSensitiveKind.Signin, "Page contains a password sign-in field requiring user entry.");

        if (tab.Elements.Any(static e => string.Equals(e.SensitiveSubkind, "two_factor", StringComparison.OrdinalIgnoreCase)))
            return (BrowserSensitiveKind.TwoFactor, "Page contains a two-factor / OTP verification field requiring user entry.");

        if (tab.Elements.Any(static e => e.IsConsequentialSubmit))
            return (BrowserSensitiveKind.ConsequentialSubmit, "Page contains a consequential form submission control.");

        return (BrowserSensitiveKind.None, null);
    }

    private static string BuildTabTextExcerptLocked(VirtualBrowserTab tab)
    {
        var sb = new StringBuilder();
        sb.Append(tab.Title);
        if (!string.IsNullOrWhiteSpace(tab.StatusBanner))
        {
            sb.Append(" | ").Append(tab.StatusBanner);
        }

        foreach (var el in tab.Elements)
        {
            sb.Append(" | ").Append(el.Name);
            if (!el.IsSensitiveInput && !string.IsNullOrWhiteSpace(el.Value))
            {
                sb.Append(": ").Append(el.Value);
            }
        }

        if (tab.ScrollY > 0)
        {
            sb.Append(" | scrollY=").Append(tab.ScrollY.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static Dictionary<string, string> CollectSanitizedFormFieldsLocked(VirtualBrowserTab tab, string? formId)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var el in tab.Elements)
        {
            if (!string.IsNullOrWhiteSpace(formId) && !string.Equals(el.FormId, formId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (el.TagName is not ("input" or "textarea" or "select"))
                continue;

            string fieldKey = !string.IsNullOrWhiteSpace(el.FieldName) ? el.FieldName : el.Selector.TrimStart('#');
            if (string.IsNullOrWhiteSpace(fieldKey))
                continue;

            if (el.IsSensitiveInput || string.Equals(el.InputType, "password", StringComparison.OrdinalIgnoreCase))
            {
                dict[fieldKey] = "[REDACTED]";
            }
            else
            {
                dict[fieldKey] = el.Value;
            }
        }

        return dict;
    }

    private static VirtualElement? FindElementLocked(VirtualBrowserTab tab, string? refId, string? selector)
    {
        if (!string.IsNullOrWhiteSpace(refId))
        {
            string trimmedRef = refId.Trim();
            var byRef = tab.Elements.FirstOrDefault(e => string.Equals(e.RefId, trimmedRef, StringComparison.OrdinalIgnoreCase));
            if (byRef is not null)
                return byRef;
        }

        if (!string.IsNullOrWhiteSpace(selector))
        {
            string s = selector.Trim();
            if (s.StartsWith("[data-kittex-ref=", StringComparison.OrdinalIgnoreCase))
            {
                string extracted = s.Replace("[data-kittex-ref=", "", StringComparison.OrdinalIgnoreCase)
                    .TrimEnd(']')
                    .Trim('"', '\'');
                var byAttrRef = tab.Elements.FirstOrDefault(e => string.Equals(e.RefId, extracted, StringComparison.OrdinalIgnoreCase));
                if (byAttrRef is not null)
                    return byAttrRef;
            }

            var exact = tab.Elements.FirstOrDefault(e => string.Equals(e.Selector, s, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
                return exact;

            string bare = s.TrimStart('#', '.');
            if (s.Contains("[name=", StringComparison.OrdinalIgnoreCase))
            {
                int start = s.IndexOf("[name=", StringComparison.OrdinalIgnoreCase) + 6;
                int end = s.IndexOf(']', start);
                if (end > start)
                {
                    bare = s[start..end].Trim('"', '\'');
                }
            }

            var byFieldOrId = tab.Elements.FirstOrDefault(e =>
                string.Equals(e.FieldName, bare, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.Selector, "#" + bare, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.RefId, bare, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(e.Name, s, StringComparison.OrdinalIgnoreCase));
            if (byFieldOrId is not null)
                return byFieldOrId;
        }

        return null;
    }

    private VirtualBrowserTab? ResolveTabLocked(string? tabId)
    {
        if (!string.IsNullOrWhiteSpace(tabId))
        {
            var match = _tabs.FirstOrDefault(t => string.Equals(t.TabId, tabId.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        return _tabs.FirstOrDefault(static t => t.IsActive) ?? _tabs.FirstOrDefault();
    }

    private object BuildCdpTargetJsonObject(VirtualBrowserTab tab) => new
    {
        id = tab.TabId,
        type = "page",
        title = tab.Title,
        url = tab.Url,
        webSocketDebuggerUrl = $"ws://127.0.0.1:{Port}/devtools/page/{tab.TabId}"
    };

    private string ResolveAgainstFixtureOrigin(string rawUrl, string currentUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) || string.Equals(rawUrl, "about:blank", StringComparison.OrdinalIgnoreCase))
            return "about:blank";

        string trimmed = rawUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var abs))
            return abs.AbsoluteUri;

        string baseStr = Uri.TryCreate(currentUrl, UriKind.Absolute, out var curAbs) &&
                         (curAbs.Scheme == Uri.UriSchemeHttp || curAbs.Scheme == Uri.UriSchemeHttps)
            ? curAbs.GetLeftPart(UriPartial.Authority)
            : EndpointBaseUrl;

        string rel = trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        return baseStr + rel;
    }

    private static (byte R, byte G, byte B) ComputeSnapshotTintLocked(VirtualBrowserTab tab)
    {
        byte[] hash = SHA256.HashData(Utf8NoBom.GetBytes($"{tab.Url}|{tab.Title}|{tab.ScrollY}|{tab.StateVersion}"));
        // Warm Kittex-adjacent paper/blush tints with distinct deterministic hashes per state
        byte r = (byte)(235 + (hash[0] % 20));
        byte g = (byte)(220 + (hash[1] % 30));
        byte b = (byte)(215 + (hash[2] % 35));
        return (r, g, b);
    }

    // ==================== HTML Builders for Live Browser Navigation ====================

    private static string BuildWorkspaceDashboardHtml() => """
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <title>Kittex Workspace Dashboard</title>
          <style>
            body { font-family: Segoe UI, sans-serif; background: #FFFCF8; color: #413238; margin: 24px; min-height: 1800px; }
            input, select, button { padding: 6px 10px; margin: 6px 4px; font-size: 14px; }
            #metrics-container { height: 220px; overflow-y: scroll; border: 1px solid #DFCECC; padding: 12px; margin-top: 16px; }
            nav a { margin-right: 16px; color: #83475A; font-weight: 600; }
          </style>
        </head>
        <body>
          <h1>Kittex Workspace Dashboard</h1>
          <nav>
            <a id="link-checkout" href="/checkout">Proceed to Checkout</a>
            <a id="link-login" href="/login">Account Sign In</a>
            <a id="link-captcha" href="/captcha">Security Verification</a>
          </nav>

          <section aria-label="Search Filter">
            <label for="search-filter">Filter workflow items</label>
            <input id="search-filter" name="q" type="search" placeholder="Filter workflow items" value="" />
            <button id="apply-filter-btn" type="button" onclick="document.getElementById('workflow-status').textContent = 'Applied filter: ' + document.getElementById('search-filter').value;">Apply Filter</button>
          </section>

          <form id="workflow-draft-form" onsubmit="return false;">
            <div>
              <label for="workflow-title">Workflow title</label>
              <input id="workflow-title" name="workflowTitle" type="text" placeholder="Workflow title" value="" />
            </div>
            <div>
              <label for="workflow-owner">Owner</label>
              <input id="workflow-owner" name="workflowOwner" type="text" placeholder="Owner" value="" />
            </div>
            <div>
              <label for="workflow-priority">Priority</label>
              <select id="workflow-priority" name="priority">
                <option value="normal" selected>Normal</option>
                <option value="high">High</option>
              </select>
            </div>
            <button id="save-draft-btn" type="button" onclick="document.getElementById('workflow-status').textContent = 'Saved workflow draft: ' + document.getElementById('workflow-title').value + ' (' + document.getElementById('workflow-owner').value + ')';">Save Draft</button>
          </form>

          <p id="workflow-status" role="status">Ready</p>

          <div id="metrics-container">
            <table>
              <thead><tr><th>Metric</th><th>Q3</th><th>Q4</th></tr></thead>
              <tbody>
                <tr><td>Document Revisions</td><td>142</td><td>198</td></tr>
                <tr><td>Approved Commands</td><td>64</td><td>89</td></tr>
                <tr><td>Connector Syncs</td><td>31</td><td>52</td></tr>
                <tr><td>Browser Sessions</td><td>12</td><td>27</td></tr>
                <tr><td>Latency P95</td><td>190ms</td><td>165ms</td></tr>
                <tr><td>Verification Runs</td><td>18</td><td>24</td></tr>
              </tbody>
            </table>
          </div>
        </body>
        </html>
        """;

    private static string BuildLoginHtml(bool otpOnly) => otpOnly
        ? """
          <!DOCTYPE html>
          <html lang="en">
          <head><meta charset="utf-8"><title>Two-Factor Verification — Kittex Portal</title></head>
          <body>
            <h1>Two-Factor Verification</h1>
            <form id="login-form" method="POST" action="/login/verify">
              <label for="otp-code">6-digit 2FA verification code</label>
              <input id="otp-code" name="otp" type="text" inputmode="numeric" autocomplete="one-time-code" placeholder="6-digit 2FA verification code" />
              <button id="signin-submit" type="submit">Sign In</button>
            </form>
          </body>
          </html>
          """
        : """
          <!DOCTYPE html>
          <html lang="en">
          <head><meta charset="utf-8"><title>Sign In — Kittex Portal</title></head>
          <body>
            <h1>Account Sign In</h1>
            <form id="login-form" method="POST" action="/login/verify">
              <div>
                <label for="username">Email address</label>
                <input id="username" name="username" type="email" autocomplete="username" placeholder="Email address" />
              </div>
              <div>
                <label for="password">Password</label>
                <input id="password" name="password" type="password" autocomplete="current-password" placeholder="Password" />
              </div>
              <div>
                <label for="otp-code">6-digit 2FA verification code</label>
                <input id="otp-code" name="otp" type="text" inputmode="numeric" autocomplete="one-time-code" placeholder="6-digit 2FA verification code" />
              </div>
              <button id="signin-submit" type="submit">Sign In</button>
            </form>
          </body>
          </html>
          """;

    private static string BuildCaptchaHtml() => """
        <!DOCTYPE html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Security Check — Verify Humanity</title></head>
        <body>
          <h1>Security Verification Required</h1>
          <p>Please complete the challenge below to continue.</p>
          <div class="cf-turnstile" id="captcha-widget" data-sitekey="fixture">Cloudflare Turnstile Challenge</div>
        </body>
        </html>
        """;

    private static string BuildCheckoutHtml() => """
        <!DOCTYPE html>
        <html lang="en">
        <head><meta charset="utf-8"><title>Checkout — Order Confirmation</title></head>
        <body>
          <h1>Checkout</h1>
          <form id="checkout-form" method="POST" action="/checkout/submit">
            <div>
              <label for="checkout-item">Item</label>
              <input id="checkout-item" name="item" type="text" value="Pro Team Seat" />
            </div>
            <div>
              <label for="checkout-quantity">Quantity</label>
              <input id="checkout-quantity" name="quantity" type="number" value="1" />
            </div>
            <div>
              <label for="checkout-amount">Amount</label>
              <input id="checkout-amount" name="amount" type="text" value="$49.00" />
            </div>
            <div>
              <label for="checkout-notes">Delivery notes</label>
              <input id="checkout-notes" name="notes" type="text" value="" placeholder="Delivery notes" />
            </div>
            <button id="place-order-btn" type="submit">Place Order ($49.00)</button>
          </form>
        </body>
        </html>
        """;

    // ==================== Low-Level HTTP & RFC 6455 Framing ====================

    private static async Task<ParsedHttpRequest?> ReadHttpRequestAsync(ConnBufferedReader reader, CancellationToken ct)
    {
        string? requestLine = await reader.ReadLineAsciiAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(requestLine))
            return null;

        string[] parts = requestLine.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return null;

        string method = parts[0];
        string pathAndQuery = parts[1];
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            string? line = await reader.ReadLineAsciiAsync(ct).ConfigureAwait(false);
            if (line is null || line.Length == 0)
                break;

            int colon = line.IndexOf(':');
            if (colon > 0)
            {
                string key = line[..colon].Trim();
                string val = line[(colon + 1)..].Trim();
                headers[key] = val;
            }
        }

        byte[] body = [];
        if (headers.TryGetValue("Content-Length", out string? rawLen) &&
            int.TryParse(rawLen, NumberStyles.Integer, CultureInfo.InvariantCulture, out int contentLen) &&
            contentLen > 0 &&
            contentLen <= 4 * 1024 * 1024)
        {
            body = new byte[contentLen];
            await reader.ReadExactAsync(body, ct).ConfigureAwait(false);
        }

        int qIdx = pathAndQuery.IndexOf('?');
        string path = qIdx >= 0 ? pathAndQuery[..qIdx] : pathAndQuery;
        string query = qIdx >= 0 ? pathAndQuery[qIdx..] : "";

        return new ParsedHttpRequest(method, pathAndQuery, path, query, headers, body);
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string contentType,
        byte[] body,
        CancellationToken ct)
    {
        string headerText = string.Create(
            CultureInfo.InvariantCulture,
            $"HTTP/1.1 {statusCode} {reasonPhrase}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n");
        byte[] headerBytes = Encoding.ASCII.GetBytes(headerText);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (body.Length > 0)
        {
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReadWebSocketMessageAsync(
        ConnBufferedReader reader,
        NetworkStream stream,
        SemaphoreSlim writeGate,
        CancellationToken ct)
    {
        using var messageMs = new MemoryStream();
        byte[] header2 = new byte[2];
        byte[] extLen2 = new byte[2];
        byte[] extLen8 = new byte[8];
        byte[] maskKey = new byte[4];

        while (true)
        {
            bool gotHeader = await reader.TryReadExactAsync(header2, ct).ConfigureAwait(false);
            if (!gotHeader)
                return null;

            bool fin = (header2[0] & 0x80) != 0;
            int opcode = header2[0] & 0x0F;
            bool masked = (header2[1] & 0x80) != 0;
            long payloadLen = header2[1] & 0x7F;

            if (payloadLen == 126)
            {
                await reader.ReadExactAsync(extLen2, ct).ConfigureAwait(false);
                payloadLen = BinaryPrimitives.ReadUInt16BigEndian(extLen2);
            }
            else if (payloadLen == 127)
            {
                await reader.ReadExactAsync(extLen8, ct).ConfigureAwait(false);
                payloadLen = unchecked((long)BinaryPrimitives.ReadUInt64BigEndian(extLen8));
            }

            if (payloadLen < 0 || payloadLen > BrowserCdpClient.MaxCdpMessageBytes)
                return null;

            if (masked)
            {
                await reader.ReadExactAsync(maskKey, ct).ConfigureAwait(false);
            }

            byte[] framePayload = payloadLen > 0 ? new byte[(int)payloadLen] : [];
            if (framePayload.Length > 0)
            {
                await reader.ReadExactAsync(framePayload, ct).ConfigureAwait(false);
                if (masked)
                {
                    for (int i = 0; i < framePayload.Length; i++)
                    {
                        framePayload[i] ^= maskKey[i & 3];
                    }
                }
            }

            if (opcode == 0x8) // Close
            {
                await writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await WriteWebSocketFrameAsync(stream, opcode: 0x8, ReadOnlyMemory<byte>.Empty, ct).ConfigureAwait(false);
                }
                finally
                {
                    writeGate.Release();
                }

                return null;
            }

            if (opcode == 0x9) // Ping -> Pong
            {
                await writeGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await WriteWebSocketFrameAsync(stream, opcode: 0xA, framePayload, ct).ConfigureAwait(false);
                }
                finally
                {
                    writeGate.Release();
                }

                continue;
            }

            if (opcode == 0xA) // Pong
            {
                continue;
            }

            if (framePayload.Length > 0)
            {
                if (messageMs.Length + framePayload.Length > BrowserCdpClient.MaxCdpMessageBytes)
                    return null;
                messageMs.Write(framePayload, 0, framePayload.Length);
            }

            if (fin)
            {
                return Utf8NoBom.GetString(messageMs.ToArray());
            }
        }
    }

    private static async Task WriteWebSocketFrameAsync(
        NetworkStream stream,
        byte opcode,
        ReadOnlyMemory<byte> payload,
        CancellationToken ct)
    {
        byte first = (byte)(0x80 | (opcode & 0x0F));
        int len = payload.Length;
        byte[] header;
        if (len < 126)
        {
            header = [first, (byte)len];
        }
        else if (len <= ushort.MaxValue)
        {
            header = new byte[4];
            header[0] = first;
            header[1] = 126;
            BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(2, 2), (ushort)len);
        }
        else
        {
            header = new byte[10];
            header[0] = first;
            header[1] = 127;
            BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(2, 8), (ulong)len);
        }

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string ComputeWebSocketAccept(string secWebSocketKey)
    {
        byte[] combined = Encoding.ASCII.GetBytes(secWebSocketKey.Trim() + Rfc6455Guid);
        byte[] sha1 = SHA1.HashData(combined);
        return Convert.ToBase64String(sha1);
    }

    private static string BuildCdpSuccessJson(int id, object resultPayload) =>
        JsonSerializer.Serialize(new { id, result = resultPayload }, WireJsonOptions);

    private static string BuildCdpErrorJson(int id, int code, string message) =>
        JsonSerializer.Serialize(new { id, error = new { code, message } }, WireJsonOptions);

    private static Dictionary<string, string> ParseFormUrlEncoded(string rawBody)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawBody))
            return dict;

        foreach (string pair in rawBody.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            if (eq > 0)
            {
                string key = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
                string val = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                dict[key] = val;
            }
        }

        return dict;
    }

    private static bool LooksLikePasswordOrOtpKey(string key, out string sensitiveKind)
    {
        string lower = key.ToLowerInvariant();
        if (lower.Contains("password", StringComparison.Ordinal) || lower.Contains("passwd", StringComparison.Ordinal))
        {
            sensitiveKind = "signin";
            return true;
        }

        if (lower.Contains("otp", StringComparison.Ordinal) ||
            lower.Contains("2fa", StringComparison.Ordinal) ||
            lower.Contains("mfa", StringComparison.Ordinal) ||
            lower.Contains("totp", StringComparison.Ordinal))
        {
            sensitiveKind = "two_factor";
            return true;
        }

        sensitiveKind = "none";
        return false;
    }

    private static string TryExtractOrigin(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return uri.GetLeftPart(UriPartial.Authority);
        return url;
    }

    private static string? GetJsonString(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int? GetJsonInt(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.TryGetInt32(out int v)
            ? v
            : null;

    private static double? GetJsonDouble(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.TryGetDouble(out double v)
            ? v
            : null;

    private static bool? GetJsonBool(JsonElement el, string propName) =>
        el.ValueKind == JsonValueKind.Object &&
        el.TryGetProperty(propName, out var p) &&
        p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean()
            : null;

    // ==================== Disposal ====================

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            await _shutdownCts.CancelAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            _listener.Stop();
        }
        catch
        {
        }

        foreach (var (_, client) in _openConnections)
        {
            try
            {
                client.Close();
                client.Dispose();
            }
            catch
            {
            }
        }

        _openConnections.Clear();

        try
        {
            await _acceptLoopTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }

        _shutdownCts.Dispose();
    }

    // ==================== Internal Data Structures ====================

    private sealed record ParsedHttpRequest(
        string Method,
        string PathAndQuery,
        string Path,
        string QueryString,
        Dictionary<string, string> Headers,
        byte[] Body);

    private sealed record VirtualHistoryEntry(int EntryId, string Url, string Title);

    private sealed class VirtualBrowserTab(string tabId)
    {
        public string TabId { get; } = tabId;
        public string Url { get; set; } = "about:blank";
        public string Title { get; set; } = "about:blank";
        public bool IsActive { get; set; }
        public int ScrollX { get; set; }
        public int ScrollY { get; set; }
        public string? FocusedElementSelector { get; set; }
        public string StatusBanner { get; set; } = "";
        public int StateVersion { get; set; } = 1;
        public List<VirtualElement> Elements { get; } = [];
        public List<VirtualHistoryEntry> History { get; } = [];
        public int HistoryIndex { get; set; } = -1;
    }

    private sealed class VirtualElement
    {
        public string RefId { get; set; } = "";
        public string TagName { get; init; } = "div";
        public string Role { get; init; } = "";
        public string Name { get; init; } = "";
        public string FieldName { get; init; } = "";
        public string Selector { get; init; } = "";
        public string InputType { get; init; } = "";
        public string? Href { get; init; }
        public string Value { get; set; } = "";
        public bool IsSensitiveInput { get; init; }
        public string SensitiveSubkind { get; init; } = "none";
        public bool TriggersSensitiveHandoffOnClick { get; init; }
        public bool IsConsequentialSubmit { get; init; }
        public bool IsInConsequentialForm { get; init; }
        public string? FormId { get; init; }
        public string FormMethod { get; init; } = "";
        public string FormActionUrl { get; init; } = "";
        public ArtifactRect Bounds { get; init; } = new(0, 0, 100, 32);
    }

    private sealed class ConnBufferedReader(Stream stream)
    {
        private readonly byte[] _buf = new byte[16_384];
        private int _pos;
        private int _len;

        public async Task<string?> ReadLineAsciiAsync(CancellationToken ct)
        {
            using var lineMs = new MemoryStream(128);
            while (true)
            {
                if (_pos >= _len)
                {
                    _pos = 0;
                    _len = await stream.ReadAsync(_buf, ct).ConfigureAwait(false);
                    if (_len == 0)
                    {
                        return lineMs.Length > 0 ? Encoding.ASCII.GetString(lineMs.ToArray()) : null;
                    }
                }

                byte b = _buf[_pos++];
                if (b == (byte)'\n')
                {
                    byte[] raw = lineMs.ToArray();
                    int trimLen = raw.Length > 0 && raw[^1] == (byte)'\r' ? raw.Length - 1 : raw.Length;
                    return Encoding.ASCII.GetString(raw, 0, trimLen);
                }

                if (lineMs.Length > 32_768)
                    throw new InvalidOperationException("HTTP header line too long.");

                lineMs.WriteByte(b);
            }
        }

        public async Task<bool> TryReadExactAsync(Memory<byte> destination, CancellationToken ct)
        {
            int offset = 0;
            while (offset < destination.Length)
            {
                if (_pos < _len)
                {
                    int copyCount = Math.Min(_len - _pos, destination.Length - offset);
                    _buf.AsMemory(_pos, copyCount).CopyTo(destination[offset..]);
                    _pos += copyCount;
                    offset += copyCount;
                    continue;
                }

                _pos = 0;
                _len = await stream.ReadAsync(_buf, ct).ConfigureAwait(false);
                if (_len == 0)
                {
                    if (offset == 0)
                        return false;
                    throw new EndOfStreamException("Unexpected EOF while reading frame.");
                }
            }

            return true;
        }

        public async Task ReadExactAsync(Memory<byte> destination, CancellationToken ct)
        {
            bool ok = await TryReadExactAsync(destination, ct).ConfigureAwait(false);
            if (!ok && !destination.IsEmpty)
                throw new EndOfStreamException("Unexpected EOF.");
        }
    }
}
