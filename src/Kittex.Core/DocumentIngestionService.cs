using System.Security.Cryptography;
using System.Text;

namespace Kittex.Core;

public sealed class DocumentIngestionService : IAsyncDisposable, IDisposable
{
    private const int MaxCachedResults = 64;
    private const int MaxStructuredContextCharsPerFile = 24_000;

    private static readonly Lazy<DocumentIngestionService> SharedInstance = new(() =>
    {
        var svc = new DocumentIngestionService(
            new DocumentWorkerClient(new DocumentWorkerOptions
            {
                IdleShutdownDelay = TimeSpan.FromSeconds(5)
            }),
            ownsWorker: true);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { svc.Dispose(); } catch { }
        };
        return svc;
    });

    private readonly DocumentWorkerClient _worker;
    private readonly bool _ownsWorker;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, IngestedDocumentResult Result)>> _cacheIndex = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, IngestedDocumentResult Result)> _cacheLru = new();
    private int _disposed;

    public DocumentIngestionService(DocumentWorkerClient? worker = null, bool ownsWorker = false)
    {
        if (worker is null)
        {
            _worker = new DocumentWorkerClient();
            _ownsWorker = true;
        }
        else
        {
            _worker = worker;
            _ownsWorker = ownsWorker;
        }
    }

    public static DocumentIngestionService Shared => SharedInstance.Value;

    public DocumentWorkerClient Worker => _worker;

    public async Task<IngestedDocumentResult> IngestBytesAsync(
        string fileName,
        string? mediaType,
        ReadOnlyMemory<byte> bytes,
        bool renderPagePreviews = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string safeName = string.IsNullOrWhiteSpace(fileName) ? "document.txt" : Path.GetFileName(fileName.Trim());
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes.Span));
        string cacheKey = $"{sha256}:{safeName}:{(renderPagePreviews ? "1" : "0")}";

        if (TryGetCached(cacheKey, out var cached))
            return cached;

        IngestedDocumentResult result;
        try
        {
            result = await _worker.IngestAsync(safeName, mediaType, bytes, renderPagePreviews, cancellationToken).ConfigureAwait(false);
        }
        catch (DocumentWorkerException ex) when (ex.ErrorCode == "worker_not_found")
        {
            result = IngestInProcessFallback(safeName, mediaType, bytes.Span, renderPagePreviews);
        }

        PutCached(cacheKey, result);
        return result;
    }

    public async Task<IngestedDocumentResult> IngestPathAsync(
        string filePath,
        string? projectRootPath = null,
        bool renderPagePreviews = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        string resolvedPath;
        if (!string.IsNullOrWhiteSpace(projectRootPath))
        {
            (_, resolvedPath) = WorkFileTools.ResolveWorkScopedPath(projectRootPath, filePath, allowRootItself: false);
        }
        else
        {
            string rawClean = WorkspaceStore.StripSurroundingQuotes(filePath).Trim();
            if (rawClean.IndexOf('\0') >= 0)
                throw new WorkspaceValidationException("invalid_argument", "Path contains invalid NUL characters.");

            bool hasDrive = rawClean.Length >= 2 &&
                char.IsAsciiLetter(rawClean[0]) &&
                rawClean[1] == ':' &&
                (rawClean.Length == 2 || rawClean[2] == '\\' || rawClean[2] == '/');
            if (rawClean.IndexOf(':', hasDrive ? 2 : 0) >= 0)
                throw new WorkspaceScopeException("Alternate data streams or invalid colons are not permitted in document paths.");

            resolvedPath = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(rawClean));
            if (ScopedFileExplorer.ContainsTrashDirectorySegment(resolvedPath) ||
                ScopedFileExplorer.ContainsTrashDirectorySegment(ScopedFileExplorer.ResolvePhysicalPathSegmentWise(resolvedPath)))
            {
                throw new WorkspaceScopeException("Cannot ingest internal workspace trash ('.kittex-trash') entries.");
            }
        }

        if (!File.Exists(resolvedPath))
            throw new WorkspaceNotFoundException("file_not_found", $"File '{resolvedPath}' does not exist.");

        byte[] bytes = await File.ReadAllBytesAsync(resolvedPath, cancellationToken).ConfigureAwait(false);
        string fileName = Path.GetFileName(resolvedPath);
        string mediaType = WorkspaceFormatters.GuessMediaType(fileName, bytes.AsSpan(0, Math.Min(bytes.Length, 64)));
        return await IngestBytesAsync(fileName, mediaType, bytes, renderPagePreviews, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IngestedDocumentResult> IngestAttachmentAsync(
        ChatAttachment attachment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        byte[] bytes = await attachment.ReadBytesAsync(cancellationToken).ConfigureAwait(false);
        return await IngestBytesAsync(attachment.FileName, attachment.MediaType, bytes, renderPagePreviews: false, cancellationToken).ConfigureAwait(false);
    }

    public static void EnsureAssetReadPermitted(
        WorkspaceStore store,
        WorkspaceAsset asset,
        string? activeProjectId = null,
        string? taskId = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(asset);

        string checkProjId = !string.IsNullOrWhiteSpace(activeProjectId) ? activeProjectId.Trim() : asset.ProjectId;
        if (string.IsNullOrWhiteSpace(checkProjId) || store.GetProject(checkProjId) is not { } project)
            return;

        var fileTools = new WorkFileTools(store);
        string? canonicalRoot = null;
        string? physicalRoot = null;
        if (!string.IsNullOrWhiteSpace(project.RootPath) && Directory.Exists(project.RootPath))
        {
            canonicalRoot = ScopedFileExplorer.ValidateAndCanonicalizeRoot(project.RootPath);
            physicalRoot = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalRoot);
        }

        var candidatePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddCandidate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;
            try
            {
                string full = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(raw));
                candidatePaths.Add(full);
                string phys = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(full);
                if (!string.IsNullOrWhiteSpace(phys))
                {
                    candidatePaths.Add(phys);
                    if (canonicalRoot is not null && physicalRoot is not null &&
                        ScopedFileExplorer.IsSameOrDescendantPath(phys, physicalRoot))
                    {
                        string rel = ScopedFileExplorer.ToNormalizedRelativePath(physicalRoot, phys);
                        string mapped = string.IsNullOrEmpty(rel)
                            ? canonicalRoot
                            : Path.Combine(canonicalRoot, rel.Replace('/', Path.DirectorySeparatorChar));
                        candidatePaths.Add(ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(mapped)));
                    }
                }
            }
            catch
            {
            }
        }

        AddCandidate(asset.ResolvedPath);
        if (canonicalRoot is not null && !candidatePaths.Any(p => ScopedFileExplorer.IsSameOrDescendantPath(p, canonicalRoot)))
        {
            candidatePaths.Add(canonicalRoot);
        }

        foreach (string candidate in candidatePaths)
        {
            var check = fileTools.CheckGrantForResolvedPath(
                projectId: project.Id,
                capability: WorkCapability.Read,
                resolvedTargetPath: candidate,
                operationId: null,
                explicitGrantId: null,
                allowReadForSearch: true,
                taskId: taskId);
            if (check.Grant?.Decision == WorkGrantDecision.Deny)
            {
                string display = canonicalRoot is not null && ScopedFileExplorer.IsSameOrDescendantPath(candidate, canonicalRoot)
                    ? ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, candidate)
                    : asset.FileName;
                if (string.IsNullOrEmpty(display))
                    display = asset.FileName;
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Read permission is explicitly denied for '{display}'.");
            }
        }
    }

    public async Task<IngestedDocumentResult> IngestAssetAsync(
        WorkspaceStore store,
        string assetId,
        string? expectedProjectId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var asset = store.GetAsset(assetId)
            ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{assetId}' was not found.");
        if (!string.IsNullOrWhiteSpace(expectedProjectId) &&
            !string.Equals(asset.ProjectId, expectedProjectId.Trim(), StringComparison.Ordinal))
        {
            throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{assetId}' was not found in project '{expectedProjectId}'.");
        }

        EnsureAssetReadPermitted(store, asset, expectedProjectId);

        var refreshed = store.RefreshAssetStatus(asset.Id);
        EnsureAssetReadPermitted(store, refreshed, expectedProjectId);
        if (refreshed.HealthStatus == AssetHealthStatus.MissingExternal || !File.Exists(refreshed.ResolvedPath))
            throw new WorkspaceNotFoundException("file_not_found", $"Asset file '{refreshed.FileName}' is missing at '{refreshed.ResolvedPath}'.");

        byte[] bytes = await File.ReadAllBytesAsync(refreshed.ResolvedPath, cancellationToken).ConfigureAwait(false);
        return await IngestBytesAsync(refreshed.FileName, refreshed.MediaType, bytes, renderPagePreviews: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IngestedDocumentResult> IngestLibraryItemAsync(
        WorkspaceStore store,
        string libraryItemId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var item = store.ListLibraryItems().FirstOrDefault(i => string.Equals(i.Id, libraryItemId.Trim(), StringComparison.Ordinal))
            ?? throw new WorkspaceNotFoundException("library_item_not_found", $"Library item '{libraryItemId}' was not found.");
        if (!File.Exists(item.BlobPath))
            throw new WorkspaceNotFoundException("file_not_found", $"Library blob '{item.BlobPath}' is missing.");

        byte[] bytes = await File.ReadAllBytesAsync(item.BlobPath, cancellationToken).ConfigureAwait(false);
        return await IngestBytesAsync(item.FileName, item.MediaType, bytes, renderPagePreviews: false, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<string> ExtractAttachmentTextForWireAsync(
        ChatAttachment attachment,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attachment);
        if (ChatAttachmentValidator.IsOfficeOpenXmlMediaType(attachment.MediaType) ||
            attachment.Kind == ChatAttachmentKind.Pdf)
        {
            var ingested = await Shared.IngestBytesAsync(
                attachment.FileName,
                attachment.MediaType,
                bytes,
                renderPagePreviews: false,
                cancellationToken).ConfigureAwait(false);
            return BoundText(ingested.StructuredText, MaxStructuredContextCharsPerFile);
        }

        return ChatAttachmentValidator.DecodeUtf8Text(bytes.Span);
    }

    public static bool TryExtractBoundedAssetExcerpt(
        string filePath,
        string fileName,
        string mediaType,
        int maxChars,
        out string excerpt)
    {
        excerpt = "";
        try
        {
            if (!File.Exists(filePath) || ScopedFileExplorer.ContainsTrashDirectorySegment(filePath))
                return false;

            var info = new FileInfo(filePath);
            if (info.Length <= 0 || info.Length > ChatAttachmentValidator.MaxDocumentBytes)
                return false;

            byte[] bytes = File.ReadAllBytes(filePath);
            var ingested = Shared.IngestBytesAsync(fileName, mediaType, bytes, renderPagePreviews: false, CancellationToken.None)
                .GetAwaiter()
                .GetResult();
            excerpt = BoundText(ingested.StructuredText, maxChars);
            return !string.IsNullOrWhiteSpace(excerpt);
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryExtractPlainTextForFtsIndex(
        string filePath,
        string fileName,
        string mediaType,
        int maxBytes,
        out string plainText)
    {
        plainText = "";
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists || info.Length <= 0 || info.Length > Math.Max(maxBytes, 10 * 1024 * 1024))
                return false;

            byte[] bytes = File.ReadAllBytes(filePath);
            if (!ArtifactFormatters.TryDetectArtifactFormat(fileName, mediaType, bytes, out var format))
                return false;

            if (format is not (ArtifactFormat.Docx or ArtifactFormat.Xlsx or ArtifactFormat.Pptx or ArtifactFormat.Pdf))
                return false;

            var ingested = IngestInProcessFallback(fileName, mediaType, bytes, renderPagePreviews: false);
            plainText = BoundText(ingested.PlainText, 128_000);
            return !string.IsNullOrWhiteSpace(plainText);
        }
        catch
        {
            return false;
        }
    }

    internal static IngestedDocumentResult IngestInProcessFallback(
        string fileName,
        string? mediaType,
        ReadOnlySpan<byte> bytes,
        bool renderPagePreviews)
    {
        if (!ArtifactFormatters.TryDetectArtifactFormat(fileName, mediaType, bytes, out var format))
            throw new WorkspaceValidationException("unsupported_format", $"Unsupported format for '{fileName}'.");

        string effectiveMedia = string.IsNullOrWhiteSpace(mediaType)
            ? ArtifactFormatters.GetCanonicalMediaType(format, fileName)
            : mediaType!;

        return format switch
        {
            ArtifactFormat.Docx or ArtifactFormat.Xlsx or ArtifactFormat.Pptx =>
                OpenXmlArtifactEngine.Ingest(fileName, format, effectiveMedia, bytes),
            ArtifactFormat.Pdf =>
                PdfArtifactEngine.Ingest(fileName, effectiveMedia, bytes, renderPagePreviews),
            _ =>
                TextAndStructuredArtifactEngine.Ingest(fileName, format, effectiveMedia, bytes)
        };
    }

    private static string BoundText(string text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            return text ?? "";
        return text[..maxChars] + "\n...[truncated]...";
    }

    private bool TryGetCached(string key, out IngestedDocumentResult result)
    {
        lock (_cacheGate)
        {
            if (_cacheIndex.TryGetValue(key, out var node))
            {
                _cacheLru.Remove(node);
                _cacheLru.AddFirst(node);
                result = node.Value.Result;
                return true;
            }
        }

        result = default!;
        return false;
    }

    private void PutCached(string key, IngestedDocumentResult result)
    {
        lock (_cacheGate)
        {
            if (_cacheIndex.TryGetValue(key, out var existing))
            {
                _cacheLru.Remove(existing);
                _cacheIndex.Remove(key);
            }

            var node = new LinkedListNode<(string Key, IngestedDocumentResult Result)>((key, result));
            _cacheLru.AddFirst(node);
            _cacheIndex[key] = node;

            while (_cacheIndex.Count > MaxCachedResults && _cacheLru.Last is { } tail)
            {
                _cacheLru.RemoveLast();
                _cacheIndex.Remove(tail.Value.Key);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        if (_ownsWorker)
            await _worker.DisposeAsync().ConfigureAwait(false);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
}
