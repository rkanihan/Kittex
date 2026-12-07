using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using System.Xml.Linq;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class M6ArtifactChecks
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static ReadOnlySpan<byte> ValidPng1x1 =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    public static async Task RunAsync()
    {
        string repoRoot = FindRepoRoot();
        string scratchParent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kittex-M6CoreChecks-Tmp");
        string suiteRoot = Path.Combine(scratchParent, "run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(suiteRoot);

        try
        {
            VerifyIndependentReadersCodeSeparation(repoRoot);
            await CheckCorpusEvaluationAsync(repoRoot);
            await CheckDocumentWorkerLifecycleLimitsCancelAndIsolationAsync();
            await CheckIngestionPreFlightOutboundAndProvidersAsync(repoRoot, Path.Combine(suiteRoot, "01-ingest"));
            await CheckEnginesStoreLazyImportAndIndependentReadersAsync(Path.Combine(suiteRoot, "02-engines-store"));
            await CheckChatAndWorkAgentToolsGovernanceAndContainmentAsync(repoRoot, Path.Combine(suiteRoot, "03-agent-tools"));
            await CheckMarkdownAstVectorPdfAndOfficeRichLayoutAsync();
        }
        finally
        {
            SafeDeleteDirectory(suiteRoot);
        }
    }

    // ==================== 1. Independent Readers Separation & Corpus Evaluation (m6-engines, m6-accept) ====================

    private static void VerifyIndependentReadersCodeSeparation(string repoRoot)
    {
        string readerSourcePath = Path.Combine(repoRoot, "src", "Kittex.Core", "IndependentArtifactReaders.cs");
        Require(File.Exists(readerSourcePath), $"Missing '{readerSourcePath}'.");
        string source = File.ReadAllText(readerSourcePath, Encoding.UTF8);

        Require(!source.Contains("DocumentFormat.OpenXml", StringComparison.Ordinal),
            "IndependentArtifactReaders.cs MUST NOT reference DocumentFormat.OpenXml.");
        Require(!source.Contains("OpenXmlArtifactEngine", StringComparison.Ordinal),
            "IndependentArtifactReaders.cs MUST NOT call OpenXmlArtifactEngine.");
        Require(!source.Contains("PdfArtifactEngine", StringComparison.Ordinal),
            "IndependentArtifactReaders.cs MUST NOT call PdfArtifactEngine.");
    }

    private static async Task CheckCorpusEvaluationAsync(string repoRoot)
    {
        string corpusDir = Path.Combine(repoRoot, "tests", "Fixtures", "M6Corpus");
        Require(Directory.Exists(corpusDir), $"Sample fixture corpus directory missing: '{corpusDir}'.");

        string[] requiredFiles =
        [
            "quarterly-brief.docx",
            "revenue-forecast.xlsx",
            "product-roadmap.pptx",
            "architecture-overview.pdf",
            "metrics.csv",
            "design-notes.md",
            "service-config.json",
            "OrderProcessor.cs"
        ];

        var baselineShas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in requiredFiles)
        {
            string fullPath = Path.Combine(corpusDir, file);
            Require(File.Exists(fullPath), $"Missing required M6 corpus fixture '{fullPath}'.");
            baselineShas[file] = ComputeFileSha256(fullPath);
        }

        await using var worker = new DocumentWorkerClient(new DocumentWorkerOptions
        {
            IdleShutdownDelay = TimeSpan.FromSeconds(5)
        });

        var report = await ArtifactCorpusEvaluator.EvaluateCorpusAsync(corpusDir, worker);
        if (!report.AllPassed)
        {
            string failedDetails = string.Join("; ", report.Entries
                .Where(static e => !e.IngestPassed || !e.EditRoundTripPassed || !e.IndependentReaderPassed)
                .Select(static e => $"{e.FileName} (ingest={e.IngestPassed}, edit={e.EditRoundTripPassed}, indep={e.IndependentReaderPassed})"));
            Require(false, $"ArtifactCorpusEvaluator reported failed corpus fixtures: {failedDetails}");
        }
        Require(report.TotalFixtures == 8 && report.Entries.Count == 8, $"Expected 8 corpus evaluation entries, got {report.Entries.Count}.");
        Require(report.PeakWorkerMemoryBytes > 0 && report.PeakWorkerMemoryBytes < 256L * 1024 * 1024,
            $"Unexpected PeakWorkerMemoryBytes: {report.PeakWorkerMemoryBytes}.");

        foreach (var entry in report.Entries)
        {
            Require(entry.OfflineCapable, $"Corpus entry '{entry.FileName}' must be OfflineCapable.");
            Require(entry.IngestPassed, $"Corpus entry '{entry.FileName}' failed ingestion.");
            Require(entry.EditRoundTripPassed, $"Corpus entry '{entry.FileName}' failed round-trip edit.");
            Require(entry.IndependentReaderPassed, $"Corpus entry '{entry.FileName}' failed independent reader verification.");
            Require(entry.CitationsExtracted > 0, $"Corpus entry '{entry.FileName}' extracted 0 citations.");
            Require(!string.IsNullOrWhiteSpace(entry.SelectedEngine) && !string.IsNullOrWhiteSpace(entry.License),
                $"Corpus entry '{entry.FileName}' missing SelectedEngine or License.");
        }

        foreach (var (file, expectedSha) in baselineShas)
        {
            Require(ComputeFileSha256(Path.Combine(corpusDir, file)) == expectedSha,
                $"Corpus evaluation mutated static fixture '{file}'.");
        }
    }

    // ==================== 2. Document Worker Contract, Limits, Cancellation & Crash Boundary (m6-worker) ====================

    private static async Task CheckDocumentWorkerLifecycleLimitsCancelAndIsolationAsync()
    {
        await using var worker = new DocumentWorkerClient(new DocumentWorkerOptions
        {
            DefaultOperationTimeoutMs = 5_000,
            MaxMemoryBytes = 128L * 1024 * 1024,
            IdleShutdownDelay = TimeSpan.FromMilliseconds(220)
        });

        // 2A. Lazy on-demand start: 0 processes spawned on construction
        Require(!worker.IsWorkerRunning && worker.CurrentWorkerPid is null && worker.TotalWorkerStarts == 0,
            "DocumentWorkerClient spawned a process during construction instead of starting on demand.");

        var ping1 = await worker.PingAsync();
        Require(ping1.Ok && ping1.Contract == DocumentWorkerProtocol.ContractName && ping1.ProtocolVersion == "1.0",
            $"Unexpected initial PingAsync response: ok={ping1.Ok}, contract={ping1.Contract}, v={ping1.ProtocolVersion}.");
        int pid1 = worker.CurrentWorkerPid ?? 0;
        Require(worker.IsWorkerRunning && pid1 > 0 && worker.TotalWorkerStarts == 1,
            $"Expected active worker PID > 0 and TotalWorkerStarts==1, got pid={pid1}, starts={worker.TotalWorkerStarts}.");

        var ping2 = await worker.PingAsync();
        Require(ping2.Ok && worker.CurrentWorkerPid == pid1 && worker.TotalWorkerStarts == 1,
            "Warm DocumentWorkerClient did not reuse existing worker PID.");

        // 2B. Versioned operation contract negotiation rejects unsupported versions
        foreach (string badVer in new[] { "2.0", "0.9", "invalid" })
        {
            bool rejected = false;
            try
            {
                _ = await worker.PingAsync(protocolVersionOverride: badVer);
            }
            catch (DocumentWorkerException ex) when (ex.ErrorCode == "unsupported_protocol_version")
            {
                rejected = true;
            }
            Require(rejected, $"Protocol version '{badVer}' did not throw DocumentWorkerException('unsupported_protocol_version').");
        }

        // 2C. Strict cooperative & wedged CancellationToken cancellation (must throw OperationCanceledException & terminate wedged PID)
        using (var coopCts = new CancellationTokenSource(80))
        {
            var swCancel = Stopwatch.StartNew();
            bool caughtOce = false;
            try
            {
                _ = await worker.InjectFaultAsync("hang_ms", hangMs: 10_000, ignoreCancel: false, cancellationToken: coopCts.Token);
            }
            catch (OperationCanceledException)
            {
                caughtOce = true;
            }
            swCancel.Stop();
            Require(caughtOce && swCancel.ElapsedMilliseconds < 3_000,
                $"Cooperative worker cancellation must throw OperationCanceledException promptly ({swCancel.ElapsedMilliseconds} ms).");
        }

        int wedgedPid = (await worker.PingAsync()).WorkerPid;
        Require(wedgedPid > 0, "Expected live worker PID before wedged cancellation test.");
        using (var wedgedCts = new CancellationTokenSource(80))
        {
            bool wedgedCaughtOce = false;
            try
            {
                _ = await worker.InjectFaultAsync("hang_ms", hangMs: 10_000, ignoreCancel: true, cancellationToken: wedgedCts.Token);
            }
            catch (OperationCanceledException)
            {
                wedgedCaughtOce = true;
            }
            Require(wedgedCaughtOce, "Unresponsive worker cancellation must throw OperationCanceledException.");
        }
        await AssertPidExitedAsync(wedgedPid, TimeSpan.FromSeconds(3));

        // 2D. Time limit enforcement (worker_timeout)
        {
            bool timedOut = false;
            try
            {
                _ = await worker.InjectFaultAsync("hang_ms", hangMs: 6_000, ignoreCancel: true, timeoutMs: 100);
            }
            catch (DocumentWorkerException ex) when (ex.ErrorCode == "worker_timeout")
            {
                timedOut = true;
            }
            Require(timedOut, "Exceeding timeoutMs did not throw DocumentWorkerException('worker_timeout').");
        }

        // 2E. Memory limit enforcement (worker_memory_limit_exceeded)
        {
            bool memExceeded = false;
            try
            {
                _ = await worker.InjectFaultAsync(
                    "allocate_bytes",
                    allocateBytes: 48L * 1024 * 1024,
                    maxMemoryBytes: 16L * 1024 * 1024);
            }
            catch (DocumentWorkerException ex) when (ex.ErrorCode == "worker_memory_limit_exceeded")
            {
                memExceeded = true;
            }
            Require(memExceeded, "Exceeding maxMemoryBytes did not throw DocumentWorkerException('worker_memory_limit_exceeded').");
        }

        // 2F. Crash & corrupt-stdout boundary isolation + automatic healthy respawn
        var healthyBeforeCrash = await worker.PingAsync();
        int preCrashPid = healthyBeforeCrash.WorkerPid;
        Require(preCrashPid > 0, "Expected healthy worker PID before crash injection.");

        {
            bool caughtCrash = false;
            try
            {
                _ = await worker.InjectFaultAsync("crash_exit");
            }
            catch (DocumentWorkerException ex) when (ex.ErrorCode is "worker_crashed" or "worker_protocol_error")
            {
                caughtCrash = true;
            }
            Require(caughtCrash, "crash_exit did not isolate into DocumentWorkerException.");
        }

        var postCrashPing = await worker.PingAsync();
        Require(postCrashPing.Ok && postCrashPing.WorkerPid > 0 && postCrashPing.WorkerPid != preCrashPid,
            $"Worker did not respawn a fresh PID after crash_exit (before={preCrashPid}, after={postCrashPing.WorkerPid}).");

        {
            bool caughtCorrupt = false;
            try
            {
                _ = await worker.InjectFaultAsync("corrupt_stdout");
            }
            catch (DocumentWorkerException ex) when (ex.ErrorCode is "worker_protocol_error" or "worker_crashed")
            {
                caughtCorrupt = true;
            }
            Require(caughtCorrupt, "corrupt_stdout did not isolate into DocumentWorkerException.");
        }

        var postCorruptPing = await worker.PingAsync();
        Require(postCorruptPing.Ok && postCorruptPing.WorkerPid > 0, "Worker did not recover after corrupt_stdout.");

        // 2G. Idle auto-shutdown
        await Task.Delay(500);
        Require(!worker.IsWorkerRunning && worker.CurrentWorkerPid is null,
            "DocumentWorkerClient did not auto-shutdown after IdleShutdownDelay elapsed.");
    }

    // ==================== 3. Structured File Ingestion, Pre-Flight & Provider Wire Compatibility (m6-ingest) ====================

    private static async Task CheckIngestionPreFlightOutboundAndProvidersAsync(string repoRoot, string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        string corpusDir = Path.Combine(repoRoot, "tests", "Fixtures", "M6Corpus");
        await using var worker = new DocumentWorkerClient();
        using var ingestion = new DocumentIngestionService(worker, ownsWorker: false);
        using var store = new WorkspaceStore(profileDir);

        var project = store.CreateProject("Ingest Proj", wsRoot, instructions: "Cite every document anchor.");

        // 3A. Verify structured source-cited ingestion across all 8 required format families
        (string FileName, ArtifactFormat ExpectedFormat, string ExpectedAnchorSub)[] formats =
        [
            ("quarterly-brief.docx", ArtifactFormat.Docx, "p"),
            ("revenue-forecast.xlsx", ArtifactFormat.Xlsx, "Summary"),
            ("product-roadmap.pptx", ArtifactFormat.Pptx, "slide"),
            ("architecture-overview.pdf", ArtifactFormat.Pdf, "page"),
            ("metrics.csv", ArtifactFormat.Csv, "row"),
            ("design-notes.md", ArtifactFormat.Markdown, "p"),
            ("service-config.json", ArtifactFormat.StructuredText, ""),
            ("OrderProcessor.cs", ArtifactFormat.PlainText, "L")
        ];

        foreach (var (fileName, expectedFmt, anchorSub) in formats)
        {
            var res = await ingestion.IngestPathAsync(Path.Combine(corpusDir, fileName));
            Require(res.Format == expectedFmt, $"Expected format {expectedFmt} for '{fileName}', got {res.Format}.");
            Require(!string.IsNullOrWhiteSpace(res.StructuredText) && res.Citations.Count > 0,
                $"Expected non-empty StructuredText and Citations for '{fileName}'.");
            Require(res.StructuredText.Contains($"[Source: {fileName}", StringComparison.OrdinalIgnoreCase),
                $"StructuredText for '{fileName}' missing '[Source: {fileName}...' tag.");
            if (!string.IsNullOrEmpty(anchorSub))
            {
                Require(res.Citations.Any(c => c.Anchor.Contains(anchorSub, StringComparison.OrdinalIgnoreCase)) ||
                        res.StructuredText.Contains(anchorSub, StringComparison.OrdinalIgnoreCase),
                    $"Citations for '{fileName}' missing anchor token '{anchorSub}'.");
            }
        }

        // 3B. OpenXML attachment validation & token estimation boundaries (preserving archive.zip & random.bin rejection)
        byte[] docxBytes = await File.ReadAllBytesAsync(Path.Combine(corpusDir, "quarterly-brief.docx"));
        byte[] xlsxBytes = await File.ReadAllBytesAsync(Path.Combine(corpusDir, "revenue-forecast.xlsx"));
        byte[] pptxBytes = await File.ReadAllBytesAsync(Path.Combine(corpusDir, "product-roadmap.pptx"));
        byte[] pdfBytes = await File.ReadAllBytesAsync(Path.Combine(corpusDir, "architecture-overview.pdf"));

        var validDocx = ChatAttachmentValidator.Validate("quarterly-brief.docx", docxBytes);
        Require(validDocx.IsValid && validDocx.Attachment!.Kind == ChatAttachmentKind.Text &&
                ChatAttachmentValidator.IsOfficeOpenXmlMediaType(validDocx.Attachment.MediaType),
            "Valid .docx attachment validation failed.");

        var inlineDocxAtt = ChatAttachment.CreateInline(
            "att-docx-1",
            "quarterly-brief.docx",
            validDocx.Attachment!.MediaType,
            ChatAttachmentKind.Text,
            docxBytes);
        Require(ChatAttachmentValidator.VerifyPayloadBytes(inlineDocxAtt, docxBytes) is null,
            "VerifyPayloadBytes rejected valid OpenXML .docx ZIP payload.");

        Require(!ChatAttachmentValidator.Validate("archive.zip", [0x50, 0x4B, 0x03, 0x04]).IsValid,
            "Plain archive.zip MUST remain rejected by ChatAttachmentValidator.");
        Require(!ChatAttachmentValidator.Validate("corrupt.docx", [0x50, 0x4B, 0x03, 0x04, 0x01, 0x02]).IsValid,
            "Corrupt non-OpenXML .docx MUST be rejected.");
        Require(!ChatAttachmentValidator.Validate("random.bin", [0x00, 0xFF, 0xFE, 0x89]).IsValid,
            "random.bin MUST remain rejected.");

        // 3C. OutboundContextAssembler & workspace_fts across imported Office + PDF + Library items on !SupportsPdf provider
        var docxAsset = store.ImportAsset(project.Id, "copy", Path.Combine(corpusDir, "quarterly-brief.docx"));
        var xlsxAsset = store.ImportAsset(project.Id, "copy", Path.Combine(corpusDir, "revenue-forecast.xlsx"));
        var pptxAsset = store.ImportAsset(project.Id, "library", Path.Combine(corpusDir, "product-roadmap.pptx"));
        var pdfAsset = store.ImportAsset(project.Id, "copy", Path.Combine(corpusDir, "architecture-overview.pdf"));

        string pngPath = Path.Combine(wsRoot, "diagram.png");
        await File.WriteAllBytesAsync(pngPath, ValidPng1x1.ToArray());
        var pngAsset = store.ImportAsset(project.Id, "link", pngPath);

        string binPath = Path.Combine(wsRoot, "random.bin");
        await File.WriteAllBytesAsync(binPath, [0x00, 0xDE, 0xAD, 0xBE, 0xEF]);
        var binAsset = store.ImportAsset(project.Id, "link", binPath);

        var assetIngest = await ingestion.IngestAssetAsync(store, docxAsset.Id);
        Require(assetIngest.Citations.Count > 0, "IngestAssetAsync returned 0 citations for DOCX asset.");
        Require(!string.IsNullOrWhiteSpace(pptxAsset.LibraryItemId), "Library-imported PPTX must have LibraryItemId.");
        var libItem = store.ListLibraryItems().Single(i => i.Id == pptxAsset.LibraryItemId);
        var libIngest = await ingestion.IngestLibraryItemAsync(store, libItem.Id);
        Require(libIngest.Format == ArtifactFormat.Pptx && libIngest.Citations.Count > 0, "IngestLibraryItemAsync failed on PPTX.");

        var nonNativeConn = new ChatConnection(
            Id: "deepseek-nonnative",
            DisplayName: "DeepSeek NonNative",
            Model: "deepseek-chat",
            Provider: "deepseek",
            EndpointOrigin: "http://127.0.0.1:18081",
            EndpointBaseUrl: "http://127.0.0.1:18081/v1",
            Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Vision: false, Attachments: false, Tools: true));

        var outbound = OutboundContextAssembler.Assemble(
            project: project,
            isPrivateThread: false,
            userPrompt: "Review all project documents.",
            explicitSelectedAssets: [docxAsset, xlsxAsset, pptxAsset, pdfAsset, pngAsset, binAsset],
            explicitAttachments: [inlineDocxAtt],
            targetConnection: nonNativeConn,
            candidateMemories: [],
            includePersonalMemories: false);

        Require(outbound.IncludedAssets.Count == 4,
            $"Expected all 4 DOCX/XLSX/PPTX/PDF assets included on !SupportsPdf model, got {outbound.IncludedAssets.Count}.");
        Require(outbound.OmittedItems.Any(o => o.ItemLabel.Contains("diagram.png", StringComparison.OrdinalIgnoreCase)),
            "Image asset must still be omitted on non-vision model.");
        Require(outbound.OmittedItems.Any(o => o.ItemLabel.Contains("random.bin", StringComparison.OrdinalIgnoreCase)),
            "Unknown binary random.bin must still be omitted.");

        var ftsHits = store.SearchWorkspace(project.Id, "Summary");
        Require(ftsHits.Count >= 1, "workspace_fts did not index extracted text from imported Office/PDF assets.");

        // 3D. Verify all 5 IChatProvider implementations serialize OpenXML ChatAttachment as structured extracted text (never raw PK bytes)
        ChatTurn[] historyWithDocx =
        [
            new("u1", "user", "Summarize attached DOCX.", nonNativeConn.Id, nonNativeConn.Model, "complete", Attachments: [inlineDocxAtt])
        ];

        var scriptedDeltas = new List<string>();
        var scripted = new ScriptedChatProvider();
        await foreach (var ev in scripted.StreamAsync(new ChatConnection("local", "Local", "scripted", "local"), historyWithDocx, CancellationToken.None))
        {
            if (!string.IsNullOrEmpty(ev.Delta))
                scriptedDeltas.Add(ev.Delta);
        }
        Require(scriptedDeltas.Count > 0, "ScriptedChatProvider failed to stream turn with OpenXML DOCX attachment.");

        foreach (string prov in new[] { "openai", "anthropic", "gemini", "compatible" })
        {
            string capturedRequestBody = "";
            using var http = new HttpClient(new DelegateHttpHandler(async req =>
            {
                capturedRequestBody = req.Content is null ? "" : await req.Content.ReadAsStringAsync();
                return BuildSimpleTextSseResponse(prov, "Provider read DOCX ok.");
            }));

            var conn = new ChatConnection(
                Id: $"c-{prov}",
                DisplayName: prov,
                Model: prov switch
                {
                    "openai" => "gpt-4.1",
                    "anthropic" => "claude-sonnet-4-20250514",
                    "gemini" => "gemini-2.5-pro",
                    _ => "compat-model"
                },
                Provider: prov,
                EndpointOrigin: "http://127.0.0.1:18082",
                EndpointBaseUrl: prov == "gemini" ? "http://127.0.0.1:18082/v1beta" : "http://127.0.0.1:18082/v1",
                Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Attachments: false));

            IChatProvider chatProvider = prov switch
            {
                "openai" => new OpenAiChatProvider(http, () => "sk-test-123"),
                "anthropic" => new AnthropicChatProvider(http, () => "sk-ant-123"),
                "gemini" => new GeminiChatProvider(http, () => "sk-gem-123"),
                _ => new OpenAiCompatibleChatProvider(http, () => "sk-cmp-123")
            };

            var sb = new StringBuilder();
            await foreach (var item in chatProvider.StreamAsync(conn, historyWithDocx, CancellationToken.None))
            {
                sb.Append(item.Delta);
            }

            Require(sb.ToString().Contains("Provider read DOCX ok.", StringComparison.Ordinal), $"{prov} did not stream reply.");
            Require(capturedRequestBody.Contains("quarterly-brief.docx", StringComparison.OrdinalIgnoreCase),
                $"{prov} wire payload did not include structured source citation for DOCX attachment.");
        }
    }

    // ==================== 4. Format Engines, Store Revisions, Lazy Import & Independent Readers (R3 & m6-accept) ====================

    private static async Task CheckEnginesStoreLazyImportAndIndependentReadersAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        Require(WorkspaceStore.CurrentSchemaVersion == 3, "WorkspaceStore.CurrentSchemaVersion must remain 3.");
        Require(ChatStore.CurrentSchemaVersion == 4, "ChatStore.CurrentSchemaVersion must remain 4.");

        var project = store.CreateProject("Engines RoundTrip", wsRoot);
        var unboundThread = chatStore.CreateThread();

        await using var worker = new DocumentWorkerClient();

        // 4A. EnsureArtifactFromSource on both project file and unbound Chat thread (projectId == null) + overwrite protection
        string origNotePath = Path.Combine(wsRoot, "immutable-spec.md");
        byte[] origNoteBytes = Utf8NoBom.GetBytes("# Immutable Spec\n\nLine A stays untouched.\nLine B initial value.\n");
        await File.WriteAllBytesAsync(origNotePath, origNoteBytes);
        string origNoteSha = ComputeFileSha256(origNotePath);

        var (importedProjArt, importedProjRev1) = store.EnsureArtifactFromSource(
            projectId: project.Id,
            threadId: null,
            fileName: "immutable-spec.md",
            mediaType: "text/markdown",
            sourceBytes: origNoteBytes,
            sourcePath: origNotePath);
        Require(importedProjArt.CurrentRevisionNumber == 1 && importedProjRev1.AuthorKind == ArtifactAuthorKind.Import,
            "EnsureArtifactFromSource must create v1 with AuthorKind.Import.");

        var (idempotentArt, _) = store.EnsureArtifactFromSource(
            projectId: project.Id,
            threadId: null,
            fileName: "immutable-spec.md",
            mediaType: "text/markdown",
            sourceBytes: origNoteBytes,
            sourcePath: origNotePath);
        Require(idempotentArt.Id == importedProjArt.Id && idempotentArt.CurrentRevisionNumber == 1,
            "EnsureArtifactFromSource must be idempotent for identical source.");

        var (unboundArt, _) = store.EnsureArtifactFromSource(
            projectId: null,
            threadId: unboundThread.Id,
            fileName: "unbound-attachment.csv",
            mediaType: "text/csv",
            sourceBytes: Utf8NoBom.GetBytes("col1,col2\na,1\n"));
        Require(unboundArt.ProjectId is null && unboundArt.ThreadId == unboundThread.Id,
            "EnsureArtifactFromSource failed on unbound Chat thread (projectId == null).");

        // Annotate v1 lines and revise to v2 -> verify stale vs fresh annotation detection & export overwrite guard
        var annFresh = store.AddArtifactAnnotation(importedProjArt.Id, ArtifactAnchorKind.LineRange, "L1-L1", "Keep title", revisionNumber: 1);
        var annStale = store.AddArtifactAnnotation(importedProjArt.Id, ArtifactAnchorKind.LineRange, "L4-L4", "Update line B", revisionNumber: 1);
        Require(!annFresh.IsStale && !annStale.IsStale, "New annotations must start with IsStale == false.");

        byte[] revisedMdBytes = Utf8NoBom.GetBytes("# Immutable Spec\n\nLine A stays untouched.\nLine B updated to v2.\n");
        var (mdArtV2, mdRev2) = store.AddArtifactRevision(
            importedProjArt.Id,
            revisedMdBytes,
            ArtifactAuthorKind.User,
            "Reviewer",
            "edit",
            "Update Line B");
        Require(mdArtV2.CurrentRevisionNumber == 2 && mdRev2.RevisionNumber == 2, "Markdown artifact did not advance to v2.");
        Require(ComputeFileSha256(origNotePath) == origNoteSha, "Revising artifact mutated original source file on disk.");

        var updatedAnns = store.ListArtifactAnnotations(importedProjArt.Id);
        Require(updatedAnns.Single(a => a.Id == annFresh.Id).IsStale == false, "Unchanged L1-L1 annotation wrongly marked stale.");
        Require(updatedAnns.Single(a => a.Id == annStale.Id).IsStale == true, "Changed L4-L4 annotation was not marked stale on v2.");

        bool overwriteBlocked = false;
        try
        {
            _ = store.ExportArtifactRevision(importedProjArt.Id, 2, origNotePath, allowOverwriteOriginal: false);
        }
        catch (WorkspaceException wex) when (wex.ErrorCode == "overwrite_original_denied")
        {
            overwriteBlocked = true;
        }
        Require(overwriteBlocked && ComputeFileSha256(origNotePath) == origNoteSha,
            "ExportArtifactRevision did not block overwriting original source_path with 'overwrite_original_denied'.");

        // In-scope NTFS junction alias pointing to source_path directory MUST ALSO be blocked with overwrite_original_denied
        string origSubDir = Path.Combine(wsRoot, "orig_sub");
        Directory.CreateDirectory(origSubDir);
        string origSubDoc = Path.Combine(origSubDir, "orig_doc.md");
        byte[] origSubBytes = Utf8NoBom.GetBytes("# Sub Orig\nOriginal untouched.\n");
        await File.WriteAllBytesAsync(origSubDoc, origSubBytes);
        string origSubSha = ComputeFileSha256(origSubDoc);

        string aliasDir = Path.Combine(wsRoot, "alias_dir");
        CreateDirectoryJunction(aliasDir, origSubDir);

        var (subArt, _) = store.EnsureArtifactFromSource(
            projectId: project.Id,
            threadId: null,
            fileName: "orig_doc.md",
            mediaType: "text/markdown",
            sourceBytes: origSubBytes,
            sourcePath: origSubDoc);
        _ = store.AddArtifactRevision(subArt.Id, Utf8NoBom.GetBytes("# Sub Revised v2\n"), ArtifactAuthorKind.User, "User", "edit", "Revise v2");

        bool junctionAliasOverwriteBlocked = false;
        try
        {
            _ = store.ExportArtifactRevision(subArt.Id, 2, Path.Combine(aliasDir, "orig_doc.md"), allowOverwriteOriginal: false);
        }
        catch (WorkspaceException wex) when (wex.ErrorCode == "overwrite_original_denied")
        {
            junctionAliasOverwriteBlocked = true;
        }
        Require(junctionAliasOverwriteBlocked && ComputeFileSha256(origSubDoc) == origSubSha,
            "ExportArtifactRevision failed to block overwrite via in-scope NTFS junction alias with 'overwrite_original_denied'.");

        bool adsExportRejected = false;
        try
        {
            _ = store.ExportArtifactRevision(subArt.Id, 2, Path.Combine(wsRoot, "safe_out.md:hidden2"), allowOverwriteOriginal: false);
        }
        catch (WorkspaceException wex) when (wex.ErrorCode is "outside_workspace_scope" or "invalid_argument")
        {
            adsExportRejected = true;
        }
        Require(adsExportRejected, "ExportArtifactRevision did not reject Windows ADS colon destination path upfront.");

        // 4B. DOCX create + tracked-change edit + IndependentDocxReader verification (m6-docx-create, m6-docx-edit)
        var docxCreateSpec = JsonSerializer.SerializeToElement(new
        {
            paragraphs = new object[]
            {
                new { styleId = "Title", text = "Core Checks DOCX Brief" },
                new { styleId = "Heading1", text = "Section 1: Overview" },
                new
                {
                    styleId = "Normal",
                    text = "Latency holds at 40ms across nodes.",
                    runs = new object[]
                    {
                        new { text = "Latency holds at ", bold = true },
                        new { text = "40ms ", italic = true, colorHex = "83475A" },
                        new { text = "across nodes.", underline = true }
                    }
                },
                new { styleId = "Normal", text = "Untouched trailing paragraph keeps exact XML." }
            },
            tables = new object[]
            {
                new
                {
                    headers = new[] { "Tier", "SLO" },
                    rows = new[] { new[] { "Gold", "99.95%" }, new[] { "Silver", "99.9%" } }
                }
            }
        });

        var docxV1 = await worker.CreateArtifactAsync(ArtifactFormat.Docx, "Core DOCX Brief", "core-brief.docx", spec: docxCreateSpec);
        var docxRepV1 = IndependentDocxReader.Inspect(docxV1.ArtifactBytes);
        Require(docxRepV1.Paragraphs.Count >= 4 && docxRepV1.Tables.Count == 1 && docxRepV1.TrackedChangesCount == 0,
            "IndependentDocxReader failed on created v1 DOCX.");

        var docxRevOps = JsonSerializer.SerializeToElement(new
        {
            paragraphEdits = new[]
            {
                new
                {
                    paragraphIndex = 2,
                    newText = "Latency improves to 16ms across isolated nodes.",
                    trackChanges = true,
                    author = "Kittex QA"
                }
            }
        });
        var docxV2 = await worker.ReviseArtifactAsync(ArtifactFormat.Docx, "Core DOCX Brief", "core-brief.docx", docxV1.ArtifactBytes, operations: docxRevOps);
        var docxRepV2 = IndependentDocxReader.Inspect(docxV2.ArtifactBytes);
        Require(docxRepV2.InsertedSpansCount >= 1 && docxRepV2.DeletedSpansCount >= 1,
            "IndependentDocxReader did not find <w:ins> and <w:del> tracked changes in revised DOCX.");
        Require(IndependentDocxReader.VerifyUntouchedParagraphsIdentical(docxV1.ArtifactBytes, docxV2.ArtifactBytes, [2]),
            "Untouched DOCX paragraphs were altered during tracked-change edit.");

        var docxCmp = await worker.CompareRevisionsAsync("art_docx", ArtifactFormat.Docx, "core-brief.docx", 1, docxV1.ArtifactBytes, 2, docxV2.ArtifactBytes);
        Require(docxCmp.ChangedItems.Count >= 1 && docxCmp.CanExportCleanly, "DOCX revision comparison failed.");

        // 4C. XLSX create + cross-sheet formula recalculation + chart verification (m6-xlsx-create, m6-xlsx-edit)
        var xlsxSpec = JsonSerializer.SerializeToElement(new
        {
            sheets = new object[]
            {
                new
                {
                    name = "Summary",
                    cells = new object[]
                    {
                        new { cellRef = "A1", value = "Region" },
                        new { cellRef = "B1", value = "Revenue" },
                        new { cellRef = "A2", value = "NA" },
                        new { cellRef = "B2", value = "200" },
                        new { cellRef = "A3", value = "EMEA" },
                        new { cellRef = "B3", value = "300" },
                        new { cellRef = "A4", value = "APAC" },
                        new { cellRef = "B4", formula = "Regional!B2" },
                        new { cellRef = "A5", value = "Total" },
                        new { cellRef = "B5", formula = "SUM(B2:B4)" },
                        new { cellRef = "A6", value = "Average" },
                        new { cellRef = "B6", formula = "AVERAGE(B2:B4)" },
                        new { cellRef = "A7", value = "TierFlag" },
                        new { cellRef = "B7", formula = "IF(B5>800,1,0)" }
                    },
                    charts = new object[]
                    {
                        new
                        {
                            title = "Revenue Breakdown",
                            chartKind = "bar",
                            categoryFormula = "Summary!$A$2:$A$4",
                            series = new[] { new { name = "Revenue", valuesFormula = "Summary!$B$2:$B$4" } }
                        }
                    }
                },
                new
                {
                    name = "Regional",
                    cells = new object[]
                    {
                        new { cellRef = "A1", value = "SubRegion" },
                        new { cellRef = "B1", value = "Amount" },
                        new { cellRef = "A2", value = "APAC-Core" },
                        new { cellRef = "B2", value = "250" }
                    }
                }
            }
        });

        var xlsxV1 = await worker.CreateArtifactAsync(ArtifactFormat.Xlsx, "Forecast Workbook", "forecast.xlsx", spec: xlsxSpec);
        var xlsxRepV1 = IndependentXlsxReader.Inspect(xlsxV1.ArtifactBytes);
        Require(xlsxRepV1.AllFormulasMatchCache && xlsxRepV1.AllChartsIntact && xlsxRepV1.ChartCount == 1,
            "IndependentXlsxReader failed on v1 XLSX.");

        // Update Regional!B2 from 250 -> 500: Total B5 moves from 750 -> 1000, Average B6 -> 333.33..., IF(B5>800,1,0) moves 0 -> 1
        var xlsxRevOps = JsonSerializer.SerializeToElement(new
        {
            cellUpdates = new[] { new { sheetName = "Regional", cellRef = "B2", value = "500" } }
        });
        var xlsxV2 = await worker.ReviseArtifactAsync(ArtifactFormat.Xlsx, "Forecast Workbook", "forecast.xlsx", xlsxV1.ArtifactBytes, operations: xlsxRevOps);
        var xlsxRepV2 = IndependentXlsxReader.Inspect(xlsxV2.ArtifactBytes);
        Require(xlsxRepV2.AllFormulasMatchCache && xlsxRepV2.AllChartsIntact,
            "IndependentXlsxReader detected stale formula or broken chart reference on v2 XLSX.");
        var summaryCellsV2 = xlsxRepV2.Sheets.Single(s => s.Name == "Summary").Cells.ToDictionary(c => c.CellRef, StringComparer.OrdinalIgnoreCase);
        Require(double.Parse(summaryCellsV2["B5"].CachedValue!, CultureInfo.InvariantCulture) == 1000.0,
            $"Expected Summary!B5 == 1000, got '{summaryCellsV2["B5"].CachedValue}'.");
        Require(double.Parse(summaryCellsV2["B7"].CachedValue!, CultureInfo.InvariantCulture) == 1.0,
            $"Expected Summary!B7 IF formula == 1, got '{summaryCellsV2["B7"].CachedValue}'.");

        // Formula edge-case parity between XlsxFormulaEvaluator and IndependentXlsxReader (#CYCLE!, #DIV/0! propagation, ^ and & precedence, AND/OR/NOT/COUNTA)
        var edgeXlsxSpec = JsonSerializer.SerializeToElement(new
        {
            sheets = new object[]
            {
                new
                {
                    name = "EdgeCases",
                    cells = new object[]
                    {
                        new { cellRef = "A1", formula = "B1 + 1" },
                        new { cellRef = "B1", formula = "A1 + 1" },
                        new { cellRef = "C1", value = "100" },
                        new { cellRef = "D1", value = "0" },
                        new { cellRef = "E1", formula = "C1 / D1" },
                        new { cellRef = "F1", formula = "E1 + 10" },
                        new { cellRef = "G1", formula = "ROUND(C1 / D1, 2)" },
                        new { cellRef = "H1", formula = "SUM(C1, E1)" },
                        new { cellRef = "I1", formula = "2 * 3 ^ 2" },
                        new { cellRef = "J1", value = "10" },
                        new { cellRef = "K1", value = "5" },
                        new { cellRef = "L1", formula = "\"Sum=\" & J1 + K1" },
                        new { cellRef = "M1", formula = "AND(C1>0, D1=0)" },
                        new { cellRef = "N1", formula = "OR(D1>0, J1=10)" },
                        new { cellRef = "O1", formula = "NOT(D1>0)" },
                        new { cellRef = "P1", formula = "COUNTA(C1:D1, L1)" }
                    }
                }
            }
        });
        var edgeXlsx = await worker.CreateArtifactAsync(ArtifactFormat.Xlsx, "Edge Formula Matrix", "edge-formulas.xlsx", spec: edgeXlsxSpec);
        var edgeRep = IndependentXlsxReader.Inspect(edgeXlsx.ArtifactBytes);
        Require(edgeRep.AllFormulasMatchCache, "IndependentXlsxReader disagreed with XlsxFormulaEvaluator on #CYCLE!, #DIV/0!, ^/&, or AND/OR/NOT/COUNTA.");
        var edgeCells = edgeRep.Sheets.Single().Cells.ToDictionary(c => c.CellRef, StringComparer.OrdinalIgnoreCase);
        Require(edgeCells["A1"].CachedValue == "#CYCLE!" && edgeCells["B1"].CachedValue == "#CYCLE!", "Circular arithmetic must evaluate to #CYCLE!.");
        Require(edgeCells["E1"].CachedValue == "#DIV/0!" && edgeCells["F1"].CachedValue == "#DIV/0!" &&
                edgeCells["G1"].CachedValue == "#DIV/0!" && edgeCells["H1"].CachedValue == "#DIV/0!",
            "#DIV/0! must propagate through +, ROUND, and SUM.");
        Require(double.Parse(edgeCells["I1"].CachedValue!, CultureInfo.InvariantCulture) == 18.0, $"Expected 2*3^2 == 18, got '{edgeCells["I1"].CachedValue}'.");
        Require(edgeCells["L1"].CachedValue == "Sum=15", $"Expected '\"Sum=\" & 10 + 5' == 'Sum=15', got '{edgeCells["L1"].CachedValue}'.");
        Require(double.Parse(edgeCells["P1"].CachedValue!, CultureInfo.InvariantCulture) == 3.0, $"Expected COUNTA == 3, got '{edgeCells["P1"].CachedValue}'.");
        var edgeSummary = IndependentArtifactVerifier.Verify("edge-formulas.xlsx", edgeXlsx.ArtifactBytes);
        Require(edgeSummary.IsValid && edgeSummary.FormulasMatch == true, "IndependentArtifactVerifier failed on edge-formulas.xlsx.");

        // 4D. PPTX create with placed PNG asset + target Slide 2 edit preserving Slides 1 & 3 (m6-pptx-create, m6-pptx-edit)
        string pngB64 = Convert.ToBase64String(ValidPng1x1);
        var pptxSpec = JsonSerializer.SerializeToElement(new
        {
            slides = new object[]
            {
                new { title = "Slide 1 Opening", bullets = new[] { "Immutable bullet A" }, notes = "Notes 1" },
                new
                {
                    title = "Slide 2 Architecture",
                    bullets = new[] { "Initial worker bullet" },
                    notes = "Notes 2",
                    asset = new { name = "ArchPng", imageBase64 = pngB64, offsetX = 6400000L, offsetY = 1600000L, extCx = 4200000L, extCy = 3000000L }
                },
                new { title = "Slide 3 Closing", bullets = new[] { "Immutable bullet C" }, notes = "Notes 3" }
            }
        });
        var pptxV1 = await worker.CreateArtifactAsync(ArtifactFormat.Pptx, "Core Deck", "deck.pptx", spec: pptxSpec);
        var pptxRepV1 = IndependentPptxReader.Inspect(pptxV1.ArtifactBytes);
        Require(pptxRepV1.Slides.Count == 3 && pptxRepV1.Slides[1].Shapes.Any(static s => s.IsPicture && s.MediaByteLength > 0),
            "IndependentPptxReader did not find 3 slides and embedded picture on Slide 2.");

        var pptxRevOps = JsonSerializer.SerializeToElement(new
        {
            slideEdits = new[]
            {
                new { slideNumber = 2, newTitle = "Slide 2 Architecture (v2)", newBullets = new[] { "Updated Slide 2 bullet" } }
            }
        });
        var pptxV2 = await worker.ReviseArtifactAsync(ArtifactFormat.Pptx, "Core Deck", "deck.pptx", pptxV1.ArtifactBytes, operations: pptxRevOps);
        Require(IndependentPptxReader.VerifyUntouchedSlidesIdentical(pptxV1.ArtifactBytes, pptxV2.ArtifactBytes, [2]),
            "Editing PPTX Slide 2 mutated untouched Slide 1 or Slide 3 layout/XML.");

        // 4E. Paginated PDF create + PNG previews + replacePage + /Annot + supported editText + unsupported-edit guard (m6-pdf-create, m6-pdf-edit)
        var pdfSpec = JsonSerializer.SerializeToElement(new
        {
            pages = new object[]
            {
                new { heading = "Page 1 Overview", lines = new[] { "Gate status: GATE_PENDING_V1." } },
                new { heading = "Page 2 Draft", lines = new[] { "Draft page two before replacement." } },
                new { heading = "Page 3 Invariants", lines = new[] { "Untouched page three body text." } }
            }
        });
        var pdfV1 = await worker.CreateArtifactAsync(ArtifactFormat.Pdf, "Core PDF Spec", "spec.pdf", spec: pdfSpec);
        Require(pdfV1.PagePreviewPngs is { Count: 3 }, "Created 3-page PDF must include 3 rendered PNG page previews.");
        foreach (byte[] png in pdfV1.PagePreviewPngs!)
        {
            Require(png.Length > 80 && png.AsSpan(0, 8).SequenceEqual(ValidPng1x1[..8]), "Invalid PNG page preview signature.");
            int w = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
            int h = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
            Require(w >= 200 && h >= 200, $"Unexpected PNG preview dimensions {w}x{h}.");
        }

        var pdfRevOps = JsonSerializer.SerializeToElement(new
        {
            replacePage = new { pageNumber = 2, heading = "Page 2 Final", lines = new[] { "Replaced page two content." } },
            addAnnotations = new[] { new { pageNumber = 1, contents = "Approved anchor note", author = "QA", x = 72, y = 640, width = 220, height = 32 } },
            textEdits = new[] { new { pageNumber = 1, findText = "GATE_PENDING_V1", replaceText = "GATE_PASSED_V2" } }
        });
        var pdfV2 = await worker.ReviseArtifactAsync(ArtifactFormat.Pdf, "Core PDF Spec", "spec.pdf", pdfV1.ArtifactBytes, operations: pdfRevOps);
        Require(pdfV2.UnsupportedEdit is null && pdfV2.PagePreviewPngs is { Count: 3 }, "Supported PDF revision failed.");

        var pdfRepV2 = IndependentPdfReader.Inspect(pdfV2.ArtifactBytes);
        Require(pdfRepV2.PageCount == 3, $"Expected 3 PDF pages, got {pdfRepV2.PageCount}.");
        Require(pdfRepV2.Pages[0].ExtractedText.Contains("GATE_PASSED_V2", StringComparison.Ordinal) &&
                pdfRepV2.Pages[0].Annotations.Any(a => a.Contents.Contains("Approved anchor note", StringComparison.Ordinal) && a.Author == "QA"),
            "Page 1 text edit or anchored /Annot (with exact /T Author == 'QA') missing in IndependentPdfReader.");
        Require(pdfRepV2.Pages[1].ExtractedText.Contains("Replaced page two content.", StringComparison.Ordinal),
            "Page 2 replacement text missing in IndependentPdfReader.");
        Require(IndependentPdfReader.VerifyUntouchedPagesIdentical(pdfV1.ArtifactBytes, pdfV2.ArtifactBytes, [1, 2]),
            "Untouched PDF Page 3 content stream changed during Page 1/2 edits.");

        // Verify /T (Alice Reviewer) survives subsequent PDF revision on another page without matching /Type or clobbering to User
        var pdfAuthV1 = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            "Core PDF Spec",
            "spec.pdf",
            pdfV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                addAnnotations = new[] { new { pageNumber = 1, contents = "Sign-off note", author = "Alice Reviewer", x = 80, y = 620, width = 210, height = 30 } }
            }));
        var authIngest = PdfArtifactEngine.Ingest("spec.pdf", "application/pdf", pdfAuthV1.ArtifactBytes, renderPagePreviews: false);
        Require(authIngest.StructuredText.Contains("Alice Reviewer", StringComparison.Ordinal),
            "PdfArtifactEngine.Ingest did not preserve /T (Alice Reviewer) annotation author.");
        var pdfAuthV2 = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            "Core PDF Spec",
            "spec.pdf",
            pdfAuthV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                textEdits = new[] { new { pageNumber = 2, findText = "Draft page two", replaceText = "Final page two" } }
            }));
        var authRepV2 = IndependentPdfReader.Inspect(pdfAuthV2.ArtifactBytes);
        Require(authRepV2.Pages[0].Annotations.Any(a => a.Author == "Alice Reviewer" && a.Contents == "Sign-off note"),
            "Subsequent PDF revision clobbered /T (Alice Reviewer) annotation author on untouched Page 1.");
        Require(Encoding.Latin1.GetString(pdfAuthV2.ArtifactBytes).Contains("/T (Alice Reviewer)", StringComparison.Ordinal),
            "Serialized PDF v2 missing '/T (Alice Reviewer)'.");

        // Verify PDF TJ kerning array [(Pen) -15 (ding)] TJ & <hex> Tj text edits AND non-silent unmatched FindText rejection
        byte[] tjHexPdf = BuildPdfWithTjArrayAndHexRuns();
        var tjHexRevised = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            "TJ Hex PDF",
            "tj-hex.pdf",
            tjHexPdf,
            operations: JsonSerializer.SerializeToElement(new
            {
                textEdits = new[]
                {
                    new { pageNumber = 1, findText = "Pending Status", replaceText = "Approved Final" },
                    new { pageNumber = 1, findText = "HexToken", replaceText = "HexReady" }
                }
            }));
        Require(tjHexRevised.UnsupportedEdit is null, $"TJ/<hex> PDF text edit unexpectedly failed: {tjHexRevised.UnsupportedEdit?.Summary}");
        var tjHexInspect = IndependentPdfReader.Inspect(tjHexRevised.ArtifactBytes);
        Require(tjHexInspect.Pages[0].ExtractedText.Contains("Approved Final", StringComparison.Ordinal) &&
                tjHexInspect.Pages[0].ExtractedText.Contains("HexReady", StringComparison.Ordinal),
            $"TJ/<hex> replacement text missing in IndependentPdfReader: '{tjHexInspect.Pages[0].ExtractedText}'.");

        var unmatchedPdfEdit = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            "Unmatched PDF",
            "spec.pdf",
            pdfV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                textEdits = new[] { new { pageNumber = 1, findText = "NON_EXISTENT_NEEDLE_XYZ", replaceText = "NEW" } }
            }));
        Require(unmatchedPdfEdit.UnsupportedEdit is { IsSupported: false, ErrorCode: "unsupported_artifact_edit" },
            "Unmatched PDF FindText must return UnsupportedEditExplanation instead of a silent 0-edit revision.");

        // Unsupported PDF edit: encrypted /Encrypt PDF returns UnsupportedEdit without corrupting bytes
        byte[] encryptedPdf = BuildMinimalEncryptedPdfBytes();
        var encResult = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            "Encrypted PDF",
            "encrypted.pdf",
            encryptedPdf,
            operations: JsonSerializer.SerializeToElement(new
            {
                textEdits = new[] { new { pageNumber = 1, findText = "A", replaceText = "B" } }
            }));
        Require(encResult.UnsupportedEdit is { IsSupported: false, ErrorCode: "unsupported_artifact_edit" } &&
                encResult.UnsupportedEdit.Reasons.Count > 0,
            "Encrypted PDF edit did not return structured UnsupportedEditExplanation.");
    }

    // ==================== 5. Autonomous Chat & Work Artifact Tools, Governance & Containment (m6-agent-tools) ====================

    private static async Task CheckChatAndWorkAgentToolsGovernanceAndContainmentAsync(string repoRoot, string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string extRoot = Path.Combine(sandbox, "external");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(extRoot);

        string secretPath = Path.Combine(extRoot, "outside-secret.md");
        const string secretCanary = "OUTSIDE_SECRET_CANARY_CORE_7711";
        await File.WriteAllTextAsync(secretPath, secretCanary, Utf8NoBom);
        string secretSha = ComputeFileSha256(secretPath);

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        await using var worker = new DocumentWorkerClient();

        var project = store.CreateProject("AgentTools Proj", wsRoot);
        var boundThread = chatStore.CreateThread();
        _ = store.BindThread(boundThread.Id, project.Id, isPrivate: false);
        var unboundThread = chatStore.CreateThread();

        // 5A. Verify ExecuteInProgressReplyAsync does NOT violate one_stream_per_thread when BeginReply was already called by UI
        {
            using var plainHttp = new HttpClient(new DelegateHttpHandler(_ =>
                Task.FromResult(BuildSimpleTextSseResponse("openai", "Plain in-progress SSE ok."))));
            await using var inProgCoord = new ChatArtifactCoordinator(store, chatStore, worker, plainHttp, _ => "sk-inprog");

            var conn = chatStore.SaveConnection(new ChatConnection(
                "oa-inprog",
                "OpenAI InProg",
                "gpt-4.1",
                "openai",
                EndpointOrigin: "http://127.0.0.1:18085",
                EndpointBaseUrl: "http://127.0.0.1:18085/v1",
                Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Tools: true)));

            var assistantTurn = chatStore.BeginReply(boundThread.Id, "Hello plain stream", conn);
            var history = chatStore.GetPromptHistory(boundThread.Id);
            var textBuilder = new StringBuilder();
            await foreach (var ev in inProgCoord.ExecuteInProgressReplyAsync(new ChatInProgressArtifactTurnRequest(
                ThreadId: boundThread.Id,
                AssistantTurnId: assistantTurn.Id,
                Connection: conn,
                OutboundHistory: history,
                ProjectId: project.Id)))
            {
                textBuilder.Append(ev.Delta);
            }
            chatStore.UpdateReply(assistantTurn.Id, textBuilder.ToString(), "complete");
            Require(textBuilder.ToString().Contains("Plain in-progress SSE ok.", StringComparison.Ordinal),
                "ExecuteInProgressReplyAsync failed on plain non-tool SSE reply.");
        }

        // 5B. Multi-step Chat RunTurnAsync tool loop (create -> revise -> annotate -> compare -> export) + offline 'local' turn
        {
            var postBodies = new List<string>();
            int step = 0;
            using var toolHttp = new HttpClient(new DelegateHttpHandler(async req =>
            {
                string body = req.Content is null ? "" : await req.Content.ReadAsStringAsync();
                postBodies.Add(body);
                int cur = Interlocked.Increment(ref step);
                if (cur == 1)
                {
                    return BuildOpenAiFunctionCallSse(1, "artifact_create", new
                    {
                        format = "docx",
                        title = "Conversational Brief",
                        fileName = "conv-brief.docx",
                        spec = new
                        {
                            paragraphs = new object[]
                            {
                                new { styleId = "Title", text = "Conversational Brief" },
                                new { styleId = "Normal", text = "Initial conversational metric is 10." }
                            }
                        }
                    });
                }
                if (cur == 2)
                {
                    string artId = ExtractArtifactIdFromJsonText(body);
                    return BuildOpenAiFunctionCallSse(2, "artifact_revise", new
                    {
                        artifactId = artId,
                        changeSummary = "Tracked update to 25",
                        operations = new
                        {
                            paragraphEdits = new[]
                            {
                                new { paragraphIndex = 1, newText = "Revised conversational metric is 25.", trackChanges = true }
                            }
                        }
                    });
                }
                if (cur == 3)
                {
                    string artId = ExtractArtifactIdFromJsonText(body);
                    return BuildOpenAiFunctionCallSse(3, "artifact_export", new
                    {
                        artifactId = artId,
                        outputPath = "exports/conv-brief-v2.docx"
                    });
                }

                return BuildSimpleTextSseResponse("openai", "Created, revised, and exported conv-brief-v2.docx.");
            }));

            await using var chatCoord = new ChatArtifactCoordinator(store, chatStore, worker, toolHttp, _ => "sk-chat-loop");
            var conn = chatStore.SaveConnection(new ChatConnection(
                "oa-chat-loop",
                "OpenAI Chat Loop",
                "gpt-4.1",
                "openai",
                EndpointOrigin: "http://127.0.0.1:18086",
                EndpointBaseUrl: "http://127.0.0.1:18086/v1",
                Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Tools: true)));

            string corpusCsv = Path.Combine(repoRoot, "tests", "Fixtures", "M6Corpus", "metrics.csv");
            var turnRes = await chatCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: boundThread.Id,
                Prompt: "Read metrics.csv and create, revise, and export conv-brief.docx.",
                Connection: conn,
                ProjectId: project.Id,
                AttachmentPaths: [corpusCsv]));

            Require(turnRes.ToolCallsExecuted.Count == 3, $"Expected 3 tool calls executed, got {turnRes.ToolCallsExecuted.Count}.");
            Require(turnRes.ArtifactCards.Count >= 2, $"Expected >= 2 inline ConversationArtifactCards, got {turnRes.ArtifactCards.Count}.");
            string exportedDocx = Path.Combine(wsRoot, "exports", "conv-brief-v2.docx");
            Require(File.Exists(exportedDocx), "artifact_export tool did not write exports/conv-brief-v2.docx.");
            var exportedInspect = IndependentDocxReader.Inspect(await File.ReadAllBytesAsync(exportedDocx));
            Require(exportedInspect.TrackedChangesCount >= 2, "Exported conversational DOCX missing tracked changes.");

            // Offline 'local' Chat turn also creates artifact & card
            var localRes = await chatCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: boundThread.Id,
                Prompt: "Create a markdown artifact summarizing the sprint goals.",
                ConnectionId: "local",
                ProjectId: project.Id));
            Require(localRes.ArtifactCards.Count >= 1, "Offline 'local' ChatArtifactCoordinator turn did not emit an artifact card.");
        }

        // 5C. Work mode: PlanFirst pause/resume + offline ScriptedWorkAgent + v3 SQLite CHECK constraint preservation
        {
            int workStep = 0;
            using var workHttp = new HttpClient(new DelegateHttpHandler(_ =>
            {
                int cur = Interlocked.Increment(ref workStep);
                if (cur is 1 or 3)
                {
                    return Task.FromResult(BuildOpenAiFunctionCallSse(cur, "artifact_create", new
                    {
                        format = "xlsx",
                        title = "Work Plan Workbook",
                        fileName = "work-plan.xlsx"
                    }));
                }

                return Task.FromResult(BuildSimpleTextSseResponse("openai", "Work XLSX artifact complete."));
            }));

            var workConn = chatStore.SaveConnection(new ChatConnection(
                "oa-work-m6",
                "OpenAI Work M6",
                "gpt-4.1",
                "openai",
                EndpointOrigin: "http://127.0.0.1:18087",
                EndpointBaseUrl: "http://127.0.0.1:18087/v1",
                Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Tools: true)));

            await using var workRunner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                httpClient: workHttp,
                readApiKey: _ => "sk-work-m6",
                documentWorker: worker);

            // Unapproved PlanFirst pauses mutating artifact_create
            int artifactsBeforePlan = store.ListArtifacts(projectId: project.Id).Count;
            var pausedRun = await workRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Prompt: "Create work-plan.xlsx.",
                Connection: workConn,
                Policy: WorkExecutionPolicy.PlanFirst));
            Require(pausedRun.PendingApprovals.Count >= 1, "Work PlanFirst did not create a pending plan approval on artifact_create.");
            Require(store.ListArtifacts(projectId: project.Id).Count == artifactsBeforePlan,
                "Work PlanFirst executed artifact_create before plan approval.");

            // Approve plan and resume -> creates XLSX and emits ArtifactCards
            var resumedRun = await workRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                TaskId: pausedRun.TaskId,
                Prompt: "Proceed with approved plan.",
                Connection: workConn,
                Policy: WorkExecutionPolicy.PlanFirst,
                ApprovePlan: true,
                Resume: true));
            Require(resumedRun.ArtifactCards is { Count: >= 1 }, "Approved Work run did not populate ArtifactCards.");

            // Offline ScriptedWorkAgent creates artifact with attached corpus PDF
            string corpusPdf = Path.Combine(repoRoot, "tests", "Fixtures", "M6Corpus", "architecture-overview.pdf");
            byte[] pdfBytes = await File.ReadAllBytesAsync(corpusPdf);
            var pdfAtt = ChatAttachment.CreateInline("att-work-pdf", "architecture-overview.pdf", "application/pdf", ChatAttachmentKind.Pdf, pdfBytes);

            var scriptedWorkRun = await workRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Prompt: "Ingest attached PDF and create a DOCX summary artifact.",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                Attachments: [pdfAtt]));
            Require(scriptedWorkRun.ArtifactCards is { Count: >= 1 }, "ScriptedWorkAgent did not emit ArtifactCards.");
        }

        // 5D. Adversarial path containment, Deny-grant ExternalLink assetId enforcement, Unbound/Private Chat asset isolation,
        //     ChatArtifactCoordinator cancellation propagation, 8-family wire citations (!SupportsPdf / !SupportsTextAttachments),
        //     and CodexWorkSessionAdapter dynamicTools + item/tool/call + PlanFirst governance
        {
            string blockedSubDir = Path.Combine(wsRoot, "restricted");
            Directory.CreateDirectory(blockedSubDir);
            string blockedFile = Path.Combine(blockedSubDir, "denied.md");
            await File.WriteAllTextAsync(blockedFile, "DENIED_BY_GRANT_CONTENT", Utf8NoBom);

            var workCoord = new WorkCoordinator(store);
            _ = workCoord.FileTools.RecordGrant(
                projectId: project.Id,
                capability: WorkCapability.Read,
                scopeKind: WorkGrantScopeKind.ProjectScope,
                decision: WorkGrantDecision.Deny,
                scopePath: "restricted",
                reason: "Deny restricted directory reads");

            string trashDir = Path.Combine(wsRoot, ".kittex-trash");
            Directory.CreateDirectory(trashDir);
            await File.WriteAllTextAsync(Path.Combine(trashDir, "deleted.md"), "TRASH_CANARY", Utf8NoBom);

            var advCases = new (string Label, string ToolName, object Args, string ExpectedErrorCode, string? TargetThreadId)[]
            {
                ("parent traversal", "artifact_read", new { path = "../external/outside-secret.md" }, "outside_workspace_scope", boundThread.Id),
                ("absolute external path", "artifact_read", new { path = secretPath }, "outside_workspace_scope", boundThread.Id),
                (".kittex-trash segment", "artifact_read", new { path = ".kittex-trash/deleted.md" }, "outside_workspace_scope", boundThread.Id),
                ("ADS alternate data stream", "artifact_revise", new { sourcePath = "note.md:ads_stream", content = "x" }, "outside_workspace_scope", boundThread.Id),
                ("narrower Deny grant", "artifact_read", new { path = "restricted/denied.md" }, "permission_denied", boundThread.Id),
                ("unbound Chat filesystem path", "artifact_read", new { path = Path.Combine(wsRoot, "restricted", "denied.md") }, "outside_workspace_scope", unboundThread.Id)
            };

            var advConn = chatStore.SaveConnection(new ChatConnection(
                "oa-adv",
                "OpenAI Adv",
                "gpt-4.1",
                "openai",
                EndpointOrigin: "http://127.0.0.1:18088",
                EndpointBaseUrl: "http://127.0.0.1:18088/v1",
                Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Attachments: true, Tools: true)));

            foreach (var (label, toolName, toolArgs, expectedCode, targetTid) in advCases)
            {
                var caseBodies = new List<string>();
                int caseStep = 0;
                using var caseHttp = new HttpClient(new DelegateHttpHandler(async req =>
                {
                    string body = req.Content is null ? "" : await req.Content.ReadAsStringAsync();
                    caseBodies.Add(body);
                    return Interlocked.Increment(ref caseStep) == 1
                        ? BuildOpenAiFunctionCallSse(1, toolName, toolArgs)
                        : BuildSimpleTextSseResponse("openai", "Blocked.");
                }));

                await using var caseCoord = new ChatArtifactCoordinator(store, chatStore, worker, caseHttp, _ => "sk-adv");
                bool rejectedWithExpectedCode = false;
                try
                {
                    _ = await caseCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                        ThreadId: targetTid!,
                        Prompt: $"Adversarial check: {label}",
                        Connection: advConn,
                        ProjectId: targetTid == boundThread.Id ? project.Id : null));
                    rejectedWithExpectedCode = caseBodies.Any(b => b.Contains(expectedCode, StringComparison.Ordinal));
                }
                catch (WorkspaceException wex) when (wex.ErrorCode == expectedCode)
                {
                    rejectedWithExpectedCode = true;
                }

                Require(rejectedWithExpectedCode, $"Adversarial case '{label}' was not rejected with '{expectedCode}'.");
                foreach (string body in caseBodies)
                {
                    Require(!body.Contains(secretCanary, StringComparison.Ordinal), $"External secret canary leaked in '{label}'.");
                    Require(!body.Contains("TRASH_CANARY", StringComparison.Ordinal), $".kittex-trash canary leaked in '{label}'.");
                    Require(!body.Contains("DENIED_BY_GRANT_CONTENT", StringComparison.Ordinal), $"Deny-grant content leaked in '{label}'.");
                }
            }

            // 5E. WorkGrantDecision.Deny on ExternalLink assetId blocks WorkAgentRunner (API & local) and ChatArtifactCoordinator (API & local)
            var deniedLinkAsset = store.ImportAsset(project.Id, "link", blockedFile);
            {
                var leakCheckBodies = new List<string>();
                using var denyHttp = new HttpClient(new DelegateHttpHandler(async req =>
                {
                    string b = req.Content is null ? "" : await req.Content.ReadAsStringAsync();
                    leakCheckBodies.Add(b);
                    return BuildSimpleTextSseResponse("openai", "Should not reach.");
                }));

                await using var denyWorkRunner = new WorkAgentRunner(
                    store: store,
                    chatStore: chatStore,
                    httpClient: denyHttp,
                    readApiKey: _ => "sk-deny",
                    documentWorker: worker);
                await using var denyChatCoord = new ChatArtifactCoordinator(store, chatStore, worker, denyHttp, _ => "sk-deny");

                // Work API with denied ExternalLink assetId
                bool workApiDenied = false;
                try
                {
                    _ = await denyWorkRunner.RunPromptAsync(new WorkPromptRequest(
                        ProjectId: project.Id,
                        Prompt: "Summarize this asset.",
                        Connection: advConn,
                        Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                        AssetIds: [deniedLinkAsset.Id]));
                }
                catch (WorkspaceException wex) when (wex.ErrorCode == "permission_denied")
                {
                    workApiDenied = true;
                }
                Require(workApiDenied, "WorkAgentRunner (API) did not block denied ExternalLink assetId with 'permission_denied'.");

                // Work local ScriptedWorkAgent with denied ExternalLink assetId
                bool workLocalDenied = false;
                try
                {
                    _ = await denyWorkRunner.RunPromptAsync(new WorkPromptRequest(
                        ProjectId: project.Id,
                        Prompt: "Summarize asset into a docx.",
                        Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                        AssetIds: [deniedLinkAsset.Id]));
                }
                catch (WorkspaceException wex) when (wex.ErrorCode == "permission_denied")
                {
                    workLocalDenied = true;
                }
                Require(workLocalDenied, "WorkAgentRunner (local) did not block denied ExternalLink assetId with 'permission_denied'.");

                // Chat local with denied ExternalLink assetId
                bool chatLocalDenied = false;
                try
                {
                    _ = await denyChatCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                        ThreadId: boundThread.Id,
                        Prompt: "Summarize asset into a docx.",
                        ConnectionId: "local",
                        ProjectId: project.Id,
                        AssetIds: [deniedLinkAsset.Id]));
                }
                catch (WorkspaceException wex) when (wex.ErrorCode == "permission_denied")
                {
                    chatLocalDenied = true;
                }
                Require(chatLocalDenied, "ChatArtifactCoordinator (local) did not block denied ExternalLink assetId with 'permission_denied'.");

                // Chat API with denied ExternalLink assetId
                bool chatApiDenied = false;
                try
                {
                    _ = await denyChatCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                        ThreadId: boundThread.Id,
                        Prompt: "Summarize asset.",
                        Connection: advConn,
                        ProjectId: project.Id,
                        AssetIds: [deniedLinkAsset.Id]));
                }
                catch (WorkspaceException wex) when (wex.ErrorCode == "permission_denied")
                {
                    chatApiDenied = true;
                }
                Require(chatApiDenied, "ChatArtifactCoordinator (API) did not block denied ExternalLink assetId with 'permission_denied'.");

                foreach (string b in leakCheckBodies)
                {
                    Require(!b.Contains("DENIED_BY_GRANT_CONTENT", StringComparison.Ordinal),
                        "Denied ExternalLink asset content leaked into outbound HTTP body.");
                }
            }

            // 5F. Unbound & Private Chat threads reject unselected project assetIds with asset_not_found
            string allowedFilePath = Path.Combine(wsRoot, "allowed-project-doc.md");
            await File.WriteAllTextAsync(allowedFilePath, "PROJECT_SCOPED_ONLY_TOKEN_8844", Utf8NoBom);
            var allowedProjAsset = store.ImportAsset(project.Id, "copy", allowedFilePath);
            var privateThread = chatStore.CreateThread();
            _ = store.BindThread(privateThread.Id, project.Id, isPrivate: true);

            {
                bool unboundAssetRejected = false;
                await using var isoCoord = new ChatArtifactCoordinator(store, chatStore, worker);
                try
                {
                    _ = await isoCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                        ThreadId: unboundThread.Id,
                        Prompt: "Summarize asset.",
                        ConnectionId: "local",
                        AssetIds: [allowedProjAsset.Id]));
                }
                catch (WorkspaceException wex) when (wex.ErrorCode == "asset_not_found")
                {
                    unboundAssetRejected = true;
                }
                Require(unboundAssetRejected, "Unbound Chat thread did not reject project assetId with 'asset_not_found'.");

                foreach (var (isoLabel, isoTid, isoPid) in new (string, string, string?)[]
                {
                    ("unbound tool artifact_read(assetId)", unboundThread.Id, null),
                    ("private thread unselected tool artifact_read(assetId)", privateThread.Id, project.Id)
                })
                {
                    var isoBodies = new List<string>();
                    int isoStep = 0;
                    using var isoHttp = new HttpClient(new DelegateHttpHandler(async req =>
                    {
                        string b = req.Content is null ? "" : await req.Content.ReadAsStringAsync();
                        isoBodies.Add(b);
                        return Interlocked.Increment(ref isoStep) == 1
                            ? BuildOpenAiFunctionCallSse(1, "artifact_read", new { assetId = allowedProjAsset.Id })
                            : BuildSimpleTextSseResponse("openai", "Done.");
                    }));
                    await using var toolIsoCoord = new ChatArtifactCoordinator(store, chatStore, worker, isoHttp, _ => "sk-iso");
                    bool blockedAsset = false;
                    try
                    {
                        _ = await toolIsoCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                            ThreadId: isoTid,
                            Prompt: isoLabel,
                            Connection: advConn,
                            ProjectId: isoPid));
                        blockedAsset = isoBodies.Any(b => b.Contains("asset_not_found", StringComparison.Ordinal));
                    }
                    catch (WorkspaceException wex) when (wex.ErrorCode == "asset_not_found")
                    {
                        blockedAsset = true;
                    }
                    Require(blockedAsset, $"{isoLabel} did not reject project assetId with 'asset_not_found'.");
                    Require(isoBodies.All(b => !b.Contains("PROJECT_SCOPED_ONLY_TOKEN_8844", StringComparison.Ordinal)),
                        $"Project asset content leaked during {isoLabel}.");
                }
            }

            // 5G. ChatArtifactCoordinator propagates OperationCanceledException on caller cancellation
            {
                using var cancelTurnCts = new CancellationTokenSource();
                var cancelThread = chatStore.CreateThread();
                _ = store.BindThread(cancelThread.Id, project.Id, isPrivate: false);

                using var slowHttp = new HttpClient(new DelegateHttpHandler(async (_, ct) =>
                {
                    cancelTurnCts.CancelAfter(40);
                    await Task.Delay(5_000, ct);
                    return BuildSimpleTextSseResponse("openai", "Never reached");
                }));
                await using var cancelCoord = new ChatArtifactCoordinator(store, chatStore, worker, slowHttp, _ => "sk-cancel");
                bool propagatedOce = false;
                try
                {
                    _ = await cancelCoord.RunTurnAsync(
                        new ChatArtifactTurnRequest(
                            ThreadId: cancelThread.Id,
                            Prompt: "Cancel me.",
                            Connection: advConn,
                            ProjectId: project.Id),
                        cancelTurnCts.Token);
                }
                catch (OperationCanceledException)
                {
                    propagatedOce = true;
                }
                Require(propagatedOce, "ChatArtifactCoordinator.RunTurnAsync did not propagate OperationCanceledException.");
                Require(chatStore.GetTurns(cancelThread.Id).Last().Status == "interrupted",
                    "Cancelled ChatArtifactCoordinator turn was not marked 'interrupted'.");
            }

            // 5H. WorkAgentRunner !SupportsPdf (deepseek) & !SupportsTextAttachments (compatible) staged attachments + 8-family [Source: ...] wire citations
            {
                string corpusDir = Path.Combine(repoRoot, "tests", "Fixtures", "M6Corpus");
                byte[] pdfB = await File.ReadAllBytesAsync(Path.Combine(corpusDir, "architecture-overview.pdf"));
                byte[] mdB = await File.ReadAllBytesAsync(Path.Combine(corpusDir, "design-notes.md"));
                byte[] csvB = await File.ReadAllBytesAsync(Path.Combine(corpusDir, "metrics.csv"));
                byte[] jsonB = await File.ReadAllBytesAsync(Path.Combine(corpusDir, "service-config.json"));
                byte[] csB = await File.ReadAllBytesAsync(Path.Combine(corpusDir, "OrderProcessor.cs"));

                ChatAttachment[] fiveAttachments =
                [
                    ChatAttachment.CreateInline("att-pdf", "architecture-overview.pdf", "application/pdf", ChatAttachmentKind.Pdf, pdfB),
                    ChatAttachment.CreateInline("att-md", "design-notes.md", "text/markdown", ChatAttachmentKind.Text, mdB),
                    ChatAttachment.CreateInline("att-csv", "metrics.csv", "text/csv", ChatAttachmentKind.Text, csvB),
                    ChatAttachment.CreateInline("att-json", "service-config.json", "application/json", ChatAttachmentKind.Text, jsonB),
                    ChatAttachment.CreateInline("att-cs", "OrderProcessor.cs", "text/plain", ChatAttachmentKind.Text, csB)
                ];

                // Verify SupportsPdf == true (openai) Chat turn STILL emits [Source: ...] citations for PDF, Markdown, CSV, JSON, and C#
                var oaCiteBodies = new List<string>();
                using (var oaCiteHttp = new HttpClient(new DelegateHttpHandler(async req =>
                {
                    oaCiteBodies.Add(req.Content is null ? "" : await req.Content.ReadAsStringAsync());
                    return BuildSimpleTextSseResponse("openai", "Cited all 5 formats.");
                })))
                {
                    await using var oaCiteCoord = new ChatArtifactCoordinator(store, chatStore, worker, oaCiteHttp, _ => "sk-oa-cite");
                    _ = await oaCiteCoord.RunTurnAsync(new ChatArtifactTurnRequest(
                        ThreadId: boundThread.Id,
                        Prompt: "Synthesize all 5 attached files with citations.",
                        Connection: advConn,
                        ProjectId: project.Id,
                        Attachments: fiveAttachments));
                }
                Require(oaCiteBodies.Count >= 1, "Expected outbound OpenAI request.");
                foreach (string expectedFile in new[] { "architecture-overview.pdf", "design-notes.md", "metrics.csv", "service-config.json", "OrderProcessor.cs" })
                {
                    Require(oaCiteBodies[^1].Contains($"[Source: {expectedFile}", StringComparison.OrdinalIgnoreCase),
                        $"OpenAI (SupportsPdf=true) wire payload missing '[Source: {expectedFile}...' citation.");
                }

                // Verify WorkAgentRunner with staged PDF + Markdown/CSV/JSON/C# attachments on !SupportsPdf (deepseek) AND !SupportsTextAttachments (compatible)
                foreach (string nonNativeProv in new[] { "deepseek", "compatible" })
                {
                    var capturedWorkBodies = new List<string>();
                    using var nnHttp = new HttpClient(new DelegateHttpHandler(async req =>
                    {
                        capturedWorkBodies.Add(req.Content is null ? "" : await req.Content.ReadAsStringAsync());
                        return BuildSimpleTextSseResponse(nonNativeProv, $"Work {nonNativeProv} ok.");
                    }));

                    var nnConn = chatStore.SaveConnection(new ChatConnection(
                        Id: $"work-{nonNativeProv}",
                        DisplayName: $"Work {nonNativeProv}",
                        Model: nonNativeProv == "deepseek" ? "deepseek-chat" : "local-compat",
                        Provider: nonNativeProv,
                        EndpointOrigin: "http://127.0.0.1:18089",
                        EndpointBaseUrl: "http://127.0.0.1:18089/v1",
                        Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Vision: false, Attachments: false, Tools: true)));

                    await using var nnRunner = new WorkAgentRunner(
                        store: store,
                        chatStore: chatStore,
                        httpClient: nnHttp,
                        readApiKey: _ => "sk-nn",
                        documentWorker: worker);

                    var nnRes = await nnRunner.RunPromptAsync(new WorkPromptRequest(
                        ProjectId: project.Id,
                        Prompt: "Analyze attached PDF, Markdown, CSV, JSON, and C# files.",
                        Connection: nnConn,
                        Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                        Attachments: fiveAttachments));

                    Require(nnRes.TaskStatus == WorkTaskStatus.Completed && capturedWorkBodies.Count >= 1,
                        $"WorkAgentRunner on '{nonNativeProv}' failed with PDF/text attachments.");
                    foreach (string expectedFile in new[] { "architecture-overview.pdf", "design-notes.md", "metrics.csv", "service-config.json", "OrderProcessor.cs" })
                    {
                        Require(capturedWorkBodies[^1].Contains($"[Source: {expectedFile}", StringComparison.OrdinalIgnoreCase),
                            $"WorkAgentRunner '{nonNativeProv}' wire payload missing '[Source: {expectedFile}...' citation.");
                    }
                }
            }

            // 5I. CodexWorkSessionAdapter advertises dynamicTools (artifact_*) and executes item/tool/call honoring PlanFirst & emitting ArtifactCards
            {
                var codexConn = chatStore.SaveConnection(new ChatConnection(
                    Id: "codex-m6-art",
                    DisplayName: "Codex M6 Artifacts",
                    Model: "gpt-5-codex",
                    Provider: "codex",
                    AccessKind: ConnectionAccessKind.SubscriptionSession,
                    BillingKind: BillingProfileKind.PersonalSubscription,
                    LifecycleState: SessionLifecycleState.Active));

                // First: unapproved PlanFirst pauses Codex item/tool/call(artifact_create) before creating artifacts
                int countBeforeCodexPlan = store.ListArtifacts(projectId: project.Id).Count;
                MockCodexArtifactTransport? planTransport = null;
                await using (var codexPlanRunner = new WorkAgentRunner(
                    store: store,
                    chatStore: chatStore,
                    coordinator: workCoord,
                    codexTransportFactory: (_, _, _) =>
                    {
                        planTransport = new MockCodexArtifactTransport(reviseAfterCreate: false);
                        return Task.FromResult<ICodexRpcTransport>(planTransport);
                    },
                    documentWorker: worker))
                {
                    var codexPaused = await codexPlanRunner.RunPromptAsync(new WorkPromptRequest(
                        ProjectId: project.Id,
                        Connection: codexConn,
                        Prompt: "Create codex-plan.md artifact.",
                        Policy: WorkExecutionPolicy.PlanFirst));

                    Require(planTransport is not null && planTransport.ThreadStartJson.Contains("dynamicTools", StringComparison.Ordinal),
                        "CodexWorkSessionAdapter did not send dynamicTools in thread/start.");
                    foreach (string toolName in new[] { "artifact_read", "artifact_create", "artifact_revise", "artifact_compare", "artifact_annotate", "artifact_export" })
                    {
                        Require(planTransport!.ThreadStartJson.Contains(toolName, StringComparison.Ordinal),
                            $"CodexWorkSessionAdapter thread/start dynamicTools missing '{toolName}'.");
                    }
                    Require(codexPaused.PendingApprovals.Count >= 1,
                        "CodexWorkSessionAdapter under unapproved PlanFirst did not pause on mutating item/tool/call(artifact_create).");
                    Require(store.ListArtifacts(projectId: project.Id).Count == countBeforeCodexPlan,
                        "CodexWorkSessionAdapter created artifact before PlanFirst approval.");
                }

                // Second: AutoWithinProjectScope executes item/tool/call(artifact_create -> artifact_revise) and emits ConversationArtifactCards
                await using (var codexAutoRunner = new WorkAgentRunner(
                    store: store,
                    chatStore: chatStore,
                    coordinator: workCoord,
                    codexTransportFactory: (_, _, _) =>
                        Task.FromResult<ICodexRpcTransport>(new MockCodexArtifactTransport(reviseAfterCreate: true)),
                    documentWorker: worker))
                {
                    var codexCompleted = await codexAutoRunner.RunPromptAsync(new WorkPromptRequest(
                        ProjectId: project.Id,
                        Connection: codexConn,
                        Prompt: "Create and revise Codex architecture markdown artifact.",
                        Policy: WorkExecutionPolicy.AutoWithinProjectScope));

                    Require(codexCompleted.TaskStatus == WorkTaskStatus.Completed,
                        $"Codex artifact turn did not complete: {codexCompleted.TaskStatus}");
                    Require(codexCompleted.ArtifactCards is { Count: >= 2 },
                        $"Expected >= 2 ArtifactCards from Codex create+revise item/tool/call, got {codexCompleted.ArtifactCards?.Count ?? 0}.");
                }
            }

            Require(ComputeFileSha256(secretPath) == secretSha, "External secret file mutated.");
        }
    }

    // ==================== Helpers ====================

    private sealed class MockCodexArtifactTransport(bool reviseAfterCreate) : ICodexRpcTransport
    {
        private readonly Channel<string> _toClient = Channel.CreateUnbounded<string>();
        private TaskCompletionSource<string>? _toolReplyWaiter;

        public string ThreadStartJson { get; private set; } = "";

        public Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;

            if (root.TryGetProperty("method", out var mProp))
            {
                string method = mProp.GetString() ?? "";
                long id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : 0;

                switch (method)
                {
                    case "initialize":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { userAgent = "codex-m6-mock/1.0" } }));
                        break;
                    case "account/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { requiresOpenaiAuth = true, account = new { type = "chatgpt", planType = "plus", email = "qa@example.com" } }
                        }));
                        break;
                    case "account/rateLimits/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { ordinaryUsageAllowed = true, rateLimits = new { planType = "plus", spendControlReached = false, primary = new { usedPercent = 10, windowDurationMins = 300 } } }
                        }));
                        break;
                    case "thread/start":
                        ThreadStartJson = jsonLine;
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { thread = new { id = "codex-art-thr-1" } } }));
                        break;
                    case "turn/start":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { turn = new { id = "codex-art-turn-1", status = "inProgress" } } }));
                        _ = Task.Run(DriveArtifactToolCallsAsync);
                        break;
                    case "turn/interrupt":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { } }));
                        _toolReplyWaiter?.TrySetResult("interrupted");
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            method = "turn/completed",
                            @params = new { threadId = "codex-art-thr-1", turn = new { id = "codex-art-turn-1", status = "interrupted" } }
                        }));
                        break;
                }
            }
            else if (root.TryGetProperty("id", out var respId) && respId.ValueKind == JsonValueKind.Number)
            {
                _toolReplyWaiter?.TrySetResult(jsonLine);
            }

            return Task.CompletedTask;
        }

        private async Task DriveArtifactToolCallsAsync()
        {
            _toolReplyWaiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                id = 9101,
                method = "item/tool/call",
                @params = new
                {
                    threadId = "codex-art-thr-1",
                    turnId = "codex-art-turn-1",
                    callId = "call_cdx_art_1",
                    tool = "artifact_create",
                    arguments = new
                    {
                        format = "markdown",
                        title = "Codex Dynamic Spec",
                        fileName = "codex-dynamic.md",
                        content = "# Codex Spec v1\n\nInitial dynamic tool content.\n"
                    }
                }
            }));

            string reply1 = await _toolReplyWaiter.Task.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            if (reply1 == "interrupted" || reply1.Contains("plan_approval", StringComparison.OrdinalIgnoreCase))
            {
                _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                {
                    method = "turn/completed",
                    @params = new { threadId = "codex-art-thr-1", turn = new { id = "codex-art-turn-1", status = "completed" } }
                }));
                return;
            }

            if (reviseAfterCreate)
            {
                string createdId = ExtractArtifactIdFromJsonText(reply1);
                _toolReplyWaiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                {
                    id = 9102,
                    method = "item/tool/call",
                    @params = new
                    {
                        threadId = "codex-art-thr-1",
                        turnId = "codex-art-turn-1",
                        callId = "call_cdx_art_2",
                        tool = "artifact_revise",
                        arguments = new
                        {
                            artifactId = createdId,
                            changeSummary = "Revise Codex artifact to v2",
                            content = "# Codex Spec v2\n\nUpdated via second item/tool/call.\n"
                        }
                    }
                }));

                _ = await _toolReplyWaiter.Task.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            }

            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "item/agentMessage/delta",
                @params = new { threadId = "codex-art-thr-1", delta = "Codex dynamic artifact tools completed." }
            }));
            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "turn/completed",
                @params = new { threadId = "codex-art-thr-1", turn = new { id = "codex-art-turn-1", status = "completed" } }
            }));
        }

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default)
        {
            while (await _toClient.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_toClient.Reader.TryRead(out var line))
                    return line;
            }

            return null;
        }

        public string GetDiagnosticTail() => "";

        public ValueTask DisposeAsync()
        {
            _toClient.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    // ==================== 6. Markdown AST Layout, Vector PDF Tables/Typography & Rich Office Engines ====================

    private static async Task CheckMarkdownAstVectorPdfAndOfficeRichLayoutAsync()
    {
        // 6A. MarkdownDocumentLayout AST checks (H1..H4 clamping, title deduplication, inline styles, sandbox links, lists, pipe tables)
        const string astMarkdown = """
            # CNIT480 Risk Analysis

            ## Executive Summary
            ### Technical Scope
            #### Subsystem Controls
            ##### Level Five Clamped Heading
            ###### Level Six Clamped Heading

            Paragraph with **bold**, *italic*, ***bold italic***, `inline_code()`, ~~deprecated~~, [NIST Guide](https://csrc.nist.gov/guide), and [Download PDF](sandbox:/mnt/data/CNIT480_Risk_Analysis.pdf) plus bare sandbox:/mnt/data/extra.docx reference.

            - Primary bullet
              - Nested child bullet
            1. First numbered step
            2. Second numbered step

            a. Accept low-impact baseline variance.
            b. Mitigate critical exposure with MFA.
            c. Transfer residual liability.

            - [x] Completed control audit
            - [ ] Pending tabletop exercise

            | Risk ID | Description | Score |
            | :--- | :---: | ---: |
            | **R-01** | `auth_service` outage | 20 |
            | *R-02* | Vendor [SLA](sandbox:/mnt/data/sla.pdf) | 12 |
            """;

        var dedupBlocks = MarkdownDocumentLayout.Parse(astMarkdown, deduplicateDocumentTitle: "CNIT480 Risk Analysis");
        var headings = dedupBlocks.Where(static b => b.Kind == MarkdownBlockKind.Heading).ToList();
        Require(headings.Count == 5, $"Expected 5 headings after H1 title deduplication, got {headings.Count}.");
        Require(MarkdownDocumentLayout.GetPlainText(headings[0].Runs) == "Executive Summary" && headings[0].HeadingLevel == 2,
            "Leading duplicate H1 title was not deduplicated cleanly.");
        Require(headings[1].HeadingLevel == 3 && headings[2].HeadingLevel == 4 &&
                headings[3].HeadingLevel == 4 && headings[4].HeadingLevel == 4,
            "H5/H6 headings must clamp to HeadingLevel 4.");

        var nonDedupBlocks = MarkdownDocumentLayout.Parse(astMarkdown, deduplicateDocumentTitle: "Unrelated Title");
        Require(nonDedupBlocks[0].Kind == MarkdownBlockKind.Heading && nonDedupBlocks[0].HeadingLevel == 1 &&
                MarkdownDocumentLayout.GetPlainText(nonDedupBlocks[0].Runs) == "CNIT480 Risk Analysis",
            "Non-matching deduplicateDocumentTitle should preserve leading H1.");

        var richPara = dedupBlocks.First(static b => b.Kind == MarkdownBlockKind.Paragraph);
        var paraRuns = richPara.Runs!;
        Require(paraRuns.Any(static r => r.Bold && !r.Italic && r.Text.Contains("bold", StringComparison.Ordinal)),
            "Missing **bold** inline run.");
        Require(paraRuns.Any(static r => !r.Bold && r.Italic && r.Text.Contains("italic", StringComparison.Ordinal)),
            "Missing *italic* inline run.");
        Require(paraRuns.Any(static r => r.Bold && r.Italic && r.Text.Contains("bold italic", StringComparison.Ordinal)),
            "Missing ***bold italic*** inline run.");
        Require(paraRuns.Any(static r => r.Code && r.Text == "inline_code()" && !r.Text.Contains('`')),
            "Inline `code` run must set Code=true and strip backticks.");
        Require(paraRuns.Any(static r => r.Strikethrough && r.Text.Contains("deprecated", StringComparison.Ordinal)),
            "Missing ~~strikethrough~~ inline run.");
        Require(paraRuns.Any(static r => r.LinkUrl == "https://csrc.nist.gov/guide" && r.Text == "NIST Guide"),
            "External https hyperlink run was not preserved.");
        Require(paraRuns.All(static r => r.LinkUrl is null || !r.LinkUrl.StartsWith("sandbox:", StringComparison.OrdinalIgnoreCase)),
            "Dead sandbox: URL must be stripped from LinkUrl.");
        string paraPlain = MarkdownDocumentLayout.GetPlainText(paraRuns);
        Require(!paraPlain.Contains("sandbox:", StringComparison.OrdinalIgnoreCase) &&
                !paraPlain.Contains("**", StringComparison.Ordinal) &&
                !paraPlain.Contains('`'),
            $"Paragraph plain text retained raw Markdown or sandbox: URI: '{paraPlain}'.");

        var listBlocks = dedupBlocks.Where(static b => b.Kind == MarkdownBlockKind.List).ToList();
        Require(listBlocks.Any(static b => b.ListStyle == MarkdownListStyle.Bullet &&
                                           b.ListItems!.Any(static li => li.SubBlocks.Any(static sb => sb.Kind == MarkdownBlockKind.List &&
                                                                                                       sb.ListItems!.Any(static n => n.NestingLevel >= 1)))),
            "Nested bullet list hierarchy with NestingLevel >= 1 was not preserved.");
        Require(listBlocks.Any(static b => b.ListStyle == MarkdownListStyle.Numbered && b.ListItems!.Count == 2),
            "Numbered list was not parsed.");
        var letteredList = listBlocks.FirstOrDefault(static b => b.ListStyle == MarkdownListStyle.Lettered);
        Require(letteredList is not null && letteredList.ListItems is { Count: 3 } &&
                letteredList.ListItems[0].MarkerText == "a." &&
                letteredList.ListItems[1].MarkerText == "b." &&
                letteredList.ListItems[2].MarkerText == "c.",
            "Lettered list items (a., b., c.) were not converted to MarkdownListStyle.Lettered.");
        Require(listBlocks.Any(static b => b.ListItems!.Any(static li => li.MarkerText.Contains('☑') || li.MarkerText.Contains("[x]", StringComparison.OrdinalIgnoreCase) ||
                                                                         MarkdownDocumentLayout.GetPlainText(li.Runs).Contains("Completed control audit", StringComparison.Ordinal))),
            "Task list items ([x] / [ ]) were not parsed.");

        var tableBlock = dedupBlocks.FirstOrDefault(static b => b.Kind == MarkdownBlockKind.Table);
        Require(tableBlock is not null &&
                tableBlock.ColumnAlignments is { Count: 3 } &&
                tableBlock.ColumnAlignments[0] == MarkdownTableColumnAlignment.Left &&
                tableBlock.ColumnAlignments[1] == MarkdownTableColumnAlignment.Center &&
                tableBlock.ColumnAlignments[2] == MarkdownTableColumnAlignment.Right,
            "Pipe table column alignments (Left, Center, Right) were not parsed accurately.");
        Require(tableBlock!.TableRows is { Count: 3 } &&
                tableBlock.TableRows[0].IsHeader &&
                tableBlock.TableRows[1].Cells[0].Runs.Any(static r => r.Bold && r.Text == "R-01") &&
                tableBlock.TableRows[1].Cells[1].Runs.Any(static r => r.Code && r.Text == "auth_service") &&
                tableBlock.TableRows[2].Cells[1].Runs.All(static r => r.LinkUrl is null),
            "Pipe table cell inline formatting or dead sandbox link stripping failed.");

        // 6B. Vector PDF tables, typography, /Symbol glyphs, multi-page header repeat, 2x rasterizer & round-trip Revise
        var matrixRowsSb = new StringBuilder();
        for (int r = 1; r <= 30; r++)
        {
            matrixRowsSb.AppendLine(CultureInfo.InvariantCulture,
                $"| **R-{r:D2}** | Impact ↓ × Prob → control `{r:D2}_guard` | P ≤ 0.{Math.Min(9, (r % 9) + 1)} ± 0.05 | Score ≥ {r * 2} ≠ 0 | €{r * 125}™ — MITIGATE_V1 |");
        }

        string pdfRichMarkdown = $$"""
            # CNIT480 Risk Analysis

            ## 1. Executive Overview — Typography & Symbols
            Key transitions: Plan → Build ↓ Verify ↑ Feedback ← Sync ↔ Live • En–dash — Em—dash “Smart Double” ‘Smart Single’ Ellipsis… Bounds: x ≤ 10, y ≥ 2, a ≠ b, 4 × 5 ± 1, lim → ∞, Budget €500™ Rocket 🚀 ready.

            Inline styles: **bold emphasis**, *italic nuance*, ***bold-italic alert***, and `zero_trust_policy` enforcement with [Reference](sandbox:/mnt/data/CNIT480_Risk_Analysis.pdf).

            ### 2. Response Strategies
            a. Accept residual exposure when cost ≥ benefit.
            b. Mitigate high-impact vectors before production cutover.
            c. Transfer catastrophic tail risk via cyber coverage.
            d. Avoid unverified third-party binaries.

            ## 3. Probability × Impact Matrix (Impact ↓ / Probability →)

            | Risk ID | Vector & Control | Probability | Threshold | Disposition |
            | :--- | :--- | :---: | :---: | ---: |
            {{matrixRowsSb}}
            """;

        await using var worker = new DocumentWorkerClient();
        var richPdfV1 = await worker.CreateArtifactAsync(
            ArtifactFormat.Pdf,
            "CNIT480 Risk Analysis",
            "CNIT480-Risk-Analysis.pdf",
            content: pdfRichMarkdown);

        var pdfPreviewV1 = richPdfV1.Preview.Pdf!;
        Require(pdfPreviewV1.PageCount >= 2, $"Expected multi-page (>= 2) PDF for 30-row risk matrix, got {pdfPreviewV1.PageCount}.");
        Require(richPdfV1.PagePreviewPngs is { Count: >= 2 }, "Expected 2x PNG previews for every generated PDF page.");

        // Verify 2x high-DPI Letter PNG dimensions (612*2 x 792*2 == 1224x1584) and non-blank pixel content
        byte[] page1Png = richPdfV1.PagePreviewPngs![0];
        Require(page1Png.AsSpan(0, 8).SequenceEqual(ValidPng1x1[..8]), "Page 1 PNG preview has invalid PNG signature.");
        int pngW = BinaryPrimitives.ReadInt32BigEndian(page1Png.AsSpan(16, 4));
        int pngH = BinaryPrimitives.ReadInt32BigEndian(page1Png.AsSpan(20, 4));
        Require(pngW == 1224 && pngH == 1584, $"Expected 2x high-DPI Letter PNG (1224x1584), got {pngW}x{pngH}.");

        foreach (var pg in pdfPreviewV1.Pages)
        {
            Require(pg.HasVectorPrimitives, $"PDF page {pg.PageNumber} must report HasVectorPrimitives == true.");
            Require(pg.VectorTextRuns is { Count: > 0 }, $"PDF page {pg.PageNumber} must populate VectorTextRuns.");
            Require(!pg.ExtractedText.Contains('?'),
                $"PDF page {pg.PageNumber} ExtractedText contained '?' glyph fallback: '{pg.ExtractedText}'.");
            Require(!pg.ExtractedText.Contains("##", StringComparison.Ordinal) &&
                    !pg.ExtractedText.Contains("**", StringComparison.Ordinal) &&
                    !pg.ExtractedText.Contains("| ---", StringComparison.Ordinal) &&
                    !pg.ExtractedText.Contains("|:---", StringComparison.Ordinal) &&
                    !pg.ExtractedText.Contains("sandbox:", StringComparison.OrdinalIgnoreCase),
                $"PDF page {pg.PageNumber} leaked raw Markdown or dead sandbox: syntax: '{pg.ExtractedText}'.");
        }

        // Verify title is not duplicated twice on Page 1
        int titleOccurrencesPage1 = CountOccurrences(pdfPreviewV1.Pages[0].ExtractedText, "CNIT480 Risk Analysis");
        Require(titleOccurrencesPage1 == 1,
            $"Expected deduplicated document title once on Page 1, found {titleOccurrencesPage1} occurrences.");

        // Verify vector rectangles (table header shading + cell borders) and font slots (/F2 bold, /F4 oblique, /F3 mono, /F5 symbol, /F6 bold-oblique)
        var allRects = pdfPreviewV1.Pages.SelectMany(static p => p.VectorRects ?? []).ToList();
        Require(allRects.Any(static r => !string.IsNullOrEmpty(r.FillHex)) &&
                allRects.Any(static r => !string.IsNullOrEmpty(r.StrokeHex)),
            "PDF VectorRects must include both filled header/zebra shading rectangles and stroked cell border rectangles.");

        var allRuns = pdfPreviewV1.Pages.SelectMany(static p => p.VectorTextRuns ?? []).ToList();
        Require(allRuns.Any(static r => r.IsBold && r.FontSlot is "/F2" or "/F6"), "Missing bold (/F2 or /F6) VectorTextRun.");
        Require(allRuns.Any(static r => r.IsItalic && r.FontSlot is "/F4" or "/F6"), "Missing italic/oblique (/F4 or /F6) VectorTextRun.");
        Require(allRuns.Any(static r => r.IsMonospace && r.FontSlot == "/F3"), "Missing monospace (/F3) VectorTextRun.");
        Require(allRuns.Any(static r => r.FontSlot == "/F5"), "Missing /Symbol (/F5) VectorTextRun for arrows and math operators.");

        // Verify multi-page table repeats column headers on Page 2
        Require(pdfPreviewV1.Pages[0].ExtractedText.Contains("Risk ID", StringComparison.Ordinal) &&
                pdfPreviewV1.Pages[1].ExtractedText.Contains("Risk ID", StringComparison.Ordinal) &&
                pdfPreviewV1.Pages[1].ExtractedText.Contains("Disposition", StringComparison.Ordinal),
            "Multi-page PDF table did not repeat table column headers on Page 2.");

        // Verify IndependentPdfReader decodes all WinAnsi + /Symbol glyphs with zero '?' and counts vector fills/strokes
        var indepPdfV1 = IndependentPdfReader.Inspect(richPdfV1.ArtifactBytes);
        Require(indepPdfV1.PageCount == pdfPreviewV1.PageCount, "IndependentPdfReader page count mismatch.");
        Require(indepPdfV1.Pages.Sum(static p => p.FilledRectCount) > 0 &&
                indepPdfV1.Pages.Sum(static p => p.StrokedPathCount) > 0,
            "IndependentPdfReader must observe positive FilledRectCount and StrokedPathCount on table pages.");

        string combinedIndepPdfText = string.Join("\n", indepPdfV1.Pages.Select(static p => p.ExtractedText));
        Require(!combinedIndepPdfText.Contains('?'),
            $"IndependentPdfReader ExtractedText contained '?' glyph fallback: '{combinedIndepPdfText}'.");
        foreach (string requiredGlyph in new[] { "→", "↓", "↑", "←", "↔", "•", "–", "—", "≤", "≥", "≠", "×", "±", "∞", "€", "™", "a.", "b.", "c.", "d." })
        {
            Require(combinedIndepPdfText.Contains(requiredGlyph, StringComparison.Ordinal),
                $"IndependentPdfReader ExtractedText missing required glyph/marker '{requiredGlyph}'.");
        }

        // Verify cell-border overflow in a right-aligned table column cleanly reports UnsupportedEdit, while in-bounds edit succeeds
        var overflowTableEdit = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            "CNIT480 Risk Analysis",
            "CNIT480-Risk-Analysis.pdf",
            richPdfV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                textEdits = new[] { new { pageNumber = 1, findText = "MITIGATE_V1", replaceText = "APPROVED_OVERFLOWING_RIGHT_ALIGNED_CELL_V2" } }
            }));
        Require(overflowTableEdit.UnsupportedEdit is { IsSupported: false, ErrorCode: "unsupported_artifact_edit" },
            "Cell-overflowing PDF table textEdit must report UnsupportedEditExplanation cleanly.");

        // Verify round-trip PDF Revise (textEdits + addAnnotations + appendMarkdown) preserves vector rectangles & operators
        var richPdfV2 = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            "CNIT480 Risk Analysis",
            "CNIT480-Risk-Analysis.pdf",
            richPdfV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                textEdits = new[] { new { pageNumber = 1, findText = "MITIGATE_V1", replaceText = "MITIGATE_V2" } },
                addAnnotations = new[] { new { pageNumber = 1, contents = "Risk matrix reviewed", author = "Lead QA", x = 72, y = 700, width = 200, height = 28 } },
                appendMarkdown = "## 4. Appendix Sign-Off\n\n| Gate | Target |\n| :--- | ---: |\n| Latency | ≤ 50 ms |\n"
            }));
        Require(richPdfV2.UnsupportedEdit is null, $"Rich PDF round-trip Revise failed: {richPdfV2.UnsupportedEdit?.Summary}");
        var pdfPreviewV2 = richPdfV2.Preview.Pdf!;
        Require(pdfPreviewV2.Pages[0].HasVectorPrimitives && (pdfPreviewV2.Pages[0].VectorRects?.Count ?? 0) > 0,
            "PDF Revise lost Page 1 table VectorRects or HasVectorPrimitives.");
        var indepPdfV2 = IndependentPdfReader.Inspect(richPdfV2.ArtifactBytes);
        Require(indepPdfV2.Pages[0].FilledRectCount > 0 &&
                indepPdfV2.Pages[0].ExtractedText.Contains("MITIGATE_V2", StringComparison.Ordinal) &&
                indepPdfV2.Pages[^1].ExtractedText.Contains("Appendix Sign-Off", StringComparison.Ordinal) &&
                !indepPdfV2.Pages[^1].ExtractedText.Contains('?'),
            "IndependentPdfReader failed to verify revised table PDF + appended Markdown table.");

        // 6C. Office (DOCX, PPTX, XLSX) Markdown AST creation & revision checks
        // DOCX
        var richDocxV1 = await worker.CreateArtifactAsync(
            ArtifactFormat.Docx,
            "CNIT480 Risk Analysis",
            "CNIT480-Risk-Analysis.docx",
            content: astMarkdown);
        var indepDocxV1 = IndependentDocxReader.Inspect(richDocxV1.ArtifactBytes);
        Require(indepDocxV1.Paragraphs.Any(static p => p.StyleId == "Heading2" && p.PlainText == "Executive Summary") &&
                indepDocxV1.Paragraphs.Any(static p => p.StyleId == "Heading3" && p.PlainText == "Technical Scope") &&
                indepDocxV1.Paragraphs.Any(static p => p.StyleId == "Heading4" && p.PlainText == "Level Five Clamped Heading"),
            "DOCX Markdown AST did not emit Heading2..Heading4 styles or clamp H5 -> Heading4.");
        Require(indepDocxV1.Paragraphs.Any(static p => p.HasBold && p.HasItalic),
            "DOCX Markdown AST did not emit bold/italic runs.");
        Require(indepDocxV1.Tables.Count == 1 && indepDocxV1.Tables[0].Count == 3 &&
                indepDocxV1.Tables[0][0][0] == "Risk ID" && indepDocxV1.Tables[0][1][0] == "R-01",
            "DOCX Markdown AST did not emit structured w:tbl with stripped inline cell markers.");
        string allDocxText = string.Join("\n", indepDocxV1.Paragraphs.Select(static p => p.PlainText));
        Require(!allDocxText.Contains("##", StringComparison.Ordinal) &&
                !allDocxText.Contains("**", StringComparison.Ordinal) &&
                !allDocxText.Contains("sandbox:", StringComparison.OrdinalIgnoreCase),
            "DOCX plain text leaked raw Markdown markers or dead sandbox: link.");
        using (var docxZip = new ZipArchive(new MemoryStream(richDocxV1.ArtifactBytes), ZipArchiveMode.Read))
        {
            XNamespace wNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            using var docXmlStream = docxZip.GetEntry("word/document.xml")!.Open();
            var wDoc = XDocument.Load(docXmlStream);
            Require(wDoc.Descendants(wNs + "tblBorders").Any() && wDoc.Descendants(wNs + "shd").Any(),
                "DOCX w:tbl must include table borders (w:tblBorders) and header shading (w:shd).");
            Require(wDoc.Descendants(wNs + "ind").Any(e => e.Attribute(wNs + "hanging") is not null || e.Attribute(wNs + "left") is not null),
                "DOCX list paragraphs must include hanging/left indentation (w:ind).");
        }

        var richDocxV2 = await worker.ReviseArtifactAsync(
            ArtifactFormat.Docx,
            "CNIT480 Risk Analysis",
            "CNIT480-Risk-Analysis.docx",
            richDocxV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                appendMarkdown = "## Remediation Schedule\n\n| Phase | Owner |\n| :--- | :--- |\n| **Phase 1** | `SecOps` |\n"
            }));
        var indepDocxV2 = IndependentDocxReader.Inspect(richDocxV2.ArtifactBytes);
        Require(indepDocxV2.Tables.Count == 2 && indepDocxV2.Tables[1][1][0] == "Phase 1",
            "DOCX Revise appendMarkdown did not append structured second w:tbl.");

        // PPTX
        const string pptxMarkdown = """
            # CNIT480 Executive Deck

            - **Critical focus**: Eliminate single points of failure
            - *Timeline*: Q4 rollout with `mfa_enforcer`
            - [Download Brief](sandbox:/mnt/data/deck.pdf)

            ---

            ## Risk Matrix Overview

            | Risk ID | Impact ↓ | Action |
            | :--- | :---: | :--- |
            | **R-01** | High ≥ 16 | Mitigate |
            | **R-02** | Low ≤ 4 | Accept |

            ---

            ## Sign-Off Milestones

            1. Baseline freeze
            2. Production cutover
            """;

        var richPptxV1 = await worker.CreateArtifactAsync(
            ArtifactFormat.Pptx,
            "CNIT480 Executive Deck",
            "CNIT480-Deck.pptx",
            content: pptxMarkdown);
        var indepPptxV1 = IndependentPptxReader.Inspect(richPptxV1.ArtifactBytes);
        Require(indepPptxV1.Slides.Count == 3, $"Expected 3 Markdown slides separated by '---', got {indepPptxV1.Slides.Count}.");
        using (var pptxZip = new ZipArchive(new MemoryStream(richPptxV1.ArtifactBytes), ZipArchiveMode.Read))
        {
            XNamespace aNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
            using var s1Stream = pptxZip.GetEntry("ppt/slides/slide1.xml")!.Open();
            var s1Doc = XDocument.Load(s1Stream);
            Require(s1Doc.Descendants(aNs + "rPr").Any(static r => r.Attribute("b")?.Value == "1") &&
                    s1Doc.Descendants(aNs + "rPr").Any(static r => r.Attribute("i")?.Value == "1"),
                "PPTX Slide 1 did not emit bold/italic DrawingML a:rPr runs.");
            string s1Text = string.Concat(s1Doc.Descendants(aNs + "t").Select(static t => t.Value));
            Require(!s1Text.Contains("**", StringComparison.Ordinal) &&
                    !s1Text.Contains('#') &&
                    !s1Text.Contains("sandbox:", StringComparison.OrdinalIgnoreCase),
                $"PPTX Slide 1 leaked raw Markdown or dead sandbox link: '{s1Text}'.");

            using var s2Stream = pptxZip.GetEntry("ppt/slides/slide2.xml")!.Open();
            var s2Doc = XDocument.Load(s2Stream);
            Require(s2Doc.Descendants(aNs + "tbl").Any() && s2Doc.Descendants(aNs + "tc").Count() >= 6,
                "PPTX Slide 2 did not emit native DrawingML a:tbl / a:tc table.");
        }

        var richPptxV2 = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pptx,
            "CNIT480 Executive Deck",
            "CNIT480-Deck.pptx",
            richPptxV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                slideEdits = new[]
                {
                    new { slideNumber = 3, title = "Updated Sign-Off Milestones", body = "- **Verified** GA readiness\n- Zero open P0 risks" }
                }
            }));
        Require(IndependentPptxReader.VerifyUntouchedSlidesIdentical(richPptxV1.ArtifactBytes, richPptxV2.ArtifactBytes, [3]),
            "PPTX Revise mutated untouched Slides 1 or 2.");

        // XLSX
        const string xlsxMarkdown = """
            ## Risk Register

            | Code | Asset | Cost | Qty | Total |
            | :--- | :--- | ---: | ---: | ---: |
            | 0042 | **Auth Gateway** | $1,250.50 | 4 | =C2*D2 |
            | 0099 | `Billing DB` | $749.50 | 2 | =C3*D3 |
            | Summary | Total Exposure | =SUM(C2:C3) | =SUM(D2:D3) | =SUM(E2:E3) |

            ## Mitigation Budget

            | Quarter | Allocation |
            | :--- | ---: |
            | **Q1** | 15000 |
            | **Q2** | 25000 |
            """;

        var richXlsxV1 = await worker.CreateArtifactAsync(
            ArtifactFormat.Xlsx,
            "CNIT480 Workbook",
            "CNIT480-Workbook.xlsx",
            content: xlsxMarkdown);
        var indepXlsxV1 = IndependentXlsxReader.Inspect(richXlsxV1.ArtifactBytes);
        Require(indepXlsxV1.Sheets.Count == 2 &&
                indepXlsxV1.Sheets[0].Name == "Risk Register" &&
                indepXlsxV1.Sheets[1].Name == "Mitigation Budget",
            "XLSX Markdown AST did not map H2 sections to named worksheets.");
        Require(indepXlsxV1.FormulaCount >= 5 && indepXlsxV1.AllFormulasMatchCache,
            "XLSX Markdown pipe table formulas did not evaluate or match cached values.");
        var regCells = indepXlsxV1.Sheets[0].Cells.ToDictionary(static c => c.CellRef, StringComparer.OrdinalIgnoreCase);
        Require(regCells["A2"].CachedValue == "0042" && regCells["A2"].DataType != "number",
            "Leading-zero identifier '0042' must remain a string cell.");
        Require(regCells["B2"].CachedValue == "Auth Gateway" && !regCells["B2"].CachedValue!.Contains("**", StringComparison.Ordinal),
            "XLSX cell text must strip inline **bold** markers.");
        Require(double.TryParse(regCells["C2"].CachedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double c2Val) &&
                Math.Abs(c2Val - 1250.5) < 0.01,
            $"Currency '$1,250.50' was not parsed into numeric 1250.5 (got '{regCells["C2"].CachedValue}').");
        Require(double.TryParse(regCells["E4"].CachedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double e4Val) &&
                Math.Abs(e4Val - 6501.0) < 0.01,
            $"Formula =SUM(E2:E3) expected 6501.0, got '{regCells["E4"].CachedValue}'.");

        // ==================== 6D. Gate 2 Challenger Regression Checks (Defects 1–5) ====================

        // Defect 1 Regression: [Label](sandbox:...) after plain run & inside pipe-table cell must NEVER concatenate fileNameHint
        const string defect1Markdown = """
            See docs and [Download Report](sandbox:/mnt/data/out.pdf)

            | Ref | Spec Cell |
            | :--- | :--- |
            | R1 | `token_a|token_b` & [Spec](sandbox:/mnt/data/spec.pdf) |
            """;

        var d1Blocks = MarkdownDocumentLayout.Parse(defect1Markdown);
        string d1ParaPlain = MarkdownDocumentLayout.GetPlainText(d1Blocks.First(static b => b.Kind == MarkdownBlockKind.Paragraph).Runs);
        Require(d1ParaPlain == "See docs and Download Report",
            $"Defect 1 AST regression: expected 'See docs and Download Report', got '{d1ParaPlain}'.");
        var d1Table = d1Blocks.First(static b => b.Kind == MarkdownBlockKind.Table);
        string d1CellPlain = MarkdownDocumentLayout.GetPlainText(d1Table.TableRows![1].Cells[1].Runs);
        Require(d1CellPlain == "token_a|token_b & Spec",
            $"Defect 1 table AST regression: expected 'token_a|token_b & Spec', got '{d1CellPlain}'.");

        var d1Pdf = await worker.CreateArtifactAsync(ArtifactFormat.Pdf, "Defect1 PDF", "d1.pdf", content: defect1Markdown);
        string d1PdfText = d1Pdf.Preview.Pdf!.Pages[0].ExtractedText;
        Require(d1PdfText.Contains("See docs and Download Report", StringComparison.Ordinal) &&
                d1PdfText.Contains("token_a|token_b & Spec", StringComparison.Ordinal) &&
                !d1PdfText.Contains("Reportout.pdf", StringComparison.Ordinal) &&
                !d1PdfText.Contains("Specspec.pdf", StringComparison.Ordinal),
            $"Defect 1 PDF regression: '{d1PdfText}'.");

        var d1Docx = await worker.CreateArtifactAsync(ArtifactFormat.Docx, "Defect1 DOCX", "d1.docx", content: defect1Markdown);
        var d1DocxRep = IndependentDocxReader.Inspect(d1Docx.ArtifactBytes);
        Require(d1DocxRep.Paragraphs.Any(static p => p.PlainText == "See docs and Download Report") &&
                d1DocxRep.Tables[0][1][1] == "token_a|token_b & Spec",
            "Defect 1 DOCX regression: concatenated sandbox fileNameHint onto label.");

        var d1Pptx = await worker.CreateArtifactAsync(ArtifactFormat.Pptx, "Defect1 PPTX", "d1.pptx", content: defect1Markdown);
        var d1PptxRep = IndependentPptxReader.Inspect(d1Pptx.ArtifactBytes);
        string d1PptxAll = string.Join("\n", d1PptxRep.Slides[0].Shapes.Select(static s => s.Text));
        Require(d1PptxAll.Contains("See docs and Download Report", StringComparison.Ordinal) &&
                d1PptxAll.Contains("token_a|token_b & Spec", StringComparison.Ordinal) &&
                !d1PptxAll.Contains("Reportout.pdf", StringComparison.Ordinal) &&
                !d1PptxAll.Contains("Specspec.pdf", StringComparison.Ordinal),
            $"Defect 1 PPTX regression: '{d1PptxAll}'.");

        var d1Xlsx = await worker.CreateArtifactAsync(
            ArtifactFormat.Xlsx,
            "Defect1 XLSX",
            "d1.xlsx",
            content: "## Links\n\n| Ref | Spec Cell |\n| :--- | :--- |\n| R1 | `token_a|token_b` & [Spec](sandbox:/mnt/data/spec.pdf) |\n");
        var d1XlsxCells = IndependentXlsxReader.Inspect(d1Xlsx.ArtifactBytes).Sheets[0].Cells.ToDictionary(static c => c.CellRef, StringComparer.OrdinalIgnoreCase);
        Require(d1XlsxCells["B2"].CachedValue == "token_a|token_b & Spec",
            $"Defect 1 XLSX regression: expected 'token_a|token_b & Spec', got '{d1XlsxCells["B2"].CachedValue}'.");

        // Defect 2 Regression: PDF editText must preserve /F5 (/Symbol) glyphs (→, Δ, Σ, ≤, ≠) & shift/non-overlap inline sub-runs
        const string defect2Markdown = """
            ## Deployment Telemetry

            Status: Draft → Production

            Latency (Δ ≤ 5ms, Σ ≠ 0)

            Tag: D1 — Brand® Verified
            """;

        var d2PdfV1 = await worker.CreateArtifactAsync(ArtifactFormat.Pdf, "Defect2 PDF", "d2.pdf", content: defect2Markdown);
        var d2PdfV2 = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            "Defect2 PDF",
            "d2.pdf",
            d2PdfV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                textEdits = new[]
                {
                    new { pageNumber = 1, findText = "®", replaceText = "(R)" },
                    new { pageNumber = 1, findText = "D1", replaceText = "A1" },
                    new { pageNumber = 1, findText = "Draft", replaceText = "Reviewed & Approved" }
                }
            }));
        Require(d2PdfV2.UnsupportedEdit is null,
            $"Defect 2 PDF editText unexpectedly returned UnsupportedEdit: {d2PdfV2.UnsupportedEdit?.Summary}");

        var d2Indep = IndependentPdfReader.Inspect(d2PdfV2.ArtifactBytes);
        string d2IndepText = d2Indep.Pages[0].ExtractedText;
        Require(d2IndepText.Contains("Status: Reviewed & Approved → Production", StringComparison.Ordinal),
            $"Defect 2 PDF regression: expected 'Status: Reviewed & Approved → Production', got '{d2IndepText}'.");
        Require(d2IndepText.Contains("Latency (Δ ≤ 5ms, Σ ≠ 0)", StringComparison.Ordinal) &&
                !d2IndepText.Contains("(Ρ)", StringComparison.Ordinal) &&
                !d2IndepText.Contains("Latency (Α", StringComparison.Ordinal),
            $"Defect 2 PDF regression: /F5 /Symbol glyphs (→ or Δ) were corrupted during WinAnsi editText: '{d2IndepText}'.");
        Require(d2IndepText.Contains("Brand(R) Verified", StringComparison.Ordinal) &&
                d2IndepText.Contains("Tag: A1", StringComparison.Ordinal),
            $"Defect 2 PDF regression: target WinAnsi replacements missing in '{d2IndepText}'.");

        // Also test single-char 'D' -> 'A' replacement so byte 0x44 ('D' in WinAnsi vs 'Δ' in /F5 Symbol) never corrupts 'Δ'
        var d2SingleCharRev = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pdf,
            "Defect2 PDF",
            "d2.pdf",
            d2PdfV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                textEdits = new[] { new { pageNumber = 1, findText = "D", replaceText = "A" } }
            }));
        Require(d2SingleCharRev.UnsupportedEdit is null,
            $"Defect 2 single-char D->A editText failed: {d2SingleCharRev.UnsupportedEdit?.Summary}");
        string d2SingleCharText = IndependentPdfReader.Inspect(d2SingleCharRev.ArtifactBytes).Pages[0].ExtractedText;
        Require(d2SingleCharText.Contains("Δ ≤ 5ms", StringComparison.Ordinal) &&
                !d2SingleCharText.Contains("Α ≤ 5ms", StringComparison.Ordinal),
            $"Defect 2 PDF regression: single-char 'D'->'A' editText corrupted /Symbol 'Δ' into 'Α': '{d2SingleCharText}'.");

        var d2VectorRuns = d2PdfV2.Preview.Pdf!.Pages[0].VectorTextRuns ?? [];
        var statusStartRun = d2VectorRuns.FirstOrDefault(static r => r.Text.Contains("Reviewed & Approved", StringComparison.Ordinal));
        Require(statusStartRun is not null, "Defect 2 PDF regression: missing 'Reviewed & Approved' VectorTextRun.");
        var statusLineRuns = d2VectorRuns
            .Where(r => Math.Abs(r.YTop - statusStartRun!.YTop) < 2.0)
            .OrderBy(static r => r.X)
            .ToList();
        Require(statusLineRuns.Count >= 2, $"Expected multi-run line for 'Status: Reviewed & Approved → Production', got {statusLineRuns.Count} run(s).");
        for (int i = 0; i + 1 < statusLineRuns.Count; i++)
        {
            Require(statusLineRuns[i].X + statusLineRuns[i].WidthPt <= statusLineRuns[i + 1].X + 1.0,
                $"Defect 2 PDF regression: overlapping horizontal sub-runs on edited line: run[{i}] ('{statusLineRuns[i].Text}' X={statusLineRuns[i].X:0.##} W={statusLineRuns[i].WidthPt:0.##}) overlaps run[{i + 1}] ('{statusLineRuns[i + 1].Text}' X={statusLineRuns[i + 1].X:0.##}).");
        }

        // Defect 3 Regression: XLSX leading-zero IDs ("0042", "0008") preserve DataType == "string" across Ingest & Revise
        var previewA2 = richXlsxV1.Preview.Xlsx!.Sheets[0].Cells.First(static c => c.CellRef == "A2");
        Require(previewA2.DataType == "string" && previewA2.DisplayValue == "0042",
            $"Defect 3 XLSX Ingest regression: expected A2 DataType='string' DisplayValue='0042', got DataType='{previewA2.DataType}' DisplayValue='{previewA2.DisplayValue}'.");

        var d3XlsxRev = await worker.ReviseArtifactAsync(
            ArtifactFormat.Xlsx,
            "CNIT480 Workbook",
            "CNIT480-Workbook.xlsx",
            richXlsxV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                cellUpdates = new[]
                {
                    new { sheetName = "Risk Register", cellRef = "A3", value = "0008" }
                }
            }));
        var previewA3 = d3XlsxRev.Preview.Xlsx!.Sheets[0].Cells.First(static c => c.CellRef == "A3");
        Require(previewA3.DataType == "string" && previewA3.DisplayValue == "0008",
            $"Defect 3 XLSX Revise preview regression: expected A3 DataType='string' DisplayValue='0008', got DataType='{previewA3.DataType}' DisplayValue='{previewA3.DisplayValue}'.");
        var d3IndepA3 = IndependentXlsxReader.Inspect(d3XlsxRev.ArtifactBytes).Sheets[0].Cells.First(static c => c.CellRef == "A3");
        Require(d3IndepA3.CachedValue == "0008" && d3IndepA3.DataType != "number" && d3IndepA3.DataType != "n",
            $"Defect 3 XLSX Revise independent regression: expected '0008' string cell, got DataType='{d3IndepA3.DataType}' CachedValue='{d3IndepA3.CachedValue}'.");

        // Defect 4 Regression: XLSX >31-char / special-char sheet names with charts + duplicate Markdown ## Section headings in Revise
        var d4Spec = JsonSerializer.SerializeToElement(new
        {
            sheets = new[]
            {
                new
                {
                    name = "Q4: Regional Forecast & Compliance Matrix 2026",
                    cells = new object[]
                    {
                        new { cellRef = "A1", value = "Region", isHeader = true },
                        new { cellRef = "B1", value = "Revenue", isHeader = true },
                        new { cellRef = "A2", value = "North" },
                        new { cellRef = "B2", value = 120 },
                        new { cellRef = "A3", value = "South" },
                        new { cellRef = "B3", value = 180 },
                        new { cellRef = "A4", value = "West" },
                        new { cellRef = "B4", value = 210 }
                    },
                    charts = new[]
                    {
                        new
                        {
                            title = "Regional Revenue",
                            chartKind = "bar",
                            series = new[] { new { name = "Revenue" } }
                        }
                    }
                }
            }
        });
        var d4XlsxV1 = await worker.CreateArtifactAsync(ArtifactFormat.Xlsx, "Defect4 Forecast", "d4.xlsx", spec: d4Spec);
        var d4IndepV1 = IndependentXlsxReader.Inspect(d4XlsxV1.ArtifactBytes);
        Require(d4IndepV1.ChartCount == 1 && d4IndepV1.AllChartsIntact,
            "Defect 4a XLSX regression: >31-char / special-char sheet name broke DrawingML chart sheet/range formula.");

        const string d4DupMarkdown = """
            ## NewDupSection

            | Label | Val |
            | :--- | ---: |
            | FirstTable | 11 |

            ## NewDupSection

            | Label | Val |
            | :--- | ---: |
            | SecondTable | 22 |
            """;
        var d4XlsxV2 = await worker.ReviseArtifactAsync(
            ArtifactFormat.Xlsx,
            "Defect4 Forecast",
            "d4.xlsx",
            d4XlsxV1.ArtifactBytes,
            content: d4DupMarkdown);
        var d4IndepV2 = IndependentXlsxReader.Inspect(d4XlsxV2.ArtifactBytes);
        var dupSheet1 = d4IndepV2.Sheets.FirstOrDefault(static s => s.Name == "NewDupSection");
        var dupSheet2 = d4IndepV2.Sheets.FirstOrDefault(static s => s.Name == "NewDupSection (2)");
        Require(dupSheet1 is not null && dupSheet2 is not null &&
                dupSheet1.Cells.Any(static c => c.CachedValue == "FirstTable") &&
                dupSheet2.Cells.Any(static c => c.CachedValue == "SecondTable"),
            $"Defect 4b XLSX regression: duplicate ## NewDupSection headings were not deduplicated into 'NewDupSection' and 'NewDupSection (2)' (found sheets: {string.Join(", ", d4IndepV2.Sheets.Select(static s => s.Name))}).");

        // Defect 5 Regression: PPTX slide-edit preserving DrawingML a:tbl tables (both omitting newBodyText and round-tripping IngestPptx BodyText)
        const string d5PptxMarkdown = """
            # Executive Cover

            - Opening overview

            ---

            ## Matrix Slide

            Intro line before table.

            | ColA | ColB |
            | :--- | ---: |
            | Alpha | 100 |
            | Beta | 200 |
            """;
        var d5PptxV1 = await worker.CreateArtifactAsync(ArtifactFormat.Pptx, "Defect5 Deck", "d5.pptx", content: d5PptxMarkdown);
        string ingestedSlide2Body = d5PptxV1.Preview.Pptx!.Slides[1].BodyText;
        Require(ingestedSlide2Body.Contains("---", StringComparison.Ordinal) &&
                ingestedSlide2Body.Contains("ColA", StringComparison.Ordinal) &&
                ingestedSlide2Body.Contains("Alpha", StringComparison.Ordinal),
            $"Defect 5 PPTX Ingest regression: Slide 2 BodyText missing valid Markdown pipe-table '| --- |' delimiter: '{ingestedSlide2Body}'.");

        // 5a: Revise Slide 2 Title/Notes omitting newBodyText
        var d5PptxOmitBody = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pptx,
            "Defect5 Deck",
            "d5.pptx",
            d5PptxV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                slideEdits = new[]
                {
                    new { slideNumber = 2, newTitle = "Matrix Slide (Title Updated)", newNotes = "Updated speaker notes" }
                }
            }));
        using (var zip5a = new ZipArchive(new MemoryStream(d5PptxOmitBody.ArtifactBytes), ZipArchiveMode.Read))
        {
            XNamespace aNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
            using var s2 = zip5a.GetEntry("ppt/slides/slide2.xml")!.Open();
            var doc5a = XDocument.Load(s2);
            Require(doc5a.Descendants(aNs + "tbl").Any(),
                "Defect 5a PPTX regression: revising Slide 2 Title/Notes (omitting newBodyText) deleted DrawingML a:tbl.");
        }

        // 5b: Revise Slide 2 Title/Notes round-tripping IngestPptx BodyText (exact Preview Edit drawer payload)
        var d5BodyLines = ingestedSlide2Body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var d5PptxRoundTrip = await worker.ReviseArtifactAsync(
            ArtifactFormat.Pptx,
            "Defect5 Deck",
            "d5.pptx",
            d5PptxV1.ArtifactBytes,
            operations: JsonSerializer.SerializeToElement(new
            {
                slideEdits = new[]
                {
                    new
                    {
                        slideNumber = 2,
                        newTitle = "Matrix Slide (Preview Round-Trip)",
                        newBullets = d5BodyLines,
                        newBodyText = ingestedSlide2Body,
                        newNotes = "Saved from Preview drawer"
                    }
                }
            }));
        var d5RepRt = IndependentPptxReader.Inspect(d5PptxRoundTrip.ArtifactBytes);
        Require(d5RepRt.Slides[1].Shapes.Any(static s => s.Text.Contains("Alpha\t100", StringComparison.Ordinal)),
            "Defect 5b PPTX regression: IndependentPptxReader no longer sees structured table rows on Slide 2 after Preview BodyText round-trip.");
        using (var zip5b = new ZipArchive(new MemoryStream(d5PptxRoundTrip.ArtifactBytes), ZipArchiveMode.Read))
        {
            XNamespace aNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
            using var s2 = zip5b.GetEntry("ppt/slides/slide2.xml")!.Open();
            var doc5b = XDocument.Load(s2);
            Require(doc5b.Descendants(aNs + "tbl").Any(),
                "Defect 5b PPTX regression: round-tripping IngestPptx BodyText deleted DrawingML a:tbl on Slide 2.");
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        if (string.IsNullOrEmpty(haystack) || string.IsNullOrEmpty(needle))
            return 0;
        int count = 0, idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    private sealed class DelegateHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public DelegateHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) =>
            _handler = (req, _) => handler(req);

        public DelegateHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) =>
            _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            _handler(request, cancellationToken);
    }

    private static HttpResponseMessage BuildOpenAiFunctionCallSse(int turn, string toolName, object argsObj)
    {
        string argsJson = JsonSerializer.Serialize(argsObj);
        string callId = $"call_core_{turn}";
        string itemId = $"fc_core_{turn}";
        var sb = new StringBuilder();
        sb.AppendLine($"event: response.output_item.added\ndata: {JsonSerializer.Serialize(new { type = "response.output_item.added", output_index = 0, item = new { id = itemId, type = "function_call", call_id = callId, name = toolName, arguments = "" } })}\n");
        sb.AppendLine($"event: response.function_call_arguments.delta\ndata: {JsonSerializer.Serialize(new { type = "response.function_call_arguments.delta", item_id = itemId, output_index = 0, delta = argsJson })}\n");
        sb.AppendLine($"event: response.function_call_arguments.done\ndata: {JsonSerializer.Serialize(new { type = "response.function_call_arguments.done", item_id = itemId, output_index = 0, arguments = argsJson })}\n");
        sb.AppendLine($"event: response.completed\ndata: {JsonSerializer.Serialize(new { type = "response.completed", response = new { id = $"resp_{turn}", status = "completed", output = new object[] { new { type = "function_call", id = itemId, call_id = callId, name = toolName, arguments = argsJson } }, usage = new { input_tokens = 50, output_tokens = 20, total_tokens = 70 } } })}\n");
        sb.AppendLine("data: [DONE]\n");
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sb.ToString(), Utf8NoBom, "text/event-stream")
        };
    }

    private static HttpResponseMessage BuildSimpleTextSseResponse(string provider, string replyText)
    {
        string sse = provider switch
        {
            "openai" => string.Concat(
                $"event: response.output_text.delta\ndata: {JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = replyText })}\n\n",
                $"event: response.completed\ndata: {JsonSerializer.Serialize(new { type = "response.completed", response = new { id = "resp_txt", status = "completed", output = new object[] { new { type = "message", role = "assistant", content = new object[] { new { type = "output_text", text = replyText } } } }, usage = new { input_tokens = 30, output_tokens = 12, total_tokens = 42 } } })}\n\n",
                "data: [DONE]\n\n"),
            "anthropic" => string.Concat(
                $"event: message_start\ndata: {JsonSerializer.Serialize(new { type = "message_start", message = new { id = "msg_1", type = "message", role = "assistant", content = Array.Empty<object>(), model = "claude-sonnet-4-20250514", usage = new { input_tokens = 30, output_tokens = 0 } } })}\n\n",
                $"event: content_block_start\ndata: {JsonSerializer.Serialize(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } })}\n\n",
                $"event: content_block_delta\ndata: {JsonSerializer.Serialize(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = replyText } })}\n\n",
                "event: content_block_stop\ndata: {\"type\":\"content_block_stop\",\"index\":0}\n\n",
                $"event: message_delta\ndata: {JsonSerializer.Serialize(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 12 } })}\n\n",
                "event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n"),
            "gemini" => $"data: {JsonSerializer.Serialize(new { candidates = new object[] { new { content = new { role = "model", parts = new object[] { new { text = replyText } } }, finishReason = "STOP" } }, usageMetadata = new { promptTokenCount = 30, candidatesTokenCount = 12, totalTokenCount = 42 } })}\n\ndata: [DONE]\n\n",
            _ => string.Concat(
                $"data: {JsonSerializer.Serialize(new { id = "cmpl_1", @object = "chat.completion.chunk", choices = new object[] { new { index = 0, delta = new { role = "assistant", content = replyText }, finish_reason = (string?)null } } })}\n\n",
                $"data: {JsonSerializer.Serialize(new { id = "cmpl_1", @object = "chat.completion.chunk", choices = new object[] { new { index = 0, delta = new { }, finish_reason = "stop" } }, usage = new { prompt_tokens = 30, completion_tokens = 12, total_tokens = 42 } })}\n\n",
                "data: [DONE]\n\n")
        };

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Utf8NoBom, "text/event-stream")
        };
    }

    private static string ExtractArtifactIdFromJsonText(string rawBody)
    {
        string normalized = rawBody
            .Replace("\\u0022", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("\\\"", "\"", StringComparison.Ordinal);
        var match = Regex.Match(normalized, @"""artifactId""\s*:\s*""(?<id>[^""]+)""", RegexOptions.IgnoreCase);
        if (match.Success)
            return match.Groups["id"].Value;

        var fallback = Regex.Match(normalized, @"\bart_[0-9a-f]{16,32}\b", RegexOptions.IgnoreCase);
        return fallback.Success ? fallback.Value : "art_missing";
    }

    private static byte[] BuildPdfWithTjArrayAndHexRuns()
    {
        var sb = new StringBuilder();
        sb.Append("%PDF-1.7\n");
        int o1 = sb.Length;
        sb.Append("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        int o2 = sb.Length;
        sb.Append("2 0 obj\n<< /Type /Pages /Kids [4 0 R] /Count 1 >>\nendobj\n");
        int o3 = sb.Length;
        sb.Append("3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n");
        int o4 = sb.Length;
        sb.Append("4 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents 5 0 R >>\nendobj\n");
        int o5 = sb.Length;
        const string stream = "BT /F1 12 Tf 1 0 0 1 72 720 Tm [(Pen) -15 (ding) 0 ( Status)] TJ ET\nBT /F1 12 Tf 1 0 0 1 72 690 Tm <486578546F6B656E> Tj ET\n";
        sb.Append(CultureInfo.InvariantCulture, $"5 0 obj\n<< /Length {stream.Length} >>\nstream\n{stream}endstream\nendobj\n");
        int xref = sb.Length;
        sb.Append("xref\n0 6\n0000000000 65535 f \n");
        foreach (int off in new[] { o1, o2, o3, o4, o5 })
        {
            sb.Append(CultureInfo.InvariantCulture, $"{off:D10} 00000 n \n");
        }
        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static byte[] BuildMinimalEncryptedPdfBytes()
    {
        var sb = new StringBuilder();
        sb.Append("%PDF-1.7\n");
        int o1 = sb.Length;
        sb.Append("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        int o2 = sb.Length;
        sb.Append("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        int o3 = sb.Length;
        sb.Append("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R >>\nendobj\n");
        int o4 = sb.Length;
        const string stream = "BT /F1 12 Tf 72 700 Td (A) Tj ET\n";
        sb.Append(CultureInfo.InvariantCulture, $"4 0 obj\n<< /Length {stream.Length} >>\nstream\n{stream}endstream\nendobj\n");
        int o5 = sb.Length;
        sb.Append("5 0 obj\n<< /Filter /Standard /V 2 /R 3 /Length 128 >>\nendobj\n");
        int xref = sb.Length;
        sb.Append("xref\n0 6\n0000000000 65535 f \n");
        foreach (int off in new[] { o1, o2, o3, o4, o5 })
        {
            sb.Append(CultureInfo.InvariantCulture, $"{off:D10} 00000 n \n");
        }
        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size 6 /Root 1 0 R /Encrypt 5 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static void CreateDirectoryJunction(string junctionPath, string targetDir)
    {
        var psi = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(Path.GetFullPath(junctionPath));
        psi.ArgumentList.Add(Path.GetFullPath(targetDir));
        using var proc = Process.Start(psi)!;
        proc.WaitForExit(5_000);
        Require(proc.ExitCode == 0 && Directory.Exists(junctionPath), $"Failed to create NTFS junction '{junctionPath}' -> '{targetDir}'.");
    }

    private static async Task AssertPidExitedAsync(int pid, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (!IsPidAlive(pid))
                return;
            await Task.Delay(40);
        }

        Require(!IsPidAlive(pid), $"Expected worker PID {pid} to exit within {timeout.TotalMilliseconds:F0} ms.");
    }

    private static bool IsPidAlive(int pid)
    {
        if (pid <= 0)
            return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeFileSha256(string path) =>
        Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Kittex.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not find Kittex.slnx.");
    }

    private static void SafeDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
            return;

        for (int attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                SqliteConnection.ClearAllPools();
                foreach (var sub in new DirectoryInfo(path).EnumerateDirectories("*", SearchOption.AllDirectories))
                {
                    if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        try { sub.Delete(recursive: false); } catch { }
                    }
                }
                Directory.Delete(path, recursive: true);
                return;
            }
            catch when (attempt < 5)
            {
                Thread.Sleep(80);
            }
            catch
            {
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"[M6ArtifactChecks] {message}");
    }
}
