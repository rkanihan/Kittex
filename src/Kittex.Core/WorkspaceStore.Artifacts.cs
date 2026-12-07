using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Kittex.Core;

public sealed partial class WorkspaceStore
{
    public string ArtifactBlobsDirectory => Path.Combine(_profileDirectory, "artifact-blobs");

    public string ArtifactPreviewsDirectory => Path.Combine(_profileDirectory, "artifact-previews");

    private void EnsureArtifactSchema(SqliteTransaction transaction)
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS artifacts (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                thread_id TEXT,
                task_id TEXT,
                title TEXT NOT NULL,
                file_name TEXT NOT NULL,
                format TEXT NOT NULL CHECK(format IN ('plain_text', 'markdown', 'csv', 'structured_text', 'docx', 'xlsx', 'pptx', 'pdf')),
                media_type TEXT NOT NULL,
                source_asset_id TEXT,
                source_path TEXT,
                source_sha256 TEXT,
                current_revision_number INTEGER NOT NULL CHECK(current_revision_number >= 1),
                current_revision_id TEXT NOT NULL,
                current_sha256 TEXT NOT NULL,
                byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_artifacts_project ON artifacts(project_id, updated_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_artifacts_thread ON artifacts(thread_id, updated_utc DESC);

            CREATE TABLE IF NOT EXISTS artifact_revisions (
                id TEXT PRIMARY KEY NOT NULL,
                artifact_id TEXT NOT NULL REFERENCES artifacts(id) ON DELETE CASCADE,
                revision_number INTEGER NOT NULL CHECK(revision_number >= 1),
                sha256 TEXT NOT NULL,
                byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
                blob_rel_path TEXT NOT NULL,
                preview_manifest_json TEXT NOT NULL DEFAULT '{}',
                author_kind TEXT NOT NULL CHECK(author_kind IN ('model', 'work_agent', 'user', 'import')),
                author_label TEXT NOT NULL DEFAULT '',
                operation_kind TEXT NOT NULL DEFAULT 'create',
                change_summary TEXT NOT NULL DEFAULT '',
                metadata_json TEXT NOT NULL DEFAULT '{}',
                turn_id TEXT,
                agent_run_id TEXT,
                created_utc INTEGER NOT NULL,
                UNIQUE(artifact_id, revision_number)
            );
            CREATE INDEX IF NOT EXISTS idx_artifact_revisions_artifact ON artifact_revisions(artifact_id, revision_number ASC);

            CREATE TABLE IF NOT EXISTS artifact_annotations (
                id TEXT PRIMARY KEY NOT NULL,
                artifact_id TEXT NOT NULL REFERENCES artifacts(id) ON DELETE CASCADE,
                revision_id TEXT NOT NULL REFERENCES artifact_revisions(id) ON DELETE CASCADE,
                revision_number INTEGER NOT NULL,
                anchor_kind TEXT NOT NULL CHECK(anchor_kind IN ('paragraph', 'cell', 'slide', 'page', 'line_range')),
                anchor_ref TEXT NOT NULL,
                selected_text TEXT,
                rect_x REAL,
                rect_y REAL,
                rect_width REAL,
                rect_height REAL,
                author TEXT NOT NULL DEFAULT 'User',
                note TEXT NOT NULL,
                is_stale INTEGER NOT NULL DEFAULT 0 CHECK(is_stale IN (0, 1)),
                created_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_artifact_annotations_artifact ON artifact_annotations(artifact_id, created_utc ASC);

            CREATE TABLE IF NOT EXISTS conversation_artifact_cards (
                id TEXT PRIMARY KEY NOT NULL,
                thread_id TEXT NOT NULL,
                turn_id TEXT,
                project_id TEXT,
                task_id TEXT,
                agent_run_id TEXT,
                artifact_id TEXT NOT NULL REFERENCES artifacts(id) ON DELETE CASCADE,
                revision_id TEXT NOT NULL,
                revision_number INTEGER NOT NULL,
                title TEXT NOT NULL,
                file_name TEXT NOT NULL,
                format TEXT NOT NULL,
                action_label TEXT NOT NULL,
                summary TEXT NOT NULL DEFAULT '',
                created_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_conv_artifact_cards_thread ON conversation_artifact_cards(thread_id, created_utc ASC);
            CREATE INDEX IF NOT EXISTS idx_conv_artifact_cards_task ON conversation_artifact_cards(project_id, task_id, created_utc ASC);
            """, transaction);
    }

    public (ArtifactRecord Artifact, ArtifactRevisionRecord Revision) CreateArtifact(
        ArtifactFormat format,
        string title,
        string? fileName,
        ReadOnlySpan<byte> bytes,
        ArtifactAuthorKind authorKind = ArtifactAuthorKind.Model,
        string authorLabel = "",
        string operationKind = "create",
        string changeSummary = "",
        string? projectId = null,
        string? threadId = null,
        string? taskId = null,
        string? turnId = null,
        string? agentRunId = null,
        string? sourceAssetId = null,
        string? sourcePath = null,
        string? sourceSha256 = null,
        IReadOnlyList<byte[]>? pagePreviewPngs = null,
        string? metadataJson = null)
    {
        string effectiveTitle = string.IsNullOrWhiteSpace(title) ? "Untitled Artifact" : title.Trim();
        string effectiveFileName = ArtifactFormatters.EnsureFileNameForFormat(fileName, effectiveTitle, format);
        string mediaType = ArtifactFormatters.GetCanonicalMediaType(format, effectiveFileName);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string blobRelPath = SaveArtifactBlobAtomically(sha256, bytes);

        IReadOnlyList<byte[]>? effectivePngs = pagePreviewPngs;
        if (format == ArtifactFormat.Pdf && (effectivePngs is null || effectivePngs.Count == 0) && bytes.Length > 0)
        {
            try { effectivePngs = PdfArtifactEngine.RenderAllPagePngs(bytes); } catch { }
        }

        string previewManifestJson = SavePagePreviewsAndBuildManifest(sha256, effectivePngs);
        string? normProjectId = NormalizeNullableId(projectId);
        string? normThreadId = NormalizeNullableId(threadId);
        string? normTaskId = NormalizeNullableId(taskId);
        string? normSourcePath = string.IsNullOrWhiteSpace(sourcePath) ? null : Path.GetFullPath(sourcePath.Trim());

        long now = NowUtcMs();
        string artifactId = $"art_{Guid.NewGuid():N}";
        string revisionId = $"artrev_{Guid.NewGuid():N}";

        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (normProjectId is not null && GetProjectInternal(normProjectId, tx) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{normProjectId}' was not found.");

            var artifact = new ArtifactRecord(
                Id: artifactId,
                ProjectId: normProjectId,
                ThreadId: normThreadId,
                TaskId: normTaskId,
                Title: effectiveTitle,
                FileName: effectiveFileName,
                Format: format,
                MediaType: mediaType,
                SourceAssetId: NormalizeNullableId(sourceAssetId),
                SourcePath: normSourcePath,
                SourceSha256: NormalizeNullableId(sourceSha256),
                CurrentRevisionNumber: 1,
                CurrentRevisionId: revisionId,
                CurrentSha256: sha256,
                ByteLength: bytes.Length,
                CreatedUtc: now,
                UpdatedUtc: now);

            var revision = new ArtifactRevisionRecord(
                Id: revisionId,
                ArtifactId: artifactId,
                RevisionNumber: 1,
                Sha256: sha256,
                ByteLength: bytes.Length,
                BlobRelPath: blobRelPath,
                PreviewManifestJson: previewManifestJson,
                AuthorKind: authorKind,
                AuthorLabel: authorLabel ?? "",
                OperationKind: string.IsNullOrWhiteSpace(operationKind) ? "create" : operationKind.Trim(),
                ChangeSummary: changeSummary ?? "",
                MetadataJson: string.IsNullOrWhiteSpace(metadataJson) ? "{}" : metadataJson!,
                TurnId: NormalizeNullableId(turnId),
                AgentRunId: NormalizeNullableId(agentRunId),
                CreatedUtc: now);

            InsertArtifactInternal(artifact, tx);
            InsertArtifactRevisionInternal(revision, tx);
            tx.Commit();
            return (artifact, revision);
        }
    }

    public (ArtifactRecord Artifact, ArtifactRevisionRecord Revision) EnsureArtifactFromSource(
        string? projectId,
        string? threadId,
        string fileName,
        string mediaType,
        ReadOnlySpan<byte> sourceBytes,
        string? sourceAssetId = null,
        string? sourcePath = null,
        string? title = null)
    {
        string safeFileName = string.IsNullOrWhiteSpace(fileName) ? "document.txt" : Path.GetFileName(fileName.Trim());
        if (!ArtifactFormatters.TryDetectArtifactFormat(safeFileName, mediaType, sourceBytes, out var format))
        {
            format = ArtifactFormat.PlainText;
        }

        string effectiveMedia = string.IsNullOrWhiteSpace(mediaType)
            ? ArtifactFormatters.GetCanonicalMediaType(format, safeFileName)
            : mediaType.Trim();
        string sourceSha = Convert.ToHexStringLower(SHA256.HashData(sourceBytes));
        string? normProjectId = NormalizeNullableId(projectId);
        string? normThreadId = NormalizeNullableId(threadId);
        string? normAssetId = NormalizeNullableId(sourceAssetId);
        string? normSourcePath = string.IsNullOrWhiteSpace(sourcePath) ? null : Path.GetFullPath(sourcePath.Trim());

        lock (_gate)
        {
            var existing = FindExistingArtifactForSourceInternal(
                normProjectId,
                normThreadId,
                normAssetId,
                normSourcePath,
                sourceSha,
                safeFileName,
                null);
            if (existing is not null)
            {
                var currentRev = GetArtifactRevisionInternal(existing.Id, existing.CurrentRevisionNumber, null)
                    ?? throw new WorkspaceNotFoundException("revision_not_found", $"Current revision for artifact '{existing.Id}' was not found.");
                return (existing, currentRev);
            }
        }

        string effectiveTitle = string.IsNullOrWhiteSpace(title)
            ? Path.GetFileNameWithoutExtension(safeFileName)
            : title.Trim();

        return CreateArtifact(
            format: format,
            title: effectiveTitle,
            fileName: safeFileName,
            bytes: sourceBytes,
            authorKind: ArtifactAuthorKind.Import,
            authorLabel: "Source Import",
            operationKind: "import",
            changeSummary: $"Imported untouched baseline from '{safeFileName}'.",
            projectId: normProjectId,
            threadId: normThreadId,
            sourceAssetId: normAssetId,
            sourcePath: normSourcePath,
            sourceSha256: sourceSha);
    }

    public (ArtifactRecord Artifact, ArtifactRevisionRecord Revision) AddArtifactRevision(
        string artifactId,
        ReadOnlySpan<byte> bytes,
        ArtifactAuthorKind authorKind = ArtifactAuthorKind.Model,
        string authorLabel = "",
        string operationKind = "revise",
        string changeSummary = "",
        string? turnId = null,
        string? agentRunId = null,
        IReadOnlyList<byte[]>? pagePreviewPngs = null,
        string? metadataJson = null)
    {
        if (string.IsNullOrWhiteSpace(artifactId))
            throw new WorkspaceValidationException("invalid_argument", "Artifact ID is required.");

        string trimmedId = artifactId.Trim();
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string blobRelPath = SaveArtifactBlobAtomically(sha256, bytes);
        byte[] newBytesCopy = bytes.ToArray();

        ArtifactRecord existingSnap;
        lock (_gate)
        {
            existingSnap = GetArtifactInternal(trimmedId, null)
                ?? throw new WorkspaceNotFoundException("artifact_not_found", $"Artifact '{trimmedId}' was not found.");
        }

        IReadOnlyList<byte[]>? effectivePngs = pagePreviewPngs;
        if (existingSnap.Format == ArtifactFormat.Pdf && (effectivePngs is null || effectivePngs.Count == 0) && bytes.Length > 0)
        {
            try { effectivePngs = PdfArtifactEngine.RenderAllPagePngs(bytes); } catch { }
        }

        string previewManifestJson = SavePagePreviewsAndBuildManifest(sha256, effectivePngs);

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetArtifactInternal(trimmedId, tx)
                ?? throw new WorkspaceNotFoundException("artifact_not_found", $"Artifact '{trimmedId}' was not found.");

            int nextRevNum = existing.CurrentRevisionNumber + 1;
            string revId = $"artrev_{Guid.NewGuid():N}";
            long now = NowUtcMs();

            var revision = new ArtifactRevisionRecord(
                Id: revId,
                ArtifactId: existing.Id,
                RevisionNumber: nextRevNum,
                Sha256: sha256,
                ByteLength: bytes.Length,
                BlobRelPath: blobRelPath,
                PreviewManifestJson: previewManifestJson,
                AuthorKind: authorKind,
                AuthorLabel: authorLabel ?? "",
                OperationKind: string.IsNullOrWhiteSpace(operationKind) ? "revise" : operationKind.Trim(),
                ChangeSummary: changeSummary ?? "",
                MetadataJson: string.IsNullOrWhiteSpace(metadataJson) ? "{}" : metadataJson!,
                TurnId: NormalizeNullableId(turnId),
                AgentRunId: NormalizeNullableId(agentRunId),
                CreatedUtc: now);

            InsertArtifactRevisionInternal(revision, tx);

            Execute("""
                UPDATE artifacts
                SET current_revision_number = $revNum,
                    current_revision_id = $revId,
                    current_sha256 = $sha256,
                    byte_length = $byteLength,
                    updated_utc = $updated
                WHERE id = $id;
                """, tx,
                ("$id", existing.Id),
                ("$revNum", nextRevNum),
                ("$revId", revId),
                ("$sha256", sha256),
                ("$byteLength", bytes.Length),
                ("$updated", now));

            var updatedArtifact = existing with
            {
                CurrentRevisionNumber = nextRevNum,
                CurrentRevisionId = revId,
                CurrentSha256 = sha256,
                ByteLength = bytes.Length,
                UpdatedUtc = now
            };

            UpdateAnnotationStalenessOnNewRevisionInternal(updatedArtifact, newBytesCopy, tx);

            tx.Commit();
            return (updatedArtifact, revision);
        }
    }

    public ArtifactRecord? GetArtifact(string artifactId)
    {
        if (string.IsNullOrWhiteSpace(artifactId))
            return null;

        lock (_gate)
        {
            return GetArtifactInternal(artifactId.Trim(), null);
        }
    }

    public ArtifactRecord RequireArtifact(string artifactId) =>
        GetArtifact(artifactId)
        ?? throw new WorkspaceNotFoundException("artifact_not_found", $"Artifact '{artifactId}' was not found.");

    public IReadOnlyList<ArtifactRecord> ListArtifacts(
        string? projectId = null,
        string? threadId = null,
        string? taskId = null)
    {
        string? normProj = NormalizeNullableId(projectId);
        string? normThread = NormalizeNullableId(threadId);
        string? normTask = NormalizeNullableId(taskId);

        lock (_gate)
        {
            var clauses = new List<string>();
            var parameters = new List<(string Name, object Value)>();

            if (normProj is not null)
            {
                clauses.Add("project_id = $pid");
                parameters.Add(("$pid", normProj));
            }

            if (normThread is not null)
            {
                clauses.Add("thread_id = $tid");
                parameters.Add(("$tid", normThread));
            }

            if (normTask is not null)
            {
                clauses.Add("task_id = $taskId");
                parameters.Add(("$taskId", normTask));
            }

            string whereSql = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : "";
            using var cmd = Command($"""
                SELECT id, project_id, thread_id, task_id, title, file_name, format, media_type,
                       source_asset_id, source_path, source_sha256, current_revision_number,
                       current_revision_id, current_sha256, byte_length, created_utc, updated_utc
                FROM artifacts
                {whereSql}
                ORDER BY updated_utc DESC, rowid DESC;
                """, null, [.. parameters]);
            using var reader = cmd.ExecuteReader();
            var list = new List<ArtifactRecord>();
            while (reader.Read())
                list.Add(ReadArtifactRow(reader));
            return list;
        }
    }

    public ArtifactRevisionRecord? GetArtifactRevision(string artifactId, int? revisionNumber = null)
    {
        if (string.IsNullOrWhiteSpace(artifactId))
            return null;

        lock (_gate)
        {
            var artifact = GetArtifactInternal(artifactId.Trim(), null);
            if (artifact is null)
                return null;

            int targetRev = revisionNumber ?? artifact.CurrentRevisionNumber;
            return GetArtifactRevisionInternal(artifact.Id, targetRev, null);
        }
    }

    public ArtifactRevisionRecord RequireArtifactRevision(string artifactId, int? revisionNumber = null) =>
        GetArtifactRevision(artifactId, revisionNumber)
        ?? throw new WorkspaceNotFoundException(
            "revision_not_found",
            $"Revision {revisionNumber?.ToString(CultureInfo.InvariantCulture) ?? "latest"} for artifact '{artifactId}' was not found.");

    public IReadOnlyList<ArtifactRevisionRecord> ListArtifactRevisions(string artifactId)
    {
        if (string.IsNullOrWhiteSpace(artifactId))
            return [];

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, artifact_id, revision_number, sha256, byte_length, blob_rel_path,
                       preview_manifest_json, author_kind, author_label, operation_kind,
                       change_summary, metadata_json, turn_id, agent_run_id, created_utc
                FROM artifact_revisions
                WHERE artifact_id = $aid
                ORDER BY revision_number ASC;
                """, null, ("$aid", artifactId.Trim()));
            using var reader = cmd.ExecuteReader();
            var list = new List<ArtifactRevisionRecord>();
            while (reader.Read())
                list.Add(ReadArtifactRevisionRow(reader));
            return list;
        }
    }

    public byte[] ReadArtifactRevisionBytes(string artifactId, int? revisionNumber = null)
    {
        var rev = RequireArtifactRevision(artifactId, revisionNumber);
        string fullBlobPath = Path.Combine(_profileDirectory, rev.BlobRelPath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullBlobPath))
        {
            throw new WorkspaceNotFoundException(
                "file_not_found",
                $"Artifact blob for '{artifactId}' revision v{rev.RevisionNumber} is missing at '{fullBlobPath}'.");
        }

        return File.ReadAllBytes(fullBlobPath);
    }

