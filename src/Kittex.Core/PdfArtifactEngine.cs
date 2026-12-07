using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed record PdfPositionedRun(
    double X,
    double Y,
    string FontKey,
    double FontSize,
    string Text,
    byte R = 31,
    byte G = 35,
    byte B = 40);

public sealed record PdfLineStroke(
    double X1,
    double Y1,
    double X2,
    double Y2,
    double Width,
    byte R,
    byte G,
    byte B);

public static class PdfArtifactEngine
{
    public const double DefaultPageWidthPt = 612.0;
    public const double DefaultPageHeightPt = 792.0;

    private static readonly Encoding Latin1 = Encoding.Latin1;

    public static IngestedDocumentResult Ingest(
        string fileName,
        string mediaType,
        ReadOnlySpan<byte> bytes,
        bool renderPagePreviews = false)
    {
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string safeFile = string.IsNullOrWhiteSpace(fileName) ? "document.pdf" : Path.GetFileName(fileName.Trim());
        var parsed = ParsePdfInternal(bytes);

        var pagePreviews = new List<PdfPagePreview>(parsed.Pages.Count);
        var citations = new List<SourceCitation>();
        var structuredSb = new StringBuilder();
        var plainSb = new StringBuilder();

        structuredSb.AppendLine($"### PDF Document: {safeFile} (PDF {parsed.Version}, {parsed.Pages.Count} page(s))");

        for (int i = 0; i < parsed.Pages.Count; i++)
        {
            var p = parsed.Pages[i];
            int pageNum = i + 1;
            string pageAnchor = $"page{pageNum}";

            var annots = p.Annotations.Select(a => new PdfAnnotationPreview(
                PageNumber: pageNum,
                Subtype: a.Subtype,
                Rect: new ArtifactRect(a.X, a.Y, a.Width, a.Height),
                Contents: a.Contents,
                Author: a.Author)).ToList();

            string? pngBase64 = null;
            if (renderPagePreviews)
            {
                byte[] png = PdfPageRasterizer.RenderPagePng(
                    pageNum,
                    parsed.Pages.Count,
                    p.WidthPt,
                    p.HeightPt,
                    p.Runs,
                    p.Strokes,
                    annots,
                    p.VectorRects,
                    p.VectorLines);
                pngBase64 = Convert.ToBase64String(png);
            }

            bool pageEditable = !parsed.IsEncrypted && !p.HasCidFont && p.Runs.Count > 0;
            bool hasVectors = !p.HasUnparsedImageXObject &&
                              (p.VectorTextRuns.Count > 0 || p.VectorRects.Count > 0 || p.VectorLines.Count > 0);
            pagePreviews.Add(new PdfPagePreview(
                PageNumber: pageNum,
                AnchorRef: pageAnchor,
                WidthPt: p.WidthPt,
                HeightPt: p.HeightPt,
                ExtractedText: p.ExtractedText,
                SupportsDirectTextEdit: pageEditable,
                PreviewPngPath: null,
                PreviewPngBase64: pngBase64,
                Annotations: annots,
                VectorRects: p.VectorRects,
                VectorLines: p.VectorLines,
                VectorTextRuns: p.VectorTextRuns,
                HasVectorPrimitives: hasVectors));

            citations.Add(new SourceCitation(
                safeFile,
                pageAnchor,
                Truncate(p.ExtractedText.Replace('\n', ' ').Trim(), 200),
                "pdf"));
            structuredSb.AppendLine($"[Source: {safeFile}#{pageAnchor}] ({p.WidthPt:0}x{p.HeightPt:0} pt)");
            if (!string.IsNullOrWhiteSpace(p.ExtractedText))
            {
                structuredSb.AppendLine(p.ExtractedText.Trim());
                plainSb.AppendLine(p.ExtractedText.Trim());
            }

            foreach (var ann in annots)
            {
                string annAnchor = $"{pageAnchor}@{ann.Rect.X:0},{ann.Rect.Y:0},{ann.Rect.Width:0},{ann.Rect.Height:0}";
                citations.Add(new SourceCitation(safeFile, annAnchor, $"[{ann.Subtype} by {ann.Author}] {ann.Contents}", "pdf"));
                structuredSb.AppendLine($"[Source: {safeFile}#{annAnchor}] Annotation ({ann.Subtype} by {ann.Author}): {ann.Contents}");
            }
        }

        string? unsupportedReason = parsed.IsEncrypted
            ? "PDF is encrypted (/Encrypt) and cannot be edited in place."
            : parsed.Pages.Any(static p => p.HasCidFont)
                ? "One or more pages use CID/Identity-H font encoding without direct WinAnsi text editing."
                : parsed.Pages.All(static p => p.Runs.Count == 0)
                    ? "PDF pages contain no editable text operators (image-only/scanned PDF)."
                    : null;

        string inferredTitle = parsed.Pages.FirstOrDefault()?.Runs.FirstOrDefault()?.Text
            ?? Path.GetFileNameWithoutExtension(safeFile);

        var pdfPreview = new PdfPreviewModel(
            PdfVersion: parsed.Version,
            PageCount: parsed.Pages.Count,
            IsEncrypted: parsed.IsEncrypted,
            SupportsDirectTextEdit: !parsed.IsEncrypted && parsed.Pages.Any(static p => !p.HasCidFont && p.Runs.Count > 0),
            UnsupportedEditReason: unsupportedReason,
            Pages: pagePreviews);

        var preview = new ArtifactPreviewModel(
            Format: ArtifactFormat.Pdf,
            Title: inferredTitle,
            FileName: safeFile,
            MediaType: string.IsNullOrWhiteSpace(mediaType) ? ArtifactFormatters.PdfMediaType : mediaType,
            ByteLength: bytes.Length,
            Sha256: sha256,
            PlainText: plainSb.ToString().Trim(),
            SourceText: plainSb.ToString().Trim(),
            Pdf: pdfPreview);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pdfVersion"] = parsed.Version,
            ["pageCount"] = parsed.Pages.Count.ToString(CultureInfo.InvariantCulture),
            ["annotationCount"] = pagePreviews.Sum(static p => p.Annotations.Count).ToString(CultureInfo.InvariantCulture)
        };

