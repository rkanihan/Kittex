using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Kittex.Core;

public sealed class WorkFileTools
{
    public const int DefaultMaxReadBytes = 256 * 1024;
    public const int MaxRevisionBlobBytes = WorkspaceStore.MaxRevisionBlobBytes;
    public const int MaxEagerBaselineSnapshotFiles = 250;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> SkippedTreeDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ScopedFileExplorer.TrashDirectoryName,
        ".git",
        "bin",
        "obj",
        ".dotnet",
        "node_modules"
    };

    private readonly WorkspaceStore _store;

    public WorkFileTools(WorkspaceStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
    }

    public static (string CanonicalRoot, string ResolvedPath) ResolveWorkScopedPath(
        string? projectRoot,
        string? relativeOrFullPath,
        bool allowRootItself)
    {
        string canonicalRoot = ScopedFileExplorer.ValidateAndCanonicalizeRoot(projectRoot);
        string raw = (relativeOrFullPath ?? "").Trim();

        if (raw.IndexOf('\0') >= 0)
        {
            throw new WorkspaceValidationException("invalid_argument", "Path contains invalid NUL characters.");
        }

        bool hasRootedDrivePrefix = raw.Length >= 2 &&
            char.IsAsciiLetter(raw[0]) &&
            raw[1] == ':' &&
            (raw.Length == 2 || raw[2] == '\\' || raw[2] == '/');
        int colonScanStart = hasRootedDrivePrefix ? 2 : 0;
        if (raw.IndexOf(':', colonScanStart) >= 0)
        {
            throw new WorkspaceScopeException("Alternate data streams or invalid colons are not permitted in workspace paths.");
        }

        string resolved = ScopedFileExplorer.ResolveScopedPath(
            canonicalRoot,
            relativeOrFullPath,
            allowRootItself: allowRootItself,
            allowLeafReparsePoint: false);

        string physicalRoot = ScopedFileExplorer.ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        if (ScopedFileExplorer.IsWorkspaceTrashPath(canonicalRoot, physicalRoot, resolved))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Work operations cannot target internal workspace trash ('.kittex-trash').");
        }

        if (!ScopedFileExplorer.PathsEqual(resolved, canonicalRoot))
        {
            string rel = Path.GetRelativePath(canonicalRoot, resolved);
            string[] segments = rel.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            string current = canonicalRoot;
            for (int i = 0; i < segments.Length - 1; i++)
            {
                current = Path.Combine(current, segments[i]);
                if (ScopedFileExplorer.TryGetAttributes(current, out var attrs) &&
                    (attrs & FileAttributes.Directory) == 0)
                {
                    throw new WorkspaceValidationException(
                        "invalid_argument",
                        $"Intermediate path segment '{segments[i]}' is a file, not a directory.");
                }
            }
        }

        return (canonicalRoot, resolved);
    }

    // ==================== Grants (m5-grants) ====================

    public WorkGrantRecord RecordGrant(
        string projectId,
        string capability,
        string? scopeKind,
        string decision,
        string? scopePath = ".",
        string? operationId = null,
        string? taskId = null,
        string? stepId = null,
        string? reason = null)
    {
        WorkCapability parsedCapability = WorkFormatters.ParseCapability(capability);
        WorkGrantDecision parsedDecision = WorkFormatters.ParseGrantDecision(decision);
        WorkGrantScopeKind parsedScope = !string.IsNullOrWhiteSpace(scopeKind)
            ? WorkFormatters.ParseGrantScopeKind(scopeKind)
            : (WorkFormatters.TryInferScopeKindFromDecision(decision)
               ?? throw new WorkspaceValidationException("invalid_argument", "Grant scope kind is required."));

        return RecordGrant(
            projectId: projectId,
            capability: parsedCapability,
            scopeKind: parsedScope,
            decision: parsedDecision,
            scopePath: scopePath,
            operationId: operationId,
            taskId: taskId,
            stepId: stepId,
            reason: reason);
    }

    public WorkGrantRecord RecordGrant(
        string projectId,
        WorkCapability capability,
        WorkGrantScopeKind scopeKind,
        WorkGrantDecision decision,
        string? scopePath = ".",
        string? operationId = null,
        string? taskId = null,
        string? stepId = null,
        string? reason = null)
    {
        var project = _store.RequireProject(projectId);
        string effectiveScopeInput = string.IsNullOrWhiteSpace(scopePath) ? "." : scopePath;
        var (_, resolvedScopePath) = ResolveWorkScopedPath(project.RootPath, effectiveScopeInput, allowRootItself: true);

        return _store.InsertWorkGrant(
            projectId: project.Id,
            taskId: taskId,
            stepId: stepId,
            operationId: operationId,
            scopeKind: scopeKind,
            capability: capability,
            resolvedScopePath: resolvedScopePath,
            decision: decision,
            reason: reason);
    }

    public IReadOnlyList<WorkGrantRecord> ListGrants(string projectId) =>
        _store.ListWorkGrants(projectId);

    public WorkGrantRecord RevokeGrant(string grantId) =>
        _store.RevokeWorkGrant(grantId);

    public WorkGrantCheckResult CheckGrant(
        string projectId,
        WorkCapability capability,
        string? targetPath = ".",
        string? operationId = null,
        string? explicitGrantId = null,
        bool allowReadForSearch = true,
        string? taskId = null,
        string? stepId = null)
    {
        var project = _store.RequireProject(projectId);
        string effectiveTarget = string.IsNullOrWhiteSpace(targetPath) ? "." : targetPath;
        var (_, resolvedTargetPath) = ResolveWorkScopedPath(project.RootPath, effectiveTarget, allowRootItself: true);

        return CheckGrantForResolvedPath(
            projectId: project.Id,
            capability: capability,
            resolvedTargetPath: resolvedTargetPath,
            operationId: operationId,
            explicitGrantId: explicitGrantId,
            allowReadForSearch: allowReadForSearch,
            taskId: taskId,
            stepId: stepId);
    }

    internal WorkGrantCheckResult CheckGrantForResolvedPath(
        string projectId,
        WorkCapability capability,
        string resolvedTargetPath,
        string? operationId,
        string? explicitGrantId,
        bool allowReadForSearch,
        string? taskId = null,
        string? stepId = null)
    {
        string? trimmedOpId = string.IsNullOrWhiteSpace(operationId) ? null : operationId.Trim();
        string? trimmedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
        string? trimmedStepId = string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim();

        if (trimmedStepId is not null && (trimmedTaskId is null || trimmedOpId is null))
        {
            if (_store.GetWorkStep(trimmedStepId) is { } linkedStep &&
                _store.GetWorkTask(linkedStep.TaskId) is { } linkedTask &&
                string.Equals(linkedTask.ProjectId, projectId, StringComparison.Ordinal))
            {
                trimmedTaskId ??= linkedStep.TaskId;
                trimmedOpId ??= linkedStep.OperationId;
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitGrantId))
        {
            var explicitGrant = _store.RequireWorkGrant(explicitGrantId);
            bool matchesProject = string.Equals(explicitGrant.ProjectId, projectId, StringComparison.Ordinal);
            bool matchesCap = MatchesCapability(explicitGrant.Capability, capability, allowReadForSearch);
            bool activeAllow = !explicitGrant.Revoked && explicitGrant.Decision == WorkGrantDecision.Allow;
            bool inScope = matchesProject && IsTargetCoveredByGrantScope(explicitGrant, resolvedTargetPath);
            bool onceValid = explicitGrant.ScopeKind != WorkGrantScopeKind.Once ||
                (!explicitGrant.Consumed &&
                 trimmedOpId is not null &&
                 string.Equals(explicitGrant.OperationId, trimmedOpId, StringComparison.Ordinal) &&
                 MatchesOnceAllowBinding(explicitGrant, trimmedTaskId, trimmedStepId));
            bool taskValid = explicitGrant.ScopeKind != WorkGrantScopeKind.Task ||
                (!string.IsNullOrWhiteSpace(trimmedTaskId) &&
                 !string.IsNullOrWhiteSpace(explicitGrant.TaskId) &&
                 string.Equals(explicitGrant.TaskId, trimmedTaskId, StringComparison.Ordinal));

            if (!(matchesProject && matchesCap && activeAllow && inScope && onceValid && taskValid))
                return new WorkGrantCheckResult(false, explicitGrant, resolvedTargetPath);

            var explicitCandidates = _store.ListUnrevokedProjectGrantsWithRowId(projectId);

            if (trimmedOpId is not null)
            {
                var explicitOnceMatches = FindApplicableOnceGrants(
                    explicitCandidates,
                    capability,
                    allowReadForSearch,
                    trimmedOpId,
                    resolvedTargetPath,
                    trimmedTaskId,
                    trimmedStepId);

                if (explicitOnceMatches.Count > 0 && explicitOnceMatches[0].Decision == WorkGrantDecision.Deny)
                    return new WorkGrantCheckResult(false, explicitOnceMatches[0], resolvedTargetPath);
            }

            if (!string.IsNullOrWhiteSpace(trimmedTaskId))
            {
                var explicitTaskDeny = FindApplicableTaskGrants(
                        explicitCandidates,
                        capability,
                        allowReadForSearch,
                        trimmedTaskId,
                        resolvedTargetPath)
                    .FirstOrDefault(static g => g.Decision == WorkGrantDecision.Deny);
                if (explicitTaskDeny is not null)
                    return new WorkGrantCheckResult(false, explicitTaskDeny, resolvedTargetPath);
            }

            if (explicitGrant.ScopeKind is WorkGrantScopeKind.ProjectScope or WorkGrantScopeKind.Task)
            {
                var scopeEval = EvaluateProjectScopeGrant(
                    explicitCandidates,
                    capability,
                    resolvedTargetPath,
                    allowReadForSearch);

                if (explicitGrant.ScopeKind == WorkGrantScopeKind.ProjectScope)
                {
                    if (!scopeEval.Allowed)
                        return new WorkGrantCheckResult(false, scopeEval.Grant ?? explicitGrant, resolvedTargetPath);
                }
                else if (scopeEval.Grant is { Decision: WorkGrantDecision.Deny })
                {
                    return new WorkGrantCheckResult(false, scopeEval.Grant, resolvedTargetPath);
                }

                if (allowReadForSearch &&
                    capability == WorkCapability.Search &&
                    explicitGrant.Capability == WorkCapability.Read)
                {
                    var readEval = EvaluateProjectScopeGrant(
                        explicitCandidates,
                        WorkCapability.Read,
                        resolvedTargetPath,
                        allowReadForSearch: false);
                    if (explicitGrant.ScopeKind == WorkGrantScopeKind.ProjectScope
                        ? !readEval.Allowed
                        : readEval.Grant is { Decision: WorkGrantDecision.Deny })
                    {
                        return new WorkGrantCheckResult(false, readEval.Grant ?? explicitGrant, resolvedTargetPath);
                    }
                }
            }

            return new WorkGrantCheckResult(true, explicitGrant, resolvedTargetPath);
        }

        var candidates = _store.ListUnrevokedProjectGrantsWithRowId(projectId);

        List<WorkGrantRecord>? taskMatches = !string.IsNullOrWhiteSpace(trimmedTaskId)
            ? FindApplicableTaskGrants(candidates, capability, allowReadForSearch, trimmedTaskId, resolvedTargetPath)
            : null;
        var taskDenyGrant = taskMatches?.FirstOrDefault(static g => g.Decision == WorkGrantDecision.Deny);

        if (trimmedOpId is not null)
        {
            var onceMatches = FindApplicableOnceGrants(
                candidates,
                capability,
                allowReadForSearch,
                trimmedOpId,
                resolvedTargetPath,
                trimmedTaskId,
                trimmedStepId);

            if (onceMatches.Count > 0)
            {
                var newestOnce = onceMatches[0];
                if (newestOnce.Decision == WorkGrantDecision.Deny)
                    return new WorkGrantCheckResult(false, newestOnce, resolvedTargetPath);

                if (taskDenyGrant is not null)
                    return new WorkGrantCheckResult(false, taskDenyGrant, resolvedTargetPath);

                var unconsumedAllow = onceMatches
                    .FirstOrDefault(g => g.Decision == WorkGrantDecision.Allow && !g.Consumed);
                if (unconsumedAllow is not null)
                    return new WorkGrantCheckResult(true, unconsumedAllow, resolvedTargetPath);
            }
        }

        if (taskDenyGrant is not null)
            return new WorkGrantCheckResult(false, taskDenyGrant, resolvedTargetPath);

        var projectScopeEval = EvaluateProjectScopeGrant(
            candidates,
            capability,
            resolvedTargetPath,
            allowReadForSearch);

        if (projectScopeEval.Grant is { Decision: WorkGrantDecision.Deny })
        {
            return new WorkGrantCheckResult(
                Allowed: false,
                Grant: projectScopeEval.Grant,
                ResolvedTargetPath: resolvedTargetPath);
        }

        var taskAllowGrant = taskMatches?.FirstOrDefault(static g => g.Decision == WorkGrantDecision.Allow);
        if (taskAllowGrant is not null)
        {
            if (allowReadForSearch &&
                capability == WorkCapability.Search &&
                taskAllowGrant.Capability == WorkCapability.Read)
            {
                var readDenyEval = EvaluateProjectScopeGrant(candidates, WorkCapability.Read, resolvedTargetPath, allowReadForSearch: false);
                if (readDenyEval.Grant is { Decision: WorkGrantDecision.Deny })
                    return new WorkGrantCheckResult(false, readDenyEval.Grant, resolvedTargetPath);
            }

            return new WorkGrantCheckResult(true, taskAllowGrant, resolvedTargetPath);
        }

        if (projectScopeEval.Grant is not null)
        {
            return new WorkGrantCheckResult(
                Allowed: projectScopeEval.Allowed,
                Grant: projectScopeEval.Grant,
                ResolvedTargetPath: resolvedTargetPath);
        }

        return new WorkGrantCheckResult(false, null, resolvedTargetPath);
    }

    private static List<WorkGrantRecord> FindApplicableTaskGrants(
        List<(long RowId, WorkGrantRecord Grant)> candidates,
        WorkCapability capability,
        bool allowReadForSearch,
        string trimmedTaskId,
        string resolvedTargetPath) =>
        candidates
            .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.Task &&
                        !string.IsNullOrWhiteSpace(c.Grant.TaskId) &&
                        string.Equals(c.Grant.TaskId, trimmedTaskId, StringComparison.Ordinal) &&
                        MatchesCapability(c.Grant.Capability, capability, allowReadForSearch) &&
                        IsTargetCoveredByGrantScope(c.Grant, resolvedTargetPath))
            .OrderByDescending(c => c.Grant.Decision == WorkGrantDecision.Deny ? 1 : 0)
            .ThenByDescending(c => GetGrantPhysicalScopeLength(c.Grant))
            .ThenByDescending(c => c.Grant.CreatedUtc)
            .ThenByDescending(c => c.RowId)
            .Select(c => c.Grant)
            .ToList();

    private static List<WorkGrantRecord> FindApplicableOnceGrants(
        List<(long RowId, WorkGrantRecord Grant)> candidates,
        WorkCapability capability,
        bool allowReadForSearch,
        string trimmedOpId,
        string resolvedTargetPath,
        string? trimmedTaskId,
        string? trimmedStepId) =>
        candidates
            .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.Once &&
                        MatchesCapability(c.Grant.Capability, capability, allowReadForSearch) &&
                        string.Equals(c.Grant.OperationId, trimmedOpId, StringComparison.Ordinal) &&
                        IsTargetCoveredByGrantScope(c.Grant, resolvedTargetPath) &&
                        (c.Grant.Decision == WorkGrantDecision.Deny ||
                         MatchesOnceAllowBinding(c.Grant, trimmedTaskId, trimmedStepId)))
            .OrderByDescending(c => c.Grant.CreatedUtc)
            .ThenByDescending(c => c.RowId)
            .Select(c => c.Grant)
            .ToList();

    private static bool MatchesOnceAllowBinding(
        WorkGrantRecord grant,
        string? trimmedTaskId,
        string? trimmedStepId)
    {
        if (grant.TaskId is not null && !string.Equals(grant.TaskId, trimmedTaskId, StringComparison.Ordinal))
            return false;
        if (grant.StepId is not null && !string.Equals(grant.StepId, trimmedStepId, StringComparison.Ordinal))
            return false;
        return true;
    }

    private static (bool Allowed, WorkGrantRecord? Grant) EvaluateProjectScopeGrant(
        List<(long RowId, WorkGrantRecord Grant)> candidates,
        WorkCapability capability,
        string resolvedTargetPath,
        bool allowReadForSearch)
    {
        if (!allowReadForSearch || capability != WorkCapability.Search)
        {
            var best = FindBestProjectScopeGrantForCapability(candidates, capability, resolvedTargetPath);
            if (best is null)
                return (false, null);

            return (best.Decision == WorkGrantDecision.Allow, best);
        }

        var bestSearch = FindBestProjectScopeGrantForCapability(candidates, WorkCapability.Search, resolvedTargetPath);
        var bestRead = FindBestProjectScopeGrantForCapability(candidates, WorkCapability.Read, resolvedTargetPath);

        if (bestSearch is not null)
        {
            if (bestSearch.Decision == WorkGrantDecision.Deny)
                return (false, bestSearch);

            // Reject if a narrower Read project_scope Deny blocks this subpath with no narrower Search Allow
            if (bestRead is { Decision: WorkGrantDecision.Deny } &&
                GetGrantPhysicalScopeLength(bestRead) > GetGrantPhysicalScopeLength(bestSearch))
            {
                return (false, bestRead);
            }

            return (true, bestSearch);
        }

        if (bestRead is not null)
            return (bestRead.Decision == WorkGrantDecision.Allow, bestRead);

        return (false, null);
    }

    private static WorkGrantRecord? FindBestProjectScopeGrantForCapability(
        List<(long RowId, WorkGrantRecord Grant)> candidates,
        WorkCapability capability,
        string resolvedTargetPath) =>
        candidates
            .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.ProjectScope &&
                        c.Grant.Capability == capability &&
                        IsTargetCoveredByGrantScope(c.Grant, resolvedTargetPath))
            .OrderByDescending(c => GetGrantPhysicalScopeLength(c.Grant))
            .ThenByDescending(c => c.Grant.Decision == WorkGrantDecision.Deny ? 1 : 0)
            .ThenByDescending(c => c.Grant.CreatedUtc)
            .ThenByDescending(c => c.RowId)
            .Select(c => c.Grant)
            .FirstOrDefault();

    private static bool IsReadListChildAllowed(
        WorkGrantRecord authorizingGrant,
        List<(long RowId, WorkGrantRecord Grant)> candidates,
        string childFullPath)
    {
        if (!IsTargetCoveredByGrantScope(authorizingGrant, childFullPath))
            return false;

        if (!string.IsNullOrWhiteSpace(authorizingGrant.TaskId))
        {
            var childTaskDeny = FindApplicableTaskGrants(
                    candidates,
                    WorkCapability.Read,
                    allowReadForSearch: false,
                    authorizingGrant.TaskId,
                    childFullPath)
                .FirstOrDefault(static g => g.Decision == WorkGrantDecision.Deny);
            if (childTaskDeny is not null)
                return false;
        }

        var eval = EvaluateProjectScopeGrant(candidates, WorkCapability.Read, childFullPath, allowReadForSearch: false);
        if (authorizingGrant.ScopeKind == WorkGrantScopeKind.ProjectScope)
            return eval.Allowed;

        if (eval.Grant is { Decision: WorkGrantDecision.Deny } denyGrant &&
            (authorizingGrant.ScopeKind == WorkGrantScopeKind.Task ||
             GetGrantPhysicalScopeLength(denyGrant) > GetGrantPhysicalScopeLength(authorizingGrant)))
        {
            return false;
        }

        return true;
    }

    private static bool IsSearchChildAllowed(
        WorkGrantRecord authorizingGrant,
        List<(long RowId, WorkGrantRecord Grant)> candidates,
        string childFullPath)
    {
        if (!IsTargetCoveredByGrantScope(authorizingGrant, childFullPath))
            return false;

        if (!string.IsNullOrWhiteSpace(authorizingGrant.TaskId))
        {
            var childTaskDeny = FindApplicableTaskGrants(
                    candidates,
                    WorkCapability.Search,
                    allowReadForSearch: true,
                    authorizingGrant.TaskId,
                    childFullPath)
                .FirstOrDefault(static g => g.Decision == WorkGrantDecision.Deny);
            if (childTaskDeny is not null)
                return false;
        }

        var searchEval = EvaluateProjectScopeGrant(candidates, WorkCapability.Search, childFullPath, allowReadForSearch: true);
        if (authorizingGrant.ScopeKind == WorkGrantScopeKind.ProjectScope)
        {
            if (!searchEval.Allowed)
                return false;

            if (authorizingGrant.Capability == WorkCapability.Read)
            {
                var readEval = EvaluateProjectScopeGrant(candidates, WorkCapability.Read, childFullPath, allowReadForSearch: false);
                if (!readEval.Allowed)
                    return false;
            }

            return true;
        }

        if (searchEval.Grant is { Decision: WorkGrantDecision.Deny } searchDeny &&
            (authorizingGrant.ScopeKind == WorkGrantScopeKind.Task ||
             GetGrantPhysicalScopeLength(searchDeny) > GetGrantPhysicalScopeLength(authorizingGrant)))
        {
            return false;
        }

        if (authorizingGrant.Capability == WorkCapability.Read)
        {
            var readEval = EvaluateProjectScopeGrant(candidates, WorkCapability.Read, childFullPath, allowReadForSearch: false);
            if (readEval.Grant is { Decision: WorkGrantDecision.Deny } readDeny &&
                (authorizingGrant.ScopeKind == WorkGrantScopeKind.Task ||
                 GetGrantPhysicalScopeLength(readDeny) > GetGrantPhysicalScopeLength(authorizingGrant)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasDescendantSearchOrReadAllowGrant(
        List<(long RowId, WorkGrantRecord Grant)> candidates,
        string directoryFullPath)
    {
        string dirPhysical = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(directoryFullPath);
        return candidates.Any(c =>
        {
            if (c.Grant.ScopeKind != WorkGrantScopeKind.ProjectScope ||
                c.Grant.Decision != WorkGrantDecision.Allow ||
                !MatchesCapability(c.Grant.Capability, WorkCapability.Search, allowReadForSearch: true))
            {
                return false;
            }

            string grantPhysical = GetGrantPhysicalScopePath(c.Grant);
            if (ScopedFileExplorer.IsSameOrDescendantPath(grantPhysical, dirPhysical) &&
                !ScopedFileExplorer.PathsEqual(grantPhysical, dirPhysical))
            {
                return true;
            }

            return ScopedFileExplorer.IsSameOrDescendantPath(c.Grant.ResolvedScopePath, directoryFullPath) &&
                   !ScopedFileExplorer.PathsEqual(c.Grant.ResolvedScopePath, directoryFullPath);
        });
    }

    public static bool IsTargetCoveredByGrantScope(WorkGrantRecord grant, string resolvedTargetPath)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (string.IsNullOrWhiteSpace(resolvedTargetPath))
            return false;

        string targetPhysical = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(resolvedTargetPath);
        string grantPhysical = GetGrantPhysicalScopePath(grant);
        bool grantPhysIsFile = File.Exists(grantPhysical) && !Directory.Exists(grantPhysical);
        bool physicalCovered = grantPhysIsFile
            ? ScopedFileExplorer.PathsEqual(targetPhysical, grantPhysical)
            : ScopedFileExplorer.IsSameOrDescendantPath(targetPhysical, grantPhysical);

        if (grant.Decision == WorkGrantDecision.Allow)
            return physicalCovered;

        if (physicalCovered)
            return true;

        bool grantLexIsFile = File.Exists(grant.ResolvedScopePath) && !Directory.Exists(grant.ResolvedScopePath);
        return grantLexIsFile
            ? ScopedFileExplorer.PathsEqual(resolvedTargetPath, grant.ResolvedScopePath)
            : ScopedFileExplorer.IsSameOrDescendantPath(resolvedTargetPath, grant.ResolvedScopePath);
    }

    private static string GetGrantPhysicalScopePath(WorkGrantRecord grant) =>
        ScopedFileExplorer.ResolvePhysicalPathSegmentWise(grant.ResolvedScopePath);

    private static int GetGrantPhysicalScopeLength(WorkGrantRecord grant) =>
        GetGrantPhysicalScopePath(grant).Length;

    private static bool MatchesCapability(
        WorkCapability grantCapability,
        WorkCapability requestedCapability,
        bool allowReadForSearch) =>
        grantCapability == requestedCapability ||
        (allowReadForSearch && requestedCapability == WorkCapability.Search && grantCapability == WorkCapability.Read);

    // ==================== Scoped Reads & Search (m5-reads) ====================

    public WorkReadResult ReadProjectPath(
        string projectId,
        string path,
        string mode = "file",
        string? taskId = null,
        string? stepId = null,
        string? operationId = null,
        string? explicitGrantId = null,
        int maxBytes = DefaultMaxReadBytes)
    {
        var project = _store.RequireProject(projectId);
        if (maxBytes <= 0)
            throw new WorkspaceValidationException("invalid_argument", "maxBytes must be positive.");

        string normalizedMode = WorkspaceFormatters.NormalizeToken(mode ?? "file") switch
        {
            "file" or "read" or "" => "file",
            "list" or "dir" or "directory" => "list",
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported read mode '{mode}'.")
        };

        var (effectiveTaskId, effectiveStepId, resolvedOpId) = ValidateTaskAndStepContext(
            project.Id, taskId, stepId, operationId, explicitGrantId);

        var (canonicalRoot, resolvedPath) = ResolveWorkScopedPath(
            project.RootPath,
            path,
            allowRootItself: normalizedMode == "list");

        var grantCheck = CheckGrantForResolvedPath(
            projectId: project.Id,
            capability: WorkCapability.Read,
            resolvedTargetPath: resolvedPath,
            operationId: resolvedOpId,
            explicitGrantId: explicitGrantId,
            allowReadForSearch: false,
            taskId: effectiveTaskId,
            stepId: effectiveStepId);

        if (!grantCheck.Allowed || grantCheck.Grant is null)
        {
            if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                _store.RecordStepPermissionDenied(effectiveStepId, resolvedOpId, "read");

            throw new WorkspaceValidationException(
                "permission_denied",
                $"Read permission is not granted for '{path}'.");
        }

        var grant = grantCheck.Grant;
        string relativePath = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, resolvedPath);

        if (normalizedMode == "list")
        {
            if (File.Exists(resolvedPath) && !Directory.Exists(resolvedPath))
                throw new WorkspaceValidationException("not_a_directory", $"Path '{path}' is a file, not a directory.");
            if (!Directory.Exists(resolvedPath))
                throw new WorkspaceNotFoundException("directory_not_found", $"Directory '{path}' was not found.");

            var listGrantCandidates = _store.ListUnrevokedProjectGrantsWithRowId(project.Id);
            string physicalRoot = ScopedFileExplorer.ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
            var entries = new List<ExplorerEntry>();
            var dirInfo = new DirectoryInfo(resolvedPath);

            foreach (var item in dirInfo.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
            {
                if (string.Equals(item.Name, ScopedFileExplorer.TrashDirectoryName, StringComparison.OrdinalIgnoreCase))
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
                    !ScopedFileExplorer.IsReparsePointInScope(item.FullName, attrs, canonicalRoot, physicalRoot))
                {
                    continue;
                }

                string itemFull = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(item.FullName));
                if (!IsReadListChildAllowed(grant, listGrantCandidates, itemFull))
                    continue;

                bool isDir = (attrs & FileAttributes.Directory) != 0;
                long byteLen = !isDir && item is FileInfo fi ? SafeLength(fi) : 0L;
                long lastWrite = SafeLastWriteUtcMs(item);
                string entryRel = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, itemFull);

                entries.Add(new ExplorerEntry(
                    Name: item.Name,
                    RelativePath: entryRel,
                    FullPath: itemFull,
                    IsDirectory: isDir,
                    ByteLength: byteLen,
                    LastWriteUtc: lastWrite));
            }

            entries.Sort(static (a, b) =>
            {
                if (a.IsDirectory != b.IsDirectory)
                    return a.IsDirectory ? -1 : 1;
                return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            });

            _store.CompleteReadOperation(
                projectId: project.Id,
                taskId: effectiveTaskId,
                stepId: effectiveStepId,
                operationId: resolvedOpId,
                grantId: grant.Id,
                consumeOnceGrant: grant.ScopeKind == WorkGrantScopeKind.Once,
                resolvedPath: resolvedPath,
                relativePath: relativePath,
                mode: "list",
                sha256: null);

            return new WorkReadResult(
                Path: resolvedPath,
                RelativePath: relativePath,
                Mode: "list",
                Content: null,
                Entries: entries,
                ByteLength: 0,
                Sha256: null,
                Truncated: false,
                SourceRevisionId: null,
                OperationId: resolvedOpId,
                StepId: effectiveStepId,
                GrantId: grant.Id);
        }

        if (Directory.Exists(resolvedPath))
            throw new WorkspaceValidationException("invalid_argument", $"Target path '{path}' is a directory; use list mode.");
        if (!File.Exists(resolvedPath))
            throw new WorkspaceNotFoundException("file_not_found", $"File '{path}' was not found.");

        var (sha256, byteLength, _) = WorkspaceStore.ComputeFileSha256AndHeader(resolvedPath);
        if (byteLength <= MaxRevisionBlobBytes)
        {
            byte[] snapshotBytes = ReadAllBytesShared(resolvedPath);
            _store.SaveRevisionBlob(sha256, snapshotBytes, WorkDiffEngine.IsUtf8Text(snapshotBytes));
            _store.RecordBaselineFileSnapshotIfMissing(project.Id, relativePath, sha256, byteLength);
        }

        string? content = null;
        bool truncated;
        if (WorkspacePreviewLoader.TryReadFileText(resolvedPath, maxBytes, out string decodedText, out bool textTruncated))
        {
            content = decodedText;
            truncated = textTruncated;
        }
        else
        {
            truncated = byteLength > maxBytes;
        }

        string? sourceRevisionId = _store.CompleteReadOperation(
            projectId: project.Id,
            taskId: effectiveTaskId,
            stepId: effectiveStepId,
            operationId: resolvedOpId,
            grantId: grant.Id,
            consumeOnceGrant: grant.ScopeKind == WorkGrantScopeKind.Once,
            resolvedPath: resolvedPath,
            relativePath: relativePath,
            mode: "file",
            sha256: sha256);

        return new WorkReadResult(
            Path: resolvedPath,
            RelativePath: relativePath,
            Mode: "file",
            Content: content,
            Entries: [],
            ByteLength: byteLength,
            Sha256: sha256,
            Truncated: truncated,
            SourceRevisionId: sourceRevisionId,
            OperationId: resolvedOpId,
            StepId: effectiveStepId,
            GrantId: grant.Id);
    }

    public async Task<WorkSearchResult> SearchProjectAsync(
        string projectId,
        string query,
        string? pathPrefix = ".",
        string? taskId = null,
        string? stepId = null,
        string? operationId = null,
        string? explicitGrantId = null,
        int limit = 50,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var project = _store.RequireProject(projectId);
        if (string.IsNullOrWhiteSpace(query))
            throw new WorkspaceValidationException("invalid_argument", "Search query is required.");
        if (limit <= 0)
            throw new WorkspaceValidationException("invalid_argument", "Search limit must be positive.");

        var (effectiveTaskId, effectiveStepId, resolvedOpId) = ValidateTaskAndStepContext(
            project.Id, taskId, stepId, operationId, explicitGrantId);

        string effectivePrefix = string.IsNullOrWhiteSpace(pathPrefix) ? "." : pathPrefix;
        var (canonicalRoot, resolvedPrefix) = ResolveWorkScopedPath(project.RootPath, effectivePrefix, allowRootItself: true);

        var grantCheck = CheckGrantForResolvedPath(
            projectId: project.Id,
            capability: WorkCapability.Search,
            resolvedTargetPath: resolvedPrefix,
            operationId: resolvedOpId,
            explicitGrantId: explicitGrantId,
            allowReadForSearch: true,
            taskId: effectiveTaskId,
            stepId: effectiveStepId);

        if (!grantCheck.Allowed || grantCheck.Grant is null)
        {
            if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                _store.RecordStepPermissionDenied(effectiveStepId, resolvedOpId, "search");

            throw new WorkspaceValidationException(
                "permission_denied",
                $"Search permission is not granted for '{effectivePrefix}'.");
        }

        var grant = grantCheck.Grant;
        string trimmedQuery = query.Trim();
        var searchGrantCandidates = _store.ListUnrevokedProjectGrantsWithRowId(project.Id);

        await _store.IndexProjectAsync(project.Id, cancellationToken).ConfigureAwait(false);
        var ftsHits = await _store.SearchWorkspaceAsync(
            project.Id,
            trimmedQuery,
            limit: Math.Max(limit * 4, 100),
            reindex: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var projectAssets = _store.ListAssets(project.Id);
        var assetById = projectAssets.ToDictionary(a => a.Id, StringComparer.Ordinal);
        var assetByPath = new Dictionary<string, WorkspaceAsset>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in projectAssets)
        {
            string normAssetPath = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(asset.ResolvedPath));
            assetByPath.TryAdd(normAssetPath, asset);
            assetByPath.TryAdd(ScopedFileExplorer.ResolvePhysicalPathSegmentWise(normAssetPath), asset);
        }

        var results = new List<WorkSearchHit>();
        var seenPhysicalFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool prefixIsFile = File.Exists(resolvedPrefix) && !Directory.Exists(resolvedPrefix);

        foreach (var ftsHit in ftsHits)
        {
            if (results.Count >= limit)
                break;

            string? candidateInput = assetById.TryGetValue(ftsHit.AssetId, out var matchedAsset)
                ? matchedAsset.ResolvedPath
                : ftsHit.AssetId;

            if (ScopedFileExplorer.ContainsTrashDirectorySegment(candidateInput))
                continue;

            if (!TryValidateSearchHitFile(
                    canonicalRoot,
                    resolvedPrefix,
                    prefixIsFile,
                    grant,
                    searchGrantCandidates,
                    candidateInput,
                    out string hitFull,
                    out string physicalFile))
            {
                continue;
            }

            if (!seenPhysicalFiles.Add(physicalFile))
                continue;

            string relPath = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, hitFull);
            var (sha256, _, _) = WorkspaceStore.ComputeFileSha256AndHeader(hitFull);
            string? resolvedAssetId = matchedAsset?.Id
                ?? (assetByPath.TryGetValue(hitFull, out var byPath) ? byPath.Id : null)
                ?? (assetByPath.TryGetValue(physicalFile, out var byPhys) ? byPhys.Id : null);

            results.Add(new WorkSearchHit(
                ProjectId: project.Id,
                RelativePath: relPath,
                FullPath: hitFull,
                AssetId: resolvedAssetId,
                Title: ftsHit.Title,
                Snippet: ftsHit.Snippet,
                Rank: ftsHit.Rank,
                Sha256: sha256));
        }

        // Supplementary cycle-safe walk for substring/filename/symbol queries not tokenized by FTS5
        if (results.Count < limit)
        {
            string physicalRoot = ScopedFileExplorer.ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
            if (prefixIsFile)
            {
                if (IsSearchChildAllowed(grant, searchGrantCandidates, resolvedPrefix))
                {
                    TryMatchWalkedFile(
                        project.Id,
                        canonicalRoot,
                        resolvedPrefix,
                        trimmedQuery,
                        assetByPath,
                        seenPhysicalFiles,
                        results);
                }
            }
            else if (Directory.Exists(resolvedPrefix))
            {
                var visitedPhysicalDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    ScopedFileExplorer.ResolvePhysicalPathOrSelf(resolvedPrefix, isDirectory: true),
                    Path.Combine(physicalRoot, ScopedFileExplorer.TrashDirectoryName)
                };
                var stack = new Stack<DirectoryInfo>();
                stack.Push(new DirectoryInfo(resolvedPrefix));

                while (stack.Count > 0 && results.Count < limit)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var currentDir = stack.Pop();

                    IEnumerable<FileSystemInfo> children;
                    try
                    {
                        children = currentDir.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly);
                    }
                    catch (Exception)
                    {
                        continue;
                    }

                    foreach (var child in children)
                    {
                        if (results.Count >= limit)
                            break;

                        cancellationToken.ThrowIfCancellationRequested();
                        if (string.Equals(child.Name, ScopedFileExplorer.TrashDirectoryName, StringComparison.OrdinalIgnoreCase))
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

                        if ((attrs & FileAttributes.ReparsePoint) != 0 &&
                            !ScopedFileExplorer.IsReparsePointInScope(child.FullName, attrs, canonicalRoot, physicalRoot))
                        {
                            continue;
                        }

                        string childFull = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(child.FullName));
                        if (!IsTargetCoveredByGrantScope(grant, childFull))
                            continue;

                        if ((attrs & FileAttributes.Directory) != 0 && child is DirectoryInfo subDir)
                        {
                            if (!IsSearchChildAllowed(grant, searchGrantCandidates, childFull) &&
                                !HasDescendantSearchOrReadAllowGrant(searchGrantCandidates, childFull))
                            {
                                continue;
                            }

                            string physDir = ScopedFileExplorer.ResolvePhysicalPathOrSelf(childFull, isDirectory: true);
                            if (visitedPhysicalDirs.Add(physDir))
                                stack.Push(subDir);
                            continue;
                        }

                        if (child is FileInfo)
                        {
                            if (!IsSearchChildAllowed(grant, searchGrantCandidates, childFull))
                                continue;

                            TryMatchWalkedFile(
                                project.Id,
                                canonicalRoot,
                                childFull,
                                trimmedQuery,
                                assetByPath,
                                seenPhysicalFiles,
                                results);
                        }
                    }
                }
            }
        }

        _store.CompleteSearchOperation(
            taskId: effectiveTaskId,
            stepId: effectiveStepId,
            operationId: resolvedOpId,
            grantId: grant.Id,
            consumeOnceGrant: grant.ScopeKind == WorkGrantScopeKind.Once,
            query: trimmedQuery,
            hitCount: results.Count);

        return new WorkSearchResult(
            Query: trimmedQuery,
            ResolvedPathPrefix: resolvedPrefix,
            Hits: results,
            OperationId: resolvedOpId,
            StepId: effectiveStepId,
            GrantId: grant.Id);
    }

    // ==================== Stage, Diff, Commit, Deny & Undo (m5-diff, m5-commit) ====================

    public WorkStagedChange StageFileChange(
        string projectId,
        string path,
        string content,
        string? taskId = null,
        string? stepId = null,
        string? operationId = null) =>
        StageFileChangeBytes(
            projectId: projectId,
            path: path,
            proposedBytes: Utf8NoBom.GetBytes(content ?? ""),
            taskId: taskId,
            stepId: stepId,
            operationId: operationId);

    public WorkStagedChange StageFileChangeBytes(
        string projectId,
        string path,
        byte[] proposedBytes,
        string? taskId = null,
        string? stepId = null,
        string? operationId = null)
    {
        ArgumentNullException.ThrowIfNull(proposedBytes);
        var project = _store.RequireProject(projectId);

        lock (_store.WorkMutationGate)
        {
            var (effectiveTaskId, effectiveStepId, resolvedOpId) = ValidateTaskAndStepContext(
                project.Id, taskId, stepId, operationId, explicitGrantId: null);
            if (effectiveTaskId is not null &&
                _store.GetWorkTask(effectiveTaskId) is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot stage changes in task '{effectiveTaskId}' while its status is 'cancelled'.");
            }

            var (canonicalRoot, targetFull) = ResolveWorkScopedPath(
                project.RootPath,
                path,
                allowRootItself: false);

            if (Directory.Exists(targetFull))
            {
                throw new WorkspaceValidationException(
                    "invalid_argument",
                    $"Target path '{path}' is an existing directory.");
            }

            string relativePath = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, targetFull);
            bool sourceExists = File.Exists(targetFull);
            byte[] sourceBytes = [];
            string? sourceSha256 = null;
            long sourceByteLength = 0;
            string? sourceRevisionId = null;
            int? sourceRevisionNumber = null;

            if (sourceExists)
            {
                sourceBytes = ReadAllBytesShared(targetFull);
                sourceByteLength = sourceBytes.LongLength;
                sourceSha256 = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));
                (sourceRevisionId, sourceRevisionNumber) = _store.TryGetExistingAssetRevisionForPath(project.Id, targetFull);
                if (sourceBytes.Length <= MaxRevisionBlobBytes)
                {
                    _store.SaveRevisionBlob(sourceSha256, sourceBytes, WorkDiffEngine.IsUtf8Text(sourceBytes));
                }
            }

            string proposedSha256 = Convert.ToHexStringLower(SHA256.HashData(proposedBytes));
            if (proposedBytes.Length <= MaxRevisionBlobBytes)
            {
                _store.SaveRevisionBlob(proposedSha256, proposedBytes, WorkDiffEngine.IsUtf8Text(proposedBytes));
            }

            string diffText = BuildUnifiedDiff(relativePath, sourceExists, sourceBytes, proposedBytes);

            string stagedId = Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(_store.WorkStagingDirectory);
            string stagingFilePath = Path.Combine(_store.WorkStagingDirectory, $"{stagedId}.tmp");

            try
            {
                WriteBytesAtomicallyWithFlush(stagingFilePath, proposedBytes);

                return _store.InsertWorkStagedChange(
                    id: stagedId,
                    projectId: project.Id,
                    taskId: effectiveTaskId,
                    stepId: effectiveStepId,
                    operationId: resolvedOpId,
                    targetPath: targetFull,
                    relativePath: relativePath,
                    stagingFilePath: stagingFilePath,
                    sourceExists: sourceExists,
                    sourceSha256: sourceSha256,
                    sourceByteLength: sourceByteLength,
                    sourceRevisionId: sourceRevisionId,
                    sourceRevisionNumber: sourceRevisionNumber,
                    proposedSha256: proposedSha256,
                    proposedByteLength: proposedBytes.LongLength,
                    diffText: diffText);
            }
            catch
            {
                TryDeleteFileBestEffort(stagingFilePath);
                throw;
            }
        }
    }

    public WorkDiffInspection InspectStagedDiff(string stagedChangeId)
    {
        var staged = _store.RequireWorkStagedChange(stagedChangeId);
        var project = _store.RequireProject(staged.ProjectId);
        var (_, resolvedTarget) = ResolveWorkScopedPath(project.RootPath, staged.RelativePath, allowRootItself: false);

        bool liveExists = File.Exists(resolvedTarget);
        string? liveSha256 = liveExists
            ? WorkspaceStore.ComputeFileSha256AndHeader(resolvedTarget).Sha256
            : null;
        bool liveMatchesSource = liveExists == staged.SourceExists &&
            (!liveExists || string.Equals(liveSha256, staged.SourceSha256, StringComparison.OrdinalIgnoreCase));

        return new WorkDiffInspection(staged, liveMatchesSource, liveExists, liveSha256);
    }

    public WorkCommitResult CommitStagedChange(string stagedChangeId, string? explicitGrantId = null)
    {
        lock (_store.WorkMutationGate)
        {
            var staged = _store.RequireWorkStagedChange(stagedChangeId);
            if (staged.Status == WorkStagedChangeStatus.Committed)
                throw new WorkspaceValidationException("already_committed", $"Staged change '{staged.Id}' was already committed.");
            if (staged.Status != WorkStagedChangeStatus.Staged)
                throw new WorkspaceValidationException("invalid_step_state", $"Staged change '{staged.Id}' cannot be committed from status '{WorkFormatters.FormatStagedChangeStatus(staged.Status)}'.");

            string? linkedTaskId = staged.TaskId;
            if (staged.StepId is not null)
            {
                var linkedStep = _store.RequireWorkStep(staged.StepId);
                if (linkedStep.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Work step '{linkedStep.Id}' is already '{WorkFormatters.FormatStepStatus(linkedStep.Status)}' and cannot be re-executed.");
                }

                linkedTaskId ??= linkedStep.TaskId;
            }

            if (linkedTaskId is not null &&
                _store.GetWorkTask(linkedTaskId) is { Status: WorkTaskStatus.Cancelled })
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot commit staged change '{staged.Id}' while task '{linkedTaskId}' is cancelled.");
            }

            var project = _store.RequireProject(staged.ProjectId);

            // TOCTOU scope & reparse point re-validation right before commit
            var (canonicalRoot, resolvedTarget) = ResolveWorkScopedPath(
                project.RootPath,
                staged.RelativePath,
                allowRootItself: false);

            var grantCheck = CheckGrantForResolvedPath(
                projectId: project.Id,
                capability: WorkCapability.Write,
                resolvedTargetPath: resolvedTarget,
                operationId: staged.OperationId,
                explicitGrantId: explicitGrantId,
                allowReadForSearch: false,
                taskId: staged.TaskId,
                stepId: staged.StepId);

            if (!grantCheck.Allowed || grantCheck.Grant is null)
            {
                if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                    _store.RecordStepPermissionDenied(staged.StepId, staged.OperationId, "write");

                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Write permission is not granted for '{staged.RelativePath}'.");
            }

            var grant = grantCheck.Grant;

            // Live concurrent-modification check before touching target file
            if (Directory.Exists(resolvedTarget))
            {
                throw new WorkspaceValidationException(
                    "concurrent_modification",
                    $"Target path '{staged.RelativePath}' was replaced by a directory on disk.");
            }

            bool liveExists = File.Exists(resolvedTarget);
            if (liveExists != staged.SourceExists)
            {
                throw new WorkspaceValidationException(
                    "concurrent_modification",
                    $"Target file '{staged.RelativePath}' existence changed externally after staging.");
            }

            if (liveExists)
            {
                var (liveSha256, _, _) = WorkspaceStore.ComputeFileSha256AndHeader(resolvedTarget);
                if (!string.Equals(liveSha256, staged.SourceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new WorkspaceValidationException(
                        "concurrent_modification",
                        $"Target file '{staged.RelativePath}' was modified externally after staging.");
                }
            }

            if (!File.Exists(staged.StagingFilePath))
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Staging artifact for '{staged.Id}' is missing.");
            }

            byte[] proposedBytes = ReadAllBytesShared(staged.StagingFilePath);
            string verifiedProposedSha = Convert.ToHexStringLower(SHA256.HashData(proposedBytes));
            if (!string.Equals(verifiedProposedSha, staged.ProposedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Staging artifact hash mismatch for '{staged.Id}'.");
            }

            string? undoBackupPath = null;
            if (staged.SourceExists)
            {
                Directory.CreateDirectory(_store.WorkUndoDirectory);
                undoBackupPath = Path.Combine(_store.WorkUndoDirectory, $"{staged.Id}.bak");
                byte[] currentSourceBytes = ReadAllBytesShared(resolvedTarget);
                string recheckedSourceSha = Convert.ToHexStringLower(SHA256.HashData(currentSourceBytes));
                if (!string.Equals(recheckedSourceSha, staged.SourceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new WorkspaceValidationException(
                        "concurrent_modification",
                        $"Target file '{staged.RelativePath}' changed concurrently before backup.");
                }

                WriteBytesAtomicallyWithFlush(undoBackupPath, currentSourceBytes);
            }

            try
            {
                _store.BeginStagedChangeCommit(
                    stagedChangeId: staged.Id,
                    grantId: grant.Id,
                    consumeOnceGrant: grant.ScopeKind == WorkGrantScopeKind.Once,
                    undoBackupPath: undoBackupPath);
            }
            catch
            {
                if (undoBackupPath is not null)
                    TryDeleteFileBestEffort(undoBackupPath);
                throw;
            }

            try
            {
                string parentDir = Path.GetDirectoryName(resolvedTarget)
                    ?? throw new WorkspaceValidationException("invalid_argument", "Invalid target parent directory.");
                Directory.CreateDirectory(parentDir);

                // Re-verify scope after creating intermediate directories
                var (_, recheckedTarget) = ResolveWorkScopedPath(canonicalRoot, staged.RelativePath, allowRootItself: false);
                AtomicWriteOrReplaceTarget(recheckedTarget, proposedBytes, expectTargetExists: staged.SourceExists);
            }
            catch
            {
                bool alreadyLanded = false;
                try
                {
                    if (File.Exists(resolvedTarget) &&
                        (!staged.SourceExists || !string.Equals(staged.SourceSha256, staged.ProposedSha256, StringComparison.OrdinalIgnoreCase)))
                    {
                        var (postErrSha, _, _) = WorkspaceStore.ComputeFileSha256AndHeader(resolvedTarget);
                        alreadyLanded = string.Equals(postErrSha, staged.ProposedSha256, StringComparison.OrdinalIgnoreCase);
                    }
                }
                catch
                {
                }

                if (!alreadyLanded)
                {
                    _store.RevertCommittingStagedChangeOnIoFailure(staged.Id);
                    if (undoBackupPath is not null)
                        TryDeleteFileBestEffort(undoBackupPath);
                }

                throw;
            }

            if (proposedBytes.Length <= MaxRevisionBlobBytes)
            {
                _store.SaveRevisionBlob(staged.ProposedSha256, proposedBytes, WorkDiffEngine.IsUtf8Text(proposedBytes));
            }

            var (syncedAsset, _) = _store.FinalizeStagedChangeCommit(
                stagedChangeId: staged.Id,
                canonicalRoot: canonicalRoot,
                resolvedTarget: resolvedTarget,
                committedSha256: staged.ProposedSha256,
                undoBackupPath: undoBackupPath,
                grantId: grant.Id);

            TryDeleteFileBestEffort(staged.StagingFilePath);

            return new WorkCommitResult(
                StagedChangeId: staged.Id,
                Status: "committed",
                TargetPath: resolvedTarget,
                RelativePath: staged.RelativePath,
                SourceSha256: staged.SourceSha256,
                CommittedSha256: staged.ProposedSha256,
                AssetId: syncedAsset.Id,
                RevisionId: syncedAsset.CurrentRevisionId,
                RevisionNumber: syncedAsset.CurrentRevisionNumber,
                ExecutionCount: 1,
                GrantId: grant.Id);
        }
    }

    public WorkDenyResult DenyStagedChange(string stagedChangeId, string? reason = null)
    {
        lock (_store.WorkMutationGate)
        {
            var staged = _store.RequireWorkStagedChange(stagedChangeId);
            var result = _store.MarkStagedChangeDenied(staged.Id, reason);
            TryDeleteFileBestEffort(staged.StagingFilePath);
            return result;
        }
    }

    public WorkUndoResult UndoCommittedChange(string stagedChangeId)
    {
        lock (_store.WorkMutationGate)
        {
            var staged = _store.RequireWorkStagedChange(stagedChangeId);
            if (staged.Status != WorkStagedChangeStatus.Committed)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Only committed changes can be undone (current status: '{WorkFormatters.FormatStagedChangeStatus(staged.Status)}').");
            }

            var project = _store.RequireProject(staged.ProjectId);
            var (canonicalRoot, resolvedTarget) = ResolveWorkScopedPath(
                project.RootPath,
                staged.RelativePath,
                allowRootItself: false);

            if (!File.Exists(resolvedTarget))
            {
                throw new WorkspaceValidationException(
                    "concurrent_modification",
                    $"Committed file '{staged.RelativePath}' was removed externally; undo aborted.");
            }

            var (liveSha256, _, _) = WorkspaceStore.ComputeFileSha256AndHeader(resolvedTarget);
            if (!string.Equals(liveSha256, staged.CommittedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "concurrent_modification",
                    $"Committed file '{staged.RelativePath}' was modified externally after commit; undo aborted.");
            }

            bool restoredExists;
            string? restoredSha256;

            if (staged.SourceExists)
            {
                if (string.IsNullOrWhiteSpace(staged.UndoBackupPath) || !File.Exists(staged.UndoBackupPath))
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Undo backup for '{staged.Id}' is not available.");
                }

                byte[] backupBytes = ReadAllBytesShared(staged.UndoBackupPath);
                string backupSha = Convert.ToHexStringLower(SHA256.HashData(backupBytes));
                if (!string.Equals(backupSha, staged.SourceSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new WorkspaceValidationException(
                        "invalid_step_state",
                        $"Undo backup integrity check failed for '{staged.Id}'.");
                }

                AtomicWriteOrReplaceTarget(resolvedTarget, backupBytes, expectTargetExists: true);
                if (backupBytes.Length <= MaxRevisionBlobBytes)
                {
                    _store.SaveRevisionBlob(backupSha, backupBytes, WorkDiffEngine.IsUtf8Text(backupBytes));
                }

                restoredExists = true;
                restoredSha256 = backupSha;
            }
            else
            {
                File.Delete(resolvedTarget);
                restoredExists = false;
                restoredSha256 = null;
            }

            var undoResult = _store.FinalizeStagedChangeUndo(
                stagedChangeId: staged.Id,
                canonicalRoot: canonicalRoot,
                resolvedTarget: resolvedTarget,
                restoredExists: restoredExists,
                restoredSha256: restoredSha256);

            if (!string.IsNullOrWhiteSpace(staged.UndoBackupPath))
                TryDeleteFileBestEffort(staged.UndoBackupPath);

            return undoResult;
        }
    }

    // ==================== Unified Diff, Changes, Version Diffs, Tree & Mentions ====================

    public static string BuildUnifiedDiff(
        string relativePath,
        bool sourceExists,
        ReadOnlySpan<byte> sourceBytes,
        ReadOnlySpan<byte> proposedBytes) =>
        WorkDiffEngine.BuildUnifiedDiff(relativePath, sourceExists, sourceBytes, proposedBytes);

    public WorkChangesSummary GetProjectChangesSummary(string projectId, string? taskId = null)
    {
        var project = _store.RequireProject(projectId);
        var projectKind = WorkDiffEngine.DetectProjectKind(project.RootPath);
        var stagedChanges = _store.ListWorkStagedChanges(project.Id, taskId)
            .OrderBy(static c => c.CreatedUtc)
            .ThenBy(static c => c.Id, StringComparer.Ordinal)
            .ToList();

        var items = new List<WorkChangedFileItem>(stagedChanges.Count);
        var touchedRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int totalAdded = 0;
        int totalRemoved = 0;

        foreach (var sc in stagedChanges)
        {
            string normRel = NormalizeForwardRelPath(sc.RelativePath);
            var (added, removed) = ComputeStagedChangeLineStats(sc);
            string status = ResolveDisplayedChangeStatus(project.RootPath, sc);
            string changeKind = !sc.SourceExists
                ? (sc.Status == WorkStagedChangeStatus.Undone ? "deleted" : "added")
                : "modified";
            int? srcRev = sc.SourceRevisionNumber ?? (sc.SourceExists ? 1 : null);
            string? targetSha = sc.CommittedSha256 ?? sc.ProposedSha256;

            items.Add(new WorkChangedFileItem(
                ChangeId: sc.Id,
                RelativePath: normRel,
                Status: status,
                ChangeKind: changeKind,
                LinesAdded: added,
                LinesRemoved: removed,
                SourceRevisionNumber: srcRev,
                CommittedRevisionNumber: sc.CommittedRevisionNumber,
                SourceSha256: sc.SourceSha256,
                TargetSha256: targetSha,
                UpdatedUtc: sc.UpdatedUtc));

            if (sc.Status is WorkStagedChangeStatus.Staged or WorkStagedChangeStatus.Committing or WorkStagedChangeStatus.Committed)
            {
                touchedRelPaths.Add(normRel);
                totalAdded += added;
                totalRemoved += removed;
            }
        }

        return new WorkChangesSummary(
            ProjectId: project.Id,
            ProjectKind: projectKind,
            TouchedFilesCount: touchedRelPaths.Count,
            TotalLinesAdded: totalAdded,
            TotalLinesRemoved: totalRemoved,
            Changes: items);
    }

    public WorkChangeMutationResult ApplyStagedChangeById(
        string projectId,
        string changeId,
        string? grantId = null,
        bool throwOnError = true)
    {
        var project = _store.RequireProject(projectId);
        var staged = _store.RequireWorkStagedChange(changeId);
        if (!string.Equals(staged.ProjectId, project.Id, StringComparison.Ordinal))
        {
            var mismatchEx = new WorkspaceValidationException(
                "invalid_argument",
                $"Staged change '{staged.Id}' does not belong to project '{project.Id}'.");
            if (throwOnError)
                throw mismatchEx;

            return new WorkChangeMutationResult(
                Succeeded: false,
                ChangeId: staged.Id,
                RelativePath: NormalizeForwardRelPath(staged.RelativePath),
                Status: WorkFormatters.FormatStagedChangeStatus(staged.Status),
                ErrorCode: mismatchEx.ErrorCode,
                ErrorMessage: mismatchEx.Message,
                RevisionNumber: staged.CommittedRevisionNumber,
                Summary: GetProjectChangesSummary(project.Id, staged.TaskId));
        }

        try
        {
            var commit = CommitStagedChange(staged.Id, grantId);
            return new WorkChangeMutationResult(
                Succeeded: true,
                ChangeId: commit.StagedChangeId,
                RelativePath: NormalizeForwardRelPath(commit.RelativePath),
                Status: commit.Status,
                ErrorCode: null,
                ErrorMessage: null,
                RevisionNumber: commit.RevisionNumber,
                Summary: GetProjectChangesSummary(project.Id, staged.TaskId));
        }
        catch (WorkspaceException ex) when (!throwOnError)
        {
            string errStatus = ex.ErrorCode == "concurrent_modification"
                ? "conflict"
                : WorkFormatters.FormatStagedChangeStatus(staged.Status);
            return new WorkChangeMutationResult(
                Succeeded: false,
                ChangeId: staged.Id,
                RelativePath: NormalizeForwardRelPath(staged.RelativePath),
                Status: errStatus,
                ErrorCode: ex.ErrorCode,
                ErrorMessage: ex.Message,
                RevisionNumber: staged.CommittedRevisionNumber,
                Summary: GetProjectChangesSummary(project.Id, staged.TaskId));
        }
    }

    public WorkBatchChangeMutationResult ApplyAllStagedChanges(
        string projectId,
        string? taskId = null,
        string? grantId = null)
    {
        var project = _store.RequireProject(projectId);
        var pending = _store.ListWorkStagedChanges(project.Id, taskId)
            .Where(static c => c.Status == WorkStagedChangeStatus.Staged)
            .OrderBy(static c => c.CreatedUtc)
            .ThenBy(static c => c.Id, StringComparer.Ordinal)
            .ToList();

        var results = new List<WorkChangeMutationResult>(pending.Count);
        foreach (var sc in pending)
        {
            results.Add(ApplyStagedChangeById(project.Id, sc.Id, grantId, throwOnError: true));
        }

        return new WorkBatchChangeMutationResult(
            Succeeded: true,
            Results: results,
            Summary: GetProjectChangesSummary(project.Id, taskId));
    }

    public WorkChangeMutationResult RevertChangeById(
        string projectId,
        string changeId,
        bool throwOnError = true)
    {
        var project = _store.RequireProject(projectId);
        var staged = _store.RequireWorkStagedChange(changeId);
        if (!string.Equals(staged.ProjectId, project.Id, StringComparison.Ordinal))
        {
            var mismatchEx = new WorkspaceValidationException(
                "invalid_argument",
                $"Change '{staged.Id}' does not belong to project '{project.Id}'.");
            if (throwOnError)
                throw mismatchEx;

            return new WorkChangeMutationResult(
                Succeeded: false,
                ChangeId: staged.Id,
                RelativePath: NormalizeForwardRelPath(staged.RelativePath),
                Status: WorkFormatters.FormatStagedChangeStatus(staged.Status),
                ErrorCode: mismatchEx.ErrorCode,
                ErrorMessage: mismatchEx.Message,
                RevisionNumber: staged.CommittedRevisionNumber,
                Summary: GetProjectChangesSummary(project.Id, staged.TaskId));
        }

        try
        {
            // Enforce TOCTOU scope & symlink/junction containment before reverting any staged or committed change
            _ = ResolveWorkScopedPath(project.RootPath, staged.RelativePath, allowRootItself: false);

            if (staged.Status == WorkStagedChangeStatus.Staged)
            {
                var denied = DenyStagedChange(staged.Id, "Reverted staged change.");
                return new WorkChangeMutationResult(
                    Succeeded: true,
                    ChangeId: denied.StagedChangeId,
                    RelativePath: NormalizeForwardRelPath(staged.RelativePath),
                    Status: denied.Status,
                    ErrorCode: null,
                    ErrorMessage: null,
                    RevisionNumber: staged.SourceRevisionNumber,
                    Summary: GetProjectChangesSummary(project.Id, staged.TaskId));
            }

            if (staged.Status == WorkStagedChangeStatus.Committed)
            {
                var undone = UndoCommittedChange(staged.Id);
                return new WorkChangeMutationResult(
                    Succeeded: true,
                    ChangeId: undone.StagedChangeId,
                    RelativePath: NormalizeForwardRelPath(undone.RelativePath),
                    Status: undone.Status,
                    ErrorCode: null,
                    ErrorMessage: null,
                    RevisionNumber: undone.RestoredExists ? undone.RevisionNumber : null,
                    Summary: GetProjectChangesSummary(project.Id, staged.TaskId));
            }

            throw new WorkspaceValidationException(
                "invalid_step_state",
                $"Change '{staged.Id}' cannot be reverted from status '{WorkFormatters.FormatStagedChangeStatus(staged.Status)}'.");
        }
        catch (WorkspaceException ex) when (!throwOnError)
        {
            string errStatus = ex.ErrorCode == "concurrent_modification"
                ? "conflict"
                : WorkFormatters.FormatStagedChangeStatus(staged.Status);
            return new WorkChangeMutationResult(
                Succeeded: false,
                ChangeId: staged.Id,
                RelativePath: NormalizeForwardRelPath(staged.RelativePath),
                Status: errStatus,
                ErrorCode: ex.ErrorCode,
                ErrorMessage: ex.Message,
                RevisionNumber: staged.CommittedRevisionNumber,
                Summary: GetProjectChangesSummary(project.Id, staged.TaskId));
        }
    }

    public WorkBatchChangeMutationResult RevertAllChanges(string projectId, string? taskId = null)
    {
        var project = _store.RequireProject(projectId);
        var active = _store.ListWorkStagedChanges(project.Id, taskId)
            .Select(static (change, index) => (Change: change, Index: index))
            .Where(static x => x.Change.Status is WorkStagedChangeStatus.Staged or WorkStagedChangeStatus.Committed)
            .OrderBy(static x => x.Change.Status == WorkStagedChangeStatus.Staged ? 0 : 1)
            .ThenByDescending(static x => x.Change.UpdatedUtc)
            .ThenByDescending(static x => x.Change.CommittedRevisionNumber ?? 0)
            .ThenByDescending(static x => x.Index)
            .Select(static x => x.Change)
            .ToList();

        var results = new List<WorkChangeMutationResult>(active.Count);
        foreach (var sc in active)
        {
            results.Add(RevertChangeById(project.Id, sc.Id, throwOnError: true));
        }

        return new WorkBatchChangeMutationResult(
            Succeeded: true,
            Results: results,
            Summary: GetProjectChangesSummary(project.Id, taskId));
    }

    public WorkRevisionDiffResult CompareFileRevisions(
        string projectId,
        string relativePath,
        string leftSpec,
        string rightSpec,
        WorkDiffPresentationKind? presentationOverride = null,
        WorkDiffLayoutKind layout = WorkDiffLayoutKind.Unified)
    {
        var project = _store.RequireProject(projectId);
        var (canonicalRoot, resolvedPath) = ResolveWorkScopedPath(project.RootPath, relativePath, allowRootItself: false);
        if (Directory.Exists(resolvedPath))
            throw new WorkspaceValidationException("invalid_argument", $"Path '{relativePath}' is a directory, not a file.");

        string normRel = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, resolvedPath);

        bool diskExists = File.Exists(resolvedPath);
        byte[]? diskBytes = null;
        string diskSha = "";
        if (diskExists)
        {
            diskBytes = ReadAllBytesShared(resolvedPath);
            diskSha = Convert.ToHexStringLower(SHA256.HashData(diskBytes));
            if (diskBytes.Length <= MaxRevisionBlobBytes)
            {
                _store.SaveRevisionBlob(diskSha, diskBytes, WorkDiffEngine.IsUtf8Text(diskBytes));
                _store.RecordBaselineFileSnapshotIfMissing(project.Id, normRel, diskSha, diskBytes.LongLength);
            }
        }

        var asset = _store.FindAssetByWorkspacePath(project.Id, resolvedPath);
        IReadOnlyList<FileRevision> dbRevisions = asset is not null
            ? _store.GetAssetRevisions(asset.Id)
            : [];

        var fileStagedChanges = _store.ListWorkStagedChanges(project.Id)
            .Where(c => string.Equals(NormalizeForwardRelPath(c.RelativePath), normRel, StringComparison.OrdinalIgnoreCase))
            .OrderBy(static c => c.CreatedUtc)
            .ThenBy(static c => c.Id, StringComparer.Ordinal)
            .ToList();

        _store.TryGetRecordedBaselineFileSnapshot(project.Id, normRel, out string recordedBaseSha, out long recordedBaseLen);

        var revisionInfos = new List<WorkRevisionSnapshotInfo>(Math.Max(1, dbRevisions.Count));
        if (dbRevisions.Count > 0)
        {
            foreach (var rev in dbRevisions)
            {
                bool hasSnapshot = _store.HasRevisionBlob(rev.Sha256) ||
                    (diskExists && string.Equals(diskSha, rev.Sha256, StringComparison.OrdinalIgnoreCase));
                revisionInfos.Add(new WorkRevisionSnapshotInfo(
                    RevisionNumber: rev.RevisionNumber,
                    Sha256: rev.Sha256,
                    ByteLength: rev.ByteLength,
                    HasSnapshot: hasSnapshot,
                    CreatedUtc: rev.CreatedUtc));
            }
        }
        else
        {
            var earliestExisting = fileStagedChanges.FirstOrDefault(static c => c.SourceExists && !string.IsNullOrWhiteSpace(c.SourceSha256));
            var earliestCreatedCommit = fileStagedChanges.FirstOrDefault(static c => c.CommittedRevisionNumber == 1 && !string.IsNullOrWhiteSpace(c.CommittedSha256));
            if (earliestExisting is not null)
            {
                bool hasSnap = _store.HasRevisionBlob(earliestExisting.SourceSha256!) ||
                    (diskExists && string.Equals(diskSha, earliestExisting.SourceSha256, StringComparison.OrdinalIgnoreCase));
                revisionInfos.Add(new WorkRevisionSnapshotInfo(
                    RevisionNumber: 1,
                    Sha256: earliestExisting.SourceSha256!,
                    ByteLength: earliestExisting.SourceByteLength,
                    HasSnapshot: hasSnap,
                    CreatedUtc: earliestExisting.CreatedUtc));
            }
            else if (earliestCreatedCommit is not null)
            {
                bool hasSnap = _store.HasRevisionBlob(earliestCreatedCommit.CommittedSha256!);
                revisionInfos.Add(new WorkRevisionSnapshotInfo(
                    RevisionNumber: 1,
                    Sha256: earliestCreatedCommit.CommittedSha256!,
                    ByteLength: earliestCreatedCommit.ProposedByteLength,
                    HasSnapshot: hasSnap,
                    CreatedUtc: earliestCreatedCommit.UpdatedUtc));
            }
            else if (!string.IsNullOrEmpty(recordedBaseSha) && _store.HasRevisionBlob(recordedBaseSha))
            {
                revisionInfos.Add(new WorkRevisionSnapshotInfo(
                    RevisionNumber: 1,
                    Sha256: recordedBaseSha,
                    ByteLength: recordedBaseLen,
                    HasSnapshot: true,
                    CreatedUtc: 0));
            }
            else if (diskExists && diskBytes is not null)
            {
                revisionInfos.Add(new WorkRevisionSnapshotInfo(
                    RevisionNumber: 1,
                    Sha256: diskSha,
                    ByteLength: diskBytes.LongLength,
                    HasSnapshot: diskBytes.Length <= MaxRevisionBlobBytes,
                    CreatedUtc: 0));
            }
        }

        string effLeftSpec = string.IsNullOrWhiteSpace(leftSpec) ? "baseline" : leftSpec.Trim();
        string effRightSpec = string.IsNullOrWhiteSpace(rightSpec) ? "disk" : rightSpec.Trim();

        var left = ResolveRevisionEndpoint(
            projectId: project.Id,
            spec: effLeftSpec,
            normRel: normRel,
            resolvedPath: resolvedPath,
            dbRevisions: dbRevisions,
            fileStagedChanges: fileStagedChanges,
            diskExists: diskExists,
            diskBytes: diskBytes,
            diskSha: diskSha);

        var right = ResolveRevisionEndpoint(
            projectId: project.Id,
            spec: effRightSpec,
            normRel: normRel,
            resolvedPath: resolvedPath,
            dbRevisions: dbRevisions,
            fileStagedChanges: fileStagedChanges,
            diskExists: diskExists,
            diskBytes: diskBytes,
            diskSha: diskSha);

        return WorkDiffEngine.CompareTexts(
            relativePath: normRel,
            leftLabel: left.Label,
            leftSha256: left.Sha256,
            leftBytes: left.Bytes,
            leftExists: left.Exists,
            rightLabel: right.Label,
            rightSha256: right.Sha256,
            rightBytes: right.Bytes,
            rightExists: right.Exists,
            forcedPresentation: presentationOverride,
            layout: layout,
            leftRevisionNumber: left.RevisionNumber,
            rightRevisionNumber: right.RevisionNumber,
            revisions: revisionInfos,
            projectRootPath: canonicalRoot);
    }

    public WorkProjectTreeResult BuildProjectTree(
        string projectId,
        string? taskId = null,
        string? relativeSubpath = null,
        string? filter = null,
        int maxDepth = 6)
    {
        if (maxDepth < 0)
            throw new WorkspaceValidationException("invalid_argument", "maxDepth cannot be negative.");

        var project = _store.RequireProject(projectId);
        string effSubpath = string.IsNullOrWhiteSpace(relativeSubpath) ? "." : relativeSubpath.Trim();
        var (canonicalRoot, resolvedStart) = ResolveWorkScopedPath(project.RootPath, effSubpath, allowRootItself: true);

        if (File.Exists(resolvedStart) && !Directory.Exists(resolvedStart))
            throw new WorkspaceValidationException("not_a_directory", $"Path '{effSubpath}' is a file, not a directory.");
        if (!Directory.Exists(resolvedStart))
            throw new WorkspaceNotFoundException("directory_not_found", $"Directory '{effSubpath}' was not found.");

        if (maxDepth == 0)
            return new WorkProjectTreeResult(project.Id, canonicalRoot, []);

        string? normFilter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();
        var readSet = _store.ListReadRelativePaths(project.Id, taskId);
        var summary = GetProjectChangesSummary(project.Id, taskId);

        var latestActiveChangeByPath = new Dictionary<string, WorkChangedFileItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in summary.Changes)
        {
            if (ch.Status is "staged" or "conflict" or "committed")
            {
                latestActiveChangeByPath[ch.RelativePath] = ch;
            }
        }

        string physicalRoot = ScopedFileExplorer.ResolvePhysicalPathOrSelf(canonicalRoot, isDirectory: true);
        var activeAncestorPhysicalDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ScopedFileExplorer.ResolvePhysicalPathOrSelf(resolvedStart, isDirectory: true)
        };

        var nodes = WalkProjectTreeDirectory(
            currentDir: new DirectoryInfo(resolvedStart),
            canonicalRoot: canonicalRoot,
            physicalRoot: physicalRoot,
            remainingDepth: maxDepth,
            normFilter: normFilter,
            forceIncludeSubtree: false,
            readSet: readSet,
            latestActiveChangeByPath: latestActiveChangeByPath,
            activeAncestorPhysicalDirs: activeAncestorPhysicalDirs);

        int remainingSnapshots = MaxEagerBaselineSnapshotFiles;
        return new WorkProjectTreeResult(
            ProjectId: project.Id,
            RootPath: canonicalRoot,
            Nodes: CaptureTreeBaselineSnapshots(project.Id, canonicalRoot, nodes, ref remainingSnapshots));
    }

    private IReadOnlyList<WorkProjectTreeNode> CaptureTreeBaselineSnapshots(
        string projectId,
        string canonicalRoot,
        IReadOnlyList<WorkProjectTreeNode> nodes,
        ref int remainingSnapshots)
    {
        foreach (var node in nodes)
        {
            if (remainingSnapshots <= 0)
                break;

            if (node.IsDirectory)
            {
                _ = CaptureTreeBaselineSnapshots(projectId, canonicalRoot, node.Children, ref remainingSnapshots);
            }
            else if (node.ByteLength >= 0 && node.ByteLength <= DefaultMaxReadBytes)
            {
                remainingSnapshots--;
                if (!_store.TryGetRecordedBaselineFileSnapshot(projectId, node.RelativePath, out _, out _))
                {
                    try
                    {
                        string full = Path.Combine(canonicalRoot, node.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                        if (File.Exists(full))
                        {
                            byte[] bytes = ReadAllBytesShared(full);
                            if (bytes.Length <= MaxRevisionBlobBytes)
                            {
                                string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                                _store.SaveRevisionBlob(sha, bytes, WorkDiffEngine.IsUtf8Text(bytes));
                                _store.RecordBaselineFileSnapshotIfMissing(projectId, node.RelativePath, sha, bytes.LongLength);
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }

        return nodes;
    }

    public WorkProjectFilePreview PreviewProjectFile(
        string projectId,
        string relativePath,
        int maxBytes = DefaultMaxReadBytes)
    {
        if (maxBytes <= 0)
            throw new WorkspaceValidationException("invalid_argument", "maxBytes must be positive.");

        var project = _store.RequireProject(projectId);
        var (canonicalRoot, resolvedPath) = ResolveWorkScopedPath(project.RootPath, relativePath, allowRootItself: false);

        if (Directory.Exists(resolvedPath))
            throw new WorkspaceValidationException("invalid_argument", $"Path '{relativePath}' is a directory, not a file.");
        if (!File.Exists(resolvedPath))
            throw new WorkspaceNotFoundException("file_not_found", $"File '{relativePath}' was not found.");

        string normRel = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, resolvedPath);
        var (sha256, byteLength, header) = WorkspaceStore.ComputeFileSha256AndHeader(resolvedPath);
        string mediaType = WorkspaceFormatters.GuessMediaType(resolvedPath, header);

        if (byteLength <= MaxRevisionBlobBytes)
        {
            byte[] snapBytes = ReadAllBytesShared(resolvedPath);
            _store.SaveRevisionBlob(sha256, snapBytes, WorkDiffEngine.IsUtf8Text(snapBytes));
            _store.RecordBaselineFileSnapshotIfMissing(project.Id, normRel, sha256, byteLength);
        }

        if (mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return new WorkProjectFilePreview(
                RelativePath: normRel,
                PreviewKind: "image",
                TextPreview: "",
                ByteLength: byteLength,
                Sha256: sha256,
                IsTruncated: false,
                MediaType: mediaType);
        }

        if (WorkspacePreviewLoader.TryReadFileText(resolvedPath, maxBytes, out string textPreview, out bool textTruncated))
        {
            return new WorkProjectFilePreview(
                RelativePath: normRel,
                PreviewKind: "text",
                TextPreview: textPreview,
                ByteLength: byteLength,
                Sha256: sha256,
                IsTruncated: textTruncated,
                MediaType: mediaType);
        }

        return new WorkProjectFilePreview(
            RelativePath: normRel,
            PreviewKind: "binary",
            TextPreview: "",
            ByteLength: byteLength,
            Sha256: sha256,
            IsTruncated: byteLength > maxBytes,
            MediaType: mediaType);
    }

    public (string MentionToken, string UpdatedDraft, int NewCaretIndex) InsertProjectMention(
        string projectId,
        string relativePath,
        string currentDraft,
        int caretIndex)
    {
        var project = _store.RequireProject(projectId);
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new WorkspaceValidationException("invalid_argument", "Relative path is required for @-mention.");

        if (ScopedFileExplorer.ContainsTrashDirectorySegment(relativePath))
            throw new WorkspaceScopeException("Cannot mention internal workspace trash ('.kittex-trash').");

        string canonicalRoot;
        string resolved;
        try
        {
            (canonicalRoot, resolved) = ResolveWorkScopedPath(project.RootPath, relativePath, allowRootItself: false);
        }
        catch (WorkspaceValidationException ex) when (ex.Message.Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase))
        {
            throw new WorkspaceScopeException(ex.Message, ex);
        }

        string normRel = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, resolved);
        string mentionToken = $"@{normRel}";

        string draft = currentDraft ?? "";
        int clampedCaret = Math.Clamp(caretIndex, 0, draft.Length);
        if (clampedCaret > 0 &&
            clampedCaret < draft.Length &&
            char.IsLowSurrogate(draft[clampedCaret]) &&
            char.IsHighSurrogate(draft[clampedCaret - 1]))
        {
            clampedCaret--;
        }

        string before = draft[..clampedCaret];
        string after = draft[clampedCaret..];

        // Replace a standalone trigger '@' immediately preceding the caret rather than doubling "@@"
        if (before.EndsWith('@') && (before.Length == 1 || char.IsWhiteSpace(before[^2])))
        {
            before = before[..^1];
        }

        bool needsLeadingSpace = before.Length > 0 && !char.IsWhiteSpace(before[^1]);
        bool needsTrailingSpace = after.Length == 0 || !char.IsWhiteSpace(after[0]);

        string prefix = needsLeadingSpace ? " " : "";
        string suffix = needsTrailingSpace ? " " : "";
        string inserted = prefix + mentionToken + suffix;
        string updatedDraft = before + inserted + after;
        int newCaretIndex = before.Length + inserted.Length;

        return (mentionToken, updatedDraft, newCaretIndex);
    }

    private sealed record ResolvedDiffEndpoint(
        string Label,
        int? RevisionNumber,
        string Sha256,
        byte[]? Bytes,
        bool Exists);

    private ResolvedDiffEndpoint ResolveRevisionEndpoint(
        string projectId,
        string spec,
        string normRel,
        string resolvedPath,
        IReadOnlyList<FileRevision> dbRevisions,
        List<WorkStagedChange> fileStagedChanges,
        bool diskExists,
        byte[]? diskBytes,
        string diskSha)
    {
        string trimmed = spec.Trim();
        string normToken = WorkspaceFormatters.NormalizeToken(trimmed);

        if (normToken is "disk" or "current" or "working")
        {
            return new ResolvedDiffEndpoint(
                Label: "disk",
                RevisionNumber: null,
                Sha256: diskSha,
                Bytes: diskBytes,
                Exists: diskExists);
        }

        if (normToken == "staged")
        {
            var latestStaged = fileStagedChanges
                .LastOrDefault(static c => c.Status == WorkStagedChangeStatus.Staged);
            if (latestStaged is null)
            {
                throw new WorkspaceNotFoundException(
                    "staged_change_not_found",
                    $"No staged change exists for '{normRel}'.");
            }

            byte[] stagedBytes;
            if (File.Exists(latestStaged.StagingFilePath))
            {
                stagedBytes = ReadAllBytesShared(latestStaged.StagingFilePath);
            }
            else if (_store.TryReadRevisionBlob(latestStaged.ProposedSha256, out byte[] blobBytes, out _))
            {
                stagedBytes = blobBytes;
            }
            else
            {
                throw new WorkspaceNotFoundException(
                    "revision_snapshot_unavailable",
                    $"Staged snapshot bytes for '{normRel}' are unavailable.");
            }

            return new ResolvedDiffEndpoint(
                Label: "staged",
                RevisionNumber: null,
                Sha256: latestStaged.ProposedSha256,
                Bytes: stagedBytes,
                Exists: true);
        }

        if (normToken == "baseline")
        {
            if (dbRevisions.Count > 0)
            {
                var firstRev = dbRevisions[0];
                byte[] revBytes = LoadRevisionBytesOrThrow(firstRev.Sha256, firstRev.RecordedPath, resolvedPath, diskExists, diskSha, diskBytes, normRel);
                return new ResolvedDiffEndpoint(
                    Label: $"rev:{firstRev.RevisionNumber}",
                    RevisionNumber: firstRev.RevisionNumber,
                    Sha256: firstRev.Sha256,
                    Bytes: revBytes,
                    Exists: true);
            }

            if (fileStagedChanges.Count > 0)
            {
                var oldest = fileStagedChanges[0];
                if (!oldest.SourceExists)
                {
                    return new ResolvedDiffEndpoint(
                        Label: "baseline",
                        RevisionNumber: null,
                        Sha256: "",
                        Bytes: [],
                        Exists: false);
                }

                if (!string.IsNullOrWhiteSpace(oldest.SourceSha256))
                {
                    byte[] baseBytes = LoadRevisionBytesOrThrow(oldest.SourceSha256, resolvedPath, resolvedPath, diskExists, diskSha, diskBytes, normRel);
                    return new ResolvedDiffEndpoint(
                        Label: "baseline",
                        RevisionNumber: 1,
                        Sha256: oldest.SourceSha256,
                        Bytes: baseBytes,
                        Exists: true);
                }
            }

            return new ResolvedDiffEndpoint(
                Label: "baseline",
                RevisionNumber: diskExists ? 1 : null,
                Sha256: diskSha,
                Bytes: diskBytes,
                Exists: diskExists);
        }

        if (TryParseRevisionSpecNumber(trimmed, out int requestedRevNum))
        {
            var matched = dbRevisions.FirstOrDefault(r => r.RevisionNumber == requestedRevNum);
            if (matched is not null)
            {
                byte[] revBytes = LoadRevisionBytesOrThrow(matched.Sha256, matched.RecordedPath, resolvedPath, diskExists, diskSha, diskBytes, normRel);
                return new ResolvedDiffEndpoint(
                    Label: $"rev:{requestedRevNum}",
                    RevisionNumber: requestedRevNum,
                    Sha256: matched.Sha256,
                    Bytes: revBytes,
                    Exists: true);
            }

            if (requestedRevNum == 1 && dbRevisions.Count == 0)
            {
                var earliestExisting = fileStagedChanges.FirstOrDefault(static c => c.SourceExists && !string.IsNullOrWhiteSpace(c.SourceSha256));
                if (earliestExisting is not null)
                {
                    byte[] baseBytes = LoadRevisionBytesOrThrow(earliestExisting.SourceSha256!, resolvedPath, resolvedPath, diskExists, diskSha, diskBytes, normRel);
                    return new ResolvedDiffEndpoint(
                        Label: "rev:1",
                        RevisionNumber: 1,
                        Sha256: earliestExisting.SourceSha256!,
                        Bytes: baseBytes,
                        Exists: true);
                }

                var earliestCreatedCommit = fileStagedChanges.FirstOrDefault(static c => c.CommittedRevisionNumber == 1 && !string.IsNullOrWhiteSpace(c.CommittedSha256));
                if (earliestCreatedCommit is not null)
                {
                    byte[] createdBytes = LoadRevisionBytesOrThrow(earliestCreatedCommit.CommittedSha256!, resolvedPath, resolvedPath, diskExists, diskSha, diskBytes, normRel);
                    return new ResolvedDiffEndpoint(
                        Label: "rev:1",
                        RevisionNumber: 1,
                        Sha256: earliestCreatedCommit.CommittedSha256!,
                        Bytes: createdBytes,
                        Exists: true);
                }

                if (_store.TryGetRecordedBaselineFileSnapshot(projectId, normRel, out string recSha, out _) &&
                    _store.TryReadRevisionBlob(recSha, out byte[] recBytes, out _))
                {
                    return new ResolvedDiffEndpoint(
                        Label: "rev:1",
                        RevisionNumber: 1,
                        Sha256: recSha,
                        Bytes: recBytes,
                        Exists: true);
                }

                if (diskExists && diskBytes is not null)
                {
                    return new ResolvedDiffEndpoint(
                        Label: "rev:1",
                        RevisionNumber: 1,
                        Sha256: diskSha,
                        Bytes: diskBytes,
                        Exists: true);
                }
            }

            throw new WorkspaceNotFoundException(
                "revision_not_found",
                $"Revision {requestedRevNum} was not found for '{normRel}'.");
        }

        throw new WorkspaceValidationException(
            "invalid_argument",
            $"Unsupported revision specifier '{spec}'. Expected 'rev:<N>', 'baseline', 'disk', or 'staged'.");
    }

    private byte[] LoadRevisionBytesOrThrow(
        string sha256,
        string? recordedPath,
        string resolvedPath,
        bool diskExists,
        string diskSha,
        byte[]? diskBytes,
        string normRel)
    {
        if (_store.TryReadRevisionBlob(sha256, out byte[] blobBytes, out _))
            return blobBytes;

        if (diskExists && diskBytes is not null && string.Equals(diskSha, sha256, StringComparison.OrdinalIgnoreCase))
            return diskBytes;

        if (!string.IsNullOrWhiteSpace(recordedPath) &&
            !ScopedFileExplorer.PathsEqual(recordedPath, resolvedPath) &&
            File.Exists(recordedPath))
        {
            var (recSha, _, _) = WorkspaceStore.ComputeFileSha256AndHeader(recordedPath);
            if (string.Equals(recSha, sha256, StringComparison.OrdinalIgnoreCase))
            {
                byte[] recBytes = ReadAllBytesShared(recordedPath);
                if (recBytes.Length <= MaxRevisionBlobBytes)
                    _store.SaveRevisionBlob(sha256, recBytes, WorkDiffEngine.IsUtf8Text(recBytes));
                return recBytes;
            }
        }

        throw new WorkspaceNotFoundException(
            "revision_snapshot_unavailable",
            $"Snapshot bytes for '{normRel}' (sha256 {sha256}) are not available.");
    }

    private static bool TryParseRevisionSpecNumber(string rawSpec, out int revisionNumber)
    {
        revisionNumber = 0;
        string trimmed = rawSpec.Trim();
        string digits = trimmed;

        if (trimmed.StartsWith("rev:", StringComparison.OrdinalIgnoreCase))
            digits = trimmed[4..].Trim();
        else if (trimmed.StartsWith("rev", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 3 && char.IsAsciiDigit(trimmed[3]))
            digits = trimmed[3..].Trim();
        else if ((trimmed[0] == 'v' || trimmed[0] == 'V') && trimmed.Length > 1 && char.IsAsciiDigit(trimmed[1]))
            digits = trimmed[1..].Trim();

        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out revisionNumber) && revisionNumber >= 1;
    }

    private List<WorkProjectTreeNode> WalkProjectTreeDirectory(
        DirectoryInfo currentDir,
        string canonicalRoot,
        string physicalRoot,
        int remainingDepth,
        string? normFilter,
        bool forceIncludeSubtree,
        HashSet<string> readSet,
        Dictionary<string, WorkChangedFileItem> latestActiveChangeByPath,
        HashSet<string> activeAncestorPhysicalDirs)
    {
        var nodes = new List<WorkProjectTreeNode>();
        if (remainingDepth <= 0)
            return nodes;

        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = currentDir.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception)
        {
            return nodes;
        }

        var seenRelPathsInDir = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            FileAttributes attrs;
            try
            {
                attrs = entry.Attributes;
            }
            catch (Exception)
            {
                continue;
            }

            bool isDir = (attrs & FileAttributes.Directory) != 0;
            if (isDir && SkippedTreeDirectoryNames.Contains(entry.Name))
                continue;
            if (string.Equals(entry.Name, ScopedFileExplorer.TrashDirectoryName, StringComparison.OrdinalIgnoreCase))
                continue;

            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                if (!isDir)
                    continue; // Leaf file symlinks/reparse points are excluded just like ResolveWorkScopedPath

                if (!ScopedFileExplorer.IsReparsePointInScope(entry.FullName, attrs, canonicalRoot, physicalRoot))
                    continue;
            }

            string entryFull = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(entry.FullName));
            if (!ScopedFileExplorer.IsSameOrDescendantPath(entryFull, canonicalRoot))
                continue;

            string relPath = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, entryFull);
            seenRelPathsInDir.Add(relPath);

            bool selfMatchesFilter = normFilter is null ||
                forceIncludeSubtree ||
                entry.Name.Contains(normFilter, StringComparison.OrdinalIgnoreCase) ||
                relPath.Contains(normFilter, StringComparison.OrdinalIgnoreCase);

            if (isDir && entry is DirectoryInfo subDir)
            {
                string physSubDir = ScopedFileExplorer.ResolvePhysicalPathOrSelf(entryFull, isDirectory: true);
                if (!activeAncestorPhysicalDirs.Add(physSubDir))
                    continue; // Prevent junction cycle infinite recursion

                List<WorkProjectTreeNode> children;
                try
                {
                    children = remainingDepth > 1
                        ? WalkProjectTreeDirectory(
                            currentDir: subDir,
                            canonicalRoot: canonicalRoot,
                            physicalRoot: physicalRoot,
                            remainingDepth: remainingDepth - 1,
                            normFilter: normFilter,
                            forceIncludeSubtree: selfMatchesFilter && normFilter is not null,
                            readSet: readSet,
                            latestActiveChangeByPath: latestActiveChangeByPath,
                            activeAncestorPhysicalDirs: activeAncestorPhysicalDirs)
                        : [];
                }
                finally
                {
                    activeAncestorPhysicalDirs.Remove(physSubDir);
                }

                if (!selfMatchesFilter && children.Count == 0)
                    continue;

                bool anyChildRead = children.Any(static c => c.WasRead);
                nodes.Add(new WorkProjectTreeNode(
                    Name: entry.Name,
                    RelativePath: relPath,
                    IsDirectory: true,
                    WasRead: readSet.Contains(relPath) || anyChildRead,
                    ChangeState: "none",
                    LinesAdded: 0,
                    LinesRemoved: 0,
                    Children: children,
                    ByteLength: 0));
            }
            else if (!isDir && entry is FileInfo fi)
            {
                if (!selfMatchesFilter)
                    continue;

                string changeState = "none";
                int linesAdded = 0;
                int linesRemoved = 0;
                if (latestActiveChangeByPath.TryGetValue(relPath, out var activeChange))
                {
                    changeState = activeChange.Status is "staged" or "conflict"
                        ? "staged"
                        : (activeChange.ChangeKind == "added" ? "added" : "modified");
                    linesAdded = activeChange.LinesAdded;
                    linesRemoved = activeChange.LinesRemoved;
                }

                nodes.Add(new WorkProjectTreeNode(
                    Name: entry.Name,
                    RelativePath: relPath,
                    IsDirectory: false,
                    WasRead: readSet.Contains(relPath),
                    ChangeState: changeState,
                    LinesAdded: linesAdded,
                    LinesRemoved: linesRemoved,
                    Children: [],
                    ByteLength: SafeLength(fi)));
            }
        }

        // Include staged brand-new files in this directory that haven't been committed to disk yet
        string currentDirRel = ScopedFileExplorer.PathsEqual(currentDir.FullName, canonicalRoot)
            ? ""
            : ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(currentDir.FullName)));
        foreach (var (changeRel, ch) in latestActiveChangeByPath)
        {
            if (ch.Status is not ("staged" or "conflict") || seenRelPathsInDir.Contains(changeRel))
                continue;

            int slashIdx = changeRel.LastIndexOf('/');
            string parentRel = slashIdx < 0 ? "" : changeRel[..slashIdx];
            string leafName = slashIdx < 0 ? changeRel : changeRel[(slashIdx + 1)..];
            if (!string.Equals(parentRel, currentDirRel, StringComparison.OrdinalIgnoreCase))
                continue;

            bool matchesFilter = normFilter is null ||
                forceIncludeSubtree ||
                leafName.Contains(normFilter, StringComparison.OrdinalIgnoreCase) ||
                changeRel.Contains(normFilter, StringComparison.OrdinalIgnoreCase);
            if (!matchesFilter)
                continue;

            nodes.Add(new WorkProjectTreeNode(
                Name: leafName,
                RelativePath: changeRel,
                IsDirectory: false,
                WasRead: readSet.Contains(changeRel),
                ChangeState: "staged",
                LinesAdded: ch.LinesAdded,
                LinesRemoved: ch.LinesRemoved,
                Children: [],
                ByteLength: 0));
        }

        nodes.Sort(static (a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory)
                return a.IsDirectory ? -1 : 1;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        return nodes;
    }

    private (int LinesAdded, int LinesRemoved) ComputeStagedChangeLineStats(WorkStagedChange sc)
    {
        byte[]? sourceBytes = !sc.SourceExists ? [] : null;
        if (sc.SourceExists && !string.IsNullOrWhiteSpace(sc.SourceSha256) &&
            _store.TryReadRevisionBlob(sc.SourceSha256, out byte[] sb, out _))
        {
            sourceBytes = sb;
        }

        byte[]? targetBytes = null;
        if (sc.Status == WorkStagedChangeStatus.Staged && File.Exists(sc.StagingFilePath))
        {
            try
            {
                targetBytes = ReadAllBytesShared(sc.StagingFilePath);
            }
            catch (Exception)
            {
            }
        }

        string targetSha = sc.CommittedSha256 ?? sc.ProposedSha256;
        if (targetBytes is null && !string.IsNullOrWhiteSpace(targetSha) &&
            _store.TryReadRevisionBlob(targetSha, out byte[] tb, out _))
        {
            targetBytes = tb;
        }

        if (sourceBytes is not null && targetBytes is not null)
        {
            return WorkDiffEngine.ComputeLineStats(sc.SourceExists, sourceBytes, afterExists: true, targetBytes);
        }

        return ParseLineStatsFromUnifiedDiff(sc.DiffText);
    }

    private static (int LinesAdded, int LinesRemoved) ParseLineStatsFromUnifiedDiff(string? diffText)
    {
        if (string.IsNullOrEmpty(diffText))
            return (0, 0);

        // Binary summary fallback emitted by BuildUnifiedDiff starts with "-Binary file (" or "+Binary file ("
        if (diffText.Contains("\n+Binary file (", StringComparison.Ordinal) ||
            diffText.Contains("\n-Binary file (", StringComparison.Ordinal))
        {
            return (0, 0);
        }

        int added = 0;
        int removed = 0;
        bool inHunk = false;
        foreach (ReadOnlySpan<char> rawLine in diffText.AsSpan().EnumerateLines())
        {
            if (rawLine.StartsWith("@@ ", StringComparison.Ordinal))
            {
                inHunk = true;
                continue;
            }

            if (!inHunk || rawLine.IsEmpty)
                continue;

            if (rawLine[0] == '+' && !rawLine.StartsWith("+++ ", StringComparison.Ordinal))
                added++;
            else if (rawLine[0] == '-' && !rawLine.StartsWith("--- ", StringComparison.Ordinal))
                removed++;
        }

        return (added, removed);
    }

    private static string ResolveDisplayedChangeStatus(string? projectRootPath, WorkStagedChange sc)
    {
        if (sc.Status == WorkStagedChangeStatus.Staged)
        {
            try
            {
                var (_, resolved) = ResolveWorkScopedPath(projectRootPath, sc.RelativePath, allowRootItself: false);
                bool liveExists = File.Exists(resolved);
                if (liveExists != sc.SourceExists)
                    return "conflict";

                if (liveExists)
                {
                    var (liveSha, _, _) = WorkspaceStore.ComputeFileSha256AndHeader(resolved);
                    if (!string.Equals(liveSha, sc.SourceSha256, StringComparison.OrdinalIgnoreCase))
                        return "conflict";
                }
            }
            catch (WorkspaceException)
            {
                return "conflict";
            }
        }

        return WorkFormatters.FormatStagedChangeStatus(sc.Status);
    }

    private static string NormalizeForwardRelPath(string? relPath) =>
        (relPath ?? "").Trim().Replace('\\', '/').TrimStart('/');

    // ==================== Private Filesystem & Context Helpers ====================

    private (string? TaskId, string? StepId, string OperationId) ValidateTaskAndStepContext(
        string projectId,
        string? taskId,
        string? stepId,
        string? operationId,
        string? explicitGrantId)
    {
        string? trimmedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
        string? trimmedStepId = string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim();
        string? trimmedOpId = string.IsNullOrWhiteSpace(operationId) ? null : operationId.Trim();

        if (trimmedStepId is not null)
        {
            var step = _store.RequireWorkStep(trimmedStepId);
            var stepTask = _store.RequireWorkTask(step.TaskId);
            if (!string.Equals(stepTask.ProjectId, projectId, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Step '{trimmedStepId}' does not belong to project '{projectId}'.");
            if (trimmedTaskId is not null && !string.Equals(trimmedTaskId, step.TaskId, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Step '{trimmedStepId}' does not belong to task '{trimmedTaskId}'.");
            if (step.Status is WorkStepStatus.Completed or WorkStepStatus.Running or WorkStepStatus.Committing or WorkStepStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot execute step '{trimmedStepId}' while its status is '{WorkFormatters.FormatStepStatus(step.Status)}'.");
            }
            if (stepTask.Status == WorkTaskStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot execute step '{trimmedStepId}' while task '{stepTask.Id}' is cancelled.");
            }

            trimmedTaskId = step.TaskId;
            trimmedOpId ??= step.OperationId;
        }
        else if (trimmedTaskId is not null)
        {
            var task = _store.RequireWorkTask(trimmedTaskId);
            if (!string.Equals(task.ProjectId, projectId, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Task '{trimmedTaskId}' does not belong to project '{projectId}'.");
            if (task.Status == WorkTaskStatus.Cancelled)
            {
                throw new WorkspaceValidationException(
                    "invalid_step_state",
                    $"Cannot execute operation in task '{trimmedTaskId}' while its status is 'cancelled'.");
            }
        }

        if (trimmedOpId is null && !string.IsNullOrWhiteSpace(explicitGrantId))
        {
            var explicitGrant = _store.GetWorkGrant(explicitGrantId.Trim());
            if (explicitGrant is { ScopeKind: WorkGrantScopeKind.Once, OperationId: { Length: > 0 } grantOp } &&
                explicitGrant.StepId is null &&
                (explicitGrant.TaskId is null || string.Equals(explicitGrant.TaskId, trimmedTaskId, StringComparison.Ordinal)))
            {
                trimmedOpId = grantOp;
            }
        }

        trimmedOpId ??= Guid.NewGuid().ToString("N");
        return (trimmedTaskId, trimmedStepId, trimmedOpId);
    }

    private static bool TryValidateSearchHitFile(
        string canonicalRoot,
        string resolvedPrefix,
        bool prefixIsFile,
        WorkGrantRecord grant,
        List<(long RowId, WorkGrantRecord Grant)> grantCandidates,
        string? candidatePath,
        out string hitFullPath,
        out string physicalFilePath)
    {
        hitFullPath = "";
        physicalFilePath = "";
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        try
        {
            var (_, resolved) = ResolveWorkScopedPath(canonicalRoot, candidatePath, allowRootItself: false);
            if (prefixIsFile)
            {
                if (!ScopedFileExplorer.PathsEqual(resolved, resolvedPrefix))
                    return false;
            }
            else if (!ScopedFileExplorer.IsSameOrDescendantPath(resolved, resolvedPrefix))
            {
                return false;
            }

            if (!IsSearchChildAllowed(grant, grantCandidates, resolved) || !File.Exists(resolved))
                return false;

            hitFullPath = resolved;
            physicalFilePath = ScopedFileExplorer.ResolvePhysicalPathOrSelf(resolved, isDirectory: false);
            return true;
        }
        catch (WorkspaceException)
        {
            return false;
        }
    }

    private static void TryMatchWalkedFile(
        string projectId,
        string canonicalRoot,
        string fileFullPath,
        string needle,
        Dictionary<string, WorkspaceAsset> assetByPath,
        HashSet<string> seenPhysicalFiles,
        List<WorkSearchHit> results)
    {
        string physicalFile = ScopedFileExplorer.ResolvePhysicalPathOrSelf(fileFullPath, isDirectory: false);
        if (seenPhysicalFiles.Contains(physicalFile))
            return;

        string relPath = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, fileFullPath);
        string fileName = Path.GetFileName(fileFullPath);
        bool matchedName = fileName.Contains(needle, StringComparison.OrdinalIgnoreCase) ||
                           relPath.Contains(needle, StringComparison.OrdinalIgnoreCase);

        string? snippet = null;
        if (WorkspacePreviewLoader.TryReadFileText(fileFullPath, WorkspaceStore.MaxIndexableFileBytes, out string text, out _))
        {
            int idx = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                int start = Math.Max(0, idx - 40);
                int len = Math.Min(text.Length - start, Math.Min(160, needle.Length + 80));
                snippet = text.Substring(start, len).Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Trim();
            }
            else if (!matchedName)
            {
                return;
            }
        }
        else if (!matchedName)
        {
            return;
        }

        if (!seenPhysicalFiles.Add(physicalFile))
            return;

        var (sha256, _, _) = WorkspaceStore.ComputeFileSha256AndHeader(fileFullPath);
        string? assetId = assetByPath.TryGetValue(fileFullPath, out var asset)
            ? asset.Id
            : (assetByPath.TryGetValue(physicalFile, out var physAsset) ? physAsset.Id : null);

        results.Add(new WorkSearchHit(
            ProjectId: projectId,
            RelativePath: relPath,
            FullPath: fileFullPath,
            AssetId: assetId,
            Title: fileName,
            Snippet: snippet ?? relPath,
            Rank: 0.0,
            Sha256: sha256));
    }

    private static byte[] ReadAllBytesShared(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long length = fs.Length;
        if (length == 0)
            return [];
        if (length > int.MaxValue)
            throw new WorkspaceValidationException("invalid_argument", "File exceeds maximum supported staging size.");

        byte[] buffer = new byte[(int)length];
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = fs.Read(buffer, offset, buffer.Length - offset);
            if (read == 0)
                break;
            offset += read;
        }

        return offset == buffer.Length ? buffer : buffer[..offset];
    }

    private static void WriteBytesAtomicallyWithFlush(string destinationPath, ReadOnlySpan<byte> bytes)
    {
        string dir = Path.GetDirectoryName(destinationPath)!;
        Directory.CreateDirectory(dir);
        string tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";

        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            TryDeleteFileBestEffort(tempPath);
        }
    }

    private static void AtomicWriteOrReplaceTarget(string targetFullPath, ReadOnlySpan<byte> bytes, bool expectTargetExists)
    {
        string parentDir = Path.GetDirectoryName(targetFullPath)!;
        string tempCommitPath = Path.Combine(parentDir, $".kittex-commit-{Guid.NewGuid():N}.tmp");

        try
        {
            using (var fs = new FileStream(tempCommitPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }

            if (expectTargetExists)
            {
                try
                {
                    File.Replace(
                        sourceFileName: tempCommitPath,
                        destinationFileName: targetFullPath,
                        destinationBackupFileName: null,
                        ignoreMetadataErrors: true);
                }
                catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
                {
                    if (File.Exists(tempCommitPath))
                        File.Move(tempCommitPath, targetFullPath, overwrite: true);
                    else
                        throw;
                }
            }
            else
            {
                File.Move(tempCommitPath, targetFullPath, overwrite: false);
            }
        }
        finally
        {
            TryDeleteFileBestEffort(tempCommitPath);
        }
    }

    internal static void TryDeleteFileBestEffort(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        try
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
        catch (Exception)
        {
        }
    }

    private static long SafeLength(FileInfo fi)
    {
        try
        {
            return fi.Length;
        }
        catch (Exception)
        {
            return 0L;
        }
    }

    private static long SafeLastWriteUtcMs(FileSystemInfo info)
    {
        try
        {
            return new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
        }
        catch (Exception)
        {
            return 0L;
        }
    }
}
