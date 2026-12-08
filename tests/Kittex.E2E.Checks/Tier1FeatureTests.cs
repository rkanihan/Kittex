using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public static class Tier1FeatureTests
{
    public static IReadOnlyList<E2ETestCase> GetTests() =>
    [
        // ==================== F1 (5 tests) ====================
        new(
            "T1-F1-01",
            1,
            ["F1"],
            "Client status probes compatible Win32 codex & claude-code executables, preserves workspace path, and reports route badges",
            async ctx =>
            {
                var codexExe = ctx.CreateMockClientExe("codex-bin", "codex-cli 9.4.2");
                var claudeExe = ctx.CreateMockClientExe("claude-bin", "2.3.1 (Claude Code)");

                var codexResp = await ctx.SingleAsync("client-status", new Dictionary<string, string?>
                {
                    ["client"] = "codex",
                    ["workspace"] = ctx.WorkspaceDir,
                    ["exe"] = codexExe
                });
                var codexData = ctx.RequireOk(codexResp, "client-status codex");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(codexData, "availability"), "available"), "Codex client should be available.");
                ctx.Contains(JsonWire.GetString(codexData, "detectedVersion"), "9.4.2", "Detected codex version");
                ctx.EqualPath(JsonWire.GetString(codexData, "preservedWorkspacePath"), ctx.WorkspaceDir, "Codex preserved workspace");
                ctx.Equal(JsonWire.GetString(codexData, "routeBadge"), "Subscription session", "Codex route badge");

                var claudeResp = await ctx.BatchAsync("client-status", new Dictionary<string, string?>
                {
                    ["client"] = "claude-code",
                    ["workspace"] = ctx.WorkspaceDir,
                    ["exe"] = claudeExe
                });
                var claudeData = ctx.RequireOk(claudeResp, "client-status claude-code");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(claudeData, "availability"), "available"), "Claude Code client should be available.");
                ctx.Contains(JsonWire.GetString(claudeData, "detectedVersion"), "2.3.1", "Detected Claude version");
                ctx.EqualPath(JsonWire.GetString(claudeData, "preservedWorkspacePath"), ctx.WorkspaceDir, "Claude preserved workspace");
                ctx.Equal(JsonWire.GetString(claudeData, "routeBadge"), "External handoff", "Claude Code route badge");
            }),

        new(
            "T1-F1-02",
            1,
            ["F1"],
            "Connection save persists native chat, subscription session, external handoff, and Gemini/DeepSeek/Grok providers with route badges",
            async ctx =>
            {
                var openAiResp = await ctx.SingleAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-openai",
                    ["name"] = "Work OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["access-kind"] = "native_chat",
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-test-openai-key"
                });
                var openAi = ctx.RequireOk(openAiResp, "save openai");
                ctx.Equal(JsonWire.GetString(openAi, "id"), "conn-openai", "OpenAI id");
                ctx.Equal(JsonWire.GetString(openAi, "routeBadge"), "Native chat", "OpenAI routeBadge");
                ctx.Equal(JsonWire.GetBool(openAi, "hasStoredSecret"), true, "OpenAI hasStoredSecret");

                var geminiResp = await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-gemini",
                    ["name"] = "Gemini Dev Project",
                    ["provider"] = "gemini",
                    ["model"] = "gemini-2.5-pro",
                    ["access-kind"] = "native_chat",
                    ["billing-kind"] = "work_api",
                    ["account-tier"] = "paid_tier_1",
                    ["api-key"] = "AIzaSyTestGeminiKey"
                });
                var gemini = ctx.RequireOk(geminiResp, "save gemini");
                ctx.Equal(JsonWire.GetString(gemini, "provider"), "gemini", "Gemini provider");
                ctx.Equal(JsonWire.GetString(gemini, "routeBadge"), "Native chat", "Gemini routeBadge");

                var codexResp = await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-codex",
                    ["name"] = "ChatGPT Plus Codex",
                    ["provider"] = "codex",
                    ["model"] = "codex-mini",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                });
                var codex = ctx.RequireOk(codexResp, "save codex");
                ctx.Equal(JsonWire.GetString(codex, "routeBadge"), "Subscription session", "Codex routeBadge");

                var handoffResp = await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-claude-code",
                    ["name"] = "Claude Max Handoff",
                    ["provider"] = "claude-code",
                    ["model"] = "claude-sonnet-4",
                    ["access-kind"] = "external_handoff",
                    ["billing-kind"] = "personal_subscription"
                });
                var handoff = ctx.RequireOk(handoffResp, "save claude-code");
                ctx.Equal(JsonWire.GetString(handoff, "routeBadge"), "External handoff", "Claude Code routeBadge");
            }),

        new(
            "T1-F1-03",
            1,
            ["F1"],
            "Connection list enumerates saved multi-provider profiles and survives cold CLI restart",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "c-deepseek",
                    ["name"] = "DeepSeek API",
                    ["provider"] = "deepseek",
                    ["model"] = "deepseek-chat",
                    ["billing-kind"] = "personal_api",
                    ["api-key"] = "sk-ds-123"
                }), "save deepseek");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "c-grok",
                    ["name"] = "xAI Grok API",
                    ["provider"] = "grok",
                    ["model"] = "grok-3",
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "xai-test-123"
                }), "save grok");

                await ctx.RestartAsync();

                var listData = ctx.RequireOk(await ctx.SingleAsync("connection-list"), "connection-list after restart");
                var connections = JsonWire.GetArray(listData, "connections");
                var ids = JsonWire.ExtractStringsOrSubProps(connections, "id");
                ctx.Require(ids.Contains("c-deepseek", StringComparer.Ordinal), "Listed connections must contain c-deepseek.");
                ctx.Require(ids.Contains("c-grok", StringComparer.Ordinal), "Listed connections must contain c-grok.");
            }),

        new(
            "T1-F1-04",
            1,
            ["F1"],
            "Connection lifecycle transitions across cancel, expire, revoke, exhaust-quota, and activate",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-life",
                    ["name"] = "Session Lifecycle Profile",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                }), "save conn-life");

                (string Action, string ExpectedState)[] steps =
                [
                    ("cancel", "cancelled"),
                    ("expire", "expired"),
                    ("revoke", "revoked"),
                    ("exhaust-quota", "quota_exhausted"),
                    ("activate", "active")
                ];

                foreach (var (action, expectedState) in steps)
                {
                    var data = ctx.RequireOk(await ctx.BatchAsync("connection-lifecycle", new Dictionary<string, string?>
                    {
                        ["id"] = "conn-life",
                        ["action"] = action
                    }), $"lifecycle {action}");

                    ctx.Equal(JsonWire.GetBool(data, "removed"), false, $"removed flag on {action}");
                    ctx.Require(
                        JsonWire.TokenEquals(JsonWire.GetString(data, "lifecycleState"), expectedState),
                        $"Expected lifecycleState '{expectedState}' after action '{action}', got '{JsonWire.GetString(data, "lifecycleState")}'.");
                }
            }),

        new(
            "T1-F1-05",
            1,
            ["F1"],
            "Connection lifecycle remove deletes profile and clears stored secret",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-remove",
                    ["name"] = "Removable OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4o-mini",
                    ["api-key"] = "sk-removable-secret"
                }), "save conn-remove");

                var remData = ctx.RequireOk(await ctx.BatchAsync("connection-lifecycle", new Dictionary<string, string?>
                {
                    ["id"] = "conn-remove",
                    ["action"] = "remove"
                }), "remove conn-remove");

                ctx.Equal(JsonWire.GetBool(remData, "removed"), true, "removed == true");
                ctx.Equal(JsonWire.GetBool(remData, "hasStoredSecret"), false, "hasStoredSecret cleared after removal");

                var listData = ctx.RequireOk(await ctx.BatchAsync("connection-list"), "connection-list");
                var ids = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(listData, "connections"), "id");
                ctx.Require(!ids.Contains("conn-remove", StringComparer.Ordinal), "Removed connection must not appear in connection-list.");
            }),

        // ==================== F2 (5 tests) ====================
        new(
            "T1-F2-01",
            1,
            ["F2"],
            "Save custom OpenAI-compatible loopback endpoint with normalized scheme://host:port origin",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                var data = ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "local-1",
                    ["name"] = "Local Llama Server",
                    ["provider"] = "compatible",
                    ["model"] = "qwen2.5-coder",
                    ["endpoint-url"] = $"{server.BaseUrl}/v1",
                    ["billing-kind"] = "local_endpoint"
                }), "save compatible endpoint");

                ctx.Equal(JsonWire.GetString(data, "endpointOrigin"), server.Origin, "Normalized endpointOrigin");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(data, "billingKind"), "local_endpoint"), "billingKind local_endpoint");
            }),

        new(
            "T1-F2-02",
            1,
            ["F2"],
            "Endpoint probe discovers advertised models and baseline text+streaming capabilities over loopback",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                server.ConfigureModelsAndCapabilities(
                    models: ["qwen-local-7b", "deepseek-r1-distill"],
                    capabilities: new LoopbackCapabilities(Text: true, Streaming: true, Vision: false, Tools: false));

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "probe-1",
                    ["name"] = "Loopback Probe",
                    ["provider"] = "compatible",
                    ["model"] = "qwen-local-7b",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["api-key"] = "sk-local-probe-key"
                }), "save probe-1");

                var probeData = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "probe-1"
                }), "endpoint-probe");

                ctx.Equal(JsonWire.GetString(probeData, "endpointOrigin"), server.Origin, "Probe endpointOrigin");
                var models = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(probeData, "models"), "id", "name");
                ctx.Require(models.Contains("qwen-local-7b", StringComparer.Ordinal), "Probed models must include qwen-local-7b.");
                ctx.Require(models.Contains("deepseek-r1-distill", StringComparer.Ordinal), "Probed models must include deepseek-r1-distill.");

                JsonWire.TryGetProp(probeData, "capabilities", out var caps);
                ctx.Equal(JsonWire.GetBool(caps, "text"), true, "capabilities.text");
                ctx.Equal(JsonWire.GetBool(caps, "streaming"), true, "capabilities.streaming");
                ctx.Require(
                    server.Requests.Any(r => r.AuthorizationHeader == "Bearer sk-local-probe-key"),
                    "Loopback server should receive Bearer authorization header from configured origin.");
            }),

        new(
            "T1-F2-03",
            1,
            ["F2"],
            "Endpoint stream delivers chunked SSE tokens from loopback server and assembles replyText",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                server.ConfigureStreamReply(["Warm ", "plum ", "blossom ", "tea."], chunkDelayMs: 5);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "stream-1",
                    ["name"] = "Loopback Stream",
                    ["provider"] = "compatible",
                    ["model"] = "local-kittex-model",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "local_endpoint"
                }), "save stream-1");

                var streamData = ctx.RequireOk(await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "stream-1",
                    ["prompt"] = "Brew tea please"
                }), "endpoint-stream");

                ctx.Equal(JsonWire.GetString(streamData, "replyText"), "Warm plum blossom tea.", "Assembled SSE replyText");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(streamData, "threadId"), "Generated threadId");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(streamData, "turnId"), "Generated turnId");
                var status = JsonWire.GetString(streamData, "status");
                ctx.Require(
                    JsonWire.TokenEquals(status, "complete") || JsonWire.TokenEquals(status, "completed"),
                    $"Expected complete status, got '{status}'.");
            }),

        new(
            "T1-F2-04",
            1,
            ["F2"],
            "Endpoint stream persists turns in conversations.db on disk and continues same thread across cold CLI restart",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                server.ConfigureStreamReply(["First ", "persisted ", "reply."]);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "persist-conn",
                    ["name"] = "Persist Loopback",
                    ["provider"] = "compatible",
                    ["model"] = "local-kittex-model",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "local_endpoint"
                }), "save persist-conn");

                var firstTurn = ctx.RequireOk(await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "persist-conn",
                    ["prompt"] = "First turn before restart"
                }), "first endpoint-stream");

                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(firstTurn, "threadId"), "First turn threadId");
                var firstTurnId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(firstTurn, "turnId"), "First turn turnId");

                await ctx.RestartAsync();

                var dbPath = Path.Combine(ctx.ProfileDir, "conversations.db");
                ctx.Require(File.Exists(dbPath), $"Expected conversations.db at '{dbPath}'.");
                var sizeAfterFirst = new FileInfo(dbPath).Length;
                ctx.Require(sizeAfterFirst > 0, "conversations.db must be non-empty after first turn.");

                server.ClearRequests();
                server.ConfigureStreamReply(["Second ", "cold-start ", "reply."]);

                var secondTurn = ctx.RequireOk(await ctx.SingleAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "persist-conn",
                    ["thread-id"] = threadId,
                    ["prompt"] = "Second turn after cold restart"
                }), "second endpoint-stream after cold restart");

                ctx.Equal(JsonWire.GetString(secondTurn, "threadId"), threadId, "Thread continuity across restart");
                var secondTurnId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(secondTurn, "turnId"), "Second turnId");
                ctx.NotEqual(secondTurnId, firstTurnId, "Second turn must receive a distinct turnId");
                ctx.Equal(JsonWire.GetString(secondTurn, "replyText"), "Second cold-start reply.", "Second replyText");
                ctx.Require(
                    server.Requests.Any(r => r.Body.Contains("First turn before restart", StringComparison.Ordinal)),
                    "Second stream after cold restart should include persisted prior turn history in request payload.");
            }),

        new(
            "T1-F2-05",
            1,
            ["F2"],
            "Progressive capability probe enables vision, attachments, tools, citations, and audio when advertised",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                server.ConfigureModelsAndCapabilities(
                    models: ["omni-local-v1"],
                    capabilities: new LoopbackCapabilities(
                        Text: true,
                        Streaming: true,
                        Vision: true,
                        Attachments: true,
                        Tools: true,
                        Citations: true,
                        Audio: true));

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "omni-conn",
                    ["name"] = "Omni Local",
                    ["provider"] = "compatible",
                    ["model"] = "omni-local-v1",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "local_endpoint"
                }), "save omni-conn");

                var probe = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "omni-conn"
                }), "probe omni-conn");

                JsonWire.TryGetProp(probe, "capabilities", out var caps);
                ctx.Equal(JsonWire.GetBool(caps, "vision"), true, "capabilities.vision");
                ctx.Equal(JsonWire.GetBool(caps, "attachments"), true, "capabilities.attachments");
                ctx.Equal(JsonWire.GetBool(caps, "tools"), true, "capabilities.tools");
                ctx.Equal(JsonWire.GetBool(caps, "citations"), true, "capabilities.citations");
                ctx.Equal(JsonWire.GetBool(caps, "audio"), true, "capabilities.audio");
            }),

        // ==================== F3 (5 tests) ====================
        new(
            "T1-F3-01",
            1,
            ["F3"],
            "Destination switch from personal subscription to work API surfaces confirmation preview with shared turn count and cost summary",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "personal-sub",
                    ["name"] = "Personal Plus",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                }), "save personal-sub");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "work-api",
                    ["name"] = "Acme Corp OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["access-kind"] = "native_chat",
                    ["billing-kind"] = "work_api"
                }), "save work-api");

                var unconfirmed = await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "personal-sub",
                    ["to"] = "work-api",
                    ["shared-turns"] = "3",
                    ["confirmed"] = "false"
                });

                var err = ctx.RequireError(unconfirmed, "confirmation_required", "unconfirmed personal->work switch");
                var hasPreview = JsonWire.TryGetProp(err, "preview", out var preview) ||
                                 JsonWire.TryGetProp(unconfirmed.Root, "preview", out preview);
                ctx.Require(hasPreview && preview.ValueKind == JsonValueKind.Object, "Confirmation error must include preview object.");
                ctx.Equal(JsonWire.GetInt32(preview, "sharedContextTurnCount", "sharedTurns"), 3, "Preview sharedContextTurnCount");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(preview, "dataDestinationLabel", "destinationDisplayName"), "Preview destination label");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(preview, "costSummary", "costAndPrivacySummary"), "Preview cost summary");
            }),

        new(
            "T1-F3-02",
            1,
            ["F3"],
            "Confirmed destination switch from personal subscription to work API updates activeConnectionId",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "p-sub",
                    ["name"] = "Personal Sub",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                }), "save p-sub");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "w-api",
                    ["name"] = "Work Anthropic",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-sonnet-4",
                    ["access-kind"] = "native_chat",
                    ["billing-kind"] = "work_api"
                }), "save w-api");

                var switched = ctx.RequireOk(await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "p-sub",
                    ["to"] = "w-api",
                    ["shared-turns"] = "2",
                    ["confirmed"] = "true"
                }), "confirmed destination-switch");

                ctx.Equal(JsonWire.GetString(switched, "activeConnectionId"), "w-api", "activeConnectionId updated");
                ctx.Require(JsonWire.GetBool(switched, "requiresConfirmation") is not null, "requiresConfirmation boolean present");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(switched, "billingKind"), "work_api"), "billingKind == work_api");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(switched, "dataDestinationLabel"), "dataDestinationLabel populated");
            }),

        new(
            "T1-F3-03",
            1,
            ["F3"],
            "Initial connection activation with from omitted activates target without requiring confirmation",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "work-init",
                    ["name"] = "Work OpenAI Initial",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "work_api"
                }), "save work-init");

                var switched = ctx.RequireOk(await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["to"] = "work-init"
                }), "initial destination activation");

                ctx.Equal(JsonWire.GetBool(switched, "requiresConfirmation"), false, "Initial activation requiresConfirmation == false");
                ctx.Equal(JsonWire.GetString(switched, "activeConnectionId"), "work-init", "activeConnectionId == work-init");
            }),

        new(
            "T1-F3-04",
            1,
            ["F3"],
            "Confirmed switch after subscription quota exhaustion reports blocksAutomaticPaidFallback and switches cleanly",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "quota-sub",
                    ["name"] = "Quota Exhausted Plus",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription",
                    ["lifecycle"] = "quota_exhausted"
                }), "save quota-sub");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "paid-api",
                    ["name"] = "Paid API Fallback",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "personal_api"
                }), "save paid-api");

                var switched = ctx.RequireOk(await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "quota-sub",
                    ["to"] = "paid-api",
                    ["quota-exhausted"] = "true",
                    ["shared-turns"] = "4",
                    ["confirmed"] = "true"
                }), "confirmed quota switch");

                ctx.Equal(JsonWire.GetBool(switched, "blocksAutomaticPaidFallback"), true, "blocksAutomaticPaidFallback == true");
                ctx.Equal(JsonWire.GetString(switched, "activeConnectionId"), "paid-api", "activeConnectionId == paid-api");
            }),

        new(
            "T1-F3-05",
            1,
            ["F3"],
            "Provider verification matrix HTML document exists and records routes, versions, capabilities, limits, and fallbacks",
            ctx =>
            {
                var matrixPath = Path.Combine(ctx.RepoRoot, "docs", "provider-verification-matrix.html");
                ctx.Require(File.Exists(matrixPath), $"Expected '{matrixPath}' to exist.");
                var html = File.ReadAllText(matrixPath, Encoding.UTF8);
                ctx.Contains(html, "<table", "Matrix HTML must contain a <table>", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Codex", "Matrix must document Codex route", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Claude", "Matrix must document Claude route", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Gemini", "Matrix must document Gemini route", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "DeepSeek", "Matrix must document DeepSeek route", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Grok", "Matrix must document Grok route", StringComparison.OrdinalIgnoreCase);
                return Task.CompletedTask;
            }),

        // ==================== F4 (5 tests) ====================
        new(
            "T1-F4-01",
            1,
            ["F4"],
            "Project create persists name, rootPath, and instructions in workspace.db and sets activeProjectId",
            async ctx =>
            {
                var created = ctx.RequireOk(await ctx.SingleAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Kittex Architecture",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = "Prefer immutable records and offline determinism."
                }), "project-create");

                var id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(created, "id"), "Created project id");
                ctx.Equal(JsonWire.GetString(created, "name"), "Kittex Architecture", "Project name");
                ctx.EqualPath(JsonWire.GetString(created, "rootPath"), ctx.WorkspaceDir, "Project rootPath");
                ctx.Equal(JsonWire.GetString(created, "instructions"), "Prefer immutable records and offline determinism.", "Project instructions");
                ctx.Equal(JsonWire.GetString(created, "activeProjectId"), id, "activeProjectId matches created project");
                ctx.Require(File.Exists(Path.Combine(ctx.ProfileDir, "workspace.db")), "workspace.db created in profile directory");
            }),

        new(
            "T1-F4-02",
            1,
            ["F4"],
            "Project list reflects multiple projects and tracks activeProjectId",
            async ctx =>
            {
                var p1 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Alpha Workspace",
                    ["root-path"] = ctx.CreateSubdirectory("alpha")
                }), "create Alpha");
                var p1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p1, "id"), "Alpha id");

                var p2 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Beta Workspace",
                    ["root-path"] = ctx.CreateSubdirectory("beta")
                }), "create Beta");
                var p2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p2, "id"), "Beta id");

                var list = ctx.RequireOk(await ctx.BatchAsync("project-list"), "project-list");
                ctx.Equal(JsonWire.GetString(list, "activeProjectId"), p2Id, "Latest created/switched project is active");
                var ids = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(list, "projects"), "id");
                ctx.Require(ids.Contains(p1Id, StringComparer.Ordinal) && ids.Contains(p2Id, StringComparer.Ordinal), "Both projects present in project-list.");
            }),

        new(
            "T1-F4-03",
            1,
            ["F4"],
            "Project update modifies name and instructions and persists across cold restart",
            async ctx =>
            {
                var created = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Initial Name",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = "Old instructions"
                }), "project-create");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(created, "id"), "project id");

                var updated = ctx.RequireOk(await ctx.BatchAsync("project-update", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["name"] = "Updated Name",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = "Updated C# 14 instructions"
                }), "project-update");

                ctx.Equal(JsonWire.GetString(updated, "name"), "Updated Name", "Updated name");
                ctx.Equal(JsonWire.GetString(updated, "instructions"), "Updated C# 14 instructions", "Updated instructions");

                await ctx.RestartAsync();
                var list = ctx.RequireOk(await ctx.BatchAsync("project-list"), "project-list after restart");
                var match = JsonWire.GetArray(list, "projects")
                    .FirstOrDefault(el => JsonWire.GetString(el, "id") == pid);
                ctx.Equal(JsonWire.GetString(match, "name"), "Updated Name", "Persisted name after restart");
                ctx.Equal(JsonWire.GetString(match, "instructions"), "Updated C# 14 instructions", "Persisted instructions after restart");
            }),

        new(
            "T1-F4-04",
            1,
            ["F4"],
            "Thread create binds conversation thread and draft to project and surfaces in project-switch",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Thread Scope Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var thread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Design Discussion",
                    ["private"] = "false",
                    ["draft"] = "Unsent draft text"
                }), "thread-create");

                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(thread, "threadId"), "threadId");
                ctx.Equal(JsonWire.GetString(thread, "projectId"), pid, "Bound projectId");
                ctx.Equal(JsonWire.GetBool(thread, "isPrivate"), false, "isPrivate == false");
                ctx.Equal(JsonWire.GetString(thread, "draft"), "Unsent draft text", "Saved draft");

                var switched = ctx.RequireOk(await ctx.BatchAsync("project-switch", new Dictionary<string, string?>
                {
                    ["project-id"] = pid
                }), "project-switch");
                var threadIds = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(switched, "threadIds"), "id", "threadId");
                ctx.Require(threadIds.Contains(tid, StringComparer.Ordinal), "project-switch threadIds must include bound thread.");
            }),

        new(
            "T1-F4-05",
            1,
            ["F4"],
            "Private thread creation sets isPrivate=true scoped to project",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Privacy Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var privThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Confidential Thread",
                    ["private"] = "true"
                }), "thread-create private");

                ctx.Equal(JsonWire.GetBool(privThread, "isPrivate"), true, "isPrivate == true");
                ctx.Equal(JsonWire.GetString(privThread, "projectId"), pid, "projectId matches");
            }),

        // ==================== F5 (5 tests) ====================
        new(
            "T1-F5-01",
            1,
            ["F5"],
            "Explorer list performs lazy single-level enumeration of project root without flattening grandchildren",
            async ctx =>
            {
                File.WriteAllText(Path.Combine(ctx.WorkspaceDir, "README.md"), "# Kittex");
                var subDir = Path.Combine(ctx.WorkspaceDir, "src");
                Directory.CreateDirectory(subDir);
                File.WriteAllText(Path.Combine(subDir, "Nested.cs"), "class Nested {}");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Explorer Root Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var listData = ctx.RequireOk(await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = ""
                }), "explorer-list root");

                var entries = JsonWire.GetArray(listData, "entries");
                var names = JsonWire.ExtractStringsOrSubProps(entries, "name");
                ctx.Require(names.Contains("README.md", StringComparer.Ordinal), "Root listing contains README.md");
                ctx.Require(names.Contains("src", StringComparer.Ordinal), "Root listing contains src directory");
                ctx.Require(!names.Contains("Nested.cs", StringComparer.Ordinal), "Lazy single-level listing must NOT flatten Nested.cs into root.");
            }),

        new(
            "T1-F5-02",
            1,
            ["F5"],
            "Explorer list enumerates target subdirectory entries with accurate byteLength and isDirectory",
            async ctx =>
            {
                var subDir = Path.Combine(ctx.WorkspaceDir, "docs");
                Directory.CreateDirectory(subDir);
                var payload = Encoding.UTF8.GetBytes("Spec content 12345");
                File.WriteAllBytes(Path.Combine(subDir, "guide.txt"), payload);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Explorer Subdir",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var subList = ctx.RequireOk(await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "docs"
                }), "explorer-list docs");

                var entries = JsonWire.GetArray(subList, "entries");
                ctx.Equal(entries.Count, 1, "Exactly 1 file in docs/");
                ctx.Equal(JsonWire.GetString(entries[0], "name"), "guide.txt", "Entry name");
                ctx.Equal(JsonWire.GetBool(entries[0], "isDirectory"), false, "isDirectory == false");
                ctx.Equal(JsonWire.GetInt64(entries[0], "byteLength"), payload.LongLength, "byteLength matches");
            }),

        new(
            "T1-F5-03",
            1,
            ["F5"],
            "Explorer filter finds matching nested entries case-insensitively and honors limit",
            async ctx =>
            {
                Directory.CreateDirectory(Path.Combine(ctx.WorkspaceDir, "nested"));
                File.WriteAllText(Path.Combine(ctx.WorkspaceDir, "README_Main.md"), "a");
                File.WriteAllText(Path.Combine(ctx.WorkspaceDir, "nested", "readme_sub.md"), "b");
                File.WriteAllText(Path.Combine(ctx.WorkspaceDir, "nested", "unrelated.txt"), "c");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Filter Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var filtered = ctx.RequireOk(await ctx.BatchAsync("explorer-filter", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "readme"
                }), "explorer-filter readme");

                var names = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(filtered, "entries"), "name");
                ctx.Equal(names.Count, 2, "Should match both readme files");
                ctx.Require(!names.Contains("unrelated.txt", StringComparer.Ordinal), "Must exclude unrelated.txt");

                var limited = ctx.RequireOk(await ctx.BatchAsync("explorer-filter", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "readme",
                    ["limit"] = "1"
                }), "explorer-filter limit 1");
                ctx.Equal(JsonWire.GetArray(limited, "entries").Count, 1, "Limit=1 respected");
            }),

        new(
            "T1-F5-04",
            1,
            ["F5"],
            "Explorer action supports rename, move into subdirectory, and safe trash",
            async ctx =>
            {
                var origFile = Path.Combine(ctx.WorkspaceDir, "draft.txt");
                File.WriteAllText(origFile, "Important notes");
                var archiveDir = Path.Combine(ctx.WorkspaceDir, "archive");
                Directory.CreateDirectory(archiveDir);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "File Actions Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var ren = ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "rename",
                    ["path"] = "draft.txt",
                    ["target"] = "final.txt"
                }), "rename");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(ren, "action"), "rename"), "action == rename");
                ctx.Require(File.Exists(Path.Combine(ctx.WorkspaceDir, "final.txt")), "final.txt exists on disk");

                ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "move",
                    ["path"] = "final.txt",
                    ["target"] = "archive"
                }), "move");
                var movedPath = Path.Combine(archiveDir, "final.txt");
                ctx.Require(File.Exists(movedPath), "final.txt moved into archive/");

                var trashed = ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "trash",
                    ["path"] = Path.Combine("archive", "final.txt")
                }), "trash");
                ctx.Equal(JsonWire.GetBool(trashed, "trashed"), true, "trashed == true");
                ctx.Require(!File.Exists(movedPath), "Trashed file removed from active workspace location");
            }),

        new(
            "T1-F5-05",
            1,
            ["F5"],
            "Explorer action reveal returns explorer.exe and /select arguments without blocking on GUI",
            async ctx =>
            {
                var targetFile = Path.Combine(ctx.WorkspaceDir, "reveal_me.md");
                File.WriteAllText(targetFile, "hello");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Reveal Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var rev = ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "reveal",
                    ["path"] = "reveal_me.md"
                }), "reveal");

                var exe = ctx.NotNullOrWhiteSpace(JsonWire.GetString(rev, "revealExecutable"), "revealExecutable");
                ctx.Contains(exe, "explorer.exe", "Uses explorer.exe", StringComparison.OrdinalIgnoreCase);
                var args = ctx.NotNullOrWhiteSpace(JsonWire.GetString(rev, "revealArguments"), "revealArguments");
                ctx.Contains(args, "/select", "Passes /select argument", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(args, "reveal_me.md", "Targets reveal_me.md", StringComparison.OrdinalIgnoreCase);
            }),

        // ==================== F6 (5 tests) ====================
        new(
            "T1-F6-01",
            1,
            ["F6"],
            "Asset import mode copy stores managed copy with displayLabel 'Project copy' and SHA-256 hash",
            async ctx =>
            {
                var srcPath = Path.Combine(ctx.ExternalDir, "copy_source.txt");
                var bytes = Encoding.UTF8.GetBytes("Project copy content payload");
                File.WriteAllBytes(srcPath, bytes);
                var expectedSha = BinaryFixtures.ComputeSha256Hex(bytes);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Copy Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imported = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = srcPath
                }), "asset-import copy");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(imported, "linkKind"), "project_copy"), "linkKind == project_copy");
                ctx.Equal(JsonWire.GetString(imported, "displayLabel"), "Project copy", "displayLabel == 'Project copy'");
                ctx.Equal(JsonWire.GetString(imported, "sha256")?.ToLowerInvariant(), expectedSha, "SHA-256 matches");
                ctx.Equal(JsonWire.GetInt32(imported, "revisionNumber"), 1, "Initial revisionNumber == 1");
                var resolvedPath = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imported, "resolvedPath"), "resolvedPath");
                ctx.NotEqual(Path.GetFullPath(resolvedPath), Path.GetFullPath(srcPath), "Project copy must live in managed storage, not source path");
                ctx.Require(File.Exists(resolvedPath), "Managed copy file exists on disk");
            }),

        new(
            "T1-F6-02",
            1,
            ["F6"],
            "Asset import mode link keeps external file in place with displayLabel 'External link'",
            async ctx =>
            {
                var extPath = Path.Combine(ctx.ExternalDir, "linked_spec.md");
                File.WriteAllText(extPath, "# External Linked Spec");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Link Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imported = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = extPath
                }), "asset-import link");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(imported, "linkKind"), "external_link"), "linkKind == external_link");
                ctx.Equal(JsonWire.GetString(imported, "displayLabel"), "External link", "displayLabel == 'External link'");
                ctx.Equal(
                    Path.GetFullPath(ctx.NotNullOrWhiteSpace(JsonWire.GetString(imported, "resolvedPath"), "resolvedPath")),
                    Path.GetFullPath(extPath),
                    "External link resolvedPath points directly to external source file");
            }),

        new(
            "T1-F6-03",
            1,
            ["F6"],
            "Asset import mode library stores content-addressed blob at <profileDir>/library/<sha256>",
            async ctx =>
            {
                var libSrc = Path.Combine(ctx.ExternalDir, "shared_handbook.md");
                var bytes = Encoding.UTF8.GetBytes("Reusable library original content");
                File.WriteAllBytes(libSrc, bytes);
                var expectedSha = BinaryFixtures.ComputeSha256Hex(bytes);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Library Project 1",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imported = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "library",
                    ["source-path"] = libSrc
                }), "asset-import library");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(imported, "linkKind"), "library_reference"), "linkKind == library_reference");
                ctx.Equal(JsonWire.GetString(imported, "displayLabel"), "Shared library", "displayLabel == 'Shared library'");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(imported, "libraryItemId"), "libraryItemId populated");

                var libraryDir = Path.Combine(ctx.ProfileDir, "library");
                ctx.Require(Directory.Exists(libraryDir), $"Expected library directory at '{libraryDir}'.");
                var expectedBlob = Path.Combine(libraryDir, expectedSha);
                var matchingBlobs = Directory.GetFiles(libraryDir, "*", SearchOption.AllDirectories)
                    .Where(f => Path.GetFileName(f).StartsWith(expectedSha, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                ctx.Require(File.Exists(expectedBlob) || matchingBlobs.Length == 1, $"Expected content-addressed blob '{expectedSha}' in library directory.");
            }),

        new(
            "T1-F6-04",
            1,
            ["F6"],
            "Attaching library-id to a second project shares the content-addressed original with zero physical duplication",
            async ctx =>
            {
                var libSrc = Path.Combine(ctx.ExternalDir, "corpus.txt");
                var bytes = Encoding.UTF8.GetBytes("Shared corpus across two projects — zero copy duplication!");
                File.WriteAllBytes(libSrc, bytes);
                var sha = BinaryFixtures.ComputeSha256Hex(bytes);

                var p1 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "P1" }), "P1");
                var p2 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "P2" }), "P2");
                var pid1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p1, "id"), "pid1");
                var pid2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p2, "id"), "pid2");

                var imp1 = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid1,
                    ["mode"] = "library",
                    ["source-path"] = libSrc
                }), "import P1");
                var libId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp1, "libraryItemId"), "libraryItemId");

                var imp2 = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid2,
                    ["mode"] = "library",
                    ["library-id"] = libId
                }), "attach P2 by library-id");

                ctx.Equal(JsonWire.GetString(imp2, "libraryItemId"), libId, "Second project references same libraryItemId");
                ctx.Equal(JsonWire.GetString(imp2, "displayLabel"), "Shared library", "Second project displayLabel");
                ctx.Equal(
                    JsonWire.GetString(imp1, "resolvedPath"),
                    JsonWire.GetString(imp2, "resolvedPath"),
                    "Both projects resolve to the exact same physical library blob");

                var libraryFiles = Directory.GetFiles(Path.Combine(ctx.ProfileDir, "library"), "*", SearchOption.AllDirectories)
                    .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                ctx.Equal(libraryFiles.Length, 1, $"Expected exactly 1 physical blob in library/ for SHA {sha}");
            }),

        new(
            "T1-F6-05",
            1,
            ["F6"],
            "Asset list enumerates project assets with all three distinct displayLabel badges",
            async ctx =>
            {
                var fCopy = Path.Combine(ctx.ExternalDir, "a_copy.txt");
                var fLink = Path.Combine(ctx.ExternalDir, "b_link.txt");
                var fLib = Path.Combine(ctx.ExternalDir, "c_lib.txt");
                File.WriteAllText(fCopy, "copy");
                File.WriteAllText(fLink, "link");
                File.WriteAllText(fLib, "lib");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "Badges" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?> { ["project-id"] = pid, ["mode"] = "copy", ["source-path"] = fCopy }), "copy");
                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?> { ["project-id"] = pid, ["mode"] = "link", ["source-path"] = fLink }), "link");
                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?> { ["project-id"] = pid, ["mode"] = "library", ["source-path"] = fLib }), "lib");

                var list = ctx.RequireOk(await ctx.BatchAsync("asset-list", new Dictionary<string, string?> { ["project-id"] = pid }), "asset-list");
                var assets = JsonWire.GetArray(list, "assets");
                ctx.Equal(assets.Count, 3, "3 assets in project");

                var labels = JsonWire.ExtractStringsOrSubProps(assets, "displayLabel");
                ctx.Require(labels.Contains("Project copy", StringComparer.Ordinal), "Contains 'Project copy'");
                ctx.Require(labels.Contains("External link", StringComparer.Ordinal), "Contains 'External link'");
                ctx.Require(labels.Contains("Shared library", StringComparer.Ordinal), "Contains 'Shared library'");
            }),

        // ==================== F7 (5 tests) ====================
        new(
            "T1-F7-01",
            1,
            ["F7"],
            "Asset refresh on unchanged external file retains revisionNumber 1 and healthStatus ok",
            async ctx =>
            {
                var extFile = Path.Combine(ctx.ExternalDir, "stable.txt");
                File.WriteAllText(extFile, "Unchanged text");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "Rev1" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = extFile
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");
                var sha1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "sha256"), "sha256");

                var refreshed = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid
                }), "asset-refresh");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(refreshed, "healthStatus"), "ok"), "healthStatus == ok");
                ctx.Equal(JsonWire.GetInt32(refreshed, "revisionNumber"), 1, "revisionNumber == 1");
                ctx.Equal(JsonWire.GetString(refreshed, "sha256"), sha1, "sha256 unchanged");
            }),

        new(
            "T1-F7-02",
            1,
            ["F7"],
            "Asset refresh on modified external file increments revisionNumber to 2 and records FileRevision history",
            async ctx =>
            {
                var extFile = Path.Combine(ctx.ExternalDir, "evolving.txt");
                File.WriteAllText(extFile, "Version 1 content");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "Rev2" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = extFile
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");
                var sha1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "sha256"), "sha1");

                File.WriteAllText(extFile, "Version 2 updated content!");

                var refreshed = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid
                }), "asset-refresh modified");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(refreshed, "healthStatus"), "modified_revision"), "healthStatus == modified_revision");
                ctx.Equal(JsonWire.GetInt32(refreshed, "revisionNumber"), 2, "revisionNumber incremented to 2");
                var sha2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(refreshed, "sha256"), "sha2");
                ctx.NotEqual(sha2, sha1, "New SHA-256 recorded");
                ctx.Equal(JsonWire.GetArray(refreshed, "revisions").Count, 2, "Revision history has 2 records");
            }),

        new(
            "T1-F7-03",
            1,
            ["F7"],
            "Asset refresh detects missing external linked file and sets healthStatus to missing_external",
            async ctx =>
            {
                var extFile = Path.Combine(ctx.ExternalDir, "vanishing.txt");
                File.WriteAllText(extFile, "Will be moved");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "MissingCheck" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = extFile
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                File.Delete(extFile);

                var refreshed = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid
                }), "asset-refresh missing");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(refreshed, "healthStatus"), "missing_external"), "healthStatus == missing_external");
            }),

        new(
            "T1-F7-04",
            1,
            ["F7"],
            "Asset relink scan-dir locates moved external file by matching SHA-256 hash",
            async ctx =>
            {
                var origPath = Path.Combine(ctx.ExternalDir, "relocatable.md");
                File.WriteAllText(origPath, "Unique SHA-256 relink target payload");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "ScanRelink" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = origPath
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                var newFolder = ctx.CreateSubdirectory("relocated-folder");
                var movedPath = Path.Combine(newFolder, "renamed_relocatable.md");
                File.Move(origPath, movedPath);
                File.WriteAllText(Path.Combine(newFolder, "decoy.md"), "Different hash decoy");

                var scanData = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid,
                    ["scan-dir"] = newFolder
                }), "asset-relink scan-dir");

                var candidates = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(scanData, "candidates"), "path", "fullPath", "resolvedPath");
                ctx.Require(
                    candidates.Any(c => string.Equals(Path.GetFullPath(c), Path.GetFullPath(movedPath), StringComparison.OrdinalIgnoreCase)),
                    "Scan candidates must include moved file with matching SHA-256.");
                ctx.Require(
                    !candidates.Any(c => c.EndsWith("decoy.md", StringComparison.OrdinalIgnoreCase)),
                    "Scan candidates must exclude decoy file with different hash.");
            }),

        new(
            "T1-F7-05",
            1,
            ["F7"],
            "Asset relink with new-path restores healthStatus to ok while preserving assetId and revisionNumber",
            async ctx =>
            {
                var origPath = Path.Combine(ctx.ExternalDir, "before_move.json");
                File.WriteAllText(origPath, """{"kittex":true}""");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "RelinkRestore" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = origPath
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                var afterMove = Path.Combine(ctx.CreateSubdirectory("moved-dest"), "after_move.json");
                File.Move(origPath, afterMove);

                ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?> { ["asset-id"] = aid }), "refresh missing");

                var relinked = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid,
                    ["new-path"] = afterMove
                }), "asset-relink new-path");

                ctx.Equal(JsonWire.GetBool(relinked, "relinked"), true, "relinked == true");
                ctx.Equal(JsonWire.GetString(relinked, "assetId", "id"), aid, "assetId preserved");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(relinked, "healthStatus"), "ok"), "healthStatus restored to ok");
                ctx.Equal(
                    Path.GetFullPath(ctx.NotNullOrWhiteSpace(JsonWire.GetString(relinked, "resolvedPath"), "resolvedPath")),
                    Path.GetFullPath(afterMove),
                    "resolvedPath updated to new location");
            }),

        // ==================== F8 (5 tests) ====================
        new(
            "T1-F8-01",
            1,
            ["F8"],
            "Preview load renders local UTF-8 text/code file with lineCount and non-truncated content",
            async ctx =>
            {
                var codePath = Path.Combine(ctx.WorkspaceDir, "Sample.cs");
                File.WriteAllText(codePath, "namespace Demo;\npublic record Cat(string Name);\n", Encoding.UTF8);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Text Preview Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var prev = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "Sample.cs"
                }), "preview-load text");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(prev, "kind"), "text"), "kind == text");
                ctx.Contains(JsonWire.GetString(prev, "textContent"), "public record Cat", "textContent contains source");
                ctx.Require((JsonWire.GetInt32(prev, "lineCount") ?? 0) >= 2, "lineCount >= 2");
                ctx.Equal(JsonWire.GetBool(prev, "truncated"), false, "truncated == false");
            }),

        new(
            "T1-F8-02",
            1,
            ["F8"],
            "Preview load parses dimensions and mediaType for PNG, JPEG, GIF, BMP (2x1), and WebP raster images",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Image Preview Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                (string FileName, byte[] Bytes, string ExpectedMimePart, int Width, int Height)[] cases =
                [
                    ("dot.png", BinaryFixtures.Png1x1.ToArray(), "png", 1, 1),
                    ("dot.jpg", BinaryFixtures.Jpeg1x1.ToArray(), "jpeg", 1, 1),
                    ("dot.gif", BinaryFixtures.Gif1x1.ToArray(), "gif", 1, 1),
                    ("wide.bmp", BinaryFixtures.Bmp2x1.ToArray(), "bmp", 2, 1),
                    ("dot.webp", BinaryFixtures.Webp1x1.ToArray(), "webp", 1, 1)
                ];

                foreach (var (fileName, bytes, mimePart, expectedW, expectedH) in cases)
                {
                    File.WriteAllBytes(Path.Combine(ctx.WorkspaceDir, fileName), bytes);
                    var prev = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = fileName
                    }), $"preview-load {fileName}");

                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(prev, "kind"), "image"), $"{fileName} kind == image");
                    ctx.Contains(JsonWire.GetString(prev, "mediaType"), mimePart, $"{fileName} mediaType", StringComparison.OrdinalIgnoreCase);
                    ctx.Equal(JsonWire.GetInt32(prev, "imageWidth"), expectedW, $"{fileName} imageWidth");
                    ctx.Equal(JsonWire.GetInt32(prev, "imageHeight"), expectedH, $"{fileName} imageHeight");
                }
            }),

        new(
            "T1-F8-03",
            1,
            ["F8"],
            "Preview load bounded LRU cache reports fromCache=false on cold read and fromCache=true on cached hit",
            async ctx =>
            {
                File.WriteAllText(Path.Combine(ctx.WorkspaceDir, "cached.md"), "# Cached Markdown");
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Cache Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var first = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "cached.md"
                }), "first preview-load");
                ctx.Equal(JsonWire.GetBool(first, "fromCache"), false, "First load fromCache == false");

                var second = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "cached.md"
                }), "second preview-load");
                ctx.Equal(JsonWire.GetBool(second, "fromCache"), true, "Second load fromCache == true");
            }),

        new(
            "T1-F8-04",
            1,
            ["F8"],
            "Annotation save and list persist text-range offsets and revision binding",
            async ctx =>
            {
                var txtPath = Path.Combine(ctx.WorkspaceDir, "spec.txt");
                File.WriteAllText(txtPath, "0123456789 Kittex Workspace Spec");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Text Annotation Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = txtPath
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                var saved = ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "11",
                    ["end-offset"] = "17",
                    ["selected-text"] = "Kittex",
                    ["note"] = "Core product name"
                }), "annotation-save text");

                var annId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(saved, "annotationId", "id"), "annotationId");
                ctx.Equal(JsonWire.GetBool(saved, "isStale"), false, "isStale == false");
                ctx.Equal(JsonWire.GetInt32(saved, "startOffset"), 11, "startOffset == 11");
                ctx.Equal(JsonWire.GetInt32(saved, "endOffset"), 17, "endOffset == 17");

                var listed = ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid
                }), "annotation-list");
                var anns = JsonWire.GetArray(listed, "annotations");
                ctx.Equal(anns.Count, 1, "1 saved annotation");
                ctx.Equal(JsonWire.GetString(anns[0], "annotationId", "id"), annId, "Listed annotationId matches");
            }),

        new(
            "T1-F8-05",
            1,
            ["F8"],
            "Annotation save and list persist normalized [0,1] image-region coordinates across restart",
            async ctx =>
            {
                var imgPath = Path.Combine(ctx.WorkspaceDir, "diagram.png");
                File.WriteAllBytes(imgPath, BinaryFixtures.Png1x1);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Image Annotation Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = imgPath
                }), "import image");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                var saved = ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "image",
                    ["x"] = "0.15",
                    ["y"] = "0.25",
                    ["width"] = "0.5",
                    ["height"] = "0.4",
                    ["note"] = "Header badge region"
                }), "annotation-save image");

                ctx.Equal(JsonWire.GetBool(saved, "isStale"), false, "isStale == false");
                JsonWire.TryGetProp(saved, ["region", "imageRegion"], out var region);
                ctx.Require(Math.Abs((JsonWire.GetDouble(region, "x") ?? -1) - 0.15) < 1e-6, "region.x == 0.15");
                ctx.Require(Math.Abs((JsonWire.GetDouble(region, "width") ?? -1) - 0.5) < 1e-6, "region.width == 0.5");

                await ctx.RestartAsync();
                var listed = ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid
                }), "annotation-list after restart");
                ctx.Equal(JsonWire.GetArray(listed, "annotations").Count, 1, "Image annotation survives restart");
            }),

        // ==================== F9 (5 tests) ====================
        new(
            "T1-F9-01",
            1,
            ["F9"],
            "Search query indexes workspace files in SQLite FTS5 and returns ranked snippet hits",
            async ctx =>
            {
                var docPath = Path.Combine(ctx.WorkspaceDir, "architecture_notes.md");
                File.WriteAllText(docPath, "The BlossomPlumTokenizer processes streaming deltas deterministically.");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "FTS Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = docPath
                }), "import doc");

                var search = ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "BlossomPlumTokenizer",
                    ["reindex"] = "true"
                }), "search-query");

                var hits = JsonWire.GetArray(search, "hits");
                ctx.Require(hits.Count >= 1, "Expected at least 1 FTS5 hit for BlossomPlumTokenizer.");
                ctx.Contains(JsonWire.GetString(hits[0], "snippet"), "BlossomPlumTokenizer", "Snippet contains matched term", StringComparison.OrdinalIgnoreCase);
            }),

        new(
            "T1-F9-02",
            1,
            ["F9"],
            "Memory pin persists source-backed fact in project scope",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Memory Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var pinned = ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = "Target framework is net10.0 with locked NuGet restore.",
                    ["source-kind"] = "note",
                    ["source-id"] = "note-001",
                    ["source-label"] = "Engineering Notes"
                }), "memory-pin project");

                ctx.NotNullOrWhiteSpace(JsonWire.GetString(pinned, "memoryId", "id"), "memoryId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(pinned, "scope"), "project"), "scope == project");
                ctx.Equal(JsonWire.GetString(pinned, "projectId"), pid, "projectId matches");
                ctx.Equal(JsonWire.GetBool(pinned, "isPinned"), true, "isPinned == true");
            }),

        new(
            "T1-F9-03",
            1,
            ["F9"],
            "Memory pin persists user-approved fact in optional personal scope without project binding",
            async ctx =>
            {
                var pinned = ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "personal",
                    ["fact"] = "User prefers concise code blocks and warm paper theme.",
                    ["source-kind"] = "turn",
                    ["source-id"] = "turn-42",
                    ["source-label"] = "Onboarding Turn"
                }), "memory-pin personal");

                ctx.NotNullOrWhiteSpace(JsonWire.GetString(pinned, "memoryId", "id"), "memoryId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(pinned, "scope"), "personal"), "scope == personal");
                ctx.Require(string.IsNullOrEmpty(JsonWire.GetString(pinned, "projectId")), "Personal memory has null/empty projectId");
                ctx.Equal(JsonWire.GetBool(pinned, "isPinned"), true, "isPinned == true");
            }),

        new(
            "T1-F9-04",
            1,
            ["F9"],
            "Memory manage supports list, edit, and FTS search on updated fact text",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "EditMem" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var pinned = ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = "OriginalFactAlpha",
                    ["source-kind"] = "note",
                    ["source-id"] = "n1"
                }), "pin");
                var mid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pinned, "memoryId", "id"), "memoryId");

                var edited = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "edit",
                    ["memory-id"] = mid,
                    ["fact"] = "EditedFactOmega C# 14"
                }), "memory-manage edit");

                JsonWire.TryGetProp(edited, "memory", out var memObj);
                var updatedFact = memObj.ValueKind == JsonValueKind.Object
                    ? JsonWire.GetString(memObj, "factText", "fact")
                    : JsonWire.GetString(edited, "factText", "fact");
                ctx.Equal(updatedFact, "EditedFactOmega C# 14", "Edited factText");

                var found = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "search",
                    ["project-id"] = pid,
                    ["query"] = "EditedFactOmega"
                }), "memory-manage search");
                ctx.Equal(JsonWire.GetArray(found, "memories").Count, 1, "Edited fact searchable in memory_fts");
            }),

        new(
            "T1-F9-05",
            1,
            ["F9"],
            "Memory manage exports source-backed memories as valid JSON and Markdown",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "ExportMem" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = "ExportableMemoryFact_2026",
                    ["source-kind"] = "note",
                    ["source-id"] = "src-99",
                    ["source-label"] = "Spec Doc"
                }), "pin");

                var jsonExport = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "export",
                    ["project-id"] = pid,
                    ["format"] = "json"
                }), "export json");
                var jsonText = ctx.NotNullOrWhiteSpace(JsonWire.GetString(jsonExport, "exportedContent"), "JSON exportedContent");
                using (var parsed = JsonDocument.Parse(jsonText))
                {
                    ctx.Require(parsed.RootElement.ValueKind is JsonValueKind.Array or JsonValueKind.Object, "Exported JSON parses cleanly");
                }
                ctx.Contains(jsonText, "ExportableMemoryFact_2026", "JSON export contains fact");

                var mdExport = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "export",
                    ["project-id"] = pid,
                    ["format"] = "markdown"
                }), "export markdown");
                var mdText = ctx.NotNullOrWhiteSpace(JsonWire.GetString(mdExport, "exportedContent"), "Markdown exportedContent");
                ctx.Contains(mdText, "ExportableMemoryFact_2026", "Markdown export contains fact");
            }),

        // ==================== F10 (5 tests) ====================
        new(
            "T1-F10-01",
            1,
            ["F10"],
            "Outbound preview on standard project thread includes project instructions, project memories, and destination label",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "out-conn",
                    ["name"] = "Acme Work OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "work_api"
                }), "save out-conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Outbound Project",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = "Always cite exact file revisions."
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = "SqliteWalEnabledFact",
                    ["source-kind"] = "note",
                    ["source-id"] = "n1"
                }), "pin memory");

                var thread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Normal Thread",
                    ["private"] = "false"
                }), "thread-create");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(thread, "threadId"), "tid");

                var preview = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "out-conn",
                    ["prompt"] = "Summarize workspace rules"
                }), "outbound-preview");

                ctx.Equal(JsonWire.GetBool(preview, "isPrivateThread"), false, "isPrivateThread == false");
                ctx.Contains(JsonWire.GetString(preview, "includedInstructions"), "Always cite exact file revisions.", "includedInstructions");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(preview, "destinationLabel"), "destinationLabel");
                var memFacts = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(preview, "includedMemories"), "factText", "fact");
                ctx.Require(memFacts.Any(f => f.Contains("SqliteWalEnabledFact", StringComparison.Ordinal)), "Project memory included");
                ctx.Require((JsonWire.GetInt32(preview, "estimatedBytes") ?? 0) > 0, "estimatedBytes > 0");
                ctx.Require((JsonWire.GetInt32(preview, "estimatedTokens") ?? 0) > 0, "estimatedTokens > 0");
            }),

        new(
            "T1-F10-02",
            1,
            ["F10"],
            "Outbound preview on private thread omits automatic project instructions and memories and reports omittedItems",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "priv-conn",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "save conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Confidential Project",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = "TopSecretProjectInstruction_X9"
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = "TopSecretMemory_Y9",
                    ["source-kind"] = "note",
                    ["source-id"] = "n1"
                }), "pin");

                var privThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Private Chat",
                    ["private"] = "true"
                }), "private thread");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(privThread, "threadId"), "tid");

                var preview = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "priv-conn",
                    ["prompt"] = "Quick private question"
                }), "outbound-preview private");

                ctx.Equal(JsonWire.GetBool(preview, "isPrivateThread"), true, "isPrivateThread == true");
                ctx.Require(string.IsNullOrEmpty(JsonWire.GetString(preview, "includedInstructions")), "includedInstructions omitted on private thread");
                ctx.Equal(JsonWire.GetArray(preview, "includedMemories").Count, 0, "includedMemories empty on private thread");
                ctx.Require(JsonWire.GetArray(preview, "omittedItems").Count >= 1, "omittedItems explains private-thread omissions");
                ctx.DoesNotContain(JsonWire.GetString(preview, "serializedPayloadPreview"), "TopSecretProjectInstruction_X9", "Payload omits project instructions");
                ctx.DoesNotContain(JsonWire.GetString(preview, "serializedPayloadPreview"), "TopSecretMemory_Y9", "Payload omits project memories");
            }),

        new(
            "T1-F10-03",
            1,
            ["F10"],
            "Outbound preview includes explicitly selected workspace assets and opt-in personal memory",
            async ctx =>
            {
                var docFile = Path.Combine(ctx.WorkspaceDir, "selected_context.md");
                File.WriteAllText(docFile, "Explicitly attached context body.");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "sel-conn",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "save conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Explicit Context Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = docFile
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "personal",
                    ["fact"] = "OptInPersonalPreference_Z1",
                    ["source-kind"] = "note",
                    ["source-id"] = "p1"
                }), "pin personal");

                var thread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Asset Thread",
                    ["private"] = "false"
                }), "thread");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(thread, "threadId"), "tid");

                var preview = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "sel-conn",
                    ["prompt"] = "Review selected file",
                    ["asset-ids"] = aid,
                    ["include-personal-memory"] = "true"
                }), "outbound-preview explicit");

                var assetNames = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(preview, "includedAssets"), "fileName", "assetId", "id");
                ctx.Require(
                    assetNames.Contains("selected_context.md", StringComparer.Ordinal) || assetNames.Contains(aid, StringComparer.Ordinal),
                    "Selected asset included in outbound preview");
                var memFacts = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(preview, "includedMemories"), "factText", "fact");
                ctx.Require(memFacts.Any(f => f.Contains("OptInPersonalPreference_Z1", StringComparison.Ordinal)), "Opt-in personal memory included");
            }),

        new(
            "T1-F10-04",
            1,
            ["F10"],
            "Development checklist HTML displays 157 of 174 completed tasks and 8 of 11 milestones matching checked inputs",
            ctx =>
            {
                var checklistPath = Path.Combine(ctx.RepoRoot, "docs", "development-checklist.html");
                ctx.Require(File.Exists(checklistPath), $"Expected '{checklistPath}' to exist.");
                var parsed = ChecklistAuditor.ParseChecklistFile(checklistPath);

                ctx.Equal(parsed.Checkboxes.Count, 174, "Total checkbox inputs in development-checklist.html");
                var checkedCount = parsed.Checkboxes.Values.Count(static v => v);
                ctx.Equal(checkedCount, 157, "Checked checkbox count in development-checklist.html");
                ctx.Equal(parsed.TaskCountText, "157 of 174 tasks complete", "#task-count summary text");
                ctx.Equal(parsed.MilestoneCountText, "8 of 11 milestones complete", "#milestone-count summary text");
                ctx.Equal(parsed.ProgressValue, 157, "<progress value>");
                ctx.Equal(parsed.ProgressMax, 174, "<progress max>");
                return Task.CompletedTask;
            }),

        new(
            "T1-F10-05",
            1,
            ["F10"],
            "Release executable Kittex.exe exists with valid Win32 PE header and size",
            ctx =>
            {
                var publishedExe = Path.Combine(ctx.RepoRoot, "artifacts", "win-x64", "Kittex.exe");
                var exePath = File.Exists(ctx.TargetExe) ? ctx.TargetExe : publishedExe;
                ctx.Require(File.Exists(exePath), $"Expected Release executable at '{exePath}'.");
                var info = new FileInfo(exePath);
                ctx.Require(info.Length > 100_000, $"Expected Kittex.exe > 100 KB, got {info.Length} bytes.");

                Span<byte> header = stackalloc byte[512];
                using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var read = fs.Read(header);
                ctx.Require(read >= 64, "Readable DOS header");
                ctx.Equal(header[0], (byte)'M', "DOS MZ header[0]");
                ctx.Equal(header[1], (byte)'Z', "DOS MZ header[1]");

                var peOffset = BitConverter.ToInt32(header.Slice(0x3C, 4));
                ctx.Require(peOffset >= 64 && peOffset < 4096, $"Valid PE header offset {peOffset}");
                fs.Position = peOffset;
                Span<byte> peSig = stackalloc byte[4];
                ctx.Equal(fs.Read(peSig), 4, "Read PE signature");
                ctx.Require(peSig.SequenceEqual("PE\0\0"u8), "Valid PE\\0\\0 signature");
                return Task.CompletedTask;
            }),

        // ==================== F11 (5 tests) ====================
        new(
            "T1-F11-01",
            1,
            ["F11"],
            "Create Work task with bound thread and initial steps-json in single mode, then inspect via get and list",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("WorkPlanAlpha", ctx.WorkspaceDir);
                var threadData = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Work Plan Thread"
                }), "thread-create");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(threadData, "threadId", "id"), "threadId");

                var stepsJson = JsonSerializer.Serialize(new object[]
                {
                    new { title = "Inspect App.cs", kind = "read", targetPath = "src/App.cs", description = "Read baseline", operationId = "op-f11-1" },
                    new { title = "Patch App.cs", kind = "write", targetPath = "src/App.cs", description = "Apply update", operationId = "op-f11-2" }
                });

                var createData = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["title"] = "Initial Refactor Plan",
                    ["steps-json"] = stepsJson
                }), "work-task create");

                var createdTask = JsonWire.UnwrapObject(createData, "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(createdTask, "id", "taskId"), "taskId");
                ctx.Equal(JsonWire.GetString(createdTask, "projectId"), pid, "task.projectId");
                ctx.Equal(JsonWire.GetString(createdTask, "threadId"), tid, "task.threadId");
                ctx.Equal(JsonWire.GetString(createdTask, "title"), "Initial Refactor Plan", "task.title");

                var getData = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "work-task get");
                var fetchedTask = JsonWire.UnwrapObject(getData, "task");
                var steps = JsonWire.GetArray(fetchedTask, "steps");
                ctx.Equal(steps.Count, 2, "2 initial steps created");
                ctx.Equal(JsonWire.GetString(steps[0], "operationId"), "op-f11-1", "step[0].operationId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(steps[0], "kind"), "read"), "step[0].kind == read");
                ctx.Equal(JsonWire.GetString(steps[0], "targetPath"), "src/App.cs", "step[0].targetPath");
                ctx.Equal(JsonWire.GetString(steps[1], "operationId"), "op-f11-2", "step[1].operationId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(steps[1], "kind"), "write"), "step[1].kind == write");

                var history = JsonWire.GetArray(fetchedTask, "history", "historyEvents", "events");
                ctx.Require(history.Count >= 1, "Visible task creation history recorded");

                var listData = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid,
                    ["thread-id"] = tid
                }), "work-task list");
                var listedIds = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(listData, "tasks"), "id", "taskId");
                ctx.Require(listedIds.Contains(taskId, StringComparer.Ordinal), "work-task list includes created task");
            }),

        new(
            "T1-F11-02",
            1,
            ["F11"],
            "Editable pending step plan supports add, update, reorder (JSON array & CSV), and remove with visible history",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("EditablePlanProj", ctx.WorkspaceDir);
                var taskObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Editable Step Plan"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskObj, "id", "taskId"), "taskId");

                var s1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step One",
                    ["kind"] = "read",
                    ["target-path"] = "a.txt",
                    ["operation-id"] = "op-edit-1"
                }), "add s1"), "step");
                var s2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step Two",
                    ["kind"] = "note"
                }), "add s2"), "step");
                var s3 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step Three",
                    ["kind"] = "search"
                }), "add s3"), "step");

                var s1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s1, "id", "stepId"), "s1Id");
                var s2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s2, "id", "stepId"), "s2Id");
                var s3Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s3, "id", "stepId"), "s3Id");

                var updData = ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "update",
                    ["step-id"] = s2Id,
                    ["title"] = "Step Two Updated",
                    ["description"] = "Refined step details",
                    ["target-path"] = "src/Module.cs",
                    ["kind"] = "write"
                }), "update s2");
                var s2Upd = JsonWire.UnwrapObject(updData, "step");
                ctx.Equal(JsonWire.GetString(s2Upd, "title"), "Step Two Updated", "updated title");
                ctx.Equal(JsonWire.GetString(s2Upd, "description"), "Refined step details", "updated description");
                ctx.Equal(JsonWire.GetString(s2Upd, "targetPath"), "src/Module.cs", "updated targetPath");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(s2Upd, "kind"), "write"), "updated kind == write");

                var reorderJsonResp = ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "reorder",
                    ["task-id"] = taskId,
                    ["step-ids"] = JsonSerializer.Serialize(new[] { s3Id, s1Id, s2Id })
                }), "reorder JSON array");
                var reorderedSteps = JsonWire.GetArray(reorderJsonResp, "steps");
                if (reorderedSteps.Count == 0 && JsonWire.TryGetProp(reorderJsonResp, "task", out var tEl))
                {
                    reorderedSteps = JsonWire.GetArray(tEl, "steps");
                }
                var reorderedIds = JsonWire.ExtractStringsOrSubProps(reorderedSteps, "id", "stepId");
                ctx.Equal(string.Join(",", reorderedIds), $"{s3Id},{s1Id},{s2Id}", "Reordered JSON array order");

                var remData = ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "remove",
                    ["step-id"] = s3Id
                }), "remove s3");
                ctx.Equal(JsonWire.GetBool(remData, "removed"), true, "removed == true");

                ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "reorder",
                    ["task-id"] = taskId,
                    ["step-ids"] = $"{s2Id},{s1Id}"
                }), "reorder CSV");

                var finalTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get final task"), "task");
                var finalStepIds = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(finalTask, "steps"), "id", "stepId");
                ctx.Equal(string.Join(",", finalStepIds), $"{s2Id},{s1Id}", "Final CSV step order [s2, s1]");
                ctx.Require(JsonWire.GetArray(finalTask, "history", "historyEvents", "events").Count >= 3, "Plan mutations logged in task.history");
            }),

        new(
            "T1-F11-03",
            1,
            ["F11"],
            "Step execution journal records operationId, sourceRevisionId, sourceSha256, approvalId, executionCount=1, and outcomes",
            async ctx =>
            {
                var filePath = Path.Combine(ctx.WorkspaceDir, "journal_target.cs");
                const string v1 = "// baseline v1\npublic sealed class JournalTarget {}\n";
                const string v2 = "// updated v2\npublic sealed class JournalTarget { public int Ready => 1; }\n";
                await File.WriteAllTextAsync(filePath, v1, new UTF8Encoding(false));
                var sha1 = ctx.ComputeFileSha256Hex(filePath);

                var pid = await ctx.CreateProjectAsync("JournalProj", ctx.WorkspaceDir);
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = filePath
                }), "asset-import link");
                var rev1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "revisionId"), "rev1Id");

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Journal Audit Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var stepRead = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Read baseline",
                    ["kind"] = "read",
                    ["target-path"] = "journal_target.cs",
                    ["operation-id"] = "op-journal-read-1"
                }), "add read step"), "step");
                var stepReadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stepRead, "id", "stepId"), "stepReadId");

                var stepWrite = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Write v2",
                    ["kind"] = "write",
                    ["target-path"] = "journal_target.cs",
                    ["operation-id"] = "op-journal-write-2"
                }), "add write step"), "step");
                var stepWriteId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stepWrite, "id", "stepId"), "stepWriteId");

                var readGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepReadId,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-journal-read-1"
                }), "record read grant"), "grant");
                var readGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(readGrant, "id", "grantId"), "readGrantId");

                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepReadId,
                    ["operation-id"] = "op-journal-read-1",
                    ["grant-id"] = readGrantId,
                    ["path"] = "journal_target.cs"
                }), "execute work-read");

                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepWriteId,
                    ["operation-id"] = "op-journal-write-2",
                    ["path"] = "journal_target.cs",
                    ["content"] = v2
                }), "work-stage"), "stagedChange");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                var writeGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepWriteId,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-journal-write-2"
                }), "record write grant"), "grant");
                var writeGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(writeGrant, "id", "grantId"), "writeGrantId");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId,
                    ["grant-id"] = writeGrantId
                }), "work-commit");
                var sha2 = ctx.ComputeFileSha256Hex(filePath);

                var inspected = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get journaled task"), "task");
                var steps = JsonWire.GetArray(inspected, "steps");
                var sRead = steps.First(s => JsonWire.GetString(s, "id", "stepId") == stepReadId);
                var sWrite = steps.First(s => JsonWire.GetString(s, "id", "stepId") == stepWriteId);

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(sRead, "status"), "completed"), "read step completed");
                ctx.Equal(JsonWire.GetString(sRead, "operationId"), "op-journal-read-1", "read step operationId");
                ctx.Equal(JsonWire.GetString(sRead, "sourceSha256")?.ToLowerInvariant(), sha1, "read step sourceSha256");
                ctx.Equal(JsonWire.GetString(sRead, "sourceRevisionId"), rev1Id, "read step sourceRevisionId");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(sRead, "approvalId", "grantId"), "read step approvalId");
                ctx.Equal(JsonWire.GetInt32(sRead, "executionCount"), 1, "read step executionCount == 1");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(sRead, "outcomeSummary", "outcome"), "read step outcomeSummary");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(sWrite, "status"), "completed"), "write step completed");
                ctx.Equal(JsonWire.GetString(sWrite, "operationId"), "op-journal-write-2", "write step operationId");
                ctx.Equal(JsonWire.GetString(sWrite, "sourceSha256")?.ToLowerInvariant(), sha1, "write step sourceSha256");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(sWrite, "approvalId", "grantId"), "write step approvalId");
                ctx.Equal(JsonWire.GetInt32(sWrite, "executionCount"), 1, "write step executionCount == 1");
                ctx.Equal(JsonWire.GetString(sWrite, "resultSha256", "committedSha256")?.ToLowerInvariant(), sha2, "write step resultSha256");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(sWrite, "outcomeSummary", "outcome"), "write step outcomeSummary");
            }),

        new(
            "T1-F11-04",
            1,
            ["F11"],
            "Cold CLI restart preserves Work task plan, completed step journal fields, pending steps, and history in workspace.db",
            async ctx =>
            {
                var readmePath = Path.Combine(ctx.WorkspaceDir, "README.md");
                await File.WriteAllTextAsync(readmePath, "# Cold Restart Persistence\n", new UTF8Encoding(false));
                var expectedSha = ctx.ComputeFileSha256Hex(readmePath);

                var pid = await ctx.CreateProjectAsync("ColdPersistProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Restart Durable Plan"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var step1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Read README",
                    ["kind"] = "read",
                    ["target-path"] = "README.md",
                    ["operation-id"] = "op-persist-1"
                }), "add step1"), "step");
                var step1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(step1, "id", "stepId"), "step1Id");

                var step2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Pending Follow-up",
                    ["kind"] = "write",
                    ["target-path"] = "README.md",
                    ["operation-id"] = "op-persist-2"
                }), "add step2"), "step");
                var step2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(step2, "id", "stepId"), "step2Id");

                var grant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-persist-1",
                    ["task-id"] = taskId,
                    ["step-id"] = step1Id
                }), "grant read"), "grant");
                var grantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(grant, "id", "grantId"), "grantId");

                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = step1Id,
                    ["operation-id"] = "op-persist-1",
                    ["grant-id"] = grantId,
                    ["path"] = "README.md"
                }), "work-read");

                await ctx.RestartAsync();
                ctx.Require(File.Exists(Path.Combine(ctx.ProfileDir, "workspace.db")), "workspace.db persisted on disk");

                var afterRestart = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "single work-task get after cold restart"), "task");

                var steps = JsonWire.GetArray(afterRestart, "steps");
                ctx.Equal(steps.Count, 2, "Both steps persisted across restart");
                var s1 = steps.First(s => JsonWire.GetString(s, "id", "stepId") == step1Id);
                var s2 = steps.First(s => JsonWire.GetString(s, "id", "stepId") == step2Id);

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(s1, "status"), "completed"), "s1 completed after restart");
                ctx.Equal(JsonWire.GetString(s1, "operationId"), "op-persist-1", "s1 operationId after restart");
                ctx.Equal(JsonWire.GetString(s1, "sourceSha256")?.ToLowerInvariant(), expectedSha, "s1 sourceSha256 after restart");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(s1, "approvalId", "grantId"), "s1 approvalId after restart");
                ctx.Equal(JsonWire.GetInt32(s1, "executionCount"), 1, "s1 executionCount == 1 after restart");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(s2, "status"), "pending"), "s2 remains pending after restart");
                ctx.Require(JsonWire.GetArray(afterRestart, "history", "historyEvents", "events").Count >= 2, "Execution history persisted across restart");
            }),

        new(
            "T1-F11-05",
            1,
            ["F11"],
            "work-task pause transitions task to paused while keeping pending steps editable and completed step journal intact",
            async ctx =>
            {
                var docPath = Path.Combine(ctx.WorkspaceDir, "notes.txt");
                await File.WriteAllTextAsync(docPath, "Pause baseline", new UTF8Encoding(false));
                var docSha = ctx.ComputeFileSha256Hex(docPath);

                var pid = await ctx.CreateProjectAsync("PausePlanProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Pausable Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var s1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step 1 Read",
                    ["kind"] = "read",
                    ["target-path"] = "notes.txt",
                    ["operation-id"] = "op-pause-1"
                }), "add s1"), "step");
                var s1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s1, "id", "stepId"), "s1Id");

                var s2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step 2 Pending",
                    ["kind"] = "write",
                    ["target-path"] = "notes.txt",
                    ["operation-id"] = "op-pause-2"
                }), "add s2"), "step");
                var s2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s2, "id", "stepId"), "s2Id");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant read");

                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = s1Id,
                    ["operation-id"] = "op-pause-1",
                    ["path"] = "notes.txt"
                }), "read notes.txt");

                var pausedTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "pause",
                    ["task-id"] = taskId
                }), "pause task"), "task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(pausedTask, "status"), "paused"), "task.status == paused");

                var updatedS2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "update",
                    ["step-id"] = s2Id,
                    ["title"] = "Step 2 Edited While Paused"
                }), "update pending s2 while paused"), "step");
                ctx.Equal(JsonWire.GetString(updatedS2, "title"), "Step 2 Edited While Paused", "Pending step updated while paused");

                ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step 3 Added While Paused",
                    ["kind"] = "note"
                }), "add s3 while paused");

                var fetched = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get paused task"), "task");
                var steps = JsonWire.GetArray(fetched, "steps");
                ctx.Equal(steps.Count, 3, "3 steps after editing paused task");
                var fetchedS1 = steps.First(s => JsonWire.GetString(s, "id", "stepId") == s1Id);
                ctx.Equal(JsonWire.GetInt32(fetchedS1, "executionCount"), 1, "Completed step executionCount preserved");
                ctx.Equal(JsonWire.GetString(fetchedS1, "sourceSha256")?.ToLowerInvariant(), docSha, "Completed step sourceSha256 preserved");
            }),

        // ==================== F12 (5 tests) ====================
        new(
            "T1-F12-01",
            1,
            ["F12"],
            "Scoped work-read supports directory list mode and UTF-8 file mode with accurate sha256 and byteLength",
            async ctx =>
            {
                var srcDir = Path.Combine(ctx.WorkspaceDir, "src");
                Directory.CreateDirectory(srcDir);
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "README.md"), "# Workspace Root\n", new UTF8Encoding(false));
                const string appCode = "namespace Demo;\npublic static class App { public static string Ping() => \"pong\"; }\n";
                var appPath = Path.Combine(srcDir, "App.cs");
                await File.WriteAllTextAsync(appPath, appCode, new UTF8Encoding(false));
                var expectedSha = ctx.ComputeFileSha256Hex(appPath);
                var expectedBytes = Encoding.UTF8.GetByteCount(appCode);

                var pid = await ctx.CreateProjectAsync("ReadModesProj", ctx.WorkspaceDir);
                var grantObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = "."
                }), "record read grant"), "grant");
                var grantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(grantObj, "id", "grantId"), "grantId");

                var listData = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = ".",
                    ["mode"] = "list",
                    ["operation-id"] = "op-f12-list"
                }), "work-read list"), "read", "result");
                var entryNames = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(listData, "entries"), "name", "relativePath", "path");
                ctx.Require(entryNames.Any(n => n.Contains("README.md", StringComparison.OrdinalIgnoreCase)), "list includes README.md");
                ctx.Require(entryNames.Any(n => n.Contains("src", StringComparison.OrdinalIgnoreCase)), "list includes src");

                var fileData = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/App.cs",
                    ["mode"] = "file",
                    ["operation-id"] = "op-f12-file"
                }), "single work-read file"), "read", "result");

                ctx.Equal(JsonWire.GetString(fileData, "content"), appCode, "Exact UTF-8 file content");
                ctx.Equal(JsonWire.GetString(fileData, "relativePath")?.Replace('\\', '/'), "src/App.cs", "relativePath == src/App.cs");
                ctx.Equal(JsonWire.GetInt64(fileData, "byteLength"), expectedBytes, "byteLength matches");
                ctx.Equal(JsonWire.GetString(fileData, "sha256")?.ToLowerInvariant(), expectedSha, "sha256 matches file");
                ctx.Equal(JsonWire.GetBool(fileData, "truncated"), false, "truncated == false");
                ctx.Equal(JsonWire.GetString(fileData, "grantId"), grantId, "grantId returned");
            }),

        new(
            "T1-F12-02",
            1,
            ["F12"],
            "Scoped work-search --path-prefix and work-read succeed across safe in-scope subdirectories and in-scope NTFS junctions",
            async ctx =>
            {
                var srcDir = Path.Combine(ctx.WorkspaceDir, "src");
                var docsDir = Path.Combine(ctx.WorkspaceDir, "docs");
                Directory.CreateDirectory(srcDir);
                Directory.CreateDirectory(docsDir);

                var enginePath = Path.Combine(srcDir, "Engine.cs");
                await File.WriteAllTextAsync(enginePath, "// WorkSearchToken_42 inside src/Engine.cs\n", new UTF8Encoding(false));
                await File.WriteAllTextAsync(Path.Combine(docsDir, "other.md"), "WorkSearchToken_42 inside docs/other.md\n", new UTF8Encoding(false));
                var engineSha = ctx.ComputeFileSha256Hex(enginePath);

                var inScopeJunction = Path.Combine(ctx.WorkspaceDir, "links", "src_alias");
                ctx.CreateDirectoryJunction(inScopeJunction, srcDir);

                var pid = await ctx.CreateProjectAsync("InScopeJunctionProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant read");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "search",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant search");

                var searchData = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "WorkSearchToken_42",
                    ["path-prefix"] = "src",
                    ["operation-id"] = "op-f12-search"
                }), "work-search --path-prefix src"), "search", "result");
                var hits = JsonWire.GetArray(searchData, "hits", "results");
                ctx.Require(hits.Count >= 1, "Found hit inside src/");
                foreach (var hit in hits)
                {
                    ctx.DoesNotContain(hit.GetRawText(), "other.md", "docs/other.md excluded by --path-prefix src");
                }

                var juncRead = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "links/src_alias/Engine.cs",
                    ["mode"] = "file",
                    ["operation-id"] = "op-f12-junc-read"
                }), "work-read via safe in-scope junction"), "read", "result");
                ctx.Equal(JsonWire.GetString(juncRead, "sha256")?.ToLowerInvariant(), engineSha, "In-scope junction read sha256 matches Engine.cs");
                ctx.Contains(JsonWire.GetString(juncRead, "content"), "WorkSearchToken_42", "In-scope junction read content");
            }),

        new(
            "T1-F12-03",
            1,
            ["F12"],
            "One-operation grant (scope-kind=once) authorizes matching operationId, reports allowed=true on check, and marks consumed=true",
            async ctx =>
            {
                var targetFile = Path.Combine(ctx.WorkspaceDir, "once_doc.txt");
                await File.WriteAllTextAsync(targetFile, "Single-use grant payload", new UTF8Encoding(false));
                var pid = await ctx.CreateProjectAsync("OnceGrantProj", ctx.WorkspaceDir);

                var grant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-once-1"
                }), "record once grant"), "grant");
                var grantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(grant, "id", "grantId"), "grantId");
                ctx.Equal(JsonWire.GetBool(grant, "consumed"), false, "Initially consumed == false");

                var preCheck = ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "check",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["target-path"] = "once_doc.txt",
                    ["operation-id"] = "op-once-1"
                }), "check before read");
                ctx.Equal(JsonWire.GetBool(preCheck, "allowed"), true, "allowed == true before consuming once grant");

                var readRes = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "once_doc.txt",
                    ["operation-id"] = "op-once-1"
                }), "work-read consuming once grant"), "read", "result");
                ctx.Equal(JsonWire.GetString(readRes, "content"), "Single-use grant payload", "Read content");

                var listData = ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid
                }), "work-grant list");
                var listedGrant = JsonWire.GetArray(listData, "grants").First(g => JsonWire.GetString(g, "id", "grantId") == grantId);
                ctx.Equal(JsonWire.GetBool(listedGrant, "consumed"), true, "consumed == true after single operation");

                var postCheck = ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "check",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["target-path"] = "once_doc.txt",
                    ["operation-id"] = "op-once-2"
                }), "check different op after consumption");
                ctx.Equal(JsonWire.GetBool(postCheck, "allowed"), false, "allowed == false for subsequent operation");
            }),

        new(
            "T1-F12-04",
            1,
            ["F12"],
            "Reusable project_scope subpath grant, work-grant revoke, and recorded deny decision persist across cold restart",
            async ctx =>
            {
                var srcDir = Path.Combine(ctx.WorkspaceDir, "src");
                Directory.CreateDirectory(srcDir);
                await File.WriteAllTextAsync(Path.Combine(srcDir, "one.txt"), "First file", new UTF8Encoding(false));
                await File.WriteAllTextAsync(Path.Combine(srcDir, "two.txt"), "Second file", new UTF8Encoding(false));

                var pid = await ctx.CreateProjectAsync("ScopeGrantLifecycleProj", ctx.WorkspaceDir);
                var scopeGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = "src"
                }), "record project_scope read grant"), "grant");
                var scopeGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(scopeGrant, "id", "grantId"), "scopeGrantId");

                var denyGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "deny",
                    ["scope-path"] = "src",
                    ["reason"] = "Read-only audit window"
                }), "record deny grant"), "grant");
                var denyGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(denyGrant, "id", "grantId"), "denyGrantId");

                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/one.txt",
                    ["operation-id"] = "op-scope-r1"
                }), "first read under project_scope");
                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/two.txt",
                    ["operation-id"] = "op-scope-r2"
                }), "second read under project_scope");

                var revoked = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "revoke",
                    ["grant-id"] = scopeGrantId
                }), "revoke project_scope grant"), "grant");
                ctx.Equal(JsonWire.GetBool(revoked, "revoked"), true, "revoked == true");

                await ctx.RestartAsync();
                var afterList = ctx.RequireOk(await ctx.SingleAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid
                }), "single work-grant list after cold restart");

                var grants = JsonWire.GetArray(afterList, "grants");
                var persistedScope = grants.First(g => JsonWire.GetString(g, "id", "grantId") == scopeGrantId);
                var persistedDeny = grants.First(g => JsonWire.GetString(g, "id", "grantId") == denyGrantId);
                ctx.Equal(JsonWire.GetBool(persistedScope, "revoked"), true, "Revoked flag persisted across cold restart");
                ctx.Equal(JsonWire.GetBool(persistedScope, "consumed"), false, "project_scope grant keeps consumed == false");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(persistedDeny, "decision"), "deny"), "Recorded deny decision persisted");
            }),

        new(
            "T1-F12-05",
            1,
            ["F12"],
            "Bounded work-read --max-bytes truncates oversized UTF-8 file cleanly (truncated=true) while reporting source byteLength and sha256",
            async ctx =>
            {
                var bigBuilder = new StringBuilder(16_384);
                while (bigBuilder.Length < 16_384)
                {
                    bigBuilder.Append("0123456789ABCDEF_BOUNDED_READ_LINE_\n");
                }
                var fullText = bigBuilder.ToString()[..16_384];
                var bigPath = Path.Combine(ctx.WorkspaceDir, "large_log.txt");
                await File.WriteAllTextAsync(bigPath, fullText, new UTF8Encoding(false));
                var fullSha = ctx.ComputeFileSha256Hex(bigPath);

                var pid = await ctx.CreateProjectAsync("BoundedReadProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant read");

                var bounded = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "large_log.txt",
                    ["max-bytes"] = "1024",
                    ["operation-id"] = "op-bounded-read"
                }), "work-read max-bytes 1024"), "read", "result");

                ctx.Equal(JsonWire.GetBool(bounded, "truncated"), true, "truncated == true");
                ctx.Equal(JsonWire.GetInt64(bounded, "byteLength"), 16_384L, "Source byteLength == 16384");
                ctx.Equal(JsonWire.GetString(bounded, "sha256")?.ToLowerInvariant(), fullSha, "Source sha256 matches full file");
                var content = ctx.NotNullOrWhiteSpace(JsonWire.GetString(bounded, "content"), "bounded content");
                ctx.Require(Encoding.UTF8.GetByteCount(content) <= 1024, $"Bounded UTF-8 content <= 1024 bytes, got {Encoding.UTF8.GetByteCount(content)}");
            }),

        // ==================== F13 (5 tests) ====================
        new(
            "T1-F13-01",
            1,
            ["F13"],
            "work-stage and work-diff stage proposed edit in temp storage without mutating live file and produce unified diff",
            async ctx =>
            {
                const string origText = "public class Calc\n{\n    public int Add(int a, int b) => a - b;\n}\n";
                const string newText = "public class Calc\n{\n    public int Add(int a, int b) => a + b;\n}\n";
                var calcPath = Path.Combine(ctx.WorkspaceDir, "Calc.cs");
                await File.WriteAllTextAsync(calcPath, origText, new UTF8Encoding(false));
                var origSha = ctx.ComputeFileSha256Hex(calcPath);
                var expectedNewSha = BinaryFixtures.ComputeSha256Hex(Encoding.UTF8.GetBytes(newText));

                var pid = await ctx.CreateProjectAsync("StageDiffProj", ctx.WorkspaceDir);
                var stageData = ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "Calc.cs",
                    ["content"] = newText,
                    ["operation-id"] = "op-f13-stage"
                }), "work-stage");
                var staged = JsonWire.UnwrapObject(stageData, "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(staged, "status"), "staged"), "status == staged");
                ctx.Equal(JsonWire.GetBool(staged, "sourceExists"), true, "sourceExists == true");
                ctx.Equal(JsonWire.GetString(staged, "sourceSha256")?.ToLowerInvariant(), origSha, "sourceSha256 == origSha");
                ctx.Equal(JsonWire.GetString(staged, "proposedSha256")?.ToLowerInvariant(), expectedNewSha, "proposedSha256 == expectedNewSha");
                ctx.Equal(ctx.ComputeFileSha256Hex(calcPath), origSha, "Live workspace file untouched after work-stage");

                var diffData = ctx.RequireOk(await ctx.BatchAsync("work-diff", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                }), "work-diff");
                var diffObj = JsonWire.UnwrapObject(diffData, "stagedChange", "staged");
                var diffText = JsonWire.GetString(diffObj, "diffText") ?? JsonWire.GetString(diffData, "diffText");
                var liveMatches = JsonWire.GetBool(diffObj, "liveMatchesSource") ?? JsonWire.GetBool(diffData, "liveMatchesSource");

                ctx.Contains(diffText, "-    public int Add(int a, int b) => a - b;", "Unified diff contains removed line");
                ctx.Contains(diffText, "+    public int Add(int a, int b) => a + b;", "Unified diff contains added line");
                ctx.Equal(liveMatches, true, "liveMatchesSource == true");

                var multiPath = Path.Combine(ctx.WorkspaceDir, "MultiHunk.sql");
                var multiOrigLines = Enumerable.Range(1, 20).Select(n => $"Line {n:D2}").ToArray();
                var multiOrigText = string.Join("\n", multiOrigLines) + "\n";
                var multiNewLines = (string[])multiOrigLines.Clone();
                multiNewLines[0] = "-- SQL Hunk 1 Header";
                multiNewLines[18] = "-- SQL Hunk 2 Footer";
                var multiNewText = string.Join("\n", multiNewLines) + "\n";
                await File.WriteAllTextAsync(multiPath, multiOrigText, new UTF8Encoding(false));
                var multiOrigSha = ctx.ComputeFileSha256Hex(multiPath);

                var singleStageData = ctx.RequireOk(await ctx.SingleAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "MultiHunk.sql",
                    ["content"] = multiNewText,
                    ["operation-id"] = "op-f13-multihunk"
                }), "single work-stage 20-line multi-hunk with -- prefixed content");
                var multiStaged = JsonWire.UnwrapObject(singleStageData, "stagedChange", "staged");
                var multiStagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(multiStaged, "id", "stagedChangeId"), "multiStagedId");
                ctx.Equal(ctx.ComputeFileSha256Hex(multiPath), multiOrigSha, "Live 20-line file untouched after single work-stage");

                var multiDiffData = ctx.RequireOk(await ctx.BatchAsync("work-diff", new Dictionary<string, string?>
                {
                    ["staged-id"] = multiStagedId
                }), "work-diff 20-line multi-hunk");
                var multiDiffObj = JsonWire.UnwrapObject(multiDiffData, "stagedChange", "staged");
                var multiDiffText = ctx.NotNullOrWhiteSpace(
                    JsonWire.GetString(multiDiffObj, "diffText") ?? JsonWire.GetString(multiDiffData, "diffText"),
                    "multiDiffText");
                ctx.Contains(multiDiffText, "@@ -1,4 +1,4 @@", "Multi-hunk diff contains first hunk header");
                ctx.Contains(multiDiffText, "@@ -16,5 +16,5 @@", "Multi-hunk diff contains second hunk header");
                ctx.Contains(multiDiffText, "+-- SQL Hunk 1 Header", "Multi-hunk diff contains -- prefixed hunk 1 line");
                ctx.Contains(multiDiffText, "+-- SQL Hunk 2 Footer", "Multi-hunk diff contains -- prefixed hunk 2 line");
                ctx.Require(!multiDiffText.Contains("Line 10", StringComparison.Ordinal), "Unchanged middle lines omitted between hunks");
            }),

        new(
            "T1-F13-02",
            1,
            ["F13"],
            "work-commit atomically applies staged edit, advances WorkspaceAsset/FileRevision to v2, and marks prior annotations stale",
            async ctx =>
            {
                const string v1 = "// Header v1\npublic class Service { public int Run() => 1; }\n";
                const string v2 = "// Header v2\npublic class Service { public int Run() => 2; }\n";
                var svcPath = Path.Combine(ctx.WorkspaceDir, "Service.cs");
                await File.WriteAllTextAsync(svcPath, v1, new UTF8Encoding(false));
                var expectedNewSha = BinaryFixtures.ComputeSha256Hex(Encoding.UTF8.GetBytes(v2));

                var pid = await ctx.CreateProjectAsync("CommitRevProj", ctx.WorkspaceDir);
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = svcPath
                }), "asset-import link");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "0",
                    ["end-offset"] = "12",
                    ["selected-text"] = "// Header v1",
                    ["note"] = "Baseline header"
                }), "annotation-save");

                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "Service.cs",
                    ["content"] = v2,
                    ["operation-id"] = "op-f13-commit-1"
                }), "work-stage"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                var grant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f13-commit-1"
                }), "record write grant"), "grant");
                var grantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(grant, "id", "grantId"), "grantId");

                var commitData = ctx.RequireOk(await ctx.SingleAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId,
                    ["grant-id"] = grantId
                }), "single work-commit");
                var cm = JsonWire.UnwrapObject(commitData, "commit", "stagedChange");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(cm, "status"), "committed"), "status == committed");
                ctx.Equal(JsonWire.GetString(cm, "committedSha256", "proposedSha256")?.ToLowerInvariant(), expectedNewSha, "committedSha256");
                ctx.Equal(JsonWire.GetInt32(cm, "revisionNumber"), 2, "revisionNumber == 2");
                ctx.Equal(JsonWire.GetInt32(cm, "executionCount"), 1, "executionCount == 1");
                ctx.Equal(ctx.ComputeFileSha256Hex(svcPath), expectedNewSha, "Disk SHA-256 updated atomically");

                var anns = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid
                }), "annotation-list after commit"), "annotations");
                ctx.Equal(anns.Count, 1, "Annotation preserved");
                ctx.Equal(JsonWire.GetBool(anns[0], "isStale"), true, "Prior revision annotation marked isStale == true");
            }),

        new(
            "T1-F13-03",
            1,
            ["F13"],
            "work-stage (--content-base64) + work-commit creates new nested file (sourceExists=false) and work-undo removes it cleanly",
            async ctx =>
            {
                const string newFileContent = "namespace Generated;\npublic record Item(int Id);\n";
                var payloadBytes = Encoding.UTF8.GetBytes(newFileContent);
                var b64 = Convert.ToBase64String(payloadBytes);
                var expectedSha = BinaryFixtures.ComputeSha256Hex(payloadBytes);
                var createdFullPath = Path.Combine(ctx.WorkspaceDir, "src", "gen", "Created.cs");

                var pid = await ctx.CreateProjectAsync("CreateUndoProj", ctx.WorkspaceDir);
                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/gen/Created.cs",
                    ["content-base64"] = b64,
                    ["operation-id"] = "op-f13-create"
                }), "stage new file via content-base64"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");
                ctx.Equal(JsonWire.GetBool(staged, "sourceExists"), false, "sourceExists == false for new file");
                ctx.Require(!File.Exists(createdFullPath), "New file not created on disk during staging");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f13-create"
                }), "grant write");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                }), "commit new file");
                ctx.Require(File.Exists(createdFullPath), "New nested file created on commit");
                ctx.Equal(ctx.ComputeFileSha256Hex(createdFullPath), expectedSha, "Committed file SHA-256 matches base64 payload");

                var undoData = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                }), "undo newly created file"), "undo", "stagedChange");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(undoData, "status"), "undone"), "status == undone");
                ctx.Equal(JsonWire.GetBool(undoData, "restoredExists"), false, "restoredExists == false");
                ctx.Require(!File.Exists(createdFullPath), "Newly created file removed from disk on undo");
            }),

        new(
            "T1-F13-04",
            1,
            ["F13"],
            "work-undo after cold CLI restart atomically restores exact pre-commit bytes (sourceSha256) on an edited file",
            async ctx =>
            {
                const string v1 = "setting=alpha\nmode=stable\n";
                const string v2 = "setting=beta\nmode=experimental\n";
                var cfgPath = Path.Combine(ctx.WorkspaceDir, "app.conf");
                await File.WriteAllTextAsync(cfgPath, v1, new UTF8Encoding(false));
                var sha1 = ctx.ComputeFileSha256Hex(cfgPath);
                var sha2 = BinaryFixtures.ComputeSha256Hex(Encoding.UTF8.GetBytes(v2));

                var pid = await ctx.CreateProjectAsync("ColdUndoProj", ctx.WorkspaceDir);
                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "app.conf",
                    ["content"] = v2,
                    ["operation-id"] = "op-f13-cold-undo"
                }), "work-stage"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f13-cold-undo"
                }), "grant write");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                }), "work-commit");
                ctx.Equal(ctx.ComputeFileSha256Hex(cfgPath), sha2, "Committed sha2 on disk");

                await ctx.RestartAsync();
                var undoObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                }), "single work-undo after restart"), "undo", "stagedChange");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(undoObj, "status"), "undone"), "status == undone");
                ctx.Equal(JsonWire.GetBool(undoObj, "restoredExists"), true, "restoredExists == true");
                ctx.Equal(JsonWire.GetString(undoObj, "restoredSha256")?.ToLowerInvariant(), sha1, "restoredSha256 == sha1");
                ctx.Equal(ctx.ComputeFileSha256Hex(cfgPath), sha1, "Live disk restored to exact pre-commit bytes");
            }),

        new(
            "T1-F13-05",
            1,
            ["F13"],
            "work-deny marks staged change and step denied, cleans staging temp file, and preserves original workspace bytes",
            async ctx =>
            {
                const string orig = "Original protected content";
                var filePath = Path.Combine(ctx.WorkspaceDir, "protected.txt");
                await File.WriteAllTextAsync(filePath, orig, new UTF8Encoding(false));
                var origSha = ctx.ComputeFileSha256Hex(filePath);

                var pid = await ctx.CreateProjectAsync("DenyStageProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Deny Write Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var step = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Propose edit",
                    ["kind"] = "write",
                    ["target-path"] = "protected.txt",
                    ["operation-id"] = "op-f13-deny"
                }), "add step"), "step");
                var stepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(step, "id", "stepId"), "stepId");

                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepId,
                    ["operation-id"] = "op-f13-deny",
                    ["path"] = "protected.txt",
                    ["content"] = "Rejected replacement"
                }), "work-stage"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                var denyObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-deny", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId,
                    ["reason"] = "User declined edit"
                }), "work-deny"), "stagedChange");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(denyObj, "status"), "denied"), "staged status == denied");
                ctx.Equal(ctx.ComputeFileSha256Hex(filePath), origSha, "Original workspace bytes untouched");

                var stagingDir = Path.Combine(ctx.ProfileDir, "work-staging");
                if (Directory.Exists(stagingDir))
                {
                    var leftover = Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories)
                        .Where(f => f.Contains(stagedId, StringComparison.OrdinalIgnoreCase))
                        .ToArray();
                    ctx.Equal(leftover.Length, 0, "Staging temp artifact removed on deny");
                }

                var fetchedTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get task after deny"), "task");
                var fetchedStep = JsonWire.GetArray(fetchedTask, "steps").First(s => JsonWire.GetString(s, "id", "stepId") == stepId);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(fetchedStep, "status"), "denied"), "Step status == denied");
            }),

        // ==================== F14 (5 tests) ====================
        new(
            "T1-F14-01",
            1,
            ["F14"],
            "work-command preview records executable, args, resolved scoped workingDirectory, expectedEffects, and limits without running",
            async ctx =>
            {
                var subDir = Path.Combine(ctx.WorkspaceDir, "sub");
                Directory.CreateDirectory(subDir);
                var pid = await ctx.CreateProjectAsync("CmdPreviewProj", ctx.WorkspaceDir);

                var prevData = ctx.RequireOk(await ctx.SingleAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--write-file", "canary.txt", "ran" }),
                    ["working-dir"] = "sub",
                    ["expected-effects"] = "Write canary.txt inside sub only if executed",
                    ["timeout-ms"] = "5000",
                    ["max-output-bytes"] = "65536",
                    ["operation-id"] = "op-f14-prev"
                }), "single work-command preview");

                var prev = JsonWire.UnwrapObject(prevData, "preview", "commandRun");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId", "id"), "commandRunId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(prev, "status"), "previewed"), "status == previewed");
                ctx.EqualPath(JsonWire.GetString(prev, "workingDirectory"), subDir, "Resolved scoped workingDirectory");
                ctx.Contains(JsonWire.GetString(prev, "expectedEffects"), "canary.txt", "expectedEffects preserved");
                ctx.Equal(JsonWire.GetInt32(prev, "timeoutMs"), 5000, "timeoutMs == 5000");
                ctx.Equal(JsonWire.GetInt32(prev, "maxOutputBytes"), 65536, "maxOutputBytes == 65536");
                ctx.Require(!File.Exists(Path.Combine(subDir, "canary.txt")), "Preview MUST NOT execute child command");
            }),

        new(
            "T1-F14-02",
            1,
            ["F14"],
            "work-command run executes granted command in scoped workingDirectory, captures stdout/stderr/exitCode=0, and persists across restart",
            async ctx =>
            {
                var subDir = Path.Combine(ctx.WorkspaceDir, "runner_sub");
                Directory.CreateDirectory(subDir);
                var pid = await ctx.CreateProjectAsync("CmdRunProj", ctx.WorkspaceDir);

                var prev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "HelloWorkCmd", "--stderr", "DiagNote", "--print-cwd" }),
                    ["working-dir"] = "runner_sub",
                    ["expected-effects"] = "Print greeting and CWD",
                    ["operation-id"] = "op-f14-run-1"
                }), "preview command"), "preview", "commandRun");
                var cmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId", "id"), "cmdRunId");

                var grant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f14-run-1"
                }), "grant command"), "grant");
                var grantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(grant, "id", "grantId"), "grantId");

                var runObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmdRunId,
                    ["grant-id"] = grantId
                }), "run command"), "commandRun");

                ctx.Equal(JsonWire.GetInt32(runObj, "exitCode"), 0, "exitCode == 0");
                ctx.Contains(JsonWire.GetString(runObj, "stdout"), "HelloWorkCmd", "stdout captured");
                ctx.Contains(JsonWire.GetString(runObj, "stdout"), "runner_sub", "workingDirectory CWD verified", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(JsonWire.GetString(runObj, "stderr"), "DiagNote", "stderr captured");
                ctx.Equal(JsonWire.GetBool(runObj, "timedOut"), false, "timedOut == false");
                ctx.Equal(JsonWire.GetBool(runObj, "cancelled"), false, "cancelled == false");
                ctx.Equal(JsonWire.GetBool(runObj, "outputTruncated"), false, "outputTruncated == false");
                ctx.Equal(JsonWire.GetInt32(runObj, "executionCount"), 1, "executionCount == 1");

                await ctx.RestartAsync();
                var statusData = ctx.RequireOk(await ctx.SingleAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "status",
                    ["command-run-id"] = cmdRunId
                }), "single work-command status after restart");
                var persistedRun = JsonWire.UnwrapObject(statusData, "commandRun");
                ctx.Equal(JsonWire.GetInt32(persistedRun, "exitCode"), 0, "exitCode persisted across cold restart");
                ctx.Contains(JsonWire.GetString(persistedRun, "stdout"), "HelloWorkCmd", "stdout persisted across cold restart");
            }),

        new(
            "T1-F14-03",
            1,
            ["F14"],
            "work-command start, status, and cancel in batch mode tracks running PID and kills child + grandchild process tree",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("CmdCancelTreeProj", ctx.WorkspaceDir);
                var childPidFile = Path.Combine(ctx.TempRoot, "cmd_child.pid");
                var grandchildPidFile = Path.Combine(ctx.TempRoot, "cmd_grandchild.pid");

                var prev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[]
                    {
                        "--mock-worker",
                        "--pid-file", childPidFile,
                        "--spawn-child", grandchildPidFile,
                        "--sleep-ms", "30000"
                    }),
                    ["working-dir"] = ".",
                    ["expected-effects"] = "Spawn child and grandchild sleepers for cancel test",
                    ["timeout-ms"] = "25000",
                    ["operation-id"] = "op-f14-live-cancel"
                }), "preview live command"), "preview", "commandRun");
                var cmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId", "id"), "cmdRunId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f14-live-cancel"
                }), "grant command");

                var childPid = 0;
                var grandchildPid = 0;
                try
                {
                    var startData = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = cmdRunId
                    }), "work-command start");
                    var startObj = JsonWire.UnwrapObject(startData, "commandRun");
                    childPid = JsonWire.GetInt32(startData, "pid", "processId") ?? JsonWire.GetInt32(startObj, "pid", "processId") ?? 0;
                    ctx.Require(childPid > 0, $"Expected positive child PID, got {childPid}");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(startData, "status") ?? JsonWire.GetString(startObj, "status"), "running"), "start status == running");

                    var fileChildPid = await ctx.WaitForPidFileAsync(childPidFile, TimeSpan.FromSeconds(5));
                    grandchildPid = await ctx.WaitForPidFileAsync(grandchildPidFile, TimeSpan.FromSeconds(5));
                    ctx.Equal(fileChildPid, childPid, "Child PID file matches reported start PID");
                    ctx.Require(TestContext.IsProcessAlive(childPid), "Child PID alive while running");
                    ctx.Require(TestContext.IsProcessAlive(grandchildPid), "Grandchild PID alive while running");

                    var statusData = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "status",
                        ["command-run-id"] = cmdRunId
                    }), "work-command status while running");
                    ctx.Equal(JsonWire.GetBool(statusData, "isRunning"), true, "isRunning == true");

                    var cancelData = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "cancel",
                        ["command-run-id"] = cmdRunId
                    }), "work-command cancel");
                    var cancelRun = JsonWire.UnwrapObject(cancelData, "commandRun");
                    var stopped = JsonWire.GetBool(cancelData, "stoppedProcess") ?? JsonWire.GetBool(cancelRun, "stoppedProcess");
                    ctx.Equal(stopped, true, "stoppedProcess == true");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(cancelRun, "status") ?? JsonWire.GetString(cancelData, "status"), "cancelled"), "status == cancelled");

                    await ctx.AssertProcessExitedAsync(childPid, TimeSpan.FromSeconds(3), "Child process terminated on cancel");
                    await ctx.AssertProcessExitedAsync(grandchildPid, TimeSpan.FromSeconds(3), "Grandchild process terminated on cancel");
                }
                finally
                {
                    TestContext.TryKillProcessById(childPid);
                    TestContext.TryKillProcessById(grandchildPid);
                }
            }),

        new(
            "T1-F14-04",
            1,
            ["F14"],
            "work-task cancel terminates running command step, marks task cancelled, and leaves uncommitted staged files untouched",
            async ctx =>
            {
                var safeFile = Path.Combine(ctx.WorkspaceDir, "uncommitted.txt");
                await File.WriteAllTextAsync(safeFile, "KeepOriginalBytes", new UTF8Encoding(false));
                var origSha = ctx.ComputeFileSha256Hex(safeFile);

                var pid = await ctx.CreateProjectAsync("TaskCancelProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Cancelable Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var cmdStep = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Long command",
                    ["kind"] = "command",
                    ["operation-id"] = "op-f14-task-cmd"
                }), "add cmdStep"), "step");
                var cmdStepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(cmdStep, "id", "stepId"), "cmdStepId");

                var writeStep = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Staged write",
                    ["kind"] = "write",
                    ["target-path"] = "uncommitted.txt",
                    ["operation-id"] = "op-f14-task-write"
                }), "add writeStep"), "step");
                var writeStepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(writeStep, "id", "stepId"), "writeStepId");

                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = writeStepId,
                    ["operation-id"] = "op-f14-task-write",
                    ["path"] = "uncommitted.txt",
                    ["content"] = "UncommittedReplacement"
                }), "stage uncommitted write");

                var prev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = cmdStepId,
                    ["operation-id"] = "op-f14-task-cmd",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--sleep-ms", "30000" }),
                    ["expected-effects"] = "Hold step running until work-task cancel",
                    ["timeout-ms"] = "25000"
                }), "preview cmd"), "preview", "commandRun");
                var cmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId", "id"), "cmdRunId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f14-task-cmd"
                }), "grant cmd");

                var childPid = 0;
                try
                {
                    var startData = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = cmdRunId
                    }), "start cmd");
                    childPid = JsonWire.GetInt32(startData, "pid", "processId")
                        ?? JsonWire.GetInt32(JsonWire.UnwrapObject(startData, "commandRun"), "pid", "processId")
                        ?? 0;
                    ctx.Require(childPid > 0, "Running child PID > 0");

                    var cancelData = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                    {
                        ["action"] = "cancel",
                        ["task-id"] = taskId
                    }), "work-task cancel");
                    var cancelledTask = JsonWire.UnwrapObject(cancelData, "task");
                    var stopped = JsonWire.GetBool(cancelData, "stoppedProcess") ?? JsonWire.GetBool(cancelledTask, "stoppedProcess");
                    ctx.Equal(stopped, true, "stoppedProcess == true");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(cancelledTask, "status"), "cancelled"), "task.status == cancelled");

                    var cancelledIds = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(cancelData, "cancelledStepIds", "cancelledSteps"), "id", "stepId");
                    ctx.Require(cancelledIds.Contains(cmdStepId, StringComparer.Ordinal), "cmdStepId in cancelledStepIds");

                    await ctx.AssertProcessExitedAsync(childPid, TimeSpan.FromSeconds(3), "Child process terminated on task cancel");
                    ctx.Equal(ctx.ComputeFileSha256Hex(safeFile), origSha, "Uncommitted staged target file untouched");
                }
                finally
                {
                    TestContext.TryKillProcessById(childPid);
                }
            }),

        new(
            "T1-F14-05",
            1,
            ["F14"],
            "Bounded command returning non-zero exit code (exitCode == 7) records outcome cleanly in commandRun and step journal",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("NonZeroCmdProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "NonZero Exit Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var step = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Run linter returning 7",
                    ["kind"] = "command",
                    ["operation-id"] = "op-f14-exit7"
                }), "add step"), "step");
                var stepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(step, "id", "stepId"), "stepId");

                var prev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepId,
                    ["operation-id"] = "op-f14-exit7",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "LintCheckFailed", "--exit-code", "7" }),
                    ["expected-effects"] = "Exit with code 7"
                }), "preview exit 7"), "preview", "commandRun");
                var cmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId", "id"), "cmdRunId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f14-exit7"
                }), "grant command");

                var runObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmdRunId
                }), "run exit 7"), "commandRun");
                ctx.Equal(JsonWire.GetInt32(runObj, "exitCode"), 7, "commandRun.exitCode == 7");
                ctx.Equal(JsonWire.GetBool(runObj, "timedOut"), false, "timedOut == false");
                ctx.Equal(JsonWire.GetInt32(runObj, "executionCount"), 1, "executionCount == 1");

                var gotTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get task"), "task");
                var gotStep = JsonWire.GetArray(gotTask, "steps").First(s => JsonWire.GetString(s, "id", "stepId") == stepId);
                ctx.Equal(JsonWire.GetInt32(gotStep, "exitCode"), 7, "Step journal recorded exitCode == 7");
            }),

        // ==================== F15 (5 tests) ====================
        new(
            "T1-F15-01",
            1,
            ["F15"],
            "Provider-native Codex approvals (codex-turn, list, decide) persist command & fileChange requests in task history across restart",
            async ctx =>
            {
                var (codexExe, tracePath) = ctx.CreateMockCodexAppServerExe(
                    "codex-f15-01",
                    [
                        new MockCodexApprovalItem("item/commandExecution/requestApproval", "item_cmd_101", Command: "dotnet --version", Cwd: ctx.WorkspaceDir, Reason: "Check SDK version"),
                        new MockCodexApprovalItem("item/fileChange/requestApproval", "item_patch_102", Cwd: ctx.WorkspaceDir, Reason: "Apply config patch", GrantRoot: ctx.WorkspaceDir)
                    ],
                    assistantReply: "Native Codex Work turn succeeded.");

                var pid = await ctx.CreateProjectAsync("CodexApprovalsProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Native Codex Approval Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var step = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Run Codex turn",
                    ["kind"] = "command",
                    ["operation-id"] = "op-f15-codex-1"
                }), "add step"), "step");
                var stepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(step, "id", "stepId"), "stepId");

                var turnData = ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepId,
                    ["codex-exe"] = codexExe,
                    ["prompt"] = "Check SDK and apply config patch",
                    ["decision"] = "accept_for_session"
                }), "work-approval codex-turn");

                ctx.Contains(JsonWire.GetString(turnData, "assistantText", "replyText"), "Native Codex Work turn succeeded.", "assistantText");
                var approvals = JsonWire.GetArray(turnData, "approvals");
                ctx.Equal(approvals.Count, 2, "2 native approvals recorded");
                var firstApprovalId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(approvals[0], "id", "approvalId"), "approval[0].id");

                var traceJson = await File.ReadAllTextAsync(tracePath);
                ctx.Contains(traceJson, "acceptForSession", "Wire JSON-RPC sent acceptForSession");

                var decideData = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "decide",
                    ["approval-id"] = firstApprovalId,
                    ["decision"] = "accept_for_session"
                }), "work-approval decide"), "approval");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(decideData, "decision"), "accept_for_session"), "decide decision == accept_for_session");

                await ctx.RestartAsync();
                var listAfter = ctx.RequireOk(await ctx.SingleAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["task-id"] = taskId
                }), "single work-approval list after restart");
                var persistedApprovals = JsonWire.GetArray(listAfter, "approvals");
                ctx.Equal(persistedApprovals.Count, 2, "Both approvals survived cold restart");

                var gotTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get task after restart"), "task");
                ctx.Require(JsonWire.GetArray(gotTask, "history", "historyEvents", "events").Count >= 2, "Native approvals surfaced in visible task history");
            }),

        new(
            "T1-F15-02",
            1,
            ["F15"],
            "Interrupted task reconcile & resume preserves completed/landed steps and executes remaining granted steps once (executionCount == 1)",
            async ctx =>
            {
                var srcDir = Path.Combine(ctx.WorkspaceDir, "src");
                Directory.CreateDirectory(srcDir);
                var readPath = Path.Combine(srcDir, "Base.txt");
                var landedPath = Path.Combine(srcDir, "Landed.txt");
                var nextPath = Path.Combine(srcDir, "Next.txt");
                await File.WriteAllTextAsync(readPath, "BaseContent", new UTF8Encoding(false));

                var pid = await ctx.CreateProjectAsync("ReconcileResumeProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Interrupted Multi-Step Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var s1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step 1 Read Base",
                    ["kind"] = "read",
                    ["target-path"] = "src/Base.txt",
                    ["operation-id"] = "op-f15-r1"
                }), "add s1"), "step");
                var s1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s1, "id", "stepId"), "s1Id");

                var s2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step 2 Crash-Landed Write",
                    ["kind"] = "write",
                    ["target-path"] = "src/Landed.txt",
                    ["operation-id"] = "op-f15-w2"
                }), "add s2"), "step");
                var s2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s2, "id", "stepId"), "s2Id");

                var s3 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step 3 Pending Write",
                    ["kind"] = "write",
                    ["target-path"] = "src/Next.txt",
                    ["operation-id"] = "op-f15-w3"
                }), "add s3"), "step");
                var s3Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s3, "id", "stepId"), "s3Id");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f15-r1",
                    ["task-id"] = taskId,
                    ["step-id"] = s1Id
                }), "grant s1");
                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = s1Id,
                    ["operation-id"] = "op-f15-r1",
                    ["path"] = "src/Base.txt"
                }), "complete s1");

                const string landedContent = "LandedBeforeSimulatedCrash";
                const string nextContent = "CommittedDuringResume";
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = s2Id,
                    ["operation-id"] = "op-f15-w2",
                    ["path"] = "src/Landed.txt",
                    ["content"] = landedContent
                }), "stage s2");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f15-w2",
                    ["task-id"] = taskId,
                    ["step-id"] = s2Id
                }), "grant s2");

                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = s3Id,
                    ["operation-id"] = "op-f15-w3",
                    ["path"] = "src/Next.txt",
                    ["content"] = nextContent
                }), "stage s3");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-f15-w3",
                    ["task-id"] = taskId,
                    ["step-id"] = s3Id
                }), "grant s3");

                await ctx.RestartAsync();
                await File.WriteAllTextAsync(landedPath, landedContent, new UTF8Encoding(false));
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                sqlite.MarkTaskAndStepsRunningForCrashSimulation(Path.Combine(ctx.ProfileDir, "workspace.db"), taskId, s2Id);

                var reconData = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile",
                    ["task-id"] = taskId
                }), "reconcile task");
                var alreadyDone = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(reconData, "alreadyCompletedStepIds"), "id", "stepId");
                var reconciledDisk = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(reconData, "reconciledFromDiskStepIds"), "id", "stepId");
                ctx.Require(alreadyDone.Contains(s1Id, StringComparer.Ordinal), "s1 in alreadyCompletedStepIds");
                ctx.Require(reconciledDisk.Contains(s2Id, StringComparer.Ordinal), "s2 in reconciledFromDiskStepIds");

                var resumeData = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = taskId
                }), "resume task");
                var executed = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(resumeData, "executedStepIds"), "id", "stepId");
                var skipped = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(resumeData, "skippedStepIds"), "id", "stepId");
                ctx.Require(skipped.Contains(s1Id, StringComparer.Ordinal) && skipped.Contains(s2Id, StringComparer.Ordinal), "s1 and s2 skipped on resume");
                ctx.Require(executed.Contains(s3Id, StringComparer.Ordinal), "s3 executed on resume");
                ctx.Equal(await File.ReadAllTextAsync(nextPath), nextContent, "src/Next.txt written on resume");

                var finalTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get final task"), "task");
                foreach (var st in JsonWire.GetArray(finalTask, "steps"))
                {
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount"), 1, "Every completed step executed at most once");
                }
            }),

        new(
            "T1-F15-03",
            1,
            ["F15"],
            "work-mode switch & get preserves Unicode composer draft, selection range, caret, Chat/Work scroll offsets, and selections across restart",
            async ctx =>
            {
                var srcDir = Path.Combine(ctx.WorkspaceDir, "src");
                Directory.CreateDirectory(srcDir);
                var f1 = Path.Combine(srcDir, "App.cs");
                var f2 = Path.Combine(srcDir, "Util.cs");
                await File.WriteAllTextAsync(f1, "class App {}", new UTF8Encoding(false));
                await File.WriteAllTextAsync(f2, "class Util {}", new UTF8Encoding(false));

                var pid = await ctx.CreateProjectAsync("ModeStateProj", ctx.WorkspaceDir);
                var tData = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Mode State Thread"
                }), "thread-create");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(tData, "threadId", "id"), "tid");

                var a1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = f1
                }), "import f1"), "assetId", "id"), "a1");
                var a2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = f2
                }), "import f2"), "assetId", "id"), "a2");

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["title"] = "Mode Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");
                var step = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Selected step",
                    ["kind"] = "note"
                }), "add step"), "step");
                var stepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(step, "id", "stepId"), "stepId");

                const string unicodeDraft = "Draft 🌸 selection";
                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tid,
                    ["mode"] = "work",
                    ["draft"] = unicodeDraft,
                    ["selection-start"] = "6",
                    ["selection-end"] = "17",
                    ["caret-index"] = "17",
                    ["chat-scroll-y"] = "348.5",
                    ["work-scroll-y"] = "124.25",
                    ["selected-task-id"] = taskId,
                    ["selected-step-id"] = stepId,
                    ["selected-asset-ids-json"] = JsonSerializer.Serialize(new[] { a1, a2 }),
                    ["selected-explorer-path"] = "src/App.cs"
                }), "switch to work");

                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tid,
                    ["mode"] = "chat"
                }), "switch back to chat preserving fields");

                await ctx.RestartAsync();
                var ms = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["thread-id"] = tid
                }), "single work-mode get after restart"), "modeState");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(ms, "activeMode", "mode"), "chat"), "activeMode == chat");
                ctx.Equal(JsonWire.GetString(ms, "draft"), unicodeDraft, "Unicode draft preserved");
                ctx.Equal(JsonWire.GetInt32(ms, "selectionStart"), 6, "selectionStart == 6");
                ctx.Equal(JsonWire.GetInt32(ms, "selectionEnd"), 17, "selectionEnd == 17");
                ctx.Equal(JsonWire.GetInt32(ms, "caretIndex"), 17, "caretIndex == 17");
                ctx.Require(Math.Abs((JsonWire.GetDouble(ms, "chatScrollOffsetY", "chatScrollY") ?? 0) - 348.5) < 1e-6, "chatScrollOffsetY == 348.5");
                ctx.Require(Math.Abs((JsonWire.GetDouble(ms, "workScrollOffsetY", "workScrollY") ?? 0) - 124.25) < 1e-6, "workScrollOffsetY == 124.25");
                ctx.Equal(JsonWire.GetString(ms, "selectedTaskId"), taskId, "selectedTaskId preserved");
                ctx.Equal(JsonWire.GetString(ms, "selectedStepId"), stepId, "selectedStepId preserved");
                var selAssets = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(ms, "selectedAssetIds"), "id", "assetId");
                ctx.Equal(selAssets.Count, 2, "2 selectedAssetIds preserved");
                ctx.Equal(JsonWire.GetString(ms, "selectedExplorerRelativePath", "selectedExplorerPath")?.Replace('\\', '/'), "src/App.cs", "selectedExplorerRelativePath preserved");
            }),

        new(
            "T1-F15-04",
            1,
            ["F15"],
            "library-trial (overview, record, export markdown & json) observes cross-project shared library deduplication, copies, links, and user notes across restart (m4-library-trial)",
            async ctx =>
            {
                var p1Root = ctx.CreateSubdirectory("proj1-root");
                var p2Root = ctx.CreateSubdirectory("proj2-root");
                var sharedPath = Path.Combine(ctx.ExternalDir, "shared_design.md");
                var copyPath = Path.Combine(p1Root, "local_copy.txt");
                var linkPath = Path.Combine(ctx.ExternalDir, "external_ref.txt");

                var sharedBytes = Encoding.UTF8.GetBytes("# Shared Design Guide\nContent-addressed deduplication across two workspaces.\n");
                await File.WriteAllBytesAsync(sharedPath, sharedBytes);
                await File.WriteAllTextAsync(copyPath, "Project copy content", new UTF8Encoding(false));
                await File.WriteAllTextAsync(linkPath, "External link content", new UTF8Encoding(false));

                var p1 = await ctx.CreateProjectAsync("TrialAlpha", p1Root);
                var p2 = await ctx.CreateProjectAsync("TrialBeta", p2Root);

                var libImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = p1,
                    ["mode"] = "library",
                    ["source-path"] = sharedPath
                }), "import library p1");
                var libId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libImp, "libraryItemId"), "libraryItemId");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = p2,
                    ["mode"] = "library",
                    ["library-id"] = libId
                }), "attach library p2");
                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = p1,
                    ["mode"] = "copy",
                    ["source-path"] = copyPath
                }), "import copy p1");
                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = p2,
                    ["mode"] = "link",
                    ["source-path"] = linkPath
                }), "import link p2");

                const string trialNote = "Library original deduplicated cleanly while copy stayed isolated.";
                var recData = ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = p1,
                    ["note"] = trialNote
                }), "library-trial record");
                var recorded = JsonWire.UnwrapObject(recData, "recorded");
                ctx.Equal(JsonWire.GetString(recorded, "eventKind"), "user_observation", "eventKind == user_observation");

                await ctx.RestartAsync();
                var overview = ctx.RequireOk(await ctx.SingleAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "overview"
                }), "single library-trial overview after restart");

                ctx.Equal(JsonWire.GetInt32(overview, "totalProjects"), 2, "totalProjects == 2");
                ctx.Equal(JsonWire.GetInt32(overview, "sharedLibraryOriginalsCount"), 1, "sharedLibraryOriginalsCount == 1");
                ctx.Equal(JsonWire.GetInt32(overview, "crossProjectSharedOriginalsCount"), 1, "crossProjectSharedOriginalsCount == 1");
                ctx.Equal(JsonWire.GetInt64(overview, "totalDeduplicatedBytesSaved"), sharedBytes.LongLength, "totalDeduplicatedBytesSaved");
                ctx.Equal(JsonWire.GetInt32(overview, "projectCopyCount"), 1, "projectCopyCount == 1");
                ctx.Equal(JsonWire.GetInt32(overview, "externalLinkCount"), 1, "externalLinkCount == 1");

                var events = JsonWire.GetArray(overview, "trialEvents");
                ctx.Require(events.Any(e => JsonWire.GetString(e, "behaviorSummary")?.Contains(trialNote, StringComparison.Ordinal) == true), "User trial note persisted");

                var mdExport = ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "export",
                    ["format"] = "markdown"
                }), "export markdown");
                ctx.Contains(JsonWire.GetString(mdExport, "content"), "# Kittex Cross-Project File Sharing, Link & Copy Trial Log", "Markdown header");
                ctx.Contains(JsonWire.GetString(mdExport, "content"), trialNote, "Markdown includes user observation");

                var jsonExport = ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "export",
                    ["format"] = "json"
                }), "export json");
                using var parsedExport = JsonDocument.Parse(ctx.NotNullOrWhiteSpace(JsonWire.GetString(jsonExport, "content"), "json export content"));
                ctx.Equal(JsonWire.GetInt32(parsedExport.RootElement, "crossProjectSharedOriginalsCount"), 1, "JSON export crossProjectSharedOriginalsCount == 1");
            }),

        new(
            "T1-F15-05",
            1,
            ["F15"],
            "m5-accept happy-path smoke: inspect folder -> stage & review diff -> approve & commit revision -> restart & resume -> confirm revisionNumber=2 & executionCount=1",
            async ctx =>
            {
                var targetFile = Path.Combine(ctx.WorkspaceDir, "Widget.cs");
                await File.WriteAllTextAsync(targetFile, "public class Widget { public int Version => 1; }\n", new UTF8Encoding(false));
                const string updatedCode = "public class Widget { public int Version => 2; }\n";

                var pid = await ctx.CreateProjectAsync("AcceptSmokeProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = targetFile
                }), "import Widget.cs");

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Accept Smoke Plan"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var sRead = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Inspect workspace",
                    ["kind"] = "read",
                    ["target-path"] = ".",
                    ["operation-id"] = "op-smoke-read"
                }), "add read step"), "step");
                var sReadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(sRead, "id", "stepId"), "sReadId");

                var sWrite = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Save Widget v2",
                    ["kind"] = "write",
                    ["target-path"] = "Widget.cs",
                    ["operation-id"] = "op-smoke-write"
                }), "add write step"), "step");
                var sWriteId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(sWrite, "id", "stepId"), "sWriteId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-smoke-read",
                    ["task-id"] = taskId,
                    ["step-id"] = sReadId
                }), "grant read");
                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = sReadId,
                    ["operation-id"] = "op-smoke-read",
                    ["path"] = ".",
                    ["mode"] = "list"
                }), "inspect folder");

                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = sWriteId,
                    ["operation-id"] = "op-smoke-write",
                    ["path"] = "Widget.cs",
                    ["content"] = updatedCode
                }), "stage Widget.cs"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                var diff = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-diff", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                }), "review diff"), "stagedChange", "staged");
                ctx.Contains(JsonWire.GetString(diff, "diffText"), "Version => 2", "Diff previews proposed v2");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-smoke-write",
                    ["task-id"] = taskId,
                    ["step-id"] = sWriteId
                }), "grant write");

                var cm = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                }), "commit Widget.cs"), "commit", "stagedChange");
                ctx.Equal(JsonWire.GetInt32(cm, "revisionNumber"), 2, "revisionNumber == 2");
                ctx.Equal(JsonWire.GetInt32(cm, "executionCount"), 1, "executionCount == 1");

                await ctx.RestartAsync();
                var resumeData = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = taskId
                }), "single work-task resume after restart");
                ctx.Equal(JsonWire.GetArray(resumeData, "executedStepIds").Count, 0, "0 duplicate steps executed on post-restart resume");

                var finalTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get final task"), "task");
                foreach (var st in JsonWire.GetArray(finalTask, "steps"))
                {
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount"), 1, "Approved step executionCount remains 1");
                }
            }),
        ..M5AgenticTests.GetTier1Tests()
    ];
}
