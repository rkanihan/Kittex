using System.Text;
using System.Text.Json;
using Kittex.Core;

namespace Kittex.Desktop;

internal static partial class KittexCliRunner
{
    private static async Task<object> HandleWorkTaskAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string action = NormalizeKey(args.RequireNonEmpty("action"));
        var coordinator = session.GetWorkCoordinator();

        switch (action)
        {
            case "create":
            {
                string projectId = args.RequireNonEmpty("project-id");
                string title = args.RequireNonEmpty("title");
                string? threadId = args.Get("thread-id");
                IReadOnlyList<WorkStepDraft>? initialSteps = null;
                if (args.Has("steps-json", "steps"))
                {
                    initialSteps = ParseStepDraftsJson(args.Get("steps-json", "steps") ?? "");
                }

                var task = coordinator.Store.CreateWorkTask(projectId, threadId, title, initialSteps);
                return new
                {
                    task = FormatWorkTaskDto(task)
                };
            }

            case "get":
            {
                string taskId = args.RequireNonEmpty("task-id", "id");
                var task = coordinator.Store.RequireWorkTask(taskId);
                return new
                {
                    task = FormatWorkTaskDto(task)
                };
            }

            case "list":
            {
                string projectId = args.RequireNonEmpty("project-id");
                string? threadId = args.Get("thread-id");
                var tasks = coordinator.Store.ListWorkTasks(projectId, threadId);
                return new
                {
                    tasks = tasks.Select(FormatWorkTaskDto).ToArray()
                };
            }

            case "pause":
            {
                string taskId = args.RequireNonEmpty("task-id", "id");
                var task = coordinator.PauseTask(taskId);
                return new
                {
                    task = FormatWorkTaskDto(task)
                };
            }

            case "cancel" or "stop":
            {
                string taskId = args.RequireNonEmpty("task-id", "id");
                var res = await coordinator.CancelTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
                return new
                {
                    task = FormatWorkTaskDto(res.Task),
                    cancelledStepIds = res.CancelledStepIds,
                    stoppedProcess = res.StoppedProcess
                };
            }

            case "reconcile":
            {
                string taskId = args.RequireNonEmpty("task-id", "id");
                var report = coordinator.ReconcileTask(taskId);
                return FormatReconciliationReportDto(report);
            }

            case "resume":
            {
                string taskId = args.RequireNonEmpty("task-id", "id");
                var res = await coordinator.ResumeTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
                if (res.ExecutedStepIds.Count > 0)
                {
                    foreach (var sc in res.Task.StagedChanges)
                    {
                        if (sc.Status == WorkStagedChangeStatus.Committed)
                        {
                            InvalidateWorkPreviewPaths(session, coordinator.Store, sc.TargetPath, sc.CommittedAssetId);
                        }
                    }
                }

                return new
                {
                    reconciliation = FormatReconciliationReportDto(res.Reconciliation),
                    executedStepIds = res.ExecutedStepIds,
                    skippedStepIds = res.SkippedStepIds,
                    haltedStepId = res.HaltedStepId,
                    task = FormatWorkTaskDto(res.Task)
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-task action '{action}'.");
        }
    }

    private static object HandleWorkStep(CliSessionContext session, CliArgBag args)
    {
        string action = NormalizeKey(args.RequireNonEmpty("action"));
        var coordinator = session.GetWorkCoordinator();

        switch (action)
        {
            case "add":
            {
                string taskId = args.RequireNonEmpty("task-id");
                string title = args.RequireNonEmpty("title");
                WorkStepKind kind = args.Has("kind")
                    ? ParseRequiredStepKind(args.Get("kind"))
                    : WorkStepKind.Note;
                string? targetPath = args.Get("target-path", "path");
                string? description = args.Get("description");
                string? operationId = args.Get("operation-id");
                string? argumentsJson = args.Get("arguments-json", "arguments");

                var (step, task) = coordinator.Store.AddWorkStep(
                    taskId,
                    new WorkStepDraft(
                        Title: title,
                        Kind: kind,
                        TargetPath: targetPath,
                        Description: description,
                        OperationId: operationId,
                        ArgumentsJson: argumentsJson));

                return new
                {
                    step = FormatWorkStepDto(step),
                    task = FormatWorkTaskDto(task)
                };
            }

            case "update" or "edit":
            {
                string stepId = args.RequireNonEmpty("step-id", "id");
                string? title = args.Has("title") ? args.Get("title") : null;
                string? description = args.Has("description") ? args.Get("description") : null;
                bool hasTarget = args.Has("target-path", "path");
                string? targetPath = args.Get("target-path", "path");
                bool clearTargetPath = hasTarget && string.IsNullOrWhiteSpace(targetPath);
                WorkStepKind? kind = args.Has("kind")
                    ? ParseRequiredStepKind(args.Get("kind"))
                    : null;
                string? argumentsJson = args.Has("arguments-json", "arguments")
                    ? args.Get("arguments-json", "arguments")
                    : null;

                var (step, task) = coordinator.Store.UpdateWorkStep(
                    stepId: stepId,
                    title: title,
                    description: description,
                    targetPath: targetPath,
                    clearTargetPath: clearTargetPath,
                    kind: kind,
                    argumentsJson: argumentsJson);

                return new
                {
                    step = FormatWorkStepDto(step),
                    task = FormatWorkTaskDto(task)
                };
            }

            case "reorder":
            {
                string taskId = args.RequireNonEmpty("task-id");
                string stepIdsRaw = args.RequireNonEmpty("step-ids", "ordered-step-ids");
                IReadOnlyList<string> orderedStepIds = ParseStepIdsArg(stepIdsRaw);
                var (steps, task) = coordinator.Store.ReorderWorkSteps(taskId, orderedStepIds);
                return new
                {
                    steps = steps.Select(FormatWorkStepDto).ToArray(),
                    task = FormatWorkTaskDto(task)
                };
            }

            case "remove" or "delete":
            {
                string stepId = args.RequireNonEmpty("step-id", "id");
                var task = coordinator.Store.RemoveWorkStep(stepId);
                return new
                {
                    removed = true,
                    stepId = stepId.Trim(),
                    task = FormatWorkTaskDto(task)
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-step action '{action}'.");
        }
    }

    private static object HandleWorkGrant(CliSessionContext session, CliArgBag args)
    {
        string action = NormalizeKey(args.RequireNonEmpty("action"));
        var coordinator = session.GetWorkCoordinator();

        switch (action)
        {
            case "record":
            {
                string projectId = args.RequireNonEmpty("project-id");
                string capability = args.RequireNonEmpty("capability");
                string? scopeKind = args.Get("scope-kind", "scope");
                string decision = args.RequireNonEmpty("decision");
                string? scopePath = args.Get("scope-path", "path", "target-path");
                string? operationId = args.Get("operation-id");
                string? taskId = args.Get("task-id");
                string? stepId = args.Get("step-id");
                string? reason = args.Get("reason");

                if (!string.IsNullOrWhiteSpace(scopeKind) &&
                    WorkFormatters.TryInferScopeKindFromDecision(decision) is { } inferredScope &&
                    inferredScope != WorkFormatters.ParseGrantScopeKind(scopeKind))
                {
                    throw new CliCommandException(
                        "invalid_argument",
                        "Conflicting '--scope-kind' and '--decision' scope alias.");
                }

                var grant = coordinator.FileTools.RecordGrant(
                    projectId: projectId,
                    capability: capability,
                    scopeKind: scopeKind,
                    decision: decision,
                    scopePath: scopePath,
                    operationId: operationId,
                    taskId: taskId,
                    stepId: stepId,
                    reason: reason);

                return new
                {
                    grant = FormatWorkGrantDto(grant)
                };
            }

            case "list":
            {
                string projectId = args.RequireNonEmpty("project-id");
                var grants = coordinator.FileTools.ListGrants(projectId);
                return new
                {
                    grants = grants.Select(FormatWorkGrantDto).ToArray()
                };
            }

            case "revoke":
            {
                string grantId = args.RequireNonEmpty("grant-id", "id");
                var grant = coordinator.FileTools.RevokeGrant(grantId);
                return new
                {
                    grant = FormatWorkGrantDto(grant)
                };
            }

            case "check":
            {
                string projectId = args.RequireNonEmpty("project-id");
                WorkCapability capability = WorkFormatters.ParseCapability(args.RequireNonEmpty("capability"));
                string? targetPath = args.Get("target-path", "path", "scope-path");
                string? operationId = args.Get("operation-id");
                string? grantId = args.Get("grant-id");
                string? taskId = args.Get("task-id");
                string? stepId = args.Get("step-id");

                var res = coordinator.FileTools.CheckGrant(
                    projectId: projectId,
                    capability: capability,
                    targetPath: targetPath,
                    operationId: operationId,
                    explicitGrantId: grantId,
                    taskId: taskId,
                    stepId: stepId);

                return new
                {
                    allowed = res.Allowed,
                    grant = res.Grant is null ? null : FormatWorkGrantDto(res.Grant),
                    resolvedTargetPath = res.ResolvedTargetPath
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-grant action '{action}'.");
        }
    }

    private static object HandleWorkRead(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string mode = args.Get("mode") ?? "file";
        string? rawPath = args.Get("path", "relative-path", "target-path");
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            if (NormalizeKey(mode) is "list" or "dir" or "directory")
            {
                rawPath = ".";
            }
            else
            {
                throw new CliCommandException("invalid_argument", "Required argument '--path' is missing or empty.");
            }
        }

        string? taskId = args.Get("task-id");
        string? stepId = args.Get("step-id");
        string? operationId = args.Get("operation-id");
        string? grantId = args.Get("grant-id");
        int maxBytes = args.GetOptionalInt32("max-bytes") ?? WorkFileTools.DefaultMaxReadBytes;

        var coordinator = session.GetWorkCoordinator();
        var res = coordinator.FileTools.ReadProjectPath(
            projectId: projectId,
            path: rawPath,
            mode: mode,
            taskId: taskId,
            stepId: stepId,
            operationId: operationId,
            explicitGrantId: grantId,
            maxBytes: maxBytes);

        return new
        {
            path = res.Path,
            relativePath = res.RelativePath,
            mode = res.Mode,
            content = res.Content,
            entries = res.Entries.Select(FormatExplorerEntryDto).ToArray(),
            byteLength = res.ByteLength,
            sha256 = res.Sha256,
            truncated = res.Truncated,
            sourceRevisionId = res.SourceRevisionId,
            operationId = res.OperationId,
            stepId = res.StepId,
            grantId = res.GrantId
        };
    }

    private static async Task<object> HandleWorkSearchAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string query = args.RequireNonEmpty("query");
        string? pathPrefix = args.Get("path-prefix", "path");
        string? taskId = args.Get("task-id");
        string? stepId = args.Get("step-id");
        string? operationId = args.Get("operation-id");
        string? grantId = args.Get("grant-id");
        int limit = args.GetOptionalInt32("limit") ?? 25;

        var coordinator = session.GetWorkCoordinator();
        var res = await coordinator.FileTools.SearchProjectAsync(
            projectId: projectId,
            query: query,
            pathPrefix: pathPrefix,
            taskId: taskId,
            stepId: stepId,
            operationId: operationId,
            explicitGrantId: grantId,
            limit: limit,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new
        {
            query = res.Query,
            resolvedPathPrefix = res.ResolvedPathPrefix,
            hits = res.Hits.Select(static h => new
            {
                projectId = h.ProjectId,
                relativePath = h.RelativePath,
                fullPath = h.FullPath,
                assetId = h.AssetId,
                title = h.Title,
                snippet = h.Snippet,
                rank = h.Rank,
                sha256 = h.Sha256
            }).ToArray(),
            operationId = res.OperationId,
            stepId = res.StepId,
            grantId = res.GrantId
        };
    }

    private static async Task<object> HandleWorkStageAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string path = args.RequireNonEmpty("path", "target-path", "relative-path");
        string? taskId = args.Get("task-id");
        string? stepId = args.Get("step-id");
        string? operationId = args.Get("operation-id");

        bool hasContent = args.Has("content");
        bool hasBase64 = args.Has("content-base64");
        bool hasFile = args.Has("content-file");
        int sourceCount = (hasContent ? 1 : 0) + (hasBase64 ? 1 : 0) + (hasFile ? 1 : 0);
        if (sourceCount != 1)
        {
            throw new CliCommandException(
                "invalid_argument",
                "Specify exactly one of '--content', '--content-base64', or '--content-file' for work-stage.");
        }

        var coordinator = session.GetWorkCoordinator();
        WorkStagedChange staged;
        if (hasContent)
        {
            staged = coordinator.FileTools.StageFileChange(
                projectId: projectId,
                path: path,
                content: args.Get("content") ?? "",
                taskId: taskId,
                stepId: stepId,
                operationId: operationId);
        }
        else if (hasBase64)
        {
            string rawBase64 = (args.Get("content-base64") ?? "").Trim();
            byte[] decodedBytes;
            try
            {
                decodedBytes = Convert.FromBase64String(rawBase64);
            }
            catch (FormatException ex)
            {
                throw new CliCommandException(
                    "invalid_argument",
                    $"Invalid base64 payload for '--content-base64': {ex.Message}");
            }

            staged = coordinator.FileTools.StageFileChangeBytes(
                projectId: projectId,
                path: path,
                proposedBytes: decodedBytes,
                taskId: taskId,
                stepId: stepId,
                operationId: operationId);
        }
        else
        {
            string contentFile = args.RequireNonEmpty("content-file");
            string fullContentFile;
            try
            {
                fullContentFile = Path.TrimEndingDirectorySeparator(
                    Path.GetFullPath(WorkspaceStore.StripSurroundingQuotes(contentFile)));
            }
            catch (Exception ex)
            {
                throw new WorkspaceValidationException("invalid_argument", $"Invalid content file path '{contentFile}'.", ex);
            }

            if (ScopedFileExplorer.ContainsTrashDirectorySegment(fullContentFile))
            {
                throw new WorkspaceValidationException(
                    "invalid_argument",
                    "Cannot stage content from internal workspace trash ('.kittex-trash').");
            }

            if (!File.Exists(fullContentFile))
            {
                throw new WorkspaceNotFoundException(
                    "file_not_found",
                    $"Content file '{contentFile}' was not found.");
            }

            byte[] fileBytes = await File.ReadAllBytesAsync(fullContentFile, cancellationToken).ConfigureAwait(false);
            staged = coordinator.FileTools.StageFileChangeBytes(
                projectId: projectId,
                path: path,
                proposedBytes: fileBytes,
                taskId: taskId,
                stepId: stepId,
                operationId: operationId);
        }

        return new
        {
            stagedChange = FormatStagedChangeDto(staged)
        };
    }

    private static object HandleWorkDiff(CliSessionContext session, CliArgBag args)
    {
        string stagedId = args.RequireNonEmpty("staged-id", "staged-change-id", "id");
        var coordinator = session.GetWorkCoordinator();
        var inspection = coordinator.FileTools.InspectStagedDiff(stagedId);

        return new
        {
            stagedChange = FormatStagedChangeDiffDto(inspection),
            diffText = inspection.StagedChange.DiffText,
            liveMatchesSource = inspection.LiveMatchesSource,
            liveExists = inspection.LiveExists,
            liveSha256 = inspection.LiveSha256
        };
    }

    private static object HandleWorkCommit(CliSessionContext session, CliArgBag args)
    {
        string stagedId = args.RequireNonEmpty("staged-id", "staged-change-id", "id");
        string? grantId = args.Get("grant-id");
        var coordinator = session.GetWorkCoordinator();
        var res = coordinator.FileTools.CommitStagedChange(stagedId, grantId);
        InvalidateWorkPreviewPaths(session, coordinator.Store, res.TargetPath, res.AssetId);

        return new
        {
            stagedChangeId = res.StagedChangeId,
            status = res.Status,
            targetPath = res.TargetPath,
            relativePath = res.RelativePath,
            sourceSha256 = res.SourceSha256,
            committedSha256 = res.CommittedSha256,
            assetId = res.AssetId,
            revisionId = res.RevisionId,
            revisionNumber = res.RevisionNumber,
            executionCount = res.ExecutionCount,
            grantId = res.GrantId
        };
    }

    private static object HandleWorkDeny(CliSessionContext session, CliArgBag args)
    {
        string stagedId = args.RequireNonEmpty("staged-id", "staged-change-id", "id");
        string? reason = args.Get("reason");
        var coordinator = session.GetWorkCoordinator();
        var res = coordinator.FileTools.DenyStagedChange(stagedId, reason);

        return new
        {
            stagedChangeId = res.StagedChangeId,
            status = res.Status,
            stepId = res.StepId,
            reason = res.Reason
        };
    }

    private static object HandleWorkUndo(CliSessionContext session, CliArgBag args)
    {
        string stagedId = args.RequireNonEmpty("staged-id", "staged-change-id", "id");
        var coordinator = session.GetWorkCoordinator();
        var priorStaged = coordinator.Store.GetWorkStagedChange(stagedId);
        string? priorAssetId = priorStaged?.CommittedAssetId;
        string? priorAssetPath = priorAssetId is not null ? coordinator.Store.GetAsset(priorAssetId)?.ResolvedPath : null;

        var res = coordinator.FileTools.UndoCommittedChange(stagedId);
        InvalidateWorkPreviewPaths(session, coordinator.Store, res.TargetPath, priorAssetId, priorAssetPath);

        return new
        {
            stagedChangeId = res.StagedChangeId,
            status = res.Status,
            targetPath = res.TargetPath,
            relativePath = res.RelativePath,
            restoredExists = res.RestoredExists,
            restoredSha256 = res.RestoredSha256,
            revisionNumber = res.RevisionNumber
        };
    }

    private static void InvalidateWorkPreviewPaths(
        CliSessionContext session,
        WorkspaceStore store,
        string? targetPath,
        string? assetId = null,
        string? extraPath = null)
    {
        if (!string.IsNullOrWhiteSpace(targetPath))
        {
            session.PreviewLoader.Invalidate(targetPath);
            session.PreviewLoader.Invalidate(ScopedFileExplorer.ResolvePhysicalPathSegmentWise(targetPath));
        }

        if (!string.IsNullOrWhiteSpace(extraPath))
        {
            session.PreviewLoader.Invalidate(extraPath);
            session.PreviewLoader.Invalidate(ScopedFileExplorer.ResolvePhysicalPathSegmentWise(extraPath));
        }

        if (!string.IsNullOrWhiteSpace(assetId) && store.GetAsset(assetId) is { } asset)
        {
            session.PreviewLoader.Invalidate(asset.ResolvedPath);
            session.PreviewLoader.Invalidate(ScopedFileExplorer.ResolvePhysicalPathSegmentWise(asset.ResolvedPath));
        }
    }

    private static async Task<object> HandleWorkCommandAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string action = NormalizeKey(args.RequireNonEmpty("action"));
        var coordinator = session.GetWorkCoordinator();

        switch (action)
        {
            case "preview":
            {
                string projectId = args.RequireNonEmpty("project-id");
                string executable = args.Get("executable", "command", "exe") ?? "";
                IReadOnlyList<string>? cmdArgs = ParseCommandArgsOption(args);
                string? workingDir = args.Get("working-dir", "working-directory", "cwd");
                string expectedEffects = args.Get("expected-effects", "effects") ?? "";
                int timeoutMs = args.GetOptionalInt32("timeout-ms", "timeout") ?? WorkCommandRunner.DefaultTimeoutMs;
                int maxOutputBytes = args.GetOptionalInt32("max-output-bytes", "max-bytes") ?? WorkCommandRunner.DefaultMaxOutputBytes;
                string? taskId = args.Get("task-id");
                string? stepId = args.Get("step-id");
                string? operationId = args.Get("operation-id");

                var preview = coordinator.CommandRunner.CreatePreview(
                    projectId: projectId,
                    executable: executable,
                    arguments: cmdArgs,
                    workingDirectory: workingDir,
                    expectedEffects: expectedEffects,
                    timeoutMs: timeoutMs,
                    maxOutputBytes: maxOutputBytes,
                    taskId: taskId,
                    stepId: stepId,
                    operationId: operationId);

                return new
                {
                    preview = FormatCommandRunDto(preview),
                    commandRunId = preview.CommandRunId
                };
            }

            case "run":
            {
                string? commandRunId = args.Get("command-run-id", "id");
                string? grantId = args.Get("grant-id");
                var run = await coordinator.CommandRunner
                    .RunAsync(commandRunId, grantId, cancellationToken)
                    .ConfigureAwait(false);

                return new
                {
                    commandRun = FormatCommandRunDto(run)
                };
            }

            case "start":
            {
                string? commandRunId = args.Get("command-run-id", "id");
                string? grantId = args.Get("grant-id");
                var started = coordinator.CommandRunner.Start(commandRunId, grantId);

                return new
                {
                    commandRunId = started.CommandRunId,
                    id = started.CommandRunId,
                    pid = started.Pid,
                    status = started.Status,
                    commandRun = FormatCommandRunDto(started.CommandRun)
                };
            }

            case "status":
            {
                string commandRunId = args.RequireNonEmpty("command-run-id", "id");
                var res = coordinator.CommandRunner.GetStatus(commandRunId);

                return new
                {
                    commandRun = FormatCommandRunDto(res.CommandRun),
                    isRunning = res.IsRunning
                };
            }

            case "cancel" or "stop":
            {
                string commandRunId = args.RequireNonEmpty("command-run-id", "id");
                var res = await coordinator.CommandRunner
                    .CancelAsync(commandRunId, cancellationToken)
                    .ConfigureAwait(false);

                return new
                {
                    commandRun = FormatCommandRunDto(res.CommandRun),
                    stoppedProcess = res.StoppedProcess
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-command action '{action}'.");
        }
    }

    private static async Task<object> HandleWorkApprovalAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string action = NormalizeKey(args.RequireNonEmpty("action"));
        var coordinator = session.GetWorkCoordinator();

        switch (action)
        {
            case "list":
            {
                string taskId = args.RequireNonEmpty("task-id");
                var approvals = coordinator.ListApprovals(taskId);
                return new
                {
                    approvals = approvals.Select(FormatWorkApprovalDto).ToArray()
                };
            }

            case "codexturn":
            {
                string projectId = args.RequireNonEmpty("project-id");
                string taskId = args.RequireNonEmpty("task-id");
                string? stepId = args.Get("step-id");
                string codexExe = args.RequireNonEmpty("codex-exe", "exe");
                IReadOnlyList<string>? codexArgs = args.Has("codex-args-json", "codex-args", "args-json")
                    ? ParseJsonStringArray(args.Get("codex-args-json", "codex-args", "args-json"), "codex-args-json")
                    : null;
                string prompt = args.RequireNonEmpty("prompt");
                CodexApprovalDecision decision = WorkFormatters.ParseCodexApprovalDecision(
                    args.RequireNonEmpty("decision", "approval-decision"));
                string? model = args.Get("model");

                var res = await coordinator.RunCodexTurnInTaskAsync(
                    projectId: projectId,
                    taskId: taskId,
                    stepId: stepId,
                    codexExecutablePath: codexExe,
                    codexArguments: codexArgs,
                    prompt: prompt,
                    decision: decision,
                    model: model,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return new
                {
                    assistantText = res.AssistantText,
                    approvals = res.Approvals.Select(FormatWorkApprovalDto).ToArray(),
                    task = FormatWorkTaskDto(res.Task),
                    inputTokens = res.Usage?.InputTokens,
                    outputTokens = res.Usage?.OutputTokens
                };
            }

            case "decide" or "resolve":
            {
                string approvalId = args.RequireNonEmpty("approval-id", "id");
                string decision = args.RequireNonEmpty("decision");
                var approval = coordinator.DecideApproval(approvalId, decision);

                return new
                {
                    approval = FormatWorkApprovalDto(approval)
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-approval action '{action}'.");
        }
    }

    private static object HandleWorkMode(CliSessionContext session, CliArgBag args)
    {
        string action = NormalizeKey(args.RequireNonEmpty("action"));
        var coordinator = session.GetWorkCoordinator();

        switch (action)
        {
            case "get":
            {
                string threadId = args.RequireNonEmpty("thread-id");
                var state = coordinator.GetThreadModeState(threadId, session.GetChatStore());
                return new
                {
                    modeState = FormatThreadModeStateDto(state)
                };
            }

            case "switch" or "save":
            {
                string threadId = args.RequireNonEmpty("thread-id");
                WorkSurfaceMode? activeMode = action == "switch"
                    ? WorkFormatters.ParseSurfaceMode(args.RequireNonEmpty("mode", "active-mode"))
                    : (args.Has("mode", "active-mode")
                        ? WorkFormatters.ParseSurfaceMode(args.RequireNonEmpty("mode", "active-mode"))
                        : null);

                IReadOnlyList<string>? selectedAssetIds = args.Has("selected-asset-ids-json", "selected-asset-ids")
                    ? ParseFlexibleStringList(
                        args.Get("selected-asset-ids-json", "selected-asset-ids"),
                        "selected-asset-ids-json")
                    : null;

                bool hasTaskId = args.Has("selected-task-id");
                string? selectedTaskId = hasTaskId ? (args.Get("selected-task-id") ?? "") : null;

                bool hasStepId = args.Has("selected-step-id");
                string? selectedStepId = hasStepId ? (args.Get("selected-step-id") ?? "") : null;

                bool hasExplorerPath = args.Has("selected-explorer-path", "selected-explorer-relative-path");
                string? selectedExplorerPath = hasExplorerPath
                    ? (args.Get("selected-explorer-path", "selected-explorer-relative-path") ?? "")
                    : null;

                var update = new ThreadModeStateUpdate(
                    ThreadId: threadId,
                    ActiveMode: activeMode,
                    ProjectId: args.Get("project-id"),
                    Draft: args.Has("draft") ? (args.Get("draft") ?? "") : null,
                    SelectionStart: args.GetOptionalInt32("selection-start"),
                    SelectionEnd: args.GetOptionalInt32("selection-end"),
                    CaretIndex: args.GetOptionalInt32("caret-index"),
                    ChatScrollOffsetY: args.GetOptionalDouble("chat-scroll-y", "chat-scroll-offset-y"),
                    WorkScrollOffsetY: args.GetOptionalDouble("work-scroll-y", "work-scroll-offset-y"),
                    SelectedTaskId: selectedTaskId,
                    ClearSelectedTaskId: hasTaskId && string.IsNullOrWhiteSpace(selectedTaskId),
                    SelectedStepId: selectedStepId,
                    ClearSelectedStepId: hasStepId && string.IsNullOrWhiteSpace(selectedStepId),
                    SelectedAssetIds: selectedAssetIds,
                    SelectedExplorerRelativePath: selectedExplorerPath,
                    ClearSelectedExplorerRelativePath: hasExplorerPath && string.IsNullOrWhiteSpace(selectedExplorerPath));

                var saved = coordinator.SwitchThreadModeState(update, session.GetChatStore());
                return new
                {
                    modeState = FormatThreadModeStateDto(saved)
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-mode action '{action}'.");
        }
    }

    // ==================== Parsing Helpers ====================

    private static WorkStepKind ParseRequiredStepKind(string? rawKind)
    {
        if (string.IsNullOrWhiteSpace(rawKind))
            throw new CliCommandException("invalid_argument", "Step kind cannot be empty.");

        return WorkFormatters.ParseStepKind(rawKind);
    }

    private static IReadOnlyList<WorkStepDraft> ParseStepDraftsJson(string stepsRaw)
    {
        try
        {
            using var doc = JsonDocument.Parse(stepsRaw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new CliCommandException(
                    "invalid_argument",
                    "Option '--steps-json' must be a JSON array of step objects.");
            }

            var drafts = new List<WorkStepDraft>(doc.RootElement.GetArrayLength());
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object)
                {
                    throw new CliCommandException(
                        "invalid_argument",
                        "Each entry in '--steps-json' must be a JSON object.");
                }

                string title = ReadJsonPropString(elem, "title") ?? "";
                if (string.IsNullOrWhiteSpace(title))
                {
                    throw new CliCommandException(
                        "invalid_argument",
                        "Each step in '--steps-json' must specify a non-empty 'title'.");
                }

                string? kindStr = ReadJsonPropString(elem, "kind");
                WorkStepKind kind = string.IsNullOrWhiteSpace(kindStr)
                    ? WorkStepKind.Note
                    : WorkFormatters.ParseStepKind(kindStr);

                string? targetPath = ReadJsonPropString(elem, "targetPath")
                    ?? ReadJsonPropString(elem, "path");
                string? description = ReadJsonPropString(elem, "description");
                string? operationId = ReadJsonPropString(elem, "operationId");

                string? argumentsJson = null;
                if (TryGetJsonProp(elem, "argumentsJson", out var argsEl) ||
                    TryGetJsonProp(elem, "arguments", out argsEl))
                {
                    argumentsJson = argsEl.ValueKind switch
                    {
                        JsonValueKind.Null or JsonValueKind.Undefined => null,
                        JsonValueKind.String => argsEl.GetString(),
                        _ => argsEl.GetRawText()
                    };
                }

                drafts.Add(new WorkStepDraft(
                    Title: title,
                    Kind: kind,
                    TargetPath: targetPath,
                    Description: description,
                    OperationId: operationId,
                    ArgumentsJson: argumentsJson));
            }

            return drafts;
        }
        catch (JsonException ex)
        {
            throw new CliCommandException("invalid_argument", $"Malformed JSON in '--steps-json': {ex.Message}");
        }
    }

    private static IReadOnlyList<string> ParseStepIdsArg(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            return ParseJsonStringArray(trimmed, "step-ids");
        }

        string[] parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            throw new CliCommandException("invalid_argument", "Option '--step-ids' must contain at least one step ID.");

        return parts;
    }

    private static IReadOnlyList<string> ParseFlexibleStringList(string? raw, string optionName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        string trimmed = raw.Trim();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            return ParseJsonStringArray(trimmed, optionName);
        }

        return trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static IReadOnlyList<string> ParseJsonStringArray(string? raw, string optionName)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new CliCommandException(
                    "invalid_argument",
                    $"Option '--{optionName}' must be a JSON array of strings.");
            }

            var list = new List<string>(doc.RootElement.GetArrayLength());
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.String)
                {
                    throw new CliCommandException(
                        "invalid_argument",
                        $"Option '--{optionName}' must contain only string elements.");
                }

                list.Add(elem.GetString() ?? "");
            }

            return list;
        }
        catch (JsonException ex)
        {
            throw new CliCommandException("invalid_argument", $"Malformed JSON in '--{optionName}': {ex.Message}");
        }
    }

