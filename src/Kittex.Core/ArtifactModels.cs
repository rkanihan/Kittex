using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kittex.Core;

public enum ArtifactFormat
{
    PlainText,
    Markdown,
    Csv,
    StructuredText,
    Docx,
    Xlsx,
    Pptx,
    Pdf
}

public enum ArtifactAuthorKind
{
    Model,
    WorkAgent,
    User,
    Import
}

public enum ArtifactAnchorKind
{
    Paragraph,
    Cell,
    Slide,
    Page,
    LineRange
}

public sealed record ArtifactRect(
    double X,
    double Y,
    double Width,
    double Height);

public sealed record ArtifactRecord(
    string Id,
    string? ProjectId,
    string? ThreadId,
    string? TaskId,
    string Title,
    string FileName,
    ArtifactFormat Format,
    string MediaType,
    string? SourceAssetId,
    string? SourcePath,
    string? SourceSha256,
    int CurrentRevisionNumber,
    string CurrentRevisionId,
    string CurrentSha256,
    long ByteLength,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record ArtifactRevisionRecord(
    string Id,
    string ArtifactId,
    int RevisionNumber,
    string Sha256,
    long ByteLength,
    string BlobRelPath,
    string PreviewManifestJson,
    ArtifactAuthorKind AuthorKind,
    string AuthorLabel,
    string OperationKind,
    string ChangeSummary,
    string MetadataJson,
    string? TurnId,
    string? AgentRunId,
    long CreatedUtc);

public sealed record ArtifactAnnotation(
    string Id,
    string ArtifactId,
    string RevisionId,
    int RevisionNumber,
    ArtifactAnchorKind AnchorKind,
    string AnchorRef,
    string? SelectedText,
    ArtifactRect? Rect,
    string Author,
    string Note,
    bool IsStale,
    long CreatedUtc);

public sealed record ConversationArtifactCard(
    string Id,
    string ThreadId,
    string? TurnId,
    string? ProjectId,
    string? TaskId,
    string? AgentRunId,
    string ArtifactId,
    string RevisionId,
    int RevisionNumber,
    string Title,
    string FileName,
    ArtifactFormat Format,
    string ActionLabel,
    string Summary,
    long CreatedUtc);

public sealed record UnsupportedEditExplanation(
    bool IsSupported,
    string ErrorCode,
    string Summary,
    IReadOnlyList<string> Reasons);

public sealed record SourceCitation(
    string SourceFile,
    string Anchor,
    string Excerpt,
    string Format)
{
    public string FormattedTag => $"[Source: {SourceFile}#{Anchor}]";
}

public sealed record IngestedDocumentResult(
    string FileName,
    ArtifactFormat Format,
    string MediaType,
    long ByteLength,
    string Sha256,
    string StructuredText,
    string PlainText,
    IReadOnlyList<SourceCitation> Citations,
    ArtifactPreviewModel? Preview = null,
    IReadOnlyDictionary<string, string>? Metadata = null);

// ==================== Rich Preview Models for Document Preview ====================

public sealed record DocxRunPreview(
    string Text,
    bool IsBold = false,
    bool IsItalic = false,
    bool IsUnderline = false,
    string? ColorHex = null,
    double? FontSizePt = null,
    bool IsInserted = false,
    bool IsDeleted = false,
    string? ChangeAuthor = null,
    string? ChangeDate = null,
    string? ChangeId = null);

public sealed record DocxParagraphPreview(
    int Index,
    string AnchorRef,
    string StyleId,
    string PlainText,
    string Alignment,
    bool IsListItem,
    int ListLevel,
    IReadOnlyList<DocxRunPreview> Runs,
    bool HasTrackedChanges);

public sealed record DocxTablePreview(
    int Index,
    string AnchorRef,
    IReadOnlyList<IReadOnlyList<string>> Rows);

public sealed record DocxPreviewModel(
    string Title,
    IReadOnlyList<DocxParagraphPreview> Paragraphs,
    IReadOnlyList<DocxTablePreview> Tables,
    int TrackedInsertionsCount,
    int TrackedDeletionsCount);

public sealed record XlsxCellPreview(
    string CellRef,
    int RowIndex,
    int ColumnIndex,
    string DataType,
    string? Formula,
    string DisplayValue,
    string? RawCachedValue);

public sealed record XlsxChartPreview(
    int Index,
    string AnchorRef,
    string ChartKind,
    string Title,
    string CategoryFormula,
    IReadOnlyList<string> Categories,
    IReadOnlyList<XlsxChartSeriesPreview> Series,
    bool AllReferencesIntact);

public sealed record XlsxChartSeriesPreview(
    string Name,
    string ValuesFormula,
    IReadOnlyList<double> Values);

public sealed record XlsxSheetPreview(
    string Name,
    int MaxRow,
    int MaxColumn,
    IReadOnlyList<XlsxCellPreview> Cells,
    IReadOnlyList<XlsxChartPreview> Charts);

public sealed record XlsxPreviewModel(
    IReadOnlyList<XlsxSheetPreview> Sheets,
    int FormulaCount,
    int ChartCount,
    bool AllFormulasConsistent);

public sealed record PptxShapePreview(
    int ShapeId,
    string Name,
    string Role,
    bool IsPicture,
    long OffsetX,
    long OffsetY,
    long ExtCx,
    long ExtCy,
    string Text,
    string? MediaRelPath = null,
    string? MediaBase64 = null,
    string? MediaContentType = null);

public sealed record PptxSlidePreview(
    int SlideNumber,
    string AnchorRef,
    string Title,
    string BodyText,
    string NotesText,
    long SlideWidthEmu,
    long SlideHeightEmu,
    IReadOnlyList<PptxShapePreview> Shapes);

public sealed record PptxPreviewModel(
    long SlideWidthEmu,
    long SlideHeightEmu,
    IReadOnlyList<PptxSlidePreview> Slides);

public sealed record PdfAnnotationPreview(
    int PageNumber,
    string Subtype,
    ArtifactRect Rect,
    string Contents,
    string Author);

public sealed record PdfVectorRect(
    double X,
    double YTop,          // Top-down points from page top (0..HeightPt) for direct Avalonia Canvas rendering
    double Width,
    double Height,
    string? FillHex,      // e.g. "#EDF0F5" when filled, null if stroke-only
    string? StrokeHex,    // e.g. "#BFC7D1" when stroked, null if fill-only
    double StrokeWidth = 1.0);

public sealed record PdfVectorLine(
    double X1,
    double Y1Top,
    double X2,
    double Y2Top,
    string StrokeHex = "#BFC7D1",
    double StrokeWidth = 1.0);

/// <summary>
/// Positioned vector text run on a PDF page. <see cref="YTop"/> is the top-down Y coordinate
/// of the top-left of the text run box in points from page top (0..HeightPt), ready for direct
/// top-left canvas rendering such as Avalonia <c>DrawingContext.DrawText</c>.
/// </summary>
public sealed record PdfVectorTextRun(
    string Text,
    double X,
    double YTop,
    double WidthPt,
    double FontSizePt,
    string FontSlot,      // "/F1".."/F6"
    bool IsBold,
    bool IsItalic,
    bool IsMonospace,
    string FillHex = "#1E2430");

public sealed record PdfPagePreview(
    int PageNumber,
    string AnchorRef,
    double WidthPt,
    double HeightPt,
    string ExtractedText,
    bool SupportsDirectTextEdit,
    string? PreviewPngPath,
    string? PreviewPngBase64,
    IReadOnlyList<PdfAnnotationPreview> Annotations,
    IReadOnlyList<PdfVectorRect>? VectorRects = null,
    IReadOnlyList<PdfVectorLine>? VectorLines = null,
    IReadOnlyList<PdfVectorTextRun>? VectorTextRuns = null,
    bool HasVectorPrimitives = false);

public sealed record PdfPreviewModel(
    string PdfVersion,
    int PageCount,
    bool IsEncrypted,
    bool SupportsDirectTextEdit,
    string? UnsupportedEditReason,
    IReadOnlyList<PdfPagePreview> Pages);

public sealed record CsvPreviewModel(
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string>> Rows);

public sealed record StructuredKeyPreview(
    string KeyPath,
    string ValueKind,
    string ValuePreview,
    int LineNumber);

public sealed record MarkdownBlockPreview(
    int Index,
    string AnchorRef,
    string BlockKind,
    int HeadingLevel,
    string Text,
    int StartLine,
    int EndLine,
    IReadOnlyList<IReadOnlyList<string>>? TableRows = null,
    string? CodeLanguage = null);

public sealed record ArtifactPreviewModel(
    ArtifactFormat Format,
    string Title,
    string FileName,
    string MediaType,
    long ByteLength,
    string Sha256,
    string PlainText,
    string SourceText,
    DocxPreviewModel? Docx = null,
    XlsxPreviewModel? Xlsx = null,
    PptxPreviewModel? Pptx = null,
    PdfPreviewModel? Pdf = null,
    CsvPreviewModel? Csv = null,
    IReadOnlyList<MarkdownBlockPreview>? MarkdownBlocks = null,
    IReadOnlyList<StructuredKeyPreview>? StructuredEntries = null);

// ==================== Creation & Revision Specifications ====================

public sealed record DocxRunSpec(
    string Text,
    bool Bold = false,
    bool Italic = false,
    bool Underline = false,
    string? ColorHex = null,
    double? FontSizePt = null,
    bool IsCode = false,
    bool Strikethrough = false);

public sealed record DocxParagraphSpec(
    string Text = "",
    string StyleId = "Normal",
    string Alignment = "left",
    bool Bullet = false,
    int ListLevel = 0,
    int? SpaceBeforeTwips = null,
    int? SpaceAfterTwips = null,
    IReadOnlyList<DocxRunSpec>? Runs = null,
    int? LeftIndentTwips = null,
    int? HangingTwips = null,
    string? ShadingFillHex = null,
    string? LeftBorderColorHex = null);

public sealed record DocxTableSpec(
    IReadOnlyList<string> Headers,
    IReadOnlyList<IReadOnlyList<string>> Rows);

public sealed record DocxDocumentSpec(
    string Title,
    IReadOnlyList<DocxParagraphSpec> Paragraphs,
    IReadOnlyList<DocxTableSpec>? Tables = null);

public sealed record DocxParagraphEditSpec(
    int? ParagraphIndex = null,
    string? MatchText = null,
    string NewText = "",
    bool TrackChanges = true,
    string Author = "Kittex Model");

public sealed record DocxRevisionOperations(
    IReadOnlyList<DocxParagraphEditSpec>? ParagraphEdits = null,
    IReadOnlyList<DocxParagraphSpec>? AppendParagraphs = null,
    IReadOnlyList<DocxTableSpec>? AppendTables = null);

public sealed record XlsxCellSpec(
    string CellRef,
    string? Value = null,
    string? Formula = null,
    string? DataType = null,
    bool IsHeader = false);

public sealed record XlsxChartSeriesSpec(
    string Name,
    string ValuesFormula);

public sealed record XlsxChartSpec(
    string Title,
    string ChartKind,
    string CategoryFormula,
    IReadOnlyList<XlsxChartSeriesSpec> Series,
    int FromRow = 1,
    int FromColumn = 4,
    int ToRow = 14,
    int ToColumn = 11);

public sealed record XlsxSheetSpec(
    string Name,
    IReadOnlyList<XlsxCellSpec> Cells,
    IReadOnlyList<XlsxChartSpec>? Charts = null);

public sealed record XlsxWorkbookSpec(
    string Title,
    IReadOnlyList<XlsxSheetSpec> Sheets);

public sealed record XlsxCellUpdateSpec(
    string SheetName,
    string CellRef,
    string? Value = null,
    string? Formula = null);

public sealed record XlsxRevisionOperations(
    IReadOnlyList<XlsxCellUpdateSpec>? CellUpdates = null,
    IReadOnlyList<XlsxSheetSpec>? AddSheets = null);

public sealed record PptxPlacedAssetSpec(
    string Name = "Diagram",
    string? ImageBase64 = null,
    string ContentType = "image/png",
    string? Caption = null,
    long OffsetX = 6_400_000L,
    long OffsetY = 1_600_000L,
    long ExtCx = 4_900_000L,
    long ExtCy = 3_600_000L);

public sealed record PptxSlideSpec(
    string Title,
    IReadOnlyList<string> Bullets,
    string? Notes = null,
    PptxPlacedAssetSpec? Asset = null,
    long TitleX = 685_800L,
    long TitleY = 457_200L,
    long TitleCx = 10_820_400L,
    long TitleCy = 914_400L,
    long BodyX = 685_800L,
    long BodyY = 1_600_000L,
    long BodyCx = 5_400_000L,
    long BodyCy = 4_500_000L);

public sealed record PptxPresentationSpec(
    string Title,
    IReadOnlyList<PptxSlideSpec> Slides);

public sealed record PptxSlideEditSpec(
    int SlideNumber,
    string? NewTitle = null,
    IReadOnlyList<string>? NewBullets = null,
    string? NewBodyText = null,
    string? NewNotes = null,
    PptxPlacedAssetSpec? NewAsset = null);

public sealed record PptxRevisionOperations(
    IReadOnlyList<PptxSlideEditSpec>? SlideEdits = null,
    IReadOnlyList<PptxSlideSpec>? AppendSlides = null);

public sealed record PdfAnnotationSpec(
    int PageNumber,
    string Contents,
    string Author = "Kittex",
    string Subtype = "Text",
    double X = 72,
    double Y = 680,
    double Width = 220,
    double Height = 36);

public sealed record PdfSectionSpec(
    string Heading,
    IReadOnlyList<string> Paragraphs,
    bool StartNewPage = false);

public sealed record PdfPageSpec(
    string Heading,
    IReadOnlyList<string> Lines,
    IReadOnlyList<PdfAnnotationSpec>? Annotations = null);

public sealed record PdfDocumentSpec(
    string Title,
    IReadOnlyList<PdfSectionSpec>? Sections = null,
    IReadOnlyList<PdfPageSpec>? Pages = null,
    IReadOnlyList<PdfAnnotationSpec>? Annotations = null);

public sealed record PdfTextEditSpec(
    int? PageNumber,
    string FindText,
    string ReplaceText);

public sealed record PdfReplacePageSpec(
    int PageNumber,
    string Heading,
    IReadOnlyList<string> Lines);

public sealed record PdfRevisionOperations(
    PdfReplacePageSpec? ReplacePage = null,
    IReadOnlyList<PdfAnnotationSpec>? AddAnnotations = null,
    IReadOnlyList<PdfTextEditSpec>? TextEdits = null);

// ==================== Revision Comparison Contracts ====================

public sealed record ArtifactComparisonChangeItem(
    string Anchor,
    string ChangeKind,
    string BeforeSummary,
    string AfterSummary);

public sealed record ArtifactRevisionComparisonResult(
    string ArtifactId,
    ArtifactFormat Format,
    int LeftRevisionNumber,
    int RightRevisionNumber,
    string LeftSha256,
    string RightSha256,
    string Summary,
    string ReadableDiffText,
    IReadOnlyList<ArtifactComparisonChangeItem> ChangedItems,
    IReadOnlyList<string> UnsupportedEditNotes,
    bool CanExportCleanly = true);

// ==================== Document Worker Protocol Contracts ====================

public static class DocumentWorkerProtocol
{
    public const string ContractName = "kittex.docworker.v1";
    public const string ProtocolVersion = "1.0";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };
}

