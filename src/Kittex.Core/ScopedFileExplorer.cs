using System.Diagnostics;
using System.IO.Enumeration;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public sealed class ScopedFileExplorer
{
    public const string TrashDirectoryName = ".kittex-trash";

    private static readonly JsonSerializerOptions TrashJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly Action<ProcessStartInfo>? _revealLauncher;

    public ScopedFileExplorer(Action<ProcessStartInfo>? revealLauncher = null)
    {
        _revealLauncher = revealLauncher;
    }

    public static string ValidateAndCanonicalizeRoot(string? projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
        {
            throw new WorkspaceValidationException(
                "project_has_no_root",
                "This project does not have a configured workspace folder.");
        }

        if (projectRoot.IndexOf('\0') >= 0)
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Workspace root path contains invalid characters.");
        }

        string canonicalRoot;
        try
        {
            canonicalRoot = TrimTrailingSeparator(Path.GetFullPath(projectRoot.Trim()));
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                $"Invalid workspace root path '{projectRoot}'.",
                ex);
        }

        if (ContainsTrashDirectorySegment(canonicalRoot))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot use internal workspace trash ('.kittex-trash') as a workspace root.");
        }

        if (!Directory.Exists(canonicalRoot))
        {
            throw new WorkspaceNotFoundException(
                "directory_not_found",
                $"Workspace root folder '{canonicalRoot}' does not exist.");
        }

        return canonicalRoot;
    }

    public static string ResolveScopedPath(
        string? projectRoot,
        string? relativeOrFullPath,
        bool allowRootItself = true,
        bool allowLeafReparsePoint = false)
    {
        string canonicalRoot = ValidateAndCanonicalizeRoot(projectRoot);
        string physicalRoot = ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);

        string raw = (relativeOrFullPath ?? "").Trim();
        if (raw.IndexOf('\0') >= 0)
        {
            throw new WorkspaceValidationException("invalid_argument", "Path contains invalid characters.");
        }

        if (raw.Length == 0 || raw == "." || raw == "./" || raw == ".\\")
        {
            if (!allowRootItself)
            {
                throw new WorkspaceValidationException(
                    "invalid_argument",
                    "This file action cannot target the workspace root folder itself.");
            }

            return canonicalRoot;
        }

        // Reject UNC paths immediately before any filesystem/SMB call if root itself is not that UNC share.
        if ((raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal)) &&
            !canonicalRoot.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new WorkspaceScopeException("UNC network paths outside the workspace root are not permitted.");
        }

        // Reject NTFS Alternate Data Streams (e.g. "file.txt:secret") or unexpected colons beyond optional drive prefix.
        int colonScanStart = raw.Length >= 2 && char.IsAsciiLetter(raw[0]) && raw[1] == ':' ? 2 : 0;
        if (raw.IndexOf(':', colonScanStart) >= 0)
        {
            throw new WorkspaceValidationException("invalid_argument", "Alternate data streams or invalid colons are not permitted in workspace paths.");
        }

        string candidateFull;
        try
        {
            candidateFull = Path.IsPathRooted(raw)
                ? TrimTrailingSeparator(Path.GetFullPath(raw))
                : TrimTrailingSeparator(Path.GetFullPath(Path.Combine(canonicalRoot, raw)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid path '{raw}'.", ex);
        }

        if (!IsSameOrDescendantPath(candidateFull, canonicalRoot))
        {
            throw new WorkspaceScopeException(
                $"Requested path '{raw}' resolves outside the granted workspace root.");
        }

        if (PathsEqual(candidateFull, canonicalRoot))
        {
            if (!allowRootItself)
            {
                throw new WorkspaceValidationException(
                    "invalid_argument",
                    "This file action cannot target the workspace root folder itself.");
            }

            return canonicalRoot;
        }

        // Inspect every intermediate segment and the leaf itself for escaping symlinks/junctions.
        string rootPrefix = EnsureTrailingSeparator(canonicalRoot);
        string remainder = candidateFull[rootPrefix.Length..];
        string[] segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        string current = canonicalRoot;
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
            bool isLeaf = i == segments.Length - 1;

            if (!TryGetAttributes(current, out var attrs))
                continue;

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                if (!isLeaf || !allowLeafReparsePoint)
                {
                    EnsureReparsePointStaysInScope(current, attrs, canonicalRoot, physicalRoot);
                }
            }
        }

        return candidateFull;
    }

    public static string ToNormalizedRelativePath(string canonicalRoot, string fullPath)
    {
        if (PathsEqual(canonicalRoot, fullPath))
            return "";

        string rel = Path.GetRelativePath(canonicalRoot, fullPath);
        return rel.Replace('\\', '/');
    }

    public (IReadOnlyList<ExplorerEntry> Entries, bool HasMore, int SampledCount) EnumerateDirectoryFirstPage(
        string? projectRoot,
        string? relativePath = null,
        int pageSize = 200) =>
        EnumerateDirectoryFirstPageAsync(projectRoot, relativePath, pageSize, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    public Task<(IReadOnlyList<ExplorerEntry> Entries, bool HasMore, int SampledCount)> EnumerateDirectoryFirstPageAsync(
        string? projectRoot,
        string? relativePath = null,
        int pageSize = 200,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (pageSize <= 0)
            throw new WorkspaceValidationException("invalid_argument", "Page size must be greater than zero.");

        string canonicalRoot = ValidateAndCanonicalizeRoot(projectRoot);
        string physicalRoot = ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        string targetDir = ResolveScopedPath(canonicalRoot, relativePath, allowRootItself: true, allowLeafReparsePoint: false);
        if (IsWorkspaceTrashPath(canonicalRoot, physicalRoot, targetDir))
        {
            throw new WorkspaceValidationException("invalid_argument", "Cannot enumerate internal workspace trash entries.");
        }

        return Task.Run<(IReadOnlyList<ExplorerEntry> Entries, bool HasMore, int SampledCount)>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (File.Exists(targetDir) && !Directory.Exists(targetDir))
            {
                throw new WorkspaceValidationException(
                    "not_a_directory",
                    $"Path '{relativePath}' is a file, not a directory.");
            }

            if (!Directory.Exists(targetDir))
            {
                throw new WorkspaceNotFoundException(
                    "directory_not_found",
                    $"Directory '{relativePath}' does not exist in workspace.");
            }

            var enumOptions = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false,
                AttributesToSkip = 0
            };

            var topHeap = new PriorityQueue<(string Name, bool IsDir, long ByteLength, long LastWriteUtc), (bool IsDir, string Name)>(
                pageSize + 1,
                MaxCandidateKeyComparer.Instance);

            int sampledCount = 0;
            bool stoppedEarlyForBudget = false;
            var sw = Stopwatch.StartNew();

            var rawEnumerable = new FileSystemEnumerable<bool>(
                targetDir,
                (ref FileSystemEntry entry) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    ReadOnlySpan<char> nameSpan = entry.FileName;
                    if (nameSpan.Equals(TrashDirectoryName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                        return false;

                    FileAttributes attrs = entry.Attributes;
                    bool isDir = (attrs & FileAttributes.Directory) != 0;

                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        string candidateFull = entry.ToFullPath();
                        if (!IsReparsePointInScope(candidateFull, attrs, canonicalRoot, physicalRoot))
                            return false;
                    }

                    sampledCount++;

                    if (topHeap.Count >= pageSize && topHeap.TryPeek(out _, out var worstKey))
                    {
                        if (!isDir && worstKey.IsDir)
                        {
                            // All pageSize slots are already filled with directories.
                        }
                        else if (isDir == worstKey.IsDir)
                        {
                            int ci = nameSpan.CompareTo(worstKey.Name.AsSpan(), StringComparison.OrdinalIgnoreCase);
                            if (ci > 0 || (ci == 0 && nameSpan.SequenceCompareTo(worstKey.Name.AsSpan()) >= 0))
                            {
                                // Worse than current pageSize-th entry; skip without allocating strings!
                            }
                            else
                            {
                                string name = nameSpan.ToString();
                                long len = isDir ? 0L : entry.Length;
                                long lastWrite = SafeEntryUnixMs(ref entry);
                                topHeap.EnqueueDequeue((name, isDir, len, lastWrite), (isDir, name));
                            }
                        }
                        else
                        {
                            // Incoming is a directory while worstKey is a file -> directory always wins.
                            string name = nameSpan.ToString();
                            long lastWrite = SafeEntryUnixMs(ref entry);
                            topHeap.EnqueueDequeue((name, true, 0L, lastWrite), (true, name));
                        }
                    }
                    else
                    {
                        string name = nameSpan.ToString();
                        long len = isDir ? 0L : entry.Length;
                        long lastWrite = SafeEntryUnixMs(ref entry);
                        topHeap.Enqueue((name, isDir, len, lastWrite), (isDir, name));
                    }

                    return false;
                },
                enumOptions);

            using (var enumerator = rawEnumerable.GetEnumerator())
            {
                while (enumerator.MoveNext())
                {
                    // Transform callback populates topHeap; check soft latency ceiling every 256 items once > pageSize
                    if (sampledCount > pageSize && (sampledCount & 255) == 0 && sw.ElapsedMilliseconds >= 140)
                    {
                        stoppedEarlyForBudget = true;
                        break;
                    }
                }
            }

            string targetRelPrefix = ToNormalizedRelativePath(canonicalRoot, targetDir);
            var entries = new List<ExplorerEntry>(topHeap.Count);
            while (topHeap.TryDequeue(out var item, out _))
            {
                string fullEntryPath = Path.Combine(targetDir, item.Name);
                string relPath = targetRelPrefix.Length == 0 ? item.Name : $"{targetRelPrefix}/{item.Name}";
                entries.Add(new ExplorerEntry(
                    Name: item.Name,
                    RelativePath: relPath,
                    FullPath: fullEntryPath,
                    IsDirectory: item.IsDir,
                    ByteLength: item.ByteLength,
                    LastWriteUtc: item.LastWriteUtc));
            }

            entries.Sort(CompareExplorerEntries);
            bool hasMore = sampledCount > entries.Count || stoppedEarlyForBudget;
            return ((IReadOnlyList<ExplorerEntry>)entries, hasMore, sampledCount);
        }, cancellationToken);
    }

    public IReadOnlyList<ExplorerEntry> EnumerateDirectory(
        string? projectRoot,
        string? relativePath = null) =>
        EnumerateDirectoryAsync(projectRoot, relativePath, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    public Task<IReadOnlyList<ExplorerEntry>> EnumerateDirectoryAsync(
        string? projectRoot,
        string? relativePath = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string canonicalRoot = ValidateAndCanonicalizeRoot(projectRoot);
        string physicalRoot = ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        string targetDir = ResolveScopedPath(canonicalRoot, relativePath, allowRootItself: true, allowLeafReparsePoint: false);
        if (IsWorkspaceTrashPath(canonicalRoot, physicalRoot, targetDir))
        {
            throw new WorkspaceValidationException("invalid_argument", "Cannot enumerate internal workspace trash entries.");
        }

        return Task.Run<IReadOnlyList<ExplorerEntry>>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (File.Exists(targetDir) && !Directory.Exists(targetDir))
            {
                throw new WorkspaceValidationException(
                    "not_a_directory",
                    $"Path '{relativePath}' is a file, not a directory.");
            }

            if (!Directory.Exists(targetDir))
            {
                throw new WorkspaceNotFoundException(
                    "directory_not_found",
                    $"Directory '{relativePath}' does not exist in workspace.");
            }

            var entries = new List<ExplorerEntry>();
            var dirInfo = new DirectoryInfo(targetDir);

            foreach (var item in dirInfo.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (string.Equals(item.Name, TrashDirectoryName, StringComparison.OrdinalIgnoreCase))
                    continue;

                FileAttributes attrs;
                try
                {
                    attrs = item.Attributes;
                }
                catch (Exception)
                {
                    continue;
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0 &&
                    !IsReparsePointInScope(item.FullName, attrs, canonicalRoot, physicalRoot))
                {
                    // Never expose or traverse child junctions/symlinks whose targets escape projectRoot.
                    continue;
                }

                bool isDir = (attrs & FileAttributes.Directory) != 0;
                long byteLength = 0;
                if (!isDir && item is FileInfo fi)
                {
                    try
                    {
                        byteLength = fi.Length;
                    }
                    catch (Exception)
                    {
                        byteLength = 0;
                    }
                }

                long lastWriteUtc = SafeToUnixMilliseconds(item);
                string fullEntryPath = TrimTrailingSeparator(Path.GetFullPath(item.FullName));
                string relPath = ToNormalizedRelativePath(canonicalRoot, fullEntryPath);

                entries.Add(new ExplorerEntry(
                    Name: item.Name,
                    RelativePath: relPath,
                    FullPath: fullEntryPath,
                    IsDirectory: isDir,
                    ByteLength: byteLength,
                    LastWriteUtc: lastWriteUtc));
            }

            entries.Sort(CompareExplorerEntries);
            return entries;
        }, cancellationToken);
    }

    public IReadOnlyList<ExplorerEntry> FilterEntries(
        string? projectRoot,
        string? query,
        int limit = 100) =>
        FilterEntriesAsync(projectRoot, query, limit, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    public Task<IReadOnlyList<ExplorerEntry>> FilterEntriesAsync(
        string? projectRoot,
        string? query,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit <= 0)
        {
            throw new WorkspaceValidationException("invalid_argument", "Filter limit must be greater than zero.");
        }

        string canonicalRoot = ValidateAndCanonicalizeRoot(projectRoot);
        string physicalRoot = ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        string needle = (query ?? "").Trim();

        return Task.Run<IReadOnlyList<ExplorerEntry>>(() =>
        {
            var matched = new List<ExplorerEntry>();
            var visitedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                physicalRoot,
                Path.Combine(physicalRoot, TrashDirectoryName)
            };

            var pendingDirs = new Queue<DirectoryInfo>();
            pendingDirs.Enqueue(new DirectoryInfo(canonicalRoot));

            while (pendingDirs.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var currentDir = pendingDirs.Dequeue();

                IEnumerable<FileSystemInfo> children;
                try
                {
                    children = currentDir.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly);
                }
                catch (Exception)
                {
                    continue;
                }

                var subDirsToEnqueue = new List<DirectoryInfo>();

                foreach (var child in children)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (string.Equals(child.Name, TrashDirectoryName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    FileAttributes attrs;
                    try
                    {
                        attrs = child.Attributes;
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    bool isDir = (attrs & FileAttributes.Directory) != 0;
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        if (!IsReparsePointInScope(child.FullName, attrs, canonicalRoot, physicalRoot))
                            continue;
                    }

                    string childFull = TrimTrailingSeparator(Path.GetFullPath(child.FullName));
                    string relPath = ToNormalizedRelativePath(canonicalRoot, childFull);

                    if (isDir && child is DirectoryInfo subDir)
                    {
                        string physicalSubDir = ResolvePhysicalPathOrSelf(childFull, isDirectory: true);
                        if (visitedDirs.Add(physicalSubDir))
                        {
                            subDirsToEnqueue.Add(subDir);
                        }
                    }

                    if (needle.Length == 0 ||
                        child.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                        relPath.Contains(needle, StringComparison.OrdinalIgnoreCase))
                    {
                        long byteLength = 0;
                        if (!isDir && child is FileInfo fi)
                        {
                            try
                            {
                                byteLength = fi.Length;
                            }
                            catch (Exception)
                            {
                                byteLength = 0;
                            }
                        }

                        matched.Add(new ExplorerEntry(
                            Name: child.Name,
                            RelativePath: relPath,
                            FullPath: childFull,
                            IsDirectory: isDir,
                            ByteLength: byteLength,
                            LastWriteUtc: SafeToUnixMilliseconds(child)));
                    }
                }

                subDirsToEnqueue.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
                foreach (var sub in subDirsToEnqueue)
                    pendingDirs.Enqueue(sub);
            }

            matched.Sort(CompareExplorerEntries);
            if (matched.Count > limit)
                matched.RemoveRange(limit, matched.Count - limit);

            return matched;
        }, cancellationToken);
    }

    public ExplorerActionResult RenameEntry(string? projectRoot, string path, string newName)
    {
        string canonicalRoot = ValidateAndCanonicalizeRoot(projectRoot);
        string physicalRoot = ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        string sourceFull = ResolveScopedPath(canonicalRoot, path, allowRootItself: false, allowLeafReparsePoint: false);
        if (IsWorkspaceTrashPath(canonicalRoot, physicalRoot, sourceFull))
        {
            throw new WorkspaceValidationException("invalid_argument", "Cannot rename internal workspace trash entries.");
        }

        if (string.IsNullOrWhiteSpace(newName) || newName.IndexOf('\0') >= 0)
        {
            throw new WorkspaceValidationException("invalid_argument", "A valid new name is required for rename.");
        }

        string trimmedTarget = newName.Trim();
        if (trimmedTarget is "." or "..")
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid target name '{newName}'.");
        }

        string parentDir = Path.GetDirectoryName(sourceFull)
            ?? throw new WorkspaceValidationException("invalid_argument", "Cannot determine parent directory for rename.");

        string candidateTargetFull;
        try
        {
            candidateTargetFull = Path.IsPathRooted(trimmedTarget)
                ? TrimTrailingSeparator(Path.GetFullPath(trimmedTarget))
                : TrimTrailingSeparator(Path.GetFullPath(Path.Combine(parentDir, trimmedTarget)));
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid rename target '{newName}'.", ex);
        }

        // Check workspace scope boundary FIRST so '../escaped' reports outside_workspace_scope.
        if (!IsSameOrDescendantPath(candidateTargetFull, canonicalRoot) || PathsEqual(candidateTargetFull, canonicalRoot))
        {
            throw new WorkspaceScopeException("Rename target escapes the granted workspace root.");
        }

        if (string.Equals(Path.GetFileName(candidateTargetFull), TrashDirectoryName, StringComparison.OrdinalIgnoreCase) ||
            IsWorkspaceTrashPath(canonicalRoot, physicalRoot, candidateTargetFull))
        {
            throw new WorkspaceValidationException(
                "invalid_rename_target",
                "Cannot rename a workspace item to the reserved .kittex-trash name.");
        }

        // Also validate no reparse escape along target path.
        _ = ResolveScopedPath(canonicalRoot, candidateTargetFull, allowRootItself: false, allowLeafReparsePoint: false);

        string? targetParent = Path.GetDirectoryName(candidateTargetFull);
        if (targetParent is null || !PathsEqual(TrimTrailingSeparator(targetParent), TrimTrailingSeparator(parentDir)))
        {
            throw new WorkspaceValidationException(
                "invalid_rename_target",
                "Rename target must stay within the same parent folder; use move to relocate entries.");
        }

        if (!TryGetAttributes(sourceFull, out var attrs))
        {
            throw new WorkspaceNotFoundException("file_not_found", $"Source path '{path}' does not exist.");
        }

        bool isDir = (attrs & FileAttributes.Directory) != 0;
        bool samePathCaseChange = PathsEqual(sourceFull, candidateTargetFull);
        if (!samePathCaseChange && (File.Exists(candidateTargetFull) || Directory.Exists(candidateTargetFull)))
        {
            throw new WorkspaceValidationException(
                "target_already_exists",
                $"An item named '{Path.GetFileName(candidateTargetFull)}' already exists.");
        }

        if (string.Equals(sourceFull, candidateTargetFull, StringComparison.Ordinal))
        {
            return new ExplorerActionResult("rename", candidateTargetFull, Trashed: false);
        }

        if (isDir)
        {
            if (samePathCaseChange)
            {
                string tempHop = Path.Combine(parentDir, $".kittex_ren_{Guid.NewGuid():N}");
                Directory.Move(sourceFull, tempHop);
                Directory.Move(tempHop, candidateTargetFull);
            }
            else
            {
                Directory.Move(sourceFull, candidateTargetFull);
            }
        }
        else
        {
            File.Move(sourceFull, candidateTargetFull, overwrite: false);
        }

        WorkspaceStore.NotifyExplorerPathRenamedOrMoved(
            canonicalRoot,
            ToNormalizedRelativePath(canonicalRoot, sourceFull),
            ToNormalizedRelativePath(canonicalRoot, candidateTargetFull),
            isDir);

        return new ExplorerActionResult("rename", candidateTargetFull, Trashed: false);
    }

    public ExplorerActionResult MoveEntry(string? projectRoot, string path, string targetDirectory)
    {
        string canonicalRoot = ValidateAndCanonicalizeRoot(projectRoot);
        string physicalRoot = ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        string sourceFull = ResolveScopedPath(canonicalRoot, path, allowRootItself: false, allowLeafReparsePoint: false);
        if (IsWorkspaceTrashPath(canonicalRoot, physicalRoot, sourceFull))
        {
            throw new WorkspaceValidationException("invalid_argument", "Cannot move internal workspace trash entries.");
        }

        if (string.IsNullOrWhiteSpace(targetDirectory))
        {
            throw new WorkspaceValidationException("invalid_argument", "Target directory is required for move.");
        }

        string destDirFull = ResolveScopedPath(canonicalRoot, targetDirectory, allowRootItself: true, allowLeafReparsePoint: false);
        if (IsWorkspaceTrashPath(canonicalRoot, physicalRoot, destDirFull))
        {
            throw new WorkspaceValidationException("invalid_argument", "Use the trash action to send items to workspace trash.");
        }

        if (!TryGetAttributes(sourceFull, out var sourceAttrs))
        {
            throw new WorkspaceNotFoundException("file_not_found", $"Source path '{path}' does not exist.");
        }

        if (!Directory.Exists(destDirFull))
        {
            throw new WorkspaceNotFoundException(
                "directory_not_found",
                $"Destination folder '{targetDirectory}' does not exist.");
        }

        string entryName = Path.GetFileName(sourceFull);
        string destFull = TrimTrailingSeparator(Path.Combine(destDirFull, entryName));
        if (string.Equals(entryName, TrashDirectoryName, StringComparison.OrdinalIgnoreCase) ||
            IsWorkspaceTrashPath(canonicalRoot, physicalRoot, destFull))
        {
            throw new WorkspaceValidationException("invalid_argument", "Use the trash action to send items to workspace trash.");
        }
        _ = ResolveScopedPath(canonicalRoot, destFull, allowRootItself: false, allowLeafReparsePoint: false);

        if (PathsEqual(sourceFull, destFull))
        {
            return new ExplorerActionResult("move", destFull, Trashed: false);
        }

        bool isDir = (sourceAttrs & FileAttributes.Directory) != 0;
        if (isDir && IsSameOrDescendantPath(destFull, sourceFull))
        {
            throw new WorkspaceValidationException(
                "invalid_move_target",
                "Cannot move a folder into itself or one of its own subfolders.");
        }

        if (File.Exists(destFull) || Directory.Exists(destFull))
        {
            throw new WorkspaceValidationException(
                "target_already_exists",
                $"Destination already contains '{entryName}'.");
        }

        if (isDir)
            Directory.Move(sourceFull, destFull);
        else
            File.Move(sourceFull, destFull, overwrite: false);

        WorkspaceStore.NotifyExplorerPathRenamedOrMoved(
            canonicalRoot,
            ToNormalizedRelativePath(canonicalRoot, sourceFull),
            ToNormalizedRelativePath(canonicalRoot, destFull),
            isDir);

        return new ExplorerActionResult("move", destFull, Trashed: false);
    }

    public ExplorerActionResult TrashEntry(string? projectRoot, string path)
    {
        string canonicalRoot = ValidateAndCanonicalizeRoot(projectRoot);
        string physicalRoot = ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        // Intermediate reparse points escaping root are blocked; leaf reparse points are unlinked safely without touching target.
        string sourceFull = ResolveScopedPath(canonicalRoot, path, allowRootItself: false, allowLeafReparsePoint: true);

        if (IsWorkspaceTrashPath(canonicalRoot, physicalRoot, sourceFull, checkPhysical: false))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Path is already inside workspace trash.");
        }

        string? sourceParent = Path.GetDirectoryName(sourceFull);
        if (!string.IsNullOrEmpty(sourceParent) &&
            !PathsEqual(sourceParent, canonicalRoot) &&
            IsWorkspaceTrashPath(canonicalRoot, physicalRoot, sourceParent, checkPhysical: true))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot trash internal workspace trash entries.");
        }

        if (!TryGetAttributes(sourceFull, out var attrs))
        {
            throw new WorkspaceNotFoundException("file_not_found", $"Path '{path}' does not exist.");
        }

        bool isDir = (attrs & FileAttributes.Directory) != 0;
        bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
        if (!isReparse && IsWorkspaceTrashPath(canonicalRoot, physicalRoot, sourceFull, checkPhysical: true))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot trash internal workspace trash entries.");
        }

        string trashRoot = Path.Combine(canonicalRoot, TrashDirectoryName);
        Directory.CreateDirectory(trashRoot);

        string entryName = Path.GetFileName(sourceFull);
        string safeName = SanitizeFileNameSegment(entryName);
        string trashId = $"{Guid.NewGuid():N}_{safeName}";
        string trashedDataPath = Path.Combine(trashRoot, trashId);
        string metadataPath = trashedDataPath + ".meta.json";

        long nowUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var metadata = new TrashMetadata(
            TrashId: trashId,
            OriginalFullPath: sourceFull,
            OriginalRelativePath: ToNormalizedRelativePath(canonicalRoot, sourceFull),
            WasDirectory: isDir,
            WasReparsePoint: isReparse,
            DeletedUtc: nowUtc);

        string metaJson = JsonSerializer.Serialize(metadata, TrashJsonOptions);
        File.WriteAllText(metadataPath, metaJson, Encoding.UTF8);

        if (isReparse)
        {
            // CRITICAL SAFETY: Unlink ONLY the reparse point itself; NEVER recurse into or touch external target files!
            if (isDir)
                Directory.Delete(sourceFull, recursive: false);
            else
                File.Delete(sourceFull);

            WorkspaceStore.NotifyExplorerPathRemoved(
                canonicalRoot,
                metadata.OriginalRelativePath,
                isDir);

            return new ExplorerActionResult("trash", metadataPath, Trashed: true);
        }

        if (isDir)
            Directory.Move(sourceFull, trashedDataPath);
        else
            File.Move(sourceFull, trashedDataPath, overwrite: false);

        WorkspaceStore.NotifyExplorerPathRemoved(
            canonicalRoot,
            metadata.OriginalRelativePath,
            isDir);

        return new ExplorerActionResult("trash", trashedDataPath, Trashed: true);
    }

    public (string Executable, string Arguments) BuildRevealCommand(string? projectRoot, string path)
    {
        string canonicalRoot = ValidateAndCanonicalizeRoot(projectRoot);
        string physicalRoot = ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        string canonicalTarget = ResolveScopedPath(canonicalRoot, path, allowRootItself: true, allowLeafReparsePoint: false);
        if (IsWorkspaceTrashPath(canonicalRoot, physicalRoot, canonicalTarget))
        {
            throw new WorkspaceValidationException("invalid_argument", "Cannot reveal internal workspace trash entries.");
        }

        if (!TryGetAttributes(canonicalTarget, out _))
        {
            throw new WorkspaceNotFoundException("file_not_found", $"Path '{path}' does not exist.");
        }

        return ("explorer.exe", $"/select,\"{canonicalTarget}\"");
    }

    public ExplorerActionResult RevealEntry(string? projectRoot, string path, bool launchProcess = false)
    {
        var (exe, args) = BuildRevealCommand(projectRoot, path);
        string canonicalTarget = ResolveScopedPath(projectRoot, path, allowRootItself: true, allowLeafReparsePoint: false);

        if (launchProcess)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false
            };

            if (_revealLauncher is not null)
                _revealLauncher(psi);
            else
                using (_ = Process.Start(psi)) { }
        }

        return new ExplorerActionResult(
            Action: "reveal",
            ResultPath: canonicalTarget,
            Trashed: false,
            RevealExecutable: exe,
            RevealArguments: args);
    }

    public ExplorerActionResult ExecuteAction(
        string? projectRoot,
        string action,
        string path,
        string? target = null,
        bool launchRevealProcess = false)
    {
        if (string.IsNullOrWhiteSpace(action))
            throw new WorkspaceValidationException("invalid_argument", "Explorer action is required.");

        return WorkspaceFormatters.NormalizeToken(action) switch
        {
            "rename" => RenameEntry(projectRoot, path, target ?? ""),
            "move" => MoveEntry(projectRoot, path, target ?? ""),
            "trash" or "delete" => TrashEntry(projectRoot, path),
            "reveal" => RevealEntry(projectRoot, path, launchProcess: launchRevealProcess),
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported explorer action '{action}'.")
        };
    }

    internal static bool IsReparsePointInScope(
        string reparsePath,
        FileAttributes attrs,
        string canonicalRoot,
        string physicalRoot)
    {
        try
        {
            EnsureReparsePointStaysInScope(reparsePath, attrs, canonicalRoot, physicalRoot);
            if (IsWorkspaceTrashPath(canonicalRoot, physicalRoot, reparsePath, checkPhysical: true))
            {
                return false;
            }

            return true;
        }
        catch (WorkspaceScopeException)
        {
            return false;
        }
    }

    public static bool ContainsTrashDirectorySegment(string? fullPath, bool checkPhysical = true)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return false;

        string normalized;
        try
        {
            normalized = TrimTrailingSeparator(Path.GetFullPath(fullPath.Trim()));
        }
        catch
        {
            return false;
        }

        if (HasTrashSegmentCore(normalized))
            return true;

        if (checkPhysical)
        {
            string physical = ResolvePhysicalPathSegmentWise(normalized);
            if (HasTrashSegmentCore(physical))
                return true;
        }

        return false;
    }

    private static bool HasTrashSegmentCore(string path)
    {
        ReadOnlySpan<char> span = TrimTrailingSeparator(path).AsSpan();
        string? root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && span.Length >= root.Length)
            span = span[root.Length..];

        while (!span.IsEmpty)
        {
            int sepIndex = span.IndexOfAny('\\', '/');
            ReadOnlySpan<char> segment = sepIndex < 0 ? span : span[..sepIndex];
            if (segment.Equals(TrashDirectoryName.AsSpan(), StringComparison.OrdinalIgnoreCase))
                return true;
            if (sepIndex < 0)
                break;
            span = span[(sepIndex + 1)..];
        }

        return false;
    }

    public static bool IsWorkspaceTrashPath(
        string canonicalRoot,
        string physicalRoot,
        string targetFullPath,
        bool checkPhysical = true)
    {
        string trashRoot = Path.Combine(canonicalRoot, TrashDirectoryName);
        if (IsSameOrDescendantPath(targetFullPath, trashRoot) ||
            ContainsTrashDirectorySegment(targetFullPath, checkPhysical: false))
        {
            return true;
        }

        if (checkPhysical)
        {
            string physicalTrashRoot = Path.Combine(physicalRoot, TrashDirectoryName);
            string physicalTarget = ResolvePhysicalPathSegmentWise(targetFullPath);
            if (IsSameOrDescendantPath(physicalTarget, physicalTrashRoot) ||
                HasTrashSegmentCore(physicalTarget))
            {
                return true;
            }
        }

        return false;
    }

    private static void EnsureReparsePointStaysInScope(
        string reparsePath,
        FileAttributes attrs,
        string canonicalRoot,
        string physicalRoot)
    {
        FileSystemInfo? targetInfo;
        try
        {
            targetInfo = (attrs & FileAttributes.Directory) != 0
                ? Directory.ResolveLinkTarget(reparsePath, returnFinalTarget: true)
                : File.ResolveLinkTarget(reparsePath, returnFinalTarget: true);
        }
        catch (Exception ex)
        {
            throw new WorkspaceScopeException(
                $"Reparse point '{reparsePath}' could not be resolved safely inside workspace scope.",
                ex);
        }

        if (targetInfo is null)
        {
            throw new WorkspaceScopeException(
                $"Reparse point '{reparsePath}' does not resolve to a valid local path inside workspace scope.");
        }

        string targetFull = TrimTrailingSeparator(Path.GetFullPath(targetInfo.FullName));
        if (!IsSameOrDescendantPath(targetFull, canonicalRoot) &&
            !IsSameOrDescendantPath(targetFull, physicalRoot))
        {
            throw new WorkspaceScopeException(
                $"Reparse point '{reparsePath}' resolves outside the granted workspace root.");
        }
    }

    public static string ResolvePhysicalPathSegmentWise(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
            return "";

        string normalized;
        try
        {
            normalized = TrimTrailingSeparator(Path.GetFullPath(fullPath.Trim()));
        }
        catch (Exception)
        {
            return fullPath;
        }

        const int maxReparseExpansions = 64;
        var seenNormalized = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normalized };

        for (int expansion = 0; expansion < maxReparseExpansions; expansion++)
        {
            string? root = Path.GetPathRoot(normalized);
            if (string.IsNullOrEmpty(root))
                return normalized;

            string remainder = normalized[root.Length..];
            string[] segments = remainder.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            if (segments.Length == 0)
                return TrimTrailingSeparator(normalized);

            string current = root;
            bool expandedReparse = false;

            for (int i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);

                if (!TryGetAttributes(current, out var attrs))
                    continue;

                if ((attrs & FileAttributes.ReparsePoint) == 0)
                    continue;

                string? targetFull = TryResolveSingleReparseTarget(current, attrs);
                if (string.IsNullOrEmpty(targetFull))
                    continue;

                string rebuilt = targetFull;
                for (int rem = i + 1; rem < segments.Length; rem++)
                {
                    rebuilt = Path.Combine(rebuilt, segments[rem]);
                }

                rebuilt = TrimTrailingSeparator(Path.GetFullPath(rebuilt));
                if (seenNormalized.Add(rebuilt))
                {
                    normalized = rebuilt;
                    expandedReparse = true;
                    break;
                }
            }

            if (!expandedReparse)
                return TrimTrailingSeparator(Path.GetFullPath(current));
        }

        return normalized;
    }

    internal static string ResolvePhysicalPathOrSelf(string fullPath, bool isDirectory = false) =>
        ResolvePhysicalPathSegmentWise(fullPath);

    private static string? TryResolveSingleReparseTarget(string reparsePath, FileAttributes attrs)
    {
        bool isDir = (attrs & FileAttributes.Directory) != 0;
        try
        {
            FileSystemInfo? resolved = isDir
                ? Directory.ResolveLinkTarget(reparsePath, returnFinalTarget: true)
                : File.ResolveLinkTarget(reparsePath, returnFinalTarget: true);
            if (resolved is not null)
                return NormalizeResolvedTarget(reparsePath, resolved.FullName);
        }
        catch (Exception)
        {
        }

        try
        {
            FileSystemInfo? immediate = isDir
                ? Directory.ResolveLinkTarget(reparsePath, returnFinalTarget: false)
                : File.ResolveLinkTarget(reparsePath, returnFinalTarget: false);
            if (immediate is not null)
                return NormalizeResolvedTarget(reparsePath, immediate.FullName);
        }
        catch (Exception)
        {
        }

        return null;
    }

    private static string NormalizeResolvedTarget(string reparsePath, string targetPath)
    {
        if (Path.IsPathRooted(targetPath))
            return TrimTrailingSeparator(Path.GetFullPath(targetPath));

        string parentDir = Path.GetDirectoryName(reparsePath) ?? Path.GetPathRoot(reparsePath) ?? "";
        return TrimTrailingSeparator(Path.GetFullPath(Path.Combine(parentDir, targetPath)));
    }

    public static bool IsSameOrDescendantPath(string candidateFull, string rootFull)
    {
        if (PathsEqual(candidateFull, rootFull))
            return true;

        string prefix = EnsureTrailingSeparator(rootFull);
        return candidateFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool PathsEqual(string left, string right) =>
        string.Equals(TrimTrailingSeparator(left), TrimTrailingSeparator(right), StringComparison.OrdinalIgnoreCase);

    public static string TrimTrailingSeparator(string fullPath) =>
        Path.TrimEndingDirectorySeparator(fullPath);

    private static string EnsureTrailingSeparator(string fullPath) =>
        fullPath.EndsWith(Path.DirectorySeparatorChar) || fullPath.EndsWith(Path.AltDirectorySeparatorChar)
            ? fullPath
            : fullPath + Path.DirectorySeparatorChar;

    internal static bool TryGetAttributes(string fullPath, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(fullPath);
            return attributes != (FileAttributes)(-1);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            attributes = default;
            return false;
        }
    }

    private static long SafeToUnixMilliseconds(FileSystemInfo info)
    {
        try
        {
            return new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static long SafeEntryUnixMs(ref FileSystemEntry entry)
    {
        try
        {
            return entry.LastWriteTimeUtc.ToUnixTimeMilliseconds();
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private sealed class MaxCandidateKeyComparer : IComparer<(bool IsDir, string Name)>
    {
        public static readonly MaxCandidateKeyComparer Instance = new();

        public int Compare((bool IsDir, string Name) x, (bool IsDir, string Name) y)
        {
            // Reverse of CompareExplorerEntries so PriorityQueue.Peek() is the WORST (largest) candidate in the top-K heap.
            if (x.IsDir != y.IsDir)
                return x.IsDir ? 1 : -1;

            int cmp = StringComparer.OrdinalIgnoreCase.Compare(y.Name, x.Name);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(y.Name, x.Name);
        }
    }

    private static int CompareExplorerEntries(ExplorerEntry left, ExplorerEntry right)
    {
        if (left.IsDirectory != right.IsDirectory)
            return left.IsDirectory ? -1 : 1;

        int cmp = StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(left.Name, right.Name);
    }

    internal static string SanitizeFileNameSegment(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return "item";

        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(fileName.Length);
        foreach (char c in fileName)
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        string cleaned = sb.ToString().Trim();
        return cleaned.Length == 0 ? "item" : cleaned;
    }
}
