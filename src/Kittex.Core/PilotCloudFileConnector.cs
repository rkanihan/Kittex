using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kittex.Core;

public static class PilotCloudScopes
{
    public const string FilesRead = "files.read";
    public const string FilesWrite = "files.write";

    public static IReadOnlyList<string> DefaultInitialScopes { get; } = [FilesRead];

    public static IReadOnlyList<string> AllSupportedScopes { get; } = [FilesRead, FilesWrite];

    public static IReadOnlyList<string> ValidateAndNormalizeScopes(IEnumerable<string>? requestedScopes, bool defaultToRead = true)
    {
        var normalized = ConnectorScopeConsentRequiredException.NormalizeScopeList(requestedScopes);
        if (normalized.Count == 0 && defaultToRead)
            return [FilesRead];

        foreach (string scope in normalized)
        {
            if (!AllSupportedScopes.Contains(scope, StringComparer.OrdinalIgnoreCase))
            {
                throw new WorkspaceValidationException(
                    "invalid_connector_scope",
                    $"Unsupported cloud connector OAuth scope '{scope}'. Supported scopes: {string.Join(", ", AllSupportedScopes)}.");
            }
        }

        return normalized;
    }
}

public sealed class PilotCloudFileConnectorClient : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly WorkspaceStore _store;
    private readonly IConnectorSecretStore _secretStore;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ConcurrentDictionary<string, PendingOAuthSession> _pendingSessions = new(StringComparer.Ordinal);
    private int _disposed;

    public PilotCloudFileConnectorClient(
        WorkspaceStore store,
        IConnectorSecretStore? secretStore = null,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        _secretStore = secretStore ?? new InMemoryConnectorSecretStore();
        if (httpClient is null)
        {
            _httpClient = OriginCredentialGuard.CreateOriginBoundHttpClient();
            _ownsHttpClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
    }

    public WorkspaceStore Store => _store;

    public IConnectorSecretStore SecretStore => _secretStore;

    // ==================== OAuth 2.0 + PKCE Consent & Incremental Scope Expansion ====================

    public PendingOAuthSession BeginConsentFlow(
        string connectorId,
        IReadOnlyList<string>? requestedScopes = null,
        string? redirectUri = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var connector = _store.RequireCloudConnector(connectorId);

        var requested = PilotCloudScopes.ValidateAndNormalizeScopes(requestedScopes, defaultToRead: true);
        // Merge with existing active scopes so incremental expansion always requests the superset
        IReadOnlyList<string> effectiveRequested = connector.LifecycleState == CloudConnectorLifecycleState.Active &&
                                                   connector.GrantedScopes.Count > 0
            ? ConnectorScopeConsentRequiredException.NormalizeScopeList(connector.GrantedScopes.Concat(requested))
            : requested;

        string state = ConnectorSecretCodec.ToBase64Url(RandomNumberGenerator.GetBytes(32));
        string codeVerifier = ConnectorSecretCodec.ToBase64Url(RandomNumberGenerator.GetBytes(32));
        byte[] challengeHash = SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier));
        string codeChallenge = ConnectorSecretCodec.ToBase64Url(challengeHash);

        string effRedirectUri = string.IsNullOrWhiteSpace(redirectUri)
            ? "http://127.0.0.1/oauth/callback"
            : redirectUri.Trim();

        string scopeParam = string.Join(' ', effectiveRequested);
        string sep = connector.AuthorizationEndpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        string authUrl =
            $"{connector.AuthorizationEndpoint}{sep}" +
            $"response_type=code" +
            $"&client_id={Uri.EscapeDataString(connector.ClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(effRedirectUri)}" +
            $"&scope={Uri.EscapeDataString(scopeParam)}" +
            $"&state={Uri.EscapeDataString(state)}" +
            $"&code_challenge={Uri.EscapeDataString(codeChallenge)}" +
            $"&code_challenge_method=S256";

        // Evict any prior pending session for this connector so stale sessions cannot accumulate or replay
        foreach (var kv in _pendingSessions)
        {
            if (string.Equals(kv.Value.ConnectorId, connector.Id, StringComparison.Ordinal))
                _pendingSessions.TryRemove(kv.Key, out _);
        }

        string sessionId = $"oauth_{Guid.NewGuid():N}";
        var session = new PendingOAuthSession(
            SessionId: sessionId,
            ConnectorId: connector.Id,
            RequestedScopes: effectiveRequested,
            State: state,
            CodeVerifier: codeVerifier,
            CodeChallenge: codeChallenge,
            RedirectUri: effRedirectUri,
            AuthorizationUrl: authUrl,
            CreatedUtcMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PreviousLifecycleState: connector.LifecycleState,
            PreviousGrantedScopes: connector.GrantedScopes,
            BaseCredentialRevision: connector.CredentialRevision);

        _pendingSessions[sessionId] = session;

        // Preserve 'active' lifecycle state if incremental scope consent is initiated while already active,
        // so cancelling expanded consent never breaks existing read-only access!
        if (connector.LifecycleState != CloudConnectorLifecycleState.Active)
        {
            _store.UpdateCloudConnectorState(
                connectorId: connector.Id,
                lifecycleState: CloudConnectorLifecycleState.ConsentPending,
                lastErrorCode: null,
                lastErrorMessage: null);
        }

        return session;
    }

    public PendingOAuthSession? GetPendingConsentSession(string sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) && _pendingSessions.TryGetValue(sessionId.Trim(), out var s)
            ? s
            : null;

    public CloudConnectorRecord CancelConsentFlow(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !_pendingSessions.TryRemove(sessionId.Trim(), out var session))
            throw new WorkspaceNotFoundException("oauth_session_not_found", $"Pending OAuth session '{sessionId}' was not found.");

        var current = _store.RequireCloudConnector(session.ConnectorId);
        if (current.LifecycleState == CloudConnectorLifecycleState.ConsentPending)
        {
            var restoredState = session.PreviousLifecycleState == CloudConnectorLifecycleState.ConsentPending
                ? CloudConnectorLifecycleState.Disconnected
                : session.PreviousLifecycleState;
            return _store.UpdateCloudConnectorState(
                connectorId: current.Id,
                lifecycleState: restoredState,
                grantedScopes: session.PreviousGrantedScopes);
        }

        return current;
    }

    public async Task<CloudConnectorRecord> CompleteConsentFlowAsync(
        string sessionId,
        string authorizationCode,
        string? returnedState,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (string.IsNullOrWhiteSpace(sessionId) || !_pendingSessions.TryRemove(sessionId.Trim(), out var session))
        {
            throw new WorkspaceNotFoundException(
                "oauth_session_not_found",
                $"Pending OAuth consent session '{sessionId}' was not found or has already completed.");
        }

        var connector = _store.RequireCloudConnector(session.ConnectorId);
        if (connector.LifecycleState == CloudConnectorLifecycleState.Revoked ||
            connector.CredentialRevision != session.BaseCredentialRevision)
        {
            throw new WorkspaceNotFoundException(
                "oauth_session_not_found",
                $"Pending OAuth consent session '{session.SessionId}' is no longer valid because the connector was disconnected or updated.");
        }

        if (!FixedTimeEqualsAscii(session.State, returnedState))
        {
            if (connector.LifecycleState == CloudConnectorLifecycleState.ConsentPending)
            {
                _store.UpdateCloudConnectorState(
                    connectorId: connector.Id,
                    lifecycleState: CloudConnectorLifecycleState.Disconnected,
                    lastErrorCode: "oauth_state_mismatch",
                    lastErrorMessage: "OAuth callback state did not match the initiated consent session.");
            }

            throw new WorkspaceValidationException(
                "oauth_state_mismatch",
                "OAuth callback state parameter did not match the pending consent session.");
        }

        if (string.IsNullOrWhiteSpace(authorizationCode))
        {
            throw new WorkspaceValidationException("oauth_invalid_code", "Authorization code is required to complete OAuth consent.");
        }

        if (!Uri.TryCreate(connector.TokenEndpoint, UriKind.Absolute, out var tokenUri))
            throw new WorkspaceValidationException("invalid_endpoint_url", $"Invalid OAuth token endpoint '{connector.TokenEndpoint}'.");

        EnsureSameOriginOrThrow(connector.EndpointOrigin, tokenUri);

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = authorizationCode.Trim(),
            ["redirect_uri"] = session.RedirectUri,
            ["client_id"] = connector.ClientId,
            ["code_verifier"] = session.CodeVerifier
        });

        using var req = new HttpRequestMessage(HttpMethod.Post, tokenUri) { Content = form };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException(
                "connector_transport_error",
                $"Failed exchanging OAuth authorization code: {ex.Message}",
                ex);
        }

        using (resp)
        {
            InspectRedirectOrThrow(connector.EndpointOrigin, tokenUri, resp);
            byte[] body = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                string errDetail = TryExtractOAuthError(body) ?? $"HTTP {(int)resp.StatusCode}";
                throw new WorkspaceValidationException(
                    "oauth_token_exchange_failed",
                    $"OAuth token exchange failed: {errDetail}");
            }

            string? accessToken;
            string? refreshToken;
            string tokenType;
            long? expiresUtcMs = null;
            IReadOnlyList<string> grantedScopes;
            string? accountLabel;

            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                accessToken = McpJsonHelpers.GetString(root, "access_token") ?? McpJsonHelpers.GetString(root, "accessToken");
                refreshToken = McpJsonHelpers.GetString(root, "refresh_token") ?? McpJsonHelpers.GetString(root, "refreshToken");
                tokenType = McpJsonHelpers.GetString(root, "token_type") ?? "Bearer";
                if (McpJsonHelpers.GetInt32(root, "expires_in") is > 0 and int expSec)
                {
                    expiresUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (expSec * 1000L);
                }

                string? rawScope = McpJsonHelpers.GetString(root, "scope");
                grantedScopes = !string.IsNullOrWhiteSpace(rawScope)
                    ? PilotCloudScopes.ValidateAndNormalizeScopes([rawScope], defaultToRead: false)
                    : session.RequestedScopes;

                if (connector.LifecycleState == CloudConnectorLifecycleState.Active && session.PreviousGrantedScopes.Count > 0)
                {
                    grantedScopes = ConnectorScopeConsentRequiredException.NormalizeScopeList(
                        session.PreviousGrantedScopes.Concat(grantedScopes));
                }

                accountLabel = McpJsonHelpers.GetString(root, "account_label")
                               ?? McpJsonHelpers.GetString(root, "account")
                               ?? connector.AccountLabel
                               ?? "pilot-user@example.com";
            }
            catch (WorkspaceException)
            {
                throw;
            }
            catch (JsonException ex)
            {
                throw new WorkspaceValidationException("oauth_token_exchange_failed", $"Malformed OAuth token response: {ex.Message}", ex);
            }

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                throw new WorkspaceValidationException("oauth_token_exchange_failed", "OAuth token endpoint did not return an access_token.");
            }

            var secretBundle = new ConnectorOAuthSecretBundle(
                AccessToken: accessToken,
                RefreshToken: refreshToken,
                TokenType: tokenType,
                ExpiresUtcMs: expiresUtcMs);
            string encodedBundle = ConnectorSecretCodec.EncodeOAuthBundle(secretBundle);
            _secretStore.SaveSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(connector.Id), encodedBundle);

            return _store.UpdateCloudConnectorState(
                connectorId: connector.Id,
                lifecycleState: CloudConnectorLifecycleState.Active,
                grantedScopes: grantedScopes,
                accountLabel: accountLabel,
                incrementCredentialRevision: true,
                lastErrorCode: null,
                lastErrorMessage: null);
        }
    }

    public CloudConnectorRecord EnsureScopes(string connectorId, IEnumerable<string> requiredScopes)
    {
        var connector = RequireActiveConnectorWithSecret(connectorId, out _);
        var normalizedRequired = PilotCloudScopes.ValidateAndNormalizeScopes(requiredScopes, defaultToRead: false);
        var missing = ConnectorScopeConsentRequiredException.ComputeMissingScopes(connector.GrantedScopes, normalizedRequired);
        if (missing.Count > 0)
        {
            var expandedTarget = ConnectorScopeConsentRequiredException.NormalizeScopeList(
                connector.GrantedScopes.Concat(normalizedRequired));
            throw new ConnectorScopeConsentRequiredException(
                message: $"Connector '{connector.DisplayName}' requires additional OAuth permission scope(s): {string.Join(", ", missing)}.",
                currentScopes: connector.GrantedScopes,
                requiredScopes: expandedTarget,
                missingScopes: missing,
                connectorId: connector.Id);
        }

        return connector;
    }

    public async Task<CloudConnectorRecord> DisconnectConnectorAsync(
        string connectorId,
        bool markRevoked = true,
        CancellationToken cancellationToken = default)
    {
        var connector = _store.RequireCloudConnector(connectorId);

        foreach (var kv in _pendingSessions)
        {
            if (string.Equals(kv.Value.ConnectorId, connector.Id, StringComparison.Ordinal))
                _pendingSessions.TryRemove(kv.Key, out _);
        }

        string keyId = ConnectorSecretCodec.GetConnectorOAuthKeyId(connector.Id);
        string? stored = _secretStore.ReadSecret(keyId);
        var bundle = ConnectorSecretCodec.DecodeOAuthBundle(stored);

        if (bundle is not null &&
            !string.IsNullOrWhiteSpace(connector.RevocationEndpoint) &&
            Uri.TryCreate(connector.RevocationEndpoint, UriKind.Absolute, out var revokeUri))
        {
            try
            {
                using var revokeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                revokeCts.CancelAfter(TimeSpan.FromMilliseconds(500));
                OriginCredentialGuard.EnsureSameOrigin(connector.EndpointOrigin, revokeUri);

                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = bundle.AccessToken,
                    ["client_id"] = connector.ClientId
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, revokeUri) { Content = form };
                using var resp = await _httpClient.SendAsync(req, revokeCts.Token).ConfigureAwait(false);
                _ = resp;
            }
            catch
            {
                // Best-effort remote revocation; local vault revocation is always authoritative.
            }
        }

        _secretStore.RemoveSecret(keyId);

        return _store.UpdateCloudConnectorState(
            connectorId: connector.Id,
            lifecycleState: markRevoked ? CloudConnectorLifecycleState.Revoked : CloudConnectorLifecycleState.Disconnected,
            grantedScopes: [],
            clearAccountLabel: true,
            incrementCredentialRevision: true,
            lastErrorCode: null,
            lastErrorMessage: null);
    }

    // ==================== Cloud File Listing & Cited Reads ====================

    public async Task<IReadOnlyList<CloudFileSummary>> ListCloudFilesAsync(
        string projectId,
        string connectorId,
        CancellationToken cancellationToken = default)
    {
        var (_, connector, bundle) = RequireProjectEnabledConnector(
            projectId,
            connectorId,
            [PilotCloudScopes.FilesRead]);

        Uri listUri = BuildApiUri(connector, "/v1/files");
        using var req = CreateAuthenticatedRequest(HttpMethod.Get, connector.EndpointOrigin, listUri, bundle.AccessToken);

        using var resp = await SendConnectorHttpAsync(connector, listUri, req, cancellationToken).ConfigureAwait(false);
        await ThrowIfConnectorHttpErrorAsync(connector, resp, [PilotCloudScopes.FilesRead], cancellationToken).ConfigureAwait(false);

        byte[] body = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        JsonElement filesArr = root.ValueKind == JsonValueKind.Array
            ? root
            : (root.TryGetProperty("files", out var fEl) && fEl.ValueKind == JsonValueKind.Array ? fEl : default);

        var result = new List<CloudFileSummary>();
        if (filesArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in filesArr.EnumerateArray())
            {
                result.Add(ParseFileSummary(item));
            }
        }

        return result;
    }

    public async Task<CloudFileReadResult> ReadCloudFileAndCiteAsync(
        string projectId,
        string connectorId,
        string fileId,
        string? threadId = null,
        string? turnId = null,
        string? taskId = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileId))
            throw new WorkspaceValidationException("invalid_argument", "Cloud file ID is required.");

        string trimmedFileId = fileId.Trim();
        var (project, connector, bundle) = RequireProjectEnabledConnector(
            projectId,
            connectorId,
            [PilotCloudScopes.FilesRead]);

        var (summary, contentBytes) = await FetchRemoteFileWithContentAsync(
            connector,
            bundle.AccessToken,
            trimmedFileId,
            cancellationToken).ConfigureAwait(false);

        string resourceUri = $"cloud://{connector.Id}/files/{summary.FileId}";
        var citation = _store.UpsertExternalCitation(
            projectId: project.Id,
            sourceKind: ExternalCitationSourceKind.CloudConnector,
            providerId: connector.Id,
            providerLabel: connector.DisplayName,
            resourceUri: resourceUri,
            title: summary.Name,
            mediaType: summary.MediaType,
            contentBytes: contentBytes,
            remoteItemId: summary.FileId,
            remoteRevisionId: summary.RevisionId,
            threadId: threadId,
            turnId: turnId,
            taskId: taskId);

        string previewText = WorkDiffEngine.TryDecodeDiffText(contentBytes, out string decoded)
            ? decoded
            : $"Binary cloud file ({contentBytes.Length} bytes)";

        return new CloudFileReadResult(summary, contentBytes, previewText, citation);
    }

    // ==================== Optimistic-Concurrency Conflict-Safe Write-Back ====================

    public Task<ConnectorWritebackResult> StageOrWriteBackTextAsync(
        string projectId,
        string connectorId,
        string fileId,
        string baseRevisionId,
        string proposedText,
        string? citationId = null,
        string? taskId = null,
        string? stepId = null,
        string? explicitGrantId = null,
        bool approveImmediately = false,
        string? approvalDecision = null,
        WorkExecutionPolicy? policyOverride = null,
        bool planAlreadyApproved = false,
        CancellationToken cancellationToken = default)
    {
        byte[] utf8 = Utf8NoBom.GetBytes(proposedText ?? "");
        return StageOrWriteBackAsync(
            projectId: projectId,
            connectorId: connectorId,
            fileId: fileId,
            baseRevisionId: baseRevisionId,
            proposedBytes: utf8,
            citationId: citationId,
            taskId: taskId,
            stepId: stepId,
            explicitGrantId: explicitGrantId,
            approveImmediately: approveImmediately,
            approvalDecision: approvalDecision,
            policyOverride: policyOverride,
            planAlreadyApproved: planAlreadyApproved,
            cancellationToken: cancellationToken);
    }

    public async Task<ConnectorWritebackResult> StageOrWriteBackAsync(
        string projectId,
        string connectorId,
        string fileId,
        string baseRevisionId,
        ReadOnlyMemory<byte> proposedBytes,
        string? citationId = null,
        string? taskId = null,
        string? stepId = null,
        string? explicitGrantId = null,
        bool approveImmediately = false,
        string? approvalDecision = null,
        WorkExecutionPolicy? policyOverride = null,
        bool planAlreadyApproved = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(fileId))
            throw new WorkspaceValidationException("invalid_argument", "Cloud file ID is required.");
        if (string.IsNullOrWhiteSpace(baseRevisionId))
            throw new WorkspaceValidationException("invalid_argument", "Base revision ID is required for conflict-safe write-back.");

        string trimmedFileId = fileId.Trim();
        string trimmedBaseRev = StripQuotes(baseRevisionId.Trim());

        // Validates project enablement, active session, AND both files.read + files.write scopes
        // (throwing ConnectorScopeConsentRequiredException with 'scope_consent_required' if files.write is missing!)
        var (project, connector, bundle) = RequireProjectEnabledConnector(
            projectId,
            connectorId,
            [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]);

        string resourceUri = $"cloud://{connector.Id}/files/{trimmedFileId}";
        ExternalCitationRecord? existingCitation = ResolveBaselineCitation(project.Id, connector.Id, resourceUri, citationId);
        byte[] baseBytes = existingCitation is not null
            ? TryReadBlobOrEmpty(existingCitation.CachedBlobRelPath)
            : [];
        string baseSha = existingCitation?.ContentSha256
                         ?? Convert.ToHexStringLower(SHA256.HashData(baseBytes));
        string title = existingCitation?.Title ?? trimmedFileId;

        string diffText = WorkDiffEngine.BuildUnifiedDiff(
            relativePath: title,
            sourceExists: baseBytes.Length > 0,
            sourceBytes: baseBytes,
            proposedBytes: proposedBytes.Span);

        // Ensure a WorkTask and WorkStep exist so write-backs are always tracked in Work permissions & journal
        var (effTaskId, effStep) = EnsureWritebackWorkStep(
            project.Id,
            taskId,
            stepId,
            connector.DisplayName,
            title,
            resourceUri);

        string virtualGrantTarget = _store.GetCloudWriteGrantPath(project.Id, connector.Id, trimmedFileId);

        var staged = _store.CreateConnectorWritebackRecord(
            projectId: project.Id,
            connectorId: connector.Id,
            remoteItemId: trimmedFileId,
            resourceUri: resourceUri,
            title: title,
            baseRevisionId: trimmedBaseRev,
            baseSha256: baseSha,
            proposedBytes: proposedBytes.Span,
            status: ConnectorWritebackStatus.Staged,
            diffText: diffText,
            summary: $"Staged write-back for '{title}' against base revision '{trimmedBaseRev}'.",
            citationId: existingCitation?.Id,
            taskId: effTaskId,
            stepId: effStep.Id);

        // Handle explicit inline decision if passed by caller/CLI/UI
        if (!string.IsNullOrWhiteSpace(approvalDecision))
        {
            var parsedDec = WorkFormatters.ParseGrantDecision(approvalDecision);
            if (parsedDec == WorkGrantDecision.Deny)
            {
                _ = _store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Write,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Deny,
                    virtualScopePath: virtualGrantTarget,
                    operationId: effStep.OperationId,
                    taskId: effTaskId,
                    stepId: effStep.Id,
                    reason: $"User denied cloud write-back to '{title}'.");

                var deniedWb = _store.UpdateConnectorWritebackRecord(
                    writebackId: staged.Id,
                    status: ConnectorWritebackStatus.Denied,
                    summary: $"Write-back to '{title}' was denied by user.");

                _store.TransitionConnectorWorkStep(
                    stepId: effStep.Id,
                    status: WorkStepStatus.Denied,
                    outcomeSummary: $"Denied cloud write-back to '{title}'.",
                    errorCode: "permission_denied",
                    historyEventKind: "connector_writeback_denied");

                return new ConnectorWritebackResult(
                    Status: "denied",
                    Record: deniedWb,
                    ConflictDetected: false,
                    RemoteVersionPreserved: true,
                    LocalVersionPreserved: true);
            }

            var scopeKind = WorkFormatters.TryInferScopeKindFromDecision(approvalDecision) ?? WorkGrantScopeKind.Once;
            string grantScopePath = scopeKind == WorkGrantScopeKind.ProjectScope
                ? _store.GetCloudWriteGrantPath(project.Id, connector.Id)
                : virtualGrantTarget;

            var recordedAllow = _store.RecordConnectorWorkGrant(
                projectId: project.Id,
                capability: WorkCapability.Write,
                scopeKind: scopeKind,
                decision: WorkGrantDecision.Allow,
                virtualScopePath: grantScopePath,
                operationId: effStep.OperationId,
                taskId: effTaskId,
                stepId: effStep.Id,
                reason: $"Approved cloud write-back to '{title}'.");
            explicitGrantId ??= recordedAllow.Id;
        }
        else if (approveImmediately)
        {
            var preCheck = _store.CheckAndConsumeConnectorWorkGrant(
                projectId: project.Id,
                capability: WorkCapability.Write,
                targetVirtualPath: virtualGrantTarget,
                operationId: effStep.OperationId,
                explicitGrantId: explicitGrantId,
                taskId: effTaskId,
                stepId: effStep.Id,
                consumeOnce: false);

            if (!preCheck.Allowed && preCheck.Grant is not { Decision: WorkGrantDecision.Deny })
            {
                var oneGrant = _store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Write,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: virtualGrantTarget,
                    operationId: effStep.OperationId,
                    taskId: effTaskId,
                    stepId: effStep.Id,
                    reason: $"Approved cloud write-back to '{title}'.");
                explicitGrantId ??= oneGrant.Id;
            }
        }

        // Check active grants (and honor narrower Deny grants unconditionally!)
        var grantCheck = _store.CheckAndConsumeConnectorWorkGrant(
            projectId: project.Id,
            capability: WorkCapability.Write,
            targetVirtualPath: virtualGrantTarget,
            operationId: effStep.OperationId,
            explicitGrantId: explicitGrantId,
            taskId: effTaskId,
            stepId: effStep.Id,
            consumeOnce: true);

        if (!grantCheck.Allowed)
        {
            if (grantCheck.Grant is { Decision: WorkGrantDecision.Deny } denyGrant)
            {
                var deniedWb = _store.UpdateConnectorWritebackRecord(
                    writebackId: staged.Id,
                    status: ConnectorWritebackStatus.Denied,
                    grantId: denyGrant.Id,
                    summary: $"Write-back blocked by active deny grant '{denyGrant.Id}'.");

                _store.TransitionConnectorWorkStep(
                    stepId: effStep.Id,
                    status: WorkStepStatus.Denied,
                    outcomeSummary: $"Write-back to '{title}' blocked by deny grant.",
                    errorCode: "permission_denied",
                    historyEventKind: "connector_writeback_denied",
                    approvalOrGrantId: denyGrant.Id);

                return new ConnectorWritebackResult(
                    Status: "denied",
                    Record: deniedWb,
                    ConflictDetected: false,
                    RemoteVersionPreserved: true,
                    LocalVersionPreserved: true,
                    GrantId: denyGrant.Id);
            }

            var effPolicy = policyOverride ?? _store.GetWorkExecutionPolicy(project.Id, null);
            bool taskPlanApproved = planAlreadyApproved || HasApprovedPlanForTask(effTaskId);

            if (effPolicy == WorkExecutionPolicy.AutoWithinProjectScope)
            {
                var autoGrant = _store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Write,
                    scopeKind: WorkGrantScopeKind.ProjectScope,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: _store.GetCloudWriteGrantPath(project.Id, connector.Id),
                    operationId: effStep.OperationId,
                    taskId: effTaskId,
                    stepId: effStep.Id,
                    reason: "Auto-within-project-scope write-back grant.");
                grantCheck = new WorkGrantCheckResult(true, autoGrant, virtualGrantTarget);
            }
            else if (effPolicy == WorkExecutionPolicy.PlanFirst && (taskPlanApproved || approveImmediately))
            {
                var planOnceGrant = _store.RecordConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Write,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: virtualGrantTarget,
                    operationId: effStep.OperationId,
                    taskId: effTaskId,
                    stepId: effStep.Id,
                    reason: "Approved task plan cloud write-back grant.");
                grantCheck = _store.CheckAndConsumeConnectorWorkGrant(
                    projectId: project.Id,
                    capability: WorkCapability.Write,
                    targetVirtualPath: virtualGrantTarget,
                    operationId: effStep.OperationId,
                    explicitGrantId: planOnceGrant.Id,
                    taskId: effTaskId,
                    stepId: effStep.Id,
                    consumeOnce: true);
            }
            else if (effPolicy == WorkExecutionPolicy.PlanFirst &&
                     !string.IsNullOrWhiteSpace(taskId) &&
                     string.IsNullOrWhiteSpace(explicitGrantId) &&
                     string.IsNullOrWhiteSpace(approvalDecision))
            {
                var existingPlanApproval = _store.ListWorkApprovals(effTaskId)
                    .FirstOrDefault(static a => a.Status == WorkApprovalStatus.Pending &&
                                                a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase));

                var planApproval = existingPlanApproval ?? _store.CreateConnectorWorkApproval(
                    projectId: project.Id,
                    taskId: effTaskId,
                    stepId: effStep.Id,
                    requestIdKey: $"plan:{effTaskId}",
                    kind: CodexApprovalKind.FileChange,
                    commandOrTarget: resourceUri,
                    grantRoot: _store.GetConnectorProjectGrantRoot(project.Id),
                    reason: $"Approve Work plan before writing '{title}' to '{connector.DisplayName}' (base {trimmedBaseRev}).");

                var awaitingPlanWb = _store.UpdateConnectorWritebackRecord(
                    writebackId: staged.Id,
                    status: ConnectorWritebackStatus.AwaitingApproval,
                    approvalId: planApproval.Id,
                    summary: $"Awaiting Work plan approval before writing '{title}' to '{connector.DisplayName}'.");

                return new ConnectorWritebackResult(
                    Status: "awaiting_approval",
                    Record: awaitingPlanWb,
                    ConflictDetected: false,
                    RemoteVersionPreserved: true,
                    LocalVersionPreserved: true,
                    PendingApproval: planApproval);
            }
            else
            {
                var pendingApproval = _store.CreateConnectorWorkApproval(
                    projectId: project.Id,
                    taskId: effTaskId,
                    stepId: effStep.Id,
                    requestIdKey: $"cloud_write:{staged.Id}",
                    kind: CodexApprovalKind.FileChange,
                    commandOrTarget: resourceUri,
                    grantRoot: virtualGrantTarget,
                    reason: $"Approve writing revision to '{title}' on '{connector.DisplayName}' (base {trimmedBaseRev}).");

                var awaitingWb = _store.UpdateConnectorWritebackRecord(
                    writebackId: staged.Id,
                    status: ConnectorWritebackStatus.AwaitingApproval,
                    approvalId: pendingApproval.Id,
                    summary: $"Awaiting approval before writing '{title}' to '{connector.DisplayName}'.");

                return new ConnectorWritebackResult(
                    Status: "awaiting_approval",
                    Record: awaitingWb,
                    ConflictDetected: false,
                    RemoteVersionPreserved: true,
                    LocalVersionPreserved: true,
                    PendingApproval: pendingApproval);
            }
        }

        return await ExecuteAuthorizedWritebackCoreAsync(
            project: project,
            connector: connector,
            accessToken: bundle.AccessToken,
            writeback: staged,
            proposedBytes: proposedBytes,
            existingCitation: existingCitation,
            stepId: effStep.Id,
            grantId: grantCheck.Grant?.Id,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConnectorWritebackResult> CommitApprovedWritebackAsync(
        string writebackId,
        string? grantId = null,
        CancellationToken cancellationToken = default)
    {
        var wb = _store.RequireConnectorWritebackRecord(writebackId);
        if (wb.Status == ConnectorWritebackStatus.Denied)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"Write-back '{wb.Id}' was already denied and cannot be committed.");
        }

        if (wb.Status is ConnectorWritebackStatus.Committed or ConnectorWritebackStatus.ConflictPreserved)
        {
            ArtifactRecord? existingArtifact = !string.IsNullOrWhiteSpace(wb.ConflictArtifactId)
                ? _store.GetArtifact(wb.ConflictArtifactId)
                : null;
            ExternalCitationRecord? existingCite = !string.IsNullOrWhiteSpace(wb.CitationId)
                ? _store.GetExternalCitation(wb.CitationId)
                : null;

            return new ConnectorWritebackResult(
                Status: ConnectorFormatters.FormatWritebackStatus(wb.Status),
                Record: wb,
                ConflictDetected: wb.Status == ConnectorWritebackStatus.ConflictPreserved,
                RemoteVersionPreserved: true,
                LocalVersionPreserved: true,
                UpdatedCitation: existingCite,
                ConflictArtifact: existingArtifact,
                GrantId: wb.GrantId);
        }

        var (project, connector, bundle) = RequireProjectEnabledConnector(
            wb.ProjectId,
            wb.ConnectorId,
            [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]);

        string targetVirtualPath = _store.GetCloudWriteGrantPath(project.Id, connector.Id, wb.RemoteItemId);
        var grantCheck = _store.CheckAndConsumeConnectorWorkGrant(
            projectId: project.Id,
            capability: WorkCapability.Write,
            targetVirtualPath: targetVirtualPath,
            explicitGrantId: grantId ?? wb.GrantId,
            taskId: wb.TaskId,
            stepId: wb.StepId,
            consumeOnce: true);

        if (!grantCheck.Allowed)
        {
            throw new WorkspaceValidationException(
                "permission_denied",
                $"Write-back '{wb.Id}' does not have an active Work write grant.");
        }

        byte[] proposedBytes = _store.ReadConnectorBlobBytes(wb.ProposedBlobRelPath);
        ExternalCitationRecord? citation = !string.IsNullOrWhiteSpace(wb.CitationId)
            ? _store.GetExternalCitation(wb.CitationId)
            : ResolveBaselineCitation(project.Id, connector.Id, wb.ResourceUri, null);

        return await ExecuteAuthorizedWritebackCoreAsync(
            project: project,
            connector: connector,
            accessToken: bundle.AccessToken,
            writeback: wb,
            proposedBytes: proposedBytes,
            existingCitation: citation,
            stepId: wb.StepId,
            grantId: grantCheck.Grant?.Id ?? grantId,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task<ConnectorWritebackResult> ExecuteAuthorizedWritebackCoreAsync(
        WorkspaceProject project,
        CloudConnectorRecord connector,
        string accessToken,
        ConnectorWritebackRecord writeback,
        ReadOnlyMemory<byte> proposedBytes,
        ExternalCitationRecord? existingCitation,
        string? stepId,
        string? grantId,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(stepId))
        {
            _store.TransitionConnectorWorkStep(
                stepId: stepId,
                status: WorkStepStatus.Running,
                outcomeSummary: $"Writing revision to '{writeback.Title}' with If-Match \"{writeback.BaseRevisionId}\"…",
                historyEventKind: "connector_writeback_running",
                approvalOrGrantId: grantId);
        }

        Uri contentUri = BuildApiUri(connector, $"/v1/files/{Uri.EscapeDataString(writeback.RemoteItemId)}/content");
        string mediaType = existingCitation?.MediaType ?? WorkspaceFormatters.GuessMediaType(writeback.Title, proposedBytes.Span);

        using var putReq = CreateAuthenticatedRequest(HttpMethod.Put, connector.EndpointOrigin, contentUri, accessToken);
        putReq.Headers.TryAddWithoutValidation("If-Match", $"\"{writeback.BaseRevisionId}\"");
        putReq.Content = new ByteArrayContent(proposedBytes.ToArray());
        putReq.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);

        using var putResp = await SendConnectorHttpAsync(connector, contentUri, putReq, cancellationToken).ConfigureAwait(false);

        if (putResp.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.PreconditionFailed)
        {
            // Conflicting remote edit detected! Preserve BOTH versions without overwriting remote!
            return await HandleWritebackConflictAsync(
                project: project,
                connector: connector,
                accessToken: accessToken,
                writeback: writeback,
                proposedBytes: proposedBytes,
                mediaType: mediaType,
                existingCitation: existingCitation,
                stepId: stepId,
                grantId: grantId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        await ThrowIfConnectorHttpErrorAsync(
            connector,
            putResp,
            [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite],
            cancellationToken).ConfigureAwait(false);

        byte[] putBody = await putResp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        string? newRevId = ExtractETagHeader(putResp);
        if (string.IsNullOrWhiteSpace(newRevId) && putBody.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(putBody);
                newRevId = McpJsonHelpers.GetString(doc.RootElement, "revisionId");
            }
            catch (JsonException)
            {
            }
        }

        newRevId = string.IsNullOrWhiteSpace(newRevId) ? $"rev_{Guid.NewGuid():N}" : StripQuotes(newRevId);

        ExternalCitationRecord updatedCitation = existingCitation is not null
            ? _store.UpdateExternalCitationSnapshot(
                citationId: existingCitation.Id,
                newContentBytes: proposedBytes.Span,
                newRemoteRevisionId: newRevId,
                newTitle: writeback.Title,
                newMediaType: mediaType)
            : _store.UpsertExternalCitation(
                projectId: project.Id,
                sourceKind: ExternalCitationSourceKind.CloudConnector,
                providerId: connector.Id,
                providerLabel: connector.DisplayName,
                resourceUri: writeback.ResourceUri,
                title: writeback.Title,
                mediaType: mediaType,
                contentBytes: proposedBytes.Span,
                remoteItemId: writeback.RemoteItemId,
                remoteRevisionId: newRevId,
                taskId: writeback.TaskId);

        var committedWb = _store.UpdateConnectorWritebackRecord(
            writebackId: writeback.Id,
            status: ConnectorWritebackStatus.Committed,
            grantId: grantId,
            resultingRevisionId: newRevId,
            summary: $"Committed revision '{newRevId}' to '{writeback.Title}'.");

        if (!string.IsNullOrWhiteSpace(stepId))
        {
            _store.TransitionConnectorWorkStep(
                stepId: stepId,
                status: WorkStepStatus.Completed,
                outcomeSummary: $"Wrote revision '{newRevId}' to '{writeback.Title}'.",
                resultSha256: committedWb.ProposedSha256,
                incrementExecutionCount: true,
                historyEventKind: "connector_writeback_committed",
                approvalOrGrantId: grantId);
        }

        return new ConnectorWritebackResult(
            Status: "committed",
            Record: committedWb,
            ConflictDetected: false,
            RemoteVersionPreserved: true,
            LocalVersionPreserved: true,
            UpdatedCitation: updatedCitation,
            GrantId: grantId);
    }

    private async Task<ConnectorWritebackResult> HandleWritebackConflictAsync(
        WorkspaceProject project,
        CloudConnectorRecord connector,
        string accessToken,
        ConnectorWritebackRecord writeback,
        ReadOnlyMemory<byte> proposedBytes,
        string mediaType,
        ExternalCitationRecord? existingCitation,
        string? stepId,
        string? grantId,
        CancellationToken cancellationToken)
    {
        // 1. Fetch untouched remote latest file & save content-addressed snapshot in connector-blobs/
        var (remoteSummary, remoteLatestBytes) = await FetchRemoteFileWithContentAsync(
            connector,
            accessToken,
            writeback.RemoteItemId,
            cancellationToken).ConfigureAwait(false);

        var (remoteSha256, remoteBlobRelPath) = _store.SaveConnectorBlobAtomically(remoteLatestBytes);

        // Keep external citation synced to untouched remote truth
        ExternalCitationRecord updatedCitation = existingCitation is not null
            ? _store.UpdateExternalCitationSnapshot(
                citationId: existingCitation.Id,
                newContentBytes: remoteLatestBytes,
                newRemoteRevisionId: remoteSummary.RevisionId,
                newTitle: remoteSummary.Name,
                newMediaType: remoteSummary.MediaType)
            : _store.UpsertExternalCitation(
                projectId: project.Id,
                sourceKind: ExternalCitationSourceKind.CloudConnector,
                providerId: connector.Id,
                providerLabel: connector.DisplayName,
                resourceUri: writeback.ResourceUri,
                title: remoteSummary.Name,
                mediaType: remoteSummary.MediaType,
                contentBytes: remoteLatestBytes,
                remoteItemId: remoteSummary.FileId,
                remoteRevisionId: remoteSummary.RevisionId,
                taskId: writeback.TaskId);

        // 2. Create non-overwriting remote conflict copy via POST /v1/files (best-effort if supported)
        string stem = Path.GetFileNameWithoutExtension(remoteSummary.Name);
        string ext = Path.GetExtension(remoteSummary.Name);
        if (string.IsNullOrWhiteSpace(stem))
            stem = remoteSummary.Name;
        string conflictCopyName = $"{stem} (conflict copy){ext}";
        string? conflictCopyUri = await TryCreateRemoteConflictCopyAsync(
            connector,
            accessToken,
            conflictCopyName,
            mediaType,
            proposedBytes,
            cancellationToken).ConfigureAwait(false);

        // 3. Create 2-revision local ArtifactRecord so both remote latest (v1) and local proposed (v2)
        //    are preserved locally and immediately inspectable in Preview -> Compare!
        if (!ArtifactFormatters.TryDetectArtifactFormat(remoteSummary.Name, mediaType, remoteLatestBytes, out var artFormat))
        {
            artFormat = ArtifactFormat.PlainText;
        }

        var (baseArtifact, _) = _store.CreateArtifact(
            format: artFormat,
            title: $"{remoteSummary.Name} (Conflict Comparison)",
            fileName: remoteSummary.Name,
            bytes: remoteLatestBytes,
            authorKind: ArtifactAuthorKind.Import,
            authorLabel: connector.DisplayName,
            operationKind: "conflict_remote_latest",
            changeSummary: $"Remote latest ({remoteSummary.RevisionId})",
            projectId: project.Id,
            taskId: writeback.TaskId);

        var (conflictArtifact, _) = _store.AddArtifactRevision(
            artifactId: baseArtifact.Id,
            bytes: proposedBytes.Span,
            authorKind: ArtifactAuthorKind.User,
            authorLabel: "Local Proposed Revision",
            operationKind: "conflict_local_proposed",
            changeSummary: "Your conflict-preserved revision");

        // 4. Compute unified diff between remote latest and local proposed
        string conflictDiff = WorkDiffEngine.BuildUnifiedDiff(
            relativePath: remoteSummary.Name,
            sourceExists: true,
            sourceBytes: remoteLatestBytes,
            proposedBytes: proposedBytes.Span);

        string summary =
            $"Remote file '{remoteSummary.Name}' changed from '{writeback.BaseRevisionId}' to '{remoteSummary.RevisionId}'. " +
            $"Preserved untouched remote version and saved your revision without data loss.";

        var updatedWb = _store.UpdateConnectorWritebackRecord(
            writebackId: writeback.Id,
            status: ConnectorWritebackStatus.ConflictPreserved,
            grantId: grantId,
            conflictRemoteRevisionId: remoteSummary.RevisionId,
            conflictRemoteSha256: remoteSha256,
            conflictRemoteBlobRelPath: remoteBlobRelPath,
            conflictCopyUri: conflictCopyUri,
            conflictArtifactId: conflictArtifact.Id,
            diffText: conflictDiff,
            summary: summary);

        if (!string.IsNullOrWhiteSpace(stepId))
        {
            _store.TransitionConnectorWorkStep(
                stepId: stepId,
                status: WorkStepStatus.Completed,
                outcomeSummary: summary,
                resultSha256: updatedWb.ProposedSha256,
                incrementExecutionCount: true,
                historyEventKind: "connector_writeback_conflict_preserved",
                approvalOrGrantId: grantId);
        }

        return new ConnectorWritebackResult(
            Status: "conflict_preserved",
            Record: updatedWb,
            ConflictDetected: true,
            RemoteVersionPreserved: true,
            LocalVersionPreserved: true,
            UpdatedCitation: updatedCitation,
            ConflictArtifact: conflictArtifact,
            GrantId: grantId);
    }

    private async Task<string?> TryCreateRemoteConflictCopyAsync(
        CloudConnectorRecord connector,
        string accessToken,
        string conflictCopyName,
        string mediaType,
        ReadOnlyMemory<byte> proposedBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            Uri createUri = BuildApiUri(connector, "/v1/files");
            string bodyJson = JsonSerializer.Serialize(new
            {
                name = conflictCopyName,
                mediaType,
                contentBase64 = Convert.ToBase64String(proposedBytes.Span)
            }, JsonOptions);

            using var req = CreateAuthenticatedRequest(HttpMethod.Post, connector.EndpointOrigin, createUri, accessToken);
            req.Content = new StringContent(bodyJson, Utf8NoBom, "application/json");

            using var resp = await SendConnectorHttpAsync(connector, createUri, req, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            byte[] respBytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(respBytes);
            string? createdId = McpJsonHelpers.GetString(doc.RootElement, "fileId")
                                ?? McpJsonHelpers.GetString(doc.RootElement, "id");
            return string.IsNullOrWhiteSpace(createdId)
                ? null
                : $"cloud://{connector.Id}/files/{createdId.Trim()}";
        }
        catch
        {
            return null;
        }
    }

    private async Task<(CloudFileSummary Summary, byte[] ContentBytes)> FetchRemoteFileWithContentAsync(
        CloudConnectorRecord connector,
        string accessToken,
        string fileId,
        CancellationToken cancellationToken)
    {
        string escapedId = Uri.EscapeDataString(fileId);
        Uri metaUri = BuildApiUri(connector, $"/v1/files/{escapedId}");
        using var metaReq = CreateAuthenticatedRequest(HttpMethod.Get, connector.EndpointOrigin, metaUri, accessToken);
        using var metaResp = await SendConnectorHttpAsync(connector, metaUri, metaReq, cancellationToken).ConfigureAwait(false);
        await ThrowIfConnectorHttpErrorAsync(connector, metaResp, [PilotCloudScopes.FilesRead], cancellationToken).ConfigureAwait(false);

        byte[] metaBody = await metaResp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        CloudFileSummary summary;
        using (var doc = JsonDocument.Parse(metaBody))
        {
            summary = ParseFileSummary(doc.RootElement);
        }

        Uri contentUri = BuildApiUri(connector, $"/v1/files/{escapedId}/content");
        using var contentReq = CreateAuthenticatedRequest(HttpMethod.Get, connector.EndpointOrigin, contentUri, accessToken);
        using var contentResp = await SendConnectorHttpAsync(connector, contentUri, contentReq, cancellationToken).ConfigureAwait(false);
        await ThrowIfConnectorHttpErrorAsync(connector, contentResp, [PilotCloudScopes.FilesRead], cancellationToken).ConfigureAwait(false);

        byte[] contentBytes = await contentResp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        string? etag = ExtractETagHeader(contentResp);
        if (!string.IsNullOrWhiteSpace(etag))
        {
            summary = summary with { RevisionId = StripQuotes(etag), ByteLength = contentBytes.Length };
        }
        else
        {
            summary = summary with { ByteLength = contentBytes.Length };
        }

        return (summary, contentBytes);
    }

    private (WorkspaceProject Project, CloudConnectorRecord Connector, ConnectorOAuthSecretBundle SecretBundle) RequireProjectEnabledConnector(
        string projectId,
        string connectorId,
        IReadOnlyList<string> requiredScopes)
    {
        var project = _store.RequireProject(projectId);
        var connector = _store.RequireCloudConnector(connectorId);
        if (!_store.IsConnectorEnabledForProject(project.Id, connector.Id))
        {
            throw new WorkspaceValidationException(
                "connector_not_enabled_for_project",
                $"Cloud connector '{connector.DisplayName}' is not enabled for project '{project.Name}'.");
        }

        connector = RequireActiveConnectorWithSecret(connector.Id, out var bundle);
        var missing = ConnectorScopeConsentRequiredException.ComputeMissingScopes(connector.GrantedScopes, requiredScopes);
        if (missing.Count > 0)
        {
            var expandedTarget = ConnectorScopeConsentRequiredException.NormalizeScopeList(
                connector.GrantedScopes.Concat(requiredScopes));
            throw new ConnectorScopeConsentRequiredException(
                message: $"Connector '{connector.DisplayName}' requires additional OAuth permission scope(s): {string.Join(", ", missing)}.",
                currentScopes: connector.GrantedScopes,
                requiredScopes: expandedTarget,
                missingScopes: missing,
                connectorId: connector.Id);
        }

        return (project, connector, bundle);
    }

    private CloudConnectorRecord RequireActiveConnectorWithSecret(string connectorId, out ConnectorOAuthSecretBundle bundle)
    {
        var connector = _store.RequireCloudConnector(connectorId);
        if (connector.LifecycleState is CloudConnectorLifecycleState.Disconnected
            or CloudConnectorLifecycleState.Revoked
            or CloudConnectorLifecycleState.ConsentPending)
        {
            throw new WorkspaceValidationException(
                "connector_disconnected",
                $"Cloud connector '{connector.DisplayName}' is disconnected. Complete OAuth sign-in before accessing cloud files.");
        }

        if (connector.LifecycleState == CloudConnectorLifecycleState.Expired)
        {
            throw new WorkspaceValidationException(
                "connector_auth_failed",
                $"Cloud connector '{connector.DisplayName}' session has expired. Re-authenticate to continue.");
        }

        string keyId = ConnectorSecretCodec.GetConnectorOAuthKeyId(connector.Id);
        var decoded = ConnectorSecretCodec.DecodeOAuthBundle(_secretStore.ReadSecret(keyId));
        if (decoded is null || string.IsNullOrWhiteSpace(decoded.AccessToken))
        {
            throw new WorkspaceValidationException(
                "connector_disconnected",
                $"Cloud connector '{connector.DisplayName}' has no stored credentials in the local vault.");
        }

        bundle = decoded;
        return connector;
    }

    private ExternalCitationRecord? ResolveBaselineCitation(
        string projectId,
        string connectorId,
        string resourceUri,
        string? explicitCitationId)
    {
        if (!string.IsNullOrWhiteSpace(explicitCitationId))
        {
            var cite = _store.RequireExternalCitation(explicitCitationId);
            if (!string.Equals(cite.ProjectId, projectId, StringComparison.Ordinal))
                throw new WorkspaceNotFoundException("resource_not_found", $"Citation '{explicitCitationId}' was not found in project '{projectId}'.");
            return cite;
        }

        return _store.ListExternalCitations(projectId)
            .FirstOrDefault(c =>
                c.SourceKind == ExternalCitationSourceKind.CloudConnector &&
                string.Equals(c.ProviderId, connectorId, StringComparison.Ordinal) &&
                string.Equals(c.ResourceUri, resourceUri, StringComparison.Ordinal));
    }

    private byte[] TryReadBlobOrEmpty(string relPath)
    {
        try
        {
            return _store.ReadConnectorBlobBytes(relPath);
        }
        catch
        {
            return [];
        }
    }

    private bool HasApprovedPlanForTask(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
            return false;

        try
        {
            foreach (var app in _store.ListWorkApprovals(taskId))
            {
                if (app.Status == WorkApprovalStatus.Resolved &&
                    app.Decision is CodexApprovalDecision.Accept or CodexApprovalDecision.AcceptForSession &&
                    app.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private (string TaskId, WorkStep Step) EnsureWritebackWorkStep(
        string projectId,
        string? taskId,
        string? stepId,
        string connectorLabel,
        string title,
        string resourceUri)
    {
        if (!string.IsNullOrWhiteSpace(stepId))
        {
            var existingStep = _store.RequireWorkStep(stepId);
            var existingTask = _store.RequireWorkTask(existingStep.TaskId);
            if (!string.Equals(existingTask.ProjectId, projectId, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Step '{stepId}' does not belong to project '{projectId}'.");
            return (existingTask.Id, existingStep);
        }

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            var existingTask = _store.RequireWorkTask(taskId);
            if (!string.Equals(existingTask.ProjectId, projectId, StringComparison.Ordinal))
                throw new WorkspaceValidationException("invalid_argument", $"Task '{taskId}' does not belong to project '{projectId}'.");

            var (addedStep, _) = _store.AddWorkStep(existingTask.Id, new WorkStepDraft(
                Title: $"Write back '{title}' to {connectorLabel}",
                Kind: WorkStepKind.Write,
                TargetPath: resourceUri,
                Description: $"Optimistic-concurrency cloud write-back to {resourceUri}"));
            return (existingTask.Id, addedStep);
        }

        var createdTask = _store.CreateWorkTask(
            projectId: projectId,
            threadId: null,
            title: $"Cloud write-back: {title}",
            initialSteps:
            [
                new WorkStepDraft(
                    Title: $"Write back '{title}' to {connectorLabel}",
                    Kind: WorkStepKind.Write,
                    TargetPath: resourceUri,
                    Description: $"Optimistic-concurrency cloud write-back to {resourceUri}")
            ]);

        return (createdTask.Id, createdTask.Steps[0]);
    }

    private async Task<HttpResponseMessage> SendConnectorHttpAsync(
        CloudConnectorRecord connector,
        Uri requestUri,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _store.UpdateCloudConnectorState(
                connectorId: connector.Id,
                lifecycleState: CloudConnectorLifecycleState.Faulted,
                lastErrorCode: "connector_transport_error",
                lastErrorMessage: ex.Message);
            throw new WorkspaceValidationException(
                "connector_transport_error",
                $"Cloud connector '{connector.DisplayName}' transport failed: {ex.Message}",
                ex);
        }

        try
        {
            InspectRedirectOrThrow(connector.EndpointOrigin, requestUri, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }

        return response;
    }

    private async Task ThrowIfConnectorHttpErrorAsync(
        CloudConnectorRecord connector,
        HttpResponseMessage response,
        IReadOnlyList<string> expectedScopes,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        byte[] body = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        string? errorCode = TryExtractOAuthError(body);

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            _store.UpdateCloudConnectorState(
                connectorId: connector.Id,
                lifecycleState: CloudConnectorLifecycleState.Expired,
                lastErrorCode: "connector_auth_failed",
                lastErrorMessage: "Cloud connector token was rejected or expired.");
            throw new WorkspaceValidationException(
                "connector_auth_failed",
                $"Cloud connector '{connector.DisplayName}' rejected the access token (HTTP 401).");
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            if (string.Equals(errorCode, "insufficient_scope", StringComparison.OrdinalIgnoreCase))
            {
                var missing = ConnectorScopeConsentRequiredException.ComputeMissingScopes(connector.GrantedScopes, expectedScopes);
                if (missing.Count == 0)
                    missing = [PilotCloudScopes.FilesWrite];
                var expanded = ConnectorScopeConsentRequiredException.NormalizeScopeList(connector.GrantedScopes.Concat(missing));
                throw new ConnectorScopeConsentRequiredException(
                    message: $"Cloud provider rejected request due to insufficient OAuth scope ({string.Join(", ", missing)}).",
                    currentScopes: connector.GrantedScopes,
                    requiredScopes: expanded,
                    missingScopes: missing,
                    connectorId: connector.Id);
            }

            throw new WorkspaceValidationException(
                "connector_auth_failed",
                $"Cloud connector '{connector.DisplayName}' denied access (HTTP 403).");
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new WorkspaceNotFoundException("resource_not_found", "Requested cloud file was not found (HTTP 404).");
        }

        if ((int)response.StatusCode >= 500)
        {
            _store.UpdateCloudConnectorState(
                connectorId: connector.Id,
                lifecycleState: CloudConnectorLifecycleState.Faulted,
                lastErrorCode: "connector_transport_error",
                lastErrorMessage: $"Cloud provider returned HTTP {(int)response.StatusCode}.");
        }

        throw new WorkspaceValidationException(
            "connector_transport_error",
            $"Cloud connector '{connector.DisplayName}' returned HTTP {(int)response.StatusCode}.");
    }

    private static Uri BuildApiUri(CloudConnectorRecord connector, string relativePath)
    {
        string baseTrimmed = connector.EndpointBaseUrl.TrimEnd('/');
        string rel = relativePath.StartsWith('/') ? relativePath : "/" + relativePath;
        if (!Uri.TryCreate(baseTrimmed + rel, UriKind.Absolute, out var uri))
            throw new WorkspaceValidationException("invalid_endpoint_url", $"Invalid cloud API URI '{baseTrimmed}{rel}'.");
        EnsureSameOriginOrThrow(connector.EndpointOrigin, uri);
        return uri;
    }

    private static HttpRequestMessage CreateAuthenticatedRequest(
        HttpMethod method,
        string configuredOrigin,
        Uri requestUri,
        string accessToken)
    {
        EnsureSameOriginOrThrow(configuredOrigin, requestUri);
        var req = new HttpRequestMessage(method, requestUri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Trim());
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private static void EnsureSameOriginOrThrow(string configuredOrigin, Uri requestUri)
    {
        try
        {
            OriginCredentialGuard.EnsureSameOrigin(configuredOrigin, requestUri);
        }
        catch (ProviderException ex)
        {
            throw new WorkspaceValidationException("origin_mismatch", ex.Message, ex);
        }
    }

    private static void InspectRedirectOrThrow(string configuredOrigin, Uri requestUri, HttpResponseMessage response)
    {
        try
        {
            OriginCredentialGuard.InspectResponseRedirect(configuredOrigin, requestUri, response);
        }
        catch (ProviderException ex) when (ex.Kind == ProviderErrorKind.OriginMismatch)
        {
            throw new WorkspaceValidationException("origin_mismatch", ex.Message, ex);
        }
        catch (ProviderException ex)
        {
            throw new WorkspaceValidationException("connector_transport_error", ex.Message, ex);
        }
    }

    private static CloudFileSummary ParseFileSummary(JsonElement el)
    {
        string fileId = McpJsonHelpers.GetString(el, "fileId")
                        ?? McpJsonHelpers.GetString(el, "id")
                        ?? throw new WorkspaceValidationException("connector_transport_error", "Cloud file metadata missing 'fileId'.");
        string name = McpJsonHelpers.GetString(el, "name") ?? fileId;
        string mediaType = McpJsonHelpers.GetString(el, "mediaType") ?? WorkspaceFormatters.GuessMediaType(name);
        long byteLen = el.TryGetProperty("byteLength", out var bEl) && bEl.ValueKind == JsonValueKind.Number && bEl.TryGetInt64(out long l)
            ? l
            : 0L;
        string revId = StripQuotes(McpJsonHelpers.GetString(el, "revisionId") ?? "rev-1");
        long updatedUtc = el.TryGetProperty("updatedUtcMs", out var uEl) && uEl.ValueKind == JsonValueKind.Number && uEl.TryGetInt64(out long u)
            ? u
            : 0L;
        string? path = McpJsonHelpers.GetString(el, "path");
        return new CloudFileSummary(fileId, name, mediaType, byteLen, revId, updatedUtc, path);
    }

    private static string? ExtractETagHeader(HttpResponseMessage response)
    {
        if (response.Headers.ETag is { Tag.Length: > 0 } tag)
            return StripQuotes(tag.Tag);
        if (response.Headers.TryGetValues("ETag", out var vals))
            return vals.FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v)) is { } first ? StripQuotes(first) : null;
        return null;
    }

    private static string StripQuotes(string value)
    {
        string trimmed = value.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..].Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            return trimmed[1..^1];
        return trimmed;
    }

    private static string? TryExtractOAuthError(byte[] body)
    {
        if (body.Length == 0)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return McpJsonHelpers.GetString(doc.RootElement, "error")
                   ?? McpJsonHelpers.GetString(doc.RootElement, "message");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool FixedTimeEqualsAscii(string expected, string? actual)
    {
        if (string.IsNullOrEmpty(actual))
            return false;

        byte[] a = Encoding.UTF8.GetBytes(expected);
        byte[] b = Encoding.UTF8.GetBytes(actual);
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _pendingSessions.Clear();
        if (_ownsHttpClient)
            _httpClient.Dispose();
    }
}

// ==================== Built-In Loopback Pilot Cloud-File Provider Server ====================

public sealed class PilotCloudLoopbackServer : IAsyncDisposable, IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private sealed record IssuedAuthCode(
        string Code,
        string ClientId,
        string RedirectUri,
        string CodeChallenge,
        IReadOnlyList<string> Scopes,
        string State,
        string AccountLabel,
        long IssuedUtcMs);

    private sealed record IssuedAccessToken(
        string AccessToken,
        string RefreshToken,
        string ClientId,
        IReadOnlyList<string> Scopes,
        string AccountLabel,
        long IssuedUtcMs);

    private sealed class StoredCloudFile
    {
        public required string FileId { get; init; }
        public required string Name { get; set; }
        public required string MediaType { get; set; }
        public required byte[] ContentBytes { get; set; }
        public required int VersionCounter { get; set; }
        public required string RevisionId { get; set; }
        public required long UpdatedUtcMs { get; set; }
        public required string Path { get; set; }
    }

    private readonly object _fileGate = new();
    private readonly Dictionary<string, StoredCloudFile> _files = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IssuedAuthCode> _authCodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, IssuedAccessToken> _tokens = new(StringComparer.Ordinal);
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    private int _crashNextStatusCode;
    private int _dropNextConnection;
    private string? _redirectNextLocation;
    private int _totalRequests;
    private int _revocationCount;
    private int _disposed;

    public PilotCloudLoopbackServer(bool seedDefaultFiles = true)
    {
        if (seedDefaultFiles)
        {
            SeedOrUpdateFile(
                fileId: "file_product_roadmap",
                name: "Product Roadmap Q4.md",
                content: "# Product Roadmap Q4\n\n- Ship Milestone 7 connectors, isolated plugin host, and MCP.\n- Preserve clean desktop UX.",
                mediaType: "text/markdown");
            SeedOrUpdateFile(
                fileId: "file_budget_notes",
                name: "Engineering Budget Notes.txt",
                content: "Engineering Budget Notes (v1): Cloud connector pilot allocation approved for Q4.",
                mediaType: "text/plain");
        }

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Origin = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{Port}");
        BaseUrl = Origin;
        AuthorizationEndpoint = $"{Origin}/oauth/authorize";
        TokenEndpoint = $"{Origin}/oauth/token";
        RevocationEndpoint = $"{Origin}/oauth/revoke";
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public string Origin { get; }

    public string BaseUrl { get; }

    public string AuthorizationEndpoint { get; }

    public string TokenEndpoint { get; }

    public string RevocationEndpoint { get; }

    public int TotalRequests => Volatile.Read(ref _totalRequests);

    public int RevocationCount => Volatile.Read(ref _revocationCount);

    public void InjectCrashNextRequest(int statusCode = 503, bool dropConnection = false)
    {
        if (dropConnection)
            Interlocked.Exchange(ref _dropNextConnection, 1);
        else
            Interlocked.Exchange(ref _crashNextStatusCode, statusCode);
    }

    public void InjectRedirectNextRequest(string locationUrl) =>
        Volatile.Write(ref _redirectNextLocation, locationUrl);

    public CloudFileSummary SeedOrUpdateFile(
        string fileId,
        string name,
        string content,
        string? mediaType = null) =>
        SeedOrUpdateFileBytes(fileId, name, Utf8NoBom.GetBytes(content), mediaType);

    public CloudFileSummary SeedOrUpdateFileBytes(
        string fileId,
        string name,
        byte[] bytes,
        string? mediaType = null)
    {
        lock (_fileGate)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string effMedia = mediaType ?? WorkspaceFormatters.GuessMediaType(name, bytes);
            if (_files.TryGetValue(fileId, out var existing))
            {
                existing.Name = name;
                existing.MediaType = effMedia;
                existing.ContentBytes = bytes.ToArray();
                existing.VersionCounter++;
                existing.RevisionId = $"etag-v{existing.VersionCounter}";
                existing.UpdatedUtcMs = now;
                return ToSummary(existing);
            }

            var created = new StoredCloudFile
            {
                FileId = fileId,
                Name = name,
                MediaType = effMedia,
                ContentBytes = bytes.ToArray(),
                VersionCounter = 1,
                RevisionId = "etag-v1",
                UpdatedUtcMs = now,
                Path = $"/CloudDrive/{name}"
            };
            _files[fileId] = created;
            return ToSummary(created);
        }
    }

    public CloudFileSummary SimulateExternalRemoteEdit(string fileId, string newRemoteText)
    {
        lock (_fileGate)
        {
            if (!_files.TryGetValue(fileId, out var existing))
                throw new KeyNotFoundException($"Cloud file '{fileId}' does not exist in loopback server.");

            existing.ContentBytes = Utf8NoBom.GetBytes(newRemoteText);
            existing.VersionCounter++;
            existing.RevisionId = $"etag-v{existing.VersionCounter}";
            existing.UpdatedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return ToSummary(existing);
        }
    }

    public (CloudFileSummary Summary, string ContentText) InspectServerFile(string fileId)
    {
        lock (_fileGate)
        {
            if (!_files.TryGetValue(fileId, out var existing))
                throw new KeyNotFoundException($"Cloud file '{fileId}' does not exist in loopback server.");

            return (ToSummary(existing), Utf8NoBom.GetString(existing.ContentBytes));
        }
    }

    public IReadOnlyList<CloudFileSummary> InspectAllServerFiles()
    {
        lock (_fileGate)
        {
            return _files.Values
                .OrderBy(static f => f.FileId, StringComparer.Ordinal)
                .Select(ToSummary)
                .ToArray();
        }
    }

    /// <summary>
    /// Simulates user approval on the provider-hosted OAuth consent screen over real loopback HTTP.
    /// </summary>
    public async Task<(string Code, string State)> ApproveConsentOverHttpAsync(
        string authorizationUrl,
        string accountLabel = "pilot-user@example.com",
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        bool owns = httpClient is null;
        HttpClient client = httpClient ?? OriginCredentialGuard.CreateOriginBoundHttpClient();
        try
        {
            string sep = authorizationUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            string approveUrl = $"{authorizationUrl}{sep}approve=1&account={Uri.EscapeDataString(accountLabel)}";
            using var resp = await client.GetAsync(approveUrl, cancellationToken).ConfigureAwait(false);
            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new WorkspaceValidationException(
                    "oauth_consent_failed",
                    $"Provider consent endpoint returned HTTP {(int)resp.StatusCode}.");
            }

            using var doc = JsonDocument.Parse(bytes);
            string code = McpJsonHelpers.GetString(doc.RootElement, "code") ?? "";
            string state = McpJsonHelpers.GetString(doc.RootElement, "state") ?? "";
            return (code, state);
        }
        finally
        {
            if (owns)
                client.Dispose();
        }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }
        try { await _acceptLoop.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
        _cts.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    public void Dispose() => StopAsync().GetAwaiter().GetResult();

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested)
                    break;
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            client.NoDelay = true;
            await using var stream = client.GetStream();

            var req = await SimpleLoopbackHttpParser.ReadRequestAsync(stream, _cts.Token).ConfigureAwait(false);
            if (req is null)
                return;

            Interlocked.Increment(ref _totalRequests);

            if (Interlocked.Exchange(ref _dropNextConnection, 0) != 0)
            {
                try { client.Client.LingerState = new LingerOption(enable: true, seconds: 0); } catch { }
                return;
            }

            string? redirectLoc = Interlocked.Exchange(ref _redirectNextLocation, null);
            if (!string.IsNullOrEmpty(redirectLoc))
            {
                await SimpleLoopbackHttpParser.WriteResponseAsync(
                    stream,
                    302,
                    "Found",
                    "text/plain",
                    ReadOnlyMemory<byte>.Empty,
                    [("Location", redirectLoc)]).ConfigureAwait(false);
                return;
            }

            int injectedStatus = Interlocked.Exchange(ref _crashNextStatusCode, 0);
            if (injectedStatus > 0)
            {
                byte[] err = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new { error = "server_error", status = injectedStatus }));
                await SimpleLoopbackHttpParser.WriteResponseAsync(stream, injectedStatus, "Server Error", "application/json", err).ConfigureAwait(false);
                return;
            }

            if (string.Equals(req.Path, "/oauth/authorize", StringComparison.OrdinalIgnoreCase))
            {
                await HandleAuthorizeAsync(stream, req).ConfigureAwait(false);
                return;
            }

            if (string.Equals(req.Path, "/oauth/token", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await HandleTokenExchangeAsync(stream, req).ConfigureAwait(false);
                return;
            }

            if (string.Equals(req.Path, "/oauth/revoke", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await HandleRevokeAsync(stream, req).ConfigureAwait(false);
                return;
            }

            // Authenticated Cloud Files API (/v1/files...)
            if (!TryAuthenticateBearer(req, out var tokenRecord))
            {
                byte[] unauth = Utf8NoBom.GetBytes("""{"error":"invalid_token","message":"Access token is missing, invalid, or revoked."}""");
                await SimpleLoopbackHttpParser.WriteResponseAsync(
                    stream,
                    401,
                    "Unauthorized",
                    "application/json",
                    unauth,
                    [("WWW-Authenticate", "Bearer")]).ConfigureAwait(false);
                return;
            }

            if (string.Equals(req.Path, "/v1/files", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    if (!HasScope(tokenRecord, PilotCloudScopes.FilesRead))
                    {
                        await WriteInsufficientScopeAsync(stream, PilotCloudScopes.FilesRead).ConfigureAwait(false);
                        return;
                    }

                    CloudFileSummary[] files;
                    lock (_fileGate)
                    {
                        files = _files.Values
                            .OrderBy(static f => f.FileId, StringComparer.Ordinal)
                            .Select(ToSummary)
                            .ToArray();
                    }

                    byte[] payload = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new { files }, JsonOptions));
                    await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 200, "OK", "application/json", payload).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
                {
                    if (!HasScope(tokenRecord, PilotCloudScopes.FilesWrite))
                    {
                        await WriteInsufficientScopeAsync(stream, PilotCloudScopes.FilesWrite).ConfigureAwait(false);
                        return;
                    }

                    await HandleCreateFileAsync(stream, req).ConfigureAwait(false);
                    return;
                }
            }

            const string filesPrefix = "/v1/files/";
            if (req.Path.StartsWith(filesPrefix, StringComparison.OrdinalIgnoreCase))
            {
                string remainder = req.Path[filesPrefix.Length..];
                bool isContent = remainder.EndsWith("/content", StringComparison.OrdinalIgnoreCase);
                string rawFileId = isContent
                    ? remainder[..^"/content".Length]
                    : remainder;
                string fileId = Uri.UnescapeDataString(rawFileId.Trim('/'));

                if (!isContent && string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    if (!HasScope(tokenRecord, PilotCloudScopes.FilesRead))
                    {
                        await WriteInsufficientScopeAsync(stream, PilotCloudScopes.FilesRead).ConfigureAwait(false);
                        return;
                    }

                    CloudFileSummary? summary;
                    lock (_fileGate)
                    {
                        summary = _files.TryGetValue(fileId, out var f) ? ToSummary(f) : null;
                    }

                    if (summary is null)
                    {
                        await WriteNotFoundAsync(stream, fileId).ConfigureAwait(false);
                        return;
                    }

                    byte[] json = Utf8NoBom.GetBytes(JsonSerializer.Serialize(summary, JsonOptions));
                    await SimpleLoopbackHttpParser.WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        "application/json",
                        json,
                        [("ETag", $"\"{summary.RevisionId}\"")]).ConfigureAwait(false);
                    return;
                }

                if (isContent && string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
                {
                    if (!HasScope(tokenRecord, PilotCloudScopes.FilesRead))
                    {
                        await WriteInsufficientScopeAsync(stream, PilotCloudScopes.FilesRead).ConfigureAwait(false);
                        return;
                    }

                    byte[]? contentBytes = null;
                    string mediaType = "application/octet-stream";
                    string revId = "";
                    lock (_fileGate)
                    {
                        if (_files.TryGetValue(fileId, out var f))
                        {
                            contentBytes = f.ContentBytes.ToArray();
                            mediaType = f.MediaType;
                            revId = f.RevisionId;
                        }
                    }

                    if (contentBytes is null)
                    {
                        await WriteNotFoundAsync(stream, fileId).ConfigureAwait(false);
                        return;
                    }

                    await SimpleLoopbackHttpParser.WriteResponseAsync(
                        stream,
                        200,
                        "OK",
                        mediaType,
                        contentBytes,
                        [("ETag", $"\"{revId}\"")]).ConfigureAwait(false);
                    return;
                }

                if (isContent && string.Equals(req.Method, "PUT", StringComparison.OrdinalIgnoreCase))
                {
                    if (!HasScope(tokenRecord, PilotCloudScopes.FilesWrite))
                    {
                        await WriteInsufficientScopeAsync(stream, PilotCloudScopes.FilesWrite).ConfigureAwait(false);
                        return;
                    }

                    await HandlePutFileContentAsync(stream, req, fileId).ConfigureAwait(false);
                    return;
                }
            }

            byte[] unknown = Utf8NoBom.GetBytes("""{"error":"not_found"}""");
            await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 404, "Not Found", "application/json", unknown).ConfigureAwait(false);
        }
    }

    private async Task HandleAuthorizeAsync(Stream stream, ParsedLoopbackHttpRequest req)
    {
        var query = SimpleLoopbackHttpParser.ParseQueryOrForm(req.QueryString);
        query.TryGetValue("response_type", out string? responseType);
        query.TryGetValue("client_id", out string? clientId);
        query.TryGetValue("redirect_uri", out string? redirectUri);
        query.TryGetValue("scope", out string? scopeRaw);
        query.TryGetValue("state", out string? state);
        query.TryGetValue("code_challenge", out string? codeChallenge);
        query.TryGetValue("code_challenge_method", out string? challengeMethod);

        if (!string.Equals(responseType, "code", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(clientId) ||
            string.IsNullOrWhiteSpace(state) ||
            string.IsNullOrWhiteSpace(codeChallenge) ||
            !string.Equals(challengeMethod, "S256", StringComparison.OrdinalIgnoreCase))
        {
            byte[] bad = Utf8NoBom.GetBytes("""{"error":"invalid_request","message":"OAuth PKCE S256 parameters are required."}""");
            await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 400, "Bad Request", "application/json", bad).ConfigureAwait(false);
            return;
        }

        var scopes = ConnectorScopeConsentRequiredException.NormalizeScopeList([scopeRaw ?? PilotCloudScopes.FilesRead]);
        string account = query.TryGetValue("account", out string? acc) && !string.IsNullOrWhiteSpace(acc)
            ? acc.Trim()
            : "pilot-user@example.com";

        string code = $"code_{ConnectorSecretCodec.ToBase64Url(RandomNumberGenerator.GetBytes(24))}";
        var issued = new IssuedAuthCode(
            Code: code,
            ClientId: clientId.Trim(),
            RedirectUri: redirectUri ?? "",
            CodeChallenge: codeChallenge.Trim(),
            Scopes: scopes,
            State: state,
            AccountLabel: account,
            IssuedUtcMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _authCodes[code] = issued;

        byte[] body = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new
        {
            provider = "Pilot Cloud Files",
            clientId = issued.ClientId,
            requestedScopes = scopes,
            accountLabel = account,
            code,
            state
        }, JsonOptions));

        await SimpleLoopbackHttpParser.WriteResponseAsync(
            stream,
            200,
            "OK",
            "application/json",
            body,
            [("X-Pilot-Auth-Code", code)]).ConfigureAwait(false);
    }

    private async Task HandleTokenExchangeAsync(Stream stream, ParsedLoopbackHttpRequest req)
    {
        string formText = Utf8NoBom.GetString(req.Body);
        var form = SimpleLoopbackHttpParser.ParseQueryOrForm(formText);

        form.TryGetValue("grant_type", out string? grantType);
        form.TryGetValue("code", out string? code);
        form.TryGetValue("client_id", out string? clientId);
        form.TryGetValue("redirect_uri", out string? redirectUri);
        form.TryGetValue("code_verifier", out string? codeVerifier);

        if (!string.Equals(grantType, "authorization_code", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(code) ||
            string.IsNullOrWhiteSpace(codeVerifier) ||
            !_authCodes.TryRemove(code.Trim(), out var authRecord))
        {
            byte[] bad = Utf8NoBom.GetBytes("""{"error":"invalid_grant","message":"Authorization code or code_verifier is invalid."}""");
            await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 400, "Bad Request", "application/json", bad).ConfigureAwait(false);
            return;
        }

        if (!string.Equals(authRecord.ClientId, clientId?.Trim(), StringComparison.Ordinal) ||
            (!string.IsNullOrEmpty(authRecord.RedirectUri) &&
             !string.Equals(authRecord.RedirectUri, redirectUri?.Trim(), StringComparison.Ordinal)))
        {
            byte[] bad = Utf8NoBom.GetBytes("""{"error":"invalid_grant","message":"Client ID or redirect_uri mismatch."}""");
            await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 400, "Bad Request", "application/json", bad).ConfigureAwait(false);
            return;
        }

        // Verify PKCE S256: BASE64URL(SHA256(ASCII(code_verifier))) == code_challenge
        string computedChallenge = ConnectorSecretCodec.ToBase64Url(
            SHA256.HashData(Encoding.ASCII.GetBytes(codeVerifier.Trim())));
        if (!string.Equals(computedChallenge, authRecord.CodeChallenge, StringComparison.Ordinal))
        {
            byte[] bad = Utf8NoBom.GetBytes("""{"error":"invalid_grant","message":"PKCE S256 code_verifier check failed."}""");
            await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 400, "Bad Request", "application/json", bad).ConfigureAwait(false);
            return;
        }

        string accessToken = $"atk_{ConnectorSecretCodec.ToBase64Url(RandomNumberGenerator.GetBytes(24))}";
        string refreshToken = $"rtk_{ConnectorSecretCodec.ToBase64Url(RandomNumberGenerator.GetBytes(24))}";
        var tokenObj = new IssuedAccessToken(
            AccessToken: accessToken,
            RefreshToken: refreshToken,
            ClientId: authRecord.ClientId,
            Scopes: authRecord.Scopes,
            AccountLabel: authRecord.AccountLabel,
            IssuedUtcMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _tokens[accessToken] = tokenObj;

        byte[] respBytes = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new
        {
            access_token = accessToken,
            refresh_token = refreshToken,
            token_type = "Bearer",
            expires_in = 3600,
            scope = string.Join(' ', authRecord.Scopes),
            account_label = authRecord.AccountLabel
        }, JsonOptions));

        await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 200, "OK", "application/json", respBytes).ConfigureAwait(false);
    }

    private async Task HandleRevokeAsync(Stream stream, ParsedLoopbackHttpRequest req)
    {
        string formText = Utf8NoBom.GetString(req.Body);
        var form = SimpleLoopbackHttpParser.ParseQueryOrForm(formText);
        if (form.TryGetValue("token", out string? token) && !string.IsNullOrWhiteSpace(token))
        {
            _tokens.TryRemove(token.Trim(), out _);
            foreach (var kv in _tokens)
            {
                if (string.Equals(kv.Value.RefreshToken, token.Trim(), StringComparison.Ordinal))
                    _tokens.TryRemove(kv.Key, out _);
            }
        }

        Interlocked.Increment(ref _revocationCount);
        await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 200, "OK", "application/json", Utf8NoBom.GetBytes("""{"revoked":true}""")).ConfigureAwait(false);
    }

    private async Task HandlePutFileContentAsync(Stream stream, ParsedLoopbackHttpRequest req, string fileId)
    {
        req.Headers.TryGetValue("If-Match", out string? rawIfMatch);
        string ifMatch = StripHeaderQuotes(rawIfMatch ?? "");
        if (string.IsNullOrWhiteSpace(ifMatch))
        {
            byte[] precondErr = Utf8NoBom.GetBytes("""{"error":"missing_if_match","message":"If-Match header is required for cloud write-back."}""");
            await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 412, "Precondition Failed", "application/json", precondErr).ConfigureAwait(false);
            return;
        }

        CloudFileSummary? updatedSummary = null;
        string? conflictCurrentRev = null;
        bool found = false;

        lock (_fileGate)
        {
            if (_files.TryGetValue(fileId, out var existing))
            {
                found = true;
                if (!string.Equals(existing.RevisionId, ifMatch, StringComparison.Ordinal))
                {
                    conflictCurrentRev = existing.RevisionId;
                }
                else
                {
                    existing.ContentBytes = req.Body.ToArray();
                    if (req.Headers.TryGetValue("Content-Type", out string? ct) && !string.IsNullOrWhiteSpace(ct))
                    {
                        int semi = ct.IndexOf(';');
                        existing.MediaType = (semi >= 0 ? ct[..semi] : ct).Trim();
                    }

                    existing.VersionCounter++;
                    existing.RevisionId = $"etag-v{existing.VersionCounter}";
                    existing.UpdatedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    updatedSummary = ToSummary(existing);
                }
            }
        }

        if (!found)
        {
            await WriteNotFoundAsync(stream, fileId).ConfigureAwait(false);
            return;
        }

        if (conflictCurrentRev is not null)
        {
            byte[] conflictJson = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new
            {
                error = "revision_conflict",
                fileId,
                expectedRevisionId = ifMatch,
                currentRevisionId = conflictCurrentRev
            }, JsonOptions));
            await SimpleLoopbackHttpParser.WriteResponseAsync(
                stream,
                409,
                "Conflict",
                "application/json",
                conflictJson,
                [("ETag", $"\"{conflictCurrentRev}\"")]).ConfigureAwait(false);
            return;
        }

        byte[] okJson = Utf8NoBom.GetBytes(JsonSerializer.Serialize(updatedSummary!, JsonOptions));
        await SimpleLoopbackHttpParser.WriteResponseAsync(
            stream,
            200,
            "OK",
            "application/json",
            okJson,
            [("ETag", $"\"{updatedSummary!.RevisionId}\"")]).ConfigureAwait(false);
    }

    private async Task HandleCreateFileAsync(Stream stream, ParsedLoopbackHttpRequest req)
    {
        string name = "Conflict Copy.txt";
        string mediaType = "text/plain";
        byte[] contentBytes = [];

        try
        {
            using var doc = JsonDocument.Parse(req.Body);
            var root = doc.RootElement;
            name = McpJsonHelpers.GetString(root, "name") ?? name;
            mediaType = McpJsonHelpers.GetString(root, "mediaType") ?? WorkspaceFormatters.GuessMediaType(name);
            string? b64 = McpJsonHelpers.GetString(root, "contentBase64");
            if (!string.IsNullOrEmpty(b64))
                contentBytes = Convert.FromBase64String(b64);
            else if (McpJsonHelpers.GetString(root, "content") is { } txt)
                contentBytes = Utf8NoBom.GetBytes(txt);
        }
        catch
        {
            byte[] bad = Utf8NoBom.GetBytes("""{"error":"invalid_json"}""");
            await SimpleLoopbackHttpParser.WriteResponseAsync(stream, 400, "Bad Request", "application/json", bad).ConfigureAwait(false);
            return;
        }

        CloudFileSummary createdSummary;
        lock (_fileGate)
        {
            string uniqueName = name;
            int suffix = 2;
            while (_files.Values.Any(f => string.Equals(f.Name, uniqueName, StringComparison.OrdinalIgnoreCase)))
            {
                string stem = Path.GetFileNameWithoutExtension(name);
                string ext = Path.GetExtension(name);
                uniqueName = $"{stem} ({suffix++}){ext}";
            }

            string newId = $"file_copy_{Guid.NewGuid():N}"[..22];
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var stored = new StoredCloudFile
            {
                FileId = newId,
                Name = uniqueName,
                MediaType = mediaType,
                ContentBytes = contentBytes,
                VersionCounter = 1,
                RevisionId = "etag-v1",
                UpdatedUtcMs = now,
                Path = $"/CloudDrive/{uniqueName}"
            };
            _files[newId] = stored;
            createdSummary = ToSummary(stored);
        }

        byte[] resp = Utf8NoBom.GetBytes(JsonSerializer.Serialize(createdSummary, JsonOptions));
        await SimpleLoopbackHttpParser.WriteResponseAsync(
            stream,
            201,
            "Created",
            "application/json",
            resp,
            [("ETag", $"\"{createdSummary.RevisionId}\"")]).ConfigureAwait(false);
    }

    private bool TryAuthenticateBearer(ParsedLoopbackHttpRequest req, out IssuedAccessToken tokenRecord)
    {
        tokenRecord = null!;
        if (!req.Headers.TryGetValue("Authorization", out string? auth) ||
            !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string token = auth["Bearer ".Length..].Trim();
        return _tokens.TryGetValue(token, out tokenRecord!);
    }

    private static bool HasScope(IssuedAccessToken token, string scope) =>
        token.Scopes.Contains(scope, StringComparer.OrdinalIgnoreCase);

    private static Task WriteInsufficientScopeAsync(Stream stream, string requiredScope)
    {
        byte[] body = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new
        {
            error = "insufficient_scope",
            required_scope = requiredScope
        }));
        return SimpleLoopbackHttpParser.WriteResponseAsync(stream, 403, "Forbidden", "application/json", body);
    }

    private static Task WriteNotFoundAsync(Stream stream, string fileId)
    {
        byte[] body = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new
        {
            error = "file_not_found",
            fileId
        }));
        return SimpleLoopbackHttpParser.WriteResponseAsync(stream, 404, "Not Found", "application/json", body);
    }

    private static CloudFileSummary ToSummary(StoredCloudFile f) =>
        new(f.FileId, f.Name, f.MediaType, f.ContentBytes.Length, f.RevisionId, f.UpdatedUtcMs, f.Path);

    private static string StripHeaderQuotes(string raw)
    {
        string trimmed = raw.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..].Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            return trimmed[1..^1];
        return trimmed;
    }
}
