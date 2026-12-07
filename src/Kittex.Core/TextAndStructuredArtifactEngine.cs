using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Kittex.Core;

public static class TextAndStructuredArtifactEngine
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly MarkdownPipeline PreciseMarkdownPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UsePreciseSourceLocation()
        .Build();

    public static IngestedDocumentResult Ingest(
        string fileName,
        ArtifactFormat format,
        string mediaType,
        ReadOnlySpan<byte> bytes)
    {
        string text = DecodeTextBestEffort(bytes);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string safeFile = string.IsNullOrWhiteSpace(fileName) ? "artifact.txt" : Path.GetFileName(fileName.Trim());

        return format switch
        {
            ArtifactFormat.Markdown => IngestMarkdown(safeFile, mediaType, bytes.Length, sha256, text),
            ArtifactFormat.Csv => IngestCsv(safeFile, mediaType, bytes.Length, sha256, text),
            ArtifactFormat.StructuredText => IngestStructuredText(safeFile, mediaType, bytes.Length, sha256, text),
            _ => IngestPlainOrCode(safeFile, format, mediaType, bytes.Length, sha256, text)
        };
    }

    public static DocumentWorkerExecutionResult Create(
        ArtifactFormat format,
        string title,
        string fileName,
        string? content,
        JsonElement? spec)
    {
        string effectiveText = content ?? "";
        if (string.IsNullOrWhiteSpace(effectiveText) && spec is { ValueKind: JsonValueKind.Object } specObj)
        {
            effectiveText = SynthesizeFromSpec(format, title, specObj);
        }

        if (string.IsNullOrEmpty(effectiveText))
        {
            effectiveText = format switch
            {
                ArtifactFormat.Markdown => $"# {title}\n\nCreated in Kittex.\n",
                ArtifactFormat.Csv => "Metric,Value\nBaseline,100\n",
                ArtifactFormat.StructuredText => JsonSerializer.Serialize(new { title, version = 1 }, new JsonSerializerOptions { WriteIndented = true }) + "\n",
                _ => $"{title}\n"
            };
        }

        byte[] utf8Bytes = Utf8NoBom.GetBytes(NormalizeLineEndings(effectiveText));
        string mediaType = ArtifactFormatters.GetCanonicalMediaType(format, fileName);
        var ingested = Ingest(fileName, format, mediaType, utf8Bytes);

        return new DocumentWorkerExecutionResult(
            ArtifactBytes: utf8Bytes,
            Sha256: ingested.Sha256,
            Format: format,
            MediaType: mediaType,
            Summary: $"Created {ArtifactFormatters.FormatBadgeLabel(format)} '{title}' ({utf8Bytes.Length} bytes, {ingested.Citations.Count} citation anchors).",
            Preview: ingested.Preview!);
    }

    public static DocumentWorkerExecutionResult Revise(
        ArtifactFormat format,
        string title,
        string fileName,
        ReadOnlySpan<byte> baseBytes,
        string? newContent,
        JsonElement? operations)
    {
        string currentText = DecodeTextBestEffort(baseBytes);
        string updatedText;

        if (newContent is not null)
        {
            updatedText = newContent;
        }
        else if (operations is { ValueKind: JsonValueKind.Object } ops)
        {
            updatedText = ApplyOperations(format, fileName, currentText, ops);
        }
        else
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Text or structured artifact revision requires either 'content' or 'operations'.");
        }

        byte[] utf8Bytes = Utf8NoBom.GetBytes(NormalizeLineEndings(updatedText));
        string mediaType = ArtifactFormatters.GetCanonicalMediaType(format, fileName);
        var ingested = Ingest(fileName, format, mediaType, utf8Bytes);

        int oldLines = CountLines(currentText);
        int newLines = CountLines(updatedText);

        return new DocumentWorkerExecutionResult(
            ArtifactBytes: utf8Bytes,
            Sha256: ingested.Sha256,
            Format: format,
            MediaType: mediaType,
            Summary: $"Revised {ArtifactFormatters.FormatBadgeLabel(format)} '{title}' ({oldLines} -> {newLines} lines).",
            Preview: ingested.Preview!);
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
        string leftText = NormalizeLineEndings(DecodeTextBestEffort(leftBytes));
        string rightText = NormalizeLineEndings(DecodeTextBestEffort(rightBytes));

        var changes = new List<ArtifactComparisonChangeItem>();
        var diffSb = new StringBuilder();

        if (format == ArtifactFormat.Csv)
        {
            char delimiter = fileName.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
            var leftCsv = ParseCsv(leftText, delimiter);
            var rightCsv = ParseCsv(rightText, delimiter);
            int maxRows = Math.Max(leftCsv.Rows.Count, rightCsv.Rows.Count);
            for (int r = 0; r < maxRows; r++)
            {
                string leftRow = r < leftCsv.Rows.Count ? string.Join(" | ", leftCsv.Rows[r]) : "(none)";
                string rightRow = r < rightCsv.Rows.Count ? string.Join(" | ", rightCsv.Rows[r]) : "(none)";
                if (!string.Equals(leftRow, rightRow, StringComparison.Ordinal))
                {
                    string kind = r >= leftCsv.Rows.Count ? "row_added" : r >= rightCsv.Rows.Count ? "row_removed" : "row_modified";
                    changes.Add(new ArtifactComparisonChangeItem($"row{r + 1}", kind, leftRow, rightRow));
                    diffSb.AppendLine($"@@ row {r + 1} @@");
                    if (r < leftCsv.Rows.Count) diffSb.AppendLine($"- {leftRow}");
                    if (r < rightCsv.Rows.Count) diffSb.AppendLine($"+ {rightRow}");
                }
            }
        }

        string[] leftLines = leftText.Length == 0 ? [] : leftText.Split('\n');
        string[] rightLines = rightText.Length == 0 ? [] : rightText.Split('\n');

        int added = 0;
        int removed = 0;
        int maxLines = Math.Max(leftLines.Length, rightLines.Length);
        for (int i = 0; i < maxLines; i++)
        {
            string? l = i < leftLines.Length ? leftLines[i] : null;
            string? r = i < rightLines.Length ? rightLines[i] : null;
            if (string.Equals(l, r, StringComparison.Ordinal))
                continue;

            if (l is not null) removed++;
            if (r is not null) added++;

            if (format != ArtifactFormat.Csv && changes.Count < 64)
            {
                string kind = l is null ? "line_added" : r is null ? "line_removed" : "line_modified";
                changes.Add(new ArtifactComparisonChangeItem($"L{i + 1}", kind, l ?? "", r ?? ""));
                diffSb.AppendLine($"@@ L{i + 1} @@");
                if (l is not null) diffSb.AppendLine($"- {l}");
                if (r is not null) diffSb.AppendLine($"+ {r}");
            }
        }

        string summary = changes.Count == 0
            ? $"Revisions v{leftRevision} and v{rightRevision} are identical."
            : $"Compared {ArtifactFormatters.FormatBadgeLabel(format)} v{leftRevision} -> v{rightRevision}: {changes.Count} changed anchor(s) (+{added} / -{removed} lines).";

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

    public static CsvPreviewModel ParseCsv(string text, char delimiter = ',')
    {
        var allRows = ParseRfc4180Rows(text, delimiter);
        if (allRows.Count == 0)
            return new CsvPreviewModel([], []);

        var headers = allRows[0];
        var dataRows = allRows.Count > 1 ? allRows.Skip(1).ToList() : [];
        return new CsvPreviewModel(headers, dataRows);
    }

    public static string SerializeCsv(IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows, char delimiter = ',')
    {
        var sb = new StringBuilder();
        if (headers.Count > 0)
        {
            WriteCsvRow(sb, headers, delimiter);
        }

        foreach (var row in rows)
        {
            WriteCsvRow(sb, row, delimiter);
        }

        return sb.ToString();
    }

    // ==================== Format-Specific Ingestion ====================

    private static IngestedDocumentResult IngestMarkdown(
        string fileName,
        string mediaType,
        long byteLength,
        string sha256,
        string text)
    {
        string normalized = NormalizeLineEndings(text);
        var doc = Markdown.Parse(normalized, PreciseMarkdownPipeline);
        string[] lines = normalized.Split('\n');

        var blocks = new List<MarkdownBlockPreview>();
        var citations = new List<SourceCitation>();
        var structuredSb = new StringBuilder();
        var plainSb = new StringBuilder();

        string inferredTitle = Path.GetFileNameWithoutExtension(fileName);
        int paragraphCounter = 0;
        int tableCounter = 0;
        int codeCounter = 0;

        structuredSb.AppendLine($"### Markdown Document: {fileName}");

        foreach (var block in doc)
        {
            int startLine = Math.Max(1, block.Line + 1);
            int endLine = ComputeEndLine(normalized, block.Span.End, startLine);

            switch (block)
            {
                case HeadingBlock heading:
                {
                    paragraphCounter++;
                    string anchor = $"p{paragraphCounter}";
                    string headingText = ExtractInlineText(heading.Inline).Trim();
                    if (heading.Level == 1 && !string.IsNullOrWhiteSpace(headingText))
                        inferredTitle = headingText;

                    blocks.Add(new MarkdownBlockPreview(
                        blocks.Count + 1, anchor, "heading", heading.Level, headingText, startLine, endLine));
                    citations.Add(new SourceCitation(fileName, anchor, headingText, "markdown"));
                    structuredSb.AppendLine($"[Source: {fileName}#{anchor}] {new string('#', heading.Level)} {headingText}");
                    plainSb.AppendLine(headingText);
                    break;
                }

                case ParagraphBlock para:
                {
                    paragraphCounter++;
                    string anchor = $"p{paragraphCounter}";
                    string paraText = ExtractInlineText(para.Inline).Trim();
                    if (string.IsNullOrEmpty(paraText))
                        break;

                    blocks.Add(new MarkdownBlockPreview(
                        blocks.Count + 1, anchor, "paragraph", 0, paraText, startLine, endLine));
                    citations.Add(new SourceCitation(fileName, anchor, Truncate(paraText, 180), "markdown"));
                    structuredSb.AppendLine($"[Source: {fileName}#{anchor}] {paraText}");
                    plainSb.AppendLine(paraText);
                    break;
                }

                case Table mdTable:
                {
                    tableCounter++;
                    string anchor = $"table{tableCounter}";
                    var tableRows = new List<IReadOnlyList<string>>();
                    foreach (var rowObj in mdTable)
                    {
                        if (rowObj is TableRow tr)
                        {
                            var cells = new List<string>();
                            foreach (var cellObj in tr)
                            {
                                if (cellObj is TableCell tc)
                                    cells.Add(ExtractContainerBlocksText(tc).Trim());
                            }
                            tableRows.Add(cells);
                        }
                    }

                    string flatTable = string.Join(" / ", tableRows.Select(static r => string.Join(" | ", r)));
                    blocks.Add(new MarkdownBlockPreview(
                        blocks.Count + 1, anchor, "table", 0, flatTable, startLine, endLine, TableRows: tableRows));
                    citations.Add(new SourceCitation(fileName, anchor, Truncate(flatTable, 180), "markdown"));
                    structuredSb.AppendLine($"[Source: {fileName}#{anchor}] Table ({tableRows.Count} rows): {flatTable}");
                    plainSb.AppendLine(flatTable);
                    break;
                }

                case FencedCodeBlock fenced:
                {
                    codeCounter++;
                    string anchor = $"code{codeCounter}";
                    string lang = fenced.Info?.Trim() ?? "";
                    string codeText = ExtractCodeLines(fenced);
                    blocks.Add(new MarkdownBlockPreview(
                        blocks.Count + 1, anchor, "code", 0, codeText, startLine, endLine, CodeLanguage: lang));
                    citations.Add(new SourceCitation(fileName, anchor, Truncate(codeText, 180), "markdown"));
                    structuredSb.AppendLine($"[Source: {fileName}#{anchor}] ```{lang}\n{codeText}\n```");
                    plainSb.AppendLine(codeText);
                    break;
                }

                case CodeBlock codeBlock:
                {
                    codeCounter++;
                    string anchor = $"code{codeCounter}";
                    string codeText = ExtractCodeLines(codeBlock);
                    blocks.Add(new MarkdownBlockPreview(
                        blocks.Count + 1, anchor, "code", 0, codeText, startLine, endLine));
                    citations.Add(new SourceCitation(fileName, anchor, Truncate(codeText, 180), "markdown"));
                    structuredSb.AppendLine($"[Source: {fileName}#{anchor}] {codeText}");
                    plainSb.AppendLine(codeText);
                    break;
                }

                case ListBlock listBlock:
                {
                    int itemIndex = 0;
                    foreach (var itemObj in listBlock)
                    {
                        if (itemObj is ListItemBlock li)
                        {
                            itemIndex++;
                            paragraphCounter++;
                            string anchor = $"p{paragraphCounter}";
                            string itemText = ExtractContainerBlocksText(li).Trim();
                            if (string.IsNullOrEmpty(itemText))
                                continue;

                            int liStart = Math.Max(1, li.Line + 1);
                            int liEnd = ComputeEndLine(normalized, li.Span.End, liStart);
                            string bulletPrefix = !listBlock.IsOrdered
                                ? "• "
                                : listBlock.BulletType is 'a' or 'A'
                                    ? $"{(char)(listBlock.BulletType + ((itemIndex - 1) % 26))}. "
                                    : $"{itemIndex}. ";
                            blocks.Add(new MarkdownBlockPreview(
                                blocks.Count + 1, anchor, "list_item", 0, bulletPrefix + itemText, liStart, liEnd));
                            citations.Add(new SourceCitation(fileName, anchor, Truncate(itemText, 180), "markdown"));
                            structuredSb.AppendLine($"[Source: {fileName}#{anchor}] - {itemText}");
                            plainSb.AppendLine($"- {itemText}");
                        }
                    }
                    break;
                }

                case QuoteBlock quote:
                {
                    paragraphCounter++;
                    string anchor = $"p{paragraphCounter}";
                    string quoteText = ExtractContainerBlocksText(quote).Trim();
                    if (!string.IsNullOrEmpty(quoteText))
                    {
                        blocks.Add(new MarkdownBlockPreview(
                            blocks.Count + 1, anchor, "quote", 0, quoteText, startLine, endLine));
                        citations.Add(new SourceCitation(fileName, anchor, Truncate(quoteText, 180), "markdown"));
                        structuredSb.AppendLine($"[Source: {fileName}#{anchor}] > {quoteText}");
                        plainSb.AppendLine(quoteText);
                    }
                    break;
                }
            }
        }

        if (citations.Count == 0 && lines.Length > 0 && !string.IsNullOrWhiteSpace(normalized))
        {
            citations.Add(new SourceCitation(fileName, "p1", Truncate(normalized.Trim(), 180), "markdown"));
            structuredSb.AppendLine($"[Source: {fileName}#p1] {normalized.Trim()}");
            plainSb.AppendLine(normalized.Trim());
        }

        var preview = new ArtifactPreviewModel(
            Format: ArtifactFormat.Markdown,
            Title: inferredTitle,
            FileName: fileName,
            MediaType: mediaType,
            ByteLength: byteLength,
            Sha256: sha256,
            PlainText: plainSb.ToString().Trim(),
            SourceText: normalized,
            MarkdownBlocks: blocks);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["blockCount"] = blocks.Count.ToString(CultureInfo.InvariantCulture),
            ["tableCount"] = tableCounter.ToString(CultureInfo.InvariantCulture),
            ["codeBlockCount"] = codeCounter.ToString(CultureInfo.InvariantCulture)
        };

        return new IngestedDocumentResult(
            FileName: fileName,
            Format: ArtifactFormat.Markdown,
            MediaType: mediaType,
            ByteLength: byteLength,
            Sha256: sha256,
            StructuredText: structuredSb.ToString().Trim(),
            PlainText: preview.PlainText,
            Citations: citations,
            Preview: preview,
            Metadata: metadata);
    }

    private static IngestedDocumentResult IngestCsv(
        string fileName,
        string mediaType,
        long byteLength,
        string sha256,
        string text)
    {
        string normalized = NormalizeLineEndings(text);
        char delimiter = fileName.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) ||
                         mediaType.Contains("tab-separated", StringComparison.OrdinalIgnoreCase)
            ? '\t'
            : ',';
        var csv = ParseCsv(normalized, delimiter);
        var citations = new List<SourceCitation>();
        var structuredSb = new StringBuilder();
        var plainSb = new StringBuilder();

        structuredSb.AppendLine($"### CSV Dataset: {fileName} ({csv.Rows.Count} data rows, {csv.Headers.Count} columns)");
        if (csv.Headers.Count > 0)
        {
            string headerSummary = string.Join(" | ", csv.Headers);
            citations.Add(new SourceCitation(fileName, "header", headerSummary, "csv"));
            structuredSb.AppendLine($"[Source: {fileName}#header] Columns: {headerSummary}");
            plainSb.AppendLine(headerSummary);
        }

        for (int r = 0; r < csv.Rows.Count; r++)
        {
            var row = csv.Rows[r];
            string anchor = $"row{r + 1}";
            var pairs = new List<string>(row.Count);
            for (int c = 0; c < row.Count; c++)
            {
                string colName = c < csv.Headers.Count && !string.IsNullOrWhiteSpace(csv.Headers[c])
                    ? csv.Headers[c]
                    : $"Col{c + 1}";
                pairs.Add($"{colName}={row[c]}");
            }

            string rowSummary = string.Join(", ", pairs);
            citations.Add(new SourceCitation(fileName, anchor, Truncate(rowSummary, 200), "csv"));
            structuredSb.AppendLine($"[Source: {fileName}#{anchor}] {rowSummary}");
            plainSb.AppendLine(string.Join(" | ", row));
        }

        var preview = new ArtifactPreviewModel(
            Format: ArtifactFormat.Csv,
            Title: Path.GetFileNameWithoutExtension(fileName),
            FileName: fileName,
            MediaType: mediaType,
            ByteLength: byteLength,
            Sha256: sha256,
            PlainText: plainSb.ToString().Trim(),
            SourceText: normalized,
            Csv: csv);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["columnCount"] = csv.Headers.Count.ToString(CultureInfo.InvariantCulture),
            ["rowCount"] = csv.Rows.Count.ToString(CultureInfo.InvariantCulture)
        };

        return new IngestedDocumentResult(
            FileName: fileName,
            Format: ArtifactFormat.Csv,
            MediaType: mediaType,
            ByteLength: byteLength,
            Sha256: sha256,
            StructuredText: structuredSb.ToString().Trim(),
            PlainText: preview.PlainText,
            Citations: citations,
            Preview: preview,
            Metadata: metadata);
    }

    private static IngestedDocumentResult IngestStructuredText(
        string fileName,
        string mediaType,
        long byteLength,
        string sha256,
        string text)
    {
        string normalized = NormalizeLineEndings(text);
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        var entries = new List<StructuredKeyPreview>();
        var citations = new List<SourceCitation>();
        var structuredSb = new StringBuilder();
        structuredSb.AppendLine($"### Structured Data: {fileName}");

        if (ext == ".jsonl")
        {
            string[] lines = normalized.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    CollectJsonEntries(doc.RootElement, $"record[{i}]", i + 1, entries);
                }
                catch (JsonException)
                {
                    entries.Add(new StructuredKeyPreview($"record[{i}]", "raw", Truncate(line, 120), i + 1));
                }
            }
        }
        else if (ext == ".json" || mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) || LooksLikeJson(normalized))
        {
            try
            {
                using var doc = JsonDocument.Parse(normalized);
                CollectJsonEntries(doc.RootElement, "$", 1, entries);
            }
            catch (JsonException)
            {
                CollectKeyValueLines(normalized, entries);
            }
        }
        else if (ext == ".xml" || mediaType.Contains("xml", StringComparison.OrdinalIgnoreCase) || normalized.TrimStart().StartsWith('<'))
        {
            try
            {
                var xdoc = XDocument.Parse(normalized, LoadOptions.SetLineInfo);
                if (xdoc.Root is not null)
                    CollectXmlEntries(xdoc.Root, $"/{xdoc.Root.Name.LocalName}", entries);
            }
            catch
            {
                CollectKeyValueLines(normalized, entries);
            }
        }
        else
        {
            CollectKeyValueLines(normalized, entries);
        }

        foreach (var entry in entries)
        {
            string excerpt = $"{entry.KeyPath} = {entry.ValuePreview}";
            citations.Add(new SourceCitation(fileName, entry.KeyPath, Truncate(excerpt, 180), "structured_text"));
            structuredSb.AppendLine($"[Source: {fileName}#{entry.KeyPath}] ({entry.ValueKind}) {entry.ValuePreview}");
        }

        if (citations.Count == 0 && !string.IsNullOrWhiteSpace(normalized))
        {
            citations.Add(new SourceCitation(fileName, "$", Truncate(normalized.Trim(), 180), "structured_text"));
            structuredSb.AppendLine($"[Source: {fileName}#$] {Truncate(normalized.Trim(), 400)}");
        }

        var preview = new ArtifactPreviewModel(
            Format: ArtifactFormat.StructuredText,
            Title: Path.GetFileNameWithoutExtension(fileName),
            FileName: fileName,
            MediaType: mediaType,
            ByteLength: byteLength,
            Sha256: sha256,
            PlainText: normalized,
            SourceText: normalized,
            StructuredEntries: entries);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["entryCount"] = entries.Count.ToString(CultureInfo.InvariantCulture)
        };

        return new IngestedDocumentResult(
            FileName: fileName,
            Format: ArtifactFormat.StructuredText,
            MediaType: mediaType,
            ByteLength: byteLength,
            Sha256: sha256,
            StructuredText: structuredSb.ToString().Trim(),
            PlainText: normalized,
            Citations: citations,
            Preview: preview,
            Metadata: metadata);
    }

    private static IngestedDocumentResult IngestPlainOrCode(
        string fileName,
        ArtifactFormat format,
        string mediaType,
        long byteLength,
        string sha256,
        string text)
    {
        string normalized = NormalizeLineEndings(text);
        string[] lines = normalized.Length == 0 ? [] : normalized.Split('\n');
        var citations = new List<SourceCitation>();
        var structuredSb = new StringBuilder();
        structuredSb.AppendLine($"### Source / Text File: {fileName} ({lines.Length} lines)");

        const int chunkSize = 25;
        for (int start = 0; start < lines.Length; start += chunkSize)
        {
            int end = Math.Min(lines.Length, start + chunkSize);
            string anchor = $"L{start + 1}-L{end}";
            var chunkSb = new StringBuilder();
            for (int lineIdx = start; lineIdx < end; lineIdx++)
            {
                chunkSb.Append(CultureInfo.InvariantCulture, $"{lineIdx + 1,4}: ").AppendLine(lines[lineIdx]);
            }

            string rawExcerpt = string.Join(" ", lines.Skip(start).Take(end - start).Select(static s => s.Trim()).Where(static s => s.Length > 0));
            citations.Add(new SourceCitation(fileName, anchor, Truncate(rawExcerpt, 180), "plain_text"));
            structuredSb.AppendLine($"[Source: {fileName}#{anchor}]");
            structuredSb.Append(chunkSb);
        }

        if (citations.Count == 0)
        {
            citations.Add(new SourceCitation(fileName, "L1-L1", "", "plain_text"));
        }

        var preview = new ArtifactPreviewModel(
            Format: format,
            Title: Path.GetFileNameWithoutExtension(fileName),
            FileName: fileName,
            MediaType: mediaType,
            ByteLength: byteLength,
            Sha256: sha256,
            PlainText: normalized,
            SourceText: normalized);

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lineCount"] = lines.Length.ToString(CultureInfo.InvariantCulture)
        };

        return new IngestedDocumentResult(
            FileName: fileName,
            Format: format,
            MediaType: mediaType,
            ByteLength: byteLength,
            Sha256: sha256,
            StructuredText: structuredSb.ToString().Trim(),
            PlainText: normalized,
            Citations: citations,
            Preview: preview,
            Metadata: metadata);
    }

    // ==================== Spec & Operation Helpers ====================

    private static string SynthesizeFromSpec(ArtifactFormat format, string title, JsonElement spec)
    {
        if (spec.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
            return contentProp.GetString() ?? "";
        if (spec.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
            return textProp.GetString() ?? "";

        if (format == ArtifactFormat.Csv)
        {
            var headers = new List<string>();
            if (spec.TryGetProperty("headers", out var hdrEl) && hdrEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hdrEl.EnumerateArray())
                    headers.Add(h.ToString());
            }

            var rows = new List<IReadOnlyList<string>>();
            if (spec.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in rowsEl.EnumerateArray())
                {
                    if (r.ValueKind == JsonValueKind.Array)
                        rows.Add(r.EnumerateArray().Select(static c => c.ToString()).ToList());
                }
            }

            if (headers.Count > 0 || rows.Count > 0)
                return SerializeCsv(headers, rows);
        }

        if (format == ArtifactFormat.StructuredText)
        {
            if (spec.TryGetProperty("json", out var jsonEl))
            {
                return JsonSerializer.Serialize(jsonEl, new JsonSerializerOptions { WriteIndented = true }) + "\n";
            }

            return JsonSerializer.Serialize(spec, new JsonSerializerOptions { WriteIndented = true }) + "\n";
        }

        if (format == ArtifactFormat.Markdown)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# {title}");
            sb.AppendLine();
            if (spec.TryGetProperty("sections", out var secs) && secs.ValueKind == JsonValueKind.Array)
            {
                foreach (var sec in secs.EnumerateArray())
                {
                    if (sec.TryGetProperty("heading", out var h) && h.ValueKind == JsonValueKind.String)
                        sb.AppendLine($"## {h.GetString()}");
                    if (sec.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String)
                        sb.AppendLine(b.GetString()).AppendLine();
                }
            }

            return sb.ToString();
        }

        return $"{title}\n";
    }

    private static string ApplyOperations(ArtifactFormat format, string fileName, string currentText, JsonElement ops)
    {
        if (ops.TryGetProperty("content", out var fullContent) && fullContent.ValueKind == JsonValueKind.String)
            return fullContent.GetString() ?? "";

        string working = NormalizeLineEndings(currentText);

        if (format == ArtifactFormat.Csv &&
            (ops.TryGetProperty("cellUpdates", out _) || ops.TryGetProperty("appendRows", out _)))
        {
            char delimiter = fileName.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',';
            var parsed = ParseCsv(working, delimiter);
            var headers = parsed.Headers.ToList();
            var rows = parsed.Rows.Select(static r => r.ToList()).ToList();

            if (ops.TryGetProperty("cellUpdates", out var cellUpdates) && cellUpdates.ValueKind == JsonValueKind.Array)
            {
                foreach (var cu in cellUpdates.EnumerateArray())
                {
                    int rowIdx = cu.TryGetProperty("row", out var rEl) && rEl.TryGetInt32(out int rv) ? rv - 1 : 0;
                    int colIdx = 0;
                    if (cu.TryGetProperty("columnIndex", out var cIdxEl) && cIdxEl.TryGetInt32(out int cv))
                    {
                        colIdx = cv;
                    }
                    else if (cu.TryGetProperty("column", out var colEl))
                    {
                        if (colEl.ValueKind == JsonValueKind.Number && colEl.TryGetInt32(out int numCol))
                        {
                            colIdx = Math.Max(0, numCol - 1);
                        }
                        else if (colEl.ValueKind == JsonValueKind.String)
                        {
                            string colName = colEl.GetString() ?? "";
                            int found = headers.FindIndex(h => string.Equals(h, colName, StringComparison.OrdinalIgnoreCase));
                            colIdx = found >= 0 ? found : 0;
                        }
                    }

                    string val = cu.TryGetProperty("value", out var valEl) ? valEl.ToString() : "";
                    while (rows.Count <= rowIdx)
                        rows.Add(Enumerable.Repeat("", Math.Max(1, headers.Count)).ToList());
                    while (rows[rowIdx].Count <= colIdx)
                        rows[rowIdx].Add("");
                    rows[rowIdx][colIdx] = val;
                }
            }

            if (ops.TryGetProperty("appendRows", out var appendRows) && appendRows.ValueKind == JsonValueKind.Array)
            {
                foreach (var rEl in appendRows.EnumerateArray())
                {
                    if (rEl.ValueKind == JsonValueKind.Array)
                        rows.Add(rEl.EnumerateArray().Select(static c => c.ToString()).ToList());
                }
            }

            return SerializeCsv(headers, rows.Select(static r => (IReadOnlyList<string>)r).ToList(), delimiter);
        }

        if (format == ArtifactFormat.StructuredText &&
            ops.TryGetProperty("setKeys", out var setKeys) &&
            setKeys.ValueKind == JsonValueKind.Object)
        {
            var rootNode = JsonNode.Parse(string.IsNullOrWhiteSpace(working) ? "{}" : working) as JsonObject ?? new JsonObject();
            foreach (var prop in setKeys.EnumerateObject())
            {
                SetJsonNodeByPath(rootNode, prop.Name, prop.Value);
            }

            return rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
        }

        if (ops.TryGetProperty("replaceText", out var repObj) && repObj.ValueKind == JsonValueKind.Object)
        {
            string find = repObj.TryGetProperty("find", out var fEl) ? fEl.GetString() ?? "" : "";
            string replace = repObj.TryGetProperty("replace", out var rEl) ? rEl.GetString() ?? "" : "";
            if (!string.IsNullOrEmpty(find))
                working = working.Replace(find, replace, StringComparison.Ordinal);
        }

        if (ops.TryGetProperty("replacements", out var repArr) && repArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in repArr.EnumerateArray())
            {
                string find = item.TryGetProperty("find", out var fEl) ? fEl.GetString() ?? "" : "";
                string replace = item.TryGetProperty("replace", out var rEl) ? rEl.GetString() ?? "" : "";
                if (!string.IsNullOrEmpty(find))
                    working = working.Replace(find, replace, StringComparison.Ordinal);
            }
        }

        if (ops.TryGetProperty("replaceLineRange", out var lrObj) && lrObj.ValueKind == JsonValueKind.Object)
        {
            int startLine = lrObj.TryGetProperty("startLine", out var sEl) && sEl.TryGetInt32(out int sv) ? Math.Max(1, sv) : 1;
            int endLine = lrObj.TryGetProperty("endLine", out var eEl) && eEl.TryGetInt32(out int ev) ? Math.Max(startLine, ev) : startLine;
            string replacement = NormalizeLineEndings(lrObj.TryGetProperty("newText", out var ntEl) ? ntEl.GetString() ?? "" : "");
            var lines = working.Split('\n').ToList();
            int startIdx = Math.Min(lines.Count, startLine - 1);
            int removeCount = Math.Max(0, Math.Min(lines.Count - startIdx, endLine - startLine + 1));
            lines.RemoveRange(startIdx, removeCount);
            if (!string.IsNullOrEmpty(replacement))
                lines.InsertRange(startIdx, replacement.Split('\n'));
            working = string.Join("\n", lines);
        }

        if (ops.TryGetProperty("appendText", out var appendEl) && appendEl.ValueKind == JsonValueKind.String)
        {
            string extra = appendEl.GetString() ?? "";
            if (!string.IsNullOrEmpty(extra))
            {
                if (!working.EndsWith('\n') && working.Length > 0)
                    working += "\n";
                working += NormalizeLineEndings(extra);
            }
        }

        return working;
    }

    private static void SetJsonNodeByPath(JsonObject root, string rawPath, JsonElement value)
    {
        string clean = rawPath.Trim();
        if (clean.StartsWith("$.", StringComparison.Ordinal))
            clean = clean[2..];
        else if (clean.StartsWith('$'))
            clean = clean[1..];

        string[] segments = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
            return;

        JsonObject current = root;
        for (int i = 0; i < segments.Length - 1; i++)
        {
            string seg = segments[i];
            if (current[seg] is not JsonObject childObj)
            {
                childObj = new JsonObject();
                current[seg] = childObj;
            }
            current = childObj;
        }

        current[segments[^1]] = JsonNode.Parse(value.GetRawText());
    }

    private static List<IReadOnlyList<string>> ParseRfc4180Rows(string text, char delimiter)
    {
        var rows = new List<IReadOnlyList<string>>();
        if (string.IsNullOrEmpty(text))
            return rows;

        var currentRow = new List<string>();
        var cell = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(ch);
                }
            }
            else
            {
                if (ch == '"' && cell.Length == 0)
                {
                    inQuotes = true;
                }
                else if (ch == delimiter)
                {
                    currentRow.Add(cell.ToString());
                    cell.Clear();
                }
                else if (ch == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n')
                        i++;
                    currentRow.Add(cell.ToString());
                    cell.Clear();
                    rows.Add(currentRow);
                    currentRow = [];
                }
                else if (ch == '\n')
                {
                    currentRow.Add(cell.ToString());
                    cell.Clear();
                    rows.Add(currentRow);
                    currentRow = [];
                }
                else
                {
                    cell.Append(ch);
                }
            }
        }

        if (cell.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(cell.ToString());
            if (!(currentRow.Count == 1 && currentRow[0].Length == 0 && rows.Count > 0))
                rows.Add(currentRow);
        }

        return rows;
    }

    private static void WriteCsvRow(StringBuilder sb, IReadOnlyList<string> cells, char delimiter)
    {
        for (int i = 0; i < cells.Count; i++)
        {
            if (i > 0)
                sb.Append(delimiter);

            string val = cells[i] ?? "";
            bool needsQuotes = val.IndexOf(delimiter) >= 0 || val.IndexOf('"') >= 0 || val.IndexOf('\n') >= 0 || val.IndexOf('\r') >= 0;
            if (needsQuotes)
            {
                sb.Append('"').Append(val.Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
            }
            else
            {
                sb.Append(val);
            }
        }

        sb.Append('\n');
    }

    private static void CollectJsonEntries(JsonElement el, string path, int lineHint, List<StructuredKeyPreview> entries)
    {
        if (entries.Count >= 200)
            return;

        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in el.EnumerateObject())
                {
                    string nextPath = path == "$" ? $"$.{prop.Name}" : $"{path}.{prop.Name}";
                    CollectJsonEntries(prop.Value, nextPath, lineHint, entries);
                }
                break;

            case JsonValueKind.Array:
            {
                int idx = 0;
                foreach (var item in el.EnumerateArray())
                {
                    CollectJsonEntries(item, $"{path}[{idx}]", lineHint, entries);
                    idx++;
                    if (idx >= 32) break;
                }
                break;
            }

            case JsonValueKind.String:
                entries.Add(new StructuredKeyPreview(path, "string", el.GetString() ?? "", lineHint));
                break;
            case JsonValueKind.Number:
                entries.Add(new StructuredKeyPreview(path, "number", el.GetRawText(), lineHint));
                break;
            case JsonValueKind.True:
            case JsonValueKind.False:
                entries.Add(new StructuredKeyPreview(path, "boolean", el.GetBoolean() ? "true" : "false", lineHint));
                break;
            case JsonValueKind.Null:
                entries.Add(new StructuredKeyPreview(path, "null", "null", lineHint));
                break;
        }
    }

    private static void CollectXmlEntries(XElement element, string xpath, List<StructuredKeyPreview> entries)
    {
        if (entries.Count >= 200)
            return;

        int line = element is System.Xml.IXmlLineInfo info && info.HasLineInfo() ? info.LineNumber : 1;
        foreach (var attr in element.Attributes())
        {
            if (attr.IsNamespaceDeclaration) continue;
            entries.Add(new StructuredKeyPreview($"{xpath}/@{attr.Name.LocalName}", "attribute", attr.Value, line));
        }

        if (!element.HasElements)
        {
            string val = element.Value.Trim();
            if (!string.IsNullOrEmpty(val))
                entries.Add(new StructuredKeyPreview(xpath, "element", val, line));
            return;
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var child in element.Elements())
        {
            string name = child.Name.LocalName;
            counts.TryGetValue(name, out int current);
            counts[name] = current + 1;
            string childPath = element.Elements(child.Name).Skip(1).Any()
                ? $"{xpath}/{name}[{counts[name]}]"
                : $"{xpath}/{name}";
            CollectXmlEntries(child, childPath, entries);
        }
    }

    private static void CollectKeyValueLines(string text, List<StructuredKeyPreview> entries)
    {
        string[] lines = text.Split('\n');
        string currentSection = "";
        var indentStack = new List<(int Indent, string Key)>();

        for (int i = 0; i < lines.Length && entries.Count < 200; i++)
        {
            string rawLine = lines[i];
            string trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith(';'))
                continue;

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length > 2)
            {
                currentSection = trimmed[1..^1].Trim();
                indentStack.Clear();
                continue;
            }

            int indent = 0;
            while (indent < rawLine.Length && (rawLine[indent] == ' ' || rawLine[indent] == '\t'))
                indent++;

            int sepIdx = FindKeyValueSeparator(trimmed);
            if (sepIdx <= 0)
                continue;

            string key = trimmed[..sepIdx].Trim().Trim('"', '\'');
            string val = trimmed[(sepIdx + 1)..].Trim();

            while (indentStack.Count > 0 && indentStack[^1].Indent >= indent)
                indentStack.RemoveAt(indentStack.Count - 1);

            if (string.IsNullOrEmpty(val))
            {
                indentStack.Add((indent, key));
                continue;
            }

            var pathParts = new List<string>();
            if (!string.IsNullOrEmpty(currentSection))
                pathParts.Add(currentSection);
            foreach (var ancestor in indentStack)
                pathParts.Add(ancestor.Key);
            pathParts.Add(key);

            string fullPath = string.Join(".", pathParts);
            entries.Add(new StructuredKeyPreview(fullPath, "scalar", val.Trim('"', '\''), i + 1));
        }
    }

    private static int FindKeyValueSeparator(string line)
    {
        int colon = line.IndexOf(':');
        int eq = line.IndexOf('=');
        if (colon > 0 && (eq < 0 || colon < eq))
            return colon;
        return eq;
    }

    private static bool LooksLikeJson(string text)
    {
        ReadOnlySpan<char> trimmed = text.AsSpan().TrimStart();
        return !trimmed.IsEmpty && (trimmed[0] == '{' || trimmed[0] == '[');
    }

    private static string ExtractInlineText(ContainerInline? container)
    {
        if (container is null)
            return "";

        var sb = new StringBuilder();
        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline lit:
                {
                    string slice = lit.Content.Text.Substring(lit.Content.Start, lit.Content.Length);
                    if (slice.Contains("sandbox:", StringComparison.OrdinalIgnoreCase))
                        slice = MarkdownDocumentLayout.StripMarkdownInlineFormatting(slice);
                    sb.Append(slice);
                    break;
                }
                case CodeInline code:
                    sb.Append(code.Content);
                    break;
                case Markdig.Extensions.TaskLists.TaskList task:
                    sb.Append(task.Checked ? "[x] " : "[ ] ");
                    break;
                case AutolinkInline auto:
                    if (MarkdownDocumentLayout.IsSandboxOrDeadLocalUri(auto.Url, out string? autoFile))
                        sb.Append(autoFile ?? "");
                    else
                        sb.Append(auto.Url);
                    break;
                case LinkInline link:
                {
                    string label = ExtractInlineText((ContainerInline)link);
                    if (!string.IsNullOrEmpty(label))
                    {
                        if (label.Contains("sandbox:", StringComparison.OrdinalIgnoreCase) &&
                            MarkdownDocumentLayout.IsSandboxOrDeadLocalUri(label, out string? labelFile) &&
                            !string.IsNullOrWhiteSpace(labelFile))
                        {
                            sb.Append(labelFile);
                        }
                        else
                        {
                            sb.Append(label);
                        }
                    }
                    else if (MarkdownDocumentLayout.IsSandboxOrDeadLocalUri(link.Url, out string? urlFile) &&
                             !string.IsNullOrWhiteSpace(urlFile))
                    {
                        sb.Append(urlFile);
                    }
                    break;
                }
                case LineBreakInline lb:
                    sb.Append(lb.IsHard ? '\n' : ' ');
                    break;
                case ContainerInline nested:
                    sb.Append(ExtractInlineText(nested));
                    break;
            }
        }

        return sb.ToString();
    }

    private static string ExtractContainerBlocksText(ContainerBlock container)
    {
        var sb = new StringBuilder();
        foreach (var child in container)
        {
            if (sb.Length > 0)
                sb.Append(' ');
            switch (child)
            {
                case LeafBlock leaf when leaf.Inline is not null:
                    sb.Append(ExtractInlineText(leaf.Inline));
                    break;
                case CodeBlock cb:
                    sb.Append(ExtractCodeLines(cb));
                    break;
                case ContainerBlock nested:
                    sb.Append(ExtractContainerBlocksText(nested));
                    break;
            }
        }

        return sb.ToString();
    }

    private static string ExtractCodeLines(LeafBlock codeBlock)
    {
        var lines = codeBlock.Lines;
        if (lines.Count == 0)
            return "";

        var sb = new StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            var slice = lines.Lines[i].Slice;
            sb.Append(slice.Text.AsSpan(slice.Start, slice.Length));
        }

        return sb.ToString().TrimEnd();
    }

    private static int ComputeEndLine(string normalizedText, int endOffset, int minLine)
    {
        if (endOffset <= 0 || string.IsNullOrEmpty(normalizedText))
            return minLine;

        int clamped = Math.Min(endOffset, normalizedText.Length - 1);
        int line = 1;
        for (int i = 0; i <= clamped; i++)
        {
            if (normalizedText[i] == '\n')
                line++;
        }

        return Math.Max(minLine, line);
    }

    internal static string DecodeTextBestEffort(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return "";

        if (ChatAttachmentValidator.TryDecodeUtf16BomText(bytes, out string utf16))
            return utf16;

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];

        return Encoding.UTF8.GetString(bytes);
    }

    internal static string NormalizeLineEndings(string text) =>
        (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        int lines = 1;
        foreach (char c in text)
        {
            if (c == '\n')
                lines++;
        }

        return lines;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";
}