public sealed record DocumentWorkerOptions
{
    public int DefaultOperationTimeoutMs { get; init; } = 15_000;
    public long MaxMemoryBytes { get; init; } = 256L * 1024 * 1024;
    public TimeSpan IdleShutdownDelay { get; init; } = TimeSpan.FromSeconds(10);
    public string RequestedProtocolVersion { get; init; } = DocumentWorkerProtocol.ProtocolVersion;
    public string? ExecutablePath { get; init; }
    public IReadOnlyList<string>? Arguments { get; init; }
}

public sealed record DocumentWorkerRequest(
    string Contract,
    string ProtocolVersion,
    string RequestId,
    string Operation,
    int TimeoutMs = 15_000,
    long MaxMemoryBytes = 268_435_456,
    string? TargetRequestId = null,
    JsonElement? Payload = null);

public sealed record DocumentWorkerResponse(
    string Contract,
    string ProtocolVersion,
    string RequestId,
    bool Ok,
    JsonElement? Result = null,
    string? ErrorCode = null,
    string? ErrorMessage = null,
    int WorkerPid = 0,
    long DurationMs = 0,
    long PeakMemoryBytes = 0);

public sealed record DocumentWorkerExecutionResult(
    byte[] ArtifactBytes,
    string Sha256,
    ArtifactFormat Format,
    string MediaType,
    string Summary,
    ArtifactPreviewModel Preview,
    IReadOnlyList<byte[]>? PagePreviewPngs = null,
    UnsupportedEditExplanation? UnsupportedEdit = null);

