using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using C = DocumentFormat.OpenXml.Drawing.Charts;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;
using Xdr = DocumentFormat.OpenXml.Drawing.Spreadsheet;

namespace Kittex.Core;

public static class OpenXmlArtifactEngine
{
    private const long DefaultSlideWidthEmu = 12_192_000L;
    private const long DefaultSlideHeightEmu = 6_858_000L;

    public static IngestedDocumentResult Ingest(
        string fileName,
        ArtifactFormat format,
        string mediaType,
        ReadOnlySpan<byte> bytes)
    {
        return format switch
        {
            ArtifactFormat.Docx => IngestDocx(fileName, mediaType, bytes),
            ArtifactFormat.Xlsx => IngestXlsx(fileName, mediaType, bytes),
            ArtifactFormat.Pptx => IngestPptx(fileName, mediaType, bytes),
            _ => throw new WorkspaceValidationException("invalid_argument", $"OpenXmlArtifactEngine does not handle format '{format}'.")
        };
    }

    public static DocumentWorkerExecutionResult Create(
        ArtifactFormat format,
        string title,
        string fileName,
        string? content,
        JsonElement? spec)
    {
        return format switch
        {
            ArtifactFormat.Docx => CreateDocx(title, fileName, content, spec),
            ArtifactFormat.Xlsx => CreateXlsx(title, fileName, content, spec),
            ArtifactFormat.Pptx => CreatePptx(title, fileName, content, spec),
            _ => throw new WorkspaceValidationException("invalid_argument", $"OpenXmlArtifactEngine cannot create '{format}'.")
        };
    }

    public static DocumentWorkerExecutionResult Revise(
        ArtifactFormat format,
        string title,
        string fileName,
        ReadOnlySpan<byte> baseBytes,
        string? content,
        JsonElement? operations)
    {
        return format switch
        {
            ArtifactFormat.Docx => ReviseDocx(title, fileName, baseBytes, content, operations),
            ArtifactFormat.Xlsx => ReviseXlsx(title, fileName, baseBytes, content, operations),
            ArtifactFormat.Pptx => RevisePptx(title, fileName, baseBytes, content, operations),
            _ => throw new WorkspaceValidationException("invalid_argument", $"OpenXmlArtifactEngine cannot revise '{format}'.")
        };
    }

    public static ArtifactRevisionComparisonResult Compare(
        string artifactId,
        ArtifactFormat format,
        string fileName,
        int leftRevision,
        ReadOnlySpan<byte> leftBytes,
        int rightRevision,
        ReadOnlySpan<byte> rightBytes)
    {
        string leftSha = Convert.ToHexStringLower(SHA256.HashData(leftBytes));
        string rightSha = Convert.ToHexStringLower(SHA256.HashData(rightBytes));
        var leftIngest = Ingest(fileName, format, ArtifactFormatters.GetCanonicalMediaType(format, fileName), leftBytes);
        var rightIngest = Ingest(fileName, format, ArtifactFormatters.GetCanonicalMediaType(format, fileName), rightBytes);

        var changes = new List<ArtifactComparisonChangeItem>();
        var diffSb = new StringBuilder();

        if (format == ArtifactFormat.Docx && leftIngest.Preview?.Docx is { } lDoc && rightIngest.Preview?.Docx is { } rDoc)
        {
            int maxP = Math.Max(lDoc.Paragraphs.Count, rDoc.Paragraphs.Count);
            for (int i = 0; i < maxP; i++)
            {
                var lp = i < lDoc.Paragraphs.Count ? lDoc.Paragraphs[i] : null;
                var rp = i < rDoc.Paragraphs.Count ? rDoc.Paragraphs[i] : null;
                string lText = lp is null ? "(none)" : $"[{lp.StyleId}] {lp.PlainText}";
                string rText = rp is null ? "(none)" : $"[{rp.StyleId}] {rp.PlainText}";
                bool trackedDelta = (lp?.HasTrackedChanges ?? false) != (rp?.HasTrackedChanges ?? false) ||
                                    (rp?.HasTrackedChanges ?? false);
                if (!string.Equals(lText, rText, StringComparison.Ordinal) || trackedDelta)
                {
                    string anchor = rp?.AnchorRef ?? lp?.AnchorRef ?? $"p{i + 1}";
                    string kind = lp is null ? "paragraph_added"
                        : rp is null ? "paragraph_removed"
                        : rp.HasTrackedChanges ? "paragraph_tracked_change" : "paragraph_modified";
                    changes.Add(new ArtifactComparisonChangeItem(anchor, kind, lText, rText));
                    diffSb.AppendLine($"@@ {anchor} ({kind}) @@");
                    diffSb.AppendLine($"- {lText}");
                    diffSb.AppendLine($"+ {rText}");
                }
            }
        }
        else if (format == ArtifactFormat.Xlsx && leftIngest.Preview?.Xlsx is { } lXl && rightIngest.Preview?.Xlsx is { } rXl)
        {
            var leftCells = lXl.Sheets.SelectMany(s => s.Cells.Select(c => (Key: $"{s.Name}!{c.CellRef}", Cell: c)))
                .ToDictionary(x => x.Key, x => x.Cell, StringComparer.OrdinalIgnoreCase);
            var rightCells = rXl.Sheets.SelectMany(s => s.Cells.Select(c => (Key: $"{s.Name}!{c.CellRef}", Cell: c)))
                .ToDictionary(x => x.Key, x => x.Cell, StringComparer.OrdinalIgnoreCase);

            foreach (string key in leftCells.Keys.Union(rightCells.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(static k => k, StringComparer.OrdinalIgnoreCase))
            {
                leftCells.TryGetValue(key, out var lc);
                rightCells.TryGetValue(key, out var rc);
                string lDesc = lc is null ? "(empty)" : lc.Formula is not null ? $"={lc.Formula} => {lc.DisplayValue}" : lc.DisplayValue;
                string rDesc = rc is null ? "(empty)" : rc.Formula is not null ? $"={rc.Formula} => {rc.DisplayValue}" : rc.DisplayValue;
                if (!string.Equals(lDesc, rDesc, StringComparison.Ordinal))
                {
                    string kind = lc is null ? "cell_added" : rc is null ? "cell_cleared" : "cell_updated";
                    changes.Add(new ArtifactComparisonChangeItem(key, kind, lDesc, rDesc));
                    diffSb.AppendLine($"@@ {key} @@");
                    diffSb.AppendLine($"- {lDesc}");
                    diffSb.AppendLine($"+ {rDesc}");
                }
            }
        }
        else if (format == ArtifactFormat.Pptx && leftIngest.Preview?.Pptx is { } lPpt && rightIngest.Preview?.Pptx is { } rPpt)
        {
            int maxS = Math.Max(lPpt.Slides.Count, rPpt.Slides.Count);
            for (int s = 0; s < maxS; s++)
            {
                var ls = s < lPpt.Slides.Count ? lPpt.Slides[s] : null;
                var rs = s < rPpt.Slides.Count ? rPpt.Slides[s] : null;
                string lSummary = ls is null ? "(none)" : $"{ls.Title} | {ls.BodyText} | shapes={ls.Shapes.Count} | notes={ls.NotesText}";
                string rSummary = rs is null ? "(none)" : $"{rs.Title} | {rs.BodyText} | shapes={rs.Shapes.Count} | notes={rs.NotesText}";
                if (!string.Equals(lSummary, rSummary, StringComparison.Ordinal))
                {
                    string anchor = $"slide{s + 1}";
                    string kind = ls is null ? "slide_added" : rs is null ? "slide_removed" : "slide_modified";
                    changes.Add(new ArtifactComparisonChangeItem(anchor, kind, lSummary, rSummary));
                    diffSb.AppendLine($"@@ {anchor} @@");
                    diffSb.AppendLine($"- {lSummary}");
                    diffSb.AppendLine($"+ {rSummary}");
                }
            }
        }

        string summary = changes.Count == 0
            ? $"Revisions v{leftRevision} and v{rightRevision} have no structural differences."
            : $"Compared {ArtifactFormatters.FormatBadgeLabel(format)} v{leftRevision} -> v{rightRevision}: {changes.Count} changed item(s).";

        return new ArtifactRevisionComparisonResult(
            ArtifactId: artifactId,
            Format: format,
            LeftRevisionNumber: leftRevision,
            RightRevisionNumber: rightRevision,
            LeftSha256: leftSha,
            RightSha256: rightSha,
            Summary: summary,
            ReadableDiffText: diffSb.Length == 0 ? summary : diffSb.ToString().TrimEnd(),
            ChangedItems: changes,
            UnsupportedEditNotes: [],
            CanExportCleanly: true);
    }

    // ==================== DOCX Engine (m6-docx-create, m6-docx-edit, m6-markdown-ast-layout) ====================

    private sealed record RichDocxTableModel(
        IReadOnlyList<MarkdownTableColumnAlignment> Alignments,
        IReadOnlyList<MarkdownTableRowModel> Rows);

    private sealed record DocxFlowItem(
        DocxParagraphSpec? Paragraph = null,
        RichDocxTableModel? RichTable = null,
        DocxTableSpec? SpecTable = null,
        bool IsThematicBreak = false);

    private sealed record DocxParsedRevisionPlan(
        IReadOnlyList<DocxParagraphEditSpec> ParagraphEdits,
        IReadOnlyList<DocxFlowItem> AppendItems,
        IReadOnlyList<DocxFlowItem>? ReplaceBodyItems = null);

    public static DocumentWorkerExecutionResult CreateDocx(
        string title,
        string fileName,
        string? content,
        JsonElement? spec)
    {
        var (cleanTitle, flowItems) = ParseDocxFlow(title, content, spec);
        using var ms = new MemoryStream();
        using (var wordDoc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document, autoSave: true))
        {
            var mainPart = wordDoc.AddMainDocumentPart();
            AddDefaultWordStyles(mainPart);
            AddDefaultBulletNumbering(mainPart);

            var body = new W.Body();
            foreach (var item in flowItems)
            {
                AppendDocxFlowItem(body, item, beforeElement: null);
            }

            body.AppendChild(new W.SectionProperties(
                new W.PageSize { Width = 12240U, Height = 15840U },
                new W.PageMargin { Top = 1440, Right = 1440U, Bottom = 1440, Left = 1440U }));

            mainPart.Document = new W.Document(body);
            mainPart.Document.Save();
        }

        byte[] docxBytes = CanonicalizeOpenXmlZip(ms.ToArray(), ArtifactFormat.Docx);
        var ingested = IngestDocx(fileName, ArtifactFormatters.DocxMediaType, docxBytes);
        return new DocumentWorkerExecutionResult(
            ArtifactBytes: docxBytes,
            Sha256: ingested.Sha256,
            Format: ArtifactFormat.Docx,
            MediaType: ArtifactFormatters.DocxMediaType,
            Summary: $"Created DOCX '{cleanTitle}' ({ingested.Preview!.Docx!.Paragraphs.Count} styled paragraphs, {ingested.Preview.Docx.Tables.Count} table(s)).",
            Preview: ingested.Preview);
    }

    public static DocumentWorkerExecutionResult ReviseDocx(
        string title,
        string fileName,
        ReadOnlySpan<byte> baseBytes,
        string? content,
        JsonElement? operations)
    {
        var revPlan = ParseDocxRevisionPlan(title, content, operations);
        using var ms = new MemoryStream();
        ms.Write(baseBytes);
        ms.Position = 0;

        int trackedEditsApplied = 0;
        using (var wordDoc = WordprocessingDocument.Open(ms, isEditable: true))
        {
            var mainPart = wordDoc.MainDocumentPart
                ?? throw new WorkspaceValidationException("invalid_docx", "DOCX file is missing MainDocumentPart.");
            EnsureRequiredWordStyles(mainPart);
            if (mainPart.NumberingDefinitionsPart is null)
                AddDefaultBulletNumbering(mainPart);

            var body = mainPart.Document?.Body
                ?? throw new WorkspaceValidationException("invalid_docx", "DOCX file is missing Document Body.");

            if (revPlan.ReplaceBodyItems is { Count: > 0 } replaceItems)
            {
                var preservedSectPr = body.Elements<W.SectionProperties>().LastOrDefault()?.CloneNode(deep: true) as W.SectionProperties
                    ?? new W.SectionProperties(
                        new W.PageSize { Width = 12240U, Height = 15840U },
                        new W.PageMargin { Top = 1440, Right = 1440U, Bottom = 1440, Left = 1440U });

                body.RemoveAllChildren();
                foreach (var item in replaceItems)
                {
                    AppendDocxFlowItem(body, item, beforeElement: null);
                }

                body.AppendChild(preservedSectPr);
            }
            else
            {
                var bodyParagraphs = body.Elements<W.Paragraph>().ToList();
                int nextRevisionId = FindMaxWordRevisionId(body) + 1;
                string isoUtc = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

                if (revPlan.ParagraphEdits.Count > 0)
                {
                    foreach (var edit in revPlan.ParagraphEdits)
                    {
                        var targetPara = ResolveTargetWordParagraph(bodyParagraphs, edit);
                        if (targetPara is null)
                        {
                            throw new WorkspaceValidationException(
                                "paragraph_not_found",
                                $"Target paragraph was not found in '{fileName}'.");
                        }

                        ApplyWordParagraphEdit(
                            targetPara,
                            edit.NewText,
                            edit.TrackChanges,
                            string.IsNullOrWhiteSpace(edit.Author) ? "Kittex Model" : edit.Author.Trim(),
                            isoUtc,
                            ref nextRevisionId);
                        if (edit.TrackChanges)
                            trackedEditsApplied++;
                    }
                }

                if (revPlan.AppendItems.Count > 0)
                {
                    var sectPr = body.Elements<W.SectionProperties>().LastOrDefault();
                    foreach (var item in revPlan.AppendItems)
                    {
                        AppendDocxFlowItem(body, item, sectPr);
                    }
                }
            }

            mainPart.Document!.Save();
        }

        byte[] revisedBytes = CanonicalizeOpenXmlZip(ms.ToArray(), ArtifactFormat.Docx);
        var ingested = IngestDocx(fileName, ArtifactFormatters.DocxMediaType, revisedBytes);
        var docModel = ingested.Preview!.Docx!;
        return new DocumentWorkerExecutionResult(
            ArtifactBytes: revisedBytes,
            Sha256: ingested.Sha256,
            Format: ArtifactFormat.Docx,
            MediaType: ArtifactFormatters.DocxMediaType,
            Summary: $"Revised DOCX '{title}' ({trackedEditsApplied} tracked paragraph edit(s); {docModel.TrackedInsertionsCount} insertion span(s), {docModel.TrackedDeletionsCount} deletion span(s)).",
            Preview: ingested.Preview);
    }

    private static void AppendDocxFlowItem(W.Body body, DocxFlowItem item, OpenXmlElement? beforeElement)
    {
        OpenXmlElement? built = null;
        if (item.IsThematicBreak)
        {
            built = BuildWordThematicBreakParagraph();
        }
        else if (item.Paragraph is { } pSpec)
        {
            built = BuildWordParagraph(pSpec);
        }
        else if (item.RichTable is { } rTable)
        {
            built = BuildRichWordTable(rTable);
        }
        else if (item.SpecTable is { } sTable)
        {
            built = BuildWordTable(sTable);
        }

        if (built is null)
            return;

        if (beforeElement is not null)
            body.InsertBefore(built, beforeElement);
        else
            body.AppendChild(built);
    }

