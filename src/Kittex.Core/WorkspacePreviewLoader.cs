using System.Buffers.Binary;
using System.Text;

namespace Kittex.Core;

public sealed class WorkspacePreviewLoader
{
    public const int DefaultMaxCacheEntries = 16;
    public const long DefaultMaxCacheBytes = 8 * 1024 * 1024;
    public const int DefaultMaxTextPreviewBytes = 256 * 1024;
    private const int MaxImageHeaderInspectBytes = 64 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Be = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".dib", ".webp",
        ".ico", ".cur", ".tif", ".tiff", ".heic", ".heif", ".avif", ".jxl", ".psd", ".tga"
    };

    private sealed record CacheItem(
        string Key,
        long FileByteLength,
        long LastWriteUtcTicks,
        long EstimatedMemoryBytes,
        WorkspacePreview Preview);

    private readonly object _cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<CacheItem>> _index = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<CacheItem> _lru = new();
    private readonly int _maxEntries;
    private readonly long _maxTotalBytes;
    private readonly int _maxTextPreviewBytes;
    private long _cachedBytes;

    public WorkspacePreviewLoader(
        int maxEntries = DefaultMaxCacheEntries,
        long maxTotalBytes = DefaultMaxCacheBytes,
        int maxTextPreviewBytes = DefaultMaxTextPreviewBytes)
    {
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries));
        if (maxTotalBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTotalBytes));
        if (maxTextPreviewBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxTextPreviewBytes));

        _maxEntries = maxEntries;
        _maxTotalBytes = maxTotalBytes;
        _maxTextPreviewBytes = maxTextPreviewBytes;
    }

    public int CachedEntryCount
    {
        get
        {
            lock (_cacheGate)
                return _index.Count;
        }
    }

    public long CachedByteCount
    {
        get
        {
            lock (_cacheGate)
                return _cachedBytes;
        }
    }

    public void ClearCache()
    {
        lock (_cacheGate)
        {
            _index.Clear();
            _lru.Clear();
            _cachedBytes = 0;
        }
    }

    public void Invalidate(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        string canonical = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(filePath.Trim()));
        lock (_cacheGate)
        {
            if (_index.TryGetValue(canonical, out var node))
            {
                RemoveNodeLocked(node);
            }
        }
    }

    public WorkspacePreview LoadWorkspacePath(string? projectRoot, string relativeOrFullPath) =>
        LoadWorkspacePathAsync(projectRoot, relativeOrFullPath, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    public Task<WorkspacePreview> LoadWorkspacePathAsync(
        string? projectRoot,
        string relativeOrFullPath,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string canonicalRoot = ScopedFileExplorer.ValidateAndCanonicalizeRoot(projectRoot);
        string physicalRoot = ScopedFileExplorer.ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        string canonicalPath = ScopedFileExplorer.ResolveScopedPath(
            canonicalRoot,
            relativeOrFullPath,
            allowRootItself: false,
            allowLeafReparsePoint: false);

        if (ScopedFileExplorer.IsWorkspaceTrashPath(canonicalRoot, physicalRoot, canonicalPath))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot preview internal workspace trash entries.");
        }

        return LoadFromPathAsync(canonicalPath, cancellationToken);
    }

    public WorkspacePreview LoadAsset(WorkspaceAsset asset)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return LoadFromPath(asset.ResolvedPath, asset.FileName);
    }

    public Task<WorkspacePreview> LoadAssetAsync(WorkspaceAsset asset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        return LoadFromPathAsync(asset.ResolvedPath, cancellationToken, asset.FileName);
    }

    public WorkspacePreview LoadAsset(WorkspaceStore store, string assetId, string? projectId = null) =>
        LoadAssetAsync(store, assetId, projectId, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    public Task<WorkspacePreview> LoadAssetAsync(
        WorkspaceStore store,
        string assetId,
        string? projectId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        cancellationToken.ThrowIfCancellationRequested();

        var asset = store.GetAsset(assetId)
            ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{assetId}' was not found.");

        if (!string.IsNullOrWhiteSpace(projectId) &&
            !string.Equals(asset.ProjectId, projectId.Trim(), StringComparison.Ordinal))
        {
            throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{assetId}' was not found in project '{projectId}'.");
        }

        return LoadAssetAsync(asset, cancellationToken);
    }

    public WorkspacePreview LoadFromPath(string filePath, string? displayFileName = null) =>
        LoadFromPathAsync(filePath, CancellationToken.None, displayFileName)
            .GetAwaiter()
            .GetResult();

    public async Task<WorkspacePreview> LoadFromPathAsync(
        string filePath,
        CancellationToken cancellationToken = default,
        string? displayFileName = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(filePath))
            throw new WorkspaceValidationException("invalid_argument", "File path is required for preview.");

        string canonicalPath;
        try
        {
            canonicalPath = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(filePath.Trim()));
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid preview file path '{filePath}'.", ex);
        }

        if (ScopedFileExplorer.ContainsTrashDirectorySegment(canonicalPath))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot preview internal workspace trash entries.");
        }

        var info = new FileInfo(canonicalPath);
        if (!info.Exists)
        {
            throw new WorkspaceNotFoundException("file_not_found", $"Preview target '{canonicalPath}' does not exist.");
        }

        long fileLength = info.Length;
        long lastWriteTicks = info.LastWriteTimeUtc.Ticks;

        lock (_cacheGate)
        {
            if (_index.TryGetValue(canonicalPath, out var existingNode))
            {
                var item = existingNode.Value;
                if (item.FileByteLength == fileLength && item.LastWriteUtcTicks == lastWriteTicks)
                {
                    _lru.Remove(existingNode);
                    _lru.AddFirst(existingNode);
                    return item.Preview with { FromCache = true };
                }

                RemoveNodeLocked(existingNode);
            }
        }

        string effectiveFileName = string.IsNullOrWhiteSpace(displayFileName)
            ? Path.GetFileName(canonicalPath)
            : displayFileName;

        WorkspacePreview freshPreview = await BuildPreviewAsync(
            canonicalPath,
            effectiveFileName,
            fileLength,
            _maxTextPreviewBytes,
            cancellationToken).ConfigureAwait(false);

        long estimatedMemory = EstimatePreviewMemoryBytes(canonicalPath, freshPreview);
        if (estimatedMemory <= _maxTotalBytes)
        {
            lock (_cacheGate)
            {
                if (_index.TryGetValue(canonicalPath, out var raceNode))
                    RemoveNodeLocked(raceNode);

                var stored = freshPreview with { FromCache = false };
                var cacheItem = new CacheItem(canonicalPath, fileLength, lastWriteTicks, estimatedMemory, stored);
                var newNode = new LinkedListNode<CacheItem>(cacheItem);
                _lru.AddFirst(newNode);
                _index[canonicalPath] = newNode;
                _cachedBytes += estimatedMemory;

                while (_index.Count > _maxEntries || (_index.Count > 1 && _cachedBytes > _maxTotalBytes))
                {
                    if (_lru.Last is { } tail)
                        RemoveNodeLocked(tail);
                    else
                        break;
                }
            }
        }

        return freshPreview with { FromCache = false };
    }

    private void RemoveNodeLocked(LinkedListNode<CacheItem> node)
    {
        _lru.Remove(node);
        _index.Remove(node.Value.Key);
        _cachedBytes = Math.Max(0, _cachedBytes - node.Value.EstimatedMemoryBytes);
    }

    private static long EstimatePreviewMemoryBytes(string path, WorkspacePreview preview)
    {
        long baseOverhead = 128 + (path.Length * 2L);
        long textCost = preview.TextContent is { } text ? text.Length * 2L : 0;
        return baseOverhead + textCost;
    }

    private static async Task<WorkspacePreview> BuildPreviewAsync(
        string canonicalPath,
        string fileName,
        long totalByteLength,
        int maxTextBytes,
        CancellationToken cancellationToken)
    {
        int bytesToRead = (int)Math.Min(totalByteLength, Math.Max(maxTextBytes + 4, MaxImageHeaderInspectBytes));
        byte[] buffer = bytesToRead == 0 ? [] : new byte[bytesToRead];
        int actualRead = 0;

        try
        {
            using var fs = new FileStream(
                canonicalPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16 * 1024,
                useAsync: true);

            totalByteLength = fs.Length;
            while (actualRead < buffer.Length)
            {
                int read = await fs.ReadAsync(buffer.AsMemory(actualRead, buffer.Length - actualRead), cancellationToken)
                    .ConfigureAwait(false);
                if (read == 0)
                    break;
                actualRead += read;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FileNotFoundException ex)
        {
            throw new WorkspaceNotFoundException("file_not_found", $"Preview target '{canonicalPath}' does not exist.", ex);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new WorkspaceNotFoundException("file_not_found", $"Preview target '{canonicalPath}' does not exist.", ex);
        }
        catch (Exception)
        {
            return new WorkspacePreview(
                Kind: WorkspacePreviewKind.Unsupported,
                MediaType: "application/octet-stream",
                ByteLength: totalByteLength,
                TextContent: null,
                LineCount: null,
                Truncated: false,
                ImageWidth: null,
                ImageHeight: null,
                FromCache: false);
        }

        ReadOnlySpan<byte> sample = buffer.AsSpan(0, actualRead);
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        bool hasImageExtension = ImageExtensions.Contains(ext);
        bool hasImageMagic = LooksLikeImageMagic(sample, ext);

        if (TryParseRasterImageHeader(sample, totalByteLength, out string? imageMediaType, out int width, out int height))
        {
            return new WorkspacePreview(
                Kind: WorkspacePreviewKind.Image,
                MediaType: imageMediaType!,
                ByteLength: totalByteLength,
                TextContent: null,
                LineCount: null,
                Truncated: false,
                ImageWidth: width,
                ImageHeight: height,
                FromCache: false);
        }

        // Corrupt or truncated image files (or unsupported image extensions) must report Unsupported, never Text.
        if (hasImageExtension || hasImageMagic)
        {
            return new WorkspacePreview(
                Kind: WorkspacePreviewKind.Unsupported,
                MediaType: WorkspaceFormatters.GuessMediaType(fileName),
                ByteLength: totalByteLength,
                TextContent: null,
                LineCount: null,
                Truncated: false,
                ImageWidth: null,
                ImageHeight: null,
                FromCache: false);
        }

        bool truncated = totalByteLength > maxTextBytes;
        int textSliceLen = truncated ? Math.Min(actualRead, maxTextBytes) : actualRead;
        ReadOnlySpan<byte> textSlice = buffer.AsSpan(0, textSliceLen);

        if (TryDecodeTextPreview(textSlice, truncated, out string decodedText))
        {
            string mediaType = WorkspaceFormatters.GuessMediaType(fileName, textSlice);
            if (mediaType == "application/octet-stream")
                mediaType = "text/plain";

            int lineCount = CountLines(decodedText);
            return new WorkspacePreview(
                Kind: WorkspacePreviewKind.Text,
                MediaType: mediaType,
                ByteLength: totalByteLength,
                TextContent: decodedText,
                LineCount: lineCount,
                Truncated: truncated,
                ImageWidth: null,
                ImageHeight: null,
                FromCache: false);
        }

        return new WorkspacePreview(
            Kind: WorkspacePreviewKind.Unsupported,
            MediaType: WorkspaceFormatters.GuessMediaType(fileName, sample),
            ByteLength: totalByteLength,
            TextContent: null,
            LineCount: null,
            Truncated: false,
            ImageWidth: null,
            ImageHeight: null,
            FromCache: false);
    }

    public static bool TryParseRasterImageHeader(
        ReadOnlySpan<byte> bytes,
        long totalFileBytes,
        out string? mediaType,
        out int width,
        out int height)
    {
        mediaType = null;
        width = 0;
        height = 0;

        if (bytes.Length < 10)
            return false;

        // 1. PNG
        if (bytes.Length >= 8 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
        {
            if (bytes.Length < 33)
                return false;

            uint ihdrLength = BinaryPrimitives.ReadUInt32BigEndian(bytes.Slice(8, 4));
            if (ihdrLength != 13 || !bytes.Slice(12, 4).SequenceEqual("IHDR"u8))
                return false;

            int w = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(16, 4));
            int h = BinaryPrimitives.ReadInt32BigEndian(bytes.Slice(20, 4));
            if (w <= 0 || h <= 0)
                return false;

            mediaType = "image/png";
            width = w;
            height = h;
            return true;
        }

        // 2. GIF (GIF87a / GIF89a)
        if (bytes.Length >= 6 &&
            bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' &&
            bytes[3] == (byte)'8' && (bytes[4] == (byte)'7' || bytes[4] == (byte)'9') &&
            bytes[5] == (byte)'a')
        {
            if (bytes.Length < 14)
                return false;

            int w = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(6, 2));
            int h = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(8, 2));
            if (w <= 0 || h <= 0)
                return false;

            mediaType = "image/gif";
            width = w;
            height = h;
            return true;
        }

        // 3. BMP
        if (bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            if (bytes.Length < 22)
                return false;

            uint declaredFileSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(2, 4));
            uint dibHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(14, 4));
            if (declaredFileSize > 0 && totalFileBytes > 0 && totalFileBytes < 22)
                return false;

            if (dibHeaderSize == 12)
            {
                int w = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(18, 2));
                int h = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(20, 2));
                if (w <= 0 || h <= 0)
                    return false;

                mediaType = "image/bmp";
                width = w;
                height = h;
                return true;
            }

            if (dibHeaderSize is >= 40 and <= 256 && bytes.Length >= 26)
            {
                int w = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(18, 4));
                int rawH = BinaryPrimitives.ReadInt32LittleEndian(bytes.Slice(22, 4));
                if (w <= 0 || rawH == 0 || rawH == int.MinValue)
                    return false;

                int h = Math.Abs(rawH);
                mediaType = "image/bmp";
                width = w;
                height = h;
                return true;
            }

            return false;
        }

        // 4. WebP (RIFF....WEBP)
        if (bytes.Length >= 12 &&
            bytes.Slice(0, 4).SequenceEqual("RIFF"u8) &&
            bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            if (bytes.Length < 25)
                return false;

            uint riffSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(4, 4));
            if (riffSize < 12)
                return false;

            ReadOnlySpan<byte> chunkType = bytes.Slice(12, 4);
            if (chunkType.SequenceEqual("VP8 "u8))
            {
                if (bytes.Length < 30)
                    return false;
                if (bytes[23] != 0x9D || bytes[24] != 0x01 || bytes[25] != 0x2A)
                    return false;

                int w = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(26, 2)) & 0x3FFF;
                int h = BinaryPrimitives.ReadUInt16LittleEndian(bytes.Slice(28, 2)) & 0x3FFF;
                if (w <= 0 || h <= 0)
                    return false;

                mediaType = "image/webp";
                width = w;
                height = h;
                return true;
            }

            if (chunkType.SequenceEqual("VP8L"u8))
            {
                if (bytes.Length < 25 || bytes[20] != 0x2F)
                    return false;

                uint packed = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(21, 4));
                int w = (int)(packed & 0x3FFF) + 1;
                int h = (int)((packed >> 14) & 0x3FFF) + 1;
                if (w <= 0 || h <= 0)
                    return false;

                mediaType = "image/webp";
                width = w;
                height = h;
                return true;
            }

            if (chunkType.SequenceEqual("VP8X"u8))
            {
                if (bytes.Length < 30)
                    return false;

                int w = (bytes[24] | (bytes[25] << 8) | (bytes[26] << 16)) + 1;
                int h = (bytes[27] | (bytes[28] << 8) | (bytes[29] << 16)) + 1;
                if (w <= 0 || h <= 0)
                    return false;

                mediaType = "image/webp";
                width = w;
                height = h;
                return true;
            }

            return false;
        }

        // 5. JPEG
        if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
        {
            int offset = 2;
            while (offset < bytes.Length)
            {
                if (bytes[offset] != 0xFF)
                    return false;

                while (offset < bytes.Length && bytes[offset] == 0xFF)
                    offset++;

                if (offset >= bytes.Length)
                    return false;

                byte marker = bytes[offset++];
                if (marker is 0xD9 or 0xDA)
                    return false;

                if (marker == 0x01 || marker is >= 0xD0 and <= 0xD8)
                    continue;

                if (offset + 2 > bytes.Length)
                    return false;

                ushort segmentLength = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset, 2));
                if (segmentLength < 2 || offset + segmentLength > bytes.Length)
                    return false;

                bool isSof = marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC);
                if (isSof)
                {
                    if (segmentLength < 7)
                        return false;

                    int h = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 3, 2));
                    int w = BinaryPrimitives.ReadUInt16BigEndian(bytes.Slice(offset + 5, 2));
                    if (w <= 0 || h <= 0)
                        return false;

                    mediaType = "image/jpeg";
                    width = w;
                    height = h;
                    return true;
                }

                offset += segmentLength;
            }

            return false;
        }

        return false;
    }

    public static bool TryReadFileText(
        string filePath,
        int maxBytes,
        out string text,
        out bool truncated)
    {
        text = "";
        truncated = false;

        try
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            long length = fs.Length;
            if (length == 0)
                return true;

            truncated = length > maxBytes;
            int toRead = (int)Math.Min(length, maxBytes);
            byte[] buffer = new byte[toRead];
            int offset = 0;
            while (offset < toRead)
            {
                int read = fs.Read(buffer, offset, toRead - offset);
                if (read == 0)
                    break;
                offset += read;
            }

            string ext = Path.GetExtension(filePath).ToLowerInvariant();
            if (ImageExtensions.Contains(ext))
                return false;

            ReadOnlySpan<byte> slice = buffer.AsSpan(0, offset);
            if (LooksLikeImageMagic(slice, ext))
                return false;

            return TryDecodeTextPreview(slice, truncated, out text);
        }
        catch (Exception)
        {
            text = "";
            truncated = false;
            return false;
        }
    }

    internal static bool TryDecodeTextPreview(ReadOnlySpan<byte> bytes, bool isTruncatedSlice, out string text)
    {
        text = "";
        if (bytes.IsEmpty)
            return true;

        // UTF-8 BOM
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            ReadOnlySpan<byte> payload = bytes[3..];
            if (payload.IndexOf((byte)0) >= 0)
                return false;

            if (isTruncatedSlice)
                payload = TrimIncompleteUtf8Tail(payload);

            return TryDecodeEncoding(StrictUtf8, payload, out text);
        }

        // UTF-16 LE BOM
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            ReadOnlySpan<byte> payload = bytes[2..];
            if ((payload.Length & 1) == 1)
            {
                if (!isTruncatedSlice)
                    return false;
                payload = payload[..^1];
            }

            if (isTruncatedSlice && payload.Length >= 2)
            {
                ushort lastUnit = BinaryPrimitives.ReadUInt16LittleEndian(payload[^2..]);
                if (char.IsHighSurrogate((char)lastUnit))
                    payload = payload[..^2];
            }

            return TryDecodeEncoding(StrictUtf16Le, payload, out text);
        }

        // UTF-16 BE BOM
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            ReadOnlySpan<byte> payload = bytes[2..];
            if ((payload.Length & 1) == 1)
            {
                if (!isTruncatedSlice)
                    return false;
                payload = payload[..^1];
            }

            if (isTruncatedSlice && payload.Length >= 2)
            {
                ushort lastUnit = BinaryPrimitives.ReadUInt16BigEndian(payload[^2..]);
                if (char.IsHighSurrogate((char)lastUnit))
                    payload = payload[..^2];
            }

            return TryDecodeEncoding(StrictUtf16Be, payload, out text);
        }

        // Unmarked UTF-8 / ASCII: reject NUL bytes and binary control chars
        if (bytes.IndexOf((byte)0) >= 0)
            return false;

        ReadOnlySpan<byte> utf8Slice = isTruncatedSlice ? TrimIncompleteUtf8Tail(bytes) : bytes;
        return TryDecodeEncoding(StrictUtf8, utf8Slice, out text);
    }

    private static bool TryDecodeEncoding(Encoding encoding, ReadOnlySpan<byte> bytes, out string text)
    {
        try
        {
            string candidate = encoding.GetString(bytes);
            foreach (char ch in candidate)
            {
                if (ch == '\0')
                {
                    text = "";
                    return false;
                }

                if (ch < 0x20 && ch is not ('\t' or '\n' or '\r' or '\f'))
                {
                    text = "";
                    return false;
                }
            }

            text = candidate;
            return true;
        }
        catch (DecoderFallbackException)
        {
            text = "";
            return false;
        }
    }

    private static ReadOnlySpan<byte> TrimIncompleteUtf8Tail(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return bytes;

        int inspectLimit = Math.Min(4, bytes.Length);
        for (int back = 1; back <= inspectLimit; back++)
        {
            byte b = bytes[^back];
            if ((b & 0x80) == 0)
                return bytes; // ASCII byte at tail is complete

            if ((b & 0xC0) == 0xC0)
            {
                int expectedLen = (b & 0xE0) == 0xC0 ? 2
                    : (b & 0xF0) == 0xE0 ? 3
                    : (b & 0xF8) == 0xF0 ? 4
                    : 0;

                if (expectedLen > back)
                    return bytes[..^back];

                return bytes;
            }
        }

        return bytes;
    }

    private static bool LooksLikeImageMagic(ReadOnlySpan<byte> bytes, string ext)
    {
        if (bytes.Length >= 4 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
        {
            return true;
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8)
            return true;

        if (bytes.Length >= 4 &&
            bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8')
        {
            return true;
        }

        if (bytes.Length >= 12 &&
            bytes.Slice(0, 4).SequenceEqual("RIFF"u8) &&
            bytes.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return true;
        }

        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M' &&
            ext is ".bmp" or ".dib" or "")
        {
            // Check if byte 2..6 contains non-printable binary or non-ASCII header bytes
            for (int i = 2; i < Math.Min(bytes.Length, 14); i++)
            {
                if (bytes[i] == 0)
                    return true;
            }
        }

        return false;
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0)
            return 0;

        int newlines = 0;
        foreach (char c in text)
        {
            if (c == '\n')
                newlines++;
        }

        return text[^1] == '\n' ? newlines : newlines + 1;
    }
}