public sealed class DocumentWorkerException : WorkspaceException
{
    public DocumentWorkerException(string errorCode, string message, Exception? innerException = null)
        : base(errorCode, message, innerException)
    {
    }
}

// ==================== Formatters & Canonical Media Types ====================

public static class ArtifactFormatters
{
    public const string DocxMediaType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";
    public const string XlsxMediaType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string PptxMediaType = "application/vnd.openxmlformats-officedocument.presentationml.presentation";
    public const string PdfMediaType = "application/pdf";

    public static string FormatArtifactFormat(ArtifactFormat format) => format switch
    {
        ArtifactFormat.PlainText => "plain_text",
        ArtifactFormat.Markdown => "markdown",
        ArtifactFormat.Csv => "csv",
        ArtifactFormat.StructuredText => "structured_text",
        ArtifactFormat.Docx => "docx",
        ArtifactFormat.Xlsx => "xlsx",
        ArtifactFormat.Pptx => "pptx",
        ArtifactFormat.Pdf => "pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    public static string FormatBadgeLabel(ArtifactFormat format) => format switch
    {
        ArtifactFormat.PlainText => "TEXT",
        ArtifactFormat.Markdown => "MARKDOWN",
        ArtifactFormat.Csv => "CSV",
        ArtifactFormat.StructuredText => "STRUCTURED",
        ArtifactFormat.Docx => "DOCX",
        ArtifactFormat.Xlsx => "XLSX",
        ArtifactFormat.Pptx => "PPTX",
        ArtifactFormat.Pdf => "PDF",
        _ => "ARTIFACT"
    };

    public static ArtifactFormat ParseArtifactFormat(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Artifact format is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "plaintext" or "text" or "txt" or "code" or "file" or "binary" or "archive" or "zip" or "image" or "raw" or "auto" or "octetstream" => ArtifactFormat.PlainText,
            "markdown" or "md" => ArtifactFormat.Markdown,
            "csv" or "tsv" => ArtifactFormat.Csv,
            "structuredtext" or "structured" or "json" or "jsonl" or "xml" or "yaml" or "yml" or "toml" => ArtifactFormat.StructuredText,
            "docx" or "word" => ArtifactFormat.Docx,
            "xlsx" or "excel" or "spreadsheet" or "workbook" => ArtifactFormat.Xlsx,
            "pptx" or "powerpoint" or "presentation" or "slides" or "deck" => ArtifactFormat.Pptx,
            "pdf" => ArtifactFormat.Pdf,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported artifact format '{raw}'.")
        };
    }