        return new IngestedDocumentResult(
            FileName: safeFile,
            Format: ArtifactFormat.Pdf,
            MediaType: ArtifactFormatters.PdfMediaType,
            ByteLength: bytes.Length,
            Sha256: sha256,
            StructuredText: structuredSb.ToString().Trim(),
            PlainText: preview.PlainText,
            Citations: citations,
            Preview: preview,
            Metadata: metadata);
    }

    public static DocumentWorkerExecutionResult Create(
        string title,
        string fileName,
        string? content,
        JsonElement? spec)
    {
        var (docSpec, rawMarkdown) = ParsePdfSpecWithMarkdown(title, content, spec);
        var builtPages = PaginateDocumentSpec(docSpec, rawMarkdown);

        byte[] pdfBytes = SerializePdfDocument(builtPages);
        var pagePngs = RenderAllPagePngs(pdfBytes);
        var ingested = AttachPreviewBase64(Ingest(fileName, ArtifactFormatters.PdfMediaType, pdfBytes, renderPagePreviews: false), pagePngs);

        return new DocumentWorkerExecutionResult(
            ArtifactBytes: pdfBytes,
            Sha256: ingested.Sha256,
            Format: ArtifactFormat.Pdf,
            MediaType: ArtifactFormatters.PdfMediaType,
            Summary: $"Created paginated PDF '{title}' ({pagePngs.Count} page(s) with rendered PNG previews).",
            Preview: ingested.Preview!,
            PagePreviewPngs: pagePngs);
    }

    public static DocumentWorkerExecutionResult Revise(
        string title,
        string fileName,
        ReadOnlySpan<byte> baseBytes,
        string? content,
        JsonElement? operations)
    {
        var parsed = ParsePdfInternal(baseBytes);
        var (revOps, replaceMarkdown, appendMarkdown) = ParsePdfRevisionOperationsWithMarkdown(content, operations);

        if (parsed.IsEncrypted)
        {
            var encryptedUnsupported = new UnsupportedEditExplanation(
                IsSupported: false,
                ErrorCode: "unsupported_artifact_edit",
                Summary: $"'{fileName}' is encrypted (/Encrypt) and cannot be modified in place. Original file is preserved.",
                Reasons: ["Encrypted PDF documents (/Encrypt) cannot be edited without corrupting security handlers."]);
            return BuildUnsupportedResult(baseBytes, fileName, encryptedUnsupported);
        }

        if (parsed.Pages.Count == 0)
        {
            var emptyUnsupported = new UnsupportedEditExplanation(
                IsSupported: false,
                ErrorCode: "unsupported_artifact_edit",
                Summary: $"'{fileName}' contains no editable PDF pages.",
                Reasons: ["No valid /Page objects were found in the PDF page tree."]);
            return BuildUnsupportedResult(baseBytes, fileName, emptyUnsupported);
        }

        // Validate text edits upfront BEFORE mutating any page so unsupported edits never produce partial/corrupt bytes
        if (revOps.TextEdits is { Count: > 0 })
        {
            var unsupportedReasons = new List<string>();
            var simPages = parsed.Pages.Select(static p => p.Clone()).ToList();
            foreach (var edit in revOps.TextEdits)
            {
                if (string.IsNullOrEmpty(edit.FindText))
                {
                    unsupportedReasons.Add("PDF text edit requires a non-empty 'findText' span.");
                    continue;
                }

                if (edit.ReplaceText.Contains('\n') || edit.ReplaceText.Contains('\r'))
                {
                    unsupportedReasons.Add("Multi-line paragraph reflow is outside Kittex's supported single-line PDF text edit subset.");
                    continue;
                }

                if (!IsSingleLinePdfEditEncodable(edit.ReplaceText))
                {
                    unsupportedReasons.Add($"Replacement text '{Truncate(edit.ReplaceText, 40)}' contains characters outside single-byte WinAnsi/Symbol encoding.");
                    continue;
                }

                var candidatePageIndices = edit.PageNumber.HasValue
                    ? [edit.PageNumber.Value - 1]
                    : Enumerable.Range(0, simPages.Count).ToArray();

                if (candidatePageIndices.Any(idx => idx < 0 || idx >= simPages.Count))
                {
                    unsupportedReasons.Add($"Target page {edit.PageNumber} is out of range (1..{simPages.Count}).");
                    continue;
                }

                bool anyHasTextOps = false;
                bool anyHasCid = false;
                bool foundMatch = false;
                bool overflowsMargin = false;

                foreach (int idx in candidatePageIndices)
                {
                    var pg = simPages[idx];
                    if (pg.HasCidFont) anyHasCid = true;
                    if (pg.Runs.Count > 0) anyHasTextOps = true;

                    bool pageMatched = false;
                    bool pageOverflowed = false;
                    ValidateSingleLineTextEditOnPage(pg, edit.FindText, edit.ReplaceText, ref pageMatched, ref pageOverflowed);
                    if (pageMatched)
                        foundMatch = true;
                    if (pageOverflowed)
                        overflowsMargin = true;

                    if (pageMatched && !pageOverflowed && revOps.TextEdits.Count > 1 &&
                        TryReplaceTextInContentStream(pg.DecompressedStream, edit.FindText, edit.ReplaceText, pg.FontBaseNames, out string simUpdated))
                    {
                        var reParsed = ParseContentStreamOperators(simUpdated, pg.HeightPt, pg.FontBaseNames);
                        simPages[idx] = new EditablePdfPage
                        {
                            WidthPt = pg.WidthPt,
                            HeightPt = pg.HeightPt,
                            DecompressedStream = simUpdated,
                            RawCompressedStream = pg.RawCompressedStream,
                            IsFlateCompressed = pg.IsFlateCompressed,
                            HasCidFont = pg.HasCidFont,
                            HasUnparsedImageXObject = pg.HasUnparsedImageXObject,
                            FontBaseNames = new Dictionary<string, string>(pg.FontBaseNames, StringComparer.Ordinal),
                            Runs = reParsed.Runs,
                            Strokes = reParsed.Strokes,
                            VectorRects = reParsed.VectorRects,
                            VectorLines = reParsed.VectorLines,
                            VectorTextRuns = reParsed.VectorTextRuns,
                            Annotations = pg.Annotations.ToList(),
                            ExtractedText = reParsed.ExtractedText
                        };
                    }
                }

                if (anyHasCid && !foundMatch)
                {
                    unsupportedReasons.Add("Target page uses CID / Identity-H subset font glyph indexing without editable WinAnsi text operators.");
                }
                else if (!anyHasTextOps)
                {
                    unsupportedReasons.Add("Target PDF page contains no BT..ET text operators (scanned or image-only page).");
                }
                else if (!foundMatch)
                {
                    unsupportedReasons.Add($"Text span '{Truncate(edit.FindText, 48)}' was not found in Tj/TJ operators on the target page(s).");
                }
                else if (overflowsMargin)
                {
                    unsupportedReasons.Add("Replacement text exceeds single-line page margin or column bounds and would require cross-line/page reflow.");
                }
            }

            if (unsupportedReasons.Count > 0)
            {
                var explanation = new UnsupportedEditExplanation(
                    IsSupported: false,
                    ErrorCode: "unsupported_artifact_edit",
                    Summary: unsupportedReasons[0],
                    Reasons: unsupportedReasons);
                return BuildUnsupportedResult(baseBytes, fileName, explanation);
            }
        }

        // Clone pages preserving exact compressed/raw content streams on untouched pages
        var workingPages = parsed.Pages.Select(static p => p.Clone()).ToList();
        var summaryParts = new List<string>();

        // 0. Rich Markdown full-document or appended-section pagination
        if (!string.IsNullOrWhiteSpace(replaceMarkdown))
        {
            double baseW = workingPages[0].WidthPt;
            double baseH = workingPages[0].HeightPt;
            var preservedAnnots = workingPages.SelectMany(static p => p.Annotations).ToList();
            var repaginated = PaginateDocumentSpec(
                new PdfDocumentSpec(title, Annotations: preservedAnnots),
                replaceMarkdown,
                baseW,
                baseH);
            workingPages = repaginated;
            summaryParts.Add($"formatted {workingPages.Count} Markdown page(s)");
        }

        if (!string.IsNullOrWhiteSpace(appendMarkdown))
        {
            double baseW = workingPages[^1].WidthPt;
            double baseH = workingPages[^1].HeightPt;
            var appendedPages = PaginateDocumentSpec(
                new PdfDocumentSpec(title),
                appendMarkdown,
                baseW,
                baseH,
                startingPageNumberOffset: workingPages.Count);
            workingPages.AddRange(appendedPages);
            summaryParts.Add($"appended {appendedPages.Count} Markdown page(s)");
        }

        // 1. Page replacement (replacePage)
        if (revOps.ReplacePage is { } rep)
        {
            int targetIdx = rep.PageNumber - 1;
            if (targetIdx < 0 || targetIdx >= workingPages.Count)
            {
                throw new WorkspaceValidationException(
                    "page_not_found",
                    $"Page {rep.PageNumber} is out of range (1..{workingPages.Count}).");
            }

            var existingPage = workingPages[targetIdx];
            string decompressed = BuildSinglePageContentStream(
                pageNumber: rep.PageNumber,
                totalPages: workingPages.Count,
                widthPt: existingPage.WidthPt,
                heightPt: existingPage.HeightPt,
                heading: rep.Heading,
                lines: rep.Lines);

            workingPages[targetIdx] = new EditablePdfPage
            {
                WidthPt = existingPage.WidthPt,
                HeightPt = existingPage.HeightPt,
                RawCompressedStream = CompressFlate(Latin1.GetBytes(decompressed)),
                IsFlateCompressed = true,
                DecompressedStream = decompressed,
                Annotations = existingPage.Annotations.ToList()
            };
            summaryParts.Add($"replaced page {rep.PageNumber}");
        }

        // 2. Supported WinAnsi text edits (editText)
        if (revOps.TextEdits is { Count: > 0 })
        {
            int editsApplied = 0;
            var failedReasons = new List<string>();
            foreach (var edit in revOps.TextEdits)
            {
                bool appliedForEdit = false;
                var indices = edit.PageNumber.HasValue
                    ? [edit.PageNumber.Value - 1]
                    : Enumerable.Range(0, workingPages.Count).ToArray();

                foreach (int idx in indices)
                {
                    var pg = workingPages[idx];
                    if (TryReplaceTextInContentStream(pg.DecompressedStream, edit.FindText, edit.ReplaceText, pg.FontBaseNames, out string updatedStream))
                    {
                        pg.DecompressedStream = updatedStream;
                        pg.RawCompressedStream = CompressFlate(Latin1.GetBytes(updatedStream));
                        pg.IsFlateCompressed = true;
                        editsApplied++;
                        appliedForEdit = true;
                    }
                }

                if (!appliedForEdit)
                {
                    failedReasons.Add($"Text span '{Truncate(edit.FindText, 48)}' could not be replaced in supported WinAnsi Tj/TJ content stream operators.");
                }
            }

            if (failedReasons.Count > 0)
            {
                var explanation = new UnsupportedEditExplanation(
                    IsSupported: false,
                    ErrorCode: "unsupported_artifact_edit",
                    Summary: failedReasons[0],
                    Reasons: failedReasons);
                return BuildUnsupportedResult(baseBytes, fileName, explanation);
            }

            summaryParts.Add($"applied {editsApplied} text edit(s)");
        }

        // 3. Anchored /Annot dictionary additions (addAnnotations)
        if (revOps.AddAnnotations is { Count: > 0 })
        {
            foreach (var ann in revOps.AddAnnotations)
            {
                int idx = Math.Clamp(ann.PageNumber - 1, 0, workingPages.Count - 1);
                workingPages[idx].Annotations.Add(ann with { PageNumber = idx + 1 });
            }

            summaryParts.Add($"added {revOps.AddAnnotations.Count} anchored annotation(s)");
        }

        byte[] revisedBytes = SerializePdfDocument(workingPages);
        var pagePngs = RenderAllPagePngs(revisedBytes);
        var ingested = AttachPreviewBase64(Ingest(fileName, ArtifactFormatters.PdfMediaType, revisedBytes, renderPagePreviews: false), pagePngs);

        string joinedSummary = summaryParts.Count > 0 ? string.Join(", ", summaryParts) : "updated PDF";
        return new DocumentWorkerExecutionResult(
            ArtifactBytes: revisedBytes,
            Sha256: ingested.Sha256,
            Format: ArtifactFormat.Pdf,
            MediaType: ArtifactFormatters.PdfMediaType,
            Summary: $"Revised PDF '{title}' ({joinedSummary}).",
            Preview: ingested.Preview!,
            PagePreviewPngs: pagePngs);
    }

    public static IReadOnlyList<byte[]> RenderAllPagePngs(ReadOnlySpan<byte> pdfBytes)
    {
        var parsed = ParsePdfInternal(pdfBytes);
        var list = new List<byte[]>(parsed.Pages.Count);
        for (int i = 0; i < parsed.Pages.Count; i++)
        {
            var p = parsed.Pages[i];
            int pageNum = i + 1;
            var annots = p.Annotations.Select(a => new PdfAnnotationPreview(
                pageNum,
                a.Subtype,
                new ArtifactRect(a.X, a.Y, a.Width, a.Height),
                a.Contents,
                a.Author)).ToList();

            list.Add(PdfPageRasterizer.RenderPagePng(
                pageNum,
                parsed.Pages.Count,
                p.WidthPt,
                p.HeightPt,
                p.Runs,
                p.Strokes,
                annots,
                p.VectorRects,
                p.VectorLines));
        }

        return list;
    }

    public static ArtifactRevisionComparisonResult Compare(
        string artifactId,
        string fileName,
        int leftRevision,
        ReadOnlySpan<byte> leftBytes,
        int rightRevision,
        ReadOnlySpan<byte> rightBytes)
    {
        string leftSha = Convert.ToHexStringLower(SHA256.HashData(leftBytes));
        string rightSha = Convert.ToHexStringLower(SHA256.HashData(rightBytes));
        var leftPdf = Ingest(fileName, ArtifactFormatters.PdfMediaType, leftBytes, renderPagePreviews: false).Preview!.Pdf!;
        var rightPdf = Ingest(fileName, ArtifactFormatters.PdfMediaType, rightBytes, renderPagePreviews: false).Preview!.Pdf!;

        var changes = new List<ArtifactComparisonChangeItem>();
        var diffSb = new StringBuilder();
        int maxPages = Math.Max(leftPdf.Pages.Count, rightPdf.Pages.Count);

        for (int i = 0; i < maxPages; i++)
        {
            var lp = i < leftPdf.Pages.Count ? leftPdf.Pages[i] : null;
            var rp = i < rightPdf.Pages.Count ? rightPdf.Pages[i] : null;
            string anchor = $"page{i + 1}";

            string lText = lp?.ExtractedText.Trim() ?? "(none)";
            string rText = rp?.ExtractedText.Trim() ?? "(none)";
            if (!string.Equals(lText, rText, StringComparison.Ordinal))
            {
                string kind = lp is null ? "page_added" : rp is null ? "page_removed" : "page_content_changed";
                changes.Add(new ArtifactComparisonChangeItem(anchor, kind, Truncate(lText, 180), Truncate(rText, 180)));
                diffSb.AppendLine($"@@ {anchor} ({kind}) @@");
                diffSb.AppendLine($"- {lText.Replace('\n', ' ')}");
                diffSb.AppendLine($"+ {rText.Replace('\n', ' ')}");
            }

            int lAnnCount = lp?.Annotations.Count ?? 0;
            int rAnnCount = rp?.Annotations.Count ?? 0;
            string lAnnDesc = lp is null ? "" : string.Join("; ", lp.Annotations.Select(static a => $"{a.Subtype}@{a.Rect.X:0},{a.Rect.Y:0}:{a.Contents}"));
            string rAnnDesc = rp is null ? "" : string.Join("; ", rp.Annotations.Select(static a => $"{a.Subtype}@{a.Rect.X:0},{a.Rect.Y:0}:{a.Contents}"));
            if (!string.Equals(lAnnDesc, rAnnDesc, StringComparison.Ordinal))
            {
                changes.Add(new ArtifactComparisonChangeItem($"{anchor}#annotations", "annotations_changed", $"{lAnnCount} annotation(s): {lAnnDesc}", $"{rAnnCount} annotation(s): {rAnnDesc}"));
                diffSb.AppendLine($"@@ {anchor} annotations @@");
                diffSb.AppendLine($"- {lAnnDesc}");
                diffSb.AppendLine($"+ {rAnnDesc}");
            }
        }

        var notes = new List<string>();
        if (!string.IsNullOrWhiteSpace(rightPdf.UnsupportedEditReason))
            notes.Add(rightPdf.UnsupportedEditReason!);

        string summary = changes.Count == 0
            ? $"PDF revisions v{leftRevision} and v{rightRevision} match across all {rightPdf.PageCount} page(s)."
            : $"Compared PDF v{leftRevision} -> v{rightRevision}: {changes.Count} page/annotation change(s) across {maxPages} page(s).";

        return new ArtifactRevisionComparisonResult(
            ArtifactId: artifactId,
            Format: ArtifactFormat.Pdf,
            LeftRevisionNumber: leftRevision,
            RightRevisionNumber: rightRevision,
            LeftSha256: leftSha,
            RightSha256: rightSha,
            Summary: summary,
            ReadableDiffText: diffSb.Length == 0 ? summary : diffSb.ToString().TrimEnd(),
            ChangedItems: changes,
            UnsupportedEditNotes: notes,
            CanExportCleanly: !rightPdf.IsEncrypted);
    }

    // ==================== PDF Serialization & Rich Markdown / Vector Table Layout ====================

    private sealed record PdfWrappedLine(IReadOnlyList<PdfEncodedSubRun> SubRuns, double TotalWidthPt);

    private sealed record PdfLaidOutTableCell(IReadOnlyList<PdfWrappedLine> Lines, bool IsHeader);

    private sealed record PdfLaidOutTableRow(IReadOnlyList<PdfLaidOutTableCell> Cells, double HeightPt, bool IsHeader);

    private sealed class PdfPageStreamBuilder
    {
        public double WidthPt { get; }
        public double HeightPt { get; }
        public double LeftMargin => 54.0;
        public double RightEdge => WidthPt - 54.0;
        public double ContentWidth => Math.Max(140.0, RightEdge - LeftMargin);
        public double BottomMargin => 58.0;
        public string HeaderTitle { get; }
        public bool IsContinuationPage { get; }
        public double InitialBodyY { get; }
        public double CursorY { get; set; }
        public bool HasBodyContent { get; set; }
        public StringBuilder BodyCommands { get; } = new();
        public List<PdfAnnotationSpec> Annotations { get; } = [];

        private readonly StringBuilder _headerCommands = new();

        public PdfPageStreamBuilder(double widthPt, double heightPt, string headerTitle, bool isContinuationPage)
        {
            WidthPt = widthPt;
            HeightPt = heightPt;
            HeaderTitle = headerTitle;
            IsContinuationPage = isContinuationPage;

            double topRuleY = heightPt - 46.0;
            // Crisp top accent rule
            _headerCommands.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"q 0.51 0.28 0.35 RG 1.4 w {LeftMargin:0.##} {topRuleY:0.##} m {RightEdge:0.##} {topRuleY:0.##} l S Q"));

            double y = topRuleY - 10.0;
            string cleanHeader = MarkdownDocumentLayout.StripMarkdownInlineFormatting(headerTitle);
            if (!string.IsNullOrWhiteSpace(cleanHeader))
            {
                if (!isContinuationPage)
                {
                    // Document Title Banner: 18pt Helvetica-Bold, dark slate ink, subtle bottom accent rule
                    const double bannerFontSize = 18.0;
                    const double bannerLineHeight = 22.0;
                    var titleRuns = MarkdownDocumentLayout.ParseInlines(headerTitle);
                    if (titleRuns.Count == 0)
                        titleRuns = [new MarkdownInlineRun(cleanHeader, Bold: true)];

                    var wrappedTitle = WrapInlineRunsToLines(
                        titleRuns,
                        ContentWidth,
                        bannerFontSize,
                        defaultR: 26,
                        defaultG: 32,
                        defaultB: 44,
                        forceBold: true,
                        forceItalic: false);

                    foreach (var line in wrappedTitle)
                    {
                        double baselineY = y - (bannerFontSize * AscentRatio);
                        AppendEncodedLineRuns(_headerCommands, LeftMargin, baselineY, line);
                        y -= bannerLineHeight;
                    }

                    double dividerY = y - 2.0;
                    _headerCommands.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"q 0.84 0.86 0.90 RG 0.75 w {LeftMargin:0.##} {dividerY:0.##} m {RightEdge:0.##} {dividerY:0.##} l S Q"));
                    y = dividerY - 12.0;
                }
                else
                {
                    // Compact running header on continuation pages
                    const double contFontSize = 10.5;
                    string contLabel = cleanHeader.EndsWith("(cont.)", StringComparison.OrdinalIgnoreCase)
                        ? cleanHeader
                        : $"{cleanHeader} (cont.)";
                    var contLine = WrapInlineRunsToLines(
                        [new MarkdownInlineRun(contLabel, Bold: true)],
                        ContentWidth,
                        contFontSize,
                        defaultR: 82,
                        defaultG: 90,
                        defaultB: 104,
                        forceBold: true,
                        forceItalic: false).FirstOrDefault();

                    if (contLine is not null)
                    {
                        double baselineY = y - (contFontSize * AscentRatio);
                        AppendEncodedLineRuns(_headerCommands, LeftMargin, baselineY, contLine);
                    }

                    y -= 20.0;
                }
            }
            else
            {
                y -= 8.0;
            }

            InitialBodyY = y;
            CursorY = y;
        }

        public double PrintableHeight => Math.Max(120.0, InitialBodyY - BottomMargin);

        public string BuildFinalStream(int pageNumber, int totalPages)
        {
            var sb = new StringBuilder(_headerCommands.Length + BodyCommands.Length + 200);
            sb.Append(_headerCommands);
            sb.Append(BodyCommands);

            // Footer rule & page counter
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"q 0.82 0.84 0.87 RG 0.7 w {LeftMargin:0.##} 46 m {RightEdge:0.##} 46 l S Q"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"BT /F1 9 Tf 0.40 0.43 0.47 rg 1 0 0 1 {LeftMargin:0.##} 32 Tm (Page {pageNumber} of {totalPages}) Tj ET"));
            return sb.ToString();
        }
    }

    private static List<EditablePdfPage> PaginateDocumentSpec(
        PdfDocumentSpec spec,
        string? rawMarkdown = null,
        double pageWidthPt = DefaultPageWidthPt,
        double pageHeightPt = DefaultPageHeightPt,
        int startingPageNumberOffset = 0)
    {
        var pageBuilders = new List<PdfPageStreamBuilder>();

        PdfPageStreamBuilder StartPage(string heading, bool isContinuation)
        {
            var pb = new PdfPageStreamBuilder(pageWidthPt, pageHeightPt, heading, isContinuation);
            pageBuilders.Add(pb);
            return pb;
        }

        if (spec.Pages is { Count: > 0 })
        {
            foreach (var p in spec.Pages)
            {
                var pb = StartPage(p.Heading, isContinuation: false);
                if (p.Annotations is { Count: > 0 })
                    pb.Annotations.AddRange(p.Annotations);

                string pageMd = ConvertLinesListToMarkdown(p.Lines);
                var blocks = MarkdownDocumentLayout.Parse(pageMd, deduplicateDocumentTitle: p.Heading);
                var singlePageFlow = new List<PdfPageStreamBuilder> { pb };
                RenderMarkdownBlocksIntoPages(
                    blocks,
                    singlePageFlow,
                    () =>
                    {
                        var overflow = new PdfPageStreamBuilder(pageWidthPt, pageHeightPt, p.Heading, isContinuationPage: true);
                        singlePageFlow.Add(overflow);
                        pageBuilders.Add(overflow);
                        return overflow;
                    },
                    indentOffsetPt: 0.0);
            }
        }
        else if (!string.IsNullOrWhiteSpace(rawMarkdown))
        {
            _ = StartPage(spec.Title, isContinuation: false);
            var blocks = MarkdownDocumentLayout.Parse(rawMarkdown, deduplicateDocumentTitle: spec.Title);
            RenderMarkdownBlocksIntoPages(
                blocks,
                pageBuilders,
                () => StartPage(spec.Title, isContinuation: true),
                indentOffsetPt: 0.0);
        }
        else
        {
            var sections = spec.Sections is { Count: > 0 }
                ? spec.Sections
                : [new PdfSectionSpec(spec.Title, ["Generated in Kittex isolated DocumentWorker."])];

            string docTitle = string.IsNullOrWhiteSpace(spec.Title)
                ? (sections[0].Heading ?? "Document")
                : spec.Title;
            var current = StartPage(docTitle, isContinuation: false);

            for (int sIdx = 0; sIdx < sections.Count; sIdx++)
            {
                var sec = sections[sIdx];
                if (sec.StartNewPage && current.HasBodyContent)
                {
                    string nextHeader = !string.IsNullOrWhiteSpace(sec.Heading) ? sec.Heading : docTitle;
                    current = StartPage(nextHeader, isContinuation: false);
                }
                else if (!string.IsNullOrWhiteSpace(sec.Heading))
                {
                    string cleanSecH = MarkdownDocumentLayout.StripMarkdownInlineFormatting(sec.Heading);
                    string cleanBanner = MarkdownDocumentLayout.StripMarkdownInlineFormatting(current.HeaderTitle);
                    bool duplicatesBanner = !current.HasBodyContent &&
                                            string.Equals(cleanSecH, cleanBanner, StringComparison.OrdinalIgnoreCase);
                    if (!duplicatesBanner)
                    {
                        var headingBlock = new MarkdownDocumentBlock(
                            Kind: MarkdownBlockKind.Heading,
                            HeadingLevel: 2,
                            Runs: MarkdownDocumentLayout.ParseInlines(sec.Heading));
                        RenderMarkdownBlocksIntoPages(
                            [headingBlock],
                            pageBuilders,
                            () => StartPage(docTitle, isContinuation: true),
                            indentOffsetPt: 0.0);
                        current = pageBuilders[^1];
                    }
                }

                string secMd = ConvertLinesListToMarkdown(sec.Paragraphs);
                var secBlocks = MarkdownDocumentLayout.Parse(secMd, deduplicateDocumentTitle: sec.Heading);
                RenderMarkdownBlocksIntoPages(
                    secBlocks,
                    pageBuilders,
                    () => StartPage(docTitle, isContinuation: true),
                    indentOffsetPt: 0.0);
                current = pageBuilders[^1];
            }
        }

        if (pageBuilders.Count == 0)
        {
            _ = StartPage(spec.Title, isContinuation: false);
        }

        if (spec.Annotations is { Count: > 0 })
        {
            foreach (var ann in spec.Annotations)
            {
                int idx = Math.Clamp(ann.PageNumber - 1, 0, pageBuilders.Count - 1);
                pageBuilders[idx].Annotations.Add(ann with { PageNumber = idx + 1 + startingPageNumberOffset });
            }
        }

        int totalPages = pageBuilders.Count + startingPageNumberOffset;
        var built = new List<EditablePdfPage>(pageBuilders.Count);
        for (int i = 0; i < pageBuilders.Count; i++)
        {
            var pb = pageBuilders[i];
            string contentStream = pb.BuildFinalStream(i + 1 + startingPageNumberOffset, totalPages);
            built.Add(new EditablePdfPage
            {
                WidthPt = pb.WidthPt,
                HeightPt = pb.HeightPt,
                DecompressedStream = contentStream,
                RawCompressedStream = CompressFlate(Latin1.GetBytes(contentStream)),
                IsFlateCompressed = true,
                Annotations = pb.Annotations
            });
        }

        return built;
    }

    private static string BuildSinglePageContentStream(
        int pageNumber,
        int totalPages,
        double widthPt,
        double heightPt,
        string heading,
        IReadOnlyList<string> lines)
    {
        var pb = new PdfPageStreamBuilder(widthPt, heightPt, heading, isContinuationPage: false);
        string md = ConvertLinesListToMarkdown(lines);
        var blocks = MarkdownDocumentLayout.Parse(md, deduplicateDocumentTitle: heading);
        var singleList = new List<PdfPageStreamBuilder> { pb };
        // Keep single-page replacement scoped to this page without creating extra pages
        RenderMarkdownBlocksIntoPages(blocks, singleList, () => pb, indentOffsetPt: 0.0, allowPageBreak: false);
        return pb.BuildFinalStream(pageNumber, totalPages);
    }

    private static string ConvertLinesListToMarkdown(IReadOnlyList<string>? lines)
    {
        if (lines is null || lines.Count == 0)
            return "";
        if (lines.Count == 1)
            return lines[0] ?? "";

        var sb = new StringBuilder();
        bool inFence = false;

        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i] ?? "";
            string trimmed = line.TrimStart();
            bool fenceToggle = trimmed.StartsWith("```", StringComparison.Ordinal) ||
                               trimmed.StartsWith("~~~", StringComparison.Ordinal);

            if (i > 0)
            {
                string prev = (lines[i - 1] ?? "").TrimStart();
                if (inFence || fenceToggle || string.IsNullOrWhiteSpace(line) || string.IsNullOrWhiteSpace(prev))
                {
                    sb.Append('\n');
                }
                else if (IsMarkdownContinuationLine(prev) && IsMarkdownContinuationLine(trimmed))
                {
                    sb.Append('\n');
                }
                else
                {
                    sb.Append("\n\n");
                }
            }

            sb.Append(line);
            if (fenceToggle)
                inFence = !inFence;
        }

        return sb.ToString();
    }

    private static bool IsMarkdownContinuationLine(string trimmedLine)
    {
        if (string.IsNullOrEmpty(trimmedLine))
            return false;

        if (trimmedLine[0] is '|' or '>')
            return true;

        if (trimmedLine.StartsWith("- ", StringComparison.Ordinal) ||
            trimmedLine.StartsWith("* ", StringComparison.Ordinal) ||
            trimmedLine.StartsWith("+ ", StringComparison.Ordinal))
        {
            return true;
        }

        int dot = trimmedLine.IndexOf(". ", StringComparison.Ordinal);
        if (dot is >= 1 and <= 4)
        {
            ReadOnlySpan<char> prefix = trimmedLine.AsSpan(0, dot);
            if (prefix.Length == 1 && char.IsAsciiLetter(prefix[0]))
                return true;
            bool allDigits = true;
            foreach (char c in prefix)
            {
                if (!char.IsAsciiDigit(c)) { allDigits = false; break; }
            }
            if (allDigits)
                return true;
        }

        return false;
    }

    private static void RenderMarkdownBlocksIntoPages(
        IReadOnlyList<MarkdownDocumentBlock> blocks,
        List<PdfPageStreamBuilder> pages,
        Func<PdfPageStreamBuilder> createNextPage,
        double indentOffsetPt,
        bool allowPageBreak = true)
    {
        foreach (var block in blocks)
        {
            var page = pages[^1];
            if (!allowPageBreak && page.CursorY < page.BottomMargin + 10.0)
                break;

            switch (block.Kind)
            {
                case MarkdownBlockKind.Heading:
                {
                    int level = Math.Clamp(block.HeadingLevel, 1, 4);
                    var (fontSize, lineHeight, spaceBefore, spaceAfter, forceItalic, r, g, b) = level switch
                    {
                        1 => (15.5, 19.5, 12.0, 5.0, false, (byte)24, (byte)32, (byte)44),
                        2 => (13.5, 17.5, 10.0, 4.0, false, (byte)30, (byte)38, (byte)52),
                        3 => (11.5, 15.0, 8.0, 3.0, false, (byte)37, (byte)46, (byte)62),
                        _ => (10.5, 14.0, 6.0, 2.0, true, (byte)50, (byte)60, (byte)78)
                    };

                    double x = page.LeftMargin + indentOffsetPt;
                    double maxW = Math.Max(100.0, page.RightEdge - x);
                    var lines = WrapInlineRunsToLines(
                        block.Runs ?? [],
                        maxW,
                        fontSize,
                        r,
                        g,
                        b,
                        forceBold: true,
                        forceItalic: forceItalic);
                    if (lines.Count == 0)
                        break;

                    double topGap = page.HasBodyContent ? spaceBefore : 0.0;
                    double totalH = topGap + (lines.Count * lineHeight) + spaceAfter;
                    // Keep heading attached to at least ~24pt of following content
                    if (allowPageBreak && page.HasBodyContent && page.CursorY - (totalH + 24.0) < page.BottomMargin)
                    {
                        page = createNextPage();
                        topGap = 0.0;
                    }

                    page.CursorY -= topGap;
                    foreach (var line in lines)
                    {
                        if (allowPageBreak && page.HasBodyContent && page.CursorY - lineHeight < page.BottomMargin)
                            page = createNextPage();

                        double baselineY = page.CursorY - (fontSize * AscentRatio);
                        AppendEncodedLineRuns(page.BodyCommands, x, baselineY, line);
                        page.CursorY -= lineHeight;
                        page.HasBodyContent = true;
                    }

                    page.CursorY -= spaceAfter;
                    break;
                }

                case MarkdownBlockKind.Paragraph:
                {
                    const double fontSize = 10.0;
                    const double lineHeight = 14.0;
                    const double paraGap = 6.0;
                    double x = page.LeftMargin + indentOffsetPt;
                    double maxW = Math.Max(100.0, page.RightEdge - x);

                    var lines = WrapInlineRunsToLines(
                        block.Runs ?? [],
                        maxW,
                        fontSize,
                        defaultR: 30,
                        defaultG: 36,
                        defaultB: 48,
                        forceBold: false,
                        forceItalic: false);
                    if (lines.Count == 0)
                        break;

                    foreach (var line in lines)
                    {
                        if (allowPageBreak && page.HasBodyContent && page.CursorY - lineHeight < page.BottomMargin)
                            page = createNextPage();
                        else if (!allowPageBreak && page.CursorY - lineHeight < page.BottomMargin)
                            break;

                        double baselineY = page.CursorY - (fontSize * AscentRatio);
                        AppendEncodedLineRuns(page.BodyCommands, x, baselineY, line);
                        page.CursorY -= lineHeight;
                        page.HasBodyContent = true;
                    }

                    page.CursorY -= paraGap;
                    break;
                }

                case MarkdownBlockKind.List:
                {
                    if (block.ListItems is not { Count: > 0 } items)
                        break;

                    const double fontSize = 10.0;
                    const double lineHeight = 13.8;
                    const double itemGap = 3.5;

                    foreach (var item in items)
                    {
                        page = pages[^1];
                        double markerX = page.LeftMargin + indentOffsetPt + (item.NestingLevel * 16.0);
                        var markerLine = WrapInlineRunsToLines(
                            [new MarkdownInlineRun(item.MarkerText, Bold: block.ListStyle != MarkdownListStyle.Bullet)],
                            80.0,
                            fontSize,
                            defaultR: 48,
                            defaultG: 56,
                            defaultB: 68,
                            forceBold: false,
                            forceItalic: false).FirstOrDefault();

                        double markerW = markerLine?.TotalWidthPt ?? 8.0;
                        double hangingIndent = Math.Max(15.0, markerW + 5.0);
                        double textX = markerX + hangingIndent;
                        double maxW = Math.Max(90.0, page.RightEdge - textX);

                        var wrappedLines = WrapInlineRunsToLines(
                            item.Runs,
                            maxW,
                            fontSize,
                            defaultR: 30,
                            defaultG: 36,
                            defaultB: 48,
                            forceBold: false,
                            forceItalic: false);

                        if (wrappedLines.Count == 0 && markerLine is not null)
                            wrappedLines = [new PdfWrappedLine([], 0.0)];

                        for (int lIdx = 0; lIdx < wrappedLines.Count; lIdx++)
                        {
                            if (allowPageBreak && page.HasBodyContent && page.CursorY - lineHeight < page.BottomMargin)
                                page = createNextPage();
                            else if (!allowPageBreak && page.CursorY - lineHeight < page.BottomMargin)
                                break;

                            double baselineY = page.CursorY - (fontSize * AscentRatio);
                            if (lIdx == 0 && markerLine is not null)
                                AppendEncodedLineRuns(page.BodyCommands, markerX, baselineY, markerLine);

                            if (wrappedLines[lIdx].SubRuns.Count > 0)
                                AppendEncodedLineRuns(page.BodyCommands, textX, baselineY, wrappedLines[lIdx]);

                            page.CursorY -= lineHeight;
                            page.HasBodyContent = true;
                        }

                        page.CursorY -= itemGap;

                        if (item.SubBlocks is { Count: > 0 })
                        {
                            double subIndent = (textX - page.LeftMargin);
                            RenderMarkdownBlocksIntoPages(
                                item.SubBlocks,
                                pages,
                                createNextPage,
                                indentOffsetPt: subIndent,
                                allowPageBreak: allowPageBreak);
                        }
                    }

                    pages[^1].CursorY -= 3.0;
                    break;
                }

                case MarkdownBlockKind.BlockQuote:
                {
                    const double fontSize = 10.0;
                    const double lineHeight = 14.0;
                    double barX = page.LeftMargin + indentOffsetPt + 3.0;
                    double textX = page.LeftMargin + indentOffsetPt + 14.0;
                    double maxW = Math.Max(90.0, page.RightEdge - textX);

                    var lines = WrapInlineRunsToLines(
                        block.Runs ?? [],
                        maxW,
                        fontSize,
                        defaultR: 62,
                        defaultG: 72,
                        defaultB: 86,
                        forceBold: false,
                        forceItalic: true);
                    if (lines.Count == 0)
                        break;

                    int idx = 0;
                    while (idx < lines.Count)
                    {
                        page = pages[^1];
                        if (allowPageBreak && page.HasBodyContent && page.CursorY - lineHeight < page.BottomMargin)
                            page = createNextPage();

                        double chunkTopY = page.CursorY;
                        int drawnInChunk = 0;
                        while (idx < lines.Count && (page.CursorY - lineHeight >= page.BottomMargin || (!page.HasBodyContent && drawnInChunk == 0)))
                        {
                            double baselineY = page.CursorY - (fontSize * AscentRatio);
                            AppendEncodedLineRuns(page.BodyCommands, textX, baselineY, lines[idx]);
                            page.CursorY -= lineHeight;
                            page.HasBodyContent = true;
                            drawnInChunk++;
                            idx++;
                        }

                        if (drawnInChunk > 0)
                        {
                            double chunkBottomY = page.CursorY + 2.0;
                            page.BodyCommands.AppendLine(string.Create(
                                CultureInfo.InvariantCulture,
                                $"q 0.51 0.28 0.35 RG 2.2 w {barX:0.##} {chunkBottomY:0.##} m {barX:0.##} {chunkTopY:0.##} l S Q"));
                        }

                        if (!allowPageBreak && idx < lines.Count)
                            break;
                    }

                    pages[^1].CursorY -= 6.0;
                    break;
                }

                case MarkdownBlockKind.CodeBlock:
                {
                    const double fontSize = 8.8;
                    const double lineHeight = 12.2;
                    const double padX = 8.0;
                    const double padY = 6.0;

                    double boxX = page.LeftMargin + indentOffsetPt;
                    double boxW = Math.Max(120.0, page.RightEdge - boxX);
                    double innerW = Math.Max(80.0, boxW - (2.0 * padX));

                    string codeText = MarkdownDocumentLayout.GetPlainText(block.Runs);
                    var rawCodeLines = codeText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                    var wrappedCodeLines = new List<PdfWrappedLine>();
                    foreach (string cl in rawCodeLines)
                    {
                        if (cl.Length == 0)
                        {
                            wrappedCodeLines.Add(new PdfWrappedLine([], 0.0));
                        }
                        else
                        {
                            var wLines = WrapInlineRunsToLines(
                                [new MarkdownInlineRun(cl, Code: true)],
                                innerW,
                                fontSize,
                                defaultR: 34,
                                defaultG: 41,
                                defaultB: 54,
                                forceBold: false,
                                forceItalic: false,
                                preserveLeadingSpaces: true);
                            if (wLines.Count == 0)
                                wrappedCodeLines.Add(new PdfWrappedLine([], 0.0));
                            else
                                wrappedCodeLines.AddRange(wLines);
                        }
                    }

                    if (wrappedCodeLines.Count == 0)
                        break;

                    int idx = 0;
                    while (idx < wrappedCodeLines.Count)
                    {
                        page = pages[^1];
                        double minChunkH = lineHeight + (2.0 * padY);
                        if (allowPageBreak && page.HasBodyContent && page.CursorY - minChunkH < page.BottomMargin)
                            page = createNextPage();

                        double availH = Math.Max(minChunkH, page.CursorY - page.BottomMargin);
                        int fitCount = Math.Max(1, (int)Math.Floor((availH - (2.0 * padY)) / lineHeight));
                        int take = Math.Min(fitCount, wrappedCodeLines.Count - idx);
                        double rectH = (take * lineHeight) + (2.0 * padY);
                        double rectBottomY = page.CursorY - rectH;

                        page.BodyCommands.AppendLine(string.Create(
                            CultureInfo.InvariantCulture,
                            $"q 0.955 0.963 0.976 rg 0.82 0.85 0.89 RG 0.6 w {boxX:0.##} {rectBottomY:0.##} {boxW:0.##} {rectH:0.##} re B Q"));

                        double lineY = page.CursorY - padY;
                        for (int k = 0; k < take; k++)
                        {
                            var cLine = wrappedCodeLines[idx + k];
                            if (cLine.SubRuns.Count > 0)
                            {
                                double baselineY = lineY - (fontSize * AscentRatio);
                                AppendEncodedLineRuns(page.BodyCommands, boxX + padX, baselineY, cLine);
                            }

                            lineY -= lineHeight;
                        }

                        page.CursorY = rectBottomY - 6.0;
                        page.HasBodyContent = true;
                        idx += take;

                        if (!allowPageBreak && idx < wrappedCodeLines.Count)
                            break;
                    }

                    break;
                }

                case MarkdownBlockKind.ThematicBreak:
                {
                    double x = page.LeftMargin + indentOffsetPt;
                    if (allowPageBreak && page.HasBodyContent && page.CursorY - 14.0 < page.BottomMargin)
                        page = createNextPage();

                    double ruleY = page.CursorY - 5.0;
                    page.BodyCommands.AppendLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"q 0.80 0.83 0.87 RG 0.8 w {x:0.##} {ruleY:0.##} m {page.RightEdge:0.##} {ruleY:0.##} l S Q"));
                    page.CursorY -= 12.0;
                    page.HasBodyContent = true;
                    break;
                }

                case MarkdownBlockKind.Table:
                {
                    RenderVectorTableBlock(block, pages, createNextPage, indentOffsetPt, allowPageBreak);
                    break;
                }
            }
        }
    }

    private static void RenderVectorTableBlock(
        MarkdownDocumentBlock block,
        List<PdfPageStreamBuilder> pages,
        Func<PdfPageStreamBuilder> createNextPage,
        double indentOffsetPt,
        bool allowPageBreak)
    {
        if (block.TableRows is not { Count: > 0 } rawRows)
            return;

        int colCount = Math.Max(
            block.ColumnAlignments?.Count ?? 0,
            rawRows.Max(static r => r.Cells.Count));
        if (colCount <= 0)
            return;

        var page = pages[^1];
        double tableX = page.LeftMargin + indentOffsetPt;
        double tableWidth = Math.Max(140.0, page.RightEdge - tableX);

        bool denseWideTable = (tableWidth / colCount) < 56.0;
        double padX = denseWideTable ? 4.0 : 6.0;
        double padY = denseWideTable ? 4.0 : 5.0;
        double fontSize = denseWideTable ? 8.2 : 9.0;
        double lineHeight = denseWideTable ? 11.0 : 12.0;

        double[] colWidths = ComputeProportionalColumnWidths(rawRows, colCount, tableWidth, padX, fontSize);
        var alignments = new MarkdownTableColumnAlignment[colCount];
        for (int c = 0; c < colCount; c++)
        {
            alignments[c] = block.ColumnAlignments is not null && c < block.ColumnAlignments.Count
                ? block.ColumnAlignments[c]
                : MarkdownTableColumnAlignment.Left;
        }

        // Pre-wrap every row & compute exact row heights
        var laidOutHeaders = new List<PdfLaidOutTableRow>();
        var laidOutBody = new List<PdfLaidOutTableRow>();

        foreach (var row in rawRows)
        {
            var cells = new List<PdfLaidOutTableCell>(colCount);
            int maxLines = 1;

            for (int c = 0; c < colCount; c++)
            {
                var cellModel = c < row.Cells.Count ? row.Cells[c] : new MarkdownTableCellModel([], row.IsHeader);
                bool isHdr = row.IsHeader || cellModel.IsHeader;
                double cellTextMaxW = Math.Max(14.0, colWidths[c] - (2.0 * padX));

                var wrapped = WrapInlineRunsToLines(
                    cellModel.Runs,
                    cellTextMaxW,
                    fontSize,
                    defaultR: isHdr ? (byte)22 : (byte)30,
                    defaultG: isHdr ? (byte)28 : (byte)36,
                    defaultB: isHdr ? (byte)38 : (byte)48,
                    forceBold: isHdr,
                    forceItalic: false);

                if (wrapped.Count > maxLines)
                    maxLines = wrapped.Count;

                cells.Add(new PdfLaidOutTableCell(wrapped, isHdr));
            }

            double rowH = (maxLines * lineHeight) + (2.0 * padY);
            var laidOutRow = new PdfLaidOutTableRow(cells, rowH, row.IsHeader);
            if (row.IsHeader)
                laidOutHeaders.Add(laidOutRow);
            else
                laidOutBody.Add(laidOutRow);
        }

        if (page.HasBodyContent)
            page.CursorY -= 3.0;

        double totalHeaderH = laidOutHeaders.Sum(static r => r.HeightPt);
        double firstBodyH = laidOutBody.Count > 0 ? laidOutBody[0].HeightPt : 0.0;

        // Avoid stranding table header at page bottom without at least the first body row
        if (allowPageBreak &&
            page.HasBodyContent &&
            page.CursorY - (totalHeaderH + firstBodyH) < page.BottomMargin &&
            (totalHeaderH + firstBodyH) <= page.PrintableHeight)
        {
            page = createNextPage();
        }

        void EmitHeaderRows(PdfPageStreamBuilder targetPage)
        {
            foreach (var hdr in laidOutHeaders)
            {
                DrawVectorTableRow(targetPage, hdr, tableX, tableWidth, colWidths, alignments, padX, padY, fontSize, lineHeight, bodyRowIndex: -1);
            }
        }

        if (laidOutHeaders.Count > 0)
        {
            EmitHeaderRows(page);
        }

        bool emittedBodyOnCurrentPage = false;
        for (int bIdx = 0; bIdx < laidOutBody.Count; bIdx++)
        {
            var bodyRow = laidOutBody[bIdx];
            page = pages[^1];

            if (page.CursorY - bodyRow.HeightPt < page.BottomMargin)
            {
                if (!allowPageBreak)
                    break;

                // Loop guard: always advance to a new page if we already emitted at least one body row on this page,
                // or if this page had prior content before the table and a fresh page gives more room.
                bool canAdvanceWithoutLoop = emittedBodyOnCurrentPage ||
                                             (page.CursorY < page.InitialBodyY - totalHeaderH - 4.0);
                if (canAdvanceWithoutLoop)
                {
                    page = createNextPage();
                    if (laidOutHeaders.Count > 0 && totalHeaderH + 24.0 < page.PrintableHeight)
                    {
                        EmitHeaderRows(page);
                    }

                    emittedBodyOnCurrentPage = false;
                }
            }

            DrawVectorTableRow(page, bodyRow, tableX, tableWidth, colWidths, alignments, padX, padY, fontSize, lineHeight, bodyRowIndex: bIdx);
            emittedBodyOnCurrentPage = true;
        }

        pages[^1].CursorY -= 8.0;
    }

    private static void DrawVectorTableRow(
        PdfPageStreamBuilder page,
        PdfLaidOutTableRow row,
        double tableX,
        double tableWidth,
        double[] colWidths,
        MarkdownTableColumnAlignment[] alignments,
        double padX,
        double padY,
        double fontSize,
        double lineHeight,
        int bodyRowIndex)
    {
        double rowTopY = page.CursorY;
        double rowBottomY = rowTopY - row.HeightPt;

        // 1. Row background fill (shaded cool slate header #EDF0F5, or subtle zebra fill on odd body rows)
        if (row.IsHeader)
        {
            page.BodyCommands.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"q 0.93 0.94 0.96 rg {tableX:0.##} {rowBottomY:0.##} {tableWidth:0.##} {row.HeightPt:0.##} re f Q"));
        }
        else if ((bodyRowIndex & 1) == 1)
        {
            page.BodyCommands.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"q 0.985 0.988 0.993 rg {tableX:0.##} {rowBottomY:0.##} {tableWidth:0.##} {row.HeightPt:0.##} re f Q"));
        }

        // 2. Crisp cell borders & multi-run styled cell text
        double cellX = tableX;
        for (int c = 0; c < colWidths.Length; c++)
        {
            double colW = colWidths[c];
            page.BodyCommands.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"q 0.75 0.78 0.82 RG 0.6 w {cellX:0.##} {rowBottomY:0.##} {colW:0.##} {row.HeightPt:0.##} re S Q"));

            var cell = row.Cells[c];
            var align = alignments[c];

            for (int lIdx = 0; lIdx < cell.Lines.Count; lIdx++)
            {
                var line = cell.Lines[lIdx];
                if (line.SubRuns.Count == 0)
                    continue;

                double lineX = align switch
                {
                    MarkdownTableColumnAlignment.Center => cellX + Math.Max(padX * 0.5, (colW - line.TotalWidthPt) * 0.5),
                    MarkdownTableColumnAlignment.Right => cellX + Math.Max(padX * 0.5, colW - padX - line.TotalWidthPt),
                    _ => cellX + padX
                };
                double baselineY = rowTopY - padY - (lIdx * lineHeight) - (fontSize * AscentRatio);
                AppendEncodedLineRuns(page.BodyCommands, lineX, baselineY, line);
            }

            cellX += colW;
        }

        page.CursorY = rowBottomY;
        page.HasBodyContent = true;
    }

    private static double[] ComputeProportionalColumnWidths(
        IReadOnlyList<MarkdownTableRowModel> rows,
        int colCount,
        double tableWidth,
        double padX,
        double fontSize)
    {
        var widths = new double[colCount];
        if (colCount == 1)
        {
            widths[0] = tableWidth;
            return widths;
        }

        double minColW = Math.Min(Math.Max(32.0, tableWidth / (colCount * 2.2)), tableWidth / colCount);
        var naturalWidths = new double[colCount];

        for (int c = 0; c < colCount; c++)
        {
            double maxNat = 24.0;
            foreach (var r in rows)
            {
                if (c >= r.Cells.Count)
                    continue;

                bool bold = r.IsHeader || r.Cells[c].IsHeader;
                double cellW = 0.0;
                foreach (var run in r.Cells[c].Runs)
                {
                    double fs = run.Code ? fontSize * 0.92 : fontSize;
                    string slot = SelectBaseFontSlot(bold || run.Bold, run.Italic, run.Code);
                    foreach (var sub in SplitTextIntoEncodedSubRuns(run.Text.Replace('\n', ' '), slot, fs, 0, 0, 0))
                        cellW += sub.WidthPt;
                }

                if (cellW > maxNat)
                    maxNat = cellW;
            }

            naturalWidths[c] = maxNat + (2.0 * padX) + 2.0;
        }

        double sumNatural = naturalWidths.Sum();
        if (sumNatural <= tableWidth)
        {
            double scale = tableWidth / Math.Max(1.0, sumNatural);
            for (int c = 0; c < colCount; c++)
                widths[c] = naturalWidths[c] * scale;
            return widths;
        }

        // Preserve compact columns at their exact natural width when smaller than average,
        // and distribute remaining space across prose-heavy columns via damped power weights.
        double avgW = tableWidth / colCount;
        var locked = new bool[colCount];
        double remainingWidth = tableWidth;
        int unlockedCount = colCount;

        for (int c = 0; c < colCount; c++)
        {
            if (naturalWidths[c] <= avgW * 0.85 && unlockedCount > 1)
            {
                double lockedW = Math.Max(minColW, naturalWidths[c]);
                widths[c] = lockedW;
                locked[c] = true;
                remainingWidth -= lockedW;
                unlockedCount--;
            }
        }

        double weightSum = 0.0;
        var weights = new double[colCount];
        for (int c = 0; c < colCount; c++)
        {
            if (locked[c]) continue;
            weights[c] = Math.Pow(Math.Clamp(naturalWidths[c], 36.0, 460.0), 0.65);
            weightSum += weights[c];
        }

        double floorPool = unlockedCount * minColW;
        double distributable = Math.Max(0.0, remainingWidth - floorPool);
        for (int c = 0; c < colCount; c++)
        {
            if (locked[c]) continue;
            widths[c] = weightSum > 0.0
                ? minColW + (distributable * (weights[c] / weightSum))
                : remainingWidth / Math.Max(1, unlockedCount);
        }

        // Normalize rounding so columns sum to exact tableWidth
        double currentSum = widths.Sum();
        if (Math.Abs(currentSum - tableWidth) > 0.001)
        {
            widths[^1] += (tableWidth - currentSum);
        }

        return widths;
    }

    private static List<PdfWrappedLine> WrapInlineRunsToLines(
        IReadOnlyList<MarkdownInlineRun> runs,
        double maxWidthPt,
        double baseFontSizePt,
        byte defaultR,
        byte defaultG,
        byte defaultB,
        bool forceBold,
        bool forceItalic,
        bool preserveLeadingSpaces = false)
    {
        var outputLines = new List<PdfWrappedLine>();
        if (runs.Count == 0)
            return outputLines;

        double safeMaxWidth = Math.Max(14.0, maxWidthPt);
        var currentLineTokens = new List<(PdfEncodedSubRun SubRun, bool IsWhitespace)>();
        double currentWidth = 0.0;

        void FlushCurrentLine(bool emitEmptyIfExplicitBreak)
        {
            // Trim trailing whitespace tokens unless preserving code spaces
            if (!preserveLeadingSpaces)
            {
                while (currentLineTokens.Count > 0 && currentLineTokens[^1].IsWhitespace)
                {
                    currentWidth -= currentLineTokens[^1].SubRun.WidthPt;
                    currentLineTokens.RemoveAt(currentLineTokens.Count - 1);
                }
            }

            if (currentLineTokens.Count == 0)
            {
                if (emitEmptyIfExplicitBreak)
                    outputLines.Add(new PdfWrappedLine([], 0.0));
                currentWidth = 0.0;
                return;
            }

            // Merge adjacent sub-runs that share identical FontSlot, FontSizePt, RGB, and Strikethrough
            var merged = new List<PdfEncodedSubRun>();
            foreach (var (sub, _) in currentLineTokens)
            {
                if (merged.Count > 0)
                {
                    var prev = merged[^1];
                    if (string.Equals(prev.FontSlot, sub.FontSlot, StringComparison.Ordinal) &&
                        Math.Abs(prev.FontSizePt - sub.FontSizePt) < 0.01 &&
                        prev.R == sub.R && prev.G == sub.G && prev.B == sub.B &&
                        prev.Strikethrough == sub.Strikethrough)
                    {
                        byte[] combinedBytes = new byte[prev.EncodedBytes.Length + sub.EncodedBytes.Length];
                        Buffer.BlockCopy(prev.EncodedBytes, 0, combinedBytes, 0, prev.EncodedBytes.Length);
                        Buffer.BlockCopy(sub.EncodedBytes, 0, combinedBytes, prev.EncodedBytes.Length, sub.EncodedBytes.Length);
                        merged[^1] = prev with
                        {
                            EncodedBytes = combinedBytes,
                            UnicodeText = prev.UnicodeText + sub.UnicodeText,
                            WidthPt = prev.WidthPt + sub.WidthPt
                        };
                        continue;
                    }
                }

                merged.Add(sub);
            }

            double finalW = merged.Sum(static m => m.WidthPt);
            outputLines.Add(new PdfWrappedLine(merged, finalW));
            currentLineTokens.Clear();
            currentWidth = 0.0;
        }

        void AppendSubRunsWithWrapping(string fragment, string baseSlot, double fs, byte r, byte g, byte b, bool strike, bool isWs)
        {
            if (isWs && currentLineTokens.Count == 0 && !preserveLeadingSpaces)
                return;

            var subRuns = SplitTextIntoEncodedSubRuns(fragment, baseSlot, fs, r, g, b, strike);
            if (subRuns.Count == 0)
                return;

            double fragWidth = subRuns.Sum(static s => s.WidthPt);
            if (currentWidth + fragWidth <= safeMaxWidth + 0.01)
            {
                foreach (var sr in subRuns)
                    currentLineTokens.Add((sr, isWs));
                currentWidth += fragWidth;
                return;
            }

            if (isWs)
            {
                FlushCurrentLine(emitEmptyIfExplicitBreak: false);
                return;
            }

            if (fragWidth <= safeMaxWidth + 0.01)
            {
                FlushCurrentLine(emitEmptyIfExplicitBreak: false);
                foreach (var sr in subRuns)
                    currentLineTokens.Add((sr, false));
                currentWidth += fragWidth;
                return;
            }

            // Single unbroken token exceeds safeMaxWidth: break character-by-character so it never overflows cell/margin
            if (currentLineTokens.Count > 0)
                FlushCurrentLine(emitEmptyIfExplicitBreak: false);

            string cleanChars = PreprocessUnicodeForPdf(fragment);
            var sliceBuilder = new StringBuilder();
            double sliceW = 0.0;

            foreach (char ch in cleanChars)
            {
                var chSub = SplitTextIntoEncodedSubRuns(ch.ToString(), baseSlot, fs, r, g, b, strike);
                if (chSub.Count == 0)
                    continue;
                double chW = chSub.Sum(static s => s.WidthPt);

                if (sliceBuilder.Length > 0 && sliceW + chW > safeMaxWidth + 0.01)
                {
                    foreach (var sr in SplitTextIntoEncodedSubRuns(sliceBuilder.ToString(), baseSlot, fs, r, g, b, strike))
                        currentLineTokens.Add((sr, false));
                    currentWidth = sliceW;
                    FlushCurrentLine(emitEmptyIfExplicitBreak: false);
                    sliceBuilder.Clear();
                    sliceW = 0.0;
                }

                sliceBuilder.Append(ch);
                sliceW += chW;
            }

            if (sliceBuilder.Length > 0)
            {
                foreach (var sr in SplitTextIntoEncodedSubRuns(sliceBuilder.ToString(), baseSlot, fs, r, g, b, strike))
                    currentLineTokens.Add((sr, false));
                currentWidth = sliceW;
            }
        }

        foreach (var run in runs)
        {
            if (string.IsNullOrEmpty(run.Text))
                continue;

            bool bold = forceBold || run.Bold;
            bool italic = forceItalic || run.Italic;
            double fs = run.Code ? Math.Max(7.5, baseFontSizePt * 0.92) : baseFontSizePt;
            string slot = SelectBaseFontSlot(bold, italic, run.Code);

            byte r = defaultR, g = defaultG, b = defaultB;
            if (run.Code && !forceBold)
            {
                r = 110; g = 43; b = 66;
            }
            else if (!string.IsNullOrWhiteSpace(run.LinkUrl))
            {
                r = 26; g = 86; b = 219;
            }

            string normalized = run.Text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            string[] hardParts = normalized.Split('\n');
            for (int hp = 0; hp < hardParts.Length; hp++)
            {
                if (hp > 0)
                    FlushCurrentLine(emitEmptyIfExplicitBreak: true);

                string seg = hardParts[hp];
                int p = 0;
                while (p < seg.Length)
                {
                    bool ws = seg[p] is ' ' or '\t';
                    int start = p++;
                    while (p < seg.Length && (seg[p] is ' ' or '\t') == ws)
                        p++;

                    string token = seg[start..p];
                    if (!ws)
                    {
                        // Also allow clean wrapping right after '/' or '-' in long hyphenated/slash tokens if needed
                        int slashOrHyphen = token.Length > 14 ? token.IndexOfAny(['/', '-'], 1) : -1;
                        if (slashOrHyphen > 0 && slashOrHyphen < token.Length - 1)
                        {
                            int cur = 0;
                            while (cur < token.Length)
                            {
                                int brk = token.IndexOfAny(['/', '-'], cur);
                                if (brk < 0 || brk == token.Length - 1)
                                {
                                    AppendSubRunsWithWrapping(token[cur..], slot, fs, r, g, b, run.Strikethrough, false);
                                    break;
                                }

                                AppendSubRunsWithWrapping(token[cur..(brk + 1)], slot, fs, r, g, b, run.Strikethrough, false);
                                cur = brk + 1;
                            }

                            continue;
                        }
                    }

                    AppendSubRunsWithWrapping(token, slot, fs, r, g, b, run.Strikethrough, ws);
                }
            }
        }

        if (currentLineTokens.Count > 0)
            FlushCurrentLine(emitEmptyIfExplicitBreak: false);

        return outputLines;
    }

    private static void AppendEncodedLineRuns(StringBuilder sb, double startX, double baselineY, PdfWrappedLine line)
    {
        double curX = startX;
        foreach (var sub in line.SubRuns)
        {
            if (sub.EncodedBytes.Length == 0)
                continue;

            double r01 = sub.R / 255.0;
            double g01 = sub.G / 255.0;
            double b01 = sub.B / 255.0;
            string escaped = EscapePdfBytesLiteral(sub.EncodedBytes);
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"BT {sub.FontSlot} {sub.FontSizePt:0.##} Tf {r01:0.###} {g01:0.###} {b01:0.###} rg 1 0 0 1 {curX:0.##} {baselineY:0.##} Tm ({escaped}) Tj ET"));

            if (sub.Strikethrough && sub.WidthPt > 0.5)
            {
                double strikeY = baselineY + (sub.FontSizePt * 0.28);
                sb.AppendLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"q {r01:0.###} {g01:0.###} {b01:0.###} RG 0.65 w {curX:0.##} {strikeY:0.##} m {curX + sub.WidthPt:0.##} {strikeY:0.##} l S Q"));
            }

            curX += sub.WidthPt;
        }
    }

    private static byte[] SerializePdfDocument(IReadOnlyList<EditablePdfPage> pages)
    {
        // Object layout:
        // 1 = Catalog
        // 2 = Pages
        // 3 = Font Helvetica (/F1)
        // 4 = Font Helvetica-Bold (/F2)
        // 5 = Font Courier (/F3)
        // 6 = Font Helvetica-Oblique (/F4)
        // 7 = Font Symbol (/F5 — intrinsic symbolic encoding, NEVER /WinAnsiEncoding)
        // 8 = Font Helvetica-BoldOblique (/F6)
        // Next: per-page ContentStream object, Annot objects, Page object
        int nextObjId = 9;
        var pageObjIds = new List<int>(pages.Count);
        var scheduledObjects = new List<(int ObjId, Action<Stream> WriteBody)>();

        foreach (var page in pages)
        {
            int contentObjId = nextObjId++;
            byte[] streamPayload = page.RawCompressedStream;
            bool flate = page.IsFlateCompressed;

            scheduledObjects.Add((contentObjId, s =>
            {
                string filterClause = flate ? " /Filter /FlateDecode" : "";
                WriteAscii(s, $"<< /Length {streamPayload.Length}{filterClause} >>\nstream\n");
                s.Write(streamPayload, 0, streamPayload.Length);
                WriteAscii(s, "\nendstream\n");
            }));

            var annotObjIds = new List<int>(page.Annotations.Count);
            foreach (var ann in page.Annotations)
            {
                int annId = nextObjId++;
                annotObjIds.Add(annId);
                var capturedAnn = ann;
                scheduledObjects.Add((annId, s =>
                {
                    double x1 = capturedAnn.X;
                    double y1 = capturedAnn.Y;
                    double x2 = capturedAnn.X + Math.Max(16.0, capturedAnn.Width);
                    double y2 = capturedAnn.Y + Math.Max(14.0, capturedAnn.Height);
                    string subtype = string.Equals(capturedAnn.Subtype, "Highlight", StringComparison.OrdinalIgnoreCase)
                        ? "Highlight"
                        : "Text";
                    string escapedContents = EscapePdfLiteral(EncodeWinAnsiOrCleanAscii(capturedAnn.Contents ?? ""));
                    string escapedAuthor = EscapePdfLiteral(EncodeWinAnsiOrCleanAscii(capturedAnn.Author ?? "Kittex"));
                    WriteAscii(s, string.Create(
                        CultureInfo.InvariantCulture,
                        $"<< /Type /Annot /Subtype /{subtype} /Rect [{x1:0.##} {y1:0.##} {x2:0.##} {y2:0.##}] /Contents ({escapedContents}) /T ({escapedAuthor}) /M (D:20261204100000Z) >>\n"));
                }));
            }

            int pageObjId = nextObjId++;
            pageObjIds.Add(pageObjId);
            double w = page.WidthPt;
            double h = page.HeightPt;
            scheduledObjects.Add((pageObjId, s =>
            {
                string annotsClause = annotObjIds.Count > 0
                    ? $" /Annots [ {string.Join(' ', annotObjIds.Select(static id => $"{id} 0 R"))} ]"
                    : "";
                WriteAscii(s, string.Create(
                    CultureInfo.InvariantCulture,
                    $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {w:0.##} {h:0.##}] /Resources << /Font << /F1 3 0 R /F2 4 0 R /F3 5 0 R /F4 6 0 R /F5 7 0 R /F6 8 0 R >> >> /Contents {contentObjId} 0 R{annotsClause} >>\n"));
            }));
        }

        int totalObjectSlots = nextObjId; // 0 .. nextObjId - 1
        var offsets = new long[totalObjectSlots];

        using var ms = new MemoryStream();
        WriteAscii(ms, "%PDF-1.7\n");
        ms.Write([0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A]);

        void WriteIndirect(int id, Action<Stream> writer)
        {
            offsets[id] = ms.Position;
            WriteAscii(ms, $"{id} 0 obj\n");
            writer(ms);
            WriteAscii(ms, "endobj\n");
        }

        WriteIndirect(1, s => WriteAscii(s, "<< /Type /Catalog /Pages 2 0 R >>\n"));
        WriteIndirect(2, s =>
        {
            string kids = string.Join(' ', pageObjIds.Select(static id => $"{id} 0 R"));
            WriteAscii(s, $"<< /Type /Pages /Kids [ {kids} ] /Count {pageObjIds.Count} >>\n");
        });
        WriteIndirect(3, s => WriteAscii(s, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\n"));
        WriteIndirect(4, s => WriteAscii(s, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>\n"));
        WriteIndirect(5, s => WriteAscii(s, "<< /Type /Font /Subtype /Type1 /BaseFont /Courier /Encoding /WinAnsiEncoding >>\n"));
        WriteIndirect(6, s => WriteAscii(s, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Oblique /Encoding /WinAnsiEncoding >>\n"));
        WriteIndirect(7, s => WriteAscii(s, "<< /Type /Font /Subtype /Type1 /BaseFont /Symbol >>\n"));
        WriteIndirect(8, s => WriteAscii(s, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-BoldOblique /Encoding /WinAnsiEncoding >>\n"));

        foreach (var (objId, writer) in scheduledObjects.OrderBy(static o => o.ObjId))
        {
            WriteIndirect(objId, writer);
        }

        long xrefOffset = ms.Position;
        WriteAscii(ms, $"xref\n0 {totalObjectSlots}\n");
        WriteAscii(ms, "0000000000 65535 f \n");
        for (int id = 1; id < totalObjectSlots; id++)
        {
            WriteAscii(ms, string.Create(CultureInfo.InvariantCulture, $"{offsets[id]:0000000000} 00000 n \n"));
        }

        WriteAscii(ms, $"trailer\n<< /Size {totalObjectSlots} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
        return ms.ToArray();
    }

    // ==================== Internal PDF Parser for Ingestion & Revision ====================

    private sealed class ParsedPdfDocument
    {
        public string Version { get; init; } = "1.7";
        public bool IsEncrypted { get; init; }
        public List<EditablePdfPage> Pages { get; init; } = [];
    }

    private sealed class EditablePdfPage
    {
        public double WidthPt { get; init; } = DefaultPageWidthPt;
        public double HeightPt { get; init; } = DefaultPageHeightPt;
        public byte[] RawCompressedStream { get; set; } = [];
        public bool IsFlateCompressed { get; set; }
        public string DecompressedStream { get; set; } = "";
        public bool HasCidFont { get; init; }
        public bool HasUnparsedImageXObject { get; init; }
        public Dictionary<string, string> FontBaseNames { get; init; } = CreateDefaultFontBaseNames();
        public List<PdfPositionedRun> Runs { get; init; } = [];
        public List<PdfLineStroke> Strokes { get; init; } = [];
        public List<PdfVectorRect> VectorRects { get; init; } = [];
        public List<PdfVectorLine> VectorLines { get; init; } = [];
        public List<PdfVectorTextRun> VectorTextRuns { get; init; } = [];
        public List<PdfAnnotationSpec> Annotations { get; init; } = [];
        public string ExtractedText { get; init; } = "";

        public EditablePdfPage Clone() => new()
        {
            WidthPt = WidthPt,
            HeightPt = HeightPt,
            RawCompressedStream = RawCompressedStream.ToArray(),
            IsFlateCompressed = IsFlateCompressed,
            DecompressedStream = DecompressedStream,
            HasCidFont = HasCidFont,
            HasUnparsedImageXObject = HasUnparsedImageXObject,
            FontBaseNames = new Dictionary<string, string>(FontBaseNames, StringComparer.Ordinal),
            Runs = Runs.ToList(),
            Strokes = Strokes.ToList(),
            VectorRects = VectorRects.ToList(),
            VectorLines = VectorLines.ToList(),
            VectorTextRuns = VectorTextRuns.ToList(),
            Annotations = Annotations.ToList(),
            ExtractedText = ExtractedText
        };
    }

    private static ParsedPdfDocument ParsePdfInternal(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 8 || !bytes[..5].SequenceEqual("%PDF-"u8))
            throw new WorkspaceValidationException("invalid_pdf", "Input does not start with a valid %PDF- header.");

        string rawLatin1 = Latin1.GetString(bytes);
        string version = rawLatin1.Length >= 8 ? rawLatin1.Substring(5, 3).Trim() : "1.7";

        bool isEncrypted = rawLatin1.Contains("/Encrypt", StringComparison.Ordinal);
        var objects = ExtractIndirectObjects(bytes, rawLatin1);

        // Locate Catalog -> Pages root, or collect /Type /Page objects in order
        var orderedPageObjects = new List<(int ObjId, string DictText, double InheritedW, double InheritedH)>();
        int? rootId = TryFindTrailerRootId(rawLatin1);
        if (rootId.HasValue && objects.TryGetValue(rootId.Value, out var catalogObj))
        {
            int? pagesId = TryReadIndirectRef(catalogObj.DictOrBody, "/Pages");
            if (pagesId.HasValue)
            {
                var visited = new HashSet<int>();
                CollectPageObjectsRecursive(pagesId.Value, DefaultPageWidthPt, DefaultPageHeightPt, objects, visited, orderedPageObjects);
            }
        }

        if (orderedPageObjects.Count == 0)
        {
            foreach (var kv in objects.OrderBy(static k => k.Key))
            {
                if (IsDictionaryOfType(kv.Value.DictOrBody, "Page"))
                    orderedPageObjects.Add((kv.Key, kv.Value.DictOrBody, DefaultPageWidthPt, DefaultPageHeightPt));
            }
        }

        bool globalCid = rawLatin1.Contains("/Identity-H", StringComparison.Ordinal) ||
                         rawLatin1.Contains("/CIDFontType", StringComparison.Ordinal);

        var parsedPages = new List<EditablePdfPage>(orderedPageObjects.Count);
        int pageCounter = 0;
        foreach (var (_, pageDict, inhW, inhH) in orderedPageObjects)
        {
            pageCounter++;
            var (w, h) = ReadMediaBox(pageDict, inhW, inhH);

            var (fontBaseMap, resHasCid, resHasImageXObj) = ExtractPageResourceInfo(pageDict, objects);
            bool pageHasCid = globalCid || resHasCid;

            var contentObjIds = ReadObjectRefListOrSingle(pageDict, "/Contents");
            var decompressedBuilder = new StringBuilder();
            byte[] preservedRaw = [];
            bool preservedFlate = false;

            foreach (int cId in contentObjIds)
            {
                if (!objects.TryGetValue(cId, out var cObj) || cObj.StreamBytes is null)
                    continue;

                bool isFlate = cObj.DictOrBody.Contains("/FlateDecode", StringComparison.Ordinal);
                if (contentObjIds.Count == 1)
                {
                    preservedRaw = cObj.StreamBytes;
                    preservedFlate = isFlate;
                }

                byte[] decodedBytes = isFlate ? DecompressFlate(cObj.StreamBytes) : cObj.StreamBytes;
                if (decompressedBuilder.Length > 0)
                    decompressedBuilder.Append('\n');
                decompressedBuilder.Append(Latin1.GetString(decodedBytes));
            }

            string decompressed = decompressedBuilder.ToString();
            if (preservedRaw.Length == 0 && decompressed.Length > 0)
            {
                preservedRaw = CompressFlate(Latin1.GetBytes(decompressed));
                preservedFlate = true;
            }

            var streamParsed = ParseContentStreamOperators(decompressed, h, fontBaseMap);
            var annots = ExtractPageAnnotations(pageDict, pageCounter, objects);
            bool unparsedImage = streamParsed.HasInlineImage || (resHasImageXObj && streamParsed.HasXObjectDo);

            parsedPages.Add(new EditablePdfPage
            {
                WidthPt = w,
                HeightPt = h,
                RawCompressedStream = preservedRaw,
                IsFlateCompressed = preservedFlate,
                DecompressedStream = decompressed,
                HasCidFont = pageHasCid,
                HasUnparsedImageXObject = unparsedImage,
                FontBaseNames = fontBaseMap,
                Runs = streamParsed.Runs,
                Strokes = streamParsed.Strokes,
                VectorRects = streamParsed.VectorRects,
                VectorLines = streamParsed.VectorLines,
                VectorTextRuns = streamParsed.VectorTextRuns,
                Annotations = annots,
                ExtractedText = streamParsed.ExtractedText
            });
        }

        return new ParsedPdfDocument
        {
            Version = version,
            IsEncrypted = isEncrypted,
            Pages = parsedPages
        };
    }

    private static Dictionary<string, string> CreateDefaultFontBaseNames() =>
        new(StringComparer.Ordinal)
        {
            ["/F1"] = "Helvetica",
            ["/F2"] = "Helvetica-Bold",
            ["/F3"] = "Courier",
            ["/F4"] = "Helvetica-Oblique",
            ["/F5"] = "Symbol",
            ["/F6"] = "Helvetica-BoldOblique"
        };

    private static (Dictionary<string, string> FontBaseNames, bool HasCid, bool HasImageXObject) ExtractPageResourceInfo(
        string pageDict,
        Dictionary<int, RawPdfObject> objects)
    {
        var fontMap = CreateDefaultFontBaseNames();

        string resourcesDict = "";
        if (TryReadIndirectRef(pageDict, "/Resources") is int resId && objects.TryGetValue(resId, out var resObj))
        {
            resourcesDict = resObj.DictOrBody;
        }
        else
        {
            resourcesDict = ReadInlineSubDictionary(pageDict, "/Resources") ?? "";
        }

        if (string.IsNullOrWhiteSpace(resourcesDict))
            return (fontMap, false, false);

        bool hasCid = resourcesDict.Contains("/Identity-H", StringComparison.Ordinal) ||
                      resourcesDict.Contains("/CIDFontType", StringComparison.Ordinal);
        bool hasImg = resourcesDict.Contains("/Subtype /Image", StringComparison.Ordinal) ||
                      resourcesDict.Contains("/Subtype/Image", StringComparison.Ordinal);

        // Resolve /Font dictionary (inline or indirect)
        string fontDict = "";
        if (TryReadIndirectRef(resourcesDict, "/Font") is int fontDictId && objects.TryGetValue(fontDictId, out var fontDictObj))
        {
            fontDict = fontDictObj.DictOrBody;
        }
        else
        {
            fontDict = ReadInlineSubDictionary(resourcesDict, "/Font") ?? "";
        }

        if (!string.IsNullOrWhiteSpace(fontDict))
        {
            ParseFontEntriesFromDict(fontDict, objects, fontMap, ref hasCid);
        }

        // Resolve /XObject dictionary for /Subtype /Image if not already detected inline
        if (!hasImg)
        {
            string xObjDict = "";
            if (TryReadIndirectRef(resourcesDict, "/XObject") is int xId && objects.TryGetValue(xId, out var xObj))
                xObjDict = xObj.DictOrBody;
            else
                xObjDict = ReadInlineSubDictionary(resourcesDict, "/XObject") ?? "";

            if (!string.IsNullOrWhiteSpace(xObjDict))
            {
                foreach (int refId in ScanAllIndirectRefIds(xObjDict))
                {
                    if (objects.TryGetValue(refId, out var xo) &&
                        string.Equals(ReadNameProperty(xo.DictOrBody, "/Subtype"), "Image", StringComparison.Ordinal))
                    {
                        hasImg = true;
                        break;
                    }
                }
            }
        }

        return (fontMap, hasCid, hasImg);
    }

    private static void ParseFontEntriesFromDict(
        string fontDict,
        Dictionary<int, RawPdfObject> objects,
        Dictionary<string, string> sink,
        ref bool hasCid)
    {
        int i = 0;
        while (i < fontDict.Length)
        {
            if (fontDict[i] != '/')
            {
                i++;
                continue;
            }

            int nameStart = i++;
            while (i < fontDict.Length && !IsPdfTokenBoundary(fontDict[i]))
                i++;
            string fontKey = fontDict[nameStart..i];
            if (fontKey is "/Type" or "/Subtype" or "/BaseFont" or "/Encoding")
                continue;

            while (i < fontDict.Length && char.IsWhiteSpace(fontDict[i]))
                i++;

            if (i < fontDict.Length && char.IsAsciiDigit(fontDict[i]))
            {
                int idStart = i;
                while (i < fontDict.Length && char.IsAsciiDigit(fontDict[i]))
                    i++;
                if (int.TryParse(fontDict.AsSpan(idStart, i - idStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fObjId) &&
                    objects.TryGetValue(fObjId, out var fObj))
                {
                    if (fObj.DictOrBody.Contains("/Identity-H", StringComparison.Ordinal) ||
                        fObj.DictOrBody.Contains("/CIDFontType", StringComparison.Ordinal))
                    {
                        hasCid = true;
                    }

                    string? baseFont = ReadNameProperty(fObj.DictOrBody, "/BaseFont");
                    if (!string.IsNullOrWhiteSpace(baseFont))
                        sink[fontKey] = baseFont;
                }
            }
            else if (i + 1 < fontDict.Length && fontDict[i] == '<' && fontDict[i + 1] == '<')
            {
                string inlineFont = ExtractBalancedDict(fontDict, ref i);
                if (inlineFont.Contains("/Identity-H", StringComparison.Ordinal) ||
                    inlineFont.Contains("/CIDFontType", StringComparison.Ordinal))
                {
                    hasCid = true;
                }

                string? baseFont = ReadNameProperty(inlineFont, "/BaseFont");
                if (!string.IsNullOrWhiteSpace(baseFont))
                    sink[fontKey] = baseFont;
            }
        }
    }

    private static string? ReadInlineSubDictionary(string dict, string key)
    {
        int p = FindPdfDictKeyValueStart(dict, key);
        if (p < 0 || p + 1 >= dict.Length || dict[p] != '<' || dict[p + 1] != '<')
            return null;
        return ExtractBalancedDict(dict, ref p);
    }

    private static string ExtractBalancedDict(string text, ref int pos)
    {
        int start = pos;
        int depth = 0;
        while (pos < text.Length)
        {
            if (text[pos] == '(')
            {
                _ = ReadPdfParenthesizedToken(text, ref pos);
                continue;
            }

            if (pos + 1 < text.Length && text[pos] == '<' && text[pos + 1] == '<')
            {
                depth++;
                pos += 2;
                continue;
            }

            if (pos + 1 < text.Length && text[pos] == '>' && text[pos + 1] == '>')
            {
                depth--;
                pos += 2;
                if (depth <= 0)
                    break;
                continue;
            }

            pos++;
        }

        return text[start..pos];
    }

    private static List<int> ScanAllIndirectRefIds(string text)
    {
        var ids = new List<int>();
        string[] toks = text.Split([' ', '\r', '\n', '\t', '<', '>', '[', ']'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 2 < toks.Length; i++)
        {
            if (toks[i + 2] == "R" && int.TryParse(toks[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
            {
                ids.Add(id);
                i += 2;
            }
        }

        return ids;
    }

    private sealed record RawPdfObject(int Id, string DictOrBody, byte[]? StreamBytes);

    private static Dictionary<int, RawPdfObject> ExtractIndirectObjects(ReadOnlySpan<byte> bytes, string latin1Text)
    {
        var map = new Dictionary<int, RawPdfObject>();
        int searchPos = 0;
        while (searchPos < latin1Text.Length)
        {
            int objTag = latin1Text.IndexOf(" 0 obj", searchPos, StringComparison.Ordinal);
            if (objTag < 0)
                break;

            int numStart = objTag - 1;
            while (numStart >= 0 && char.IsAsciiDigit(latin1Text[numStart]))
                numStart--;
            numStart++;

            if (numStart < objTag &&
                (numStart == 0 || !char.IsAsciiLetterOrDigit(latin1Text[numStart - 1])) &&
                int.TryParse(latin1Text.AsSpan(numStart, objTag - numStart), NumberStyles.Integer, CultureInfo.InvariantCulture, out int objId))
            {
                int bodyStart = objTag + " 0 obj".Length;
                while (bodyStart < latin1Text.Length && (latin1Text[bodyStart] == '\r' || latin1Text[bodyStart] == '\n' || latin1Text[bodyStart] == ' '))
                    bodyStart++;

                int endObj = latin1Text.IndexOf("endobj", bodyStart, StringComparison.Ordinal);
                if (endObj < 0)
                    break;

                int streamKeyword = FindStreamKeywordInObject(latin1Text, bodyStart, endObj);
                if (streamKeyword >= 0)
                {
                    string dictText = latin1Text[bodyStart..streamKeyword];
                    int dataStart = streamKeyword + "stream".Length;
                    if (dataStart < bytes.Length && bytes[dataStart] == '\r')
                        dataStart++;
                    if (dataStart < bytes.Length && bytes[dataStart] == '\n')
                        dataStart++;

                    int declaredLen = TryReadIntProperty(dictText, "/Length") ?? -1;
                    int endStream = latin1Text.IndexOf("endstream", dataStart, StringComparison.Ordinal);
                    int dataEnd;
                    if (declaredLen >= 0 && dataStart + declaredLen <= endObj)
                    {
                        dataEnd = dataStart + declaredLen;
                    }
                    else if (endStream >= dataStart)
                    {
                        dataEnd = endStream;
                        if (dataEnd > dataStart && bytes[dataEnd - 1] == '\n') dataEnd--;
                        if (dataEnd > dataStart && bytes[dataEnd - 1] == '\r') dataEnd--;
                    }
                    else
                    {
                        dataEnd = dataStart;
                    }

                    byte[] streamBytes = dataEnd > dataStart ? bytes.Slice(dataStart, dataEnd - dataStart).ToArray() : [];
                    map[objId] = new RawPdfObject(objId, dictText, streamBytes);
                }
                else
                {
                    map[objId] = new RawPdfObject(objId, latin1Text[bodyStart..endObj], null);
                }

                searchPos = endObj + "endobj".Length;
            }
            else
            {
                searchPos = objTag + 6;
            }
        }

        return map;
    }

    private static int FindStreamKeywordInObject(string latin1, int start, int endObj)
    {
        int dictClose = latin1.IndexOf(">>", start, StringComparison.Ordinal);
        if (dictClose < 0 || dictClose >= endObj)
            return -1;

        int pos = dictClose + 2;
        while (pos < endObj && char.IsWhiteSpace(latin1[pos]))
            pos++;

        if (pos + 6 <= endObj && latin1.AsSpan(pos, 6).SequenceEqual("stream"))
            return pos;

        return -1;
    }

    private static void CollectPageObjectsRecursive(
        int nodeId,
        double inheritedW,
        double inheritedH,
        Dictionary<int, RawPdfObject> objects,
        HashSet<int> visited,
        List<(int ObjId, string DictText, double W, double H)> sink)
    {
        if (!visited.Add(nodeId) || !objects.TryGetValue(nodeId, out var obj))
            return;

        var (w, h) = ReadMediaBox(obj.DictOrBody, inheritedW, inheritedH);
        if (IsDictionaryOfType(obj.DictOrBody, "Pages"))
        {
            foreach (int kidId in ReadObjectRefListOrSingle(obj.DictOrBody, "/Kids"))
            {
                CollectPageObjectsRecursive(kidId, w, h, objects, visited, sink);
            }
        }
        else if (IsDictionaryOfType(obj.DictOrBody, "Page"))
        {
            sink.Add((nodeId, obj.DictOrBody, w, h));
        }
    }

    private static bool IsDictionaryOfType(string dict, string expectedType)
    {
        int idx = 0;
        while ((idx = dict.IndexOf("/Type", idx, StringComparison.Ordinal)) >= 0)
        {
            int p = idx + 5;
            while (p < dict.Length && char.IsWhiteSpace(dict[p])) p++;
            if (p < dict.Length && dict[p] == '/')
            {
                p++;
                int start = p;
                while (p < dict.Length && char.IsAsciiLetter(dict[p])) p++;
                string token = dict[start..p];
                if (string.Equals(token, expectedType, StringComparison.Ordinal))
                    return true;
            }

            idx = p;
        }

        return false;
    }

    private static List<PdfAnnotationSpec> ExtractPageAnnotations(
        string pageDict,
        int pageNumber,
        Dictionary<int, RawPdfObject> objects)
    {
        var list = new List<PdfAnnotationSpec>();
        int annIdx = pageDict.IndexOf("/Annots", StringComparison.Ordinal);
        if (annIdx < 0)
            return list;

        foreach (int refId in ReadObjectRefListOrSingle(pageDict, "/Annots"))
        {
            if (objects.TryGetValue(refId, out var annObj))
            {
                if (TryParseAnnotDictionary(annObj.DictOrBody, pageNumber, out var spec))
                    list.Add(spec);
            }
        }

        // Also support inline annotation dictionaries inside /Annots [ << ... >> ]
        int bracketOpen = pageDict.IndexOf('[', annIdx);
        int bracketClose = bracketOpen >= 0 ? pageDict.IndexOf(']', bracketOpen) : -1;
        if (bracketOpen >= 0 && bracketClose > bracketOpen)
        {
            string inner = pageDict[(bracketOpen + 1)..bracketClose];
            int inlineStart = 0;
            while ((inlineStart = inner.IndexOf("<<", inlineStart, StringComparison.Ordinal)) >= 0)
            {
                int inlineEnd = inner.IndexOf(">>", inlineStart + 2, StringComparison.Ordinal);
                if (inlineEnd < 0) break;
                string inlineDict = inner[inlineStart..(inlineEnd + 2)];
                if (TryParseAnnotDictionary(inlineDict, pageNumber, out var spec))
                    list.Add(spec);
                inlineStart = inlineEnd + 2;
            }
        }

        return list;
    }

    private static bool TryParseAnnotDictionary(string dict, int pageNumber, out PdfAnnotationSpec spec)
    {
        spec = default!;
        if (!dict.Contains("/Subtype", StringComparison.Ordinal) && !dict.Contains("/Rect", StringComparison.Ordinal))
            return false;

        string subtype = ReadNameProperty(dict, "/Subtype") ?? "Text";
        if (string.Equals(subtype, "Link", StringComparison.OrdinalIgnoreCase))
            return false;

        var rectNums = ReadNumberArray(dict, "/Rect");
        double x = rectNums.Count >= 1 ? rectNums[0] : 72;
        double y = rectNums.Count >= 2 ? rectNums[1] : 680;
        double w = rectNums.Count >= 4 ? Math.Max(1.0, Math.Abs(rectNums[2] - rectNums[0])) : 180;
        double h = rectNums.Count >= 4 ? Math.Max(1.0, Math.Abs(rectNums[3] - rectNums[1])) : 28;
        if (rectNums.Count >= 4)
        {
            x = Math.Min(rectNums[0], rectNums[2]);
            y = Math.Min(rectNums[1], rectNums[3]);
        }

        string contents = ReadPdfStringProperty(dict, "/Contents") ?? "";
        string author = ReadPdfStringProperty(dict, "/T") ?? "User";
        spec = new PdfAnnotationSpec(pageNumber, contents, author, subtype, x, y, w, h);
        return true;
    }

    private readonly record struct PdfGraphicsState(
        byte FillR,
        byte FillG,
        byte FillB,
        byte StrokeR,
        byte StrokeG,
        byte StrokeB,
        double LineWidth);

    private sealed record ParsedPdfContentStream(
        List<PdfPositionedRun> Runs,
        List<PdfLineStroke> Strokes,
        List<PdfVectorRect> VectorRects,
        List<PdfVectorLine> VectorLines,
        List<PdfVectorTextRun> VectorTextRuns,
        string ExtractedText,
        bool HasXObjectDo,
        bool HasInlineImage);

    private static (bool IsSymbol, bool IsBold, bool IsItalic, bool IsMono, string MetricSlot) ResolvePdfFontTraits(
        string fontKey,
        IReadOnlyDictionary<string, string>? pageFontBaseNames)
    {
        string baseFont = "";
        bool hasMapped = false;
        if (pageFontBaseNames is not null &&
            pageFontBaseNames.TryGetValue(fontKey, out string? mapped) &&
            !string.IsNullOrWhiteSpace(mapped))
        {
            baseFont = mapped;
            hasMapped = true;
        }

        bool isSymbol = hasMapped
            ? baseFont.Contains("Symbol", StringComparison.OrdinalIgnoreCase)
            : string.Equals(fontKey, "/F5", StringComparison.OrdinalIgnoreCase);
        bool isMono = hasMapped
            ? (baseFont.Contains("Courier", StringComparison.OrdinalIgnoreCase) ||
               baseFont.Contains("Mono", StringComparison.OrdinalIgnoreCase))
            : string.Equals(fontKey, "/F3", StringComparison.OrdinalIgnoreCase);
        bool isBold = hasMapped
            ? baseFont.Contains("Bold", StringComparison.OrdinalIgnoreCase)
            : (string.Equals(fontKey, "/F2", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fontKey, "/F6", StringComparison.OrdinalIgnoreCase));
        bool isItalic = hasMapped
            ? (baseFont.Contains("Oblique", StringComparison.OrdinalIgnoreCase) ||
               baseFont.Contains("Italic", StringComparison.OrdinalIgnoreCase))
            : (string.Equals(fontKey, "/F4", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(fontKey, "/F6", StringComparison.OrdinalIgnoreCase));

        string metricSlot = isSymbol ? "/F5" : SelectBaseFontSlot(isBold, isItalic, isMono);
        return (isSymbol, isBold, isItalic, isMono, metricSlot);
    }

    private static ParsedPdfContentStream ParseContentStreamOperators(
        string stream,
        double pageHeightPt,
        IReadOnlyDictionary<string, string>? pageFontBaseNames = null)
    {
        var runs = new List<PdfPositionedRun>();
        var strokes = new List<PdfLineStroke>();
        var vectorRects = new List<PdfVectorRect>();
        var vectorLines = new List<PdfVectorLine>();
        var vectorTextRuns = new List<PdfVectorTextRun>();
        if (string.IsNullOrWhiteSpace(stream))
            return new ParsedPdfContentStream(runs, strokes, vectorRects, vectorLines, vectorTextRuns, "", false, false);

        string currentFont = "/F1";
        double currentFontSize = 11.0;
        double textMatrixScaleY = 1.0;
        double lineMatrixX = 54.0;
        double lineMatrixY = 720.0;
        double textX = 54.0;
        double textY = 720.0;
        double leading = 14.0;

        var gs = new PdfGraphicsState(
            FillR: 31, FillG: 35, FillB: 40,
            StrokeR: 131, StrokeG: 71, StrokeB: 90,
            LineWidth: 1.0);
        var gsStack = new Stack<(PdfGraphicsState Graphics, string Font, double FontSize)>();

        double subpathStartX = 0, subpathStartY = 0;
        double curPathX = 0, curPathY = 0;
        var pendingRects = new List<(double X, double YBottom, double W, double H)>();
        var pendingSegs = new List<(double X1, double Y1, double X2, double Y2)>();
        bool hasXObjectDo = false;
        bool hasInlineImage = false;

        (bool IsSymbol, bool IsBold, bool IsItalic, bool IsMono, string MetricSlot) ResolveActiveFontTraits() =>
            ResolvePdfFontTraits(currentFont, pageFontBaseNames);

        void FlushPaintedPaths(bool hasFill, bool hasStroke, bool closeSubpathFirst)
        {
            if (closeSubpathFirst &&
                (Math.Abs(curPathX - subpathStartX) > 0.01 || Math.Abs(curPathY - subpathStartY) > 0.01))
            {
                pendingSegs.Add((curPathX, curPathY, subpathStartX, subpathStartY));
                curPathX = subpathStartX;
                curPathY = subpathStartY;
            }

            if (!hasFill && !hasStroke)
            {
                pendingRects.Clear();
                pendingSegs.Clear();
                return;
            }

            string? fillHex = hasFill ? FormatRgbHex(gs.FillR, gs.FillG, gs.FillB) : null;
            string? strokeHex = hasStroke ? FormatRgbHex(gs.StrokeR, gs.StrokeG, gs.StrokeB) : null;

            // Convert 4-segment closed axis-aligned polygon into a PdfVectorRect when filled
            if (hasFill && pendingRects.Count == 0 && pendingSegs.Count is 3 or 4)
            {
                double minX = pendingSegs.Min(static s => Math.Min(s.X1, s.X2));
                double maxX = pendingSegs.Max(static s => Math.Max(s.X1, s.X2));
                double minY = pendingSegs.Min(static s => Math.Min(s.Y1, s.Y2));
                double maxY = pendingSegs.Max(static s => Math.Max(s.Y1, s.Y2));
                bool axisAligned = pendingSegs.All(static s => Math.Abs(s.X1 - s.X2) < 0.05 || Math.Abs(s.Y1 - s.Y2) < 0.05);
                if (axisAligned && maxX - minX > 0.5 && maxY - minY > 0.5)
                {
                    pendingRects.Add((minX, minY, maxX - minX, maxY - minY));
                    pendingSegs.Clear();
                }
            }

            foreach (var (rx, ryBottom, rw, rh) in pendingRects)
            {
                if (rw <= 0.01 || rh <= 0.01)
                    continue;

                double yTop = Math.Clamp(pageHeightPt - (ryBottom + rh), 0.0, pageHeightPt);
                vectorRects.Add(new PdfVectorRect(
                    X: rx,
                    YTop: yTop,
                    Width: rw,
                    Height: rh,
                    FillHex: fillHex,
                    StrokeHex: strokeHex,
                    StrokeWidth: gs.LineWidth));

                if (hasStroke)
                {
                    // Also populate legacy Strokes for backward-compatible 7-arg callers
                    strokes.Add(new PdfLineStroke(rx, ryBottom, rx + rw, ryBottom, gs.LineWidth, gs.StrokeR, gs.StrokeG, gs.StrokeB));
                    strokes.Add(new PdfLineStroke(rx, ryBottom + rh, rx + rw, ryBottom + rh, gs.LineWidth, gs.StrokeR, gs.StrokeG, gs.StrokeB));
                    strokes.Add(new PdfLineStroke(rx, ryBottom, rx, ryBottom + rh, gs.LineWidth, gs.StrokeR, gs.StrokeG, gs.StrokeB));
                    strokes.Add(new PdfLineStroke(rx + rw, ryBottom, rx + rw, ryBottom + rh, gs.LineWidth, gs.StrokeR, gs.StrokeG, gs.StrokeB));
                }
            }

            if (hasStroke)
            {
                string lineStrokeHex = strokeHex ?? "#BFC7D1";
                foreach (var (x1, y1, x2, y2) in pendingSegs)
                {
                    strokes.Add(new PdfLineStroke(x1, y1, x2, y2, gs.LineWidth, gs.StrokeR, gs.StrokeG, gs.StrokeB));
                    vectorLines.Add(new PdfVectorLine(
                        X1: x1,
                        Y1Top: pageHeightPt - y1,
                        X2: x2,
                        Y2Top: pageHeightPt - y2,
                        StrokeHex: lineStrokeHex,
                        StrokeWidth: gs.LineWidth));
                }
            }

            pendingRects.Clear();
            pendingSegs.Clear();
        }

        void RecordDecodedTextRun(string decoded)
        {
            if (string.IsNullOrEmpty(decoded))
                return;

            var (isSymbol, isBold, isItalic, isMono, metricSlot) = ResolveActiveFontTraits();
            double effFs = Math.Max(4.0, currentFontSize * textMatrixScaleY);
            double widthPt = MeasureDecodedRunWidthPt(decoded, metricSlot, effFs);
            double yTop = Math.Clamp(pageHeightPt - textY - (effFs * AscentRatio), 0.0, Math.Max(0.0, pageHeightPt - effFs));

            runs.Add(new PdfPositionedRun(textX, textY, currentFont, effFs, decoded, gs.FillR, gs.FillG, gs.FillB));
            vectorTextRuns.Add(new PdfVectorTextRun(
                Text: decoded,
                X: textX,
                YTop: yTop,
                WidthPt: widthPt,
                FontSizePt: effFs,
                FontSlot: isSymbol ? "/F5" : currentFont,
                IsBold: isBold,
                IsItalic: isItalic,
                IsMonospace: isMono,
                FillHex: FormatRgbHex(gs.FillR, gs.FillG, gs.FillB)));

            textX += widthPt;
        }

        var operands = new List<string>();
        int i = 0;
        while (i < stream.Length)
        {
            char ch = stream[i];
            if (char.IsWhiteSpace(ch))
            {
                i++;
                continue;
            }

            if (ch == '%')
            {
                while (i < stream.Length && stream[i] != '\n' && stream[i] != '\r')
                    i++;
                continue;
            }

            if (ch == '(')
            {
                string literal = ReadPdfParenthesizedToken(stream, ref i);
                operands.Add("(" + literal);
                continue;
            }

            if (ch == '[')
            {
                int arrStart = i;
                int depth = 0;
                while (i < stream.Length)
                {
                    if (stream[i] == '(')
                    {
                        _ = ReadPdfParenthesizedToken(stream, ref i);
                        continue;
                    }

                    if (stream[i] == '[') depth++;
                    else if (stream[i] == ']')
                    {
                        depth--;
                        if (depth <= 0) { i++; break; }
                    }
                    i++;
                }

                operands.Add(stream[arrStart..i]);
                continue;
            }

            if (ch == '<')
            {
                if (i + 1 < stream.Length && stream[i + 1] == '<')
                {
                    i += 2;
                    continue;
                }

                int hexStart = i;
                i++;
                while (i < stream.Length && stream[i] != '>') i++;
                if (i < stream.Length) i++;
                operands.Add(stream[hexStart..i]);
                continue;
            }

            if (ch == '>')
            {
                i += (i + 1 < stream.Length && stream[i + 1] == '>') ? 2 : 1;
                continue;
            }

            if (ch is ')' or ']')
            {
                i++;
                continue;
            }

            int tokStart = i;
            if (stream[i] == '/')
                i++;
            while (i < stream.Length &&
                   !char.IsWhiteSpace(stream[i]) &&
                   stream[i] is not ('(' or ')' or '[' or ']' or '<' or '>' or '/' or '%'))
            {
                i++;
            }

            string tok = stream[tokStart..i];

            switch (tok)
            {
                case "q":
                    gsStack.Push((gs, currentFont, currentFontSize));
                    operands.Clear();
                    break;
                case "Q":
                    if (gsStack.Count > 0)
                        (gs, currentFont, currentFontSize) = gsStack.Pop();
                    operands.Clear();
                    break;
                case "BT":
                    lineMatrixX = textX;
                    lineMatrixY = textY;
                    textMatrixScaleY = 1.0;
                    operands.Clear();
                    break;
                case "ET":
                    operands.Clear();
                    break;
                case "Tf":
                    if (operands.Count >= 2)
                    {
                        currentFont = operands[^2];
                        if (TryParseDouble(operands[^1], out double fs))
                            currentFontSize = Math.Abs(fs);
                    }
                    operands.Clear();
                    break;
                case "TL":
                    if (operands.Count >= 1 && TryParseDouble(operands[^1], out double tl))
                        leading = tl;
                    operands.Clear();
                    break;
                case "Tm":
                    if (operands.Count >= 6 &&
                        TryParseDouble(operands[^3], out double tmd) &&
                        TryParseDouble(operands[^2], out double tmx) &&
                        TryParseDouble(operands[^1], out double tmy))
                    {
                        textMatrixScaleY = Math.Abs(tmd) > 0.01 ? Math.Abs(tmd) : 1.0;
                        lineMatrixX = tmx;
                        lineMatrixY = tmy;
                        textX = tmx;
                        textY = tmy;
                    }
                    operands.Clear();
                    break;
                case "Td":
                case "TD":
                    if (operands.Count >= 2 &&
                        TryParseDouble(operands[^2], out double tdx) &&
                        TryParseDouble(operands[^1], out double tdy))
                    {
                        lineMatrixX += tdx;
                        lineMatrixY += tdy;
                        textX = lineMatrixX;
                        textY = lineMatrixY;
                        if (tok == "TD")
                            leading = -tdy;
                    }
                    operands.Clear();
                    break;
                case "T*":
                    lineMatrixY -= leading;
                    textX = lineMatrixX;
                    textY = lineMatrixY;
                    operands.Clear();
                    break;
                case "rg":
                    if (operands.Count >= 3 &&
                        TryParseDouble(operands[^3], out double fr) &&
                        TryParseDouble(operands[^2], out double fg) &&
                        TryParseDouble(operands[^1], out double fb))
                    {
                        gs = gs with { FillR = ToByte01(fr), FillG = ToByte01(fg), FillB = ToByte01(fb) };
                    }
                    operands.Clear();
                    break;
                case "RG":
                    if (operands.Count >= 3 &&
                        TryParseDouble(operands[^3], out double sr) &&
                        TryParseDouble(operands[^2], out double sg) &&
                        TryParseDouble(operands[^1], out double sb2))
                    {
                        gs = gs with { StrokeR = ToByte01(sr), StrokeG = ToByte01(sg), StrokeB = ToByte01(sb2) };
                    }
                    operands.Clear();
                    break;
                case "g":
                    if (operands.Count >= 1 && TryParseDouble(operands[^1], out double fGray))
                    {
                        byte gv = ToByte01(fGray);
                        gs = gs with { FillR = gv, FillG = gv, FillB = gv };
                    }
                    operands.Clear();
                    break;
                case "G":
                    if (operands.Count >= 1 && TryParseDouble(operands[^1], out double sGray))
                    {
                        byte gv = ToByte01(sGray);
                        gs = gs with { StrokeR = gv, StrokeG = gv, StrokeB = gv };
                    }
                    operands.Clear();
                    break;
                case "k":
                    if (operands.Count >= 4 &&
                        TryParseDouble(operands[^4], out double fc) &&
                        TryParseDouble(operands[^3], out double fm) &&
                        TryParseDouble(operands[^2], out double fy) &&
                        TryParseDouble(operands[^1], out double fk))
                    {
                        gs = gs with
                        {
                            FillR = ToByte01((1.0 - fc) * (1.0 - fk)),
                            FillG = ToByte01((1.0 - fm) * (1.0 - fk)),
                            FillB = ToByte01((1.0 - fy) * (1.0 - fk))
                        };
                    }
                    operands.Clear();
                    break;
                case "K":
                    if (operands.Count >= 4 &&
                        TryParseDouble(operands[^4], out double sc) &&
                        TryParseDouble(operands[^3], out double sm) &&
                        TryParseDouble(operands[^2], out double sy) &&
                        TryParseDouble(operands[^1], out double sk))
                    {
                        gs = gs with
                        {
                            StrokeR = ToByte01((1.0 - sc) * (1.0 - sk)),
                            StrokeG = ToByte01((1.0 - sm) * (1.0 - sk)),
                            StrokeB = ToByte01((1.0 - sy) * (1.0 - sk))
                        };
                    }
                    operands.Clear();
                    break;
                case "w":
                    if (operands.Count >= 1 && TryParseDouble(operands[^1], out double lw))
                        gs = gs with { LineWidth = Math.Max(0.25, lw) };
                    operands.Clear();
                    break;
                case "re":
                    if (operands.Count >= 4 &&
                        TryParseDouble(operands[^4], out double rex) &&
                        TryParseDouble(operands[^3], out double rey) &&
                        TryParseDouble(operands[^2], out double rew) &&
                        TryParseDouble(operands[^1], out double reh))
                    {
                        double normX = rew < 0 ? rex + rew : rex;
                        double normY = reh < 0 ? rey + reh : rey;
                        pendingRects.Add((normX, normY, Math.Abs(rew), Math.Abs(reh)));
                    }
                    operands.Clear();
                    break;
                case "m":
                    if (operands.Count >= 2 && TryParseDouble(operands[^2], out double mx) && TryParseDouble(operands[^1], out double my))
                    {
                        subpathStartX = mx;
                        subpathStartY = my;
                        curPathX = mx;
                        curPathY = my;
                    }
                    operands.Clear();
                    break;
                case "l":
                    if (operands.Count >= 2 && TryParseDouble(operands[^2], out double lx) && TryParseDouble(operands[^1], out double ly))
                    {
                        pendingSegs.Add((curPathX, curPathY, lx, ly));
                        curPathX = lx;
                        curPathY = ly;
                    }
                    operands.Clear();
                    break;
                case "h":
                    if (Math.Abs(curPathX - subpathStartX) > 0.01 || Math.Abs(curPathY - subpathStartY) > 0.01)
                    {
                        pendingSegs.Add((curPathX, curPathY, subpathStartX, subpathStartY));
                        curPathX = subpathStartX;
                        curPathY = subpathStartY;
                    }
                    operands.Clear();
                    break;
                case "f":
                case "F":
                case "f*":
                    FlushPaintedPaths(hasFill: true, hasStroke: false, closeSubpathFirst: false);
                    operands.Clear();
                    break;
                case "S":
                    FlushPaintedPaths(hasFill: false, hasStroke: true, closeSubpathFirst: false);
                    operands.Clear();
                    break;
                case "s":
                    FlushPaintedPaths(hasFill: false, hasStroke: true, closeSubpathFirst: true);
                    operands.Clear();
                    break;
                case "B":
                case "B*":
                    FlushPaintedPaths(hasFill: true, hasStroke: true, closeSubpathFirst: false);
                    operands.Clear();
                    break;
                case "b":
                case "b*":
                    FlushPaintedPaths(hasFill: true, hasStroke: true, closeSubpathFirst: true);
                    operands.Clear();
                    break;
                case "n":
                    FlushPaintedPaths(hasFill: false, hasStroke: false, closeSubpathFirst: false);
                    operands.Clear();
                    break;
                case "Do":
                    hasXObjectDo = true;
                    operands.Clear();
                    break;
                case "BI":
                    hasInlineImage = true;
                    int eiIdx = stream.IndexOf("EI", i, StringComparison.Ordinal);
                    i = eiIdx >= 0 ? eiIdx + 2 : stream.Length;
                    operands.Clear();
                    break;
                case "Tj":
                case "'":
                case "\"":
                {
                    if (tok is "'" or "\"")
                    {
                        lineMatrixY -= leading;
                        textX = lineMatrixX;
                        textY = lineMatrixY;
                    }

                    if (operands.Count >= 1)
                    {
                        bool isSymbol = ResolveActiveFontTraits().IsSymbol;
                        string decoded = DecodePdfStringOperand(operands[^1], isSymbol);
                        RecordDecodedTextRun(decoded);
                    }
                    operands.Clear();
                    break;
                }
                case "TJ":
                {
                    if (operands.Count >= 1)
                    {
                        bool isSymbol = ResolveActiveFontTraits().IsSymbol;
                        string decoded = DecodePdfArrayOperand(operands[^1], isSymbol);
                        RecordDecodedTextRun(decoded);
                    }
                    operands.Clear();
                    break;
                }
                default:
                    if (tok.Length > 0 && (tok[0] == '/' || char.IsAsciiDigit(tok[0]) || tok[0] is '-' or '+' or '.'))
                        operands.Add(tok);
                    else
                        operands.Clear();
                    break;
            }
        }

        string extractedText = BuildExtractedTextFromRuns(runs, vectorTextRuns);
        return new ParsedPdfContentStream(
            runs,
            strokes,
            vectorRects,
            vectorLines,
            vectorTextRuns,
            extractedText,
            hasXObjectDo,
            hasInlineImage);
    }

    private static string BuildExtractedTextFromRuns(
        IReadOnlyList<PdfPositionedRun> runs,
        IReadOnlyList<PdfVectorTextRun> vectorRuns)
    {
        if (runs.Count == 0)
            return "";

        var sb = new StringBuilder();
        double prevY = double.NaN;
        double prevEndX = double.NaN;
        double prevFs = 10.0;
        bool hasAny = false;

        for (int idx = 0; idx < runs.Count; idx++)
        {
            var r = runs[idx];
            if (string.IsNullOrEmpty(r.Text))
                continue;

            double runWidth = idx < vectorRuns.Count
                ? vectorRuns[idx].WidthPt
                : MeasureDecodedRunWidthPt(r.Text, r.FontKey, r.FontSize);

            if (!hasAny)
            {
                sb.Append(r.Text);
                prevY = r.Y;
                prevEndX = r.X + runWidth;
                prevFs = r.FontSize;
                hasAny = true;
                continue;
            }

            double dy = Math.Abs(r.Y - prevY);
            double sameLineTol = Math.Max(2.8, Math.Min(r.FontSize, prevFs) * 0.35);
            if (dy > sameLineTol)
            {
                // Trim trailing horizontal space before newline
                while (sb.Length > 0 && sb[^1] == ' ')
                    sb.Length--;
                sb.Append('\n');
                sb.Append(r.Text);
            }
            else
            {
                double dxGap = r.X - prevEndX;
                double spaceThreshold = Math.Max(2.8, r.FontSize * 0.35);
                if (dxGap > spaceThreshold && sb.Length > 0 && sb[^1] != ' ' && r.Text[0] != ' ')
                {
                    sb.Append(' ');
                }

                sb.Append(r.Text);
            }

            prevY = r.Y;
            prevEndX = r.X + runWidth;
            prevFs = r.FontSize;
        }

        return sb.ToString().Trim();
    }

    private static string FormatRgbHex(byte r, byte g, byte b) =>
        string.Create(CultureInfo.InvariantCulture, $"#{r:X2}{g:X2}{b:X2}");

    private static byte[] EncodeWinAnsiStringToBytes(string text)
    {
        string packed = EncodeWinAnsiOrCleanAscii(text);
        var raw = new byte[packed.Length];
        for (int i = 0; i < packed.Length; i++)
            raw[i] = (byte)packed[i];
        return raw;
    }

    private static string DecodeLatin1PackedForFont(string rawPacked, bool isSymbolFont)
    {
        var sb = new StringBuilder(rawPacked.Length);
        foreach (char c in rawPacked)
        {
            byte b = (byte)(c & 0xFF);
            sb.Append(isSymbolFont ? DecodeSymbolByte(b) : DecodeWinAnsiByte(b));
        }

        return sb.ToString();
    }

    private readonly record struct PdfStreamOperand(
        string RawSlice,
        string? UnpackedString,
        bool IsStringLiteral,
        bool IsArrayLiteral,
        int OutStart,
        int OutLength);

    private static void ValidateSingleLineTextEditOnPage(
        EditablePdfPage pg,
        string findText,
        string replaceText,
        ref bool foundMatch,
        ref bool overflowsMargin)
    {
        int runCount = pg.Runs.Count;
        if (runCount == 0)
            return;

        var isSymbolArr = new bool[runCount];
        var metricSlots = new string[runCount];
        var oldWidths = new double[runCount];
        var oldEnds = new double[runCount];
        var containingCells = new PdfVectorRect?[runCount];

        for (int rIdx = 0; rIdx < runCount; rIdx++)
        {
            var run = pg.Runs[rIdx];
            var traits = ResolvePdfFontTraits(run.FontKey, pg.FontBaseNames);
            double w = MeasureDecodedRunWidthPt(run.Text, traits.MetricSlot, run.FontSize);
            isSymbolArr[rIdx] = traits.IsSymbol;
            metricSlots[rIdx] = traits.MetricSlot;
            oldWidths[rIdx] = w;
            oldEnds[rIdx] = run.X + w;
            containingCells[rIdx] = TryFindContainingStrokedCell(pg, run.X, run.Y, run.FontSize);
        }

        // Partition runs into contiguous inline groups on the same baseline without crossing stroked cell borders
        var groups = new List<(int StartIdx, int EndIdx, double BaselineY, double OrigStartX, double OrigEndX, double MaxFontSize)>();
        int gStart = 0;
        while (gStart < runCount)
        {
            int gEnd = gStart;
            double maxFs = pg.Runs[gStart].FontSize;
            while (gEnd + 1 < runCount)
            {
                var prev = pg.Runs[gEnd];
                var next = pg.Runs[gEnd + 1];
                double pairMaxFs = Math.Max(prev.FontSize, next.FontSize);
                double pairMinFs = Math.Min(prev.FontSize, next.FontSize);
                bool sameBaseline = Math.Abs(next.Y - prev.Y) <= Math.Max(1.5, pairMinFs * 0.30);
                bool contiguousX = Math.Abs(next.X - oldEnds[gEnd]) <= Math.Max(0.5, pairMaxFs * 0.35);
                bool sameCell = SameCellContainer(containingCells[gEnd], containingCells[gEnd + 1]);
                if (!sameBaseline || !contiguousX || !sameCell)
                    break;

                gEnd++;
                if (next.FontSize > maxFs)
                    maxFs = next.FontSize;
            }

            groups.Add((gStart, gEnd, pg.Runs[gStart].Y, pg.Runs[gStart].X, oldEnds[gEnd], maxFs));
            gStart = gEnd + 1;
        }

        for (int gIdx = 0; gIdx < groups.Count; gIdx++)
        {
            var grp = groups[gIdx];
            bool groupMatched = false;
            double groupDeltaWidth = 0.0;

            for (int rIdx = grp.StartIdx; rIdx <= grp.EndIdx; rIdx++)
            {
                var run = pg.Runs[rIdx];
                if (run.Text.Contains(findText, StringComparison.Ordinal))
                {
                    groupMatched = true;
                    string candidateAfter = run.Text.Replace(findText, replaceText, StringComparison.Ordinal);
                    string baseWinAnsiSlot = isSymbolArr[rIdx] ? "/F1" : metricSlots[rIdx];
                    double newWidth = MeasureReplacedTextWidthPt(candidateAfter, baseWinAnsiSlot, run.FontSize);
                    groupDeltaWidth += (newWidth - oldWidths[rIdx]);
                }
            }

            if (!groupMatched)
                continue;

            foundMatch = true;
            double shiftedEndX = grp.OrigEndX + groupDeltaWidth;

            if (shiftedEndX > pg.WidthPt - 36.0)
            {
                overflowsMargin = true;
                continue;
            }

            if (groupDeltaWidth > 0.5 && containingCells[grp.StartIdx] is { } cellRect)
            {
                if (shiftedEndX > cellRect.X + cellRect.Width - 2.0)
                {
                    overflowsMargin = true;
                    continue;
                }
            }

            if (groupDeltaWidth > 0.5)
            {
                double sameLineTol = Math.Max(1.5, grp.MaxFontSize * 0.30);
                for (int otherIdx = 0; otherIdx < groups.Count; otherIdx++)
                {
                    if (otherIdx == gIdx)
                        continue;
                    var other = groups[otherIdx];
                    if (Math.Abs(other.BaselineY - grp.BaselineY) <= sameLineTol &&
                        other.OrigStartX > grp.OrigEndX + 0.5 &&
                        shiftedEndX + 2.0 > other.OrigStartX)
                    {
                        overflowsMargin = true;
                        break;
                    }
                }
            }
        }
    }

    private static PdfVectorRect? TryFindContainingStrokedCell(EditablePdfPage pg, double runX, double runBaselineY, double fontSize)
    {
        if (pg.VectorRects.Count == 0)
            return null;

        double baselineYTop = pg.HeightPt - runBaselineY;
        PdfVectorRect? best = null;
        double bestArea = double.MaxValue;

        foreach (var rect in pg.VectorRects)
        {
            if (string.IsNullOrWhiteSpace(rect.StrokeHex) || rect.Width < 8.0 || rect.Height < Math.Max(6.0, fontSize * 0.75))
                continue;

            if (runX >= rect.X - 1.0 &&
                runX < rect.X + rect.Width - 1.0 &&
                baselineYTop >= rect.YTop - 1.5 &&
                baselineYTop <= rect.YTop + rect.Height + 1.5)
            {
                double area = rect.Width * rect.Height;
                if (area < bestArea)
                {
                    bestArea = area;
                    best = rect;
                }
            }
        }

        return best;
    }

    private static bool SameCellContainer(PdfVectorRect? a, PdfVectorRect? b)
    {
        if (a is null && b is null)
            return true;
        if (a is null || b is null)
            return false;
        return Math.Abs(a.X - b.X) < 0.5 &&
               Math.Abs(a.YTop - b.YTop) < 0.5 &&
               Math.Abs(a.Width - b.Width) < 0.5 &&
               Math.Abs(a.Height - b.Height) < 0.5;
    }

    private static double MeasureReplacedTextWidthPt(string unicodeText, string baseWinAnsiSlot, double fontSizePt)
    {
        if (string.IsNullOrEmpty(unicodeText))
            return 0.0;

        var subRuns = SplitTextIntoEncodedSubRuns(unicodeText, baseWinAnsiSlot, fontSizePt, 0, 0, 0);
        double sum = 0.0;
        foreach (var sr in subRuns)
            sum += sr.WidthPt;
        return sum;
    }

    private static bool TryEncodeAllWinAnsiBytes(string text, out byte[] encoded)
    {
        var buf = new byte[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            if (!TryEncodeWinAnsiByte(text[i], out byte b))
            {
                encoded = [];
                return false;
            }

            buf[i] = b;
        }

        encoded = buf;
        return true;
    }

    private static bool TryEncodeAllSymbolBytes(string text, out byte[] encoded)
    {
        var buf = new byte[text.Length];
        for (int i = 0; i < text.Length; i++)
        {
            if (!TryEncodeSymbolByte(text[i], out byte b))
            {
                encoded = [];
                return false;
            }

            buf[i] = b;
        }

        encoded = buf;
        return true;
    }

    private static bool IsPdfNumberToken(string token)
    {
        if (string.IsNullOrEmpty(token))
            return false;
        char first = token[0];
        if (!char.IsAsciiDigit(first) && first is not ('+' or '-' or '.'))
            return false;
        return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) &&
               !double.IsNaN(d) &&
               !double.IsInfinity(d);
    }

    private static bool TryReplaceTextInContentStream(
        string contentStream,
        string findText,
        string replaceText,
        IReadOnlyDictionary<string, string>? pageFontBaseNames,
        out string updatedStream)
    {
        var sb = new StringBuilder(contentStream.Length + 96);
        bool replacedAny = false;

        string activeFontKey = "/F1";
        double activeFontSize = 11.0;
        var fontStateStack = new Stack<(string FontKey, double FontSize)>();

        double textMatrixScaleY = 1.0;
        double lineMatrixX = 0.0;
        double lineMatrixY = 0.0;
        double originalTextX = 0.0;
        double shiftedTextX = 0.0;
        double textY = 0.0;
        double leading = 14.0;
        double appliedTdShiftOnLine = 0.0;

        bool hasShiftAnchor = false;
        bool hasModifiedOnLine = false;
        double activeShiftBaselineY = 0.0;
        double prevOldEndX = 0.0;
        double prevShiftedEndX = 0.0;
        double lastRunFontSize = 11.0;

        bool hasLastShiftedSubRun = false;
        bool inShiftedStrikePath = false;
        double lastSubOrigStartX = 0.0;
        double lastSubOrigEndX = 0.0;
        double lastSubShiftedStartX = 0.0;
        double lastSubShiftedEndX = 0.0;
        double lastSubBaselineY = 0.0;
        double lastSubFontSize = 11.0;

        var operands = new List<PdfStreamOperand>(8);

        void HandleTextShowingOperator(string opToken, bool isArrayOp)
        {
            if (opToken is "'" or "\"")
            {
                lineMatrixY -= leading;
                originalTextX = lineMatrixX;
                shiftedTextX = lineMatrixX;
                textY = lineMatrixY;
                appliedTdShiftOnLine = 0.0;
                hasShiftAnchor = false;
                hasModifiedOnLine = false;
            }

            if (operands.Count == 0)
            {
                sb.Append(opToken);
                return;
            }

            var strOp = operands[^1];
            if (isArrayOp ? !strOp.IsArrayLiteral : !strOp.IsStringLiteral)
            {
                sb.Append(opToken);
                return;
            }

            var (isSymbol, _, _, _, metricSlot) = ResolvePdfFontTraits(activeFontKey, pageFontBaseNames);
            string decoded = isArrayOp
                ? DecodePdfArrayOperand(strOp.RawSlice, isSymbol)
                : DecodeLatin1PackedForFont(strOp.UnpackedString ?? "", isSymbol);

            double effFs = Math.Max(4.0, activeFontSize * textMatrixScaleY);
            double oldWidth = MeasureDecodedRunWidthPt(decoded, metricSlot, effFs);
            double runOrigStartX = originalTextX;
            double runShiftedStartX = shiftedTextX;

            if (!decoded.Contains(findText, StringComparison.Ordinal))
            {
                sb.Append(opToken);
                originalTextX += oldWidth;
                shiftedTextX += oldWidth;
                activeShiftBaselineY = textY;
                prevOldEndX = originalTextX;
                prevShiftedEndX = shiftedTextX;
                lastRunFontSize = effFs;
                hasShiftAnchor = true;

                if (Math.Abs(runShiftedStartX - runOrigStartX) > 0.005)
                {
                    hasLastShiftedSubRun = true;
                    lastSubOrigStartX = runOrigStartX;
                    lastSubOrigEndX = originalTextX;
                    lastSubShiftedStartX = runShiftedStartX;
                    lastSubShiftedEndX = shiftedTextX;
                    lastSubBaselineY = textY;
                    lastSubFontSize = effFs;
                }
                else
                {
                    hasLastShiftedSubRun = false;
                }

                inShiftedStrikePath = false;
                return;
            }

            string modified = decoded.Replace(findText, replaceText, StringComparison.Ordinal);
            double newWidth;

            if (modified.Length == 0)
            {
                string emptyToken = isArrayOp ? "[()]" : "()";
                sb.Remove(strOp.OutStart, strOp.OutLength);
                sb.Insert(strOp.OutStart, emptyToken);
                sb.Append(opToken);
                newWidth = 0.0;
            }
            else if (!isSymbol && TryEncodeAllWinAnsiBytes(modified, out byte[] winBytes))
            {
                string escaped = EscapePdfBytesLiteral(winBytes);
                string newToken = isArrayOp ? $"[({escaped})]" : $"({escaped})";
                sb.Remove(strOp.OutStart, strOp.OutLength);
                sb.Insert(strOp.OutStart, newToken);
                sb.Append(opToken);
                newWidth = 0.0;
                foreach (byte b in winBytes)
                    newWidth += GetGlyphWidthPt(metricSlot, b, effFs);
            }
            else if (isSymbol && TryEncodeAllSymbolBytes(modified, out byte[] symBytes))
            {
                string escaped = EscapePdfBytesLiteral(symBytes);
                string newToken = isArrayOp ? $"[({escaped})]" : $"({escaped})";
                sb.Remove(strOp.OutStart, strOp.OutLength);
                sb.Insert(strOp.OutStart, newToken);
                sb.Append(opToken);
                newWidth = 0.0;
                foreach (byte b in symBytes)
                    newWidth += GetGlyphWidthPt("/F5", b, effFs);
            }
            else
            {
                // Cross-font replacement (e.g. replacing a /Symbol glyph with WinAnsi text or vice versa)
                string baseWinAnsiSlot = isSymbol ? "/F1" : activeFontKey;
                string baseMetricSlot = isSymbol ? "/F1" : metricSlot;
                var subRuns = SplitTextIntoEncodedSubRuns(modified, baseWinAnsiSlot, effFs, 0, 0, 0);

                int removeFrom = strOp.OutStart;
                string prefixOps = "";
                if (opToken == "'")
                {
                    prefixOps = "T* ";
                }
                else if (opToken == "\"" && operands.Count >= 3)
                {
                    removeFrom = operands[^3].OutStart;
                    prefixOps = $"{operands[^3].RawSlice} Tw {operands[^2].RawSlice} Tc T* ";
                }

                sb.Length = removeFrom;
                if (prefixOps.Length > 0)
                    sb.Append(prefixOps);

                if (subRuns.Count == 0)
                {
                    sb.Append("() Tj");
                    newWidth = 0.0;
                }
                else
                {
                    double subCurX = runShiftedStartX;
                    double totalNewW = 0.0;
                    for (int sIdx = 0; sIdx < subRuns.Count; sIdx++)
                    {
                        var sub = subRuns[sIdx];
                        double subW = 0.0;
                        string subMetric = string.Equals(sub.FontSlot, "/F5", StringComparison.OrdinalIgnoreCase)
                            ? "/F5"
                            : baseMetricSlot;
                        foreach (byte b in sub.EncodedBytes)
                            subW += GetGlyphWidthPt(subMetric, b, effFs);

                        if (sIdx > 0)
                        {
                            double writtenSubX = Math.Ceiling((subCurX - 1e-6) * 100.0) / 100.0;
                            sb.Append(string.Create(
                                CultureInfo.InvariantCulture,
                                $" 1 0 0 1 {writtenSubX:0.##} {textY:0.##} Tm "));
                            subCurX = writtenSubX;
                        }

                        bool needsSwitch = !string.Equals(sub.FontSlot, activeFontKey, StringComparison.Ordinal);
                        if (needsSwitch)
                        {
                            sb.Append(string.Create(
                                CultureInfo.InvariantCulture,
                                $"{sub.FontSlot} {activeFontSize:0.##} Tf "));
                        }

                        sb.Append('(').Append(EscapePdfBytesLiteral(sub.EncodedBytes)).Append(") Tj");

                        if (needsSwitch)
                        {
                            sb.Append(string.Create(
                                CultureInfo.InvariantCulture,
                                $" {activeFontKey} {activeFontSize:0.##} Tf"));
                        }

                        subCurX += subW;
                        totalNewW = subCurX - runShiftedStartX;
                    }

                    newWidth = totalNewW;
                }
            }

            replacedAny = true;
            originalTextX += oldWidth;
            shiftedTextX = runShiftedStartX + newWidth;
            activeShiftBaselineY = textY;
            prevOldEndX = originalTextX;
            prevShiftedEndX = shiftedTextX;
            lastRunFontSize = effFs;
            hasShiftAnchor = true;
            hasModifiedOnLine = true;

            hasLastShiftedSubRun = true;
            lastSubOrigStartX = runOrigStartX;
            lastSubOrigEndX = originalTextX;
            lastSubShiftedStartX = runShiftedStartX;
            lastSubShiftedEndX = shiftedTextX;
            lastSubBaselineY = textY;
            lastSubFontSize = effFs;
            inShiftedStrikePath = false;
        }

        int i = 0;
        while (i < contentStream.Length)
        {
            char ch = contentStream[i];

            if (char.IsWhiteSpace(ch) || ch == '\0')
            {
                sb.Append(ch);
                i++;
                continue;
            }

            if (ch == '%')
            {
                int commentStart = i;
                while (i < contentStream.Length && contentStream[i] != '\n' && contentStream[i] != '\r')
                    i++;
                sb.Append(contentStream.AsSpan(commentStart, i - commentStart));
                continue;
            }

            if (ch == '(')
            {
                int litStart = i;
                string unpacked = ReadPdfParenthesizedToken(contentStream, ref i);
                string rawSlice = contentStream[litStart..i];
                int outStart = sb.Length;
                sb.Append(rawSlice);
                operands.Add(new PdfStreamOperand(rawSlice, unpacked, IsStringLiteral: true, IsArrayLiteral: false, outStart, rawSlice.Length));
                continue;
            }

            if (ch == '[')
            {
                int arrStart = i;
                int depth = 0;
                while (i < contentStream.Length)
                {
                    if (contentStream[i] == '(')
                    {
                        _ = ReadPdfParenthesizedToken(contentStream, ref i);
                        continue;
                    }

                    if (contentStream[i] == '<' && (i + 1 >= contentStream.Length || contentStream[i + 1] != '<'))
                    {
                        i++;
                        while (i < contentStream.Length && contentStream[i] != '>')
                            i++;
                        if (i < contentStream.Length)
                            i++;
                        continue;
                    }

                    if (contentStream[i] == '[')
                    {
                        depth++;
                    }
                    else if (contentStream[i] == ']')
                    {
                        depth--;
                        if (depth <= 0)
                        {
                            i++;
                            break;
                        }
                    }

                    i++;
                }

                string rawArray = contentStream[arrStart..i];
                int outStart = sb.Length;
                sb.Append(rawArray);
                operands.Add(new PdfStreamOperand(rawArray, null, IsStringLiteral: false, IsArrayLiteral: true, outStart, rawArray.Length));
                continue;
            }

            if (ch == '<')
            {
                if (i + 1 < contentStream.Length && contentStream[i + 1] == '<')
                {
                    int dictStart = i;
                    int dictDepth = 0;
                    while (i < contentStream.Length)
                    {
                        if (contentStream[i] == '(')
                        {
                            _ = ReadPdfParenthesizedToken(contentStream, ref i);
                            continue;
                        }

                        if (i + 1 < contentStream.Length && contentStream[i] == '<' && contentStream[i + 1] == '<')
                        {
                            dictDepth++;
                            i += 2;
                            continue;
                        }

                        if (i + 1 < contentStream.Length && contentStream[i] == '>' && contentStream[i + 1] == '>')
                        {
                            dictDepth--;
                            i += 2;
                            if (dictDepth <= 0)
                                break;
                            continue;
                        }

                        i++;
                    }

                    string rawDict = contentStream[dictStart..i];
                    int outStart = sb.Length;
                    sb.Append(rawDict);
                    operands.Add(new PdfStreamOperand(rawDict, null, IsStringLiteral: false, IsArrayLiteral: false, outStart, rawDict.Length));
                    continue;
                }

                int hexStart = i++;
                while (i < contentStream.Length && contentStream[i] != '>')
                    i++;
                if (i < contentStream.Length)
                    i++;

                string rawHex = contentStream[hexStart..i];
                string innerHex = i - hexStart >= 2 ? contentStream[(hexStart + 1)..(i - 1)] : "";
                string unpackedHex = DecodeHexPdfString(innerHex);
                int hexOutStart = sb.Length;
                sb.Append(rawHex);
                operands.Add(new PdfStreamOperand(rawHex, unpackedHex, IsStringLiteral: true, IsArrayLiteral: false, hexOutStart, rawHex.Length));
                continue;
            }

            if (ch is ')' or ']' or '>')
            {
                sb.Append(ch);
                i++;
                continue;
            }

            if (ch == '/')
            {
                int nameStart = i++;
                while (i < contentStream.Length &&
                       !char.IsWhiteSpace(contentStream[i]) &&
                       contentStream[i] is not ('(' or ')' or '[' or ']' or '<' or '>' or '/' or '%'))
                {
                    i++;
                }

                string rawName = contentStream[nameStart..i];
                int outStart = sb.Length;
                sb.Append(rawName);
                operands.Add(new PdfStreamOperand(rawName, null, IsStringLiteral: false, IsArrayLiteral: false, outStart, rawName.Length));
                continue;
            }

            int tokStart = i;
            while (i < contentStream.Length &&
                   !char.IsWhiteSpace(contentStream[i]) &&
                   contentStream[i] is not ('(' or ')' or '[' or ']' or '<' or '>' or '/' or '%'))
            {
                i++;
            }

            string tok = contentStream[tokStart..i];
            if (IsPdfNumberToken(tok) || tok is "true" or "false" or "null")
            {
                int outStart = sb.Length;
                sb.Append(tok);
                operands.Add(new PdfStreamOperand(tok, null, IsStringLiteral: false, IsArrayLiteral: false, outStart, tok.Length));
                continue;
            }

            switch (tok)
            {
                case "q":
                    fontStateStack.Push((activeFontKey, activeFontSize));
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "Q":
                    if (fontStateStack.Count > 0)
                        (activeFontKey, activeFontSize) = fontStateStack.Pop();
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "BT":
                    lineMatrixX = 0.0;
                    lineMatrixY = 0.0;
                    originalTextX = 0.0;
                    shiftedTextX = 0.0;
                    textY = 0.0;
                    textMatrixScaleY = 1.0;
                    appliedTdShiftOnLine = 0.0;
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "ET":
                    appliedTdShiftOnLine = 0.0;
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "Tf":
                    if (operands.Count >= 2)
                    {
                        activeFontKey = operands[^2].RawSlice;
                        if (TryParseDouble(operands[^1].RawSlice, out double fs))
                            activeFontSize = Math.Abs(fs);
                    }
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "TL":
                    if (operands.Count >= 1 && TryParseDouble(operands[^1].RawSlice, out double tl))
                        leading = tl;
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "Tm":
                    if (operands.Count >= 6 &&
                        TryParseDouble(operands[^3].RawSlice, out double tmd) &&
                        TryParseDouble(operands[^2].RawSlice, out double tmx) &&
                        TryParseDouble(operands[^1].RawSlice, out double tmy))
                    {
                        textMatrixScaleY = Math.Abs(tmd) > 0.01 ? Math.Abs(tmd) : 1.0;
                        double effFs = Math.Max(4.0, activeFontSize * textMatrixScaleY);
                        double refFs = Math.Max(effFs, lastRunFontSize);
                        bool sameBaseline = hasShiftAnchor && Math.Abs(tmy - activeShiftBaselineY) <= Math.Max(1.5, refFs * 0.30);
                        bool contiguousX = sameBaseline && Math.Abs(tmx - prevOldEndX) <= Math.Max(0.5, refFs * 0.35);

                        lineMatrixX = tmx;
                        lineMatrixY = tmy;
                        originalTextX = tmx;
                        textY = tmy;
                        appliedTdShiftOnLine = 0.0;

                        if (contiguousX && hasModifiedOnLine)
                        {
                            double origGap = Math.Max(0.0, tmx - prevOldEndX);
                            double rawNewX = prevShiftedEndX + origGap;
                            double writtenNewX = Math.Ceiling((rawNewX - 1e-6) * 100.0) / 100.0;
                            var xOp = operands[^2];
                            sb.Remove(xOp.OutStart, xOp.OutLength);
                            sb.Insert(xOp.OutStart, writtenNewX.ToString("0.##", CultureInfo.InvariantCulture));
                            shiftedTextX = writtenNewX;
                        }
                        else
                        {
                            if (!contiguousX)
                            {
                                hasShiftAnchor = false;
                                hasModifiedOnLine = false;
                            }

                            shiftedTextX = tmx;
                        }
                    }
                    hasLastShiftedSubRun = false;
                    inShiftedStrikePath = false;
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "Td":
                case "TD":
                    if (operands.Count >= 2 &&
                        TryParseDouble(operands[^2].RawSlice, out double tdx) &&
                        TryParseDouble(operands[^1].RawSlice, out double tdy))
                    {
                        double oldBaseLineX = lineMatrixX;
                        double newLineX = lineMatrixX + tdx;
                        double newLineY = lineMatrixY + tdy;
                        if (tok == "TD")
                            leading = -tdy;

                        double effFs = Math.Max(4.0, activeFontSize * textMatrixScaleY);
                        double refFs = Math.Max(effFs, lastRunFontSize);
                        bool sameBaseline = hasShiftAnchor && Math.Abs(newLineY - activeShiftBaselineY) <= Math.Max(1.5, refFs * 0.30);
                        bool contiguousX = sameBaseline && Math.Abs(newLineX - prevOldEndX) <= Math.Max(0.5, refFs * 0.35);

                        lineMatrixX = newLineX;
                        lineMatrixY = newLineY;
                        originalTextX = newLineX;
                        textY = newLineY;

                        if (contiguousX && hasModifiedOnLine)
                        {
                            double origGap = Math.Max(0.0, newLineX - prevOldEndX);
                            double desiredX = Math.Ceiling((prevShiftedEndX + origGap - 1e-6) * 100.0) / 100.0;
                            double currentShiftedBaseX = oldBaseLineX + appliedTdShiftOnLine;
                            double newTdx = desiredX - currentShiftedBaseX;
                            var xOp = operands[^2];
                            sb.Remove(xOp.OutStart, xOp.OutLength);
                            sb.Insert(xOp.OutStart, newTdx.ToString("0.##", CultureInfo.InvariantCulture));
                            appliedTdShiftOnLine = desiredX - newLineX;
                            shiftedTextX = desiredX;
                        }
                        else
                        {
                            if (Math.Abs(appliedTdShiftOnLine) > 0.005)
                            {
                                double restoredTdx = tdx - appliedTdShiftOnLine;
                                var xOp = operands[^2];
                                sb.Remove(xOp.OutStart, xOp.OutLength);
                                sb.Insert(xOp.OutStart, restoredTdx.ToString("0.##", CultureInfo.InvariantCulture));
                                appliedTdShiftOnLine = 0.0;
                            }

                            if (!contiguousX)
                            {
                                hasShiftAnchor = false;
                                hasModifiedOnLine = false;
                            }

                            shiftedTextX = newLineX;
                        }
                    }
                    hasLastShiftedSubRun = false;
                    inShiftedStrikePath = false;
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "T*":
                    if (Math.Abs(appliedTdShiftOnLine) > 0.005)
                    {
                        sb.Append(string.Create(
                            CultureInfo.InvariantCulture,
                            $"{(-appliedTdShiftOnLine):0.##} {(-leading):0.##} Td"));
                        appliedTdShiftOnLine = 0.0;
                    }
                    else
                    {
                        sb.Append(tok);
                    }
                    lineMatrixY -= leading;
                    originalTextX = lineMatrixX;
                    shiftedTextX = lineMatrixX;
                    textY = lineMatrixY;
                    hasShiftAnchor = false;
                    hasModifiedOnLine = false;
                    hasLastShiftedSubRun = false;
                    inShiftedStrikePath = false;
                    operands.Clear();
                    break;
                case "re":
                    hasShiftAnchor = false;
                    hasModifiedOnLine = false;
                    hasLastShiftedSubRun = false;
                    inShiftedStrikePath = false;
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "m":
                    if (hasLastShiftedSubRun &&
                        operands.Count >= 2 &&
                        TryParseDouble(operands[^2].RawSlice, out double mx) &&
                        TryParseDouble(operands[^1].RawSlice, out double my) &&
                        Math.Abs(my - (lastSubBaselineY + (lastSubFontSize * 0.28))) <= 1.2 &&
                        Math.Abs(mx - lastSubOrigStartX) <= 0.6)
                    {
                        var mxOp = operands[^2];
                        sb.Remove(mxOp.OutStart, mxOp.OutLength);
                        sb.Insert(mxOp.OutStart, lastSubShiftedStartX.ToString("0.##", CultureInfo.InvariantCulture));
                        inShiftedStrikePath = true;
                    }
                    else
                    {
                        hasLastShiftedSubRun = false;
                        inShiftedStrikePath = false;
                    }
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "l":
                    if (inShiftedStrikePath &&
                        operands.Count >= 2 &&
                        TryParseDouble(operands[^2].RawSlice, out double lx) &&
                        TryParseDouble(operands[^1].RawSlice, out double ly) &&
                        Math.Abs(ly - (lastSubBaselineY + (lastSubFontSize * 0.28))) <= 1.2 &&
                        Math.Abs(lx - lastSubOrigEndX) <= 0.6)
                    {
                        var lxOp = operands[^2];
                        sb.Remove(lxOp.OutStart, lxOp.OutLength);
                        sb.Insert(lxOp.OutStart, lastSubShiftedEndX.ToString("0.##", CultureInfo.InvariantCulture));
                    }
                    hasLastShiftedSubRun = false;
                    inShiftedStrikePath = false;
                    sb.Append(tok);
                    operands.Clear();
                    break;
                case "BI":
                    sb.Append(tok);
                    int eiIdx = contentStream.IndexOf("EI", i, StringComparison.Ordinal);
                    int nextPos = eiIdx >= 0 ? eiIdx + 2 : contentStream.Length;
                    sb.Append(contentStream.AsSpan(i, nextPos - i));
                    i = nextPos;
                    operands.Clear();
                    break;
                case "Tj":
                case "'":
                case "\"":
                    HandleTextShowingOperator(tok, isArrayOp: false);
                    operands.Clear();
                    break;
                case "TJ":
                    HandleTextShowingOperator(tok, isArrayOp: true);
                    operands.Clear();
                    break;
                default:
                    sb.Append(tok);
                    operands.Clear();
                    break;
            }
        }

        updatedStream = sb.ToString();
        return replacedAny;
    }

    private static string DecodePdfStringOperand(string rawOperand, bool isSymbolFont = false)
    {
        if (rawOperand.StartsWith('('))
            return DecodeLatin1PackedForFont(rawOperand[1..], isSymbolFont);
        if (rawOperand.StartsWith('<') && rawOperand.EndsWith('>'))
            return DecodeLatin1PackedForFont(DecodeHexPdfString(rawOperand[1..^1]), isSymbolFont);
        return DecodeLatin1PackedForFont(rawOperand, isSymbolFont);
    }

    private static string DecodePdfArrayOperand(string arrayRaw, bool isSymbolFont = false)
    {
        var sb = new StringBuilder();
        int i = 0;
        while (i < arrayRaw.Length)
        {
            if (arrayRaw[i] == '(')
            {
                string packed = ReadPdfParenthesizedToken(arrayRaw, ref i);
                sb.Append(DecodeLatin1PackedForFont(packed, isSymbolFont));
            }
            else if (arrayRaw[i] == '<')
            {
                int start = ++i;
                while (i < arrayRaw.Length && arrayRaw[i] != '>') i++;
                string hexPacked = DecodeHexPdfString(arrayRaw[start..i]);
                sb.Append(DecodeLatin1PackedForFont(hexPacked, isSymbolFont));
                if (i < arrayRaw.Length) i++;
            }
            else if (arrayRaw[i] == '-' && i + 1 < arrayRaw.Length && char.IsAsciiDigit(arrayRaw[i + 1]))
            {
                int start = i++;
                while (i < arrayRaw.Length && (char.IsAsciiDigit(arrayRaw[i]) || arrayRaw[i] == '.')) i++;
                if (double.TryParse(arrayRaw.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double kern) && kern < -180)
                    sb.Append(' ');
            }
            else
            {
                i++;
            }
        }

        return sb.ToString();
    }

    private static string ReadPdfParenthesizedToken(string s, ref int i)
    {
        i++; // skip '('
        var sb = new StringBuilder();
        int depth = 1;
        while (i < s.Length && depth > 0)
        {
            char c = s[i++];
            if (c == '\\' && i < s.Length)
            {
                char esc = s[i++];
                switch (esc)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case '(': sb.Append('('); break;
                    case ')': sb.Append(')'); break;
                    case '\\': sb.Append('\\'); break;
                    default:
                        if (esc is >= '0' and <= '7')
                        {
                            int oct = esc - '0';
                            for (int k = 0; k < 2 && i < s.Length && s[i] is >= '0' and <= '7'; k++)
                                oct = (oct * 8) + (s[i++] - '0');
                            sb.Append((char)(oct & 0xFF));
                        }
                        else
                        {
                            sb.Append(esc);
                        }
                        break;
                }
            }
            else if (c == '(')
            {
                depth++;
                sb.Append('(');
            }
            else if (c == ')')
            {
                depth--;
                if (depth > 0)
                    sb.Append(')');
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private static string DecodeHexPdfString(string hex)
    {
        var clean = new StringBuilder(hex.Length);
        foreach (char c in hex)
        {
            if (Uri.IsHexDigit(c))
                clean.Append(c);
        }

        if ((clean.Length & 1) == 1)
            clean.Append('0');

        byte[] raw = Convert.FromHexString(clean.ToString());
        return Latin1.GetString(raw);
    }

    private static DocumentWorkerExecutionResult BuildUnsupportedResult(
        ReadOnlySpan<byte> originalBytes,
        string fileName,
        UnsupportedEditExplanation explanation)
    {
        var ingested = Ingest(fileName, ArtifactFormatters.PdfMediaType, originalBytes, renderPagePreviews: false);
        return new DocumentWorkerExecutionResult(
            ArtifactBytes: originalBytes.ToArray(),
            Sha256: ingested.Sha256,
            Format: ArtifactFormat.Pdf,
            MediaType: ArtifactFormatters.PdfMediaType,
            Summary: explanation.Summary,
            Preview: ingested.Preview!,
            UnsupportedEdit: explanation);
    }

    private static IngestedDocumentResult AttachPreviewBase64(IngestedDocumentResult ingested, IReadOnlyList<byte[]> pagePngs)
    {
        if (ingested.Preview?.Pdf is not { } pdf)
            return ingested;

        var updatedPages = pdf.Pages.Select((p, idx) =>
            idx < pagePngs.Count ? p with { PreviewPngBase64 = Convert.ToBase64String(pagePngs[idx]) } : p).ToList();

        var updatedPreview = ingested.Preview with
        {
            Pdf = pdf with { Pages = updatedPages }
        };
        return ingested with { Preview = updatedPreview };
    }

    // ==================== Spec & Revision JSON Helpers ====================

    private static (PdfDocumentSpec Spec, string? RawMarkdown) ParsePdfSpecWithMarkdown(string title, string? content, JsonElement? spec)
    {
        if (spec is { ValueKind: JsonValueKind.Object } obj)
        {
            string resolvedTitle = ReadStr(obj, "title") ?? title;
            var annots = ParsePdfAnnotationsArray(obj, "annotations", 1);

            List<PdfPageSpec>? pages = null;
            if (obj.TryGetProperty("pages", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
            {
                pages = [];
                int idx = 1;
                foreach (var pEl in pArr.EnumerateArray())
                {
                    if (pEl.ValueKind == JsonValueKind.String)
                    {
                        pages.Add(new PdfPageSpec($"{resolvedTitle} — Page {idx++}", [pEl.GetString() ?? ""]));
                    }
                    else if (pEl.ValueKind == JsonValueKind.Object)
                    {
                        string h = ReadStr(pEl, "heading") ?? ReadStr(pEl, "title") ?? $"{resolvedTitle} — Page {idx}";
                        var lines = ReadStrList(pEl, "lines");
                        if (lines.Count == 0 && ReadStr(pEl, "text") is { } singleText)
                            lines = singleText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
                        if (lines.Count == 0 && ReadStr(pEl, "body") is { } bodyText)
                            lines = bodyText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
                        var pAnnots = ParsePdfAnnotationsArray(pEl, "annotations", idx);
                        pages.Add(new PdfPageSpec(h, lines, pAnnots));
                        idx++;
                    }
                }
            }

            List<PdfSectionSpec>? sections = null;
            if (obj.TryGetProperty("sections", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
            {
                sections = [];
                foreach (var sEl in sArr.EnumerateArray())
                {
                    string h = ReadStr(sEl, "heading") ?? ReadStr(sEl, "title") ?? "";
                    var paras = ReadStrList(sEl, "paragraphs");
                    if (paras.Count == 0 && ReadStr(sEl, "body") is { } b)
                        paras = [b];
                    if (paras.Count == 0 && ReadStr(sEl, "content") is { } c)
                        paras = [c];
                    bool newPage = sEl.TryGetProperty("startNewPage", out var np) && np.ValueKind == JsonValueKind.True;
                    sections.Add(new PdfSectionSpec(h, paras, newPage));
                }
            }

            if (pages is { Count: > 0 } || sections is { Count: > 0 })
            {
                return (new PdfDocumentSpec(resolvedTitle, sections, pages, annots), null);
            }

            string? specMarkdown = ReadStr(obj, "markdown") ?? ReadStr(obj, "content") ?? content;
            if (!string.IsNullOrWhiteSpace(specMarkdown))
            {
                return (new PdfDocumentSpec(resolvedTitle, Annotations: annots), specMarkdown);
            }
        }

        if (!string.IsNullOrWhiteSpace(content))
        {
            return (new PdfDocumentSpec(title), content);
        }

        return (new PdfDocumentSpec(
            title,
            Pages:
            [
                new PdfPageSpec(title, ["Executive summary and key metrics.", "Generated as a paginated ISO 32000-1 PDF 1.7 artifact."]),
                new PdfPageSpec($"{title} — Operational Details", ["Detailed verification findings and next actions.", "Supports page previews, annotations, page replacement, and WinAnsi text edits."])
            ]), null);
    }

    private static (PdfRevisionOperations Ops, string? ReplaceMarkdown, string? AppendMarkdown) ParsePdfRevisionOperationsWithMarkdown(
        string? content,
        JsonElement? operations)
    {
        PdfReplacePageSpec? replacePage = null;
        var addAnnots = new List<PdfAnnotationSpec>();
        var textEdits = new List<PdfTextEditSpec>();
        string? replaceMarkdown = null;
        string? appendMarkdown = null;

        if (operations is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("replacePage", out var rp) && rp.ValueKind == JsonValueKind.Object)
            {
                int pageNum = ReadInt(rp, "pageNumber") ?? ReadInt(rp, "page") ?? 1;
                string heading = ReadStr(rp, "heading") ?? ReadStr(rp, "title") ?? $"Updated Page {pageNum}";
                var lines = ReadStrList(rp, "lines");
                if (lines.Count == 0 && ReadStr(rp, "text") is { } t)
                    lines = [t];
                if (lines.Count == 0 && ReadStr(rp, "content") is { } c)
                    lines = [c];
                replacePage = new PdfReplacePageSpec(pageNum, heading, lines);
            }

            addAnnots.AddRange(ParsePdfAnnotationsArray(obj, "addAnnotations", 1));
            if (obj.TryGetProperty("addAnnotation", out var singleAnn) && singleAnn.ValueKind == JsonValueKind.Object)
            {
                addAnnots.Add(ParseSinglePdfAnnotation(singleAnn, 1));
            }

            if (obj.TryGetProperty("textEdits", out var teArr) && teArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var te in teArr.EnumerateArray())
                {
                    textEdits.Add(new PdfTextEditSpec(
                        ReadInt(te, "pageNumber") ?? ReadInt(te, "page"),
                        ReadStr(te, "findText") ?? ReadStr(te, "find") ?? "",
                        ReadStr(te, "replaceText") ?? ReadStr(te, "replace") ?? ""));
                }
            }
            else if (obj.TryGetProperty("editText", out var et) && et.ValueKind == JsonValueKind.Object)
            {
                textEdits.Add(new PdfTextEditSpec(
                    ReadInt(et, "pageNumber") ?? ReadInt(et, "page"),
                    ReadStr(et, "findText") ?? ReadStr(et, "find") ?? "",
                    ReadStr(et, "replaceText") ?? ReadStr(et, "replace") ?? ""));
            }
            else if (ReadStr(obj, "findText") is not null)
            {
                textEdits.Add(new PdfTextEditSpec(
                    ReadInt(obj, "pageNumber") ?? ReadInt(obj, "page"),
                    ReadStr(obj, "findText") ?? "",
                    ReadStr(obj, "replaceText") ?? ""));
            }

            appendMarkdown = ReadStr(obj, "appendMarkdown") ?? ReadStr(obj, "appendContent") ?? ReadStr(obj, "appendText");
            replaceMarkdown = ReadStr(obj, "replaceContent") ?? ReadStr(obj, "markdown");

            if (replacePage is null &&
                addAnnots.Count == 0 &&
                textEdits.Count == 0 &&
                string.IsNullOrWhiteSpace(appendMarkdown) &&
                string.IsNullOrWhiteSpace(replaceMarkdown) &&
                !string.IsNullOrWhiteSpace(content))
            {
                replaceMarkdown = content;
            }
        }
        else if (!string.IsNullOrWhiteSpace(content))
        {
            replaceMarkdown = content;
        }

        return (new PdfRevisionOperations(replacePage, addAnnots, textEdits), replaceMarkdown, appendMarkdown);
    }

    private static List<PdfAnnotationSpec> ParsePdfAnnotationsArray(JsonElement obj, string prop, int defaultPage)
    {
        var list = new List<PdfAnnotationSpec>();
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object)
                    list.Add(ParseSinglePdfAnnotation(item, defaultPage));
            }
        }

        return list;
    }

    private static PdfAnnotationSpec ParseSinglePdfAnnotation(JsonElement el, int defaultPage)
    {
        int page = ReadInt(el, "pageNumber") ?? ReadInt(el, "page") ?? defaultPage;
        if (ReadStr(el, "anchorRef") is { } anchor)
        {
            string digits = new string(anchor.TakeWhile(static c => c != '@').Where(char.IsAsciiDigit).ToArray());
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedPage) && parsedPage >= 1)
                page = parsedPage;
        }

        double x = 72, y = 660, w = 220, h = 36;
        if (el.TryGetProperty("rect", out var rObj) && rObj.ValueKind == JsonValueKind.Object)
        {
            x = ReadDouble(rObj, "x") ?? x;
            y = ReadDouble(rObj, "y") ?? y;
            w = ReadDouble(rObj, "width") ?? w;
            h = ReadDouble(rObj, "height") ?? h;
        }
        else
        {
            x = ReadDouble(el, "x") ?? x;
            y = ReadDouble(el, "y") ?? y;
            w = ReadDouble(el, "width") ?? w;
            h = ReadDouble(el, "height") ?? h;
        }

        return new PdfAnnotationSpec(
            PageNumber: Math.Max(1, page),
            Contents: ReadStr(el, "contents") ?? ReadStr(el, "note") ?? "",
            Author: ReadStr(el, "author") ?? "Kittex",
            Subtype: ReadStr(el, "subtype") ?? "Text",
            X: x,
            Y: y,
            Width: w,
            Height: h);
    }

    // ==================== Low-Level PDF / Encoding & AFM Typography Utilities ====================

    private const double AscentRatio = 0.82;

    private static readonly ushort[] HelveticaAfmWidths = BuildHelveticaAfmWidths(bold: false);
    private static readonly ushort[] HelveticaBoldAfmWidths = BuildHelveticaAfmWidths(bold: true);
    private static readonly ushort[] SymbolAfmWidths = BuildSymbolAfmWidths();

    private sealed record PdfEncodedSubRun(
        string FontSlot,
        byte[] EncodedBytes,
        string UnicodeText,
        double FontSizePt,
        double WidthPt,
        byte R,
        byte G,
        byte B,
        bool Strikethrough = false);

    private static bool IsSingleLinePdfEditEncodable(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (char.IsSurrogate(ch))
                return false;
            if (ch < 0x20 && ch is not '\t')
                return false;
            if (!TryEncodeWinAnsiByte(ch, out _) && !TryEncodeSymbolByte(ch, out _))
                return false;
        }

        return true;
    }

    private static bool IsWinAnsiEncodable(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (char.IsSurrogate(ch))
                return false;
            if (ch < 0x20 && ch is not '\t')
                return false;
            if (!TryEncodeWinAnsiByte(ch, out _))
                return false;
        }

        return true;
    }

    private static bool TryEncodeWinAnsiByte(char ch, out byte code)
    {
        if (ch == '\t' || ch == '\u00A0')
        {
            code = 0x20;
            return true;
        }

        if (ch is >= (char)0x20 and <= (char)0x7E)
        {
            code = (byte)ch;
            return true;
        }

        if (ch is >= (char)0xA1 and <= (char)0xFF)
        {
            code = (byte)ch;
            return true;
        }

        switch (ch)
        {
            case '\u20AC': code = 0x80; return true; // €
            case '\u201A': code = 0x82; return true; // ‚
            case '\u0192': code = 0x83; return true; // ƒ
            case '\u201E': code = 0x84; return true; // „
            case '\u2026': code = 0x85; return true; // …
            case '\u2020': code = 0x86; return true; // †
            case '\u2021': code = 0x87; return true; // ‡
            case '\u02C6': code = 0x88; return true; // ˆ
            case '\u2030': code = 0x89; return true; // ‰
            case '\u0160': code = 0x8A; return true; // Š
            case '\u2039': code = 0x8B; return true; // ‹
            case '\u0152': code = 0x8C; return true; // Œ
            case '\u017D': code = 0x8E; return true; // Ž
            case '\u2018': code = 0x91; return true; // ‘
            case '\u2019': code = 0x92; return true; // ’
            case '\u201C': code = 0x93; return true; // “
            case '\u201D': code = 0x94; return true; // ”
            case '\u2022': code = 0x95; return true; // •
            case '\u2013': code = 0x96; return true; // –
            case '\u2014': code = 0x97; return true; // —
            case '\u02DC': code = 0x98; return true; // ˜
            case '\u2122': code = 0x99; return true; // ™
            case '\u0161': code = 0x9A; return true; // š
            case '\u203A': code = 0x9B; return true; // ›
            case '\u0153': code = 0x9C; return true; // œ
            case '\u017E': code = 0x9E; return true; // ž
            case '\u0178': code = 0x9F; return true; // Ÿ
            case '\u2010':
            case '\u2011': code = 0x2D; return true; // ‐ / ‑ -> -
            case '\u2012': code = 0x96; return true; // ‒ -> –
            case '\u2015': code = 0x97; return true; // ― -> —
            case '\u2032': code = 0x27; return true; // ′ -> '
            default:
                code = 0;
                return false;
        }
    }

    private static char DecodeWinAnsiByte(byte b) => b switch
    {
        0x80 => '\u20AC',
        0x82 => '\u201A',
        0x83 => '\u0192',
        0x84 => '\u201E',
        0x85 => '\u2026',
        0x86 => '\u2020',
        0x87 => '\u2021',
        0x88 => '\u02C6',
        0x89 => '\u2030',
        0x8A => '\u0160',
        0x8B => '\u2039',
        0x8C => '\u0152',
        0x8E => '\u017D',
        0x91 => '\u2018',
        0x92 => '\u2019',
        0x93 => '\u201C',
        0x94 => '\u201D',
        0x95 => '\u2022',
        0x96 => '\u2013',
        0x97 => '\u2014',
        0x98 => '\u02DC',
        0x99 => '\u2122',
        0x9A => '\u0161',
        0x9B => '\u203A',
        0x9C => '\u0153',
        0x9E => '\u017E',
        0x9F => '\u0178',
        0xA0 => ' ',
        _ => (char)b
    };

    private static bool TryEncodeSymbolByte(char ch, out byte code)
    {
        switch (ch)
        {
            case '\u2194': code = 0xAB; return true; // ↔
            case '\u2190': code = 0xAC; return true; // ←
            case '\u2191': code = 0xAD; return true; // ↑
            case '\u2192': code = 0xAE; return true; // →
            case '\u2193': code = 0xAF; return true; // ↓
            case '\u21D4': code = 0xDB; return true; // ⇔
            case '\u21D0': code = 0xDC; return true; // ⇐
            case '\u21D1': code = 0xDD; return true; // ⇑
            case '\u21D2': code = 0xDE; return true; // ⇒
            case '\u21D3': code = 0xDF; return true; // ⇓
            case '\u2264': code = 0xA3; return true; // ≤
            case '\u2044': code = 0xA4; return true; // ⁄
            case '\u221E': code = 0xA5; return true; // ∞
            case '\u2663': code = 0xA7; return true; // ♣
            case '\u2666': code = 0xA8; return true; // ♦
            case '\u2665': code = 0xA9; return true; // ♥
            case '\u2660': code = 0xAA; return true; // ♠
            case '\u2033': code = 0xB2; return true; // ″
            case '\u2265': code = 0xB3; return true; // ≥
            case '\u221D': code = 0xB5; return true; // ∝
            case '\u2202': code = 0xB6; return true; // ∂
            case '\u2260': code = 0xB9; return true; // ≠
            case '\u2261': code = 0xBA; return true; // ≡
            case '\u2248': code = 0xBB; return true; // ≈
            case '\u2297': code = 0xC4; return true; // ⊗
            case '\u2295': code = 0xC5; return true; // ⊕
            case '\u2205': code = 0xC6; return true; // ∅
            case '\u2229': code = 0xC7; return true; // ∩
            case '\u222A': code = 0xC8; return true; // ∪
            case '\u2283': code = 0xC9; return true; // ⊃
            case '\u2287': code = 0xCA; return true; // ⊇
            case '\u2284': code = 0xCB; return true; // ⊄
            case '\u2282': code = 0xCC; return true; // ⊂
            case '\u2286': code = 0xCD; return true; // ⊆
            case '\u2208': code = 0xCE; return true; // ∈
            case '\u2209': code = 0xCF; return true; // ∉
            case '\u2220': code = 0xD0; return true; // ∠
            case '\u2207': code = 0xD1; return true; // ∇
            case '\u220F': code = 0xD5; return true; // ∏
            case '\u221A': code = 0xD6; return true; // √
            case '\u22C5': code = 0xD7; return true; // ⋅
            case '\u2227': code = 0xD9; return true; // ∧
            case '\u2228': code = 0xDA; return true; // ∨
            case '\u25CA': code = 0xE0; return true; // ◊
            case '\u2211': code = 0xE5; return true; // ∑
            case '\u222B': code = 0xF2; return true; // ∫
            case '\u2200': code = 0x22; return true; // ∀
            case '\u2203': code = 0x24; return true; // ∃
            case '\u220B': code = 0x27; return true; // ∋
            case '\u2217': code = 0x2A; return true; // ∗
            case '\u2212': code = 0x2D; return true; // −
            case '\u2245': code = 0x40; return true; // ≅
            case '\u2234': code = 0x5C; return true; // ∴
            case '\u22A5': code = 0x5E; return true; // ⊥
            // Greek uppercase
            case '\u0391': code = 0x41; return true; // Α
            case '\u0392': code = 0x42; return true; // Β
            case '\u03A7': code = 0x43; return true; // Χ
            case '\u0394':
            case '\u2206': code = 0x44; return true; // Δ
            case '\u0395': code = 0x45; return true; // Ε
            case '\u03A6': code = 0x46; return true; // Φ
            case '\u0393': code = 0x47; return true; // Γ
            case '\u0397': code = 0x48; return true; // Η
            case '\u0399': code = 0x49; return true; // Ι
            case '\u039A': code = 0x4B; return true; // Κ
            case '\u039B': code = 0x4C; return true; // Λ
            case '\u039C': code = 0x4D; return true; // Μ
            case '\u039D': code = 0x4E; return true; // Ν
            case '\u039F': code = 0x4F; return true; // Ο
            case '\u03A0': code = 0x50; return true; // Π
            case '\u0398': code = 0x51; return true; // Θ
            case '\u03A1': code = 0x52; return true; // Ρ
            case '\u03A3': code = 0x53; return true; // Σ
            case '\u03A4': code = 0x54; return true; // Τ
            case '\u03A5': code = 0x55; return true; // Υ
            case '\u03C2': code = 0x56; return true; // ς
            case '\u03A9':
            case '\u2126': code = 0x57; return true; // Ω
            case '\u039E': code = 0x58; return true; // Ξ
            case '\u03A8': code = 0x59; return true; // Ψ
            case '\u0396': code = 0x5A; return true; // Ζ
            // Greek lowercase
            case '\u03B1': code = 0x61; return true; // α
            case '\u03B2': code = 0x62; return true; // β
            case '\u03C7': code = 0x63; return true; // χ
            case '\u03B4': code = 0x64; return true; // δ
            case '\u03B5': code = 0x65; return true; // ε
            case '\u03C6': code = 0x66; return true; // φ
            case '\u03B3': code = 0x67; return true; // γ
            case '\u03B7': code = 0x68; return true; // η
            case '\u03B9': code = 0x69; return true; // ι
            case '\u03BA': code = 0x6B; return true; // κ
            case '\u03BB': code = 0x6C; return true; // λ
            case '\u03BC': code = 0x6D; return true; // μ
            case '\u03BD': code = 0x6E; return true; // ν
            case '\u03BF': code = 0x6F; return true; // ο
            case '\u03C0': code = 0x70; return true; // π
            case '\u03B8': code = 0x71; return true; // θ
            case '\u03C1': code = 0x72; return true; // ρ
            case '\u03C3': code = 0x73; return true; // σ
            case '\u03C4': code = 0x74; return true; // τ
            case '\u03C5': code = 0x75; return true; // υ
            case '\u03C9': code = 0x77; return true; // ω
            case '\u03BE': code = 0x78; return true; // ξ
            case '\u03C8': code = 0x79; return true; // ψ
            case '\u03B6': code = 0x7A; return true; // ζ
            default:
                code = 0;
                return false;
        }
    }

    private static char DecodeSymbolByte(byte b) => b switch
    {
        0x22 => '\u2200',
        0x24 => '\u2203',
        0x27 => '\u220B',
        0x2A => '\u2217',
        0x2D => '\u2212',
        0x40 => '\u2245',
        0x41 => '\u0391',
        0x42 => '\u0392',
        0x43 => '\u03A7',
        0x44 => '\u0394',
        0x45 => '\u0395',
        0x46 => '\u03A6',
        0x47 => '\u0393',
        0x48 => '\u0397',
        0x49 => '\u0399',
        0x4B => '\u039A',
        0x4C => '\u039B',
        0x4D => '\u039C',
        0x4E => '\u039D',
        0x4F => '\u039F',
        0x50 => '\u03A0',
        0x51 => '\u0398',
        0x52 => '\u03A1',
        0x53 => '\u03A3',
        0x54 => '\u03A4',
        0x55 => '\u03A5',
        0x56 => '\u03C2',
        0x57 => '\u03A9',
        0x58 => '\u039E',
        0x59 => '\u03A8',
        0x5A => '\u0396',
        0x5C => '\u2234',
        0x5E => '\u22A5',
        0x61 => '\u03B1',
        0x62 => '\u03B2',
        0x63 => '\u03C7',
        0x64 => '\u03B4',
        0x65 => '\u03B5',
        0x66 => '\u03C6',
        0x67 => '\u03B3',
        0x68 => '\u03B7',
        0x69 => '\u03B9',
        0x6B => '\u03BA',
        0x6C => '\u03BB',
        0x6D => '\u03BC',
        0x6E => '\u03BD',
        0x6F => '\u03BF',
        0x70 => '\u03C0',
        0x71 => '\u03B8',
        0x72 => '\u03C1',
        0x73 => '\u03C3',
        0x74 => '\u03C4',
        0x75 => '\u03C5',
        0x77 => '\u03C9',
        0x78 => '\u03BE',
        0x79 => '\u03C8',
        0x7A => '\u03B6',
        0xA0 => '\u20AC',
        0xA2 => '\u2032',
        0xA3 => '\u2264',
        0xA4 => '\u2044',
        0xA5 => '\u221E',
        0xA6 => '\u0192',
        0xA7 => '\u2663',
        0xA8 => '\u2666',
        0xA9 => '\u2665',
        0xAA => '\u2660',
        0xAB => '\u2194',
        0xAC => '\u2190',
        0xAD => '\u2191',
        0xAE => '\u2192',
        0xAF => '\u2193',
        0xB0 => '\u00B0',
        0xB1 => '\u00B1',
        0xB2 => '\u2033',
        0xB3 => '\u2265',
        0xB4 => '\u00D7',
        0xB5 => '\u221D',
        0xB6 => '\u2202',
        0xB7 => '\u2022',
        0xB8 => '\u00F7',
        0xB9 => '\u2260',
        0xBA => '\u2261',
        0xBB => '\u2248',
        0xBC => '\u2026',
        0xC4 => '\u2297',
        0xC5 => '\u2295',
        0xC6 => '\u2205',
        0xC7 => '\u2229',
        0xC8 => '\u222A',
        0xC9 => '\u2283',
        0xCA => '\u2287',
        0xCB => '\u2284',
        0xCC => '\u2282',
        0xCD => '\u2286',
        0xCE => '\u2208',
        0xCF => '\u2209',
        0xD0 => '\u2220',
        0xD1 => '\u2207',
        0xD5 => '\u220F',
        0xD6 => '\u221A',
        0xD7 => '\u22C5',
        0xD8 => '\u00AC',
        0xD9 => '\u2227',
        0xDA => '\u2228',
        0xDB => '\u21D4',
        0xDC => '\u21D0',
        0xDD => '\u21D1',
        0xDE => '\u21D2',
        0xDF => '\u21D3',
        0xE0 => '\u25CA',
        0xE5 => '\u2211',
        0xF2 => '\u222B',
        _ => (char)b
    };

    private static string DecodeRawPdfBytesForFont(ReadOnlySpan<byte> rawBytes, bool isSymbolFont)
    {
        var sb = new StringBuilder(rawBytes.Length);
        foreach (byte b in rawBytes)
        {
            sb.Append(isSymbolFont ? DecodeSymbolByte(b) : DecodeWinAnsiByte(b));
        }

        return sb.ToString();
    }

    private static string PreprocessUnicodeForPdf(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return "";

        var sb = new StringBuilder(input.Length + 8);
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
                    i++;
                continue;
            }

            if (char.IsLowSurrogate(c) || c is '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u00AD')
                continue;

            switch (c)
            {
                case '\u2610': sb.Append("[ ]"); break;
                case '\u2611':
                case '\u2612':
                case '\u2713':
                case '\u2714':
                case '\u2717':
                case '\u2718': sb.Append("[x]"); break;
                case '\u25E6':
                case '\u25AA':
                case '\u25AB':
                case '\u25B8':
                case '\u25CF':
                case '\u2023': sb.Append('\u2022'); break;
                case '\u27F6':
                case '\u21A6': sb.Append('\u2192'); break;
                case '\u27F5': sb.Append('\u2190'); break;
                case '\u27F7': sb.Append('\u2194'); break;
                default:
                    sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Encodes a string into raw Latin1-packed WinAnsi bytes for places that cannot switch fonts
    /// (such as PDF /Annot /Contents or in-place single-font Tj replacements), without ever emitting '?' fallbacks.
    /// </summary>
    private static string EncodeWinAnsiOrCleanAscii(string text)
    {
        string clean = PreprocessUnicodeForPdf(text);
        var sb = new StringBuilder(clean.Length);
        foreach (char ch in clean)
        {
            if (TryEncodeWinAnsiByte(ch, out byte b))
            {
                sb.Append((char)b);
            }
            else
            {
                string? asciiFallback = ch switch
                {
                    '\u2192' or '\u21D2' => "->",
                    '\u2190' or '\u21D0' => "<-",
                    '\u2194' or '\u21D4' => "<->",
                    '\u2191' or '\u21D1' => "^",
                    '\u2193' or '\u21D3' => "v",
                    '\u2264' => "<=",
                    '\u2265' => ">=",
                    '\u2260' => "!=",
                    '\u2248' => "~=",
                    '\u2261' => "==",
                    '\u221E' => "inf",
                    '\u2212' => "-",
                    _ => null
                };
                if (asciiFallback is not null)
                    sb.Append(asciiFallback);
            }
        }

        return sb.ToString();
    }

    private static string SanitizeWinAnsi(string text) => EncodeWinAnsiOrCleanAscii(text);

    private static string EscapePdfLiteral(string latin1Packed)
    {
        var sb = new StringBuilder(latin1Packed.Length + 8);
        foreach (char ch in latin1Packed)
        {
            switch (ch)
            {
                case '\\': sb.Append(@"\\"); break;
                case '(': sb.Append(@"\("); break;
                case ')': sb.Append(@"\)"); break;
                case '\r': sb.Append(@"\r"); break;
                case '\n': sb.Append(@"\n"); break;
                default:
                    sb.Append(ch);
                    break;
            }
        }

        return sb.ToString();
    }

    private static string EscapePdfBytesLiteral(ReadOnlySpan<byte> encodedBytes)
    {
        var sb = new StringBuilder(encodedBytes.Length + 8);
        foreach (byte b in encodedBytes)
        {
            switch (b)
            {
                case (byte)'\\': sb.Append(@"\\"); break;
                case (byte)'(': sb.Append(@"\("); break;
                case (byte)')': sb.Append(@"\)"); break;
                case (byte)'\r': sb.Append(@"\r"); break;
                case (byte)'\n': sb.Append(@"\n"); break;
                default:
                    if (b is >= 0x20 and <= 0x7E)
                    {
                        sb.Append((char)b);
                    }
                    else
                    {
                        // ISO 32000-1 7.3.4.2 3-digit octal escape keeps stream 100% 7-bit ASCII clean
                        int d2 = (b >> 6) & 0x7;
                        int d1 = (b >> 3) & 0x7;
                        int d0 = b & 0x7;
                        sb.Append('\\');
                        sb.Append((char)('0' + d2));
                        sb.Append((char)('0' + d1));
                        sb.Append((char)('0' + d0));
                    }
                    break;
            }
        }

        return sb.ToString();
    }

    private static string SelectBaseFontSlot(bool bold, bool italic, bool code)
    {
        if (code) return "/F3";
        if (bold && italic) return "/F6";
        if (bold) return "/F2";
        if (italic) return "/F4";
        return "/F1";
    }

    private static double GetGlyphWidthPt(string fontSlot, byte code, double fontSizePt)
    {
        int afmUnits = fontSlot switch
        {
            "/F3" => 600,
            "/F5" => SymbolAfmWidths[code],
            "/F2" or "/F6" => HelveticaBoldAfmWidths[code],
            _ => HelveticaAfmWidths[code]
        };
        return (afmUnits * fontSizePt) / 1000.0;
    }

    private static double MeasureDecodedRunWidthPt(string unicodeText, string fontSlot, double fontSizePt)
    {
        if (string.IsNullOrEmpty(unicodeText))
            return 0.0;

        bool symbolFont = string.Equals(fontSlot, "/F5", StringComparison.OrdinalIgnoreCase);
        double total = 0.0;
        foreach (char ch in unicodeText)
        {
            if (symbolFont && TryEncodeSymbolByte(ch, out byte symB))
            {
                total += GetGlyphWidthPt("/F5", symB, fontSizePt);
            }
            else if (TryEncodeWinAnsiByte(ch, out byte winB))
            {
                total += GetGlyphWidthPt(fontSlot, winB, fontSizePt);
            }
            else if (TryEncodeSymbolByte(ch, out byte symFallback))
            {
                total += GetGlyphWidthPt("/F5", symFallback, fontSizePt);
            }
            else
            {
                total += 0.52 * fontSizePt;
            }
        }

        return total;
    }

    private static List<PdfEncodedSubRun> SplitTextIntoEncodedSubRuns(
        string rawText,
        string baseFontSlot,
        double fontSizePt,
        byte r,
        byte g,
        byte b,
        bool strikethrough = false)
    {
        var result = new List<PdfEncodedSubRun>();
        string clean = PreprocessUnicodeForPdf(rawText);
        if (clean.Length == 0)
            return result;

        string activeSlot = "";
        var byteBuf = new List<byte>(clean.Length);
        var charBuf = new StringBuilder(clean.Length);
        double widthAcc = 0.0;

        void Flush()
        {
            if (byteBuf.Count == 0)
                return;

            result.Add(new PdfEncodedSubRun(
                FontSlot: activeSlot,
                EncodedBytes: byteBuf.ToArray(),
                UnicodeText: charBuf.ToString(),
                FontSizePt: fontSizePt,
                WidthPt: widthAcc,
                R: r,
                G: g,
                B: b,
                Strikethrough: strikethrough));
            byteBuf.Clear();
            charBuf.Clear();
            widthAcc = 0.0;
        }

        foreach (char ch in clean)
        {
            string targetSlot;
            byte encodedByte;

            if (TryEncodeWinAnsiByte(ch, out byte winByte))
            {
                targetSlot = baseFontSlot;
                encodedByte = winByte;
            }
            else if (TryEncodeSymbolByte(ch, out byte symByte))
            {
                targetSlot = "/F5";
                encodedByte = symByte;
            }
            else
            {
                // Skip unsupported non-WinAnsi/non-Symbol glyph cleanly (NEVER emit '?')
                continue;
            }

            if (activeSlot.Length > 0 && !string.Equals(activeSlot, targetSlot, StringComparison.Ordinal))
            {
                Flush();
            }

            activeSlot = targetSlot;
            byteBuf.Add(encodedByte);
            charBuf.Append(ch);
            widthAcc += GetGlyphWidthPt(targetSlot, encodedByte, fontSizePt);
        }

        Flush();
        return result;
    }

    private static double EstimateWinAnsiWidthPt(string s, double fontSize, string fontSlot = "/F1") =>
        MeasureDecodedRunWidthPt(PreprocessUnicodeForPdf(s), fontSlot, fontSize);

    private static ushort[] BuildHelveticaAfmWidths(bool bold)
    {
        var w = new ushort[256];
        Array.Fill(w, (ushort)(bold ? 584 : 556));

        w[0x20] = 278;
        w['!'] = (ushort)(bold ? 333 : 278);
        w['"'] = (ushort)(bold ? 474 : 355);
        w['#'] = 556;
        w['$'] = 556;
        w['%'] = 889;
        w['&'] = (ushort)(bold ? 722 : 667);
        w['\''] = (ushort)(bold ? 238 : 191);
        w['('] = 333;
        w[')'] = 333;
        w['*'] = 389;
        w['+'] = 584;
        w[','] = 278;
        w['-'] = 333;
        w['.'] = 278;
        w['/'] = 278;
        for (int c = '0'; c <= '9'; c++) w[c] = 556;
        w[':'] = (ushort)(bold ? 333 : 278);
        w[';'] = (ushort)(bold ? 333 : 278);
        w['<'] = 584;
        w['='] = 584;
        w['>'] = 584;
        w['?'] = (ushort)(bold ? 611 : 556);
        w['@'] = (ushort)(bold ? 975 : 1015);

        w['A'] = (ushort)(bold ? 722 : 667);
        w['B'] = (ushort)(bold ? 722 : 667);
        w['C'] = 722;
        w['D'] = 722;
        w['E'] = 667;
        w['F'] = 611;
        w['G'] = 778;
        w['H'] = 722;
        w['I'] = 278;
        w['J'] = (ushort)(bold ? 556 : 500);
        w['K'] = (ushort)(bold ? 722 : 667);
        w['L'] = (ushort)(bold ? 611 : 556);
        w['M'] = 833;
        w['N'] = 722;
        w['O'] = 778;
        w['P'] = 667;
        w['Q'] = 778;
        w['R'] = 722;
        w['S'] = 667;
        w['T'] = 611;
        w['U'] = 722;
        w['V'] = 667;
        w['W'] = 944;
        w['X'] = 667;
        w['Y'] = 667;
        w['Z'] = 611;

        w['['] = (ushort)(bold ? 333 : 278);
        w['\\'] = 278;
        w[']'] = (ushort)(bold ? 333 : 278);
        w['^'] = (ushort)(bold ? 584 : 469);
        w['_'] = 556;
        w['`'] = 333;

        w['a'] = 556;
        w['b'] = (ushort)(bold ? 611 : 556);
        w['c'] = (ushort)(bold ? 556 : 500);
        w['d'] = (ushort)(bold ? 611 : 556);
        w['e'] = 556;
        w['f'] = (ushort)(bold ? 333 : 278);
        w['g'] = (ushort)(bold ? 611 : 556);
        w['h'] = (ushort)(bold ? 611 : 556);
        w['i'] = (ushort)(bold ? 278 : 222);
        w['j'] = (ushort)(bold ? 278 : 222);
        w['k'] = (ushort)(bold ? 556 : 500);
        w['l'] = (ushort)(bold ? 278 : 222);
        w['m'] = (ushort)(bold ? 889 : 833);
        w['n'] = (ushort)(bold ? 611 : 556);
        w['o'] = (ushort)(bold ? 611 : 556);
        w['p'] = (ushort)(bold ? 611 : 556);
        w['q'] = (ushort)(bold ? 611 : 556);
        w['r'] = (ushort)(bold ? 389 : 333);
        w['s'] = (ushort)(bold ? 556 : 500);
        w['t'] = (ushort)(bold ? 333 : 278);
        w['u'] = (ushort)(bold ? 611 : 556);
        w['v'] = (ushort)(bold ? 556 : 500);
        w['w'] = (ushort)(bold ? 778 : 722);
        w['x'] = (ushort)(bold ? 556 : 500);
        w['y'] = (ushort)(bold ? 556 : 500);
        w['z'] = 500;

        w['{'] = (ushort)(bold ? 389 : 334);
        w['|'] = (ushort)(bold ? 280 : 260);
        w['}'] = (ushort)(bold ? 389 : 334);
        w['~'] = 584;

        // WinAnsi 0x80..0x9F
        w[0x80] = 556;  // €
        w[0x82] = (ushort)(bold ? 278 : 222);
        w[0x83] = (ushort)(bold ? 611 : 556);
        w[0x84] = (ushort)(bold ? 500 : 333);
        w[0x85] = 1000; // …
        w[0x86] = 556;
        w[0x87] = 556;
        w[0x88] = 333;
        w[0x89] = 1000;
        w[0x8A] = 667;
        w[0x8B] = 333;
        w[0x8C] = 1000;
        w[0x8E] = 611;
        w[0x91] = (ushort)(bold ? 278 : 222); // ‘
        w[0x92] = (ushort)(bold ? 278 : 222); // ’
        w[0x93] = (ushort)(bold ? 500 : 333); // “
        w[0x94] = (ushort)(bold ? 500 : 333); // ”
        w[0x95] = 350;  // •
        w[0x96] = 556;  // –
        w[0x97] = 1000; // —
        w[0x98] = 333;
        w[0x99] = 1000; // ™
        w[0x9A] = (ushort)(bold ? 556 : 500);
        w[0x9B] = 333;
        w[0x9C] = 944;
        w[0x9E] = 500;
        w[0x9F] = 667;

        // Selected Latin-1 symbols
        w[0xA0] = 278;
        w[0xA7] = 556; // §
        w[0xA9] = 737; // ©
        w[0xAE] = 737; // ®
        w[0xB0] = 400; // °
        w[0xB1] = 584; // ±
        w[0xB7] = 278; // ·
        w[0xD7] = 584; // ×
        w[0xF7] = 584; // ÷
        return w;
    }

    private static ushort[] BuildSymbolAfmWidths()
    {
        var w = new ushort[256];
        Array.Fill(w, (ushort)549);

        w[0x20] = 250;
        w[0x22] = 713;  // ∀
        w[0x24] = 549;  // ∃
        w[0x27] = 439;  // ∋
        w[0x2A] = 500;  // ∗
        w[0x2D] = 549;  // −
        w[0x40] = 549;  // ≅
        w[0x44] = 612;  // Δ
        w[0x50] = 768;  // Π
        w[0x53] = 592;  // Σ
        w[0x57] = 768;  // Ω
        w[0x5C] = 863;  // ∴
        w[0x5E] = 658;  // ⊥
        w[0x61] = 631;  // α
        w[0x62] = 549;  // β
        w[0x64] = 494;  // δ
        w[0x65] = 439;  // ε
        w[0x6C] = 549;  // λ
        w[0x6D] = 576;  // μ
        w[0x70] = 549;  // π
        w[0x73] = 603;  // σ
        w[0xA3] = 549;  // ≤
        w[0xA4] = 167;  // ⁄
        w[0xA5] = 713;  // ∞
        w[0xA7] = 753;  // ♣
        w[0xA8] = 753;  // ♦
        w[0xA9] = 753;  // ♥
        w[0xAA] = 753;  // ♠
        w[0xAB] = 1042; // ↔
        w[0xAC] = 987;  // ←
        w[0xAD] = 603;  // ↑
        w[0xAE] = 987;  // →
        w[0xAF] = 603;  // ↓
        w[0xB0] = 400;  // °
        w[0xB1] = 549;  // ±
        w[0xB2] = 411;  // ″
        w[0xB3] = 549;  // ≥
        w[0xB4] = 549;  // ×
        w[0xB5] = 713;  // ∝
        w[0xB6] = 494;  // ∂
        w[0xB7] = 460;  // •
        w[0xB8] = 549;  // ÷
        w[0xB9] = 549;  // ≠
        w[0xBA] = 549;  // ≡
        w[0xBB] = 549;  // ≈
        w[0xBC] = 1000; // …
        w[0xC4] = 768;  // ⊗
        w[0xC5] = 768;  // ⊕
        w[0xC6] = 823;  // ∅
        w[0xC7] = 768;  // ∩
        w[0xC8] = 768;  // ∪
        w[0xCE] = 713;  // ∈
        w[0xCF] = 713;  // ∉
        w[0xD5] = 823;  // ∏
        w[0xD6] = 549;  // √
        w[0xD7] = 250;  // ⋅
        w[0xD9] = 603;  // ∧
        w[0xDA] = 603;  // ∨
        w[0xDB] = 1042; // ⇔
        w[0xDC] = 987;  // ←
        w[0xDD] = 603;  // ⇑
        w[0xDE] = 987;  // ⇒
        w[0xDF] = 603;  // ⇓
        w[0xE0] = 494;  // ◊
        w[0xE5] = 713;  // ∑
        w[0xF2] = 274;  // ∫
        return w;
    }

    private static byte[] CompressFlate(byte[] raw)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }

        return output.ToArray();
    }

    private static byte[] DecompressFlate(byte[] compressed)
    {
        try
        {
            using var input = new MemoryStream(compressed, writable: false);
            using var zlib = new ZLibStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch
        {
            try
            {
                using var input = new MemoryStream(compressed, writable: false);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                deflate.CopyTo(output);
                return output.ToArray();
            }
            catch
            {
                return compressed;
            }
        }
    }

    private static int? TryFindTrailerRootId(string latin1)
    {
        int trailerIdx = latin1.LastIndexOf("trailer", StringComparison.Ordinal);
        if (trailerIdx < 0)
            return null;
        return TryReadIndirectRef(latin1[trailerIdx..], "/Root");
    }

    private static bool IsPdfTokenBoundary(char c) =>
        char.IsWhiteSpace(c) || c is '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';

    private static int FindPdfDictKeyValueStart(string dict, string key)
    {
        int i = 0;
        int dictDepth = 0;
        while (i < dict.Length)
        {
            char c = dict[i];
            if (c == '%')
            {
                while (i < dict.Length && dict[i] != '\n' && dict[i] != '\r')
                    i++;
                continue;
            }

            if (c == '(')
            {
                _ = ReadPdfParenthesizedToken(dict, ref i);
                continue;
            }

            if (c == '<')
            {
                if (i + 1 < dict.Length && dict[i + 1] == '<')
                {
                    dictDepth++;
                    i += 2;
                    continue;
                }

                i++;
                while (i < dict.Length && dict[i] != '>')
                    i++;
                if (i < dict.Length)
                    i++;
                continue;
            }

            if (c == '>' && i + 1 < dict.Length && dict[i + 1] == '>')
            {
                if (dictDepth > 0)
                    dictDepth--;
                i += 2;
                continue;
            }

            if (c == '/')
            {
                int nameStart = i++;
                while (i < dict.Length && !IsPdfTokenBoundary(dict[i]))
                    i++;

                if (dictDepth <= 1 &&
                    i - nameStart == key.Length &&
                    dict.AsSpan(nameStart, key.Length).Equals(key.AsSpan(), StringComparison.Ordinal))
                {
                    int p = i;
                    while (p < dict.Length && char.IsWhiteSpace(dict[p]))
                        p++;
                    return p;
                }

                continue;
            }

            i++;
        }

        return -1;
    }

    private static int? TryReadIndirectRef(string dict, string key)
    {
        int p = FindPdfDictKeyValueStart(dict, key);
        if (p < 0) return null;
        int start = p;
        while (p < dict.Length && char.IsAsciiDigit(dict[p])) p++;
        if (p == start) return null;
        return int.TryParse(dict.AsSpan(start, p - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
            ? id
            : null;
    }

    private static int? TryReadIntProperty(string dict, string key)
    {
        int p = FindPdfDictKeyValueStart(dict, key);
        if (p < 0) return null;
        int start = p;
        while (p < dict.Length && char.IsAsciiDigit(dict[p])) p++;
        if (p == start) return null;
        // Make sure this isn't an indirect ref "12 0 R"
        int afterNum = p;
        while (afterNum < dict.Length && char.IsWhiteSpace(dict[afterNum])) afterNum++;
        if (afterNum + 3 <= dict.Length && dict[afterNum] == '0' && char.IsWhiteSpace(dict[afterNum + 1]) && dict[afterNum + 2] == 'R')
            return null;

        return int.TryParse(dict.AsSpan(start, p - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out int val)
            ? val
            : null;
    }

    private static List<int> ReadObjectRefListOrSingle(string dict, string key)
    {
        var ids = new List<int>();
        int p = FindPdfDictKeyValueStart(dict, key);
        if (p < 0) return ids;

        if (p < dict.Length && dict[p] == '[')
        {
            int close = dict.IndexOf(']', p + 1);
            if (close < 0) close = dict.Length;
            string[] tokens = dict[(p + 1)..close].Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
            for (int t = 0; t + 2 < tokens.Length; t++)
            {
                if (tokens[t + 2] == "R" && int.TryParse(tokens[t], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                {
                    ids.Add(id);
                    t += 2;
                }
            }
        }
        else
        {
            int start = p;
            while (p < dict.Length && char.IsAsciiDigit(dict[p])) p++;
            if (p > start && int.TryParse(dict.AsSpan(start, p - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out int singleId))
            {
                ids.Add(singleId);
            }
        }

        return ids;
    }

    private static (double W, double H) ReadMediaBox(string dict, double fallbackW, double fallbackH)
    {
        var nums = ReadNumberArray(dict, "/MediaBox");
        if (nums.Count >= 4)
        {
            double w = Math.Abs(nums[2] - nums[0]);
            double h = Math.Abs(nums[3] - nums[1]);
            if (w > 10 && h > 10)
                return (w, h);
        }

        return (fallbackW, fallbackH);
    }

    private static List<double> ReadNumberArray(string dict, string key)
    {
        var list = new List<double>();
        int p = FindPdfDictKeyValueStart(dict, key);
        if (p < 0 || p >= dict.Length || dict[p] != '[') return list;
        int close = dict.IndexOf(']', p + 1);
        if (close < 0) return list;

        foreach (string tok in dict[(p + 1)..close].Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (double.TryParse(tok, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                list.Add(d);
        }

        return list;
    }

    private static string? ReadNameProperty(string dict, string key)
    {
        int p = FindPdfDictKeyValueStart(dict, key);
        if (p < 0 || p >= dict.Length || dict[p] != '/') return null;
        p++;
        int start = p;
        while (p < dict.Length && !IsPdfTokenBoundary(dict[p]))
            p++;
        return dict[start..p];
    }

    private static string? ReadPdfStringProperty(string dict, string key)
    {
        int p = FindPdfDictKeyValueStart(dict, key);
        if (p < 0) return null;
        if (p < dict.Length && dict[p] == '(')
            return DecodeLatin1PackedForFont(ReadPdfParenthesizedToken(dict, ref p), isSymbolFont: false);
        if (p < dict.Length && dict[p] == '<' && (p + 1 >= dict.Length || dict[p + 1] != '<'))
        {
            int end = dict.IndexOf('>', p + 1);
            if (end > p)
                return DecodeLatin1PackedForFont(DecodeHexPdfString(dict[(p + 1)..end]), isSymbolFont: false);
        }

        return null;
    }

    private static void WriteAscii(Stream stream, string ascii)
    {
        byte[] bytes = Latin1.GetBytes(ascii);
        stream.Write(bytes, 0, bytes.Length);
    }

    private static bool TryParseDouble(string s, out double val) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val);

    private static byte ToByte01(double v) =>
        (byte)Math.Clamp((int)Math.Round(v * 255.0), 0, 255);

    private static string? ReadStr(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static int? ReadInt(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)
            ? v
            : null;

    private static double? ReadDouble(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double v)
            ? v
            : null;

    private static List<string> ReadStrList(JsonElement obj, string prop)
    {
        var list = new List<string>();
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
                list.Add(el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.GetRawText());
        }

        return list;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}

// ==================== Pure Managed 2x High-DPI RGBA PNG Page & Diagram Rasterizer ====================

public static class PdfPageRasterizer
{
    private static readonly uint[] CrcTable = BuildCrc32Table();
    private static readonly Dictionary<char, Glyph7x10> GlyphMap = BuildMixedCaseGlyphMap();

    private readonly record struct Glyph7x10(byte AdvanceCols, ulong Rows7x9, byte DescenderRow9);

    public static byte[] RenderPagePng(
        int pageNumber,
        int totalPages,
        double widthPt,
        double heightPt,
        IReadOnlyList<PdfPositionedRun> runs,
        IReadOnlyList<PdfLineStroke> strokes,
        IReadOnlyList<PdfAnnotationPreview> annotations) =>
        RenderPagePng(pageNumber, totalPages, widthPt, heightPt, runs, strokes, annotations, null, null, 2.0);

    public static byte[] RenderPagePng(
        int pageNumber,
        int totalPages,
        double widthPt,
        double heightPt,
        IReadOnlyList<PdfPositionedRun> runs,
        IReadOnlyList<PdfLineStroke> strokes,
        IReadOnlyList<PdfAnnotationPreview> annotations,
        IReadOnlyList<PdfVectorRect>? vectorRects,
        IReadOnlyList<PdfVectorLine>? vectorLines = null,
        double dpiScale = 2.0)
    {
        double clampedDpi = double.IsFinite(dpiScale) ? Math.Clamp(dpiScale, 1.0, 3.0) : 2.0;
        int w = Math.Clamp((int)Math.Round(widthPt * clampedDpi), 400, 2448);
        int h = Math.Clamp((int)Math.Round(heightPt * clampedDpi), 400, 3168);
        byte[] rgba = new byte[w * h * 4];

        int pad = Math.Max(6, (int)Math.Round(6.0 * clampedDpi));
        // Subtle outer stage (#F4F6F9) + crisp white page sheet (#FFFFFF) + clean border (#D5DCE6)
        FillRect(rgba, w, h, 0, 0, w, h, 244, 246, 249, 255);
        FillRect(rgba, w, h, pad, pad, w - (2 * pad), h - (2 * pad), 255, 255, 255, 255);
        DrawOutlineRect(rgba, w, h, pad, pad, w - (2 * pad), h - (2 * pad), 213, 220, 230);

        double scaleX = w / Math.Max(1.0, widthPt);
        double scaleY = h / Math.Max(1.0, heightPt);

        // 1. Render vector rectangles (table header shading, zebra rows, code boxes, cell borders)
        if (vectorRects is { Count: > 0 })
        {
            foreach (var rect in vectorRects)
            {
                if (rect.Width <= 0 || rect.Height <= 0)
                    continue;

                int rx = (int)Math.Round(rect.X * scaleX);
                int ry = (int)Math.Round(rect.YTop * scaleY);
                int rw = Math.Max(1, (int)Math.Round(rect.Width * scaleX));
                int rh = Math.Max(1, (int)Math.Round(rect.Height * scaleY));

                if (TryParseHexColor(rect.FillHex, out byte fr, out byte fg, out byte fb))
                {
                    FillRect(rgba, w, h, rx, ry, rw, rh, fr, fg, fb, 255);
                }

                if (TryParseHexColor(rect.StrokeHex, out byte sr, out byte sg, out byte sb))
                {
                    int strokePx = Math.Max(1, (int)Math.Round(rect.StrokeWidth * clampedDpi * 0.75));
                    DrawOutlineRectThickness(rgba, w, h, rx, ry, rw, rh, strokePx, sr, sg, sb);
                }
            }
        }

        // 2. Render vector lines (or fallback bottom-up PdfLineStroke list)
        if (vectorLines is { Count: > 0 })
        {
            foreach (var vl in vectorLines)
            {
                int x1 = (int)Math.Round(vl.X1 * scaleX);
                int y1 = (int)Math.Round(vl.Y1Top * scaleY);
                int x2 = (int)Math.Round(vl.X2 * scaleX);
                int y2 = (int)Math.Round(vl.Y2Top * scaleY);
                int thickness = Math.Max(1, (int)Math.Round(vl.StrokeWidth * clampedDpi * 0.8));
                if (!TryParseHexColor(vl.StrokeHex, out byte sr, out byte sg, out byte sb))
                {
                    sr = 191; sg = 199; sb = 209;
                }

                DrawLine(rgba, w, h, x1, y1, x2, y2, thickness, sr, sg, sb);
            }
        }
        else
        {
            foreach (var st in strokes)
            {
                int x1 = (int)Math.Round(st.X1 * scaleX);
                int y1 = h - (int)Math.Round(st.Y1 * scaleY);
                int x2 = (int)Math.Round(st.X2 * scaleX);
                int y2 = h - (int)Math.Round(st.Y2 * scaleY);
                int thickness = Math.Max(1, (int)Math.Round(st.Width * clampedDpi * 0.8));
                DrawLine(rgba, w, h, x1, y1, x2, y2, thickness, st.R, st.G, st.B);
            }
        }

        // 3. Render mixed-case styled text runs anchored to PDF baseline
        foreach (var run in runs)
        {
            if (string.IsNullOrEmpty(run.Text))
                continue;

            int px = (int)Math.Round(run.X * scaleX);
            int baselinePy = h - (int)Math.Round(run.Y * scaleY);
            double fontPx = run.FontSize * scaleY;
            int glyphScale = Math.Clamp((int)Math.Round(fontPx / 9.5), 1, 5);

            bool isBold = run.FontKey.Contains("F2", StringComparison.OrdinalIgnoreCase) ||
                          run.FontKey.Contains("F6", StringComparison.OrdinalIgnoreCase) ||
                          run.FontKey.Contains("Bold", StringComparison.OrdinalIgnoreCase);
            bool isItalic = run.FontKey.Contains("F4", StringComparison.OrdinalIgnoreCase) ||
                            run.FontKey.Contains("F6", StringComparison.OrdinalIgnoreCase) ||
                            run.FontKey.Contains("Oblique", StringComparison.OrdinalIgnoreCase) ||
                            run.FontKey.Contains("Italic", StringComparison.OrdinalIgnoreCase);
            bool isMono = run.FontKey.Contains("F3", StringComparison.OrdinalIgnoreCase) ||
                          run.FontKey.Contains("Courier", StringComparison.OrdinalIgnoreCase);

            DrawMixedCaseString(rgba, w, h, px, baselinePy, run.Text, glyphScale, isBold, isItalic, isMono, run.R, run.G, run.B);
        }

        // 4. Render anchored /Annot badges
        foreach (var ann in annotations)
        {
            int margin = Math.Max(12, pad + 4);
            int rx = Math.Clamp((int)Math.Round(ann.Rect.X * scaleX), margin, w - (margin * 3));
            int rw = Math.Clamp((int)Math.Round(Math.Max(80.0, ann.Rect.Width) * scaleX), 80, w - rx - margin);
            int rh = Math.Clamp((int)Math.Round(Math.Max(22.0, ann.Rect.Height) * scaleY), 24, h - (margin * 2));
            int ry = Math.Clamp(h - (int)Math.Round((ann.Rect.Y + ann.Rect.Height) * scaleY), margin, h - rh - margin);

            BlendRect(rgba, w, h, rx, ry, rw, rh, 254, 243, 199, 215);
            DrawOutlineRectThickness(rgba, w, h, rx, ry, rw, rh, Math.Max(1, (int)Math.Round(clampedDpi)), 180, 83, 9);
            string badgeText = $"[{ann.Author}] {ann.Contents}";
            if (badgeText.Length > 42) badgeText = badgeText[..41] + "…";
            int annScale = Math.Max(1, (int)Math.Round(clampedDpi));
            int annBaseline = ry + (int)Math.Round(10.0 * annScale);
            DrawMixedCaseString(rgba, w, h, rx + (4 * annScale), annBaseline, badgeText, annScale, bold: false, italic: false, monospace: false, 120, 53, 15);
        }

        // Page corner badge if no footer run rendered
        if (runs.Count == 0)
        {
            int fScale = Math.Max(1, (int)Math.Round(clampedDpi));
            DrawMixedCaseString(rgba, w, h, (int)Math.Round(54 * scaleX), h - (int)Math.Round(28 * scaleY), $"Page {pageNumber}/{totalPages}", fScale, false, false, false, 110, 115, 122);
        }

        return EncodeRgbaPng(w, h, rgba);
    }

    public static byte[] RenderDiagramCardPng(int width, int height, string heading, string caption)
    {
        int w = Math.Clamp(width, 64, 1024);
        int h = Math.Clamp(height, 64, 1024);
        byte[] rgba = new byte[w * h * 4];

        FillRect(rgba, w, h, 0, 0, w, h, 249, 245, 247, 255);
        DrawOutlineRect(rgba, w, h, 0, 0, w, h, 131, 71, 90);
        FillRect(rgba, w, h, 0, 0, w, 36, 131, 71, 90, 255);

        DrawMixedCaseString(rgba, w, h, 14, 25, heading ?? "Diagram", 2, bold: true, italic: false, monospace: false, 255, 255, 255);

        // Draw 3 clean connected architecture nodes
        int boxW = (w - 64) / 3;
        int boxY = (h / 2) - 18;
        string[] labels = ["Ingest", "Worker", "Export"];
        for (int i = 0; i < 3; i++)
        {
            int bx = 16 + i * (boxW + 16);
            FillRect(rgba, w, h, bx, boxY, boxW, 44, 255, 255, 255, 255);
            DrawOutlineRect(rgba, w, h, bx, boxY, boxW, 44, 131, 71, 90);
            DrawMixedCaseString(rgba, w, h, bx + 10, boxY + 26, labels[i], 1, bold: true, italic: false, monospace: false, 44, 29, 36);
            if (i < 2)
            {
                DrawLine(rgba, w, h, bx + boxW, boxY + 22, bx + boxW + 16, boxY + 22, 2, 131, 71, 90);
            }
        }

        if (!string.IsNullOrWhiteSpace(caption))
        {
            DrawMixedCaseString(rgba, w, h, 14, h - 12, caption, 1, bold: false, italic: false, monospace: false, 87, 96, 106);
        }

        return EncodeRgbaPng(w, h, rgba);
    }

    public static byte[] EncodeRgbaPng(int width, int height, ReadOnlySpan<byte> rgba)
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[..4], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.Slice(4, 4), height);
        ihdr[8] = 8;  // 8-bit
        ihdr[9] = 6;  // RGBA truecolor+alpha
        ihdr[10] = 0; // compression
        ihdr[11] = 0; // filter
        ihdr[12] = 0; // interlace
        WritePngChunk(ms, "IHDR"u8, ihdr);

        int stride = width * 4;
        byte[] rawScanlines = new byte[height * (1 + stride)];
        for (int y = 0; y < height; y++)
        {
            int dstRow = y * (1 + stride);
            rawScanlines[dstRow] = 0; // Filter type 0 (None)
            rgba.Slice(y * stride, stride).CopyTo(rawScanlines.AsSpan(dstRow + 1, stride));
        }

        byte[] compressed;
        using (var zOut = new MemoryStream())
        {
            using (var zlib = new ZLibStream(zOut, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(rawScanlines, 0, rawScanlines.Length);
            }
            compressed = zOut.ToArray();
        }

        WritePngChunk(ms, "IDAT"u8, compressed);
        WritePngChunk(ms, "IEND"u8, []);
        return ms.ToArray();
    }

    private static void WritePngChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lenBuf, (uint)data.Length);
        stream.Write(lenBuf);
        stream.Write(type);
        if (!data.IsEmpty)
            stream.Write(data);

        uint crc = ComputeCrc32(type, data);
        Span<byte> crcBuf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBuf, crc);
        stream.Write(crcBuf);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint c = 0xFFFFFFFFU;
        foreach (byte b in type)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        foreach (byte b in data)
            c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFU;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320U ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }

    private static void FillRect(byte[] rgba, int w, int h, int rx, int ry, int rw, int rh, byte r, byte g, byte b, byte a)
    {
        int x0 = Math.Clamp(rx, 0, w);
        int y0 = Math.Clamp(ry, 0, h);
        int x1 = Math.Clamp(rx + rw, 0, w);
        int y1 = Math.Clamp(ry + rh, 0, h);

        for (int y = y0; y < y1; y++)
        {
            int rowBase = y * w * 4;
            for (int x = x0; x < x1; x++)
            {
                int idx = rowBase + (x * 4);
                rgba[idx] = r;
                rgba[idx + 1] = g;
                rgba[idx + 2] = b;
                rgba[idx + 3] = a;
            }
        }
    }

    private static void BlendRect(byte[] rgba, int w, int h, int rx, int ry, int rw, int rh, byte r, byte g, byte b, byte alpha)
    {
        int x0 = Math.Clamp(rx, 0, w);
        int y0 = Math.Clamp(ry, 0, h);
        int x1 = Math.Clamp(rx + rw, 0, w);
        int y1 = Math.Clamp(ry + rh, 0, h);
        int invA = 255 - alpha;

        for (int y = y0; y < y1; y++)
        {
            int rowBase = y * w * 4;
            for (int x = x0; x < x1; x++)
            {
                int idx = rowBase + (x * 4);
                rgba[idx] = (byte)(((r * alpha) + (rgba[idx] * invA)) / 255);
                rgba[idx + 1] = (byte)(((g * alpha) + (rgba[idx + 1] * invA)) / 255);
                rgba[idx + 2] = (byte)(((b * alpha) + (rgba[idx + 2] * invA)) / 255);
                rgba[idx + 3] = 255;
            }
        }
    }

    private static void DrawOutlineRect(byte[] rgba, int w, int h, int rx, int ry, int rw, int rh, byte r, byte g, byte b) =>
        DrawOutlineRectThickness(rgba, w, h, rx, ry, rw, rh, 1, r, g, b);

    private static void DrawOutlineRectThickness(byte[] rgba, int w, int h, int rx, int ry, int rw, int rh, int thickness, byte r, byte g, byte b)
    {
        int t = Math.Max(1, thickness);
        FillRect(rgba, w, h, rx, ry, rw, t, r, g, b, 255);
        FillRect(rgba, w, h, rx, ry + rh - t, rw, t, r, g, b, 255);
        FillRect(rgba, w, h, rx, ry, t, rh, r, g, b, 255);
        FillRect(rgba, w, h, rx + rw - t, ry, t, rh, r, g, b, 255);
    }

    private static bool TryParseHexColor(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex))
            return false;

        ReadOnlySpan<char> span = hex.AsSpan().Trim();
        if (span.Length > 0 && span[0] == '#')
            span = span[1..];
        if (span.Length == 8)
            span = span[2..]; // skip AARRGGBB alpha if present
        if (span.Length != 6)
            return false;

        return byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
               byte.TryParse(span.Slice(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
               byte.TryParse(span.Slice(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }

    private static void DrawLine(byte[] rgba, int w, int h, int x0, int y0, int x1, int y1, int thickness, byte r, byte g, byte b)
    {
        int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1;
        int dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1;
        int err = dx + dy;

        while (true)
        {
            FillRect(rgba, w, h, x0, y0, thickness, thickness, r, g, b, 255);
            if (x0 == x1 && y0 == y1) break;
            int e2 = 2 * err;
            if (e2 >= dy) { err += dy; x0 += sx; }
            if (e2 <= dx) { err += dx; y0 += sy; }
        }
    }

    /// <summary>
    /// Renders crisp mixed-case proportional/monospace glyphs (7x10 grid with baseline at row 7 and descenders on rows 8..9),
    /// supporting bold stroke thickening, italic scanline shear, WinAnsi punctuation, and Symbol math/arrow glyphs.
    /// </summary>
    private static void DrawMixedCaseString(
        byte[] rgba,
        int w,
        int h,
        int x,
        int baselineY,
        string text,
        int scale,
        bool bold,
        bool italic,
        bool monospace,
        byte r,
        byte g,
        byte b)
    {
        if (string.IsNullOrEmpty(text))
            return;

        int cursorX = x;
        int topY = baselineY - (7 * scale);
        int extraBoldPx = bold ? Math.Max(1, scale / 2) : 0;

        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    i++;
                continue;
            }

            if (ch is '\r' or '\n')
                continue;

            if (ch == ' ' || ch == '\t' || ch == '\u00A0')
            {
                int spCols = ch == '\t' ? 12 : (monospace ? 6 : 4);
                cursorX += spCols * scale;
                continue;
            }

            var glyph = ResolveGlyph7x10(ch);
            int advCols = monospace ? 6 : glyph.AdvanceCols;
            if (cursorX + (advCols * scale) >= w - 8)
                break;

            for (int row = 0; row < 10; row++)
            {
                int rowBits = row < 9
                    ? (int)((glyph.Rows7x9 >> ((8 - row) * 7)) & 0x7FUL)
                    : glyph.DescenderRow9 & 0x7F;
                if (rowBits == 0)
                    continue;

                int italicShift = italic ? ((8 - row) * scale) / 4 : 0;
                int py = topY + (row * scale);

                for (int col = 0; col < 7; col++)
                {
                    if (((rowBits >> (6 - col)) & 1) != 0)
                    {
                        int px = cursorX + (col * scale) + italicShift;
                        FillRect(rgba, w, h, px, py, scale + extraBoldPx, scale, r, g, b, 255);
                    }
                }
            }

            cursorX += (advCols * scale) + extraBoldPx;
        }
    }

    private static Glyph7x10 ResolveGlyph7x10(char ch)
    {
        if (GlyphMap.TryGetValue(ch, out var hit))
            return hit;

        // Fold accented Latin characters (é -> e, É -> E, ñ -> n, ü -> u, etc.) cleanly to base mixed-case glyph
        string decomposed = ch.ToString().Normalize(NormalizationForm.FormD);
        foreach (char baseCh in decomposed)
        {
            if (GlyphMap.TryGetValue(baseCh, out var folded))
                return folded;
        }

        return GlyphMap['·'];
    }

    private static Glyph7x10 G(
        byte advance,
        byte r0, byte r1, byte r2, byte r3, byte r4, byte r5, byte r6, byte r7,
        byte r8 = 0, byte r9 = 0)
    {
        ulong packed =
            (((ulong)r0 & 0x7FUL) << 56) |
            (((ulong)r1 & 0x7FUL) << 49) |
            (((ulong)r2 & 0x7FUL) << 42) |
            (((ulong)r3 & 0x7FUL) << 35) |
            (((ulong)r4 & 0x7FUL) << 28) |
            (((ulong)r5 & 0x7FUL) << 21) |
            (((ulong)r6 & 0x7FUL) << 14) |
            (((ulong)r7 & 0x7FUL) << 7) |
            ((ulong)r8 & 0x7FUL);
        return new Glyph7x10(advance, packed, (byte)(r9 & 0x7F));
    }

    private static Dictionary<char, Glyph7x10> BuildMixedCaseGlyphMap()
    {
        // 7-bit row masks (bit 6 = leftmost pixel col 0, bit 0 = col 6); row 7 = baseline; rows 8..9 = descender
        var m = new Dictionary<char, Glyph7x10>(160)
        {
            // Uppercase A-Z (rows 0..7)
            ['A'] = G(6, 0b0011000, 0b0100100, 0b1000010, 0b1000010, 0b1111110, 0b1000010, 0b1000010, 0b1000010),
            ['B'] = G(6, 0b1111100, 0b1000010, 0b1000010, 0b1111100, 0b1000010, 0b1000010, 0b1000010, 0b1111100),
            ['C'] = G(6, 0b0111100, 0b1000010, 0b1000000, 0b1000000, 0b1000000, 0b1000000, 0b1000010, 0b0111100),
            ['D'] = G(6, 0b1111000, 0b1000100, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b1000100, 0b1111000),
            ['E'] = G(6, 0b1111110, 0b1000000, 0b1000000, 0b1111100, 0b1000000, 0b1000000, 0b1000000, 0b1111110),
            ['F'] = G(6, 0b1111110, 0b1000000, 0b1000000, 0b1111100, 0b1000000, 0b1000000, 0b1000000, 0b1000000),
            ['G'] = G(6, 0b0111100, 0b1000010, 0b1000000, 0b1000000, 0b1001110, 0b1000010, 0b1000010, 0b0111100),
            ['H'] = G(6, 0b1000010, 0b1000010, 0b1000010, 0b1111110, 0b1000010, 0b1000010, 0b1000010, 0b1000010),
            ['I'] = G(4, 0b1110000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b1110000),
            ['J'] = G(5, 0b0011100, 0b0001000, 0b0001000, 0b0001000, 0b0001000, 0b0001000, 0b1001000, 0b0110000),
            ['K'] = G(6, 0b1000010, 0b1000100, 0b1001000, 0b1110000, 0b1010000, 0b1001000, 0b1000100, 0b1000010),
            ['L'] = G(5, 0b1000000, 0b1000000, 0b1000000, 0b1000000, 0b1000000, 0b1000000, 0b1000000, 0b1111100),
            ['M'] = G(7, 0b1000001, 0b1100011, 0b1010101, 0b1001001, 0b1000001, 0b1000001, 0b1000001, 0b1000001),
            ['N'] = G(6, 0b1000010, 0b1100010, 0b1010010, 0b1001010, 0b1000110, 0b1000010, 0b1000010, 0b1000010),
            ['O'] = G(6, 0b0111100, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b0111100),
            ['P'] = G(6, 0b1111100, 0b1000010, 0b1000010, 0b1111100, 0b1000000, 0b1000000, 0b1000000, 0b1000000),
            ['Q'] = G(6, 0b0111100, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b1001010, 0b1000100, 0b0111010),
            ['R'] = G(6, 0b1111100, 0b1000010, 0b1000010, 0b1111100, 0b1001000, 0b1000100, 0b1000010, 0b1000010),
            ['S'] = G(6, 0b0111110, 0b1000000, 0b1000000, 0b0111100, 0b0000010, 0b0000010, 0b1000010, 0b0111100),
            ['T'] = G(6, 0b1111110, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b0010000),
            ['U'] = G(6, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b0111100),
            ['V'] = G(6, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b1000010, 0b0100100, 0b0100100, 0b0011000),
            ['W'] = G(7, 0b1000001, 0b1000001, 0b1000001, 0b1001001, 0b1001001, 0b1010101, 0b1100011, 0b1000001),
            ['X'] = G(6, 0b1000010, 0b1000010, 0b0100100, 0b0011000, 0b0011000, 0b0100100, 0b1000010, 0b1000010),
            ['Y'] = G(6, 0b1000010, 0b1000010, 0b0100100, 0b0011000, 0b0010000, 0b0010000, 0b0010000, 0b0010000),
            ['Z'] = G(6, 0b1111110, 0b0000010, 0b0000100, 0b0001000, 0b0010000, 0b0100000, 0b1000000, 0b1111110),

            // True Lowercase a-z (x-height rows 2..7, ascenders 0..7, descenders 8..9)
            ['a'] = G(5, 0, 0, 0b0111000, 0b0000100, 0b0111100, 0b1000100, 0b1000100, 0b0111100),
            ['b'] = G(5, 0b1000000, 0b1000000, 0b1111000, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b1111000),
            ['c'] = G(5, 0, 0, 0b0111000, 0b1000100, 0b1000000, 0b1000000, 0b1000100, 0b0111000),
            ['d'] = G(5, 0b0000100, 0b0000100, 0b0111100, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b0111100),
            ['e'] = G(5, 0, 0, 0b0111000, 0b1000100, 0b1111100, 0b1000000, 0b1000100, 0b0111000),
            ['f'] = G(4, 0b0011000, 0b0100000, 0b1111000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000),
            ['g'] = G(5, 0, 0, 0b0111100, 0b1000100, 0b1000100, 0b1000100, 0b0111100, 0b0000100, 0b1000100, 0b0111000),
            ['h'] = G(5, 0b1000000, 0b1000000, 0b1111000, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b1000100),
            ['i'] = G(3, 0b0100000, 0, 0b1100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b1110000),
            ['j'] = G(3, 0b0010000, 0, 0b0110000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b1010000, 0b0100000),
            ['k'] = G(5, 0b1000000, 0b1000000, 0b1001000, 0b1010000, 0b1100000, 0b1010000, 0b1001000, 0b1000100),
            ['l'] = G(3, 0b1100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b1110000),
            ['m'] = G(7, 0, 0, 0b1101100, 0b1010010, 0b1010010, 0b1010010, 0b1010010, 0b1010010),
            ['n'] = G(5, 0, 0, 0b1111000, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b1000100),
            ['o'] = G(5, 0, 0, 0b0111000, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b0111000),
            ['p'] = G(5, 0, 0, 0b1111000, 0b1000100, 0b1000100, 0b1000100, 0b1111000, 0b1000000, 0b1000000, 0b1000000),
            ['q'] = G(5, 0, 0, 0b0111100, 0b1000100, 0b1000100, 0b1000100, 0b0111100, 0b0000100, 0b0000100, 0b0000100),
            ['r'] = G(4, 0, 0, 0b1011000, 0b1100000, 0b1000000, 0b1000000, 0b1000000, 0b1000000),
            ['s'] = G(5, 0, 0, 0b0111100, 0b1000000, 0b0111000, 0b0000100, 0b0000100, 0b1111000),
            ['t'] = G(4, 0, 0b0100000, 0b1111000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0011000),
            ['u'] = G(5, 0, 0, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b0111100),
            ['v'] = G(5, 0, 0, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b0101000, 0b0010000),
            ['w'] = G(7, 0, 0, 0b1000001, 0b1001001, 0b1001001, 0b1010101, 0b1100011, 0b1000001),
            ['x'] = G(5, 0, 0, 0b1000100, 0b0101000, 0b0010000, 0b0010000, 0b0101000, 0b1000100),
            ['y'] = G(5, 0, 0, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b0111100, 0b0000100, 0b1000100, 0b0111000),
            ['z'] = G(5, 0, 0, 0b1111100, 0b0001000, 0b0010000, 0b0100000, 0b1000000, 0b1111100),

            // Digits 0-9
            ['0'] = G(6, 0b0111100, 0b1000010, 0b1000110, 0b1001010, 0b1010010, 0b1100010, 0b1000010, 0b0111100),
            ['1'] = G(5, 0b0010000, 0b0110000, 0b1010000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b1111100),
            ['2'] = G(6, 0b0111100, 0b1000010, 0b0000010, 0b0001100, 0b0010000, 0b0100000, 0b1000000, 0b1111110),
            ['3'] = G(6, 0b0111100, 0b1000010, 0b0000010, 0b0011100, 0b0000010, 0b0000010, 0b1000010, 0b0111100),
            ['4'] = G(6, 0b0001100, 0b0010100, 0b0100100, 0b1000100, 0b1111110, 0b0000100, 0b0000100, 0b0000100),
            ['5'] = G(6, 0b1111110, 0b1000000, 0b1000000, 0b1111100, 0b0000010, 0b0000010, 0b1000010, 0b0111100),
            ['6'] = G(6, 0b0011100, 0b0100000, 0b1000000, 0b1111100, 0b1000010, 0b1000010, 0b1000010, 0b0111100),
            ['7'] = G(6, 0b1111110, 0b0000010, 0b0000100, 0b0001000, 0b0010000, 0b0010000, 0b0010000, 0b0010000),
            ['8'] = G(6, 0b0111100, 0b1000010, 0b1000010, 0b0111100, 0b1000010, 0b1000010, 0b1000010, 0b0111100),
            ['9'] = G(6, 0b0111100, 0b1000010, 0b1000010, 0b0111110, 0b0000010, 0b0000010, 0b0000100, 0b0111000),

            // ASCII Punctuation
            ['.'] = G(3, 0, 0, 0, 0, 0, 0, 0b1100000, 0b1100000),
            [','] = G(3, 0, 0, 0, 0, 0, 0, 0b0100000, 0b0100000, 0b1000000),
            [':'] = G(3, 0, 0, 0b1100000, 0b1100000, 0, 0, 0b1100000, 0b1100000),
            [';'] = G(3, 0, 0, 0b0100000, 0b0100000, 0, 0, 0b0100000, 0b0100000, 0b1000000),
            ['!'] = G(3, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0, 0b0100000, 0b0100000),
            ['?'] = G(5, 0b0111000, 0b1000100, 0b0000100, 0b0001000, 0b0010000, 0, 0b0010000, 0b0010000),
            ['-'] = G(4, 0, 0, 0, 0, 0b1110000, 0, 0, 0),
            ['_'] = G(6, 0, 0, 0, 0, 0, 0, 0, 0, 0b1111110),
            ['/'] = G(5, 0b0000100, 0b0000100, 0b0001000, 0b0010000, 0b0010000, 0b0100000, 0b1000000, 0b1000000),
            ['\\'] = G(5, 0b1000000, 0b1000000, 0b0100000, 0b0010000, 0b0010000, 0b0001000, 0b0000100, 0b0000100),
            ['('] = G(4, 0b0010000, 0b0100000, 0b1000000, 0b1000000, 0b1000000, 0b1000000, 0b0100000, 0b0010000, 0b0010000),
            [')'] = G(4, 0b1000000, 0b0100000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b0100000, 0b1000000, 0b1000000),
            ['['] = G(4, 0b1110000, 0b1000000, 0b1000000, 0b1000000, 0b1000000, 0b1000000, 0b1000000, 0b1110000, 0b1110000),
            [']'] = G(4, 0b1110000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b1110000, 0b1110000),
            ['{'] = G(4, 0b0010000, 0b0100000, 0b0100000, 0b1000000, 0b0100000, 0b0100000, 0b0100000, 0b0010000),
            ['}'] = G(4, 0b1000000, 0b0100000, 0b0100000, 0b0010000, 0b0100000, 0b0100000, 0b0100000, 0b1000000),
            ['|'] = G(3, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000, 0b0100000),
            ['+'] = G(6, 0, 0, 0b0010000, 0b0010000, 0b1111100, 0b0010000, 0b0010000, 0),
            ['='] = G(6, 0, 0, 0, 0b1111100, 0, 0b1111100, 0, 0),
            ['<'] = G(5, 0, 0, 0b0001000, 0b0010000, 0b0100000, 0b0010000, 0b0001000, 0),
            ['>'] = G(5, 0, 0, 0b0100000, 0b0010000, 0b0001000, 0b0010000, 0b0100000, 0),
            ['*'] = G(5, 0, 0b0010000, 0b1010100, 0b0111000, 0b1010100, 0b0010000, 0, 0),
            ['%'] = G(6, 0b1100010, 0b1100100, 0b0001000, 0b0010000, 0b0100000, 0b1001100, 0b0001100, 0),
            ['$'] = G(6, 0b0010000, 0b0111110, 0b1010000, 0b0111100, 0b0010010, 0b1111100, 0b0010000, 0),
            ['#'] = G(6, 0, 0b0101000, 0b1111100, 0b0101000, 0b0101000, 0b1111100, 0b0101000, 0),
            ['&'] = G(6, 0b0110000, 0b1001000, 0b1001000, 0b0110000, 0b1010100, 0b1001000, 0b1001000, 0b0110100),
            ['@'] = G(7, 0b0111100, 0b1000010, 0b1011110, 0b1010010, 0b1011110, 0b1000000, 0b0111100, 0),
            ['\''] = G(3, 0b0100000, 0b0100000, 0b0100000, 0, 0, 0, 0, 0),
            ['`'] = G(3, 0b1000000, 0b0100000, 0, 0, 0, 0, 0, 0),
            ['"'] = G(4, 0b1010000, 0b1010000, 0b1010000, 0, 0, 0, 0, 0),
            ['^'] = G(5, 0b0010000, 0b0101000, 0b1000100, 0, 0, 0, 0, 0),
            ['~'] = G(6, 0, 0, 0, 0b0110010, 0b1001100, 0, 0, 0),

            // WinAnsi & Typography Symbols (•, –, —, …, ‘, ’, “, ”, €, ™, °, ±, ×, ÷)
            ['•'] = G(5, 0, 0, 0, 0b0110000, 0b1111000, 0b1111000, 0b0110000, 0),
            ['·'] = G(4, 0, 0, 0, 0, 0b0110000, 0b0110000, 0, 0),
            ['–'] = G(6, 0, 0, 0, 0, 0b1111100, 0, 0, 0),
            ['−'] = G(6, 0, 0, 0, 0, 0b1111100, 0, 0, 0),
            ['—'] = G(8, 0, 0, 0, 0, 0b1111111, 0, 0, 0),
            ['…'] = G(7, 0, 0, 0, 0, 0, 0, 0, 0b1001001),
            ['‘'] = G(3, 0b0100000, 0b1000000, 0b1000000, 0, 0, 0, 0, 0),
            ['’'] = G(3, 0b1000000, 0b0100000, 0b1000000, 0, 0, 0, 0, 0),
            ['“'] = G(5, 0b0101000, 0b1010000, 0b1010000, 0, 0, 0, 0, 0),
            ['”'] = G(5, 0b1010000, 0b0101000, 0b1010000, 0, 0, 0, 0, 0),
            ['€'] = G(6, 0b0011100, 0b0100010, 0b1111000, 0b0100000, 0b1111000, 0b0100000, 0b0100010, 0b0011100),
            ['™'] = G(7, 0b1110101, 0b0100111, 0b0100101, 0b0100101, 0, 0, 0, 0),
            ['°'] = G(4, 0b0110000, 0b1001000, 0b1001000, 0b0110000, 0, 0, 0, 0),
            ['±'] = G(6, 0, 0b0010000, 0b0010000, 0b1111100, 0b0010000, 0b0010000, 0, 0b1111100),
            ['×'] = G(6, 0, 0, 0b1000100, 0b0101000, 0b0010000, 0b0101000, 0b1000100, 0),
            ['÷'] = G(6, 0, 0, 0b0010000, 0, 0b1111100, 0, 0b0010000, 0),

            // /Symbol Arrows & Math Operators (→, ↓, ↑, ←, ↔, ≤, ≥, ≠, ≡, ≈, ∞)
            ['→'] = G(7, 0, 0, 0b0000100, 0b0000010, 0b1111111, 0b0000010, 0b0000100, 0),
            ['←'] = G(7, 0, 0, 0b0010000, 0b0100000, 0b1111111, 0b0100000, 0b0010000, 0),
            ['↔'] = G(8, 0, 0, 0b0100010, 0b1000001, 0b1111111, 0b1000001, 0b0100010, 0),
            ['↑'] = G(6, 0b0010000, 0b0111000, 0b1010100, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b0010000),
            ['↓'] = G(6, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b0010000, 0b1010100, 0b0111000, 0b0010000),
            ['≤'] = G(6, 0, 0b0001000, 0b0010000, 0b0100000, 0b0010000, 0b0001000, 0, 0b1111100),
            ['≥'] = G(6, 0, 0b0100000, 0b0010000, 0b0001000, 0b0010000, 0b0100000, 0, 0b1111100),
            ['≠'] = G(6, 0, 0b0000100, 0b1111100, 0b0001000, 0b0010000, 0b1111100, 0b0100000, 0),
            ['≡'] = G(6, 0, 0, 0b1111100, 0, 0b1111100, 0, 0b1111100, 0),
            ['≈'] = G(6, 0, 0, 0b0110010, 0b1001100, 0, 0b0110010, 0b1001100, 0),
            ['∞'] = G(7, 0, 0, 0, 0b0110110, 0b1001001, 0b1001001, 0b0110110, 0),

            // Selected Greek letters
            ['Δ'] = G(6, 0b0010000, 0b0010000, 0b0101000, 0b0101000, 0b1000100, 0b1000100, 0b1000100, 0b1111100),
            ['Σ'] = G(6, 0b1111110, 0b0100000, 0b0010000, 0b0001000, 0b0010000, 0b0100000, 0b1000000, 0b1111110),
            ['Ω'] = G(6, 0b0111100, 0b1000010, 0b1000010, 0b1000010, 0b0100100, 0b0100100, 0b0100100, 0b1100110),
            ['α'] = G(6, 0, 0, 0b0110100, 0b1001000, 0b1001000, 0b1001000, 0b0110100, 0),
            ['β'] = G(6, 0b0111000, 0b1000100, 0b1000100, 0b1111000, 0b1000100, 0b1000100, 0b1111000, 0b1000000, 0b1000000),
            ['μ'] = G(6, 0, 0, 0b1000100, 0b1000100, 0b1000100, 0b1000100, 0b1111100, 0b1000000, 0b1000000),
            ['π'] = G(6, 0, 0, 0b1111110, 0b0100100, 0b0100100, 0b0100100, 0b0100100, 0b0100010)
        };

        return m;
    }
}