    private static IngestedDocumentResult IngestDocx(string fileName, string mediaType, ReadOnlySpan<byte> bytes)
    {
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string safeFile = string.IsNullOrWhiteSpace(fileName) ? "document.docx" : Path.GetFileName(fileName.Trim());

        using var ms = new MemoryStream(bytes.ToArray(), writable: false);
        using var wordDoc = WordprocessingDocument.Open(ms, isEditable: false);
        var mainPart = wordDoc.MainDocumentPart
            ?? throw new WorkspaceValidationException("invalid_docx", $"'{safeFile}' is missing word/document.xml.");
        var body = mainPart.Document?.Body
            ?? throw new WorkspaceValidationException("invalid_docx", $"'{safeFile}' has an empty document body.");

        var paragraphs = new List<DocxParagraphPreview>();
        var tables = new List<DocxTablePreview>();
        var citations = new List<SourceCitation>();
        var structuredSb = new StringBuilder();
        var plainSb = new StringBuilder();
        int totalIns = 0;
        int totalDel = 0;
        string inferredTitle = Path.GetFileNameWithoutExtension(safeFile);

        structuredSb.AppendLine($"### Word Document (DOCX): {safeFile}");

        int pIndex = 0;
        foreach (var para in body.Elements<W.Paragraph>())
        {
            string styleId = para.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "Normal";
            string align = para.ParagraphProperties?.Justification?.Val?.Value.ToString()?.ToLowerInvariant() ?? "left";
            bool isList = para.ParagraphProperties?.NumberingProperties is not null ||
                          string.Equals(styleId, "ListParagraph", StringComparison.OrdinalIgnoreCase);
            int listLevel = para.ParagraphProperties?.NumberingProperties?.NumberingLevelReference?.Val?.Value ?? 0;
            if (para.ParagraphProperties?.NumberingProperties is null &&
                string.Equals(styleId, "ListParagraph", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(para.ParagraphProperties?.Indentation?.Left?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int leftTwips) &&
                leftTwips > 720)
            {
                listLevel = Math.Clamp((leftTwips - 720) / 360, 0, 6);
            }

            var runs = new List<DocxRunPreview>();
            var visibleTextSb = new StringBuilder();
            var trackedSummarySb = new StringBuilder();
            bool hasTracked = false;

            foreach (var child in para.ChildElements)
            {
                if (child is W.Run normalRun)
                {
                    string runText = ExtractRunText(normalRun, includeDeleted: false);
                    if (runText.Length > 0)
                    {
                        visibleTextSb.Append(runText);
                        runs.Add(BuildRunPreview(normalRun, runText, isIns: false, isDel: false, null, null, null));
                    }
                }
                else if (child is W.InsertedRun ins)
                {
                    hasTracked = true;
                    totalIns++;
                    string author = ins.Author?.Value ?? "Unknown";
                    string? date = ins.Date?.HasValue == true ? ins.Date.Value.ToString("O", CultureInfo.InvariantCulture) : null;
                    string? id = ins.Id?.Value;
                    foreach (var r in ins.Elements<W.Run>())
                    {
                        string t = ExtractRunText(r, includeDeleted: false);
                        if (t.Length > 0)
                        {
                            visibleTextSb.Append(t);
                            trackedSummarySb.Append($" [+ins by {author}: \"{t}\"]");
                            runs.Add(BuildRunPreview(r, t, isIns: true, isDel: false, author, date, id));
                        }
                    }
                }
                else if (child is W.DeletedRun del)
                {
                    hasTracked = true;
                    totalDel++;
                    string author = del.Author?.Value ?? "Unknown";
                    string? date = del.Date?.HasValue == true ? del.Date.Value.ToString("O", CultureInfo.InvariantCulture) : null;
                    string? id = del.Id?.Value;
                    foreach (var r in del.Elements<W.Run>())
                    {
                        string dt = ExtractRunText(r, includeDeleted: true);
                        if (dt.Length > 0)
                        {
                            trackedSummarySb.Append($" [-del by {author}: \"{dt}\"]");
                            runs.Add(BuildRunPreview(r, dt, isIns: false, isDel: true, author, date, id));
                        }
                    }
                }
            }

            string visibleText = visibleTextSb.ToString();
            if (visibleText.Length == 0 && !hasTracked)
                continue;

            if ((string.Equals(styleId, "Title", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(styleId, "Heading1", StringComparison.OrdinalIgnoreCase)) &&
                inferredTitle == Path.GetFileNameWithoutExtension(safeFile) &&
                !string.IsNullOrWhiteSpace(visibleText))
            {
                inferredTitle = visibleText.Trim();
            }

            string anchor = $"p{pIndex + 1}";
            paragraphs.Add(new DocxParagraphPreview(
                Index: pIndex,
                AnchorRef: anchor,
                StyleId: styleId,
                PlainText: visibleText,
                Alignment: align,
                IsListItem: isList,
                ListLevel: listLevel,
                Runs: runs,
                HasTrackedChanges: hasTracked));

            string citationExcerpt = visibleText + trackedSummarySb;
            citations.Add(new SourceCitation(safeFile, $"{anchor} ({styleId})", Truncate(citationExcerpt.Trim(), 200), "docx"));
            structuredSb.AppendLine($"[Source: {safeFile}#{anchor} ({styleId})] {visibleText}{trackedSummarySb}");
            plainSb.AppendLine(visibleText);
            pIndex++;
        }

        int tIndex = 0;
        foreach (var table in body.Elements<W.Table>())
        {
            tIndex++;
            var rows = new List<IReadOnlyList<string>>();
            int rIdx = 0;
            foreach (var tr in table.Elements<W.TableRow>())
            {
                rIdx++;
                var rowCells = new List<string>();
                int cIdx = 0;
                foreach (var tc in tr.Elements<W.TableCell>())
                {
                    cIdx++;
                    string cellText = string.Join(" ", tc.Elements<W.Paragraph>().Select(static p => p.InnerText.Trim()).Where(static s => s.Length > 0));
                    rowCells.Add(cellText);
                    if (!string.IsNullOrWhiteSpace(cellText))
                    {
                        string cellAnchor = $"table{tIndex}r{rIdx}c{cIdx}";
                        citations.Add(new SourceCitation(safeFile, cellAnchor, Truncate(cellText, 120), "docx"));
                    }
                }

                rows.Add(rowCells);
                structuredSb.AppendLine($"[Source: {safeFile}#table{tIndex}r{rIdx}] {string.Join(" | ", rowCells)}");
                plainSb.AppendLine(string.Join(" | ", rowCells));
            }

            tables.Add(new DocxTablePreview(tIndex - 1, $"table{tIndex}", rows));
        }

        var docxPreview = new DocxPreviewModel(
            Title: inferredTitle,
            Paragraphs: paragraphs,
            Tables: tables,
            TrackedInsertionsCount: totalIns,
            TrackedDeletionsCount: totalDel);

        var preview = new ArtifactPreviewModel(
            Format: ArtifactFormat.Docx,
            Title: inferredTitle,
            FileName: safeFile,
            MediaType: mediaType,
            ByteLength: bytes.Length,
            Sha256: sha256,
            PlainText: plainSb.ToString().Trim(),
            SourceText: plainSb.ToString().Trim(),
            Docx: docxPreview);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["paragraphCount"] = paragraphs.Count.ToString(CultureInfo.InvariantCulture),
            ["tableCount"] = tables.Count.ToString(CultureInfo.InvariantCulture),
            ["trackedInsertions"] = totalIns.ToString(CultureInfo.InvariantCulture),
            ["trackedDeletions"] = totalDel.ToString(CultureInfo.InvariantCulture)
        };

        return new IngestedDocumentResult(
            FileName: safeFile,
            Format: ArtifactFormat.Docx,
            MediaType: mediaType,
            ByteLength: bytes.Length,
            Sha256: sha256,
            StructuredText: structuredSb.ToString().Trim(),
            PlainText: preview.PlainText,
            Citations: citations,
            Preview: preview,
            Metadata: metadata);
    }

    private static void ApplyWordParagraphEdit(
        W.Paragraph paragraph,
        string newText,
        bool trackChanges,
        string author,
        string isoUtc,
        ref int nextRevisionId)
    {
        var preservedPPr = paragraph.ParagraphProperties?.CloneNode(deep: true) as W.ParagraphProperties;
        var charProps = new List<(char Ch, W.RunProperties? RPr)>();
        W.RunProperties? fallbackRPr = null;

        foreach (var child in paragraph.ChildElements)
        {
            if (child is W.Run r)
            {
                fallbackRPr ??= r.RunProperties?.CloneNode(deep: true) as W.RunProperties;
                string t = ExtractRunText(r, includeDeleted: false);
                foreach (char ch in t)
                    charProps.Add((ch, r.RunProperties?.CloneNode(deep: true) as W.RunProperties));
            }
            else if (child is W.InsertedRun ins)
            {
                foreach (var insRun in ins.Elements<W.Run>())
                {
                    fallbackRPr ??= insRun.RunProperties?.CloneNode(deep: true) as W.RunProperties;
                    string t = ExtractRunText(insRun, includeDeleted: false);
                    foreach (char ch in t)
                        charProps.Add((ch, insRun.RunProperties?.CloneNode(deep: true) as W.RunProperties));
                }
            }
        }

        string oldText = new string(charProps.Select(static x => x.Ch).ToArray());
        string rawTargetText = newText ?? "";
        bool hasInlineMarkdown = ContainsMarkdownInlineMarkers(rawTargetText);
        string targetText = hasInlineMarkdown
            ? MarkdownDocumentLayout.StripMarkdownInlineFormatting(rawTargetText)
            : rawTargetText;

        paragraph.RemoveAllChildren();
        if (preservedPPr is not null)
            paragraph.AppendChild(preservedPPr);

        if (!trackChanges)
        {
            if (hasInlineMarkdown)
            {
                foreach (var rSpec in ConvertMarkdownRunsToDocxRuns(MarkdownDocumentLayout.ParseInlines(rawTargetText)))
                {
                    paragraph.AppendChild(BuildWordRun(rSpec));
                }
            }
            else
            {
                var run = new W.Run();
                if (fallbackRPr is not null)
                    run.AppendChild(fallbackRPr.CloneNode(deep: true));
                AppendWordTextWithBreaks(run, targetText);
                paragraph.AppendChild(run);
            }
            return;
        }

        // Compute word-boundary-aligned prefix and suffix so tracked changes highlight the exact changed span cleanly
        int prefixLen = 0;
        int minLen = Math.Min(oldText.Length, targetText.Length);
        while (prefixLen < minLen && oldText[prefixLen] == targetText[prefixLen])
            prefixLen++;

        // Back up prefixLen to word boundary if mid-word
        if (prefixLen > 0 && prefixLen < minLen && !char.IsWhiteSpace(oldText[prefixLen - 1]) && !char.IsWhiteSpace(oldText[prefixLen]))
        {
            while (prefixLen > 0 && !char.IsWhiteSpace(oldText[prefixLen - 1]))
                prefixLen--;
        }

        int oldTail = oldText.Length;
        int newTail = targetText.Length;
        while (oldTail > prefixLen && newTail > prefixLen && oldText[oldTail - 1] == targetText[newTail - 1])
        {
            oldTail--;
            newTail--;
        }

        if (oldTail < oldText.Length && oldTail > prefixLen && !char.IsWhiteSpace(oldText[oldTail]) && !char.IsWhiteSpace(oldText[oldTail - 1]))
        {
            while (oldTail < oldText.Length && newTail < targetText.Length && !char.IsWhiteSpace(oldText[oldTail]))
            {
                oldTail++;
                newTail++;
            }
        }

        // 1. Intact prefix runs with preserved character RunProperties
        AppendGroupedStyledRuns(paragraph, charProps, 0, prefixLen);

        // Representative RunProperties for the edited span
        W.RunProperties? middleRPr = (prefixLen < charProps.Count ? charProps[prefixLen].RPr : null)
            ?? (prefixLen > 0 && prefixLen - 1 < charProps.Count ? charProps[prefixLen - 1].RPr : null)
            ?? fallbackRPr;

        string deletedSpan = oldText[prefixLen..oldTail];
        string insertedSpan = targetText[prefixLen..newTail];
        DateTime parsedDate = DateTime.Parse(isoUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

        // 2. Deleted span (<w:del>)
        if (deletedSpan.Length > 0)
        {
            var delRun = new W.Run();
            if (middleRPr is not null)
                delRun.AppendChild(middleRPr.CloneNode(deep: true));
            delRun.AppendChild(new W.DeletedText(deletedSpan) { Space = SpaceProcessingModeValues.Preserve });

            var wDel = new W.DeletedRun(delRun)
            {
                Id = (nextRevisionId++).ToString(CultureInfo.InvariantCulture),
                Author = author,
                Date = parsedDate
            };
            paragraph.AppendChild(wDel);
        }

        // 3. Inserted span (<w:ins>)
        if (insertedSpan.Length > 0)
        {
            var insRun = new W.Run();
            if (middleRPr is not null)
                insRun.AppendChild(middleRPr.CloneNode(deep: true));
            insRun.AppendChild(new W.Text(insertedSpan) { Space = SpaceProcessingModeValues.Preserve });

            var wIns = new W.InsertedRun(insRun)
            {
                Id = (nextRevisionId++).ToString(CultureInfo.InvariantCulture),
                Author = author,
                Date = parsedDate
            };
            paragraph.AppendChild(wIns);
        }

        // 4. Intact suffix runs with preserved character RunProperties
        AppendGroupedStyledRuns(paragraph, charProps, oldTail, oldText.Length - oldTail);
    }

    private static void AppendGroupedStyledRuns(
        W.Paragraph paragraph,
        List<(char Ch, W.RunProperties? RPr)> charProps,
        int start,
        int length)
    {
        if (length <= 0 || start >= charProps.Count)
            return;

        int end = Math.Min(charProps.Count, start + length);
        int idx = start;
        while (idx < end)
        {
            var rPr = charProps[idx].RPr;
            string rPrXml = rPr?.OuterXml ?? "";
            var sb = new StringBuilder();
            sb.Append(charProps[idx].Ch);
            idx++;
            while (idx < end && string.Equals(charProps[idx].RPr?.OuterXml ?? "", rPrXml, StringComparison.Ordinal))
            {
                sb.Append(charProps[idx].Ch);
                idx++;
            }

            var run = new W.Run();
            if (rPr is not null)
                run.AppendChild(rPr.CloneNode(deep: true));
            run.AppendChild(new W.Text(sb.ToString()) { Space = SpaceProcessingModeValues.Preserve });
            paragraph.AppendChild(run);
        }
    }

    private static W.Paragraph? ResolveTargetWordParagraph(List<W.Paragraph> paragraphs, DocxParagraphEditSpec edit)
    {
        var nonEmpty = paragraphs
            .Where(static p => p.InnerText.Length > 0 || p.Elements<W.InsertedRun>().Any() || p.Elements<W.DeletedRun>().Any())
            .ToList();
        var pool = nonEmpty.Count > 0 ? nonEmpty : paragraphs;
        if (pool.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(edit.MatchText))
        {
            string needle = edit.MatchText.Trim();
            var matched = pool.FirstOrDefault(p => GetAcceptedWordParagraphText(p).Contains(needle, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
                return matched;
        }

        if (edit.ParagraphIndex is int idx)
        {
            if (idx >= 0 && idx < pool.Count)
                return pool[idx];
            if (idx == pool.Count && idx >= 1)
                return pool[idx - 1];
        }

        return null;
    }

    private static string GetAcceptedWordParagraphText(W.Paragraph p)
    {
        var sb = new StringBuilder();
        foreach (var child in p.ChildElements)
        {
            if (child is W.Run r)
                sb.Append(ExtractRunText(r, includeDeleted: false));
            else if (child is W.InsertedRun ins)
            {
                foreach (var ir in ins.Elements<W.Run>())
                    sb.Append(ExtractRunText(ir, includeDeleted: false));
            }
        }

        return sb.ToString();
    }

    private static int FindMaxWordRevisionId(W.Body body)
    {
        int max = 0;
        foreach (var ins in body.Descendants<W.InsertedRun>())
        {
            if (int.TryParse(ins.Id?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v > max)
                max = v;
        }

        foreach (var del in body.Descendants<W.DeletedRun>())
        {
            if (int.TryParse(del.Id?.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) && v > max)
                max = v;
        }

        return max;
    }

    private static string ExtractRunText(W.Run run, bool includeDeleted)
    {
        var sb = new StringBuilder();
        foreach (var el in run.ChildElements)
        {
            if (!includeDeleted && el is W.Text wt)
                sb.Append(wt.Text);
            else if (includeDeleted && el is W.DeletedText dt)
                sb.Append(dt.Text);
            else if (el is W.Break)
                sb.Append('\n');
            else if (el is W.TabChar)
                sb.Append('\t');
        }

        return sb.ToString();
    }

    private static DocxRunPreview BuildRunPreview(
        W.Run run,
        string text,
        bool isIns,
        bool isDel,
        string? author,
        string? date,
        string? changeId)
    {
        var rPr = run.RunProperties;
        bool bold = rPr?.Bold is not null && (rPr.Bold.Val is null || rPr.Bold.Val.Value);
        bool italic = rPr?.Italic is not null && (rPr.Italic.Val is null || rPr.Italic.Val.Value);
        bool underline = rPr?.Underline?.Val is not null && rPr.Underline.Val.Value != W.UnderlineValues.None;
        string? color = rPr?.Color?.Val?.Value;
        if (!string.IsNullOrWhiteSpace(color) && !string.Equals(color, "auto", StringComparison.OrdinalIgnoreCase) && !color.StartsWith('#'))
            color = "#" + color;

        double? sizePt = null;
        if (double.TryParse(rPr?.FontSize?.Val?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double halfPts))
            sizePt = halfPts / 2.0;

        return new DocxRunPreview(
            Text: text,
            IsBold: bold,
            IsItalic: italic,
            IsUnderline: underline,
            ColorHex: color,
            FontSizePt: sizePt,
            IsInserted: isIns,
            IsDeleted: isDel,
            ChangeAuthor: author,
            ChangeDate: date,
            ChangeId: changeId);
    }

    private static W.Paragraph BuildWordThematicBreakParagraph()
    {
        var pPr = new W.ParagraphProperties(
            new W.ParagraphStyleId { Val = "Normal" },
            new W.ParagraphBorders(
                new W.BottomBorder
                {
                    Val = W.BorderValues.Single,
                    Color = "CBD5E1",
                    Size = 6U,
                    Space = 1U
                }),
            new W.SpacingBetweenLines { Before = "120", After = "120" });
        return new W.Paragraph(pPr);
    }

    private static W.Paragraph BuildWordParagraph(DocxParagraphSpec spec)
    {
        var pPr = new W.ParagraphProperties();
        string styleId = string.IsNullOrWhiteSpace(spec.StyleId) ? "Normal" : spec.StyleId.Trim();
        pPr.AppendChild(new W.ParagraphStyleId { Val = styleId });

        if (spec.Bullet)
        {
            pPr.AppendChild(new W.NumberingProperties(
                new W.NumberingLevelReference { Val = Math.Clamp(spec.ListLevel, 0, 4) },
                new W.NumberingId { Val = 1 }));
        }

        if (!string.IsNullOrWhiteSpace(spec.LeftBorderColorHex))
        {
            string bdrColor = spec.LeftBorderColorHex.Trim().TrimStart('#').ToUpperInvariant();
            if (bdrColor.Length == 6)
            {
                pPr.AppendChild(new W.ParagraphBorders(
                    new W.LeftBorder
                    {
                        Val = W.BorderValues.Single,
                        Color = bdrColor,
                        Size = 18U,
                        Space = 8U
                    }));
            }
        }

        if (!string.IsNullOrWhiteSpace(spec.ShadingFillHex))
        {
            string fillHex = spec.ShadingFillHex.Trim().TrimStart('#').ToUpperInvariant();
            if (fillHex.Length == 6)
            {
                pPr.AppendChild(new W.Shading
                {
                    Val = W.ShadingPatternValues.Clear,
                    Color = "auto",
                    Fill = fillHex
                });
            }
        }

        int before = spec.SpaceBeforeTwips ?? (styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) ? 200 : 60);
        int after = spec.SpaceAfterTwips ?? 120;
        pPr.AppendChild(new W.SpacingBetweenLines
        {
            Before = before.ToString(CultureInfo.InvariantCulture),
            After = after.ToString(CultureInfo.InvariantCulture)
        });

        if (spec.LeftIndentTwips.HasValue || spec.HangingTwips.HasValue)
        {
            var ind = new W.Indentation();
            if (spec.LeftIndentTwips is int lTwips)
                ind.Left = Math.Max(0, lTwips).ToString(CultureInfo.InvariantCulture);
            if (spec.HangingTwips is int hTwips && hTwips > 0)
                ind.Hanging = hTwips.ToString(CultureInfo.InvariantCulture);
            pPr.AppendChild(ind);
        }

        if (!string.IsNullOrWhiteSpace(spec.Alignment))
        {
            var jc = spec.Alignment.Trim().ToLowerInvariant() switch
            {
                "center" => W.JustificationValues.Center,
                "right" => W.JustificationValues.Right,
                "both" or "justify" => W.JustificationValues.Both,
                _ => W.JustificationValues.Left
            };
            pPr.AppendChild(new W.Justification { Val = jc });
        }

        bool paragraphHasShading = !string.IsNullOrWhiteSpace(spec.ShadingFillHex);
        var p = new W.Paragraph(pPr);
        if (spec.Runs is { Count: > 0 })
        {
            foreach (var rSpec in spec.Runs)
            {
                p.AppendChild(BuildWordRun(rSpec, suppressInlineCodeShading: paragraphHasShading));
            }
        }
        else
        {
            p.AppendChild(BuildWordRun(new DocxRunSpec(spec.Text ?? ""), suppressInlineCodeShading: paragraphHasShading));
        }

        return p;
    }

    private static W.Run BuildWordRun(DocxRunSpec rSpec, bool suppressInlineCodeShading = false)
    {
        var rPr = new W.RunProperties();
        bool hasProps = false;

        if (rSpec.IsCode)
        {
            rPr.AppendChild(new W.RunFonts
            {
                Ascii = "Courier New",
                HighAnsi = "Courier New",
                ComplexScript = "Courier New"
            });
            hasProps = true;
        }

        if (rSpec.Bold)
        {
            rPr.AppendChild(new W.Bold());
            hasProps = true;
        }

        if (rSpec.Italic)
        {
            rPr.AppendChild(new W.Italic());
            hasProps = true;
        }

        if (rSpec.Strikethrough)
        {
            rPr.AppendChild(new W.Strike());
            hasProps = true;
        }

        if (!string.IsNullOrWhiteSpace(rSpec.ColorHex))
        {
            string hex = rSpec.ColorHex.Trim().TrimStart('#').ToUpperInvariant();
            if (hex.Length == 6)
            {
                rPr.AppendChild(new W.Color { Val = hex });
                hasProps = true;
            }
        }

        double? effectiveSizePt = rSpec.FontSizePt ?? (rSpec.IsCode ? 9.5 : null);
        if (effectiveSizePt is double pt && pt > 0)
        {
            int halfPts = (int)Math.Round(pt * 2.0);
            string szVal = halfPts.ToString(CultureInfo.InvariantCulture);
            rPr.AppendChild(new W.FontSize { Val = szVal });
            rPr.AppendChild(new W.FontSizeComplexScript { Val = szVal });
            hasProps = true;
        }

        if (rSpec.Underline)
        {
            rPr.AppendChild(new W.Underline { Val = W.UnderlineValues.Single });
            hasProps = true;
        }

        if (rSpec.IsCode && !suppressInlineCodeShading)
        {
            rPr.AppendChild(new W.Shading
            {
                Val = W.ShadingPatternValues.Clear,
                Color = "auto",
                Fill = "EEF1F6"
            });
            hasProps = true;
        }

        var run = new W.Run();
        if (hasProps)
            run.AppendChild(rPr);
        AppendWordTextWithBreaks(run, rSpec.Text ?? "");
        return run;
    }

    private static void AppendWordTextWithBreaks(W.Run run, string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('\n'))
        {
            run.AppendChild(new W.Text(text ?? "") { Space = SpaceProcessingModeValues.Preserve });
            return;
        }

        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
                run.AppendChild(new W.Break());
            run.AppendChild(new W.Text(lines[i]) { Space = SpaceProcessingModeValues.Preserve });
        }
    }

    private static W.Table BuildWordTable(DocxTableSpec spec)
    {
        var allRows = new List<MarkdownTableRowModel>();
        int colCount = spec.Headers.Count;
        foreach (var r in spec.Rows)
        {
            if (r.Count > colCount)
                colCount = r.Count;
        }

        colCount = Math.Max(1, colCount);

        if (spec.Headers.Count > 0)
        {
            var headerCells = new List<MarkdownTableCellModel>(colCount);
            for (int c = 0; c < colCount; c++)
            {
                string raw = c < spec.Headers.Count ? spec.Headers[c] : "";
                var runs = ContainsMarkdownInlineMarkers(raw)
                    ? MarkdownDocumentLayout.ParseInlines(raw)
                    : [new MarkdownInlineRun(raw)];
                headerCells.Add(new MarkdownTableCellModel(runs, IsHeader: true));
            }

            allRows.Add(new MarkdownTableRowModel(headerCells, IsHeader: true));
        }

        foreach (var row in spec.Rows)
        {
            var bodyCells = new List<MarkdownTableCellModel>(colCount);
            for (int c = 0; c < colCount; c++)
            {
                string raw = c < row.Count ? row[c] : "";
                var runs = ContainsMarkdownInlineMarkers(raw)
                    ? MarkdownDocumentLayout.ParseInlines(raw)
                    : [new MarkdownInlineRun(raw)];
                bodyCells.Add(new MarkdownTableCellModel(runs, IsHeader: false));
            }

            allRows.Add(new MarkdownTableRowModel(bodyCells, IsHeader: false));
        }

        var alignments = Enumerable.Repeat(MarkdownTableColumnAlignment.Left, colCount).ToList();
        return BuildRichWordTable(new RichDocxTableModel(alignments, allRows));
    }

    private static W.Table BuildRichWordTable(RichDocxTableModel model)
    {
        int colCount = Math.Max(1, model.Alignments.Count);
        foreach (var r in model.Rows)
        {
            if (r.Cells.Count > colCount)
                colCount = r.Cells.Count;
        }

        int[] colWidthsDxa = ComputeProportionalTableColumnWidths(model.Rows, colCount, totalWidthUnits: 9360);

        var tblProps = new W.TableProperties(
            new W.TableWidth { Width = "5000", Type = W.TableWidthUnitValues.Pct },
            new W.TableBorders(
                new W.TopBorder { Val = W.BorderValues.Single, Color = "BFC7D1", Size = 6U },
                new W.LeftBorder { Val = W.BorderValues.Single, Color = "BFC7D1", Size = 6U },
                new W.BottomBorder { Val = W.BorderValues.Single, Color = "BFC7D1", Size = 6U },
                new W.RightBorder { Val = W.BorderValues.Single, Color = "BFC7D1", Size = 6U },
                new W.InsideHorizontalBorder { Val = W.BorderValues.Single, Color = "D5DCE6", Size = 4U },
                new W.InsideVerticalBorder { Val = W.BorderValues.Single, Color = "D5DCE6", Size = 4U }));

        var tblGrid = new W.TableGrid();
        foreach (int wDxa in colWidthsDxa)
        {
            tblGrid.AppendChild(new W.GridColumn { Width = wDxa.ToString(CultureInfo.InvariantCulture) });
        }

        var table = new W.Table(tblProps, tblGrid);
        bool anyExplicitHeader = model.Rows.Any(static r => r.IsHeader);

        for (int rIdx = 0; rIdx < model.Rows.Count; rIdx++)
        {
            var rowModel = model.Rows[rIdx];
            bool isHeader = rowModel.IsHeader || (!anyExplicitHeader && rIdx == 0 && model.Rows.Count > 1);

            var trPr = new W.TableRowProperties(new W.CantSplit());
            if (isHeader)
                trPr.AppendChild(new W.TableHeader());

            var tr = new W.TableRow(trPr);
            for (int cIdx = 0; cIdx < colCount; cIdx++)
            {
                string widthStr = colWidthsDxa[cIdx].ToString(CultureInfo.InvariantCulture);
                var tcPr = new W.TableCellProperties(
                    new W.TableCellWidth { Width = widthStr, Type = W.TableWidthUnitValues.Dxa });
                if (isHeader)
                {
                    tcPr.AppendChild(new W.Shading
                    {
                        Val = W.ShadingPatternValues.Clear,
                        Color = "auto",
                        Fill = "EDF0F5"
                    });
                }

                string align = cIdx < model.Alignments.Count
                    ? model.Alignments[cIdx] switch
                    {
                        MarkdownTableColumnAlignment.Center => "center",
                        MarkdownTableColumnAlignment.Right => "right",
                        _ => "left"
                    }
                    : "left";

                var cellRuns = cIdx < rowModel.Cells.Count ? rowModel.Cells[cIdx].Runs : [];
                var docxRuns = ConvertMarkdownRunsToDocxRuns(
                    cellRuns,
                    forceBold: isHeader,
                    defaultColorHex: isHeader ? "1E2430" : null);

                var p = BuildWordParagraph(new DocxParagraphSpec(
                    StyleId: "Normal",
                    Alignment: align,
                    SpaceBeforeTwips: 40,
                    SpaceAfterTwips: 40,
                    Runs: docxRuns));

                tr.AppendChild(new W.TableCell(tcPr, p));
            }

            table.AppendChild(tr);
        }

        return table;
    }

    private static int[] ComputeProportionalTableColumnWidths(
        IReadOnlyList<MarkdownTableRowModel> rows,
        int colCount,
        int totalWidthUnits)
    {
        int safeCols = Math.Max(1, colCount);
        var maxChars = new double[safeCols];
        for (int c = 0; c < safeCols; c++)
            maxChars[c] = 6.0;

        foreach (var r in rows)
        {
            for (int c = 0; c < Math.Min(safeCols, r.Cells.Count); c++)
            {
                int len = MarkdownDocumentLayout.GetPlainText(r.Cells[c].Runs).Trim().Length;
                if (r.IsHeader)
                    len += 2;
                if (len > maxChars[c])
                    maxChars[c] = Math.Min(len, 90);
            }
        }

        int minCol = Math.Min(totalWidthUnits / safeCols, Math.Max(600, totalWidthUnits / Math.Max(safeCols * 3, 4)));
        var weights = new double[safeCols];
        double weightSum = 0.0;
        for (int c = 0; c < safeCols; c++)
        {
            weights[c] = Math.Sqrt(maxChars[c]);
            weightSum += weights[c];
        }

        var widths = new int[safeCols];
        int remaining = Math.Max(0, totalWidthUnits - (minCol * safeCols));
        int allocated = 0;
        for (int c = 0; c < safeCols; c++)
        {
            int extra = weightSum > 0 ? (int)Math.Round(remaining * (weights[c] / weightSum)) : 0;
            widths[c] = minCol + extra;
            allocated += widths[c];
        }

        widths[safeCols - 1] = Math.Max(minCol, widths[safeCols - 1] + (totalWidthUnits - allocated));
        return widths;
    }

    private static void AddDefaultWordStyles(MainDocumentPart mainPart)
    {
        var stylesPart = mainPart.StyleDefinitionsPart ?? mainPart.AddNewPart<StyleDefinitionsPart>();
        stylesPart.Styles = new W.Styles();
        EnsureRequiredWordStyles(mainPart);
    }

    private static void EnsureRequiredWordStyles(MainDocumentPart mainPart)
    {
        var stylesPart = mainPart.StyleDefinitionsPart ?? mainPart.AddNewPart<StyleDefinitionsPart>();
        var styles = stylesPart.Styles ??= new W.Styles();
        var existing = new HashSet<string>(
            styles.Elements<W.Style>()
                .Select(static s => s.StyleId?.Value ?? "")
                .Where(static s => s.Length > 0),
            StringComparer.OrdinalIgnoreCase);

        void EnsureStyle(W.Style style)
        {
            string id = style.StyleId?.Value ?? "";
            if (id.Length > 0 && existing.Add(id))
                styles.AppendChild(style);
        }

        EnsureStyle(CreateParagraphStyle("Normal", "Normal", halfPts: 22, colorHex: "1F2328", bold: false, isDefault: existing.Count == 0));
        EnsureStyle(CreateParagraphStyle("Title", "Title", halfPts: 48, colorHex: "2C1D24", bold: true));
        EnsureStyle(CreateParagraphStyle("Heading1", "heading 1", halfPts: 34, colorHex: "83475A", bold: true));
        EnsureStyle(CreateParagraphStyle("Heading2", "heading 2", halfPts: 28, colorHex: "5A3644", bold: true));
        EnsureStyle(CreateParagraphStyle("Heading3", "heading 3", halfPts: 24, colorHex: "444A52", bold: true));
        EnsureStyle(CreateParagraphStyle("Heading4", "heading 4", halfPts: 22, colorHex: "444A52", bold: true, italic: true));
        EnsureStyle(CreateParagraphStyle("Quote", "Quote", halfPts: 22, colorHex: "57606A", bold: false, italic: true));
        EnsureStyle(CreateParagraphStyle("CodeBlock", "Code Block", halfPts: 19, colorHex: "1F2328", bold: false, fontFamily: "Courier New"));
        EnsureStyle(CreateParagraphStyle("ListParagraph", "List Paragraph", halfPts: 22, colorHex: "1F2328", bold: false));

        stylesPart.Styles.Save();
    }

    private static W.Style CreateParagraphStyle(
        string styleId,
        string styleName,
        int halfPts,
        string colorHex,
        bool bold,
        bool italic = false,
        bool isDefault = false,
        string fontFamily = "Calibri")
    {
        var rPr = new W.StyleRunProperties(
            new W.RunFonts { Ascii = fontFamily, HighAnsi = fontFamily, ComplexScript = fontFamily },
            new W.Color { Val = colorHex },
            new W.FontSize { Val = halfPts.ToString(CultureInfo.InvariantCulture) });
        if (bold) rPr.AppendChild(new W.Bold());
        if (italic) rPr.AppendChild(new W.Italic());

        return new W.Style(
            new W.StyleName { Val = styleName },
            new W.PrimaryStyle(),
            rPr)
        {
            Type = W.StyleValues.Paragraph,
            StyleId = styleId,
            Default = isDefault
        };
    }

    private static void AddDefaultBulletNumbering(MainDocumentPart mainPart)
    {
        var numPart = mainPart.AddNewPart<NumberingDefinitionsPart>();
        var absNum = new W.AbstractNum(
            new W.Level(
                new W.StartNumberingValue { Val = 1 },
                new W.NumberingFormat { Val = W.NumberFormatValues.Bullet },
                new W.LevelText { Val = "•" },
                new W.LevelJustification { Val = W.LevelJustificationValues.Left },
                new W.PreviousParagraphProperties(new W.Indentation { Left = "720", Hanging = "360" }))
            { LevelIndex = 0 })
        { AbstractNumberId = 1 };

        var numInstance = new W.NumberingInstance(new W.AbstractNumId { Val = 1 }) { NumberID = 1 };
        numPart.Numbering = new W.Numbering(absNum, numInstance);
        numPart.Numbering.Save();
    }

    // ==================== XLSX Engine (m6-xlsx-create, m6-xlsx-edit, m6-markdown-ast-layout) ====================

    private sealed record XlsxParsedCellUpdate(
        XlsxCellUpdateSpec Update,
        string? ExplicitDataType);

    private sealed record XlsxParsedRevisionPlan(
        IReadOnlyList<XlsxParsedCellUpdate> CellUpdates,
        IReadOnlyList<XlsxSheetSpec> AddSheets,
        IReadOnlyList<(XlsxSheetSpec Sheet, bool HadExplicitHeading)> UpsertMarkdownSheets);

    public static DocumentWorkerExecutionResult CreateXlsx(
        string title,
        string fileName,
        string? content,
        JsonElement? spec)
    {
        var wbSpec = ParseXlsxSpec(title, content, spec);
        var mutableSheets = new Dictionary<string, Dictionary<string, XlsxMutableCell>>(StringComparer.OrdinalIgnoreCase);
        var sheetOrder = new List<string>();
        var usedSheetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sheetNameRemap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var chartsBySheet = new Dictionary<string, List<XlsxChartSpec>>(StringComparer.OrdinalIgnoreCase);

        foreach (var sSpec in wbSpec.Sheets)
        {
            string sanitizedBase = SanitizeSheetName(sSpec.Name, sheetOrder.Count + 1);
            string sName = EnsureUniqueSheetName(sanitizedBase, usedSheetNames);
            sheetOrder.Add(sName);
            RegisterSheetNameMapping(sheetNameRemap, sSpec.Name, sanitizedBase, sName);

            var cellMap = new Dictionary<string, XlsxMutableCell>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in sSpec.Cells)
            {
                string normRef = NormalizeCellReference(c.CellRef);
                string? cleanFormula = CleanFormula(c.Formula);
                string? resolvedType = c.DataType;
                if (cleanFormula is null && string.IsNullOrEmpty(resolvedType) && IsLeadingZeroIdentifierString(c.Value))
                {
                    resolvedType = "string";
                }

                cellMap[normRef] = new XlsxMutableCell(normRef, c.Value, cleanFormula, resolvedType, c.IsHeader);
            }

            mutableSheets[sName] = cellMap;
            if (sSpec.Charts is { Count: > 0 })
                chartsBySheet[sName] = sSpec.Charts.ToList();
        }

        RewriteWorkbookFormulaSheetReferences(mutableSheets, sheetNameRemap);
        XlsxFormulaEvaluator.EvaluateWorkbook(mutableSheets);

        byte[] xlsxBytes = WriteSpreadsheetPackage(sheetOrder, mutableSheets, chartsBySheet, sheetNameRemap);
        var ingested = IngestXlsx(fileName, ArtifactFormatters.XlsxMediaType, xlsxBytes);
        var xl = ingested.Preview!.Xlsx!;

        return new DocumentWorkerExecutionResult(
            ArtifactBytes: xlsxBytes,
            Sha256: ingested.Sha256,
            Format: ArtifactFormat.Xlsx,
            MediaType: ArtifactFormatters.XlsxMediaType,
            Summary: $"Created XLSX '{title}' ({xl.Sheets.Count} sheet(s), {xl.FormulaCount} evaluated formula(s), {xl.ChartCount} chart(s)).",
            Preview: ingested.Preview);
    }

    public static DocumentWorkerExecutionResult ReviseXlsx(
        string title,
        string fileName,
        ReadOnlySpan<byte> baseBytes,
        string? content,
        JsonElement? operations)
    {
        var revPlan = ParseXlsxRevisionPlan(title, content, operations);

        using var ms = new MemoryStream();
        ms.Write(baseBytes);
        ms.Position = 0;

        int updatedCellsCount = 0;
        int refreshedChartsCount = 0;

        using (var spreadsheet = SpreadsheetDocument.Open(ms, isEditable: true))
        {
            var wbPart = spreadsheet.WorkbookPart
                ?? throw new WorkspaceValidationException("invalid_xlsx", "WorkbookPart is missing.");
            var wb = wbPart.Workbook
                ?? throw new WorkspaceValidationException("invalid_xlsx", "Workbook root is missing.");
            var sheetsEl = wb.Sheets
                ?? throw new WorkspaceValidationException("invalid_xlsx", "Workbook Sheets collection is missing.");

            var sharedStrings = ReadSharedStrings(wbPart);
            var mutableSheets = new Dictionary<string, Dictionary<string, XlsxMutableCell>>(StringComparer.OrdinalIgnoreCase);
            var wsPartsByName = new Dictionary<string, WorksheetPart>(StringComparer.OrdinalIgnoreCase);
            var usedSheetNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var sheetNameRemap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var claimedSheetsInPass = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pendingCharts = new List<(WorksheetPart WsPart, string SheetName, IReadOnlyList<XlsxChartSpec> Charts)>();
            string firstSheetName = "";

            foreach (var sheet in sheetsEl.Elements<S.Sheet>())
            {
                string sName = sheet.Name?.Value ?? "Sheet1";
                string? relId = sheet.Id?.Value;
                if (string.IsNullOrEmpty(relId)) continue;
                if (firstSheetName.Length == 0) firstSheetName = sName;
                usedSheetNames.Add(sName);
                sheetNameRemap[sName] = sName;

                var wsPart = (WorksheetPart)wbPart.GetPartById(relId);
                wsPartsByName[sName] = wsPart;
                mutableSheets[sName] = ExtractMutableCellsFromWorksheet(wsPart, sharedStrings);
            }

            uint nextSheetId = sheetsEl.Elements<S.Sheet>().Select(static s => s.SheetId?.Value ?? 0U).DefaultIfEmpty(0U).Max() + 1U;

            string AddNewWorksheetFromSpec(XlsxSheetSpec addSpec)
            {
                string sanitizedBase = SanitizeSheetName(addSpec.Name, (int)nextSheetId);
                string sName = EnsureUniqueSheetName(sanitizedBase, usedSheetNames);
                RegisterSheetNameMapping(sheetNameRemap, addSpec.Name, sanitizedBase, sName);

                var wsPart = wbPart.AddNewPart<WorksheetPart>();
                wsPart.Worksheet = new S.Worksheet(new S.SheetData());
                string relId = wbPart.GetIdOfPart(wsPart);
                sheetsEl.AppendChild(new S.Sheet { Name = sName, SheetId = nextSheetId++, Id = relId });
                wsPartsByName[sName] = wsPart;
                if (firstSheetName.Length == 0)
                    firstSheetName = sName;

                var cellMap = new Dictionary<string, XlsxMutableCell>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in addSpec.Cells)
                {
                    string normRef = NormalizeCellReference(c.CellRef);
                    string? cleanFormula = CleanFormula(c.Formula);
                    string? resolvedType = c.DataType;
                    if (cleanFormula is null && string.IsNullOrEmpty(resolvedType) && IsLeadingZeroIdentifierString(c.Value))
                    {
                        resolvedType = "string";
                    }

                    cellMap[normRef] = new XlsxMutableCell(normRef, c.Value, cleanFormula, resolvedType, c.IsHeader);
                    updatedCellsCount++;
                }

                mutableSheets[sName] = cellMap;
                if (addSpec.Charts is { Count: > 0 })
                {
                    pendingCharts.Add((wsPart, sName, addSpec.Charts));
                }

                return sName;
            }

            if (revPlan.AddSheets.Count > 0)
            {
                foreach (var addSpec in revPlan.AddSheets)
                {
                    string addedName = AddNewWorksheetFromSpec(addSpec);
                    claimedSheetsInPass.Add(addedName);
                }
            }

            if (revPlan.UpsertMarkdownSheets.Count > 0)
            {
                foreach (var (mdSheet, hadExplicitHeading) in revPlan.UpsertMarkdownSheets)
                {
                    string sanitizedCandidate = SanitizeSheetName(mdSheet.Name, (int)nextSheetId);
                    string? matchedExisting = mutableSheets.Keys.FirstOrDefault(k =>
                        !claimedSheetsInPass.Contains(k) &&
                        (string.Equals(k, sanitizedCandidate, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(k, mdSheet.Name, StringComparison.OrdinalIgnoreCase)));

                    if (matchedExisting is null &&
                        !hadExplicitHeading &&
                        revPlan.UpsertMarkdownSheets.Count == 1 &&
                        !string.IsNullOrEmpty(firstSheetName) &&
                        !claimedSheetsInPass.Contains(firstSheetName))
                    {
                        matchedExisting = firstSheetName;
                    }

                    if (matchedExisting is not null)
                    {
                        RegisterSheetNameMapping(sheetNameRemap, mdSheet.Name, sanitizedCandidate, matchedExisting);
                        var replacementMap = new Dictionary<string, XlsxMutableCell>(StringComparer.OrdinalIgnoreCase);
                        foreach (var c in mdSheet.Cells)
                        {
                            string normRef = NormalizeCellReference(c.CellRef);
                            string? cleanFormula = CleanFormula(c.Formula);
                            string? resolvedType = c.DataType;
                            if (cleanFormula is null && string.IsNullOrEmpty(resolvedType) && IsLeadingZeroIdentifierString(c.Value))
                            {
                                resolvedType = "string";
                            }

                            replacementMap[normRef] = new XlsxMutableCell(normRef, c.Value, cleanFormula, resolvedType, c.IsHeader);
                            updatedCellsCount++;
                        }

                        mutableSheets[matchedExisting] = replacementMap;
                        claimedSheetsInPass.Add(matchedExisting);
                    }
                    else
                    {
                        string createdName = AddNewWorksheetFromSpec(mdSheet);
                        claimedSheetsInPass.Add(createdName);
                    }
                }
            }

            if (revPlan.CellUpdates.Count > 0)
            {
                foreach (var updEntry in revPlan.CellUpdates)
                {
                    var upd = updEntry.Update;
                    string targetSheet = string.IsNullOrWhiteSpace(upd.SheetName) ? firstSheetName : upd.SheetName.Trim();
                    if (!mutableSheets.TryGetValue(targetSheet, out var cellMap))
                    {
                        if (sheetNameRemap.TryGetValue(targetSheet, out string? remappedSheet) &&
                            mutableSheets.TryGetValue(remappedSheet, out cellMap))
                        {
                            targetSheet = remappedSheet;
                        }
                        else if (mutableSheets.TryGetValue(SanitizeSheetName(targetSheet, 1), out cellMap))
                        {
                            targetSheet = SanitizeSheetName(targetSheet, 1);
                        }
                        else
                        {
                            throw new WorkspaceValidationException(
                                "sheet_not_found",
                                $"Worksheet '{targetSheet}' does not exist in '{fileName}'.");
                        }
                    }

                    string normRef = NormalizeCellReference(upd.CellRef);
                    string? cleanFormula = CleanFormula(upd.Formula);
                    if (cleanFormula is null && upd.Value is not null && upd.Value.StartsWith('='))
                    {
                        cleanFormula = CleanFormula(upd.Value);
                        cellMap[normRef] = new XlsxMutableCell(normRef, null, cleanFormula, null);
                    }
                    else
                    {
                        string? cleanedVal = upd.Value is not null && ContainsMarkdownInlineMarkers(upd.Value)
                            ? MarkdownDocumentLayout.StripMarkdownInlineFormatting(upd.Value)
                            : upd.Value;
                        string? resolvedType = updEntry.ExplicitDataType;
                        if (cleanFormula is null && string.IsNullOrEmpty(resolvedType) && IsLeadingZeroIdentifierString(cleanedVal))
                        {
                            resolvedType = "string";
                        }

                        cellMap[normRef] = new XlsxMutableCell(normRef, cleanedVal, cleanFormula, resolvedType);
                    }

                    updatedCellsCount++;
                }
            }

            bool anyHeaders = mutableSheets.Values.Any(static m => m.Values.Any(static c => c.IsHeader));
            uint headerStyleIndex = anyHeaders ? EnsureSpreadsheetHeaderStyleIndex(wbPart) : 1U;

            // Deterministically recalculate full workbook formula DAG
            RewriteWorkbookFormulaSheetReferences(mutableSheets, sheetNameRemap);
            XlsxFormulaEvaluator.EvaluateWorkbook(mutableSheets);

            foreach (var (chartWsPart, chartSheetName, chartSpecs) in pendingCharts)
            {
                AttachChartsToWorksheet(chartWsPart, chartSheetName, chartSpecs, mutableSheets, sheetNameRemap);
            }

            // Write updated cells and cached <v> values back into each WorksheetPart
            foreach (var (sName, wsPart) in wsPartsByName)
            {
                if (mutableSheets.TryGetValue(sName, out var cellMap))
                {
                    WriteMutableCellsToWorksheet(wsPart, cellMap, headerStyleIndex);
                }

                // Refresh all embedded DrawingML chart caches and verify chart references remain intact
                if (wsPart.DrawingsPart is { } drawingsPart)
                {
                    foreach (var chartPart in drawingsPart.ChartParts)
                    {
                        RefreshChartCachesAndValidateReferences(chartPart, sName, mutableSheets);
                        refreshedChartsCount++;
                    }
                }

                wsPart.Worksheet?.Save();
            }

            wb.Save();
        }

        byte[] revisedBytes = CanonicalizeOpenXmlZip(ms.ToArray(), ArtifactFormat.Xlsx);
        var ingested = IngestXlsx(fileName, ArtifactFormatters.XlsxMediaType, revisedBytes);
        return new DocumentWorkerExecutionResult(
            ArtifactBytes: revisedBytes,
            Sha256: ingested.Sha256,
            Format: ArtifactFormat.Xlsx,
            MediaType: ArtifactFormatters.XlsxMediaType,
            Summary: $"Revised XLSX '{title}' ({updatedCellsCount} cell update(s), recalculated formulas, verified {refreshedChartsCount} chart(s)).",
            Preview: ingested.Preview!);
    }

    private static IngestedDocumentResult IngestXlsx(string fileName, string mediaType, ReadOnlySpan<byte> bytes)
    {
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string safeFile = string.IsNullOrWhiteSpace(fileName) ? "workbook.xlsx" : Path.GetFileName(fileName.Trim());

        using var ms = new MemoryStream(bytes.ToArray(), writable: false);
        using var spreadsheet = SpreadsheetDocument.Open(ms, isEditable: false);
        var wbPart = spreadsheet.WorkbookPart
            ?? throw new WorkspaceValidationException("invalid_xlsx", $"'{safeFile}' is missing xl/workbook.xml.");
        var sharedStrings = ReadSharedStrings(wbPart);

        var sheetPreviews = new List<XlsxSheetPreview>();
        var citations = new List<SourceCitation>();
        var structuredSb = new StringBuilder();
        var plainSb = new StringBuilder();
        int totalFormulas = 0;
        int totalCharts = 0;
        bool allFormulasConsistent = true;

        var rawWorkbook = new Dictionary<string, Dictionary<string, XlsxMutableCell>>(StringComparer.OrdinalIgnoreCase);
        var orderedSheets = new List<(string Name, WorksheetPart Part)>();

        if (wbPart.Workbook?.Sheets is { } sheetsEl)
        {
            foreach (var sheet in sheetsEl.Elements<S.Sheet>())
            {
                string sName = sheet.Name?.Value ?? "Sheet";
                string? relId = sheet.Id?.Value;
                if (string.IsNullOrEmpty(relId)) continue;
                var wsPart = (WorksheetPart)wbPart.GetPartById(relId);
                orderedSheets.Add((sName, wsPart));
                rawWorkbook[sName] = ExtractMutableCellsFromWorksheet(wsPart, sharedStrings);
            }
        }

        // Evaluate a shadow copy to verify cached values
        var evaluatedShadow = rawWorkbook.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.ToDictionary(
                c => c.Key,
                c => new XlsxMutableCell(c.Value.CellRef, c.Value.RawValue, c.Value.Formula, c.Value.ExplicitDataType),
                StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        XlsxFormulaEvaluator.EvaluateWorkbook(evaluatedShadow);

        structuredSb.AppendLine($"### Excel Workbook (XLSX): {safeFile} ({orderedSheets.Count} worksheet(s))");

        foreach (var (sName, wsPart) in orderedSheets)
        {
            var rawCells = rawWorkbook[sName];
            var evalCells = evaluatedShadow[sName];
            var cellPreviews = new List<XlsxCellPreview>();
            int maxRow = 0;
            int maxCol = 0;

            plainSb.AppendLine($"[{sName}]");

            foreach (var rawCell in rawCells.Values
                .OrderBy(static c => XlsxFormulaEvaluator.ParseCellCoordinates(c.CellRef).Row)
                .ThenBy(static c => XlsxFormulaEvaluator.ParseCellCoordinates(c.CellRef).Col))
            {
                var (col, row) = XlsxFormulaEvaluator.ParseCellCoordinates(rawCell.CellRef);
                if (row > maxRow) maxRow = row;
                if (col > maxCol) maxCol = col;

                var evalCell = evalCells[rawCell.CellRef];
                string displayVal = !string.IsNullOrEmpty(rawCell.RawValue)
                    ? rawCell.RawValue!
                    : (evalCell.EvaluatedDisplay ?? "");

                if (!string.IsNullOrWhiteSpace(rawCell.Formula))
                {
                    totalFormulas++;
                    if (!string.IsNullOrEmpty(rawCell.RawValue) &&
                        !XlsxFormulaEvaluator.ValuesEquivalent(rawCell.RawValue!, evalCell.EvaluatedDisplay ?? ""))
                    {
                        allFormulasConsistent = false;
                    }
                }

                string dataType = !string.IsNullOrWhiteSpace(rawCell.Formula)
                    ? "formula"
                    : string.Equals(rawCell.ExplicitDataType, "string", StringComparison.OrdinalIgnoreCase) ||
                      IsLeadingZeroIdentifierString(displayVal)
                        ? "string"
                        : double.TryParse(displayVal, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                            ? "number"
                            : "string";

                cellPreviews.Add(new XlsxCellPreview(
                    CellRef: rawCell.CellRef,
                    RowIndex: row,
                    ColumnIndex: col,
                    DataType: dataType,
                    Formula: rawCell.Formula,
                    DisplayValue: displayVal,
                    RawCachedValue: rawCell.RawValue));

                string anchor = $"{sName}!{rawCell.CellRef}";
                string desc = rawCell.Formula is not null
                    ? $"{displayVal} (={rawCell.Formula})"
                    : displayVal;
                citations.Add(new SourceCitation(safeFile, anchor, desc, "xlsx"));
                structuredSb.AppendLine($"[Source: {safeFile}!{anchor}] {desc}");
                plainSb.AppendLine($"{rawCell.CellRef}: {desc}");
            }

            var chartPreviews = new List<XlsxChartPreview>();
            if (wsPart.DrawingsPart is { } drawingsPart)
            {
                int cIdx = 0;
                foreach (var chartPart in drawingsPart.ChartParts)
                {
                    cIdx++;
                    totalCharts++;
                    var cp = InspectChartPart(chartPart, cIdx, sName, evalCells, evaluatedShadow);
                    chartPreviews.Add(cp);

                    string chartAnchor = $"{sName}#chart{cIdx}";
                    string seriesText = string.Join("; ", cp.Series.Select(static s => $"{s.Name}: {s.ValuesFormula} [{string.Join(", ", s.Values)}]"));
                    string chartSummary = $"{cp.Title} ({cp.ChartKind}) Categories={cp.CategoryFormula} [{string.Join(", ", cp.Categories)}] | {seriesText}";
                    citations.Add(new SourceCitation(safeFile, chartAnchor, Truncate(chartSummary, 220), "xlsx"));
                    structuredSb.AppendLine($"[Source: {safeFile}!{chartAnchor}] {chartSummary}");
                    plainSb.AppendLine($"Chart {cp.Title}: {seriesText}");
                }
            }

            sheetPreviews.Add(new XlsxSheetPreview(sName, maxRow, maxCol, cellPreviews, chartPreviews));
        }

        var xlsxModel = new XlsxPreviewModel(
            Sheets: sheetPreviews,
            FormulaCount: totalFormulas,
            ChartCount: totalCharts,
            AllFormulasConsistent: allFormulasConsistent);

        var preview = new ArtifactPreviewModel(
            Format: ArtifactFormat.Xlsx,
            Title: Path.GetFileNameWithoutExtension(safeFile),
            FileName: safeFile,
            MediaType: mediaType,
            ByteLength: bytes.Length,
            Sha256: sha256,
            PlainText: plainSb.ToString().Trim(),
            SourceText: plainSb.ToString().Trim(),
            Xlsx: xlsxModel);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["sheetCount"] = sheetPreviews.Count.ToString(CultureInfo.InvariantCulture),
            ["formulaCount"] = totalFormulas.ToString(CultureInfo.InvariantCulture),
            ["chartCount"] = totalCharts.ToString(CultureInfo.InvariantCulture)
        };

        return new IngestedDocumentResult(
            FileName: safeFile,
            Format: ArtifactFormat.Xlsx,
            MediaType: mediaType,
            ByteLength: bytes.Length,
            Sha256: sha256,
            StructuredText: structuredSb.ToString().Trim(),
            PlainText: preview.PlainText,
            Citations: citations,
            Preview: preview,
            Metadata: metadata);
    }

    private static byte[] WriteSpreadsheetPackage(
        List<string> sheetOrder,
        Dictionary<string, Dictionary<string, XlsxMutableCell>> mutableSheets,
        Dictionary<string, List<XlsxChartSpec>> chartsBySheet,
        IReadOnlyDictionary<string, string>? sheetNameRemap = null)
    {
        using var ms = new MemoryStream();
        using (var spreadsheet = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook, autoSave: true))
        {
            var wbPart = spreadsheet.AddWorkbookPart();
            AddDefaultSpreadsheetStyles(wbPart);

            wbPart.Workbook = new S.Workbook();
            var sheets = wbPart.Workbook.AppendChild(new S.Sheets());

            uint sheetId = 1U;
            foreach (string sName in sheetOrder)
            {
                var wsPart = wbPart.AddNewPart<WorksheetPart>();
                wsPart.Worksheet = new S.Worksheet(new S.SheetData());
                WriteMutableCellsToWorksheet(wsPart, mutableSheets[sName]);

                if (chartsBySheet.TryGetValue(sName, out var chartSpecs) && chartSpecs.Count > 0)
                {
                    AttachChartsToWorksheet(wsPart, sName, chartSpecs, mutableSheets, sheetNameRemap);
                }

                wsPart.Worksheet.Save();
                string relId = wbPart.GetIdOfPart(wsPart);
                sheets.AppendChild(new S.Sheet
                {
                    Name = sName,
                    SheetId = sheetId++,
                    Id = relId
                });
            }

            wbPart.Workbook.Save();
        }

        return CanonicalizeOpenXmlZip(ms.ToArray(), ArtifactFormat.Xlsx);
    }

    private static void AddDefaultSpreadsheetStyles(WorkbookPart wbPart)
    {
        var stylesPart = wbPart.WorkbookStylesPart ?? wbPart.AddNewPart<WorkbookStylesPart>();
        stylesPart.Stylesheet = new S.Stylesheet(
            new S.Fonts(
                new S.Font(
                    new S.FontSize { Val = 11 },
                    new S.Color { Rgb = "FF1F2328" },
                    new S.FontName { Val = "Calibri" }),
                new S.Font(
                    new S.Bold(),
                    new S.FontSize { Val = 11 },
                    new S.Color { Rgb = "FF1E2430" },
                    new S.FontName { Val = "Calibri" }))
            { Count = 2U },
            new S.Fills(
                new S.Fill(new S.PatternFill { PatternType = S.PatternValues.None }),
                new S.Fill(new S.PatternFill { PatternType = S.PatternValues.Gray125 }),
                new S.Fill(new S.PatternFill(
                    new S.ForegroundColor { Rgb = "FFEDF0F5" },
                    new S.BackgroundColor { Indexed = 64U })
                { PatternType = S.PatternValues.Solid }))
            { Count = 3U },
            new S.Borders(
                new S.Border(new S.LeftBorder(), new S.RightBorder(), new S.TopBorder(), new S.BottomBorder(), new S.DiagonalBorder()),
                new S.Border(
                    new S.LeftBorder(new S.Color { Rgb = "FFD5DCE6" }) { Style = S.BorderStyleValues.Thin },
                    new S.RightBorder(new S.Color { Rgb = "FFD5DCE6" }) { Style = S.BorderStyleValues.Thin },
                    new S.TopBorder(new S.Color { Rgb = "FFBFC7D1" }) { Style = S.BorderStyleValues.Thin },
                    new S.BottomBorder(new S.Color { Rgb = "FFBFC7D1" }) { Style = S.BorderStyleValues.Thin },
                    new S.DiagonalBorder()))
            { Count = 2U },
            new S.CellFormats(
                new S.CellFormat { FontId = 0U, FillId = 0U, BorderId = 0U },
                new S.CellFormat
                {
                    FontId = 1U,
                    FillId = 2U,
                    BorderId = 1U,
                    ApplyFont = true,
                    ApplyFill = true,
                    ApplyBorder = true
                })
            { Count = 2U });
        stylesPart.Stylesheet.Save();
    }

    private static uint EnsureSpreadsheetHeaderStyleIndex(WorkbookPart wbPart)
    {
        if (wbPart.WorkbookStylesPart?.Stylesheet is not { } ss)
        {
            AddDefaultSpreadsheetStyles(wbPart);
            return 1U;
        }

        var fonts = ss.Fonts ??= ss.InsertAt(new S.Fonts(), 0);
        var fills = ss.Fills ??= ss.AppendChild(new S.Fills(
            new S.Fill(new S.PatternFill { PatternType = S.PatternValues.None }),
            new S.Fill(new S.PatternFill { PatternType = S.PatternValues.Gray125 })));
        var borders = ss.Borders ??= ss.AppendChild(new S.Borders(
            new S.Border(new S.LeftBorder(), new S.RightBorder(), new S.TopBorder(), new S.BottomBorder(), new S.DiagonalBorder())));
        var cellFormats = ss.CellFormats ??= ss.AppendChild(new S.CellFormats(
            new S.CellFormat { FontId = 0U, FillId = 0U, BorderId = 0U }));

        var cfList = cellFormats.Elements<S.CellFormat>().ToList();
        if (cfList.Count >= 2 && cfList[1].ApplyFont?.Value == true && cfList[1].ApplyFill?.Value == true)
            return 1U;

        uint boldFontId = (uint)fonts.Elements<S.Font>().Count();
        fonts.AppendChild(new S.Font(
            new S.Bold(),
            new S.FontSize { Val = 11 },
            new S.Color { Rgb = "FF1E2430" },
            new S.FontName { Val = "Calibri" }));
        fonts.Count = boldFontId + 1U;

        uint headerFillId = (uint)fills.Elements<S.Fill>().Count();
        fills.AppendChild(new S.Fill(new S.PatternFill(
            new S.ForegroundColor { Rgb = "FFEDF0F5" },
            new S.BackgroundColor { Indexed = 64U })
        { PatternType = S.PatternValues.Solid }));
        fills.Count = headerFillId + 1U;

        uint headerBorderId = (uint)borders.Elements<S.Border>().Count();
        borders.AppendChild(new S.Border(
            new S.LeftBorder(new S.Color { Rgb = "FFD5DCE6" }) { Style = S.BorderStyleValues.Thin },
            new S.RightBorder(new S.Color { Rgb = "FFD5DCE6" }) { Style = S.BorderStyleValues.Thin },
            new S.TopBorder(new S.Color { Rgb = "FFBFC7D1" }) { Style = S.BorderStyleValues.Thin },
            new S.BottomBorder(new S.Color { Rgb = "FFBFC7D1" }) { Style = S.BorderStyleValues.Thin },
            new S.DiagonalBorder()));
        borders.Count = headerBorderId + 1U;

        uint styleIdx = (uint)cfList.Count;
        cellFormats.AppendChild(new S.CellFormat
        {
            FontId = boldFontId,
            FillId = headerFillId,
            BorderId = headerBorderId,
            ApplyFont = true,
            ApplyFill = true,
            ApplyBorder = true
        });
        cellFormats.Count = styleIdx + 1U;
        ss.Save();
        return styleIdx;
    }

    private static void WriteMutableCellsToWorksheet(
        WorksheetPart wsPart,
        Dictionary<string, XlsxMutableCell> cellMap,
        uint headerStyleIndex = 1U)
    {
        var worksheet = wsPart.Worksheet ??= new S.Worksheet();
        var sheetData = worksheet.GetFirstChild<S.SheetData>();
        if (sheetData is null)
        {
            sheetData = new S.SheetData();
            worksheet.InsertAt(sheetData, 0);
        }

        sheetData.RemoveAllChildren();

        var groupedByRow = cellMap.Values
            .Select(c => (Cell: c, Coords: XlsxFormulaEvaluator.ParseCellCoordinates(c.CellRef)))
            .Where(static x => x.Coords.Row > 0 && x.Coords.Col > 0)
            .GroupBy(static x => x.Coords.Row)
            .OrderBy(static g => g.Key);

        foreach (var rowGroup in groupedByRow)
        {
            var rowEl = new S.Row { RowIndex = (uint)rowGroup.Key };
            foreach (var (mc, _) in rowGroup.OrderBy(static x => x.Coords.Col))
            {
                var cellEl = new S.Cell { CellReference = mc.CellRef };
                if (mc.IsHeader)
                {
                    cellEl.StyleIndex = headerStyleIndex;
                }
                else if (mc.PreservedStyleIndex is uint preservedStyle && preservedStyle > 0U)
                {
                    cellEl.StyleIndex = preservedStyle;
                }

                string effectiveText = mc.EvaluatedDisplay ?? mc.RawValue ?? "";

                if (!string.IsNullOrWhiteSpace(mc.Formula))
                {
                    cellEl.CellFormula = new S.CellFormula(mc.Formula);
                    if (double.TryParse(effectiveText, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    {
                        cellEl.DataType = S.CellValues.Number;
                        cellEl.CellValue = new S.CellValue(effectiveText);
                    }
                    else if (string.Equals(effectiveText, "TRUE", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(effectiveText, "FALSE", StringComparison.OrdinalIgnoreCase))
                    {
                        cellEl.DataType = S.CellValues.Boolean;
                        cellEl.CellValue = new S.CellValue(string.Equals(effectiveText, "TRUE", StringComparison.OrdinalIgnoreCase) ? "1" : "0");
                    }
                    else
                    {
                        cellEl.DataType = S.CellValues.String;
                        cellEl.CellValue = new S.CellValue(effectiveText);
                    }
                }
                else if (double.TryParse(effectiveText, NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                         !string.Equals(mc.ExplicitDataType, "string", StringComparison.OrdinalIgnoreCase) &&
                         !IsLeadingZeroIdentifierString(effectiveText))
                {
                    cellEl.DataType = S.CellValues.Number;
                    cellEl.CellValue = new S.CellValue(num.ToString("G15", CultureInfo.InvariantCulture));
                }
                else if (string.Equals(mc.ExplicitDataType, "boolean", StringComparison.OrdinalIgnoreCase) &&
                         bool.TryParse(effectiveText, out bool bVal))
                {
                    cellEl.DataType = S.CellValues.Boolean;
                    cellEl.CellValue = new S.CellValue(bVal ? "1" : "0");
                }
                else
                {
                    cellEl.DataType = S.CellValues.InlineString;
                    cellEl.InlineString = new S.InlineString(new S.Text(effectiveText) { Space = SpaceProcessingModeValues.Preserve });
                }

                rowEl.AppendChild(cellEl);
            }

            sheetData.AppendChild(rowEl);
        }
    }

    private static Dictionary<string, XlsxMutableCell> ExtractMutableCellsFromWorksheet(WorksheetPart wsPart, List<string> sharedStrings)
    {
        var map = new Dictionary<string, XlsxMutableCell>(StringComparer.OrdinalIgnoreCase);
        var sheetData = wsPart.Worksheet?.GetFirstChild<S.SheetData>();
        if (sheetData is null)
            return map;

        int rowFallback = 0;
        foreach (var row in sheetData.Elements<S.Row>())
        {
            rowFallback = row.RowIndex?.HasValue == true ? (int)row.RowIndex.Value : rowFallback + 1;
            int colFallback = 0;
            foreach (var cell in row.Elements<S.Cell>())
            {
                colFallback++;
                string cellRef = !string.IsNullOrWhiteSpace(cell.CellReference?.Value)
                    ? NormalizeCellReference(cell.CellReference!.Value!)
                    : $"{XlsxFormulaEvaluator.ColumnIndexToLetters(colFallback)}{rowFallback}";

                string? formula = CleanFormula(cell.CellFormula?.Text);
                string? rawVal = ReadSpreadsheetCellValue(cell, sharedStrings);
                string? explicitType = cell.DataType?.Value == S.CellValues.InlineString || cell.DataType?.Value == S.CellValues.SharedString || cell.DataType?.Value == S.CellValues.String
                    ? "string"
                    : null;

                map[cellRef] = new XlsxMutableCell(cellRef, rawVal, formula, explicitType)
                {
                    EvaluatedDisplay = rawVal,
                    PreservedStyleIndex = cell.StyleIndex?.HasValue == true ? cell.StyleIndex.Value : null
                };
            }
        }

        return map;
    }

    private static List<string> ReadSharedStrings(WorkbookPart wbPart)
    {
        var list = new List<string>();
        var sst = wbPart.SharedStringTablePart?.SharedStringTable;
        if (sst is null)
            return list;

        foreach (var item in sst.Elements<S.SharedStringItem>())
            list.Add(item.InnerText ?? "");
        return list;
    }

    private static string? ReadSpreadsheetCellValue(S.Cell cell, List<string> sharedStrings)
    {
        if (cell.DataType?.Value == S.CellValues.InlineString)
            return cell.InlineString?.InnerText ?? "";

        string? val = cell.CellValue?.Text;
        if (val is null)
            return null;

        if (cell.DataType?.Value == S.CellValues.SharedString &&
            int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sstIdx) &&
            sstIdx >= 0 && sstIdx < sharedStrings.Count)
        {
            return sharedStrings[sstIdx];
        }

        if (cell.DataType?.Value == S.CellValues.Boolean)
            return val == "1" || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase) ? "TRUE" : "FALSE";

        return val;
    }

    private static void AttachChartsToWorksheet(
        WorksheetPart wsPart,
        string defaultSheetName,
        IReadOnlyList<XlsxChartSpec> chartSpecs,
        Dictionary<string, Dictionary<string, XlsxMutableCell>> workbookCells,
        IReadOnlyDictionary<string, string>? sheetNameRemap = null)
    {
        var drawingsPart = wsPart.DrawingsPart ?? wsPart.AddNewPart<DrawingsPart>();
        var wsDrawing = drawingsPart.WorksheetDrawing ?? new Xdr.WorksheetDrawing();

        uint drawingObjId = 2U;
        foreach (var chartSpec in chartSpecs)
        {
            var chartPart = drawingsPart.AddNewPart<ChartPart>();
            string catFormula = QualifyRangeFormula(defaultSheetName, chartSpec.CategoryFormula, workbookCells, sheetNameRemap);
            var categories = XlsxFormulaEvaluator.ResolveRangeStrings(catFormula, defaultSheetName, workbookCells);

            bool isLine = string.Equals(chartSpec.ChartKind, "line", StringComparison.OrdinalIgnoreCase);
            OpenXmlCompositeElement chartElement = isLine
                ? new C.LineChart(new C.Grouping { Val = C.GroupingValues.Standard })
                : new C.BarChart(
                    new C.BarDirection { Val = C.BarDirectionValues.Column },
                    new C.BarGrouping { Val = C.BarGroupingValues.Clustered });

            uint serIdx = 0U;
            foreach (var ser in chartSpec.Series)
            {
                string valFormula = QualifyRangeFormula(defaultSheetName, ser.ValuesFormula, workbookCells, sheetNameRemap);
                var nums = XlsxFormulaEvaluator.ResolveRangeDoubles(valFormula, defaultSheetName, workbookCells);

                var strCache = BuildStringCache(categories);
                var numCache = BuildNumberCache(nums);

                var catData = new C.CategoryAxisData(new C.StringReference(new C.Formula(catFormula), strCache));
                var valData = new C.Values(new C.NumberReference(new C.Formula(valFormula), numCache));
                var serTx = new C.SeriesText(new C.NumericValue(ser.Name));

                if (isLine)
                {
                    chartElement.AppendChild(new C.LineChartSeries(
                        new C.Index { Val = serIdx },
                        new C.Order { Val = serIdx },
                        serTx,
                        catData,
                        valData));
                }
                else
                {
                    chartElement.AppendChild(new C.BarChartSeries(
                        new C.Index { Val = serIdx },
                        new C.Order { Val = serIdx },
                        serTx,
                        catData,
                        valData));
                }

                serIdx++;
            }

            chartElement.AppendChild(new C.AxisId { Val = 48650112U });
            chartElement.AppendChild(new C.AxisId { Val = 48672768U });

            var plotArea = new C.PlotArea(
                new C.Layout(),
                chartElement,
                new C.CategoryAxis(
                    new C.AxisId { Val = 48650112U },
                    new C.Scaling(new C.Orientation { Val = C.OrientationValues.MinMax }),
                    new C.Delete { Val = false },
                    new C.AxisPosition { Val = C.AxisPositionValues.Bottom },
                    new C.CrossingAxis { Val = 48672768U }),
                new C.ValueAxis(
                    new C.AxisId { Val = 48672768U },
                    new C.Scaling(new C.Orientation { Val = C.OrientationValues.MinMax }),
                    new C.Delete { Val = false },
                    new C.AxisPosition { Val = C.AxisPositionValues.Left },
                    new C.CrossingAxis { Val = 48650112U }));

            var chartTitle = new C.Title(
                new C.ChartText(
                    new C.RichText(
                        new A.BodyProperties(),
                        new A.ListStyle(),
                        new A.Paragraph(new A.Run(new A.Text(chartSpec.Title))))),
                new C.Overlay { Val = false });

            chartPart.ChartSpace = new C.ChartSpace(
                new C.EditingLanguage { Val = "en-US" },
                new C.Chart(
                    chartTitle,
                    new C.AutoTitleDeleted { Val = false },
                    plotArea,
                    new C.Legend(new C.LegendPosition { Val = C.LegendPositionValues.Right })));
            chartPart.ChartSpace.Save();

            string chartRelId = drawingsPart.GetIdOfPart(chartPart);
            var anchor = new Xdr.TwoCellAnchor(
                new Xdr.FromMarker(
                    new Xdr.ColumnId(chartSpec.FromColumn.ToString(CultureInfo.InvariantCulture)),
                    new Xdr.ColumnOffset("0"),
                    new Xdr.RowId(chartSpec.FromRow.ToString(CultureInfo.InvariantCulture)),
                    new Xdr.RowOffset("0")),
                new Xdr.ToMarker(
                    new Xdr.ColumnId(chartSpec.ToColumn.ToString(CultureInfo.InvariantCulture)),
                    new Xdr.ColumnOffset("0"),
                    new Xdr.RowId(chartSpec.ToRow.ToString(CultureInfo.InvariantCulture)),
                    new Xdr.RowOffset("0")),
                new Xdr.GraphicFrame(
                    new Xdr.NonVisualGraphicFrameProperties(
                        new Xdr.NonVisualDrawingProperties { Id = drawingObjId++, Name = chartSpec.Title },
                        new Xdr.NonVisualGraphicFrameDrawingProperties()),
                    new Xdr.Transform(
                        new A.Offset { X = 0L, Y = 0L },
                        new A.Extents { Cx = 0L, Cy = 0L }),
                    new A.Graphic(
                        new A.GraphicData(new C.ChartReference { Id = chartRelId })
                        {
                            Uri = "http://schemas.openxmlformats.org/drawingml/2006/chart"
                        })),
                new Xdr.ClientData());

            wsDrawing.AppendChild(anchor);
        }

        drawingsPart.WorksheetDrawing = wsDrawing;
        drawingsPart.WorksheetDrawing.Save();

        string drawingRelId = wsPart.GetIdOfPart(drawingsPart);
        var hostWorksheet = wsPart.Worksheet ??= new S.Worksheet(new S.SheetData());
        if (!hostWorksheet.Elements<S.Drawing>().Any(d => d.Id?.Value == drawingRelId))
        {
            hostWorksheet.AppendChild(new S.Drawing { Id = drawingRelId });
        }
    }

    private static void RefreshChartCachesAndValidateReferences(
        ChartPart chartPart,
        string defaultSheetName,
        Dictionary<string, Dictionary<string, XlsxMutableCell>> workbookCells)
    {
        var chartSpace = chartPart.ChartSpace;
        if (chartSpace is null)
            return;

        foreach (var strRef in chartSpace.Descendants<C.StringReference>())
        {
            string? formula = strRef.Formula?.Text;
            if (string.IsNullOrWhiteSpace(formula)) continue;
            if (!XlsxFormulaEvaluator.IsValidRangeReference(formula, defaultSheetName, workbookCells))
            {
                throw new WorkspaceValidationException(
                    "broken_chart_reference",
                    $"Chart category reference '{formula}' no longer resolves to an existing worksheet range.");
            }

            var cats = XlsxFormulaEvaluator.ResolveRangeStrings(formula, defaultSheetName, workbookCells);
            strRef.RemoveAllChildren<C.StringCache>();
            strRef.AppendChild(BuildStringCache(cats));
        }

        foreach (var numRef in chartSpace.Descendants<C.NumberReference>())
        {
            string? formula = numRef.Formula?.Text;
            if (string.IsNullOrWhiteSpace(formula)) continue;
            if (!XlsxFormulaEvaluator.IsValidRangeReference(formula, defaultSheetName, workbookCells))
            {
                throw new WorkspaceValidationException(
                    "broken_chart_reference",
                    $"Chart series reference '{formula}' no longer resolves to an existing worksheet range.");
            }

            var vals = XlsxFormulaEvaluator.ResolveRangeDoubles(formula, defaultSheetName, workbookCells);
            numRef.RemoveAllChildren<C.NumberingCache>();
            numRef.AppendChild(BuildNumberCache(vals));
        }

        chartSpace.Save();
    }

    private static XlsxChartPreview InspectChartPart(
        ChartPart chartPart,
        int index,
        string sheetName,
        Dictionary<string, XlsxMutableCell> _,
        Dictionary<string, Dictionary<string, XlsxMutableCell>> workbookCells)
    {
        var cs = chartPart.ChartSpace;
        string title = cs?.GetFirstChild<C.Chart>()?.Title?.InnerText?.Trim() ?? $"Chart {index}";
        bool isLine = cs?.Descendants<C.LineChart>().Any() == true;
        string kind = isLine ? "line" : "bar";

        string catFormula = "";
        var categories = new List<string>();
        var seriesList = new List<XlsxChartSeriesPreview>();
        bool allIntact = true;

        var seriesElements = cs?.Descendants<OpenXmlCompositeElement>()
            .Where(static e => e is C.BarChartSeries or C.LineChartSeries)
            .ToList() ?? [];

        foreach (var ser in seriesElements)
        {
            string serName = ser.GetFirstChild<C.SeriesText>()?.InnerText?.Trim() ?? $"Series {seriesList.Count + 1}";
            var catRef = ser.GetFirstChild<C.CategoryAxisData>()?.GetFirstChild<C.StringReference>();
            if (catRef?.Formula?.Text is { Length: > 0 } cf)
            {
                if (catFormula.Length == 0) catFormula = cf;
                if (!XlsxFormulaEvaluator.IsValidRangeReference(cf, sheetName, workbookCells))
                    allIntact = false;
                if (categories.Count == 0)
                {
                    var cachedPts = catRef.StringCache?.Elements<C.StringPoint>()
                        .Select(static p => p.NumericValue?.Text ?? "")
                        .ToList();
                    categories = cachedPts is { Count: > 0 }
                        ? cachedPts
                        : XlsxFormulaEvaluator.ResolveRangeStrings(cf, sheetName, workbookCells);
                }
            }

            var numRef = ser.GetFirstChild<C.Values>()?.GetFirstChild<C.NumberReference>();
            string valFormula = numRef?.Formula?.Text ?? "";
            if (string.IsNullOrWhiteSpace(valFormula) || !XlsxFormulaEvaluator.IsValidRangeReference(valFormula, sheetName, workbookCells))
            {
                allIntact = false;
            }

            var vals = new List<double>();
            if (numRef?.NumberingCache is { } nc)
            {
                foreach (var pt in nc.Elements<C.NumericPoint>())
                {
                    if (double.TryParse(pt.NumericValue?.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        vals.Add(dv);
                }
            }
            else if (!string.IsNullOrWhiteSpace(valFormula))
            {
                vals = XlsxFormulaEvaluator.ResolveRangeDoubles(valFormula, sheetName, workbookCells);
            }

            seriesList.Add(new XlsxChartSeriesPreview(serName, valFormula, vals));
        }

        return new XlsxChartPreview(
            Index: index,
            AnchorRef: $"{sheetName}#chart{index}",
            ChartKind: kind,
            Title: title,
            CategoryFormula: catFormula,
            Categories: categories,
            Series: seriesList,
            AllReferencesIntact: allIntact && seriesList.Count > 0);
    }

    private static C.StringCache BuildStringCache(IReadOnlyList<string> values)
    {
        var cache = new C.StringCache(new C.PointCount { Val = (uint)values.Count });
        for (int i = 0; i < values.Count; i++)
        {
            cache.AppendChild(new C.StringPoint(new C.NumericValue(values[i])) { Index = (uint)i });
        }

        return cache;
    }

    private static C.NumberingCache BuildNumberCache(IReadOnlyList<double> values)
    {
        var cache = new C.NumberingCache(
            new C.FormatCode("General"),
            new C.PointCount { Val = (uint)values.Count });
        for (int i = 0; i < values.Count; i++)
        {
            cache.AppendChild(new C.NumericPoint(
                new C.NumericValue(values[i].ToString("G15", CultureInfo.InvariantCulture)))
            { Index = (uint)i });
        }

        return cache;
    }

    private static string QualifyRangeFormula(
        string defaultSheetName,
        string formula,
        Dictionary<string, Dictionary<string, XlsxMutableCell>>? workbookCells = null,
        IReadOnlyDictionary<string, string>? sheetNameRemap = null)
    {
        string trimmed = CleanFormula(formula) ?? "";
        int bang = trimmed.LastIndexOf('!');
        if (bang > 0)
        {
            string rawSheetPart = UnquoteExcelSheetName(trimmed[..bang]);
            string rangePart = trimmed[(bang + 1)..].Trim();
            string resolvedSheet = ResolveWorkbookSheetName(rawSheetPart, defaultSheetName, workbookCells, sheetNameRemap);
            return $"{FormatExcelSheetReferencePrefix(resolvedSheet)}!{rangePart}";
        }

        string resolvedDefault = ResolveWorkbookSheetName(defaultSheetName, defaultSheetName, workbookCells, sheetNameRemap);
        return $"{FormatExcelSheetReferencePrefix(resolvedDefault)}!{trimmed}";
    }

    // ==================== PPTX Engine (m6-pptx-create, m6-pptx-edit, m6-markdown-ast-layout) ====================

    private sealed record PptxRichParagraphModel(
        IReadOnlyList<MarkdownInlineRun> Runs,
        int Level = 0,
        bool IsBullet = false,
        string? BulletChar = null,
        bool IsSubheading = false,
        bool IsCodeBlock = false);

    private sealed record PptxRichTableModel(
        IReadOnlyList<MarkdownTableColumnAlignment> Alignments,
        IReadOnlyList<MarkdownTableRowModel> Rows);

    private sealed record PptxRichSlideModel(
        string CleanTitle,
        IReadOnlyList<MarkdownInlineRun> TitleRuns,
        IReadOnlyList<PptxRichParagraphModel> BodyParagraphs,
        IReadOnlyList<PptxRichTableModel> Tables,
        string? Notes = null,
        PptxPlacedAssetSpec? Asset = null,
        long TitleX = 685_800L,
        long TitleY = 457_200L,
        long TitleCx = 10_820_400L,
        long TitleCy = 914_400L,
        long BodyX = 685_800L,
        long BodyY = 1_600_000L,
        long BodyCx = 10_400_000L,
        long BodyCy = 4_500_000L);

    private sealed record PptxRichSlideEditModel(
        int SlideNumber,
        IReadOnlyList<MarkdownInlineRun>? NewTitleRuns = null,
        IReadOnlyList<PptxRichParagraphModel>? NewBodyParagraphs = null,
        IReadOnlyList<PptxRichTableModel>? NewTables = null,
        string? NewNotes = null,
        PptxPlacedAssetSpec? NewAsset = null);

    private sealed record PptxRichRevisionPlan(
        IReadOnlyList<PptxRichSlideEditModel> SlideEdits,
        IReadOnlyList<PptxRichSlideModel> AppendSlides);

    public static DocumentWorkerExecutionResult CreatePptx(
        string title,
        string fileName,
        string? content,
        JsonElement? spec)
    {
        var (cleanTitle, richSlides) = ParseRichPptxSlides(title, content, spec);
        using var ms = new MemoryStream();
        using (var presDoc = PresentationDocument.Create(ms, PresentationDocumentType.Presentation, autoSave: true))
        {
            var presPart = presDoc.AddPresentationPart();
            var masterPart = presPart.AddNewPart<SlideMasterPart>("rId1");
            var layoutPart = masterPart.AddNewPart<SlideLayoutPart>("rId1");

            layoutPart.SlideLayout = new P.SlideLayout(
                new P.CommonSlideData(new P.ShapeTree(
                    new P.NonVisualGroupShapeProperties(
                        new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                        new P.NonVisualGroupShapeDrawingProperties(),
                        new P.ApplicationNonVisualDrawingProperties()),
                    new P.GroupShapeProperties(new A.TransformGroup()))),
                new P.ColorMapOverride(new A.MasterColorMapping()))
            { Type = P.SlideLayoutValues.Blank };
            layoutPart.AddPart(masterPart);
            layoutPart.SlideLayout.Save();

            masterPart.SlideMaster = new P.SlideMaster(
                new P.CommonSlideData(new P.ShapeTree(
                    new P.NonVisualGroupShapeProperties(
                        new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                        new P.NonVisualGroupShapeDrawingProperties(),
                        new P.ApplicationNonVisualDrawingProperties()),
                    new P.GroupShapeProperties(new A.TransformGroup()))),
                new P.ColorMap
                {
                    Background1 = A.ColorSchemeIndexValues.Light1,
                    Text1 = A.ColorSchemeIndexValues.Dark1,
                    Background2 = A.ColorSchemeIndexValues.Light2,
                    Text2 = A.ColorSchemeIndexValues.Dark2,
                    Accent1 = A.ColorSchemeIndexValues.Accent1,
                    Accent2 = A.ColorSchemeIndexValues.Accent2,
                    Accent3 = A.ColorSchemeIndexValues.Accent3,
                    Accent4 = A.ColorSchemeIndexValues.Accent4,
                    Accent5 = A.ColorSchemeIndexValues.Accent5,
                    Accent6 = A.ColorSchemeIndexValues.Accent6,
                    Hyperlink = A.ColorSchemeIndexValues.Hyperlink,
                    FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink
                },
                new P.SlideLayoutIdList(new P.SlideLayoutId { Id = 2147483649U, RelationshipId = "rId1" }));
            masterPart.SlideMaster.Save();

            var slideIdList = new P.SlideIdList();
            uint nextSlideId = 256U;
            for (int i = 0; i < richSlides.Count; i++)
            {
                var sModel = richSlides[i];
                string relId = $"rIdSlide{i + 1}";
                var slidePart = presPart.AddNewPart<SlidePart>(relId);
                slidePart.AddPart(layoutPart);
                PopulateRichSlidePart(slidePart, sModel);

                slideIdList.AppendChild(new P.SlideId
                {
                    Id = nextSlideId++,
                    RelationshipId = relId
                });
            }

            presPart.Presentation = new P.Presentation(
                new P.SlideMasterIdList(new P.SlideMasterId { Id = 2147483648U, RelationshipId = "rId1" }),
                slideIdList,
                new P.SlideSize { Cx = (int)DefaultSlideWidthEmu, Cy = (int)DefaultSlideHeightEmu, Type = P.SlideSizeValues.Screen16x9 },
                new P.NotesSize { Cx = 6_858_000, Cy = 9_144_000 },
                new P.DefaultTextStyle());
            presPart.Presentation.Save();
        }

        byte[] pptxBytes = CanonicalizeOpenXmlZip(ms.ToArray(), ArtifactFormat.Pptx);
        var ingested = IngestPptx(fileName, ArtifactFormatters.PptxMediaType, pptxBytes);
        return new DocumentWorkerExecutionResult(
            ArtifactBytes: pptxBytes,
            Sha256: ingested.Sha256,
            Format: ArtifactFormat.Pptx,
            MediaType: ArtifactFormatters.PptxMediaType,
            Summary: $"Created PPTX '{cleanTitle}' ({ingested.Preview!.Pptx!.Slides.Count} slide(s)).",
            Preview: ingested.Preview);
    }

    public static DocumentWorkerExecutionResult RevisePptx(
        string title,
        string fileName,
        ReadOnlySpan<byte> baseBytes,
        string? content,
        JsonElement? operations)
    {
        var revPlan = ParseRichPptxRevisionPlan(title, content, operations);

        // Snapshot raw slide XML bytes for untouched slides so we guarantee zero XML drift on untouched slides
        var originalSlideEntryBytes = SnapshotZipEntries(baseBytes, "ppt/slides/slide");
        var editedSlideUris = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var ms = new MemoryStream();
        ms.Write(baseBytes);
        ms.Position = 0;

        int editedCount = 0;
        int appendedCount = 0;

        using (var presDoc = PresentationDocument.Open(ms, isEditable: true))
        {
            var presPart = presDoc.PresentationPart
                ?? throw new WorkspaceValidationException("invalid_pptx", "PresentationPart is missing.");
            var presentation = presPart.Presentation
                ?? throw new WorkspaceValidationException("invalid_pptx", "Presentation root is missing.");
            var slideIdList = presentation.SlideIdList
                ?? throw new WorkspaceValidationException("invalid_pptx", "SlideIdList is missing.");
            var orderedSlideIds = slideIdList.Elements<P.SlideId>().ToList();

            if (revPlan.SlideEdits.Count > 0)
            {
                foreach (var edit in revPlan.SlideEdits)
                {
                    int slideIdx = edit.SlideNumber - 1;
                    if (slideIdx < 0 || slideIdx >= orderedSlideIds.Count)
                    {
                        throw new WorkspaceValidationException(
                            "slide_not_found",
                            $"Slide {edit.SlideNumber} is out of range (1..{orderedSlideIds.Count}) in '{fileName}'.");
                    }

                    string relId = orderedSlideIds[slideIdx].RelationshipId?.Value
                        ?? throw new WorkspaceValidationException("invalid_pptx", $"Slide {edit.SlideNumber} has no relationship ID.");
                    var targetSlidePart = (SlidePart)presPart.GetPartById(relId);
                    editedSlideUris.Add(targetSlidePart.Uri.OriginalString.TrimStart('/'));

                    ApplyTargetedRichSlideEdit(targetSlidePart, edit);
                    targetSlidePart.Slide?.Save();
                    editedCount++;
                }
            }

            if (revPlan.AppendSlides.Count > 0)
            {
                var layoutPart = presPart.SlideMasterParts.FirstOrDefault()?.SlideLayoutParts.FirstOrDefault();
                uint nextSlideId = orderedSlideIds.Select(static s => s.Id?.Value ?? 255U).DefaultIfEmpty(255U).Max() + 1U;
                int nextIdx = orderedSlideIds.Count + 1;
                foreach (var appendModel in revPlan.AppendSlides)
                {
                    string relId = $"rIdSlideAdded{nextIdx++}_{Guid.NewGuid().ToString("N")[..6]}";
                    var newSlidePart = presPart.AddNewPart<SlidePart>(relId);
                    if (layoutPart is not null)
                        newSlidePart.AddPart(layoutPart);
                    PopulateRichSlidePart(newSlidePart, appendModel);
                    editedSlideUris.Add(newSlidePart.Uri.OriginalString.TrimStart('/'));
                    slideIdList.AppendChild(new P.SlideId { Id = nextSlideId++, RelationshipId = relId });
                    appendedCount++;
                }

                presentation.Save();
            }
        }

        if (editedSlideUris.Remove("ppt/slides/slide.xml"))
            editedSlideUris.Add("ppt/slides/slide1.xml");

        byte[] normalizedPptx = CanonicalizeOpenXmlZip(ms.ToArray(), ArtifactFormat.Pptx);
        byte[] revisedBytes = RestoreUntouchedZipEntries(normalizedPptx, originalSlideEntryBytes, editedSlideUris);
        var ingested = IngestPptx(fileName, ArtifactFormatters.PptxMediaType, revisedBytes);

        return new DocumentWorkerExecutionResult(
            ArtifactBytes: revisedBytes,
            Sha256: ingested.Sha256,
            Format: ArtifactFormat.Pptx,
            MediaType: ArtifactFormatters.PptxMediaType,
            Summary: $"Revised PPTX '{title}' ({editedCount} targeted slide edit(s), {appendedCount} appended slide(s); untouched slides preserved byte-identically).",
            Preview: ingested.Preview!);
    }

    private static IngestedDocumentResult IngestPptx(string fileName, string mediaType, ReadOnlySpan<byte> bytes)
    {
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string safeFile = string.IsNullOrWhiteSpace(fileName) ? "presentation.pptx" : Path.GetFileName(fileName.Trim());

        using var ms = new MemoryStream(bytes.ToArray(), writable: false);
        using var presDoc = PresentationDocument.Open(ms, isEditable: false);
        var presPart = presDoc.PresentationPart
            ?? throw new WorkspaceValidationException("invalid_pptx", $"'{safeFile}' is missing ppt/presentation.xml.");

        var presentation = presPart.Presentation
            ?? throw new WorkspaceValidationException("invalid_pptx", $"'{safeFile}' has an empty PresentationPart.");

        long slideW = presentation.SlideSize?.Cx?.Value ?? DefaultSlideWidthEmu;
        long slideH = presentation.SlideSize?.Cy?.Value ?? DefaultSlideHeightEmu;

        var slides = new List<PptxSlidePreview>();
        var citations = new List<SourceCitation>();
        var structuredSb = new StringBuilder();
        var plainSb = new StringBuilder();

        var orderedSlideIds = presentation.SlideIdList?.Elements<P.SlideId>().ToList() ?? [];
        structuredSb.AppendLine($"### PowerPoint Presentation (PPTX): {safeFile} ({orderedSlideIds.Count} slide(s), {slideW}x{slideH} EMUs)");

        for (int i = 0; i < orderedSlideIds.Count; i++)
        {
            string? relId = orderedSlideIds[i].RelationshipId?.Value;
            if (string.IsNullOrEmpty(relId)) continue;
            var slidePart = (SlidePart)presPart.GetPartById(relId);
            int slideNum = i + 1;
            string slideAnchor = $"slide{slideNum}";

            var shapes = new List<PptxShapePreview>();
            string slideTitle = "";
            var bodyLines = new List<string>();

            var spTree = slidePart.Slide?.CommonSlideData?.ShapeTree;
            if (spTree is not null)
            {
                foreach (var child in spTree.ChildElements)
                {
                    if (child is P.Shape sp)
                    {
                        uint id = sp.NonVisualShapeProperties?.NonVisualDrawingProperties?.Id?.Value ?? 0U;
                        string name = sp.NonVisualShapeProperties?.NonVisualDrawingProperties?.Name?.Value ?? "Shape";
                        var xfrm = sp.ShapeProperties?.Transform2D;
                        long ox = xfrm?.Offset?.X?.Value ?? 0L;
                        long oy = xfrm?.Offset?.Y?.Value ?? 0L;
                        long cx = xfrm?.Extents?.Cx?.Value ?? 0L;
                        long cy = xfrm?.Extents?.Cy?.Value ?? 0L;

                        var paraTexts = sp.TextBody?.Elements<A.Paragraph>()
                            .Select(static p => p.InnerText.Trim())
                            .Where(static s => s.Length > 0)
                            .ToList() ?? [];
                        string shapeText = string.Join("\n", paraTexts);

                        bool isTitle = name.Contains("Title", StringComparison.OrdinalIgnoreCase) ||
                                       sp.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value == P.PlaceholderValues.Title;
                        string role = isTitle ? "title" : "body";
                        if (isTitle && string.IsNullOrEmpty(slideTitle) && !string.IsNullOrEmpty(shapeText))
                        {
                            slideTitle = paraTexts[0];
                        }
                        else if (!string.IsNullOrEmpty(shapeText))
                        {
                            if (bodyLines.Count > 0 && bodyLines[^1].StartsWith('|'))
                                bodyLines.Add("");
                            bodyLines.Add(shapeText);
                        }

                        shapes.Add(new PptxShapePreview((int)id, name, role, false, ox, oy, cx, cy, shapeText));
                        if (!string.IsNullOrEmpty(shapeText))
                        {
                            string shapeAnchor = $"{slideAnchor}:shape{id}";
                            citations.Add(new SourceCitation(safeFile, shapeAnchor, $"[{ox},{oy},{cx},{cy}] {Truncate(shapeText.Replace('\n', ' '), 160)}", "pptx"));
                            structuredSb.AppendLine($"[Source: {safeFile}#{shapeAnchor}] ({role} @{ox},{oy} {cx}x{cy}) {shapeText.Replace('\n', ' ')}");
                        }
                    }
                    else if (child is P.GraphicFrame gf)
                    {
                        uint id = gf.NonVisualGraphicFrameProperties?.NonVisualDrawingProperties?.Id?.Value ?? 0U;
                        string name = gf.NonVisualGraphicFrameProperties?.NonVisualDrawingProperties?.Name?.Value ?? "Table";
                        long ox = gf.Transform?.Offset?.X?.Value ?? 0L;
                        long oy = gf.Transform?.Offset?.Y?.Value ?? 0L;
                        long cx = gf.Transform?.Extents?.Cx?.Value ?? 0L;
                        long cy = gf.Transform?.Extents?.Cy?.Value ?? 0L;

                        var aTable = gf.Graphic?.GraphicData?.GetFirstChild<A.Table>();
                        if (aTable is not null)
                        {
                            var parsedRows = new List<List<string>>();
                            int rIdx = 0;
                            foreach (var aRow in aTable.Elements<A.TableRow>())
                            {
                                rIdx++;
                                var cellTexts = new List<string>();
                                foreach (var aCell in aRow.Elements<A.TableCell>())
                                {
                                    string ct = string.Join(" ", aCell.TextBody?.Elements<A.Paragraph>()
                                        .Select(static p => p.InnerText.Trim())
                                        .Where(static s => s.Length > 0) ?? []);
                                    cellTexts.Add(ct);
                                }

                                if (cellTexts.Count > 0)
                                    parsedRows.Add(cellTexts);
                            }

                            if (parsedRows.Count > 0 && parsedRows.Any(static r => r.Any(static c => c.Length > 0)))
                            {
                                int colCount = parsedRows.Max(static r => r.Count);
                                var pipeLines = new List<string>(parsedRows.Count + 1);
                                for (int r = 0; r < parsedRows.Count; r++)
                                {
                                    var rowCells = parsedRows[r];
                                    var formatted = new string[colCount];
                                    for (int c = 0; c < colCount; c++)
                                    {
                                        string rawCell = c < rowCells.Count ? rowCells[c] : "";
                                        formatted[c] = rawCell
                                            .Replace("|", "\\|", StringComparison.Ordinal)
                                            .Replace("\r", " ", StringComparison.Ordinal)
                                            .Replace("\n", " ", StringComparison.Ordinal)
                                            .Trim();
                                    }

                                    pipeLines.Add($"| {string.Join(" | ", formatted)} |");
                                    if (r == 0)
                                    {
                                        pipeLines.Add($"| {string.Join(" | ", Enumerable.Repeat("---", colCount))} |");
                                    }
                                }

                                string tableText = string.Join("\n", pipeLines);
                                if (bodyLines.Count > 0 && bodyLines[^1].Length > 0)
                                    bodyLines.Add("");
                                bodyLines.Add(tableText);
                                shapes.Add(new PptxShapePreview((int)id, name, "table", false, ox, oy, cx, cy, tableText));
                                string tableAnchor = $"{slideAnchor}:shape{id}";
                                citations.Add(new SourceCitation(safeFile, tableAnchor, $"[{ox},{oy},{cx},{cy}] Table ({rIdx} rows): {Truncate(tableText.Replace('\n', ' '), 160)}", "pptx"));
                                structuredSb.AppendLine($"[Source: {safeFile}#{tableAnchor}] (table @{ox},{oy} {cx}x{cy}) {tableText.Replace('\n', ' ')}");
                            }
                        }
                    }
                    else if (child is P.Picture pic)
                    {
                        uint id = pic.NonVisualPictureProperties?.NonVisualDrawingProperties?.Id?.Value ?? 0U;
                        string name = pic.NonVisualPictureProperties?.NonVisualDrawingProperties?.Name?.Value ?? "Picture";
                        string descr = pic.NonVisualPictureProperties?.NonVisualDrawingProperties?.Description?.Value ?? "";
                        var xfrm = pic.ShapeProperties?.Transform2D;
                        long ox = xfrm?.Offset?.X?.Value ?? 0L;
                        long oy = xfrm?.Offset?.Y?.Value ?? 0L;
                        long cx = xfrm?.Extents?.Cx?.Value ?? 0L;
                        long cy = xfrm?.Extents?.Cy?.Value ?? 0L;

                        string? embedId = pic.BlipFill?.Blip?.Embed?.Value;
                        string? mediaUri = null;
                        string? mediaBase64 = null;
                        string? mediaContentType = null;
                        if (!string.IsNullOrEmpty(embedId) && slidePart.TryGetPartById(embedId, out var part) && part is ImagePart imgPart)
                        {
                            mediaUri = imgPart.Uri.OriginalString;
                            mediaContentType = imgPart.ContentType;
                            using var imgStream = imgPart.GetStream(FileMode.Open, FileAccess.Read);
                            using var imgBuf = new MemoryStream();
                            imgStream.CopyTo(imgBuf);
                            mediaBase64 = Convert.ToBase64String(imgBuf.ToArray());
                        }

                        shapes.Add(new PptxShapePreview(
                            (int)id, name, "picture", true, ox, oy, cx, cy, descr, mediaUri, mediaBase64, mediaContentType));
                        string picAnchor = $"{slideAnchor}:shape{id}";
                        string picSummary = $"Placed asset '{name}' ({mediaUri ?? "embedded"}) @{ox},{oy} {cx}x{cy}";
                        citations.Add(new SourceCitation(safeFile, picAnchor, picSummary, "pptx"));
                        structuredSb.AppendLine($"[Source: {safeFile}#{picAnchor}] {picSummary}");
                    }
                }
            }

            string notesText = "";
            if (slidePart.NotesSlidePart?.NotesSlide?.CommonSlideData?.ShapeTree is { } notesTree)
            {
                var notesParas = notesTree.Elements<P.Shape>()
                    .SelectMany(static s => s.TextBody?.Elements<A.Paragraph>() ?? [])
                    .Select(static p => p.InnerText.Trim())
                    .Where(static t => t.Length > 0 && !int.TryParse(t, out _))
                    .ToList();
                notesText = string.Join("\n", notesParas);
                if (!string.IsNullOrEmpty(notesText))
                {
                    string notesAnchor = $"{slideAnchor}:notes";
                    citations.Add(new SourceCitation(safeFile, notesAnchor, Truncate(notesText, 160), "pptx"));
                    structuredSb.AppendLine($"[Source: {safeFile}#{notesAnchor}] Notes: {notesText}");
                }
            }

            if (string.IsNullOrEmpty(slideTitle))
                slideTitle = $"Slide {slideNum}";

            string joinedBody = string.Join("\n", bodyLines);
            slides.Add(new PptxSlidePreview(
                SlideNumber: slideNum,
                AnchorRef: slideAnchor,
                Title: slideTitle,
                BodyText: joinedBody,
                NotesText: notesText,
                SlideWidthEmu: slideW,
                SlideHeightEmu: slideH,
                Shapes: shapes));

            plainSb.AppendLine($"Slide {slideNum}: {slideTitle}");
            if (!string.IsNullOrEmpty(joinedBody))
                plainSb.AppendLine(joinedBody);
            if (!string.IsNullOrEmpty(notesText))
                plainSb.AppendLine($"Notes: {notesText}");
        }

        string deckTitle = slides.Count > 0 && !string.IsNullOrWhiteSpace(slides[0].Title)
            ? slides[0].Title
            : Path.GetFileNameWithoutExtension(safeFile);

        var pptxPreview = new PptxPreviewModel(slideW, slideH, slides);
        var preview = new ArtifactPreviewModel(
            Format: ArtifactFormat.Pptx,
            Title: deckTitle,
            FileName: safeFile,
            MediaType: mediaType,
            ByteLength: bytes.Length,
            Sha256: sha256,
            PlainText: plainSb.ToString().Trim(),
            SourceText: plainSb.ToString().Trim(),
            Pptx: pptxPreview);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["slideCount"] = slides.Count.ToString(CultureInfo.InvariantCulture)
        };

        return new IngestedDocumentResult(
            FileName: safeFile,
            Format: ArtifactFormat.Pptx,
            MediaType: mediaType,
            ByteLength: bytes.Length,
            Sha256: sha256,
            StructuredText: structuredSb.ToString().Trim(),
            PlainText: preview.PlainText,
            Citations: citations,
            Preview: preview,
            Metadata: metadata);
    }

    private static void PopulateRichSlidePart(SlidePart slidePart, PptxRichSlideModel model)
    {
        var spTree = new P.ShapeTree(
            new P.NonVisualGroupShapeProperties(
                new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                new P.NonVisualGroupShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.GroupShapeProperties(new A.TransformGroup()));

        uint nextId = 2U;
        long availableCx = model.Asset is not null && model.BodyCx > 6_000_000L ? 5_300_000L : model.BodyCx;

        // Title Shape (id = 2)
        var titlePara = new PptxRichParagraphModel(
            model.TitleRuns.Count > 0 ? model.TitleRuns : [new MarkdownInlineRun(model.CleanTitle)]);
        spTree.AppendChild(BuildRichSlideTextShape(
            id: nextId++,
            name: "Title 1",
            isTitle: true,
            x: model.TitleX,
            y: model.TitleY,
            cx: model.TitleCx,
            cy: model.TitleCy,
            paragraphs: [titlePara]));

        bool hasBodyParagraphs = model.BodyParagraphs.Count > 0;
        bool hasTables = model.Tables.Count > 0;

        if (hasBodyParagraphs || !hasTables)
        {
            long bodyCy = hasTables
                ? Math.Clamp(model.BodyParagraphs.Count * 420_000L + 240_000L, 900_000L, 2_100_000L)
                : model.BodyCy;
            var effectiveParas = hasBodyParagraphs
                ? model.BodyParagraphs
                : [new PptxRichParagraphModel([new MarkdownInlineRun("")])];

            spTree.AppendChild(BuildRichSlideTextShape(
                id: nextId++,
                name: "Content 2",
                isTitle: false,
                x: model.BodyX,
                y: model.BodyY,
                cx: availableCx,
                cy: bodyCy,
                paragraphs: effectiveParas));

            if (hasTables)
            {
                long tableStartY = model.BodyY + bodyCy + 180_000L;
                AppendSlideTablesToShapeTree(spTree, ref nextId, model.Tables, model.BodyX, tableStartY, availableCx);
            }
        }
        else
        {
            // Table-only slide: position table cleanly beneath the title
            AppendSlideTablesToShapeTree(spTree, ref nextId, model.Tables, model.BodyX, model.BodyY, availableCx);
        }

        if (model.Asset is { } asset)
        {
            AddPictureShapeToSlide(slidePart, spTree, nextId++, asset, model.CleanTitle);
        }

        slidePart.Slide = new P.Slide(
            new P.CommonSlideData(spTree),
            new P.ColorMapOverride(new A.MasterColorMapping()));
        slidePart.Slide.Save();

        if (!string.IsNullOrWhiteSpace(model.Notes))
        {
            SetSlideNotes(slidePart, model.Notes);
        }
    }

    private static void AppendSlideTablesToShapeTree(
        P.ShapeTree spTree,
        ref uint nextId,
        IReadOnlyList<PptxRichTableModel> tables,
        long x,
        long startY,
        long cx)
    {
        long maxSlideBottom = DefaultSlideHeightEmu - 420_000L;
        long cursorY = startY;
        int tableCount = tables.Count;

        for (int t = 0; t < tableCount; t++)
        {
            var tblModel = tables[t];
            int rowCount = Math.Max(1, tblModel.Rows.Count);
            long remainingH = Math.Max(900_000L, maxSlideBottom - cursorY);
            long targetCy = Math.Min(remainingH / Math.Max(1, tableCount - t), Math.Max(960_000L, rowCount * 410_000L));

            spTree.AppendChild(BuildSlideGraphicFrameTable(
                shapeId: nextId++,
                name: $"Table {t + 1}",
                tableModel: tblModel,
                x: x,
                y: cursorY,
                cx: cx,
                cy: targetCy));

            cursorY += targetCy + 160_000L;
        }
    }

    private static void ApplyTargetedRichSlideEdit(SlidePart slidePart, PptxRichSlideEditModel edit)
    {
        var spTree = slidePart.Slide?.CommonSlideData?.ShapeTree
            ?? throw new WorkspaceValidationException("invalid_pptx", $"Slide {edit.SlideNumber} has no ShapeTree.");

        var textShapes = spTree.Elements<P.Shape>().ToList();
        P.Shape? titleShape = textShapes.FirstOrDefault(static s =>
            (s.NonVisualShapeProperties?.NonVisualDrawingProperties?.Name?.Value ?? "").Contains("Title", StringComparison.OrdinalIgnoreCase) ||
            s.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value == P.PlaceholderValues.Title)
            ?? textShapes.FirstOrDefault();

        P.Shape? bodyShape = textShapes.FirstOrDefault(s => !ReferenceEquals(s, titleShape));
        bool hasPicture = spTree.Elements<P.Picture>().Any() || edit.NewAsset is not null;
        long availableCx = hasPicture ? 5_300_000L : 10_400_000L;

        if (edit.NewTitleRuns is not null)
        {
            var titlePara = new PptxRichParagraphModel(edit.NewTitleRuns);
            if (titleShape is not null)
            {
                ReplaceRichShapeParagraphs(titleShape, [titlePara], isTitle: true);
            }
            else
            {
                spTree.AppendChild(BuildRichSlideTextShape(2U, "Title 1", true, 685_800L, 457_200L, 10_820_400L, 914_400L, [titlePara]));
            }
        }

        bool hasNewTables = edit.NewTables is { Count: > 0 };
        if (edit.NewBodyParagraphs is not null || hasNewTables)
        {
            // Remove existing slide table graphic frames if replacing body/table content
            foreach (var oldGf in spTree.Elements<P.GraphicFrame>()
                .Where(static gf => gf.Graphic?.GraphicData?.GetFirstChild<A.Table>() is not null)
                .ToList())
            {
                oldGf.Remove();
            }

            long bodyY = 1_600_000L;
            long bodyX = 685_800L;
            if (bodyShape?.ShapeProperties?.Transform2D?.Offset is { } existingOff)
            {
                bodyX = existingOff.X?.Value ?? bodyX;
                bodyY = existingOff.Y?.Value ?? bodyY;
            }

            if (edit.NewBodyParagraphs is { Count: > 0 } newParas)
            {
                long bodyCy = hasNewTables
                    ? Math.Clamp(newParas.Count * 420_000L + 240_000L, 900_000L, 2_100_000L)
                    : 4_500_000L;

                if (bodyShape is not null)
                {
                    ReplaceRichShapeParagraphs(bodyShape, newParas, isTitle: false);
                    if (hasNewTables && bodyShape.ShapeProperties?.Transform2D?.Extents is { } ext)
                    {
                        ext.Cy = bodyCy;
                    }
                }
                else
                {
                    spTree.AppendChild(BuildRichSlideTextShape(3U, "Content 2", false, bodyX, bodyY, availableCx, bodyCy, newParas));
                }

                if (hasNewTables)
                {
                    uint nextId = spTree.Descendants<P.NonVisualDrawingProperties>().Select(static p => p.Id?.Value ?? 1U).DefaultIfEmpty(3U).Max() + 1U;
                    AppendSlideTablesToShapeTree(spTree, ref nextId, edit.NewTables!, bodyX, bodyY + bodyCy + 180_000L, availableCx);
                }
            }
            else if (hasNewTables)
            {
                if (bodyShape is not null && edit.NewBodyParagraphs is not null)
                    bodyShape.Remove();

                uint nextId = spTree.Descendants<P.NonVisualDrawingProperties>().Select(static p => p.Id?.Value ?? 1U).DefaultIfEmpty(3U).Max() + 1U;
                AppendSlideTablesToShapeTree(spTree, ref nextId, edit.NewTables!, bodyX, bodyY, availableCx);
            }
            else if (edit.NewBodyParagraphs is not null)
            {
                var fallbackEmpty = new[] { new PptxRichParagraphModel([new MarkdownInlineRun("")]) };
                if (bodyShape is not null)
                    ReplaceRichShapeParagraphs(bodyShape, fallbackEmpty, isTitle: false);
                else
                    spTree.AppendChild(BuildRichSlideTextShape(3U, "Content 2", false, bodyX, bodyY, availableCx, 4_500_000L, fallbackEmpty));
            }
        }

        if (edit.NewAsset is { } newAsset)
        {
            uint maxId = spTree.Descendants<P.NonVisualDrawingProperties>().Select(static p => p.Id?.Value ?? 1U).DefaultIfEmpty(3U).Max();
            string fallbackLabel = edit.NewTitleRuns is not null
                ? MarkdownDocumentLayout.GetPlainText(edit.NewTitleRuns)
                : $"Slide {edit.SlideNumber}";
            AddPictureShapeToSlide(slidePart, spTree, maxId + 1U, newAsset, fallbackLabel);
        }

        if (edit.NewNotes is not null)
        {
            SetSlideNotes(slidePart, edit.NewNotes);
        }
    }

    private static P.Shape BuildRichSlideTextShape(
        uint id,
        string name,
        bool isTitle,
        long x,
        long y,
        long cx,
        long cy,
        IReadOnlyList<PptxRichParagraphModel> paragraphs)
    {
        var nvSpPr = new P.NonVisualShapeProperties(
            new P.NonVisualDrawingProperties { Id = id, Name = name },
            new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
            new P.ApplicationNonVisualDrawingProperties(
                isTitle
                    ? new P.PlaceholderShape { Type = P.PlaceholderValues.Title }
                    : new P.PlaceholderShape { Index = 1U }));

        var spPr = new P.ShapeProperties(
            new A.Transform2D(
                new A.Offset { X = x, Y = y },
                new A.Extents { Cx = cx, Cy = cy }),
            new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle });

        var txBody = new P.TextBody(new A.BodyProperties(), new A.ListStyle());
        PopulateDrawingTextBody(txBody, paragraphs, isTitle);
        return new P.Shape(nvSpPr, spPr, txBody);
    }

    private static void ReplaceRichShapeParagraphs(
        P.Shape shape,
        IReadOnlyList<PptxRichParagraphModel> paragraphs,
        bool isTitle)
    {
        var txBody = shape.TextBody ?? shape.AppendChild(new P.TextBody(new A.BodyProperties(), new A.ListStyle()));
        txBody.RemoveAllChildren<A.Paragraph>();
        PopulateDrawingTextBody(txBody, paragraphs, isTitle);
    }

    private static void PopulateDrawingTextBody(
        OpenXmlCompositeElement txBody,
        IReadOnlyList<PptxRichParagraphModel> paragraphs,
        bool isTitle)
    {
        var items = paragraphs.Count > 0
            ? paragraphs
            : [new PptxRichParagraphModel([new MarkdownInlineRun("")])];

        foreach (var paraModel in items)
        {
            var aPara = new A.Paragraph();
            if (!isTitle)
            {
                int lvl = Math.Clamp(paraModel.Level, 0, 8);
                var pPr = new A.ParagraphProperties { Level = lvl };
                if (paraModel.IsBullet)
                {
                    pPr.LeftMargin = 228_600 * (lvl + 1);
                    pPr.Indent = -228_600;
                    pPr.AppendChild(new A.CharacterBullet { Char = string.IsNullOrEmpty(paraModel.BulletChar) ? "•" : paraModel.BulletChar });
                }
                else
                {
                    if (lvl > 0)
                        pPr.LeftMargin = 228_600 * lvl;
                    pPr.AppendChild(new A.NoBullet());
                }

                aPara.AppendChild(pPr);
            }

            int baseFontSize = isTitle
                ? 3200
                : paraModel.IsSubheading
                    ? 2200
                    : paraModel.IsCodeBlock
                        ? 1500
                        : 1900;
            string defaultColor = isTitle
                ? "2C1D24"
                : paraModel.IsSubheading
                    ? "83475A"
                    : "1F2328";
            bool forceBold = isTitle || paraModel.IsSubheading;

            bool addedAnyRun = false;
            foreach (var r in paraModel.Runs)
            {
                if (r.Text is null)
                    continue;
                aPara.AppendChild(BuildDrawingRun(
                    r,
                    forceBold: forceBold,
                    forceCode: paraModel.IsCodeBlock,
                    defaultFontSizeHundredths: baseFontSize,
                    defaultColorHex: defaultColor));
                addedAnyRun = true;
            }

            if (!addedAnyRun)
            {
                aPara.AppendChild(BuildDrawingRun(
                    new MarkdownInlineRun(""),
                    forceBold: forceBold,
                    forceCode: false,
                    defaultFontSizeHundredths: baseFontSize,
                    defaultColorHex: defaultColor));
            }

            txBody.AppendChild(aPara);
        }
    }

    private static A.Run BuildDrawingRun(
        MarkdownInlineRun run,
        bool forceBold,
        bool forceCode,
        int defaultFontSizeHundredths,
        string defaultColorHex)
    {
        bool isCode = forceCode || run.Code;
        bool hasLink = !string.IsNullOrWhiteSpace(run.LinkUrl);
        int fontSize = isCode && !forceBold && defaultFontSizeHundredths >= 1800
            ? Math.Max(1400, defaultFontSizeHundredths - 200)
            : defaultFontSizeHundredths;

        string colorHex = hasLink
            ? "1D4ED8"
            : isCode
                ? "1E293B"
                : defaultColorHex;

        var rPr = new A.RunProperties
        {
            Language = "en-US",
            FontSize = fontSize,
            Bold = forceBold || run.Bold
        };

        if (run.Italic)
            rPr.Italic = true;
        if (run.Strikethrough)
            rPr.Strike = A.TextStrikeValues.SingleStrike;
        if (hasLink)
            rPr.Underline = A.TextUnderlineValues.Single;

        // ECMA-376 CT_TextCharacterProperties child sequence: fill -> highlight -> latin/cs
        rPr.AppendChild(new A.SolidFill(new A.RgbColorModelHex { Val = colorHex }));
        if (isCode)
        {
            rPr.AppendChild(new A.Highlight(new A.RgbColorModelHex { Val = "EEF1F6" }));
            rPr.AppendChild(new A.LatinFont { Typeface = "Consolas" });
            rPr.AppendChild(new A.ComplexScriptFont { Typeface = "Consolas" });
        }

        return new A.Run(rPr, new A.Text(run.Text ?? ""));
    }

    private static P.GraphicFrame BuildSlideGraphicFrameTable(
        uint shapeId,
        string name,
        PptxRichTableModel tableModel,
        long x,
        long y,
        long cx,
        long cy)
    {
        int colCount = Math.Max(1, tableModel.Alignments.Count);
        foreach (var row in tableModel.Rows)
        {
            if (row.Cells.Count > colCount)
                colCount = row.Cells.Count;
        }

        int[] relWidths = ComputeProportionalTableColumnWidths(tableModel.Rows, colCount, totalWidthUnits: 10_000);
        long[] colWidthsEmu = new long[colCount];
        long allocatedEmu = 0L;
        for (int c = 0; c < colCount; c++)
        {
            colWidthsEmu[c] = (long)Math.Round(cx * (relWidths[c] / 10_000.0));
            allocatedEmu += colWidthsEmu[c];
        }

        colWidthsEmu[colCount - 1] = Math.Max(360_000L, colWidthsEmu[colCount - 1] + (cx - allocatedEmu));

        var tblGrid = new A.TableGrid();
        foreach (long wEmu in colWidthsEmu)
        {
            tblGrid.AppendChild(new A.GridColumn { Width = wEmu });
        }

        var aTable = new A.Table(
            new A.TableProperties { FirstRow = true, BandRow = true },
            tblGrid);

        int rowCount = Math.Max(1, tableModel.Rows.Count);
        long rowHeightEmu = Math.Max(340_000L, cy / rowCount);
        bool anyExplicitHeader = tableModel.Rows.Any(static r => r.IsHeader);

        for (int rIdx = 0; rIdx < tableModel.Rows.Count; rIdx++)
        {
            var rowModel = tableModel.Rows[rIdx];
            bool isHeader = rowModel.IsHeader || (!anyExplicitHeader && rIdx == 0 && tableModel.Rows.Count > 1);
            var aRow = new A.TableRow { Height = rowHeightEmu };

            for (int cIdx = 0; cIdx < colCount; cIdx++)
            {
                var alignVal = cIdx < tableModel.Alignments.Count
                    ? tableModel.Alignments[cIdx] switch
                    {
                        MarkdownTableColumnAlignment.Center => A.TextAlignmentTypeValues.Center,
                        MarkdownTableColumnAlignment.Right => A.TextAlignmentTypeValues.Right,
                        _ => A.TextAlignmentTypeValues.Left
                    }
                    : A.TextAlignmentTypeValues.Left;

                var aPara = new A.Paragraph(new A.ParagraphProperties
                {
                    Alignment = alignVal,
                    Level = 0
                });
                aPara.ParagraphProperties!.AppendChild(new A.NoBullet());

                var cellRuns = cIdx < rowModel.Cells.Count ? rowModel.Cells[cIdx].Runs : [];
                foreach (var run in cellRuns)
                {
                    if (string.IsNullOrEmpty(run.Text))
                        continue;
                    aPara.AppendChild(BuildDrawingRun(
                        run,
                        forceBold: isHeader,
                        forceCode: false,
                        defaultFontSizeHundredths: 1400,
                        defaultColorHex: isHeader ? "1E2430" : "1F2328"));
                }

                aPara.AppendChild(new A.EndParagraphRunProperties
                {
                    Language = "en-US",
                    FontSize = 1400
                });

                var txBody = new A.TextBody(
                    new A.BodyProperties
                    {
                        LeftInset = 91_440,
                        RightInset = 91_440,
                        TopInset = 45_720,
                        BottomInset = 45_720
                    },
                    new A.ListStyle(),
                    aPara);

                var tcPr = BuildDrawingTableCellProperties(isHeader, rIdx);
                aRow.AppendChild(new A.TableCell(txBody, tcPr));
            }

            aTable.AppendChild(aRow);
        }

        return new P.GraphicFrame(
            new P.NonVisualGraphicFrameProperties(
                new P.NonVisualDrawingProperties { Id = shapeId, Name = name },
                new P.NonVisualGraphicFrameDrawingProperties(new A.GraphicFrameLocks { NoGrouping = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.Transform(
                new A.Offset { X = x, Y = y },
                new A.Extents { Cx = cx, Cy = cy }),
            new A.Graphic(
                new A.GraphicData(aTable)
                {
                    Uri = "http://schemas.openxmlformats.org/drawingml/2006/table"
                }));
    }

    private static A.TableCellProperties BuildDrawingTableCellProperties(bool isHeader, int rowIndex)
    {
        string borderHex = isHeader ? "BFC7D1" : "D5DCE6";
        string fillHex = isHeader
            ? "EDF0F5"
            : (rowIndex % 2 == 1 ? "FFFFFF" : "F8FAFC");

        return new A.TableCellProperties(
            new A.LeftBorderLineProperties(new A.SolidFill(new A.RgbColorModelHex { Val = borderHex })) { Width = 12_700 },
            new A.RightBorderLineProperties(new A.SolidFill(new A.RgbColorModelHex { Val = borderHex })) { Width = 12_700 },
            new A.TopBorderLineProperties(new A.SolidFill(new A.RgbColorModelHex { Val = borderHex })) { Width = 12_700 },
            new A.BottomBorderLineProperties(new A.SolidFill(new A.RgbColorModelHex { Val = borderHex })) { Width = 12_700 },
            new A.SolidFill(new A.RgbColorModelHex { Val = fillHex }));
    }

    private static void AddPictureShapeToSlide(
        SlidePart slidePart,
        P.ShapeTree spTree,
        uint shapeId,
        PptxPlacedAssetSpec asset,
        string fallbackLabel)
    {
        byte[] imageBytes;
        PartTypeInfo partType = ImagePartType.Png;
        if (!string.IsNullOrWhiteSpace(asset.ImageBase64))
        {
            imageBytes = Convert.FromBase64String(asset.ImageBase64);
            if (asset.ContentType.Contains("jpeg", StringComparison.OrdinalIgnoreCase) ||
                asset.ContentType.Contains("jpg", StringComparison.OrdinalIgnoreCase))
            {
                partType = ImagePartType.Jpeg;
            }
        }
        else
        {
            imageBytes = PdfPageRasterizer.RenderDiagramCardPng(
                width: 360,
                height: 240,
                heading: string.IsNullOrWhiteSpace(asset.Name) ? "Visual Asset" : asset.Name,
                caption: asset.Caption ?? fallbackLabel);
        }

        var imgPart = slidePart.AddImagePart(partType);
        using (var imgStream = new MemoryStream(imageBytes, writable: false))
        {
            imgPart.FeedData(imgStream);
        }

        string embedId = slidePart.GetIdOfPart(imgPart);
        var pic = new P.Picture(
            new P.NonVisualPictureProperties(
                new P.NonVisualDrawingProperties
                {
                    Id = shapeId,
                    Name = string.IsNullOrWhiteSpace(asset.Name) ? "Placed Asset" : asset.Name,
                    Description = asset.Caption ?? asset.Name
                },
                new P.NonVisualPictureDrawingProperties(new A.PictureLocks { NoChangeAspect = true }),
                new P.ApplicationNonVisualDrawingProperties()),
            new P.BlipFill(
                new A.Blip { Embed = embedId },
                new A.Stretch(new A.FillRectangle())),
            new P.ShapeProperties(
                new A.Transform2D(
                    new A.Offset { X = asset.OffsetX, Y = asset.OffsetY },
                    new A.Extents { Cx = asset.ExtCx, Cy = asset.ExtCy }),
                new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));

        spTree.AppendChild(pic);
    }

    private static void SetSlideNotes(SlidePart slidePart, string notes)
    {
        var notesPart = slidePart.NotesSlidePart ?? slidePart.AddNewPart<NotesSlidePart>();
        notesPart.NotesSlide = new P.NotesSlide(
            new P.CommonSlideData(
                new P.ShapeTree(
                    new P.NonVisualGroupShapeProperties(
                        new P.NonVisualDrawingProperties { Id = 1U, Name = "" },
                        new P.NonVisualGroupShapeDrawingProperties(),
                        new P.ApplicationNonVisualDrawingProperties()),
                    new P.GroupShapeProperties(new A.TransformGroup()),
                    new P.Shape(
                        new P.NonVisualShapeProperties(
                            new P.NonVisualDrawingProperties { Id = 2U, Name = "Notes Placeholder" },
                            new P.NonVisualShapeDrawingProperties(),
                            new P.ApplicationNonVisualDrawingProperties(new P.PlaceholderShape { Type = P.PlaceholderValues.Body, Index = 1U })),
                        new P.ShapeProperties(),
                        new P.TextBody(
                            new A.BodyProperties(),
                            new A.ListStyle(),
                            new A.Paragraph(new A.Run(new A.Text(notes ?? ""))))))),
            new P.ColorMapOverride(new A.MasterColorMapping()));
        notesPart.NotesSlide.Save();
    }

    private static Dictionary<string, byte[]> SnapshotZipEntries(ReadOnlySpan<byte> zipBytes, string prefix)
    {
        var dict = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        using var ms = new MemoryStream(zipBytes.ToArray(), writable: false);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            string normName = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (normName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                normName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            {
                using var s = entry.Open();
                using var buf = new MemoryStream();
                s.CopyTo(buf);
                dict[normName] = buf.ToArray();
            }
        }

        return dict;
    }

    private static byte[] RestoreUntouchedZipEntries(
        byte[] packageBytes,
        Dictionary<string, byte[]> originalSlideEntries,
        HashSet<string> editedSlideUris)
    {
        if (originalSlideEntries.Count == 0)
            return packageBytes;

        using var ms = new MemoryStream();
        ms.Write(packageBytes);
        ms.Position = 0;
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
        {
            foreach (var (entryName, originalBytes) in originalSlideEntries)
            {
                if (editedSlideUris.Contains(entryName))
                    continue;

                var existing = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), entryName, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    continue;

                existing.Delete();
                var restored = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                using var dst = restored.Open();
                dst.Write(originalBytes);
            }
        }

        return ms.ToArray();
    }

    private static byte[] CanonicalizeOpenXmlZip(byte[] packageBytes, ArtifactFormat format)
    {
        var rawEntries = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var entryOrder = new List<string>();

        using (var inMs = new MemoryStream(packageBytes, writable: false))
        using (var inZip = new ZipArchive(inMs, ZipArchiveMode.Read))
        {
            foreach (var entry in inZip.Entries)
            {
                string cleanName = entry.FullName.Replace('\\', '/').TrimStart('/');
                if (string.IsNullOrEmpty(cleanName) || cleanName.EndsWith('/'))
                    continue;

                using var es = entry.Open();
                using var buf = new MemoryStream();
                es.CopyTo(buf);
                if (!rawEntries.ContainsKey(cleanName))
                    entryOrder.Add(cleanName);
                rawEntries[cleanName] = buf.ToArray();
            }
        }

        var reserved = new HashSet<string>(rawEntries.Keys, StringComparer.OrdinalIgnoreCase);
        var partRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var relsRenameMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void RegisterPartRename(string oldPart, string newPart)
        {
            if (string.Equals(oldPart, newPart, StringComparison.OrdinalIgnoreCase))
                return;

            partRenameMap[oldPart] = newPart;
            reserved.Remove(oldPart);
            reserved.Add(newPart);

            string oldRels = GetOpcRelsEntryPath(oldPart);
            if (rawEntries.ContainsKey(oldRels))
            {
                string newRels = GetOpcRelsEntryPath(newPart);
                relsRenameMap[oldRels] = newRels;
                reserved.Remove(oldRels);
                reserved.Add(newRels);
            }
        }

        if (format == ArtifactFormat.Xlsx)
        {
            if (rawEntries.ContainsKey("xl/worksheets/sheet.xml") && !reserved.Contains("xl/worksheets/sheet1.xml"))
                RegisterPartRename("xl/worksheets/sheet.xml", "xl/worksheets/sheet1.xml");

            if (rawEntries.ContainsKey("xl/drawings/drawing.xml") && !reserved.Contains("xl/drawings/drawing1.xml"))
                RegisterPartRename("xl/drawings/drawing.xml", "xl/drawings/drawing1.xml");

            if (rawEntries.ContainsKey("xl/charts/chart.xml") && !reserved.Contains("xl/charts/chart1.xml"))
                RegisterPartRename("xl/charts/chart.xml", "xl/charts/chart1.xml");

            foreach (string entry in entryOrder)
            {
                if (entry.StartsWith("xl/drawings/charts/chart", StringComparison.OrdinalIgnoreCase) &&
                    entry.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    int idx = 1;
                    while (reserved.Contains($"xl/charts/chart{idx}.xml"))
                        idx++;
                    RegisterPartRename(entry, $"xl/charts/chart{idx}.xml");
                }
            }
        }
        else if (format == ArtifactFormat.Pptx)
        {
            if (rawEntries.ContainsKey("ppt/slides/slide.xml") && !reserved.Contains("ppt/slides/slide1.xml"))
                RegisterPartRename("ppt/slides/slide.xml", "ppt/slides/slide1.xml");

            if (rawEntries.ContainsKey("ppt/slideMasters/slideMaster.xml") && !reserved.Contains("ppt/slideMasters/slideMaster1.xml"))
                RegisterPartRename("ppt/slideMasters/slideMaster.xml", "ppt/slideMasters/slideMaster1.xml");

            if (rawEntries.ContainsKey("ppt/slideLayouts/slideLayout.xml") && !reserved.Contains("ppt/slideLayouts/slideLayout1.xml"))
                RegisterPartRename("ppt/slideLayouts/slideLayout.xml", "ppt/slideLayouts/slideLayout1.xml");

            if (rawEntries.ContainsKey("ppt/notesSlides/notesSlide.xml") && !reserved.Contains("ppt/notesSlides/notesSlide1.xml"))
                RegisterPartRename("ppt/notesSlides/notesSlide.xml", "ppt/notesSlides/notesSlide1.xml");

            if (rawEntries.ContainsKey("ppt/media/image.png") && !reserved.Contains("ppt/media/image1.png"))
                RegisterPartRename("ppt/media/image.png", "ppt/media/image1.png");

            foreach (string entry in entryOrder)
            {
                if (entry.StartsWith("ppt/slides/media/", StringComparison.OrdinalIgnoreCase) &&
                    !entry.Contains("/_rels/", StringComparison.OrdinalIgnoreCase))
                {
                    string ext = Path.GetExtension(entry);
                    if (string.IsNullOrEmpty(ext)) ext = ".png";
                    int idx = 1;
                    while (reserved.Contains($"ppt/media/image{idx}{ext}"))
                        idx++;
                    RegisterPartRename(entry, $"ppt/media/image{idx}{ext}");
                }
            }
        }

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var outMs = new MemoryStream();
        using (var outZip = new ZipArchive(outMs, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (string origName in entryOrder)
            {
                byte[] payload = rawEntries[origName];
                string finalName = partRenameMap.TryGetValue(origName, out string? mappedPart)
                    ? mappedPart
                    : relsRenameMap.TryGetValue(origName, out string? mappedRels)
                        ? mappedRels
                        : origName;

                if (string.Equals(finalName, "[Content_Types].xml", StringComparison.OrdinalIgnoreCase))
                {
                    using var xmlIn = new MemoryStream(payload, writable: false);
                    var ctDoc = XDocument.Load(xmlIn, LoadOptions.PreserveWhitespace);
                    foreach (var ov in ctDoc.Descendants().Where(static e => e.Name.LocalName == "Override"))
                    {
                        var pnAttr = ov.Attribute("PartName");
                        if (pnAttr is null) continue;
                        string normPn = pnAttr.Value.Replace('\\', '/').TrimStart('/');
                        if (partRenameMap.TryGetValue(normPn, out string? renamedPn))
                            normPn = renamedPn;
                        pnAttr.Value = "/" + normPn;
                    }

                    payload = SerializeXmlUtf8NoBom(ctDoc, utf8NoBom);
                }
                else if (finalName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase))
                {
                    string oldOwnerDir = GetOpcRelsOwnerDirectory(origName);
                    string newOwnerDir = GetOpcRelsOwnerDirectory(finalName);
                    using var xmlIn = new MemoryStream(payload, writable: false);
                    var relsDoc = XDocument.Load(xmlIn, LoadOptions.PreserveWhitespace);
                    bool anyModified = false;
                    foreach (var relEl in relsDoc.Descendants().Where(static e => e.Name.LocalName == "Relationship"))
                    {
                        if (string.Equals(relEl.Attribute("TargetMode")?.Value, "External", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var targetAttr = relEl.Attribute("Target");
                        if (targetAttr is null || string.IsNullOrWhiteSpace(targetAttr.Value))
                            continue;

                        bool relChanged = false;
                        string resolvedPart = ResolveOpcTargetPath(oldOwnerDir, targetAttr.Value);
                        if (partRenameMap.TryGetValue(resolvedPart, out string? mappedTarget))
                        {
                            resolvedPart = mappedTarget;
                            relChanged = true;
                        }
                        else if (!string.Equals(oldOwnerDir, newOwnerDir, StringComparison.OrdinalIgnoreCase) ||
                                 targetAttr.Value.StartsWith('/'))
                        {
                            relChanged = true;
                        }

                        if (relChanged)
                        {
                            targetAttr.Value = MakeRelativeOpcTargetPath(newOwnerDir, resolvedPart);
                            anyModified = true;
                        }
                    }

                    if (anyModified)
                        payload = SerializeXmlUtf8NoBom(relsDoc, utf8NoBom);
                }

                var outEntry = outZip.CreateEntry(finalName, CompressionLevel.Optimal);
                using var outStream = outEntry.Open();
                outStream.Write(payload);
            }
        }

        return outMs.ToArray();
    }

    private static byte[] SerializeXmlUtf8NoBom(XDocument doc, UTF8Encoding utf8NoBom)
    {
        using var ms = new MemoryStream();
        using (var sw = new StreamWriter(ms, utf8NoBom, bufferSize: 4096, leaveOpen: true))
        {
            doc.Save(sw, SaveOptions.DisableFormatting);
        }

        return ms.ToArray();
    }

    private static string GetOpcRelsEntryPath(string partPath)
    {
        int slash = partPath.LastIndexOf('/');
        if (slash < 0)
            return $"_rels/{partPath}.rels";
        string dir = partPath[..slash];
        string file = partPath[(slash + 1)..];
        return $"{dir}/_rels/{file}.rels";
    }

    private static string GetOpcRelsOwnerDirectory(string relsPath)
    {
        if (string.Equals(relsPath, "_rels/.rels", StringComparison.OrdinalIgnoreCase))
            return "";
        int idx = relsPath.LastIndexOf("/_rels/", StringComparison.OrdinalIgnoreCase);
        return idx <= 0 ? "" : relsPath[..idx];
    }

    private static string ResolveOpcTargetPath(string ownerDir, string target)
    {
        string clean = target.Replace('\\', '/');
        if (clean.StartsWith('/'))
            return NormalizeOpcSegments(clean.TrimStart('/'));

        string combined = string.IsNullOrEmpty(ownerDir) ? clean : $"{ownerDir}/{clean}";
        return NormalizeOpcSegments(combined);
    }

    private static string NormalizeOpcSegments(string path)
    {
        var segs = new List<string>();
        foreach (string part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (segs.Count > 0) segs.RemoveAt(segs.Count - 1);
            }
            else
            {
                segs.Add(part);
            }
        }

        return string.Join("/", segs);
    }

    private static string MakeRelativeOpcTargetPath(string fromDir, string toPartPath)
    {
        if (string.IsNullOrEmpty(fromDir))
            return toPartPath;

        string[] fromSegs = fromDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
        string[] toSegs = toPartPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        int common = 0;
        while (common < fromSegs.Length &&
               common < toSegs.Length - 1 &&
               string.Equals(fromSegs[common], toSegs[common], StringComparison.OrdinalIgnoreCase))
        {
            common++;
        }

        var relSegs = new List<string>();
        for (int i = common; i < fromSegs.Length; i++)
            relSegs.Add("..");
        for (int i = common; i < toSegs.Length; i++)
            relSegs.Add(toSegs[i]);

        return string.Join("/", relSegs);
    }

    // ==================== Spec & Operation JSON Parsers ====================

    private static (string CleanTitle, List<DocxFlowItem> FlowItems) ParseDocxFlow(
        string title,
        string? content,
        JsonElement? spec)
    {
        string rawTitle = spec is { ValueKind: JsonValueKind.Object } specObj && ReadStr(specObj, "title") is { Length: > 0 } st
            ? st
            : title;
        string cleanTitle = MarkdownDocumentLayout.StripMarkdownInlineFormatting(rawTitle);
        if (string.IsNullOrWhiteSpace(cleanTitle))
            cleanTitle = string.IsNullOrWhiteSpace(rawTitle) ? "Document" : rawTitle.Trim();

        if (spec is { ValueKind: JsonValueKind.Object } obj)
        {
            var flow = new List<DocxFlowItem>();
            if (obj.TryGetProperty("paragraphs", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var pEl in pArr.EnumerateArray())
                {
                    AppendJsonParagraphElementToDocxFlow(flow, pEl);
                }
            }

            if (obj.TryGetProperty("sections", out var secArr) && secArr.ValueKind == JsonValueKind.Array)
            {
                if (flow.Count == 0)
                {
                    flow.Add(new DocxFlowItem(Paragraph: BuildDocxTitleParagraphSpec(rawTitle, cleanTitle)));
                }

                foreach (var secEl in secArr.EnumerateArray())
                {
                    if (secEl.ValueKind != JsonValueKind.Object) continue;
                    string? secHeading = ReadStr(secEl, "heading") ?? ReadStr(secEl, "title");
                    if (!string.IsNullOrWhiteSpace(secHeading))
                    {
                        var hRuns = ConvertMarkdownRunsToDocxRuns(MarkdownDocumentLayout.ParseInlines(secHeading));
                        flow.Add(new DocxFlowItem(Paragraph: new DocxParagraphSpec(
                            Text: MarkdownDocumentLayout.StripMarkdownInlineFormatting(secHeading),
                            StyleId: "Heading1",
                            SpaceBeforeTwips: 240,
                            SpaceAfterTwips: 100,
                            Runs: hRuns)));
                    }

                    if (ReadStr(secEl, "body") is { Length: > 0 } secBody)
                    {
                        AppendMarkdownBlocksToDocxFlow(flow, MarkdownDocumentLayout.Parse(secBody));
                    }
                    else if (secEl.TryGetProperty("paragraphs", out var spArr) && spArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var spEl in spArr.EnumerateArray())
                            AppendJsonParagraphElementToDocxFlow(flow, spEl);
                    }
                }
            }

            if (obj.TryGetProperty("tables", out var tArr) && tArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var tEl in tArr.EnumerateArray())
                {
                    var headers = ReadStringArray(tEl, "headers");
                    var rows = ReadStringMatrix(tEl, "rows");
                    if (headers.Count > 0 || rows.Count > 0)
                        flow.Add(new DocxFlowItem(SpecTable: new DocxTableSpec(headers, rows)));
                }
            }

            if (flow.Count > 0)
            {
                return (cleanTitle, flow);
            }

            string? specMarkdown = ReadStr(obj, "content") ?? ReadStr(obj, "markdown") ?? ReadStr(obj, "text");
            if (!string.IsNullOrWhiteSpace(specMarkdown))
            {
                content = specMarkdown;
            }
        }

        var markdownFlow = new List<DocxFlowItem>
        {
            new(Paragraph: BuildDocxTitleParagraphSpec(rawTitle, cleanTitle))
        };

        if (!string.IsNullOrWhiteSpace(content))
        {
            var blocks = MarkdownDocumentLayout.Parse(content, deduplicateDocumentTitle: cleanTitle);
            AppendMarkdownBlocksToDocxFlow(markdownFlow, blocks);
        }
        else
        {
            markdownFlow.Add(new DocxFlowItem(Paragraph: new DocxParagraphSpec("Executive Overview", StyleId: "Heading1")));
            markdownFlow.Add(new DocxFlowItem(Paragraph: new DocxParagraphSpec(
                StyleId: "Normal",
                Runs:
                [
                    new DocxRunSpec("Prepared for ", Bold: false),
                    new DocxRunSpec(cleanTitle, Bold: true, ColorHex: "83475A"),
                    new DocxRunSpec(" with styled runs and structured layout.", Italic: true)
                ])));
        }

        return (cleanTitle, markdownFlow);
    }

    private static DocxParagraphSpec BuildDocxTitleParagraphSpec(string rawTitle, string cleanTitle)
    {
        if (ContainsMarkdownInlineMarkers(rawTitle))
        {
            var titleRuns = ConvertMarkdownRunsToDocxRuns(MarkdownDocumentLayout.ParseInlines(rawTitle));
            if (titleRuns.Count > 0)
                return new DocxParagraphSpec(Text: cleanTitle, StyleId: "Title", Runs: titleRuns);
        }

        return new DocxParagraphSpec(Text: cleanTitle, StyleId: "Title");
    }

    private static void AppendJsonParagraphElementToDocxFlow(List<DocxFlowItem> flow, JsonElement pEl)
    {
        if (pEl.ValueKind == JsonValueKind.String)
        {
            string str = pEl.GetString() ?? "";
            if (str.Contains('\n') && LooksLikeBlockMarkdown(str))
            {
                AppendMarkdownBlocksToDocxFlow(flow, MarkdownDocumentLayout.Parse(str));
            }
            else
            {
                flow.Add(new DocxFlowItem(Paragraph: BuildSingleInlineAwareDocxParagraph(str, "Normal", "left", false, 0, null, null)));
            }
            return;
        }

        if (pEl.ValueKind != JsonValueKind.Object)
            return;

        string text = ReadStr(pEl, "text") ?? "";
        string styleId = ReadStr(pEl, "styleId") ?? ReadStr(pEl, "style") ?? "Normal";
        string align = ReadStr(pEl, "alignment") ?? "left";
        bool bullet = ReadBool(pEl, "bullet");
        int level = ReadInt(pEl, "listLevel") ?? 0;
        int? before = ReadInt(pEl, "spaceBeforeTwips");
        int? after = ReadInt(pEl, "spaceAfterTwips");

        List<DocxRunSpec>? runs = null;
        if (pEl.TryGetProperty("runs", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
        {
            runs = [];
            foreach (var rEl in rArr.EnumerateArray())
            {
                if (rEl.ValueKind == JsonValueKind.String)
                {
                    runs.Add(new DocxRunSpec(rEl.GetString() ?? ""));
                }
                else if (rEl.ValueKind == JsonValueKind.Object)
                {
                    runs.Add(new DocxRunSpec(
                        Text: ReadStr(rEl, "text") ?? "",
                        Bold: ReadBool(rEl, "bold"),
                        Italic: ReadBool(rEl, "italic"),
                        Underline: ReadBool(rEl, "underline"),
                        ColorHex: ReadStr(rEl, "colorHex") ?? ReadStr(rEl, "color"),
                        FontSizePt: ReadDouble(rEl, "fontSizePt") ?? ReadDouble(rEl, "fontSize"),
                        IsCode: ReadBool(rEl, "code") || ReadBool(rEl, "isCode"),
                        Strikethrough: ReadBool(rEl, "strikethrough") || ReadBool(rEl, "strike")));
                }
            }
        }
        else if (ReadBool(pEl, "bold") || ReadBool(pEl, "italic") || ReadBool(pEl, "underline") ||
                 ReadStr(pEl, "colorHex") is not null || ReadStr(pEl, "color") is not null)
        {
            string cleanText = ContainsMarkdownInlineMarkers(text)
                ? MarkdownDocumentLayout.StripMarkdownInlineFormatting(text)
                : text;
            runs =
            [
                new DocxRunSpec(
                    Text: cleanText,
                    Bold: ReadBool(pEl, "bold"),
                    Italic: ReadBool(pEl, "italic"),
                    Underline: ReadBool(pEl, "underline"),
                    ColorHex: ReadStr(pEl, "colorHex") ?? ReadStr(pEl, "color"),
                    FontSizePt: ReadDouble(pEl, "fontSizePt"))
            ];
        }

        if (runs is not null)
        {
            flow.Add(new DocxFlowItem(Paragraph: new DocxParagraphSpec(text, styleId, align, bullet, level, before, after, runs)));
            return;
        }

        if (text.Contains('\n') && LooksLikeBlockMarkdown(text) && string.Equals(styleId, "Normal", StringComparison.OrdinalIgnoreCase) && !bullet)
        {
            AppendMarkdownBlocksToDocxFlow(flow, MarkdownDocumentLayout.Parse(text));
            return;
        }

        flow.Add(new DocxFlowItem(Paragraph: BuildSingleInlineAwareDocxParagraph(text, styleId, align, bullet, level, before, after)));
    }

    private static DocxParagraphSpec BuildSingleInlineAwareDocxParagraph(
        string rawText,
        string styleId,
        string align,
        bool bullet,
        int level,
        int? before,
        int? after)
    {
        string working = rawText ?? "";
        string resolvedStyle = styleId;

        if (working.StartsWith('#'))
        {
            int hashes = 0;
            while (hashes < working.Length && hashes < 6 && working[hashes] == '#')
                hashes++;
            if (hashes < working.Length && char.IsWhiteSpace(working[hashes]))
            {
                working = working[hashes..].TrimStart();
                if (string.Equals(resolvedStyle, "Normal", StringComparison.OrdinalIgnoreCase))
                    resolvedStyle = $"Heading{Math.Clamp(hashes, 1, 4)}";
            }
        }

        if (ContainsMarkdownInlineMarkers(working))
        {
            var inlineRuns = MarkdownDocumentLayout.ParseInlines(working);
            string plain = MarkdownDocumentLayout.GetPlainText(inlineRuns);
            var docxRuns = ConvertMarkdownRunsToDocxRuns(inlineRuns);
            return new DocxParagraphSpec(plain, resolvedStyle, align, bullet, level, before, after, docxRuns);
        }

        return new DocxParagraphSpec(working, resolvedStyle, align, bullet, level, before, after);
    }

    private static void AppendMarkdownBlocksToDocxFlow(List<DocxFlowItem> sink, IReadOnlyList<MarkdownDocumentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case MarkdownBlockKind.Heading:
                {
                    int lvl = Math.Clamp(block.HeadingLevel, 1, 4);
                    string styleId = $"Heading{lvl}";
                    int before = lvl switch { 1 => 240, 2 => 200, 3 => 160, _ => 120 };
                    int after = lvl switch { 1 => 100, 2 => 80, _ => 60 };
                    var runs = ConvertMarkdownRunsToDocxRuns(block.Runs);
                    string plain = MarkdownDocumentLayout.GetPlainText(block.Runs);
                    sink.Add(new DocxFlowItem(Paragraph: new DocxParagraphSpec(
                        Text: plain,
                        StyleId: styleId,
                        SpaceBeforeTwips: before,
                        SpaceAfterTwips: after,
                        Runs: runs)));
                    break;
                }

                case MarkdownBlockKind.Paragraph:
                {
                    var runs = ConvertMarkdownRunsToDocxRuns(block.Runs);
                    string plain = MarkdownDocumentLayout.GetPlainText(block.Runs);
                    if (runs.Count > 0 || !string.IsNullOrWhiteSpace(plain))
                    {
                        sink.Add(new DocxFlowItem(Paragraph: new DocxParagraphSpec(
                            Text: plain,
                            StyleId: "Normal",
                            SpaceBeforeTwips: 60,
                            SpaceAfterTwips: 120,
                            Runs: runs)));
                    }
                    break;
                }

                case MarkdownBlockKind.List:
                {
                    if (block.ListItems is { Count: > 0 })
                    {
                        foreach (var item in block.ListItems)
                        {
                            AppendMarkdownListItemToDocxFlow(sink, item);
                        }
                    }
                    break;
                }

                case MarkdownBlockKind.Table:
                {
                    if (block.TableRows is { Count: > 0 })
                    {
                        sink.Add(new DocxFlowItem(RichTable: new RichDocxTableModel(
                            Alignments: block.ColumnAlignments ?? [],
                            Rows: block.TableRows)));
                    }
                    break;
                }

                case MarkdownBlockKind.CodeBlock:
                {
                    string codeText = MarkdownDocumentLayout.GetPlainText(block.Runs);
                    sink.Add(new DocxFlowItem(Paragraph: new DocxParagraphSpec(
                        Text: codeText,
                        StyleId: "CodeBlock",
                        SpaceBeforeTwips: 80,
                        SpaceAfterTwips: 120,
                        Runs:
                        [
                            new DocxRunSpec(
                                Text: codeText,
                                ColorHex: "1F2328",
                                FontSizePt: 9.5,
                                IsCode: true)
                        ],
                        LeftIndentTwips: 240,
                        ShadingFillHex: "F3F5F8",
                        LeftBorderColorHex: "CBD5E1")));
                    break;
                }

                case MarkdownBlockKind.BlockQuote:
                {
                    var runs = ConvertMarkdownRunsToDocxRuns(block.Runs, defaultItalic: true, defaultColorHex: "475569");
                    string plain = MarkdownDocumentLayout.GetPlainText(block.Runs);
                    sink.Add(new DocxFlowItem(Paragraph: new DocxParagraphSpec(
                        Text: plain,
                        StyleId: "Quote",
                        SpaceBeforeTwips: 80,
                        SpaceAfterTwips: 100,
                        Runs: runs,
                        LeftIndentTwips: 480,
                        ShadingFillHex: "F8FAFC",
                        LeftBorderColorHex: "94A3B8")));
                    break;
                }

                case MarkdownBlockKind.ThematicBreak:
                {
                    sink.Add(new DocxFlowItem(IsThematicBreak: true));
                    break;
                }
            }
        }
    }

    private static void AppendMarkdownListItemToDocxFlow(List<DocxFlowItem> sink, MarkdownListItemBlock item)
    {
        int clampedDepth = Math.Clamp(item.NestingLevel, 0, 6);
        int leftTwips = 720 + (clampedDepth * 360);
        const int hangingTwips = 360;

        string markerPrefix = string.IsNullOrWhiteSpace(item.MarkerText) ? "• " : $"{item.MarkerText.Trim()} ";
        bool boldMarker = item.MarkerText.Length > 1 && item.MarkerText[0] != '[';

        var runs = new List<DocxRunSpec>
        {
            new(markerPrefix, Bold: boldMarker, ColorHex: "334155")
        };
        runs.AddRange(ConvertMarkdownRunsToDocxRuns(item.Runs));

        string plain = markerPrefix + MarkdownDocumentLayout.GetPlainText(item.Runs);
        if (item.Runs.Count > 0)
        {
            sink.Add(new DocxFlowItem(Paragraph: new DocxParagraphSpec(
                Text: plain,
                StyleId: "ListParagraph",
                ListLevel: clampedDepth,
                SpaceBeforeTwips: 30,
                SpaceAfterTwips: 60,
                Runs: runs,
                LeftIndentTwips: leftTwips,
                HangingTwips: hangingTwips)));
        }

        if (item.SubBlocks is { Count: > 0 })
        {
            AppendMarkdownBlocksToDocxFlow(sink, item.SubBlocks);
        }
    }

    private static List<DocxRunSpec> ConvertMarkdownRunsToDocxRuns(
        IReadOnlyList<MarkdownInlineRun>? inlineRuns,
        bool forceBold = false,
        bool defaultItalic = false,
        string? defaultColorHex = null)
    {
        var result = new List<DocxRunSpec>();
        if (inlineRuns is null || inlineRuns.Count == 0)
            return result;

        foreach (var r in inlineRuns)
        {
            if (string.IsNullOrEmpty(r.Text))
                continue;

            bool hasLink = !string.IsNullOrWhiteSpace(r.LinkUrl);
            string? colorHex = hasLink
                ? "1D4ED8"
                : r.Code
                    ? "1E293B"
                    : defaultColorHex;

            result.Add(new DocxRunSpec(
                Text: r.Text,
                Bold: forceBold || r.Bold,
                Italic: defaultItalic || r.Italic,
                Underline: hasLink,
                ColorHex: colorHex,
                FontSizePt: r.Code ? 9.5 : null,
                IsCode: r.Code,
                Strikethrough: r.Strikethrough));
        }

        return result;
    }

    private static DocxParsedRevisionPlan ParseDocxRevisionPlan(string title, string? content, JsonElement? operations)
    {
        var edits = new List<DocxParagraphEditSpec>();
        var appendItems = new List<DocxFlowItem>();
        List<DocxFlowItem>? replaceBodyItems = null;

        string cleanTitle = MarkdownDocumentLayout.StripMarkdownInlineFormatting(title);
        if (string.IsNullOrWhiteSpace(cleanTitle))
            cleanTitle = string.IsNullOrWhiteSpace(title) ? "Document" : title.Trim();

        if (operations is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("paragraphEdits", out var peArr) && peArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in peArr.EnumerateArray())
                    edits.Add(ParseSingleDocxParagraphEdit(item));
            }
            else if (obj.TryGetProperty("edits", out var edArr) && edArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in edArr.EnumerateArray())
                    edits.Add(ParseSingleDocxParagraphEdit(item));
            }
            else if (obj.TryGetProperty("replace_paragraph_tracked", out var rpt) && rpt.ValueKind == JsonValueKind.Object)
            {
                edits.Add(ParseSingleDocxParagraphEdit(rpt));
            }
            else if (ReadStr(obj, "newText") is not null || ReadStr(obj, "replacementText") is not null ||
                     ReadInt(obj, "paragraphIndex") is not null || ReadInt(obj, "paragraphNumber") is not null ||
                     ReadStr(obj, "anchorRef") is not null || ReadStr(obj, "matchText") is not null ||
                     ReadStr(obj, "targetText") is not null)
            {
                edits.Add(ParseSingleDocxParagraphEdit(obj));
            }

            if (obj.TryGetProperty("appendParagraphs", out var apArr) && apArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var pEl in apArr.EnumerateArray())
                    AppendJsonParagraphElementToDocxFlow(appendItems, pEl);
            }

            if ((ReadStr(obj, "appendMarkdown") ?? ReadStr(obj, "appendContent")) is { Length: > 0 } appendMd)
            {
                AppendMarkdownBlocksToDocxFlow(appendItems, MarkdownDocumentLayout.Parse(appendMd));
            }

            if (obj.TryGetProperty("appendTables", out var tbArr) && tbArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var tEl in tbArr.EnumerateArray())
                {
                    var headers = ReadStringArray(tEl, "headers");
                    var rows = ReadStringMatrix(tEl, "rows");
                    if (headers.Count > 0 || rows.Count > 0)
                        appendItems.Add(new DocxFlowItem(SpecTable: new DocxTableSpec(headers, rows)));
                }
            }

            if ((ReadStr(obj, "replaceContent") ?? ReadStr(obj, "markdown") ?? ReadStr(obj, "content")) is { Length: > 0 } replaceMd &&
                edits.Count == 0 && appendItems.Count == 0)
            {
                replaceBodyItems =
                [
                    new DocxFlowItem(Paragraph: BuildDocxTitleParagraphSpec(title, cleanTitle))
                ];
                AppendMarkdownBlocksToDocxFlow(
                    replaceBodyItems,
                    MarkdownDocumentLayout.Parse(replaceMd, deduplicateDocumentTitle: cleanTitle));
            }
        }
        else if (!string.IsNullOrWhiteSpace(content))
        {
            if (LooksLikeBlockMarkdown(content))
            {
                replaceBodyItems =
                [
                    new DocxFlowItem(Paragraph: BuildDocxTitleParagraphSpec(title, cleanTitle))
                ];
                AppendMarkdownBlocksToDocxFlow(
                    replaceBodyItems,
                    MarkdownDocumentLayout.Parse(content, deduplicateDocumentTitle: cleanTitle));
            }
            else
            {
                edits.Add(new DocxParagraphEditSpec(ParagraphIndex: 0, NewText: content.Trim(), TrackChanges: true));
            }
        }

        return new DocxParsedRevisionPlan(edits, appendItems, replaceBodyItems);
    }

