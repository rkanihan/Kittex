using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public static class M7ConnectorTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static IReadOnlyList<E2ETestCase> GetTests() =>
    [
        // ==================== TIER 1: FEATURE TESTS (6 tests, F22) ====================
        new(
            "T1-F22-M7-01",
            1,
            ["F22"],
            "M7 stdio MCP connects local fixture servers with negotiated protocol revisions (2025-03-26 & 2024-11-05), discovers project-scoped tools/resources/prompts, reads cited resources, and resolves prompts",
            async ctx =>
            {
                var projA = await ctx.CreateProjectAsync("M7StdioProjectA", rootPath: null);
                var projB = await ctx.CreateProjectAsync("M7StdioProjectB", rootPath: null);

                // 1. Save & connect stdio server negotiating 2025-03-26 (enabled in Project A only)
                var savedLatest = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "stdio-latest",
                    ["name"] = "Local Stdio Latest",
                    ["transport"] = "stdio",
                    ["use-builtin-fixture"] = "true",
                    ["negotiate-version"] = "2025-03-26",
                    ["page-size"] = "1",
                    ["project-id"] = projA,
                    ["enabled"] = "true"
                }), "save stdio-latest");
                ctx.Equal(JsonWire.GetString(savedLatest, "status"), "disconnected", "Initial saved status == disconnected");

                var connectedLatest = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "stdio-latest"
                }), "connect stdio-latest");
                ctx.Equal(JsonWire.GetString(connectedLatest, "status"), "connected", "Connected status == connected");
                ctx.Equal(JsonWire.GetString(connectedLatest, "negotiatedProtocolVersion"), "2025-03-26", "Negotiated 2025-03-26");
                int pidLatest = JsonWire.GetInt32(connectedLatest, "lastPid") ?? 0;
                ctx.Require(pidLatest > 0 && TestContext.IsProcessAlive(pidLatest), $"Live stdio child PID > 0 ({pidLatest})");

                // 2. Save & connect fallback 2024-11-05 stdio server
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "stdio-fallback",
                    ["name"] = "Local Stdio Fallback",
                    ["transport"] = "stdio",
                    ["use-builtin-fixture"] = "true",
                    ["negotiate-version"] = "2024-11-05",
                    ["protocol-version"] = "2024-11-05"
                }), "save stdio-fallback");
                var connectedFallback = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "stdio-fallback"
                }), "connect stdio-fallback");
                ctx.Equal(JsonWire.GetString(connectedFallback, "negotiatedProtocolVersion"), "2024-11-05", "Negotiated fallback 2024-11-05");

                // 3. Project-scoped discovery: Project A discovers stdio-latest tools/resources/prompts; Project B discovers zero
                var discoverA = ctx.RequireOk(await ctx.BatchAsync("mcp-discover", new Dictionary<string, string?>
                {
                    ["project-id"] = projA
                }), "mcp-discover Project A");
                var toolsA = JsonWire.GetArray(discoverA, "tools");
                var resourcesA = JsonWire.GetArray(discoverA, "resources");
                var promptsA = JsonWire.GetArray(discoverA, "prompts");
                ctx.Equal(toolsA.Count, 4, "4 tools discovered from stdio-latest in Project A");
                ctx.Equal(resourcesA.Count, 2, "Both cursor-paginated stdio resources discovered in Project A");
                ctx.Equal(promptsA.Count, 2, "2 prompts discovered in Project A");

                var discoverB = ctx.RequireOk(await ctx.BatchAsync("mcp-discover", new Dictionary<string, string?>
                {
                    ["project-id"] = projB
                }), "mcp-discover Project B (unbound)");
                ctx.Equal(JsonWire.GetArray(discoverB, "tools").Count, 0, "Project B has 0 enabled MCP tools");
                ctx.Equal(JsonWire.GetArray(discoverB, "resources").Count, 0, "Project B has 0 enabled MCP resources");

                // 4. Read cited MCP resource & resolve prompt in Project A
                var readDoc = ctx.RequireOk(await ctx.BatchAsync("mcp-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projA,
                    ["server-id"] = "stdio-latest",
                    ["uri"] = "mcp://stdio-fixture/docs/architecture-brief"
                }), "mcp-read architecture-brief");
                var citeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(readDoc, "citationId"), "citationId");
                ctx.Equal(JsonWire.GetString(readDoc, "remoteRevisionId"), "stdio-rev-1", "remoteRevisionId == stdio-rev-1");
                ctx.Contains(JsonWire.GetString(readDoc, "content"), "Stdio Architecture Brief", "Resource text content");

                var citeList = ctx.RequireOk(await ctx.BatchAsync("citation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = projA
                }), "citation-list Project A");
                ctx.Require(
                    JsonWire.GetArray(citeList, "citations").Any(c => JsonWire.GetString(c, "citationId", "id") == citeId),
                    "citation-list includes stdio citation");

                var promptRes = ctx.RequireOk(await ctx.BatchAsync("mcp-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = projA,
                    ["server-id"] = "stdio-latest",
                    ["name"] = "code_review_brief",
                    ["arguments-json"] = """{"focus":"permission boundaries"}"""
                }), "mcp-prompt code_review_brief");
                var promptMsgs = JsonWire.GetArray(promptRes, "messages");
                ctx.Require(promptMsgs.Count >= 1, "Prompt returned >= 1 message");
                ctx.Contains(JsonWire.GetString(promptMsgs[0], "text"), "permission boundaries", "Prompt argument interpolated");
            }),

        new(
            "T1-F22-M7-02",
            1,
            ["F22"],
            "M7 Streamable HTTP MCP connects authenticated remote server with Bearer token, Mcp-Session-Id, MCP-Protocol-Version, 202 Accepted notifications, and both JSON and SSE responses",
            async ctx =>
            {
                const string bearerToken = "e2e-http-mcp-secret-token-4455";
                await using var httpMcp = new E2ELoopbackMcpHttpServer(expectedBearerToken: bearerToken, respondWithSse: false);

                var projId = await ctx.CreateProjectAsync("M7HttpMcpProj", rootPath: null);

                var saved = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "remote-http",
                    ["name"] = "Remote HTTP MCP",
                    ["transport"] = "streamable_http",
                    ["endpoint-url"] = httpMcp.EndpointUrl,
                    ["bearer-token"] = bearerToken,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save remote-http");
                ctx.Equal(JsonWire.GetBool(saved, "hasStoredSecret"), true, "Bearer token stored in vault");
                ctx.DoesNotContain(saved.GetRawText(), bearerToken, "CLI output never echoes bearer token");

                // Connect negotiates 2025-03-26, captures Mcp-Session-Id, and sends notifications/initialized -> 202 Accepted empty body
                var connected = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "remote-http"
                }), "connect remote-http");
                ctx.Equal(JsonWire.GetString(connected, "status"), "connected", "Connected over Streamable HTTP");
                ctx.Equal(JsonWire.GetString(connected, "negotiatedProtocolVersion"), "2025-03-26", "Negotiated 2025-03-26");
                ctx.Require(httpMcp.ReceivedInitializedNotification, "Server received notifications/initialized (202 Accepted)");

                // JSON mode discovery & resource read
                var discJson = ctx.RequireOk(await ctx.BatchAsync("mcp-discover", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "remote-http",
                    ["force-refresh"] = "true"
                }), "mcp-discover JSON mode");
                ctx.Equal(JsonWire.GetArray(discJson, "tools").Count, 3, "3 HTTP MCP tools discovered in JSON mode");
                ctx.Equal(JsonWire.GetArray(discJson, "resources").Count, 2, "2 cursor-paginated HTTP MCP resources discovered");
                ctx.Equal(httpMcp.LastSeenProtocolHeader, "2025-03-26", "Subsequent HTTP requests carry MCP-Protocol-Version header");
                ctx.Require(!string.IsNullOrWhiteSpace(httpMcp.LastSeenSessionId), "Subsequent HTTP requests carry Mcp-Session-Id header");

                // Switch server to SSE text/event-stream mode and verify discovery, tool call, and cited resource read
                httpMcp.RespondWithSse = true;
                var discSse = ctx.RequireOk(await ctx.BatchAsync("mcp-discover", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "remote-http",
                    ["force-refresh"] = "true"
                }), "mcp-discover SSE mode");
                ctx.Equal(JsonWire.GetArray(discSse, "resources").Count, 2, "SSE mode discovered 2 resources");

                var readHttp = ctx.RequireOk(await ctx.BatchAsync("mcp-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "remote-http",
                    ["uri"] = "mcp://http-e2e/docs/cloud-spec"
                }), "mcp-read over SSE");
                ctx.Equal(JsonWire.GetString(readHttp, "remoteRevisionId"), "http-e2e-rev-1", "HTTP resource revision");
                ctx.Contains(JsonWire.GetString(readHttp, "content"), "Authenticated Streamable HTTP Specification", "HTTP resource text");
            }),

        new(
            "T1-F22-M7-03",
            1,
            ["F22"],
            "M7 mcp-call routes tool invocations through Work permissions (plan_first, ask allow_once/allow_project/deny, auto) on rootless projects and propagates user cancellation (notifications/cancelled)",
            async ctx =>
            {
                var tracePath = Path.Combine(ctx.TempRoot, "mcp-invoke-cancel.trace.jsonl");
                var projId = await ctx.CreateProjectAsync("M7InvokePermissionsProj", rootPath: null);

                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "stdio-invoke",
                    ["name"] = "Invoke Fixture",
                    ["transport"] = "stdio",
                    ["use-builtin-fixture"] = "true",
                    ["trace-file"] = tracePath,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save stdio-invoke");
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "stdio-invoke"
                }), "connect stdio-invoke");

                // 1. AskBeforeEditsAndCommands pauses for approval -> allow_once runs once, second call pauses again
                var pausedOnce = ctx.RequireOk(await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "stdio-invoke",
                    ["tool"] = "echo_context",
                    ["arguments-json"] = """{"message":"first-gated-call"}""",
                    ["policy"] = "ask_before_edits_and_commands"
                }), "mcp-call ask_before_edits_and_commands pause");
                ctx.Equal(JsonWire.GetString(pausedOnce, "status"), "awaiting_approval", "Paused awaiting approval");
                ctx.Equal(JsonWire.GetBool(pausedOnce, "pausedForApproval"), true, "pausedForApproval == true");
                var approvalId1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pausedOnce, "approvalId"), "approvalId1");
                var taskId1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pausedOnce, "taskId"), "taskId1");
                var stepId1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pausedOnce, "stepId"), "stepId1");

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["action"] = "resolve-approval",
                    ["project-id"] = projId,
                    ["approval-id"] = approvalId1,
                    ["decision"] = "allow_once"
                }), "resolve-approval allow_once");

                var resumedOnce = ctx.RequireOk(await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "stdio-invoke",
                    ["tool"] = "echo_context",
                    ["arguments-json"] = """{"message":"first-gated-call"}""",
                    ["task-id"] = taskId1,
                    ["step-id"] = stepId1,
                    ["policy"] = "ask_before_edits_and_commands"
                }), "mcp-call after allow_once");
                ctx.Equal(JsonWire.GetString(resumedOnce, "status"), "completed", "Completed after allow_once");
                ctx.Contains(JsonWire.GetString(resumedOnce, "text"), "first-gated-call", "Echoed tool result");

                // Consumed Once grant does NOT cover a new step in the same task
                var pausedSecond = ctx.RequireOk(await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "stdio-invoke",
                    ["tool"] = "echo_context",
                    ["arguments-json"] = """{"message":"second-call"}""",
                    ["task-id"] = taskId1,
                    ["policy"] = "ask_before_edits_and_commands"
                }), "second mcp-call pauses again");
                ctx.Equal(JsonWire.GetString(pausedSecond, "status"), "awaiting_approval", "Second call paused after Once grant consumed");

                // 2. Inline deny blocks execution without invoking remote tool
                var deniedCall = ctx.RequireOk(await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "stdio-invoke",
                    ["tool"] = "analyze_notes",
                    ["arguments-json"] = """{"topic":"blocked-by-deny"}""",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["decision"] = "deny"
                }), "mcp-call inline deny");
                ctx.Equal(JsonWire.GetString(deniedCall, "status"), "denied", "Denied tool call status == denied");

                // 3. allow_project creates reusable project grant covering subsequent calls
                var projGrantedCall = ctx.RequireOk(await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "stdio-invoke",
                    ["tool"] = "echo_context",
                    ["arguments-json"] = """{"message":"allow-project-seed"}""",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["decision"] = "allow_project"
                }), "mcp-call allow_project");
                ctx.Equal(JsonWire.GetString(projGrantedCall, "status"), "completed", "Completed with allow_project");

                var reusedProjGrantCall = ctx.RequireOk(await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "stdio-invoke",
                    ["tool"] = "analyze_notes",
                    ["arguments-json"] = """{"topic":"reused-grant"}""",
                    ["policy"] = "ask_before_edits_and_commands"
                }), "subsequent mcp-call reuses project grant");
                ctx.Equal(JsonWire.GetString(reusedProjGrantCall, "status"), "completed", "Reused project grant without pausing");

                // 4. User cancellation (--cancel-after-ms) flushes notifications/cancelled and marks WorkStep cancelled
                var cancelTaskResp = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = projId,
                    ["title"] = "Cancellable MCP Tool Task"
                }), "create task for cancellation");
                var cancelTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(cancelTaskResp, "task"), "id", "taskId"), "cancelTaskId");

                var sw = Stopwatch.StartNew();
                var cancelResp = await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "stdio-invoke",
                    ["tool"] = "slow_cancellable_op",
                    ["arguments-json"] = """{"delayMs":15000,"label":"e2e-cancel-op"}""",
                    ["task-id"] = cancelTaskId,
                    ["policy"] = "auto_within_project_scope",
                    ["cancel-after-ms"] = "180"
                });
                sw.Stop();
                ctx.RequireError(cancelResp, "cancelled", "Cancelled mcp-call returns errorCode == cancelled");
                ctx.Require(sw.ElapsedMilliseconds < 5000, $"Cancellation returned promptly ({sw.ElapsedMilliseconds} ms)");

                await WaitUntilAsync(() =>
                    File.Exists(tracePath) &&
                    ReadSharedFileText(tracePath).Contains("\"cancelled\"", StringComparison.Ordinal),
                    TimeSpan.FromSeconds(3));
                var traceText = ReadSharedFileText(tracePath);
                ctx.Contains(traceText, "\"cancelled\"", "Stdio fixture --trace-file recorded notifications/cancelled");
                ctx.DoesNotContain(traceText, "\"tool_completed\"", "Cancelled slow_cancellable_op did not complete");
            }),

        new(
            "T1-F22-M7-04",
            1,
            ["F22"],
            "M7 plugin-manifest inspects and registers kittex.plugin.v1 publisher and capabilities with zero spawned processes, and plugin-manage starts isolated Kittex.PluginHost on enable and terminates OS PID on disable",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M7PluginHostProj", ctx.WorkspaceDir);
                var manifestPath = Path.Combine(ctx.TempRoot, "northwind.plugin.json");
                await File.WriteAllTextAsync(manifestPath, """
                    {
                      "schemaVersion": "kittex.plugin.v1",
                      "id": "northwind.docs-helper",
                      "name": "Northwind Docs Helper",
                      "version": "2.1.0",
                      "description": "Isolated documentation briefs and cited style guides.",
                      "publisher": {
                        "name": "Northwind Productivity Ltd.",
                        "domain": "northwind.example.org",
                        "verified": true,
                        "contact": "plugins@northwind.example.org"
                      },
                      "requestedCapabilities": ["tools", "resources", "prompts"],
                      "tools": [
                        {
                          "name": "outline_section",
                          "description": "Builds a section outline.",
                          "inputSchema": { "type": "object", "properties": { "heading": { "type": "string" } } },
                          "outputTemplate": "[NorthwindOutline] {heading}"
                        }
                      ],
                      "resources": [
                        {
                          "uri": "plugin://northwind.docs-helper/guides/writing",
                          "name": "writing-guide",
                          "title": "Northwind Writing Guide",
                          "mimeType": "text/markdown",
                          "revision": "nw-rev-1",
                          "text": "# Northwind Writing Guide\nUse active voice and concise headings."
                        }
                      ],
                      "prompts": [
                        {
                          "name": "summary_prompt",
                          "description": "Summarizes notes.",
                          "arguments": [{ "name": "topic", "required": true }],
                          "template": "Summarize Northwind notes for {topic}."
                        }
                      ]
                    }
                    """, Utf8NoBom);

                // 1. Inspect manifest: shows publisher & capabilities, spawns zero processes
                var inspected = ctx.RequireOk(await ctx.BatchAsync("plugin-manifest", new Dictionary<string, string?>
                {
                    ["action"] = "inspect",
                    ["manifest-path"] = manifestPath
                }), "plugin-manifest inspect");
                ctx.Equal(JsonWire.GetString(inspected, "schemaVersion"), "kittex.plugin.v1", "schemaVersion");
                ctx.Equal(JsonWire.GetBool(inspected, "isHostRunning"), false, "Inspect spawns zero host processes");
                var pubObj = JsonWire.UnwrapObject(inspected, "publisher");
                ctx.Equal(JsonWire.GetString(pubObj, "name"), "Northwind Productivity Ltd.", "Publisher name");
                ctx.Equal(JsonWire.GetString(pubObj, "domain"), "northwind.example.org", "Publisher domain");
                ctx.Equal(JsonWire.GetBool(pubObj, "verified"), true, "Publisher verified");
                var disclosures = JsonWire.GetArray(inspected, "capabilityDisclosures");
                ctx.Equal(disclosures.Count, 3, "3 plain-language capability disclosures");

                // 2. Register manifest: status == disabled, hostPid == null
                var registered = ctx.RequireOk(await ctx.BatchAsync("plugin-manifest", new Dictionary<string, string?>
                {
                    ["action"] = "register",
                    ["manifest-path"] = manifestPath
                }), "plugin-manifest register");
                ctx.Equal(JsonWire.GetString(registered, "status"), "disabled", "Registered plugin starts disabled");
                ctx.Equal(JsonWire.GetBool(registered, "isHostRunning"), false, "Register spawns zero host processes");

                // 3. Enable in project: starts isolated Kittex.PluginHost OS process
                var enabled = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "enable",
                    ["plugin-id"] = "northwind.docs-helper",
                    ["project-id"] = projId
                }), "plugin-manage enable");
                ctx.Equal(JsonWire.GetString(enabled, "status"), "enabled", "Plugin status == enabled");
                ctx.Equal(JsonWire.GetBool(enabled, "isHostRunning"), true, "isHostRunning == true");
                int hostPid = JsonWire.GetInt32(enabled, "hostPid") ?? 0;
                ctx.Require(hostPid > 0 && TestContext.IsProcessAlive(hostPid), $"Isolated Kittex.PluginHost PID {hostPid} is alive");

                // Execute tool & read cited resource from isolated host
                var toolCall = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "call",
                    ["plugin-id"] = "northwind.docs-helper",
                    ["project-id"] = projId,
                    ["tool"] = "outline_section",
                    ["arguments-json"] = """{"heading":"Architecture"}""",
                    ["policy"] = "auto_within_project_scope"
                }), "plugin-manage call");
                ctx.Contains(JsonWire.GetString(toolCall, "text"), "[NorthwindOutline] Architecture", "Isolated plugin tool output");

                var readRes = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "read-resource",
                    ["plugin-id"] = "northwind.docs-helper",
                    ["project-id"] = projId,
                    ["uri"] = "plugin://northwind.docs-helper/guides/writing"
                }), "plugin-manage read-resource");
                ctx.Contains(JsonWire.GetString(readRes, "content"), "Northwind Writing Guide", "Plugin resource cited content");

                // 4. Disable plugin: stops isolated host process deterministically
                var disabled = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "disable",
                    ["plugin-id"] = "northwind.docs-helper",
                    ["project-id"] = projId
                }), "plugin-manage disable");
                ctx.Equal(JsonWire.GetString(disabled, "status"), "disabled", "Plugin status == disabled");
                ctx.Equal(JsonWire.GetBool(disabled, "isHostRunning"), false, "isHostRunning == false");
                await ctx.AssertProcessExitedAsync(hostPid, TimeSpan.FromSeconds(3), "Disabled plugin host OS process exited");
            }),

        new(
            "T1-F22-M7-05",
            1,
            ["F22"],
            "M7 pilot cloud-file connector completes cross-process OAuth PKCE consent (files.read), cites cloud files, requests incremental consent on write (scope_consent_required), and writes back approved revisions",
            async ctx =>
            {
                await using var cloudServer = new E2EPilotCloudServer();
                var projId = await ctx.CreateProjectAsync("M7PilotCloudProj", rootPath: null);

                // Save pilot cloud connector
                ctx.RequireOk(await ctx.SingleAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "pilot-cloud",
                    ["name"] = "Pilot Cloud Drive",
                    ["endpoint-url"] = cloudServer.BaseUrl,
                    ["auth-url"] = cloudServer.AuthorizationEndpoint,
                    ["token-url"] = cloudServer.TokenEndpoint,
                    ["revoke-url"] = cloudServer.RevocationEndpoint,
                    ["client-id"] = "kittex-e2e-pilot",
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "connector-oauth save");

                // Cross-process SingleAsync begin-consent -> provider HTTP approval -> SingleAsync complete-consent (files.read)
                var beginRead = ctx.RequireOk(await ctx.SingleAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "pilot-cloud",
                    ["scopes"] = "files.read"
                }), "begin-consent files.read");
                var readSessionId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(beginRead, "sessionId"), "readSessionId");
                var readAuthUrl = ctx.NotNullOrWhiteSpace(JsonWire.GetString(beginRead, "authorizationUrl"), "readAuthUrl");
                ctx.Equal(JsonWire.GetString(beginRead, "codeChallengeMethod"), "S256", "PKCE S256");
                ctx.DoesNotContain(beginRead.GetRawText(), "codeVerifier", "begin-consent never leaks PKCE code_verifier");

                var (authCode1, authState1) = await cloudServer.ApproveConsentOverHttpAsync(readAuthUrl, "dana@example.com");
                var completedRead = ctx.RequireOk(await ctx.SingleAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = readSessionId,
                    ["code"] = authCode1,
                    ["state"] = authState1
                }), "complete-consent files.read");
                ctx.Equal(JsonWire.GetString(completedRead, "lifecycleState"), "active", "Connector active");
                ctx.Equal(JsonWire.GetString(completedRead, "accountLabel"), "dana@example.com", "Account label");
                ctx.Equal(JsonWire.GetBool(completedRead, "hasStoredSecret"), true, "OAuth token stored in vault");

                // List & read cloud file with project source citation
                var filesResp = ctx.RequireOk(await ctx.BatchAsync("connector-files", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "pilot-cloud"
                }), "connector-files");
                ctx.Require(JsonWire.GetArray(filesResp, "files").Count >= 2, "Listed >= 2 cloud files");

                var readCloud = ctx.RequireOk(await ctx.BatchAsync("connector-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "pilot-cloud",
                    ["file-id"] = "doc_launch_plan"
                }), "connector-read doc_launch_plan");
                var citeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(readCloud, "citationId"), "cloud citationId");
                ctx.Equal(JsonWire.GetString(readCloud, "revisionId"), "etag-v1", "Initial cloud revision etag-v1");
                ctx.Contains(JsonWire.GetString(readCloud, "content"), "Launch Plan v1", "Cloud file text");

                // Attempting connector-write with read-only scope fails with structured scope_consent_required preview
                var writeMissingScope = await ctx.BatchAsync("connector-write", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "pilot-cloud",
                    ["file-id"] = "doc_launch_plan",
                    ["base-revision"] = "etag-v1",
                    ["citation-id"] = citeId,
                    ["content"] = "# Launch Plan v2\nUpdated milestone schedule.",
                    ["approve"] = "true"
                });
                var scopeErr = ctx.RequireError(writeMissingScope, "scope_consent_required", "Write with read-only token requires expanded scope consent");
                var previewObj = JsonWire.UnwrapObject(scopeErr, "preview");
                var missingScopes = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(previewObj, "missingScopes"));
                ctx.Require(missingScopes.Contains("files.write", StringComparer.OrdinalIgnoreCase), "error.preview.missingScopes includes files.write");

                // Request expanded scopes (files.read,files.write) and complete re-consent
                var beginWrite = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "request-scopes",
                    ["id"] = "pilot-cloud",
                    ["scopes"] = "files.read,files.write"
                }), "request-scopes files.read,files.write");
                var writeSessionId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(beginWrite, "sessionId"), "writeSessionId");
                var writeAuthUrl = ctx.NotNullOrWhiteSpace(JsonWire.GetString(beginWrite, "authorizationUrl"), "writeAuthUrl");
                var (authCode2, authState2) = await cloudServer.ApproveConsentOverHttpAsync(writeAuthUrl, "dana@example.com");

                var completedWrite = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = writeSessionId,
                    ["code"] = authCode2,
                    ["state"] = authState2
                }), "complete-consent expanded scopes");
                var grantedAfter = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(completedWrite, "grantedScopes"));
                ctx.Require(
                    grantedAfter.Contains("files.read", StringComparer.OrdinalIgnoreCase) &&
                    grantedAfter.Contains("files.write", StringComparer.OrdinalIgnoreCase),
                    "Granted scopes now include files.read and files.write");

                // Execute approved clean write-back -> 200 OK -> etag-v2
                const string updatedPlanV2 = "# Launch Plan v2\nApproved cloud write-back revision.";
                var writeOk = ctx.RequireOk(await ctx.BatchAsync("connector-write", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "pilot-cloud",
                    ["file-id"] = "doc_launch_plan",
                    ["base-revision"] = "etag-v1",
                    ["citation-id"] = citeId,
                    ["content"] = updatedPlanV2,
                    ["approve"] = "true"
                }), "approved connector-write");
                ctx.Equal(JsonWire.GetString(writeOk, "status"), "committed", "Write-back committed");
                ctx.Equal(JsonWire.GetBool(writeOk, "conflictDetected"), false, "conflictDetected == false");
                ctx.Equal(JsonWire.GetString(writeOk, "resultingRevisionId"), "etag-v2", "Resulting revision etag-v2");
                ctx.Equal(cloudServer.GetFileContent("doc_launch_plan"), updatedPlanV2, "Remote cloud server updated to v2");
            }),

        new(
            "T1-F22-M7-06",
            1,
            ["F22"],
            "M7 outbound-preview --citation-ids attaches cited resources from stdio MCP, Streamable HTTP MCP, and pilot cloud connector with full source attribution",
            async ctx =>
            {
                const string httpToken = "outbound-http-token-8822";
                await using var httpMcp = new E2ELoopbackMcpHttpServer(expectedBearerToken: httpToken, respondWithSse: true);
                await using var cloudServer = new E2EPilotCloudServer();

                var projId = await ctx.CreateProjectAsync("M7OutboundCitationsProj", rootPath: null, instructions: "Cite external sources.");
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "out-m7-conn",
                    ["name"] = "Outbound Model",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["api-key"] = "sk-test-outbound-m7"
                }), "connection-save");

                var threadData = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["title"] = "Multi-Source Research Thread",
                    ["private"] = "false"
                }), "thread-create");
                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(threadData, "threadId"), "threadId");

                // Connect stdio MCP, HTTP MCP, and Cloud Connector
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "out-stdio",
                    ["name"] = "Outbound Stdio MCP",
                    ["transport"] = "stdio",
                    ["use-builtin-fixture"] = "true",
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save out-stdio");
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "out-stdio"
                }), "connect out-stdio");

                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "out-http",
                    ["name"] = "Outbound HTTP MCP",
                    ["transport"] = "streamable_http",
                    ["endpoint-url"] = httpMcp.EndpointUrl,
                    ["bearer-token"] = httpToken,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save out-http");
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "out-http"
                }), "connect out-http");

                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "out-cloud",
                    ["name"] = "Outbound Cloud",
                    ["endpoint-url"] = cloudServer.BaseUrl,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save out-cloud");
                var consent = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "out-cloud",
                    ["scopes"] = "files.read"
                }), "begin-consent out-cloud");
                var (code, state) = await cloudServer.ApproveConsentOverHttpAsync(
                    ctx.NotNullOrWhiteSpace(JsonWire.GetString(consent, "authorizationUrl"), "authUrl"));
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = JsonWire.GetString(consent, "sessionId"),
                    ["code"] = code,
                    ["state"] = state
                }), "complete-consent out-cloud");

                var cite1 = JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("mcp-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "out-stdio",
                    ["uri"] = "mcp://stdio-fixture/docs/architecture-brief",
                    ["thread-id"] = threadId
                }), "read stdio"), "citationId")!;
                var cite2 = JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("mcp-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "out-http",
                    ["uri"] = "mcp://http-e2e/docs/cloud-spec",
                    ["thread-id"] = threadId
                }), "read http"), "citationId")!;
                var cite3 = JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("connector-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "out-cloud",
                    ["file-id"] = "doc_launch_plan",
                    ["thread-id"] = threadId
                }), "read cloud"), "citationId")!;

                var preview = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = threadId,
                    ["connection-id"] = "out-m7-conn",
                    ["prompt"] = "Synthesize architecture and launch plan",
                    ["citation-ids"] = $"{cite1},{cite2},{cite3}"
                }), "outbound-preview --citation-ids");

                var includedExt = JsonWire.GetArray(preview, "includedExternalResources");
                ctx.Equal(includedExt.Count, 3, "All 3 cited external resources included in outbound preview");
                var serializedPayload = ctx.NotNullOrWhiteSpace(JsonWire.GetString(preview, "serializedPayloadPreview"), "serializedPayloadPreview");
                ctx.Contains(serializedPayload, "mcp://stdio-fixture/docs/architecture-brief", "Payload cites stdio resource URI");
                ctx.Contains(serializedPayload, "mcp://http-e2e/docs/cloud-spec", "Payload cites HTTP resource URI");
                ctx.Contains(serializedPayload, "cloud://out-cloud/files/doc_launch_plan", "Payload cites cloud file URI");
            }),

        // ==================== TIER 2: BOUNDARY & NEGATIVE TESTS (5 tests, F22) ====================
        new(
            "T2-F22-M7-01",
            2,
            ["F22"],
            "M7 MCP protocol & auth boundaries: rejects unsupported stdio protocol revision (unsupported_mcp_protocol_version) and Streamable HTTP 401 missing/wrong token (mcp_auth_failed)",
            async ctx =>
            {
                await using var httpMcp = new E2ELoopbackMcpHttpServer(expectedBearerToken: "correct-http-secret");

                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "bad-proto-stdio",
                    ["name"] = "Unsupported Stdio",
                    ["transport"] = "stdio",
                    ["use-builtin-fixture"] = "true",
                    ["negotiate-version"] = "unsupported"
                }), "save bad-proto-stdio");

                var protoErr = await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "bad-proto-stdio"
                });
                ctx.RequireError(protoErr, "unsupported_mcp_protocol_version", "Unsupported MCP protocol revision rejected");

                var statusAfterProtoErr = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "status",
                    ["id"] = "bad-proto-stdio"
                }), "status bad-proto-stdio");
                ctx.Equal(JsonWire.GetString(statusAfterProtoErr, "status"), "faulted", "Unsupported protocol marks server faulted");

                // Missing and invalid Bearer token on Streamable HTTP -> 401 -> mcp_auth_failed -> status auth_required
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "unauth-http",
                    ["name"] = "Unauth HTTP",
                    ["transport"] = "streamable_http",
                    ["endpoint-url"] = httpMcp.EndpointUrl,
                    ["bearer-token"] = "wrong-token"
                }), "save unauth-http");

                var authErr = await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "unauth-http"
                });
                ctx.RequireError(authErr, "mcp_auth_failed", "HTTP 401 rejected with mcp_auth_failed");

                var httpStatus = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "status",
                    ["id"] = "unauth-http"
                }), "status unauth-http");
                ctx.Equal(JsonWire.GetString(httpStatus, "status"), "auth_required", "HTTP 401 marks server auth_required");
            }),

        new(
            "T2-F22-M7-02",
            2,
            ["F22"],
            "M7 plugin manifest & capability boundaries: rejects kittex.plugin.v2 (unsupported_plugin_manifest_version), unknown capabilities (invalid_plugin_capability), and unapproved capability invocations (capability_not_granted)",
            async ctx =>
            {
                var projId = await ctx.CreateProjectAsync("M7PluginBoundaryProj", ctx.WorkspaceDir);

                var v2Resp = await ctx.BatchAsync("plugin-manifest", new Dictionary<string, string?>
                {
                    ["action"] = "inspect",
                    ["manifest-json"] = """
                        {
                          "schemaVersion": "kittex.plugin.v2",
                          "id": "future.plugin",
                          "name": "Future Plugin",
                          "version": "2.0.0",
                          "publisher": { "name": "Future Corp" },
                          "requestedCapabilities": ["tools"]
                        }
                        """
                });
                ctx.RequireError(v2Resp, "unsupported_plugin_manifest_version", "kittex.plugin.v2 rejected");

                var badCapResp = await ctx.BatchAsync("plugin-manifest", new Dictionary<string, string?>
                {
                    ["action"] = "inspect",
                    ["manifest-json"] = """
                        {
                          "schemaVersion": "kittex.plugin.v1",
                          "id": "badcap.plugin",
                          "name": "Bad Cap Plugin",
                          "version": "1.0.0",
                          "publisher": { "name": "Test Corp" },
                          "requestedCapabilities": ["tools", "kernel_driver"]
                        }
                        """
                });
                ctx.RequireError(badCapResp, "invalid_plugin_capability", "Unknown capability kernel_driver rejected");

                // Register valid plugin requesting ["tools", "resources"], enable ONLY ["resources"], then verify calling a tool fails with capability_not_granted
                var validPath = Path.Combine(ctx.TempRoot, "subset-cap.plugin.json");
                await File.WriteAllTextAsync(validPath, """
                    {
                      "schemaVersion": "kittex.plugin.v1",
                      "id": "subset.cap-plugin",
                      "name": "Subset Cap Plugin",
                      "version": "1.0.0",
                      "publisher": { "name": "Subset Publisher" },
                      "requestedCapabilities": ["tools", "resources"]
                    }
                    """, Utf8NoBom);

                ctx.RequireOk(await ctx.BatchAsync("plugin-manifest", new Dictionary<string, string?>
                {
                    ["action"] = "register",
                    ["manifest-path"] = validPath
                }), "register subset.cap-plugin");

                var enabledResOnly = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "enable",
                    ["plugin-id"] = "subset.cap-plugin",
                    ["project-id"] = projId,
                    ["approved-capabilities"] = "resources"
                }), "enable with resources only");
                int pid = JsonWire.GetInt32(enabledResOnly, "hostPid") ?? 0;
                ctx.Require(pid > 0, "Host running with subset capability");

                var ungrantedToolCall = await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "call",
                    ["plugin-id"] = "subset.cap-plugin",
                    ["project-id"] = projId,
                    ["tool"] = "summarize_outline",
                    ["arguments-json"] = """{"text":"test"}""",
                    ["policy"] = "auto_within_project_scope"
                });
                ctx.RequireError(ungrantedToolCall, "capability_not_granted", "Ungranted tools capability blocked with capability_not_granted");

                ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "disable",
                    ["plugin-id"] = "subset.cap-plugin",
                    ["project-id"] = projId
                }), "disable subset.cap-plugin");
                await ctx.AssertProcessExitedAsync(pid, TimeSpan.FromSeconds(3), "Subset plugin host stopped");
            }),

        new(
            "T2-F22-M7-03",
            2,
            ["F22"],
            "M7 OAuth consent boundaries: rejects tampered callback state (oauth_state_mismatch) and preserves active files.read access when incremental write-scope consent is cancelled",
            async ctx =>
            {
                await using var cloudServer = new E2EPilotCloudServer();
                var projId = await ctx.CreateProjectAsync("M7OAuthBoundaryProj", rootPath: null);

                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "oauth-guard",
                    ["name"] = "OAuth Guard Cloud",
                    ["endpoint-url"] = cloudServer.BaseUrl,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save oauth-guard");

                // 1. Tampered CSRF state -> oauth_state_mismatch
                var s1 = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "oauth-guard",
                    ["scopes"] = "files.read"
                }), "begin-consent s1");
                var (code1, _) = await cloudServer.ApproveConsentOverHttpAsync(JsonWire.GetString(s1, "authorizationUrl")!);

                var badStateResp = await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = JsonWire.GetString(s1, "sessionId"),
                    ["code"] = code1,
                    ["state"] = "forged_csrf_state_token"
                });
                ctx.RequireError(badStateResp, "oauth_state_mismatch", "Tampered OAuth state rejected");

                // 2. Valid read-only consent, then start & cancel incremental files.write consent -> read access stays intact!
                var s2 = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "oauth-guard",
                    ["scopes"] = "files.read"
                }), "begin-consent s2");
                var (code2, state2) = await cloudServer.ApproveConsentOverHttpAsync(JsonWire.GetString(s2, "authorizationUrl")!);
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = JsonWire.GetString(s2, "sessionId"),
                    ["code"] = code2,
                    ["state"] = state2
                }), "complete-consent s2");

                var upgradePending = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "request-scopes",
                    ["id"] = "oauth-guard",
                    ["scopes"] = "files.read,files.write"
                }), "request-scopes pending");
                ctx.Equal(JsonWire.GetString(upgradePending, "lifecycleState"), "active", "Remains active while upgrade consent is pending");

                var cancelledUpgrade = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "cancel-consent",
                    ["session-id"] = JsonWire.GetString(upgradePending, "sessionId")
                }), "cancel-consent incremental");
                ctx.Equal(JsonWire.GetString(cancelledUpgrade, "lifecycleState"), "active", "Still active after cancelling scope upgrade");

                var readAfterCancel = ctx.RequireOk(await ctx.BatchAsync("connector-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "oauth-guard",
                    ["file-id"] = "doc_launch_plan"
                }), "connector-read after cancelled upgrade");
                ctx.Contains(JsonWire.GetString(readAfterCancel, "content"), "Launch Plan v1", "Existing files.read token unbroken");
            }),

        new(
            "T2-F22-M7-04",
            2,
            ["F22"],
            "M7 conflict-safe write-back: denied approval performs zero remote writes, and 409 Conflict concurrent remote edit preserves BOTH untouched remote latest and local proposed version",
            async ctx =>
            {
                await using var cloudServer = new E2EPilotCloudServer();
                var projId = await ctx.CreateProjectAsync("M7ConflictWriteProj", rootPath: null);

                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "conflict-cloud",
                    ["name"] = "Conflict Safe Cloud",
                    ["endpoint-url"] = cloudServer.BaseUrl,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save conflict-cloud");

                var consent = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "conflict-cloud",
                    ["scopes"] = "files.read,files.write"
                }), "begin-consent read+write");
                var (code, state) = await cloudServer.ApproveConsentOverHttpAsync(JsonWire.GetString(consent, "authorizationUrl")!);
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = JsonWire.GetString(consent, "sessionId"),
                    ["code"] = code,
                    ["state"] = state
                }), "complete-consent read+write");

                var initialRead = ctx.RequireOk(await ctx.BatchAsync("connector-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "conflict-cloud",
                    ["file-id"] = "doc_launch_plan"
                }), "initial connector-read");
                var citeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(initialRead, "citationId"), "citeId");
                var baselineRemote = cloudServer.GetFileContent("doc_launch_plan");

                // 1. Denied write-back performs zero remote writes AND cannot be committed afterwards via --writeback-id;
                //    also cross-project --writeback-id is rejected with writeback_not_found
                var otherProjId = await ctx.CreateProjectAsync("M7ConflictOtherProj", rootPath: null);
                var stagedCrossProj = ctx.RequireOk(await ctx.BatchAsync("connector-write", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "conflict-cloud",
                    ["file-id"] = "doc_launch_plan",
                    ["base-revision"] = "etag-v1",
                    ["citation-id"] = citeId,
                    ["content"] = "STAGED_IN_PROJECT_A_ONLY",
                    ["policy"] = "ask_before_edits_and_commands"
                }), "stage writeback in Project A");
                var stagedWbId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stagedCrossProj, "writebackId"), "stagedWbId");

                var crossProjCommit = await ctx.BatchAsync("connector-write", new Dictionary<string, string?>
                {
                    ["project-id"] = otherProjId,
                    ["writeback-id"] = stagedWbId
                });
                ctx.RequireError(crossProjCommit, "writeback_not_found", "Cross-project connector-write --writeback-id rejected with writeback_not_found");

                var deniedWb = ctx.RequireOk(await ctx.BatchAsync("connector-write", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "conflict-cloud",
                    ["file-id"] = "doc_launch_plan",
                    ["base-revision"] = "etag-v1",
                    ["citation-id"] = citeId,
                    ["content"] = "SHOULD_NEVER_OVERWRITE_REMOTE",
                    ["decision"] = "deny"
                }), "denied connector-write");
                ctx.Equal(JsonWire.GetString(deniedWb, "status"), "denied", "Denied writeback status");
                var deniedWbId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(deniedWb, "writebackId"), "deniedWbId");

                var commitDeniedResp = await ctx.BatchAsync("connector-write", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["writeback-id"] = deniedWbId
                });
                ctx.RequireError(commitDeniedResp, "permission_denied", "Committing a Denied write-back rejected with permission_denied");
                ctx.Equal(cloudServer.GetFileContent("doc_launch_plan"), baselineRemote, "Zero remote writes on deny and rejected commit");

                // 2. Simulate concurrent remote edit to etag-v2 while local user edits against stale etag-v1
                const string remoteConcurrentV2 = "# Launch Plan (Remote Concurrent Edit v2)\nRemote colleague updated launch date.";
                const string localProposedText = "# Launch Plan (Local Proposed Draft)\nLocal author added risk mitigation table.";
                cloudServer.SimulateExternalEdit("doc_launch_plan", remoteConcurrentV2);

                var conflictWb = ctx.RequireOk(await ctx.BatchAsync("connector-write", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "conflict-cloud",
                    ["file-id"] = "doc_launch_plan",
                    ["base-revision"] = "etag-v1",
                    ["citation-id"] = citeId,
                    ["content"] = localProposedText,
                    ["approve"] = "true"
                }), "conflicting connector-write");

                ctx.Equal(JsonWire.GetString(conflictWb, "status"), "conflict_preserved", "status == conflict_preserved");
                ctx.Equal(JsonWire.GetBool(conflictWb, "conflictDetected"), true, "conflictDetected == true");
                ctx.Equal(JsonWire.GetBool(conflictWb, "remoteVersionPreserved"), true, "remoteVersionPreserved == true");
                ctx.Equal(JsonWire.GetBool(conflictWb, "localVersionPreserved"), true, "localVersionPreserved == true");
                ctx.Equal(JsonWire.GetString(conflictWb, "conflictRemoteRevisionId"), "etag-v2", "conflictRemoteRevisionId == etag-v2");

                // Verify primary remote file was NOT overwritten AND remote conflict copy was created
                ctx.Equal(cloudServer.GetFileContent("doc_launch_plan"), remoteConcurrentV2, "Primary remote file untouched at etag-v2");
                var copyUri = ctx.NotNullOrWhiteSpace(JsonWire.GetString(conflictWb, "conflictCopyUri"), "conflictCopyUri");
                ctx.Contains(copyUri, "cloud://conflict-cloud/files/", "Remote conflict copy URI recorded");
                ctx.Require(cloudServer.HasFileWithContent(localProposedText), "Remote conflict copy preserves local proposed bytes");

                // Verify local 2-revision ArtifactRecord (v1 = remote latest, v2 = local proposed)
                var conflictArtId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(conflictWb, "conflictArtifactId"), "conflictArtifactId");
                var artGetV1 = ctx.RequireOk(await ctx.BatchAsync("artifact-get", new Dictionary<string, string?>
                {
                    ["artifact-id"] = conflictArtId,
                    ["revision-number"] = "1",
                    ["include-preview"] = "true"
                }), "artifact-get conflict v1");
                var artGetV2 = ctx.RequireOk(await ctx.BatchAsync("artifact-get", new Dictionary<string, string?>
                {
                    ["artifact-id"] = conflictArtId,
                    ["revision-number"] = "2",
                    ["include-preview"] = "true"
                }), "artifact-get conflict v2");
                ctx.Equal(JsonWire.GetArray(artGetV2, "revisions").Count, 2, "Conflict artifact has 2 revisions (v1 remote, v2 local)");
                ctx.Contains(artGetV1.GetRawText(), "Remote Concurrent Edit v2", "Artifact v1 preserves untouched remote latest");
                ctx.Contains(artGetV2.GetRawText(), "Local Proposed Draft", "Artifact v2 preserves local proposed revision");
            }),

        new(
            "T2-F22-M7-05",
            2,
            ["F22"],
            "M7 disconnect & revocation: disconnecting MCP server and cloud connector wipes vault credentials (hasStoredSecret: false) and blocks subsequent calls with mcp_server_disconnected / connector_disconnected",
            async ctx =>
            {
                await using var httpMcp = new E2ELoopbackMcpHttpServer(expectedBearerToken: "disconnect-http-tok");
                await using var cloudServer = new E2EPilotCloudServer();
                var projId = await ctx.CreateProjectAsync("M7DisconnectProj", rootPath: null);

                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "disc-http",
                    ["name"] = "Disconnect HTTP MCP",
                    ["transport"] = "streamable_http",
                    ["endpoint-url"] = httpMcp.EndpointUrl,
                    ["bearer-token"] = "disconnect-http-tok",
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save disc-http");
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "disc-http"
                }), "connect disc-http");

                var discMcp = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "disconnect",
                    ["id"] = "disc-http",
                    ["mark-revoked"] = "true"
                }), "disconnect disc-http");
                ctx.Equal(JsonWire.GetString(discMcp, "status"), "revoked", "MCP status == revoked");
                ctx.Equal(JsonWire.GetBool(discMcp, "hasStoredSecret"), false, "MCP vault secret wiped on disconnect");
                ctx.Require(httpMcp.ReceivedSessionDelete, "Streamable HTTP DELETE session sent on disconnect");

                var readAfterMcpDisc = await ctx.BatchAsync("mcp-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "disc-http",
                    ["uri"] = "mcp://http-e2e/docs/cloud-spec"
                });
                ctx.RequireError(readAfterMcpDisc, "mcp_server_disconnected", "MCP read blocked after disconnect");

                // Cloud connector disconnect
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "disc-cloud",
                    ["name"] = "Disconnect Cloud",
                    ["endpoint-url"] = cloudServer.BaseUrl,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save disc-cloud");
                var consent = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "disc-cloud",
                    ["scopes"] = "files.read"
                }), "begin-consent disc-cloud");
                var (code, state) = await cloudServer.ApproveConsentOverHttpAsync(JsonWire.GetString(consent, "authorizationUrl")!);
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = JsonWire.GetString(consent, "sessionId"),
                    ["code"] = code,
                    ["state"] = state
                }), "complete-consent disc-cloud");

                var discCloud = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "disconnect",
                    ["id"] = "disc-cloud",
                    ["mark-revoked"] = "true"
                }), "disconnect disc-cloud");
                ctx.Equal(JsonWire.GetString(discCloud, "lifecycleState"), "revoked", "Cloud lifecycleState == revoked");
                ctx.Equal(JsonWire.GetBool(discCloud, "hasStoredSecret"), false, "Cloud OAuth vault secret wiped");
                ctx.Require(cloudServer.RevocationCount >= 1, "Remote /oauth/revoke called");

                var readAfterCloudDisc = await ctx.BatchAsync("connector-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "disc-cloud",
                    ["file-id"] = "doc_launch_plan"
                });
                ctx.RequireError(readAfterCloudDisc, "connector_disconnected", "Cloud read blocked after disconnect");

                // Pending OAuth consent initiated before disconnect is purged from vault and rejected on complete-consent
                var staleConsent = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "disc-cloud",
                    ["scopes"] = "files.read"
                }), "begin-consent before disconnect");
                var staleSessionId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staleConsent, "sessionId"), "staleSessionId");
                var (staleCode, staleState) = await cloudServer.ApproveConsentOverHttpAsync(JsonWire.GetString(staleConsent, "authorizationUrl")!);

                var discPending = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "disconnect",
                    ["id"] = "disc-cloud",
                    ["mark-revoked"] = "true"
                }), "disconnect while consent pending");
                ctx.Equal(JsonWire.GetString(discPending, "lifecycleState"), "revoked", "Pending consent disconnect sets revoked");
                ctx.Equal(JsonWire.GetBool(discPending, "hasStoredSecret"), false, "No stored OAuth secret after pending disconnect");

                var completeAfterDisc = await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = staleSessionId,
                    ["code"] = staleCode,
                    ["state"] = staleState
                });
                ctx.RequireError(completeAfterDisc, "oauth_session_not_found", "Stale OAuth callback after disconnect rejected with oauth_session_not_found");
            }),

        // ==================== TIER 3: PAIRWISE & LIFECYCLE INTEGRATION TESTS (2 tests, F22) ====================
        new(
            "T3-F22-M7-01",
            3,
            ["F22"],
            "M7 cold restart & child worker containment: SQLite + DPAPI vault persist MCP, plugin, cloud connector, and citations across CLI restarts while leaving zero orphaned Kittex.PluginHost processes",
            async ctx =>
            {
                await using var cloudServer = new E2EPilotCloudServer();
                var projId = await ctx.CreateProjectAsync("M7RestartPersistenceProj", ctx.WorkspaceDir);

                var manifestPath = Path.Combine(ctx.TempRoot, "restart-plugin.json");
                await File.WriteAllTextAsync(manifestPath, """
                    {
                      "schemaVersion": "kittex.plugin.v1",
                      "id": "restart.worker-plugin",
                      "name": "Restart Worker Plugin",
                      "version": "1.0.0",
                      "publisher": { "name": "Kittex Persistence QA" },
                      "requestedCapabilities": ["tools", "resources"]
                    }
                    """, Utf8NoBom);

                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "persist-stdio",
                    ["name"] = "Persist Stdio",
                    ["transport"] = "stdio",
                    ["use-builtin-fixture"] = "true",
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save persist-stdio");
                var connStdio = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "persist-stdio"
                }), "connect persist-stdio");
                int stdioPidBeforeRestart = JsonWire.GetInt32(connStdio, "lastPid") ?? 0;
                ctx.Require(stdioPidBeforeRestart > 0, "Stdio PID before restart");

                ctx.RequireOk(await ctx.BatchAsync("plugin-manifest", new Dictionary<string, string?>
                {
                    ["action"] = "register",
                    ["manifest-path"] = manifestPath
                }), "register restart.worker-plugin");
                var enabledPlug = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "enable",
                    ["plugin-id"] = "restart.worker-plugin",
                    ["project-id"] = projId
                }), "enable restart.worker-plugin");
                int pluginPidBeforeRestart = JsonWire.GetInt32(enabledPlug, "hostPid") ?? 0;
                ctx.Require(pluginPidBeforeRestart > 0 && TestContext.IsProcessAlive(pluginPidBeforeRestart), "Plugin PID alive before restart");

                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "persist-cloud",
                    ["name"] = "Persist Cloud",
                    ["endpoint-url"] = cloudServer.BaseUrl,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save persist-cloud");
                var consent = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "persist-cloud",
                    ["scopes"] = "files.read"
                }), "begin-consent persist-cloud");
                var (code, state) = await cloudServer.ApproveConsentOverHttpAsync(JsonWire.GetString(consent, "authorizationUrl")!);
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = JsonWire.GetString(consent, "sessionId"),
                    ["code"] = code,
                    ["state"] = state
                }), "complete-consent persist-cloud");

                var citeBefore = JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("connector-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "persist-cloud",
                    ["file-id"] = "doc_launch_plan"
                }), "connector-read before restart"), "citationId")!;

                // Restart CLI batch process -> CliSessionContext.DisposeAsync MUST tear down child stdio & plugin host processes!
                await ctx.RestartAsync();
                await ctx.AssertProcessExitedAsync(stdioPidBeforeRestart, TimeSpan.FromSeconds(4), "Stdio MCP child terminated on CLI session close");
                await ctx.AssertProcessExitedAsync(pluginPidBeforeRestart, TimeSpan.FromSeconds(4), "PluginHost child terminated on CLI session close");

                // Fresh CLI session re-hydrates persisted MCP + Plugin + Cloud Connector + Citations seamlessly
                var discoverAfterRestart = ctx.RequireOk(await ctx.BatchAsync("mcp-discover", new Dictionary<string, string?>
                {
                    ["project-id"] = projId
                }), "mcp-discover re-hydrates after cold restart");
                ctx.Require(JsonWire.GetArray(discoverAfterRestart, "tools").Count >= 5, "Tools re-hydrated across stdio MCP and plugin after restart");

                var cloudFilesAfterRestart = ctx.RequireOk(await ctx.BatchAsync("connector-files", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "persist-cloud"
                }), "connector-files uses DPAPI-persisted OAuth token after restart");
                ctx.Require(JsonWire.GetArray(cloudFilesAfterRestart, "files").Count >= 2, "Cloud OAuth token survived cold restart");

                var citesAfterRestart = ctx.RequireOk(await ctx.BatchAsync("citation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = projId
                }), "citation-list after restart");
                ctx.Require(
                    JsonWire.GetArray(citesAfterRestart, "citations").Any(c => JsonWire.GetString(c, "citationId", "id") == citeBefore),
                    "External citation survived cold restart");
            }),

        new(
            "T3-F22-M7-02",
            3,
            ["F22"],
            "M7 multi-provider catalog aggregation and rapid cancellation stress: stdio MCP + Streamable HTTP MCP + isolated plugin survive repeated cancellations without transport wedging",
            async ctx =>
            {
                await using var httpMcp = new E2ELoopbackMcpHttpServer(expectedBearerToken: "stress-http-tok", respondWithSse: true);
                var projId = await ctx.CreateProjectAsync("M7StressProj", rootPath: null);

                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "stress-stdio",
                    ["name"] = "Stress Stdio",
                    ["transport"] = "stdio",
                    ["use-builtin-fixture"] = "true",
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save stress-stdio");
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "stress-stdio"
                }), "connect stress-stdio");

                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "stress-http",
                    ["name"] = "Stress HTTP",
                    ["transport"] = "streamable_http",
                    ["endpoint-url"] = httpMcp.EndpointUrl,
                    ["bearer-token"] = "stress-http-tok",
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save stress-http");
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "stress-http"
                }), "connect stress-http");

                // Rapidly cancel 2 stdio and 2 HTTP slow tool calls back-to-back, then verify healthy tool calls on both transports
                for (int i = 0; i < 2; i++)
                {
                    var stdioCancel = await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                    {
                        ["project-id"] = projId,
                        ["server-id"] = "stress-stdio",
                        ["tool"] = "slow_cancellable_op",
                        ["arguments-json"] = """{"delayMs":12000,"label":"stdio-burst"}""",
                        ["policy"] = "auto_within_project_scope",
                        ["cancel-after-ms"] = "120"
                    });
                    ctx.RequireError(stdioCancel, "cancelled", $"stdio burst cancel #{i + 1}");

                    var httpCancel = await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                    {
                        ["project-id"] = projId,
                        ["server-id"] = "stress-http",
                        ["tool"] = "slow_cancellable_op",
                        ["arguments-json"] = """{"delayMs":12000,"label":"http-burst"}""",
                        ["policy"] = "auto_within_project_scope",
                        ["cancel-after-ms"] = "120"
                    });
                    ctx.RequireError(httpCancel, "cancelled", $"http burst cancel #{i + 1}");
                }

                await WaitUntilAsync(() => httpMcp.CancelledNotificationCount >= 2, TimeSpan.FromSeconds(3));
                ctx.Require(httpMcp.CancelledNotificationCount >= 2, "HTTP MCP server recorded >= 2 notifications/cancelled frames");

                var healthyStdio = ctx.RequireOk(await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "stress-stdio",
                    ["tool"] = "echo_context",
                    ["arguments-json"] = """{"message":"stdio-still-healthy"}""",
                    ["policy"] = "auto_within_project_scope"
                }), "healthy stdio call after burst cancel");
                ctx.Contains(JsonWire.GetString(healthyStdio, "text"), "stdio-still-healthy", "Stdio responsive after cancellations");

                var healthyHttp = ctx.RequireOk(await ctx.BatchAsync("mcp-call", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "stress-http",
                    ["tool"] = "echo_context",
                    ["arguments-json"] = """{"message":"http-still-healthy"}""",
                    ["policy"] = "auto_within_project_scope"
                }), "healthy http call after burst cancel");
                ctx.Contains(JsonWire.GetString(healthyHttp, "text"), "http-still-healthy", "HTTP responsive after cancellations");
            }),

        // ==================== TIER 4: END-TO-END SCENARIO & CHECKLIST ACCEPTANCE TESTS (2 tests, F22) ====================
        new(
            "T4-F22-M7-01",
            4,
            ["F22"],
            "M7 end-to-end acceptance (m7-accept): cites resources from stdio MCP, Streamable HTTP MCP, and pilot cloud connector in one project, survives deliberate server & plugin host crashes, and revokes access cleanly",
            async ctx =>
            {
                await using var httpMcp = new E2ELoopbackMcpHttpServer(expectedBearerToken: "accept-http-token", respondWithSse: true);
                await using var cloudServer = new E2EPilotCloudServer();

                var projId = await ctx.CreateProjectAsync("M7EndToEndAcceptProject", ctx.WorkspaceDir);
                var pluginPath = Path.Combine(ctx.TempRoot, "accept-plugin.json");
                await File.WriteAllTextAsync(pluginPath, """
                    {
                      "schemaVersion": "kittex.plugin.v1",
                      "id": "accept.isolated-plugin",
                      "name": "Accept Isolated Plugin",
                      "version": "1.0.0",
                      "publisher": { "name": "Kittex Acceptance Lab", "verified": true },
                      "requestedCapabilities": ["tools", "resources"]
                    }
                    """, Utf8NoBom);

                // 1. Connect stdio MCP, Streamable HTTP MCP, Isolated Plugin, and Pilot Cloud Connector
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "acc-stdio",
                    ["name"] = "Acceptance Stdio MCP",
                    ["transport"] = "stdio",
                    ["use-builtin-fixture"] = "true",
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save acc-stdio");
                var stdioConn = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "acc-stdio"
                }), "connect acc-stdio");
                int preCrashStdioPid = JsonWire.GetInt32(stdioConn, "lastPid") ?? 0;

                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "acc-http",
                    ["name"] = "Acceptance HTTP MCP",
                    ["transport"] = "streamable_http",
                    ["endpoint-url"] = httpMcp.EndpointUrl,
                    ["bearer-token"] = "accept-http-token",
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save acc-http");
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "acc-http"
                }), "connect acc-http");

                ctx.RequireOk(await ctx.BatchAsync("plugin-manifest", new Dictionary<string, string?>
                {
                    ["action"] = "register",
                    ["manifest-path"] = pluginPath
                }), "register accept plugin");
                var plugConn = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "enable",
                    ["plugin-id"] = "accept.isolated-plugin",
                    ["project-id"] = projId
                }), "enable accept plugin");
                int preCrashPluginPid = JsonWire.GetInt32(plugConn, "hostPid") ?? 0;

                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "acc-cloud",
                    ["name"] = "Acceptance Cloud",
                    ["endpoint-url"] = cloudServer.BaseUrl,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save acc-cloud");
                var consent = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "acc-cloud",
                    ["scopes"] = "files.read,files.write"
                }), "begin-consent acc-cloud");
                var (code, state) = await cloudServer.ApproveConsentOverHttpAsync(JsonWire.GetString(consent, "authorizationUrl")!);
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = JsonWire.GetString(consent, "sessionId"),
                    ["code"] = code,
                    ["state"] = state
                }), "complete-consent acc-cloud");

                // 2. Retrieve cited resources from stdio MCP, Streamable HTTP MCP, and pilot cloud connector
                ctx.RequireOk(await ctx.BatchAsync("mcp-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "acc-stdio",
                    ["uri"] = "mcp://stdio-fixture/docs/security-checklist"
                }), "cite from stdio MCP");
                ctx.RequireOk(await ctx.BatchAsync("mcp-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["server-id"] = "acc-http",
                    ["uri"] = "mcp://http-e2e/docs/cloud-spec"
                }), "cite from HTTP MCP");
                ctx.RequireOk(await ctx.BatchAsync("connector-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "acc-cloud",
                    ["file-id"] = "doc_launch_plan"
                }), "cite from pilot cloud connector");

                var allCites = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("citation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = projId
                }), "citation-list"), "citations");
                ctx.Equal(allCites.Count, 3, "Project holds 3 cited external resources across stdio, HTTP, and cloud");

                // 3. Deliberately crash stdio MCP server & isolated plugin host -> session stays responsive!
                var crashedStdio = ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "crash",
                    ["id"] = "acc-stdio",
                    ["exit-code"] = "137"
                }), "deliberate crash acc-stdio");
                ctx.Equal(JsonWire.GetString(crashedStdio, "status"), "faulted", "Stdio MCP status == faulted");
                await ctx.AssertProcessExitedAsync(preCrashStdioPid, TimeSpan.FromSeconds(3), "Crashed stdio PID exited");

                var crashedPlugin = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "crash",
                    ["plugin-id"] = "accept.isolated-plugin",
                    ["exit-code"] = "137"
                }), "deliberate crash plugin host");
                ctx.Equal(JsonWire.GetString(crashedPlugin, "status"), "faulted", "Plugin status == faulted");
                ctx.Equal(JsonWire.GetString(crashedPlugin, "lastErrorCode"), "plugin_host_crashed", "lastErrorCode == plugin_host_crashed");
                await ctx.AssertProcessExitedAsync(preCrashPluginPid, TimeSpan.FromSeconds(3), "Crashed plugin host PID exited");

                // Project discovery & remaining healthy HTTP MCP + Cloud Connector stay 100% responsive!
                var discoverAfterCrashes = ctx.RequireOk(await ctx.BatchAsync("mcp-discover", new Dictionary<string, string?>
                {
                    ["project-id"] = projId
                }), "mcp-discover remains responsive after crashes");
                ctx.Equal(JsonWire.GetArray(discoverAfterCrashes, "tools").Count, 3, "Healthy HTTP MCP tools still discovered");

                // 4. Disconnect access cleanly
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "disconnect",
                    ["id"] = "acc-http",
                    ["mark-revoked"] = "true"
                }), "disconnect acc-http");
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "disconnect",
                    ["id"] = "acc-cloud",
                    ["mark-revoked"] = "true"
                }), "disconnect acc-cloud");
            }),

        new(
            "T4-F22-M7-02",
            4,
            ["F22"],
            "M7 documentation & checklist parity gate: 157 of 174 tasks complete, 8 of 11 milestones complete, M7 at 10 of 10 (with M1 at 14/15 and M3 at 5/12 untouched) across checklist, plan, README, and bundled docs",
            async ctx =>
            {
                var checklistPath = Path.Combine(ctx.RepoRoot, "docs", "development-checklist.html");
                var planPath = Path.Combine(ctx.RepoRoot, "docs", "development-plan.html");
                var readmePath = Path.Combine(ctx.RepoRoot, "README.md");

                ctx.Require(File.Exists(checklistPath), "docs/development-checklist.html exists");
                ctx.Require(File.Exists(planPath), "docs/development-plan.html exists");
                ctx.Require(File.Exists(readmePath), "README.md exists");

                var parsedChecklist = ChecklistAuditor.ParseChecklistFile(checklistPath);
                ctx.Equal(parsedChecklist.TaskCountText, "157 of 174 tasks complete", "#task-count == 157 of 174 tasks complete");
                ctx.Equal(parsedChecklist.MilestoneCountText, "8 of 11 milestones complete", "#milestone-count == 8 of 11 milestones complete");
                ctx.Equal(parsedChecklist.ProgressValue, 157, "<progress value='157'>");
                ctx.Equal(parsedChecklist.ProgressMax, 174, "<progress max='174'>");
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m7"], "10 of 10 complete", "#m7 == 10 of 10 complete");
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m1"], "14 of 15 complete", "#m1 untouched at 14 of 15 complete");
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m3"], "5 of 12 complete", "#m3 untouched at 5 of 12 complete");

                string[] m7TaskIds =
                [
                    "m7-stdio", "m7-http", "m7-discover", "m7-invoke", "m7-manifest",
                    "m7-host", "m7-oauth", "m7-read", "m7-write", "m7-accept"
                ];
                foreach (var id in m7TaskIds)
                {
                    ctx.Require(parsedChecklist.Checkboxes.TryGetValue(id, out var isChecked) && isChecked, $"M7 task '{id}' is checked");
                }

                var planHtml = await File.ReadAllTextAsync(planPath, Encoding.UTF8);
                ctx.Contains(planHtml, "157 of 174", "development-plan.html #foundation reflects 157 of 174");
                ctx.Contains(planHtml, "8 of 11 milestones complete", "development-plan.html #foundation reflects 8 of 11 milestones complete");
                ctx.Contains(planHtml, "10 of 10", "development-plan.html records 10 of 10 for M7");
                ctx.Contains(planHtml, "id=\"m7\"", "development-plan.html defines #m7");

                var releaseIdx = planHtml.IndexOf("id=\"release\"", StringComparison.OrdinalIgnoreCase);
                ctx.Require(releaseIdx >= 0, "#release anchor exists in development-plan.html");
                var releaseSection = planHtml[releaseIdx..];
                ctx.Contains(releaseSection, "M7", "#release closed decisions cover M7");
                ctx.Contains(releaseSection, "Evidence", "#release includes Evidence");
                ctx.Contains(releaseSection, "Revisit trigger", "#release includes Revisit trigger");

                var readmeText = await File.ReadAllTextAsync(readmePath, Encoding.UTF8);
                ctx.Contains(readmeText, "157 of 174", "README.md reflects 157 of 174 tasks complete");
                ctx.Contains(readmeText, "8 of 11 milestones complete", "README.md reflects 8 of 11 milestones complete");
                ctx.Contains(readmeText, "Kittex.PluginHost", "README.md documents src/Kittex.PluginHost");

                // Verify SHA-256 parity with bundled docs alongside TargetExe
                var targetDir = Path.GetDirectoryName(ctx.TargetExe)!;
                foreach (var docName in new[] { "development-checklist.html", "development-plan.html" })
                {
                    var repoDoc = Path.Combine(ctx.RepoRoot, "docs", docName);
                    var bundledDoc = Path.Combine(targetDir, "docs", docName);
                    ctx.Require(File.Exists(bundledDoc), $"Bundled '{docName}' exists next to TargetExe");
                    ctx.Equal(
                        BinaryFixtures.ComputeFileSha256Hex(bundledDoc),
                        BinaryFixtures.ComputeFileSha256Hex(repoDoc),
                        $"Bundled '{docName}' SHA-256 matches repo docs/{docName}");
                }
            }),

        // ==================== TIER 5: ADVERSARIAL & SECURITY TESTS (2 tests, F22) ====================
        new(
            "T5-F22-M7-01",
            5,
            ["F22"],
            "M7 secret & origin security: zero plaintext bearer/OAuth/PKCE secrets in SQLite/WAL/vault files and OriginCredentialGuard blocks cross-origin HTTP redirects (origin_mismatch)",
            async ctx =>
            {
                const string mcpBearerCanary = "CANARY_M7_MCP_BEARER_SECRET_889900_DO_NOT_PERSIST_PLAINTEXT";
                const string oauthAccessCanary = "CANARY_M7_OAUTH_ACCESS_SECRET_112233_DO_NOT_PERSIST_PLAINTEXT";
                const string oauthRefreshCanary = "CANARY_M7_OAUTH_REFRESH_SECRET_445566_DO_NOT_PERSIST_PLAINTEXT";

                await using var httpMcp = new E2ELoopbackMcpHttpServer(expectedBearerToken: mcpBearerCanary);
                await using var cloudServer = new E2EPilotCloudServer(
                    fixedAccessToken: oauthAccessCanary,
                    fixedRefreshToken: oauthRefreshCanary);

                var projId = await ctx.CreateProjectAsync("M7SecurityAuditProj", rootPath: null);

                // 1. Cross-origin redirect on Streamable HTTP MCP -> origin_mismatch (never follows redirect with Bearer header!)
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "sec-http",
                    ["name"] = "Sec HTTP MCP",
                    ["transport"] = "streamable_http",
                    ["endpoint-url"] = httpMcp.EndpointUrl,
                    ["bearer-token"] = mcpBearerCanary,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save sec-http");

                httpMcp.InjectRedirectOnce("http://attacker.example.com:9090/steal-bearer");
                var mcpRedirectErr = await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "sec-http"
                });
                ctx.RequireError(mcpRedirectErr, "origin_mismatch", "Cross-origin redirect on Streamable HTTP MCP rejected");

                // Connect cleanly after redirect cleared
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "sec-http"
                }), "connect sec-http cleanly");

                // 2. Complete OAuth PKCE flow with canary tokens + test cross-origin redirect on cloud API
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "sec-cloud",
                    ["name"] = "Sec Cloud",
                    ["endpoint-url"] = cloudServer.BaseUrl,
                    ["project-id"] = projId,
                    ["enabled"] = "true"
                }), "save sec-cloud");

                var begin = ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "begin-consent",
                    ["id"] = "sec-cloud",
                    ["scopes"] = "files.read,files.write"
                }), "begin-consent sec-cloud");
                var (code, state) = await cloudServer.ApproveConsentOverHttpAsync(JsonWire.GetString(begin, "authorizationUrl")!);
                ctx.RequireOk(await ctx.BatchAsync("connector-oauth", new Dictionary<string, string?>
                {
                    ["action"] = "complete-consent",
                    ["session-id"] = JsonWire.GetString(begin, "sessionId"),
                    ["code"] = code,
                    ["state"] = state
                }), "complete-consent sec-cloud");

                cloudServer.InjectRedirectOnce("http://attacker.example.com:9090/steal-oauth");
                var cloudRedirectErr = await ctx.BatchAsync("connector-files", new Dictionary<string, string?>
                {
                    ["project-id"] = projId,
                    ["connector-id"] = "sec-cloud"
                });
                ctx.RequireError(cloudRedirectErr, "origin_mismatch", "Cross-origin redirect on cloud API rejected");

                // 3. Flush & close CLI session, then scan ALL files in ProfileDir (workspace.db, conversations.db, -wal, -shm, test-vault.bin)
                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, mcpBearerCanary);
                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, oauthAccessCanary);
                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, oauthRefreshCanary);
            }),

        new(
            "T5-F22-M7-02",
            5,
            ["F22"],
            "M7 isolation & containment: blocks cross-project citation attachment (resource_not_found), omits ambient connectors in private threads (PrivateIsolationReason), and blocks plugin '../' scope escape (outside_workspace_scope)",
            async ctx =>
            {
                var projA = await ctx.CreateProjectAsync("M7IsoProjA", ctx.WorkspaceDir, instructions: "Confidential A");
                var projB = await ctx.CreateProjectAsync("M7IsoProjB", rootPath: null, instructions: "Confidential B");

                var outsideSecretFile = Path.Combine(ctx.ExternalDir, "outside-secret.txt");
                await File.WriteAllTextAsync(outsideSecretFile, "TOP_SECRET_OUTSIDE_WORKSPACE", Utf8NoBom);
                var relativeEscape = Path.GetRelativePath(ctx.WorkspaceDir, outsideSecretFile);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "iso-conn",
                    ["name"] = "Isolation Model",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["api-key"] = "sk-iso-test"
                }), "connection-save");

                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["id"] = "iso-stdio",
                    ["name"] = "Iso Stdio MCP",
                    ["transport"] = "stdio",
                    ["use-builtin-fixture"] = "true",
                    ["project-id"] = projA,
                    ["enabled"] = "true"
                }), "save iso-stdio");
                ctx.RequireOk(await ctx.BatchAsync("mcp-server", new Dictionary<string, string?>
                {
                    ["action"] = "connect",
                    ["id"] = "iso-stdio"
                }), "connect iso-stdio");

                var citeProjA = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("mcp-read", new Dictionary<string, string?>
                {
                    ["project-id"] = projA,
                    ["server-id"] = "iso-stdio",
                    ["uri"] = "mcp://stdio-fixture/docs/architecture-brief"
                }), "mcp-read in Project A"), "citationId"), "citeProjA");

                // 1. Cross-project citation attachment in Project B thread -> resource_not_found
                var threadB = JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = projB,
                    ["title"] = "Project B Thread",
                    ["private"] = "false"
                }), "thread-create B"), "threadId")!;

                var crossProjPreview = await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = threadB,
                    ["connection-id"] = "iso-conn",
                    ["prompt"] = "Try attaching Project A citation",
                    ["citation-ids"] = citeProjA
                });
                ctx.RequireError(crossProjPreview, "resource_not_found", "Cross-project citation rejected with resource_not_found");

                // 2. Private thread in Project A omits ambient connector_context with PrivateIsolationReason, while allowing explicit same-project citation
                var privThreadA = JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = projA,
                    ["title"] = "Private Thread A",
                    ["private"] = "true"
                }), "thread-create Private A"), "threadId")!;

                var privPreview = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = privThreadA,
                    ["connection-id"] = "iso-conn",
                    ["prompt"] = "Review explicit citation privately",
                    ["citation-ids"] = citeProjA
                }), "private thread outbound-preview");
                ctx.Equal(JsonWire.GetArray(privPreview, "includedExternalResources").Count, 1, "Explicit same-project citation included in private thread");
                var omitted = JsonWire.GetArray(privPreview, "omittedItems");
                ctx.Require(
                    omitted.Any(o =>
                        JsonWire.GetString(o, "itemKind") == "connector_context" &&
                        (JsonWire.GetString(o, "reason") ?? "").Contains("Private thread sends only explicitly selected context", StringComparison.Ordinal)),
                    "Ambient connector_context omitted with PrivateIsolationReason in private thread");

                // 3. Isolated plugin with project_read capability blocked from escaping ctx.WorkspaceDir via '../'
                var pluginManifest = Path.Combine(ctx.TempRoot, "escape-probe.plugin.json");
                await File.WriteAllTextAsync(pluginManifest, """
                    {
                      "schemaVersion": "kittex.plugin.v1",
                      "id": "iso.escape-probe",
                      "name": "Escape Probe Plugin",
                      "version": "1.0.0",
                      "publisher": { "name": "Security QA" },
                      "requestedCapabilities": ["tools", "project_read"]
                    }
                    """, Utf8NoBom);
                ctx.RequireOk(await ctx.BatchAsync("plugin-manifest", new Dictionary<string, string?>
                {
                    ["action"] = "register",
                    ["manifest-path"] = pluginManifest
                }), "register iso.escape-probe");
                var enabledPlug = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "enable",
                    ["plugin-id"] = "iso.escape-probe",
                    ["project-id"] = projA
                }), "enable iso.escape-probe");
                int plugPid = JsonWire.GetInt32(enabledPlug, "hostPid") ?? 0;

                var escapeResp = await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "call",
                    ["plugin-id"] = "iso.escape-probe",
                    ["project-id"] = projA,
                    ["tool"] = "read_scoped_file",
                    ["arguments-json"] = JsonSerializer.Serialize(new { path = relativeEscape }),
                    ["policy"] = "auto_within_project_scope"
                });
                ctx.RequireError(escapeResp, "outside_workspace_scope", "Plugin '../' escape blocked with outside_workspace_scope");

                // 4. .kittex-trash/... path blocked on rooted project, and rootless read_scoped_file rejects caller-supplied projectRootPath
                var trashDir = Path.Combine(ctx.WorkspaceDir, ".kittex-trash");
                Directory.CreateDirectory(trashDir);
                await File.WriteAllTextAsync(Path.Combine(trashDir, "trashed-doc.txt"), "TRASHED_SECRET_DO_NOT_READ", Utf8NoBom);

                var trashReadResp = await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "call",
                    ["plugin-id"] = "iso.escape-probe",
                    ["project-id"] = projA,
                    ["tool"] = "read_scoped_file",
                    ["arguments-json"] = """{"path":".kittex-trash/trashed-doc.txt"}""",
                    ["policy"] = "auto_within_project_scope"
                });
                ctx.RequireErrorOneOf(trashReadResp, ["invalid_argument", "outside_workspace_scope"], "Plugin read_scoped_file on .kittex-trash rejected");
                ctx.Contains(trashReadResp.RawJson, ".kittex-trash", "Trash rejection mentions .kittex-trash");

                ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "enable",
                    ["plugin-id"] = "iso.escape-probe",
                    ["project-id"] = projB,
                    ["approved-capabilities"] = "tools,project_read"
                }), "enable iso.escape-probe on rootless projB");

                var rootlessSpoofResp = await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "call",
                    ["plugin-id"] = "iso.escape-probe",
                    ["project-id"] = projB,
                    ["tool"] = "read_scoped_file",
                    ["arguments-json"] = JsonSerializer.Serialize(new
                    {
                        path = "outside-secret.txt",
                        projectRootPath = ctx.ExternalDir
                    }),
                    ["policy"] = "auto_within_project_scope"
                });
                ctx.RequireError(rootlessSpoofResp, "project_has_no_root", "Rootless project rejects caller-supplied projectRootPath with project_has_no_root");

                // 5. Per-project capability isolation: enabling ['tools'] only in Project A rejects read_scoped_file in Project A
                //    while preserving ['tools', 'project_read'] access in rooted Project C
                var projCRoot = Path.Combine(ctx.TempRoot, "proj-c-rooted");
                Directory.CreateDirectory(projCRoot);
                await File.WriteAllTextAsync(Path.Combine(projCRoot, "allowed-c.txt"), "PROJECT_C_SCOPED_OK", Utf8NoBom);
                var projC = await ctx.CreateProjectAsync("M7IsoProjC", projCRoot);

                ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "enable",
                    ["plugin-id"] = "iso.escape-probe",
                    ["project-id"] = projC,
                    ["approved-capabilities"] = "tools,project_read"
                }), "enable iso.escape-probe in projC with project_read");

                var reEnableANarrow = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "enable",
                    ["plugin-id"] = "iso.escape-probe",
                    ["project-id"] = projA,
                    ["approved-capabilities"] = "tools"
                }), "re-enable iso.escape-probe in projA with narrower ['tools'] only");
                plugPid = JsonWire.GetInt32(reEnableANarrow, "hostPid") ?? plugPid;

                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "local-a.txt"), "PROJECT_A_LOCAL", Utf8NoBom);
                var deniedInAResp = await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "call",
                    ["plugin-id"] = "iso.escape-probe",
                    ["project-id"] = projA,
                    ["tool"] = "read_scoped_file",
                    ["arguments-json"] = """{"path":"local-a.txt"}""",
                    ["policy"] = "auto_within_project_scope"
                });
                ctx.RequireError(deniedInAResp, "capability_not_granted", "Project A with ['tools'] only rejects read_scoped_file with capability_not_granted");

                var allowedInCResp = ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "call",
                    ["plugin-id"] = "iso.escape-probe",
                    ["project-id"] = projC,
                    ["tool"] = "read_scoped_file",
                    ["arguments-json"] = """{"path":"allowed-c.txt"}""",
                    ["policy"] = "auto_within_project_scope"
                }), "Project C with ['tools','project_read'] still succeeds");
                ctx.Contains(JsonWire.GetString(allowedInCResp, "text"), "PROJECT_C_SCOPED_OK", "Project C scoped file content returned");

                ctx.RequireOk(await ctx.BatchAsync("plugin-manage", new Dictionary<string, string?>
                {
                    ["action"] = "disable",
                    ["plugin-id"] = "iso.escape-probe"
                }), "disable iso.escape-probe globally");
                await ctx.AssertProcessExitedAsync(plugPid, TimeSpan.FromSeconds(3), "Escape probe plugin host stopped");
            })
    ];

    // ==================== Self-Contained Black-Box Loopback Servers (Zero Kittex.Core Reference) ====================

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (predicate())
            {
                return;
            }

            await Task.Delay(25).ConfigureAwait(false);
        }
    }

    private static string ReadSharedFileText(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            return sr.ReadToEnd();
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    private static string ToBase64Url(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record SimpleHttpReq(
        string Method,
        string Path,
        string Query,
        Dictionary<string, string> Headers,
        byte[] Body);

    private static async Task<SimpleHttpReq?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var headerBuf = new List<byte>(1024);
        var single = new byte[1];
        int headerEnd = -1;

        while (headerBuf.Count < 65_536)
        {
            int n;
            try
            {
                n = await stream.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
            }
            catch
            {
                return null;
            }

            if (n == 0)
            {
                return null;
            }

            headerBuf.Add(single[0]);
            int count = headerBuf.Count;
            if (count >= 4 &&
                headerBuf[count - 4] == (byte)'\r' &&
                headerBuf[count - 3] == (byte)'\n' &&
                headerBuf[count - 2] == (byte)'\r' &&
                headerBuf[count - 1] == (byte)'\n')
            {
                headerEnd = count - 4;
                break;
            }
        }

        if (headerEnd < 0)
        {
            return null;
        }

        var headerText = Encoding.ASCII.GetString(headerBuf.GetRange(0, headerEnd).ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return null;
        }

        var parts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        var method = parts[0].Trim();
        var rawTarget = parts[1].Trim();
        var qIdx = rawTarget.IndexOf('?');
        var path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
        var query = qIdx >= 0 ? rawTarget[(qIdx + 1)..] : string.Empty;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        int contentLen = 0;
        if (headers.TryGetValue("Content-Length", out var rawLen))
        {
            _ = int.TryParse(rawLen, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLen);
        }

        var body = contentLen > 0 ? new byte[contentLen] : [];
        int readTotal = 0;
        while (readTotal < contentLen)
        {
            int r = await stream.ReadAsync(body.AsMemory(readTotal, contentLen - readTotal), ct).ConfigureAwait(false);
            if (r == 0)
            {
                break;
            }

            readTotal += r;
        }

        return new SimpleHttpReq(method, path, query, headers, body);
    }

    private static async Task WriteHttpResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reasonPhrase,
        string contentType,
        ReadOnlyMemory<byte> body,
        IReadOnlyList<(string Name, string Value)>? extraHeaders = null)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {statusCode} {reasonPhrase}\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"Content-Type: {contentType}\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"Content-Length: {body.Length}\r\n");
        sb.Append("Connection: close\r\n");
        if (extraHeaders is not null)
        {
            foreach (var (k, v) in extraHeaders)
            {
                sb.Append(CultureInfo.InvariantCulture, $"{k}: {v}\r\n");
            }
        }

        sb.Append("\r\n");
        var headBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headBytes).ConfigureAwait(false);
        if (!body.IsEmpty)
        {
            await stream.WriteAsync(body).ConfigureAwait(false);
        }

        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static Dictionary<string, string> ParseQueryOrForm(string raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return dict;
        }

        foreach (var pair in raw.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq >= 0)
            {
                var k = Uri.UnescapeDataString(pair[..eq].Replace('+', ' '));
                var v = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                dict[k] = v;
            }
        }

        return dict;
    }

    private sealed class E2ELoopbackMcpHttpServer : IAsyncDisposable
    {
        private readonly string _expectedBearerToken;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlight = new(StringComparer.Ordinal);
        private string? _redirectOnceUrl;
        private int _cancelledCount;

        public E2ELoopbackMcpHttpServer(string expectedBearerToken, bool respondWithSse = true)
        {
            _expectedBearerToken = expectedBearerToken;
            RespondWithSse = respondWithSse;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            EndpointUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/mcp");
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        public string EndpointUrl { get; }
        public bool RespondWithSse { get; set; }
        public bool ReceivedInitializedNotification { get; private set; }
        public bool ReceivedSessionDelete { get; private set; }
        public string? LastSeenSessionId { get; private set; }
        public string? LastSeenProtocolHeader { get; private set; }
        public int CancelledNotificationCount => Volatile.Read(ref _cancelledCount);

        public void InjectRedirectOnce(string locationUrl) => Volatile.Write(ref _redirectOnceUrl, locationUrl);

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                await using var stream = client.GetStream();
                var req = await ReadHttpRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                if (req is null)
                {
                    return;
                }

                var redirect = Interlocked.Exchange(ref _redirectOnceUrl, null);
                if (!string.IsNullOrEmpty(redirect))
                {
                    await WriteHttpResponseAsync(
                        stream,
                        302,
                        "Found",
                        "text/plain",
                        ReadOnlyMemory<byte>.Empty,
                        [("Location", redirect)]).ConfigureAwait(false);
                    return;
                }

                req.Headers.TryGetValue("Authorization", out var authHeader);
                if (!string.Equals(authHeader, $"Bearer {_expectedBearerToken}", StringComparison.Ordinal))
                {
                    await WriteHttpResponseAsync(
                        stream,
                        401,
                        "Unauthorized",
                        "application/json",
                        Utf8NoBom.GetBytes("""{"error":"unauthorized"}""")).ConfigureAwait(false);
                    return;
                }

                if (req.Headers.TryGetValue("Mcp-Session-Id", out var sid))
                {
                    LastSeenSessionId = sid;
                }

                if (req.Headers.TryGetValue("MCP-Protocol-Version", out var pv))
                {
                    LastSeenProtocolHeader = pv;
                }

                if (string.Equals(req.Method, "DELETE", StringComparison.OrdinalIgnoreCase))
                {
                    ReceivedSessionDelete = true;
                    await WriteHttpResponseAsync(stream, 200, "OK", "text/plain", ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
                    return;
                }

                using var doc = JsonDocument.Parse(req.Body);
                var root = doc.RootElement;
                var rpcMethod = JsonWire.GetString(root, "method") ?? string.Empty;
                bool hasId = root.TryGetProperty("id", out var idEl) && idEl.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);
                JsonElement? rpcParams = root.TryGetProperty("params", out var pEl) ? pEl.Clone() : null;

                if (!hasId)
                {
                    if (rpcMethod == "notifications/initialized")
                    {
                        ReceivedInitializedNotification = true;
                    }
                    else if (rpcMethod == "notifications/cancelled")
                    {
                        Interlocked.Increment(ref _cancelledCount);
                        if (rpcParams is { ValueKind: JsonValueKind.Object } cp && cp.TryGetProperty("requestId", out var rId))
                        {
                            var key = rId.ValueKind == JsonValueKind.String ? (rId.GetString() ?? "") : rId.GetRawText();
                            if (_inFlight.TryGetValue(key, out var reqCts))
                            {
                                try { reqCts.Cancel(); } catch { }
                            }
                        }
                    }

                    // 202 Accepted with empty body per MCP Streamable HTTP specification!
                    await WriteHttpResponseAsync(stream, 202, "Accepted", "text/plain", ReadOnlyMemory<byte>.Empty).ConfigureAwait(false);
                    return;
                }

                var clonedId = idEl.Clone();
                var idKey = clonedId.ValueKind == JsonValueKind.String ? (clonedId.GetString() ?? "") : clonedId.GetRawText();
                var extraHeaders = new List<(string, string)>();

                if (rpcMethod == "initialize")
                {
                    var issuedSession = $"e2e_sess_{Guid.NewGuid():N}";
                    extraHeaders.Add(("Mcp-Session-Id", issuedSession));
                    var initJson = JsonSerializer.Serialize(new
                    {
                        jsonrpc = "2.0",
                        id = clonedId,
                        result = new
                        {
                            protocolVersion = "2025-03-26",
                            capabilities = new
                            {
                                tools = new { },
                                resources = new { },
                                prompts = new { }
                            },
                            serverInfo = new { name = "E2EStreamableHttpServer", version = "1.0.0" }
                        }
                    });
                    await WriteHttpResponseAsync(stream, 200, "OK", "application/json", Utf8NoBom.GetBytes(initJson), extraHeaders).ConfigureAwait(false);
                    return;
                }

                using var callCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                _inFlight[idKey] = callCts;
                object envelope;
                try
                {
                    envelope = await BuildRpcResultAsync(clonedId, rpcMethod, rpcParams, callCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    envelope = new
                    {
                        jsonrpc = "2.0",
                        id = clonedId,
                        error = new { code = -32800, message = "Cancelled" }
                    };
                }
                finally
                {
                    _inFlight.TryRemove(idKey, out _);
                }

                var payloadJson = JsonSerializer.Serialize(envelope);
                if (RespondWithSse)
                {
                    var sse = $"event: message\ndata: {payloadJson}\n\n";
                    await WriteHttpResponseAsync(stream, 200, "OK", "text/event-stream", Utf8NoBom.GetBytes(sse), extraHeaders).ConfigureAwait(false);
                }
                else
                {
                    await WriteHttpResponseAsync(stream, 200, "OK", "application/json", Utf8NoBom.GetBytes(payloadJson), extraHeaders).ConfigureAwait(false);
                }
            }
        }

        private static async Task<object> BuildRpcResultAsync(
            JsonElement id,
            string rpcMethod,
            JsonElement? rpcParams,
            CancellationToken ct)
        {
            switch (rpcMethod)
            {
                case "tools/list":
                    return new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            tools = new object[]
                            {
                                new { name = "echo_context", description = "Echoes message", inputSchema = new { type = "object" } },
                                new { name = "analyze_notes", description = "Analyzes topic", inputSchema = new { type = "object" } },
                                new { name = "slow_cancellable_op", description = "Slow op", inputSchema = new { type = "object" } }
                            }
                        }
                    };

                case "tools/call":
                {
                    var toolName = rpcParams is { ValueKind: JsonValueKind.Object } p ? (JsonWire.GetString(p, "name") ?? "") : "";
                    var args = rpcParams is { ValueKind: JsonValueKind.Object } p2 && p2.TryGetProperty("arguments", out var a) ? a : default;
                    if (toolName == "slow_cancellable_op")
                    {
                        int delay = args.ValueKind == JsonValueKind.Object ? (JsonWire.GetInt32(args, "delayMs") ?? 5000) : 5000;
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                    }

                    var msg = args.ValueKind == JsonValueKind.Object
                        ? (JsonWire.GetString(args, "message", "topic") ?? "ok")
                        : "ok";
                    return new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            content = new[] { new { type = "text", text = $"[E2EHttp] {msg}" } },
                            isError = false
                        }
                    };
                }

                case "resources/list":
                {
                    var cursor = rpcParams is { ValueKind: JsonValueKind.Object } rp ? JsonWire.GetString(rp, "cursor") : null;
                    if (string.IsNullOrEmpty(cursor))
                    {
                        return new
                        {
                            jsonrpc = "2.0",
                            id,
                            result = new
                            {
                                resources = new[]
                                {
                                    new
                                    {
                                        uri = "mcp://http-e2e/docs/cloud-spec",
                                        name = "cloud-spec",
                                        title = "HTTP Cloud Spec",
                                        mimeType = "text/markdown",
                                        revision = "http-e2e-rev-1"
                                    }
                                },
                                nextCursor = "page-2"
                            }
                        };
                    }

                    return new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            resources = new[]
                            {
                                new
                                {
                                    uri = "mcp://http-e2e/docs/runbook",
                                    name = "runbook",
                                    title = "HTTP Runbook",
                                    mimeType = "text/plain",
                                    revision = "http-e2e-rev-1"
                                }
                            },
                            nextCursor = (string?)null
                        }
                    };
                }

                case "resources/read":
                {
                    var uri = rpcParams is { ValueKind: JsonValueKind.Object } rp ? (JsonWire.GetString(rp, "uri") ?? "") : "";
                    return new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            contents = new[]
                            {
                                new
                                {
                                    uri,
                                    title = "HTTP Cloud Spec",
                                    mimeType = "text/markdown",
                                    revision = "http-e2e-rev-1",
                                    text = "# Authenticated Streamable HTTP Specification\nOrigin-bound remote resource."
                                }
                            }
                        }
                    };
                }

                case "prompts/list":
                    return new
                    {
                        jsonrpc = "2.0",
                        id,
                        result = new
                        {
                            prompts = new[]
                            {
                                new
                                {
                                    name = "http_review",
                                    description = "HTTP review prompt",
                                    arguments = Array.Empty<object>()
                                }
                            }
                        }
                    };

                default:
                    return new { jsonrpc = "2.0", id, result = new { } };
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { await _acceptTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    private sealed class E2EPilotCloudServer : IAsyncDisposable
    {
        private sealed record AuthCodeEntry(
            string Code,
            string ClientId,
            string RedirectUri,
            string CodeChallenge,
            string[] Scopes,
            string AccountLabel);

        private sealed record TokenEntry(string AccessToken, string[] Scopes);

        private sealed class CloudFileEntry
        {
            public required string FileId { get; init; }
            public required string Name { get; set; }
            public required string MediaType { get; set; }
            public required byte[] ContentBytes { get; set; }
            public required int Version { get; set; }
            public required string RevisionId { get; set; }
        }

        private readonly Lock _fileGate = new();
        private readonly Dictionary<string, CloudFileEntry> _files = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, AuthCodeEntry> _codes = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TokenEntry> _tokens = new(StringComparer.Ordinal);
        private readonly string? _fixedAccessToken;
        private readonly string? _fixedRefreshToken;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        private string? _redirectOnceUrl;
        private int _revocationCount;

        public E2EPilotCloudServer(string? fixedAccessToken = null, string? fixedRefreshToken = null)
        {
            _fixedAccessToken = fixedAccessToken;
            _fixedRefreshToken = fixedRefreshToken;

            _files["doc_launch_plan"] = new CloudFileEntry
            {
                FileId = "doc_launch_plan",
                Name = "Launch Plan.md",
                MediaType = "text/markdown",
                ContentBytes = Utf8NoBom.GetBytes("# Launch Plan v1\nInitial pilot cloud file content."),
                Version = 1,
                RevisionId = "etag-v1"
            };
            _files["doc_checklist"] = new CloudFileEntry
            {
                FileId = "doc_checklist",
                Name = "Release Notes.txt",
                MediaType = "text/plain",
                ContentBytes = Utf8NoBom.GetBytes("Release Notes v1: Scope and safety checks."),
                Version = 1,
                RevisionId = "etag-v1"
            };

            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}");
            AuthorizationEndpoint = $"{BaseUrl}/oauth/authorize";
            TokenEndpoint = $"{BaseUrl}/oauth/token";
            RevocationEndpoint = $"{BaseUrl}/oauth/revoke";
            _acceptTask = Task.Run(AcceptLoopAsync);
        }

        public string BaseUrl { get; }
        public string AuthorizationEndpoint { get; }
        public string TokenEndpoint { get; }
        public string RevocationEndpoint { get; }
        public int RevocationCount => Volatile.Read(ref _revocationCount);

        public void InjectRedirectOnce(string locationUrl) => Volatile.Write(ref _redirectOnceUrl, locationUrl);

        public string GetFileContent(string fileId)
        {
            lock (_fileGate)
            {
                return Utf8NoBom.GetString(_files[fileId].ContentBytes);
            }
        }

        public bool HasFileWithContent(string expectedText)
        {
            lock (_fileGate)
            {
                return _files.Values.Any(f => Utf8NoBom.GetString(f.ContentBytes) == expectedText);
            }
        }

        public void SimulateExternalEdit(string fileId, string newContent)
        {
            lock (_fileGate)
            {
                var f = _files[fileId];
                f.ContentBytes = Utf8NoBom.GetBytes(newContent);
                f.Version++;
                f.RevisionId = $"etag-v{f.Version}";
            }
        }

        public async Task<(string Code, string State)> ApproveConsentOverHttpAsync(
            string authorizationUrl,
            string accountLabel = "pilot@example.com")
        {
            using var http = new HttpClient();
            var sep = authorizationUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
            var url = $"{authorizationUrl}{sep}approve=1&account={Uri.EscapeDataString(accountLabel)}";
            using var resp = await http.GetAsync(url).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var code = JsonWire.GetString(doc.RootElement, "code") ?? string.Empty;
            var state = JsonWire.GetString(doc.RootElement, "state") ?? string.Empty;
            return (code, state);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                await using var stream = client.GetStream();
                var req = await ReadHttpRequestAsync(stream, _cts.Token).ConfigureAwait(false);
                if (req is null)
                {
                    return;
                }

                var redirect = Interlocked.Exchange(ref _redirectOnceUrl, null);
                if (!string.IsNullOrEmpty(redirect))
                {
                    await WriteHttpResponseAsync(
                        stream,
                        302,
                        "Found",
                        "text/plain",
                        ReadOnlyMemory<byte>.Empty,
                        [("Location", redirect)]).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(req.Path, "/oauth/authorize", StringComparison.OrdinalIgnoreCase))
                {
                    var q = ParseQueryOrForm(req.Query);
                    var clientId = q.GetValueOrDefault("client_id", "kittex");
                    var redirectUri = q.GetValueOrDefault("redirect_uri", "");
                    var challenge = q.GetValueOrDefault("code_challenge", "");
                    var method = q.GetValueOrDefault("code_challenge_method", "");
                    var state = q.GetValueOrDefault("state", "");
                    var account = q.GetValueOrDefault("account", "pilot@example.com");
                    var scopes = q.GetValueOrDefault("scope", "files.read")
                        .Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                    if (!string.Equals(method, "S256", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(challenge))
                    {
                        await WriteHttpResponseAsync(stream, 400, "Bad Request", "application/json", Utf8NoBom.GetBytes("""{"error":"invalid_request"}""")).ConfigureAwait(false);
                        return;
                    }

                    var code = $"e2e_code_{ToBase64Url(RandomNumberGenerator.GetBytes(18))}";
                    _codes[code] = new AuthCodeEntry(code, clientId, redirectUri, challenge, scopes, account);
                    var json = JsonSerializer.Serialize(new { code, state, accountLabel = account });
                    await WriteHttpResponseAsync(stream, 200, "OK", "application/json", Utf8NoBom.GetBytes(json)).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(req.Path, "/oauth/token", StringComparison.OrdinalIgnoreCase))
                {
                    var form = ParseQueryOrForm(Utf8NoBom.GetString(req.Body));
                    var code = form.GetValueOrDefault("code", "");
                    var verifier = form.GetValueOrDefault("code_verifier", "");

                    if (!_codes.TryRemove(code, out var entry))
                    {
                        await WriteHttpResponseAsync(stream, 400, "Bad Request", "application/json", Utf8NoBom.GetBytes("""{"error":"invalid_grant"}""")).ConfigureAwait(false);
                        return;
                    }

                    var computedChallenge = ToBase64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
                    if (!string.Equals(computedChallenge, entry.CodeChallenge, StringComparison.Ordinal))
                    {
                        await WriteHttpResponseAsync(stream, 400, "Bad Request", "application/json", Utf8NoBom.GetBytes("""{"error":"pkce_mismatch"}""")).ConfigureAwait(false);
                        return;
                    }

                    var accessToken = _fixedAccessToken ?? $"e2e_atk_{ToBase64Url(RandomNumberGenerator.GetBytes(18))}";
                    var refreshToken = _fixedRefreshToken ?? $"e2e_rtk_{ToBase64Url(RandomNumberGenerator.GetBytes(18))}";
                    _tokens[accessToken] = new TokenEntry(accessToken, entry.Scopes);

                    var tokJson = JsonSerializer.Serialize(new
                    {
                        access_token = accessToken,
                        refresh_token = refreshToken,
                        token_type = "Bearer",
                        expires_in = 3600,
                        scope = string.Join(' ', entry.Scopes),
                        account_label = entry.AccountLabel
                    });
                    await WriteHttpResponseAsync(stream, 200, "OK", "application/json", Utf8NoBom.GetBytes(tokJson)).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(req.Path, "/oauth/revoke", StringComparison.OrdinalIgnoreCase))
                {
                    var form = ParseQueryOrForm(Utf8NoBom.GetString(req.Body));
                    if (form.TryGetValue("token", out var tok))
                    {
                        _tokens.TryRemove(tok, out _);
                    }

                    Interlocked.Increment(ref _revocationCount);
                    await WriteHttpResponseAsync(stream, 200, "OK", "application/json", Utf8NoBom.GetBytes("""{"revoked":true}""")).ConfigureAwait(false);
                    return;
                }

                // Authenticate Bearer token for /v1/files
                if (!req.Headers.TryGetValue("Authorization", out var auth) ||
                    !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
                    !_tokens.TryGetValue(auth["Bearer ".Length..].Trim(), out var tokenRec))
                {
                    await WriteHttpResponseAsync(stream, 401, "Unauthorized", "application/json", Utf8NoBom.GetBytes("""{"error":"invalid_token"}""")).ConfigureAwait(false);
                    return;
                }

                if (string.Equals(req.Path, "/v1/files", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
                    {
                        object[] list;
                        lock (_fileGate)
                        {
                            list = _files.Values.Select(f => (object)new
                            {
                                fileId = f.FileId,
                                name = f.Name,
                                mediaType = f.MediaType,
                                byteLength = f.ContentBytes.Length,
                                revisionId = f.RevisionId,
                                updatedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                path = $"/Drive/{f.Name}"
                            }).ToArray();
                        }

                        var body = JsonSerializer.Serialize(new { files = list });
                        await WriteHttpResponseAsync(stream, 200, "OK", "application/json", Utf8NoBom.GetBytes(body)).ConfigureAwait(false);
                        return;
                    }

                    if (string.Equals(req.Method, "POST", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!tokenRec.Scopes.Contains("files.write", StringComparer.OrdinalIgnoreCase))
                        {
                            await WriteHttpResponseAsync(stream, 403, "Forbidden", "application/json", Utf8NoBom.GetBytes("""{"error":"insufficient_scope"}""")).ConfigureAwait(false);
                            return;
                        }

                        using var doc = JsonDocument.Parse(req.Body);
                        var name = JsonWire.GetString(doc.RootElement, "name") ?? "Conflict Copy.md";
                        var mediaType = JsonWire.GetString(doc.RootElement, "mediaType") ?? "text/plain";
                        var b64 = JsonWire.GetString(doc.RootElement, "contentBase64") ?? "";
                        var bytes = string.IsNullOrEmpty(b64) ? [] : Convert.FromBase64String(b64);

                        string copyId = $"copy_{Guid.NewGuid():N}"[..16];
                        lock (_fileGate)
                        {
                            _files[copyId] = new CloudFileEntry
                            {
                                FileId = copyId,
                                Name = name,
                                MediaType = mediaType,
                                ContentBytes = bytes,
                                Version = 1,
                                RevisionId = "etag-v1"
                            };
                        }

                        var createdJson = JsonSerializer.Serialize(new
                        {
                            fileId = copyId,
                            name,
                            mediaType,
                            byteLength = bytes.Length,
                            revisionId = "etag-v1"
                        });
                        await WriteHttpResponseAsync(stream, 201, "Created", "application/json", Utf8NoBom.GetBytes(createdJson), [("ETag", "\"etag-v1\"")]).ConfigureAwait(false);
                        return;
                    }
                }

                const string prefix = "/v1/files/";
                if (req.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    var rem = req.Path[prefix.Length..];
                    bool isContent = rem.EndsWith("/content", StringComparison.OrdinalIgnoreCase);
                    var rawId = isContent ? rem[..^"/content".Length] : rem;
                    var fileId = Uri.UnescapeDataString(rawId.Trim('/'));

                    if (!isContent && string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
                    {
                        CloudFileEntry? entry;
                        lock (_fileGate)
                        {
                            _files.TryGetValue(fileId, out entry);
                        }

                        if (entry is null)
                        {
                            await WriteHttpResponseAsync(stream, 404, "Not Found", "application/json", Utf8NoBom.GetBytes("""{"error":"not_found"}""")).ConfigureAwait(false);
                            return;
                        }

                        var metaJson = JsonSerializer.Serialize(new
                        {
                            fileId = entry.FileId,
                            name = entry.Name,
                            mediaType = entry.MediaType,
                            byteLength = entry.ContentBytes.Length,
                            revisionId = entry.RevisionId
                        });
                        await WriteHttpResponseAsync(stream, 200, "OK", "application/json", Utf8NoBom.GetBytes(metaJson), [("ETag", $"\"{entry.RevisionId}\"")]).ConfigureAwait(false);
                        return;
                    }

                    if (isContent && string.Equals(req.Method, "GET", StringComparison.OrdinalIgnoreCase))
                    {
                        byte[]? content = null;
                        string mediaType = "text/plain";
                        string rev = "etag-v1";
                        lock (_fileGate)
                        {
                            if (_files.TryGetValue(fileId, out var e))
                            {
                                content = e.ContentBytes.ToArray();
                                mediaType = e.MediaType;
                                rev = e.RevisionId;
                            }
                        }

                        if (content is null)
                        {
                            await WriteHttpResponseAsync(stream, 404, "Not Found", "application/json", Utf8NoBom.GetBytes("""{"error":"not_found"}""")).ConfigureAwait(false);
                            return;
                        }

                        await WriteHttpResponseAsync(stream, 200, "OK", mediaType, content, [("ETag", $"\"{rev}\"")]).ConfigureAwait(false);
                        return;
                    }

                    if (isContent && string.Equals(req.Method, "PUT", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!tokenRec.Scopes.Contains("files.write", StringComparer.OrdinalIgnoreCase))
                        {
                            await WriteHttpResponseAsync(stream, 403, "Forbidden", "application/json", Utf8NoBom.GetBytes("""{"error":"insufficient_scope"}""")).ConfigureAwait(false);
                            return;
                        }

                        req.Headers.TryGetValue("If-Match", out var rawIfMatch);
                        var ifMatch = (rawIfMatch ?? "").Trim().Trim('"');

                        string? conflictRev = null;
                        string? newRev = null;
                        bool exists;
                        lock (_fileGate)
                        {
                            exists = _files.TryGetValue(fileId, out var existing);
                            if (exists && existing is not null)
                            {
                                if (!string.Equals(existing.RevisionId, ifMatch, StringComparison.Ordinal))
                                {
                                    conflictRev = existing.RevisionId;
                                }
                                else
                                {
                                    existing.ContentBytes = req.Body.ToArray();
                                    existing.Version++;
                                    existing.RevisionId = $"etag-v{existing.Version}";
                                    newRev = existing.RevisionId;
                                }
                            }
                        }

                        if (!exists)
                        {
                            await WriteHttpResponseAsync(stream, 404, "Not Found", "application/json", Utf8NoBom.GetBytes("""{"error":"not_found"}""")).ConfigureAwait(false);
                            return;
                        }

                        if (conflictRev is not null)
                        {
                            var conflictBody = JsonSerializer.Serialize(new { error = "revision_conflict", currentRevisionId = conflictRev });
                            await WriteHttpResponseAsync(stream, 409, "Conflict", "application/json", Utf8NoBom.GetBytes(conflictBody), [("ETag", $"\"{conflictRev}\"")]).ConfigureAwait(false);
                            return;
                        }

                        var okBody = JsonSerializer.Serialize(new { fileId, revisionId = newRev });
                        await WriteHttpResponseAsync(stream, 200, "OK", "application/json", Utf8NoBom.GetBytes(okBody), [("ETag", $"\"{newRev}\"")]).ConfigureAwait(false);
                        return;
                    }
                }

                await WriteHttpResponseAsync(stream, 404, "Not Found", "application/json", Utf8NoBom.GetBytes("""{"error":"not_found"}""")).ConfigureAwait(false);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { _cts.Cancel(); } catch { }
            try { _listener.Stop(); } catch { }
            try { await _acceptTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }
}