    public static bool TryDetectArtifactFormat(
        string? fileNameOrPath,
        string? mediaType,
        ReadOnlySpan<byte> bytes,
        out ArtifactFormat format)
    {
        string ext = string.IsNullOrWhiteSpace(fileNameOrPath)
            ? ""
            : Path.GetExtension(fileNameOrPath.Trim()).ToLowerInvariant();
        string normMedia = (mediaType ?? "").Trim().ToLowerInvariant();

        if (ext == ".docx" || normMedia == DocxMediaType)
        {
            format = ArtifactFormat.Docx;
            return true;
        }

        if (ext == ".xlsx" || normMedia == XlsxMediaType)
        {
            format = ArtifactFormat.Xlsx;
            return true;
        }

        if (ext == ".pptx" || normMedia == PptxMediaType)
        {
            format = ArtifactFormat.Pptx;
            return true;
        }

        if (ext == ".pdf" || normMedia == PdfMediaType ||
            (bytes.Length >= 5 && bytes[0] == (byte)'%' && bytes[1] == (byte)'P' && bytes[2] == (byte)'D' && bytes[3] == (byte)'F' && bytes[4] == (byte)'-'))
        {
            format = ArtifactFormat.Pdf;
            return true;
        }

        if (ext is ".md" or ".markdown" || normMedia == "text/markdown")
        {
            format = ArtifactFormat.Markdown;
            return true;
        }

        if (ext is ".csv" or ".tsv" || normMedia is "text/csv" or "text/tab-separated-values")
        {
            format = ArtifactFormat.Csv;
            return true;
        }

        if (ext is ".json" or ".jsonl" or ".xml" or ".yaml" or ".yml" or ".toml" ||
            normMedia is "application/json" or "application/xml" or "text/xml" or "application/yaml")
        {
            format = ArtifactFormat.StructuredText;
            return true;
        }

        if (ChatAttachmentValidator.IsKnownTextExtension(fileNameOrPath) ||
            normMedia.StartsWith("text/", StringComparison.Ordinal) ||
            (!bytes.IsEmpty && WorkspacePreviewLoader.TryDecodeTextPreview(bytes[..Math.Min(bytes.Length, 4096)], bytes.Length > 4096, out _)))
        {
            format = ArtifactFormat.PlainText;
            return true;
        }

        format = default;
        return false;
    }