    private static bool ContainsMarkdownInlineMarkers(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return false;

        return text.IndexOfAny(['*', '_', '`', '~', '[']) >= 0 ||
               text.StartsWith('#') ||
               text.Contains("sandbox:", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("attachment:", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("file://", StringComparison.OrdinalIgnoreCase);
    }

    private static bool LooksLikeBlockMarkdown(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string trimmed = text.Trim();
        if (trimmed.Contains('\n') || trimmed.Contains('\r'))
            return true;

        if (trimmed.StartsWith('#') ||
            trimmed.StartsWith("- ", StringComparison.Ordinal) ||
            trimmed.StartsWith("* ", StringComparison.Ordinal) ||
            trimmed.StartsWith("+ ", StringComparison.Ordinal) ||
            trimmed.StartsWith("> ", StringComparison.Ordinal) ||
            trimmed.StartsWith("```", StringComparison.Ordinal) ||
            trimmed.StartsWith('|'))
        {
            return true;
        }

        if (trimmed.Length >= 3 && char.IsAsciiLetterOrDigit(trimmed[0]) && trimmed[1] is '.' or ')' && trimmed[2] == ' ')
            return true;

        return false;
    }

    private static DocxParagraphEditSpec ParseSingleDocxParagraphEdit(JsonElement el)
    {
        int? pIdx = ReadInt(el, "paragraphIndex");
        if (pIdx is null && ReadInt(el, "paragraphNumber") is int pNum)
            pIdx = Math.Max(0, pNum - 1);

        string? anchor = ReadStr(el, "anchorRef") ?? ReadStr(el, "anchor");
        if (pIdx is null && !string.IsNullOrWhiteSpace(anchor))
        {
            string digits = new string(anchor.Where(char.IsAsciiDigit).ToArray());
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedNum) && parsedNum >= 1)
                pIdx = parsedNum - 1;
        }

        string? match = ReadStr(el, "matchText") ?? ReadStr(el, "targetText") ?? ReadStr(el, "findText") ?? ReadStr(el, "find");
        string newText = ReadStr(el, "newText") ?? ReadStr(el, "replacementText") ?? ReadStr(el, "replaceText") ?? ReadStr(el, "replace") ?? ReadStr(el, "text") ?? "";
        bool track = !el.TryGetProperty("trackChanges", out var tcEl) || tcEl.ValueKind != JsonValueKind.False;
        string author = ReadStr(el, "author") ?? "Kittex Model";

        return new DocxParagraphEditSpec(pIdx, match, newText, track, author);
    }

