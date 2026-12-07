using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Kittex.Core;

public static class WorkDiffEngine
{
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md", ".markdown", ".txt", ".rst", ".adoc", ".asciidoc", ".org",
        ".tex", ".rtf", ".csv", ".tsv", ".log"
    };

    private static readonly HashSet<string> CodingExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".fs", ".vb", ".csproj", ".fsproj", ".vbproj", ".sln", ".slnx", ".props", ".targets",
        ".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".json", ".jsonl",
        ".py", ".pyi", ".rs", ".go", ".java", ".kt", ".kts", ".swift", ".c", ".cpp", ".cc", ".cxx", ".h", ".hpp",
        ".axaml", ".xaml", ".xml", ".svg", ".css", ".scss", ".less",
        ".toml", ".yaml", ".yml", ".ini", ".cfg", ".editorconfig",
        ".ps1", ".psm1", ".sh", ".bash", ".zsh", ".bat", ".cmd", ".sql", ".graphql", ".proto", ".dockerfile"
    };

    private static readonly HashSet<string> KnownBinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".dib", ".ico", ".cur", ".tif", ".tiff",
        ".pdf", ".zip", ".7z", ".tar", ".gz", ".bz2", ".xz", ".nupkg",
        ".exe", ".dll", ".pdb", ".so", ".dylib", ".obj", ".lib", ".a", ".wasm",
        ".sqlite", ".db", ".woff", ".woff2", ".ttf", ".otf", ".mp3", ".mp4", ".wav"
    };

    private static readonly string[] CodeRepoMarkerFiles =
    [
        "package.json", "tsconfig.json", "Cargo.toml", "pyproject.toml",
        "go.mod", "CMakeLists.txt", "Makefile", "global.json", "Directory.Build.props"
    ];

    internal enum DiffOpKind : byte
    {
        Equal,
        Delete,
        Insert
    }

    internal readonly record struct DiffOp(DiffOpKind Kind, string Text, int OldIndex, int NewIndex);

    public static bool IsUtf8Text(ReadOnlySpan<byte> bytes) =>
        TryDecodeDiffText(bytes, out _);

    public static bool TryDecodeDiffText(ReadOnlySpan<byte> bytes, out string text)
    {
        text = "";
        if (bytes.IsEmpty)
            return true;

        if (bytes.IndexOf((byte)0) >= 0)
            return false;

        ReadOnlySpan<byte> slice = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF
            ? bytes[3..]
            : bytes;

        try
        {
            text = StrictUtf8NoBom.GetString(slice);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return WorkspacePreviewLoader.TryDecodeTextPreview(bytes, isTruncatedSlice: false, out text);
        }
    }

    public static (int LinesAdded, int LinesRemoved) ComputeLineStats(string beforeText, string afterText)
    {
        string[] oldLines = SplitLines(beforeText ?? "");
        string[] newLines = SplitLines(afterText ?? "");
        if (oldLines.Length == 0 && newLines.Length == 0)
            return (0, 0);

        var ops = ComputeLineEditScript(oldLines, newLines);
        int added = 0;
        int removed = 0;
        foreach (var op in ops)
        {
            if (op.Kind == DiffOpKind.Insert)
                added++;
            else if (op.Kind == DiffOpKind.Delete)
                removed++;
        }

        return (added, removed);
    }

    public static (int LinesAdded, int LinesRemoved) ComputeLineStats(
        bool beforeExists,
        ReadOnlySpan<byte> beforeBytes,
        bool afterExists,
        ReadOnlySpan<byte> afterBytes)
    {
        string beforeText = "";
        if (beforeExists && !TryDecodeDiffText(beforeBytes, out beforeText))
            return (0, 0);

        string afterText = "";
        if (afterExists && !TryDecodeDiffText(afterBytes, out afterText))
            return (0, 0);

        return ComputeLineStats(beforeText, afterText);
    }

    public static WorkDiffPresentationKind DetectPresentationKind(
        string? projectRootPath,
        string relativePath,
        bool isUtf8Text = true)
    {
        if (!isUtf8Text)
            return WorkDiffPresentationKind.Binary;

        string trimmedPath = (relativePath ?? "").Trim();
        string ext = string.IsNullOrEmpty(trimmedPath) ? "" : Path.GetExtension(trimmedPath);
        string fileName = string.IsNullOrEmpty(trimmedPath) ? "" : Path.GetFileName(trimmedPath);

        if (!string.IsNullOrEmpty(ext) && KnownBinaryExtensions.Contains(ext))
            return WorkDiffPresentationKind.Binary;

        if (!string.IsNullOrEmpty(ext))
        {
            if (DocumentExtensions.Contains(ext))
                return WorkDiffPresentationKind.Document;

            if (CodingExtensions.Contains(ext))
                return WorkDiffPresentationKind.Coding;

            if (ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
            {
                return HasCodeRepositoryMarkers(projectRootPath)
                    ? WorkDiffPresentationKind.Coding
                    : WorkDiffPresentationKind.Document;
            }
        }

        if (fileName.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("Makefile", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals(".gitignore", StringComparison.OrdinalIgnoreCase))
        {
            return WorkDiffPresentationKind.Coding;
        }

        return DetectProjectKind(projectRootPath);
    }

    public static WorkDiffPresentationKind DetectProjectKind(string? projectRootPath)
    {
        if (string.IsNullOrWhiteSpace(projectRootPath) || !Directory.Exists(projectRootPath))
            return WorkDiffPresentationKind.Coding;

        if (HasCodeRepositoryMarkers(projectRootPath))
            return WorkDiffPresentationKind.Coding;

        try
        {
            int codeCount = 0;
            int docCount = 0;
            int scanned = 0;
            foreach (string file in Directory.EnumerateFiles(projectRootPath, "*", SearchOption.TopDirectoryOnly))
            {
                string ext = Path.GetExtension(file);
                if (CodingExtensions.Contains(ext))
                    codeCount++;
                else if (DocumentExtensions.Contains(ext) ||
                         ext.Equals(".html", StringComparison.OrdinalIgnoreCase) ||
                         ext.Equals(".htm", StringComparison.OrdinalIgnoreCase))
                    docCount++;

                if (++scanned >= 64)
                    break;
            }

            if (codeCount == 0 && docCount > 0)
                return WorkDiffPresentationKind.Document;
        }
        catch (Exception)
        {
        }

        return WorkDiffPresentationKind.Coding;
    }

    public static WorkRevisionDiffResult CompareTexts(
        string relativePath,
        string leftLabel,
        string leftSha256,
        byte[]? leftBytes,
        bool leftExists,
        string rightLabel,
        string rightSha256,
        byte[]? rightBytes,
        bool rightExists,
        WorkDiffPresentationKind? forcedPresentation = null,
        WorkDiffLayoutKind layout = WorkDiffLayoutKind.Unified,
        int? leftRevisionNumber = null,
        int? rightRevisionNumber = null,
        IReadOnlyList<WorkRevisionSnapshotInfo>? revisions = null,
        string? projectRootPath = null)
    {
        string normRel = NormalizeRelativePath(relativePath);
        string effLeftLabel = string.IsNullOrWhiteSpace(leftLabel) ? "left" : leftLabel.Trim();
        string effRightLabel = string.IsNullOrWhiteSpace(rightLabel) ? "right" : rightLabel.Trim();

        ReadOnlySpan<byte> leftSpan = leftExists && leftBytes is not null ? leftBytes : ReadOnlySpan<byte>.Empty;
        ReadOnlySpan<byte> rightSpan = rightExists && rightBytes is not null ? rightBytes : ReadOnlySpan<byte>.Empty;

        string effLeftSha = leftExists
            ? (!string.IsNullOrWhiteSpace(leftSha256) ? leftSha256.Trim().ToLowerInvariant() : Convert.ToHexStringLower(SHA256.HashData(leftSpan)))
            : "";
        string effRightSha = rightExists
            ? (!string.IsNullOrWhiteSpace(rightSha256) ? rightSha256.Trim().ToLowerInvariant() : Convert.ToHexStringLower(SHA256.HashData(rightSpan)))
            : "";

        string leftText = "";
        bool leftIsText = !leftExists || TryDecodeDiffText(leftSpan, out leftText);

        string rightText = "";
        bool rightIsText = !rightExists || TryDecodeDiffText(rightSpan, out rightText);

        bool bothText = leftIsText && rightIsText;
        WorkDiffPresentationKind presentation = !bothText
            ? WorkDiffPresentationKind.Binary
            : (forcedPresentation ?? DetectPresentationKind(projectRootPath, normRel, isUtf8Text: true));

        IReadOnlyList<WorkRevisionSnapshotInfo> revList = revisions ?? [];

        if (presentation == WorkDiffPresentationKind.Binary || !bothText)
        {
            string binaryUnified = BuildBinaryMetadataSummary(
                normRel,
                effLeftLabel,
                leftExists,
                leftSpan.Length,
                effLeftSha,
                effRightLabel,
                rightExists,
                rightSpan.Length,
                effRightSha);

            return new WorkRevisionDiffResult(
                RelativePath: normRel,
                PresentationKind: WorkDiffPresentationKind.Binary,
                Layout: layout,
                LeftLabel: effLeftLabel,
                RightLabel: effRightLabel,
                LeftRevisionNumber: leftRevisionNumber,
                RightRevisionNumber: rightRevisionNumber,
                LeftSha256: effLeftSha,
                RightSha256: effRightSha,
                LinesAdded: 0,
                LinesRemoved: 0,
                UnifiedDiffText: binaryUnified,
                SideBySideRows: [],
                DocumentReadableDiffText: "",
                Revisions: revList,
                LeftExists: leftExists,
                RightExists: rightExists,
                ParagraphsChanged: 0,
                WordsAdded: 0,
                WordsRemoved: 0);
        }

        string[] oldLines = leftExists ? SplitLines(leftText) : [];
        string[] newLines = rightExists ? SplitLines(rightText) : [];
        var ops = ComputeLineEditScript(oldLines, newLines);

        int linesAdded = 0;
        int linesRemoved = 0;
        foreach (var op in ops)
        {
            if (op.Kind == DiffOpKind.Insert)
                linesAdded++;
            else if (op.Kind == DiffOpKind.Delete)
                linesRemoved++;
        }

        string unifiedDiff = BuildUnifiedDiffFromOps(normRel, oldLines, newLines, ops);
        var sideBySideRows = BuildSideBySideRows(ops);

        string documentDiff = "";
        int paragraphsChanged = 0;
        int wordsAdded = 0;
        int wordsRemoved = 0;

        if (presentation == WorkDiffPresentationKind.Document)
        {
            (documentDiff, paragraphsChanged, wordsAdded, wordsRemoved) = BuildDocumentReadableDiff(
                leftExists ? leftText : "",
                rightExists ? rightText : "",
                effLeftLabel,
                effRightLabel,
                linesAdded,
                linesRemoved);
        }

        return new WorkRevisionDiffResult(
            RelativePath: normRel,
            PresentationKind: presentation,
            Layout: layout,
            LeftLabel: effLeftLabel,
            RightLabel: effRightLabel,
            LeftRevisionNumber: leftRevisionNumber,
            RightRevisionNumber: rightRevisionNumber,
            LeftSha256: effLeftSha,
            RightSha256: effRightSha,
            LinesAdded: linesAdded,
            LinesRemoved: linesRemoved,
            UnifiedDiffText: unifiedDiff,
            SideBySideRows: sideBySideRows,
            DocumentReadableDiffText: documentDiff,
            Revisions: revList,
            LeftExists: leftExists,
            RightExists: rightExists,
            ParagraphsChanged: paragraphsChanged,
            WordsAdded: wordsAdded,
            WordsRemoved: wordsRemoved);
    }

    public static string BuildUnifiedDiff(
        string relativePath,
        bool sourceExists,
        ReadOnlySpan<byte> sourceBytes,
        ReadOnlySpan<byte> proposedBytes)
    {
        string normRel = NormalizeRelativePath(relativePath);
        var sb = new StringBuilder();
        sb.Append("--- a/").Append(normRel).Append('\n');
        sb.Append("+++ b/").Append(normRel).Append('\n');

        string sourceText = "";
        bool sourceIsText = !sourceExists || TryDecodeDiffText(sourceBytes, out sourceText);
        bool proposedIsText = TryDecodeDiffText(proposedBytes, out string proposedText);

        if (!sourceIsText || !proposedIsText)
        {
            string oldSummary = sourceExists ? $"Binary file ({sourceBytes.Length} bytes)" : "File did not exist";
            string newSummary = $"Binary file ({proposedBytes.Length} bytes)";
            sb.Append("@@ -1,1 +1,1 @@\n");
            sb.Append('-').Append(oldSummary).Append('\n');
            sb.Append('+').Append(newSummary).Append('\n');
            return sb.ToString();
        }

        string[] oldLines = sourceExists ? SplitLines(sourceText) : [];
        string[] newLines = SplitLines(proposedText);
        if (oldLines.Length == 0 && newLines.Length == 0)
            return sb.ToString();

        var ops = ComputeLineEditScript(oldLines, newLines);
        return BuildUnifiedDiffFromOps(normRel, oldLines, newLines, ops);
    }

    private static string BuildUnifiedDiffFromOps(
        string normRel,
        string[] oldLines,
        string[] newLines,
        List<DiffOp> ops)
    {
        var sb = new StringBuilder();
        sb.Append("--- a/").Append(normRel).Append('\n');
        sb.Append("+++ b/").Append(normRel).Append('\n');

        if (oldLines.Length == 0 && newLines.Length == 0)
            return sb.ToString();

        bool anyChange = false;
        foreach (var op in ops)
        {
            if (op.Kind != DiffOpKind.Equal)
            {
                anyChange = true;
                break;
            }
        }

        if (!anyChange)
            return sb.ToString();

        const int contextRadius = 3;
        int i = 0;
        while (i < ops.Count)
        {
            while (i < ops.Count && ops[i].Kind == DiffOpKind.Equal)
                i++;
            if (i >= ops.Count)
                break;

            int hunkStart = Math.Max(0, i - contextRadius);
            int hunkEnd = i;
            int trailingEquals = 0;
            bool trimmedInLoop = false;

            while (hunkEnd < ops.Count)
            {
                if (ops[hunkEnd].Kind == DiffOpKind.Equal)
                {
                    trailingEquals++;
                    if (trailingEquals > contextRadius * 2)
                    {
                        bool moreChangesSoon = false;
                        for (int look = hunkEnd + 1; look < ops.Count && look <= hunkEnd + contextRadius; look++)
                        {
                            if (ops[look].Kind != DiffOpKind.Equal)
                            {
                                moreChangesSoon = true;
                                break;
                            }
                        }

                        if (!moreChangesSoon)
                        {
                            hunkEnd = (hunkEnd + 1) - trailingEquals + contextRadius;
                            trimmedInLoop = true;
                            break;
                        }
                    }
                }
                else
                {
                    trailingEquals = 0;
                }

                hunkEnd++;
            }

            if (!trimmedInLoop && trailingEquals > contextRadius)
            {
                hunkEnd = hunkEnd - trailingEquals + contextRadius;
            }

            hunkEnd = Math.Clamp(hunkEnd, i + 1, ops.Count);

            int oldCount = 0;
            int newCount = 0;
            int firstOldLine = 1;
            int firstNewLine = 1;
            bool capturedStart = false;

            for (int k = hunkStart; k < hunkEnd; k++)
            {
                if (!capturedStart)
                {
                    firstOldLine = ops[k].OldIndex + 1;
                    firstNewLine = ops[k].NewIndex + 1;
                    capturedStart = true;
                }

                if (ops[k].Kind is DiffOpKind.Equal or DiffOpKind.Delete)
                    oldCount++;
                if (ops[k].Kind is DiffOpKind.Equal or DiffOpKind.Insert)
                    newCount++;
            }

            int oldHeaderStart = oldCount == 0 ? Math.Max(0, firstOldLine - 1) : firstOldLine;
            int newHeaderStart = newCount == 0 ? Math.Max(0, firstNewLine - 1) : firstNewLine;

            sb.Append("@@ -")
              .Append(oldHeaderStart).Append(',').Append(oldCount)
              .Append(" +")
              .Append(newHeaderStart).Append(',').Append(newCount)
              .Append(" @@\n");

            for (int k = hunkStart; k < hunkEnd; k++)
            {
                char prefix = ops[k].Kind switch
                {
                    DiffOpKind.Delete => '-',
                    DiffOpKind.Insert => '+',
                    _ => ' '
                };
                sb.Append(prefix).Append(ops[k].Text).Append('\n');
            }

            i = hunkEnd;
        }

        return sb.ToString();
    }

    private static List<WorkSideBySideRow> BuildSideBySideRows(List<DiffOp> ops)
    {
        var rows = new List<WorkSideBySideRow>(ops.Count);
        var deletes = new List<DiffOp>();
        var inserts = new List<DiffOp>();

        int idx = 0;
        while (idx < ops.Count)
        {
            if (ops[idx].Kind == DiffOpKind.Equal)
            {
                rows.Add(new WorkSideBySideRow(
                    LeftLineNumber: ops[idx].OldIndex + 1,
                    LeftText: ops[idx].Text,
                    RightLineNumber: ops[idx].NewIndex + 1,
                    RightText: ops[idx].Text,
                    Kind: WorkDiffLineKind.Unchanged));
                idx++;
                continue;
            }

            deletes.Clear();
            inserts.Clear();
            while (idx < ops.Count && ops[idx].Kind != DiffOpKind.Equal)
            {
                if (ops[idx].Kind == DiffOpKind.Delete)
                    deletes.Add(ops[idx]);
                else if (ops[idx].Kind == DiffOpKind.Insert)
                    inserts.Add(ops[idx]);
                idx++;
            }

            int paired = Math.Min(deletes.Count, inserts.Count);
            for (int p = 0; p < paired; p++)
            {
                rows.Add(new WorkSideBySideRow(
                    LeftLineNumber: deletes[p].OldIndex + 1,
                    LeftText: deletes[p].Text,
                    RightLineNumber: inserts[p].NewIndex + 1,
                    RightText: inserts[p].Text,
                    Kind: WorkDiffLineKind.Modified));
            }

            for (int d = paired; d < deletes.Count; d++)
            {
                rows.Add(new WorkSideBySideRow(
                    LeftLineNumber: deletes[d].OldIndex + 1,
                    LeftText: deletes[d].Text,
                    RightLineNumber: null,
                    RightText: "",
                    Kind: WorkDiffLineKind.Removed));
            }

            for (int ins = paired; ins < inserts.Count; ins++)
            {
                rows.Add(new WorkSideBySideRow(
                    LeftLineNumber: null,
                    LeftText: "",
                    RightLineNumber: inserts[ins].NewIndex + 1,
                    RightText: inserts[ins].Text,
                    Kind: WorkDiffLineKind.Added));
            }
        }

        return rows;
    }

    private static (string ReadableText, int ParagraphsChanged, int WordsAdded, int WordsRemoved) BuildDocumentReadableDiff(
        string leftText,
        string rightText,
        string leftLabel,
        string rightLabel,
        int linesAdded,
        int linesRemoved)
    {
        string[] leftParagraphs = SplitParagraphs(leftText);
        string[] rightParagraphs = SplitParagraphs(rightText);

        var paraOps = ComputeLineEditScript(leftParagraphs, rightParagraphs);
        var bodyBlocks = new List<string>();
        var delParas = new List<string>();
        var insParas = new List<string>();

        int paragraphsChanged = 0;
        int wordsAdded = 0;
        int wordsRemoved = 0;

        int idx = 0;
        while (idx < paraOps.Count)
        {
            if (paraOps[idx].Kind == DiffOpKind.Equal)
            {
                bodyBlocks.Add(paraOps[idx].Text);
                idx++;
                continue;
            }

            delParas.Clear();
            insParas.Clear();
            while (idx < paraOps.Count && paraOps[idx].Kind != DiffOpKind.Equal)
            {
                if (paraOps[idx].Kind == DiffOpKind.Delete)
                    delParas.Add(paraOps[idx].Text);
                else if (paraOps[idx].Kind == DiffOpKind.Insert)
                    insParas.Add(paraOps[idx].Text);
                idx++;
            }

            int paired = Math.Min(delParas.Count, insParas.Count);
            for (int p = 0; p < paired; p++)
            {
                paragraphsChanged++;
                var (inlineDiff, wAdd, wRem) = BuildInlineWordDiff(delParas[p], insParas[p]);
                wordsAdded += wAdd;
                wordsRemoved += wRem;
                bodyBlocks.Add(inlineDiff);
            }

            for (int d = paired; d < delParas.Count; d++)
            {
                paragraphsChanged++;
                int wRem = CountWords(delParas[d]);
                wordsRemoved += wRem;
                bodyBlocks.Add($"[-{delParas[d]}-]");
            }

            for (int ins = paired; ins < insParas.Count; ins++)
            {
                paragraphsChanged++;
                int wAdd = CountWords(insParas[ins]);
                wordsAdded += wAdd;
                bodyBlocks.Add($"{{+{insParas[ins]}+}}");
            }
        }

        var sb = new StringBuilder();
        sb.Append("Document comparison (")
          .Append(leftLabel)
          .Append(" -> ")
          .Append(rightLabel)
          .Append("): ")
          .Append(paragraphsChanged)
          .Append(paragraphsChanged == 1 ? " paragraph changed, +" : " paragraphs changed, +")
          .Append(wordsAdded)
          .Append(" / -")
          .Append(wordsRemoved)
          .Append(" words (+")
          .Append(linesAdded)
          .Append(" / -")
          .Append(linesRemoved)
          .Append(" lines)\n\n");

        if (bodyBlocks.Count == 0)
        {
            sb.Append("(Empty document)");
        }
        else
        {
            sb.Append(string.Join("\n\n", bodyBlocks));
        }

        return (sb.ToString(), paragraphsChanged, wordsAdded, wordsRemoved);
    }

    private static (string InlineText, int WordsAdded, int WordsRemoved) BuildInlineWordDiff(string oldParagraph, string newParagraph)
    {
        string[] oldTokens = TokenizeWordsAndWhitespace(oldParagraph);
        string[] newTokens = TokenizeWordsAndWhitespace(newParagraph);

        var ops = ComputeLineEditScript(oldTokens, newTokens);
        var sb = new StringBuilder(oldParagraph.Length + newParagraph.Length + 32);
        var delRun = new StringBuilder();
        var insRun = new StringBuilder();
        int wordsAdded = 0;
        int wordsRemoved = 0;

        int i = 0;
        while (i < ops.Count)
        {
            if (ops[i].Kind == DiffOpKind.Equal)
            {
                sb.Append(ops[i].Text);
                i++;
                continue;
            }

            delRun.Clear();
            insRun.Clear();
            while (i < ops.Count)
            {
                while (i < ops.Count && ops[i].Kind != DiffOpKind.Equal)
                {
                    if (ops[i].Kind == DiffOpKind.Delete)
                    {
                        delRun.Append(ops[i].Text);
                        if (IsWordToken(ops[i].Text))
                            wordsRemoved++;
                    }
                    else if (ops[i].Kind == DiffOpKind.Insert)
                    {
                        insRun.Append(ops[i].Text);
                        if (IsWordToken(ops[i].Text))
                            wordsAdded++;
                    }
                    i++;
                }

                // Coalesce adjacent changed words separated only by whitespace into one readable span
                if (i < ops.Count &&
                    ops[i].Kind == DiffOpKind.Equal &&
                    string.IsNullOrWhiteSpace(ops[i].Text) &&
                    i + 1 < ops.Count &&
                    ops[i + 1].Kind != DiffOpKind.Equal &&
                    ShouldCoalesceAcrossWhitespace(ops, i + 1, delRun.Length > 0, insRun.Length > 0))
                {
                    if (delRun.Length > 0)
                        delRun.Append(ops[i].Text);
                    if (insRun.Length > 0)
                        insRun.Append(ops[i].Text);
                    i++;
                    continue;
                }

                break;
            }

            if (delRun.Length > 0)
                sb.Append("[-").Append(delRun).Append("-]");
            if (insRun.Length > 0)
                sb.Append("{+").Append(insRun).Append("+}");
        }

        return (sb.ToString(), wordsAdded, wordsRemoved);
    }

    private static bool ShouldCoalesceAcrossWhitespace(
        List<DiffOp> ops,
        int nextNonEqualIndex,
        bool hasDeletes,
        bool hasInserts)
    {
        bool nextHasDeletes = false;
        bool nextHasInserts = false;
        for (int k = nextNonEqualIndex; k < ops.Count && ops[k].Kind != DiffOpKind.Equal; k++)
        {
            if (ops[k].Kind == DiffOpKind.Delete)
                nextHasDeletes = true;
            else if (ops[k].Kind == DiffOpKind.Insert)
                nextHasInserts = true;
        }

        return hasDeletes == nextHasDeletes && hasInserts == nextHasInserts;
    }

    private static string BuildBinaryMetadataSummary(
        string normRel,
        string leftLabel,
        bool leftExists,
        int leftByteLength,
        string leftSha256,
        string rightLabel,
        bool rightExists,
        int rightByteLength,
        string rightSha256)
    {
        string status = (!leftExists && !rightExists) ? "absent on both sides"
            : !leftExists ? "binary file created"
            : !rightExists ? "binary file deleted"
            : string.Equals(leftSha256, rightSha256, StringComparison.OrdinalIgnoreCase) ? "binary content identical"
            : "binary content modified";

        var sb = new StringBuilder();
        sb.Append("--- a/").Append(normRel).Append('\n');
        sb.Append("+++ b/").Append(normRel).Append('\n');
        sb.Append("Binary metadata comparison (").Append(status).Append(")\n");
        sb.Append("- ").Append(leftLabel).Append(": ")
          .Append(leftExists ? $"{leftByteLength} bytes, sha256={leftSha256}" : "did not exist")
          .Append('\n');
        sb.Append("+ ").Append(rightLabel).Append(": ")
          .Append(rightExists ? $"{rightByteLength} bytes, sha256={rightSha256}" : "does not exist")
          .Append('\n');
        return sb.ToString();
    }

    private static bool HasCodeRepositoryMarkers(string? projectRootPath)
    {
        if (string.IsNullOrWhiteSpace(projectRootPath) || !Directory.Exists(projectRootPath))
            return false;

        try
        {
            if (Directory.Exists(Path.Combine(projectRootPath, ".git")))
                return true;

            foreach (string marker in CodeRepoMarkerFiles)
            {
                if (File.Exists(Path.Combine(projectRootPath, marker)))
                    return true;
            }

            foreach (string file in Directory.EnumerateFiles(projectRootPath, "*", SearchOption.TopDirectoryOnly))
            {
                string ext = Path.GetExtension(file);
                if (ext.Equals(".sln", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".slnx", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".csproj", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".fsproj", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            string srcDir = Path.Combine(projectRootPath, "src");
            if (Directory.Exists(srcDir))
                return true;
        }
        catch (Exception)
        {
        }

        return false;
    }

    internal static List<DiffOp> ComputeLineEditScript(string[] oldLines, string[] newLines)
    {
        int prefix = 0;
        while (prefix < oldLines.Length &&
               prefix < newLines.Length &&
               string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        int oldEnd = oldLines.Length - 1;
        int newEnd = newLines.Length - 1;
        while (oldEnd >= prefix &&
               newEnd >= prefix &&
               string.Equals(oldLines[oldEnd], newLines[newEnd], StringComparison.Ordinal))
        {
            oldEnd--;
            newEnd--;
        }

        var result = new List<DiffOp>(oldLines.Length + newLines.Length);
        for (int idx = 0; idx < prefix; idx++)
        {
            result.Add(new DiffOp(DiffOpKind.Equal, oldLines[idx], idx, idx));
        }

        int midOldLen = oldEnd - prefix + 1;
        int midNewLen = newEnd - prefix + 1;

        if (midOldLen == 0)
        {
            for (int j = 0; j < midNewLen; j++)
            {
                result.Add(new DiffOp(DiffOpKind.Insert, newLines[prefix + j], prefix, prefix + j));
            }
        }
        else if (midNewLen == 0)
        {
            for (int i = 0; i < midOldLen; i++)
            {
                result.Add(new DiffOp(DiffOpKind.Delete, oldLines[prefix + i], prefix + i, prefix));
            }
        }
        else if ((long)midOldLen * midNewLen <= 1_500_000L)
        {
            int[,] dp = new int[midOldLen + 1, midNewLen + 1];
            for (int i = midOldLen - 1; i >= 0; i--)
            {
                string a = oldLines[prefix + i];
                for (int j = midNewLen - 1; j >= 0; j--)
                {
                    if (string.Equals(a, newLines[prefix + j], StringComparison.Ordinal))
                        dp[i, j] = dp[i + 1, j + 1] + 1;
                    else
                        dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
                }
            }

            int x = 0;
            int y = 0;
            while (x < midOldLen && y < midNewLen)
            {
                if (string.Equals(oldLines[prefix + x], newLines[prefix + y], StringComparison.Ordinal))
                {
                    result.Add(new DiffOp(DiffOpKind.Equal, oldLines[prefix + x], prefix + x, prefix + y));
                    x++;
                    y++;
                }
                else if (dp[x + 1, y] >= dp[x, y + 1])
                {
                    result.Add(new DiffOp(DiffOpKind.Delete, oldLines[prefix + x], prefix + x, prefix + y));
                    x++;
                }
                else
                {
                    result.Add(new DiffOp(DiffOpKind.Insert, newLines[prefix + y], prefix + x, prefix + y));
                    y++;
                }
            }

            while (x < midOldLen)
            {
                result.Add(new DiffOp(DiffOpKind.Delete, oldLines[prefix + x], prefix + x, prefix + y));
                x++;
            }

            while (y < midNewLen)
            {
                result.Add(new DiffOp(DiffOpKind.Insert, newLines[prefix + y], prefix + x, prefix + y));
                y++;
            }
        }
        else
        {
            for (int i = 0; i < midOldLen; i++)
                result.Add(new DiffOp(DiffOpKind.Delete, oldLines[prefix + i], prefix + i, prefix));
            for (int j = 0; j < midNewLen; j++)
                result.Add(new DiffOp(DiffOpKind.Insert, newLines[prefix + j], prefix + midOldLen, prefix + j));
        }

        int suffixLen = oldLines.Length - 1 - oldEnd;
        for (int s = 0; s < suffixLen; s++)
        {
            result.Add(new DiffOp(
                DiffOpKind.Equal,
                oldLines[oldEnd + 1 + s],
                oldEnd + 1 + s,
                newEnd + 1 + s));
        }

        return result;
    }

    internal static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (normalized.EndsWith('\n'))
            normalized = normalized[..^1];
        return normalized.Split('\n');
    }

    private static string[] SplitParagraphs(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Trim();
        if (normalized.Length == 0)
            return [];

        return Regex.Split(normalized, @"\n\s*\n")
            .Select(static p => p.Trim())
            .Where(static p => p.Length > 0)
            .ToArray();
    }

    private static string[] TokenizeWordsAndWhitespace(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var matches = Regex.Matches(text, @"\w+|\s+|[^\w\s]+");
        if (matches.Count == 0)
            return [text];

        string[] tokens = new string[matches.Count];
        for (int i = 0; i < matches.Count; i++)
            tokens[i] = matches[i].Value;
        return tokens;
    }

    private static bool IsWordToken(string token)
    {
        foreach (char c in token)
        {
            if (char.IsLetterOrDigit(c))
                return true;
        }

        return false;
    }

    private static int CountWords(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 0;

        int count = 0;
        foreach (Match m in Regex.Matches(text, @"\w+"))
        {
            if (IsWordToken(m.Value))
                count++;
        }

        return count;
    }

    private static string NormalizeRelativePath(string? relativePath) =>
        (relativePath ?? "").Replace('\\', '/').TrimStart('/');
}