    private static IReadOnlyList<string>? ParseCommandArgsOption(CliArgBag args)
    {
        if (args.Has("args-json", "arguments-json"))
        {
            string? rawJson = args.Get("args-json", "arguments-json");
            if (string.IsNullOrWhiteSpace(rawJson))
                return [];
            return ParseJsonStringArray(rawJson, "args-json");
        }

        if (args.Has("args", "arguments"))
        {
            string? raw = args.Get("args", "arguments");
            if (string.IsNullOrWhiteSpace(raw))
                return [];

            string trimmed = raw.Trim();
            if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
            {
                return ParseJsonStringArray(trimmed, "args");
            }

            return SplitCommandLineArguments(trimmed);
        }

        return null;
    }

    private static IReadOnlyList<string> SplitCommandLineArguments(string commandLine)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        bool inQuotes = false;

        for (int i = 0; i < commandLine.Length; i++)
        {
            char c = commandLine[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());

        return tokens;
    }

    // ==================== Wire DTO Formatters ====================

    private static object FormatWorkTaskDto(WorkTask task) => new
    {
        id = task.Id,
        taskId = task.Id,
        projectId = task.ProjectId,
        threadId = task.ThreadId,
        title = task.Title,
        status = WorkFormatters.FormatTaskStatus(task.Status),
        createdUtc = task.CreatedUtc,
        updatedUtc = task.UpdatedUtc,
        steps = task.Steps.Select(FormatWorkStepDto).ToArray(),
        history = task.History.Select(FormatWorkHistoryEventDto).ToArray(),
        approvals = task.Approvals.Select(FormatWorkApprovalDto).ToArray(),
        stagedChanges = task.StagedChanges.Select(FormatStagedChangeDto).ToArray(),
        commandRuns = task.CommandRuns.Select(FormatCommandRunDto).ToArray()
    };

