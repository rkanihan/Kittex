namespace Kittex.Core;

public sealed record WorkspaceProject(
    string Id,
    string Name,
    string? RootPath,
    string Instructions,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record ProjectThreadBinding(
    string ThreadId,
    string? ProjectId,
    bool IsPrivate,
    string Draft,
    string Title,
    long UpdatedUtc);

public sealed record ExplorerEntry(
    string Name,
    string RelativePath,
    string FullPath,
    bool IsDirectory,
    long ByteLength,
    long LastWriteUtc);

public sealed record ExplorerActionResult(
    string Action,
    string? ResultPath,
    bool Trashed,
    string? RevealExecutable = null,
    string? RevealArguments = null);

public sealed record TrashMetadata(
    string TrashId,
    string OriginalFullPath,
    string OriginalRelativePath,
    bool WasDirectory,
    bool WasReparsePoint,
    long DeletedUtc);

public enum AssetLinkKind
{
    ProjectCopy,
    ExternalLink,
    LibraryReference
}

public enum AssetHealthStatus
{
    Ok,
    ModifiedRevision,
    MissingExternal
}

public sealed record LibraryItem(
    string Id,
    string FileName,
    string MediaType,
    long ByteLength,
    string Sha256,
    string BlobPath,
    long CreatedUtc);

public sealed record WorkspaceAsset(
    string Id,
    string ProjectId,
    AssetLinkKind LinkKind,
    string DisplayLabel,
    string FileName,
    string MediaType,
    long ByteLength,
    string CurrentSha256,
    int CurrentRevisionNumber,
    string CurrentRevisionId,
    string ResolvedPath,
    string? LibraryItemId,
    AssetHealthStatus HealthStatus,
    long UpdatedUtc);

public sealed record FileRevision(
    string Id,
    string AssetId,
    int RevisionNumber,
    string Sha256,
    long ByteLength,
    string RecordedPath,
    long CreatedUtc);

public sealed record NormalizedRect(
    double X,
    double Y,
    double Width,
    double Height);

public enum AnnotationTargetKind
{
    TextRange,
    ImageRegion
}

public sealed record WorkspaceAnnotation(
    string Id,
    string ProjectId,
    string AssetId,
    AnnotationTargetKind TargetKind,
    int? StartOffset,
    int? EndOffset,
    string? SelectedText,
    NormalizedRect? ImageRegion,
    string Note,
    string SourceRevisionId,
    string SourceSha256,
    bool IsStale,
    long CreatedUtc);

public enum WorkspacePreviewKind
{
    Text,
    Image,
    Unsupported
}

public sealed record WorkspacePreview(
    WorkspacePreviewKind Kind,
    string MediaType,
    long ByteLength,
    string? TextContent,
    int? LineCount,
    bool Truncated,
    int? ImageWidth,
    int? ImageHeight,
    bool FromCache);

public sealed record FtsSearchHit(
    string ProjectId,
    string AssetId,
    string Title,
    string Snippet,
    double Rank);

public enum MemoryScope
{
    Project,
    Personal
}

public enum MemorySourceKind
{
    ConversationTurn,
    WorkspaceAsset,
    Annotation,
    ManualNote
}

public sealed record MemoryRecord(
    string Id,
    MemoryScope Scope,
    string? ProjectId,
    string FactText,
    MemorySourceKind SourceKind,
    string SourceId,
    string SourceLabel,
    bool IsPinned,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record OutboundOmission(
    string ItemKind,
    string ItemLabel,
    string Reason);

public sealed record OutboundContextPreview(
    string? ProjectId,
    bool IsPrivateThread,
    string DestinationLabel,
    string? IncludedInstructions,
    IReadOnlyList<WorkspaceAsset> IncludedAssets,
    IReadOnlyList<ChatAttachment> IncludedAttachments,
    IReadOnlyList<MemoryRecord> IncludedMemories,
    IReadOnlyList<OutboundOmission> OmittedItems,
    string SerializedPayloadPreview,
    int EstimatedBytes,
    int EstimatedTokens,
    IReadOnlyList<ExternalCitationRecord>? IncludedExternalResources = null);

public sealed record LibraryItemUsage(
    LibraryItem Item,
    IReadOnlyList<string> ProjectIds,
    IReadOnlyList<string> ProjectNames,
    long SavedDuplicateBytes);

public sealed record LibraryTrialEvent(
    string Id,
    string EventKind,
    string? ProjectId,
    string ProjectName,
    string FileName,
    string LinkModeLabel,
    string BehaviorSummary,
    long CreatedUtc);

public sealed record LibrarySharingOverview(
    int TotalProjects,
    int SharedLibraryOriginalsCount,
    int CrossProjectSharedOriginalsCount,
    long TotalDeduplicatedBytesSaved,
    int ProjectCopyCount,
    int ExternalLinkCount,
    int MissingExternalCount,
    IReadOnlyList<LibraryItemUsage> LibraryUsage,
    IReadOnlyList<LibraryTrialEvent> TrialEvents);

public class WorkspaceException : Exception
{
    public WorkspaceException(string errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}

public sealed class WorkspaceScopeException : WorkspaceException
{
    public const string DefaultErrorCode = "outside_workspace_scope";

    public WorkspaceScopeException(string message, Exception? innerException = null)
        : base(DefaultErrorCode, message, innerException)
    {
    }
}

public class WorkspaceValidationException : WorkspaceException
{
    public WorkspaceValidationException(string errorCode, string message, Exception? innerException = null)
        : base(errorCode, message, innerException)
    {
    }
}

public sealed class WorkspaceNotFoundException : WorkspaceException
{
    public WorkspaceNotFoundException(string errorCode, string message, Exception? innerException = null)
        : base(errorCode, message, innerException)
    {
    }
}

public static class WorkspaceFormatters
{
    public const string ProjectCopyDisplayLabel = "Project copy";
    public const string ExternalLinkDisplayLabel = "External link";
    public const string SharedLibraryDisplayLabel = "Shared library";

    public static string GetDisplayLabel(AssetLinkKind linkKind) => linkKind switch
    {
        AssetLinkKind.ProjectCopy => ProjectCopyDisplayLabel,
        AssetLinkKind.ExternalLink => ExternalLinkDisplayLabel,
        AssetLinkKind.LibraryReference => SharedLibraryDisplayLabel,
        _ => throw new ArgumentOutOfRangeException(nameof(linkKind))
    };

    public static string FormatLinkKind(AssetLinkKind linkKind) => linkKind switch
    {
        AssetLinkKind.ProjectCopy => "project_copy",
        AssetLinkKind.ExternalLink => "external_link",
        AssetLinkKind.LibraryReference => "library_reference",
        _ => throw new ArgumentOutOfRangeException(nameof(linkKind))
    };

    public static AssetLinkKind ParseLinkKind(string modeOrKind)
    {
        if (string.IsNullOrWhiteSpace(modeOrKind))
            throw new WorkspaceValidationException("invalid_argument", "Asset import mode is required.");

        return NormalizeToken(modeOrKind) switch
        {
            "copy" or "projectcopy" => AssetLinkKind.ProjectCopy,
            "link" or "externallink" => AssetLinkKind.ExternalLink,
            "library" or "libraryreference" or "sharedlibrary" => AssetLinkKind.LibraryReference,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported asset import mode '{modeOrKind}'.")
        };
    }

    public static string FormatHealthStatus(AssetHealthStatus status) => status switch
    {
        AssetHealthStatus.Ok => "ok",
        AssetHealthStatus.ModifiedRevision => "modified_revision",
        AssetHealthStatus.MissingExternal => "missing_external",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    public static AssetHealthStatus ParseHealthStatus(string status)
    {
        if (string.IsNullOrWhiteSpace(status))
            throw new WorkspaceValidationException("invalid_argument", "Asset health status is required.");

        return NormalizeToken(status) switch
        {
            "ok" or "healthy" => AssetHealthStatus.Ok,
            "modifiedrevision" or "modified" => AssetHealthStatus.ModifiedRevision,
            "missingexternal" or "missing" => AssetHealthStatus.MissingExternal,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported asset health status '{status}'.")
        };
    }

    public static string FormatAnnotationKind(AnnotationTargetKind kind) => kind switch
    {
        AnnotationTargetKind.TextRange => "text",
        AnnotationTargetKind.ImageRegion => "image",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string FormatAnnotationStorageKind(AnnotationTargetKind kind) => kind switch
    {
        AnnotationTargetKind.TextRange => "text_range",
        AnnotationTargetKind.ImageRegion => "image_region",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static AnnotationTargetKind ParseAnnotationKind(string kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            throw new WorkspaceValidationException("invalid_argument", "Annotation target kind is required.");

        return NormalizeToken(kind) switch
        {
            "text" or "textrange" => AnnotationTargetKind.TextRange,
            "image" or "imageregion" => AnnotationTargetKind.ImageRegion,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported annotation target kind '{kind}'.")
        };
    }

    public static string FormatPreviewKind(WorkspacePreviewKind kind) => kind switch
    {
        WorkspacePreviewKind.Text => "text",
        WorkspacePreviewKind.Image => "image",
        WorkspacePreviewKind.Unsupported => "unsupported",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string FormatMemoryScope(MemoryScope scope) => scope switch
    {
        MemoryScope.Project => "project",
        MemoryScope.Personal => "personal",
        _ => throw new ArgumentOutOfRangeException(nameof(scope))
    };

    public static MemoryScope ParseMemoryScope(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
            throw new WorkspaceValidationException("invalid_argument", "Memory scope is required.");

        return NormalizeToken(scope) switch
        {
            "project" => MemoryScope.Project,
            "personal" => MemoryScope.Personal,
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported memory scope '{scope}'.")
        };
    }

    public static string FormatMemorySourceKind(MemorySourceKind sourceKind) => sourceKind switch
    {
        MemorySourceKind.ConversationTurn => "turn",
        MemorySourceKind.WorkspaceAsset => "asset",
        MemorySourceKind.Annotation => "annotation",
        MemorySourceKind.ManualNote => "note",
        _ => throw new ArgumentOutOfRangeException(nameof(sourceKind))
    };

    public static MemorySourceKind ParseMemorySourceKind(string sourceKind)
    {
        if (string.IsNullOrWhiteSpace(sourceKind))
            throw new WorkspaceValidationException("invalid_source_kind", "Memory source kind is required.");

        return NormalizeToken(sourceKind) switch
        {
            "turn" or "conversationturn" => MemorySourceKind.ConversationTurn,
            "asset" or "workspaceasset" => MemorySourceKind.WorkspaceAsset,
            "annotation" => MemorySourceKind.Annotation,
            "note" or "manualnote" => MemorySourceKind.ManualNote,
            _ => throw new WorkspaceValidationException("invalid_source_kind", $"Unsupported memory source kind '{sourceKind}'.")
        };
    }

    public static string GuessMediaType(string? fileNameOrPath, ReadOnlySpan<byte> headerBytes = default)
    {
        if (!headerBytes.IsEmpty)
        {
            if (headerBytes.Length >= 8 &&
                headerBytes[0] == 0x89 && headerBytes[1] == 0x50 && headerBytes[2] == 0x4E && headerBytes[3] == 0x47 &&
                headerBytes[4] == 0x0D && headerBytes[5] == 0x0A && headerBytes[6] == 0x1A && headerBytes[7] == 0x0A)
            {
                return "image/png";
            }

            if (headerBytes.Length >= 3 && headerBytes[0] == 0xFF && headerBytes[1] == 0xD8 && headerBytes[2] == 0xFF)
                return "image/jpeg";

            if (headerBytes.Length >= 6 &&
                headerBytes[0] == (byte)'G' && headerBytes[1] == (byte)'I' && headerBytes[2] == (byte)'F' &&
                headerBytes[3] == (byte)'8' && (headerBytes[4] == (byte)'7' || headerBytes[4] == (byte)'9') &&
                headerBytes[5] == (byte)'a')
            {
                return "image/gif";
            }

            if (headerBytes.Length >= 12 &&
                headerBytes[0] == (byte)'R' && headerBytes[1] == (byte)'I' && headerBytes[2] == (byte)'F' && headerBytes[3] == (byte)'F' &&
                headerBytes[8] == (byte)'W' && headerBytes[9] == (byte)'E' && headerBytes[10] == (byte)'B' && headerBytes[11] == (byte)'P')
            {
                return "image/webp";
            }

            if (headerBytes.Length >= 2 && headerBytes[0] == (byte)'B' && headerBytes[1] == (byte)'M')
                return "image/bmp";

            if (headerBytes.Length >= 5 &&
                headerBytes[0] == (byte)'%' && headerBytes[1] == (byte)'P' && headerBytes[2] == (byte)'D' &&
                headerBytes[3] == (byte)'F' && headerBytes[4] == (byte)'-')
            {
                return "application/pdf";
            }

            if (headerBytes.Length >= 2 && headerBytes[0] == 0x1F && headerBytes[1] == 0x8B)
                return "application/gzip";

            if (headerBytes.Length >= 4 &&
                headerBytes[0] == (byte)'P' && headerBytes[1] == (byte)'K' &&
                ((headerBytes[2] == 0x03 && headerBytes[3] == 0x04) ||
                 (headerBytes[2] == 0x05 && headerBytes[3] == 0x06)))
            {
                string zipExt = string.IsNullOrWhiteSpace(fileNameOrPath)
                    ? ""
                    : Path.GetExtension(fileNameOrPath.Trim()).ToLowerInvariant();
                if (zipExt is not (".docx" or ".xlsx" or ".pptx"))
                    return "application/zip";
            }
        }

        string ext = string.IsNullOrWhiteSpace(fileNameOrPath)
            ? ""
            : Path.GetExtension(fileNameOrPath.Trim()).ToLowerInvariant();

        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" or ".dib" => "image/bmp",
            ".ico" => "image/x-icon",
            ".svg" or ".svgz" => "image/svg+xml",
            ".pdf" => "application/pdf",
            ".docx" => ArtifactFormatters.DocxMediaType,
            ".xlsx" => ArtifactFormatters.XlsxMediaType,
            ".pptx" => ArtifactFormatters.PptxMediaType,
            ".zip" => "application/zip",
            ".7z" => "application/x-7z-compressed",
            ".tar" => "application/x-tar",
            ".gz" or ".tgz" => "application/gzip",
            ".bz2" => "application/x-bzip2",
            ".xz" => "application/x-xz",
            ".rar" => "application/vnd.rar",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".wasm" => "application/wasm",
            ".sqlite" or ".db" => "application/vnd.sqlite3",
            ".parquet" => "application/vnd.apache.parquet",
            ".md" or ".markdown" => "text/markdown",
            ".json" or ".jsonl" => "application/json",
            ".xml" or ".axaml" or ".xaml" or ".csproj" or ".slnx" => "application/xml",
            ".csv" => "text/csv",
            ".tsv" => "text/tab-separated-values",
            ".html" or ".htm" => "text/html",
            ".css" => "text/css",
            ".cs" => "text/x-csharp",
            ".js" or ".mjs" => "text/javascript",
            ".ts" or ".tsx" => "text/typescript",
            ".py" => "text/x-python",
            ".sql" => "application/sql",
            ".yaml" or ".yml" => "application/yaml",
            ".txt" or ".log" or ".ini" or ".cfg" or ".toml" or ".ps1" or ".sh" or ".bat" or ".cmd" or
            ".c" or ".cpp" or ".h" or ".hpp" or ".rs" or ".go" or ".java" or ".rb" or ".php" or ".swift" or ".kt" => "text/plain",
            _ => "application/octet-stream"
        };
    }

    internal static string NormalizeToken(string raw)
    {
        Span<char> buffer = raw.Length <= 64 ? stackalloc char[raw.Length] : new char[raw.Length];
        int count = 0;
        foreach (char c in raw)
        {
            if (c is '-' or '_' or ' ' or '\t' or '\r' or '\n')
                continue;
            buffer[count++] = char.ToLowerInvariant(c);
        }

        return new string(buffer[..count]);
    }
}