    public static string GetCanonicalMediaType(ArtifactFormat format, string? fileName = null)
    {
        string ext = string.IsNullOrWhiteSpace(fileName) ? "" : Path.GetExtension(fileName.Trim()).ToLowerInvariant();
        return format switch
        {
            ArtifactFormat.Docx => DocxMediaType,
            ArtifactFormat.Xlsx => XlsxMediaType,
            ArtifactFormat.Pptx => PptxMediaType,
            ArtifactFormat.Pdf => PdfMediaType,
            ArtifactFormat.Markdown => "text/markdown",
            ArtifactFormat.Csv => ext == ".tsv" ? "text/tab-separated-values" : "text/csv",
            ArtifactFormat.StructuredText => ext switch
            {
                ".xml" => "application/xml",
                ".yaml" or ".yml" => "application/yaml",
                ".toml" => "text/plain",
                _ => "application/json"
            },
            ArtifactFormat.PlainText => WorkspaceFormatters.GuessMediaType(fileName) switch
            {
                "application/octet-stream" when string.IsNullOrEmpty(ext) || ChatAttachmentValidator.IsKnownTextExtension(fileName) => "text/plain",
                var guessed => guessed
            },
            _ => "application/octet-stream"
        };
    }

    public static string GetDefaultExtension(ArtifactFormat format, string? fileName = null)
    {
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            string ext = Path.GetExtension(fileName.Trim());
            if (!string.IsNullOrEmpty(ext))
                return ext;
        }