    private static object FormatWorkStepDto(WorkStep s) => new
    {
        id = s.Id,
        stepId = s.Id,
        taskId = s.TaskId,
        ordinal = s.Ordinal,
        operationId = s.OperationId,
        kind = WorkFormatters.FormatStepKind(s.Kind),
        title = s.Title,
        description = s.Description,
        targetPath = s.TargetPath,
        argumentsJson = s.ArgumentsJson,
        status = WorkFormatters.FormatStepStatus(s.Status),
        sourceRevisionId = s.SourceRevisionId,
        sourceSha256 = s.SourceSha256,
        approvalId = s.ApprovalId,
        stagedChangeId = s.StagedChangeId,
        commandRunId = s.CommandRunId,
        executionCount = s.ExecutionCount,
        outcomeSummary = s.OutcomeSummary,
        resultSha256 = s.ResultSha256,
        exitCode = s.ExitCode,
        errorCode = s.ErrorCode,
        createdUtc = s.CreatedUtc,
        updatedUtc = s.UpdatedUtc
    };

    private static object FormatWorkHistoryEventDto(WorkHistoryEvent e) => new
    {
        id = e.Id,
        taskId = e.TaskId,
        stepId = e.StepId,
        operationId = e.OperationId,
        eventKind = e.EventKind,
        status = e.Status,
        summary = e.Summary,
        detailsJson = e.DetailsJson,
        createdUtc = e.CreatedUtc
    };