    private static XlsxWorkbookSpec ParseXlsxSpec(string title, string? content, JsonElement? spec)
    {
        if (spec is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("sheets", out var sheetsArr) && sheetsArr.ValueKind == JsonValueKind.Array)
            {
                var sheets = new List<XlsxSheetSpec>();
                foreach (var sEl in sheetsArr.EnumerateArray())
                {
                    sheets.Add(ParseSingleXlsxSheet(sEl, sheets.Count + 1));
                }

                if (sheets.Count > 0)
                    return new XlsxWorkbookSpec(title, sheets);
            }

            if ((ReadStr(obj, "content") ?? ReadStr(obj, "markdown") ?? ReadStr(obj, "text")) is { Length: > 0 } specContent)
            {
                content = specContent;
            }
        }

        if (!string.IsNullOrWhiteSpace(content))
        {
            if (TryBuildXlsxSheetsFromMarkdownTables(title, content, out var mdTableSheets))
            {
                return new XlsxWorkbookSpec(title, mdTableSheets.Select(static x => x.Sheet).ToList());
            }

            var csv = TextAndStructuredArtifactEngine.ParseCsv(content);
            bool isMultiColCsv = csv.Headers.Count > 1 || csv.Rows.Any(static r => r.Count > 1);
            if (isMultiColCsv || !LooksLikeBlockMarkdown(content))
            {
                var cells = new List<XlsxCellSpec>();
                for (int c = 0; c < csv.Headers.Count; c++)
                {
                    string cleanHdr = ContainsMarkdownInlineMarkers(csv.Headers[c])
                        ? MarkdownDocumentLayout.StripMarkdownInlineFormatting(csv.Headers[c])
                        : csv.Headers[c];
                    cells.Add(new XlsxCellSpec(
                        $"{XlsxFormulaEvaluator.ColumnIndexToLetters(c + 1)}1",
                        Value: cleanHdr,
                        DataType: "string",
                        IsHeader: csv.Rows.Count > 0));
                }

                for (int r = 0; r < csv.Rows.Count; r++)
                {
                    for (int c = 0; c < csv.Rows[r].Count; c++)
                    {
                        string raw = csv.Rows[r][c];
                        string cellRef = $"{XlsxFormulaEvaluator.ColumnIndexToLetters(c + 1)}{r + 2}";
                        cells.Add(BuildTypedXlsxCellSpec(cellRef, raw, isHeader: false, stripInlineMarkdown: true));
                    }
                }

                if (cells.Count > 0)
                    return new XlsxWorkbookSpec(title, [new XlsxSheetSpec("Summary", cells)]);
            }
            else
            {
                var proseSheets = BuildXlsxSheetFromStructuredMarkdownBlocks(title, content);
                if (proseSheets.Cells.Count > 0)
                    return new XlsxWorkbookSpec(title, [proseSheets]);
            }
        }

