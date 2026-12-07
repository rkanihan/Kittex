using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Kittex.Core;

public enum MarkdownBlockKind
{
    Heading,
    Paragraph,
    List,
    Table,
    CodeBlock,
    BlockQuote,
    ThematicBreak
}

public enum MarkdownListStyle
{
    Bullet,
    Numbered,
    Lettered
}

public enum MarkdownTableColumnAlignment
{
    Left,
    Center,
    Right
}

public sealed record MarkdownInlineRun(
    string Text,
    bool Bold = false,
    bool Italic = false,
    bool Code = false,
    bool Strikethrough = false,
    string? LinkUrl = null);

public sealed record MarkdownListItemBlock(
    string MarkerText,
    int NestingLevel,
    IReadOnlyList<MarkdownInlineRun> Runs,
    IReadOnlyList<MarkdownDocumentBlock> SubBlocks);

public sealed record MarkdownTableCellModel(
    IReadOnlyList<MarkdownInlineRun> Runs,
    bool IsHeader = false);

public sealed record MarkdownTableRowModel(
    IReadOnlyList<MarkdownTableCellModel> Cells,
    bool IsHeader = false);

public sealed record MarkdownDocumentBlock(
    MarkdownBlockKind Kind,
    int HeadingLevel = 0,
    IReadOnlyList<MarkdownInlineRun>? Runs = null,
    MarkdownListStyle ListStyle = MarkdownListStyle.Bullet,
    IReadOnlyList<MarkdownListItemBlock>? ListItems = null,
    IReadOnlyList<MarkdownTableColumnAlignment>? ColumnAlignments = null,
    IReadOnlyList<MarkdownTableRowModel>? TableRows = null,
    string? CodeLanguage = null);