    private static object FormatWorkGrantDto(WorkGrantRecord g) => new
    {
        id = g.Id,
        grantId = g.Id,
        projectId = g.ProjectId,
        taskId = g.TaskId,
        stepId = g.StepId,
        operationId = g.OperationId,
        scopeKind = WorkFormatters.FormatGrantScopeKind(g.ScopeKind),
        capability = WorkFormatters.FormatCapability(g.Capability),
        resolvedScopePath = g.ResolvedScopePath,
        decision = WorkFormatters.FormatGrantDecision(g.Decision),
        reason = g.Reason,
        consumed = g.Consumed,
        revoked = g.Revoked,
        createdUtc = g.CreatedUtc,
        updatedUtc = g.UpdatedUtc
    };

    private static object FormatStagedChangeDto(WorkStagedChange sc) => new
    {
        id = sc.Id,
        stagedChangeId = sc.Id,
        projectId = sc.ProjectId,
        taskId = sc.TaskId,
        stepId = sc.StepId,
        operationId = sc.OperationId,
        targetPath = sc.TargetPath,
        relativePath = sc.RelativePath,
        stagingFilePath = sc.StagingFilePath,
        sourceExists = sc.SourceExists,
        sourceSha256 = sc.SourceSha256,
        sourceByteLength = sc.SourceByteLength,
        sourceRevisionId = sc.SourceRevisionId,
        sourceRevisionNumber = sc.SourceRevisionNumber,
        proposedSha256 = sc.ProposedSha256,
        proposedByteLength = sc.ProposedByteLength,
        diffText = sc.DiffText,
        status = WorkFormatters.FormatStagedChangeStatus(sc.Status),
        committedSha256 = sc.CommittedSha256,
        committedAssetId = sc.CommittedAssetId,
        committedRevisionId = sc.CommittedRevisionId,
        committedRevisionNumber = sc.CommittedRevisionNumber,
        grantId = sc.GrantId,
        denialReason = sc.DenialReason,
        executionCount = sc.ExecutionCount,
        createdUtc = sc.CreatedUtc,
        updatedUtc = sc.UpdatedUtc
    };

    private static object FormatStagedChangeDiffDto(WorkDiffInspection insp)
    {
        var sc = insp.StagedChange;
        return new
        {
            id = sc.Id,
            stagedChangeId = sc.Id,
            projectId = sc.ProjectId,
            taskId = sc.TaskId,
            stepId = sc.StepId,
            operationId = sc.OperationId,
            targetPath = sc.TargetPath,
            relativePath = sc.RelativePath,
            stagingFilePath = sc.StagingFilePath,
            sourceExists = sc.SourceExists,
            sourceSha256 = sc.SourceSha256,
            sourceByteLength = sc.SourceByteLength,
            sourceRevisionId = sc.SourceRevisionId,
            sourceRevisionNumber = sc.SourceRevisionNumber,
            proposedSha256 = sc.ProposedSha256,
            proposedByteLength = sc.ProposedByteLength,
            diffText = sc.DiffText,
            status = WorkFormatters.FormatStagedChangeStatus(sc.Status),
            committedSha256 = sc.CommittedSha256,
            committedAssetId = sc.CommittedAssetId,
            committedRevisionId = sc.CommittedRevisionId,
            committedRevisionNumber = sc.CommittedRevisionNumber,
            grantId = sc.GrantId,
            denialReason = sc.DenialReason,
            executionCount = sc.ExecutionCount,
            createdUtc = sc.CreatedUtc,
            updatedUtc = sc.UpdatedUtc,
            liveMatchesSource = insp.LiveMatchesSource,
            liveExists = insp.LiveExists,
            liveSha256 = insp.LiveSha256
        };
    }

    private static object FormatCommandRunDto(WorkCommandRun r) => new
    {
        commandRunId = r.CommandRunId,
        id = r.CommandRunId,
        projectId = r.ProjectId,
        taskId = r.TaskId,
        stepId = r.StepId,
        operationId = r.OperationId,
        executable = r.Executable,
        arguments = r.Arguments,
        commandDisplay = r.CommandDisplay,
        workingDirectory = r.WorkingDirectory,
        expectedEffects = r.ExpectedEffects,
        timeoutMs = r.TimeoutMs,
        maxOutputBytes = r.MaxOutputBytes,
        status = WorkFormatters.FormatCommandStatus(r.Status),
        grantId = r.GrantId,
        pid = r.Pid,
        exitCode = r.ExitCode,
        stdout = r.Stdout,
        stderr = r.Stderr,
        outputTruncated = r.OutputTruncated,
        timedOut = r.TimedOut,
        cancelled = r.Cancelled,
        durationMs = r.DurationMs,
        executionCount = r.ExecutionCount,
        errorCode = r.ErrorCode,
        createdUtc = r.CreatedUtc,
        startedUtc = r.StartedUtc,
        completedUtc = r.CompletedUtc
    };

    private static object FormatWorkApprovalDto(WorkApprovalRecord a) => new
    {
        id = a.Id,
        approvalId = a.Id,
        projectId = a.ProjectId,
        taskId = a.TaskId,
        stepId = a.StepId,
        operationId = a.OperationId,
        source = WorkFormatters.FormatApprovalSource(a.Source),
        requestIdKey = a.RequestIdKey,
        kind = WorkFormatters.FormatApprovalKind(a.Kind),
        providerThreadId = a.ProviderThreadId,
        providerTurnId = a.ProviderTurnId,
        providerItemId = a.ProviderItemId,
        command = a.Command,
        workingDirectory = a.WorkingDirectory,
        grantRoot = a.GrantRoot,
        reason = a.Reason,
        status = WorkFormatters.FormatApprovalStatus(a.Status),
        decision = a.Decision is { } d ? WorkFormatters.FormatCodexApprovalDecision(d) : null,
        createdUtc = a.CreatedUtc,
        resolvedUtc = a.ResolvedUtc
    };

    private static object FormatReconciliationReportDto(WorkReconciliationReport r) => new
    {
        taskId = r.TaskId,
        alreadyCompletedStepIds = r.AlreadyCompletedStepIds,
        reconciledFromDiskStepIds = r.ReconciledFromDiskStepIds,
        pendingRetryStepIds = r.PendingRetryStepIds,
        task = FormatWorkTaskDto(r.Task)
    };

    private static object FormatThreadModeStateDto(ThreadModeState s) => new
    {
        threadId = s.ThreadId,
        projectId = s.ProjectId,
        activeMode = WorkFormatters.FormatSurfaceMode(s.ActiveMode),
        draft = s.Draft,
        selectionStart = s.SelectionStart,
        selectionEnd = s.SelectionEnd,
        caretIndex = s.CaretIndex,
        chatScrollOffsetY = s.ChatScrollOffsetY,
        workScrollOffsetY = s.WorkScrollOffsetY,
        selectedTaskId = s.SelectedTaskId,
        selectedStepId = s.SelectedStepId,
        selectedAssetIds = s.SelectedAssetIds,
        selectedExplorerRelativePath = s.SelectedExplorerRelativePath,
        updatedUtc = s.UpdatedUtc
    };

    // ==================== M2 Agentic Work CLI Surface (work-policy .. work-terminal) ====================