        string cleanTitle = MarkdownDocumentLayout.StripMarkdownInlineFormatting(title);
        if (string.IsNullOrWhiteSpace(cleanTitle))
            cleanTitle = "Workbook";

        // Rich default workbook with cells, formulas, and bar chart
        return new XlsxWorkbookSpec(cleanTitle,
        [
            new XlsxSheetSpec(
                "Summary",
                Cells:
                [
                    new("A1", Value: "Quarter", DataType: "string", IsHeader: true),
                    new("B1", Value: "Revenue", DataType: "string", IsHeader: true),
                    new("C1", Value: "Cost", DataType: "string", IsHeader: true),
                    new("D1", Value: "Margin", DataType: "string", IsHeader: true),
                    new("A2", Value: "Q1", DataType: "string"),
                    new("B2", Value: "1200"),
                    new("C2", Value: "750"),
                    new("D2", Formula: "B2-C2"),
                    new("A3", Value: "Q2", DataType: "string"),
                    new("B3", Value: "1450"),
                    new("C3", Value: "820"),
                    new("D3", Formula: "B3-C3"),
                    new("A4", Value: "Q3", DataType: "string"),
                    new("B4", Value: "1680"),
                    new("C4", Value: "900"),
                    new("D4", Formula: "B4-C4"),
                    new("A5", Value: "Total", DataType: "string"),
                    new("B5", Formula: "SUM(B2:B4)"),
                    new("C5", Formula: "SUM(C2:C4)"),
                    new("D5", Formula: "SUM(D2:D4)")
                ],
                Charts:
                [
                    new XlsxChartSpec(
                        Title: $"{cleanTitle} Revenue",
                        ChartKind: "bar",
                        CategoryFormula: "Summary!$A$2:$A$4",
                        Series: [new XlsxChartSeriesSpec("Revenue", "Summary!$B$2:$B$4")])
                ])
        ]);
    }

    private static bool TryBuildXlsxSheetsFromMarkdownTables(
        string title,
        string markdown,
        out List<(XlsxSheetSpec Sheet, bool HadExplicitHeading)> sheets)
    {
        sheets = [];
        if (string.IsNullOrWhiteSpace(markdown) || !markdown.Contains('|'))
            return false;

        string cleanDocTitle = MarkdownDocumentLayout.StripMarkdownInlineFormatting(title);
        var blocks = MarkdownDocumentLayout.Parse(markdown, deduplicateDocumentTitle: cleanDocTitle);
        int totalTables = blocks.Count(static b => b.Kind == MarkdownBlockKind.Table && b.TableRows is { Count: > 0 });
        if (totalTables == 0)
            return false;

        string? pendingHeading = null;
        int tableIndex = 0;

        foreach (var block in blocks)
        {
            if (block.Kind == MarkdownBlockKind.Heading)
            {
                string h = MarkdownDocumentLayout.GetPlainText(block.Runs).Trim();
                if (!string.IsNullOrWhiteSpace(h))
                    pendingHeading = h;
                continue;
            }

            if (block.Kind != MarkdownBlockKind.Table || block.TableRows is not { Count: > 0 } rows)
                continue;

            tableIndex++;
            bool hadHeading = !string.IsNullOrWhiteSpace(pendingHeading);
            string rawSheetName = hadHeading
                ? pendingHeading!
                : (totalTables == 1 ? "Summary" : $"Table {tableIndex}");
            pendingHeading = null;

            bool anyExplicitHeader = rows.Any(static r => r.IsHeader);
            var cells = new List<XlsxCellSpec>();

            for (int rIdx = 0; rIdx < rows.Count; rIdx++)
            {
                var row = rows[rIdx];
                bool isHeader = row.IsHeader || (!anyExplicitHeader && rIdx == 0 && rows.Count > 1);
                for (int cIdx = 0; cIdx < row.Cells.Count; cIdx++)
                {
                    string cellRef = $"{XlsxFormulaEvaluator.ColumnIndexToLetters(cIdx + 1)}{rIdx + 1}";
                    string cleanVal = MarkdownDocumentLayout.GetPlainText(row.Cells[cIdx].Runs).Trim();
                    cells.Add(BuildTypedXlsxCellSpec(cellRef, cleanVal, isHeader, stripInlineMarkdown: false));
                }
            }

            if (cells.Count > 0)
            {
                sheets.Add((new XlsxSheetSpec(rawSheetName, cells), hadHeading));
            }
        }

        return sheets.Count > 0;
    }

    private static XlsxSheetSpec BuildXlsxSheetFromStructuredMarkdownBlocks(string title, string markdown)
    {
        string cleanTitle = MarkdownDocumentLayout.StripMarkdownInlineFormatting(title);
        var blocks = MarkdownDocumentLayout.Parse(markdown, deduplicateDocumentTitle: cleanTitle);
        var cells = new List<XlsxCellSpec>
        {
            new("A1", Value: "Section", DataType: "string", IsHeader: true),
            new("B1", Value: "Item", DataType: "string", IsHeader: true)
        };

        string currentSection = string.IsNullOrWhiteSpace(cleanTitle) ? "Overview" : cleanTitle;
        int nextRow = 2;

        void AppendItemRow(string section, string itemText)
        {
            if (string.IsNullOrWhiteSpace(itemText))
                return;
            cells.Add(new XlsxCellSpec($"A{nextRow}", Value: section, DataType: "string"));
            cells.Add(BuildTypedXlsxCellSpec($"B{nextRow}", itemText.Trim(), isHeader: false, stripInlineMarkdown: false));
            nextRow++;
        }

        void WalkBlocks(IReadOnlyList<MarkdownDocumentBlock> list)
        {
            foreach (var b in list)
            {
                switch (b.Kind)
                {
                    case MarkdownBlockKind.Heading:
                    {
                        string h = MarkdownDocumentLayout.GetPlainText(b.Runs).Trim();
                        if (!string.IsNullOrWhiteSpace(h))
                            currentSection = h;
                        break;
                    }
                    case MarkdownBlockKind.Paragraph:
                    case MarkdownBlockKind.BlockQuote:
                    case MarkdownBlockKind.CodeBlock:
                        AppendItemRow(currentSection, MarkdownDocumentLayout.GetPlainText(b.Runs));
                        break;
                    case MarkdownBlockKind.List:
                        if (b.ListItems is { Count: > 0 })
                        {
                            foreach (var li in b.ListItems)
                            {
                                AppendItemRow(currentSection, MarkdownDocumentLayout.GetPlainText(li.Runs));
                                if (li.SubBlocks is { Count: > 0 })
                                    WalkBlocks(li.SubBlocks);
                            }
                        }
                        break;
                }
            }
        }

        WalkBlocks(blocks);
        return nextRow > 2 ? new XlsxSheetSpec("Summary", cells) : new XlsxSheetSpec("Summary", []);
    }

    private static XlsxCellSpec BuildTypedXlsxCellSpec(
        string cellRef,
        string rawValue,
        bool isHeader,
        bool stripInlineMarkdown)
    {
        string val = (rawValue ?? "").Trim();
        if (isHeader)
        {
            if (stripInlineMarkdown && ContainsMarkdownInlineMarkers(val))
                val = MarkdownDocumentLayout.StripMarkdownInlineFormatting(val);
            return new XlsxCellSpec(cellRef, Value: val, DataType: "string", IsHeader: true);
        }

        if (val.StartsWith('=') && val.Length > 1)
        {
            return new XlsxCellSpec(cellRef, Formula: val[1..].Trim(), IsHeader: false);
        }

        if (stripInlineMarkdown && ContainsMarkdownInlineMarkers(val))
        {
            val = MarkdownDocumentLayout.StripMarkdownInlineFormatting(val);
        }

        if (TryParseSpreadsheetNumericCell(val, out string numericStr))
        {
            return new XlsxCellSpec(cellRef, Value: numericStr, DataType: "number", IsHeader: false);
        }

        return new XlsxCellSpec(cellRef, Value: val, DataType: "string", IsHeader: false);
    }

    private static bool TryParseSpreadsheetNumericCell(string text, out string normalizedNumber)
    {
        normalizedNumber = "";
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string trimmed = text.Trim();

        // Preserve leading-zero identifier strings such as "0042"
        if (IsLeadingZeroIdentifierString(trimmed))
            return false;

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double direct) &&
            !double.IsNaN(direct) && !double.IsInfinity(direct))
        {
            normalizedNumber = direct.ToString("G15", CultureInfo.InvariantCulture);
            return true;
        }

        // Strict currency / thousands-grouped numbers like "$1,250.50" or "-12,000"
        ReadOnlySpan<char> span = trimmed.AsSpan();
        int idx = 0;
        bool negative = false;
        if (idx < span.Length && (span[idx] == '-' || span[idx] == '+'))
        {
            negative = span[idx] == '-';
            idx++;
        }

        bool hadCurrency = false;
        if (idx < span.Length && span[idx] == '$')
        {
            hadCurrency = true;
            idx++;
        }

        if (!negative && idx < span.Length && span[idx] == '-')
        {
            negative = true;
            idx++;
        }

        ReadOnlySpan<char> core = span[idx..];
        if (core.IsEmpty)
            return false;

        int dotPos = core.IndexOf('.');
        ReadOnlySpan<char> intPart = dotPos >= 0 ? core[..dotPos] : core;
        ReadOnlySpan<char> fracPart = dotPos >= 0 ? core[(dotPos + 1)..] : ReadOnlySpan<char>.Empty;

        if (dotPos >= 0 && (fracPart.IsEmpty || fracPart.IndexOf('.') >= 0))
            return false;
        foreach (char fc in fracPart)
        {
            if (!char.IsAsciiDigit(fc))
                return false;
        }

        bool hasComma = intPart.IndexOf(',') >= 0;
        if (!hadCurrency && !hasComma)
            return false;

        if (hasComma)
        {
            string[] groups = intPart.ToString().Split(',');
            if (groups[0].Length is < 1 or > 3 || !groups[0].All(char.IsAsciiDigit))
                return false;
            for (int g = 1; g < groups.Length; g++)
            {
                if (groups[g].Length != 3 || !groups[g].All(char.IsAsciiDigit))
                    return false;
            }
        }
        else if (intPart.IsEmpty || !intPart.ToString().All(char.IsAsciiDigit))
        {
            return false;
        }

        string cleanDigits = (negative ? "-" : "") + intPart.ToString().Replace(",", "", StringComparison.Ordinal) +
                             (dotPos >= 0 ? "." + fracPart.ToString() : "");
        if (double.TryParse(cleanDigits, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            !double.IsNaN(parsed) && !double.IsInfinity(parsed))
        {
            normalizedNumber = parsed.ToString("G15", CultureInfo.InvariantCulture);
            return true;
        }

        return false;
    }

    private static XlsxSheetSpec ParseSingleXlsxSheet(JsonElement sEl, int fallbackIndex)
    {
        string rawName = ReadStr(sEl, "name") ?? $"Sheet{fallbackIndex}";
        string name = ContainsMarkdownInlineMarkers(rawName)
            ? MarkdownDocumentLayout.StripMarkdownInlineFormatting(rawName)
            : rawName;
        var cells = new List<XlsxCellSpec>();

        if (sEl.TryGetProperty("cells", out var cEl))
        {
            if (cEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in cEl.EnumerateArray())
                {
                    string cRef = ReadStr(item, "cellRef") ?? ReadStr(item, "ref") ?? ReadStr(item, "cell") ?? "A1";
                    string? formula = ReadStr(item, "formula");
                    string? val = ReadAnyScalarAsString(item, "value");
                    bool isHeader = ReadBool(item, "isHeader") || ReadBool(item, "header");
                    if (formula is null && val is not null && val.StartsWith('='))
                    {
                        formula = val[1..];
                        val = null;
                    }
                    else if (formula is null && val is not null && ContainsMarkdownInlineMarkers(val))
                    {
                        val = MarkdownDocumentLayout.StripMarkdownInlineFormatting(val);
                    }

                    string? explicitDataType = ReadStr(item, "dataType");
                    if (formula is null && string.IsNullOrEmpty(explicitDataType) && IsLeadingZeroIdentifierString(val))
                    {
                        explicitDataType = "string";
                    }

                    cells.Add(new XlsxCellSpec(cRef, val, formula, explicitDataType, isHeader));
                }
            }
            else if (cEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in cEl.EnumerateObject())
                {
                    string raw = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? "" : prop.Value.GetRawText();
                    if (raw.StartsWith('='))
                        cells.Add(new XlsxCellSpec(prop.Name, Formula: raw[1..]));
                    else
                    {
                        string cleaned = ContainsMarkdownInlineMarkers(raw)
                            ? MarkdownDocumentLayout.StripMarkdownInlineFormatting(raw)
                            : raw;
                        string? explicitDataType = IsLeadingZeroIdentifierString(cleaned) ? "string" : null;
                        cells.Add(new XlsxCellSpec(prop.Name, Value: cleaned, DataType: explicitDataType));
                    }
                }
            }
        }
        else if ((ReadStr(sEl, "markdown") ?? ReadStr(sEl, "content")) is { Length: > 0 } sheetMd &&
                 TryBuildXlsxSheetsFromMarkdownTables(name, sheetMd, out var parsedMdSheets))
        {
            cells.AddRange(parsedMdSheets[0].Sheet.Cells);
        }

        var charts = new List<XlsxChartSpec>();
        if (sEl.TryGetProperty("charts", out var chArr) && chArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var ch in chArr.EnumerateArray())
            {
                string chTitle = ReadStr(ch, "title") ?? $"{name} Chart";
                string chKind = ReadStr(ch, "chartKind") ?? ReadStr(ch, "chartType") ?? ReadStr(ch, "kind") ?? "bar";
                string catFormula = ReadStr(ch, "categoryFormula") ?? ReadStr(ch, "categories") ?? "$A$2:$A$4";
                var series = new List<XlsxChartSeriesSpec>();
                if (ch.TryGetProperty("series", out var serArr) && serArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ser in serArr.EnumerateArray())
                    {
                        series.Add(new XlsxChartSeriesSpec(
                            ReadStr(ser, "name") ?? "Series 1",
                            ReadStr(ser, "valuesFormula") ?? ReadStr(ser, "valueFormula") ?? ReadStr(ser, "formula") ?? ReadStr(ser, "values") ?? "$B$2:$B$4"));
                    }
                }
                else if ((ReadStr(ch, "valuesFormula") ?? ReadStr(ch, "valueFormula") ?? ReadStr(ch, "formula")) is { } singleValFormula)
                {
                    series.Add(new XlsxChartSeriesSpec(chTitle, singleValFormula));
                }

                if (series.Count > 0)
                    charts.Add(new XlsxChartSpec(chTitle, chKind, catFormula, series));
            }
        }

        return new XlsxSheetSpec(name, cells, charts);
    }

    private static XlsxParsedRevisionPlan ParseXlsxRevisionPlan(string title, string? content, JsonElement? operations)
    {
        var updates = new List<XlsxParsedCellUpdate>();
        var addSheets = new List<XlsxSheetSpec>();
        var upsertMarkdownSheets = new List<(XlsxSheetSpec Sheet, bool HadExplicitHeading)>();

        if (operations is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("cellUpdates", out var cuArr) && cuArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in cuArr.EnumerateArray())
                    updates.Add(ParseSingleXlsxCellUpdate(item));
            }
            else if (obj.TryGetProperty("cellEdits", out var ceArr) && ceArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ceArr.EnumerateArray())
                    updates.Add(ParseSingleXlsxCellUpdate(item));
            }
            else if (obj.TryGetProperty("edits", out var edArr) && edArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in edArr.EnumerateArray())
                    updates.Add(ParseSingleXlsxCellUpdate(item));
            }
            else if (obj.TryGetProperty("cells", out var clArr) && clArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in clArr.EnumerateArray())
                    updates.Add(ParseSingleXlsxCellUpdate(item));
            }
            else if (ReadStr(obj, "cellRef") is not null || ReadStr(obj, "cell") is not null)
            {
                updates.Add(ParseSingleXlsxCellUpdate(obj));
            }

            if (obj.TryGetProperty("addSheets", out var asArr) && asArr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var sEl in asArr.EnumerateArray())
                    addSheets.Add(ParseSingleXlsxSheet(sEl, idx++));
            }

            if ((ReadStr(obj, "markdown") ?? ReadStr(obj, "content") ?? ReadStr(obj, "appendMarkdown")) is { Length: > 0 } opMd)
            {
                content = opMd;
            }
        }

        if (!string.IsNullOrWhiteSpace(content))
        {
            if (TryBuildXlsxSheetsFromMarkdownTables(title, content, out var parsedTables))
            {
                upsertMarkdownSheets.AddRange(parsedTables);
            }
            else if (updates.Count == 0 && addSheets.Count == 0)
            {
                var wbFallback = ParseXlsxSpec(title, content, spec: null);
                foreach (var sh in wbFallback.Sheets)
                    upsertMarkdownSheets.Add((sh, false));
            }
        }

        return new XlsxParsedRevisionPlan(updates, addSheets, upsertMarkdownSheets);
    }

    private static XlsxParsedCellUpdate ParseSingleXlsxCellUpdate(JsonElement el)
    {
        string sheet = ReadStr(el, "sheetName") ?? ReadStr(el, "sheet") ?? "";
        string cellRef = ReadStr(el, "cellRef") ?? ReadStr(el, "cell") ?? "A1";
        if (cellRef.Contains('!'))
        {
            int bang = cellRef.LastIndexOf('!');
            if (string.IsNullOrEmpty(sheet))
                sheet = UnquoteExcelSheetName(cellRef[..bang]);
            cellRef = cellRef[(bang + 1)..];
        }

        string? formula = ReadStr(el, "formula");
        string? value = ReadAnyScalarAsString(el, "value");
        string? explicitDataType = ReadStr(el, "dataType");
        if (formula is null &&
            value is not null &&
            !value.StartsWith('=') &&
            string.IsNullOrEmpty(explicitDataType) &&
            IsLeadingZeroIdentifierString(value))
        {
            explicitDataType = "string";
        }

        return new XlsxParsedCellUpdate(new XlsxCellUpdateSpec(sheet, cellRef, value, formula), explicitDataType);
    }

    private static (string CleanTitle, List<PptxRichSlideModel> Slides) ParseRichPptxSlides(
        string title,
        string? content,
        JsonElement? spec)
    {
        string rawDeckTitle = spec is { ValueKind: JsonValueKind.Object } specObj && ReadStr(specObj, "title") is { Length: > 0 } st
            ? st
            : title;
        var deckTitleRuns = ParseSlideInlineRuns(rawDeckTitle);
        string cleanDeckTitle = MarkdownDocumentLayout.GetPlainText(deckTitleRuns).Trim();
        if (string.IsNullOrWhiteSpace(cleanDeckTitle))
        {
            cleanDeckTitle = string.IsNullOrWhiteSpace(rawDeckTitle) ? "Presentation" : rawDeckTitle.Trim();
            deckTitleRuns = [new MarkdownInlineRun(cleanDeckTitle)];
        }

        if (spec is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("slides", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
            {
                var slides = new List<PptxRichSlideModel>();
                foreach (var sEl in sArr.EnumerateArray())
                {
                    slides.Add(ParseSingleRichPptxSlide(sEl, slides.Count + 1));
                }

                if (slides.Count > 0)
                    return (cleanDeckTitle, slides);
            }

            if ((ReadStr(obj, "content") ?? ReadStr(obj, "markdown") ?? ReadStr(obj, "text")) is { Length: > 0 } specMd)
            {
                content = specMd;
            }
        }

        if (!string.IsNullOrWhiteSpace(content))
        {
            var mdSlides = SplitMarkdownIntoRichSlides(cleanDeckTitle, deckTitleRuns, content, out _);
            if (mdSlides.Count > 0)
                return (cleanDeckTitle, mdSlides);
        }

        var defaultSlides = new List<PptxRichSlideModel>
        {
            new(
                CleanTitle: cleanDeckTitle,
                TitleRuns: deckTitleRuns,
                BodyParagraphs:
                [
                    new PptxRichParagraphModel([new MarkdownInlineRun("Strategic summary and key milestones")], Level: 0, IsBullet: true, BulletChar: "•"),
                    new PptxRichParagraphModel([new MarkdownInlineRun("Architecture and operational readiness")], Level: 0, IsBullet: true, BulletChar: "•")
                ],
                Tables: [],
                Notes: $"Opening presenter notes for {cleanDeckTitle}."),
            new(
                CleanTitle: $"{cleanDeckTitle} — Architecture & Metrics",
                TitleRuns: [new MarkdownInlineRun($"{cleanDeckTitle} — Architecture & Metrics")],
                BodyParagraphs:
                [
                    new PptxRichParagraphModel([new MarkdownInlineRun("Isolated worker execution boundary")], Level: 0, IsBullet: true, BulletChar: "•"),
                    new PptxRichParagraphModel([new MarkdownInlineRun("Deterministic round-trip verification")], Level: 0, IsBullet: true, BulletChar: "•")
                ],
                Tables: [],
                Notes: "Walk through visual diagram asset placement.",
                Asset: new PptxPlacedAssetSpec(Name: "Architecture Diagram", Caption: cleanDeckTitle),
                BodyCx: 5_300_000L)
        };

        return (cleanDeckTitle, defaultSlides);
    }

    private static List<PptxRichSlideModel> SplitMarkdownIntoRichSlides(
        string fallbackDeckTitle,
        IReadOnlyList<MarkdownInlineRun> fallbackTitleRuns,
        string markdown,
        out bool firstSlideHadExplicitHeading)
    {
        firstSlideHadExplicitHeading = false;
        var allBlocks = MarkdownDocumentLayout.Parse(markdown, deduplicateDocumentTitle: null);
        if (allBlocks.Count == 0)
            return [];

        var slides = new List<PptxRichSlideModel>();
        IReadOnlyList<MarkdownInlineRun>? currentTitleRuns = null;
        string? currentCleanTitle = null;
        bool currentTitleFromHeading = false;
        var currentBlocks = new List<MarkdownDocumentBlock>();

        void FlushCurrentSlide()
        {
            if (currentBlocks.Count == 0 && !currentTitleFromHeading)
                return;

            var (paras, tables) = ConvertMarkdownBlocksToSlideContent(currentBlocks);
            int nextNum = slides.Count + 1;
            var resolvedRuns = currentTitleRuns is { Count: > 0 }
                ? currentTitleRuns
                : (nextNum == 1 ? fallbackTitleRuns : [new MarkdownInlineRun($"Slide {nextNum}")]);
            string resolvedTitle = !string.IsNullOrWhiteSpace(currentCleanTitle)
                ? currentCleanTitle!
                : MarkdownDocumentLayout.GetPlainText(resolvedRuns).Trim();

            slides.Add(new PptxRichSlideModel(
                CleanTitle: resolvedTitle,
                TitleRuns: resolvedRuns,
                BodyParagraphs: paras,
                Tables: tables,
                BodyCx: 10_400_000L));

            currentTitleRuns = null;
            currentCleanTitle = null;
            currentTitleFromHeading = false;
            currentBlocks = [];
        }

        foreach (var block in allBlocks)
        {
            if (block.Kind == MarkdownBlockKind.ThematicBreak)
            {
                FlushCurrentSlide();
                continue;
            }

            if (block.Kind == MarkdownBlockKind.Heading && block.HeadingLevel is 1 or 2)
            {
                string headingPlain = MarkdownDocumentLayout.GetPlainText(block.Runs).Trim();
                var headingRuns = block.Runs is { Count: > 0 } ? block.Runs : [new MarkdownInlineRun(headingPlain)];

                if (currentBlocks.Count == 0 && slides.Count == 0)
                {
                    // Leading H1 followed immediately by H2 without body: adopt H2 as Slide 1 title instead of blank cover slide
                    currentTitleRuns = headingRuns;
                    currentCleanTitle = headingPlain;
                    currentTitleFromHeading = true;
                    firstSlideHadExplicitHeading = true;
                    continue;
                }

                if (currentBlocks.Count > 0 || currentTitleFromHeading)
                {
                    FlushCurrentSlide();
                }

                currentTitleRuns = headingRuns;
                currentCleanTitle = headingPlain;
                currentTitleFromHeading = true;
                if (slides.Count == 0)
                    firstSlideHadExplicitHeading = true;
                continue;
            }

            currentBlocks.Add(block);
        }

        FlushCurrentSlide();
        return slides;
    }

    private static (List<PptxRichParagraphModel> Paragraphs, List<PptxRichTableModel> Tables) ConvertMarkdownBlocksToSlideContent(
        IReadOnlyList<MarkdownDocumentBlock> blocks)
    {
        var paras = new List<PptxRichParagraphModel>();
        var tables = new List<PptxRichTableModel>();

        foreach (var block in blocks)
        {
            switch (block.Kind)
            {
                case MarkdownBlockKind.Heading:
                {
                    if (block.Runs is { Count: > 0 })
                    {
                        paras.Add(new PptxRichParagraphModel(
                            Runs: block.Runs,
                            Level: 0,
                            IsBullet: false,
                            IsSubheading: true));
                    }
                    break;
                }

                case MarkdownBlockKind.Paragraph:
                {
                    if (block.Runs is { Count: > 0 })
                    {
                        paras.Add(new PptxRichParagraphModel(
                            Runs: block.Runs,
                            Level: 0,
                            IsBullet: false));
                    }
                    break;
                }

                case MarkdownBlockKind.List:
                {
                    if (block.ListItems is { Count: > 0 })
                    {
                        foreach (var item in block.ListItems)
                        {
                            AppendMarkdownListItemToSlideParagraphs(paras, tables, item);
                        }
                    }
                    break;
                }

                case MarkdownBlockKind.Table:
                {
                    if (block.TableRows is { Count: > 0 })
                    {
                        tables.Add(new PptxRichTableModel(
                            Alignments: block.ColumnAlignments ?? [],
                            Rows: block.TableRows));
                    }
                    break;
                }

                case MarkdownBlockKind.CodeBlock:
                {
                    string code = MarkdownDocumentLayout.GetPlainText(block.Runs);
                    foreach (string line in code.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
                    {
                        if (line.Length == 0 && paras.Count > 0 && paras[^1].IsCodeBlock)
                            continue;
                        paras.Add(new PptxRichParagraphModel(
                            Runs: [new MarkdownInlineRun(line, Code: true)],
                            Level: 0,
                            IsBullet: false,
                            IsCodeBlock: true));
                    }
                    break;
                }

                case MarkdownBlockKind.BlockQuote:
                {
                    if (block.Runs is { Count: > 0 })
                    {
                        var italicRuns = block.Runs.Select(static r => r with { Italic = true }).ToList();
                        paras.Add(new PptxRichParagraphModel(
                            Runs: italicRuns,
                            Level: 1,
                            IsBullet: false));
                    }
                    break;
                }
            }
        }

        return (paras, tables);
    }

    private static void AppendMarkdownListItemToSlideParagraphs(
        List<PptxRichParagraphModel> paras,
        List<PptxRichTableModel> tables,
        MarkdownListItemBlock item)
    {
        int lvl = Math.Clamp(item.NestingLevel, 0, 6);
        string marker = (item.MarkerText ?? "•").Trim();
        bool isSimpleBullet = marker is "•" or "–" or "-" or "*";

        if (item.Runs.Count > 0)
        {
            if (isSimpleBullet)
            {
                paras.Add(new PptxRichParagraphModel(
                    Runs: item.Runs,
                    Level: lvl,
                    IsBullet: true,
                    BulletChar: marker is "–" ? "–" : "•"));
            }
            else
            {
                var combinedRuns = new List<MarkdownInlineRun>(item.Runs.Count + 1)
                {
                    new($"{marker} ", Bold: marker[0] != '[')
                };
                combinedRuns.AddRange(item.Runs);
                paras.Add(new PptxRichParagraphModel(
                    Runs: combinedRuns,
                    Level: lvl,
                    IsBullet: false));
            }
        }

        if (item.SubBlocks is { Count: > 0 })
        {
            var (subParas, subTables) = ConvertMarkdownBlocksToSlideContent(item.SubBlocks);
            paras.AddRange(subParas);
            tables.AddRange(subTables);
        }
    }

    private static (List<PptxRichParagraphModel> Paragraphs, List<PptxRichTableModel> Tables) ConvertBulletLinesToSlideContent(
        IReadOnlyList<string> rawLines)
    {
        if (rawLines.Count == 0)
            return ([], []);

        var tableRanges = new List<(int Start, int End)>();
        int scan = 0;
        while (scan < rawLines.Count)
        {
            if (IsMarkdownPipeTableSeparator(rawLines[scan]))
            {
                int start = scan > 0 && rawLines[scan - 1] is { } prev && prev.Contains('|')
                    ? scan - 1
                    : scan;
                if (tableRanges.Count > 0 && start <= tableRanges[^1].End)
                    start = tableRanges[^1].End + 1;

                int end = scan;
                while (end + 1 < rawLines.Count &&
                       rawLines[end + 1] is { } next &&
                       !string.IsNullOrWhiteSpace(next) &&
                       next.Contains('|'))
                {
                    end++;
                }

                tableRanges.Add((start, end));
                scan = end + 1;
                continue;
            }

            scan++;
        }

        var paras = new List<PptxRichParagraphModel>(rawLines.Count);
        var tables = new List<PptxRichTableModel>();
        int rangeCursor = 0;

        for (int i = 0; i < rawLines.Count; i++)
        {
            if (rangeCursor < tableRanges.Count && i == tableRanges[rangeCursor].Start)
            {
                var (tStart, tEnd) = tableRanges[rangeCursor++];
                var tableSlice = new List<string>(tEnd - tStart + 1);
                for (int k = tStart; k <= tEnd; k++)
                {
                    if (rawLines[k] is not null)
                        tableSlice.Add(rawLines[k]);
                }

                var (parsedParas, parsedTables) = ConvertMarkdownBlocksToSlideContent(
                    MarkdownDocumentLayout.Parse(string.Join("\n", tableSlice)));
                if (parsedTables.Count > 0)
                    tables.AddRange(parsedTables);
                else
                    paras.AddRange(parsedParas);

                i = tEnd;
                continue;
            }

            string? rawLine = rawLines[i];
            if (rawLine is null)
                continue;

            int leadingSpaces = 0;
            while (leadingSpaces < rawLine.Length && (rawLine[leadingSpaces] == ' ' || rawLine[leadingSpaces] == '\t'))
                leadingSpaces += rawLine[leadingSpaces] == '\t' ? 2 : 1;

            int lvl = Math.Clamp(leadingSpaces / 2, 0, 6);
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) ||
                trimmed.StartsWith("* ", StringComparison.Ordinal) ||
                trimmed.StartsWith("+ ", StringComparison.Ordinal) ||
                trimmed.StartsWith("• ", StringComparison.Ordinal))
            {
                trimmed = trimmed[2..].TrimStart();
                paras.Add(new PptxRichParagraphModel(
                    Runs: ParseSlideInlineRuns(trimmed),
                    Level: lvl,
                    IsBullet: true,
                    BulletChar: "•"));
                continue;
            }

            if (TryMatchOrderedMarkerPrefix(trimmed, out string marker, out string remainder))
            {
                var runs = new List<MarkdownInlineRun> { new($"{marker} ", Bold: true) };
                runs.AddRange(ParseSlideInlineRuns(remainder));
                paras.Add(new PptxRichParagraphModel(Runs: runs, Level: lvl, IsBullet: false));
                continue;
            }

            paras.Add(new PptxRichParagraphModel(
                Runs: ParseSlideInlineRuns(trimmed),
                Level: lvl,
                IsBullet: true,
                BulletChar: "•"));
        }

        return (paras, tables);
    }

    private static (List<PptxRichParagraphModel> Paragraphs, List<PptxRichTableModel> Tables) ParseSlideEditBodyContent(string bodyMd)
    {
        if (string.IsNullOrWhiteSpace(bodyMd))
            return ([], []);

        string normalized = bodyMd.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        string[] lines = normalized.Split('\n');
        bool hasExplicitBlockSyntax = false;
        bool hasPipeSeparator = false;
        int nonTableLineCount = 0;

        foreach (string line in lines)
        {
            string t = line.Trim();
            if (t.Length == 0)
                continue;
            if (IsMarkdownPipeTableSeparator(t))
            {
                hasPipeSeparator = true;
                continue;
            }
            if (t.StartsWith('|'))
                continue;

            nonTableLineCount++;
            if (t.StartsWith('#') ||
                t.StartsWith("- ", StringComparison.Ordinal) ||
                t.StartsWith("* ", StringComparison.Ordinal) ||
                t.StartsWith("+ ", StringComparison.Ordinal) ||
                t.StartsWith("> ", StringComparison.Ordinal) ||
                t.StartsWith("```", StringComparison.Ordinal) ||
                TryMatchOrderedMarkerPrefix(t, out _, out _))
            {
                hasExplicitBlockSyntax = true;
            }
        }

        if (!hasExplicitBlockSyntax && (hasPipeSeparator || nonTableLineCount > 1))
        {
            return ConvertBulletLinesToSlideContent(lines);
        }

        if (hasPipeSeparator)
        {
            var separated = new List<string>(lines.Length + 4);
            for (int i = 0; i < lines.Length; i++)
            {
                bool isTableHeaderBeforeSep = i + 1 < lines.Length &&
                                              lines[i].Contains('|') &&
                                              IsMarkdownPipeTableSeparator(lines[i + 1]);
                if (isTableHeaderBeforeSep && separated.Count > 0 && !string.IsNullOrWhiteSpace(separated[^1]))
                {
                    separated.Add("");
                }

                separated.Add(lines[i]);

                bool isLastTableRow = lines[i].Contains('|') &&
                                      (i + 1 < lines.Length && !string.IsNullOrWhiteSpace(lines[i + 1]) && !lines[i + 1].Contains('|'));
                if (isLastTableRow)
                {
                    separated.Add("");
                }
            }

            normalized = string.Join("\n", separated);
        }

        return ConvertMarkdownBlocksToSlideContent(MarkdownDocumentLayout.Parse(normalized));
    }

    private static bool IsMarkdownPipeTableSeparator(string? line)
    {
        if (string.IsNullOrWhiteSpace(line) || !line.Contains('|') || !line.Contains("---", StringComparison.Ordinal))
            return false;

        string trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith('|'))
            trimmed = trimmed[..^1];

        string[] cols = trimmed.Split('|');
        if (cols.Length == 0)
            return false;

        foreach (string rawCol in cols)
        {
            string col = rawCol.Trim();
            if (col.Length < 3)
                return false;
            int start = col[0] == ':' ? 1 : 0;
            int end = col[^1] == ':' ? col.Length - 1 : col.Length;
            if (end - start < 3)
                return false;
            for (int i = start; i < end; i++)
            {
                if (col[i] != '-')
                    return false;
            }
        }

        return true;
    }

    private static bool TryMatchOrderedMarkerPrefix(string trimmed, out string marker, out string remainder)
    {
        marker = "";
        remainder = "";
        int i = 0;
        if (i < trimmed.Length && char.IsAsciiDigit(trimmed[i]))
        {
            while (i < trimmed.Length && i < 4 && char.IsAsciiDigit(trimmed[i]))
                i++;
        }
        else if (trimmed.Length >= 3 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] is '.' or ')')
        {
            i = 1;
        }
        else
        {
            return false;
        }

        if (i >= trimmed.Length || trimmed[i] is not ('.' or ')') || i + 1 >= trimmed.Length || !char.IsWhiteSpace(trimmed[i + 1]))
            return false;

        marker = trimmed[..i] + ".";
        remainder = trimmed[(i + 1)..].TrimStart();
        return remainder.Length > 0;
    }

    private static IReadOnlyList<MarkdownInlineRun> ParseSlideInlineRuns(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [new MarkdownInlineRun("")];

        if (ContainsMarkdownInlineMarkers(text))
        {
            var parsed = MarkdownDocumentLayout.ParseInlines(text);
            if (parsed.Count > 0)
                return parsed;
        }

        return [new MarkdownInlineRun(text)];
    }

    private static PptxRichSlideModel ParseSingleRichPptxSlide(JsonElement sEl, int slideNum)
    {
        string rawTitle = ReadStr(sEl, "title") ?? $"Slide {slideNum}";
        var titleRuns = ParseSlideInlineRuns(rawTitle);
        string cleanTitle = MarkdownDocumentLayout.GetPlainText(titleRuns).Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle))
            cleanTitle = $"Slide {slideNum}";

        List<PptxRichParagraphModel> bodyParas;
        List<PptxRichTableModel> tables;

        var rawBullets = ReadStringArray(sEl, "bullets");
        if (rawBullets.Count > 0)
        {
            (bodyParas, tables) = ConvertBulletLinesToSlideContent(rawBullets);
        }
        else if ((ReadStr(sEl, "bodyText") ?? ReadStr(sEl, "body") ?? ReadStr(sEl, "content") ?? ReadStr(sEl, "markdown")) is { Length: > 0 } bodyMd)
        {
            (bodyParas, tables) = ConvertMarkdownBlocksToSlideContent(MarkdownDocumentLayout.Parse(bodyMd));
        }
        else
        {
            bodyParas = [];
            tables = [];
        }

        if (sEl.TryGetProperty("table", out var tblObj) && tblObj.ValueKind == JsonValueKind.Object)
        {
            if (TryParseJsonSlideTable(tblObj, out var parsedTbl))
                tables.Add(parsedTbl);
        }

        if (sEl.TryGetProperty("tables", out var tblArr) && tblArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var tItem in tblArr.EnumerateArray())
            {
                if (TryParseJsonSlideTable(tItem, out var parsedTbl))
                    tables.Add(parsedTbl);
            }
        }

        string? notes = ReadStr(sEl, "notes");
        PptxPlacedAssetSpec? asset = null;
        if (sEl.TryGetProperty("asset", out var aEl) && aEl.ValueKind == JsonValueKind.Object)
        {
            asset = ParsePlacedAsset(aEl);
        }
        else if (sEl.TryGetProperty("pictures", out var picArr) && picArr.ValueKind == JsonValueKind.Array && picArr.GetArrayLength() > 0)
        {
            asset = ParsePlacedAsset(picArr[0]);
        }
        else if (ReadStr(sEl, "imageBytesBase64") is { Length: > 0 } || ReadStr(sEl, "imageBase64") is { Length: > 0 })
        {
            asset = ParsePlacedAsset(sEl);
        }
        else if (ReadBool(sEl, "includeDiagram") || ReadBool(sEl, "includeAsset"))
        {
            asset = new PptxPlacedAssetSpec(Name: $"{cleanTitle} Diagram", Caption: cleanTitle);
        }

        long tx = ReadLong(sEl, "titleX") ?? 685_800L;
        long ty = ReadLong(sEl, "titleY") ?? 457_200L;
        long tcx = ReadLong(sEl, "titleCx") ?? 10_820_400L;
        long tcy = ReadLong(sEl, "titleCy") ?? 914_400L;
        long bx = ReadLong(sEl, "bodyX") ?? 685_800L;
        long by = ReadLong(sEl, "bodyY") ?? 1_600_000L;
        long bcx = ReadLong(sEl, "bodyCx") ?? (asset is not null ? 5_300_000L : 10_400_000L);
        long bcy = ReadLong(sEl, "bodyCy") ?? 4_500_000L;

        return new PptxRichSlideModel(cleanTitle, titleRuns, bodyParas, tables, notes, asset, tx, ty, tcx, tcy, bx, by, bcx, bcy);
    }

    private static bool TryParseJsonSlideTable(JsonElement tblEl, out PptxRichTableModel tableModel)
    {
        tableModel = default!;
        if (tblEl.ValueKind != JsonValueKind.Object)
            return false;

        var headers = ReadStringArray(tblEl, "headers");
        var rows = ReadStringMatrix(tblEl, "rows");
        int colCount = Math.Max(headers.Count, rows.Select(static r => r.Count).DefaultIfEmpty(0).Max());
        if (colCount <= 0)
            return false;

        var builtRows = new List<MarkdownTableRowModel>();
        if (headers.Count > 0)
        {
            var hCells = new List<MarkdownTableCellModel>(colCount);
            for (int c = 0; c < colCount; c++)
            {
                string raw = c < headers.Count ? headers[c] : "";
                hCells.Add(new MarkdownTableCellModel(ParseSlideInlineRuns(raw), IsHeader: true));
            }
            builtRows.Add(new MarkdownTableRowModel(hCells, IsHeader: true));
        }

        foreach (var r in rows)
        {
            var dCells = new List<MarkdownTableCellModel>(colCount);
            for (int c = 0; c < colCount; c++)
            {
                string raw = c < r.Count ? r[c] : "";
                dCells.Add(new MarkdownTableCellModel(ParseSlideInlineRuns(raw), IsHeader: false));
            }
            builtRows.Add(new MarkdownTableRowModel(dCells, IsHeader: false));
        }

        var alignments = Enumerable.Repeat(MarkdownTableColumnAlignment.Left, colCount).ToList();
        tableModel = new PptxRichTableModel(alignments, builtRows);
        return builtRows.Count > 0;
    }

    private static PptxPlacedAssetSpec ParsePlacedAsset(JsonElement aEl) => new(
        Name: ReadStr(aEl, "name") ?? "Diagram",
        ImageBase64: ReadStr(aEl, "imageBase64") ?? ReadStr(aEl, "pngBase64") ?? ReadStr(aEl, "dataBase64") ?? ReadStr(aEl, "imageBytesBase64"),
        ContentType: ReadStr(aEl, "contentType") ?? "image/png",
        Caption: ReadStr(aEl, "caption"),
        OffsetX: ReadLong(aEl, "offsetX") ?? ReadLong(aEl, "x") ?? 6_400_000L,
        OffsetY: ReadLong(aEl, "offsetY") ?? ReadLong(aEl, "y") ?? 1_600_000L,
        ExtCx: ReadLong(aEl, "extCx") ?? ReadLong(aEl, "cx") ?? 4_900_000L,
        ExtCy: ReadLong(aEl, "extCy") ?? ReadLong(aEl, "cy") ?? 3_600_000L);

    private static PptxRichRevisionPlan ParseRichPptxRevisionPlan(string title, string? content, JsonElement? operations)
    {
        var edits = new List<PptxRichSlideEditModel>();
        var appends = new List<PptxRichSlideModel>();

        var deckTitleRuns = ParseSlideInlineRuns(title);
        string cleanDeckTitle = MarkdownDocumentLayout.GetPlainText(deckTitleRuns).Trim();
        if (string.IsNullOrWhiteSpace(cleanDeckTitle))
            cleanDeckTitle = "Presentation";

        if (operations is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("slideEdits", out var seArr) && seArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in seArr.EnumerateArray())
                    edits.Add(ParseSingleRichPptxSlideEdit(item));
            }
            else if (ReadInt(obj, "slideNumber") is not null || ReadStr(obj, "anchorRef") is not null)
            {
                edits.Add(ParseSingleRichPptxSlideEdit(obj));
            }

            if (obj.TryGetProperty("appendSlides", out var apArr) && apArr.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (var sEl in apArr.EnumerateArray())
                    appends.Add(ParseSingleRichPptxSlide(sEl, idx++));
            }

            if ((ReadStr(obj, "appendMarkdown") ?? ReadStr(obj, "appendContent")) is { Length: > 0 } appendMd)
            {
                appends.AddRange(SplitMarkdownIntoRichSlides(cleanDeckTitle, deckTitleRuns, appendMd, out _));
            }

            if ((ReadStr(obj, "markdown") ?? ReadStr(obj, "content")) is { Length: > 0 } opMd &&
                edits.Count == 0 && appends.Count == 0)
            {
                content = opMd;
            }
        }

        if (edits.Count == 0 && appends.Count == 0 && !string.IsNullOrWhiteSpace(content))
        {
            var parsedSlides = SplitMarkdownIntoRichSlides(cleanDeckTitle, deckTitleRuns, content, out bool hadFirstHeading);
            if (parsedSlides.Count > 0)
            {
                var first = parsedSlides[0];
                edits.Add(new PptxRichSlideEditModel(
                    SlideNumber: 1,
                    NewTitleRuns: hadFirstHeading ? first.TitleRuns : null,
                    NewBodyParagraphs: first.BodyParagraphs,
                    NewTables: first.Tables));

                for (int i = 1; i < parsedSlides.Count; i++)
                    appends.Add(parsedSlides[i]);
            }
        }

        return new PptxRichRevisionPlan(edits, appends);
    }

    private static PptxRichSlideEditModel ParseSingleRichPptxSlideEdit(JsonElement el)
    {
        int slideNum = ReadInt(el, "slideNumber") ?? ReadInt(el, "slide") ?? 0;
        if (slideNum <= 0 && ReadStr(el, "anchorRef") is { } anchor)
        {
            string digits = new string(anchor.Where(char.IsAsciiDigit).ToArray());
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                slideNum = parsed;
        }

        if (slideNum <= 0)
            slideNum = 1;

        IReadOnlyList<MarkdownInlineRun>? newTitleRuns = null;
        if ((ReadStr(el, "newTitle") ?? ReadStr(el, "title")) is { } rawNewTitle)
        {
            newTitleRuns = ParseSlideInlineRuns(rawNewTitle);
        }

        List<PptxRichParagraphModel>? newParas = null;
        List<PptxRichTableModel>? newTables = null;

        if (el.TryGetProperty("newBullets", out _) || el.TryGetProperty("bullets", out _))
        {
            var rawBullets = el.TryGetProperty("newBullets", out _)
                ? ReadStringArray(el, "newBullets")
                : ReadStringArray(el, "bullets");
            (newParas, newTables) = ConvertBulletLinesToSlideContent(rawBullets);
        }
        else if ((ReadStr(el, "newBodyText") ?? ReadStr(el, "bodyText") ?? ReadStr(el, "body") ?? ReadStr(el, "markdown")) is { } bodyMd)
        {
            (newParas, newTables) = ParseSlideEditBodyContent(bodyMd);
        }

        if (el.TryGetProperty("table", out var tblObj) && TryParseJsonSlideTable(tblObj, out var explicitTbl))
        {
            newTables ??= [];
            newTables.Add(explicitTbl);
        }

        PptxPlacedAssetSpec? asset = null;
        if (el.TryGetProperty("newAsset", out var na) && na.ValueKind == JsonValueKind.Object)
            asset = ParsePlacedAsset(na);
        else if (el.TryGetProperty("asset", out var a) && a.ValueKind == JsonValueKind.Object)
            asset = ParsePlacedAsset(a);

        return new PptxRichSlideEditModel(
            SlideNumber: slideNum,
            NewTitleRuns: newTitleRuns,
            NewBodyParagraphs: newParas,
            NewTables: newTables,
            NewNotes: ReadStr(el, "newNotes") ?? ReadStr(el, "notes"),
            NewAsset: asset);
    }

    // ==================== Shared Primitive Helpers ====================

    internal static bool IsLeadingZeroIdentifierString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        return trimmed.Length > 1 && trimmed[0] == '0' && char.IsAsciiDigit(trimmed[1]);
    }

    private static void RegisterSheetNameMapping(
        Dictionary<string, string> remap,
        string? rawName,
        string sanitizedBase,
        string finalUniqueName)
    {
        remap[finalUniqueName] = finalUniqueName;
        if (!string.IsNullOrWhiteSpace(rawName))
        {
            string trimmedRaw = rawName.Trim();
            remap.TryAdd(trimmedRaw, finalUniqueName);
            string unquotedRaw = UnquoteExcelSheetName(trimmedRaw);
            if (unquotedRaw.Length > 0)
                remap.TryAdd(unquotedRaw, finalUniqueName);
            if (ContainsMarkdownInlineMarkers(trimmedRaw))
            {
                string stripped = MarkdownDocumentLayout.StripMarkdownInlineFormatting(trimmedRaw);
                if (stripped.Length > 0)
                    remap.TryAdd(stripped, finalUniqueName);
            }
        }

        if (!string.IsNullOrWhiteSpace(sanitizedBase))
        {
            remap.TryAdd(sanitizedBase, finalUniqueName);
        }
    }

    private static string ResolveWorkbookSheetName(
        string candidateSheet,
        string defaultSheetName,
        Dictionary<string, Dictionary<string, XlsxMutableCell>>? workbookCells,
        IReadOnlyDictionary<string, string>? sheetNameRemap)
    {
        string clean = UnquoteExcelSheetName(candidateSheet);
        if (string.IsNullOrWhiteSpace(clean))
            return defaultSheetName;

        if (workbookCells is not null)
        {
            foreach (string existingKey in workbookCells.Keys)
            {
                if (string.Equals(existingKey, clean, StringComparison.OrdinalIgnoreCase))
                    return existingKey;
            }
        }

        if (sheetNameRemap is not null && sheetNameRemap.TryGetValue(clean, out string? mapped))
            return mapped;

        string sanitized = SanitizeSheetName(clean, 1);
        if (sheetNameRemap is not null && sheetNameRemap.TryGetValue(sanitized, out string? mappedSanitized))
            return mappedSanitized;

        if (workbookCells is not null)
        {
            foreach (string existingKey in workbookCells.Keys)
            {
                if (string.Equals(existingKey, sanitized, StringComparison.OrdinalIgnoreCase))
                    return existingKey;
            }
        }

        if (string.Equals(sanitized, defaultSheetName, StringComparison.OrdinalIgnoreCase))
            return defaultSheetName;

        return clean;
    }

    private static string UnquoteExcelSheetName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string s = raw.Trim();
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'')
            return s[1..^1].Replace("''", "'", StringComparison.Ordinal);
        return s.Trim('\'').Replace("''", "'", StringComparison.Ordinal);
    }

    private static string FormatExcelSheetReferencePrefix(string sheetName)
    {
        if (!NeedsExcelSheetQuotes(sheetName))
            return sheetName;
        return $"'{sheetName.Replace("'", "''", StringComparison.Ordinal)}'";
    }

    private static bool NeedsExcelSheetQuotes(string sheetName)
    {
        if (string.IsNullOrWhiteSpace(sheetName))
            return true;
        if (char.IsAsciiDigit(sheetName[0]) || sheetName[0] == '.' || sheetName[^1] == '.')
            return true;
        if (string.Equals(sheetName, "TRUE", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(sheetName, "FALSE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (char ch in sheetName)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.'))
                return true;
        }

        return false;
    }

    private static void RewriteWorkbookFormulaSheetReferences(
        Dictionary<string, Dictionary<string, XlsxMutableCell>> mutableSheets,
        IReadOnlyDictionary<string, string> sheetNameRemap)
    {
        foreach (var (ownerSheet, cellMap) in mutableSheets)
        {
            foreach (var cell in cellMap.Values)
            {
                if (!string.IsNullOrEmpty(cell.Formula) && cell.Formula.Contains('!'))
                {
                    cell.Formula = RewriteSingleFormulaSheetReferences(cell.Formula, ownerSheet, mutableSheets, sheetNameRemap);
                }
            }
        }
    }

    private static string RewriteSingleFormulaSheetReferences(
        string formula,
        string ownerSheet,
        Dictionary<string, Dictionary<string, XlsxMutableCell>> mutableSheets,
        IReadOnlyDictionary<string, string> sheetNameRemap)
    {
        int firstBang = formula.IndexOf('!');
        if (firstBang > 0 && firstBang == formula.LastIndexOf('!'))
        {
            string candidatePrefix = formula[..firstBang];
            if (candidatePrefix.IndexOfAny(['(', ')', '"', '=', '<', '>', ',', '+', '*', '/']) < 0)
            {
                string unquoted = UnquoteExcelSheetName(candidatePrefix);
                if (sheetNameRemap.ContainsKey(unquoted) || mutableSheets.ContainsKey(SanitizeSheetName(unquoted, 1)))
                {
                    string resolved = ResolveWorkbookSheetName(unquoted, ownerSheet, mutableSheets, sheetNameRemap);
                    return $"{FormatExcelSheetReferencePrefix(resolved)}!{formula[(firstBang + 1)..]}";
                }
            }
        }

        var sb = new StringBuilder(formula.Length + 8);
        int i = 0;
        while (i < formula.Length)
        {
            char ch = formula[i];
            if (ch == '"')
            {
                int startStr = i++;
                while (i < formula.Length)
                {
                    if (formula[i] == '"')
                    {
                        i++;
                        if (i < formula.Length && formula[i] == '"')
                            i++;
                        else
                            break;
                    }
                    else
                    {
                        i++;
                    }
                }

                sb.Append(formula, startStr, i - startStr);
                continue;
            }

            if (ch == '\'')
            {
                int quoteStart = i++;
                var nameSb = new StringBuilder();
                bool closed = false;
                while (i < formula.Length)
                {
                    if (formula[i] == '\'')
                    {
                        if (i + 1 < formula.Length && formula[i + 1] == '\'')
                        {
                            nameSb.Append('\'');
                            i += 2;
                        }
                        else
                        {
                            i++;
                            closed = true;
                            break;
                        }
                    }
                    else
                    {
                        nameSb.Append(formula[i++]);
                    }
                }

                if (closed && i < formula.Length && formula[i] == '!')
                {
                    i++; // consume '!'
                    string resolved = ResolveWorkbookSheetName(nameSb.ToString(), ownerSheet, mutableSheets, sheetNameRemap);
                    sb.Append(FormatExcelSheetReferencePrefix(resolved)).Append('!');
                    continue;
                }

                sb.Append(formula, quoteStart, i - quoteStart);
                continue;
            }

            if (char.IsAsciiLetter(ch) || ch == '_')
            {
                int tokStart = i;
                while (i < formula.Length && (char.IsAsciiLetterOrDigit(formula[i]) || formula[i] is '_' or '.'))
                    i++;

                if (i < formula.Length && formula[i] == '!')
                {
                    string rawTok = formula[tokStart..i];
                    i++; // consume '!'
                    string resolved = ResolveWorkbookSheetName(rawTok, ownerSheet, mutableSheets, sheetNameRemap);
                    sb.Append(FormatExcelSheetReferencePrefix(resolved)).Append('!');
                    continue;
                }

                sb.Append(formula, tokStart, i - tokStart);
                continue;
            }

            sb.Append(ch);
            i++;
        }

        return sb.ToString();
    }

    private static string SanitizeSheetName(string? rawName, int fallbackIndex)
    {
        string stripped = ContainsMarkdownInlineMarkers(rawName)
            ? MarkdownDocumentLayout.StripMarkdownInlineFormatting(rawName)
            : (rawName ?? "");
        string cleaned = string.IsNullOrWhiteSpace(stripped) ? $"Sheet{fallbackIndex}" : stripped.Trim();
        foreach (char bad in new[] { '\\', '/', '?', '*', '[', ']', ':' })
            cleaned = cleaned.Replace(bad.ToString(), "-", StringComparison.Ordinal);
        cleaned = cleaned.Trim('\'', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = $"Sheet{fallbackIndex}";
        return cleaned.Length <= 31 ? cleaned : cleaned[..31].TrimEnd('\'', ' ');
    }

    private static string EnsureUniqueSheetName(string candidate, HashSet<string> usedNames)
    {
        if (usedNames.Add(candidate))
            return candidate;

        int suffixNum = 2;
        while (true)
        {
            string suffix = $" ({suffixNum})";
            int maxStem = Math.Max(1, 31 - suffix.Length);
            string stem = candidate.Length > maxStem ? candidate[..maxStem].TrimEnd('\'', ' ') : candidate;
            string attempt = stem + suffix;
            if (usedNames.Add(attempt))
                return attempt;
            suffixNum++;
        }
    }

    private static string NormalizeCellReference(string rawRef)
    {
        string clean = (rawRef ?? "A1").Trim().Replace("$", "", StringComparison.Ordinal).ToUpperInvariant();
        return clean.Length == 0 ? "A1" : clean;
    }

    private static string? CleanFormula(string? rawFormula)
    {
        if (string.IsNullOrWhiteSpace(rawFormula))
            return null;
        string trimmed = rawFormula.Trim();
        return trimmed.StartsWith('=') ? trimmed[1..].Trim() : trimmed;
    }

    private static string? ReadStr(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    private static string? ReadAnyScalarAsString(JsonElement obj, string prop)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(prop, out var p))
            return null;
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Number => p.GetRawText(),
            JsonValueKind.True => "TRUE",
            JsonValueKind.False => "FALSE",
            _ => null
        };
    }

    private static bool ReadBool(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.True;

    private static int? ReadInt(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int v)
            ? v
            : null;

    private static long? ReadLong(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt64(out long v)
            ? v
            : null;

    private static double? ReadDouble(JsonElement obj, string prop) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double v)
            ? v
            : null;

    private static List<string> ReadStringArray(JsonElement obj, string prop)
    {
        var list = new List<string>();
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in arr.EnumerateArray())
                list.Add(el.ValueKind == JsonValueKind.String ? el.GetString() ?? "" : el.GetRawText());
        }

        return list;
    }

    private static List<IReadOnlyList<string>> ReadStringMatrix(JsonElement obj, string prop)
    {
        var rows = new List<IReadOnlyList<string>>();
        if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in arr.EnumerateArray())
            {
                if (r.ValueKind == JsonValueKind.Array)
                {
                    rows.Add(r.EnumerateArray()
                        .Select(static c => c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : c.GetRawText())
                        .ToList());
                }
            }
        }

        return rows;
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..(max - 1)] + "…";
}

