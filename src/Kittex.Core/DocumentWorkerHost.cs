using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public static class DocumentWorkerHost
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task<int> RunAsync(
        string[] args,
        TextReader? inputOverride = null,
        TextWriter? outputOverride = null,
        CancellationToken cancellationToken = default)
    {
        _ = args;
        if (inputOverride is null)
            Console.InputEncoding = Utf8NoBom;
        if (outputOverride is null)
            Console.OutputEncoding = Utf8NoBom;

        TextReader reader = inputOverride ?? Console.In;
        TextWriter writer = outputOverride ?? Console.Out;
        using var writeLock = new SemaphoreSlim(1, 1);
        using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var inFlight = new ConcurrentDictionary<string, RequestExecutionHandle>(StringComparer.Ordinal);
        var runningTasks = new ConcurrentDictionary<string, Task>(StringComparer.Ordinal);
        int workerPid = Environment.ProcessId;

        async Task WriteResponseAsync(DocumentWorkerResponse response)
        {
            string line = JsonSerializer.Serialize(response, DocumentWorkerProtocol.JsonOptions);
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

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                DocumentWorkerRequest? request;
                try
                {
                    request = JsonSerializer.Deserialize<DocumentWorkerRequest>(line, DocumentWorkerProtocol.JsonOptions);
                }
                catch (JsonException ex)
                {
                    await WriteResponseAsync(new DocumentWorkerResponse(
                        Contract: DocumentWorkerProtocol.ContractName,
                        ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
                        RequestId: "invalid",
                        Ok: false,
                        ErrorCode: "worker_protocol_error",
                        ErrorMessage: $"Malformed request JSON: {ex.Message}",
                        WorkerPid: workerPid,
                        PeakMemoryBytes: GetWorkerMemoryBytes())).ConfigureAwait(false);
                    continue;
                }

                if (request is null || string.IsNullOrWhiteSpace(request.RequestId))
                    continue;

                if (!IsSupportedProtocol(request.Contract, request.ProtocolVersion))
                {
                    await WriteResponseAsync(new DocumentWorkerResponse(
                        Contract: DocumentWorkerProtocol.ContractName,
                        ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
                        RequestId: request.RequestId,
                        Ok: false,
                        ErrorCode: "unsupported_protocol_version",
                        ErrorMessage: $"Unsupported document worker contract '{request.Contract}' or protocolVersion '{request.ProtocolVersion}'. Expected '{DocumentWorkerProtocol.ContractName}' v1.x.",
                        WorkerPid: workerPid,
                        PeakMemoryBytes: GetWorkerMemoryBytes())).ConfigureAwait(false);
                    continue;
                }

                string op = (request.Operation ?? "").Trim().ToLowerInvariant();
                if (op == "cancel")
                {
                    string targetId = request.TargetRequestId ?? "";
                    bool cancelledAny = false;
                    if (!string.IsNullOrWhiteSpace(targetId) && inFlight.TryGetValue(targetId, out var targetHandle))
                    {
                        targetHandle.CallerCancelled = true;
                        try { targetHandle.CancelCts.Cancel(); } catch { }
                        cancelledAny = true;
                    }

                    await WriteResponseAsync(new DocumentWorkerResponse(
                        Contract: DocumentWorkerProtocol.ContractName,
                        ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
                        RequestId: request.RequestId,
                        Ok: true,
                        Result: JsonSerializer.SerializeToElement(new { cancelled = cancelledAny, targetRequestId = targetId }, DocumentWorkerProtocol.JsonOptions),
                        WorkerPid: workerPid,
                        PeakMemoryBytes: GetWorkerMemoryBytes())).ConfigureAwait(false);
                    continue;
                }

                if (op == "shutdown")
                {
                    foreach (var (_, h) in inFlight)
                    {
                        h.CallerCancelled = true;
                        try { h.CancelCts.Cancel(); } catch { }
                    }

                    await WriteResponseAsync(new DocumentWorkerResponse(
                        Contract: DocumentWorkerProtocol.ContractName,
                        ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
                        RequestId: request.RequestId,
                        Ok: true,
                        Result: JsonSerializer.SerializeToElement(new { status = "shutting_down" }, DocumentWorkerProtocol.JsonOptions),
                        WorkerPid: workerPid,
                        PeakMemoryBytes: GetWorkerMemoryBytes())).ConfigureAwait(false);
                    shutdownCts.Cancel();
                    break;
                }

                var capturedReq = request;
                string execKey = $"{capturedReq.RequestId}_{Guid.NewGuid():N}";
                var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);
                var handle = new RequestExecutionHandle(cancelCts);
                inFlight[capturedReq.RequestId] = handle;

                var task = Task.Run(async () =>
                {
                    using (cancelCts)
                    {
                        var sw = Stopwatch.StartNew();
                        int clampedTimeout = Math.Clamp(capturedReq.TimeoutMs <= 0 ? 15_000 : capturedReq.TimeoutMs, 25, 120_000);
                        long clampedMaxMem = Math.Clamp(capturedReq.MaxMemoryBytes <= 0 ? 256L * 1024 * 1024 : capturedReq.MaxMemoryBytes, 4L * 1024 * 1024, 2L * 1024 * 1024 * 1024);

                        using var timeoutCts = new CancellationTokenSource(clampedTimeout);
                        using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancelCts.Token, timeoutCts.Token);

                        try
                        {
                            combinedCts.Token.ThrowIfCancellationRequested();
                            long memBefore = GetWorkerMemoryBytes();
                        if (memBefore > clampedMaxMem)
                        {
                            await WriteResponseAsync(BuildError(capturedReq.RequestId, "worker_memory_limit_exceeded",
                                $"Worker memory ({memBefore:N0} bytes) exceeds configured limit ({clampedMaxMem:N0} bytes).",
                                workerPid, sw.ElapsedMilliseconds, memBefore)).ConfigureAwait(false);
                            return;
                        }

                        if (op == "fault_inject")
                        {
                            var faultOutcome = await ExecuteFaultInjectionAsync(
                                capturedReq,
                                clampedMaxMem,
                                writer,
                                writeLock,
                                combinedCts.Token).ConfigureAwait(false);
                            if (faultOutcome is not null)
                            {
                                await WriteResponseAsync(faultOutcome with
                                {
                                    WorkerPid = workerPid,
                                    DurationMs = Math.Max(1L, sw.ElapsedMilliseconds),
                                    PeakMemoryBytes = Math.Max(memBefore, GetWorkerMemoryBytes())
                                }).ConfigureAwait(false);
                            }
                            return;
                        }

                        JsonElement resultElement = ExecuteOperation(op, capturedReq.Payload, combinedCts.Token);
                        combinedCts.Token.ThrowIfCancellationRequested();

                        long memAfter = GetWorkerMemoryBytes();
                        if (memAfter > clampedMaxMem)
                        {
                            await WriteResponseAsync(BuildError(capturedReq.RequestId, "worker_memory_limit_exceeded",
                                $"Worker peak memory ({memAfter:N0} bytes) exceeded limit ({clampedMaxMem:N0} bytes).",
                                workerPid, sw.ElapsedMilliseconds, memAfter)).ConfigureAwait(false);
                            return;
                        }

                        await WriteResponseAsync(new DocumentWorkerResponse(
                            Contract: DocumentWorkerProtocol.ContractName,
                            ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
                            RequestId: capturedReq.RequestId,
                            Ok: true,
                            Result: resultElement,
                            WorkerPid: workerPid,
                            DurationMs: Math.Max(1L, sw.ElapsedMilliseconds),
                            PeakMemoryBytes: Math.Max(memBefore, memAfter))).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        string code = handle.CallerCancelled ? "cancelled" : timeoutCts.IsCancellationRequested ? "worker_timeout" : "cancelled";
                        string msg = code == "worker_timeout"
                            ? $"Document worker operation '{op}' exceeded its {clampedTimeout} ms timeout limit."
                            : $"Document worker operation '{op}' was cancelled.";
                        await WriteResponseAsync(BuildError(capturedReq.RequestId, code, msg, workerPid, sw.ElapsedMilliseconds, GetWorkerMemoryBytes())).ConfigureAwait(false);
                    }
                    catch (OutOfMemoryException)
                    {
                        GC.Collect();
                        await WriteResponseAsync(BuildError(capturedReq.RequestId, "worker_memory_limit_exceeded",
                            "Document worker exhausted its memory allocation limit.",
                            workerPid, sw.ElapsedMilliseconds, GetWorkerMemoryBytes())).ConfigureAwait(false);
                    }
                    catch (DocumentWorkerException dwEx)
                    {
                        await WriteResponseAsync(BuildError(capturedReq.RequestId, dwEx.ErrorCode, dwEx.Message, workerPid, sw.ElapsedMilliseconds, GetWorkerMemoryBytes())).ConfigureAwait(false);
                    }
                    catch (WorkspaceException wsEx)
                    {
                        await WriteResponseAsync(BuildError(capturedReq.RequestId, wsEx.ErrorCode, wsEx.Message, workerPid, sw.ElapsedMilliseconds, GetWorkerMemoryBytes())).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        await WriteResponseAsync(BuildError(capturedReq.RequestId, "worker_operation_failed", ex.Message, workerPid, sw.ElapsedMilliseconds, GetWorkerMemoryBytes())).ConfigureAwait(false);
                    }
                        finally
                        {
                            inFlight.TryRemove(capturedReq.RequestId, out _);
                            runningTasks.TryRemove(execKey, out _);
                        }
                    }
                }, CancellationToken.None);

                runningTasks[execKey] = task;
            }
        }
        finally
        {
            var snapshot = runningTasks.Values.ToArray();
            if (snapshot.Length > 0)
            {
                try { await Task.WhenAll(snapshot).WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            }
        }

        return 0;
    }

    private static JsonElement ExecuteOperation(string op, JsonElement? payload, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var root = payload ?? default;

        switch (op)
        {
            case "hello" or "ping" or "status":
                return JsonSerializer.SerializeToElement(new
                {
                    contract = DocumentWorkerProtocol.ContractName,
                    protocolVersion = DocumentWorkerProtocol.ProtocolVersion,
                    workerPid = Environment.ProcessId,
                    capabilities = new[] { "docx", "xlsx", "pptx", "pdf", "markdown", "csv", "structured_text", "plain_text" }
                }, DocumentWorkerProtocol.JsonOptions);

            case "ingest":
            {
                string fileName = GetStr(root, "fileName") ?? "document.txt";
                string? mediaType = GetStr(root, "mediaType");
                byte[] bytes = Convert.FromBase64String(GetStr(root, "bytesBase64") ?? "");
                bool renderPreviews = GetBool(root, "renderPagePreviews");

                if (!ArtifactFormatters.TryDetectArtifactFormat(fileName, mediaType, bytes, out var format))
                    throw new WorkspaceValidationException("unsupported_format", $"Unsupported file format for '{fileName}'.");

                string effectiveMedia = string.IsNullOrWhiteSpace(mediaType)
                    ? ArtifactFormatters.GetCanonicalMediaType(format, fileName)
                    : mediaType!;

                ct.ThrowIfCancellationRequested();
                IngestedDocumentResult ingested = format switch
                {
                    ArtifactFormat.Docx or ArtifactFormat.Xlsx or ArtifactFormat.Pptx =>
                        OpenXmlArtifactEngine.Ingest(fileName, format, effectiveMedia, bytes),
                    ArtifactFormat.Pdf =>
                        PdfArtifactEngine.Ingest(fileName, effectiveMedia, bytes, renderPreviews),
                    _ =>
                        TextAndStructuredArtifactEngine.Ingest(fileName, format, effectiveMedia, bytes)
                };

                return JsonSerializer.SerializeToElement(ingested, DocumentWorkerProtocol.JsonOptions);
            }

            case "create":
            {
                string rawFormat = GetStr(root, "format") ?? "markdown";
                var format = ArtifactFormatters.ParseArtifactFormat(rawFormat);
                string title = GetStr(root, "title") ?? "Untitled Artifact";
                string fileName = ArtifactFormatters.EnsureFileNameForFormat(GetStr(root, "fileName"), title, format);
                string? content = GetStr(root, "content");
                JsonElement? spec = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("spec", out var sEl) && sEl.ValueKind != JsonValueKind.Null
                    ? sEl
                    : null;

                ct.ThrowIfCancellationRequested();
                DocumentWorkerExecutionResult created = format switch
                {
                    ArtifactFormat.Docx or ArtifactFormat.Xlsx or ArtifactFormat.Pptx =>
                        OpenXmlArtifactEngine.Create(format, title, fileName, content, spec),
                    ArtifactFormat.Pdf =>
                        PdfArtifactEngine.Create(title, fileName, content, spec),
                    _ =>
                        TextAndStructuredArtifactEngine.Create(format, title, fileName, content, spec)
                };

                return SerializeExecutionResult(created);
            }

            case "revise":
            {
                string rawFormat = GetStr(root, "format") ?? "markdown";
                var format = ArtifactFormatters.ParseArtifactFormat(rawFormat);
                string title = GetStr(root, "title") ?? "Artifact";
                string fileName = ArtifactFormatters.EnsureFileNameForFormat(GetStr(root, "fileName"), title, format);
                byte[] baseBytes = Convert.FromBase64String(GetStr(root, "baseBytesBase64") ?? "");
                string? content = GetStr(root, "content");
                JsonElement? operations = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("operations", out var oEl) && oEl.ValueKind != JsonValueKind.Null
                    ? oEl
                    : null;

                ct.ThrowIfCancellationRequested();
                DocumentWorkerExecutionResult revised = format switch
                {
                    ArtifactFormat.Docx or ArtifactFormat.Xlsx or ArtifactFormat.Pptx =>
                        OpenXmlArtifactEngine.Revise(format, title, fileName, baseBytes, content, operations),
                    ArtifactFormat.Pdf =>
                        PdfArtifactEngine.Revise(title, fileName, baseBytes, content, operations),
                    _ =>
                        TextAndStructuredArtifactEngine.Revise(format, title, fileName, baseBytes, content, operations)
                };

                return SerializeExecutionResult(revised);
            }

            case "render_preview":
            {
                string fileName = GetStr(root, "fileName") ?? "document";
                string? mediaType = GetStr(root, "mediaType");
                byte[] bytes = Convert.FromBase64String(GetStr(root, "bytesBase64") ?? "");
                string? rawFormat = GetStr(root, "format");
                ArtifactFormat format = !string.IsNullOrWhiteSpace(rawFormat)
                    ? ArtifactFormatters.ParseArtifactFormat(rawFormat)
                    : ArtifactFormatters.TryDetectArtifactFormat(fileName, mediaType, bytes, out var detected)
                        ? detected
                        : throw new WorkspaceValidationException("unsupported_format", $"Unsupported preview format for '{fileName}'.");

                string effectiveMedia = string.IsNullOrWhiteSpace(mediaType)
                    ? ArtifactFormatters.GetCanonicalMediaType(format, fileName)
                    : mediaType!;

                ct.ThrowIfCancellationRequested();
                if (format == ArtifactFormat.Pdf)
                {
                    var pagePngs = PdfArtifactEngine.RenderAllPagePngs(bytes);
                    var pdfIngested = PdfArtifactEngine.Ingest(fileName, effectiveMedia, bytes, renderPagePreviews: false);
                    var pagesWithPng = pdfIngested.Preview!.Pdf!.Pages
                        .Select((p, idx) => idx < pagePngs.Count ? p with { PreviewPngBase64 = Convert.ToBase64String(pagePngs[idx]) } : p)
                        .ToList();
                    var preview = pdfIngested.Preview with { Pdf = pdfIngested.Preview.Pdf with { Pages = pagesWithPng } };
                    return JsonSerializer.SerializeToElement(new
                    {
                        preview,
                        pagePreviewPngsBase64 = pagePngs.Select(Convert.ToBase64String).ToArray()
                    }, DocumentWorkerProtocol.JsonOptions);
                }

                var ingested = format is ArtifactFormat.Docx or ArtifactFormat.Xlsx or ArtifactFormat.Pptx
                    ? OpenXmlArtifactEngine.Ingest(fileName, format, effectiveMedia, bytes)
                    : TextAndStructuredArtifactEngine.Ingest(fileName, format, effectiveMedia, bytes);

                return JsonSerializer.SerializeToElement(new
                {
                    preview = ingested.Preview,
                    pagePreviewPngsBase64 = Array.Empty<string>()
                }, DocumentWorkerProtocol.JsonOptions);
            }

            case "compare":
            {
                string artifactId = GetStr(root, "artifactId") ?? "";
                var format = ArtifactFormatters.ParseArtifactFormat(GetStr(root, "format") ?? "plain_text");
                string fileName = GetStr(root, "fileName") ?? "artifact";
                int leftRev = GetInt(root, "leftRevision") ?? 1;
                int rightRev = GetInt(root, "rightRevision") ?? 2;
                byte[] leftBytes = Convert.FromBase64String(GetStr(root, "leftBytesBase64") ?? "");
                byte[] rightBytes = Convert.FromBase64String(GetStr(root, "rightBytesBase64") ?? "");

                ct.ThrowIfCancellationRequested();
                ArtifactRevisionComparisonResult cmp = format switch
                {
                    ArtifactFormat.Docx or ArtifactFormat.Xlsx or ArtifactFormat.Pptx =>
                        OpenXmlArtifactEngine.Compare(artifactId, format, fileName, leftRev, leftBytes, rightRev, rightBytes),
                    ArtifactFormat.Pdf =>
                        PdfArtifactEngine.Compare(artifactId, fileName, leftRev, leftBytes, rightRev, rightBytes),
                    _ =>
                        TextAndStructuredArtifactEngine.Compare(artifactId, format, fileName, leftRev, leftBytes, rightRev, rightBytes)
                };

                return JsonSerializer.SerializeToElement(cmp, DocumentWorkerProtocol.JsonOptions);
            }

            case "verify_independent":
            {
                string fileName = GetStr(root, "fileName") ?? "artifact";
                byte[] artifactBytes = Convert.FromBase64String(GetStr(root, "artifactBytesBase64") ?? "");
                byte[] baselineBytes = GetStr(root, "baselineBytesBase64") is { Length: > 0 } b64
                    ? Convert.FromBase64String(b64)
                    : [];
                var editedList = new List<int>();
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("editedTargets", out var eArr) && eArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in eArr.EnumerateArray())
                    {
                        if (el.TryGetInt32(out int v))
                            editedList.Add(v);
                    }
                }

                var report = IndependentArtifactVerifier.Verify(fileName, artifactBytes, baselineBytes, editedList);
                return JsonSerializer.SerializeToElement(report, DocumentWorkerProtocol.JsonOptions);
            }

            default:
                throw new DocumentWorkerException("unknown_operation", $"Unsupported document worker operation '{op}'.");
        }
    }

    private static async Task<DocumentWorkerResponse?> ExecuteFaultInjectionAsync(
        DocumentWorkerRequest request,
        long clampedMaxMemoryBytes,
        TextWriter rawStdout,
        SemaphoreSlim writeLock,
        CancellationToken linkedToken)
    {
        var root = request.Payload ?? default;
        string kind = (GetStr(root, "faultKind") ?? GetStr(root, "mode") ?? "").Trim().ToLowerInvariant();

        switch (kind)
        {
            case "crash_exit":
                await Console.Error.WriteLineAsync("Simulated worker crash_exit fault injection.").ConfigureAwait(false);
                Environment.Exit(137);
                return null;

            case "corrupt_stdout":
                await writeLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    await rawStdout.WriteLineAsync("<<<CORRUPT_NON_JSON_WORKER_STDOUT_FRAME>>>").ConfigureAwait(false);
                    await rawStdout.FlushAsync().ConfigureAwait(false);
                }
                finally
                {
                    writeLock.Release();
                }
                return null;

            case "hang_ms":
            {
                int hangMs = Math.Clamp(GetInt(root, "hangMs") ?? 10_000, 10, 120_000);
                bool ignoreCancel = GetBool(root, "ignoreCancel");
                if (ignoreCancel)
                {
                    await Task.Delay(hangMs, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(hangMs, linkedToken).ConfigureAwait(false);
                }

                return new DocumentWorkerResponse(
                    Contract: DocumentWorkerProtocol.ContractName,
                    ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
                    RequestId: request.RequestId,
                    Ok: true,
                    Result: JsonSerializer.SerializeToElement(new { completedHangMs = hangMs }, DocumentWorkerProtocol.JsonOptions));
            }

            case "allocate_bytes":
            {
                long targetBytes = GetLong(root, "allocateBytes") ?? (clampedMaxMemoryBytes + (16L * 1024 * 1024));
                var chunks = new List<byte[]>();
                long allocated = 0;
                const int chunkSize = 1024 * 1024; // 1 MiB

                try
                {
                    while (allocated < targetBytes)
                    {
                        linkedToken.ThrowIfCancellationRequested();
                        long currentTotal = GetWorkerMemoryBytes() + chunkSize;
                        if (currentTotal > clampedMaxMemoryBytes || allocated + chunkSize > clampedMaxMemoryBytes)
                        {
                            chunks.Clear();
                            return BuildError(
                                request.RequestId,
                                "worker_memory_limit_exceeded",
                                $"Allocation request ({targetBytes:N0} bytes) exceeded worker memory cap ({clampedMaxMemoryBytes:N0} bytes).",
                                Environment.ProcessId,
                                1,
                                currentTotal);
                        }

                        var block = GC.AllocateUninitializedArray<byte>(chunkSize, pinned: false);
                        block[0] = 1;
                        block[^1] = 1;
                        chunks.Add(block);
                        allocated += chunkSize;
                    }

                    GC.KeepAlive(chunks);
                    return new DocumentWorkerResponse(
                        Contract: DocumentWorkerProtocol.ContractName,
                        ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
                        RequestId: request.RequestId,
                        Ok: true,
                        Result: JsonSerializer.SerializeToElement(new { allocatedBytes = allocated }, DocumentWorkerProtocol.JsonOptions));
                }
                finally
                {
                    chunks.Clear();
                }
            }

            default:
                throw new DocumentWorkerException("invalid_fault_kind", $"Unsupported fault_inject kind '{kind}'.");
        }
    }

    private static JsonElement SerializeExecutionResult(DocumentWorkerExecutionResult res) =>
        JsonSerializer.SerializeToElement(new
        {
            artifactBytesBase64 = Convert.ToBase64String(res.ArtifactBytes),
            sha256 = res.Sha256,
            format = ArtifactFormatters.FormatArtifactFormat(res.Format),
            mediaType = res.MediaType,
            summary = res.Summary,
            preview = res.Preview,
            pagePreviewPngsBase64 = res.PagePreviewPngs?.Select(Convert.ToBase64String).ToArray(),
            unsupportedEdit = res.UnsupportedEdit
        }, DocumentWorkerProtocol.JsonOptions);

    public static bool IsSupportedProtocol(string? contract, string? protocolVersion)
    {
        if (!string.Equals(contract, DocumentWorkerProtocol.ContractName, StringComparison.Ordinal))
            return false;

        if (string.IsNullOrWhiteSpace(protocolVersion))
            return false;

        string trimmed = protocolVersion.Trim();
        int dot = trimmed.IndexOf('.');
        string majorPart = dot > 0 ? trimmed[..dot] : trimmed;
        if (!int.TryParse(majorPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int major) || major != 1)
            return false;

        if (dot > 0)
        {
            string minorPart = trimmed[(dot + 1)..];
            if (!int.TryParse(minorPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minor) || minor < 0)
                return false;
        }

        return true;
    }

    private static long GetWorkerMemoryBytes() =>
        GC.GetTotalMemory(forceFullCollection: false);

    private static DocumentWorkerResponse BuildError(
        string requestId,
        string errorCode,
        string message,
        int pid,
        long durationMs,
        long peakMem) =>
        new(
            Contract: DocumentWorkerProtocol.ContractName,
            ProtocolVersion: DocumentWorkerProtocol.ProtocolVersion,
            RequestId: requestId,
            Ok: false,
            ErrorCode: errorCode,
            ErrorMessage: message,
            WorkerPid: pid,
            DurationMs: Math.Max(1L, durationMs),
            PeakMemoryBytes: peakMem);

    private static string? GetStr(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static bool GetBool(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;

    private static int? GetInt(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)
            ? v
            : null;

    private static long? GetLong(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long v)
            ? v
            : null;

    private sealed class RequestExecutionHandle(CancellationTokenSource cancelCts)
    {
        public CancellationTokenSource CancelCts { get; } = cancelCts;
        public volatile bool CallerCancelled;
    }
}