public static class MarkdownDocumentLayout
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseEmphasisExtras()
        .UseTaskLists()
        .UseAutoLinks()
        .Build();

    private static readonly Regex BareSandboxPathRegex = new(
        @"\bsandbox:(?://)?(?:/mnt/data/|/)?(?<file>[^\s\)\]>""'`]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<MarkdownDocumentBlock> Parse(string? markdown, string? deduplicateDocumentTitle = null)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return [];

        string normalized = NormalizeLineEndings(markdown);
        var document = Markdown.Parse(normalized, Pipeline);
        var rawBlocks = ConvertContainerBlocks(document, nestingLevel: 0);
        var mergedBlocks = PostProcessLetteredLists(rawBlocks, nestingLevel: 0);

        if (!string.IsNullOrWhiteSpace(deduplicateDocumentTitle) &&
            mergedBlocks.Count > 0 &&
            mergedBlocks[0].Kind == MarkdownBlockKind.Heading &&
            mergedBlocks[0].HeadingLevel is 1 or 2)
        {
            string headingPlain = GetPlainText(mergedBlocks[0].Runs);
            if (TitlesMatchForDeduplication(headingPlain, deduplicateDocumentTitle))
            {
                return mergedBlocks.Skip(1).ToList();
            }
        }

        return mergedBlocks;
    }

    public static IReadOnlyList<MarkdownInlineRun> ParseInlines(string? inlineMarkdown)
    {
        if (string.IsNullOrEmpty(inlineMarkdown))
            return [];

        string normalized = NormalizeLineEndings(inlineMarkdown).Trim();
        if (normalized.Length == 0)
            return [];

        // Strip leading ATX heading hashes if a caller passed "# Title" to an inline field
        if (normalized[0] == '#')
        {
            int hashes = 0;
            while (hashes < normalized.Length && hashes < 6 && normalized[hashes] == '#')
                hashes++;
            if (hashes < normalized.Length && char.IsWhiteSpace(normalized[hashes]))
                normalized = normalized[hashes..].TrimStart();
        }

        var doc = Markdown.Parse(normalized, Pipeline);
        var runs = new List<MarkdownInlineRun>();
        bool firstBlock = true;

        foreach (var block in doc)
        {
            if (!firstBlock && runs.Count > 0)
                AppendOrMergeRun(runs, new MarkdownInlineRun(" "));
            firstBlock = false;

            if (block is LeafBlock { Inline: { } container })
            {
                CollectRunsFromContainerInline(container, bold: false, italic: false, strikethrough: false, linkUrl: null, softBreakAsNewline: false, runs);
            }
            else if (block is CodeBlock cb)
            {
                string code = ExtractCodeBlockText(cb);
                if (code.Length > 0)
                    AppendOrMergeRun(runs, new MarkdownInlineRun(code, Code: true));
            }
        }

        return runs.Count > 0 ? runs : [new MarkdownInlineRun(RewriteBareSandboxTokens(normalized))];
    }

    public static string StripMarkdownInlineFormatting(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        return GetPlainText(ParseInlines(raw)).Trim();
    }

    public static string GetPlainText(IEnumerable<MarkdownInlineRun>? runs)
    {
        if (runs is null)
            return "";

        var sb = new StringBuilder();
        foreach (var r in runs)
        {
            sb.Append(r.Text);
        }

        return sb.ToString();
    }

    public static bool IsSandboxOrDeadLocalUri(string? rawUri, out string? fileNameHint)
    {
        fileNameHint = null;
        if (string.IsNullOrWhiteSpace(rawUri))
            return false;

        string trimmed = rawUri.Trim();
        if (!trimmed.StartsWith("sandbox:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("attachment:", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string pathPart = trimmed;
        int colonIdx = pathPart.IndexOf(':');
        if (colonIdx >= 0)
            pathPart = pathPart[(colonIdx + 1)..];
        int queryIdx = pathPart.IndexOfAny(['?', '#']);
        if (queryIdx >= 0)
            pathPart = pathPart[..queryIdx];

        pathPart = pathPart.Replace('\\', '/').Trim('/');
        if (pathPart.Length > 0)
        {
            int lastSlash = pathPart.LastIndexOf('/');
            string leaf = lastSlash >= 0 ? pathPart[(lastSlash + 1)..] : pathPart;
            try
            {
                leaf = Uri.UnescapeDataString(leaf);
            }
            catch
            {
            }

            if (!string.IsNullOrWhiteSpace(leaf))
                fileNameHint = leaf;
        }

        return true;
    }

    // ==================== AST Block Conversion ====================

    private static List<MarkdownDocumentBlock> ConvertContainerBlocks(ContainerBlock container, int nestingLevel)
    {
        var blocks = new List<MarkdownDocumentBlock>();

        foreach (var block in container)
        {
            switch (block)
            {
                case HeadingBlock heading:
                {
                    int clampedLevel = Math.Clamp(heading.Level, 1, 4);
                    var runs = new List<MarkdownInlineRun>();
                    if (heading.Inline is not null)
                    {
                        CollectRunsFromContainerInline(
                            heading.Inline,
                            bold: false,
                            italic: false,
                            strikethrough: false,
                            linkUrl: null,
                            softBreakAsNewline: false,
                            runs);
                    }

                    TrimSurroundingWhitespaceInRuns(runs);
                    if (runs.Count > 0)
                    {
                        blocks.Add(new MarkdownDocumentBlock(
                            Kind: MarkdownBlockKind.Heading,
                            HeadingLevel: clampedLevel,
                            Runs: runs));
                    }
                    break;
                }

                case ParagraphBlock para:
                {
                    ConvertParagraphWithOptionalLetteredItems(para, nestingLevel, blocks);
                    break;
                }

                case ListBlock listBlock:
                {
                    var converted = ConvertListBlock(listBlock, nestingLevel);
                    if (converted.ListItems is { Count: > 0 })
                        blocks.Add(converted);
                    break;
                }

                case Table table:
                {
                    var convertedTable = ConvertTableBlock(table);
                    if (convertedTable is not null)
                        blocks.Add(convertedTable);
                    break;
                }

                case FencedCodeBlock fenced:
                {
                    string lang = fenced.Info?.Trim() ?? "";
                    string code = ExtractCodeBlockText(fenced);
                    blocks.Add(new MarkdownDocumentBlock(
                        Kind: MarkdownBlockKind.CodeBlock,
                        Runs: [new MarkdownInlineRun(code, Code: true)],
                        CodeLanguage: string.IsNullOrEmpty(lang) ? null : lang));
                    break;
                }

                case CodeBlock codeBlock:
                {
                    string code = ExtractCodeBlockText(codeBlock);
                    blocks.Add(new MarkdownDocumentBlock(
                        Kind: MarkdownBlockKind.CodeBlock,
                        Runs: [new MarkdownInlineRun(code, Code: true)]));
                    break;
                }

                case QuoteBlock quote:
                {
                    var innerBlocks = ConvertContainerBlocks(quote, nestingLevel);
                    var quoteRuns = new List<MarkdownInlineRun>();
                    foreach (var ib in innerBlocks)
                    {
                        if (ib.Runs is { Count: > 0 })
                        {
                            if (quoteRuns.Count > 0)
                                AppendOrMergeRun(quoteRuns, new MarkdownInlineRun("\n", Italic: true));
                            foreach (var r in ib.Runs)
                                AppendOrMergeRun(quoteRuns, r with { Italic = true });
                        }
                        else if (ib.Kind == MarkdownBlockKind.List && ib.ListItems is { Count: > 0 })
                        {
                            foreach (var li in ib.ListItems)
                            {
                                if (quoteRuns.Count > 0)
                                    AppendOrMergeRun(quoteRuns, new MarkdownInlineRun("\n", Italic: true));
                                AppendOrMergeRun(quoteRuns, new MarkdownInlineRun($"{li.MarkerText} ", Bold: true, Italic: true));
                                foreach (var r in li.Runs)
                                    AppendOrMergeRun(quoteRuns, r with { Italic = true });
                            }
                        }
                    }

                    if (quoteRuns.Count > 0)
                    {
                        blocks.Add(new MarkdownDocumentBlock(
                            Kind: MarkdownBlockKind.BlockQuote,
                            Runs: quoteRuns));
                    }
                    break;
                }

                case ThematicBreakBlock:
                {
                    blocks.Add(new MarkdownDocumentBlock(Kind: MarkdownBlockKind.ThematicBreak));
                    break;
                }
            }
        }

        return blocks;
    }

    private static void ConvertParagraphWithOptionalLetteredItems(
        ParagraphBlock para,
        int nestingLevel,
        List<MarkdownDocumentBlock> sink)
    {
        if (para.Inline is null)
            return;

        var lineGroups = SplitInlineLinesOnSoftBreaks(para.Inline);
        if (lineGroups.Count == 0)
            return;

        // Check whether any line starts with a lettered marker (a. / b. / c. or sequential A. / B.)
        var lineMarkers = new (bool IsLettered, char Letter, char Delim, int StripChars)[lineGroups.Count];
        int uppercaseMarkerCount = 0;
        char expectedNextUpper = '\0';
        int sequentialUpperCount = 0;

        for (int i = 0; i < lineGroups.Count; i++)
        {
            string linePlain = GetPlainText(lineGroups[i]).TrimStart();
            if (TryMatchLetteredPrefix(linePlain, out char letter, out char delim, out int prefixLen))
            {
                if (char.IsLower(letter) || delim == ')')
                {
                    lineMarkers[i] = (true, letter, delim, prefixLen);
                }
                else
                {
                    uppercaseMarkerCount++;
                    if (sequentialUpperCount == 0 && letter is 'A' or 'B')
                    {
                        sequentialUpperCount = 1;
                        expectedNextUpper = (char)(letter + 1);
                    }
                    else if (letter == expectedNextUpper)
                    {
                        sequentialUpperCount++;
                        expectedNextUpper = (char)(letter + 1);
                    }

                    lineMarkers[i] = (false, letter, delim, prefixLen);
                }
            }
        }

        if (sequentialUpperCount >= 2 || (uppercaseMarkerCount >= 2 && lineGroups.Count == uppercaseMarkerCount))
        {
            for (int i = 0; i < lineMarkers.Length; i++)
            {
                if (lineMarkers[i].Letter != '\0')
                    lineMarkers[i].IsLettered = true;
            }
        }

        if (!lineMarkers.Any(static m => m.IsLettered))
        {
            var mergedParaRuns = JoinLineGroupsWithSpaces(lineGroups);
            TrimSurroundingWhitespaceInRuns(mergedParaRuns);
            if (mergedParaRuns.Count > 0)
            {
                sink.Add(new MarkdownDocumentBlock(
                    Kind: MarkdownBlockKind.Paragraph,
                    Runs: mergedParaRuns));
            }
            return;
        }

        var pendingProseLines = new List<List<MarkdownInlineRun>>();
        var pendingListItems = new List<MarkdownListItemBlock>();

        void FlushPendingProse()
        {
            if (pendingProseLines.Count == 0)
                return;
            var proseRuns = JoinLineGroupsWithSpaces(pendingProseLines);
            TrimSurroundingWhitespaceInRuns(proseRuns);
            if (proseRuns.Count > 0)
            {
                sink.Add(new MarkdownDocumentBlock(
                    Kind: MarkdownBlockKind.Paragraph,
                    Runs: proseRuns));
            }
            pendingProseLines.Clear();
        }

        for (int i = 0; i < lineGroups.Count; i++)
        {
            var marker = lineMarkers[i];
            if (marker.IsLettered)
            {
                FlushPendingProse();
                var strippedRuns = StripLeadingCharactersFromRuns(lineGroups[i], marker.StripChars);
                TrimSurroundingWhitespaceInRuns(strippedRuns);
                pendingListItems.Add(new MarkdownListItemBlock(
                    MarkerText: $"{marker.Letter}.",
                    NestingLevel: nestingLevel,
                    Runs: strippedRuns,
                    SubBlocks: []));
            }
            else if (pendingListItems.Count > 0)
            {
                // Continuation line of the active lettered list item
                var last = pendingListItems[^1];
                var combined = last.Runs.ToList();
                if (combined.Count > 0 && lineGroups[i].Count > 0)
                    AppendOrMergeRun(combined, new MarkdownInlineRun(" "));
                foreach (var r in lineGroups[i])
                    AppendOrMergeRun(combined, r);
                TrimSurroundingWhitespaceInRuns(combined);
                pendingListItems[^1] = last with { Runs = combined };
            }
            else
            {
                pendingProseLines.Add(lineGroups[i]);
            }
        }

        FlushPendingProse();
        if (pendingListItems.Count > 0)
        {
            sink.Add(new MarkdownDocumentBlock(
                Kind: MarkdownBlockKind.List,
                ListStyle: MarkdownListStyle.Lettered,
                ListItems: pendingListItems));
        }
    }

    private static MarkdownDocumentBlock ConvertListBlock(ListBlock listBlock, int nestingLevel)
    {
        MarkdownListStyle style;
        int startNumber = 1;
        char startLetter = 'a';

        if (listBlock.IsOrdered)
        {
            if (listBlock.BulletType is 'a' or 'A')
            {
                style = MarkdownListStyle.Lettered;
                startLetter = listBlock.BulletType;
                if (!string.IsNullOrEmpty(listBlock.OrderedStart) && char.IsAsciiLetter(listBlock.OrderedStart[0]))
                    startLetter = listBlock.OrderedStart[0];
            }
            else
            {
                style = MarkdownListStyle.Numbered;
                if (!string.IsNullOrEmpty(listBlock.OrderedStart) &&
                    int.TryParse(listBlock.OrderedStart, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedStart))
                {
                    startNumber = parsedStart;
                }
            }
        }
        else
        {
            style = MarkdownListStyle.Bullet;
        }

        var items = new List<MarkdownListItemBlock>();
        int offset = 0;

        foreach (var child in listBlock)
        {
            if (child is not ListItemBlock li)
                continue;

            string defaultMarker = style switch
            {
                MarkdownListStyle.Numbered => $"{startNumber + offset}.",
                MarkdownListStyle.Lettered => FormatLetterMarker(startLetter, offset),
                _ => nestingLevel switch
                {
                    0 => "•",
                    1 => "–",
                    _ => "▪"
                }
            };
            offset++;

            string? taskMarkerOverride = null;
            var primaryRuns = new List<MarkdownInlineRun>();
            var subBlocks = new List<MarkdownDocumentBlock>();
            bool consumedPrimaryParagraph = false;

            foreach (var sub in li)
            {
                if (!consumedPrimaryParagraph && sub is ParagraphBlock firstPara && firstPara.Inline is not null)
                {
                    consumedPrimaryParagraph = true;
                    if (TryExtractTaskListPrefix(firstPara.Inline, out bool isChecked))
                    {
                        taskMarkerOverride = isChecked ? "[x]" : "[ ]";
                    }

                    var paraConverted = new List<MarkdownDocumentBlock>();
                    ConvertParagraphWithOptionalLetteredItems(firstPara, nestingLevel + 1, paraConverted);
                    if (paraConverted.Count > 0 && paraConverted[0].Kind == MarkdownBlockKind.Paragraph)
                    {
                        primaryRuns.AddRange(paraConverted[0].Runs ?? []);
                        for (int k = 1; k < paraConverted.Count; k++)
                            subBlocks.Add(paraConverted[k]);
                    }
                    else
                    {
                        subBlocks.AddRange(paraConverted);
                    }
                }
                else if (sub is ListBlock nestedList)
                {
                    var convNested = ConvertListBlock(nestedList, nestingLevel + 1);
                    if (convNested.ListItems is { Count: > 0 })
                        subBlocks.Add(convNested);
                }
                else if (sub is ParagraphBlock extraPara)
                {
                    ConvertParagraphWithOptionalLetteredItems(extraPara, nestingLevel + 1, subBlocks);
                }
                else
                {
                    var wrapper = new QuoteBlock(null);
                    // Convert standalone code/table/quote inside list item directly
                    subBlocks.AddRange(ConvertSingleChildBlock(sub, nestingLevel + 1));
                    _ = wrapper;
                }
            }

            subBlocks = PostProcessLetteredLists(subBlocks, nestingLevel + 1);
            TrimSurroundingWhitespaceInRuns(primaryRuns);

            items.Add(new MarkdownListItemBlock(
                MarkerText: taskMarkerOverride ?? defaultMarker,
                NestingLevel: nestingLevel,
                Runs: primaryRuns,
                SubBlocks: subBlocks));
        }

        return new MarkdownDocumentBlock(
            Kind: MarkdownBlockKind.List,
            ListStyle: style,
            ListItems: items);
    }

    private static List<MarkdownDocumentBlock> ConvertSingleChildBlock(Block sub, int nestingLevel)
    {
        var list = new List<MarkdownDocumentBlock>();
        switch (sub)
        {
            case Table tbl:
                if (ConvertTableBlock(tbl) is { } ct)
                    list.Add(ct);
                break;
            case FencedCodeBlock fcb:
                string lang = fcb.Info?.Trim() ?? "";
                list.Add(new MarkdownDocumentBlock(
                    Kind: MarkdownBlockKind.CodeBlock,
                    Runs: [new MarkdownInlineRun(ExtractCodeBlockText(fcb), Code: true)],
                    CodeLanguage: string.IsNullOrEmpty(lang) ? null : lang));
                break;
            case CodeBlock cb:
                list.Add(new MarkdownDocumentBlock(
                    Kind: MarkdownBlockKind.CodeBlock,
                    Runs: [new MarkdownInlineRun(ExtractCodeBlockText(cb), Code: true)]));
                break;
            case QuoteBlock qb:
                list.AddRange(ConvertContainerBlocks(qb, nestingLevel));
                break;
        }

        return list;
    }

    private static MarkdownDocumentBlock? ConvertTableBlock(Table table)
    {
        int maxCols = 0;
        foreach (var rowObj in table)
        {
            if (rowObj is TableRow tr)
            {
                int count = tr.Count;
                if (count > maxCols)
                    maxCols = count;
            }
        }

        if (maxCols == 0)
            return null;

        var alignments = new List<MarkdownTableColumnAlignment>(maxCols);
        for (int c = 0; c < maxCols; c++)
        {
            var def = c < table.ColumnDefinitions.Count ? table.ColumnDefinitions[c] : null;
            var align = def?.Alignment switch
            {
                TableColumnAlign.Center => MarkdownTableColumnAlignment.Center,
                TableColumnAlign.Right => MarkdownTableColumnAlignment.Right,
                _ => MarkdownTableColumnAlignment.Left
            };
            alignments.Add(align);
        }

        var rows = new List<MarkdownTableRowModel>();
        foreach (var rowObj in table)
        {
            if (rowObj is not TableRow tr)
                continue;

            bool isHeader = tr.IsHeader;
            var cells = new List<MarkdownTableCellModel>(maxCols);
            int cellIdx = 0;
            foreach (var cellObj in tr)
            {
                if (cellObj is not TableCell tc)
                    continue;
                if (cellIdx >= maxCols)
                    break;

                var cellRuns = ExtractTableCellRuns(tc);
                cells.Add(new MarkdownTableCellModel(cellRuns, IsHeader: isHeader));
                cellIdx++;
            }

            while (cells.Count < maxCols)
            {
                cells.Add(new MarkdownTableCellModel([], IsHeader: isHeader));
            }

            rows.Add(new MarkdownTableRowModel(cells, IsHeader: isHeader));
        }

        if (rows.Count == 0)
            return null;

        return new MarkdownDocumentBlock(
            Kind: MarkdownBlockKind.Table,
            ColumnAlignments: alignments,
            TableRows: rows);
    }

    private static List<MarkdownInlineRun> ExtractTableCellRuns(TableCell tc)
    {
        var runs = new List<MarkdownInlineRun>();
        bool first = true;
        foreach (var sub in tc)
        {
            if (!first && runs.Count > 0)
                AppendOrMergeRun(runs, new MarkdownInlineRun("\n"));
            first = false;

            if (sub is LeafBlock { Inline: { } inlines })
            {
                CollectRunsFromContainerInline(
                    inlines,
                    bold: false,
                    italic: false,
                    strikethrough: false,
                    linkUrl: null,
                    softBreakAsNewline: false,
                    runs);
            }
            else if (sub is CodeBlock cb)
            {
                AppendOrMergeRun(runs, new MarkdownInlineRun(ExtractCodeBlockText(cb), Code: true));
            }
        }

        TrimSurroundingWhitespaceInRuns(runs);
        return runs;
    }

    private static List<MarkdownDocumentBlock> PostProcessLetteredLists(List<MarkdownDocumentBlock> input, int nestingLevel)
    {
        if (input.Count == 0)
            return input;

        // Pass 1: Detect adjacent uppercase A., B., C. paragraphs separated by blank lines
        var stage1 = new List<MarkdownDocumentBlock>(input.Count);
        int idx = 0;
        while (idx < input.Count)
        {
            if (input[idx].Kind == MarkdownBlockKind.Paragraph &&
                TryMatchLetteredPrefix(GetPlainText(input[idx].Runs).TrimStart(), out char firstLet, out char firstDelim, out int firstPrefixLen) &&
                char.IsUpper(firstLet) && firstLet == 'A')
            {
                int scan = idx + 1;
                char expected = 'B';
                while (scan < input.Count &&
                       input[scan].Kind == MarkdownBlockKind.Paragraph &&
                       TryMatchLetteredPrefix(GetPlainText(input[scan].Runs).TrimStart(), out char nextLet, out _, out _) &&
                       nextLet == expected)
                {
                    scan++;
                    expected = (char)(expected + 1);
                }

                if (scan - idx >= 2)
                {
                    var letterItems = new List<MarkdownListItemBlock>(scan - idx);
                    for (int k = idx; k < scan; k++)
                    {
                        var pRuns = (input[k].Runs ?? []).ToList();
                        TryMatchLetteredPrefix(GetPlainText(pRuns).TrimStart(), out char letK, out _, out int lenK);
                        var stripped = StripLeadingCharactersFromRuns(pRuns, lenK);
                        TrimSurroundingWhitespaceInRuns(stripped);
                        letterItems.Add(new MarkdownListItemBlock($"{letK}.", nestingLevel, stripped, []));
                    }

                    stage1.Add(new MarkdownDocumentBlock(
                        Kind: MarkdownBlockKind.List,
                        ListStyle: MarkdownListStyle.Lettered,
                        ListItems: letterItems));
                    idx = scan;
                    continue;
                }

                _ = firstDelim;
                _ = firstPrefixLen;
            }

            stage1.Add(input[idx]);
            idx++;
        }

        // Pass 2: Merge consecutive Lettered list blocks at the same level
        var merged = new List<MarkdownDocumentBlock>(stage1.Count);
        foreach (var block in stage1)
        {
            if (block.Kind == MarkdownBlockKind.List &&
                block.ListStyle == MarkdownListStyle.Lettered &&
                merged.Count > 0 &&
                merged[^1].Kind == MarkdownBlockKind.List &&
                merged[^1].ListStyle == MarkdownListStyle.Lettered)
            {
                var combined = new List<MarkdownListItemBlock>(
                    (merged[^1].ListItems?.Count ?? 0) + (block.ListItems?.Count ?? 0));
                if (merged[^1].ListItems is not null)
                    combined.AddRange(merged[^1].ListItems!);
                if (block.ListItems is not null)
                    combined.AddRange(block.ListItems!);
                merged[^1] = merged[^1] with { ListItems = combined };
            }
            else
            {
                merged.Add(block);
            }
        }

        return merged;
    }

    // ==================== Inline Traversal ====================

    private static List<List<MarkdownInlineRun>> SplitInlineLinesOnSoftBreaks(ContainerInline container)
    {
        var lines = new List<List<MarkdownInlineRun>>();
        var currentLine = new List<MarkdownInlineRun>();

        foreach (var inline in container)
        {
            if (inline is LineBreakInline lb && !lb.IsHard)
            {
                TrimSurroundingWhitespaceInRuns(currentLine);
                if (currentLine.Count > 0)
                    lines.Add(currentLine);
                currentLine = [];
                continue;
            }

            CollectSingleInline(inline, bold: false, italic: false, strikethrough: false, linkUrl: null, softBreakAsNewline: false, currentLine);
        }

        TrimSurroundingWhitespaceInRuns(currentLine);
        if (currentLine.Count > 0)
            lines.Add(currentLine);

        return lines;
    }

    private static List<MarkdownInlineRun> JoinLineGroupsWithSpaces(List<List<MarkdownInlineRun>> groups)
    {
        var result = new List<MarkdownInlineRun>();
        for (int i = 0; i < groups.Count; i++)
        {
            if (groups[i].Count == 0)
                continue;
            if (result.Count > 0)
                AppendOrMergeRun(result, new MarkdownInlineRun(" "));
            foreach (var r in groups[i])
                AppendOrMergeRun(result, r);
        }

        return result;
    }

    private static void CollectRunsFromContainerInline(
        ContainerInline container,
        bool bold,
        bool italic,
        bool strikethrough,
        string? linkUrl,
        bool softBreakAsNewline,
        List<MarkdownInlineRun> sink)
    {
        foreach (var inline in container)
        {
            CollectSingleInline(inline, bold, italic, strikethrough, linkUrl, softBreakAsNewline, sink);
        }
    }

    private static void CollectSingleInline(
        Inline inline,
        bool bold,
        bool italic,
        bool strikethrough,
        string? linkUrl,
        bool softBreakAsNewline,
        List<MarkdownInlineRun> sink)
    {
        switch (inline)
        {
            case TaskList:
                // Handled at ListItemBlock marker level so marker is clean "[x]" / "[ ]"
                break;

            case LiteralInline lit:
            {
                string raw = lit.Content.Text.Substring(lit.Content.Start, lit.Content.Length);
                string cleaned = RewriteBareSandboxTokens(raw);
                if (cleaned.Length > 0)
                {
                    AppendOrMergeRun(sink, new MarkdownInlineRun(
                        Text: cleaned,
                        Bold: bold,
                        Italic: italic,
                        Code: false,
                        Strikethrough: strikethrough,
                        LinkUrl: linkUrl));
                }
                break;
            }

            case EmphasisInline emp:
            {
                bool nextBold = bold;
                bool nextItalic = italic;
                bool nextStrike = strikethrough;

                if (emp.DelimiterChar == '~')
                {
                    nextStrike = true;
                }
                else if (emp.DelimiterChar is '*' or '_')
                {
                    if (emp.DelimiterCount >= 3)
                    {
                        nextBold = true;
                        nextItalic = true;
                    }
                    else if (emp.DelimiterCount == 2)
                    {
                        nextBold = true;
                    }
                    else
                    {
                        nextItalic = true;
                    }
                }

                CollectRunsFromContainerInline(emp, nextBold, nextItalic, nextStrike, linkUrl, softBreakAsNewline, sink);
                break;
            }

            case CodeInline code:
            {
                string content = RewriteBareSandboxTokens(code.Content);
                if (content.Length > 0)
                {
                    AppendOrMergeRun(sink, new MarkdownInlineRun(
                        Text: content,
                        Bold: bold,
                        Italic: italic,
                        Code: true,
                        Strikethrough: strikethrough,
                        LinkUrl: linkUrl));
                }
                break;
            }

            case LinkInline link:
            {
                string? rawUrl = link.Url?.Trim();
                bool isSandbox = IsSandboxOrDeadLocalUri(rawUrl, out string? fileHint);
                string? effectiveUrl = isSandbox || string.IsNullOrWhiteSpace(rawUrl) ? null : rawUrl;

                var linkRuns = new List<MarkdownInlineRun>();
                CollectRunsFromContainerInline(link, bold, italic, strikethrough, effectiveUrl, softBreakAsNewline, linkRuns);
                if (linkRuns.Count == 0 || linkRuns.All(static r => string.IsNullOrWhiteSpace(r.Text)))
                {
                    string fallbackLabel = isSandbox
                        ? (fileHint ?? "Artifact")
                        : (effectiveUrl ?? "");
                    if (fallbackLabel.Length > 0)
                    {
                        AppendOrMergeRun(sink, new MarkdownInlineRun(
                            Text: fallbackLabel,
                            Bold: bold,
                            Italic: italic,
                            Code: false,
                            Strikethrough: strikethrough,
                            LinkUrl: effectiveUrl));
                    }
                }
                else
                {
                    foreach (var r in linkRuns)
                        AppendOrMergeRun(sink, r);
                }
                break;
            }

            case AutolinkInline auto:
            {
                string rawUrl = auto.Url?.Trim() ?? "";
                if (IsSandboxOrDeadLocalUri(rawUrl, out string? fileHint))
                {
                    AppendOrMergeRun(sink, new MarkdownInlineRun(
                        Text: fileHint ?? "Artifact",
                        Bold: bold,
                        Italic: italic,
                        Strikethrough: strikethrough));
                }
                else if (rawUrl.Length > 0)
                {
                    AppendOrMergeRun(sink, new MarkdownInlineRun(
                        Text: rawUrl,
                        Bold: bold,
                        Italic: italic,
                        Strikethrough: strikethrough,
                        LinkUrl: rawUrl));
                }
                break;
            }

            case LineBreakInline lb:
            {
                string brText = lb.IsHard || softBreakAsNewline ? "\n" : " ";
                AppendOrMergeRun(sink, new MarkdownInlineRun(
                    Text: brText,
                    Bold: bold,
                    Italic: italic,
                    Strikethrough: strikethrough,
                    LinkUrl: linkUrl));
                break;
            }

            case HtmlEntityInline entity:
            {
                string transcoded = entity.Transcoded.ToString();
                if (transcoded.Length > 0)
                {
                    AppendOrMergeRun(sink, new MarkdownInlineRun(
                        Text: transcoded,
                        Bold: bold,
                        Italic: italic,
                        Strikethrough: strikethrough,
                        LinkUrl: linkUrl));
                }
                break;
            }

            case HtmlInline html:
            {
                string tag = html.Tag?.Trim() ?? "";
                if (tag.StartsWith("<br", StringComparison.OrdinalIgnoreCase))
                {
                    AppendOrMergeRun(sink, new MarkdownInlineRun("\n", Bold: bold, Italic: italic, Strikethrough: strikethrough, LinkUrl: linkUrl));
                }
                break;
            }

            case ContainerInline nested:
            {
                CollectRunsFromContainerInline(nested, bold, italic, strikethrough, linkUrl, softBreakAsNewline, sink);
                break;
            }
        }
    }

    // ==================== Utilities ====================

    private static bool TryExtractTaskListPrefix(ContainerInline container, out bool isChecked)
    {
        foreach (var child in container)
        {
            if (child is TaskList tl)
            {
                isChecked = tl.Checked;
                return true;
            }

            break;
        }

        isChecked = false;
        return false;
    }

    private static bool TryMatchLetteredPrefix(string text, out char letter, out char delimiter, out int prefixLength)
    {
        letter = '\0';
        delimiter = '\0';
        prefixLength = 0;

        if (text.Length < 3)
            return false;

        char c0 = text[0];
        char c1 = text[1];
        if (!char.IsAsciiLetter(c0) || c1 is not ('.' or ')') || !char.IsWhiteSpace(text[2]))
            return false;

        int wsEnd = 2;
        while (wsEnd < text.Length && (text[wsEnd] == ' ' || text[wsEnd] == '\t'))
            wsEnd++;

        if (wsEnd >= text.Length)
            return false;

        letter = c0;
        delimiter = c1;
        prefixLength = wsEnd;
        return true;
    }

    private static List<MarkdownInlineRun> StripLeadingCharactersFromRuns(IReadOnlyList<MarkdownInlineRun> runs, int charsToStrip)
    {
        var result = new List<MarkdownInlineRun>(runs.Count);
        int remaining = charsToStrip;
        bool trimmedLeadingWs = false;

        foreach (var r in runs)
        {
            string t = r.Text;
            if (!trimmedLeadingWs)
            {
                int lead = 0;
                while (lead < t.Length && (t[lead] == ' ' || t[lead] == '\t'))
                    lead++;
                if (lead > 0)
                    t = t[lead..];
                if (t.Length > 0)
                    trimmedLeadingWs = true;
            }

            if (t.Length == 0)
                continue;

            if (remaining > 0)
            {
                if (t.Length <= remaining)
                {
                    remaining -= t.Length;
                    continue;
                }

                t = t[remaining..];
                remaining = 0;
            }

            if (t.Length > 0)
                AppendOrMergeRun(result, r with { Text = t });
        }

        return result;
    }

    private static void AppendOrMergeRun(List<MarkdownInlineRun> runs, MarkdownInlineRun candidate)
    {
        if (string.IsNullOrEmpty(candidate.Text))
            return;

        if (runs.Count > 0)
        {
            var prev = runs[^1];
            if (prev.Bold == candidate.Bold &&
                prev.Italic == candidate.Italic &&
                prev.Code == candidate.Code &&
                prev.Strikethrough == candidate.Strikethrough &&
                string.Equals(prev.LinkUrl, candidate.LinkUrl, StringComparison.Ordinal))
            {
                runs[^1] = prev with { Text = prev.Text + candidate.Text };
                return;
            }
        }

        runs.Add(candidate);
    }

    private static void TrimSurroundingWhitespaceInRuns(List<MarkdownInlineRun> runs)
    {
        while (runs.Count > 0)
        {
            string trimmedStart = runs[0].Text.TrimStart(' ', '\t');
            if (trimmedStart.Length == 0)
            {
                runs.RemoveAt(0);
                continue;
            }

            if (trimmedStart.Length != runs[0].Text.Length)
                runs[0] = runs[0] with { Text = trimmedStart };
            break;
        }

        while (runs.Count > 0)
        {
            string trimmedEnd = runs[^1].Text.TrimEnd(' ', '\t');
            if (trimmedEnd.Length == 0)
            {
                runs.RemoveAt(runs.Count - 1);
                continue;
            }

            if (trimmedEnd.Length != runs[^1].Text.Length)
                runs[^1] = runs[^1] with { Text = trimmedEnd };
            break;
        }
    }

    private static string ExtractCodeBlockText(LeafBlock codeBlock)
    {
        var lines = codeBlock.Lines;
        if (lines.Count == 0)
            return "";

        var sb = new StringBuilder();
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0)
                sb.Append('\n');
            var slice = lines.Lines[i].Slice;
            if (slice.Text is not null && slice.Length > 0)
                sb.Append(slice.Text.AsSpan(slice.Start, slice.Length));
        }

        return sb.ToString().TrimEnd('\r', '\n');
    }

    private static string FormatLetterMarker(char startLetter, int offset)
    {
        bool upper = char.IsUpper(startLetter);
        char baseChar = upper ? 'A' : 'a';
        int idx = Math.Max(0, char.ToLowerInvariant(startLetter) - 'a') + offset;
        char ch = (char)(baseChar + (idx % 26));
        return $"{ch}.";
    }

    private static bool TitlesMatchForDeduplication(string headingText, string documentTitle)
    {
        string normH = NormalizeTitleKey(headingText);
        string normT = NormalizeTitleKey(documentTitle);
        if (normH.Length == 0 || normT.Length == 0)
            return false;
        return string.Equals(normH, normT, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeTitleKey(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char ch in value)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString();
    }

    private static string RewriteBareSandboxTokens(string input)
    {
        if (string.IsNullOrEmpty(input) || input.IndexOf("sandbox:", StringComparison.OrdinalIgnoreCase) < 0)
            return input;

        return BareSandboxPathRegex.Replace(input, static m =>
        {
            string file = m.Groups["file"].Value.TrimEnd('.', ',', ';', ':');
            int slash = file.LastIndexOf('/');
            return slash >= 0 ? file[(slash + 1)..] : file;
        });
    }

    private static string NormalizeLineEndings(string text) =>
        (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}
