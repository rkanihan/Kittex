using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Kittex.Core;

public sealed partial class WorkspaceStore
{
    public string ConnectorBlobsDirectory => Path.Combine(_profileDirectory, "connector-blobs");

    public string ConnectorGrantsDirectory => Path.Combine(_profileDirectory, "connector-grants");

    private void EnsureConnectorSchema(SqliteTransaction transaction)
    {
        Execute("""
            CREATE TABLE IF NOT EXISTS mcp_servers (
                id TEXT PRIMARY KEY NOT NULL,
                display_name TEXT NOT NULL,
                transport_kind TEXT NOT NULL CHECK(transport_kind IN ('stdio', 'streamable_http')),
                command TEXT,
                arguments_json TEXT NOT NULL DEFAULT '[]',
                working_directory TEXT,
                endpoint_url TEXT,
                endpoint_origin TEXT,
                requested_protocol_version TEXT NOT NULL DEFAULT '2025-03-26',
                negotiated_protocol_version TEXT,
                server_name TEXT,
                server_version TEXT,
                capabilities_json TEXT NOT NULL DEFAULT '{}',
                status TEXT NOT NULL DEFAULT 'disconnected' CHECK(status IN ('disconnected', 'connected', 'faulted', 'revoked', 'auth_required')),
                last_pid INTEGER,
                last_error_code TEXT,
                last_error_message TEXT,
                credential_revision INTEGER NOT NULL DEFAULT 0,
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_mcp_servers_updated ON mcp_servers(updated_utc DESC);

            CREATE TABLE IF NOT EXISTS project_mcp_bindings (
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                server_id TEXT NOT NULL REFERENCES mcp_servers(id) ON DELETE CASCADE,
                is_enabled INTEGER NOT NULL DEFAULT 1 CHECK(is_enabled IN (0, 1)),
                updated_utc INTEGER NOT NULL,
                PRIMARY KEY (project_id, server_id)
            );
            CREATE INDEX IF NOT EXISTS idx_project_mcp_bindings_server ON project_mcp_bindings(server_id);

            CREATE TABLE IF NOT EXISTS plugin_registrations (
                id TEXT PRIMARY KEY NOT NULL,
                manifest_path TEXT NOT NULL,
                schema_version TEXT NOT NULL,
                display_name TEXT NOT NULL,
                version TEXT NOT NULL,
                description TEXT NOT NULL DEFAULT '',
                publisher_name TEXT NOT NULL,
                publisher_domain TEXT NOT NULL DEFAULT '',
                publisher_verified INTEGER NOT NULL DEFAULT 0 CHECK(publisher_verified IN (0, 1)),
                publisher_contact TEXT NOT NULL DEFAULT '',
                entry_kind TEXT NOT NULL DEFAULT 'isolated_worker',
                entry_target TEXT NOT NULL DEFAULT 'builtin.fixture',
                requested_capabilities_json TEXT NOT NULL DEFAULT '[]',
                manifest_json TEXT NOT NULL DEFAULT '{}',
                manifest_sha256 TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'disabled' CHECK(status IN ('disabled', 'enabled', 'faulted')),
                last_host_pid INTEGER,
                last_error_code TEXT,
                last_error_message TEXT,
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_plugin_registrations_updated ON plugin_registrations(updated_utc DESC);

            CREATE TABLE IF NOT EXISTS project_plugin_bindings (
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                plugin_id TEXT NOT NULL REFERENCES plugin_registrations(id) ON DELETE CASCADE,
                is_enabled INTEGER NOT NULL DEFAULT 1 CHECK(is_enabled IN (0, 1)),
                approved_capabilities_json TEXT NOT NULL DEFAULT '[]',
                updated_utc INTEGER NOT NULL,
                PRIMARY KEY (project_id, plugin_id)
            );
            CREATE INDEX IF NOT EXISTS idx_project_plugin_bindings_plugin ON project_plugin_bindings(plugin_id);

            CREATE TABLE IF NOT EXISTS cloud_connectors (
                id TEXT PRIMARY KEY NOT NULL,
                provider_kind TEXT NOT NULL DEFAULT 'pilot_cloud_files',
                display_name TEXT NOT NULL,
                endpoint_base_url TEXT NOT NULL,
                endpoint_origin TEXT NOT NULL,
                authorization_endpoint TEXT NOT NULL,
                token_endpoint TEXT NOT NULL,
                revocation_endpoint TEXT,
                client_id TEXT NOT NULL,
                granted_scopes_json TEXT NOT NULL DEFAULT '[]',
                account_label TEXT,
                lifecycle_state TEXT NOT NULL DEFAULT 'disconnected' CHECK(lifecycle_state IN ('disconnected', 'consent_pending', 'active', 'reconsent_required', 'revoked', 'expired', 'faulted')),
                credential_revision INTEGER NOT NULL DEFAULT 0,
                last_error_code TEXT,
                last_error_message TEXT,
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_cloud_connectors_updated ON cloud_connectors(updated_utc DESC);

            CREATE TABLE IF NOT EXISTS project_connector_bindings (
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                connector_id TEXT NOT NULL REFERENCES cloud_connectors(id) ON DELETE CASCADE,
                is_enabled INTEGER NOT NULL DEFAULT 1 CHECK(is_enabled IN (0, 1)),
                updated_utc INTEGER NOT NULL,
                PRIMARY KEY (project_id, connector_id)
            );
            CREATE INDEX IF NOT EXISTS idx_project_connector_bindings_connector ON project_connector_bindings(connector_id);

            CREATE TABLE IF NOT EXISTS external_citations (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                thread_id TEXT,
                turn_id TEXT,
                task_id TEXT,
                source_kind TEXT NOT NULL CHECK(source_kind IN ('mcp_stdio', 'mcp_http', 'plugin', 'cloud_connector')),
                provider_id TEXT NOT NULL,
                provider_label TEXT NOT NULL,
                resource_uri TEXT NOT NULL,
                remote_item_id TEXT,
                title TEXT NOT NULL,
                media_type TEXT NOT NULL DEFAULT 'text/plain',
                remote_revision_id TEXT,
                content_sha256 TEXT NOT NULL,
                byte_length INTEGER NOT NULL CHECK(byte_length >= 0),
                cached_blob_rel_path TEXT NOT NULL,
                excerpt TEXT NOT NULL DEFAULT '',
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_external_citations_project ON external_citations(project_id, updated_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_external_citations_thread ON external_citations(project_id, thread_id, updated_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_external_citations_resource ON external_citations(project_id, source_kind, provider_id, resource_uri);

            CREATE TABLE IF NOT EXISTS connector_writeback_records (
                id TEXT PRIMARY KEY NOT NULL,
                project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                connector_id TEXT NOT NULL REFERENCES cloud_connectors(id) ON DELETE CASCADE,
                citation_id TEXT REFERENCES external_citations(id) ON DELETE SET NULL,
                task_id TEXT,
                step_id TEXT,
                approval_id TEXT,
                grant_id TEXT,
                remote_item_id TEXT NOT NULL,
                resource_uri TEXT NOT NULL,
                title TEXT NOT NULL,
                base_revision_id TEXT NOT NULL,
                base_sha256 TEXT NOT NULL,
                proposed_sha256 TEXT NOT NULL,
                proposed_blob_rel_path TEXT NOT NULL,
                status TEXT NOT NULL CHECK(status IN ('staged', 'awaiting_approval', 'committed', 'conflict_preserved', 'denied', 'failed')),
                resulting_revision_id TEXT,
                conflict_remote_revision_id TEXT,
                conflict_remote_sha256 TEXT,
                conflict_remote_blob_rel_path TEXT,
                conflict_copy_uri TEXT,
                conflict_artifact_id TEXT,
                diff_text TEXT NOT NULL DEFAULT '',
                summary TEXT NOT NULL DEFAULT '',
                created_utc INTEGER NOT NULL,
                updated_utc INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_connector_writebacks_project ON connector_writeback_records(project_id, updated_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_connector_writebacks_connector ON connector_writeback_records(connector_id, updated_utc DESC);
            """, transaction);
    }

    // ==================== Content-Addressed Connector Blobs ====================

