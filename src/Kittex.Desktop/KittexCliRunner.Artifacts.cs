using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Kittex.Core;

namespace Kittex.Desktop;

internal static partial class KittexCliRunner
{
    private static async Task<object> HandleDocWorkerAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string action = NormalizeKey(args.RequireNonEmpty("action"));
        int? customIdleMs = args.GetOptionalInt32("idle-ms");
        int? timeoutMs = args.GetOptionalInt32("timeout-ms", "timeout");
        long? maxMemoryBytes = args.GetOptionalInt64("max-memory-bytes", "max-bytes");
        string? protocolVersion = args.Get("protocol-version");

        switch (action)
        {
            case "status":
            {
                var (isRunning, pid, starts) = session.PeekDocumentWorkerStatus();
                return new
                {
                    contract = DocumentWorkerProtocol.ContractName,
                    protocolVersion = DocumentWorkerProtocol.ProtocolVersion,
                    isWorkerRunning = isRunning,
                    running = isRunning,
                    workerPid = pid,
                    currentWorkerPid = pid,
                    totalWorkerStarts = starts
                };
            }

            case "ping" or "hello":
            {
                var worker = await session.ConfigureDocumentWorkerAsync(customIdleMs, cancellationToken).ConfigureAwait(false);
                DocumentWorkerResponse resp;
                if (timeoutMs.HasValue || maxMemoryBytes.HasValue)
                {
                    resp = await worker.ExecuteRawAsync(
                        operation: "hello",
                        payload: null,
                        timeoutMs: timeoutMs,
                        maxMemoryBytes: maxMemoryBytes,
                        protocolVersionOverride: protocolVersion,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    resp = await worker.PingAsync(protocolVersion, cancellationToken).ConfigureAwait(false);
                }

                return new
                {
                    contract = resp.Contract,
                    protocolVersion = resp.ProtocolVersion,
                    isWorkerRunning = worker.IsWorkerRunning,
                    running = worker.IsWorkerRunning,
                    workerPid = resp.WorkerPid > 0 ? resp.WorkerPid : worker.CurrentWorkerPid,
                    currentWorkerPid = worker.CurrentWorkerPid,
                    durationMs = resp.DurationMs,
                    peakMemoryBytes = resp.PeakMemoryBytes,
                    totalWorkerStarts = worker.TotalWorkerStarts
                };
            }

            case "shutdown" or "stop":
            {
                var worker = session.GetDocumentWorker();
                await worker.ShutdownAsync(cancellationToken).ConfigureAwait(false);
                return new
                {
                    contract = DocumentWorkerProtocol.ContractName,
                    protocolVersion = DocumentWorkerProtocol.ProtocolVersion,
                    isWorkerRunning = worker.IsWorkerRunning,
                    running = worker.IsWorkerRunning,
                    workerPid = worker.CurrentWorkerPid,
                    currentWorkerPid = worker.CurrentWorkerPid,
                    totalWorkerStarts = worker.TotalWorkerStarts
                };
            }

            case "faultinject":
            {
                string faultKind = args.RequireNonEmpty("fault-kind", "kind", "mode");
                int? hangMs = args.GetOptionalInt32("hang-ms");
                long? allocateBytes = args.GetOptionalInt64("allocate-bytes");
                bool ignoreCancel = args.GetBool("ignore-cancel", defaultValue: false);

                var worker = session.GetDocumentWorker();
                var resp = await worker.InjectFaultAsync(
                    faultKind: faultKind,
                    hangMs: hangMs,
                    allocateBytes: allocateBytes,
                    ignoreCancel: ignoreCancel,
                    timeoutMs: timeoutMs,
                    maxMemoryBytes: maxMemoryBytes,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return new
                {
                    contract = resp.Contract,
                    protocolVersion = resp.ProtocolVersion,
                    workerPid = resp.WorkerPid,
                    durationMs = resp.DurationMs,
                    peakMemoryBytes = resp.PeakMemoryBytes
                };
            }

            case "evaluatecorpus":
            {
                string? rawCorpusDir = args.Get("corpus-dir", "path");
                string corpusDir = !string.IsNullOrWhiteSpace(rawCorpusDir)
                    ? Path.GetFullPath(WorkspaceStore.StripSurroundingQuotes(rawCorpusDir))
                    : ResolveDefaultCorpusDirectory();

                var worker = session.GetDocumentWorker();
                var report = await ArtifactCorpusEvaluator.EvaluateCorpusAsync(
                    corpusDir,
                    worker,
                    cancellationToken).ConfigureAwait(false);

                bool allOffline = report.Entries.All(static e => e.OfflineCapable);
                return new
                {
                    allPassed = report.AllPassed,
                    fidelityPassed = report.AllPassed,
                    offline = allOffline,
                    allOffline,
                    totalFixtures = report.TotalFixtures,
                    peakWorkerMemoryBytes = report.PeakWorkerMemoryBytes,
                    entries = report.Entries.Select(static e => new
                    {
                        fileName = e.FileName,
                        format = ArtifactFormatters.FormatArtifactFormat(e.Format),
                        selectedEngine = e.SelectedEngine,
                        license = e.License,
                        offlineCapable = e.OfflineCapable,
                        ingestPassed = e.IngestPassed,
                        editRoundTripPassed = e.EditRoundTripPassed,
                        independentReaderPassed = e.IndependentReaderPassed,
                        citationsExtracted = e.CitationsExtracted,
                        ingestLatencyMs = e.IngestLatencyMs,
                        roundTripLatencyMs = e.RoundTripLatencyMs,
                        workerMemoryBytes = e.WorkerMemoryBytes,
                        notes = e.Notes
                    }).ToArray()
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported doc-worker action '{action}'.");
        }
    }

    private static async Task<object> HandleArtifactIngestAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string? rawPath = args.Get("path");
        string? assetId = args.Get("asset-id");
        string? libraryItemId = args.Get("library-item-id", "library-id");
        string? attachmentPath = args.Get("attachment-path");
        string? projectId = args.Get("project-id");

        var ingestion = new DocumentIngestionService(session.GetDocumentWorker(), ownsWorker: false);
        IngestedDocumentResult ingested;

        if (!string.IsNullOrWhiteSpace(assetId))
        {
            var store = session.GetWorkspaceStore();
            var asset = store.GetAsset(assetId.Trim())
                ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{assetId}' was not found.");
            if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(asset.ProjectId, projectId.Trim(), StringComparison.Ordinal))
                throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{assetId}' was not found in project '{projectId}'.");

            EnsureCliAssetNotReadDenied(session, store, asset, projectId);
            ingested = await ingestion.IngestAssetAsync(store, asset.Id, projectId ?? asset.ProjectId, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(libraryItemId))
        {
            var store = session.GetWorkspaceStore();
            ingested = await ingestion.IngestLibraryItemAsync(store, libraryItemId, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(attachmentPath))
        {
            EnsureNoAlternateDataStreamOrNul(attachmentPath);
            string cleanAttPath = WorkspaceStore.StripSurroundingQuotes(attachmentPath);
            var validated = await ChatAttachmentValidator.ValidateFileAsync(cleanAttPath, cancellationToken).ConfigureAwait(false);
            if (!validated.IsValid || validated.Attachment is null)
            {
                throw new WorkspaceValidationException(
                    "invalid_attachment",
                    validated.Error ?? $"Invalid attachment file '{attachmentPath}'.");
            }

            var inlineAtt = ChatAttachment.CreateInline(
                "cli-att",
                validated.Attachment.FileName,
                validated.Attachment.MediaType,
                validated.Attachment.Kind,
                validated.Attachment.Bytes);
            ingested = await ingestion.IngestAttachmentAsync(inlineAtt, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(rawPath))
        {
            var store = session.GetWorkspaceStore();
            var (resolvedFullPath, scopedRootPath, scopedRelPath) = ResolveCliReadFilePath(session, store, rawPath, projectId);
            if (!File.Exists(resolvedFullPath))
                throw new WorkspaceNotFoundException("file_not_found", $"File '{resolvedFullPath}' does not exist.");

            if (ChatAttachmentValidator.IsOfficeOpenXmlExtension(resolvedFullPath))
            {
                byte[] probeBytes = await File.ReadAllBytesAsync(resolvedFullPath, cancellationToken).ConfigureAwait(false);
                if (!ChatAttachmentValidator.IsValidOfficeOpenXmlPayload(resolvedFullPath, probeBytes))
                {
                    throw new WorkspaceValidationException(
                        "corrupt_openxml",
                        $"'{Path.GetFileName(resolvedFullPath)}' is not a valid ECMA-376 Office Open XML package.");
                }
            }

            if (scopedRootPath is not null && scopedRelPath is not null)
            {
                ingested = await ingestion.IngestPathAsync(scopedRelPath, scopedRootPath, renderPagePreviews: false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                ingested = await ingestion.IngestPathAsync(resolvedFullPath, projectRootPath: null, renderPagePreviews: false, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            throw new CliCommandException(
                "invalid_argument",
                "Provide --path, --asset-id, --library-item-id, or --attachment-path for artifact-ingest.");
        }

        return new
        {
            fileName = ingested.FileName,
            format = ArtifactFormatters.FormatArtifactFormat(ingested.Format),
            mediaType = ingested.MediaType,
            byteLength = ingested.ByteLength,
            sha256 = ingested.Sha256,
            structuredText = ingested.StructuredText,
            plainText = ingested.PlainText,
            text = ingested.StructuredText,
            citations = ingested.Citations.Select(static c => new
            {
                sourceFile = c.SourceFile,
                anchor = c.Anchor,
                formattedTag = c.FormattedTag,
                excerpt = c.Excerpt,
                format = c.Format
            }).ToArray(),
            metadata = ingested.Metadata
        };
    }

    private static async Task<object> HandleArtifactCreateAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        var format = ArtifactFormatters.ParseArtifactFormat(args.RequireNonEmpty("format"));
        string title = args.RequireNonEmpty("title");
        string? fileName = args.Get("file-name");
        string? content = args.Get("content");
        string? rawSpec = args.Get("spec-json", "spec");
        string? projectId = args.Get("project-id");
        string? threadId = args.Get("thread-id");
        string? taskId = args.Get("task-id");
        ArtifactAuthorKind authorKind = args.Has("author-kind")
            ? ArtifactFormatters.ParseAuthorKind(args.RequireNonEmpty("author-kind"))
            : ArtifactAuthorKind.Model;
        string authorLabel = args.Get("author") ?? (authorKind == ArtifactAuthorKind.User ? "User" : "Kittex Model");

        JsonElement? specElement = ParseOptionalJsonObjectOrValue(rawSpec, "spec-json");
        var store = session.GetWorkspaceStore();
        if (!string.IsNullOrWhiteSpace(projectId))
            _ = store.RequireProject(projectId);

        var worker = session.GetDocumentWorker();
        var built = await worker.CreateArtifactAsync(
            format: format,
            title: title,
            fileName: fileName,
            content: content,
            spec: specElement,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var (artifact, revision) = store.CreateArtifact(
            format: format,
            title: title,
            fileName: ArtifactFormatters.EnsureFileNameForFormat(fileName, title, format),
            bytes: built.ArtifactBytes,
            authorKind: authorKind,
            authorLabel: authorLabel,
            operationKind: "create",
            changeSummary: built.Summary,
            projectId: projectId,
            threadId: threadId,
            taskId: taskId,
            pagePreviewPngs: built.PagePreviewPngs);

        ConversationArtifactCard? card = null;
        if (!string.IsNullOrWhiteSpace(threadId))
        {
            card = store.AddConversationArtifactCard(
                threadId: threadId,
                artifact: artifact,
                revision: revision,
                actionLabel: $"Created {ArtifactFormatters.FormatBadgeLabel(format)} · v1",
                summary: built.Summary,
                projectId: projectId,
                taskId: taskId);
        }

        var previewPaths = store.GetArtifactPagePreviewPaths(revision.Sha256);
        return new
        {
            artifactId = artifact.Id,
            id = artifact.Id,
            revisionId = revision.Id,
            revisionNumber = revision.RevisionNumber,
            currentRevisionNumber = artifact.CurrentRevisionNumber,
            title = artifact.Title,
            fileName = artifact.FileName,
            format = ArtifactFormatters.FormatArtifactFormat(artifact.Format),
            mediaType = artifact.MediaType,
            sha256 = revision.Sha256,
            byteLength = revision.ByteLength,
            summary = built.Summary,
            previewPaths,
            card = card is null ? null : FormatConversationArtifactCardDto(card),
            artifact = FormatArtifactDto(artifact),
            revision = FormatArtifactRevisionDto(revision)
        };
    }

    private static async Task<object> HandleArtifactReviseAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string? artifactId = args.Get("artifact-id", "id");
        string? sourcePath = args.Get("source-path");
        string? sourceAssetId = args.Get("source-asset-id", "asset-id");
        string? sourceLibraryItemId = args.Get("source-library-item-id", "library-item-id");
        string? projectId = args.Get("project-id");
        string? threadId = args.Get("thread-id");
        string? content = args.Get("content");
        string? rawOps = args.Get("operations-json", "operations");
        string? changeSummary = args.Get("change-summary");
        ArtifactAuthorKind authorKind = args.Has("author-kind")
            ? ArtifactFormatters.ParseAuthorKind(args.RequireNonEmpty("author-kind"))
            : ArtifactAuthorKind.Model;
        string authorLabel = args.Get("author") ?? (authorKind == ArtifactAuthorKind.User ? "User" : "Kittex Model");

        JsonElement? opsElement = ParseOptionalJsonObjectOrValue(rawOps, "operations-json");
        var store = session.GetWorkspaceStore();
        if (!string.IsNullOrWhiteSpace(projectId))
            _ = store.RequireProject(projectId);

        ArtifactRecord? existingArtifact = null;
        byte[] baseBytes;
        string targetFileName;
        string targetTitle;
        string targetMediaType;
        ArtifactFormat targetFormat;
        string? resolvedSourcePath = null;
        string? resolvedSourceAssetId = null;

        if (!string.IsNullOrWhiteSpace(artifactId))
        {
            existingArtifact = store.RequireArtifact(artifactId);
            string? boundProjId = !string.IsNullOrWhiteSpace(projectId) ? projectId.Trim() : existingArtifact.ProjectId;
            if (!string.IsNullOrWhiteSpace(existingArtifact.SourceAssetId) &&
                store.GetAsset(existingArtifact.SourceAssetId) is { } linkedAsset)
            {
                EnsureCliAssetNotReadDenied(session, store, linkedAsset, boundProjId);
            }
            else if (!string.IsNullOrWhiteSpace(boundProjId) &&
                     !string.IsNullOrWhiteSpace(existingArtifact.SourcePath) &&
                     store.GetProject(boundProjId) is { RootPath.Length: > 0 } boundProj)
            {
                string canonicalRoot = ScopedFileExplorer.ValidateAndCanonicalizeRoot(boundProj.RootPath);
                string fullExistingSrc = Path.GetFullPath(existingArtifact.SourcePath);
                if (fullExistingSrc.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    string relExisting = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, fullExistingSrc);
                    var grantCheck = session.GetWorkCoordinator().FileTools.CheckGrant(
                        projectId: boundProj.Id,
                        capability: WorkCapability.Read,
                        targetPath: relExisting);
                    if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                    {
                        throw new WorkspaceValidationException(
                            "permission_denied",
                            $"Read permission is explicitly denied for '{relExisting}'.");
                    }
                }
            }

            baseBytes = store.ReadArtifactRevisionBytes(existingArtifact.Id);
            targetFileName = existingArtifact.FileName;
            targetTitle = existingArtifact.Title;
            targetMediaType = existingArtifact.MediaType;
            targetFormat = existingArtifact.Format;
        }
        else if (!string.IsNullOrWhiteSpace(sourcePath))
        {
            string? effectiveProjId = !string.IsNullOrWhiteSpace(projectId)
                ? projectId.Trim()
                : (!string.IsNullOrWhiteSpace(threadId) ? store.GetThreadBinding(threadId.Trim())?.ProjectId : null);

            var (fullSrc, _, _) = ResolveCliReadFilePath(session, store, sourcePath, effectiveProjId);
            if (!File.Exists(fullSrc))
                throw new WorkspaceNotFoundException("file_not_found", $"Source file '{fullSrc}' does not exist.");

            baseBytes = await File.ReadAllBytesAsync(fullSrc, cancellationToken).ConfigureAwait(false);
            targetFileName = Path.GetFileName(fullSrc);
            targetTitle = Path.GetFileNameWithoutExtension(targetFileName);
            if (!ArtifactFormatters.TryDetectArtifactFormat(targetFileName, null, baseBytes, out targetFormat))
                targetFormat = ArtifactFormat.PlainText;
            targetMediaType = ArtifactFormatters.GetCanonicalMediaType(targetFormat, targetFileName);
            resolvedSourcePath = fullSrc;
            projectId ??= effectiveProjId;
        }
        else if (!string.IsNullOrWhiteSpace(sourceAssetId))
        {
            var asset = store.GetAsset(sourceAssetId.Trim())
                ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{sourceAssetId}' was not found.");
            if (!string.IsNullOrWhiteSpace(projectId) && !string.Equals(asset.ProjectId, projectId.Trim(), StringComparison.Ordinal))
                throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{sourceAssetId}' was not found in project '{projectId}'.");

            EnsureCliAssetNotReadDenied(session, store, asset, projectId);
            if (!File.Exists(asset.ResolvedPath))
                throw new WorkspaceNotFoundException("file_not_found", $"Asset file '{asset.ResolvedPath}' is missing.");

            baseBytes = await File.ReadAllBytesAsync(asset.ResolvedPath, cancellationToken).ConfigureAwait(false);
            targetFileName = asset.FileName;
            targetTitle = Path.GetFileNameWithoutExtension(asset.FileName);
            if (!ArtifactFormatters.TryDetectArtifactFormat(targetFileName, asset.MediaType, baseBytes, out targetFormat))
                targetFormat = ArtifactFormat.PlainText;
            targetMediaType = asset.MediaType;
            resolvedSourceAssetId = asset.Id;
            resolvedSourcePath = asset.LinkKind == AssetLinkKind.LibraryReference ? null : asset.ResolvedPath;
            projectId ??= asset.ProjectId;
        }
        else if (!string.IsNullOrWhiteSpace(sourceLibraryItemId))
        {
            var libItem = store.GetLibraryItem(sourceLibraryItemId)
                ?? throw new WorkspaceNotFoundException("library_item_not_found", $"Library item '{sourceLibraryItemId}' was not found.");
            if (!File.Exists(libItem.BlobPath))
                throw new WorkspaceNotFoundException("file_not_found", $"Library blob '{libItem.BlobPath}' is missing.");

            baseBytes = await File.ReadAllBytesAsync(libItem.BlobPath, cancellationToken).ConfigureAwait(false);
            targetFileName = libItem.FileName;
            targetTitle = Path.GetFileNameWithoutExtension(libItem.FileName);
            if (!ArtifactFormatters.TryDetectArtifactFormat(targetFileName, libItem.MediaType, baseBytes, out targetFormat))
                targetFormat = ArtifactFormat.PlainText;
            targetMediaType = libItem.MediaType;
            resolvedSourcePath = null;
        }
        else
        {
            throw new CliCommandException(
                "invalid_argument",
                "Provide --artifact-id, --source-path, --source-asset-id, or --source-library-item-id for artifact-revise.");
        }

        var worker = session.GetDocumentWorker();
        var revised = await worker.ReviseArtifactAsync(
            format: targetFormat,
            title: targetTitle,
            fileName: targetFileName,
            baseBytes: baseBytes,
            content: content,
            operations: opsElement,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (revised.UnsupportedEdit is { IsSupported: false } unsupported)
        {
            string reasonDetails = unsupported.Reasons.Count > 0
                ? string.Join(" ", unsupported.Reasons)
                : unsupported.Summary;
            throw new WorkspaceValidationException("unsupported_artifact_edit", reasonDetails);
        }

        if (existingArtifact is null)
        {
            (existingArtifact, _) = store.EnsureArtifactFromSource(
                projectId: projectId,
                threadId: threadId,
                fileName: targetFileName,
                mediaType: targetMediaType,
                sourceBytes: baseBytes,
                sourceAssetId: resolvedSourceAssetId,
                sourcePath: resolvedSourcePath,
                title: targetTitle);
        }

        string effectiveSummary = string.IsNullOrWhiteSpace(changeSummary) ? revised.Summary : changeSummary.Trim();
        var (updatedArtifact, newRevision) = store.AddArtifactRevision(
            artifactId: existingArtifact.Id,
            bytes: revised.ArtifactBytes,
            authorKind: authorKind,
            authorLabel: authorLabel,
            operationKind: "revise",
            changeSummary: effectiveSummary,
            pagePreviewPngs: revised.PagePreviewPngs);

        ConversationArtifactCard? card = null;
        string? effectiveThread = !string.IsNullOrWhiteSpace(threadId) ? threadId : updatedArtifact.ThreadId;
        if (!string.IsNullOrWhiteSpace(effectiveThread))
        {
            card = store.AddConversationArtifactCard(
                threadId: effectiveThread,
                artifact: updatedArtifact,
                revision: newRevision,
                actionLabel: $"Revised {ArtifactFormatters.FormatBadgeLabel(updatedArtifact.Format)} · v{newRevision.RevisionNumber}",
                summary: effectiveSummary,
                projectId: updatedArtifact.ProjectId,
                taskId: updatedArtifact.TaskId);
        }

        var previewPaths = store.GetArtifactPagePreviewPaths(newRevision.Sha256);
        return new
        {
            artifactId = updatedArtifact.Id,
            id = updatedArtifact.Id,
            revisionId = newRevision.Id,
            revisionNumber = newRevision.RevisionNumber,
            currentRevisionNumber = updatedArtifact.CurrentRevisionNumber,
            title = updatedArtifact.Title,
            fileName = updatedArtifact.FileName,
            format = ArtifactFormatters.FormatArtifactFormat(updatedArtifact.Format),
            sha256 = newRevision.Sha256,
            byteLength = newRevision.ByteLength,
            summary = effectiveSummary,
            previewPaths,
            card = card is null ? null : FormatConversationArtifactCardDto(card),
            artifact = FormatArtifactDto(updatedArtifact),
            revision = FormatArtifactRevisionDto(newRevision)
        };
    }

    private static object HandleArtifactList(CliSessionContext session, CliArgBag args)
    {
        string? projectId = args.Get("project-id");
        string? threadId = args.Get("thread-id");
        string? taskId = args.Get("task-id");

        var store = session.GetWorkspaceStore();
        if (!string.IsNullOrWhiteSpace(projectId))
            _ = store.RequireProject(projectId);

        var items = store.ListArtifacts(projectId, threadId, taskId)
            .Select(FormatArtifactDto)
            .ToArray();

        return new
        {
            artifacts = items,
            items
        };
    }

    private static async Task<object> HandleArtifactGetAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string artifactId = args.RequireNonEmpty("artifact-id", "id");
        int? revNumber = args.GetOptionalInt32("revision-number", "revision");
        bool includePreview = args.GetBool("include-preview", defaultValue: false);

        var store = session.GetWorkspaceStore();
        var artifact = store.RequireArtifact(artifactId);
        var selectedRevision = store.RequireArtifactRevision(artifact.Id, revNumber);
        var revisions = store.ListArtifactRevisions(artifact.Id);
        var annotations = store.ListArtifactAnnotations(artifact.Id, revNumber);
        var cards = store.ListConversationArtifactCards(projectId: artifact.ProjectId)
            .Where(c => string.Equals(c.ArtifactId, artifact.Id, StringComparison.Ordinal))
            .ToArray();
        var previewPaths = store.GetArtifactPagePreviewPaths(selectedRevision.Sha256);

        object? previewDto = null;
        if (includePreview)
        {
            byte[] revBytes = store.ReadArtifactRevisionBytes(artifact.Id, selectedRevision.RevisionNumber);
            var (preview, pngs) = await session.GetDocumentWorker().RenderPreviewAsync(
                artifact.FileName,
                artifact.Format,
                artifact.MediaType,
                revBytes,
                cancellationToken).ConfigureAwait(false);

            if (artifact.Format == ArtifactFormat.Pdf && previewPaths.Count == 0 && pngs.Count > 0)
            {
                string dir = Path.Combine(store.ArtifactPreviewsDirectory, selectedRevision.Sha256.ToLowerInvariant());
                Directory.CreateDirectory(dir);
                var written = new List<string>(pngs.Count);
                for (int i = 0; i < pngs.Count; i++)
                {
                    string pagePath = Path.Combine(dir, $"page-{i + 1}.png");
                    if (!File.Exists(pagePath))
                        await File.WriteAllBytesAsync(pagePath, pngs[i], cancellationToken).ConfigureAwait(false);
                    written.Add(pagePath);
                }
                previewPaths = written;
            }

            previewDto = new
            {
                format = ArtifactFormatters.FormatArtifactFormat(preview.Format),
                title = preview.Title,
                fileName = preview.FileName,
                mediaType = preview.MediaType,
                byteLength = preview.ByteLength,
                sha256 = preview.Sha256,
                plainText = preview.PlainText,
                sourceText = preview.SourceText,
                previewPaths,
                docx = preview.Docx,
                xlsx = preview.Xlsx,
                pptx = preview.Pptx,
                pdf = preview.Pdf,
                hasVectorPreview = preview.Pdf?.Pages.Any(static p => p.HasVectorPrimitives) ?? false,
                csv = preview.Csv,
                markdownBlocks = preview.MarkdownBlocks,
                structuredEntries = preview.StructuredEntries
            };
        }

        return new
        {
            artifactId = artifact.Id,
            id = artifact.Id,
            revisionNumber = selectedRevision.RevisionNumber,
            currentRevisionNumber = artifact.CurrentRevisionNumber,
            artifact = FormatArtifactDto(artifact),
            selectedRevision = FormatArtifactRevisionDto(selectedRevision),
            revisions = revisions.Select(FormatArtifactRevisionDto).ToArray(),
            annotations = annotations.Select(FormatArtifactAnnotationDto).ToArray(),
            artifactCards = cards.Select(FormatConversationArtifactCardDto).ToArray(),
            previewPaths,
            preview = previewDto
        };
    }

    private static async Task<object> HandleArtifactCompareAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string artifactId = args.RequireNonEmpty("artifact-id", "id");
        var store = session.GetWorkspaceStore();
        var artifact = store.RequireArtifact(artifactId);

        int rightRev = args.GetOptionalInt32("right-revision", "right") ?? artifact.CurrentRevisionNumber;
        int leftRev = args.GetOptionalInt32("left-revision", "left") ?? Math.Max(1, rightRev - 1);

        byte[] leftBytes = store.ReadArtifactRevisionBytes(artifact.Id, leftRev);
        byte[] rightBytes = store.ReadArtifactRevisionBytes(artifact.Id, rightRev);

        var cmp = await session.GetDocumentWorker().CompareRevisionsAsync(
            artifactId: artifact.Id,
            format: artifact.Format,
            fileName: artifact.FileName,
            leftRevision: leftRev,
            leftBytes: leftBytes,
            rightRevision: rightRev,
            rightBytes: rightBytes,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new
        {
            artifactId = cmp.ArtifactId,
            format = ArtifactFormatters.FormatArtifactFormat(cmp.Format),
            leftRevisionNumber = cmp.LeftRevisionNumber,
            rightRevisionNumber = cmp.RightRevisionNumber,
            leftSha256 = cmp.LeftSha256,
            rightSha256 = cmp.RightSha256,
            summary = cmp.Summary,
            readableDiffText = cmp.ReadableDiffText,
            changedItems = cmp.ChangedItems,
            unsupportedEditNotes = cmp.UnsupportedEditNotes,
            canExportCleanly = cmp.CanExportCleanly
        };
    }

    private static async Task<object> HandleArtifactAnnotateAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string artifactId = args.RequireNonEmpty("artifact-id", "id");
        var anchorKind = ArtifactFormatters.ParseAnchorKind(args.RequireNonEmpty("anchor-kind", "kind"));
        string anchorRef = args.RequireNonEmpty("anchor-ref");
        string note = args.RequireNonEmpty("note");
        int? revNumber = args.GetOptionalInt32("revision-number", "revision");
        string? selectedText = args.Get("selected-text");
        string author = args.Get("author") ?? "User";
        ArtifactRect? rect = ParseOptionalAnnotationRect(args.Get("rect"));

        var store = session.GetWorkspaceStore();
        var artifact = store.RequireArtifact(artifactId);
        int targetRevNum = revNumber ?? artifact.CurrentRevisionNumber;
        _ = store.RequireArtifactRevision(artifact.Id, targetRevNum);

        bool embed = args.GetBool("embed", defaultValue: artifact.Format == ArtifactFormat.Pdf);
        bool didEmbed = false;
        ArtifactRecord activeArtifact = artifact;

        if (embed && artifact.Format == ArtifactFormat.Pdf)
        {
            byte[] basePdfBytes = store.ReadArtifactRevisionBytes(artifact.Id, targetRevNum);
            int pageNum = ParsePageNumberFromAnchorRef(anchorRef);
            var effectiveRect = rect ?? new ArtifactRect(72.0, 640.0, 220.0, 36.0);
            var pdfOps = JsonSerializer.SerializeToElement(new
            {
                addAnnotations = new[]
                {
                    new
                    {
                        pageNumber = pageNum,
                        contents = note,
                        author,
                        subtype = "Text",
                        x = effectiveRect.X,
                        y = effectiveRect.Y,
                        width = effectiveRect.Width,
                        height = effectiveRect.Height
                    }
                }
            }, DocumentWorkerProtocol.JsonOptions);

            var revisedPdf = await session.GetDocumentWorker().ReviseArtifactAsync(
                ArtifactFormat.Pdf,
                artifact.Title,
                artifact.FileName,
                basePdfBytes,
                content: null,
                operations: pdfOps,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (revisedPdf.UnsupportedEdit is { IsSupported: false } unsupported)
                throw new WorkspaceValidationException("unsupported_artifact_edit", unsupported.Summary);

            var (updatedArt, newRev) = store.AddArtifactRevision(
                artifactId: artifact.Id,
                bytes: revisedPdf.ArtifactBytes,
                authorKind: ArtifactAuthorKind.User,
                authorLabel: author,
                operationKind: "annotate_pdf",
                changeSummary: $"Embedded PDF annotation on page {pageNum}: {note}",
                pagePreviewPngs: revisedPdf.PagePreviewPngs);

            activeArtifact = updatedArt;
            targetRevNum = newRev.RevisionNumber;
            didEmbed = true;
        }

        var savedAnnotation = store.AddArtifactAnnotation(
            artifactId: activeArtifact.Id,
            anchorKind: anchorKind,
            anchorRef: anchorRef,
            note: note,
            revisionNumber: targetRevNum,
            selectedText: selectedText,
            rect: rect,
            author: author);

        return new
        {
            annotationId = savedAnnotation.Id,
            artifactId = activeArtifact.Id,
            revisionId = savedAnnotation.RevisionId,
            revisionNumber = activeArtifact.CurrentRevisionNumber,
            currentRevisionNumber = activeArtifact.CurrentRevisionNumber,
            embeddedInDocument = didEmbed,
            annotation = FormatArtifactAnnotationDto(savedAnnotation)
        };
    }

    private static object HandleArtifactExport(CliSessionContext session, CliArgBag args)
    {
        string artifactId = args.RequireNonEmpty("artifact-id", "id");
        int? revNumber = args.GetOptionalInt32("revision-number", "revision");
        string outputPath = args.RequireNonEmpty("output-path", "path");
        bool allowOverwriteOriginal = args.GetBool("allow-overwrite-original", defaultValue: false);
        string? explicitProjectId = args.Get("project-id");

        EnsureNoAlternateDataStreamOrNul(outputPath);

        var store = session.GetWorkspaceStore();
        var artifact = store.RequireArtifact(artifactId);
        var rev = store.RequireArtifactRevision(artifact.Id, revNumber);

        string effectiveOutputPath = outputPath;
        if (!string.IsNullOrWhiteSpace(explicitProjectId))
        {
            var proj = store.RequireProject(explicitProjectId);
            if (string.IsNullOrWhiteSpace(proj.RootPath))
                throw new WorkspaceScopeException("Cannot resolve export path when project has no workspace root folder.");

            string cleanOut = WorkspaceStore.StripSurroundingQuotes(outputPath).Trim();
            string canonicalRoot;
            string resolvedOut;
            try
            {
                (canonicalRoot, resolvedOut) = WorkFileTools.ResolveWorkScopedPath(proj.RootPath, cleanOut, allowRootItself: false);
            }
            catch (WorkspaceValidationException ex) when (ex.Message.Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceScopeException(ex.Message, ex);
            }

            string relOut = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, resolvedOut);
            var grantCheck = session.GetWorkCoordinator().FileTools.CheckGrant(
                projectId: proj.Id,
                capability: WorkCapability.Write,
                targetPath: relOut);
            if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
            {
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Write permission is explicitly denied for '{relOut}'.");
            }

            effectiveOutputPath = resolvedOut;
        }

        var (exportedPath, byteLength, sha256, warnings) = store.ExportArtifactRevision(
            artifact.Id,
            rev.RevisionNumber,
            effectiveOutputPath,
            allowOverwriteOriginal);

        return new
        {
            artifactId = artifact.Id,
            revisionNumber = rev.RevisionNumber,
            exportedPath,
            byteLength,
            sha256,
            warnings
        };
    }

    private static async Task<object> HandleArtifactVerifyIndependentAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string? rawPath = args.Get("path");
        string? artifactId = args.Get("artifact-id", "id");
        int? revNumber = args.GetOptionalInt32("revision-number", "revision");
        string? rawBaselinePath = args.Get("baseline-path");

        byte[] targetBytes;
        string fileName;
        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            EnsureNoAlternateDataStreamOrNul(rawPath);
            string fullPath = Path.GetFullPath(WorkspaceStore.StripSurroundingQuotes(rawPath));
            if (!File.Exists(fullPath))
                throw new WorkspaceNotFoundException("file_not_found", $"File '{fullPath}' does not exist.");
            targetBytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
            fileName = Path.GetFileName(fullPath);
        }
        else if (!string.IsNullOrWhiteSpace(artifactId))
        {
            var store = session.GetWorkspaceStore();
            var artifact = store.RequireArtifact(artifactId);
            targetBytes = store.ReadArtifactRevisionBytes(artifact.Id, revNumber);
            fileName = artifact.FileName;
        }
        else
        {
            throw new CliCommandException("invalid_argument", "Provide --path or --artifact-id for artifact-verify-independent.");
        }

        byte[] baselineBytes = [];
        if (!string.IsNullOrWhiteSpace(rawBaselinePath))
        {
            EnsureNoAlternateDataStreamOrNul(rawBaselinePath);
            string fullBase = Path.GetFullPath(WorkspaceStore.StripSurroundingQuotes(rawBaselinePath));
            if (!File.Exists(fullBase))
                throw new WorkspaceNotFoundException("file_not_found", $"Baseline file '{fullBase}' does not exist.");
            baselineBytes = await File.ReadAllBytesAsync(fullBase, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyCollection<int>? inferredEditedTargets = null;
        if (baselineBytes.Length > 0 && ArtifactFormatters.TryDetectArtifactFormat(fileName, null, targetBytes, out var detectedFmt))
        {
            inferredEditedTargets = InferEditedTargetsAgainstBaseline(detectedFmt, baselineBytes, targetBytes);
        }

        var summary = await session.GetDocumentWorker().VerifyIndependentAsync(
            fileName: fileName,
            artifactBytes: targetBytes,
            baselineBytes: baselineBytes,
            editedTargets: inferredEditedTargets,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!summary.IsValid)
        {
            throw new WorkspaceValidationException(
                "independent_verification_failed",
                summary.Issues.Count > 0 ? string.Join(" ", summary.Issues) : $"Independent reader verification failed for '{fileName}'.");
        }

        return new
        {
            fileName,
            format = ArtifactFormatters.FormatArtifactFormat(summary.Format),
            isValid = summary.IsValid,
            formulasMatch = summary.FormulasMatch,
            allFormulasMatchCache = summary.FormulasMatch,
            chartsIntact = summary.ChartsIntact,
            allChartReferencesIntact = summary.ChartsIntact,
            trackedChangesCount = summary.TrackedChangesCount,
            insertedRunsCount = summary.Docx?.InsertedSpansCount ?? 0,
            deletedRunsCount = summary.Docx?.DeletedSpansCount ?? 0,
            untouchedContentIdentical = summary.UntouchedContentIdentical,
            untouchedSlidesIdentical = summary.Format == ArtifactFormat.Pptx ? summary.UntouchedContentIdentical : null,
            untouchedPagesIdentical = summary.Format == ArtifactFormat.Pdf ? summary.UntouchedContentIdentical : null,
            untouchedParagraphsIdentical = summary.Format == ArtifactFormat.Docx ? summary.UntouchedContentIdentical : null,
            pdfPagesCount = summary.PdfPagesCount,
            pageCount = summary.PdfPagesCount,
            annotationsCount = summary.AnnotationsCount,
            issues = summary.Issues,
            docx = summary.Docx,
            xlsx = summary.Xlsx,
            pptx = summary.Pptx,
            pdf = summary.Pdf
        };
    }

    private static async Task<object> HandleChatArtifactTurnAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string threadId = args.RequireNonEmpty("thread-id");
        string prompt = args.Get("prompt") ?? "";
        string? connectionId = args.Get("connection-id", "connection");
        string? projectId = args.Get("project-id");
        IReadOnlyList<string>? attachmentPaths = args.Has("attachment-paths", "attachment-path")
            ? ParseFlexibleStringList(args.Get("attachment-paths", "attachment-path"), "attachment-paths")
            : null;
        if (attachmentPaths is { Count: > 0 })
        {
            foreach (string ap in attachmentPaths)
                EnsureNoAlternateDataStreamOrNul(ap);
        }
        IReadOnlyList<string>? assetIds = args.Has("asset-ids", "asset-id")
            ? ParseFlexibleStringList(args.Get("asset-ids", "asset-id"), "asset-ids")
            : null;
        IReadOnlyList<string>? libraryItemIds = args.Has("library-item-ids", "library-item-id")
            ? ParseFlexibleStringList(args.Get("library-item-ids", "library-item-id"), "library-item-ids")
            : null;
        string? targetArtifactId = args.Get("target-artifact-id", "artifact-id");
        string? selectionAnchor = args.Get("selection-anchor");
        string? selectedText = args.Get("selected-text");

        var coordinator = session.GetChatArtifactCoordinator();
        var res = await coordinator.RunTurnAsync(
            new ChatArtifactTurnRequest(
                ThreadId: threadId,
                Prompt: prompt,
                ConnectionId: connectionId,
                ProjectId: projectId,
                AttachmentPaths: attachmentPaths,
                AssetIds: assetIds,
                LibraryItemIds: libraryItemIds,
                TargetArtifactId: targetArtifactId,
                SelectionAnchor: selectionAnchor,
                SelectedText: selectedText),
            cancellationToken).ConfigureAwait(false);

        return new
        {
            threadId = res.ThreadId,
            userTurnId = res.UserTurnId,
            assistantTurnId = res.AssistantTurnId,
            turnId = res.AssistantTurnId,
            assistantText = res.AssistantText,
            reply = res.AssistantText,
            text = res.AssistantText,
            toolCallsExecuted = res.ToolCallsExecuted.Select(static tc => new
            {
                id = tc.Id,
                name = tc.Name,
                argumentsJson = tc.ArgumentsJson
            }).ToArray(),
            artifactCards = res.ArtifactCards.Select(FormatConversationArtifactCardDto).ToArray(),
            inputTokens = res.Usage?.InputTokens,
            outputTokens = res.Usage?.OutputTokens
        };
    }

    // ==================== Artifact CLI Helpers & DTO Formatters ====================

    private static void EnsureNoAlternateDataStreamOrNul(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            return;

        string raw = WorkspaceStore.StripSurroundingQuotes(rawPath).Trim();
        if (raw.IndexOf('\0') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Path contains invalid NUL characters.");

        ReadOnlySpan<char> span = raw.AsSpan();
        if (span.StartsWith(@"\\?\", StringComparison.Ordinal) || span.StartsWith(@"\\.\".AsSpan(), StringComparison.Ordinal))
            span = span[4..];

        bool hasRootedDrivePrefix = span.Length >= 2 &&
            char.IsAsciiLetter(span[0]) &&
            span[1] == ':' &&
            (span.Length == 2 || span[2] == '\\' || span[2] == '/');
        int colonScanStart = hasRootedDrivePrefix ? 2 : 0;
        if (span[colonScanStart..].IndexOf(':') >= 0)
        {
            throw new WorkspaceScopeException("Alternate data streams or invalid colons are not permitted in paths.");
        }
    }

    private static (string FullPath, string? ScopedRootPath, string? ScopedRelativePath) ResolveCliReadFilePath(
        CliSessionContext session,
        WorkspaceStore store,
        string rawPath,
        string? projectId)
    {
        EnsureNoAlternateDataStreamOrNul(rawPath);
        string cleanPath = WorkspaceStore.StripSurroundingQuotes(rawPath).Trim();

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            var proj = store.RequireProject(projectId);
            if (string.IsNullOrWhiteSpace(proj.RootPath))
            {
                throw new WorkspaceScopeException(
                    "Filesystem paths cannot be accessed under --project-id when the project has no configured workspace root folder.");
            }

            string canonicalRoot;
            string resolvedFull;
            try
            {
                (canonicalRoot, resolvedFull) = WorkFileTools.ResolveWorkScopedPath(
                    proj.RootPath,
                    cleanPath,
                    allowRootItself: false);
            }
            catch (WorkspaceValidationException ex) when (ex.Message.Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceScopeException(ex.Message, ex);
            }

            string relPath = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, resolvedFull);
            var grantCheck = session.GetWorkCoordinator().FileTools.CheckGrant(
                projectId: proj.Id,
                capability: WorkCapability.Read,
                targetPath: relPath);
            if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
            {
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Read permission is explicitly denied for '{relPath}'.");
            }

            return (resolvedFull, proj.RootPath, relPath);
        }

        string unscopedFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cleanPath));
        if (ScopedFileExplorer.ContainsTrashDirectorySegment(unscopedFull))
            throw new WorkspaceScopeException("Cannot access internal workspace trash ('.kittex-trash') entries.");

        return (unscopedFull, null, null);
    }

    private static void EnsureCliAssetNotReadDenied(
        CliSessionContext session,
        WorkspaceStore store,
        WorkspaceAsset asset,
        string? explicitProjectId)
    {
        string effectiveProjId = !string.IsNullOrWhiteSpace(explicitProjectId)
            ? explicitProjectId.Trim()
            : asset.ProjectId;
        if (string.IsNullOrWhiteSpace(effectiveProjId))
            return;

        var proj = store.GetProject(effectiveProjId);
        if (proj is null || string.IsNullOrWhiteSpace(proj.RootPath))
            return;

        var fileTools = session.GetWorkCoordinator().FileTools;
        var rootGrant = fileTools.CheckGrant(
            projectId: proj.Id,
            capability: WorkCapability.Read,
            targetPath: ".");
        if (rootGrant.Grant?.Decision == WorkGrantDecision.Deny)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"Read permission is explicitly denied for project '{proj.Id}'.");
        }

        if (!string.IsNullOrWhiteSpace(asset.ResolvedPath))
        {
            string canonicalRoot = ScopedFileExplorer.ValidateAndCanonicalizeRoot(proj.RootPath);
            string fullResolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(asset.ResolvedPath));
            if (fullResolved.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                string rel = ScopedFileExplorer.ToNormalizedRelativePath(canonicalRoot, fullResolved);
                var grantCheck = fileTools.CheckGrant(
                    projectId: proj.Id,
                    capability: WorkCapability.Read,
                    targetPath: rel);
                if (grantCheck.Grant?.Decision == WorkGrantDecision.Deny)
                {
                    throw new WorkspaceValidationException(
                        "permission_denied",
                        $"Read permission is explicitly denied for '{rel}'.");
                }
            }
        }