        return format switch
        {
            ArtifactFormat.Docx => ".docx",
            ArtifactFormat.Xlsx => ".xlsx",
            ArtifactFormat.Pptx => ".pptx",
            ArtifactFormat.Pdf => ".pdf",
            ArtifactFormat.Markdown => ".md",
            ArtifactFormat.Csv => ".csv",
            ArtifactFormat.StructuredText => ".json",
            _ => ".txt"
        };
    }

    public static string EnsureFileNameForFormat(string? fileName, string title, ArtifactFormat format)
    {
        string expectedExt = GetDefaultExtension(format, fileName);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            string safe = ScopedFileExplorer.SanitizeFileNameSegment(Path.GetFileName(fileName.Trim()));
            if (!string.IsNullOrWhiteSpace(safe))
            {
                if (string.IsNullOrEmpty(Path.GetExtension(safe)))
                    return safe + expectedExt;
                return safe;
            }
        }

        var slugChars = title
            .Trim()
            .ToLowerInvariant()
            .Select(static ch => char.IsAsciiLetterOrDigit(ch) ? ch : '-')
            .ToArray();
        string slug = string.Join("-", new string(slugChars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrWhiteSpace(slug))
            slug = "artifact";
        if (slug.Length > 48)
            slug = slug[..48].TrimEnd('-');
        return slug + expectedExt;
    }

    public static string FormatAuthorKind(ArtifactAuthorKind kind) => kind switch
    {
        ArtifactAuthorKind.Model => "model",
        ArtifactAuthorKind.WorkAgent => "work_agent",
        ArtifactAuthorKind.User => "user",
        ArtifactAuthorKind.Import => "import",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static ArtifactAuthorKind ParseAuthorKind(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return ArtifactAuthorKind.Model;

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "model" or "assistant" => ArtifactAuthorKind.Model,
            "workagent" or "agent" or "work" => ArtifactAuthorKind.WorkAgent,
            "user" => ArtifactAuthorKind.User,
            "import" or "source" => ArtifactAuthorKind.Import,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported artifact author kind '{raw}'.")
        };
    }

    public static string FormatAnchorKind(ArtifactAnchorKind kind) => kind switch
    {
        ArtifactAnchorKind.Paragraph => "paragraph",
        ArtifactAnchorKind.Cell => "cell",
        ArtifactAnchorKind.Slide => "slide",
        ArtifactAnchorKind.Page => "page",
        ArtifactAnchorKind.LineRange => "line_range",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static ArtifactAnchorKind ParseAnchorKind(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw new WorkspaceValidationException("invalid_argument", "Annotation anchor kind is required.");

        return WorkspaceFormatters.NormalizeToken(raw) switch
        {
            "paragraph" or "para" => ArtifactAnchorKind.Paragraph,
            "cell" or "sheetcell" => ArtifactAnchorKind.Cell,
            "slide" => ArtifactAnchorKind.Slide,
            "page" => ArtifactAnchorKind.Page,
            "linerange" or "line" or "lines" => ArtifactAnchorKind.LineRange,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported annotation anchor kind '{raw}'.")
        };
    }
}