    public (string Sha256, string RelativeBlobPath) SaveConnectorBlobAtomically(ReadOnlySpan<byte> bytes)
    {
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string blobsDir = ConnectorBlobsDirectory;
        Directory.CreateDirectory(blobsDir);

        string fileName = $"{sha256}.blob";
        string fullPath = Path.Combine(blobsDir, fileName);
        if (!File.Exists(fullPath))
        {
            string staging = Path.Combine(blobsDir, $"{sha256}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var fs = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: false);
                }

                File.Move(staging, fullPath, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(staging))
                        File.Delete(staging);
                }
                catch (IOException)
                {
                }
            }
        }

        return (sha256, $"connector-blobs/{fileName}");
    }

    public byte[] ReadConnectorBlobBytes(string relativeOrFullBlobPath)
    {
        if (string.IsNullOrWhiteSpace(relativeOrFullBlobPath))
            throw new WorkspaceValidationException("invalid_argument", "Connector blob path is required.");

        string raw = relativeOrFullBlobPath.Trim();
        string fullPath = Path.IsPathRooted(raw)
            ? Path.GetFullPath(raw)
            : Path.GetFullPath(Path.Combine(_profileDirectory, raw.Replace('/', Path.DirectorySeparatorChar)));

        string canonicalBlobsDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(ConnectorBlobsDirectory));
        if (!ScopedFileExplorer.IsSameOrDescendantPath(fullPath, canonicalBlobsDir))
        {
            throw new WorkspaceScopeException("Connector blob path resolves outside the connector-blobs directory.");
        }

        if (!File.Exists(fullPath))
            throw new WorkspaceNotFoundException("blob_not_found", $"Cached connector snapshot '{relativeOrFullBlobPath}' was not found.");

        return File.ReadAllBytes(fullPath);
    }

    // ==================== Rootless-Safe Virtual Connector Grant Paths & Helpers ====================

    public string GetConnectorProjectGrantRoot(string projectId)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");

        string projectSeg = ConnectorFormatters.BuildCollisionFreeGrantSegment(projectId.Trim(), "project");
        return ScopedFileExplorer.TrimTrailingSeparator(
            Path.GetFullPath(Path.Combine(_profileDirectory, "connector-grants", projectSeg)));
    }

    public string GetMcpServerGrantRoot(string projectId, string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
            throw new WorkspaceValidationException("invalid_argument", "MCP server ID is required.");

        string root = GetConnectorProjectGrantRoot(projectId);
        string serverSeg = ConnectorFormatters.BuildCollisionFreeGrantSegment(serverId.Trim(), "server");
        return Path.Combine(root, "mcp", serverSeg);
    }

    public string GetMcpToolGrantPath(string projectId, string serverId, string? toolName = null)
    {
        string serverRoot = GetMcpServerGrantRoot(projectId, serverId);
        if (string.IsNullOrWhiteSpace(toolName))
            return serverRoot;

        string toolSeg = ConnectorFormatters.BuildCollisionFreeGrantSegment(toolName.Trim(), "tool");
        return Path.Combine(serverRoot, toolSeg);
    }

    public string GetPluginGrantRoot(string projectId, string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new WorkspaceValidationException("invalid_argument", "Plugin ID is required.");

        string root = GetConnectorProjectGrantRoot(projectId);
        string pluginSeg = ConnectorFormatters.BuildCollisionFreeGrantSegment(pluginId.Trim(), "plugin");
        return Path.Combine(root, "plugin", pluginSeg);
    }

    public string GetPluginToolGrantPath(string projectId, string pluginId, string? toolName = null)
    {
        string pluginRoot = GetPluginGrantRoot(projectId, pluginId);
        if (string.IsNullOrWhiteSpace(toolName))
            return pluginRoot;

        string toolSeg = ConnectorFormatters.BuildCollisionFreeGrantSegment(toolName.Trim(), "tool");
        return Path.Combine(pluginRoot, toolSeg);
    }

    public string GetCloudConnectorGrantRoot(string projectId, string connectorId)
    {
        if (string.IsNullOrWhiteSpace(connectorId))
            throw new WorkspaceValidationException("invalid_argument", "Connector ID is required.");

        string root = GetConnectorProjectGrantRoot(projectId);
        string connectorSeg = ConnectorFormatters.BuildCollisionFreeGrantSegment(connectorId.Trim(), "connector");
        return Path.Combine(root, "cloud", connectorSeg);
    }

    public string GetCloudWriteGrantPath(string projectId, string connectorId, string? remoteItemId = null)
    {
        string connectorRoot = GetCloudConnectorGrantRoot(projectId, connectorId);
        if (string.IsNullOrWhiteSpace(remoteItemId))
            return connectorRoot;

        string itemSeg = ConnectorFormatters.BuildCollisionFreeGrantSegment(remoteItemId.Trim(), "item");
        return Path.Combine(connectorRoot, itemSeg);
    }

    public string NormalizeConnectorVirtualScopePath(string projectId, string? virtualScopePath)
    {
        string grantRoot = GetConnectorProjectGrantRoot(projectId);
        string raw = (virtualScopePath ?? "").Trim();
        if (raw.IndexOf('\0') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Virtual grant scope path contains invalid NUL characters.");

        if (raw.Length == 0 || raw is "." or "./" or ".\\")
            return grantRoot;

        if ((raw.StartsWith(@"\\", StringComparison.Ordinal) || raw.StartsWith("//", StringComparison.Ordinal)) &&
            !grantRoot.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new WorkspaceScopeException("UNC network paths are not permitted in virtual connector grant scopes.");
        }

        bool hasRootedDrivePrefix = raw.Length >= 2 &&
            char.IsAsciiLetter(raw[0]) &&
            raw[1] == ':' &&
            (raw.Length == 2 || raw[2] == '\\' || raw[2] == '/');
        int colonScanStart = hasRootedDrivePrefix ? 2 : 0;
        if (raw.IndexOf(':', colonScanStart) >= 0)
        {
            throw new WorkspaceValidationException("invalid_argument", "Virtual connector grant scope paths must not contain URI schemes or colons.");
        }

        string candidateFull;
        try
        {
            candidateFull = Path.IsPathRooted(raw)
                ? ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(raw))
                : ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(Path.Combine(grantRoot, raw)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid virtual connector grant scope path '{raw}'.", ex);
        }

        if (!ScopedFileExplorer.IsSameOrDescendantPath(candidateFull, grantRoot))
        {
            throw new WorkspaceScopeException(
                $"Virtual connector grant scope '{raw}' resolves outside project '{projectId}' connector grant root.");
        }

        return candidateFull;
    }

    public WorkGrantRecord RecordConnectorWorkGrant(
        string projectId,
        string capability,
        string? scopeKind,
        string decision,
        string? virtualScopePath = null,
        string? operationId = null,
        string? taskId = null,
        string? stepId = null,
        string? reason = null)
    {
        WorkCapability parsedCap = WorkFormatters.ParseCapability(capability);
        WorkGrantDecision parsedDecision = WorkFormatters.ParseGrantDecision(decision);
        WorkGrantScopeKind parsedScope = !string.IsNullOrWhiteSpace(scopeKind)
            ? WorkFormatters.ParseGrantScopeKind(scopeKind)
            : (WorkFormatters.TryInferScopeKindFromDecision(decision)
               ?? throw new WorkspaceValidationException("invalid_argument", "Grant scope kind is required."));

        return RecordConnectorWorkGrant(
            projectId: projectId,
            capability: parsedCap,
            scopeKind: parsedScope,
            decision: parsedDecision,
            virtualScopePath: virtualScopePath,
            operationId: operationId,
            taskId: taskId,
            stepId: stepId,
            reason: reason);
    }

    public WorkGrantRecord RecordConnectorWorkGrant(
        string projectId,
        WorkCapability capability,
        WorkGrantScopeKind scopeKind,
        WorkGrantDecision decision,
        string? virtualScopePath = null,
        string? operationId = null,
        string? taskId = null,
        string? stepId = null,
        string? reason = null)
    {
        var project = RequireProject(projectId);
        string resolvedVirtualPath = NormalizeConnectorVirtualScopePath(project.Id, virtualScopePath);

        return InsertWorkGrant(
            projectId: project.Id,
            taskId: taskId,
            stepId: stepId,
            operationId: operationId,
            scopeKind: scopeKind,
            capability: capability,
            resolvedScopePath: resolvedVirtualPath,
            decision: decision,
            reason: reason);
    }

    public WorkGrantCheckResult CheckAndConsumeConnectorWorkGrant(
        string projectId,
        WorkCapability capability,
        string? targetVirtualPath = null,
        string? operationId = null,
        string? explicitGrantId = null,
        string? taskId = null,
        string? stepId = null,
        bool consumeOnce = false)
    {
        var project = RequireProject(projectId);
        string resolvedTargetPath = NormalizeConnectorVirtualScopePath(project.Id, targetVirtualPath);
        string? trimmedOpId = string.IsNullOrWhiteSpace(operationId) ? null : operationId.Trim();
        string? trimmedTaskId = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
        string? trimmedStepId = string.IsNullOrWhiteSpace(stepId) ? null : stepId.Trim();

        if (trimmedStepId is not null && (trimmedTaskId is null || trimmedOpId is null))
        {
            if (GetWorkStep(trimmedStepId) is { } linkedStep &&
                GetWorkTask(linkedStep.TaskId) is { } linkedTask &&
                string.Equals(linkedTask.ProjectId, project.Id, StringComparison.Ordinal))
            {
                trimmedTaskId ??= linkedStep.TaskId;
                trimmedOpId ??= linkedStep.OperationId;
            }
        }

        WorkGrantCheckResult result = EvaluateConnectorGrantCore(
            projectId: project.Id,
            capability: capability,
            resolvedTargetPath: resolvedTargetPath,
            trimmedOpId: trimmedOpId,
            explicitGrantId: explicitGrantId,
            trimmedTaskId: trimmedTaskId,
            trimmedStepId: trimmedStepId);

        if (result.Allowed && consumeOnce && result.Grant is { ScopeKind: WorkGrantScopeKind.Once } onceGrant)
        {
            lock (_gate)
            {
                long now = NowUtcMs();
                using var tx = BeginTransaction();
                using var checkCmd = Command(
                    "SELECT consumed, revoked FROM work_grants WHERE id = $id;",
                    tx,
                    ("$id", onceGrant.Id));
                using var rdr = checkCmd.ExecuteReader();
                if (!rdr.Read() || rdr.GetInt64(0) != 0 || rdr.GetInt64(1) != 0)
                {
                    tx.Commit();
                    return new WorkGrantCheckResult(false, GetWorkGrantInternal(onceGrant.Id, null), resolvedTargetPath);
                }

                rdr.Close();
                Execute(
                    "UPDATE work_grants SET consumed = 1, updated_utc = $updated WHERE id = $id;",
                    tx,
                    ("$updated", now),
                    ("$id", onceGrant.Id));
                var updatedGrant = GetWorkGrantInternal(onceGrant.Id, tx);
                tx.Commit();
                return new WorkGrantCheckResult(true, updatedGrant, resolvedTargetPath);
            }
        }

        return result;
    }

    private WorkGrantCheckResult EvaluateConnectorGrantCore(
        string projectId,
        WorkCapability capability,
        string resolvedTargetPath,
        string? trimmedOpId,
        string? explicitGrantId,
        string? trimmedTaskId,
        string? trimmedStepId)
    {
        static bool IsVirtualTargetCovered(WorkGrantRecord grant, string targetPath)
        {
            string scope = ScopedFileExplorer.TrimTrailingSeparator(grant.ResolvedScopePath);
            return ScopedFileExplorer.IsSameOrDescendantPath(targetPath, scope);
        }

        static bool MatchesOnceBinding(WorkGrantRecord grant, string? taskId, string? stepId)
        {
            if (grant.TaskId is not null && !string.Equals(grant.TaskId, taskId, StringComparison.Ordinal))
                return false;
            if (grant.StepId is not null && !string.Equals(grant.StepId, stepId, StringComparison.Ordinal))
                return false;
            return true;
        }

        static WorkGrantRecord? FindBestProjectScope(
            List<(long RowId, WorkGrantRecord Grant)> candidates,
            WorkCapability cap,
            string targetPath) =>
            candidates
                .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.ProjectScope &&
                            c.Grant.Capability == cap &&
                            IsVirtualTargetCovered(c.Grant, targetPath))
                .OrderByDescending(c => ScopedFileExplorer.TrimTrailingSeparator(c.Grant.ResolvedScopePath).Length)
                .ThenByDescending(c => c.Grant.Decision == WorkGrantDecision.Deny ? 1 : 0)
                .ThenByDescending(c => c.Grant.CreatedUtc)
                .ThenByDescending(c => c.RowId)
                .Select(c => c.Grant)
                .FirstOrDefault();

        var candidates = ListUnrevokedProjectGrantsWithRowId(projectId);

        if (!string.IsNullOrWhiteSpace(explicitGrantId))
        {
            var explicitGrant = RequireWorkGrant(explicitGrantId);
            bool matchesProject = string.Equals(explicitGrant.ProjectId, projectId, StringComparison.Ordinal);
            bool matchesCap = explicitGrant.Capability == capability;
            bool activeAllow = !explicitGrant.Revoked && explicitGrant.Decision == WorkGrantDecision.Allow;
            bool inScope = matchesProject && IsVirtualTargetCovered(explicitGrant, resolvedTargetPath);
            bool onceValid = explicitGrant.ScopeKind != WorkGrantScopeKind.Once ||
                (!explicitGrant.Consumed &&
                 trimmedOpId is not null &&
                 string.Equals(explicitGrant.OperationId, trimmedOpId, StringComparison.Ordinal) &&
                 MatchesOnceBinding(explicitGrant, trimmedTaskId, trimmedStepId));

            if (!(matchesProject && matchesCap && activeAllow && inScope && onceValid))
                return new WorkGrantCheckResult(false, explicitGrant, resolvedTargetPath);

            if (trimmedOpId is not null)
            {
                var onceDeny = candidates
                    .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.Once &&
                                c.Grant.Capability == capability &&
                                string.Equals(c.Grant.OperationId, trimmedOpId, StringComparison.Ordinal) &&
                                IsVirtualTargetCovered(c.Grant, resolvedTargetPath) &&
                                c.Grant.Decision == WorkGrantDecision.Deny)
                    .OrderByDescending(c => c.Grant.CreatedUtc)
                    .ThenByDescending(c => c.RowId)
                    .Select(c => c.Grant)
                    .FirstOrDefault();
                if (onceDeny is not null)
                    return new WorkGrantCheckResult(false, onceDeny, resolvedTargetPath);
            }

            var bestScope = FindBestProjectScope(candidates, capability, resolvedTargetPath);
            if (bestScope is { Decision: WorkGrantDecision.Deny } scopeDeny)
            {
                if (explicitGrant.ScopeKind == WorkGrantScopeKind.ProjectScope ||
                    ScopedFileExplorer.TrimTrailingSeparator(scopeDeny.ResolvedScopePath).Length >=
                    ScopedFileExplorer.TrimTrailingSeparator(explicitGrant.ResolvedScopePath).Length)
                {
                    return new WorkGrantCheckResult(false, scopeDeny, resolvedTargetPath);
                }
            }

            return new WorkGrantCheckResult(true, explicitGrant, resolvedTargetPath);
        }

        if (trimmedOpId is not null)
        {
            var onceMatches = candidates
                .Where(c => c.Grant.ScopeKind == WorkGrantScopeKind.Once &&
                            c.Grant.Capability == capability &&
                            string.Equals(c.Grant.OperationId, trimmedOpId, StringComparison.Ordinal) &&
                            IsVirtualTargetCovered(c.Grant, resolvedTargetPath) &&
                            (c.Grant.Decision == WorkGrantDecision.Deny ||
                             MatchesOnceBinding(c.Grant, trimmedTaskId, trimmedStepId)))
                .OrderByDescending(c => c.Grant.CreatedUtc)
                .ThenByDescending(c => c.RowId)
                .Select(c => c.Grant)
                .ToList();

            if (onceMatches.Count > 0)
            {
                if (onceMatches[0].Decision == WorkGrantDecision.Deny)
                    return new WorkGrantCheckResult(false, onceMatches[0], resolvedTargetPath);

                // Still honor narrower ProjectScope Deny if one exists
                var narrowDeny = FindBestProjectScope(candidates, capability, resolvedTargetPath);
                var unconsumedAllow = onceMatches.FirstOrDefault(g => g.Decision == WorkGrantDecision.Allow && !g.Consumed);
                if (unconsumedAllow is not null)
                {
                    if (narrowDeny is { Decision: WorkGrantDecision.Deny } &&
                        ScopedFileExplorer.TrimTrailingSeparator(narrowDeny.ResolvedScopePath).Length >
                        ScopedFileExplorer.TrimTrailingSeparator(unconsumedAllow.ResolvedScopePath).Length)
                    {
                        return new WorkGrantCheckResult(false, narrowDeny, resolvedTargetPath);
                    }

                    return new WorkGrantCheckResult(true, unconsumedAllow, resolvedTargetPath);
                }
            }
        }

        var bestProjectGrant = FindBestProjectScope(candidates, capability, resolvedTargetPath);
        if (bestProjectGrant is not null)
        {
            return new WorkGrantCheckResult(
                Allowed: bestProjectGrant.Decision == WorkGrantDecision.Allow,
                Grant: bestProjectGrant,
                ResolvedTargetPath: resolvedTargetPath);
        }

        return new WorkGrantCheckResult(false, null, resolvedTargetPath);
    }

    public WorkStep TransitionConnectorWorkStep(
        string stepId,
        WorkStepStatus status,
        string outcomeSummary,
        string? resultSha256 = null,
        string? errorCode = null,
        bool incrementExecutionCount = false,
        string? historyEventKind = null,
        string? approvalOrGrantId = null)
    {
        if (string.IsNullOrWhiteSpace(stepId))
            throw new WorkspaceValidationException("invalid_argument", "Step ID is required.");

        string trimmedStepId = stepId.Trim();
        string statusStr = WorkFormatters.FormatStepStatus(status);
        string summary = (outcomeSummary ?? "").Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetWorkStepInternal(trimmedStepId, tx)
                ?? throw new WorkspaceNotFoundException("step_not_found", $"Work step '{trimmedStepId}' was not found.");

            var taskHeader = GetTaskHeaderInternal(existing.TaskId, tx)
                ?? throw new WorkspaceNotFoundException("task_not_found", $"Work task '{existing.TaskId}' was not found.");

            int execIncrement = incrementExecutionCount ? 1 : 0;
            Execute("""
                UPDATE work_steps
                SET status = $status,
                    approval_id = COALESCE($approvalId, approval_id),
                    execution_count = execution_count + $execInc,
                    outcome_summary = $summary,
                    result_sha256 = COALESCE($sha, result_sha256),
                    error_code = $errorCode,
                    updated_utc = $updated
                WHERE id = $sid;
                """, tx,
                ("$status", statusStr),
                ("$approvalId", (object?)NullIfEmpty(approvalOrGrantId) ?? DBNull.Value),
                ("$execInc", execIncrement),
                ("$summary", summary),
                ("$sha", (object?)NullIfEmpty(resultSha256) ?? DBNull.Value),
                ("$errorCode", (object?)NullIfEmpty(errorCode) ?? DBNull.Value),
                ("$updated", now),
                ("$sid", trimmedStepId));

            string effEventKind = !string.IsNullOrWhiteSpace(historyEventKind)
                ? historyEventKind.Trim()
                : $"connector_step_{statusStr}";

            AppendWorkHistoryEventInternal(
                taskId: existing.TaskId,
                stepId: existing.Id,
                operationId: existing.OperationId,
                eventKind: effEventKind,
                status: statusStr,
                summary: string.IsNullOrEmpty(summary) ? $"Step '{existing.Title}' transitioned to '{statusStr}'." : summary,
                detailsJson: JsonSerializer.Serialize(new
                {
                    stepId = existing.Id,
                    operationId = existing.OperationId,
                    status = statusStr,
                    resultSha256,
                    errorCode,
                    approvalOrGrantId
                }, WorkJsonOptions),
                createdUtc: now,
                transaction: tx);

            if (status == WorkStepStatus.AwaitingApproval && taskHeader.Status != WorkTaskStatus.Cancelled)
            {
                Execute("UPDATE work_tasks SET status = 'awaiting_approval', updated_utc = $updated WHERE id = $tid AND status <> 'cancelled';",
                    tx,
                    ("$updated", now),
                    ("$tid", existing.TaskId));
            }
            else if (status == WorkStepStatus.Running && taskHeader.Status != WorkTaskStatus.Cancelled)
            {
                Execute("UPDATE work_tasks SET status = 'running', updated_utc = $updated WHERE id = $tid AND status NOT IN ('cancelled', 'awaiting_approval');",
                    tx,
                    ("$updated", now),
                    ("$tid", existing.TaskId));
            }
            else if (taskHeader.Status != WorkTaskStatus.Cancelled)
            {
                Execute("UPDATE work_tasks SET updated_utc = $updated WHERE id = $tid;", tx,
                    ("$updated", now),
                    ("$tid", existing.TaskId));
                RefreshTaskStatusOutOfAwaitingApprovalInternal(existing.TaskId, now, tx);
            }

            var updatedStep = GetWorkStepInternal(trimmedStepId, tx)!;
            tx.Commit();
            return updatedStep;
        }
    }

    public WorkApprovalRecord CreateConnectorWorkApproval(
        string projectId,
        string taskId,
        string? stepId,
        string requestIdKey,
        CodexApprovalKind kind,
        string? commandOrTarget,
        string? grantRoot,
        string? reason,
        string? threadId = null)
    {
        var req = new CodexApprovalRequest(
            RequestIdKey: requestIdKey,
            Kind: kind,
            ThreadId: threadId ?? "",
            TurnId: "",
            ItemId: stepId ?? "",
            Command: kind == CodexApprovalKind.CommandExecution ? commandOrTarget : null,
            WorkingDirectory: null,
            Reason: reason,
            GrantRoot: grantRoot);

        var approval = InsertPendingWorkApproval(
            projectId: projectId,
            taskId: taskId,
            stepId: stepId,
            source: WorkApprovalSource.LocalWork,
            request: req);

        if (!string.IsNullOrWhiteSpace(stepId))
        {
            TransitionConnectorWorkStep(
                stepId: stepId,
                status: WorkStepStatus.AwaitingApproval,
                outcomeSummary: reason ?? "Awaiting permission approval.",
                historyEventKind: "connector_approval_pending",
                approvalOrGrantId: approval.Id);
        }

        return approval;
    }

    public WorkApprovalRecord ResolveConnectorWorkApproval(string approvalId, CodexApprovalDecision decision) =>
        ResolveWorkApproval(approvalId, decision);

    // ==================== 1. MCP Servers & Project Bindings ====================

    public McpServerRecord SaveMcpServer(
        string? id,
        string displayName,
        McpTransportKind transportKind,
        string? command = null,
        IReadOnlyList<string>? arguments = null,
        string? workingDirectory = null,
        string? endpointUrl = null,
        string? requestedProtocolVersion = null,
        bool incrementCredentialRevision = false)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            throw new WorkspaceValidationException("invalid_argument", "MCP server display name is required.");

        string serverId = string.IsNullOrWhiteSpace(id) ? $"mcp_{Guid.NewGuid():N}" : id.Trim();
        string trimmedName = displayName.Trim();
        string reqVersion = string.IsNullOrWhiteSpace(requestedProtocolVersion)
            ? McpProtocolVersions.Latest
            : requestedProtocolVersion.Trim();

        string? normCommand = null;
        string argsJson = "[]";
        string? normWorkDir = null;
        string? normEndpointUrl = null;
        string? normOrigin = null;

        if (transportKind == McpTransportKind.Stdio)
        {
            if (string.IsNullOrWhiteSpace(command))
                throw new WorkspaceValidationException("invalid_argument", "Stdio MCP server requires a command executable.");
            normCommand = command.Trim();
            var cleanArgs = (arguments ?? []).Where(static a => a is not null).ToArray();
            argsJson = JsonSerializer.Serialize(cleanArgs);
            normWorkDir = string.IsNullOrWhiteSpace(workingDirectory) ? null : Path.GetFullPath(workingDirectory.Trim());
        }
        else
        {
            if (string.IsNullOrWhiteSpace(endpointUrl))
                throw new WorkspaceValidationException("invalid_argument", "Streamable HTTP MCP server requires an endpoint URL.");
            string trimmedUrl = endpointUrl.Trim();
            if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var parsedUri))
                throw new WorkspaceValidationException("invalid_endpoint_url", $"Invalid MCP endpoint URL '{trimmedUrl}'.");

            try
            {
                normOrigin = OriginCredentialGuard.NormalizeOrigin(parsedUri);
            }
            catch (ProviderException ex)
            {
                throw new WorkspaceValidationException("invalid_endpoint_url", ex.Message, ex);
            }

            normEndpointUrl = parsedUri.AbsoluteUri;
        }

        long now = NowUtcMs();
        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetMcpServerInternal(serverId, tx);
            long credRev = existing?.CredentialRevision ?? 0;
            if (incrementCredentialRevision)
                credRev++;

            if (existing is null)
            {
                Execute("""
                    INSERT INTO mcp_servers (
                        id, display_name, transport_kind, command, arguments_json, working_directory,
                        endpoint_url, endpoint_origin, requested_protocol_version, negotiated_protocol_version,
                        server_name, server_version, capabilities_json, status, last_pid,
                        last_error_code, last_error_message, credential_revision, created_utc, updated_utc
                    )
                    VALUES (
                        $id, $name, $kind, $cmd, $args, $cwd,
                        $url, $origin, $reqVer, NULL,
                        NULL, NULL, '{}', 'disconnected', NULL,
                        NULL, NULL, $credRev, $created, $updated
                    );
                    """, tx,
                    ("$id", serverId),
                    ("$name", trimmedName),
                    ("$kind", ConnectorFormatters.FormatMcpTransportKind(transportKind)),
                    ("$cmd", (object?)normCommand ?? DBNull.Value),
                    ("$args", argsJson),
                    ("$cwd", (object?)normWorkDir ?? DBNull.Value),
                    ("$url", (object?)normEndpointUrl ?? DBNull.Value),
                    ("$origin", (object?)normOrigin ?? DBNull.Value),
                    ("$reqVer", reqVersion),
                    ("$credRev", credRev),
                    ("$created", now),
                    ("$updated", now));
            }
            else
            {
                Execute("""
                    UPDATE mcp_servers
                    SET display_name = $name,
                        transport_kind = $kind,
                        command = $cmd,
                        arguments_json = $args,
                        working_directory = $cwd,
                        endpoint_url = $url,
                        endpoint_origin = $origin,
                        requested_protocol_version = $reqVer,
                        credential_revision = $credRev,
                        updated_utc = $updated
                    WHERE id = $id;
                    """, tx,
                    ("$id", serverId),
                    ("$name", trimmedName),
                    ("$kind", ConnectorFormatters.FormatMcpTransportKind(transportKind)),
                    ("$cmd", (object?)normCommand ?? DBNull.Value),
                    ("$args", argsJson),
                    ("$cwd", (object?)normWorkDir ?? DBNull.Value),
                    ("$url", (object?)normEndpointUrl ?? DBNull.Value),
                    ("$origin", (object?)normOrigin ?? DBNull.Value),
                    ("$reqVer", reqVersion),
                    ("$credRev", credRev),
                    ("$updated", now));
            }

            var saved = GetMcpServerInternal(serverId, tx)!;
            tx.Commit();
            return saved;
        }
    }

    public McpServerRecord? GetMcpServer(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
            return null;

        lock (_gate)
        {
            return GetMcpServerInternal(serverId.Trim(), null);
        }
    }

    public McpServerRecord RequireMcpServer(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
            throw new WorkspaceValidationException("invalid_argument", "MCP server ID is required.");

        string trimmed = serverId.Trim();
        lock (_gate)
        {
            return GetMcpServerInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("mcp_server_not_found", $"MCP server '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<McpServerRecord> ListMcpServers()
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, display_name, transport_kind, command, arguments_json, working_directory,
                       endpoint_url, endpoint_origin, requested_protocol_version, negotiated_protocol_version,
                       server_name, server_version, capabilities_json, status, last_pid,
                       last_error_code, last_error_message, credential_revision, created_utc, updated_utc
                FROM mcp_servers
                ORDER BY created_utc ASC, rowid ASC;
                """, null);
            using var rdr = cmd.ExecuteReader();
            var list = new List<McpServerRecord>();
            while (rdr.Read())
                list.Add(ReadMcpServer(rdr));
            return list;
        }
    }

    public McpServerRecord UpdateMcpServerConnectionState(
        string serverId,
        McpServerStatus status,
        string? negotiatedProtocolVersion = null,
        bool clearNegotiatedMetadata = false,
        string? serverName = null,
        string? serverVersion = null,
        string? capabilitiesJson = null,
        int? lastPid = null,
        bool clearLastPid = false,
        string? lastErrorCode = null,
        string? lastErrorMessage = null,
        bool incrementCredentialRevision = false)
    {
        if (string.IsNullOrWhiteSpace(serverId))
            throw new WorkspaceValidationException("invalid_argument", "MCP server ID is required.");

        string trimmed = serverId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetMcpServerInternal(trimmed, tx)
                ?? throw new WorkspaceNotFoundException("mcp_server_not_found", $"MCP server '{trimmed}' was not found.");

            string? effNegVersion = clearNegotiatedMetadata
                ? null
                : (negotiatedProtocolVersion ?? existing.NegotiatedProtocolVersion);
            string? effServerName = clearNegotiatedMetadata
                ? null
                : (serverName ?? existing.ServerName);
            string? effServerVersion = clearNegotiatedMetadata
                ? null
                : (serverVersion ?? existing.ServerVersion);
            string effCaps = clearNegotiatedMetadata
                ? "{}"
                : (capabilitiesJson ?? existing.CapabilitiesJson);
            int? effPid = clearLastPid ? null : (lastPid ?? existing.LastPid);
            long effCredRev = existing.CredentialRevision + (incrementCredentialRevision ? 1 : 0);

            Execute("""
                UPDATE mcp_servers
                SET status = $status,
                    negotiated_protocol_version = $negVer,
                    server_name = $sName,
                    server_version = $sVer,
                    capabilities_json = $caps,
                    last_pid = $pid,
                    last_error_code = $errCode,
                    last_error_message = $errMsg,
                    credential_revision = $credRev,
                    updated_utc = $updated
                WHERE id = $id;
                """, tx,
                ("$status", ConnectorFormatters.FormatMcpServerStatus(status)),
                ("$negVer", (object?)effNegVersion ?? DBNull.Value),
                ("$sName", (object?)effServerName ?? DBNull.Value),
                ("$sVer", (object?)effServerVersion ?? DBNull.Value),
                ("$caps", effCaps),
                ("$pid", effPid.HasValue ? effPid.Value : DBNull.Value),
                ("$errCode", (object?)NullIfEmpty(lastErrorCode) ?? DBNull.Value),
                ("$errMsg", (object?)NullIfEmpty(lastErrorMessage) ?? DBNull.Value),
                ("$credRev", effCredRev),
                ("$updated", now),
                ("$id", trimmed));

            var updated = GetMcpServerInternal(trimmed, tx)!;
            tx.Commit();
            return updated;
        }
    }

    public bool DeleteMcpServer(string serverId)
    {
        if (string.IsNullOrWhiteSpace(serverId))
            return false;

        lock (_gate)
        {
            return Execute("DELETE FROM mcp_servers WHERE id = $id;", null, ("$id", serverId.Trim())) > 0;
        }
    }

    public ProjectMcpBindingRecord SetProjectMcpBinding(string projectId, string serverId, bool isEnabled)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        if (string.IsNullOrWhiteSpace(serverId))
            throw new WorkspaceValidationException("invalid_argument", "MCP server ID is required.");

        string pid = projectId.Trim();
        string sid = serverId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (GetProjectInternal(pid, tx) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");
            if (GetMcpServerInternal(sid, tx) is null)
                throw new WorkspaceNotFoundException("mcp_server_not_found", $"MCP server '{sid}' was not found.");

            Execute("""
                INSERT INTO project_mcp_bindings (project_id, server_id, is_enabled, updated_utc)
                VALUES ($pid, $sid, $enabled, $updated)
                ON CONFLICT(project_id, server_id) DO UPDATE SET
                    is_enabled = excluded.is_enabled,
                    updated_utc = excluded.updated_utc;
                """, tx,
                ("$pid", pid),
                ("$sid", sid),
                ("$enabled", isEnabled ? 1 : 0),
                ("$updated", now));

            tx.Commit();
            return new ProjectMcpBindingRecord(pid, sid, isEnabled, now);
        }
    }

    public ProjectMcpBindingRecord? GetProjectMcpBinding(string projectId, string serverId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(serverId))
            return null;

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT project_id, server_id, is_enabled, updated_utc
                FROM project_mcp_bindings
                WHERE project_id = $pid AND server_id = $sid;
                """, null,
                ("$pid", projectId.Trim()),
                ("$sid", serverId.Trim()));
            using var rdr = cmd.ExecuteReader();
            return rdr.Read()
                ? new ProjectMcpBindingRecord(rdr.GetString(0), rdr.GetString(1), rdr.GetInt64(2) != 0, rdr.GetInt64(3))
                : null;
        }
    }

    public bool IsMcpServerEnabledForProject(string projectId, string serverId) =>
        GetProjectMcpBinding(projectId, serverId) is { IsEnabled: true };

    public IReadOnlyList<ProjectMcpBindingRecord> ListProjectMcpBindings(string projectId)
    {
        var project = RequireProject(projectId);
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT project_id, server_id, is_enabled, updated_utc
                FROM project_mcp_bindings
                WHERE project_id = $pid
                ORDER BY updated_utc DESC, server_id ASC;
                """, null, ("$pid", project.Id));
            using var rdr = cmd.ExecuteReader();
            var list = new List<ProjectMcpBindingRecord>();
            while (rdr.Read())
            {
                list.Add(new ProjectMcpBindingRecord(rdr.GetString(0), rdr.GetString(1), rdr.GetInt64(2) != 0, rdr.GetInt64(3)));
            }

            return list;
        }
    }

    public IReadOnlyList<McpServerRecord> ListEnabledMcpServersForProject(string projectId)
    {
        var project = RequireProject(projectId);
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT s.id, s.display_name, s.transport_kind, s.command, s.arguments_json, s.working_directory,
                       s.endpoint_url, s.endpoint_origin, s.requested_protocol_version, s.negotiated_protocol_version,
                       s.server_name, s.server_version, s.capabilities_json, s.status, s.last_pid,
                       s.last_error_code, s.last_error_message, s.credential_revision, s.created_utc, s.updated_utc
                FROM mcp_servers s
                INNER JOIN project_mcp_bindings b ON b.server_id = s.id
                WHERE b.project_id = $pid AND b.is_enabled = 1
                ORDER BY s.created_utc ASC, s.rowid ASC;
                """, null, ("$pid", project.Id));
            using var rdr = cmd.ExecuteReader();
            var list = new List<McpServerRecord>();
            while (rdr.Read())
                list.Add(ReadMcpServer(rdr));
            return list;
        }
    }

    // ==================== 2. Plugin Registrations & Project Bindings ====================

    public PluginRegistrationRecord SavePluginRegistration(
        string id,
        string manifestPath,
        string schemaVersion,
        string displayName,
        string version,
        string description,
        string publisherName,
        string publisherDomain,
        bool publisherVerified,
        string publisherContact,
        string entryKind,
        string entryTarget,
        IReadOnlyList<string> requestedCapabilities,
        string manifestJson,
        string manifestSha256)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new WorkspaceValidationException("invalid_argument", "Plugin ID is required.");
        if (string.IsNullOrWhiteSpace(displayName))
            throw new WorkspaceValidationException("invalid_argument", "Plugin display name is required.");
        if (string.IsNullOrWhiteSpace(publisherName))
            throw new WorkspaceValidationException("invalid_argument", "Plugin publisher name is required.");

        string trimmedId = id.Trim();
        string normPath = string.IsNullOrWhiteSpace(manifestPath) ? "(inline-manifest)" : Path.GetFullPath(manifestPath.Trim());
        string capsJson = JsonSerializer.Serialize(requestedCapabilities ?? []);
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetPluginRegistrationInternal(trimmedId, tx);
            if (existing is null)
            {
                Execute("""
                    INSERT INTO plugin_registrations (
                        id, manifest_path, schema_version, display_name, version, description,
                        publisher_name, publisher_domain, publisher_verified, publisher_contact,
                        entry_kind, entry_target, requested_capabilities_json, manifest_json, manifest_sha256,
                        status, last_host_pid, last_error_code, last_error_message, created_utc, updated_utc
                    )
                    VALUES (
                        $id, $path, $schema, $name, $ver, $desc,
                        $pubName, $pubDomain, $pubVerified, $pubContact,
                        $entryKind, $entryTarget, $caps, $manifestJson, $sha,
                        'disabled', NULL, NULL, NULL, $created, $updated
                    );
                    """, tx,
                    ("$id", trimmedId),
                    ("$path", normPath),
                    ("$schema", schemaVersion.Trim()),
                    ("$name", displayName.Trim()),
                    ("$ver", version.Trim()),
                    ("$desc", (description ?? "").Trim()),
                    ("$pubName", publisherName.Trim()),
                    ("$pubDomain", (publisherDomain ?? "").Trim()),
                    ("$pubVerified", publisherVerified ? 1 : 0),
                    ("$pubContact", (publisherContact ?? "").Trim()),
                    ("$entryKind", string.IsNullOrWhiteSpace(entryKind) ? "isolated_worker" : entryKind.Trim()),
                    ("$entryTarget", string.IsNullOrWhiteSpace(entryTarget) ? "builtin.fixture" : entryTarget.Trim()),
                    ("$caps", capsJson),
                    ("$manifestJson", string.IsNullOrWhiteSpace(manifestJson) ? "{}" : manifestJson),
                    ("$sha", manifestSha256.Trim().ToLowerInvariant()),
                    ("$created", now),
                    ("$updated", now));
            }
            else
            {
                Execute("""
                    UPDATE plugin_registrations
                    SET manifest_path = $path,
                        schema_version = $schema,
                        display_name = $name,
                        version = $ver,
                        description = $desc,
                        publisher_name = $pubName,
                        publisher_domain = $pubDomain,
                        publisher_verified = $pubVerified,
                        publisher_contact = $pubContact,
                        entry_kind = $entryKind,
                        entry_target = $entryTarget,
                        requested_capabilities_json = $caps,
                        manifest_json = $manifestJson,
                        manifest_sha256 = $sha,
                        updated_utc = $updated
                    WHERE id = $id;
                    """, tx,
                    ("$id", trimmedId),
                    ("$path", normPath),
                    ("$schema", schemaVersion.Trim()),
                    ("$name", displayName.Trim()),
                    ("$ver", version.Trim()),
                    ("$desc", (description ?? "").Trim()),
                    ("$pubName", publisherName.Trim()),
                    ("$pubDomain", (publisherDomain ?? "").Trim()),
                    ("$pubVerified", publisherVerified ? 1 : 0),
                    ("$pubContact", (publisherContact ?? "").Trim()),
                    ("$entryKind", string.IsNullOrWhiteSpace(entryKind) ? "isolated_worker" : entryKind.Trim()),
                    ("$entryTarget", string.IsNullOrWhiteSpace(entryTarget) ? "builtin.fixture" : entryTarget.Trim()),
                    ("$caps", capsJson),
                    ("$manifestJson", string.IsNullOrWhiteSpace(manifestJson) ? "{}" : manifestJson),
                    ("$sha", manifestSha256.Trim().ToLowerInvariant()),
                    ("$updated", now));
            }

            var saved = GetPluginRegistrationInternal(trimmedId, tx)!;
            tx.Commit();
            return saved;
        }
    }

    public PluginRegistrationRecord? GetPluginRegistration(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return null;

        lock (_gate)
        {
            return GetPluginRegistrationInternal(pluginId.Trim(), null);
        }
    }

    public PluginRegistrationRecord RequirePluginRegistration(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new WorkspaceValidationException("invalid_argument", "Plugin ID is required.");

        string trimmed = pluginId.Trim();
        lock (_gate)
        {
            return GetPluginRegistrationInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("plugin_not_found", $"Plugin '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<PluginRegistrationRecord> ListPluginRegistrations()
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, manifest_path, schema_version, display_name, version, description,
                       publisher_name, publisher_domain, publisher_verified, publisher_contact,
                       entry_kind, entry_target, requested_capabilities_json, manifest_json, manifest_sha256,
                       status, last_host_pid, last_error_code, last_error_message, created_utc, updated_utc
                FROM plugin_registrations
                ORDER BY created_utc ASC, rowid ASC;
                """, null);
            using var rdr = cmd.ExecuteReader();
            var list = new List<PluginRegistrationRecord>();
            while (rdr.Read())
                list.Add(ReadPluginRegistration(rdr));
            return list;
        }
    }

    public PluginRegistrationRecord UpdatePluginRuntimeState(
        string pluginId,
        PluginStatus status,
        int? lastHostPid = null,
        bool clearLastHostPid = false,
        string? lastErrorCode = null,
        string? lastErrorMessage = null)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new WorkspaceValidationException("invalid_argument", "Plugin ID is required.");

        string trimmed = pluginId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetPluginRegistrationInternal(trimmed, tx)
                ?? throw new WorkspaceNotFoundException("plugin_not_found", $"Plugin '{trimmed}' was not found.");

            int? effPid = clearLastHostPid ? null : (lastHostPid ?? existing.LastHostPid);

            Execute("""
                UPDATE plugin_registrations
                SET status = $status,
                    last_host_pid = $pid,
                    last_error_code = $errCode,
                    last_error_message = $errMsg,
                    updated_utc = $updated
                WHERE id = $id;
                """, tx,
                ("$status", ConnectorFormatters.FormatPluginStatus(status)),
                ("$pid", effPid.HasValue ? effPid.Value : DBNull.Value),
                ("$errCode", (object?)NullIfEmpty(lastErrorCode) ?? DBNull.Value),
                ("$errMsg", (object?)NullIfEmpty(lastErrorMessage) ?? DBNull.Value),
                ("$updated", now),
                ("$id", trimmed));

            var updated = GetPluginRegistrationInternal(trimmed, tx)!;
            tx.Commit();
            return updated;
        }
    }

    public bool DeletePluginRegistration(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return false;

        lock (_gate)
        {
            return Execute("DELETE FROM plugin_registrations WHERE id = $id;", null, ("$id", pluginId.Trim())) > 0;
        }
    }

    public ProjectPluginBindingRecord SetProjectPluginBinding(
        string projectId,
        string pluginId,
        bool isEnabled,
        IReadOnlyList<string>? approvedCapabilities = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        if (string.IsNullOrWhiteSpace(pluginId))
            throw new WorkspaceValidationException("invalid_argument", "Plugin ID is required.");

        string pid = projectId.Trim();
        string plid = pluginId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (GetProjectInternal(pid, tx) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");
            var reg = GetPluginRegistrationInternal(plid, tx)
                ?? throw new WorkspaceNotFoundException("plugin_not_found", $"Plugin '{plid}' was not found.");

            IReadOnlyList<string> effCaps = approvedCapabilities ?? reg.RequestedCapabilities;
            string capsJson = JsonSerializer.Serialize(effCaps);

            Execute("""
                INSERT INTO project_plugin_bindings (project_id, plugin_id, is_enabled, approved_capabilities_json, updated_utc)
                VALUES ($pid, $plid, $enabled, $caps, $updated)
                ON CONFLICT(project_id, plugin_id) DO UPDATE SET
                    is_enabled = excluded.is_enabled,
                    approved_capabilities_json = excluded.approved_capabilities_json,
                    updated_utc = excluded.updated_utc;
                """, tx,
                ("$pid", pid),
                ("$plid", plid),
                ("$enabled", isEnabled ? 1 : 0),
                ("$caps", capsJson),
                ("$updated", now));

            tx.Commit();
            return new ProjectPluginBindingRecord(pid, plid, isEnabled, effCaps, now);
        }
    }

    public ProjectPluginBindingRecord? GetProjectPluginBinding(string projectId, string pluginId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(pluginId))
            return null;

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT project_id, plugin_id, is_enabled, approved_capabilities_json, updated_utc
                FROM project_plugin_bindings
                WHERE project_id = $pid AND plugin_id = $plid;
                """, null,
                ("$pid", projectId.Trim()),
                ("$plid", pluginId.Trim()));
            using var rdr = cmd.ExecuteReader();
            if (!rdr.Read())
                return null;

            return new ProjectPluginBindingRecord(
                rdr.GetString(0),
                rdr.GetString(1),
                rdr.GetInt64(2) != 0,
                DeserializeStringList(rdr.GetString(3)),
                rdr.GetInt64(4));
        }
    }

    public bool IsPluginEnabledForProject(string projectId, string pluginId) =>
        GetProjectPluginBinding(projectId, pluginId) is { IsEnabled: true };

    public bool HasAnyEnabledProjectForPlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return false;

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT COUNT(1)
                FROM project_plugin_bindings
                WHERE plugin_id = $plid AND is_enabled = 1;
                """, null, ("$plid", pluginId.Trim()));
            return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture) > 0;
        }
    }

    public IReadOnlyList<ProjectPluginBindingRecord> ListEnabledBindingsForPlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
            return [];

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT project_id, plugin_id, is_enabled, approved_capabilities_json, updated_utc
                FROM project_plugin_bindings
                WHERE plugin_id = $plid AND is_enabled = 1
                ORDER BY updated_utc DESC, project_id ASC;
                """, null, ("$plid", pluginId.Trim()));
            using var rdr = cmd.ExecuteReader();
            var list = new List<ProjectPluginBindingRecord>();
            while (rdr.Read())
            {
                list.Add(new ProjectPluginBindingRecord(
                    rdr.GetString(0),
                    rdr.GetString(1),
                    rdr.GetInt64(2) != 0,
                    DeserializeStringList(rdr.GetString(3)),
                    rdr.GetInt64(4)));
            }

            return list;
        }
    }

    public IReadOnlyList<ProjectPluginBindingRecord> ListProjectPluginBindings(string projectId)
    {
        var project = RequireProject(projectId);
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT project_id, plugin_id, is_enabled, approved_capabilities_json, updated_utc
                FROM project_plugin_bindings
                WHERE project_id = $pid
                ORDER BY updated_utc DESC, plugin_id ASC;
                """, null, ("$pid", project.Id));
            using var rdr = cmd.ExecuteReader();
            var list = new List<ProjectPluginBindingRecord>();
            while (rdr.Read())
            {
                list.Add(new ProjectPluginBindingRecord(
                    rdr.GetString(0),
                    rdr.GetString(1),
                    rdr.GetInt64(2) != 0,
                    DeserializeStringList(rdr.GetString(3)),
                    rdr.GetInt64(4)));
            }

            return list;
        }
    }

    public IReadOnlyList<PluginRegistrationRecord> ListEnabledPluginsForProject(string projectId)
    {
        var project = RequireProject(projectId);
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT p.id, p.manifest_path, p.schema_version, p.display_name, p.version, p.description,
                       p.publisher_name, p.publisher_domain, p.publisher_verified, p.publisher_contact,
                       p.entry_kind, p.entry_target, p.requested_capabilities_json, p.manifest_json, p.manifest_sha256,
                       p.status, p.last_host_pid, p.last_error_code, p.last_error_message, p.created_utc, p.updated_utc
                FROM plugin_registrations p
                INNER JOIN project_plugin_bindings b ON b.plugin_id = p.id
                WHERE b.project_id = $pid AND b.is_enabled = 1
                ORDER BY p.created_utc ASC, p.rowid ASC;
                """, null, ("$pid", project.Id));
            using var rdr = cmd.ExecuteReader();
            var list = new List<PluginRegistrationRecord>();
            while (rdr.Read())
                list.Add(ReadPluginRegistration(rdr));
            return list;
        }
    }

    // ==================== 3. Cloud Connectors & Project Bindings ====================

    public CloudConnectorRecord SaveCloudConnector(
        string? id,
        string displayName,
        string endpointBaseUrl,
        string? authorizationEndpoint = null,
        string? tokenEndpoint = null,
        string? revocationEndpoint = null,
        string? clientId = null,
        string providerKind = "pilot_cloud_files")
    {
        if (string.IsNullOrWhiteSpace(displayName))
            throw new WorkspaceValidationException("invalid_argument", "Connector display name is required.");
        if (string.IsNullOrWhiteSpace(endpointBaseUrl))
            throw new WorkspaceValidationException("invalid_argument", "Connector endpoint base URL is required.");

        string connectorId = string.IsNullOrWhiteSpace(id) ? $"conn_{Guid.NewGuid():N}" : id.Trim();
        string trimmedBase = endpointBaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmedBase, UriKind.Absolute, out var baseUri))
            throw new WorkspaceValidationException("invalid_endpoint_url", $"Invalid connector endpoint URL '{endpointBaseUrl}'.");

        string origin;
        try
        {
            origin = OriginCredentialGuard.NormalizeOrigin(baseUri);
        }
        catch (ProviderException ex)
        {
            throw new WorkspaceValidationException("invalid_endpoint_url", ex.Message, ex);
        }

        string authUrl = string.IsNullOrWhiteSpace(authorizationEndpoint)
            ? $"{trimmedBase}/oauth/authorize"
            : authorizationEndpoint.Trim();
        string tokUrl = string.IsNullOrWhiteSpace(tokenEndpoint)
            ? $"{trimmedBase}/oauth/token"
            : tokenEndpoint.Trim();
        string? revUrl = string.IsNullOrWhiteSpace(revocationEndpoint)
            ? $"{trimmedBase}/oauth/revoke"
            : revocationEndpoint.Trim();

        ValidateSameOriginEndpoint(origin, authUrl, "authorization");
        ValidateSameOriginEndpoint(origin, tokUrl, "token");
        if (!string.IsNullOrWhiteSpace(revUrl))
            ValidateSameOriginEndpoint(origin, revUrl, "revocation");

        string effClientId = string.IsNullOrWhiteSpace(clientId) ? "kittex-desktop-pilot" : clientId.Trim();
        string effProviderKind = string.IsNullOrWhiteSpace(providerKind) ? "pilot_cloud_files" : providerKind.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetCloudConnectorInternal(connectorId, tx);
            if (existing is null)
            {
                Execute("""
                    INSERT INTO cloud_connectors (
                        id, provider_kind, display_name, endpoint_base_url, endpoint_origin,
                        authorization_endpoint, token_endpoint, revocation_endpoint, client_id,
                        granted_scopes_json, account_label, lifecycle_state, credential_revision,
                        last_error_code, last_error_message, created_utc, updated_utc
                    )
                    VALUES (
                        $id, $prov, $name, $baseUrl, $origin,
                        $authUrl, $tokUrl, $revUrl, $clientId,
                        '[]', NULL, 'disconnected', 0,
                        NULL, NULL, $created, $updated
                    );
                    """, tx,
                    ("$id", connectorId),
                    ("$prov", effProviderKind),
                    ("$name", displayName.Trim()),
                    ("$baseUrl", trimmedBase),
                    ("$origin", origin),
                    ("$authUrl", authUrl),
                    ("$tokUrl", tokUrl),
                    ("$revUrl", (object?)revUrl ?? DBNull.Value),
                    ("$clientId", effClientId),
                    ("$created", now),
                    ("$updated", now));
            }
            else
            {
                Execute("""
                    UPDATE cloud_connectors
                    SET provider_kind = $prov,
                        display_name = $name,
                        endpoint_base_url = $baseUrl,
                        endpoint_origin = $origin,
                        authorization_endpoint = $authUrl,
                        token_endpoint = $tokUrl,
                        revocation_endpoint = $revUrl,
                        client_id = $clientId,
                        updated_utc = $updated
                    WHERE id = $id;
                    """, tx,
                    ("$id", connectorId),
                    ("$prov", effProviderKind),
                    ("$name", displayName.Trim()),
                    ("$baseUrl", trimmedBase),
                    ("$origin", origin),
                    ("$authUrl", authUrl),
                    ("$tokUrl", tokUrl),
                    ("$revUrl", (object?)revUrl ?? DBNull.Value),
                    ("$clientId", effClientId),
                    ("$updated", now));
            }

            var saved = GetCloudConnectorInternal(connectorId, tx)!;
            tx.Commit();
            return saved;
        }
    }

    private static void ValidateSameOriginEndpoint(string expectedOrigin, string endpointUrl, string label)
    {
        if (!Uri.TryCreate(endpointUrl, UriKind.Absolute, out var uri))
            throw new WorkspaceValidationException("invalid_endpoint_url", $"Invalid OAuth {label} endpoint URL '{endpointUrl}'.");

        try
        {
            OriginCredentialGuard.EnsureSameOrigin(expectedOrigin, uri);
        }
        catch (ProviderException ex)
        {
            throw new WorkspaceValidationException("origin_mismatch", ex.Message, ex);
        }
    }

    public CloudConnectorRecord? GetCloudConnector(string connectorId)
    {
        if (string.IsNullOrWhiteSpace(connectorId))
            return null;

        lock (_gate)
        {
            return GetCloudConnectorInternal(connectorId.Trim(), null);
        }
    }

    public CloudConnectorRecord RequireCloudConnector(string connectorId)
    {
        if (string.IsNullOrWhiteSpace(connectorId))
            throw new WorkspaceValidationException("invalid_argument", "Connector ID is required.");

        string trimmed = connectorId.Trim();
        lock (_gate)
        {
            return GetCloudConnectorInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("connector_not_found", $"Cloud connector '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<CloudConnectorRecord> ListCloudConnectors()
    {
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT id, provider_kind, display_name, endpoint_base_url, endpoint_origin,
                       authorization_endpoint, token_endpoint, revocation_endpoint, client_id,
                       granted_scopes_json, account_label, lifecycle_state, credential_revision,
                       last_error_code, last_error_message, created_utc, updated_utc
                FROM cloud_connectors
                ORDER BY created_utc ASC, rowid ASC;
                """, null);
            using var rdr = cmd.ExecuteReader();
            var list = new List<CloudConnectorRecord>();
            while (rdr.Read())
                list.Add(ReadCloudConnector(rdr));
            return list;
        }
    }

    public CloudConnectorRecord UpdateCloudConnectorState(
        string connectorId,
        CloudConnectorLifecycleState lifecycleState,
        IReadOnlyList<string>? grantedScopes = null,
        string? accountLabel = null,
        bool clearAccountLabel = false,
        bool incrementCredentialRevision = false,
        string? lastErrorCode = null,
        string? lastErrorMessage = null)
    {
        if (string.IsNullOrWhiteSpace(connectorId))
            throw new WorkspaceValidationException("invalid_argument", "Connector ID is required.");

        string trimmed = connectorId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetCloudConnectorInternal(trimmed, tx)
                ?? throw new WorkspaceNotFoundException("connector_not_found", $"Cloud connector '{trimmed}' was not found.");

            IReadOnlyList<string> effScopes = grantedScopes is not null
                ? ConnectorScopeConsentRequiredException.NormalizeScopeList(grantedScopes)
                : existing.GrantedScopes;
            string scopesJson = JsonSerializer.Serialize(effScopes);
            string? effAccount = clearAccountLabel ? null : (accountLabel ?? existing.AccountLabel);
            long effCredRev = existing.CredentialRevision + (incrementCredentialRevision ? 1 : 0);

            Execute("""
                UPDATE cloud_connectors
                SET lifecycle_state = $state,
                    granted_scopes_json = $scopes,
                    account_label = $account,
                    credential_revision = $credRev,
                    last_error_code = $errCode,
                    last_error_message = $errMsg,
                    updated_utc = $updated
                WHERE id = $id;
                """, tx,
                ("$state", ConnectorFormatters.FormatConnectorLifecycleState(lifecycleState)),
                ("$scopes", scopesJson),
                ("$account", (object?)NullIfEmpty(effAccount) ?? DBNull.Value),
                ("$credRev", effCredRev),
                ("$errCode", (object?)NullIfEmpty(lastErrorCode) ?? DBNull.Value),
                ("$errMsg", (object?)NullIfEmpty(lastErrorMessage) ?? DBNull.Value),
                ("$updated", now),
                ("$id", trimmed));

            var updated = GetCloudConnectorInternal(trimmed, tx)!;
            tx.Commit();
            return updated;
        }
    }

    public bool DeleteCloudConnector(string connectorId)
    {
        if (string.IsNullOrWhiteSpace(connectorId))
            return false;

        lock (_gate)
        {
            return Execute("DELETE FROM cloud_connectors WHERE id = $id;", null, ("$id", connectorId.Trim())) > 0;
        }
    }

    public ProjectConnectorBindingRecord SetProjectConnectorBinding(string projectId, string connectorId, bool isEnabled)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        if (string.IsNullOrWhiteSpace(connectorId))
            throw new WorkspaceValidationException("invalid_argument", "Connector ID is required.");

        string pid = projectId.Trim();
        string cid = connectorId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (GetProjectInternal(pid, tx) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");
            if (GetCloudConnectorInternal(cid, tx) is null)
                throw new WorkspaceNotFoundException("connector_not_found", $"Cloud connector '{cid}' was not found.");

            Execute("""
                INSERT INTO project_connector_bindings (project_id, connector_id, is_enabled, updated_utc)
                VALUES ($pid, $cid, $enabled, $updated)
                ON CONFLICT(project_id, connector_id) DO UPDATE SET
                    is_enabled = excluded.is_enabled,
                    updated_utc = excluded.updated_utc;
                """, tx,
                ("$pid", pid),
                ("$cid", cid),
                ("$enabled", isEnabled ? 1 : 0),
                ("$updated", now));

            tx.Commit();
            return new ProjectConnectorBindingRecord(pid, cid, isEnabled, now);
        }
    }

    public ProjectConnectorBindingRecord? GetProjectConnectorBinding(string projectId, string connectorId)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(connectorId))
            return null;

        lock (_gate)
        {
            using var cmd = Command("""
                SELECT project_id, connector_id, is_enabled, updated_utc
                FROM project_connector_bindings
                WHERE project_id = $pid AND connector_id = $cid;
                """, null,
                ("$pid", projectId.Trim()),
                ("$cid", connectorId.Trim()));
            using var rdr = cmd.ExecuteReader();
            return rdr.Read()
                ? new ProjectConnectorBindingRecord(rdr.GetString(0), rdr.GetString(1), rdr.GetInt64(2) != 0, rdr.GetInt64(3))
                : null;
        }
    }

    public bool IsConnectorEnabledForProject(string projectId, string connectorId) =>
        GetProjectConnectorBinding(projectId, connectorId) is { IsEnabled: true };

    public IReadOnlyList<ProjectConnectorBindingRecord> ListProjectConnectorBindings(string projectId)
    {
        var project = RequireProject(projectId);
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT project_id, connector_id, is_enabled, updated_utc
                FROM project_connector_bindings
                WHERE project_id = $pid
                ORDER BY updated_utc DESC, connector_id ASC;
                """, null, ("$pid", project.Id));
            using var rdr = cmd.ExecuteReader();
            var list = new List<ProjectConnectorBindingRecord>();
            while (rdr.Read())
            {
                list.Add(new ProjectConnectorBindingRecord(rdr.GetString(0), rdr.GetString(1), rdr.GetInt64(2) != 0, rdr.GetInt64(3)));
            }

            return list;
        }
    }

    public IReadOnlyList<CloudConnectorRecord> ListEnabledConnectorsForProject(string projectId)
    {
        var project = RequireProject(projectId);
        lock (_gate)
        {
            using var cmd = Command("""
                SELECT c.id, c.provider_kind, c.display_name, c.endpoint_base_url, c.endpoint_origin,
                       c.authorization_endpoint, c.token_endpoint, c.revocation_endpoint, c.client_id,
                       c.granted_scopes_json, c.account_label, c.lifecycle_state, c.credential_revision,
                       c.last_error_code, c.last_error_message, c.created_utc, c.updated_utc
                FROM cloud_connectors c
                INNER JOIN project_connector_bindings b ON b.connector_id = c.id
                WHERE b.project_id = $pid AND b.is_enabled = 1
                ORDER BY c.created_utc ASC, c.rowid ASC;
                """, null, ("$pid", project.Id));
            using var rdr = cmd.ExecuteReader();
            var list = new List<CloudConnectorRecord>();
            while (rdr.Read())
                list.Add(ReadCloudConnector(rdr));
            return list;
        }
    }

    // ==================== 4. External Citations ====================

    public ExternalCitationRecord UpsertExternalCitation(
        string projectId,
        ExternalCitationSourceKind sourceKind,
        string providerId,
        string providerLabel,
        string resourceUri,
        string title,
        string? mediaType,
        ReadOnlySpan<byte> contentBytes,
        string? remoteItemId = null,
        string? remoteRevisionId = null,
        string? threadId = null,
        string? turnId = null,
        string? taskId = null,
        string? excerptOverride = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        if (string.IsNullOrWhiteSpace(providerId))
            throw new WorkspaceValidationException("invalid_argument", "Citation provider ID is required.");
        if (string.IsNullOrWhiteSpace(resourceUri))
            throw new WorkspaceValidationException("invalid_argument", "Citation resource URI is required.");

        string pid = projectId.Trim();
        string provId = providerId.Trim();
        string provLabel = string.IsNullOrWhiteSpace(providerLabel) ? provId : providerLabel.Trim();
        string uri = resourceUri.Trim();
        string effTitle = string.IsNullOrWhiteSpace(title) ? uri : title.Trim();
        string effMediaType = string.IsNullOrWhiteSpace(mediaType) ? "text/plain" : mediaType.Trim();
        var (sha256, relBlobPath) = SaveConnectorBlobAtomically(contentBytes);
        string excerpt = excerptOverride ?? ConnectorFormatters.BuildExcerpt(contentBytes);
        string sourceKindStr = ConnectorFormatters.FormatCitationSourceKind(sourceKind);
        string? normThread = NullIfEmpty(threadId);
        string? normTurn = NullIfEmpty(turnId);
        string? normTask = NullIfEmpty(taskId);
        string? normItem = NullIfEmpty(remoteItemId);
        string? normRev = NullIfEmpty(remoteRevisionId);
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (GetProjectInternal(pid, tx) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");

            string? existingId = null;
            using (var findCmd = Command("""
                SELECT id FROM external_citations
                WHERE project_id = $pid
                  AND source_kind = $sk
                  AND provider_id = $provId
                  AND resource_uri = $uri
                  AND COALESCE(thread_id, '') = COALESCE($tid, '')
                ORDER BY updated_utc DESC
                LIMIT 1;
                """, tx,
                ("$pid", pid),
                ("$sk", sourceKindStr),
                ("$provId", provId),
                ("$uri", uri),
                ("$tid", (object?)normThread ?? DBNull.Value)))
            {
                existingId = findCmd.ExecuteScalar() as string;
            }

            string citationId = existingId ?? $"cite_{Guid.NewGuid():N}";
            if (existingId is null)
            {
                Execute("""
                    INSERT INTO external_citations (
                        id, project_id, thread_id, turn_id, task_id, source_kind,
                        provider_id, provider_label, resource_uri, remote_item_id, title,
                        media_type, remote_revision_id, content_sha256, byte_length,
                        cached_blob_rel_path, excerpt, created_utc, updated_utc
                    )
                    VALUES (
                        $id, $pid, $tid, $turnId, $taskId, $sk,
                        $provId, $provLabel, $uri, $itemId, $title,
                        $media, $revId, $sha, $len,
                        $blobRel, $excerpt, $created, $updated
                    );
                    """, tx,
                    ("$id", citationId),
                    ("$pid", pid),
                    ("$tid", (object?)normThread ?? DBNull.Value),
                    ("$turnId", (object?)normTurn ?? DBNull.Value),
                    ("$taskId", (object?)normTask ?? DBNull.Value),
                    ("$sk", sourceKindStr),
                    ("$provId", provId),
                    ("$provLabel", provLabel),
                    ("$uri", uri),
                    ("$itemId", (object?)normItem ?? DBNull.Value),
                    ("$title", effTitle),
                    ("$media", effMediaType),
                    ("$revId", (object?)normRev ?? DBNull.Value),
                    ("$sha", sha256),
                    ("$len", (long)contentBytes.Length),
                    ("$blobRel", relBlobPath),
                    ("$excerpt", excerpt),
                    ("$created", now),
                    ("$updated", now));
            }
            else
            {
                Execute("""
                    UPDATE external_citations
                    SET turn_id = COALESCE($turnId, turn_id),
                        task_id = COALESCE($taskId, task_id),
                        provider_label = $provLabel,
                        remote_item_id = COALESCE($itemId, remote_item_id),
                        title = $title,
                        media_type = $media,
                        remote_revision_id = $revId,
                        content_sha256 = $sha,
                        byte_length = $len,
                        cached_blob_rel_path = $blobRel,
                        excerpt = $excerpt,
                        updated_utc = $updated
                    WHERE id = $id;
                    """, tx,
                    ("$turnId", (object?)normTurn ?? DBNull.Value),
                    ("$taskId", (object?)normTask ?? DBNull.Value),
                    ("$provLabel", provLabel),
                    ("$itemId", (object?)normItem ?? DBNull.Value),
                    ("$title", effTitle),
                    ("$media", effMediaType),
                    ("$revId", (object?)normRev ?? DBNull.Value),
                    ("$sha", sha256),
                    ("$len", (long)contentBytes.Length),
                    ("$blobRel", relBlobPath),
                    ("$excerpt", excerpt),
                    ("$updated", now),
                    ("$id", citationId));
            }

            var record = GetExternalCitationInternal(citationId, tx)!;
            tx.Commit();
            return record;
        }
    }

    public ExternalCitationRecord UpdateExternalCitationSnapshot(
        string citationId,
        ReadOnlySpan<byte> newContentBytes,
        string? newRemoteRevisionId,
        string? newTitle = null,
        string? newMediaType = null)
    {
        if (string.IsNullOrWhiteSpace(citationId))
            throw new WorkspaceValidationException("invalid_argument", "Citation ID is required.");

        string trimmedId = citationId.Trim();
        var (sha256, relBlobPath) = SaveConnectorBlobAtomically(newContentBytes);
        string excerpt = ConnectorFormatters.BuildExcerpt(newContentBytes);
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetExternalCitationInternal(trimmedId, tx)
                ?? throw new WorkspaceNotFoundException("resource_not_found", $"External citation '{trimmedId}' was not found.");

            Execute("""
                UPDATE external_citations
                SET title = $title,
                    media_type = $media,
                    remote_revision_id = $revId,
                    content_sha256 = $sha,
                    byte_length = $len,
                    cached_blob_rel_path = $blobRel,
                    excerpt = $excerpt,
                    updated_utc = $updated
                WHERE id = $id;
                """, tx,
                ("$title", string.IsNullOrWhiteSpace(newTitle) ? existing.Title : newTitle.Trim()),
                ("$media", string.IsNullOrWhiteSpace(newMediaType) ? existing.MediaType : newMediaType.Trim()),
                ("$revId", (object?)NullIfEmpty(newRemoteRevisionId) ?? DBNull.Value),
                ("$sha", sha256),
                ("$len", (long)newContentBytes.Length),
                ("$blobRel", relBlobPath),
                ("$excerpt", excerpt),
                ("$updated", now),
                ("$id", trimmedId));

            var updated = GetExternalCitationInternal(trimmedId, tx)!;
            tx.Commit();
            return updated;
        }
    }

    public ExternalCitationRecord? GetExternalCitation(string citationId)
    {
        if (string.IsNullOrWhiteSpace(citationId))
            return null;

        lock (_gate)
        {
            return GetExternalCitationInternal(citationId.Trim(), null);
        }
    }

    public ExternalCitationRecord RequireExternalCitation(string citationId)
    {
        if (string.IsNullOrWhiteSpace(citationId))
            throw new WorkspaceValidationException("invalid_argument", "Citation ID is required.");

        string trimmed = citationId.Trim();
        lock (_gate)
        {
            return GetExternalCitationInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("resource_not_found", $"External citation '{trimmed}' was not found.");
        }
    }

    public byte[] ReadExternalCitationBytes(string citationId)
    {
        var citation = RequireExternalCitation(citationId);
        return ReadConnectorBlobBytes(citation.CachedBlobRelPath);
    }

    public IReadOnlyList<ExternalCitationRecord> ListExternalCitations(string projectId, string? threadId = null)
    {
        var project = RequireProject(projectId);
        string? normThread = NullIfEmpty(threadId);

        lock (_gate)
        {
            using var cmd = normThread is null
                ? Command("""
                    SELECT id, project_id, thread_id, turn_id, task_id, source_kind,
                           provider_id, provider_label, resource_uri, remote_item_id, title,
                           media_type, remote_revision_id, content_sha256, byte_length,
                           cached_blob_rel_path, excerpt, created_utc, updated_utc
                    FROM external_citations
                    WHERE project_id = $pid
                    ORDER BY updated_utc DESC, rowid DESC;
                    """, null, ("$pid", project.Id))
                : Command("""
                    SELECT id, project_id, thread_id, turn_id, task_id, source_kind,
                           provider_id, provider_label, resource_uri, remote_item_id, title,
                           media_type, remote_revision_id, content_sha256, byte_length,
                           cached_blob_rel_path, excerpt, created_utc, updated_utc
                    FROM external_citations
                    WHERE project_id = $pid AND thread_id = $tid
                    ORDER BY updated_utc DESC, rowid DESC;
                    """, null, ("$pid", project.Id), ("$tid", normThread));

            using var rdr = cmd.ExecuteReader();
            var list = new List<ExternalCitationRecord>();
            while (rdr.Read())
                list.Add(ReadExternalCitation(rdr));
            return list;
        }
    }

    // ==================== 5. Connector Write-Back Records ====================

    public ConnectorWritebackRecord CreateConnectorWritebackRecord(
        string projectId,
        string connectorId,
        string remoteItemId,
        string resourceUri,
        string title,
        string baseRevisionId,
        string baseSha256,
        ReadOnlySpan<byte> proposedBytes,
        ConnectorWritebackStatus status,
        string diffText,
        string summary,
        string? citationId = null,
        string? taskId = null,
        string? stepId = null,
        string? approvalId = null,
        string? grantId = null)
    {
        if (string.IsNullOrWhiteSpace(projectId))
            throw new WorkspaceValidationException("invalid_argument", "Project ID is required.");
        if (string.IsNullOrWhiteSpace(connectorId))
            throw new WorkspaceValidationException("invalid_argument", "Connector ID is required.");
        if (string.IsNullOrWhiteSpace(remoteItemId))
            throw new WorkspaceValidationException("invalid_argument", "Remote item ID is required.");
        if (string.IsNullOrWhiteSpace(baseRevisionId))
            throw new WorkspaceValidationException("invalid_argument", "Base revision ID is required.");

        var (proposedSha, proposedRelPath) = SaveConnectorBlobAtomically(proposedBytes);
        string id = $"wb_{Guid.NewGuid():N}";
        string pid = projectId.Trim();
        string cid = connectorId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            if (GetProjectInternal(pid, tx) is null)
                throw new WorkspaceNotFoundException("project_not_found", $"Project '{pid}' was not found.");
            if (GetCloudConnectorInternal(cid, tx) is null)
                throw new WorkspaceNotFoundException("connector_not_found", $"Cloud connector '{cid}' was not found.");

            Execute("""
                INSERT INTO connector_writeback_records (
                    id, project_id, connector_id, citation_id, task_id, step_id, approval_id, grant_id,
                    remote_item_id, resource_uri, title, base_revision_id, base_sha256,
                    proposed_sha256, proposed_blob_rel_path, status,
                    resulting_revision_id, conflict_remote_revision_id, conflict_remote_sha256,
                    conflict_remote_blob_rel_path, conflict_copy_uri, conflict_artifact_id,
                    diff_text, summary, created_utc, updated_utc
                )
                VALUES (
                    $id, $pid, $cid, $citeId, $taskId, $stepId, $appId, $grantId,
                    $itemId, $uri, $title, $baseRev, $baseSha,
                    $propSha, $propRel, $status,
                    NULL, NULL, NULL,
                    NULL, NULL, NULL,
                    $diff, $summary, $created, $updated
                );
                """, tx,
                ("$id", id),
                ("$pid", pid),
                ("$cid", cid),
                ("$citeId", (object?)NullIfEmpty(citationId) ?? DBNull.Value),
                ("$taskId", (object?)NullIfEmpty(taskId) ?? DBNull.Value),
                ("$stepId", (object?)NullIfEmpty(stepId) ?? DBNull.Value),
                ("$appId", (object?)NullIfEmpty(approvalId) ?? DBNull.Value),
                ("$grantId", (object?)NullIfEmpty(grantId) ?? DBNull.Value),
                ("$itemId", remoteItemId.Trim()),
                ("$uri", resourceUri.Trim()),
                ("$title", string.IsNullOrWhiteSpace(title) ? remoteItemId.Trim() : title.Trim()),
                ("$baseRev", baseRevisionId.Trim()),
                ("$baseSha", baseSha256.Trim().ToLowerInvariant()),
                ("$propSha", proposedSha),
                ("$propRel", proposedRelPath),
                ("$status", ConnectorFormatters.FormatWritebackStatus(status)),
                ("$diff", diffText ?? ""),
                ("$summary", summary ?? ""),
                ("$created", now),
                ("$updated", now));

            var created = GetConnectorWritebackInternal(id, tx)!;
            tx.Commit();
            return created;
        }
    }

    public ConnectorWritebackRecord UpdateConnectorWritebackRecord(
        string writebackId,
        ConnectorWritebackStatus status,
        string? approvalId = null,
        string? grantId = null,
        string? resultingRevisionId = null,
        string? conflictRemoteRevisionId = null,
        string? conflictRemoteSha256 = null,
        string? conflictRemoteBlobRelPath = null,
        string? conflictCopyUri = null,
        string? conflictArtifactId = null,
        string? diffText = null,
        string? summary = null)
    {
        if (string.IsNullOrWhiteSpace(writebackId))
            throw new WorkspaceValidationException("invalid_argument", "Writeback ID is required.");

        string trimmed = writebackId.Trim();
        long now = NowUtcMs();

        lock (_gate)
        {
            using var tx = BeginTransaction();
            var existing = GetConnectorWritebackInternal(trimmed, tx)
                ?? throw new WorkspaceNotFoundException("writeback_not_found", $"Connector writeback '{trimmed}' was not found.");

            Execute("""
                UPDATE connector_writeback_records
                SET status = $status,
                    approval_id = COALESCE($appId, approval_id),
                    grant_id = COALESCE($grantId, grant_id),
                    resulting_revision_id = COALESCE($resRev, resulting_revision_id),
                    conflict_remote_revision_id = COALESCE($cRemRev, conflict_remote_revision_id),
                    conflict_remote_sha256 = COALESCE($cRemSha, conflict_remote_sha256),
                    conflict_remote_blob_rel_path = COALESCE($cRemBlob, conflict_remote_blob_rel_path),
                    conflict_copy_uri = COALESCE($cCopyUri, conflict_copy_uri),
                    conflict_artifact_id = COALESCE($cArtId, conflict_artifact_id),
                    diff_text = $diff,
                    summary = $summary,
                    updated_utc = $updated
                WHERE id = $id;
                """, tx,
                ("$status", ConnectorFormatters.FormatWritebackStatus(status)),
                ("$appId", (object?)NullIfEmpty(approvalId) ?? DBNull.Value),
                ("$grantId", (object?)NullIfEmpty(grantId) ?? DBNull.Value),
                ("$resRev", (object?)NullIfEmpty(resultingRevisionId) ?? DBNull.Value),
                ("$cRemRev", (object?)NullIfEmpty(conflictRemoteRevisionId) ?? DBNull.Value),
                ("$cRemSha", (object?)NullIfEmpty(conflictRemoteSha256) ?? DBNull.Value),
                ("$cRemBlob", (object?)NullIfEmpty(conflictRemoteBlobRelPath) ?? DBNull.Value),
                ("$cCopyUri", (object?)NullIfEmpty(conflictCopyUri) ?? DBNull.Value),
                ("$cArtId", (object?)NullIfEmpty(conflictArtifactId) ?? DBNull.Value),
                ("$diff", diffText ?? existing.DiffText),
                ("$summary", summary ?? existing.Summary),
                ("$updated", now),
                ("$id", trimmed));

            var updated = GetConnectorWritebackInternal(trimmed, tx)!;
            tx.Commit();
            return updated;
        }
    }

    public ConnectorWritebackRecord? GetConnectorWritebackRecord(string writebackId)
    {
        if (string.IsNullOrWhiteSpace(writebackId))
            return null;

        lock (_gate)
        {
            return GetConnectorWritebackInternal(writebackId.Trim(), null);
        }
    }

    public ConnectorWritebackRecord RequireConnectorWritebackRecord(string writebackId)
    {
        if (string.IsNullOrWhiteSpace(writebackId))
            throw new WorkspaceValidationException("invalid_argument", "Writeback ID is required.");

        string trimmed = writebackId.Trim();
        lock (_gate)
        {
            return GetConnectorWritebackInternal(trimmed, null)
                ?? throw new WorkspaceNotFoundException("writeback_not_found", $"Connector writeback '{trimmed}' was not found.");
        }
    }

    public IReadOnlyList<ConnectorWritebackRecord> ListConnectorWritebackRecords(string projectId, string? connectorId = null)
    {
        var project = RequireProject(projectId);
        string? normConn = NullIfEmpty(connectorId);

        lock (_gate)
        {
            using var cmd = normConn is null
                ? Command("""
                    SELECT id, project_id, connector_id, citation_id, task_id, step_id, approval_id, grant_id,
                           remote_item_id, resource_uri, title, base_revision_id, base_sha256,
                           proposed_sha256, proposed_blob_rel_path, status,
                           resulting_revision_id, conflict_remote_revision_id, conflict_remote_sha256,
                           conflict_remote_blob_rel_path, conflict_copy_uri, conflict_artifact_id,
                           diff_text, summary, created_utc, updated_utc
                    FROM connector_writeback_records
                    WHERE project_id = $pid
                    ORDER BY updated_utc DESC, rowid DESC;
                    """, null, ("$pid", project.Id))
                : Command("""
                    SELECT id, project_id, connector_id, citation_id, task_id, step_id, approval_id, grant_id,
                           remote_item_id, resource_uri, title, base_revision_id, base_sha256,
                           proposed_sha256, proposed_blob_rel_path, status,
                           resulting_revision_id, conflict_remote_revision_id, conflict_remote_sha256,
                           conflict_remote_blob_rel_path, conflict_copy_uri, conflict_artifact_id,
                           diff_text, summary, created_utc, updated_utc
                    FROM connector_writeback_records
                    WHERE project_id = $pid AND connector_id = $cid
                    ORDER BY updated_utc DESC, rowid DESC;
                    """, null, ("$pid", project.Id), ("$cid", normConn));

            using var rdr = cmd.ExecuteReader();
            var list = new List<ConnectorWritebackRecord>();
            while (rdr.Read())
                list.Add(ReadConnectorWriteback(rdr));
            return list;
        }
    }

    // ==================== Private Row Readers ====================

    private McpServerRecord? GetMcpServerInternal(string serverId, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, display_name, transport_kind, command, arguments_json, working_directory,
                   endpoint_url, endpoint_origin, requested_protocol_version, negotiated_protocol_version,
                   server_name, server_version, capabilities_json, status, last_pid,
                   last_error_code, last_error_message, credential_revision, created_utc, updated_utc
            FROM mcp_servers
            WHERE id = $id;
            """, tx, ("$id", serverId));
        using var rdr = cmd.ExecuteReader();
        return rdr.Read() ? ReadMcpServer(rdr) : null;
    }

    private static McpServerRecord ReadMcpServer(SqliteDataReader rdr) =>
        new(
            Id: rdr.GetString(0),
            DisplayName: rdr.GetString(1),
            TransportKind: ConnectorFormatters.ParseMcpTransportKind(rdr.GetString(2)),
            Command: rdr.IsDBNull(3) ? null : rdr.GetString(3),
            Arguments: DeserializeStringList(rdr.GetString(4)),
            WorkingDirectory: rdr.IsDBNull(5) ? null : rdr.GetString(5),
            EndpointUrl: rdr.IsDBNull(6) ? null : rdr.GetString(6),
            EndpointOrigin: rdr.IsDBNull(7) ? null : rdr.GetString(7),
            RequestedProtocolVersion: rdr.GetString(8),
            NegotiatedProtocolVersion: rdr.IsDBNull(9) ? null : rdr.GetString(9),
            ServerName: rdr.IsDBNull(10) ? null : rdr.GetString(10),
            ServerVersion: rdr.IsDBNull(11) ? null : rdr.GetString(11),
            CapabilitiesJson: rdr.GetString(12),
            Status: ConnectorFormatters.ParseMcpServerStatus(rdr.GetString(13)),
            LastPid: rdr.IsDBNull(14) ? null : (int)rdr.GetInt64(14),
            LastErrorCode: rdr.IsDBNull(15) ? null : rdr.GetString(15),
            LastErrorMessage: rdr.IsDBNull(16) ? null : rdr.GetString(16),
            CredentialRevision: rdr.GetInt64(17),
            CreatedUtc: rdr.GetInt64(18),
            UpdatedUtc: rdr.GetInt64(19));

    private PluginRegistrationRecord? GetPluginRegistrationInternal(string pluginId, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, manifest_path, schema_version, display_name, version, description,
                   publisher_name, publisher_domain, publisher_verified, publisher_contact,
                   entry_kind, entry_target, requested_capabilities_json, manifest_json, manifest_sha256,
                   status, last_host_pid, last_error_code, last_error_message, created_utc, updated_utc
            FROM plugin_registrations
            WHERE id = $id;
            """, tx, ("$id", pluginId));
        using var rdr = cmd.ExecuteReader();
        return rdr.Read() ? ReadPluginRegistration(rdr) : null;
    }

    private static PluginRegistrationRecord ReadPluginRegistration(SqliteDataReader rdr) =>
        new(
            Id: rdr.GetString(0),
            ManifestPath: rdr.GetString(1),
            SchemaVersion: rdr.GetString(2),
            DisplayName: rdr.GetString(3),
            Version: rdr.GetString(4),
            Description: rdr.GetString(5),
            PublisherName: rdr.GetString(6),
            PublisherDomain: rdr.GetString(7),
            PublisherVerified: rdr.GetInt64(8) != 0,
            PublisherContact: rdr.GetString(9),
            EntryKind: rdr.GetString(10),
            EntryTarget: rdr.GetString(11),
            RequestedCapabilities: DeserializeStringList(rdr.GetString(12)),
            ManifestJson: rdr.GetString(13),
            ManifestSha256: rdr.GetString(14),
            Status: ConnectorFormatters.ParsePluginStatus(rdr.GetString(15)),
            LastHostPid: rdr.IsDBNull(16) ? null : (int)rdr.GetInt64(16),
            LastErrorCode: rdr.IsDBNull(17) ? null : rdr.GetString(17),
            LastErrorMessage: rdr.IsDBNull(18) ? null : rdr.GetString(18),
            CreatedUtc: rdr.GetInt64(19),
            UpdatedUtc: rdr.GetInt64(20));

    private CloudConnectorRecord? GetCloudConnectorInternal(string connectorId, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, provider_kind, display_name, endpoint_base_url, endpoint_origin,
                   authorization_endpoint, token_endpoint, revocation_endpoint, client_id,
                   granted_scopes_json, account_label, lifecycle_state, credential_revision,
                   last_error_code, last_error_message, created_utc, updated_utc
            FROM cloud_connectors
            WHERE id = $id;
            """, tx, ("$id", connectorId));
        using var rdr = cmd.ExecuteReader();
        return rdr.Read() ? ReadCloudConnector(rdr) : null;
    }

    private static CloudConnectorRecord ReadCloudConnector(SqliteDataReader rdr) =>
        new(
            Id: rdr.GetString(0),
            ProviderKind: rdr.GetString(1),
            DisplayName: rdr.GetString(2),
            EndpointBaseUrl: rdr.GetString(3),
            EndpointOrigin: rdr.GetString(4),
            AuthorizationEndpoint: rdr.GetString(5),
            TokenEndpoint: rdr.GetString(6),
            RevocationEndpoint: rdr.IsDBNull(7) ? null : rdr.GetString(7),
            ClientId: rdr.GetString(8),
            GrantedScopes: DeserializeStringList(rdr.GetString(9)),
            AccountLabel: rdr.IsDBNull(10) ? null : rdr.GetString(10),
            LifecycleState: ConnectorFormatters.ParseConnectorLifecycleState(rdr.GetString(11)),
            CredentialRevision: rdr.GetInt64(12),
            LastErrorCode: rdr.IsDBNull(13) ? null : rdr.GetString(13),
            LastErrorMessage: rdr.IsDBNull(14) ? null : rdr.GetString(14),
            CreatedUtc: rdr.GetInt64(15),
            UpdatedUtc: rdr.GetInt64(16));

    private ExternalCitationRecord? GetExternalCitationInternal(string citationId, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, project_id, thread_id, turn_id, task_id, source_kind,
                   provider_id, provider_label, resource_uri, remote_item_id, title,
                   media_type, remote_revision_id, content_sha256, byte_length,
                   cached_blob_rel_path, excerpt, created_utc, updated_utc
            FROM external_citations
            WHERE id = $id;
            """, tx, ("$id", citationId));
        using var rdr = cmd.ExecuteReader();
        return rdr.Read() ? ReadExternalCitation(rdr) : null;
    }

    private static ExternalCitationRecord ReadExternalCitation(SqliteDataReader rdr) =>
        new(
            Id: rdr.GetString(0),
            ProjectId: rdr.GetString(1),
            ThreadId: rdr.IsDBNull(2) ? null : rdr.GetString(2),
            TurnId: rdr.IsDBNull(3) ? null : rdr.GetString(3),
            TaskId: rdr.IsDBNull(4) ? null : rdr.GetString(4),
            SourceKind: ConnectorFormatters.ParseCitationSourceKind(rdr.GetString(5)),
            ProviderId: rdr.GetString(6),
            ProviderLabel: rdr.GetString(7),
            ResourceUri: rdr.GetString(8),
            RemoteItemId: rdr.IsDBNull(9) ? null : rdr.GetString(9),
            Title: rdr.GetString(10),
            MediaType: rdr.GetString(11),
            RemoteRevisionId: rdr.IsDBNull(12) ? null : rdr.GetString(12),
            ContentSha256: rdr.GetString(13),
            ByteLength: rdr.GetInt64(14),
            CachedBlobRelPath: rdr.GetString(15),
            Excerpt: rdr.GetString(16),
            CreatedUtc: rdr.GetInt64(17),
            UpdatedUtc: rdr.GetInt64(18));

    private ConnectorWritebackRecord? GetConnectorWritebackInternal(string writebackId, SqliteTransaction? tx)
    {
        using var cmd = Command("""
            SELECT id, project_id, connector_id, citation_id, task_id, step_id, approval_id, grant_id,
                   remote_item_id, resource_uri, title, base_revision_id, base_sha256,
                   proposed_sha256, proposed_blob_rel_path, status,
                   resulting_revision_id, conflict_remote_revision_id, conflict_remote_sha256,
                   conflict_remote_blob_rel_path, conflict_copy_uri, conflict_artifact_id,
                   diff_text, summary, created_utc, updated_utc
            FROM connector_writeback_records
            WHERE id = $id;
            """, tx, ("$id", writebackId));
        using var rdr = cmd.ExecuteReader();
        return rdr.Read() ? ReadConnectorWriteback(rdr) : null;
    }

    private static ConnectorWritebackRecord ReadConnectorWriteback(SqliteDataReader rdr) =>
        new(
            Id: rdr.GetString(0),
            ProjectId: rdr.GetString(1),
            ConnectorId: rdr.GetString(2),
            CitationId: rdr.IsDBNull(3) ? null : rdr.GetString(3),
            TaskId: rdr.IsDBNull(4) ? null : rdr.GetString(4),
            StepId: rdr.IsDBNull(5) ? null : rdr.GetString(5),
            ApprovalId: rdr.IsDBNull(6) ? null : rdr.GetString(6),
            GrantId: rdr.IsDBNull(7) ? null : rdr.GetString(7),
            RemoteItemId: rdr.GetString(8),
            ResourceUri: rdr.GetString(9),
            Title: rdr.GetString(10),
            BaseRevisionId: rdr.GetString(11),
            BaseSha256: rdr.GetString(12),
            ProposedSha256: rdr.GetString(13),
            ProposedBlobRelPath: rdr.GetString(14),
            Status: ConnectorFormatters.ParseWritebackStatus(rdr.GetString(15)),
            ResultingRevisionId: rdr.IsDBNull(16) ? null : rdr.GetString(16),
            ConflictRemoteRevisionId: rdr.IsDBNull(17) ? null : rdr.GetString(17),
            ConflictRemoteSha256: rdr.IsDBNull(18) ? null : rdr.GetString(18),
            ConflictRemoteBlobRelPath: rdr.IsDBNull(19) ? null : rdr.GetString(19),
            ConflictCopyUri: rdr.IsDBNull(20) ? null : rdr.GetString(20),
            ConflictArtifactId: rdr.IsDBNull(21) ? null : rdr.GetString(21),
            DiffText: rdr.GetString(22),
            Summary: rdr.GetString(23),
            CreatedUtc: rdr.GetInt64(24),
            UpdatedUtc: rdr.GetInt64(25));

    private static IReadOnlyList<string> DeserializeStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        try
        {
            var parsed = JsonSerializer.Deserialize<string[]>(json);
            return parsed ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