        foreach (var grant in store.ListWorkGrants(proj.Id))
        {
            if (grant.Revoked || grant.Decision != WorkGrantDecision.Deny || grant.Capability != WorkCapability.Read)
                continue;

            if (!string.IsNullOrWhiteSpace(asset.ResolvedPath) &&
                CliCanonicalPathsEqual(asset.ResolvedPath, grant.ResolvedScopePath))
            {
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Read permission is explicitly denied for asset '{asset.FileName}'.");
            }

            if (asset.LinkKind == AssetLinkKind.ProjectCopy &&
                !string.IsNullOrWhiteSpace(asset.FileName) &&
                string.Equals(Path.GetFileName(grant.ResolvedScopePath), asset.FileName, StringComparison.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "permission_denied",
                    $"Read permission is explicitly denied for asset '{asset.FileName}'.");
            }
        }
    }

    private static bool CliCanonicalPathsEqual(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
            return false;

        string normLeft = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left.Trim()));
        string normRight = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right.Trim()));
        return string.Equals(normLeft, normRight, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<IReadOnlyList<ChatAttachment>?> ParseCliAttachmentPathsAsync(
        string? rawPaths,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(rawPaths))
            return null;

        var paths = ParseFlexibleStringList(rawPaths, "attachment-paths");
        if (paths.Count == 0)
            return null;

        var list = new List<ChatAttachment>(paths.Count);
        int idx = 0;
        foreach (string p in paths)
        {
            EnsureNoAlternateDataStreamOrNul(p);
            string clean = WorkspaceStore.StripSurroundingQuotes(p);
            var validated = await ChatAttachmentValidator.ValidateFileAsync(clean, cancellationToken).ConfigureAwait(false);
            if (!validated.IsValid || validated.Attachment is null)
            {
                throw new WorkspaceValidationException(
                    "invalid_attachment",
                    validated.Error ?? $"Invalid attachment '{p}'.");
            }

            list.Add(ChatAttachment.CreateInline(
                $"cli-att-{++idx}",
                validated.Attachment.FileName,
                validated.Attachment.MediaType,
                validated.Attachment.Kind,
                validated.Attachment.Bytes));
        }

        return list;
    }

    private static JsonElement? ParseOptionalJsonObjectOrValue(string? rawJson, string optionName)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new CliCommandException("invalid_argument", $"Malformed JSON in '--{optionName}': {ex.Message}");
        }
    }

    private static ArtifactRect? ParseOptionalAnnotationRect(string? rawRect)
    {
        if (string.IsNullOrWhiteSpace(rawRect))
            return null;

        string trimmed = rawRect.Trim();
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var r = doc.RootElement;
                double jx = TryGetJsonProp(r, "x", out var xEl) && xEl.TryGetDouble(out double dx) ? dx : 72.0;
                double jy = TryGetJsonProp(r, "y", out var yEl) && yEl.TryGetDouble(out double dy) ? dy : 640.0;
                double jw = TryGetJsonProp(r, "width", out var wEl) && wEl.TryGetDouble(out double dw) ? dw : 220.0;
                double jh = TryGetJsonProp(r, "height", out var hEl) && hEl.TryGetDouble(out double dh) ? dh : 36.0;
                return new ArtifactRect(jx, jy, jw, jh);
            }
            catch (JsonException ex)
            {
                throw new CliCommandException("invalid_argument", $"Malformed JSON in '--rect': {ex.Message}");
            }
        }

        string[] parts = trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 4 ||
            !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double v0) ||
            !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double v1) ||
            !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double v2) ||
            !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double v3))
        {
            throw new CliCommandException("invalid_argument", "Option '--rect' must specify 4 comma-separated numbers ('x,y,width,height').");
        }

        // Support both 'x,y,width,height' and PDF '/Rect [x1,y1,x2,y2]' coordinates cleanly
        if (v2 > v0 && v3 > v1 && (v1 + v3 > PdfArtifactEngine.DefaultPageHeightPt || v0 + v2 > PdfArtifactEngine.DefaultPageWidthPt))
        {
            return new ArtifactRect(v0, v1, v2 - v0, v3 - v1);
        }

        return new ArtifactRect(v0, v1, Math.Max(1.0, v2), Math.Max(1.0, v3));
    }

    private static int ParsePageNumberFromAnchorRef(string anchorRef)
    {
        string digits = new string((anchorRef ?? "").Where(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p > 0 ? p : 1;
    }

    private static IReadOnlyCollection<int>? InferEditedTargetsAgainstBaseline(
        ArtifactFormat format,
        ReadOnlySpan<byte> baselineBytes,
        ReadOnlySpan<byte> revisedBytes)
    {
        try
        {
            switch (format)
            {
                case ArtifactFormat.Docx:
                {
                    var baseDoc = IndependentDocxReader.Inspect(baselineBytes);
                    var revDoc = IndependentDocxReader.Inspect(revisedBytes);
                    var changed = new List<int>();
                    int common = Math.Min(baseDoc.Paragraphs.Count, revDoc.Paragraphs.Count);
                    for (int i = 0; i < common; i++)
                    {
                        if (revDoc.Paragraphs[i].InsertedRuns.Count > 0 ||
                            revDoc.Paragraphs[i].DeletedRuns.Count > 0 ||
                            !string.Equals(baseDoc.Paragraphs[i].RawParagraphXmlSha256, revDoc.Paragraphs[i].RawParagraphXmlSha256, StringComparison.OrdinalIgnoreCase))
                        {
                            changed.Add(i);
                        }
                    }

                    // If every paragraph changed on a multi-paragraph document, flag none as exempt so verification fails if nothing was preserved
                    if (common > 1 && changed.Count == common)
                        return [];
                    return changed;
                }

                case ArtifactFormat.Pptx:
                {
                    var basePpt = IndependentPptxReader.Inspect(baselineBytes);
                    var revPpt = IndependentPptxReader.Inspect(revisedBytes);
                    var changedSlides = new List<int>();
                    int common = Math.Min(basePpt.Slides.Count, revPpt.Slides.Count);
                    for (int i = 0; i < common; i++)
                    {
                        if (!string.Equals(basePpt.Slides[i].RawSlideXmlSha256, revPpt.Slides[i].RawSlideXmlSha256, StringComparison.OrdinalIgnoreCase))
                            changedSlides.Add(i + 1);
                    }

                    if (common > 1 && changedSlides.Count == common)
                        return [];
                    return changedSlides;
                }

                case ArtifactFormat.Pdf:
                {
                    var basePdf = IndependentPdfReader.Inspect(baselineBytes);
                    var revPdf = IndependentPdfReader.Inspect(revisedBytes);
                    var changedPages = new List<int>();
                    int common = Math.Min(basePdf.Pages.Count, revPdf.Pages.Count);
                    for (int i = 0; i < common; i++)
                    {
                        if (!string.Equals(basePdf.Pages[i].ContentStreamSha256, revPdf.Pages[i].ContentStreamSha256, StringComparison.OrdinalIgnoreCase))
                            changedPages.Add(i + 1);
                    }

                    if (common > 1 && changedPages.Count == common)
                        return [];
                    return changedPages;
                }

                default:
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveDefaultCorpusDirectory()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, "tests", "Fixtures", "M6Corpus");
                if (Directory.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }
        }

        throw new WorkspaceNotFoundException("corpus_not_found", "Could not locate 'tests/Fixtures/M6Corpus' directory.");
    }

    internal static object FormatArtifactDto(ArtifactRecord a) => new
    {
        artifactId = a.Id,
        id = a.Id,
        projectId = a.ProjectId,
        threadId = a.ThreadId,
        taskId = a.TaskId,
        title = a.Title,
        fileName = a.FileName,
        format = ArtifactFormatters.FormatArtifactFormat(a.Format),
        mediaType = a.MediaType,
        sourceAssetId = a.SourceAssetId,
        sourcePath = a.SourcePath,
        sourceSha256 = a.SourceSha256,
        currentRevisionNumber = a.CurrentRevisionNumber,
        revisionNumber = a.CurrentRevisionNumber,
        currentRevisionId = a.CurrentRevisionId,
        currentSha256 = a.CurrentSha256,
        sha256 = a.CurrentSha256,
        byteLength = a.ByteLength,
        createdUtc = a.CreatedUtc,
        updatedUtc = a.UpdatedUtc
    };

    internal static object FormatArtifactRevisionDto(ArtifactRevisionRecord r) => new
    {
        revisionId = r.Id,
        id = r.Id,
        artifactId = r.ArtifactId,
        revisionNumber = r.RevisionNumber,
        sha256 = r.Sha256,
        byteLength = r.ByteLength,
        blobRelPath = r.BlobRelPath,
        authorKind = ArtifactFormatters.FormatAuthorKind(r.AuthorKind),
        authorLabel = r.AuthorLabel,
        operationKind = r.OperationKind,
        changeSummary = r.ChangeSummary,
        turnId = r.TurnId,
        agentRunId = r.AgentRunId,
        createdUtc = r.CreatedUtc
    };

    internal static object FormatArtifactAnnotationDto(ArtifactAnnotation ann) => new
    {
        annotationId = ann.Id,
        id = ann.Id,
        artifactId = ann.ArtifactId,
        revisionId = ann.RevisionId,
        revisionNumber = ann.RevisionNumber,
        anchorKind = ArtifactFormatters.FormatAnchorKind(ann.AnchorKind),
        anchorRef = ann.AnchorRef,
        selectedText = ann.SelectedText,
        rect = ann.Rect is null ? null : new
        {
            x = ann.Rect.X,
            y = ann.Rect.Y,
            width = ann.Rect.Width,
            height = ann.Rect.Height
        },
        author = ann.Author,
        note = ann.Note,
        isStale = ann.IsStale,
        createdUtc = ann.CreatedUtc
    };

    internal static object FormatConversationArtifactCardDto(ConversationArtifactCard c) => new
    {
        cardId = c.Id,
        id = c.Id,
        threadId = c.ThreadId,
        turnId = c.TurnId,
        projectId = c.ProjectId,
        taskId = c.TaskId,
        agentRunId = c.AgentRunId,
        artifactId = c.ArtifactId,
        revisionId = c.RevisionId,
        revisionNumber = c.RevisionNumber,
        title = c.Title,
        fileName = c.FileName,
        format = ArtifactFormatters.FormatArtifactFormat(c.Format),
        actionLabel = c.ActionLabel,
        summary = c.Summary,
        createdUtc = c.CreatedUtc
    };
}