    public IReadOnlyList<string> GetArtifactPagePreviewPaths(string sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256))
            return [];

        string dir = Path.Combine(ArtifactPreviewsDirectory, sha256.Trim().ToLowerInvariant());
        if (!Directory.Exists(dir))
            return [];

        return Directory.GetFiles(dir, "page-*.png")
            .OrderBy(static p =>
            {
                string stem = Path.GetFileNameWithoutExtension(p);
                return int.TryParse(stem.AsSpan("page-".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : int.MaxValue;
            })
            .ToArray();
    }

    public ArtifactAnnotation AddArtifactAnnotation(
        string artifactId,
        ArtifactAnchorKind anchorKind,
        string anchorRef,
        string note,
        int? revisionNumber = null,
        string? selectedText = null,
        ArtifactRect? rect = null,
        string author = "User")
    {
        if (string.IsNullOrWhiteSpace(artifactId))
            throw new WorkspaceValidationException("invalid_argument", "Artifact ID is required.");
        if (string.IsNullOrWhiteSpace(anchorRef))
            throw new WorkspaceValidationException("invalid_argument", "Annotation anchorRef is required.");
        if (string.IsNullOrWhiteSpace(note))
            throw new WorkspaceValidationException("invalid_argument", "Annotation note is required.");

        string trimmedArtId = artifactId.Trim();
        string trimmedAnchor = anchorRef.Trim();
        string trimmedNote = note.Trim();
        string trimmedAuthor = string.IsNullOrWhiteSpace(author) ? "User" : author.Trim();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var artifact = GetArtifactInternal(trimmedArtId, tx)
                ?? throw new WorkspaceNotFoundException("artifact_not_found", $"Artifact '{trimmedArtId}' was not found.");
            int revNum = revisionNumber ?? artifact.CurrentRevisionNumber;
            var rev = GetArtifactRevisionInternal(artifact.Id, revNum, tx)
                ?? throw new WorkspaceNotFoundException("revision_not_found", $"Revision v{revNum} was not found on artifact '{artifact.Id}'.");

            string? effectiveSelected = selectedText;
            if (string.IsNullOrEmpty(effectiveSelected))
            {
                byte[]? revBytes = TryReadRevisionBytesInternal(rev);
                if (revBytes is not null)
                    effectiveSelected = ExtractAnchorSignature(artifact.Format, artifact.FileName, revBytes, anchorKind, trimmedAnchor);
            }

            bool isStale = false;
            if (rev.RevisionNumber != artifact.CurrentRevisionNumber)
            {
                var latestRev = GetArtifactRevisionInternal(artifact.Id, artifact.CurrentRevisionNumber, tx);
                if (latestRev is not null)
                {
                    byte[]? revBytes = TryReadRevisionBytesInternal(rev);
                    byte[]? latestBytes = TryReadRevisionBytesInternal(latestRev);
                    if (revBytes is not null && latestBytes is not null)
                    {
                        string oldSig = ExtractAnchorSignature(artifact.Format, artifact.FileName, revBytes, anchorKind, trimmedAnchor);
                        string newSig = ExtractAnchorSignature(artifact.Format, artifact.FileName, latestBytes, anchorKind, trimmedAnchor);
                        isStale = !string.Equals(oldSig, newSig, StringComparison.Ordinal);
                    }
                }
            }

            string annId = $"artann_{Guid.NewGuid():N}";
            long now = NowUtcMs();

            Execute("""
                INSERT INTO artifact_annotations (
                    id, artifact_id, revision_id, revision_number, anchor_kind, anchor_ref,
                    selected_text, rect_x, rect_y, rect_width, rect_height,
                    author, note, is_stale, created_utc
                )
                VALUES (
                    $id, $artId, $revId, $revNum, $anchorKind, $anchorRef,
                    $selText, $rx, $ry, $rw, $rh,
                    $author, $note, $stale, $created
                );
                """, tx,
                ("$id", annId),
                ("$artId", artifact.Id),
                ("$revId", rev.Id),
                ("$revNum", rev.RevisionNumber),
                ("$anchorKind", ArtifactFormatters.FormatAnchorKind(anchorKind)),
                ("$anchorRef", trimmedAnchor),
                ("$selText", (object?)effectiveSelected ?? DBNull.Value),
                ("$rx", rect is not null ? rect.X : DBNull.Value),
                ("$ry", rect is not null ? rect.Y : DBNull.Value),
                ("$rw", rect is not null ? rect.Width : DBNull.Value),
                ("$rh", rect is not null ? rect.Height : DBNull.Value),
                ("$author", trimmedAuthor),
                ("$note", trimmedNote),
                ("$stale", isStale ? 1 : 0),
                ("$created", now));

            tx.Commit();
            return new ArtifactAnnotation(
                Id: annId,
                ArtifactId: artifact.Id,
                RevisionId: rev.Id,
                RevisionNumber: rev.RevisionNumber,
                AnchorKind: anchorKind,
                AnchorRef: trimmedAnchor,
                SelectedText: effectiveSelected,
                Rect: rect,
                Author: trimmedAuthor,
                Note: trimmedNote,
                IsStale: isStale,
                CreatedUtc: now);
        }
    }

    public IReadOnlyList<ArtifactAnnotation> ListArtifactAnnotations(string artifactId, int? revisionNumber = null)
    {
        if (string.IsNullOrWhiteSpace(artifactId))
            return [];

        lock (_gate)
        {
            string sql = revisionNumber.HasValue
                ? """
                  SELECT id, artifact_id, revision_id, revision_number, anchor_kind, anchor_ref,
                         selected_text, rect_x, rect_y, rect_width, rect_height,
                         author, note, is_stale, created_utc
                  FROM artifact_annotations
                  WHERE artifact_id = $aid AND revision_number <= $revNum
                  ORDER BY created_utc ASC, rowid ASC;
                  """
                : """
                  SELECT id, artifact_id, revision_id, revision_number, anchor_kind, anchor_ref,
                         selected_text, rect_x, rect_y, rect_width, rect_height,
                         author, note, is_stale, created_utc
                  FROM artifact_annotations
                  WHERE artifact_id = $aid
                  ORDER BY created_utc ASC, rowid ASC;
                  """;

            var prms = revisionNumber.HasValue
                ? new (string, object)[] { ("$aid", artifactId.Trim()), ("$revNum", revisionNumber.Value) }
                : [("$aid", artifactId.Trim())];

            using var cmd = Command(sql, null, prms);
            using var reader = cmd.ExecuteReader();
            var list = new List<ArtifactAnnotation>();
            while (reader.Read())
                list.Add(ReadArtifactAnnotationRow(reader));
            return list;
        }
    }

    public ConversationArtifactCard AddConversationArtifactCard(
        string threadId,
        ArtifactRecord artifact,
        ArtifactRevisionRecord revision,
        string actionLabel,
        string summary,
        string? turnId = null,
        string? projectId = null,
        string? taskId = null,
        string? agentRunId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadId);
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(revision);

        string id = $"card_{Guid.NewGuid():N}";
        long now = NowUtcMs();
        string effectiveAction = string.IsNullOrWhiteSpace(actionLabel)
            ? $"Updated {ArtifactFormatters.FormatBadgeLabel(artifact.Format)} · v{revision.RevisionNumber}"
            : actionLabel.Trim();

        var card = new ConversationArtifactCard(
            Id: id,
            ThreadId: threadId.Trim(),
            TurnId: NormalizeNullableId(turnId),
            ProjectId: NormalizeNullableId(projectId) ?? artifact.ProjectId,
            TaskId: NormalizeNullableId(taskId) ?? artifact.TaskId,
            AgentRunId: NormalizeNullableId(agentRunId) ?? revision.AgentRunId,
            ArtifactId: artifact.Id,
            RevisionId: revision.Id,
            RevisionNumber: revision.RevisionNumber,
            Title: artifact.Title,
            FileName: artifact.FileName,
            Format: artifact.Format,
            ActionLabel: effectiveAction,
            Summary: summary ?? "",
            CreatedUtc: now);

        lock (_gate)
        {
            Execute("""
                INSERT INTO conversation_artifact_cards (
                    id, thread_id, turn_id, project_id, task_id, agent_run_id,
                    artifact_id, revision_id, revision_number, title, file_name,
                    format, action_label, summary, created_utc
                )
                VALUES (
                    $id, $threadId, $turnId, $projectId, $taskId, $agentRunId,
                    $artId, $revId, $revNum, $title, $fileName,
                    $format, $actionLabel, $summary, $created
                );
                """, null,
                ("$id", card.Id),
                ("$threadId", card.ThreadId),
                ("$turnId", (object?)card.TurnId ?? DBNull.Value),
                ("$projectId", (object?)card.ProjectId ?? DBNull.Value),
                ("$taskId", (object?)card.TaskId ?? DBNull.Value),
                ("$agentRunId", (object?)card.AgentRunId ?? DBNull.Value),
                ("$artId", card.ArtifactId),
                ("$revId", card.RevisionId),
                ("$revNum", card.RevisionNumber),
                ("$title", card.Title),
                ("$fileName", card.FileName),
                ("$format", ArtifactFormatters.FormatArtifactFormat(card.Format)),
                ("$actionLabel", card.ActionLabel),
                ("$summary", card.Summary),
                ("$created", card.CreatedUtc));
        }

        return card;
    }

    public IReadOnlyList<ConversationArtifactCard> ListConversationArtifactCards(
        string? threadId = null,
        string? turnId = null,
        string? projectId = null,
        string? taskId = null)
    {
        var clauses = new List<string>();
        var prms = new List<(string Name, object Value)>();

        if (!string.IsNullOrWhiteSpace(threadId))
        {
            clauses.Add("thread_id = $tid");
            prms.Add(("$tid", threadId.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(turnId))
        {
            clauses.Add("turn_id = $turnId");
            prms.Add(("$turnId", turnId.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(projectId))
        {
            clauses.Add("project_id = $pid");
            prms.Add(("$pid", projectId.Trim()));
        }

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            clauses.Add("task_id = $taskId");
            prms.Add(("$taskId", taskId.Trim()));
        }

        string where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : "";
        lock (_gate)
        {
            using var cmd = Command($"""
                SELECT id, thread_id, turn_id, project_id, task_id, agent_run_id,
                       artifact_id, revision_id, revision_number, title, file_name,
                       format, action_label, summary, created_utc
                FROM conversation_artifact_cards
                {where}
                ORDER BY created_utc ASC, rowid ASC;
                """, null, [.. prms]);
            using var reader = cmd.ExecuteReader();
            var list = new List<ConversationArtifactCard>();
            while (reader.Read())
                list.Add(ReadConversationCardRow(reader));
            return list;
        }
    }

    public (string ExportedPath, long ByteLength, string Sha256, IReadOnlyList<string> Warnings) ExportArtifactRevision(
        string artifactId,
        int? revisionNumber,
        string destinationPath,
        bool allowOverwriteOriginal = false)
    {
        if (string.IsNullOrWhiteSpace(destinationPath))
            throw new WorkspaceValidationException("invalid_argument", "Export destination path is required.");

        var artifact = RequireArtifact(artifactId);
        var rev = RequireArtifactRevision(artifact.Id, revisionNumber);
        byte[] bytes = ReadArtifactRevisionBytes(artifact.Id, rev.RevisionNumber);

        string cleanDest = StripSurroundingQuotes(destinationPath).Trim();
        if (cleanDest.IndexOf('\0') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Export destination path contains invalid NUL characters.");

        bool hasRootedDrivePrefix = cleanDest.Length >= 2 &&
            char.IsAsciiLetter(cleanDest[0]) &&
            cleanDest[1] == ':' &&
            (cleanDest.Length == 2 || cleanDest[2] == '\\' || cleanDest[2] == '/');
        int colonScanStart = hasRootedDrivePrefix ? 2 : 0;
        if (cleanDest.IndexOf(':', colonScanStart) >= 0)
        {
            throw new WorkspaceScopeException("Alternate data streams or invalid colons are not permitted in export destination paths.");
        }

        string fullDest = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(cleanDest));
        string physicalDest = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(fullDest);
        if (ScopedFileExplorer.ContainsTrashDirectorySegment(fullDest) ||
            ScopedFileExplorer.ContainsTrashDirectorySegment(physicalDest))
        {
            throw new WorkspaceScopeException("Cannot export artifacts into internal workspace trash ('.kittex-trash').");
        }

        // Never overwrite original source file or shared library blob unless explicitly allowed (and never overwrite library/!)
        string canonicalLibDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(_libraryDirectory));
        string physicalLibDir = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(canonicalLibDir);
        if (ScopedFileExplorer.IsSameOrDescendantPath(fullDest, canonicalLibDir) ||
            ScopedFileExplorer.IsSameOrDescendantPath(physicalDest, canonicalLibDir) ||
            ScopedFileExplorer.IsSameOrDescendantPath(fullDest, physicalLibDir) ||
            ScopedFileExplorer.IsSameOrDescendantPath(physicalDest, physicalLibDir))
        {
            throw new WorkspaceValidationException(
                "overwrite_original_denied",
                "Cannot overwrite shared library storage blobs.");
        }

        if (!allowOverwriteOriginal)
        {
            if (!string.IsNullOrWhiteSpace(artifact.SourcePath))
            {
                string fullSource = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(artifact.SourcePath));
                string physicalSource = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(fullSource);
                if (ScopedFileExplorer.PathsEqual(fullDest, fullSource) ||
                    ScopedFileExplorer.PathsEqual(physicalDest, physicalSource) ||
                    ScopedFileExplorer.PathsEqual(physicalDest, fullSource) ||
                    ScopedFileExplorer.PathsEqual(fullDest, physicalSource))
                {
                    throw new WorkspaceValidationException(
                        "overwrite_original_denied",
                        $"Refusing to overwrite original source file '{artifact.SourcePath}'. Choose a separate export path or pass allowOverwriteOriginal=true.");
                }
            }

            if (!string.IsNullOrWhiteSpace(artifact.SourceAssetId))
            {
                var srcAsset = GetAsset(artifact.SourceAssetId);
                if (srcAsset is not null && !string.IsNullOrWhiteSpace(srcAsset.ResolvedPath))
                {
                    string fullAssetExt = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(srcAsset.ResolvedPath));
                    string physicalAssetExt = ScopedFileExplorer.ResolvePhysicalPathSegmentWise(fullAssetExt);
                    if (ScopedFileExplorer.PathsEqual(fullDest, fullAssetExt) ||
                        ScopedFileExplorer.PathsEqual(physicalDest, physicalAssetExt) ||
                        ScopedFileExplorer.PathsEqual(physicalDest, fullAssetExt) ||
                        ScopedFileExplorer.PathsEqual(fullDest, physicalAssetExt))
                    {
                        throw new WorkspaceValidationException(
                            "overwrite_original_denied",
                            $"Refusing to overwrite original source asset file '{srcAsset.ResolvedPath}'. Choose a separate export path or pass allowOverwriteOriginal=true.");
                    }
                }
            }
        }

        string? parentDir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        string stagingPath = Path.Combine(parentDir ?? _profileDirectory, $"staging-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(stagingPath, bytes);
            File.Move(stagingPath, fullDest, overwrite: true);
        }
        finally
        {
            if (File.Exists(stagingPath))
            {
                try { File.Delete(stagingPath); } catch { }
            }
        }

        var warnings = new List<string>();
        var staleAnnots = ListArtifactAnnotations(artifact.Id, rev.RevisionNumber).Where(static a => a.IsStale).ToList();
        if (staleAnnots.Count > 0)
            warnings.Add($"{staleAnnots.Count} annotation(s) on earlier revisions were marked stale after anchor edits.");

        return (fullDest, bytes.LongLength, rev.Sha256, warnings);
    }

    // ==================== Internal Artifact Helpers ====================

    private string SaveArtifactBlobAtomically(string sha256, ReadOnlySpan<byte> bytes)
    {
        Directory.CreateDirectory(ArtifactBlobsDirectory);
        string fileName = $"{sha256.ToLowerInvariant()}.blob";
        string finalPath = Path.Combine(ArtifactBlobsDirectory, fileName);
        if (!File.Exists(finalPath) || new FileInfo(finalPath).Length != bytes.Length)
        {
            string stagingPath = Path.Combine(ArtifactBlobsDirectory, $"staging-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var fs = new FileStream(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: false);
                }

                File.Move(stagingPath, finalPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(stagingPath))
                {
                    try { File.Delete(stagingPath); } catch { }
                }
            }
        }

        return $"artifact-blobs/{fileName}";
    }

    private string SavePagePreviewsAndBuildManifest(string sha256, IReadOnlyList<byte[]>? pagePreviewPngs)
    {
        if (pagePreviewPngs is null || pagePreviewPngs.Count == 0)
            return "{}";

        string lowerSha = sha256.ToLowerInvariant();
        string previewDir = Path.Combine(ArtifactPreviewsDirectory, lowerSha);
        Directory.CreateDirectory(previewDir);

        var relPaths = new List<string>(pagePreviewPngs.Count);
        for (int i = 0; i < pagePreviewPngs.Count; i++)
        {
            string pageName = $"page-{i + 1}.png";
            string destPath = Path.Combine(previewDir, pageName);
            if (!File.Exists(destPath))
            {
                string staging = Path.Combine(previewDir, $"staging-{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllBytes(staging, pagePreviewPngs[i]);
                    File.Move(staging, destPath, overwrite: true);
                }
                finally
                {
                    if (File.Exists(staging))
                    {
                        try { File.Delete(staging); } catch { }
                    }
                }
            }

            relPaths.Add($"artifact-previews/{lowerSha}/{pageName}");
        }

        return JsonSerializer.Serialize(new { pageCount = relPaths.Count, pages = relPaths }, DocumentWorkerProtocol.JsonOptions);
    }

    private ArtifactRecord? FindExistingArtifactForSourceInternal(
        string? projectId,
        string? threadId,
        string? sourceAssetId,
        string? sourcePath,
        string sourceSha256,
        string fileName,
        SqliteTransaction? tx)
    {
        var candidates = new List<ArtifactRecord>();
        using (var cmd = Command("""
            SELECT id, project_id, thread_id, task_id, title, file_name, format, media_type,
                   source_asset_id, source_path, source_sha256, current_revision_number,
                   current_revision_id, current_sha256, byte_length, created_utc, updated_utc
            FROM artifacts
            WHERE (($pid IS NULL AND project_id IS NULL) OR project_id = $pid)
            ORDER BY updated_utc DESC;
            """, tx, ("$pid", (object?)projectId ?? DBNull.Value)))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                candidates.Add(ReadArtifactRow(reader));
        }

        foreach (var cand in candidates)
        {
            bool threadScopeMatches = projectId is not null || string.Equals(cand.ThreadId, threadId, StringComparison.Ordinal);
            if (!threadScopeMatches)
                continue;

            if (sourceAssetId is not null && string.Equals(cand.SourceAssetId, sourceAssetId, StringComparison.Ordinal))
                return cand;

            if (sourcePath is not null && cand.SourcePath is not null && ScopedFileExplorer.PathsEqual(cand.SourcePath, sourcePath))
                return cand;

            if (sourceAssetId is null && sourcePath is null &&
                string.Equals(cand.SourceSha256, sourceSha256, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(cand.FileName, fileName, StringComparison.OrdinalIgnoreCase))
            {
                return cand;
            }
        }

        return null;
    }

    private void UpdateAnnotationStalenessOnNewRevisionInternal(
        ArtifactRecord updatedArtifact,
        byte[] newRevisionBytes,
        SqliteTransaction tx)
    {
        var existingAnnots = new List<ArtifactAnnotation>();
        using (var cmd = Command("""
            SELECT id, artifact_id, revision_id, revision_number, anchor_kind, anchor_ref,
                   selected_text, rect_x, rect_y, rect_width, rect_height,
                   author, note, is_stale, created_utc
            FROM artifact_annotations
            WHERE artifact_id = $aid;
            """, tx, ("$aid", updatedArtifact.Id)))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
                existingAnnots.Add(ReadArtifactAnnotationRow(reader));
        }

        if (existingAnnots.Count == 0)
            return;

        foreach (var ann in existingAnnots)
        {
            var sourceRev = GetArtifactRevisionInternal(updatedArtifact.Id, ann.RevisionNumber, tx);
            byte[]? sourceBytes = sourceRev is not null ? TryReadRevisionBytesInternal(sourceRev) : null;
            if (sourceBytes is null)
                continue;

            string oldSig = ExtractAnchorSignature(updatedArtifact.Format, updatedArtifact.FileName, sourceBytes, ann.AnchorKind, ann.AnchorRef);
            string newSig = ExtractAnchorSignature(updatedArtifact.Format, updatedArtifact.FileName, newRevisionBytes, ann.AnchorKind, ann.AnchorRef);

            bool becameStale = string.IsNullOrEmpty(newSig) || !string.Equals(oldSig, newSig, StringComparison.Ordinal);
            Execute("""
                UPDATE artifact_annotations SET is_stale = $stale WHERE id = $id;
                """, tx,
                ("$stale", becameStale ? 1 : 0),
                ("$id", ann.Id));
        }
    }

    private byte[]? TryReadRevisionBytesInternal(ArtifactRevisionRecord rev)
    {
        try
        {
            string full = Path.Combine(_profileDirectory, rev.BlobRelPath.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(full) ? File.ReadAllBytes(full) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string ExtractAnchorSignature(
        ArtifactFormat format,
        string fileName,
        ReadOnlySpan<byte> bytes,
        ArtifactAnchorKind anchorKind,
        string anchorRef)
    {
        try
        {
            string cleanAnchor = anchorRef.Trim();
            switch (format)
            {
                case ArtifactFormat.Docx:
                {
                    var doc = IndependentDocxReader.Inspect(bytes);
                    string digits = new string(cleanAnchor.Where(char.IsAsciiDigit).ToArray());
                    int idx = int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 1 ? n - 1 : 0;
                    return idx >= 0 && idx < doc.Paragraphs.Count ? doc.Paragraphs[idx].PlainText : "";
                }

                case ArtifactFormat.Xlsx:
                {
                    var xl = IndependentXlsxReader.Inspect(bytes);
                    string sheetName = xl.Sheets.FirstOrDefault()?.Name ?? "";
                    string cellRef = cleanAnchor;
                    if (cleanAnchor.Contains('!'))
                    {
                        int bang = cleanAnchor.IndexOf('!');
                        sheetName = cleanAnchor[..bang].Trim('\'');
                        cellRef = cleanAnchor[(bang + 1)..];
                    }

                    cellRef = cellRef.Replace("$", "", StringComparison.Ordinal).ToUpperInvariant();
                    var sh = xl.Sheets.FirstOrDefault(s => string.Equals(s.Name, sheetName, StringComparison.OrdinalIgnoreCase))
                        ?? xl.Sheets.FirstOrDefault();
                    var cell = sh?.Cells.FirstOrDefault(c => string.Equals(c.CellRef, cellRef, StringComparison.OrdinalIgnoreCase));
                    return cell is null ? "" : $"{cell.Formula}|{cell.CachedValue}";
                }

                case ArtifactFormat.Pptx:
                {
                    var ppt = IndependentPptxReader.Inspect(bytes);
                    string digits = new string(cleanAnchor.TakeWhile(static c => c != ':').Where(char.IsAsciiDigit).ToArray());
                    int slideIdx = int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 1 ? n - 1 : 0;
                    return slideIdx >= 0 && slideIdx < ppt.Slides.Count ? ppt.Slides[slideIdx].RawSlideXmlSha256 : "";
                }

                case ArtifactFormat.Pdf:
                {
                    var pdf = IndependentPdfReader.Inspect(bytes);
                    string digits = new string(cleanAnchor.TakeWhile(static c => c != '@').Where(char.IsAsciiDigit).ToArray());
                    int pageIdx = int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && n >= 1 ? n - 1 : 0;
                    return pageIdx >= 0 && pageIdx < pdf.Pages.Count ? pdf.Pages[pageIdx].ContentStreamSha256 : "";
                }

                default:
                {
                    string text = TextAndStructuredArtifactEngine.NormalizeLineEndings(TextAndStructuredArtifactEngine.DecodeTextBestEffort(bytes));
                    if (anchorKind == ArtifactAnchorKind.Cell && format == ArtifactFormat.Csv)
                    {
                        var csv = TextAndStructuredArtifactEngine.ParseCsv(text, fileName.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase) ? '\t' : ',');
                        string digits = new string(cleanAnchor.Where(char.IsAsciiDigit).ToArray());
                        int rowIdx = int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) && r >= 1 ? r - 1 : 0;
                        return rowIdx >= 0 && rowIdx < csv.Rows.Count ? string.Join("|", csv.Rows[rowIdx]) : "";
                    }

                    string[] lines = text.Split('\n');
                    var lineNums = cleanAnchor
                        .Split(['-', ':', ',', 'L', 'l', 'p'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : -1)
                        .Where(static v => v >= 1)
                        .ToList();
                    if (lineNums.Count >= 1)
                    {
                        int start = Math.Clamp(lineNums[0] - 1, 0, Math.Max(0, lines.Length - 1));
                        int end = lineNums.Count >= 2 ? Math.Clamp(lineNums[1] - 1, start, Math.Max(0, lines.Length - 1)) : start;
                        if (lines.Length == 0) return "";
                        return string.Join("\n", lines[start..(end + 1)]);
                    }

                    return text;
                }
            }
        }
        catch
        {
            return Convert.ToHexStringLower(SHA256.HashData(bytes));
        }
    }

    private void InsertArtifactInternal(ArtifactRecord a, SqliteTransaction tx)
    {
        Execute("""
            INSERT INTO artifacts (
                id, project_id, thread_id, task_id, title, file_name, format, media_type,
                source_asset_id, source_path, source_sha256, current_revision_number,
                current_revision_id, current_sha256, byte_length, created_utc, updated_utc
            )
            VALUES (
                $id, $pid, $tid, $taskId, $title, $fileName, $format, $mediaType,
                $srcAsset, $srcPath, $srcSha, $revNum,
                $revId, $curSha, $byteLen, $created, $updated
            );
            """, tx,
            ("$id", a.Id),
            ("$pid", (object?)a.ProjectId ?? DBNull.Value),
            ("$tid", (object?)a.ThreadId ?? DBNull.Value),
            ("$taskId", (object?)a.TaskId ?? DBNull.Value),
            ("$title", a.Title),
            ("$fileName", a.FileName),
            ("$format", ArtifactFormatters.FormatArtifactFormat(a.Format)),
            ("$mediaType", a.MediaType),
            ("$srcAsset", (object?)a.SourceAssetId ?? DBNull.Value),
            ("$srcPath", (object?)a.SourcePath ?? DBNull.Value),
            ("$srcSha", (object?)a.SourceSha256 ?? DBNull.Value),
            ("$revNum", a.CurrentRevisionNumber),
            ("$revId", a.CurrentRevisionId),
            ("$curSha", a.CurrentSha256),
            ("$byteLen", a.ByteLength),
            ("$created", a.CreatedUtc),
            ("$updated", a.UpdatedUtc));
    }

    private void InsertArtifactRevisionInternal(ArtifactRevisionRecord r, SqliteTransaction tx)
    {
        Execute("""
            INSERT INTO artifact_revisions (
                id, artifact_id, revision_number, sha256, byte_length, blob_rel_path,
                preview_manifest_json, author_kind, author_label, operation_kind,
                change_summary, metadata_json, turn_id, agent_run_id, created_utc
            )
            VALUES (
                $id, $artId, $revNum, $sha, $byteLen, $blobRel,
                $manifest, $authorKind, $authorLabel, $opKind,
                $summary, $meta, $turnId, $runId, $created
            );
            """, tx,
            ("$id", r.Id),
            ("$artId", r.ArtifactId),
            ("$revNum", r.RevisionNumber),
            ("$sha", r.Sha256),
            ("$byteLen", r.ByteLength),
            ("$blobRel", r.BlobRelPath),
            ("$manifest", r.PreviewManifestJson),
            ("$authorKind", ArtifactFormatters.FormatAuthorKind(r.AuthorKind)),
            ("$authorLabel", r.AuthorLabel),
            ("$opKind", r.OperationKind),
            ("$summary", r.ChangeSummary),
            ("$meta", r.MetadataJson),
            ("$turnId", (object?)r.TurnId ?? DBNull.Value),
            ("$runId", (object?)r.AgentRunId ?? DBNull.Value),
            ("$created", r.CreatedUtc));
    }

    private ArtifactRecord? GetArtifactInternal(string id, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, project_id, thread_id, task_id, title, file_name, format, media_type,
                   source_asset_id, source_path, source_sha256, current_revision_number,
                   current_revision_id, current_sha256, byte_length, created_utc, updated_utc
            FROM artifacts
            WHERE id = $id;
            """, tx, ("$id", id));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadArtifactRow(reader) : null;
    }

    private ArtifactRevisionRecord? GetArtifactRevisionInternal(string artifactId, int revisionNumber, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, artifact_id, revision_number, sha256, byte_length, blob_rel_path,
                   preview_manifest_json, author_kind, author_label, operation_kind,
                   change_summary, metadata_json, turn_id, agent_run_id, created_utc
            FROM artifact_revisions
            WHERE artifact_id = $aid AND revision_number = $revNum;
            """, tx, ("$aid", artifactId), ("$revNum", revisionNumber));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadArtifactRevisionRow(reader) : null;
    }

    private static ArtifactRecord ReadArtifactRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        ProjectId: r.IsDBNull(1) ? null : r.GetString(1),
        ThreadId: r.IsDBNull(2) ? null : r.GetString(2),
        TaskId: r.IsDBNull(3) ? null : r.GetString(3),
        Title: r.GetString(4),
        FileName: r.GetString(5),
        Format: ArtifactFormatters.ParseArtifactFormat(r.GetString(6)),
        MediaType: r.GetString(7),
        SourceAssetId: r.IsDBNull(8) ? null : r.GetString(8),
        SourcePath: r.IsDBNull(9) ? null : r.GetString(9),
        SourceSha256: r.IsDBNull(10) ? null : r.GetString(10),
        CurrentRevisionNumber: r.GetInt32(11),
        CurrentRevisionId: r.GetString(12),
        CurrentSha256: r.GetString(13),
        ByteLength: r.GetInt64(14),
        CreatedUtc: r.GetInt64(15),
        UpdatedUtc: r.GetInt64(16));

    private static ArtifactRevisionRecord ReadArtifactRevisionRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        ArtifactId: r.GetString(1),
        RevisionNumber: r.GetInt32(2),
        Sha256: r.GetString(3),
        ByteLength: r.GetInt64(4),
        BlobRelPath: r.GetString(5),
        PreviewManifestJson: r.GetString(6),
        AuthorKind: ArtifactFormatters.ParseAuthorKind(r.GetString(7)),
        AuthorLabel: r.GetString(8),
        OperationKind: r.GetString(9),
        ChangeSummary: r.GetString(10),
        MetadataJson: r.GetString(11),
        TurnId: r.IsDBNull(12) ? null : r.GetString(12),
        AgentRunId: r.IsDBNull(13) ? null : r.GetString(13),
        CreatedUtc: r.GetInt64(14));

    private static ArtifactAnnotation ReadArtifactAnnotationRow(SqliteDataReader r)
    {
        ArtifactRect? rect = !r.IsDBNull(7) && !r.IsDBNull(8) && !r.IsDBNull(9) && !r.IsDBNull(10)
            ? new ArtifactRect(r.GetDouble(7), r.GetDouble(8), r.GetDouble(9), r.GetDouble(10))
            : null;

        return new ArtifactAnnotation(
            Id: r.GetString(0),
            ArtifactId: r.GetString(1),
            RevisionId: r.GetString(2),
            RevisionNumber: r.GetInt32(3),
            AnchorKind: ArtifactFormatters.ParseAnchorKind(r.GetString(4)),
            AnchorRef: r.GetString(5),
            SelectedText: r.IsDBNull(6) ? null : r.GetString(6),
            Rect: rect,
            Author: r.GetString(11),
            Note: r.GetString(12),
            IsStale: r.GetInt64(13) != 0,
            CreatedUtc: r.GetInt64(14));
    }

    private static ConversationArtifactCard ReadConversationCardRow(SqliteDataReader r) => new(
        Id: r.GetString(0),
        ThreadId: r.GetString(1),
        TurnId: r.IsDBNull(2) ? null : r.GetString(2),
        ProjectId: r.IsDBNull(3) ? null : r.GetString(3),
        TaskId: r.IsDBNull(4) ? null : r.GetString(4),
        AgentRunId: r.IsDBNull(5) ? null : r.GetString(5),
        ArtifactId: r.GetString(6),
        RevisionId: r.GetString(7),
        RevisionNumber: r.GetInt32(8),
        Title: r.GetString(9),
        FileName: r.GetString(10),
        Format: ArtifactFormatters.ParseArtifactFormat(r.GetString(11)),
        ActionLabel: r.GetString(12),
        Summary: r.GetString(13),
        CreatedUtc: r.GetInt64(14));

    internal void CompleteArtifactWorkStep(
        string stepId,
        string outcomeSummary,
        string? resultSha256 = null)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            return;

        string trimmedStepId = stepId.Trim();
        lock (_gate)
        {
            long now = NowUtcMs();
            using var tx = BeginTransaction();
            var existing = GetWorkStepInternal(trimmedStepId, tx);
            if (existing is null || existing.Status == WorkStepStatus.Cancelled)
                return;

            Execute("""
                UPDATE work_steps
                SET status = 'completed',
                    execution_count = execution_count + 1,
                    outcome_summary = $summary,
                    result_sha256 = COALESCE($sha, result_sha256),
                    error_code = NULL,
                    updated_utc = $updated
                WHERE id = $id AND status <> 'cancelled';
                """, tx,
                ("$summary", outcomeSummary ?? ""),
                ("$sha", (object?)NormalizeNullableId(resultSha256) ?? DBNull.Value),
                ("$updated", now),
                ("$id", trimmedStepId));

            Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';", tx,
                ("$updated", now),
                ("$tid", existing.TaskId));

            AppendWorkHistoryEventInternal(
                taskId: existing.TaskId,
                stepId: existing.Id,
                operationId: existing.OperationId,
                eventKind: "artifact_step_completed",
                status: "completed",
                summary: string.IsNullOrWhiteSpace(outcomeSummary) ? $"Completed artifact step '{existing.Title}'." : outcomeSummary.Trim(),
                detailsJson: null,
                createdUtc: now,
                transaction: tx);

            tx.Commit();
        }
    }

    internal void MarkArtifactWorkStepDeniedOrFailed(
        string stepId,
        bool denied,
        string outcomeSummary,
        string? errorCode = null)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            return;

        string trimmedStepId = stepId.Trim();
        string statusText = denied ? "denied" : "failed";
        lock (_gate)
        {
            long now = NowUtcMs();
            using var tx = BeginTransaction();
            var existing = GetWorkStepInternal(trimmedStepId, tx);
            if (existing is null || existing.Status == WorkStepStatus.Cancelled)
                return;

            Execute("""
                UPDATE work_steps
                SET status = $status,
                    outcome_summary = $summary,
                    error_code = $err,
                    updated_utc = $updated
                WHERE id = $id AND status <> 'cancelled';
                """, tx,
                ("$status", statusText),
                ("$summary", outcomeSummary ?? ""),
                ("$err", (object?)NormalizeNullableId(errorCode) ?? DBNull.Value),
                ("$updated", now),
                ("$id", trimmedStepId));

            AppendWorkHistoryEventInternal(
                taskId: existing.TaskId,
                stepId: existing.Id,
                operationId: existing.OperationId,
                eventKind: denied ? "artifact_step_denied" : "artifact_step_failed",
                status: statusText,
                summary: string.IsNullOrWhiteSpace(outcomeSummary) ? $"Artifact step '{existing.Title}' {statusText}." : outcomeSummary.Trim(),
                detailsJson: null,
                createdUtc: now,
                transaction: tx);

            tx.Commit();
        }
    }

    private static string? NormalizeNullableId(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : id.Trim();
}