// ==================== Deterministic Spreadsheet Formula DAG Evaluator ====================

public sealed class XlsxMutableCell(string cellRef, string? rawValue, string? formula, string? explicitDataType, bool isHeader = false)
{
    public string CellRef { get; } = cellRef;
    public string? RawValue { get; set; } = rawValue;
    public string? Formula { get; set; } = formula;
    public string? ExplicitDataType { get; } = explicitDataType;
    public bool IsHeader { get; set; } = isHeader;
    public uint? PreservedStyleIndex { get; set; }
    public string? EvaluatedDisplay { get; set; }
}

public static class XlsxFormulaEvaluator
{
    private enum EvalState
    {
        Unvisited,
        Visiting,
        Visited
    }

    public readonly record struct EvalValue(double? Number, string Text, bool? Bool, string? Error = null)
    {
        public static EvalValue FromNumber(double n) =>
            double.IsNaN(n) || double.IsInfinity(n)
                ? new(null, "#NUM!", null, "#NUM!")
                : new(n, n.ToString("G15", CultureInfo.InvariantCulture), null);

        public static EvalValue FromText(string s) => new(null, s ?? "", null);

        public static EvalValue FromBool(bool b) => new(b ? 1.0 : 0.0, b ? "TRUE" : "FALSE", b);

        public static EvalValue FromError(string err) => new(null, err, null, err);

        public double AsNumber()
        {
            if (Number.HasValue) return Number.Value;
            if (Bool.HasValue) return Bool.Value ? 1.0 : 0.0;
            if (double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                return parsed;
            return 0.0;
        }

        public bool AsBool()
        {
            if (Bool.HasValue) return Bool.Value;
            if (Number.HasValue) return Math.Abs(Number.Value) > double.Epsilon;
            return string.Equals(Text, "TRUE", StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void EvaluateWorkbook(Dictionary<string, Dictionary<string, XlsxMutableCell>> sheets)
    {
        var states = new Dictionary<string, EvalState>(StringComparer.OrdinalIgnoreCase);
        var cache = new Dictionary<string, EvalValue>(StringComparer.OrdinalIgnoreCase);

        foreach (var (sheetName, cells) in sheets)
        {
            foreach (string cellRef in cells.Keys.ToList())
            {
                var val = EvaluateCell(sheetName, cellRef, sheets, states, cache);
                cells[cellRef].EvaluatedDisplay = val.Text;
                cells[cellRef].RawValue = val.Text;
            }
        }
    }

    public static bool ValuesEquivalent(string left, string right)
    {
        if (!OpenXmlArtifactEngine.IsLeadingZeroIdentifierString(left) &&
            !OpenXmlArtifactEngine.IsLeadingZeroIdentifierString(right) &&
            double.TryParse(left, NumberStyles.Float, CultureInfo.InvariantCulture, out double dl) &&
            double.TryParse(right, NumberStyles.Float, CultureInfo.InvariantCulture, out double dr))
        {
            return Math.Abs(dl - dr) <= 1e-6 * Math.Max(1.0, Math.Abs(dr));
        }

        return string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidRangeReference(
        string formula,
        string defaultSheet,
        Dictionary<string, Dictionary<string, XlsxMutableCell>> workbook)
    {
        var (sheetName, startCell, endCell) = SplitQualifiedRange(formula, defaultSheet);
        if (!workbook.TryGetValue(sheetName, out var sheetCells))
            return false;

        var (c1, r1) = ParseCellCoordinates(startCell);
        var (c2, r2) = ParseCellCoordinates(endCell);
        if (c1 <= 0 || r1 <= 0 || c2 < c1 || r2 < r1)
            return false;

        for (int r = r1; r <= r2; r++)
        {
            for (int c = c1; c <= c2; c++)
            {
                string refKey = $"{ColumnIndexToLetters(c)}{r}";
                if (sheetCells.ContainsKey(refKey))
                    return true;
            }
        }

        return false;
    }

    public static List<string> ResolveRangeStrings(
        string formula,
        string defaultSheet,
        Dictionary<string, Dictionary<string, XlsxMutableCell>> workbook)
    {
        var list = new List<string>();
        var (sheetName, startCell, endCell) = SplitQualifiedRange(formula, defaultSheet);
        if (!workbook.TryGetValue(sheetName, out var sheetCells))
            return list;

        var (c1, r1) = ParseCellCoordinates(startCell);
        var (c2, r2) = ParseCellCoordinates(endCell);
        for (int r = r1; r <= r2; r++)
        {
            for (int c = c1; c <= c2; c++)
            {
                string key = $"{ColumnIndexToLetters(c)}{r}";
                list.Add(sheetCells.TryGetValue(key, out var mc) ? (mc.EvaluatedDisplay ?? mc.RawValue ?? "") : "");
            }
        }

        return list;
    }

    public static List<double> ResolveRangeDoubles(
        string formula,
        string defaultSheet,
        Dictionary<string, Dictionary<string, XlsxMutableCell>> workbook)
    {
        var list = new List<double>();
        var (sheetName, startCell, endCell) = SplitQualifiedRange(formula, defaultSheet);
        if (!workbook.TryGetValue(sheetName, out var sheetCells))
            return list;

        var (c1, r1) = ParseCellCoordinates(startCell);
        var (c2, r2) = ParseCellCoordinates(endCell);
        for (int r = r1; r <= r2; r++)
        {
            for (int c = c1; c <= c2; c++)
            {
                string key = $"{ColumnIndexToLetters(c)}{r}";
                string raw = sheetCells.TryGetValue(key, out var mc) ? (mc.EvaluatedDisplay ?? mc.RawValue ?? "0") : "0";
                list.Add(double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0.0);
            }
        }

        return list;
    }

    public static (int Col, int Row) ParseCellCoordinates(string cellRef)
    {
        if (string.IsNullOrWhiteSpace(cellRef))
            return (0, 0);

        int col = 0;
        int row = 0;
        foreach (char ch in cellRef)
        {
            if (ch == '$') continue;
            if (char.IsAsciiLetter(ch))
                col = (col * 26) + (char.ToUpperInvariant(ch) - 'A' + 1);
            else if (char.IsAsciiDigit(ch))
                row = (row * 10) + (ch - '0');
        }

        return (col, row);
    }

    public static string ColumnIndexToLetters(int columnIndex1Based)
    {
        int col = Math.Max(1, columnIndex1Based);
        var chars = new Stack<char>();
        while (col > 0)
        {
            int rem = (col - 1) % 26;
            chars.Push((char)('A' + rem));
            col = (col - 1) / 26;
        }

        return new string(chars.ToArray());
    }

    private static EvalValue EvaluateCell(
        string sheetName,
        string cellRef,
        Dictionary<string, Dictionary<string, XlsxMutableCell>> sheets,
        Dictionary<string, EvalState> states,
        Dictionary<string, EvalValue> cache)
    {
        string normRef = cellRef.Replace("$", "", StringComparison.Ordinal).ToUpperInvariant();
        string fullKey = $"{sheetName}!{normRef}";

        if (cache.TryGetValue(fullKey, out var cached))
            return cached;

        if (!sheets.TryGetValue(sheetName, out var cellMap))
            return EvalValue.FromError("#REF!");

        if (!cellMap.TryGetValue(normRef, out var cell))
            return EvalValue.FromNumber(0.0);

        if (states.TryGetValue(fullKey, out var state) && state == EvalState.Visiting)
            return EvalValue.FromError("#CYCLE!");

        states[fullKey] = EvalState.Visiting;
        EvalValue result;

        if (!string.IsNullOrWhiteSpace(cell.Formula))
        {
            var parser = new FormulaParser(cell.Formula, sheetName, sheets, states, cache);
            result = parser.ParseExpression();
        }
        else if (string.IsNullOrEmpty(cell.RawValue))
        {
            result = EvalValue.FromText("");
        }
        else if (!string.Equals(cell.ExplicitDataType, "string", StringComparison.OrdinalIgnoreCase) &&
                 !OpenXmlArtifactEngine.IsLeadingZeroIdentifierString(cell.RawValue) &&
                 double.TryParse(cell.RawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
        {
            result = EvalValue.FromNumber(d);
        }
        else if (string.Equals(cell.RawValue, "TRUE", StringComparison.OrdinalIgnoreCase))
        {
            result = EvalValue.FromBool(true);
        }
        else if (string.Equals(cell.RawValue, "FALSE", StringComparison.OrdinalIgnoreCase))
        {
            result = EvalValue.FromBool(false);
        }
        else
        {
            result = EvalValue.FromText(cell.RawValue);
        }

        states[fullKey] = EvalState.Visited;
        cache[fullKey] = result;
        return result;
    }

    private static (string Sheet, string StartCell, string EndCell) SplitQualifiedRange(string formula, string defaultSheet)
    {
        string clean = (formula ?? "").Trim();
        if (clean.StartsWith('=')) clean = clean[1..].Trim();

        string sheet = defaultSheet;
        string rangePart = clean;
        int bang = clean.LastIndexOf('!');
        if (bang > 0)
        {
            sheet = clean[..bang].Trim().Trim('\'').Replace("''", "'", StringComparison.Ordinal);
            rangePart = clean[(bang + 1)..].Trim();
        }

        string[] parts = rangePart.Split(':', StringSplitOptions.RemoveEmptyEntries);
        string start = (parts.Length > 0 ? parts[0] : "A1").Replace("$", "", StringComparison.Ordinal).ToUpperInvariant();
        string end = (parts.Length > 1 ? parts[1] : start).Replace("$", "", StringComparison.Ordinal).ToUpperInvariant();
        return (sheet, start, end);
    }

    private sealed class FormulaParser
    {
        private readonly string _src;
        private readonly string _currentSheet;
        private readonly Dictionary<string, Dictionary<string, XlsxMutableCell>> _sheets;
        private readonly Dictionary<string, EvalState> _states;
        private readonly Dictionary<string, EvalValue> _cache;
        private int _pos;

        public FormulaParser(
            string src,
            string currentSheet,
            Dictionary<string, Dictionary<string, XlsxMutableCell>> sheets,
            Dictionary<string, EvalState> states,
            Dictionary<string, EvalValue> cache)
        {
            _src = src.TrimStart('=');
            _currentSheet = currentSheet;
            _sheets = sheets;
            _states = states;
            _cache = cache;
        }

        public EvalValue ParseExpression() => ParseComparison();

        private EvalValue ParseComparison()
        {
            var left = ParseConcat();
            SkipWs();
            while (_pos < _src.Length)
            {
                string? op = TryMatchComparisonOp();
                if (op is null) break;
                var right = ParseConcat();
                if (left.Error is not null) return left;
                if (right.Error is not null) return right;

                int cmp = left.Number.HasValue && right.Number.HasValue
                    ? left.Number.Value.CompareTo(right.Number.Value)
                    : string.Compare(left.Text, right.Text, StringComparison.OrdinalIgnoreCase);

                bool res = op switch
                {
                    "=" => cmp == 0,
                    "<>" => cmp != 0,
                    "<" => cmp < 0,
                    "<=" => cmp <= 0,
                    ">" => cmp > 0,
                    ">=" => cmp >= 0,
                    _ => false
                };
                left = EvalValue.FromBool(res);
                SkipWs();
            }

            return left;
        }

        private EvalValue ParseConcat()
        {
            var left = ParseAdditive();
            SkipWs();
            while (_pos < _src.Length && _src[_pos] == '&')
            {
                _pos++;
                var right = ParseAdditive();
                if (left.Error is not null) return left;
                if (right.Error is not null) return right;
                left = EvalValue.FromText(left.Text + right.Text);
                SkipWs();
            }

            return left;
        }

        private EvalValue ParseAdditive()
        {
            var left = ParseMultiplicative();
            SkipWs();
            while (_pos < _src.Length && (_src[_pos] == '+' || _src[_pos] == '-'))
            {
                char op = _src[_pos++];
                var right = ParseMultiplicative();
                if (left.Error is not null) return left;
                if (right.Error is not null) return right;
                double a = left.AsNumber();
                double b = right.AsNumber();
                left = EvalValue.FromNumber(op == '+' ? a + b : a - b);
                SkipWs();
            }

            return left;
        }

        private EvalValue ParseMultiplicative()
        {
            var left = ParsePower();
            SkipWs();
            while (_pos < _src.Length && (_src[_pos] == '*' || _src[_pos] == '/'))
            {
                char op = _src[_pos++];
                var right = ParsePower();
                if (left.Error is not null) return left;
                if (right.Error is not null) return right;
                double a = left.AsNumber();
                double b = right.AsNumber();
                if (op == '/' && Math.Abs(b) < 1e-15)
                    return EvalValue.FromError("#DIV/0!");
                left = EvalValue.FromNumber(op == '*' ? a * b : a / b);
                SkipWs();
            }

            return left;
        }

        private EvalValue ParsePower()
        {
            var left = ParseUnary();
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '^')
            {
                _pos++;
                var right = ParsePower();
                if (left.Error is not null) return left;
                if (right.Error is not null) return right;
                return EvalValue.FromNumber(Math.Pow(left.AsNumber(), right.AsNumber()));
            }

            return left;
        }

        private EvalValue ParseUnary()
        {
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '-')
            {
                _pos++;
                var inner = ParseUnary();
                return inner.Error is not null ? inner : EvalValue.FromNumber(-inner.AsNumber());
            }

            if (_pos < _src.Length && _src[_pos] == '+')
            {
                _pos++;
                return ParseUnary();
            }

            return ParsePrimary();
        }

        private EvalValue ParsePrimary()
        {
            SkipWs();
            if (_pos >= _src.Length)
                return EvalValue.FromNumber(0);

            if (_src[_pos] == '(')
            {
                _pos++;
                var inner = ParseExpression();
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == ')')
                    _pos++;
                return inner;
            }

            if (_src[_pos] == '"')
            {
                _pos++;
                var sb = new StringBuilder();
                while (_pos < _src.Length)
                {
                    if (_src[_pos] == '"')
                    {
                        if (_pos + 1 < _src.Length && _src[_pos + 1] == '"')
                        {
                            sb.Append('"');
                            _pos += 2;
                        }
                        else
                        {
                            _pos++;
                            break;
                        }
                    }
                    else
                    {
                        sb.Append(_src[_pos++]);
                    }
                }

                return EvalValue.FromText(sb.ToString());
            }

            if (char.IsAsciiDigit(_src[_pos]) || (_src[_pos] == '.' && _pos + 1 < _src.Length && char.IsAsciiDigit(_src[_pos + 1])))
            {
                int start = _pos;
                while (_pos < _src.Length && (char.IsAsciiDigit(_src[_pos]) || _src[_pos] == '.'))
                    _pos++;
                if (_pos < _src.Length && (_src[_pos] == 'e' || _src[_pos] == 'E'))
                {
                    _pos++;
                    if (_pos < _src.Length && (_src[_pos] == '+' || _src[_pos] == '-'))
                        _pos++;
                    while (_pos < _src.Length && char.IsAsciiDigit(_src[_pos]))
                        _pos++;
                }

                string numStr = _src[start.._pos];
                return double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)
                    ? EvalValue.FromNumber(d)
                    : EvalValue.FromError("#VALUE!");
            }

            // Quoted sheet reference: 'Regional Sales'!B4
            if (_src[_pos] == '\'')
            {
                string quotedSheet = ReadSingleQuotedSheet();
                if (_pos < _src.Length && _src[_pos] == '!')
                {
                    _pos++;
                    string cellRef = ReadIdentifierOrCellToken();
                    return EvaluateCell(quotedSheet, cellRef, _sheets, _states, _cache);
                }

                return EvalValue.FromError("#REF!");
            }

            string token = ReadIdentifierOrCellToken();
            if (token.Length == 0)
                return EvalValue.FromError("#VALUE!");

            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '!')
            {
                _pos++;
                string cellRef = ReadIdentifierOrCellToken();
                return EvaluateCell(token, cellRef, _sheets, _states, _cache);
            }

            if (_pos < _src.Length && _src[_pos] == '(')
            {
                return ParseFunctionCall(token.ToUpperInvariant());
            }

            if (string.Equals(token, "TRUE", StringComparison.OrdinalIgnoreCase))
                return EvalValue.FromBool(true);
            if (string.Equals(token, "FALSE", StringComparison.OrdinalIgnoreCase))
                return EvalValue.FromBool(false);

            return EvaluateCell(_currentSheet, token, _sheets, _states, _cache);
        }

        private EvalValue ParseFunctionCall(string fnName)
        {
            _pos++; // '('
            SkipWs();

            if (fnName == "IF")
            {
                var cond = ParseExpression();
                ConsumeComma();
                var whenTrue = ParseExpression();
                EvalValue whenFalse = EvalValue.FromBool(false);
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == ',')
                {
                    _pos++;
                    whenFalse = ParseExpression();
                }

                ConsumeCloseParen();
                if (cond.Error is not null) return cond;
                return cond.AsBool() ? whenTrue : whenFalse;
            }

            var values = new List<EvalValue>();
            while (_pos < _src.Length && _src[_pos] != ')')
            {
                ExpandArgumentOrRange(values);
                SkipWs();
                if (_pos < _src.Length && _src[_pos] == ',')
                {
                    _pos++;
                    SkipWs();
                }
                else
                {
                    break;
                }
            }

            ConsumeCloseParen();
            foreach (var v in values)
            {
                if (v.Error is not null)
                    return v;
            }

            return fnName switch
            {
                "SUM" => EvalValue.FromNumber(values.Sum(static v => v.AsNumber())),
                "AVERAGE" => values.Count == 0
                    ? EvalValue.FromError("#DIV/0!")
                    : EvalValue.FromNumber(values.Where(static v => v.Number.HasValue || double.TryParse(v.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                        .Select(static v => v.AsNumber())
                        .DefaultIfEmpty(0.0)
                        .Average()),
                "MIN" => values.Count == 0 ? EvalValue.FromNumber(0) : EvalValue.FromNumber(values.Min(static v => v.AsNumber())),
                "MAX" => values.Count == 0 ? EvalValue.FromNumber(0) : EvalValue.FromNumber(values.Max(static v => v.AsNumber())),
                "COUNT" => EvalValue.FromNumber(values.Count(static v => v.Number.HasValue || double.TryParse(v.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))),
                "COUNTA" => EvalValue.FromNumber(values.Count(static v => !string.IsNullOrEmpty(v.Text))),
                "ABS" => values.Count == 0 ? EvalValue.FromNumber(0) : EvalValue.FromNumber(Math.Abs(values[0].AsNumber())),
                "ROUND" => values.Count == 0
                    ? EvalValue.FromNumber(0)
                    : EvalValue.FromNumber(Math.Round(
                        values[0].AsNumber(),
                        values.Count > 1 ? Math.Clamp((int)values[1].AsNumber(), 0, 12) : 0,
                        MidpointRounding.AwayFromZero)),
                "AND" => EvalValue.FromBool(values.All(static v => v.AsBool())),
                "OR" => EvalValue.FromBool(values.Any(static v => v.AsBool())),
                "NOT" => EvalValue.FromBool(values.Count == 0 || !values[0].AsBool()),
                "CONCAT" => EvalValue.FromText(string.Concat(values.Select(static v => v.Text))),
                _ => EvalValue.FromError("#NAME?")
            };
        }

        private void ExpandArgumentOrRange(List<EvalValue> sink)
        {
            int savedPos = _pos;
            if (TryParseRangeArgument(out string sheet, out string startCell, out string endCell))
            {
                if (!_sheets.ContainsKey(sheet))
                {
                    sink.Add(EvalValue.FromError("#REF!"));
                    return;
                }

                var (c1, r1) = ParseCellCoordinates(startCell);
                var (c2, r2) = ParseCellCoordinates(endCell);
                for (int r = Math.Min(r1, r2); r <= Math.Max(r1, r2); r++)
                {
                    for (int c = Math.Min(c1, c2); c <= Math.Max(c1, c2); c++)
                    {
                        string cellRef = $"{ColumnIndexToLetters(c)}{r}";
                        sink.Add(EvaluateCell(sheet, cellRef, _sheets, _states, _cache));
                    }
                }

                return;
            }

            _pos = savedPos;
            sink.Add(ParseExpression());
        }

        private bool TryParseRangeArgument(out string sheet, out string startCell, out string endCell)
        {
            sheet = _currentSheet;
            startCell = "";
            endCell = "";

            SkipWs();
            if (_pos < _src.Length && _src[_pos] == '\'')
            {
                sheet = ReadSingleQuotedSheet();
                if (_pos >= _src.Length || _src[_pos] != '!')
                    return false;
                _pos++;
            }
            else
            {
                string firstTok = ReadIdentifierOrCellToken();
                if (firstTok.Length == 0)
                    return false;
                if (_pos < _src.Length && _src[_pos] == '!')
                {
                    sheet = firstTok;
                    _pos++;
                    startCell = ReadIdentifierOrCellToken();
                }
                else
                {
                    startCell = firstTok;
                }
            }

            if (startCell.Length == 0)
                startCell = ReadIdentifierOrCellToken();
            if (startCell.Length == 0 || _pos >= _src.Length || _src[_pos] != ':')
                return false;

            _pos++; // ':'
            endCell = ReadIdentifierOrCellToken();
            if (endCell.Length == 0)
                return false;

            SkipWs();
            return _pos >= _src.Length || _src[_pos] == ',' || _src[_pos] == ')';
        }

        private string ReadSingleQuotedSheet()
        {
            _pos++; // opening '\''
            var sb = new StringBuilder();
            while (_pos < _src.Length)
            {
                if (_src[_pos] == '\'')
                {
                    if (_pos + 1 < _src.Length && _src[_pos + 1] == '\'')
                    {
                        sb.Append('\'');
                        _pos += 2;
                    }
                    else
                    {
                        _pos++;
                        break;
                    }
                }
                else
                {
                    sb.Append(_src[_pos++]);
                }
            }

            return sb.ToString();
        }

        private string ReadIdentifierOrCellToken()
        {
            int start = _pos;
            while (_pos < _src.Length && (char.IsAsciiLetterOrDigit(_src[_pos]) || _src[_pos] is '$' or '_' or '.'))
                _pos++;
            return _src[start.._pos];
        }

        private string? TryMatchComparisonOp()
        {
            if (_pos + 1 < _src.Length)
            {
                string two = _src.Substring(_pos, 2);
                if (two is "<>" or "<=" or ">=")
                {
                    _pos += 2;
                    return two;
                }
            }

            if (_pos < _src.Length && _src[_pos] is '=' or '<' or '>')
            {
                return _src[_pos++].ToString();
            }

            return null;
        }

        private void ConsumeComma()
        {
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == ',')
                _pos++;
        }

        private void ConsumeCloseParen()
        {
            SkipWs();
            if (_pos < _src.Length && _src[_pos] == ')')
                _pos++;
        }

        private void SkipWs()
        {
            while (_pos < _src.Length && char.IsWhiteSpace(_src[_pos]))
                _pos++;
        }
    }
}