    private static void ValidateOptionalThreadExists(CliSessionContext session, WorkspaceStore store, string projectId, string? threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            return;

        string tid = threadId.Trim();
        var binding = store.GetThreadBinding(tid);
        if (binding is not null)
        {
            if (binding.ProjectId is not null && !string.Equals(binding.ProjectId, projectId, StringComparison.Ordinal))
                throw new CliCommandException("invalid_argument", $"Thread '{tid}' belongs to a different project.");
            return;
        }

        bool existsInChat = session.GetChatStore().ListThreads().Any(t => string.Equals(t.Id, tid, StringComparison.Ordinal));
        if (!existsInChat)
            throw new WorkspaceNotFoundException("thread_not_found", $"Thread '{tid}' was not found.");
    }

    private static object HandleWorkPolicy(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? threadId = args.Get("thread-id");
        if (args.Has("thread-id") && string.IsNullOrWhiteSpace(threadId))
            throw new CliCommandException("invalid_argument", "Thread ID cannot be whitespace.");

        string action = NormalizeKey(args.Get("action") ?? (args.Has("policy") ? "set" : "get"));
        var store = session.GetWorkspaceStore();
        var project = store.RequireProject(projectId);
        _ = session.GetWorkAgentRunner(); // Reconciles any orphaned 'running' runs from prior crashed processes
        ValidateOptionalThreadExists(session, store, project.Id, threadId);

        switch (action)
        {
            case "get":
            {
                var policy = store.GetWorkExecutionPolicy(projectId, threadId);
                return new
                {
                    projectId,
                    threadId,
                    policy = WorkAgentFormatters.FormatExecutionPolicy(policy)
                };
            }

            case "set":
            {
                string rawPolicy = args.RequireNonEmpty("policy");
                store.SetWorkExecutionPolicy(projectId, rawPolicy, threadId);
                var updated = store.GetWorkExecutionPolicy(projectId, threadId);
                return new
                {
                    projectId,
                    threadId,
                    policy = WorkAgentFormatters.FormatExecutionPolicy(updated)
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-policy action '{action}'. Expected 'get' or 'set'.");
        }
    }

    private static async Task<object> HandleWorkPromptAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? threadId = args.Get("thread-id");
        string? taskId = args.Get("task-id");
        string? connectionId = args.Get("connection-id", "connection");
        string? model = args.Get("model");
        WorkExecutionPolicy? policy = args.Has("policy")
            ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
            : null;
        string? prompt = args.Get("prompt");
        bool approvePlan = args.GetBool("approve-plan", defaultValue: false);
        bool resume = args.GetBool("resume", defaultValue: false);
        bool waitForLiveApproval = args.GetBool("wait-for-live-approval", defaultValue: false);
        string? inlineDecision = args.Get("inline-decision", "decision");
        string? codexExe = args.Get("codex-exe", "exe");
        IReadOnlyList<string>? codexArgs = args.Has("codex-args-json", "codex-args")
            ? ParseJsonStringArray(args.Get("codex-args-json", "codex-args"), "codex-args-json")
            : null;

        IReadOnlyList<ChatAttachment>? inlineAttachments = await ParseCliAttachmentPathsAsync(
            args.Get("attachment-paths", "attachment-path"),
            cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string>? assetIds = args.Has("asset-ids", "asset-id")
            ? ParseFlexibleStringList(args.Get("asset-ids", "asset-id"), "asset-ids")
            : null;
        IReadOnlyList<string>? libraryItemIds = args.Has("library-item-ids", "library-item-id")
            ? ParseFlexibleStringList(args.Get("library-item-ids", "library-item-id"), "library-item-ids")
            : null;
        string? targetArtifactId = args.Get("target-artifact-id", "artifact-id");
        string? selectionAnchor = args.Get("selection-anchor");
        string? selectedText = args.Get("selected-text");

        string? effectiveConnectionId = !string.IsNullOrWhiteSpace(connectionId)
            ? connectionId
            : ((resume || approvePlan || !string.IsNullOrWhiteSpace(inlineDecision)) ? null : "local");

        var workRequest = new WorkPromptRequest(
            ProjectId: projectId,
            Prompt: prompt,
            ThreadId: threadId,
            TaskId: taskId,
            ConnectionId: effectiveConnectionId,
            Model: model,
            Policy: policy,
            ApprovePlan: approvePlan,
            Resume: resume,
            InlineDecision: inlineDecision,
            Attachments: inlineAttachments,
            AssetIds: assetIds,
            LibraryItemIds: libraryItemIds,
            TargetArtifactId: targetArtifactId,
            SelectionAnchor: selectionAnchor,
            SelectedText: selectedText,
            WaitForLiveApproval: waitForLiveApproval);

        WorkPromptRunResult res;
        if (!string.IsNullOrWhiteSpace(codexExe))
        {
            await using var customRunner = new WorkAgentRunner(
                store: session.GetWorkspaceStore(),
                chatStore: session.GetChatStore(),
                coordinator: session.GetWorkCoordinator(),
                httpClient: session.OriginBoundHttp,
                readApiKey: connId => session.Vault.ReadKey(connId),
                customCodexExecutablePath: codexExe,
                customCodexArguments: codexArgs,
                documentWorker: session.GetDocumentWorker(),
                connectorRuntime: session.GetConnectorRuntime());

            res = await customRunner.RunPromptAsync(
                workRequest,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var runner = session.GetWorkAgentRunner();
            res = await runner.RunPromptAsync(
                workRequest,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var store = session.GetWorkspaceStore();
        var project = store.RequireProject(res.ProjectId);
        foreach (var sc in res.Task.StagedChanges)
        {
            if (sc.Status == WorkStagedChangeStatus.Committed)
                InvalidateWorkPreviewPaths(session, store, sc.TargetPath, sc.CommittedAssetId);
        }

        var pendingDtos = res.PendingApprovals
            .Select(a => FormatAttentionApprovalDto(project, a))
            .ToArray();
        var cardDtos = (res.ArtifactCards ?? [])
            .Select(FormatConversationArtifactCardDto)
            .ToArray();

        return new
        {
            projectId = res.ProjectId,
            threadId = res.ThreadId,
            taskId = res.TaskId,
            taskStatus = WorkFormatters.FormatTaskStatus(res.TaskStatus),
            policy = WorkAgentFormatters.FormatExecutionPolicy(res.Policy),
            rootAgentRunId = res.RootAgentRunId,
            turnId = res.TurnId,
            assistantText = res.AssistantText,
            steps = res.Task.Steps.Select(FormatWorkStepDto).ToArray(),
            activitiesCount = res.Activities.Count,
            subagentsCount = res.Subagents.Count,
            touchedFilesCount = res.ChangesSummary.TouchedFilesCount,
            totalLinesAdded = res.ChangesSummary.TotalLinesAdded,
            totalLinesRemoved = res.ChangesSummary.TotalLinesRemoved,
            pendingApprovals = pendingDtos,
            artifactCards = cardDtos,
            inputTokens = res.Usage?.InputTokens,
            outputTokens = res.Usage?.OutputTokens
        };
    }

    private static object HandleWorkStream(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? requestedTaskId = args.Get("task-id");
        string? requestedThreadId = args.Get("thread-id");

        var store = session.GetWorkspaceStore();
        var project = store.RequireProject(projectId);
        _ = session.GetWorkAgentRunner(); // Reconciles any orphaned 'running' runs from prior crashed processes
        ValidateOptionalThreadExists(session, store, project.Id, requestedThreadId);
        var coordinator = session.GetWorkCoordinator();

        WorkTask? task = null;
        if (!string.IsNullOrWhiteSpace(requestedTaskId))
        {
            task = store.RequireWorkTask(requestedTaskId);
            if (!string.Equals(task.ProjectId, project.Id, StringComparison.Ordinal))
                throw new CliCommandException("invalid_argument", $"Task '{task.Id}' does not belong to project '{project.Id}'.");
        }
        else
        {
            task = store.ListWorkTasks(project.Id, requestedThreadId).FirstOrDefault();
        }

        string? effectiveThreadId = !string.IsNullOrWhiteSpace(requestedThreadId)
            ? requestedThreadId.Trim()
            : (task?.ThreadId ?? store.ListProjectThreadIds(project.Id).FirstOrDefault());

        var policy = store.GetWorkExecutionPolicy(project.Id, effectiveThreadId);

        object planBanner = task is not null
            ? new
            {
                taskId = (string?)task.Id,
                title = task.Title,
                status = WorkFormatters.FormatTaskStatus(task.Status),
                steps = task.Steps.Select(FormatWorkStepDto).ToArray()
            }
            : new
            {
                taskId = (string?)null,
                title = "",
                status = "idle",
                steps = Array.Empty<object>()
            };

        object[] turns = [];
        if (!string.IsNullOrWhiteSpace(effectiveThreadId))
        {
            var chatStore = session.GetChatStore();
            if (chatStore.ListThreads().Any(t => string.Equals(t.Id, effectiveThreadId, StringComparison.Ordinal)))
            {
                turns = chatStore.GetTurns(effectiveThreadId)
                    .Select(static t => (object)new
                    {
                        id = t.Id,
                        turnId = t.Id,
                        role = t.Role,
                        text = t.Text,
                        connectionId = t.ConnectionId,
                        model = t.Model,
                        provider = t.Provider,
                        status = t.Status,
                        inputTokens = t.Usage?.InputTokens,
                        outputTokens = t.Usage?.OutputTokens
                    })
                    .ToArray();
            }
        }

        var activities = store.ListWorkActivityItems(
                projectId: project.Id,
                taskId: task?.Id ?? requestedTaskId,
                threadId: task is not null ? null : effectiveThreadId)
            .Select(FormatWorkActivityItemDto)
            .ToArray();

        var summary = !string.IsNullOrWhiteSpace(project.RootPath)
            ? coordinator.FileTools.GetProjectChangesSummary(project.Id, task?.Id ?? requestedTaskId)
            : new WorkChangesSummary(project.Id, WorkDiffPresentationKind.Coding, 0, 0, 0, []);

        var mergedCards = new List<ConversationArtifactCard>();
        var seenCardIds = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(effectiveThreadId))
        {
            foreach (var c in store.ListConversationArtifactCards(threadId: effectiveThreadId, projectId: project.Id))
            {
                if (seenCardIds.Add(c.Id))
                    mergedCards.Add(c);
            }
        }
        string? effectiveTaskId = task?.Id ?? requestedTaskId;
        if (!string.IsNullOrWhiteSpace(effectiveTaskId))
        {
            foreach (var c in store.ListConversationArtifactCards(projectId: project.Id, taskId: effectiveTaskId))
            {
                if (seenCardIds.Add(c.Id))
                    mergedCards.Add(c);
            }
        }
        if (mergedCards.Count == 0)
        {
            foreach (var c in store.ListConversationArtifactCards(projectId: project.Id))
            {
                if (seenCardIds.Add(c.Id))
                    mergedCards.Add(c);
            }
        }
        var artifactCards = mergedCards.Select(FormatConversationArtifactCardDto).ToArray();

        return new
        {
            projectId = project.Id,
            threadId = effectiveThreadId,
            taskId = task?.Id,
            policy = WorkAgentFormatters.FormatExecutionPolicy(policy),
            planBanner,
            turns,
            activities,
            artifactCards,
            changesSummary = new
            {
                touchedFilesCount = summary.TouchedFilesCount,
                totalLinesAdded = summary.TotalLinesAdded,
                totalLinesRemoved = summary.TotalLinesRemoved,
                projectKind = WorkAgentFormatters.FormatDiffPresentationKind(summary.ProjectKind)
            }
        };
    }

    private static async Task<object> HandleWorkAgentsAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? taskId = args.Get("task-id");
        string action = NormalizeKey(args.Get("action") ?? "list");

        var store = session.GetWorkspaceStore();
        var project = store.RequireProject(projectId);
        _ = session.GetWorkAgentRunner(); // Reconciles any orphaned 'running' runs from prior crashed processes

        switch (action)
        {
            case "list":
            {
                var allProjectRuns = store.ListWorkAgentRuns(project.Id);
                var filtered = string.IsNullOrWhiteSpace(taskId)
                    ? allProjectRuns
                    : store.ListWorkAgentRuns(project.Id, taskId);
                var dtos = filtered
                    .Select(r => FormatWorkAgentRunDto(r, allProjectRuns))
                    .ToArray();
                return new
                {
                    projectId = project.Id,
                    taskId,
                    agents = dtos
                };
            }

            case "inspect":
            {
                string agentRunId = args.RequireNonEmpty("agent-run-id", "id");
                var run = store.GetWorkAgentRun(agentRunId)
                    ?? throw new WorkspaceNotFoundException("agent_run_not_found", $"Agent run '{agentRunId}' was not found.");
                if (!string.Equals(run.ProjectId, project.Id, StringComparison.Ordinal))
                    throw new WorkspaceNotFoundException("agent_run_not_found", $"Agent run '{agentRunId}' was not found in project '{project.Id}'.");

                var allRuns = store.ListWorkAgentRuns(project.Id);
                var dto = FormatWorkAgentRunDto(run, allRuns);
                return new
                {
                    projectId = project.Id,
                    agentRunId = run.Id,
                    agent = dto,
                    agents = new[] { dto }
                };
            }

            case "delegate":
            {
                string? parentAgentRunId = args.Get("parent-agent-run-id");
                string role = args.Has("role", "role-name")
                    ? args.RequireNonEmpty("role", "role-name")
                    : "Specialist";
                string objective = args.RequireNonEmpty("objective", "prompt");
                string? connectionId = args.Get("connection-id", "connection");
                string? model = args.Get("model");
                WorkExecutionPolicy? policy = args.Has("policy")
                    ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
                    : null;
                int simulateDurationMs = args.GetOptionalInt32("simulate-duration-ms") ?? 0;
                if (simulateDurationMs < 0)
                    throw new CliCommandException("invalid_argument", "Option '--simulate-duration-ms' cannot be negative.");

                bool waitFlagValue = args.Has("wait") ? args.GetBool("wait", defaultValue: true) : true;
                bool explicitNonBlocking =
                    args.GetBool("async", defaultValue: false) ||
                    args.GetBool("background", defaultValue: false) ||
                    args.GetBool("no-wait", defaultValue: false) ||
                    !waitFlagValue;
                bool batchDefaultNonBlocking =
                    session.IsBatchSession &&
                    simulateDurationMs > 0 &&
                    !(args.Has("wait") && waitFlagValue);

                var subReq = new WorkSubagentRequest(
                    ProjectId: project.Id,
                    TaskId: taskId,
                    ThreadId: args.Get("thread-id"),
                    ParentAgentRunId: parentAgentRunId,
                    RoleName: role,
                    Objective: objective,
                    ConnectionId: connectionId,
                    Model: model,
                    Policy: policy,
                    SimulateDurationMs: simulateDurationMs);

                var runner = session.GetWorkAgentRunner();

                if (explicitNonBlocking || batchDefaultNonBlocking)
                {
                    var started = runner.StartSubagentInBackground(subReq);
                    var allRuns = store.ListWorkAgentRuns(project.Id);
                    var dto = FormatWorkAgentRunDto(started, allRuns);
                    return new
                    {
                        projectId = project.Id,
                        agentRunId = started.Id,
                        status = WorkAgentFormatters.FormatAgentRunStatus(started.Status),
                        agent = dto,
                        agents = new[] { dto }
                    };
                }

                if (!session.IsBatchSession && simulateDurationMs > 0)
                {
                    // Single-command mode with --simulate-duration-ms: release workspace.db.lock between ticks
                    // so a concurrent CLI stop/list process can open the profile and stop this agent run.
                    var immediateReq = subReq with { SimulateDurationMs = 0 };
                    var started = await runner.DelegateSubagentAsync(immediateReq, cancellationToken).ConfigureAwait(false);
                    long startedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    started = store.UpsertWorkAgentRun(started with
                    {
                        Status = WorkAgentRunStatus.Running,
                        CompletedUtc = null,
                        UpdatedUtc = startedMs
                    });
                    string runId = started.Id;
                    string pid = project.Id;

                    await session.ReleaseStoresAsync().ConfigureAwait(false);

                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    bool externallyStopped = false;
                    while (sw.ElapsedMilliseconds < simulateDurationMs)
                    {
                        int remaining = (int)Math.Max(1, simulateDurationMs - sw.ElapsedMilliseconds);
                        await Task.Delay(Math.Min(75, remaining), cancellationToken).ConfigureAwait(false);

                        if (TryPollAgentStoppedCrossProcess(session.ProfileDirectory, runId))
                        {
                            externallyStopped = true;
                            break;
                        }
                    }

                    var reopenedStore = await AcquireWorkspaceStoreWithRetryAsync(session, cancellationToken).ConfigureAwait(false);
                    var finalRec = reopenedStore.GetWorkAgentRun(runId) ?? started;
                    if (!externallyStopped && finalRec.Status == WorkAgentRunStatus.Running)
                    {
                        long endUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        finalRec = reopenedStore.UpsertWorkAgentRun(finalRec with
                        {
                            Status = WorkAgentRunStatus.Completed,
                            CompletedUtc = endUtc,
                            UpdatedUtc = endUtc
                        });
                    }

                    var allRuns = reopenedStore.ListWorkAgentRuns(pid);
                    var dto = FormatWorkAgentRunDto(finalRec, allRuns);
                    return new
                    {
                        projectId = pid,
                        agentRunId = finalRec.Id,
                        status = WorkAgentFormatters.FormatAgentRunStatus(finalRec.Status),
                        agent = dto,
                        agents = new[] { dto }
                    };
                }

                var completed = await runner.DelegateSubagentAsync(subReq, cancellationToken).ConfigureAwait(false);
                var allAfter = store.ListWorkAgentRuns(project.Id);
                var completedDto = FormatWorkAgentRunDto(completed, allAfter);
                return new
                {
                    projectId = project.Id,
                    agentRunId = completed.Id,
                    status = WorkAgentFormatters.FormatAgentRunStatus(completed.Status),
                    agent = completedDto,
                    agents = new[] { completedDto }
                };
            }

            case "stop":
            {
                string agentRunId = args.RequireNonEmpty("agent-run-id", "id");
                var existing = store.GetWorkAgentRun(agentRunId)
                    ?? throw new WorkspaceNotFoundException("agent_run_not_found", $"Agent run '{agentRunId}' was not found.");
                if (!string.Equals(existing.ProjectId, project.Id, StringComparison.Ordinal))
                    throw new WorkspaceNotFoundException("agent_run_not_found", $"Agent run '{agentRunId}' was not found in project '{project.Id}'.");

                var runner = session.GetWorkAgentRunner();
                var (_, stoppedTarget, stoppedDescendantIds) = await runner
                    .StopAgentRunDetailedAsync(existing.Id)
                    .ConfigureAwait(false);

                return new
                {
                    projectId = project.Id,
                    agentRunId = stoppedTarget.Id,
                    status = "stopped",
                    stoppedDescendantIds
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-agents action '{action}'. Expected 'list', 'inspect', 'delegate', or 'stop'.");
        }
    }

    private static bool TryPollAgentStoppedCrossProcess(string profileDir, string agentRunId)
    {
        try
        {
            using var tempStore = new WorkspaceStore(profileDir);
            var rec = tempStore.GetWorkAgentRun(agentRunId);
            return rec is { Status: WorkAgentRunStatus.Stopped };
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task<WorkspaceStore> AcquireWorkspaceStoreWithRetryAsync(
        CliSessionContext session,
        CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 25; attempt++)
        {
            try
            {
                return session.GetWorkspaceStore();
            }
            catch (CliCommandException ex) when (ex.ErrorCode == "profile_locked" && attempt < 24)
            {
                await Task.Delay(30, cancellationToken).ConfigureAwait(false);
            }
        }

        return session.GetWorkspaceStore();
    }

    private static object HandleWorkTree(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? taskId = args.Get("task-id");
        string action = NormalizeKey(args.Get("action") ?? "tree");
        var coordinator = session.GetWorkCoordinator();

        switch (action)
        {
            case "tree":
            {
                string? relPath = args.Get("relative-path", "path");
                string? filter = args.Get("filter", "query");
                int maxDepth = args.GetOptionalInt32("max-depth") ?? 6;
                var tree = coordinator.FileTools.BuildProjectTree(projectId, taskId, relPath, filter, maxDepth);
                return new
                {
                    projectId = tree.ProjectId,
                    rootPath = tree.RootPath,
                    nodes = tree.Nodes.Select(FormatWorkTreeNodeDto).ToArray()
                };
            }

            case "preview":
            {
                string relPath = args.RequireNonEmpty("relative-path", "path");
                int maxBytes = args.GetOptionalInt32("max-bytes") ?? WorkFileTools.DefaultMaxReadBytes;
                var preview = coordinator.FileTools.PreviewProjectFile(projectId, relPath, maxBytes);
                return new
                {
                    projectId,
                    relativePath = preview.RelativePath,
                    previewKind = preview.PreviewKind,
                    textPreview = preview.TextPreview,
                    byteLength = preview.ByteLength,
                    sha256 = preview.Sha256,
                    isTruncated = preview.IsTruncated,
                    mediaType = preview.MediaType
                };
            }

            case "mention":
            {
                string relPath = args.RequireNonEmpty("relative-path", "path");
                string draft = args.Get("draft") ?? "";
                int caret = args.GetOptionalInt32("caret", "caret-index") ?? draft.Length;
                var (mentionToken, updatedDraft, newCaretIndex) = coordinator.FileTools.InsertProjectMention(
                    projectId, relPath, draft, caret);
                return new
                {
                    projectId,
                    relativePath = mentionToken.StartsWith('@') ? mentionToken[1..] : relPath,
                    mentionToken,
                    updatedDraft,
                    newCaretIndex
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-tree action '{action}'. Expected 'tree', 'preview', or 'mention'.");
        }
    }

    private static object HandleWorkChanges(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? taskId = args.Get("task-id");
        string action = NormalizeKey(args.Get("action") ?? "list");
        string? grantId = args.Get("grant-id");

        var store = session.GetWorkspaceStore();
        var project = store.RequireProject(projectId);
        var coordinator = session.GetWorkCoordinator();

        switch (action)
        {
            case "list":
            {
                var summary = coordinator.FileTools.GetProjectChangesSummary(project.Id, taskId);
                return FormatWorkChangesSummaryDto(summary);
            }

            case "apply":
            {
                string changeId = ResolveChangeIdForAction(store, project, taskId, args, preferStaged: true);
                var sc = store.RequireWorkStagedChange(changeId);
                string? autoCreatedGrantId = null;
                try
                {
                    string? effectiveGrantId = grantId;
                    if (string.IsNullOrWhiteSpace(effectiveGrantId))
                    {
                        var (ensuredGrantId, createdAutoOnceGrant) = EnsureUserApplyGrantIfNotDenied(
                            coordinator.FileTools,
                            project.Id,
                            sc);
                        effectiveGrantId = ensuredGrantId;
                        if (createdAutoOnceGrant)
                            autoCreatedGrantId = ensuredGrantId;
                    }

                    var res = coordinator.FileTools.ApplyStagedChangeById(project.Id, sc.Id, effectiveGrantId, throwOnError: true);
                    var afterSc = store.RequireWorkStagedChange(sc.Id);
                    InvalidateWorkPreviewPaths(session, store, afterSc.TargetPath, afterSc.CommittedAssetId);
                    var summary = res.Summary ?? coordinator.FileTools.GetProjectChangesSummary(project.Id, taskId);
                    return FormatWorkChangesSummaryDto(summary);
                }
                finally
                {
                    RevokeUnconsumedAutoGrantBestEffort(store, coordinator.FileTools, autoCreatedGrantId);
                }
            }

            case "revert":
            {
                string changeId = ResolveChangeIdForAction(store, project, taskId, args, preferStaged: false);
                var sc = store.RequireWorkStagedChange(changeId);
                var res = coordinator.FileTools.RevertChangeById(project.Id, sc.Id, throwOnError: true);
                InvalidateWorkPreviewPaths(session, store, sc.TargetPath, sc.CommittedAssetId);
                var summary = res.Summary ?? coordinator.FileTools.GetProjectChangesSummary(project.Id, taskId);
                return FormatWorkChangesSummaryDto(summary);
            }

            case "applyall":
            {
                var autoCreatedGrantIds = new List<string>();
                try
                {
                    if (string.IsNullOrWhiteSpace(grantId))
                    {
                        foreach (var pending in store.ListWorkStagedChanges(project.Id, taskId)
                            .Where(static c => c.Status == WorkStagedChangeStatus.Staged))
                        {
                            var (ensuredGrantId, createdAutoOnceGrant) = EnsureUserApplyGrantIfNotDenied(
                                coordinator.FileTools,
                                project.Id,
                                pending);
                            if (createdAutoOnceGrant && !string.IsNullOrWhiteSpace(ensuredGrantId))
                                autoCreatedGrantIds.Add(ensuredGrantId);
                        }
                    }

                    var batch = coordinator.FileTools.ApplyAllStagedChanges(project.Id, taskId, grantId);
                    foreach (var sc in store.ListWorkStagedChanges(project.Id, taskId).Where(static c => c.Status == WorkStagedChangeStatus.Committed))
                    {
                        InvalidateWorkPreviewPaths(session, store, sc.TargetPath, sc.CommittedAssetId);
                    }

                    return FormatWorkChangesSummaryDto(batch.Summary);
                }
                finally
                {
                    foreach (var autoGrantId in autoCreatedGrantIds)
                    {
                        RevokeUnconsumedAutoGrantBestEffort(store, coordinator.FileTools, autoGrantId);
                    }
                }
            }

            case "revertall":
            {
                var prior = store.ListWorkStagedChanges(project.Id, taskId).ToList();
                var batch = coordinator.FileTools.RevertAllChanges(project.Id, taskId);
                foreach (var sc in prior)
                {
                    InvalidateWorkPreviewPaths(session, store, sc.TargetPath, sc.CommittedAssetId);
                }

                return FormatWorkChangesSummaryDto(batch.Summary);
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-changes action '{action}'. Expected 'list', 'apply', 'revert', 'apply-all', or 'revert-all'.");
        }
    }

    private static string ResolveChangeIdForAction(
        WorkspaceStore store,
        WorkspaceProject project,
        string? taskId,
        CliArgBag args,
        bool preferStaged)
    {
        if (args.Has("change-id", "staged-change-id", "staged-id", "id"))
            return args.RequireNonEmpty("change-id", "staged-change-id", "staged-id", "id");

        string relPath = args.RequireNonEmpty("relative-path", "path");
        var (root, resolved) = WorkFileTools.ResolveWorkScopedPath(project.RootPath, relPath, allowRootItself: false);
        string normRel = ScopedFileExplorer.ToNormalizedRelativePath(root, resolved);

        var candidates = store.ListWorkStagedChanges(project.Id, taskId)
            .Where(c => string.Equals(c.RelativePath.Replace('\\', '/'), normRel, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var match = preferStaged
            ? candidates.LastOrDefault(static c => c.Status == WorkStagedChangeStatus.Staged)
            : (candidates.LastOrDefault(static c => c.Status == WorkStagedChangeStatus.Staged)
               ?? candidates.LastOrDefault(static c => c.Status == WorkStagedChangeStatus.Committed));

        if (match is null)
        {
            throw new WorkspaceNotFoundException(
                "staged_change_not_found",
                $"No matching {(preferStaged ? "staged" : "active")} change was found for '{normRel}'.");
        }

        return match.Id;
    }

    private static (string? GrantId, bool CreatedAutoOnceGrant) EnsureUserApplyGrantIfNotDenied(
        WorkFileTools fileTools,
        string projectId,
        WorkStagedChange sc)
    {
        if (sc.Status != WorkStagedChangeStatus.Staged ||
            !string.Equals(sc.ProjectId, projectId, StringComparison.Ordinal))
        {
            return (null, false);
        }

        var check = fileTools.CheckGrant(
            projectId: projectId,
            capability: WorkCapability.Write,
            targetPath: sc.RelativePath,
            operationId: sc.OperationId,
            taskId: sc.TaskId,
            stepId: sc.StepId);

        if (check.Grant?.Decision == WorkGrantDecision.Deny)
            return (null, false); // Let CommitStagedChange enforce permission_denied

        if (check.Allowed && check.Grant is not null)
            return (check.Grant.Id, false);

        var created = fileTools.RecordGrant(
            projectId: projectId,
            capability: WorkCapability.Write,
            scopeKind: WorkGrantScopeKind.Once,
            decision: WorkGrantDecision.Allow,
            scopePath: sc.RelativePath,
            operationId: sc.OperationId,
            taskId: sc.TaskId,
            stepId: sc.StepId,
            reason: "Applied staged change via work-changes");
        return (created.Id, true);
    }

    private static void RevokeUnconsumedAutoGrantBestEffort(
        WorkspaceStore store,
        WorkFileTools fileTools,
        string? grantId)
    {
        if (string.IsNullOrWhiteSpace(grantId))
            return;

        try
        {
            if (store.GetWorkGrant(grantId) is { Consumed: false, Revoked: false })
            {
                _ = fileTools.RevokeGrant(grantId);
            }
        }
        catch
        {
            // Best-effort cleanup; never mask the primary apply exception.
        }
    }

    private static object HandleWorkRevisionDiff(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string relativePath = args.RequireNonEmpty("relative-path", "path");
        string action = NormalizeKey(args.Get("action") ?? "diff");
        if (action is not ("diff" or "revisions"))
            throw new CliCommandException("invalid_argument", $"Unsupported work-revision-diff action '{action}'. Expected 'diff' or 'revisions'.");

        string left = args.Get("left") ?? (action == "revisions" ? "disk" : "baseline");
        string right = args.Get("right") ?? "disk";
        var layout = WorkAgentFormatters.ParseDiffLayoutKind(args.Get("layout"));
        var presOverride = WorkAgentFormatters.ParseOptionalDiffPresentationKind(args.Get("presentation"));

        var coordinator = session.GetWorkCoordinator();
        var diff = coordinator.FileTools.CompareFileRevisions(
            projectId: projectId,
            relativePath: relativePath,
            leftSpec: left,
            rightSpec: right,
            presentationOverride: presOverride,
            layout: layout);

        return new
        {
            projectId,
            relativePath = diff.RelativePath,
            presentationKind = WorkAgentFormatters.FormatDiffPresentationKind(diff.PresentationKind),
            layout = WorkAgentFormatters.FormatDiffLayoutKind(diff.Layout),
            leftLabel = diff.LeftLabel,
            rightLabel = diff.RightLabel,
            leftRevisionNumber = diff.LeftRevisionNumber,
            rightRevisionNumber = diff.RightRevisionNumber,
            leftSha256 = diff.LeftSha256,
            rightSha256 = diff.RightSha256,
            linesAdded = diff.LinesAdded,
            linesRemoved = diff.LinesRemoved,
            unifiedDiffText = diff.UnifiedDiffText,
            sideBySideRows = diff.SideBySideRows.Select(static r => new
            {
                leftLineNumber = r.LeftLineNumber,
                leftText = r.LeftText,
                rightLineNumber = r.RightLineNumber,
                rightText = r.RightText,
                kind = WorkAgentFormatters.FormatDiffLineKind(r.Kind)
            }).ToArray(),
            documentReadableDiffText = diff.DocumentReadableDiffText,
            revisions = diff.Revisions.Select(static rev => new
            {
                revisionNumber = rev.RevisionNumber,
                sha256 = rev.Sha256,
                byteLength = rev.ByteLength,
                hasSnapshot = rev.HasSnapshot
            }).ToArray()
        };
    }

    private static async Task<object> HandleWorkTerminalAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? taskId = args.Get("task-id");
        string action = NormalizeKey(args.Get("action") ?? "status");

        var store = session.GetWorkspaceStore();
        var project = store.RequireProject(projectId);
        var runner = session.GetWorkAgentRunner();
        var coordinator = session.GetWorkCoordinator();

        switch (action)
        {
            case "status":
            {
                IReadOnlyList<WorkCommandRun> runs;
                if (args.Has("command-run-id", "id"))
                {
                    string cmdId = args.RequireNonEmpty("command-run-id", "id");
                    var single = store.RequireWorkCommandRun(cmdId);
                    if (!string.Equals(single.ProjectId, project.Id, StringComparison.Ordinal))
                        throw new WorkspaceNotFoundException("command_run_not_found", $"Command run '{cmdId}' was not found in project '{project.Id}'.");
                    runs = [single];
                }
                else
                {
                    runs = store.ListWorkCommandRuns(project.Id, taskId);
                }

                var cmdDtos = runs
                    .Select(r => FormatTerminalCommandDto(coordinator.CommandRunner, r))
                    .ToArray();
                int pendingCount = CollectPendingApprovals(store, project.Id, taskId).Count;

                return new
                {
                    projectId = project.Id,
                    commands = cmdDtos,
                    pendingApprovalsCount = pendingCount
                };
            }

            case "stop":
            {
                string cmdId = args.RequireNonEmpty("command-run-id", "id");
                var existing = store.RequireWorkCommandRun(cmdId);
                if (!string.Equals(existing.ProjectId, project.Id, StringComparison.Ordinal))
                    throw new WorkspaceNotFoundException("command_run_not_found", $"Command run '{cmdId}' was not found in project '{project.Id}'.");

                var (stoppedRun, stoppedProcess) = await runner
                    .StopCommandRunWithCrossProcessFallbackAsync(existing.CommandRunId, cancellationToken)
                    .ConfigureAwait(false);
                var dto = FormatTerminalCommandDto(coordinator.CommandRunner, stoppedRun);
                int pendingCount = CollectPendingApprovals(store, project.Id, taskId).Count;

                return new
                {
                    projectId = project.Id,
                    commandRunId = stoppedRun.CommandRunId,
                    status = "stopped",
                    stoppedProcess,
                    commands = new[] { dto },
                    pendingApprovalsCount = pendingCount
                };
            }

            case "attention":
            {
                var pending = CollectPendingApprovals(store, project.Id, taskId);
                var items = pending
                    .Select(a => FormatAttentionApprovalDto(project, a))
                    .ToArray();
                return new
                {
                    projectId = project.Id,
                    pendingApprovalsCount = items.Length,
                    pendingApprovals = items
                };
            }

            case "resolveapproval" or "resolve" or "decide":
            {
                string approvalId = args.RequireNonEmpty("approval-id", "id");
                string decision = args.RequireNonEmpty("decision");
                var (resolved, normalizedDecision, grantId) = runner.ResolveApprovalWithGrant(project.Id, approvalId, decision);
                return new
                {
                    projectId = project.Id,
                    approvalId = resolved.Id,
                    decision = normalizedDecision,
                    status = "resolved",
                    grantId
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported work-terminal action '{action}'. Expected 'status', 'stop', 'attention', or 'resolve-approval'.");
        }
    }

    private static List<WorkApprovalRecord> CollectPendingApprovals(
        WorkspaceStore store,
        string projectId,
        string? taskId)
    {
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var task = store.RequireWorkTask(taskId);
            if (!string.Equals(task.ProjectId, projectId, StringComparison.Ordinal))
                throw new CliCommandException("invalid_argument", $"Task '{task.Id}' does not belong to project '{projectId}'.");
            return store.ListWorkApprovals(task.Id)
                .Where(static a => a.Status == WorkApprovalStatus.Pending)
                .ToList();
        }

        var list = new List<WorkApprovalRecord>();
        foreach (var task in store.ListWorkTasks(projectId))
        {
            foreach (var app in task.Approvals)
            {
                if (app.Status == WorkApprovalStatus.Pending)
                    list.Add(app);
            }
        }

        return list;
    }

    private static object FormatAttentionApprovalDto(WorkspaceProject project, WorkApprovalRecord a)
    {
        string kind = WorkAgentRunner.FormatCliApprovalKind(a);
        string? targetPath = a.GrantRoot;
        if (!string.IsNullOrWhiteSpace(targetPath) && !string.IsNullOrWhiteSpace(project.RootPath) && targetPath != ".")
        {
            try
            {
                var (root, resolved) = WorkFileTools.ResolveWorkScopedPath(project.RootPath, targetPath, allowRootItself: true);
                targetPath = ScopedFileExplorer.ToNormalizedRelativePath(root, resolved);
            }
            catch
            {
            }
        }

        return new
        {
            id = a.Id,
            approvalId = a.Id,
            kind,
            status = WorkFormatters.FormatApprovalStatus(a.Status),
            targetPath,
            command = a.Command,
            reason = a.Reason,
            taskId = a.TaskId,
            stepId = a.StepId
        };
    }

    private static object FormatWorkActivityItemDto(WorkActivityItemRecord a) => new
    {
        id = a.Id,
        kind = WorkAgentFormatters.FormatActivityKind(a.Kind),
        title = a.Title,
        summary = a.Summary,
        bodyText = a.BodyText,
        targetPath = a.TargetPath,
        linesAdded = a.LinesAdded,
        linesRemoved = a.LinesRemoved,
        status = a.Status,
        isCollapsedByDefault = a.IsCollapsedByDefault,
        agentRunId = a.AgentRunId,
        stagedChangeId = a.StagedChangeId,
        commandRunId = a.CommandRunId,
        approvalId = a.ApprovalId
    };

    private static object FormatWorkAgentRunDto(
        WorkAgentRunRecord r,
        IReadOnlyList<WorkAgentRunRecord> allProjectRuns)
    {
        string[] childrenIds = allProjectRuns
            .Where(c => string.Equals(c.ParentAgentRunId, r.Id, StringComparison.Ordinal))
            .Select(static c => c.Id)
            .ToArray();

        return new
        {
            id = r.Id,
            agentRunId = r.Id,
            parentAgentRunId = r.ParentAgentRunId,
            taskId = r.TaskId,
            threadId = r.ThreadId,
            roleName = r.RoleName,
            objective = r.Objective,
            provider = r.Provider,
            connectionId = r.ConnectionId,
            model = r.Model,
            policy = WorkAgentFormatters.FormatExecutionPolicy(r.Policy),
            status = WorkAgentFormatters.FormatAgentRunStatus(r.Status),
            reasoningTrace = r.ReasoningTrace,
            toolOutputSummary = r.ToolOutputSummary,
            inputTokens = r.InputTokens,
            outputTokens = r.OutputTokens,
            totalTokens = r.TotalTokens,
            errorCode = r.ErrorCode,
            startedUtc = r.StartedUtc,
            completedUtc = r.CompletedUtc,
            childrenIds
        };
    }

    private static object FormatWorkTreeNodeDto(WorkProjectTreeNode n) => new
    {
        name = n.Name,
        relativePath = n.RelativePath,
        isDirectory = n.IsDirectory,
        wasRead = n.WasRead,
        changeState = n.ChangeState,
        linesAdded = n.LinesAdded,
        linesRemoved = n.LinesRemoved,
        byteLength = n.ByteLength,
        children = n.Children.Select(FormatWorkTreeNodeDto).ToArray()
    };

    private static object FormatWorkChangesSummaryDto(WorkChangesSummary summary) => new
    {
        projectId = summary.ProjectId,
        projectKind = WorkAgentFormatters.FormatDiffPresentationKind(summary.ProjectKind),
        touchedFilesCount = summary.TouchedFilesCount,
        totalLinesAdded = summary.TotalLinesAdded,
        totalLinesRemoved = summary.TotalLinesRemoved,
        changes = summary.Changes.Select(static c => new
        {
            changeId = c.ChangeId,
            relativePath = c.RelativePath,
            status = c.Status,
            changeKind = c.ChangeKind,
            linesAdded = c.LinesAdded,
            linesRemoved = c.LinesRemoved,
            sourceRevisionNumber = c.SourceRevisionNumber,
            committedRevisionNumber = c.CommittedRevisionNumber
        }).ToArray()
    };

    private static object FormatTerminalCommandDto(WorkCommandRunner commandRunner, WorkCommandRun r)
    {
        var snap = commandRunner.GetLiveCommandSnapshot(r.CommandRunId);
        WorkCommandStatus rawStatus = snap?.Status ?? r.Status;
        string wireStatus = rawStatus switch
        {
            WorkCommandStatus.Previewed => "previewed",
            WorkCommandStatus.Running => "running",
            WorkCommandStatus.Completed => "completed",
            WorkCommandStatus.Failed => "failed",
            WorkCommandStatus.TimedOut => "timed_out",
            WorkCommandStatus.Cancelled => "stopped",
            WorkCommandStatus.Denied => "denied",
            WorkCommandStatus.Interrupted => "interrupted",
            _ => WorkFormatters.FormatCommandStatus(rawStatus)
        };

        return new
        {
            commandRunId = r.CommandRunId,
            id = r.CommandRunId,
            executable = r.Executable,
            commandDisplay = r.CommandDisplay,
            workingDirectory = r.WorkingDirectory,
            status = wireStatus,
            pid = snap?.Pid ?? r.Pid,
            exitCode = snap?.ExitCode ?? r.ExitCode,
            stdoutText = snap?.StdoutText ?? r.Stdout,
            stderrText = snap?.StderrText ?? r.Stderr,
            stdoutTruncated = snap?.StdoutTruncated ?? false,
            stderrTruncated = snap?.StderrTruncated ?? false,
            outputTruncated = snap?.OutputTruncated ?? r.OutputTruncated
        };
    }
}