// ==================== Shared Model-Callable Artifact Tool Schemas ====================

public static class ArtifactToolSchemas
{
    public static readonly IReadOnlyList<ChatToolDefinition> All =
    [
        new(
            "artifact_read",
            "Ingest and read a versioned artifact, attachment, library item, or scoped project file (DOCX, XLSX, PPTX, PDF, CSV, Markdown, structured JSON/XML/YAML, or code) with structured source citations.",
            """{"type":"object","properties":{"artifactId":{"type":"string"},"revisionNumber":{"type":"integer"},"path":{"type":"string"},"assetId":{"type":"string"},"attachmentId":{"type":"string"},"libraryItemId":{"type":"string"}}}"""),
        new(
            "artifact_create",
            "Create a new versioned artifact OR attach any existing file byte-for-byte (including .zip/.7z/.tar.gz archives, images, SVG/PNG/JPEG, audio/video, binaries, PDFs, or Office/text documents) into the conversation/remote session as a downloadable artifact card. Pass 'sourcePath' to attach an existing file without modifying its bytes, 'contentBase64' + 'fileName' for raw binary bytes, or 'format' + 'content'/'spec' to author a new document.",
            """{"type":"object","properties":{"format":{"type":"string","enum":["plain_text","markdown","csv","structured_text","docx","xlsx","pptx","pdf","file","binary","zip"]},"title":{"type":"string"},"fileName":{"type":"string"},"sourcePath":{"type":"string","description":"Existing workspace or host file path to attach byte-for-byte as a downloadable artifact (supports ZIP archives, images, binaries, Office/PDF, or any file type)."},"content":{"type":"string"},"contentBase64":{"type":"string","description":"Raw Base64-encoded bytes to store byte-for-byte as a downloadable file artifact."},"spec":{"type":"object"}}}"""),
        new(
            "artifact_revise",
            "Revise an existing artifact or fork a source file/asset/attachment/library item into a new versioned revision (tracked changes for DOCX, recalculated formulas & charts for XLSX, target slide edit for PPTX, page replacement/annotation/text edit for PDF, or text/CSV/Markdown updates).",
            """{"type":"object","properties":{"artifactId":{"type":"string"},"sourcePath":{"type":"string"},"sourceAssetId":{"type":"string"},"sourceAttachmentId":{"type":"string"},"sourceLibraryItemId":{"type":"string"},"changeSummary":{"type":"string"},"content":{"type":"string"},"operations":{"type":"object"}}}"""),
        new(
            "artifact_compare",
            "Compare two revisions of an artifact before export, summarizing structured differences and any unsupported edit notes.",
            """{"type":"object","properties":{"artifactId":{"type":"string"},"leftRevision":{"type":"integer"},"rightRevision":{"type":"integer"}},"required":["artifactId"]}"""),
        new(
            "artifact_annotate",
            "Attach an anchored annotation (paragraph, cell, slide, page, or line_range) to an artifact revision, optionally embedding a PDF /Annot note.",
            """{"type":"object","properties":{"artifactId":{"type":"string"},"revisionNumber":{"type":"integer"},"anchorKind":{"type":"string","enum":["paragraph","cell","slide","page","line_range"]},"anchorRef":{"type":"string"},"note":{"type":"string"},"selectedText":{"type":"string"},"rect":{"type":"object","properties":{"x":{"type":"number"},"y":{"type":"number"},"width":{"type":"number"},"height":{"type":"number"}}},"embedInDocument":{"type":"boolean"}},"required":["artifactId","anchorKind","anchorRef","note"]}"""),
        new(
            "artifact_export",
            "Export a versioned artifact revision to a scoped workspace path while preserving original source files unless overwrite is explicitly allowed.",
            """{"type":"object","properties":{"artifactId":{"type":"string"},"revisionNumber":{"type":"integer"},"outputPath":{"type":"string"},"allowOverwriteOriginal":{"type":"boolean"}},"required":["artifactId","outputPath"]}""")
    ];
}
