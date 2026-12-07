using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class M7ConnectorChecks
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task RunAsync()
    {
        string scratchParent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kittex-M7CoreChecks-Tmp");
        string suiteRoot = Path.Combine(scratchParent, "run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(suiteRoot);

        try
        {
            await CheckSqliteSchemaSecretVaultAndRootlessGrantsAsync(Path.Combine(suiteRoot, "01-schema-vault-grants"));
            await CheckMcpStdioAndStreamableHttpTransportsAsync(Path.Combine(suiteRoot, "02-mcp-transports"));
            await CheckPluginManifestsAndIsolatedHostAsync(Path.Combine(suiteRoot, "03-plugin-host"));
            await CheckPilotCloudFileConnectorAsync(Path.Combine(suiteRoot, "04-pilot-cloud"));
            await CheckRuntimeManagerOutboundContextAndWorkAgentsAsync(Path.Combine(suiteRoot, "05-runtime-outbound-work"));
            await CheckGate2RegressionHardeningAsync(Path.Combine(suiteRoot, "06-gate2-regressions"));
        }
        finally
        {
            SafeDeleteDirectory(suiteRoot);
        }
    }

    // ==================== 1. SQLite Schema, Secret Vault & Rootless Virtual Connector Grants ====================

    private static async Task CheckSqliteSchemaSecretVaultAndRootlessGrantsAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        Directory.CreateDirectory(profileDir);

        // 1A. ConnectorSecretCodec Base64Url & ASCII Vault Invariants
        Require(WorkspaceStore.CurrentSchemaVersion == 3,
            $"WorkspaceStore.CurrentSchemaVersion must remain 3, got {WorkspaceStore.CurrentSchemaVersion}.");

        Require(ConnectorSecretCodec.GetMcpAuthKeyId("  srv-alpha ") == "mcp-auth:srv-alpha",
            "GetMcpAuthKeyId did not normalize server key ID.");
        Require(ConnectorSecretCodec.GetConnectorOAuthKeyId("  pilot-drive ") == "connector-oauth:pilot-drive",
            "GetConnectorOAuthKeyId did not normalize connector key ID.");

        const string rawBearerWithSpecialChars = "SecretBearerToken_M7_Canary_Alpha_998877 / with spaces & symbols! café";
        string encodedBearer = ConnectorSecretCodec.EncodeBearerToken(rawBearerWithSpecialChars);
        Require(ConnectorSecretCodec.IsCredentialStoreSafeAscii(encodedBearer),
            "Encoded bearer token must be printable ASCII ('!'..'~') without spaces or newlines.");
        Require(ConnectorSecretCodec.IsStrictBase64Url(encodedBearer),
            "Encoded bearer token must be strict Base64Url without '=' padding.");
        Require(encodedBearer.Length <= ConnectorSecretCodec.MaxCredentialChars &&
                !encodedBearer.Contains(' ', StringComparison.Ordinal) &&
                !encodedBearer.Contains('\n', StringComparison.Ordinal) &&
                !encodedBearer.Contains('\r', StringComparison.Ordinal),
            $"Encoded bearer token violated credential vault constraints (len={encodedBearer.Length}).");
        Require(ConnectorSecretCodec.DecodeBearerToken(encodedBearer) == rawBearerWithSpecialChars,
            "DecodeBearerToken did not round-trip arbitrary UTF-8 bearer token.");
        Require(ConnectorSecretCodec.DecodeBearerToken("raw-printable-token_123") == "raw-printable-token_123",
            "DecodeBearerToken must support raw printable-ASCII token fallback.");

        long expiresAt = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        var oauthBundle = new ConnectorOAuthSecretBundle(
            AccessToken: "OAuthAccessCanary_M7_Secret_112233",
            RefreshToken: "OAuthRefreshCanary_M7_Secret_445566",
            TokenType: "Bearer",
            ExpiresUtcMs: expiresAt);
        string encodedBundle = ConnectorSecretCodec.EncodeOAuthBundle(oauthBundle);
        Require(ConnectorSecretCodec.IsCredentialStoreSafeAscii(encodedBundle) &&
                ConnectorSecretCodec.IsStrictBase64Url(encodedBundle) &&
                encodedBundle.Length <= ConnectorSecretCodec.MaxCredentialChars &&
                !encodedBundle.Contains('=', StringComparison.Ordinal),
            $"Encoded OAuth bundle violated strict Base64Url vault constraints (len={encodedBundle.Length}).");
        Require(ConnectorSecretCodec.TryDecodeOAuthBundle(encodedBundle, out var decodedBundle) &&
                decodedBundle is not null &&
                decodedBundle.AccessToken == oauthBundle.AccessToken &&
                decodedBundle.RefreshToken == oauthBundle.RefreshToken &&
                decodedBundle.TokenType == "Bearer" &&
                decodedBundle.ExpiresUtcMs == expiresAt,
            "ConnectorSecretCodec.TryDecodeOAuthBundle did not round-trip OAuth secret bundle.");

        var vault = new InMemoryConnectorSecretStore();
        vault.SaveSecret(ConnectorSecretCodec.GetMcpAuthKeyId("srv-alpha"), encodedBearer);
        vault.SaveSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId("pilot-drive"), encodedBundle);
        Require(vault.HasSecret("mcp-auth:srv-alpha") && vault.HasSecret("connector-oauth:pilot-drive"),
            "InMemoryConnectorSecretStore did not persist encoded secrets.");

        ExpectThrows<ArgumentException>(
            () => vault.SaveSecret("mcp-auth:bad", "token with spaces"),
            "InMemoryConnectorSecretStore must reject secrets containing spaces.");
        ExpectThrows<ArgumentException>(
            () => vault.SaveSecret("mcp-auth:bad-nl", "line1\nline2"),
            "InMemoryConnectorSecretStore must reject secrets containing newlines.");
        ExpectThrows<ArgumentException>(
            () => vault.SaveSecret("mcp-auth:too-long", new string('a', ConnectorSecretCodec.MaxCredentialChars + 1)),
            "InMemoryConnectorSecretStore must reject secrets exceeding 1280 chars.");
        ExpectWorkspaceError(
            () => ConnectorSecretCodec.EncodeBearerToken(new string('x', 1100)),
            "secret_too_large",
            "EncodeBearerToken must reject oversized tokens with secret_too_large.");

        var backingDict = new Dictionary<string, string>(StringComparer.Ordinal);
        var delegateVault = new DelegateConnectorSecretStore(
            readSecret: k => backingDict.GetValueOrDefault(k),
            saveSecret: (k, v) => backingDict[k] = v,
            removeSecret: k => backingDict.Remove(k));

        const string mcpSecretCanary = "MCP_BEARER_PLAINTEXT_CANARY_987654321_NEVER_IN_SQLITE";
        string? issuedAccessCanary;
        string? issuedRefreshCanary;
        string? pkceCodeVerifierCanary;

        await using (var cloudServer = new PilotCloudLoopbackServer())
        {
            using (var store = new WorkspaceStore(profileDir))
            {
                // 1B. Verify PRAGMA user_version == 3 and all 8 M7 SQLite tables directly against workspace.db
                VerifySqliteSchemaAndUserVersion(store.DatabasePath);

                // Save MCP HTTP server + bearer secret and complete OAuth consent flow, then scan SQLite + WAL bytes
                await using var mcpManager = new McpServerManager(store, delegateVault);
                var savedMcp = mcpManager.SaveServer(
                    id: "http-canary-srv",
                    displayName: "HTTP Canary Server",
                    transportKind: McpTransportKind.StreamableHttp,
                    endpointUrl: "http://127.0.0.1:19876/mcp",
                    bearerToken: mcpSecretCanary);
                Require(savedMcp.CredentialRevision == 1, $"Expected CredentialRevision==1, got {savedMcp.CredentialRevision}.");

                string? storedMcpSecret = delegateVault.ReadSecret(ConnectorSecretCodec.GetMcpAuthKeyId(savedMcp.Id));
                Require(ConnectorSecretCodec.IsCredentialStoreSafeAscii(storedMcpSecret) &&
                        !storedMcpSecret!.Contains(mcpSecretCanary, StringComparison.Ordinal) &&
                        ConnectorSecretCodec.DecodeBearerToken(storedMcpSecret) == mcpSecretCanary,
                    "McpServerManager did not Base64Url-encode bearer token in secret store.");

                var savedCloud = store.SaveCloudConnector(
                    id: "cloud-canary",
                    displayName: "Pilot Cloud Canary",
                    endpointBaseUrl: cloudServer.BaseUrl,
                    authorizationEndpoint: cloudServer.AuthorizationEndpoint,
                    tokenEndpoint: cloudServer.TokenEndpoint,
                    revocationEndpoint: cloudServer.RevocationEndpoint,
                    clientId: "kittex-canary-client");

                using var cloudClient = new PilotCloudFileConnectorClient(store, delegateVault);
                var session = cloudClient.BeginConsentFlow(savedCloud.Id, [PilotCloudScopes.FilesRead]);
                pkceCodeVerifierCanary = session.CodeVerifier;
                var (authCode, authState) = await cloudServer.ApproveConsentOverHttpAsync(session.AuthorizationUrl);
                var activeCloud = await cloudClient.CompleteConsentFlowAsync(session.SessionId, authCode, authState);
                Require(activeCloud.LifecycleState == CloudConnectorLifecycleState.Active &&
                        activeCloud.CredentialRevision == 1,
                    "Cloud connector did not activate with incremented credential_revision.");

                string? storedOAuthSecret = delegateVault.ReadSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(savedCloud.Id));
                Require(ConnectorSecretCodec.IsStrictBase64Url(storedOAuthSecret),
                    "Stored OAuth secret in vault must be strict Base64Url.");
                var storedBundle = ConnectorSecretCodec.DecodeOAuthBundle(storedOAuthSecret);
                Require(storedBundle is not null &&
                        !string.IsNullOrWhiteSpace(storedBundle.AccessToken) &&
                        !string.IsNullOrWhiteSpace(storedBundle.RefreshToken),
                    "Stored OAuth bundle missing access or refresh token.");
                issuedAccessCanary = storedBundle!.AccessToken;
                issuedRefreshCanary = storedBundle.RefreshToken;

                // Scan live workspace.db + -wal + -shm while active
                AssertNoSecretLeakInDirectoryFiles(
                    profileDir,
                    [mcpSecretCanary, issuedAccessCanary!, issuedRefreshCanary!, pkceCodeVerifierCanary, authCode]);

                // 1C. Content-addressed connector-blobs/ atomic persistence & scope guard
                byte[] sampleBlob = Utf8NoBom.GetBytes("Connector snapshot content v1");
                var (blobSha, blobRelPath) = store.SaveConnectorBlobAtomically(sampleBlob);
                Require(blobRelPath == $"connector-blobs/{blobSha}.blob", $"Unexpected blob relative path: '{blobRelPath}'.");
                Require(store.ReadConnectorBlobBytes(blobRelPath).AsSpan().SequenceEqual(sampleBlob),
                    "ReadConnectorBlobBytes did not round-trip saved connector blob.");
                ExpectThrows<WorkspaceScopeException>(
                    () => _ = store.ReadConnectorBlobBytes("../workspace.db"),
                    "ReadConnectorBlobBytes must block path traversal outside connector-blobs/.");

                // 1D. Rootless-safe (project.RootPath == null) virtual connector grant paths, Once consumption & Deny precedence
                var rootless = store.CreateProject("Rootless Connector Project", rootPath: null);
                Require(rootless.RootPath is null, "Expected rootless project to preserve RootPath == null.");

                string projectGrantRoot = store.GetConnectorProjectGrantRoot(rootless.Id);
                string serverGrantPath = store.GetMcpToolGrantPath(rootless.Id, "srv:alpha");
                string echoToolPath = store.GetMcpToolGrantPath(rootless.Id, "srv:alpha", "echo:context");
                string crashToolPath = store.GetMcpToolGrantPath(rootless.Id, "srv:alpha", "crash:server");
                string cloudConnPath = store.GetCloudWriteGrantPath(rootless.Id, "pilot:cloud");
                string cloudItemPath = store.GetCloudWriteGrantPath(rootless.Id, "pilot:cloud", "folder/roadmap:q4.md");

                foreach (string vPath in new[] { projectGrantRoot, serverGrantPath, echoToolPath, crashToolPath, cloudConnPath, cloudItemPath })
                {
                    Require(ScopedFileExplorer.IsSameOrDescendantPath(vPath, store.ConnectorGrantsDirectory),
                        $"Virtual grant path '{vPath}' is not rooted inside ConnectorGrantsDirectory.");
                    int colonCheckOffset = vPath.Length >= 2 && char.IsAsciiLetter(vPath[0]) && vPath[1] == ':' ? 2 : 0;
                    Require(vPath.IndexOf(':', colonCheckOffset) < 0,
                        $"Virtual grant path '{vPath}' must be colon-free beyond the drive prefix.");
                }

                ExpectWorkspaceError(
                    () => _ = store.NormalizeConnectorVirtualScopePath(rootless.Id, "mcp://stdio-fixture/tool"),
                    "invalid_argument",
                    "NormalizeConnectorVirtualScopePath must reject URI colons.");
                ExpectThrows<WorkspaceScopeException>(
                    () => _ = store.NormalizeConnectorVirtualScopePath(rootless.Id, @"\\evil-host\share\tool"),
                    "NormalizeConnectorVirtualScopePath must reject UNC paths.");
                ExpectThrows<WorkspaceScopeException>(
                    () => _ = store.NormalizeConnectorVirtualScopePath(rootless.Id, "../../escape"),
                    "NormalizeConnectorVirtualScopePath must reject parent-directory escapes.");

                var rootlessTask = store.CreateWorkTask(
                    projectId: rootless.Id,
                    threadId: null,
                    title: "Rootless MCP invocation task",
                    initialSteps:
                    [
                        new WorkStepDraft(
                            Title: "Call MCP echo_context",
                            Kind: WorkStepKind.Command,
                            TargetPath: "mcp://srv-alpha/tools/echo_context",
                            OperationId: "op_once_echo_1"),
                        new WorkStepDraft(
                            Title: "Call MCP analyze_notes",
                            Kind: WorkStepKind.Command,
                            TargetPath: "mcp://srv-alpha/tools/analyze_notes",
                            OperationId: "op_proj_analyze_2")
                    ]);
                var stepOnce = rootlessTask.Steps[0];
                var stepProj = rootlessTask.Steps[1];

                // Without any grants, evaluation returns Allowed == false
                var initialCheck = store.CheckAndConsumeConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    targetVirtualPath: echoToolPath,
                    operationId: stepOnce.OperationId,
                    taskId: rootlessTask.Id,
                    stepId: stepOnce.Id,
                    consumeOnce: false);
                Require(!initialCheck.Allowed && initialCheck.Grant is null,
                    "Expected ungranted rootless tool check to return Allowed == false.");

                // Once grant single-consumption
                var onceGrant = store.RecordConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: echoToolPath,
                    operationId: stepOnce.OperationId,
                    taskId: rootlessTask.Id,
                    stepId: stepOnce.Id,
                    reason: "Allow echo_context once");
                Require(!onceGrant.Consumed, "Newly created Once grant must start unconsumed.");

                var firstOnceConsume = store.CheckAndConsumeConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    targetVirtualPath: echoToolPath,
                    operationId: stepOnce.OperationId,
                    taskId: rootlessTask.Id,
                    stepId: stepOnce.Id,
                    consumeOnce: true);
                Require(firstOnceConsume.Allowed && firstOnceConsume.Grant is { Consumed: true, Id: var consumedId } && consumedId == onceGrant.Id,
                    "First CheckAndConsumeConnectorWorkGrant(consumeOnce: true) must allow and mark Once grant consumed.");

                var secondOnceAttempt = store.CheckAndConsumeConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    targetVirtualPath: echoToolPath,
                    operationId: stepOnce.OperationId,
                    taskId: rootlessTask.Id,
                    stepId: stepOnce.Id,
                    consumeOnce: true);
                Require(!secondOnceAttempt.Allowed,
                    "Consumed Once grant must NOT allow a second invocation.");

                // ProjectScope reuse across multiple calls & tools under serverGrantPath
                var serverAllowGrant = store.RecordConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    scopeKind: WorkGrantScopeKind.ProjectScope,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: serverGrantPath,
                    taskId: rootlessTask.Id,
                    stepId: stepProj.Id,
                    reason: "Allow srv:alpha tools in project scope");

                string analyzeToolPath = store.GetMcpToolGrantPath(rootless.Id, "srv:alpha", "analyze_notes");
                var projCheck1 = store.CheckAndConsumeConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    targetVirtualPath: analyzeToolPath,
                    operationId: "op_1",
                    consumeOnce: true);
                var projCheck2 = store.CheckAndConsumeConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    targetVirtualPath: echoToolPath,
                    operationId: "op_2",
                    consumeOnce: true);
                Require(projCheck1.Allowed && projCheck2.Allowed &&
                        projCheck1.Grant is { Consumed: false } projGrant1 &&
                        projGrant1.Id == serverAllowGrant.Id,
                    "ProjectScope grant must remain reusable across tools under the server scope.");

                // Narrower Deny precedence overrides broader ProjectScope Allow AND broader Once Allow!
                var narrowToolDeny = store.RecordConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    scopeKind: WorkGrantScopeKind.ProjectScope,
                    decision: WorkGrantDecision.Deny,
                    virtualScopePath: crashToolPath,
                    reason: "Block crash_server tool");

                var broaderOnceAllow = store.RecordConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    scopeKind: WorkGrantScopeKind.Once,
                    decision: WorkGrantDecision.Allow,
                    virtualScopePath: serverGrantPath,
                    operationId: "op_crash_attempt",
                    reason: "Broader once allow on server");

                var deniedByNarrowScope = store.CheckAndConsumeConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    targetVirtualPath: crashToolPath,
                    operationId: "op_crash_attempt",
                    consumeOnce: true);
                Require(!deniedByNarrowScope.Allowed && deniedByNarrowScope.Grant?.Id == narrowToolDeny.Id,
                    "Narrower tool-level Deny grant must override broader server-level Allow grants.");

                var deniedEvenWithExplicitServerGrant = store.CheckAndConsumeConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    targetVirtualPath: crashToolPath,
                    operationId: "op_crash_explicit",
                    explicitGrantId: serverAllowGrant.Id,
                    consumeOnce: false);
                Require(!deniedEvenWithExplicitServerGrant.Allowed && deniedEvenWithExplicitServerGrant.Grant?.Id == narrowToolDeny.Id,
                    "Narrower Deny grant must block even when explicit broader ProjectScope Allow grantId is supplied.");
                _ = broaderOnceAllow;

                // Sibling non-denied tool under serverGrantPath remains allowed
                var siblingStillAllowed = store.CheckAndConsumeConnectorWorkGrant(
                    projectId: rootless.Id,
                    capability: WorkCapability.Command,
                    targetVirtualPath: analyzeToolPath,
                    operationId: "op_sibling_ok",
                    consumeOnce: false);
                Require(siblingStillAllowed.Allowed, "Narrower Deny on crash_server must not block sibling analyze_notes tool.");

                // Rootless WorkStep transition & journal logging
                var runningStep = store.TransitionConnectorWorkStep(
                    stepId: stepOnce.Id,
                    status: WorkStepStatus.Running,
                    outcomeSummary: "Invoking echo_context...",
                    historyEventKind: "mcp_tool_running",
                    approvalOrGrantId: onceGrant.Id);
                Require(runningStep.Status == WorkStepStatus.Running, "Step did not transition to Running on rootless project.");

                string fakeResultSha = Convert.ToHexStringLower(SHA256.HashData("ok"u8));
                var completedStep = store.TransitionConnectorWorkStep(
                    stepId: stepOnce.Id,
                    status: WorkStepStatus.Completed,
                    outcomeSummary: "Completed echo_context.",
                    resultSha256: fakeResultSha,
                    incrementExecutionCount: true,
                    historyEventKind: "mcp_tool_completed",
                    approvalOrGrantId: onceGrant.Id);
                Require(completedStep.Status == WorkStepStatus.Completed &&
                        completedStep.ExecutionCount == 1 &&
                        completedStep.ResultSha256 == fakeResultSha,
                    "TransitionConnectorWorkStep did not persist Completed state and ExecutionCount on rootless project.");

                var refreshedTask = store.RequireWorkTask(rootlessTask.Id);
                Require(refreshedTask.History.Any(h => h.EventKind == "mcp_tool_running") &&
                        refreshedTask.History.Any(h => h.EventKind == "mcp_tool_completed"),
                    "TransitionConnectorWorkStep did not append work_history_events entries.");
            }

            // Reopen store to verify idempotent EnsureConnectorSchema preserves PRAGMA user_version == 3 and zero secret leaks after checkpoint
            using (var reopened = new WorkspaceStore(profileDir))
            {
                Require(reopened.ListMcpServers().Count == 1 && reopened.ListCloudConnectors().Count == 1,
                    "Reopened WorkspaceStore did not retain MCP server and cloud connector metadata.");
            }

            VerifySqliteSchemaAndUserVersion(Path.Combine(profileDir, "workspace.db"));
            AssertNoSecretLeakInDirectoryFiles(
                profileDir,
                [mcpSecretCanary, issuedAccessCanary!, issuedRefreshCanary!, pkceCodeVerifierCanary]);
        }
    }

    // ==================== 2. MCP Stdio & Streamable HTTP Transports, Discovery, Cancellation & Crash Recovery ====================

    private static async Task CheckMcpStdioAndStreamableHttpTransportsAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        Directory.CreateDirectory(profileDir);

        // 2A. Out-of-process McpStdioTransport protocol negotiation (2025-03-26, 2024-11-05, and unsupported rejection)
        string traceLatest = Path.Combine(sandbox, "stdio-latest.trace.jsonl");
        int stdioLatestPid;
        await using (var stdioLatest = McpStdioTransport.StartBuiltInFixtureServer(
            negotiateVersion: McpProtocolVersions.Latest,
            traceFilePath: traceLatest))
        {
            stdioLatestPid = stdioLatest.ProcessId ?? 0;
            Require(stdioLatestPid > 0 &&
                    stdioLatestPid != Environment.ProcessId &&
                    ConnectorProcessContainment.IsOsProcessAlive(stdioLatestPid),
                $"Expected live out-of-process MCP stdio fixture PID, got {stdioLatestPid}.");

            await using var client = await McpClient.ConnectAndInitializeAsync(stdioLatest, McpProtocolVersions.Latest);
            Require(client.NegotiatedProtocolVersion == McpProtocolVersions.Latest,
                $"Expected negotiated protocol '{McpProtocolVersions.Latest}', got '{client.NegotiatedProtocolVersion}'.");
            Require(client.ServerCapabilities is { Tools: true, Resources: true, Prompts: true },
                "Stdio fixture server did not advertise tools, resources, and prompts capabilities.");

            var tools = await client.ListToolsAsync();
            Require(tools.Any(t => t.Name == "echo_context") &&
                    tools.Any(t => t.Name == "analyze_notes") &&
                    tools.Any(t => t.Name == "slow_cancellable_op") &&
                    tools.Any(t => t.Name == "crash_server"),
                "Stdio fixture server missing expected MCP tools.");

            // Cursor-paginated resources verification
            var page1 = await client.ListResourcesPageAsync(cursor: null, pageSize: 1);
            Require(page1.Resources.Count == 1 && !string.IsNullOrWhiteSpace(page1.NextCursor),
                "Expected page 1 of resources/list (pageSize=1) to return 1 resource and non-empty NextCursor.");
            var page2 = await client.ListResourcesPageAsync(cursor: page1.NextCursor, pageSize: 1);
            Require(page2.Resources.Count == 1 && page2.NextCursor is null,
                "Expected page 2 of resources/list (pageSize=1) to return final resource and null NextCursor.");

            var allResources = await client.ListAllResourcesAsync(pageSize: 1);
            Require(allResources.Count == 2 &&
                    allResources.Any(r => r.Uri == "mcp://stdio-fixture/docs/architecture-brief") &&
                    allResources.Any(r => r.Uri == "mcp://stdio-fixture/docs/security-checklist"),
                "ListAllResourcesAsync did not aggregate all cursor-paginated stdio resources.");

            var readArch = await client.ReadResourceAsync("mcp://stdio-fixture/docs/architecture-brief");
            Require(readArch.Contents.Count == 1 &&
                    readArch.Contents[0].Revision == "stdio-rev-1" &&
                    (readArch.Contents[0].Text ?? "").Contains("Stdio Architecture Brief", StringComparison.Ordinal),
                "ReadResourceAsync did not return expected stdio resource content.");

            var prompts = await client.ListPromptsAsync();
            Require(prompts.Any(p => p.Name == "code_review_brief") &&
                    prompts.Any(p => p.Name == "release_summary"),
                "ListPromptsAsync did not return expected stdio prompts.");

            var resolvedPrompt = await client.GetPromptAsync(
                "code_review_brief",
                new Dictionary<string, string> { ["focus"] = "Win32 Job Object containment" });
            Require(resolvedPrompt.Messages.Count > 0 &&
                    resolvedPrompt.Messages[0].Text.Contains("Win32 Job Object containment", StringComparison.Ordinal),
                "GetPromptAsync did not interpolate prompt arguments.");

            var echoCall = await client.CallToolAsync(
                "echo_context",
                JsonSerializer.SerializeToElement(new { message = "Hello M7 Stdio" }));
            Require(!echoCall.IsError && echoCall.GetCombinedText().Contains("Hello M7 Stdio", StringComparison.Ordinal),
                $"Unexpected echo_context output: '{echoCall.GetCombinedText()}'.");
        }
        await AssertPidExitedAsync(stdioLatestPid, TimeSpan.FromSeconds(3));

        // Negotiating fallback protocol version 2024-11-05
        int stdioFallbackPid;
        await using (var stdioFallback = McpStdioTransport.StartBuiltInFixtureServer(
            negotiateVersion: McpProtocolVersions.Fallback))
        {
            stdioFallbackPid = stdioFallback.ProcessId ?? 0;
            Require(stdioFallbackPid > 0, "Expected valid PID for 2024-11-05 stdio fixture server.");
            await using var fallbackClient = await McpClient.ConnectAndInitializeAsync(stdioFallback, McpProtocolVersions.Fallback);
            Require(fallbackClient.NegotiatedProtocolVersion == McpProtocolVersions.Fallback,
                $"Expected negotiated fallback version '{McpProtocolVersions.Fallback}', got '{fallbackClient.NegotiatedProtocolVersion}'.");
        }
        await AssertPidExitedAsync(stdioFallbackPid, TimeSpan.FromSeconds(3));

        // Rejecting unsupported protocol version & deterministically disposing child process
        var badStdioTransport = McpStdioTransport.StartBuiltInFixtureServer(negotiateVersion: "unsupported");
        int unsupportedPid = badStdioTransport.ProcessId ?? 0;
        Require(unsupportedPid > 0 && ConnectorProcessContainment.IsOsProcessAlive(unsupportedPid),
            "Expected live child process before unsupported version handshake.");
        await ExpectWorkspaceErrorAsync(
            async () =>
            {
                await using var rejectedClient = await McpClient.ConnectAndInitializeAsync(badStdioTransport);
                _ = rejectedClient;
            },
            "unsupported_mcp_protocol_version",
            "ConnectAndInitializeAsync must reject unsupported protocol revision with unsupported_mcp_protocol_version.");
        Require(!badStdioTransport.IsConnected,
            "ConnectAndInitializeAsync must dispose transport when protocol negotiation fails.");
        await AssertPidExitedAsync(unsupportedPid, TimeSpan.FromSeconds(3));

        // 2B. End-to-End CancellationToken -> notifications/cancelled verification on McpStdioFixtureServer (--trace-file)
        string cancelTracePath = Path.Combine(sandbox, "stdio-cancel.trace.jsonl");
        int cancelStdioPid;
        await using (var cancelStdio = McpStdioTransport.StartBuiltInFixtureServer(
            negotiateVersion: McpProtocolVersions.Latest,
            traceFilePath: cancelTracePath))
        {
            cancelStdioPid = cancelStdio.ProcessId ?? 0;
            await using var cancelClient = await McpClient.ConnectAndInitializeAsync(cancelStdio);

            string? assignedStdioRpcId = null;
            using var callCts = new CancellationTokenSource();
            var swCancel = Stopwatch.StartNew();

            Task<McpToolCallResult> inflightCall = cancelClient.CallToolAsync(
                "slow_cancellable_op",
                JsonSerializer.SerializeToElement(new { delayMs = 20_000, label = "stdio-cancel-probe" }),
                cancellationToken: callCts.Token,
                cancellationReason: "User clicked Stop in M7 check",
                onRequestIdAssigned: id => assignedStdioRpcId = id);

            // Wait until server trace confirms slow_cancellable_op is actively running before cancelling
            await WaitForConditionAsync(
                () => File.Exists(cancelTracePath) &&
                      ReadSharedTextBestEffort(cancelTracePath).Contains("\"tool_started\"", StringComparison.Ordinal),
                TimeSpan.FromSeconds(3),
                "Timed out waiting for stdio fixture server to log tool_started before cancellation.");

            callCts.Cancel();

            bool caughtStdioOce = false;
            try
            {
                _ = await inflightCall;
            }
            catch (OperationCanceledException)
            {
                caughtStdioOce = true;
            }
            swCancel.Stop();

            Require(caughtStdioOce && swCancel.ElapsedMilliseconds < 4_000,
                $"Stdio CallToolAsync cancellation must throw OperationCanceledException promptly ({swCancel.ElapsedMilliseconds} ms).");
            Require(!string.IsNullOrWhiteSpace(assignedStdioRpcId), "Expected assigned JSON-RPC requestId for cancelled stdio call.");

            await WaitForConditionAsync(
                () =>
                {
                    if (!File.Exists(cancelTracePath))
                        return false;
                    string traceContent = ReadSharedTextBestEffort(cancelTracePath);
                    return traceContent.Contains("\"cancelled\"", StringComparison.Ordinal) &&
                           traceContent.Contains(assignedStdioRpcId!, StringComparison.Ordinal);
                },
                TimeSpan.FromSeconds(3),
                $"Stdio --trace-file did not record notifications/cancelled for requestId '{assignedStdioRpcId}'.");

            string finalTraceText = ReadSharedTextBestEffort(cancelTracePath);
            Require(!finalTraceText.Contains("\"tool_completed\"", StringComparison.Ordinal),
                "Cancelled slow_cancellable_op should not have run to completion.");

            // Server remains healthy after cancelling the in-flight request
            var postCancelEcho = await cancelClient.CallToolAsync(
                "echo_context",
                JsonSerializer.SerializeToElement(new { message = "still-responsive-after-cancel" }));
            Require(postCancelEcho.GetCombinedText().Contains("still-responsive-after-cancel", StringComparison.Ordinal),
                "Stdio MCP server did not remain responsive after request cancellation.");
        }
        await AssertPidExitedAsync(cancelStdioPid, TimeSpan.FromSeconds(3));

        // 2C & 2D & 2E. Authenticated Streamable HTTP Transport, OriginCredentialGuard, SSE & JSON, Cancellation, Disconnect & Crash
        const string expectedHttpToken = "mcp-streamable-http-secret-token-7788";
        await using var httpServer = new LoopbackMcpHttpServer(
            expectedBearerToken: expectedHttpToken,
            respondWithSse: false,
            requireSessionIdAfterInit: true,
            defaultPageSize: 1);

        using var store = new WorkspaceStore(profileDir);
        var secretStore = new InMemoryConnectorSecretStore();
        await using var mcpManager = new McpServerManager(store, secretStore);

        var projectMain = store.CreateProject("MCP Project Main", rootPath: null);
        var projectOther = store.CreateProject("MCP Project Unbound", rootPath: null);

        // Origin mismatch construction check on McpStreamableHttpTransport
        ExpectWorkspaceError(
            () => _ = new McpStreamableHttpTransport(
                endpointUrl: httpServer.EndpointUrl,
                configuredOrigin: "http://127.0.0.1:65530"),
            "origin_mismatch",
            "McpStreamableHttpTransport must reject endpointUrl whose origin differs from configuredOrigin.");

        // 401 -> mcp_auth_failed on missing token
        var savedHttp = mcpManager.SaveServer(
            id: "mcp-http-main",
            displayName: "Remote Streamable HTTP MCP",
            transportKind: McpTransportKind.StreamableHttp,
            endpointUrl: httpServer.EndpointUrl,
            bearerToken: null);
        store.SetProjectMcpBinding(projectMain.Id, savedHttp.Id, isEnabled: true);

        await ExpectWorkspaceErrorAsync(
            () => mcpManager.ConnectServerAsync(savedHttp.Id),
            "mcp_auth_failed",
            "Connecting to authenticated Streamable HTTP server without bearer token must throw mcp_auth_failed.");
        Require(store.RequireMcpServer(savedHttp.Id) is { Status: McpServerStatus.AuthRequired, LastErrorCode: "mcp_auth_failed" },
            "Failed HTTP auth must persist status == AuthRequired and last_error_code == 'mcp_auth_failed'.");

        // 401 -> mcp_auth_failed on wrong token
        _ = mcpManager.SaveServer(
            id: savedHttp.Id,
            displayName: savedHttp.DisplayName,
            transportKind: McpTransportKind.StreamableHttp,
            endpointUrl: httpServer.EndpointUrl,
            bearerToken: "wrong-bearer-token-value");
        await ExpectWorkspaceErrorAsync(
            () => mcpManager.ConnectServerAsync(savedHttp.Id),
            "mcp_auth_failed",
            "Connecting with wrong bearer token must throw mcp_auth_failed.");

        // Cross-origin redirect blocked by OriginCredentialGuard (origin_mismatch)
        _ = mcpManager.SaveServer(
            id: savedHttp.Id,
            displayName: savedHttp.DisplayName,
            transportKind: McpTransportKind.StreamableHttp,
            endpointUrl: httpServer.EndpointUrl,
            bearerToken: expectedHttpToken);
        httpServer.InjectRedirectNextRequest("http://evil-redirect.example.com:8080/mcp", statusCode: 302);
        await ExpectWorkspaceErrorAsync(
            () => mcpManager.ConnectServerAsync(savedHttp.Id),
            "origin_mismatch",
            "Cross-origin HTTP redirect on MCP endpoint must fail with origin_mismatch.");

        // Authenticated initialize + Mcp-Session-Id + MCP-Protocol-Version + 202 Accepted notifications + JSON responses
        var connectedHttp = await mcpManager.ConnectServerAsync(savedHttp.Id);
        Require(connectedHttp.Status == McpServerStatus.Connected &&
                connectedHttp.NegotiatedProtocolVersion == McpProtocolVersions.Latest &&
                connectedHttp.ServerName == "KittexStreamableHttpFixture",
            $"Unexpected connected Streamable HTTP server state: {connectedHttp.Status}, ver={connectedHttp.NegotiatedProtocolVersion}.");

        var activeHttpClient = mcpManager.TryGetActiveClient(savedHttp.Id);
        Require(activeHttpClient is not null &&
                !string.IsNullOrWhiteSpace(activeHttpClient.SessionId) &&
                activeHttpClient.Transport.NegotiatedProtocolVersion == McpProtocolVersions.Latest,
            "Active Streamable HTTP client must capture Mcp-Session-Id and set MCP-Protocol-Version.");
        string firstSessionId = activeHttpClient!.SessionId!;

        // JSON response mode discovery, cursor pagination, prompt & cited resource read
        var jsonCatalog = await mcpManager.DiscoverServerCatalogAsync(savedHttp.Id, forceRefresh: true);
        Require(jsonCatalog.Tools.Count == 4 &&
                jsonCatalog.Resources.Count == 2 &&
                jsonCatalog.Prompts.Count == 2,
            $"Unexpected JSON-mode catalog counts: tools={jsonCatalog.Tools.Count}, res={jsonCatalog.Resources.Count}, prompts={jsonCatalog.Prompts.Count}.");

        var httpPrompt = await mcpManager.GetServerPromptAsync(
            projectMain.Id,
            savedHttp.Id,
            "release_summary",
            new Dictionary<string, string> { ["milestone"] = "M7" });
        Require(httpPrompt.Messages.Count > 0 &&
                httpPrompt.Messages[0].Text.Contains("M7", StringComparison.Ordinal),
            "GetServerPromptAsync over JSON Streamable HTTP did not return expected prompt message.");

        var citeHttp1 = await mcpManager.ReadResourceAndCiteAsync(
            projectId: projectMain.Id,
            serverId: savedHttp.Id,
            resourceUri: "mcp://http-fixture/docs/cloud-architecture",
            threadId: "thread-http-1");
        Require(citeHttp1.SourceKind == ExternalCitationSourceKind.McpHttp &&
                citeHttp1.RemoteRevisionId == "http-rev-1" &&
                citeHttp1.Title == "HTTP Cloud Architecture" &&
                Utf8NoBom.GetString(store.ReadExternalCitationBytes(citeHttp1.Id)).Contains("Streamable HTTP MCP endpoint", StringComparison.Ordinal),
            "ReadResourceAndCiteAsync over JSON Streamable HTTP did not persist valid citation and cached blob.");

        // Unenabled project rejected with mcp_not_enabled_for_project
        await ExpectWorkspaceErrorAsync(
            () => mcpManager.ReadResourceAndCiteAsync(
                projectId: projectOther.Id,
                serverId: savedHttp.Id,
                resourceUri: "mcp://http-fixture/docs/cloud-architecture"),
            "mcp_not_enabled_for_project",
            "Reading MCP resource from unbound project must fail with mcp_not_enabled_for_project.");

        // Switch server to SSE text/event-stream mode and verify incremental SSE parsing + interleaved notifications/progress
        httpServer.SetRespondWithSse(true);
        var sseCatalog = await mcpManager.DiscoverServerCatalogAsync(savedHttp.Id, forceRefresh: true);
        Require(sseCatalog.Tools.Count == 4 && sseCatalog.Resources.Count == 2 && sseCatalog.Prompts.Count == 2,
            "SSE text/event-stream mode catalog discovery failed.");

        var sseToolRes = await mcpManager.CallServerToolDirectAsync(
            savedHttp.Id,
            "analyze_notes",
            JsonSerializer.SerializeToElement(new { topic = "Streamable HTTP SSE" }));
        Require(!sseToolRes.IsError && sseToolRes.GetCombinedText().Contains("Streamable HTTP SSE", StringComparison.Ordinal),
            "SSE text/event-stream CallServerToolDirectAsync failed.");

        var citeHttp2 = await mcpManager.ReadResourceAndCiteAsync(
            projectId: projectMain.Id,
            serverId: savedHttp.Id,
            resourceUri: "mcp://http-fixture/docs/incident-runbook",
            threadId: "thread-http-1");
        Require(citeHttp2.SourceKind == ExternalCitationSourceKind.McpHttp &&
                citeHttp2.Title == "HTTP Incident Runbook" &&
                Utf8NoBom.GetString(store.ReadExternalCitationBytes(citeHttp2.Id)).Contains("Incident Runbook", StringComparison.Ordinal),
            "SSE text/event-stream ReadResourceAndCiteAsync failed.");

        // 2D. End-to-End CancellationToken -> notifications/cancelled over Streamable HTTP (202 Accepted)
        string? assignedHttpRpcId = null;
        using (var httpCancelCts = new CancellationTokenSource(120))
        {
            bool caughtHttpOce = false;
            var swHttpCancel = Stopwatch.StartNew();
            try
            {
                _ = await mcpManager.CallServerToolDirectAsync(
                    savedHttp.Id,
                    "slow_cancellable_op",
                    JsonSerializer.SerializeToElement(new { delayMs = 20_000, label = "http-cancel-probe" }),
                    cancellationToken: httpCancelCts.Token,
                    onRequestIdAssigned: id => assignedHttpRpcId = id);
            }
            catch (OperationCanceledException)
            {
                caughtHttpOce = true;
            }
            swHttpCancel.Stop();

            Require(caughtHttpOce && swHttpCancel.ElapsedMilliseconds < 4_000,
                $"Streamable HTTP cancellation must throw OperationCanceledException promptly ({swHttpCancel.ElapsedMilliseconds} ms).");
        }

        Require(!string.IsNullOrWhiteSpace(assignedHttpRpcId), "Expected assigned HTTP RPC requestId on cancellation.");
        await WaitForConditionAsync(
            () => httpServer.CancelledRequests.Any(c => c.RequestId == assignedHttpRpcId),
            TimeSpan.FromSeconds(3),
            $"LoopbackMcpHttpServer.CancelledRequests did not receive notifications/cancelled for '{assignedHttpRpcId}'.");

        // 2E. Deliberate Server Crash (stdio crash_server + HTTP dropped connection & malformed SSE) and Disconnect Vault Wipe
        var (stdioCmd, stdioArgs, _) = PluginHostExecutableResolver.ResolveMcpFixtureServerCommand(McpProtocolVersions.Latest);
        var savedStdio = mcpManager.SaveServer(
            id: "mcp-stdio-managed",
            displayName: "Managed Stdio Fixture",
            transportKind: McpTransportKind.Stdio,
            command: stdioCmd,
            arguments: stdioArgs);
        store.SetProjectMcpBinding(projectMain.Id, savedStdio.Id, isEnabled: true);

        var connectedStdio = await mcpManager.ConnectServerAsync(savedStdio.Id);
        int managedStdioPid = connectedStdio.LastPid ?? 0;
        Require(connectedStdio.Status == McpServerStatus.Connected &&
                managedStdioPid > 0 &&
                ConnectorProcessContainment.IsOsProcessAlive(managedStdioPid),
            "Managed stdio MCP server did not start with live LastPid.");

        var citeStdio = await mcpManager.ReadResourceAndCiteAsync(
            projectMain.Id,
            savedStdio.Id,
            "mcp://stdio-fixture/docs/architecture-brief");
        Require(citeStdio.SourceKind == ExternalCitationSourceKind.McpStdio,
            "Expected McpStdio citation source kind.");

        // Deliberately crash stdio server via crash_server tool -> must fault cleanly without hanging!
        await ExpectWorkspaceErrorAsync(
            () => mcpManager.CallServerToolDirectAsync(
                savedStdio.Id,
                "crash_server",
                JsonSerializer.SerializeToElement(new { exitCode = 137 })),
            "mcp_transport_error",
            "Deliberate stdio crash_server must fail cleanly with mcp_transport_error.");
        var faultedStdio = store.RequireMcpServer(savedStdio.Id);
        Require(faultedStdio.Status == McpServerStatus.Faulted &&
                faultedStdio.LastErrorCode == "mcp_transport_error" &&
                faultedStdio.LastPid is null,
            $"Expected stdio server status == Faulted after crash, got {faultedStdio.Status} ({faultedStdio.LastErrorCode}).");
        await AssertPidExitedAsync(managedStdioPid, TimeSpan.FromSeconds(3));

        // Deliberately drop TCP connection on HTTP MCP server -> transitions to Faulted without hanging
        httpServer.InjectDropConnectionNextRequest();
        await ExpectWorkspaceErrorAsync(
            () => mcpManager.CallServerToolDirectAsync(
                savedHttp.Id,
                "echo_context",
                JsonSerializer.SerializeToElement(new { message = "drop-test" })),
            "mcp_transport_error",
            "Dropped HTTP TCP connection must fail cleanly with mcp_transport_error.");
        Require(store.RequireMcpServer(savedHttp.Id).Status == McpServerStatus.Faulted,
            "Dropped HTTP connection must transition server status to Faulted.");
        _ = firstSessionId;

        // Reconnect HTTP server, verify malformed SSE also transitions to Faulted cleanly
        _ = await mcpManager.ConnectServerAsync(savedHttp.Id);
        httpServer.InjectMalformedSseNextRequest();
        await ExpectWorkspaceErrorAsync(
            () => mcpManager.CallServerToolDirectAsync(
                savedHttp.Id,
                "echo_context",
                JsonSerializer.SerializeToElement(new { message = "malformed-sse-test" })),
            "mcp_transport_error",
            "Malformed SSE payload must fail cleanly with mcp_transport_error.");
        Require(store.RequireMcpServer(savedHttp.Id).Status == McpServerStatus.Faulted,
            "Malformed SSE must transition server status to Faulted.");

        // Reconnect HTTP server, then explicitly Disconnect -> verifies DELETE session, vault wipe, and mcp_server_disconnected
        var reconnectedHttp = await mcpManager.ConnectServerAsync(savedHttp.Id);
        string activeReconnectSession = mcpManager.TryGetActiveClient(savedHttp.Id)?.SessionId ?? "";
        Require(!string.IsNullOrWhiteSpace(activeReconnectSession), "Expected active HTTP session ID after reconnect.");
        string httpAuthKeyId = ConnectorSecretCodec.GetMcpAuthKeyId(savedHttp.Id);
        Require(secretStore.HasSecret(httpAuthKeyId), "Expected bearer secret in vault before disconnect.");
        long credRevBeforeDisconnect = reconnectedHttp.CredentialRevision;

        var disconnectedHttp = await mcpManager.DisconnectServerAsync(savedHttp.Id, markRevoked: true);
        Require(disconnectedHttp.Status == McpServerStatus.Revoked &&
                disconnectedHttp.NegotiatedProtocolVersion is null &&
                disconnectedHttp.CredentialRevision == credRevBeforeDisconnect + 1,
            "DisconnectServerAsync did not mark server Revoked, clear negotiated metadata, and increment CredentialRevision.");
        Require(!secretStore.HasSecret(httpAuthKeyId) && secretStore.ReadSecret(httpAuthKeyId) is null,
            "DisconnectServerAsync must remove MCP bearer secret from IConnectorSecretStore.");
        Require(httpServer.DeletedSessionIds.Contains(activeReconnectSession, StringComparer.Ordinal),
            "DisconnectServerAsync did not send HTTP DELETE with Mcp-Session-Id.");

        await ExpectWorkspaceErrorAsync(
            () => mcpManager.DiscoverServerCatalogAsync(savedHttp.Id),
            "mcp_server_disconnected",
            "DiscoverServerCatalogAsync after disconnect must fail with mcp_server_disconnected.");
        await ExpectWorkspaceErrorAsync(
            () => mcpManager.ReadResourceAndCiteAsync(projectMain.Id, savedHttp.Id, "mcp://http-fixture/docs/cloud-architecture"),
            "mcp_server_disconnected",
            "ReadResourceAndCiteAsync after disconnect must fail with mcp_server_disconnected.");
        await ExpectWorkspaceErrorAsync(
            () => mcpManager.CallServerToolDirectAsync(savedHttp.Id, "echo_context"),
            "mcp_server_disconnected",
            "CallServerToolDirectAsync after disconnect must fail with mcp_server_disconnected.");
    }

    // ==================== 3. Versioned Plugin Manifests & Isolated Host (m7-manifest, m7-host, m7-accept) ====================

    private static async Task CheckPluginManifestsAndIsolatedHostAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string projectRoot = Path.Combine(sandbox, "project-root");
        string manifestsDir = Path.Combine(sandbox, "manifests");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(manifestsDir);

        File.WriteAllText(Path.Combine(projectRoot, "notes.md"), "# Scoped Project Notes\nApproved plugin read target.\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(sandbox, "outside-secret.txt"), "OUTSIDE_PROJECT_SCOPE", Utf8NoBom);

        // 3A. Valid kittex.plugin.v1 manifest parsing, publisher identity & capability disclosures
        string validManifestJson = """
            {
              "schemaVersion": "kittex.plugin.v1",
              "id": "acme.research-assistant",
              "name": "Acme Research Assistant",
              "version": "1.2.0",
              "description": "Isolated research tools, cited reference guides, and scoped file helpers.",
              "publisher": {
                "name": "Acme Labs Inc.",
                "domain": "acmelabs.example.com",
                "verified": true,
                "contact": "security@acmelabs.example.com"
              },
              "requestedCapabilities": [
                "tools",
                "resources",
                "prompts",
                "project_read"
              ],
              "tools": [
                {
                  "name": "draft_summary",
                  "description": "Formats a concise research summary.",
                  "inputSchema": {
                    "type": "object",
                    "properties": {
                      "topic": { "type": "string" }
                    },
                    "required": ["topic"]
                  },
                  "outputTemplate": "[AcmeSummary] Topic={topic}"
                },
                {
                  "name": "inspect_note_header",
                  "description": "Requires project_read capability in addition to tools.",
                  "requiredCapability": "project_read",
                  "outputTemplate": "[NoteHeader] Checked {path}"
                }
              ],
              "resources": [
                {
                  "uri": "plugin://acme.research-assistant/docs/style-guide",
                  "name": "style-guide",
                  "title": "Acme Editorial Style Guide",
                  "mimeType": "text/markdown",
                  "revision": "acme-rev-3",
                  "text": "# Acme Editorial Style Guide\n\nKeep desktop surfaces calm, clear, and well-cited."
                }
              ],
              "prompts": [
                {
                  "name": "executive_digest",
                  "description": "Creates an executive digest.",
                  "arguments": [
                    { "name": "subject", "description": "Subject to summarize", "required": true }
                  ],
                  "template": "Prepare an Acme executive digest on {subject}."
                }
              ]
            }
            """;

        string manifestFilePath = Path.Combine(manifestsDir, "acme.plugin.json");
        // Write with UTF-8 BOM to verify BOM tolerance as well
        File.WriteAllText(manifestFilePath, validManifestJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var parsedDoc = PluginManifestReader.ReadFromFile(manifestFilePath);
        Require(parsedDoc.SchemaVersion == PluginManifestReader.CanonicalSchemaVersion &&
                parsedDoc.Id == "acme.research-assistant" &&
                parsedDoc.DisplayName == "Acme Research Assistant" &&
                parsedDoc.Version == "1.2.0",
            "PluginManifestReader did not parse core kittex.plugin.v1 identity fields.");
        Require(parsedDoc.Publisher is
                {
                    Name: "Acme Labs Inc.",
                    Domain: "acmelabs.example.com",
                    Verified: true,
                    Contact: "security@acmelabs.example.com"
                },
            "PluginManifestReader did not parse publisher disclosure metadata.");
        Require(parsedDoc.RequestedCapabilities.SequenceEqual(["tools", "resources", "prompts", "project_read"]) &&
                parsedDoc.CapabilityDisclosures.Count == 4 &&
                parsedDoc.CapabilityDisclosures.All(d => !string.IsNullOrWhiteSpace(d.Title) && !string.IsNullOrWhiteSpace(d.Description)),
            "PluginManifestReader did not produce plain-language capability disclosures.");
        Require(parsedDoc.ManifestSha256.Length == 64, "Expected 64-hex SHA-256 on parsed manifest.");

        // Compatibility contract ("schemaVersion": "1.0" + "contract": "kittex.plugin.v1")
        var compatDoc = PluginManifestReader.ReadFromJson("""
            {
              "schemaVersion": "1.0",
              "contract": "kittex.plugin.v1",
              "id": "compat.plugin",
              "name": "Compat Plugin",
              "version": "1.0.0",
              "publisher": { "name": "Compat Org" },
              "requestedCapabilities": ["tools", "network"]
            }
            """);
        Require(compatDoc.SchemaVersion == "kittex.plugin.v1" &&
                compatDoc.RequestedCapabilities.SequenceEqual(["tools", "network"]),
            "PluginManifestReader failed 1.0 + contract kittex.plugin.v1 compatibility parsing.");

        // Reject unsupported schema versions -> unsupported_plugin_manifest_version
        foreach (string badSchema in new[] { "kittex.plugin.v2", "2.0", "0.1", "" })
        {
            string badVersionJson = $$"""
                {
                  "schemaVersion": "{{badSchema}}",
                  "id": "bad.version",
                  "name": "Bad Version",
                  "version": "1.0.0",
                  "publisher": { "name": "Test" },
                  "requestedCapabilities": ["tools"]
                }
                """;
            ExpectWorkspaceError(
                () => _ = PluginManifestReader.ReadFromJson(badVersionJson),
                "unsupported_plugin_manifest_version",
                $"Schema version '{badSchema}' must throw unsupported_plugin_manifest_version.");
        }

        // Reject unknown capabilities -> invalid_plugin_capability
        foreach (string badCap in new[] { "root_shell", "registry_write", "arbitrary_fs" })
        {
            string badCapJson = $$"""
                {
                  "schemaVersion": "kittex.plugin.v1",
                  "id": "bad.cap",
                  "name": "Bad Cap",
                  "version": "1.0.0",
                  "publisher": { "name": "Test" },
                  "requestedCapabilities": ["tools", "{{badCap}}"]
                }
                """;
            ExpectWorkspaceError(
                () => _ = PluginManifestReader.ReadFromJson(badCapJson),
                "invalid_plugin_capability",
                $"Unknown capability '{badCap}' must throw invalid_plugin_capability.");
        }

        // 3B. Registering a plugin saves status == "disabled" and spawns ZERO child processes
        using var store = new WorkspaceStore(profileDir);
        await using var pluginManager = new PluginHostManager(store);

        var project = store.CreateProject("Plugin Project", projectRoot);
        var unboundProject = store.CreateProject("Unbound Plugin Project", rootPath: null);

        var (reg, _) = pluginManager.RegisterPluginFromFile(manifestFilePath);
        Require(reg.Status == PluginStatus.Disabled &&
                reg.LastHostPid is null &&
                !pluginManager.IsHostRunning(reg.Id) &&
                pluginManager.GetCurrentHostPid(reg.Id) is null,
            "Registering a plugin manifest must persist status=='disabled' and spawn zero host processes.");

        var initialStatus = pluginManager.GetPluginStatus(reg.Id);
        Require(!initialStatus.IsHostRunning &&
                initialStatus.CurrentHostPid is null &&
                initialStatus.CapabilityDisclosures.Count == 4,
            "GetPluginStatus for disabled plugin reported unexpected state.");

        // Attempting to grant a capability NOT requested in the manifest ("network") must fail with capability_not_granted
        await ExpectWorkspaceErrorAsync(
            () => pluginManager.EnablePluginInProjectAsync(
                project.Id,
                reg.Id,
                approvedCapabilities: [PluginCapabilities.Tools, PluginCapabilities.Network]),
            "capability_not_granted",
            "Approving a capability not requested in the manifest must fail with capability_not_granted.");

        // 3C. Enabling starts isolated Kittex.PluginHost process + enforces subset capability boundaries
        var enabledSubset = await pluginManager.EnablePluginInProjectAsync(
            projectId: project.Id,
            pluginId: reg.Id,
            approvedCapabilities: [PluginCapabilities.Tools, PluginCapabilities.Resources]);

        int hostPid1 = enabledSubset.CurrentHostPid ?? 0;
        Require(enabledSubset.IsHostRunning &&
                hostPid1 > 0 &&
                hostPid1 != Environment.ProcessId &&
                ConnectorProcessContainment.IsOsProcessAlive(hostPid1) &&
                enabledSubset.Registration.Status == PluginStatus.Enabled &&
                enabledSubset.Registration.LastHostPid == hostPid1,
            $"Enabling plugin did not spawn a live isolated Kittex.PluginHost process (pid={hostPid1}).");

        // Discovery filters out ungranted 'prompts' capability while exposing granted 'tools' & 'resources'
        var subsetCatalog = await pluginManager.DiscoverPluginAsync(project.Id, reg.Id);
        Require(subsetCatalog.HostPid == hostPid1 &&
                subsetCatalog.Tools.Count == 2 &&
                subsetCatalog.Resources.Count == 1 &&
                subsetCatalog.Prompts.Count == 0,
            $"Subset capability catalog mismatch: tools={subsetCatalog.Tools.Count}, res={subsetCatalog.Resources.Count}, prompts={subsetCatalog.Prompts.Count}.");

        // Permitted tool & cited resource succeed
        var toolRes = await pluginManager.CallPluginToolAsync(
            project.Id,
            reg.Id,
            "draft_summary",
            JsonSerializer.SerializeToElement(new { topic = "Isolated Host" }));
        Require(!toolRes.IsError && toolRes.GetCombinedText().Contains("[AcmeSummary] Topic=Isolated Host", StringComparison.Ordinal),
            $"Unexpected plugin tool output: '{toolRes.GetCombinedText()}'.");

        var pluginCite = await pluginManager.ReadPluginResourceAndCiteAsync(
            project.Id,
            reg.Id,
            "plugin://acme.research-assistant/docs/style-guide",
            threadId: "thread-plugin-1");
        Require(pluginCite.SourceKind == ExternalCitationSourceKind.Plugin &&
                pluginCite.RemoteRevisionId == "acme-rev-3" &&
                Utf8NoBom.GetString(store.ReadExternalCitationBytes(pluginCite.Id)).Contains("Acme Editorial Style Guide", StringComparison.Ordinal),
            "ReadPluginResourceAndCiteAsync did not record citation and cached blob.");

        // Ungranted capabilities ('prompts' and 'project_read') are strictly rejected with capability_not_granted!
        await ExpectWorkspaceErrorAsync(
            () => pluginManager.GetPluginPromptAsync(project.Id, reg.Id, "executive_digest"),
            "capability_not_granted",
            "Calling GetPluginPromptAsync without approved 'prompts' capability must fail with capability_not_granted.");

        await ExpectWorkspaceErrorAsync(
            () => pluginManager.CallPluginToolAsync(
                project.Id,
                reg.Id,
                "read_scoped_file",
                JsonSerializer.SerializeToElement(new { path = "notes.md" })),
            "capability_not_granted",
            "Calling read_scoped_file without approved 'project_read' capability must fail with capability_not_granted.");

        await ExpectWorkspaceErrorAsync(
            () => pluginManager.CallPluginToolAsync(
                project.Id,
                reg.Id,
                "inspect_note_header",
                JsonSerializer.SerializeToElement(new { path = "notes.md" })),
            "capability_not_granted",
            "Calling tool with requiredCapability='project_read' when unapproved must fail with capability_not_granted.");

        await ExpectWorkspaceErrorAsync(
            () => pluginManager.CallPluginToolAsync(unboundProject.Id, reg.Id, "draft_summary"),
            "plugin_not_enabled_for_project",
            "Calling plugin in project where it is not enabled must fail with plugin_not_enabled_for_project.");

        // Upgrade approved capabilities to all 4 requested capabilities -> restarts host cleanly with full capabilities
        var enabledFull = await pluginManager.EnablePluginInProjectAsync(
            projectId: project.Id,
            pluginId: reg.Id,
            approvedCapabilities: [PluginCapabilities.Tools, PluginCapabilities.Resources, PluginCapabilities.Prompts, PluginCapabilities.ProjectRead]);
        int hostPid2 = enabledFull.CurrentHostPid ?? 0;
        Require(hostPid2 > 0 && ConnectorProcessContainment.IsOsProcessAlive(hostPid2),
            "Expected live isolated host after capability set update.");
        if (hostPid2 != hostPid1)
        {
            await AssertPidExitedAsync(hostPid1, TimeSpan.FromSeconds(3));
        }

        var scopedReadOut = await pluginManager.CallPluginToolAsync(
            project.Id,
            reg.Id,
            "read_scoped_file",
            JsonSerializer.SerializeToElement(new { path = "notes.md" }));
        Require(scopedReadOut.GetCombinedText().Contains("Scoped Project Notes", StringComparison.Ordinal),
            "Scoped project_read tool did not read in-scope project file.");

        // Out-of-scope path traversal inside isolated plugin host is blocked by ScopedFileExplorer
        await ExpectWorkspaceErrorAsync(
            () => pluginManager.CallPluginToolAsync(
                project.Id,
                reg.Id,
                "read_scoped_file",
                JsonSerializer.SerializeToElement(new { path = "../outside-secret.txt" })),
            "outside_workspace_scope",
            "Plugin host read_scoped_file must block '../outside-secret.txt' with outside_workspace_scope.");

        var promptOut = await pluginManager.GetPluginPromptAsync(
            project.Id,
            reg.Id,
            "executive_digest",
            new Dictionary<string, string> { ["subject"] = "M7 Architecture" });
        Require(promptOut.Messages.Count == 1 &&
                promptOut.Messages[0].Text.Contains("M7 Architecture", StringComparison.Ordinal),
            "GetPluginPromptAsync did not render template after granting 'prompts'.");

        // Cooperative per-request cancellation inside isolated plugin host
        using (var pluginCancelCts = new CancellationTokenSource(100))
        {
            bool caughtPluginCancel = false;
            try
            {
                _ = await pluginManager.CallPluginToolAsync(
                    project.Id,
                    reg.Id,
                    "slow_plugin_op",
                    JsonSerializer.SerializeToElement(new { delayMs = 15_000 }),
                    cancellationToken: pluginCancelCts.Token);
            }
            catch (OperationCanceledException)
            {
                caughtPluginCancel = true;
            }
            Require(caughtPluginCancel, "Cancelling slow_plugin_op must throw OperationCanceledException.");
        }
        Require(ConnectorProcessContainment.IsOsProcessAlive(hostPid2),
            "Cooperative cancellation of a single plugin request must keep isolated plugin host alive.");

        // Deliberate CrashPluginHostAsync (crash_exit) -> status == "faulted", last_error_code == "plugin_host_crashed"
        await ExpectWorkspaceErrorAsync(
            () => pluginManager.CrashPluginHostAsync(reg.Id, faultKind: "crash_exit", exitCode: 137),
            "plugin_host_crashed",
            "CrashPluginHostAsync(crash_exit) must surface plugin_host_crashed without crashing parent process.");
        await AssertPidExitedAsync(hostPid2, TimeSpan.FromSeconds(3));

        var faultedReg = store.RequirePluginRegistration(reg.Id);
        Require(faultedReg.Status == PluginStatus.Faulted &&
                faultedReg.LastErrorCode == "plugin_host_crashed" &&
                faultedReg.LastHostPid is null &&
                !pluginManager.IsHostRunning(reg.Id) &&
                pluginManager.GetCurrentHostPid(reg.Id) is null,
            $"Expected plugin registration status=='faulted' and last_error_code=='plugin_host_crashed', got {faultedReg.Status} ({faultedReg.LastErrorCode}).");

        await ExpectWorkspaceErrorAsync(
            () => pluginManager.CallPluginToolAsync(project.Id, reg.Id, "draft_summary"),
            "plugin_host_crashed",
            "Invoking a crashed plugin before re-enabling must fail cleanly with plugin_host_crashed.");

        // Re-enable after crash -> spawns healthy new host PID, then also verify corrupt_stdout containment
        var reEnabled1 = await pluginManager.EnablePluginInProjectAsync(project.Id, reg.Id);
        int hostPid3 = reEnabled1.CurrentHostPid ?? 0;
        Require(reEnabled1.IsHostRunning && hostPid3 > 0 && ConnectorProcessContainment.IsOsProcessAlive(hostPid3),
            "Re-enabling faulted plugin did not spawn a healthy new isolated host process.");

        await ExpectWorkspaceErrorAsync(
            () => pluginManager.CrashPluginHostAsync(reg.Id, faultKind: "corrupt_stdout"),
            "plugin_host_crashed",
            "CrashPluginHostAsync(corrupt_stdout) must kill corrupt host and surface plugin_host_crashed.");
        await AssertPidExitedAsync(hostPid3, TimeSpan.FromSeconds(3));
        Require(store.RequirePluginRegistration(reg.Id) is { Status: PluginStatus.Faulted, LastErrorCode: "plugin_host_crashed" },
            "corrupt_stdout did not mark plugin status=='faulted' with plugin_host_crashed.");

        // Re-enable once more and verify DisablePluginAsync deterministically terminates the OS process!
        var reEnabled2 = await pluginManager.EnablePluginInProjectAsync(project.Id, reg.Id);
        int hostPid4 = reEnabled2.CurrentHostPid ?? 0;
        Require(hostPid4 > 0 && ConnectorProcessContainment.IsOsProcessAlive(hostPid4),
            "Expected live hostPid4 before DisablePluginAsync check.");

        var disabledSnap = await pluginManager.DisablePluginAsync(reg.Id, project.Id);
        Require(!disabledSnap.IsHostRunning &&
                disabledSnap.CurrentHostPid is null &&
                disabledSnap.Registration.Status == PluginStatus.Disabled &&
                disabledSnap.Registration.LastHostPid is null &&
                !ConnectorProcessContainment.IsOsProcessAlive(hostPid4),
            $"DisablePluginAsync must deterministically stop isolated host OS process (pid={hostPid4} alive={ConnectorProcessContainment.IsOsProcessAlive(hostPid4)}).");
    }

    // ==================== 4. Pilot Cloud-File Connector (m7-oauth, m7-read, m7-write, m7-accept) ====================

    private static async Task CheckPilotCloudFileConnectorAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        Directory.CreateDirectory(profileDir);

        await using var cloudServer = new PilotCloudLoopbackServer(seedDefaultFiles: true);
        using var store = new WorkspaceStore(profileDir);
        var secretStore = new InMemoryConnectorSecretStore();
        using var cloudClient = new PilotCloudFileConnectorClient(store, secretStore);

        // Use a rootless project (RootPath == null) to prove end-to-end cloud read + Work-governed write-back works without local folders!
        var rootlessProject = store.CreateProject("Cloud Workspace Rootless", rootPath: null);
        var otherProject = store.CreateProject("Other Unbound Project", rootPath: null);
        Require(rootlessProject.RootPath is null, "Expected RootPath == null on Cloud Workspace Rootless.");

        // Cross-origin OAuth endpoint guard on SaveCloudConnector
        ExpectWorkspaceError(
            () => _ = store.SaveCloudConnector(
                id: "bad-origin-conn",
                displayName: "Bad Origin",
                endpointBaseUrl: cloudServer.BaseUrl,
                authorizationEndpoint: "http://evil-auth.example.com/oauth/authorize"),
            "origin_mismatch",
            "SaveCloudConnector must reject cross-origin OAuth authorizationEndpoint.");

        var connector = store.SaveCloudConnector(
            id: "pilot-cloud-main",
            displayName: "Pilot Cloud Files",
            endpointBaseUrl: cloudServer.BaseUrl,
            authorizationEndpoint: cloudServer.AuthorizationEndpoint,
            tokenEndpoint: cloudServer.TokenEndpoint,
            revocationEndpoint: cloudServer.RevocationEndpoint,
            clientId: "kittex-desktop-m7-checks");
        store.SetProjectConnectorBinding(rootlessProject.Id, connector.Id, isEnabled: true);

        // 4A. OAuth 2.0 + PKCE S256 initial read-only consent & CSRF state mismatch rejection (m7-oauth)
        var csrfSession = cloudClient.BeginConsentFlow(connector.Id, [PilotCloudScopes.FilesRead]);
        Require(csrfSession.RequestedScopes.SequenceEqual([PilotCloudScopes.FilesRead]) &&
                csrfSession.AuthorizationUrl.Contains("code_challenge_method=S256", StringComparison.Ordinal),
            "BeginConsentFlow did not default to files.read with PKCE S256.");

        string expectedPkceChallenge = ConnectorSecretCodec.ToBase64Url(
            SHA256.HashData(Encoding.ASCII.GetBytes(csrfSession.CodeVerifier)));
        Require(csrfSession.CodeChallenge == expectedPkceChallenge,
            "PendingOAuthSession PKCE S256 CodeChallenge did not match SHA256(ASCII(CodeVerifier)).");

        var (csrfCode, _) = await cloudServer.ApproveConsentOverHttpAsync(csrfSession.AuthorizationUrl);
        await ExpectWorkspaceErrorAsync(
            () => cloudClient.CompleteConsentFlowAsync(csrfSession.SessionId, csrfCode, returnedState: "tampered_csrf_state"),
            "oauth_state_mismatch",
            "CompleteConsentFlowAsync must reject mismatched OAuth state with oauth_state_mismatch.");
        Require(!secretStore.HasSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(connector.Id)),
            "Failed OAuth state check must not store credentials in vault.");

        // Valid initial read-only consent (files.read)
        var readSession = cloudClient.BeginConsentFlow(connector.Id, [PilotCloudScopes.FilesRead]);
        var (readCode, readState) = await cloudServer.ApproveConsentOverHttpAsync(
            readSession.AuthorizationUrl,
            accountLabel: "alex.pilot@example.com");
        var activeReadOnly = await cloudClient.CompleteConsentFlowAsync(readSession.SessionId, readCode, readState);
        Require(activeReadOnly.LifecycleState == CloudConnectorLifecycleState.Active &&
                activeReadOnly.GrantedScopes.SequenceEqual([PilotCloudScopes.FilesRead]) &&
                activeReadOnly.AccountLabel == "alex.pilot@example.com" &&
                activeReadOnly.CredentialRevision == 1,
            "CompleteConsentFlowAsync did not activate read-only pilot cloud connector.");

        // Cross-origin redirect during API call is blocked by OriginCredentialGuard
        cloudServer.InjectRedirectNextRequest("http://evil.example.com/v1/files");
        await ExpectWorkspaceErrorAsync(
            () => cloudClient.ListCloudFilesAsync(rootlessProject.Id, connector.Id),
            "origin_mismatch",
            "PilotCloudFileConnectorClient must reject cross-origin API redirects with origin_mismatch.");

        // 4B. Listing & Cited Cloud-File Reads (m7-read)
        var listedFiles = await cloudClient.ListCloudFilesAsync(rootlessProject.Id, connector.Id);
        Require(listedFiles.Count >= 2 &&
                listedFiles.Any(f => f.FileId == "file_product_roadmap" && f.RevisionId == "etag-v1") &&
                listedFiles.Any(f => f.FileId == "file_budget_notes"),
            "ListCloudFilesAsync did not return seeded cloud files.");

        await ExpectWorkspaceErrorAsync(
            () => cloudClient.ReadCloudFileAndCiteAsync(otherProject.Id, connector.Id, "file_product_roadmap"),
            "connector_not_enabled_for_project",
            "Reading cloud file from unbound project must fail with connector_not_enabled_for_project.");

        var readRes = await cloudClient.ReadCloudFileAndCiteAsync(
            projectId: rootlessProject.Id,
            connectorId: connector.Id,
            fileId: "file_product_roadmap",
            threadId: "thread-cloud-m7");
        string baselineRoadmapText = Utf8NoBom.GetString(readRes.ContentBytes);
        Require(baselineRoadmapText.Contains("# Product Roadmap Q4", StringComparison.Ordinal) &&
                readRes.File.RevisionId == "etag-v1",
            "ReadCloudFileAndCiteAsync did not return expected cloud file content and ETag revision.");
        Require(readRes.Citation.SourceKind == ExternalCitationSourceKind.CloudConnector &&
                readRes.Citation.ResourceUri == $"cloud://{connector.Id}/files/file_product_roadmap" &&
                readRes.Citation.RemoteItemId == "file_product_roadmap" &&
                readRes.Citation.RemoteRevisionId == "etag-v1" &&
                readRes.Citation.ProviderLabel == "Pilot Cloud Files" &&
                readRes.Citation.Title == "Product Roadmap Q4.md" &&
                readRes.Citation.CachedBlobRelPath.StartsWith("connector-blobs/", StringComparison.Ordinal) &&
                store.ReadExternalCitationBytes(readRes.Citation.Id).AsSpan().SequenceEqual(readRes.ContentBytes),
            "ReadCloudFileAndCiteAsync did not persist complete ExternalCitationRecord and content-addressed blob.");

        // 4C. Incremental Scope Expansion (ConnectorScopeConsentRequiredException) & Non-Destructive Cancel (m7-oauth)
        ConnectorScopeConsentRequiredException? scopeEx = null;
        try
        {
            _ = await cloudClient.StageOrWriteBackTextAsync(
                projectId: rootlessProject.Id,
                connectorId: connector.Id,
                fileId: "file_product_roadmap",
                baseRevisionId: "etag-v1",
                proposedText: "# Updated Roadmap\nNeeds write scope.",
                citationId: readRes.Citation.Id,
                approveImmediately: true);
        }
        catch (ConnectorScopeConsentRequiredException ex)
        {
            scopeEx = ex;
        }

        Require(scopeEx is not null &&
                scopeEx.ErrorCode == "scope_consent_required" &&
                scopeEx.ConnectorId == connector.Id &&
                scopeEx.CurrentScopes.SequenceEqual([PilotCloudScopes.FilesRead]) &&
                scopeEx.RequiredScopes.SequenceEqual([PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]) &&
                scopeEx.MissingScopes.SequenceEqual([PilotCloudScopes.FilesWrite]),
            "Write-back with read-only scope must throw ConnectorScopeConsentRequiredException(MissingScopes=['files.write']).");

        // Starting & cancelling incremental consent MUST preserve existing active files.read access!
        var cancelledUpgradeSession = cloudClient.BeginConsentFlow(connector.Id, [PilotCloudScopes.FilesWrite]);
        Require(cancelledUpgradeSession.RequestedScopes.SequenceEqual([PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]),
            "Incremental BeginConsentFlow must request merged ['files.read', 'files.write'] scopes.");
        Require(store.RequireCloudConnector(connector.Id).LifecycleState == CloudConnectorLifecycleState.Active,
            "Connector must remain Active while incremental scope upgrade session is pending.");

        var afterCancelConnector = cloudClient.CancelConsentFlow(cancelledUpgradeSession.SessionId);
        Require(afterCancelConnector.LifecycleState == CloudConnectorLifecycleState.Active &&
                afterCancelConnector.GrantedScopes.SequenceEqual([PilotCloudScopes.FilesRead]),
            "Cancelling incremental scope consent broke existing Active files.read state.");

        var readStillWorks = await cloudClient.ReadCloudFileAndCiteAsync(
            rootlessProject.Id,
            connector.Id,
            "file_budget_notes");
        Require(readStillWorks.TextPreview.Contains("Engineering Budget Notes", StringComparison.Ordinal),
            "Existing files.read access failed after cancelling incremental write-scope consent.");

        // Complete expanded ["files.read", "files.write"] consent
        var writeUpgradeSession = cloudClient.BeginConsentFlow(connector.Id, [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]);
        var (writeCode, writeState) = await cloudServer.ApproveConsentOverHttpAsync(
            writeUpgradeSession.AuthorizationUrl,
            accountLabel: "alex.pilot@example.com");
        var upgradedConnector = await cloudClient.CompleteConsentFlowAsync(
            writeUpgradeSession.SessionId,
            writeCode,
            writeState);
        Require(upgradedConnector.LifecycleState == CloudConnectorLifecycleState.Active &&
                upgradedConnector.GrantedScopes.SequenceEqual([PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]) &&
                upgradedConnector.CredentialRevision == 2,
            "Expanded OAuth consent did not grant ['files.read', 'files.write'] and increment CredentialRevision.");

        // 4D. Work Approval Gating, Denial Zero-Write, and Clean 200 OK Approved Write-Back (m7-write)
        // Without approval under default AskBeforeEditsAndCommands -> stages awaiting_approval and performs zero remote writes
        var awaitingResult = await cloudClient.StageOrWriteBackTextAsync(
            projectId: rootlessProject.Id,
            connectorId: connector.Id,
            fileId: "file_product_roadmap",
            baseRevisionId: "etag-v1",
            proposedText: "# Staged Pending Approval\n",
            citationId: readRes.Citation.Id,
            approveImmediately: false);
        Require(awaitingResult.Status == "awaiting_approval" &&
                awaitingResult.Record.Status == ConnectorWritebackStatus.AwaitingApproval &&
                awaitingResult.PendingApproval is not null &&
                awaitingResult.PendingApproval.RequestIdKey == $"cloud_write:{awaitingResult.Record.Id}",
            "Unapproved cloud write-back must stage as awaiting_approval with cloud_write:<id> WorkApprovalRecord.");
        Require(cloudServer.InspectServerFile("file_product_roadmap").Summary.RevisionId == "etag-v1",
            "Staging awaiting_approval write-back must not mutate remote cloud file.");

        // Explicit Work denial -> marks denied and performs zero remote writes
        var deniedResult = await cloudClient.StageOrWriteBackTextAsync(
            projectId: rootlessProject.Id,
            connectorId: connector.Id,
            fileId: "file_product_roadmap",
            baseRevisionId: "etag-v1",
            proposedText: "# Denied Content Should Never Land Remotely\n",
            citationId: readRes.Citation.Id,
            approvalDecision: "deny");
        Require(deniedResult.Status == "denied" &&
                deniedResult.Record.Status == ConnectorWritebackStatus.Denied,
            "Denied write-back must record ConnectorWritebackStatus.Denied.");
        var (stillV1Summary, stillV1Text) = cloudServer.InspectServerFile("file_product_roadmap");
        Require(stillV1Summary.RevisionId == "etag-v1" && stillV1Text == baselineRoadmapText,
            "Denied write-back must perform zero remote writes.");
        Require(store.GetWorkStep(deniedResult.Record.StepId!)?.Status == WorkStepStatus.Denied,
            "Denied write-back must transition WorkStep to Denied.");

        // Clean 200 OK approved write-back:
        // First verify resuming & committing the staged awaiting_approval record via CommitApprovedWritebackAsync,
        // and also verify StageOrWriteBackTextAsync(approveImmediately: true) on file_budget_notes!
        const string approvedV2Text = "# Product Roadmap Q4 (Approved Revision v2)\n\n- Completed MCP + isolated PluginHost + OAuth PKCE write-back.\n";
        var stagedV2 = await cloudClient.StageOrWriteBackTextAsync(
            projectId: rootlessProject.Id,
            connectorId: connector.Id,
            fileId: "file_product_roadmap",
            baseRevisionId: "etag-v1",
            proposedText: approvedV2Text,
            citationId: readRes.Citation.Id,
            approveImmediately: false);
        Require(stagedV2.Status == "awaiting_approval" && stagedV2.PendingApproval is not null,
            "Expected stagedV2 to pause at awaiting_approval.");
        _ = store.ResolveConnectorWorkApproval(stagedV2.PendingApproval!.Id, CodexApprovalDecision.Accept);
        var stagedStep = store.RequireWorkStep(stagedV2.Record.StepId!);
        var explicitWbGrant = store.RecordConnectorWorkGrant(
            projectId: rootlessProject.Id,
            capability: WorkCapability.Write,
            scopeKind: WorkGrantScopeKind.Once,
            decision: WorkGrantDecision.Allow,
            virtualScopePath: store.GetCloudWriteGrantPath(rootlessProject.Id, connector.Id, "file_product_roadmap"),
            operationId: stagedStep.OperationId,
            taskId: stagedV2.Record.TaskId,
            stepId: stagedStep.Id,
            reason: "Approve stagedV2 cloud write-back");

        var committedResult = await cloudClient.CommitApprovedWritebackAsync(stagedV2.Record.Id, explicitWbGrant.Id);
        Require(committedResult.Status == "committed" &&
                !committedResult.ConflictDetected &&
                committedResult.Record.Status == ConnectorWritebackStatus.Committed &&
                committedResult.Record.ResultingRevisionId == "etag-v2" &&
                committedResult.UpdatedCitation is { RemoteRevisionId: "etag-v2" },
            $"Clean approved write-back did not commit as etag-v2 (status={committedResult.Status}, rev={committedResult.Record.ResultingRevisionId}).");

        var (remoteAfterV2, remoteAfterV2Text) = cloudServer.InspectServerFile("file_product_roadmap");
        Require(remoteAfterV2.RevisionId == "etag-v2" && remoteAfterV2Text == approvedV2Text,
            "Remote server file did not update to approved v2 content.");
        Require(Utf8NoBom.GetString(store.ReadExternalCitationBytes(readRes.Citation.Id)) == approvedV2Text,
            "ExternalCitation cached snapshot was not updated after clean write-back.");

        var directBudgetCommit = await cloudClient.StageOrWriteBackTextAsync(
            projectId: rootlessProject.Id,
            connectorId: connector.Id,
            fileId: "file_budget_notes",
            baseRevisionId: "etag-v1",
            proposedText: "Engineering Budget Notes (v2): Expanded write scope verified.",
            citationId: readStillWorks.Citation.Id,
            approveImmediately: true);
        Require(directBudgetCommit.Status == "committed" &&
                directBudgetCommit.Record.ResultingRevisionId == "etag-v2",
            "Direct approveImmediately write-back on file_budget_notes did not commit.");

        // 4E. 409 Conflict Concurrent Remote Edit -> Preserves BOTH Remote Latest AND Local Proposed Revision!
        const string concurrentRemoteV3Text = "# Product Roadmap Q4 (Remote Teammate Edit v3)\n\n- Remote teammate added security sign-off checklist.\n";
        const string localProposedConflictingText = "# Product Roadmap Q4 (Local Proposed Edit Against Stale v2)\n\n- Local author drafted release notes.\n";

        var simulatedRemoteV3 = cloudServer.SimulateExternalRemoteEdit("file_product_roadmap", concurrentRemoteV3Text);
        Require(simulatedRemoteV3.RevisionId == "etag-v3", $"Expected simulated remote revision etag-v3, got {simulatedRemoteV3.RevisionId}.");

        var conflictResult = await cloudClient.StageOrWriteBackTextAsync(
            projectId: rootlessProject.Id,
            connectorId: connector.Id,
            fileId: "file_product_roadmap",
            baseRevisionId: "etag-v2", // Stale base revision! Remote is already etag-v3!
            proposedText: localProposedConflictingText,
            citationId: readRes.Citation.Id,
            approveImmediately: true);

        Require(conflictResult.Status == "conflict_preserved" &&
                conflictResult.ConflictDetected &&
                conflictResult.RemoteVersionPreserved &&
                conflictResult.LocalVersionPreserved &&
                conflictResult.Record.Status == ConnectorWritebackStatus.ConflictPreserved,
            $"409 Conflict write-back did not return conflict_preserved (status={conflictResult.Status}).");

        // 1) Primary remote file MUST remain completely untouched at etag-v3!
        var (remotePrimaryAfterConflict, remotePrimaryTextAfterConflict) = cloudServer.InspectServerFile("file_product_roadmap");
        Require(remotePrimaryAfterConflict.RevisionId == "etag-v3" &&
                remotePrimaryTextAfterConflict == concurrentRemoteV3Text,
            "409 Conflict write-back overwrote or mutated the primary remote file!");

        // 2) Non-overwriting remote conflict copy created via POST /v1/files
        Require(!string.IsNullOrWhiteSpace(conflictResult.Record.ConflictCopyUri) &&
                conflictResult.Record.ConflictCopyUri!.StartsWith($"cloud://{connector.Id}/files/", StringComparison.Ordinal),
            $"Expected non-overwriting remote ConflictCopyUri, got '{conflictResult.Record.ConflictCopyUri}'.");
        var allRemoteFiles = cloudServer.InspectAllServerFiles();
        var remoteConflictCopy = allRemoteFiles.FirstOrDefault(f =>
            f.Name.Contains("Product Roadmap Q4 (conflict copy).md", StringComparison.Ordinal));
        Require(remoteConflictCopy is not null,
            "Loopback cloud server did not receive non-overwriting 'Product Roadmap Q4 (conflict copy).md' file.");
        Require(cloudServer.InspectServerFile(remoteConflictCopy!.FileId).ContentText == localProposedConflictingText,
            "Remote conflict copy did not preserve exact local proposed text.");

        // 3) Both snapshots preserved in local connector-blobs/ with unified diff & updated citation
        Require(conflictResult.Record.ConflictRemoteRevisionId == "etag-v3" &&
                !string.IsNullOrWhiteSpace(conflictResult.Record.ConflictRemoteBlobRelPath) &&
                Utf8NoBom.GetString(store.ReadConnectorBlobBytes(conflictResult.Record.ConflictRemoteBlobRelPath!)) == concurrentRemoteV3Text &&
                Utf8NoBom.GetString(store.ReadConnectorBlobBytes(conflictResult.Record.ProposedBlobRelPath)) == localProposedConflictingText,
            "Local connector-blobs/ did not preserve both untouched remote v3 bytes and local proposed bytes.");
        Require(conflictResult.Record.DiffText.Contains("@@", StringComparison.Ordinal) &&
                conflictResult.Record.DiffText.Contains("Remote teammate added security sign-off checklist.", StringComparison.Ordinal) &&
                conflictResult.Record.DiffText.Contains("Local author drafted release notes.", StringComparison.Ordinal),
            "Conflict writeback record DiffText did not capture diff between remote latest and local proposed version.");
        Require(conflictResult.UpdatedCitation is { RemoteRevisionId: "etag-v3" },
            "UpdatedCitation after conflict should track untouched remote truth (etag-v3).");

        // 4) Local 2-revision ArtifactRecord (v1 = remote latest, v2 = local proposed) linked via conflict_artifact_id
        Require(conflictResult.ConflictArtifact is not null &&
                conflictResult.Record.ConflictArtifactId == conflictResult.ConflictArtifact.Id &&
                conflictResult.ConflictArtifact.CurrentRevisionNumber == 2,
            "Conflict preservation did not create a 2-revision local ArtifactRecord.");
        var conflictRevs = store.ListArtifactRevisions(conflictResult.ConflictArtifact!.Id);
        Require(conflictRevs.Count == 2 &&
                conflictRevs[0].RevisionNumber == 1 &&
                conflictRevs[0].ChangeSummary.Contains("Remote latest (etag-v3)", StringComparison.Ordinal) &&
                conflictRevs[1].RevisionNumber == 2 &&
                conflictRevs[1].ChangeSummary.Contains("conflict-preserved revision", StringComparison.Ordinal),
            "Conflict ArtifactRecord revisions did not match expected v1 (Remote latest) and v2 (local proposed) metadata.");
        Require(Utf8NoBom.GetString(store.ReadArtifactRevisionBytes(conflictResult.ConflictArtifact.Id, 1)) == concurrentRemoteV3Text &&
                Utf8NoBom.GetString(store.ReadArtifactRevisionBytes(conflictResult.ConflictArtifact.Id, 2)) == localProposedConflictingText,
            "Conflict ArtifactRecord v1/v2 bytes did not match untouched remote latest and local proposed versions.");

        // 4F. Deliberate Cloud Server Crash Resilience & Explicit Disconnect Vault Revocation (m7-accept)
        cloudServer.InjectCrashNextRequest(statusCode: 503, dropConnection: false);
        await ExpectWorkspaceErrorAsync(
            () => cloudClient.ListCloudFilesAsync(rootlessProject.Id, connector.Id),
            "connector_transport_error",
            "HTTP 503 crash on cloud server must fail cleanly with connector_transport_error.");
        Require(store.RequireCloudConnector(connector.Id).LifecycleState == CloudConnectorLifecycleState.Faulted,
            "HTTP 503 fault must transition cloud connector LifecycleState to Faulted.");

        // Hard TCP listener termination (simulating remote server process crash) also fails cleanly with connector_transport_error
        var deadCloudServer = new PilotCloudLoopbackServer();
        var deadConnector = store.SaveCloudConnector(
            id: "pilot-cloud-dead-tcp",
            displayName: "Pilot Dead TCP Cloud",
            endpointBaseUrl: deadCloudServer.BaseUrl,
            authorizationEndpoint: deadCloudServer.AuthorizationEndpoint,
            tokenEndpoint: deadCloudServer.TokenEndpoint,
            revocationEndpoint: deadCloudServer.RevocationEndpoint,
            clientId: "kittex-dead-tcp-client");
        store.SetProjectConnectorBinding(rootlessProject.Id, deadConnector.Id, true);
        var deadSession = cloudClient.BeginConsentFlow(deadConnector.Id, [PilotCloudScopes.FilesRead]);
        var (deadCode, deadState) = await deadCloudServer.ApproveConsentOverHttpAsync(deadSession.AuthorizationUrl);
        _ = await cloudClient.CompleteConsentFlowAsync(deadSession.SessionId, deadCode, deadState);
        await deadCloudServer.StopAsync();
        await ExpectWorkspaceErrorAsync(
            () => cloudClient.ListCloudFilesAsync(rootlessProject.Id, deadConnector.Id),
            "connector_transport_error",
            "Terminated TCP cloud server must fail cleanly with connector_transport_error.");
        Require(store.RequireCloudConnector(deadConnector.Id).LifecycleState == CloudConnectorLifecycleState.Faulted,
            "Terminated TCP cloud server must transition cloud connector LifecycleState to Faulted.");

        // Explicit disconnect revokes token on server, wipes local vault secret, clears scopes, and blocks subsequent calls
        string oauthKeyId = ConnectorSecretCodec.GetConnectorOAuthKeyId(connector.Id);
        Require(secretStore.HasSecret(oauthKeyId), "Expected OAuth bundle in vault prior to disconnect.");
        long credRevBefore = store.RequireCloudConnector(connector.Id).CredentialRevision;

        var revokedConnector = await cloudClient.DisconnectConnectorAsync(connector.Id, markRevoked: true);
        Require(revokedConnector.LifecycleState == CloudConnectorLifecycleState.Revoked &&
                revokedConnector.GrantedScopes.Count == 0 &&
                revokedConnector.AccountLabel is null &&
                revokedConnector.CredentialRevision == credRevBefore + 1,
            "DisconnectConnectorAsync did not reset scopes/account, increment CredentialRevision, and set Revoked state.");
        Require(!secretStore.HasSecret(oauthKeyId) && secretStore.ReadSecret(oauthKeyId) is null,
            "DisconnectConnectorAsync must remove OAuth bundle from IConnectorSecretStore.");
        Require(cloudServer.RevocationCount >= 1,
            "DisconnectConnectorAsync did not invoke remote /oauth/revoke endpoint.");

        await ExpectWorkspaceErrorAsync(
            () => cloudClient.ListCloudFilesAsync(rootlessProject.Id, connector.Id),
            "connector_disconnected",
            "ListCloudFilesAsync after disconnect must fail with connector_disconnected.");
        await ExpectWorkspaceErrorAsync(
            () => cloudClient.ReadCloudFileAndCiteAsync(rootlessProject.Id, connector.Id, "file_product_roadmap"),
            "connector_disconnected",
            "ReadCloudFileAndCiteAsync after disconnect must fail with connector_disconnected.");
        await ExpectWorkspaceErrorAsync(
            () => cloudClient.StageOrWriteBackTextAsync(
                rootlessProject.Id,
                connector.Id,
                "file_product_roadmap",
                "etag-v3",
                "should fail",
                approveImmediately: true),
            "connector_disconnected",
            "StageOrWriteBackTextAsync after disconnect must fail with connector_disconnected.");
    }

    // ==================== 5. ConnectorRuntimeManager, OutboundContextAssembler & Work Agent Integration ====================

    private static async Task CheckRuntimeManagerOutboundContextAndWorkAgentsAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string rootedWsDir = Path.Combine(sandbox, "rooted-ws");
        string manifestsDir = Path.Combine(sandbox, "manifests");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(rootedWsDir);
        Directory.CreateDirectory(manifestsDir);

        File.WriteAllText(Path.Combine(rootedWsDir, "README.md"), "# Rooted Project\n", Utf8NoBom);

        string stdioTracePath = Path.Combine(sandbox, "runtime-stdio.trace.jsonl");
        const string httpBearer = "runtime-http-bearer-token-9911";

        await using var httpMcpServer = new LoopbackMcpHttpServer(
            expectedBearerToken: httpBearer,
            respondWithSse: true);
        await using var cloudServer = new PilotCloudLoopbackServer(seedDefaultFiles: true);

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        await using var coordinator = new WorkCoordinator(store);
        var secretStore = new InMemoryConnectorSecretStore();
        await using var runtime = new ConnectorRuntimeManager(store, secretStore, coordinator);

        var projectRootlessA = store.CreateProject("Project A (Rootless Enabled)", rootPath: null, instructions: "PROJECT_A_INSTRUCTIONS");
        var projectDisabledB = store.CreateProject("Project B (Disabled)", rootPath: null, instructions: "PROJECT_B_INSTRUCTIONS");
        var projectRootedC = store.CreateProject("Project C (Rooted Dynamic Tools)", rootPath: rootedWsDir);

        // Configure & connect stdio MCP, Streamable HTTP MCP, isolated plugin, and pilot cloud connector in Project A & Project C (NOT Project B!)
        var (stdioExe, stdioArgs, _) = PluginHostExecutableResolver.ResolveMcpFixtureServerCommand(
            negotiateVersion: McpProtocolVersions.Latest,
            traceFilePath: stdioTracePath);

        var stdioSrv = runtime.SaveMcpServer(
            id: "rt-stdio",
            displayName: "Runtime Stdio MCP",
            transportKind: McpTransportKind.Stdio,
            command: stdioExe,
            arguments: stdioArgs,
            projectId: projectRootlessA.Id,
            enableInProject: true);
        store.SetProjectMcpBinding(projectRootedC.Id, stdioSrv.Id, isEnabled: true);
        _ = await runtime.ConnectMcpServerAsync(stdioSrv.Id);

        var httpSrv = runtime.SaveMcpServer(
            id: "rt-http",
            displayName: "Runtime HTTP MCP",
            transportKind: McpTransportKind.StreamableHttp,
            endpointUrl: httpMcpServer.EndpointUrl,
            bearerToken: httpBearer,
            projectId: projectRootlessA.Id,
            enableInProject: true);
        store.SetProjectMcpBinding(projectRootedC.Id, httpSrv.Id, isEnabled: true);
        _ = await runtime.ConnectMcpServerAsync(httpSrv.Id);

        string pluginManifestPath = Path.Combine(manifestsDir, "rt-plugin.json");
        File.WriteAllText(pluginManifestPath, """
            {
              "schemaVersion": "kittex.plugin.v1",
              "id": "kittex.rt-helper",
              "name": "Runtime Helper Plugin",
              "version": "1.0.0",
              "publisher": { "name": "Kittex QA", "domain": "qa.kittex.local", "verified": true },
              "requestedCapabilities": ["tools", "resources", "prompts"],
              "tools": [
                {
                  "name": "format_tag",
                  "description": "Formats a tag via isolated plugin host.",
                  "inputSchema": { "type": "object", "properties": { "tag": { "type": "string" } } },
                  "outputTemplate": "[PluginTag:{tag}]"
                }
              ],
              "resources": [
                {
                  "uri": "plugin://kittex.rt-helper/docs/handbook",
                  "name": "handbook",
                  "title": "Plugin Handbook",
                  "mimeType": "text/markdown",
                  "revision": "plug-rev-1",
                  "text": "# Plugin Handbook\nIsolated plugin resource text."
                }
              ]
            }
            """, Utf8NoBom);

        var (pluginReg, _) = runtime.RegisterPluginFromFile(pluginManifestPath);
        _ = await runtime.EnablePluginInProjectAsync(projectRootlessA.Id, pluginReg.Id);
        _ = await runtime.EnablePluginInProjectAsync(projectRootedC.Id, pluginReg.Id);

        var cloudConn = runtime.SaveCloudConnector(
            id: "rt-cloud",
            displayName: "Runtime Pilot Cloud",
            endpointBaseUrl: cloudServer.BaseUrl,
            authorizationEndpoint: cloudServer.AuthorizationEndpoint,
            tokenEndpoint: cloudServer.TokenEndpoint,
            revocationEndpoint: cloudServer.RevocationEndpoint,
            clientId: "kittex-rt-client",
            projectId: projectRootlessA.Id,
            enableInProject: true);
        store.SetProjectConnectorBinding(projectRootedC.Id, cloudConn.Id, isEnabled: true);

        // Verify cross-instance vault-backed OAuth PKCE continuation (BeginConnectorConsentFlow -> CompleteConnectorConsentFlowAsync)
        var oauthPending = runtime.BeginConnectorConsentFlow(
            cloudConn.Id,
            [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]);
        var (oauthCode, oauthState) = await cloudServer.ApproveConsentOverHttpAsync(oauthPending.AuthorizationUrl);
        await using (var secondProcessSimRuntime = new ConnectorRuntimeManager(store, secretStore))
        {
            var completedViaVault = await secondProcessSimRuntime.CompleteConnectorConsentFlowAsync(
                oauthPending.SessionId,
                oauthCode,
                oauthState);
            Require(completedViaVault.LifecycleState == CloudConnectorLifecycleState.Active &&
                    completedViaVault.GrantedScopes.SequenceEqual([PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]),
                "Vault-backed cross-process CompleteConnectorConsentFlowAsync did not activate cloud connector.");
        }

        // 5A. Project-Scoped Discovery & Fault Skipping (m7-discover)
        var catalogA = await runtime.DiscoverProjectCatalogAsync(projectRootlessA.Id);
        Require(catalogA.Tools.Any(t => t.SourceKind == "mcp_stdio" && t.ProviderId == stdioSrv.Id && t.Name == "echo_context") &&
                catalogA.Tools.Any(t => t.SourceKind == "mcp_http" && t.ProviderId == httpSrv.Id && t.Name == "analyze_notes") &&
                catalogA.Tools.Any(t => t.SourceKind == "plugin" && t.ProviderId == pluginReg.Id && t.Name == "format_tag"),
            "DiscoverProjectCatalogAsync(Project A) did not aggregate stdio MCP, HTTP MCP, and isolated plugin tools.");
        Require(catalogA.Resources.Count == 5 && catalogA.Prompts.Count >= 4,
            $"Unexpected Project A catalog counts: resources={catalogA.Resources.Count}, prompts={catalogA.Prompts.Count}.");

        var catalogB = await runtime.DiscoverProjectCatalogAsync(projectDisabledB.Id);
        Require(catalogB.Tools.Count == 0 && catalogB.Resources.Count == 0 && catalogB.Prompts.Count == 0,
            "Project B with zero enabled bindings must discover zero tools, resources, and prompts.");

        await ExpectWorkspaceErrorAsync(
            () => runtime.DiscoverProjectCatalogAsync(projectDisabledB.Id, serverIdFilter: stdioSrv.Id),
            "mcp_not_enabled_for_project",
            "Filtered discovery for server disabled in Project B must throw mcp_not_enabled_for_project.");

        // Disconnecting HTTP server skips it gracefully in project-wide discovery while failing targeted serverIdFilter discovery
        _ = await runtime.DisconnectMcpServerAsync(httpSrv.Id, markRevoked: false);
        var catalogWhileHttpDown = await runtime.DiscoverProjectCatalogAsync(projectRootlessA.Id);
        Require(catalogWhileHttpDown.Tools.Any(t => t.ProviderId == stdioSrv.Id) &&
                catalogWhileHttpDown.Tools.Any(t => t.ProviderId == pluginReg.Id) &&
                !catalogWhileHttpDown.Tools.Any(t => t.ProviderId == httpSrv.Id),
            "Project-wide discovery must remain responsive and skip disconnected MCP server.");
        await ExpectWorkspaceErrorAsync(
            () => runtime.DiscoverProjectCatalogAsync(projectRootlessA.Id, serverIdFilter: httpSrv.Id),
            "mcp_server_disconnected",
            "Filtered discovery for disconnected MCP server must throw mcp_server_disconnected.");

        // Restore HTTP MCP secret & reconnect for outbound + Work tests
        _ = runtime.SaveMcpServer(
            id: httpSrv.Id,
            displayName: httpSrv.DisplayName,
            transportKind: McpTransportKind.StreamableHttp,
            endpointUrl: httpMcpServer.EndpointUrl,
            bearerToken: httpBearer,
            projectId: projectRootlessA.Id,
            enableInProject: true);
        _ = await runtime.ConnectMcpServerAsync(httpSrv.Id);

        // 5B. OutboundContextAssembler Cross-Project Rejection & Private-Thread Isolation
        var citeStdioA = await runtime.ReadMcpResourceAndCiteAsync(
            projectRootlessA.Id,
            stdioSrv.Id,
            "mcp://stdio-fixture/docs/architecture-brief");
        var citeCloudA = (await runtime.ReadCloudFileAndCiteAsync(
            projectRootlessA.Id,
            cloudConn.Id,
            "file_product_roadmap")).Citation;

        var previewConn = chatStore.SaveConnection(new ChatConnection(
            Id: "conn-preview",
            DisplayName: "Preview Model",
            Model: "gpt-4.1",
            Provider: "openai"));
        var publicThreadA = chatStore.CreateThread();
        _ = store.BindThread(publicThreadA.Id, projectRootlessA.Id, isPrivate: false);
        var privateThreadA = chatStore.CreateThread();
        _ = store.BindThread(privateThreadA.Id, projectRootlessA.Id, isPrivate: true);
        var threadB = chatStore.CreateThread();
        _ = store.BindThread(threadB.Id, projectDisabledB.Id, isPrivate: false);
        var unboundThread = chatStore.CreateThread();

        // Cross-project & unbound-thread citation attachment MUST throw WorkspaceNotFoundException("resource_not_found")
        ExpectWorkspaceError(
            () => _ = OutboundContextAssembler.AssembleForThread(
                store,
                chatStore,
                threadB.Id,
                previewConn.Id,
                "Attempt cross-project citation read",
                explicitCitationIds: [citeStdioA.Id]),
            "resource_not_found",
            "Cross-project citationId in AssembleForThread must fail with resource_not_found.");

        ExpectWorkspaceError(
            () => _ = OutboundContextAssembler.AssembleForThread(
                store,
                chatStore,
                unboundThread.Id,
                previewConn.Id,
                "Attempt unbound thread citation read",
                explicitCitationIds: [citeCloudA.Id]),
            "resource_not_found",
            "Unbound thread citationId in AssembleForThread must fail with resource_not_found.");

        // Non-private thread includes ambient connector summaries + explicit citations
        var publicPreview = OutboundContextAssembler.AssembleForThread(
            store,
            chatStore,
            publicThreadA.Id,
            previewConn.Id,
            "Summarize cited resources",
            explicitCitationIds: [citeStdioA.Id, citeCloudA.Id]);
        Require(publicPreview.IncludedExternalResources is { Count: 2 } &&
                publicPreview.SerializedPayloadPreview.Contains("Runtime Stdio MCP", StringComparison.Ordinal) &&
                publicPreview.SerializedPayloadPreview.Contains("Runtime Pilot Cloud", StringComparison.Ordinal),
            "Public project thread preview did not include explicit external resources and ambient connectors.");

        // Private thread omits ambient project connectors with PrivateIsolationReason (itemKind == 'connector_context'),
        // while STILL including explicitly selected same-project citations!
        var privatePreview = OutboundContextAssembler.AssembleForThread(
            store,
            chatStore,
            privateThreadA.Id,
            previewConn.Id,
            "Private review of explicit citation",
            explicitCitationIds: [citeCloudA.Id]);
        Require(privatePreview.IsPrivateThread &&
                privatePreview.IncludedInstructions is null &&
                privatePreview.IncludedExternalResources is { Count: 1 } inclPriv &&
                inclPriv[0].Id == citeCloudA.Id,
            "Private thread preview must include explicitly selected same-project citation while omitting instructions.");
        Require(privatePreview.OmittedItems.Any(o =>
                    o.ItemKind == "connector_context" &&
                    o.Reason == OutboundContextAssembler.PrivateIsolationReason),
            "Private thread preview must record omitted connector_context items with PrivateIsolationReason.");

        // 5C. InvokeMcpToolThroughWorkAsync, InvokePluginToolThroughWorkAsync & WorkAgentRunner Policies on Rootless Project
        await using var runner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            connectorRuntime: runtime);

        // PlanFirst pauses at plan:<taskId>, then runs after plan approval
        var planFirstPause = await runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "echo_context",
            arguments: JsonSerializer.SerializeToElement(new { message = "plan-gated" }),
            policyOverride: WorkExecutionPolicy.PlanFirst);
        Require(planFirstPause.PausedForApproval &&
                planFirstPause.Status == "awaiting_approval" &&
                planFirstPause.PendingApproval is not null &&
                planFirstPause.PendingApproval.RequestIdKey == $"plan:{planFirstPause.TaskId}" &&
                WorkAgentRunner.FormatCliApprovalKind(planFirstPause.PendingApproval) == "plan",
            "PlanFirst MCP tool invocation did not pause with plan:<taskId> approval.");

        _ = runner.ResolveApprovalWithGrant(projectRootlessA.Id, planFirstPause.PendingApproval!.Id, "allow_once");
        var planFirstDone = await runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "echo_context",
            arguments: JsonSerializer.SerializeToElement(new { message = "plan-gated" }),
            taskId: planFirstPause.TaskId,
            stepId: planFirstPause.Step.Id,
            policyOverride: WorkExecutionPolicy.PlanFirst);
        Require(planFirstDone.Status == "completed" &&
                !planFirstDone.PausedForApproval &&
                (planFirstDone.ToolResult?.GetCombinedText() ?? "").Contains("plan-gated", StringComparison.Ordinal),
            "PlanFirst MCP tool step did not complete after plan approval.");

        // AskBeforeEditsAndCommands: allow_once single-use, deny block, and allow_project reuse
        var askTask = store.CreateWorkTask(projectRootlessA.Id, null, "Ask policy MCP task");
        var askPause1 = await runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "echo_context",
            arguments: JsonSerializer.SerializeToElement(new { message = "once-1" }),
            taskId: askTask.Id,
            policyOverride: WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(askPause1.PausedForApproval &&
                askPause1.PendingApproval is not null &&
                askPause1.PendingApproval.RequestIdKey.StartsWith($"mcp:{stdioSrv.Id}:echo_context:", StringComparison.Ordinal) &&
                WorkAgentRunner.FormatCliApprovalKind(askPause1.PendingApproval) == "mcp",
            "AskBeforeEditsAndCommands did not create mcp:<server>:<tool>:<op> approval.");

        var (_, normOnceDec, onceGrantId) = runner.ResolveApprovalWithGrant(
            projectRootlessA.Id,
            askPause1.PendingApproval!.Id,
            "allow_once");
        Require(normOnceDec == "allow_once" && !string.IsNullOrWhiteSpace(onceGrantId),
            "ResolveApprovalWithGrant(allow_once) did not record rootless Once grant.");

        var askDone1 = await runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "echo_context",
            arguments: JsonSerializer.SerializeToElement(new { message = "once-1" }),
            taskId: askTask.Id,
            stepId: askPause1.Step.Id,
            policyOverride: WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(askDone1.Status == "completed", "Step 1 did not complete with Once grant.");

        // Second step in same task MUST pause again because Once grant was consumed!
        var askPause2 = await runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "echo_context",
            arguments: JsonSerializer.SerializeToElement(new { message = "once-2-should-pause" }),
            taskId: askTask.Id,
            policyOverride: WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(askPause2.PausedForApproval && askPause2.PendingApproval is not null,
            "Second MCP tool call must pause again after single-use Once grant was consumed.");

        // Deny the second step via ResolveApprovalWithGrant("deny")
        _ = runner.ResolveApprovalWithGrant(projectRootlessA.Id, askPause2.PendingApproval!.Id, "deny");
        Require(store.RequireWorkStep(askPause2.Step.Id).Status == WorkStepStatus.Denied,
            "ResolveApprovalWithGrant('deny') did not mark MCP WorkStep as Denied.");

        // Third step: approve with allow_project -> fourth step executes immediately without pausing!
        var askPause3 = await runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "analyze_notes",
            arguments: JsonSerializer.SerializeToElement(new { topic = "project-grant-check" }),
            taskId: askTask.Id,
            policyOverride: WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(askPause3.PausedForApproval && askPause3.PendingApproval is not null,
            "Expected third step to pause before allow_project grant.");
        _ = runner.ResolveApprovalWithGrant(projectRootlessA.Id, askPause3.PendingApproval!.Id, "allow_project");

        var askDone3 = await runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "analyze_notes",
            arguments: JsonSerializer.SerializeToElement(new { topic = "project-grant-check" }),
            taskId: askTask.Id,
            stepId: askPause3.Step.Id,
            policyOverride: WorkExecutionPolicy.AskBeforeEditsAndCommands);
        var askDone4Immediate = await runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "echo_context",
            arguments: JsonSerializer.SerializeToElement(new { message = "reused-project-grant" }),
            taskId: askTask.Id,
            policyOverride: WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(askDone3.Status == "completed" &&
                askDone4Immediate.Status == "completed" &&
                !askDone4Immediate.PausedForApproval,
            "allow_project grant did not allow subsequent MCP tool calls without re-prompting.");

        // Plugin tool invocation through Work permissions
        var pluginExec = await runtime.InvokePluginToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            pluginId: pluginReg.Id,
            toolName: "format_tag",
            arguments: JsonSerializer.SerializeToElement(new { tag = "M7Ready" }),
            policyOverride: WorkExecutionPolicy.AutoWithinProjectScope);
        Require(pluginExec.Status == "completed" &&
                (pluginExec.ToolResult?.GetCombinedText() ?? "").Contains("[PluginTag:M7Ready]", StringComparison.Ordinal),
            "InvokePluginToolThroughWorkAsync did not execute isolated plugin tool.");

        // 5D. Task Cancellation via CancelTaskOperationsAsync AND WorkCoordinator.CancelTaskAsync (m7-invoke)
        var cancelTask1 = store.CreateWorkTask(projectRootlessA.Id, null, "Cancel via Runtime");
        string? cancelRpcId1 = null;
        Task<ConnectorToolExecutionResult> slowTask1 = runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "slow_cancellable_op",
            arguments: JsonSerializer.SerializeToElement(new { delayMs = 20_000, label = "rt-cancel-1" }),
            taskId: cancelTask1.Id,
            policyOverride: WorkExecutionPolicy.AutoWithinProjectScope,
            onRequestIdAssigned: id => cancelRpcId1 = id);

        await WaitForConditionAsync(
            () => !string.IsNullOrWhiteSpace(cancelRpcId1) &&
                  File.Exists(stdioTracePath) &&
                  ReadSharedTextBestEffort(stdioTracePath).Contains(cancelRpcId1!, StringComparison.Ordinal),
            TimeSpan.FromSeconds(3),
            "Timed out waiting for rt-cancel-1 tool_started in stdio trace.");

        await runtime.CancelTaskOperationsAsync(cancelTask1.Id);
        bool caughtCancel1 = false;
        try
        {
            _ = await slowTask1;
        }
        catch (OperationCanceledException)
        {
            caughtCancel1 = true;
        }
        Require(caughtCancel1, "CancelTaskOperationsAsync must cancel in-flight InvokeMcpToolThroughWorkAsync with OperationCanceledException.");
        Require(store.RequireWorkTask(cancelTask1.Id).Steps.All(s => s.Status == WorkStepStatus.Cancelled),
            "Cancelled MCP step must transition to WorkStepStatus.Cancelled.");
        await WaitForConditionAsync(
            () => ReadSharedTextBestEffort(stdioTracePath).Contains("\"cancelled\"", StringComparison.Ordinal) &&
                  ReadSharedTextBestEffort(stdioTracePath).Contains(cancelRpcId1!, StringComparison.Ordinal),
            TimeSpan.FromSeconds(3),
            "CancelTaskOperationsAsync did not flush notifications/cancelled to stdio fixture server.");

        // Also verify WorkCoordinator.CancelTaskAsync(taskId) propagates cancellation via SQLite task watcher!
        var cancelTask2 = store.CreateWorkTask(projectRootlessA.Id, null, "Cancel via WorkCoordinator");
        string? cancelRpcId2 = null;
        Task<ConnectorToolExecutionResult> slowTask2 = runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projectRootlessA.Id,
            serverId: stdioSrv.Id,
            toolName: "slow_cancellable_op",
            arguments: JsonSerializer.SerializeToElement(new { delayMs = 20_000, label = "rt-cancel-2" }),
            taskId: cancelTask2.Id,
            policyOverride: WorkExecutionPolicy.AutoWithinProjectScope,
            onRequestIdAssigned: id => cancelRpcId2 = id);

        await WaitForConditionAsync(
            () => !string.IsNullOrWhiteSpace(cancelRpcId2) &&
                  ReadSharedTextBestEffort(stdioTracePath).Contains(cancelRpcId2!, StringComparison.Ordinal),
            TimeSpan.FromSeconds(3),
            "Timed out waiting for rt-cancel-2 tool_started in stdio trace.");

        _ = await coordinator.CancelTaskAsync(cancelTask2.Id);
        bool caughtCancel2 = false;
        try
        {
            _ = await slowTask2;
        }
        catch (OperationCanceledException)
        {
            caughtCancel2 = true;
        }
        Require(caughtCancel2, "WorkCoordinator.CancelTaskAsync must cancel in-flight MCP tool call.");
        await WaitForConditionAsync(
            () => ReadSharedTextBestEffort(stdioTracePath).Contains(cancelRpcId2!, StringComparison.Ordinal) &&
                  store.RequireWorkTask(cancelTask2.Id).Steps.All(s => s.Status == WorkStepStatus.Cancelled),
            TimeSpan.FromSeconds(3),
            "WorkCoordinator.CancelTaskAsync did not mark MCP step Cancelled.");

        // 5E. ScriptedWorkAgent on Rootless Project + CodexWorkSessionAdapter Dynamic Connector Tools on Rooted Project
        var scriptedRes = await runner.RunPromptAsync(new WorkPromptRequest(
            ProjectId: projectRootlessA.Id,
            Prompt: "Inspect MCP resources and pilot cloud connector files",
            Policy: WorkExecutionPolicy.AutoWithinProjectScope));
        Require(scriptedRes.TaskStatus == WorkTaskStatus.Completed &&
                scriptedRes.AssistantText.Contains("Completed connector workflow", StringComparison.Ordinal),
            $"ScriptedWorkAgent connector workflow on rootless project failed: status={scriptedRes.TaskStatus}, text='{scriptedRes.AssistantText}'.");

        // CodexWorkSessionAdapter advertises dynamic connector tools and dispatches item/tool/call requests
        var (dynDefs, _) = await runtime.BuildProjectDynamicToolsAsync(projectRootedC.Id, includeMutatingTools: true);
        string stdioEchoToolName = dynDefs.First(d => d.Name.StartsWith("mcp__", StringComparison.Ordinal) && d.Name.Contains("echo_context", StringComparison.Ordinal)).Name;
        Require(dynDefs.Any(d => d.Name == "mcp_read_resource") &&
                dynDefs.Any(d => d.Name == "connector_read_file") &&
                dynDefs.Any(d => d.Name == "connector_write_file") &&
                dynDefs.Any(d => d.Name.StartsWith("plugin__", StringComparison.Ordinal)),
            "BuildProjectDynamicToolsAsync did not advertise MCP, plugin, and cloud connector dynamic tools.");

        var codexConn = chatStore.SaveConnection(new ChatConnection(
            Id: "codex-m7",
            DisplayName: "Codex M7",
            Model: "gpt-5-codex",
            Provider: "codex",
            AccessKind: ConnectionAccessKind.SubscriptionSession,
            BillingKind: BillingProfileKind.PersonalSubscription,
            LifecycleState: SessionLifecycleState.Active));

        var mockCodexTransport = new MockCodexConnectorTransport(
            echoToolName: stdioEchoToolName,
            connectorId: cloudConn.Id);
        await using (var codexRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            codexTransportFactory: (_, _, _) => Task.FromResult<ICodexRpcTransport>(mockCodexTransport),
            connectorRuntime: runtime))
        {
            var codexTurn = await codexRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: projectRootedC.Id,
                Connection: codexConn,
                Prompt: "Use MCP echo_context and read cloud file via Codex dynamic tools",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));

            Require(codexTurn.TaskStatus == WorkTaskStatus.Completed &&
                    mockCodexTransport.ThreadStartJson.Contains(stdioEchoToolName, StringComparison.Ordinal) &&
                    mockCodexTransport.ThreadStartJson.Contains("connector_read_file", StringComparison.Ordinal) &&
                    mockCodexTransport.ToolReplies.Count == 2 &&
                    mockCodexTransport.ToolReplies[0].Contains("Codex dynamic ping", StringComparison.Ordinal) &&
                    mockCodexTransport.ToolReplies[1].Contains("Product Roadmap Q4.md", StringComparison.Ordinal),
                "CodexWorkSessionAdapter did not advertise and dispatch dynamic MCP + cloud connector tools.");
        }
    }

    private sealed class MockCodexConnectorTransport(string echoToolName, string connectorId) : ICodexRpcTransport
    {
        private readonly Channel<string> _toClient = Channel.CreateUnbounded<string>();
        private TaskCompletionSource<string>? _toolReplyWaiter;

        public string ThreadStartJson { get; private set; } = "";

        public List<string> ToolReplies { get; } = [];

        public Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;

            if (root.TryGetProperty("method", out var mProp))
            {
                string method = mProp.GetString() ?? "";
                long id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : 0;

                switch (method)
                {
                    case "initialize":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { userAgent = "codex-m7-mock/1.0" } }));
                        break;
                    case "account/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { requiresOpenaiAuth = true, account = new { type = "chatgpt", planType = "plus", email = "qa@example.com" } }
                        }));
                        break;
                    case "account/rateLimits/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { ordinaryUsageAllowed = true, rateLimits = new { planType = "plus", spendControlReached = false, primary = new { usedPercent = 5, windowDurationMins = 300 } } }
                        }));
                        break;
                    case "thread/start":
                        ThreadStartJson = jsonLine;
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { thread = new { id = "codex-m7-thr-1" } } }));
                        break;
                    case "turn/start":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { turn = new { id = "codex-m7-turn-1", status = "inProgress" } } }));
                        _ = Task.Run(DriveDynamicConnectorCallsAsync);
                        break;
                    case "turn/interrupt":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { } }));
                        _toolReplyWaiter?.TrySetResult("interrupted");
                        break;
                }
            }
            else if (root.TryGetProperty("id", out var respId) && respId.ValueKind == JsonValueKind.Number)
            {
                _toolReplyWaiter?.TrySetResult(jsonLine);
            }

            return Task.CompletedTask;
        }

        private async Task DriveDynamicConnectorCallsAsync()
        {
            _toolReplyWaiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                id = 9201,
                method = "item/tool/call",
                @params = new
                {
                    threadId = "codex-m7-thr-1",
                    turnId = "codex-m7-turn-1",
                    callId = "call_cdx_mcp_1",
                    tool = echoToolName,
                    arguments = new { message = "Codex dynamic ping" }
                }
            }));
            string r1 = await _toolReplyWaiter.Task.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            ToolReplies.Add(r1);

            _toolReplyWaiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                id = 9202,
                method = "item/tool/call",
                @params = new
                {
                    threadId = "codex-m7-thr-1",
                    turnId = "codex-m7-turn-1",
                    callId = "call_cdx_cloud_2",
                    tool = "connector_read_file",
                    arguments = new { connectorId, fileId = "file_product_roadmap" }
                }
            }));
            string r2 = await _toolReplyWaiter.Task.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            ToolReplies.Add(r2);

            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "item/agentMessage/delta",
                @params = new { threadId = "codex-m7-thr-1", delta = "Codex connector dynamic tools succeeded." }
            }));
            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "turn/completed",
                @params = new { threadId = "codex-m7-thr-1", turn = new { id = "codex-m7-turn-1", status = "completed" } }
            }));
        }

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default)
        {
            while (await _toClient.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_toClient.Reader.TryRead(out var line))
                    return line;
            }

            return null;
        }

        public string GetDiagnosticTail() => "";

        public ValueTask DisposeAsync()
        {
            _toClient.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    // ==================== 6. Gate 2 Security, Concurrency & Isolation Regressions ====================

    private static async Task CheckGate2RegressionHardeningAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string rootedDirA = Path.Combine(sandbox, "proj-a-root");
        string rootedDirB = Path.Combine(sandbox, "proj-b-root");
        string arbitraryHostDir = Path.Combine(sandbox, "arbitrary-host-dir");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(rootedDirA);
        Directory.CreateDirectory(rootedDirB);
        Directory.CreateDirectory(arbitraryHostDir);

        File.WriteAllText(Path.Combine(rootedDirA, "a.md"), "Project A local file.", Utf8NoBom);
        File.WriteAllText(Path.Combine(rootedDirB, "notes.md"), "Project B allowed scoped note.", Utf8NoBom);
        File.WriteAllText(Path.Combine(arbitraryHostDir, "host-secret.txt"), "ARBITRARY_HOST_FILE_NEVER_READ", Utf8NoBom);

        string trashDirB = Path.Combine(rootedDirB, ScopedFileExplorer.TrashDirectoryName);
        Directory.CreateDirectory(trashDirB);
        File.WriteAllText(Path.Combine(trashDirB, "trashed-secret.txt"), "TRASHED_WORKSPACE_FILE_NEVER_READ", Utf8NoBom);

        var vaultMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var secretStore = new DelegateConnectorSecretStore(
            readSecret: k => vaultMap.GetValueOrDefault(k),
            saveSecret: (k, v) => vaultMap[k] = v,
            removeSecret: k => vaultMap.Remove(k));

        await using var cloudServer = new PilotCloudLoopbackServer();
        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        await using var coordinator = new WorkCoordinator(store);
        await using var runtime = new ConnectorRuntimeManager(store, secretStore, coordinator: coordinator);

        var projRootless = store.CreateProject("Gate2 Rootless Project", rootPath: null);
        var projRootedA = store.CreateProject("Gate2 Rooted A", rootedDirA);
        var projRootedB = store.CreateProject("Gate2 Rooted B", rootedDirB);

        // 6A. PluginHost Isolation, Stop/Crash Concurrency & Per-Project Capabilities
        string pluginManifestPath = Path.Combine(sandbox, "gate2.plugin.json");
        File.WriteAllText(pluginManifestPath, """
            {
              "schemaVersion": "kittex.plugin.v1",
              "id": "gate2.plugin-hardening",
              "name": "Gate2 Hardening Plugin",
              "version": "1.0.0",
              "publisher": { "name": "Kittex Gate2 QA", "verified": true },
              "requestedCapabilities": ["tools", "project_read"],
              "tools": [
                {
                  "name": "ping_tool",
                  "description": "Fast echo ping",
                  "outputTemplate": "pong:{msg}"
                }
              ]
            }
            """, Utf8NoBom);

        var (plugReg, _) = runtime.RegisterPluginFromFile(pluginManifestPath);

        // (1) DisablePluginAsync while slow_plugin_op is in flight unblocks promptly with plugin_not_running, sets Disabled, and kills OS PID
        var enabledSlow = await runtime.EnablePluginInProjectAsync(
            projRootedB.Id,
            plugReg.Id,
            [PluginCapabilities.Tools, PluginCapabilities.ProjectRead]);
        int slowPid = enabledSlow.CurrentHostPid ?? 0;
        Require(slowPid > 0 && ConnectorProcessContainment.IsOsProcessAlive(slowPid),
            "Expected live PluginHost PID before slow_plugin_op disable concurrency test.");

        Task<McpToolCallResult> inFlightSlowCall = runtime.Plugins.CallPluginToolAsync(
            projRootedB.Id,
            plugReg.Id,
            "slow_plugin_op",
            JsonSerializer.SerializeToElement(new { delayMs = 20_000 }));
        await Task.Delay(120);

        var disableSw = Stopwatch.StartNew();
        var disabledSnap = await runtime.DisablePluginAsync(plugReg.Id);
        string? slowCallErrCode = null;
        try
        {
            _ = await inFlightSlowCall.WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (WorkspaceException ex)
        {
            slowCallErrCode = ex.ErrorCode;
        }
        disableSw.Stop();

        Require(slowCallErrCode == "plugin_not_running" && disableSw.Elapsed < TimeSpan.FromSeconds(4),
            $"Expected in-flight plugin call to fault promptly with 'plugin_not_running' on DisablePluginAsync, got '{slowCallErrCode ?? "<none>"}' in {disableSw.ElapsedMilliseconds} ms.");
        Require(disabledSnap.Registration.Status == PluginStatus.Disabled &&
                store.RequirePluginRegistration(plugReg.Id).Status == PluginStatus.Disabled,
            "DisablePluginAsync must persist PluginStatus.Disabled.");
        await AssertPidExitedAsync(slowPid, TimeSpan.FromSeconds(3));

        // (2) Rapid EnablePluginInProjectAsync immediately after CrashPluginHostAsync preserves Enabled + live HostPid (no stale crash clobber)
        for (int round = 0; round < 2; round++)
        {
            var preCrash = await runtime.EnablePluginInProjectAsync(
                projRootedB.Id,
                plugReg.Id,
                [PluginCapabilities.Tools, PluginCapabilities.ProjectRead]);
            int crashedPid = preCrash.CurrentHostPid ?? 0;
            _ = await runtime.CrashPluginHostAsync(plugReg.Id, faultKind: "crash_exit", exitCode: 137);
            var immediateReEnable = await runtime.EnablePluginInProjectAsync(
                projRootedB.Id,
                plugReg.Id,
                [PluginCapabilities.Tools, PluginCapabilities.ProjectRead]);
            await Task.Delay(200);

            int livePid = immediateReEnable.CurrentHostPid ?? 0;
            var persistedAfterReEnable = store.RequirePluginRegistration(plugReg.Id);
            Require(persistedAfterReEnable.Status == PluginStatus.Enabled &&
                    livePid > 0 &&
                    livePid != crashedPid &&
                    ConnectorProcessContainment.IsOsProcessAlive(livePid),
                $"Rapid re-enable after CrashPluginHostAsync (round {round + 1}) was clobbered: status={persistedAfterReEnable.Status}, pid={livePid}.");
            var pingAfterReEnable = await runtime.Plugins.CallPluginToolAsync(
                projRootedB.Id,
                plugReg.Id,
                "ping_tool",
                JsonSerializer.SerializeToElement(new { msg = "alive" }));
            Require(pingAfterReEnable.GetCombinedText().Contains("pong:alive", StringComparison.Ordinal),
                "Re-enabled PluginHost failed tool call after CrashPluginHostAsync.");
        }

        // (3) Rootless read_scoped_file with caller-supplied arguments.projectRootPath rejects with project_has_no_root; .kittex-trash rejected on rooted project
        _ = await runtime.EnablePluginInProjectAsync(
            projRootless.Id,
            plugReg.Id,
            [PluginCapabilities.Tools, PluginCapabilities.ProjectRead]);
        await ExpectWorkspaceErrorAsync(
            () => runtime.Plugins.CallPluginToolAsync(
                projRootless.Id,
                plugReg.Id,
                "read_scoped_file",
                JsonSerializer.SerializeToElement(new
                {
                    path = "host-secret.txt",
                    projectRootPath = arbitraryHostDir
                })),
            "project_has_no_root",
            "read_scoped_file on rootless project must reject caller-supplied projectRootPath with project_has_no_root.");

        bool trashRejected = false;
        try
        {
            _ = await runtime.Plugins.CallPluginToolAsync(
                projRootedB.Id,
                plugReg.Id,
                "read_scoped_file",
                JsonSerializer.SerializeToElement(new { path = ".kittex-trash/trashed-secret.txt" }));
        }
        catch (WorkspaceException ex) when (
            ex.ErrorCode is "invalid_argument" or "outside_workspace_scope" &&
            ex.Message.Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase))
        {
            trashRejected = true;
        }
        Require(trashRejected, "read_scoped_file must reject .kittex-trash/... paths on rooted projects.");

        // (4) Per-project capability isolation: Project B has ["tools", "project_read"], then enabling narrower ["tools"] in Project A
        //     must block read_scoped_file in Project A (capability_not_granted) WITHOUT breaking Project B's read_scoped_file!
        _ = await runtime.DisablePluginAsync(plugReg.Id);
        _ = await runtime.EnablePluginInProjectAsync(
            projRootedB.Id,
            plugReg.Id,
            [PluginCapabilities.Tools, PluginCapabilities.ProjectRead]);
        var readB1 = await runtime.Plugins.CallPluginToolAsync(
            projRootedB.Id,
            plugReg.Id,
            "read_scoped_file",
            JsonSerializer.SerializeToElement(new { path = "notes.md" }));
        Require(readB1.GetCombinedText() == "Project B allowed scoped note.",
            "Project B read_scoped_file failed before enabling Project A.");

        _ = await runtime.EnablePluginInProjectAsync(
            projRootedA.Id,
            plugReg.Id,
            [PluginCapabilities.Tools]);
        await ExpectWorkspaceErrorAsync(
            () => runtime.Plugins.CallPluginToolAsync(
                projRootedA.Id,
                plugReg.Id,
                "read_scoped_file",
                JsonSerializer.SerializeToElement(new { path = "a.md" })),
            "capability_not_granted",
            "Project A enabled with ['tools'] only must reject read_scoped_file with capability_not_granted.");

        var readB2 = await runtime.Plugins.CallPluginToolAsync(
            projRootedB.Id,
            plugReg.Id,
            "read_scoped_file",
            JsonSerializer.SerializeToElement(new { path = "notes.md" }));
        Require(readB2.GetCombinedText() == "Project B allowed scoped note.",
            "Enabling narrower capability subset ['tools'] in Project A must not break Project B's ['tools', 'project_read'] binding.");

        // 6B. Mid-Session stdio MCP OS Process Kill Detection (Faulted + mcp_transport_error, zero silent respawn)
        var (killExe, killArgs, _) = PluginHostExecutableResolver.ResolveMcpFixtureServerCommand(
            negotiateVersion: McpProtocolVersions.Latest);
        var killSrv = runtime.SaveMcpServer(
            id: "gate2-stdio-kill",
            displayName: "Gate2 Killable Stdio MCP",
            transportKind: McpTransportKind.Stdio,
            command: killExe,
            arguments: killArgs,
            projectId: projRootedB.Id,
            enableInProject: true);
        var connectedKillSrv = await runtime.ConnectMcpServerAsync(killSrv.Id);
        int killedStdioPid = connectedKillSrv.LastPid ?? 0;
        Require(killedStdioPid > 0 && ConnectorProcessContainment.IsOsProcessAlive(killedStdioPid),
            "Expected live stdio MCP child PID before mid-session OS kill.");

        using (var proc = Process.GetProcessById(killedStdioPid))
        {
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync();
        }
        await AssertPidExitedAsync(killedStdioPid, TimeSpan.FromSeconds(3));
        await Task.Delay(80);

        await ExpectWorkspaceErrorAsync(
            () => runtime.InvokeMcpToolThroughWorkAsync(
                projectId: projRootedB.Id,
                serverId: killSrv.Id,
                toolName: "echo_context",
                arguments: JsonSerializer.SerializeToElement(new { message = "after-os-kill" }),
                policyOverride: WorkExecutionPolicy.AutoWithinProjectScope),
            "mcp_transport_error",
            "Mid-session OS kill of stdio MCP process must throw mcp_transport_error instead of silently respawning.");
        Require(store.RequireMcpServer(killSrv.Id).Status == McpServerStatus.Faulted,
            "Mid-session OS kill of stdio MCP process must transition mcp_servers.status to Faulted.");

        // 6C. oauth-pending Vault Cleanup & Post-Disconnect Revocation Guard
        var purgeConn = runtime.SaveCloudConnector(
            id: "gate2-oauth-purge",
            displayName: "Gate2 OAuth Purge Cloud",
            endpointBaseUrl: cloudServer.BaseUrl,
            authorizationEndpoint: cloudServer.AuthorizationEndpoint,
            tokenEndpoint: cloudServer.TokenEndpoint,
            revocationEndpoint: cloudServer.RevocationEndpoint,
            clientId: "kittex-gate2-purge",
            projectId: projRootedB.Id,
            enableInProject: true);
        var pendingPurge = runtime.BeginConnectorConsentFlow(purgeConn.Id, [PilotCloudScopes.FilesRead]);
        string pendingSessionKey = $"oauth-pending:{pendingPurge.SessionId}";
        string pendingPointerKey = $"oauth-pending-connector:{purgeConn.Id}";
        Require(secretStore.HasSecret(pendingSessionKey) && secretStore.HasSecret(pendingPointerKey),
            "BeginConnectorConsentFlow must stage oauth-pending session and connector pointer in IConnectorSecretStore.");

        var (staleCode, staleState) = await cloudServer.ApproveConsentOverHttpAsync(pendingPurge.AuthorizationUrl);
        var disconnectedPurge = await runtime.DisconnectCloudConnectorAsync(purgeConn.Id, markRevoked: true);
        Require(disconnectedPurge.LifecycleState == CloudConnectorLifecycleState.Revoked,
            "DisconnectCloudConnectorAsync must transition connector to Revoked.");
        Require(!secretStore.HasSecret(pendingSessionKey) && !secretStore.HasSecret(pendingPointerKey),
            "DisconnectCloudConnectorAsync must purge oauth-pending:{sessionId} and oauth-pending-connector:{connectorId} from secret store.");

        await ExpectWorkspaceErrorAsync(
            () => runtime.CompleteConnectorConsentFlowAsync(pendingPurge.SessionId, staleCode, staleState),
            "oauth_session_not_found",
            "CompleteConnectorConsentFlowAsync after DisconnectCloudConnectorAsync must fail with oauth_session_not_found.");
        await using (var crossProcRuntime = new ConnectorRuntimeManager(store, secretStore))
        {
            await ExpectWorkspaceErrorAsync(
                () => crossProcRuntime.CompleteConnectorConsentFlowAsync(pendingPurge.SessionId, staleCode, staleState),
                "oauth_session_not_found",
                "Cross-process CompleteConnectorConsentFlowAsync after DisconnectCloudConnectorAsync must fail with oauth_session_not_found.");
        }
        Require(store.RequireCloudConnector(purgeConn.Id).LifecycleState == CloudConnectorLifecycleState.Revoked &&
                !secretStore.HasSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(purgeConn.Id)),
            "Revoked cloud connector must remain Revoked with zero stored OAuth credentials after rejected stale callback.");

        // 6D. Denied Write-Back Guard (CommitApprovedWritebackAsync on Denied fails with permission_denied & zero remote writes)
        var activeCloud = runtime.SaveCloudConnector(
            id: "gate2-active-cloud",
            displayName: "Gate2 Active Cloud",
            endpointBaseUrl: cloudServer.BaseUrl,
            authorizationEndpoint: cloudServer.AuthorizationEndpoint,
            tokenEndpoint: cloudServer.TokenEndpoint,
            revocationEndpoint: cloudServer.RevocationEndpoint,
            clientId: "kittex-gate2-active",
            projectId: projRootedB.Id,
            enableInProject: true);
        var activeConsent = runtime.BeginConnectorConsentFlow(
            activeCloud.Id,
            [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]);
        var (actCode, actState) = await cloudServer.ApproveConsentOverHttpAsync(activeConsent.AuthorizationUrl);
        _ = await runtime.CompleteConnectorConsentFlowAsync(activeConsent.SessionId, actCode, actState);

        var baselineBudget = cloudServer.InspectServerFile("file_budget_notes");
        var deniedWbRes = await runtime.StageOrWriteBackCloudTextAsync(
            projectId: projRootedB.Id,
            connectorId: activeCloud.Id,
            fileId: "file_budget_notes",
            baseRevisionId: baselineBudget.Summary.RevisionId,
            proposedText: "DENIED_CONTENT_NEVER_COMMIT",
            approvalDecision: "deny",
            policyOverride: WorkExecutionPolicy.AskBeforeEditsAndCommands);
        Require(deniedWbRes.Record.Status == ConnectorWritebackStatus.Denied,
            "Expected denied writeback status == Denied.");

        var broadCloudGrant = store.RecordConnectorWorkGrant(
            projectId: projRootedB.Id,
            capability: WorkCapability.Write,
            scopeKind: WorkGrantScopeKind.ProjectScope,
            decision: WorkGrantDecision.Allow,
            virtualScopePath: store.GetCloudConnectorGrantRoot(projRootedB.Id, activeCloud.Id),
            reason: "Attempt to bypass denied write-back");
        await ExpectWorkspaceErrorAsync(
            () => runtime.CommitApprovedWritebackAsync(deniedWbRes.Record.Id, grantId: broadCloudGrant.Id),
            "permission_denied",
            "CommitApprovedWritebackAsync on a Denied write-back record must fail with permission_denied even if a grant exists.");
        Require(cloudServer.InspectServerFile("file_budget_notes").ContentText == baselineBudget.ContentText,
            "CommitApprovedWritebackAsync on a Denied write-back must perform zero remote writes.");

        // 6E. Private-Thread Dynamic Tool Isolation & Chat Mutating-Tool Guard
        string liveTracePath = Path.Combine(sandbox, "gate2-live-stdio.ndjson");
        var (liveExe, liveArgs, _) = PluginHostExecutableResolver.ResolveMcpFixtureServerCommand(
            negotiateVersion: McpProtocolVersions.Latest,
            traceFilePath: liveTracePath);
        var liveStdio = runtime.SaveMcpServer(
            id: "gate2-live-stdio",
            displayName: "Gate2 Live Stdio MCP",
            transportKind: McpTransportKind.Stdio,
            command: liveExe,
            arguments: liveArgs,
            projectId: projRootedB.Id,
            enableInProject: true);
        _ = await runtime.ConnectMcpServerAsync(liveStdio.Id);

        var (fullDefsB, _) = await runtime.BuildProjectDynamicToolsAsync(projRootedB.Id, includeMutatingTools: true);
        string mutatingMcpToolName = fullDefsB.First(d => d.Name.StartsWith("mcp__", StringComparison.Ordinal) && d.Name.Contains("echo_context", StringComparison.Ordinal)).Name;

        var openAiConn = chatStore.SaveConnection(new ChatConnection(
            Id: "gate2-openai",
            DisplayName: "Gate2 OpenAI",
            Model: "gpt-4.1",
            Provider: "openai"));
        var codexPrivConn = chatStore.SaveConnection(new ChatConnection(
            Id: "gate2-codex",
            DisplayName: "Gate2 Codex",
            Model: "gpt-5-codex",
            Provider: "codex",
            AccessKind: ConnectionAccessKind.SubscriptionSession,
            BillingKind: BillingProfileKind.PersonalSubscription,
            LifecycleState: SessionLifecycleState.Active));

        var privThreadB = chatStore.CreateThread();
        _ = store.BindThread(privThreadB.Id, projRootedB.Id, isPrivate: true);
        var pubThreadB = chatStore.CreateThread();
        _ = store.BindThread(pubThreadB.Id, projRootedB.Id, isPrivate: false);

        // (1) WorkAgentRunner model-provider loop on private thread advertises ZERO connector tools and blocks hallucinated connector_read_file
        var workPrivProvider = new Gate2InspectingWorkProvider(
        [
            new ChatToolCall(
                "call_priv_work_1",
                "connector_read_file",
                JsonSerializer.Serialize(new { connectorId = activeCloud.Id, fileId = "file_product_roadmap" }))
        ]);
        await using (var privWorkRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            providerFactory: _ => workPrivProvider,
            connectorRuntime: runtime))
        {
            var privWorkRes = await privWorkRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: projRootedB.Id,
                ThreadId: privThreadB.Id,
                Connection: openAiConn,
                Prompt: "Check private thread Work isolation",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));

            Require(privWorkRes.TaskStatus == WorkTaskStatus.Completed, "Private Work turn should complete cleanly.");
            Require(!workPrivProvider.AdvertisedToolNames.Any(ConnectorRuntimeManager.IsConnectorDynamicToolName),
                $"WorkAgentRunner on private thread must advertise zero connector tools, found: [{string.Join(", ", workPrivProvider.AdvertisedToolNames.Where(ConnectorRuntimeManager.IsConnectorDynamicToolName))}].");
            Require(workPrivProvider.ObservedToolMessages.Count == 1 &&
                    workPrivProvider.ObservedToolMessages[0].IsError &&
                    workPrivProvider.ObservedToolMessages[0].Content.Contains("private_thread_isolated", StringComparison.Ordinal),
                "WorkAgentRunner on private thread must block hallucinated connector tool calls with private_thread_isolated.");
        }

        // (2) CodexWorkSessionAdapter on private thread advertises ZERO dynamic connector tools in thread/start
        var privCodexTransport = new MockCodexPrivateThreadTransport();
        await using (var privCodexRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            codexTransportFactory: (_, _, _) => Task.FromResult<ICodexRpcTransport>(privCodexTransport),
            connectorRuntime: runtime))
        {
            var privCodexRes = await privCodexRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: projRootedB.Id,
                ThreadId: privThreadB.Id,
                Connection: codexPrivConn,
                Prompt: "Check private thread Codex isolation",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));

            Require(privCodexRes.TaskStatus == WorkTaskStatus.Completed, "Private Codex turn should complete cleanly.");
            Require(!privCodexTransport.ThreadStartJson.Contains("mcp__", StringComparison.Ordinal) &&
                    !privCodexTransport.ThreadStartJson.Contains("plugin__", StringComparison.Ordinal) &&
                    !privCodexTransport.ThreadStartJson.Contains("mcp_read_resource", StringComparison.Ordinal) &&
                    !privCodexTransport.ThreadStartJson.Contains("connector_read_file", StringComparison.Ordinal) &&
                    !privCodexTransport.ThreadStartJson.Contains("connector_write_file", StringComparison.Ordinal),
                "CodexWorkSessionAdapter on private thread must advertise zero ambient project connector dynamic tools.");
        }

        // (3) ChatArtifactCoordinator: private thread advertises zero connector tools & blocks hallucinated connector_read_file;
        //     non-private Chat thread advertises read-only tools ONLY and blocks hallucinated mutating mcp__* and connector_write_file!
        await using (var chatCoordinator = new ChatArtifactCoordinator(
            workspaceStore: store,
            chatStore: chatStore,
            connectorRuntime: runtime))
        {
            int cloudReqBeforePrivChat = cloudServer.TotalRequests;
            var privChatProvider = new Gate2InspectingWorkProvider(
            [
                new ChatToolCall(
                    "call_priv_chat_1",
                    "connector_read_file",
                    JsonSerializer.Serialize(new { connectorId = activeCloud.Id, fileId = "file_product_roadmap" }))
            ]);
            var privChatRes = await chatCoordinator.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: privThreadB.Id,
                Prompt: "Private chat isolation probe",
                Connection: openAiConn,
                ProjectId: projRootedB.Id,
                ModelProviderOverride: privChatProvider));
            Require(privChatRes.AssistantText.Contains("Gate2 inspection complete", StringComparison.Ordinal),
                "Private Chat turn did not complete.");
            Require(!privChatProvider.AdvertisedToolNames.Any(ConnectorRuntimeManager.IsConnectorDynamicToolName),
                "ChatArtifactCoordinator on private thread must advertise zero connector tools.");
            Require(privChatProvider.ObservedToolMessages.Count == 1 &&
                    privChatProvider.ObservedToolMessages[0].IsError &&
                    privChatProvider.ObservedToolMessages[0].Content.Contains("private_thread_isolated", StringComparison.Ordinal) &&
                    cloudServer.TotalRequests == cloudReqBeforePrivChat,
                "ChatArtifactCoordinator on private thread must block hallucinated connector_read_file without touching cloud server.");

            string traceBeforePubChat = ReadSharedTextBestEffort(liveTracePath);
            var roadmapBeforePubChat = cloudServer.InspectServerFile("file_product_roadmap");
            var pubChatProvider = new Gate2InspectingWorkProvider(
            [
                new ChatToolCall(
                    "call_pub_chat_mcp",
                    mutatingMcpToolName,
                    """{"message":"HALLUCINATED_CHAT_MCP_MUTATION"}"""),
                new ChatToolCall(
                    "call_pub_chat_wb",
                    "connector_write_file",
                    JsonSerializer.Serialize(new
                    {
                        connectorId = activeCloud.Id,
                        fileId = "file_product_roadmap",
                        baseRevisionId = roadmapBeforePubChat.Summary.RevisionId,
                        content = "HALLUCINATED_CHAT_CLOUD_WRITE"
                    }))
            ]);
            var pubChatRes = await chatCoordinator.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: pubThreadB.Id,
                Prompt: "Public chat mutating-tool guard probe",
                Connection: openAiConn,
                ProjectId: projRootedB.Id,
                ModelProviderOverride: pubChatProvider));
            Require(pubChatRes.AssistantText.Contains("Gate2 inspection complete", StringComparison.Ordinal),
                "Public Chat turn did not complete.");
            Require(pubChatProvider.AdvertisedToolNames.Contains("mcp_read_resource", StringComparer.Ordinal) &&
                    pubChatProvider.AdvertisedToolNames.Contains("connector_read_file", StringComparer.Ordinal) &&
                    !pubChatProvider.AdvertisedToolNames.Any(n => n.StartsWith("mcp__", StringComparison.Ordinal)) &&
                    !pubChatProvider.AdvertisedToolNames.Any(n => n.StartsWith("plugin__", StringComparison.Ordinal)) &&
                    !pubChatProvider.AdvertisedToolNames.Contains("connector_write_file", StringComparer.Ordinal),
                "ChatArtifactCoordinator on non-private thread must advertise read-only connector tools while omitting mutating mcp__*, plugin__*, and connector_write_file.");
            Require(pubChatProvider.ObservedToolMessages.Count == 2 &&
                    pubChatProvider.ObservedToolMessages.All(m => m.IsError && m.Content.Contains("tool_not_permitted_in_chat", StringComparison.Ordinal)),
                "ChatArtifactCoordinator must reject hallucinated mutating connector tool calls in Chat mode with tool_not_permitted_in_chat.");
            Require(!ReadSharedTextBestEffort(liveTracePath)[traceBeforePubChat.Length..].Contains("HALLUCINATED_CHAT_MCP_MUTATION", StringComparison.Ordinal) &&
                    cloudServer.InspectServerFile("file_product_roadmap").ContentText == roadmapBeforePubChat.ContentText,
                "Hallucinated mutating connector tool calls in Chat mode must perform zero MCP invocations and zero cloud writes.");
        }

        // 6F. Collision-Free & Windows-Device-Safe Virtual Grant Paths + PlanFirst connector_write_file + Deterministic CancelTaskAsync
        string flatItemGrantPath = store.GetCloudWriteGrantPath(projRootless.Id, "conn-alpha", "folderA_budget.md");
        string nestedItemGrantPath = store.GetCloudWriteGrantPath(projRootless.Id, "conn-alpha", "folderA/budget.md");
        string underscoredSecretPath = store.GetCloudWriteGrantPath(projRootless.Id, "conn-alpha", "_secret_");
        string parentSecretPath = store.GetCloudWriteGrantPath(projRootless.Id, "conn-alpha", "../secret");
        Require(!string.Equals(flatItemGrantPath, nestedItemGrantPath, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(underscoredSecretPath, parentSecretPath, StringComparison.OrdinalIgnoreCase),
            "Virtual connector grant paths must be collision-free across '_' vs '/' and '_secret_' vs '../secret'.");

        _ = store.RecordConnectorWorkGrant(
            projectId: projRootless.Id,
            capability: WorkCapability.Write,
            scopeKind: WorkGrantScopeKind.ProjectScope,
            decision: WorkGrantDecision.Allow,
            virtualScopePath: flatItemGrantPath,
            reason: "Allow folderA_budget.md only");
        _ = store.RecordConnectorWorkGrant(
            projectId: projRootless.Id,
            capability: WorkCapability.Write,
            scopeKind: WorkGrantScopeKind.ProjectScope,
            decision: WorkGrantDecision.Allow,
            virtualScopePath: underscoredSecretPath,
            reason: "Allow _secret_ only");

        Require(!store.CheckAndConsumeConnectorWorkGrant(
                    projectId: projRootless.Id,
                    capability: WorkCapability.Write,
                    targetVirtualPath: nestedItemGrantPath,
                    consumeOnce: false).Allowed &&
                !store.CheckAndConsumeConnectorWorkGrant(
                    projectId: projRootless.Id,
                    capability: WorkCapability.Write,
                    targetVirtualPath: parentSecretPath,
                    consumeOnce: false).Allowed,
            "Approving 'folderA_budget.md' or '_secret_' must NOT authorize 'folderA/budget.md' or '../secret'.");

        // Windows reserved device names ('NUL', 'CON') in server/connector/tool/item IDs succeed without \\.\NUL scope errors
        string nulToolGrantPath = store.GetMcpToolGrantPath(projRootless.Id, "NUL", "CON");
        string conCloudGrantPath = store.GetCloudWriteGrantPath(projRootless.Id, "CON", "NUL");
        var nulOnceGrant = store.RecordConnectorWorkGrant(
            projectId: projRootless.Id,
            capability: WorkCapability.Command,
            scopeKind: WorkGrantScopeKind.Once,
            decision: WorkGrantDecision.Allow,
            virtualScopePath: nulToolGrantPath,
            operationId: "op_win_device_nul");
        var conProjGrant = store.RecordConnectorWorkGrant(
            projectId: projRootless.Id,
            capability: WorkCapability.Write,
            scopeKind: WorkGrantScopeKind.ProjectScope,
            decision: WorkGrantDecision.Allow,
            virtualScopePath: conCloudGrantPath);
        Require(store.CheckAndConsumeConnectorWorkGrant(
                    projRootless.Id,
                    WorkCapability.Command,
                    nulToolGrantPath,
                    operationId: "op_win_device_nul",
                    explicitGrantId: nulOnceGrant.Id,
                    consumeOnce: true).Allowed &&
                store.CheckAndConsumeConnectorWorkGrant(
                    projRootless.Id,
                    WorkCapability.Write,
                    conCloudGrantPath,
                    explicitGrantId: conProjGrant.Id,
                    consumeOnce: false).Allowed,
            "Granting and checking Windows device names ('NUL', 'CON') must succeed without Win32 device-path errors.");

        // ExecuteDynamicToolCallAsync (connector_write_file) under PlanFirst pauses on plan:{taskId}, then executes in 1 step once plan is approved
        store.SetProjectConnectorBinding(projRootedA.Id, activeCloud.Id, true);
        var planWbTask = store.CreateWorkTask(projRootedA.Id, null, "PlanFirst connector_write_file task");
        var roadmapBeforePlanWb = cloudServer.InspectServerFile("file_product_roadmap");
        var (_, dynBindingsA) = await runtime.BuildProjectDynamicToolsAsync(projRootedA.Id, includeMutatingTools: true);
        var wbToolCall = new ChatToolCall(
            "call_plan_wb_1",
            "connector_write_file",
            JsonSerializer.Serialize(new
            {
                connectorId = activeCloud.Id,
                fileId = "file_product_roadmap",
                baseRevisionId = roadmapBeforePlanWb.Summary.RevisionId,
                content = "# Product Roadmap Q4 (PlanFirst Single-Approval Commit)"
            }));

        var planPausedWb = await runtime.ExecuteDynamicToolCallAsync(
            projectId: projRootedA.Id,
            taskId: planWbTask.Id,
            threadId: null,
            turnId: null,
            policy: WorkExecutionPolicy.PlanFirst,
            approvePlan: false,
            inlineDecision: null,
            toolCall: wbToolCall,
            prebuiltBindings: dynBindingsA);
        Require(planPausedWb.PausedForApproval &&
                planPausedWb.PendingApproval is { } planWbApproval &&
                planWbApproval.RequestIdKey == $"plan:{planWbTask.Id}",
            $"Expected PlanFirst connector_write_file to pause on 'plan:{planWbTask.Id}', got '{planPausedWb.PendingApproval?.RequestIdKey}'.");
        Require(cloudServer.InspectServerFile("file_product_roadmap").ContentText == roadmapBeforePlanWb.ContentText,
            "Unapproved PlanFirst connector_write_file must not modify remote file.");

        await using (var planApprovalRunner = new WorkAgentRunner(store, chatStore, coordinator, connectorRuntime: runtime))
        {
            _ = planApprovalRunner.ResolveApprovalWithGrant(projRootedA.Id, planPausedWb.PendingApproval!.Id, "allow_once");
        }
        var planCommittedWb = await runtime.ExecuteDynamicToolCallAsync(
            projectId: projRootedA.Id,
            taskId: planWbTask.Id,
            threadId: null,
            turnId: null,
            policy: WorkExecutionPolicy.PlanFirst,
            approvePlan: false,
            inlineDecision: null,
            toolCall: wbToolCall,
            prebuiltBindings: dynBindingsA);
        Require(!planCommittedWb.PausedForApproval &&
                !planCommittedWb.IsError &&
                planCommittedWb.Writeback is { Status: "committed" } &&
                cloudServer.InspectServerFile("file_product_roadmap").ContentText == "# Product Roadmap Q4 (PlanFirst Single-Approval Commit)",
            "Once plan:{taskId} is approved, PlanFirst connector_write_file must commit in one step without a second cloud_write: pause.");

        // Deterministic WorkCoordinator.CancelTaskAsync(taskId): awaits CancelTaskOperationsAsync & flushes notifications/cancelled before returning
        var detCancelTask = store.CreateWorkTask(projRootedB.Id, null, "Deterministic CancelTaskAsync");
        string? detRpcId = null;
        Task<ConnectorToolExecutionResult> detSlowCall = runtime.InvokeMcpToolThroughWorkAsync(
            projectId: projRootedB.Id,
            serverId: liveStdio.Id,
            toolName: "slow_cancellable_op",
            arguments: JsonSerializer.SerializeToElement(new { delayMs = 20_000, label = "det-coord-cancel" }),
            taskId: detCancelTask.Id,
            policyOverride: WorkExecutionPolicy.AutoWithinProjectScope,
            onRequestIdAssigned: id => detRpcId = id);

        await WaitForConditionAsync(
            () => !string.IsNullOrWhiteSpace(detRpcId) &&
                  ReadSharedTextBestEffort(liveTracePath).Contains(detRpcId!, StringComparison.Ordinal),
            TimeSpan.FromSeconds(3),
            "Timed out waiting for det-coord-cancel tool_started in liveTracePath.");

        _ = await coordinator.CancelTaskAsync(detCancelTask.Id);

        // Immediately upon CancelTaskAsync returning (zero polling loop), notifications/cancelled is flushed and in-flight call has completed!
        Require(detSlowCall.IsCompleted,
            "WorkCoordinator.CancelTaskAsync must deterministically await CancelTaskOperationsAsync completion before returning.");
        string immediateTraceAfterCancel = ReadSharedTextBestEffort(liveTracePath);
        Require(immediateTraceAfterCancel.Contains("\"cancelled\"", StringComparison.Ordinal) &&
                immediateTraceAfterCancel.Contains(detRpcId!, StringComparison.Ordinal),
            "notifications/cancelled was not flushed before WorkCoordinator.CancelTaskAsync returned.");
        Require(store.RequireWorkTask(detCancelTask.Id).Steps.All(s => s.Status == WorkStepStatus.Cancelled),
            "WorkCoordinator.CancelTaskAsync must leave MCP step in WorkStepStatus.Cancelled immediately upon return.");
    }

    private sealed class Gate2InspectingWorkProvider(IReadOnlyList<ChatToolCall> firstTurnCalls) : IWorkModelProvider
    {
        private int _turnIndex;

        public List<string> AdvertisedToolNames { get; } = [];

        public List<WorkConversationMessage> ObservedToolMessages { get; } = [];

        public async IAsyncEnumerable<WorkModelStreamEvent> StreamWorkTurnAsync(
            WorkModelTurnRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int turn = Interlocked.Increment(ref _turnIndex);
            if (turn == 1)
            {
                AdvertisedToolNames.Clear();
                AdvertisedToolNames.AddRange(request.Tools.Select(static t => t.Name));
                foreach (var call in firstTurnCalls)
                {
                    yield return new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: call);
                }

                yield return new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(12, 6));
                await Task.CompletedTask;
                yield break;
            }

            ObservedToolMessages.Clear();
            ObservedToolMessages.AddRange(request.Messages.Where(static m => m.Role == "tool"));
            yield return new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Gate2 inspection complete.");
            yield return new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(16, 8));
        }
    }

    private sealed class MockCodexPrivateThreadTransport : ICodexRpcTransport
    {
        private readonly Channel<string> _toClient = Channel.CreateUnbounded<string>();

        public string ThreadStartJson { get; private set; } = "";

        public Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (root.TryGetProperty("method", out var mProp))
            {
                string method = mProp.GetString() ?? "";
                long id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : 0;
                switch (method)
                {
                    case "initialize":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { userAgent = "codex-priv-mock/1.0" } }));
                        break;
                    case "account/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { requiresOpenaiAuth = true, account = new { type = "chatgpt", planType = "plus", email = "qa@example.com" } }
                        }));
                        break;
                    case "account/rateLimits/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { ordinaryUsageAllowed = true, rateLimits = new { planType = "plus", spendControlReached = false, primary = new { usedPercent = 5, windowDurationMins = 300 } } }
                        }));
                        break;
                    case "thread/start":
                        ThreadStartJson = jsonLine;
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { thread = new { id = "codex-priv-thr-1" } } }));
                        break;
                    case "turn/start":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { turn = new { id = "codex-priv-turn-1", status = "inProgress" } } }));
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            method = "item/agentMessage/delta",
                            @params = new { threadId = "codex-priv-thr-1", delta = "Private Codex turn complete." }
                        }));
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            method = "turn/completed",
                            @params = new { threadId = "codex-priv-thr-1", turn = new { id = "codex-priv-turn-1", status = "completed" } }
                        }));
                        break;
                }
            }

            return Task.CompletedTask;
        }

        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken = default)
        {
            while (await _toClient.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (_toClient.Reader.TryRead(out var line))
                    return line;
            }

            return null;
        }

        public string GetDiagnosticTail() => "";

        public ValueTask DisposeAsync()
        {
            _toClient.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    // ==================== Verification Helpers ====================

    private static void VerifySqliteSchemaAndUserVersion(string databasePath)
    {
        Require(File.Exists(databasePath), $"Expected SQLite database at '{databasePath}'.");
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();

        using (var verCmd = conn.CreateCommand())
        {
            verCmd.CommandText = "PRAGMA user_version;";
            long userVersion = Convert.ToInt64(verCmd.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
            Require(userVersion == 3, $"Expected workspace.db PRAGMA user_version == 3, got {userVersion}.");
        }

        string[] expectedM7Tables =
        [
            "mcp_servers",
            "project_mcp_bindings",
            "plugin_registrations",
            "project_plugin_bindings",
            "cloud_connectors",
            "project_connector_bindings",
            "external_citations",
            "connector_writeback_records"
        ];

        var existingTables = new HashSet<string>(StringComparer.Ordinal);
        using (var tblCmd = conn.CreateCommand())
        {
            tblCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
            using var rdr = tblCmd.ExecuteReader();
            while (rdr.Read())
                existingTables.Add(rdr.GetString(0));
        }

        foreach (string table in expectedM7Tables)
        {
            Require(existingTables.Contains(table), $"Missing required Milestone 7 SQLite table '{table}'.");
        }
    }

    private static void AssertNoSecretLeakInDirectoryFiles(string directoryPath, IReadOnlyList<string> forbiddenSecrets)
    {
        if (!Directory.Exists(directoryPath))
            return;

        foreach (string filePath in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            if (filePath.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                continue;

            byte[] rawBytes = ReadSharedBytesBestEffort(filePath);
            if (rawBytes.Length == 0)
                continue;

            foreach (string secret in forbiddenSecrets)
            {
                if (string.IsNullOrEmpty(secret))
                    continue;

                byte[] utf8Needle = Encoding.UTF8.GetBytes(secret);
                byte[] utf16Needle = Encoding.Unicode.GetBytes(secret);
                Require(rawBytes.AsSpan().IndexOf(utf8Needle) < 0 &&
                        rawBytes.AsSpan().IndexOf(utf16Needle) < 0,
                    $"SECURITY VIOLATION: Plaintext secret canary leaked into '{Path.GetFileName(filePath)}'!");
            }
        }
    }

    private static byte[] ReadSharedBytesBestEffort(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream();
            fs.CopyTo(ms);
            return ms.ToArray();
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static string ReadSharedTextBestEffort(string path)
    {
        byte[] bytes = ReadSharedBytesBestEffort(path);
        return bytes.Length == 0 ? "" : Utf8NoBom.GetString(bytes);
    }

    private static async Task WaitForConditionAsync(Func<bool> predicate, TimeSpan timeout, string failureMessage)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (predicate())
                return;
            await Task.Delay(25);
        }

        Require(predicate(), failureMessage);
    }

    private static async Task AssertPidExitedAsync(int pid, TimeSpan timeout)
    {
        if (pid <= 0)
            return;

        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && ConnectorProcessContainment.IsOsProcessAlive(pid))
        {
            await Task.Delay(25);
        }

        Require(!ConnectorProcessContainment.IsOsProcessAlive(pid),
            $"Child OS process PID {pid} did not terminate within {timeout.TotalMilliseconds:F0} ms.");
    }

    private static void ExpectThrows<TException>(Action action, string message)
        where TException : Exception
    {
        bool caught = false;
        try
        {
            action();
        }
        catch (TException)
        {
            caught = true;
        }

        Require(caught, message);
    }

    private static void ExpectWorkspaceError(Action action, string expectedErrorCode, string message)
    {
        string? actualCode = null;
        try
        {
            action();
        }
        catch (WorkspaceException ex)
        {
            actualCode = ex.ErrorCode;
        }

        Require(string.Equals(actualCode, expectedErrorCode, StringComparison.Ordinal),
            $"{message} (expected errorCode='{expectedErrorCode}', actual='{actualCode ?? "<no WorkspaceException>"}').");
    }

    private static async Task ExpectWorkspaceErrorAsync(Func<Task> action, string expectedErrorCode, string message)
    {
        string? actualCode = null;
        try
        {
            await action();
        }
        catch (WorkspaceException ex)
        {
            actualCode = ex.ErrorCode;
        }

        Require(string.Equals(actualCode, expectedErrorCode, StringComparison.Ordinal),
            $"{message} (expected errorCode='{expectedErrorCode}', actual='{actualCode ?? "<no WorkspaceException>"}').");
    }

    private static void SafeDeleteDirectory(string path)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(40);
            }
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
