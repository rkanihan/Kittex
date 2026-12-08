using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public static class Tier2BoundaryTests
{
    public static IReadOnlyList<E2ETestCase> GetTests() =>
    [
        // ==================== F1 (5 tests) ====================
        new(
            "T2-F1-01",
            2,
            ["F1"],
            "Client status reports availability=missing with fallback guidance and preserved workspace when binary is absent",
            async ctx =>
            {
                var missingExe = Path.Combine(ctx.TempRoot, "does-not-exist", "codex.exe");
                var data = ctx.RequireOk(await ctx.SingleAsync("client-status", new Dictionary<string, string?>
                {
                    ["client"] = "codex",
                    ["workspace"] = ctx.WorkspaceDir,
                    ["exe"] = missingExe
                }), "client-status missing exe");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(data, "availability"), "missing"), "availability == missing");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(data, "fallbackGuidance"), "fallbackGuidance populated");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(data, "statusMessage"), "statusMessage populated");
                ctx.EqualPath(JsonWire.GetString(data, "preservedWorkspacePath"), ctx.WorkspaceDir, "Workspace preserved despite missing binary");
            }),

        new(
            "T2-F1-02",
            2,
            ["F1"],
            "Client status detects incompatible outdated version (0.0.1) without losing selected workspace",
            async ctx =>
            {
                var oldExe = ctx.CreateMockClientExe("old-codex", "codex version 0.0.1");
                var data = ctx.RequireOk(await ctx.BatchAsync("client-status", new Dictionary<string, string?>
                {
                    ["client"] = "codex",
                    ["workspace"] = ctx.WorkspaceDir,
                    ["exe"] = oldExe
                }), "client-status incompatible version");

                ctx.Require(
                    JsonWire.TokenEquals(JsonWire.GetString(data, "availability"), "incompatible_version"),
                    $"Expected incompatible_version, got '{JsonWire.GetString(data, "availability")}'.");
                ctx.Contains(JsonWire.GetString(data, "detectedVersion"), "0.0.1", "Detected version 0.0.1");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(data, "minimumVersion"), "minimumVersion reported");
                ctx.EqualPath(JsonWire.GetString(data, "preservedWorkspacePath"), ctx.WorkspaceDir, "Workspace preserved");
            }),

        new(
            "T2-F1-03",
            2,
            ["F1"],
            "Client status reports probe_failed when client executable exits non-zero or emits unparseable output",
            async ctx =>
            {
                var brokenExe = ctx.CreateMockClientExe("broken-claude", stdout: "FATAL_CORRUPT_BINARY", stderr: "crash", exitCode: 139);
                var data = ctx.RequireOk(await ctx.BatchAsync("client-status", new Dictionary<string, string?>
                {
                    ["client"] = "claude-code",
                    ["workspace"] = ctx.WorkspaceDir,
                    ["exe"] = brokenExe
                }), "client-status failing probe");

                ctx.Require(
                    JsonWire.TokenEquals(JsonWire.GetString(data, "availability"), "probe_failed"),
                    $"Expected probe_failed, got '{JsonWire.GetString(data, "availability")}'.");
                ctx.EqualPath(JsonWire.GetString(data, "preservedWorkspacePath"), ctx.WorkspaceDir, "Workspace preserved on probe failure");
            }),

        new(
            "T2-F1-04",
            2,
            ["F1"],
            "DeepSeek HTTP 402 maps to balance_exhausted distinct from HTTP 401 authentication_failed",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "ds-conn",
                    ["name"] = "DeepSeek Test",
                    ["provider"] = "deepseek",
                    ["model"] = "deepseek-chat",
                    ["endpoint-url"] = server.BaseUrl,
                    ["api-key"] = "sk-deepseek-key-check"
                }), "save ds-conn");

                server.ConfigureHttpError(
                    statusCode: 402,
                    errorType: "insufficient_balance",
                    errorCode: "insufficient_balance",
                    message: "Insufficient Balance");

                var resp402 = await ctx.SingleAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "ds-conn",
                    ["prompt"] = "Trigger 402 balance check"
                });
                ctx.RequireError(resp402, "balance_exhausted", "DeepSeek 402 balance exhausted");

                server.ConfigureHttpError(
                    statusCode: 401,
                    errorType: "authentication_error",
                    errorCode: "invalid_api_key",
                    message: "Authentication Fails (governor)");

                var resp401 = await ctx.SingleAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "ds-conn",
                    ["prompt"] = "Trigger 401 auth check"
                });
                ctx.RequireError(resp401, "authentication_failed", "DeepSeek 401 authentication failed");
                ctx.NotEqual(resp402.ErrorCode, resp401.ErrorCode, "402 and 401 error codes must be distinct");
            }),

        new(
            "T2-F1-05",
            2,
            ["F1"],
            "Streaming on expired, revoked, or cancelled session fails with session_inactive and leaves zero plaintext keys",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                const string secret = "sk-inactive-vault-secret-8842";

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "exp-conn",
                    ["name"] = "Expired Session",
                    ["provider"] = "compatible",
                    ["model"] = "local-kittex-model",
                    ["endpoint-url"] = server.BaseUrl,
                    ["api-key"] = secret,
                    ["lifecycle"] = "active"
                }), "save exp-conn");

                foreach (var action in new[] { "expire", "revoke", "cancel" })
                {
                    ctx.RequireOk(await ctx.BatchAsync("connection-lifecycle", new Dictionary<string, string?>
                    {
                        ["id"] = "exp-conn",
                        ["action"] = action
                    }), $"lifecycle {action}");

                    var attempt = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                    {
                        ["id"] = "exp-conn",
                        ["prompt"] = $"Should fail while {action}"
                    });
                    ctx.RequireError(attempt, "session_inactive", $"stream blocked on {action}");
                }

                ctx.Equal(server.Requests.Count, 0, "Inactive session must fail before dispatching HTTP requests");
                await ctx.RestartAsync();
                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, secret);
            }),

        // ==================== F2 (5 tests) ====================
        new(
            "T2-F2-01",
            2,
            ["F2"],
            "Cross-origin HTTP 302 redirect on endpoint-stream fails with origin_mismatch and leaks zero Authorization headers",
            async ctx =>
            {
                var primary = ctx.StartLoopbackServer();
                var untrusted = ctx.StartLoopbackServer();
                const string apiKey = "sk-origin-bound-credential-9102";

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "guard-302",
                    ["name"] = "Origin Guard 302",
                    ["provider"] = "compatible",
                    ["model"] = "local-kittex-model",
                    ["endpoint-url"] = primary.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["api-key"] = apiKey
                }), "save guard-302");

                primary.ConfigureRedirect(302, $"{untrusted.BaseUrl}/v1/chat/completions");

                var streamResp = await ctx.SingleAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "guard-302",
                    ["prompt"] = "Attempt cross-origin redirect"
                });

                ctx.RequireError(streamResp, "origin_mismatch", "302 cross-origin redirect");
                ctx.Require(primary.Requests.Count >= 1, "Primary loopback server received initial request");
                ctx.Equal(untrusted.Requests.Count, 0, "Untrusted redirect target must receive ZERO requests and ZERO leaked credentials");
            }),

        new(
            "T2-F2-02",
            2,
            ["F2"],
            "Mismatched port/scheme HTTP 307 redirect on endpoint-probe fails with origin_mismatch",
            async ctx =>
            {
                var primary = ctx.StartLoopbackServer();
                var otherPortServer = ctx.StartLoopbackServer();

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "guard-307",
                    ["name"] = "Port Mismatch Probe",
                    ["provider"] = "compatible",
                    ["model"] = "local-kittex-model",
                    ["endpoint-url"] = primary.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["api-key"] = "sk-port-bound-secret"
                }), "save guard-307");

                primary.ConfigureRedirect(307, $"{otherPortServer.BaseUrl}/v1/models");

                var probeResp = await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "guard-307"
                });

                ctx.RequireError(probeResp, "origin_mismatch", "307 port mismatch redirect on probe");
                ctx.Equal(otherPortServer.Requests.Count, 0, "Secondary port listener received zero redirected requests");
            }),

        new(
            "T2-F2-03",
            2,
            ["F2"],
            "Non-HTTP(S) endpoint URL schemes (ftp://, file://) are rejected during connection-save",
            async ctx =>
            {
                var ftpResp = await ctx.SingleAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "bad-ftp",
                    ["name"] = "FTP Endpoint",
                    ["provider"] = "compatible",
                    ["model"] = "m1",
                    ["endpoint-url"] = "ftp://127.0.0.1:2121/v1"
                });
                ctx.RequireError(ftpResp, expectedExactCode: null, "ftp:// scheme rejected");

                var fileResp = await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "bad-file",
                    ["name"] = "File Endpoint",
                    ["provider"] = "compatible",
                    ["model"] = "m1",
                    ["endpoint-url"] = "file:///C:/Windows/System32"
                });
                ctx.RequireError(fileResp, expectedExactCode: null, "file:// scheme rejected");
            }),

        new(
            "T2-F2-04",
            2,
            ["F2"],
            "Text-only loopback endpoint keeps vision, attachments, tools, citations, and audio disabled",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                server.ConfigureModelsAndCapabilities(
                    models: ["strict-text-only"],
                    capabilities: new LoopbackCapabilities(
                        Text: true,
                        Streaming: true,
                        Vision: false,
                        Attachments: false,
                        Tools: false,
                        Citations: false,
                        Audio: false));

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "text-only-conn",
                    ["name"] = "Text Only Local",
                    ["provider"] = "compatible",
                    ["model"] = "strict-text-only",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "local_endpoint"
                }), "save text-only");

                var probe = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "text-only-conn"
                }), "probe text-only");

                JsonWire.TryGetProp(probe, "capabilities", out var caps);
                ctx.Equal(JsonWire.GetBool(caps, "text"), true, "text == true");
                ctx.Equal(JsonWire.GetBool(caps, "streaming"), true, "streaming == true");
                ctx.Equal(JsonWire.GetBool(caps, "vision"), false, "vision == false");
                ctx.Equal(JsonWire.GetBool(caps, "attachments"), false, "attachments == false");
                ctx.Equal(JsonWire.GetBool(caps, "tools"), false, "tools == false");
                ctx.Equal(JsonWire.GetBool(caps, "citations"), false, "citations == false");
                ctx.Equal(JsonWire.GetBool(caps, "audio"), false, "audio == false");
            }),

        new(
            "T2-F2-05",
            2,
            ["F2"],
            "Malformed endpoint URL is rejected with snake_case error code and exit code 2",
            async ctx =>
            {
                var badResp = await ctx.SingleAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "malformed-url",
                    ["name"] = "Malformed",
                    ["provider"] = "compatible",
                    ["model"] = "qwen",
                    ["endpoint-url"] = ":::not_a_valid_uri:::"
                });

                ctx.RequireError(badResp, expectedExactCode: null, "malformed endpoint-url");
            }),

        // ==================== F3 (5 tests) ====================
        new(
            "T2-F3-01",
            2,
            ["F3"],
            "Unconfirmed personal-subscription to work-API switch fails with confirmation_required and preview",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "sub-1",
                    ["name"] = "Personal Sub",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                }), "save sub-1");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "work-1",
                    ["name"] = "Work API",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "work_api"
                }), "save work-1");

                var unconfirmed = await ctx.SingleAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "sub-1",
                    ["to"] = "work-1",
                    ["confirmed"] = "false"
                });

                var err = ctx.RequireError(unconfirmed, "confirmation_required", "unconfirmed switch");
                var hasPreview = JsonWire.TryGetProp(err, "preview", out var preview) ||
                                 JsonWire.TryGetProp(unconfirmed.Root, "preview", out preview);
                ctx.Require(hasPreview && preview.ValueKind == JsonValueKind.Object, "error.preview populated");
            }),

        new(
            "T2-F3-02",
            2,
            ["F3"],
            "Unconfirmed quota-exhausted subscription switch blocks silent paid fallback with confirmation_required",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "sub-exhausted",
                    ["name"] = "Plus Subscription",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription",
                    ["lifecycle"] = "quota_exhausted"
                }), "save sub-exhausted");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "paid-openai",
                    ["name"] = "Paid OpenAI Key",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "personal_api"
                }), "save paid-openai");

                var blocked = await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "sub-exhausted",
                    ["to"] = "paid-openai",
                    ["quota-exhausted"] = "true"
                });

                var err = ctx.RequireError(blocked, "confirmation_required", "quota-exhausted unconfirmed fallback");
                var hasPreview = JsonWire.TryGetProp(err, "preview", out var preview) ||
                                 JsonWire.TryGetProp(blocked.Root, "preview", out preview);
                ctx.Require(hasPreview, "Quota switch error includes preview");
                ctx.Equal(JsonWire.GetBool(preview, "blocksAutomaticPaidFallback"), true, "blocksAutomaticPaidFallback == true");
            }),

        new(
            "T2-F3-03",
            2,
            ["F3"],
            "Destination switch to non-existent connection ID returns structured error",
            async ctx =>
            {
                var missing = await ctx.SingleAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["to"] = "non-existent-connection-id"
                });
                ctx.RequireError(missing, expectedExactCode: null, "missing destination connection");
            }),

        new(
            "T2-F3-04",
            2,
            ["F3"],
            "Destination switch from a connection to itself is a safe no-op without confirmation requirement",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "same-conn",
                    ["name"] = "Personal Sub",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                }), "save same-conn");

                var res = ctx.RequireOk(await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "same-conn",
                    ["to"] = "same-conn"
                }), "self switch");

                ctx.Equal(JsonWire.GetBool(res, "requiresConfirmation"), false, "Self-switch requiresConfirmation == false");
                ctx.Equal(JsonWire.GetString(res, "activeConnectionId"), "same-conn", "activeConnectionId remains same-conn");
            }),

        new(
            "T2-F3-05",
            2,
            ["F3"],
            "Provider verification matrix documents access method, version, capabilities, limits, and first-party fallback",
            ctx =>
            {
                var matrixPath = Path.Combine(ctx.RepoRoot, "docs", "provider-verification-matrix.html");
                ctx.Require(File.Exists(matrixPath), "docs/provider-verification-matrix.html must exist.");
                var html = File.ReadAllText(matrixPath, Encoding.UTF8);

                ctx.Require(
                    html.Contains("access", StringComparison.OrdinalIgnoreCase) || html.Contains("route", StringComparison.OrdinalIgnoreCase),
                    "Matrix documents access method/route");
                ctx.Contains(html, "version", "Matrix documents client version", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "capabilit", "Matrix documents model capabilities", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "limit", "Matrix documents route limits", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "fallback", "Matrix documents first-party fallback", StringComparison.OrdinalIgnoreCase);
                return Task.CompletedTask;
            }),

        // ==================== F4 (5 tests) ====================
        new(
            "T2-F4-01",
            2,
            ["F4"],
            "Project create rejects empty or whitespace-only project name",
            async ctx =>
            {
                var emptyResp = await ctx.SingleAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "    "
                });
                ctx.RequireError(emptyResp, expectedExactCode: null, "whitespace project name");
            }),

        new(
            "T2-F4-02",
            2,
            ["F4"],
            "Project switch and project update reject non-existent project-id",
            async ctx =>
            {
                var swResp = await ctx.BatchAsync("project-switch", new Dictionary<string, string?>
                {
                    ["project-id"] = "missing-proj-999"
                });
                ctx.RequireError(swResp, expectedExactCode: null, "switch missing project");

                var upResp = await ctx.BatchAsync("project-update", new Dictionary<string, string?>
                {
                    ["project-id"] = "missing-proj-999",
                    ["name"] = "Valid Name"
                });
                ctx.RequireError(upResp, expectedExactCode: null, "update missing project");
            }),

        new(
            "T2-F4-03",
            2,
            ["F4"],
            "Project boundary: rootless project handles explorer-list cleanly as error, and null root-path with custom id and multiline instructions survives restart",
            async ctx =>
            {
                const string customId = "proj-custom-rootless-99";
                const string unicodeInstructions = "Line 1: 🚀 Instructions\nLine 2: 🐱 Kittex boundary\r\nLine 3: 漢字 & emojis";
                var rootlessProj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["id"] = customId,
                    ["name"] = "Rootless Boundary Proj",
                    ["instructions"] = unicodeInstructions
                }), "create rootless project");

                ctx.Equal(JsonWire.GetString(rootlessProj, "id"), customId, "Custom id preserved");
                ctx.Equal(JsonWire.GetString(rootlessProj, "instructions"), unicodeInstructions, "Unicode instructions preserved");

                // explorer-list on a project with no root-path must return handled error (ok: false)
                var expResp = await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                {
                    ["project-id"] = customId
                });
                ctx.RequireError(expResp, expectedExactCode: null, "explorer-list on rootless project returns ok: false");

                // Restart process and verify rootless project and instructions survived
                await ctx.RestartAsync();
                var listResp = ctx.RequireOk(await ctx.SingleAsync("project-list", new Dictionary<string, string?>()), "project-list after cold restart");
                var projects = JsonWire.GetArray(listResp, "projects");
                var found = projects.FirstOrDefault(p => JsonWire.GetString(p, "id") == customId);
                ctx.Require(found.ValueKind != JsonValueKind.Undefined, "Rootless project survived restart");
                ctx.Equal(JsonWire.GetString(found, "instructions"), unicodeInstructions, "Instructions survived restart intact");
            }),

        new(
            "T2-F4-04",
            2,
            ["F4"],
            "Private thread flag survives cold OS process restart and continues enforcing private isolation",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "c1",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "save conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Restart Privacy Project",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = "HiddenAfterRestartInstruction_77"
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var priv = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Restart Private",
                    ["private"] = "true"
                }), "create private thread");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(priv, "threadId"), "tid");

                await ctx.RestartAsync();

                var preview = ctx.RequireOk(await ctx.SingleAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "c1",
                    ["prompt"] = "Check after restart"
                }), "outbound-preview after restart");

                ctx.Equal(JsonWire.GetBool(preview, "isPrivateThread"), true, "isPrivateThread preserved across restart");
                ctx.Require(string.IsNullOrEmpty(JsonWire.GetString(preview, "includedInstructions")), "Project instructions still omitted after restart");
            }),

        new(
            "T2-F4-05",
            2,
            ["F4"],
            "Project switch strictly isolates threadIds per project with zero cross-project bleed",
            async ctx =>
            {
                var pA = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "ProjA" }), "ProjA");
                var pB = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "ProjB" }), "ProjB");
                var pidA = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pA, "id"), "pidA");
                var pidB = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pB, "id"), "pidB");

                var tA = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?> { ["project-id"] = pidA, ["title"] = "ThreadA" }), "tA");
                var tB = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?> { ["project-id"] = pidB, ["title"] = "ThreadB" }), "tB");
                var tidA = ctx.NotNullOrWhiteSpace(JsonWire.GetString(tA, "threadId"), "tidA");
                var tidB = ctx.NotNullOrWhiteSpace(JsonWire.GetString(tB, "threadId"), "tidB");

                var swA = ctx.RequireOk(await ctx.BatchAsync("project-switch", new Dictionary<string, string?> { ["project-id"] = pidA }), "switch A");
                var threadsA = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(swA, "threadIds"), "id", "threadId");
                ctx.Require(threadsA.Contains(tidA, StringComparer.Ordinal), "Project A contains Thread A");
                ctx.Require(!threadsA.Contains(tidB, StringComparer.Ordinal), "Project A excludes Thread B");

                var swB = ctx.RequireOk(await ctx.BatchAsync("project-switch", new Dictionary<string, string?> { ["project-id"] = pidB }), "switch B");
                var threadsB = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(swB, "threadIds"), "id", "threadId");
                ctx.Require(threadsB.Contains(tidB, StringComparer.Ordinal), "Project B contains Thread B");
                ctx.Require(!threadsB.Contains(tidA, StringComparer.Ordinal), "Project B excludes Thread A");
            }),

        // ==================== F5 (5 tests) ====================
        new(
            "T2-F5-01",
            2,
            ["F5"],
            "Explorer list rejects parent directory traversal (..) with outside_workspace_scope",
            async ctx =>
            {
                File.WriteAllText(Path.Combine(ctx.ExternalDir, "secret.txt"), "outside root");
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Traversal Guard",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var resp = await ctx.SingleAsync("explorer-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "../external"
                });
                ctx.RequireError(resp, "outside_workspace_scope", "parent .. traversal");
            }),

        new(
            "T2-F5-02",
            2,
            ["F5"],
            "Explorer list and action reject NTFS directory junction escaping outside granted project root",
            async ctx =>
            {
                var outsideSecretFile = Path.Combine(ctx.ExternalDir, "protected_outside.txt");
                File.WriteAllText(outsideSecretFile, "Must not be listed or trashed");

                var junctionPath = Path.Combine(ctx.WorkspaceDir, "escaped_junction");
                ctx.CreateDirectoryJunction(junctionPath, ctx.ExternalDir);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Junction Guard",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var listEscape = await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "escaped_junction"
                });
                ctx.RequireError(listEscape, "outside_workspace_scope", "listing through external NTFS junction");

                var trashEscape = await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "trash",
                    ["path"] = Path.Combine("escaped_junction", "protected_outside.txt")
                });
                ctx.RequireError(trashEscape, "outside_workspace_scope", "trashing file through external NTFS junction");
                ctx.Require(File.Exists(outsideSecretFile), "External file outside workspace root remains untouched");
            }),

        new(
            "T2-F5-03",
            2,
            ["F5"],
            "Explorer action rejects external absolute file paths with outside_workspace_scope",
            async ctx =>
            {
                var extFile = Path.Combine(ctx.ExternalDir, "external_only.txt");
                File.WriteAllText(extFile, "external");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Abs Path Guard",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var resp = await ctx.SingleAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "rename",
                    ["path"] = extFile,
                    ["target"] = "hijacked.txt"
                });
                ctx.RequireError(resp, "outside_workspace_scope", "external absolute path rename");
                ctx.Require(File.Exists(extFile), "External file untouched");
            }),

        new(
            "T2-F5-04",
            2,
            ["F5"],
            "Explorer move and rename reject target paths escaping workspace root with outside_workspace_scope",
            async ctx =>
            {
                var inFile = Path.Combine(ctx.WorkspaceDir, "inside.txt");
                File.WriteAllText(inFile, "stay inside");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Target Escape Guard",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var moveEscape = await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "move",
                    ["path"] = "inside.txt",
                    ["target"] = "../external"
                });
                ctx.RequireError(moveEscape, "outside_workspace_scope", "move target escaping root");

                var renameEscape = await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "rename",
                    ["path"] = "inside.txt",
                    ["target"] = "../escaped_name.txt"
                });
                ctx.RequireError(renameEscape, "outside_workspace_scope", "rename target escaping root");
                ctx.Require(File.Exists(inFile), "Original file remains safely inside workspace");
            }),

        new(
            "T2-F5-05",
            2,
            ["F5"],
            "Explorer action on non-existent file inside workspace returns structured error",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Missing File Guard",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var resp = await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "trash",
                    ["path"] = "does_not_exist.txt"
                });
                ctx.RequireError(resp, expectedExactCode: null, "trash missing file");
            }),

        // ==================== F6 (5 tests) ====================
        new(
            "T2-F6-01",
            2,
            ["F6"],
            "Asset import fails cleanly when source-path does not exist",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "MissingSrc" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var resp = await ctx.SingleAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = Path.Combine(ctx.ExternalDir, "missing_source_file.md")
                });
                ctx.RequireError(resp, expectedExactCode: null, "missing source-path");
            }),

        new(
            "T2-F6-02",
            2,
            ["F6"],
            "Asset import fails cleanly when attaching an unknown library-id",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "BadLibId" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var resp = await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "library",
                    ["library-id"] = "non-existent-library-guid-000"
                });
                ctx.RequireError(resp, expectedExactCode: null, "unknown library-id");
            }),

        new(
            "T2-F6-03",
            2,
            ["F6"],
            "Zero-byte file with Unicode & emoji filename imports cleanly with exact SHA-256 of empty byte array",
            async ctx =>
            {
                const string unicodeFileName = "子猫_kittex_🌸_empty.txt";
                var zeroFile = Path.Combine(ctx.ExternalDir, unicodeFileName);
                File.WriteAllBytes(zeroFile, []);
                var emptySha = BinaryFixtures.ComputeSha256Hex([]);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "UnicodeZero" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = zeroFile
                }), "import 0-byte unicode");

                ctx.Equal(JsonWire.GetString(imp, "fileName"), unicodeFileName, "Unicode filename preserved");
                ctx.Equal(JsonWire.GetString(imp, "sha256")?.ToLowerInvariant(), emptySha, "Empty SHA-256 e3b0c442...");
            }),

        new(
            "T2-F6-04",
            2,
            ["F6"],
            "Mutating a project copy on disk never mutates the content-addressed shared library original",
            async ctx =>
            {
                var src = Path.Combine(ctx.ExternalDir, "immutable_seed.txt");
                var originalBytes = Encoding.UTF8.GetBytes("Original immutable library content");
                File.WriteAllBytes(src, originalBytes);
                var originalSha = BinaryFixtures.ComputeSha256Hex(originalBytes);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "IsolationProj" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var libImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "library",
                    ["source-path"] = src
                }), "library import");
                var libPath = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libImp, "resolvedPath"), "library resolvedPath");

                var copyImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = src
                }), "copy import");
                var copyPath = ctx.NotNullOrWhiteSpace(JsonWire.GetString(copyImp, "resolvedPath"), "copy resolvedPath");

                File.WriteAllText(copyPath, "Mutated project copy only!");
                File.WriteAllText(src, "Mutated external seed!");

                var actualLibSha = BinaryFixtures.ComputeFileSha256Hex(libPath);
                ctx.Equal(actualLibSha, originalSha, "Shared library blob bytes remain 100% immutable");
            }),

        new(
            "T2-F6-05",
            2,
            ["F6"],
            "Importing two distinct external files with identical byte contents into library creates only 1 blob",
            async ctx =>
            {
                var file1 = Path.Combine(ctx.ExternalDir, "dup_one.md");
                var file2 = Path.Combine(ctx.ExternalDir, "dup_two.md");
                const string payload = "Exact identical bytes across two filenames";
                File.WriteAllText(file1, payload, Encoding.UTF8);
                File.WriteAllText(file2, payload, Encoding.UTF8);

                var p1 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "Dedup1" }), "p1");
                var p2 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "Dedup2" }), "p2");
                var pid1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p1, "id"), "pid1");
                var pid2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p2, "id"), "pid2");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid1,
                    ["mode"] = "library",
                    ["source-path"] = file1
                }), "import 1");
                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid2,
                    ["mode"] = "library",
                    ["source-path"] = file2
                }), "import 2");

                var blobs = Directory.GetFiles(Path.Combine(ctx.ProfileDir, "library"), "*", SearchOption.AllDirectories)
                    .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                ctx.Equal(blobs.Length, 1, "Content-addressed library stores exactly 1 physical blob for identical content");
            }),

        // ==================== F7 (5 tests) ====================
        new(
            "T2-F7-01",
            2,
            ["F7"],
            "Asset relink scan-dir returns empty candidates array when directory has no matching hash",
            async ctx =>
            {
                var orig = Path.Combine(ctx.ExternalDir, "target_a.txt");
                File.WriteAllText(orig, "Target A unique bytes");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "EmptyScan" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = orig
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                var emptyScanDir = ctx.CreateSubdirectory("no-match-dir");
                File.WriteAllText(Path.Combine(emptyScanDir, "other.txt"), "Completely different bytes");

                var scan = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid,
                    ["scan-dir"] = emptyScanDir
                }), "scan-dir no match");

                ctx.Equal(JsonWire.GetArray(scan, "candidates").Count, 0, "Zero matching candidates");
            }),

        new(
            "T2-F7-02",
            2,
            ["F7"],
            "Asset relink rejects non-existent new-path",
            async ctx =>
            {
                var orig = Path.Combine(ctx.ExternalDir, "linked_orig.txt");
                File.WriteAllText(orig, "Hello");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "MissingRelink" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = orig
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                var badRelink = await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid,
                    ["new-path"] = Path.Combine(ctx.ExternalDir, "does_not_exist_target.txt")
                });
                ctx.RequireError(badRelink, expectedExactCode: null, "relink missing file");
            }),

        new(
            "T2-F7-03",
            2,
            ["F7"],
            "Asset relink handles mismatched hash cleanly (either error or new revision) and rejects non-existent asset ID",
            async ctx =>
            {
                var orig = Path.Combine(ctx.ExternalDir, "expected_hash.txt");
                File.WriteAllText(orig, "Expected SHA-256 content");
                var wrong = Path.Combine(ctx.ExternalDir, "wrong_hash.txt");
                File.WriteAllText(wrong, "Mismatched SHA-256 content");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "HashMismatch" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = orig
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");
                var origSha = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "sha256"), "origSha");
                File.Delete(orig);

                // 1. Relink with non-existent asset-id MUST return handled error (ok: false)
                var missingRelink = await ctx.SingleAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = "missing-asset-id-404",
                    ["new-path"] = wrong
                });
                ctx.RequireError(missingRelink, expectedExactCode: null, "relink missing asset ID");

                // 2. Refresh with non-existent asset-id MUST return handled error (ok: false)
                var missingRefresh = await ctx.SingleAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = "missing-asset-id-404"
                });
                ctx.RequireError(missingRefresh, expectedExactCode: null, "refresh missing asset ID");

                // 3. Relink to file with different hash: either rejected (ok: false) OR accepted as new revision (ok: true, revisionNumber >= 2)
                var mismatchResp = await ctx.SingleAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid,
                    ["new-path"] = wrong
                });

                if (!mismatchResp.Ok)
                {
                    ctx.RequireError(mismatchResp, expectedExactCode: null, "relink hash mismatch rejection");
                }
                else
                {
                    var relinkData = ctx.RequireOk(mismatchResp, "relink accepted with new revision");
                    ctx.Equal(JsonWire.GetBool(relinkData, "relinked"), true, "relinked == true");
                    var newSha = ctx.NotNullOrWhiteSpace(JsonWire.GetString(relinkData, "sha256"), "new sha256 non-empty");
                    ctx.Require(!string.Equals(newSha, origSha, StringComparison.OrdinalIgnoreCase), "sha256 updated to match new file");
                    var revNum = JsonWire.GetInt32(relinkData, "revisionNumber") ?? 0;
                    ctx.Require(revNum >= 2, $"revisionNumber >= 2 (got {revNum})");
                }
            }),

        new(
            "T2-F7-04",
            2,
            ["F7"],
            "Sequential file edits increment revision numbers monotonically (1 -> 2 -> 3) with distinct hashes",
            async ctx =>
            {
                var ext = Path.Combine(ctx.ExternalDir, "multi_rev.txt");
                File.WriteAllText(ext, "Revision One");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "MultiRev" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = ext
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                File.WriteAllText(ext, "Revision Two");
                var r2 = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?> { ["asset-id"] = aid }), "r2");
                ctx.Equal(JsonWire.GetInt32(r2, "revisionNumber"), 2, "revisionNumber == 2");

                File.WriteAllText(ext, "Revision Three");
                var r3 = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?> { ["asset-id"] = aid }), "r3");
                ctx.Equal(JsonWire.GetInt32(r3, "revisionNumber"), 3, "revisionNumber == 3");

                var revs = JsonWire.GetArray(r3, "revisions");
                ctx.Equal(revs.Count, 3, "3 revisions recorded");
                var hashes = JsonWire.ExtractStringsOrSubProps(revs, "sha256").Distinct(StringComparer.OrdinalIgnoreCase).Count();
                ctx.Equal(hashes, 3, "All 3 revision hashes are distinct");
            }),

        new(
            "T2-F7-05",
            2,
            ["F7"],
            "Repeated asset-refresh calls on an unchanged file are idempotent and insert zero duplicate revisions",
            async ctx =>
            {
                var ext = Path.Combine(ctx.ExternalDir, "idempotent.txt");
                File.WriteAllText(ext, "Idempotent revision payload");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "IdemRev" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = ext
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                JsonElement last = default;
                for (var i = 0; i < 4; i++)
                {
                    last = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?> { ["asset-id"] = aid }), $"refresh #{i + 1}");
                }

                ctx.Equal(JsonWire.GetInt32(last, "revisionNumber"), 1, "revisionNumber stays 1");
                ctx.Equal(JsonWire.GetArray(last, "revisions").Count, 1, "Only 1 revision row exists");
            }),

        // ==================== F8 (5 tests) ====================
        new(
            "T2-F8-01",
            2,
            ["F8"],
            "Preview load gracefully reports kind=unsupported on arbitrary binary files without crashing",
            async ctx =>
            {
                var binPath = Path.Combine(ctx.WorkspaceDir, "random.bin");
                File.WriteAllBytes(binPath, [0x00, 0xFF, 0xFE, 0x81, 0x00, 0x13, 0x37, 0xAA, 0x55]);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Unsupported Binary Preview",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var prev = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "random.bin"
                }), "preview-load random.bin");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(prev, "kind"), "unsupported"), "kind == unsupported");
                ctx.Equal(JsonWire.GetInt64(prev, "byteLength"), 9L, "byteLength == 9");
            }),

        new(
            "T2-F8-02",
            2,
            ["F8"],
            "Preview load truncates oversized multi-megabyte text file safely and sets truncated=true",
            async ctx =>
            {
                var largePath = Path.Combine(ctx.WorkspaceDir, "huge_log.txt");
                const int totalBytes = 3 * 1024 * 1024; // 3 MiB
                var lineBytes = Encoding.ASCII.GetBytes(new string('A', 127) + "\n");
                using (var fs = File.Create(largePath))
                {
                    for (var written = 0; written < totalBytes; written += lineBytes.Length)
                    {
                        fs.Write(lineBytes);
                    }
                }

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Large Text Preview",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var prev = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "huge_log.txt"
                }), "preview-load huge_log.txt");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(prev, "kind"), "text"), "kind == text");
                ctx.Equal(JsonWire.GetBool(prev, "truncated"), true, "truncated == true on 3 MiB file");
                var textContent = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "textContent"), "textContent non-empty");
                ctx.Require(textContent.Length < totalBytes, "Preview textContent is bounded below full 3 MiB file size");
            }),

        new(
            "T2-F8-03",
            2,
            ["F8"],
            "Annotation save rejects negative or inverted text-range offsets",
            async ctx =>
            {
                var txtPath = Path.Combine(ctx.WorkspaceDir, "short.txt");
                File.WriteAllText(txtPath, "Hello world");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Bad Text Range",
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

                var negResp = await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "-3",
                    ["end-offset"] = "5",
                    ["note"] = "Negative offset"
                });
                ctx.RequireError(negResp, expectedExactCode: null, "negative start-offset");

                var invertedResp = await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "8",
                    ["end-offset"] = "2",
                    ["note"] = "Inverted range"
                });
                ctx.RequireError(invertedResp, expectedExactCode: null, "start-offset > end-offset");
            }),

        new(
            "T2-F8-04",
            2,
            ["F8"],
            "Annotation save rejects out-of-bounds or non-positive normalized image regions",
            async ctx =>
            {
                var imgPath = Path.Combine(ctx.WorkspaceDir, "bounds.png");
                File.WriteAllBytes(imgPath, BinaryFixtures.Png1x1);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Bad Image Rect",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = imgPath
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "assetId");

                var overBounds = await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "image",
                    ["x"] = "-0.1",
                    ["y"] = "0.2",
                    ["width"] = "1.4",
                    ["height"] = "0.5",
                    ["note"] = "Out of [0,1] bounds"
                });
                ctx.RequireError(overBounds, expectedExactCode: null, "out-of-bounds image region");

                var zeroWidth = await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "image",
                    ["x"] = "0.1",
                    ["y"] = "0.1",
                    ["width"] = "0",
                    ["height"] = "0.5",
                    ["note"] = "Zero width"
                });
                ctx.RequireError(zeroWidth, expectedExactCode: null, "zero-width image region");
            }),

        new(
            "T2-F8-05",
            2,
            ["F8"],
            "Annotation save on non-existent asset-id fails cleanly with structured error",
            async ctx =>
            {
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Missing Asset Annotation",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var resp = await ctx.SingleAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = "missing-asset-999",
                    ["kind"] = "text",
                    ["start-offset"] = "0",
                    ["end-offset"] = "4",
                    ["note"] = "Missing"
                });
                ctx.RequireError(resp, expectedExactCode: null, "missing asset-id annotation");
            }),

        // ==================== F9 (5 tests) ====================
        new(
            "T2-F9-01",
            2,
            ["F9"],
            "Hostile or unbalanced FTS5 syntax in search-query is sanitized without throwing SQLite syntax errors",
            async ctx =>
            {
                var docPath = Path.Combine(ctx.WorkspaceDir, "sanitize.txt");
                File.WriteAllText(docPath, "SafeTokenAlpha for FTS5 sanitization verification.");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "FTS Sanitize Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = docPath
                }), "import");

                string[] hostileQueries =
                [
                    "\"unclosed quote OR (NEAR( * ^ : AND NOT (",
                    "SafeTokenAlpha\" ) OR \"\" -- '; DROP TABLE workspace_fts;--",
                    "*** ((( ))) NEAR/"
                ];

                foreach (var q in hostileQueries)
                {
                    var res = await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = q
                    });
                    // Must either sanitize and return ok=true hits array, or return a clean handled validation error — never crash!
                    if (res.Ok)
                    {
                        ctx.Require(res.Data.ValueKind == JsonValueKind.Object, "Valid data object on sanitized FTS query");
                    }
                    else
                    {
                        ctx.RequireError(res, expectedExactCode: null, "clean validation error on hostile FTS query");
                    }
                }

                // Confirm normal FTS index remains completely operational afterward
                var cleanHit = ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "\"SafeTokenAlpha OR ("
                }), "sanitized SafeTokenAlpha search");
                ctx.Require(cleanHit.ValueKind == JsonValueKind.Object, "FTS index remains healthy");
            }),

        new(
            "T2-F9-02",
            2,
            ["F9"],
            "FTS5 search-query is strictly scoped to the requested project-id with zero cross-project leakage",
            async ctx =>
            {
                var dirA = ctx.CreateSubdirectory("scope-a");
                var dirB = ctx.CreateSubdirectory("scope-b");
                var fileA = Path.Combine(dirA, "secret_a.txt");
                File.WriteAllText(fileA, "ExclusiveTokenProjectAlpha_7731");

                var pA = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "ScopeA",
                    ["root-path"] = dirA
                }), "pA");
                var pB = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "ScopeB",
                    ["root-path"] = dirB
                }), "pB");
                var pidA = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pA, "id"), "pidA");
                var pidB = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pB, "id"), "pidB");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pidA,
                    ["mode"] = "copy",
                    ["source-path"] = fileA
                }), "import A");

                var hitsA = ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pidA,
                    ["query"] = "ExclusiveTokenProjectAlpha_7731"
                }), "search A");
                ctx.Require(JsonWire.GetArray(hitsA, "hits").Count >= 1, "Project A finds its indexed token");

                var hitsB = ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pidB,
                    ["query"] = "ExclusiveTokenProjectAlpha_7731"
                }), "search B");
                ctx.Equal(JsonWire.GetArray(hitsB, "hits").Count, 0, "Project B returns ZERO hits for Project A's content");
            }),

        new(
            "T2-F9-03",
            2,
            ["F9"],
            "Forgetting a memory purges it from list, memory search, workspace search, and outbound preview across cold restart",
            async ctx =>
            {
                const string secretFact = "PurgedFact_EphemeralNebula_9001";
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "mem-conn",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Purge Memory Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var thread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Purge Check Thread",
                    ["private"] = "false"
                }), "thread");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(thread, "threadId"), "tid");

                var pinned = ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = secretFact,
                    ["source-kind"] = "note",
                    ["source-id"] = "n-purge"
                }), "pin");
                var mid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pinned, "memoryId", "id"), "mid");

                var forgotten = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "forget",
                    ["memory-id"] = mid
                }), "forget");
                ctx.Equal(JsonWire.GetBool(forgotten, "forgotten"), true, "forgotten == true");

                await ctx.RestartAsync();

                var listed = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid
                }), "list after forget+restart");
                ctx.Equal(JsonWire.GetArray(listed, "memories").Count, 0, "Zero memories in list after forget");

                var memSearch = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "search",
                    ["project-id"] = pid,
                    ["query"] = "PurgedFact_EphemeralNebula_9001"
                }), "memory search after forget+restart");
                ctx.Equal(JsonWire.GetArray(memSearch, "memories").Count, 0, "Zero memories in memory_fts search after forget");

                var wsSearch = ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "PurgedFact_EphemeralNebula_9001"
                }), "workspace search after forget+restart");
                ctx.Equal(JsonWire.GetArray(wsSearch, "hits").Count, 0, "Zero hits in workspace search after forget");

                var outPrev = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "mem-conn",
                    ["prompt"] = "Check outbound"
                }), "outbound-preview after forget+restart");
                ctx.Equal(JsonWire.GetArray(outPrev, "includedMemories").Count, 0, "Forgotten memory excluded from outbound preview");
                ctx.DoesNotContain(JsonWire.GetString(outPrev, "serializedPayloadPreview"), secretFact, "Forgotten memory absent from payload preview");
            }),

        new(
            "T2-F9-04",
            2,
            ["F9"],
            "Memory management handles non-existent memory cleanly and rejects blank pinned facts",
            async ctx =>
            {
                // 1. Forgetting a non-existent memory: either ok: false OR ok: true with forgotten: false
                var forgetMissing = await ctx.SingleAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "forget",
                    ["memory-id"] = "missing-memory-id-404"
                });
                if (!forgetMissing.Ok)
                {
                    ctx.RequireError(forgetMissing, expectedExactCode: null, "forget missing memory");
                }
                else
                {
                    var forgetData = ctx.RequireOk(forgetMissing, "idempotent forget missing memory");
                    ctx.Equal(JsonWire.GetBool(forgetData, "forgotten"), false, "Idempotent forget reports forgotten == false for missing ID");
                }

                // 2. Editing a non-existent memory MUST return handled error (ok: false)
                var editMissing = await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "edit",
                    ["memory-id"] = "missing-memory-id-404",
                    ["fact"] = "Updated fact text"
                });
                ctx.RequireError(editMissing, expectedExactCode: null, "edit missing memory returns ok: false");

                // 3. Pinning empty or whitespace-only fact MUST return handled error (ok: false)
                var blankPin = await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "personal",
                    ["fact"] = "   ",
                    ["source-kind"] = "note",
                    ["source-id"] = "blank-note-1"
                });
                ctx.RequireError(blankPin, expectedExactCode: null, "pin empty/whitespace fact returns ok: false");
            }),

        new(
            "T2-F9-05",
            2,
            ["F9"],
            "Project memories and personal memories remain strictly separated across project-id and scope filters",
            async ctx =>
            {
                var p1 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "MemScope1" }), "p1");
                var p2 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "MemScope2" }), "p2");
                var pid1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p1, "id"), "pid1");
                var pid2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p2, "id"), "pid2");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid1,
                    ["fact"] = "OnlyForProjectOne",
                    ["source-kind"] = "note",
                    ["source-id"] = "s1"
                }), "pin p1");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "personal",
                    ["fact"] = "OnlyPersonalGlobalFact",
                    ["source-kind"] = "note",
                    ["source-id"] = "s2"
                }), "pin personal");

                var listP2 = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["scope"] = "project",
                    ["project-id"] = pid2
                }), "list p2");
                var p2Facts = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(listP2, "memories"), "factText", "fact");
                ctx.Require(!p2Facts.Contains("OnlyForProjectOne", StringComparer.Ordinal), "Project 2 excludes Project 1 memory");
                ctx.Require(!p2Facts.Contains("OnlyPersonalGlobalFact", StringComparer.Ordinal), "Project scope list excludes personal memory");

                var listPersonal = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["scope"] = "personal"
                }), "list personal");
                var personalFacts = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(listPersonal, "memories"), "factText", "fact");
                ctx.Require(personalFacts.Contains("OnlyPersonalGlobalFact", StringComparer.Ordinal), "Personal scope list includes personal memory");
                ctx.Require(!personalFacts.Contains("OnlyForProjectOne", StringComparer.Ordinal), "Personal scope list excludes project memory");
            }),

        // ==================== F10 (5 tests) ====================
        new(
            "T2-F10-01",
            2,
            ["F10"],
            "Private thread outbound preview omits unselected project assets while sending only explicitly selected asset-ids",
            async ctx =>
            {
                var unselectedFile = Path.Combine(ctx.WorkspaceDir, "unselected_secret.txt");
                var selectedFile = Path.Combine(ctx.WorkspaceDir, "explicit_allowed.txt");
                File.WriteAllText(unselectedFile, "UnselectedSecretPayload_NoSend");
                File.WriteAllText(selectedFile, "ExplicitlySelectedPayload_SendOk");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "iso-conn",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Selective Private Project",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = "ProjectSecretInstructions_NoSend"
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = unselectedFile
                }), "import unselected");

                var selImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = selectedFile
                }), "import selected");
                var selectedAid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(selImp, "assetId", "id"), "selectedAid");

                var privThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Selective Private",
                    ["private"] = "true"
                }), "private thread");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(privThread, "threadId"), "tid");

                var preview = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "iso-conn",
                    ["prompt"] = "Analyze only selected",
                    ["asset-ids"] = selectedAid
                }), "outbound-preview selective private");

                var incAssets = JsonWire.GetArray(preview, "includedAssets");
                ctx.Equal(incAssets.Count, 1, "Exactly 1 explicitly selected asset included");
                ctx.Equal(JsonWire.GetString(incAssets[0], "fileName"), "explicit_allowed.txt", "Included asset is explicit_allowed.txt");
                ctx.Require(string.IsNullOrEmpty(JsonWire.GetString(preview, "includedInstructions")), "Project instructions still omitted");
                ctx.DoesNotContain(JsonWire.GetString(preview, "serializedPayloadPreview"), "UnselectedSecretPayload_NoSend", "Unselected asset omitted");
            }),

        new(
            "T2-F10-02",
            2,
            ["F10"],
            "All 17 remaining live-account, hardware-baseline, and M9 packaging/release tasks in development-checklist.html remain unchecked",
            ctx =>
            {
                var checklistPath = Path.Combine(ctx.RepoRoot, "docs", "development-checklist.html");
                var parsed = ChecklistAuditor.ParseChecklistFile(checklistPath);

                ctx.Equal(ChecklistAuditor.ExpectedUncheckedTaskIds.Count, 17, "Expected 17 open tasks");
                foreach (var openId in ChecklistAuditor.ExpectedUncheckedTaskIds)
                {
                    ctx.Require(parsed.Checkboxes.TryGetValue(openId, out var isChecked), $"Checkbox '{openId}' must exist in HTML");
                    ctx.Equal(isChecked, false, $"Live/hardware/future task '{openId}' MUST remain unchecked");
                }

                return Task.CompletedTask;
            }),

        new(
            "T2-F10-03",
            2,
            ["F10"],
            "All 157 verified M0-M10 tasks in development-checklist.html are checked and match milestone summaries",
            ctx =>
            {
                var checklistPath = Path.Combine(ctx.RepoRoot, "docs", "development-checklist.html");
                var parsed = ChecklistAuditor.ParseChecklistFile(checklistPath);

                ctx.Equal(ChecklistAuditor.ExpectedCheckedTaskIds.Count, 157, "Expected 157 checked tasks");
                foreach (var doneId in ChecklistAuditor.ExpectedCheckedTaskIds)
                {
                    ctx.Require(parsed.Checkboxes.TryGetValue(doneId, out var isChecked), $"Checkbox '{doneId}' must exist in HTML");
                    ctx.Equal(isChecked, true, $"Offline-verified task '{doneId}' must be checked");
                }

                foreach (var (mId, (expectedDone, expectedTotal)) in ChecklistAuditor.ExpectedMilestoneCounts)
                {
                    ctx.Require(parsed.MilestoneSummaryCounts.TryGetValue(mId, out var summaryText), $"Summary count for {mId} present");
                    ctx.Equal(summaryText, $"{expectedDone} of {expectedTotal} complete", $"Milestone {mId} summary count");
                }

                return Task.CompletedTask;
            }),

        new(
            "T2-F10-04",
            2,
            ["F10"],
            "Outbound preview rejects unknown thread-id or unknown connection-id with structured error",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "valid-conn",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "save valid-conn");

                var badThread = await ctx.SingleAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = "missing-thread-404",
                    ["connection-id"] = "valid-conn",
                    ["prompt"] = "Hello"
                });
                ctx.RequireError(badThread, expectedExactCode: null, "missing thread-id");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "P" }), "proj");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var thread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Valid Thread"
                }), "thread");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(thread, "threadId"), "tid");

                var badConn = await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "missing-connection-404",
                    ["prompt"] = "Hello"
                });
                ctx.RequireError(badConn, expectedExactCode: null, "missing connection-id");
            }),

        new(
            "T2-F10-05",
            2,
            ["F10"],
            "DPAPI --isolated-vault encrypts stored API keys with zero UTF-8 or UTF-16LE plaintext bytes in any profile file",
            async ctx =>
            {
                const string topSecretKey = "sk-dpapi-super-secret-canary-token-778899";

                var saved = ctx.RequireOk(await ctx.SingleAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "vault-canary",
                    ["name"] = "Vault Canary Profile",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "work_api",
                    ["api-key"] = topSecretKey
                }), "save vault-canary");

                ctx.Equal(JsonWire.GetBool(saved, "hasStoredSecret"), true, "hasStoredSecret == true");
                var vaultPath = Path.Combine(ctx.ProfileDir, "test-vault.bin");
                ctx.Require(File.Exists(vaultPath), $"Expected DPAPI vault file at '{vaultPath}'.");
                ctx.Require(new FileInfo(vaultPath).Length > 0, "test-vault.bin must be non-empty.");

                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, topSecretKey);
            }),

        // ==================== F11 (5 tests) ====================
        new(
            "T2-F11-01",
            2,
            ["F11"],
            "Reject blank/whitespace task title, blank/whitespace step title, and unsupported step kind with invalid_argument",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("F11NegTitles", ctx.WorkspaceDir);

                var blankTask = await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "   "
                });
                ctx.RequireError(blankTask, "invalid_argument", "blank work-task title");

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Valid Task"
                }), "valid task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                ctx.RequireError(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = ""
                }), "invalid_argument", "empty step title");

                ctx.RequireError(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Bad Kind Step",
                    ["kind"] = "bogus_kind"
                }), "invalid_argument", "unsupported step kind on add");

                var step = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Editable Step",
                    ["kind"] = "note"
                }), "valid step"), "step");
                var stepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(step, "id", "stepId"), "stepId");

                ctx.RequireError(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "update",
                    ["step-id"] = stepId,
                    ["title"] = "  "
                }), "invalid_argument", "whitespace step title on update");

                ctx.RequireError(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "update",
                    ["step-id"] = stepId,
                    ["kind"] = "bogus_kind"
                }), "invalid_argument", "unsupported step kind on update");
            }),

        new(
            "T2-F11-02",
            2,
            ["F11"],
            "Reject work-step update and remove on a completed step with invalid_step_state, preserving immutable journal history",
            async ctx =>
            {
                var doc = Path.Combine(ctx.WorkspaceDir, "immutable.txt");
                await File.WriteAllTextAsync(doc, "Immutable step baseline", new UTF8Encoding(false));
                var sha = ctx.ComputeFileSha256Hex(doc);

                var pid = await ctx.CreateProjectAsync("ImmutableStepProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Completed Step Guard"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var step = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Completed Read",
                    ["kind"] = "read",
                    ["target-path"] = "immutable.txt",
                    ["operation-id"] = "op-imm-1"
                }), "add step"), "step");
                var stepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(step, "id", "stepId"), "stepId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-imm-1",
                    ["task-id"] = taskId,
                    ["step-id"] = stepId
                }), "grant read");

                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepId,
                    ["operation-id"] = "op-imm-1",
                    ["path"] = "immutable.txt"
                }), "complete step");

                ctx.RequireError(await ctx.SingleAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "update",
                    ["step-id"] = stepId,
                    ["title"] = "Mutated Completed Title"
                }), "invalid_step_state", "update completed step");

                ctx.RequireError(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "remove",
                    ["step-id"] = stepId
                }), "invalid_step_state", "remove completed step");

                var gotTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get task"), "task");
                var s = JsonWire.GetArray(gotTask, "steps").Single();
                ctx.Equal(JsonWire.GetString(s, "title"), "Completed Read", "Completed step title unchanged");
                ctx.Equal(JsonWire.GetString(s, "operationId"), "op-imm-1", "operationId unchanged");
                ctx.Equal(JsonWire.GetString(s, "sourceSha256")?.ToLowerInvariant(), sha, "sourceSha256 unchanged");
                ctx.Equal(JsonWire.GetInt32(s, "executionCount"), 1, "executionCount == 1");
            }),

        new(
            "T2-F11-03",
            2,
            ["F11"],
            "Reject unknown or mismatched IDs across work-task, work-step, and work-mode (project_not_found, task_not_found, step_not_found, thread_not_found, invalid_argument)",
            async ctx =>
            {
                ctx.RequireError(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = "missing-proj-404",
                    ["title"] = "Orphan Task"
                }), "project_not_found", "create task on missing project");

                ctx.RequireError(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["thread-id"] = "missing-thread-404"
                }), "thread_not_found", "work-mode get missing thread-id");

                var pid = await ctx.CreateProjectAsync("ValidLookupProj", ctx.WorkspaceDir);
                var otherPid = await ctx.CreateProjectAsync("OtherBoundLookupProj", ctx.CreateSubdirectory("other-ws"));
                var otherProjectTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = otherPid,
                    ["title"] = "Thread Bound To Other Project"
                }), "create thread on otherPid"), "threadId", "id"), "otherProjectTid");

                ctx.RequireErrorOneOf(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["thread-id"] = otherProjectTid,
                    ["title"] = "Cross-Project Thread Task"
                }), ["invalid_argument", "thread_not_found"], "create task with thread bound to another project");

                ctx.RequireError(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = "missing-task-404"
                }), "task_not_found", "single get missing task-id");

                ctx.RequireError(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "pause",
                    ["task-id"] = "missing-task-404"
                }), "task_not_found", "pause missing task-id");

                ctx.RequireError(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["task-id"] = "missing-task-404"
                }), "task_not_found", "cancel missing task-id");

                ctx.RequireError(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "update",
                    ["step-id"] = "missing-step-404",
                    ["title"] = "Nope"
                }), "step_not_found", "update missing step-id");

                ctx.RequireError(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "remove",
                    ["step-id"] = "missing-step-404"
                }), "step_not_found", "remove missing step-id");
            }),

        new(
            "T2-F11-04",
            2,
            ["F11"],
            "Reject malformed --steps-json on create and incomplete/duplicate/unknown --step-ids on work-step reorder",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("ReorderGuardProj", ctx.WorkspaceDir);

                ctx.RequireError(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Bad JSON Task",
                    ["steps-json"] = "{malformed"
                }), "invalid_argument", "malformed steps-json");

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Three Step Plan"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var s1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "S1"
                }), "s1"), "step"), "id", "stepId"), "s1");
                var s2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "S2"
                }), "s2"), "step"), "id", "stepId"), "s2");
                var s3 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "S3"
                }), "s3"), "step"), "id", "stepId"), "s3");

                ctx.RequireError(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "reorder",
                    ["task-id"] = taskId,
                    ["step-ids"] = JsonSerializer.Serialize(new[] { s1, s2 })
                }), "invalid_argument", "incomplete step-ids subset");

                ctx.RequireError(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "reorder",
                    ["task-id"] = taskId,
                    ["step-ids"] = JsonSerializer.Serialize(new[] { s1, s1, s2 })
                }), "invalid_argument", "duplicate step-ids");

                ctx.RequireErrorOneOf(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "reorder",
                    ["task-id"] = taskId,
                    ["step-ids"] = JsonSerializer.Serialize(new[] { s1, s2, "missing-step-999" })
                }), ["invalid_argument", "step_not_found"], "unknown step-id in reorder");

                var got = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get task"), "task");
                var order = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(got, "steps"), "id", "stepId");
                ctx.Equal(string.Join(",", order), $"{s1},{s2},{s3}", "Original [s1, s2, s3] order preserved");
            }),

        new(
            "T2-F11-05",
            2,
            ["F11"],
            "Enforce strict cross-project isolation in work-task list and safe handling of cancel on idle/already-cancelled task",
            async ctx =>
            {
                var pA = await ctx.CreateProjectAsync("IsoTaskA", ctx.CreateSubdirectory("ws-a"));
                var pB = await ctx.CreateProjectAsync("IsoTaskB", ctx.CreateSubdirectory("ws-b"));

                var tA = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create", ["project-id"] = pA, ["title"] = "Task Alpha"
                }), "create tA"), "task"), "id", "taskId"), "tA");
                var tB = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create", ["project-id"] = pB, ["title"] = "Task Beta"
                }), "create tB"), "task"), "id", "taskId"), "tB");

                var listA = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "list", ["project-id"] = pA
                }), "list A"), "tasks"), "id", "taskId");
                var listB = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "list", ["project-id"] = pB
                }), "list B"), "tasks"), "id", "taskId");

                ctx.Require(listA.Contains(tA, StringComparer.Ordinal) && !listA.Contains(tB, StringComparer.Ordinal), "Project A lists only tA");
                ctx.Require(listB.Contains(tB, StringComparer.Ordinal) && !listB.Contains(tA, StringComparer.Ordinal), "Project B lists only tB");

                var cancel1 = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["task-id"] = tA
                }), "cancel idle tA");
                var cancel1Task = JsonWire.UnwrapObject(cancel1, "task");
                ctx.Equal(JsonWire.GetBool(cancel1, "stoppedProcess") ?? false, false, "stoppedProcess == false on idle task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(cancel1Task, "status"), "cancelled"), "task status == cancelled");

                var cancel2 = await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["task-id"] = tA
                });
                if (cancel2.Ok)
                {
                    ctx.Equal(JsonWire.GetBool(cancel2.Data, "stoppedProcess") ?? false, false, "Idempotent second cancel stoppedProcess == false");
                }
                else
                {
                    ctx.RequireError(cancel2, expectedExactCode: null, "Clean structured error on second cancel");
                }
            }),

        // ==================== F12 (5 tests) ====================
        new(
            "T2-F12-01",
            2,
            ["F12"],
            "Block .. parent traversal, sibling-prefix, UNC share, and NTFS ADS (:) in work-read & work-search with zero secret leakage",
            async ctx =>
            {
                var ws = ctx.CreateSubdirectory("ws");
                var wsEvil = Path.Combine(ctx.TempRoot, "ws_evil");
                Directory.CreateDirectory(wsEvil);
                const string secretCanary = "SIBLING_SECRET_CANARY_9911";
                var evilFile = Path.Combine(wsEvil, "secret.txt");
                await File.WriteAllTextAsync(evilFile, secretCanary, new UTF8Encoding(false));
                await File.WriteAllTextAsync(Path.Combine(ws, "notes.txt"), "Safe notes", new UTF8Encoding(false));

                var pid = await ctx.CreateProjectAsync("ScopeGuardProj", ws);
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

                foreach (var badPath in new[] { "../ws_evil/secret.txt", evilFile, @"\\127.0.0.1\share\secret.txt" })
                {
                    var r = await ctx.SingleAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = badPath
                    });
                    ctx.RequireError(r, "outside_workspace_scope", $"work-read blocked '{badPath}'");
                    ctx.DoesNotContain(r.RawJson, secretCanary, "Zero secret leakage in error JSON");
                }

                var adsRead = await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "notes.txt:secret"
                });
                ctx.RequireErrorOneOf(adsRead, ["outside_workspace_scope", "invalid_argument"], "NTFS ADS path blocked");

                var searchEscape = await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "SIBLING",
                    ["path-prefix"] = "../ws_evil"
                });
                ctx.RequireError(searchEscape, "outside_workspace_scope", "work-search --path-prefix sibling escape blocked");
            }),

        new(
            "T2-F12-02",
            2,
            ["F12"],
            "Block leaf & intermediate NTFS directory junction escapes on work-read, work-search, and work-grant, and break in-scope cycles",
            async ctx =>
            {
                const string extSecret = "EXTERNAL_JUNCTION_CANARY_4402";
                await File.WriteAllTextAsync(Path.Combine(ctx.ExternalDir, "leak.txt"), extSecret, new UTF8Encoding(false));
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "safe.txt"), "InScopeCycleSafeToken_12", new UTF8Encoding(false));

                var juncLeaf = Path.Combine(ctx.WorkspaceDir, "junc_leaf");
                var juncMid = Path.Combine(ctx.WorkspaceDir, "nested", "junc_mid");
                var juncCycle = Path.Combine(ctx.WorkspaceDir, "sub", "loop");

                ctx.CreateDirectoryJunction(juncLeaf, ctx.ExternalDir);
                ctx.CreateDirectoryJunction(juncMid, ctx.ExternalDir);
                ctx.CreateDirectoryJunction(juncCycle, ctx.WorkspaceDir);

                var pid = await ctx.CreateProjectAsync("JunctionBlockProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant root read");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "search",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant root search");

                var leafFile = await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "junc_leaf/leak.txt",
                    ["mode"] = "file"
                });
                ctx.RequireError(leafFile, "outside_workspace_scope", "leaf junction file read");
                ctx.DoesNotContain(leafFile.RawJson, extSecret, "No external secret leaked");

                var midList = await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "nested/junc_mid",
                    ["mode"] = "list"
                });
                ctx.RequireError(midList, "outside_workspace_scope", "intermediate junction directory list");

                var prefixSearch = await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "CANARY",
                    ["path-prefix"] = "nested/junc_mid"
                });
                ctx.RequireError(prefixSearch, "outside_workspace_scope", "junction path-prefix search");

                var badGrant = await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = "junc_leaf"
                });
                ctx.RequireError(badGrant, "outside_workspace_scope", "grant scope-path junction escape");

                var badCheck = await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "check",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["target-path"] = "nested/junc_mid/leak.txt"
                });
                ctx.RequireError(badCheck, "outside_workspace_scope", "grant check junction escape");

                var cycleSearch = ctx.RequireOk(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "InScopeCycleSafeToken_12"
                }, timeoutOverride: TimeSpan.FromSeconds(5)), "root search with junction cycle");
                ctx.DoesNotContain(cycleSearch.GetRawText(), extSecret, "Root search skipped escaping junctions");
            }),

        new(
            "T2-F12-03",
            2,
            ["F12"],
            "Rootless project (rootPath == null) rejects work-read, work-search, and work-grant with project_has_no_root",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("RootlessWorkProj", rootPath: null);

                ctx.RequireError(await ctx.SingleAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "."
                }), "project_has_no_root", "single work-read on rootless project");

                ctx.RequireError(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "anything"
                }), "project_has_no_root", "work-search on rootless project");

                ctx.RequireError(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "project_has_no_root", "work-grant record on rootless project");
            }),

        new(
            "T2-F12-04",
            2,
            ["F12"],
            "Enforce permission_denied on ungranted read/search, exhausted once grant, explicit deny grant, and revoked grant",
            async ctx =>
            {
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "doc.txt"), "Protected text", new UTF8Encoding(false));
                var pid = await ctx.CreateProjectAsync("PermDeniedProj", ctx.WorkspaceDir);

                ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "doc.txt"
                }), "permission_denied", "ungranted work-read");

                ctx.RequireError(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "Protected"
                }), "permission_denied", "ungranted work-search");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-exhaust-1"
                }), "record once grant");

                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "doc.txt",
                    ["operation-id"] = "op-exhaust-1"
                }), "consume once grant");

                ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "doc.txt",
                    ["operation-id"] = "op-exhaust-1"
                }), "permission_denied", "replay consumed once grant");

                ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "doc.txt",
                    ["operation-id"] = "op-exhaust-2"
                }), "permission_denied", "different op on consumed once grant");

                var scopeGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "record scope grant"), "grant");
                var scopeGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(scopeGrant, "id", "grantId"), "scopeGrantId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "revoke",
                    ["grant-id"] = scopeGrantId
                }), "revoke scope grant");

                ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "doc.txt",
                    ["grant-id"] = scopeGrantId
                }), "permission_denied", "use revoked grant");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "search",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "deny"
                }), "record explicit deny");

                ctx.RequireError(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "Protected"
                }), "permission_denied", "explicit deny grant blocks search");

                ctx.RequireError(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "revoke",
                    ["grant-id"] = "missing-grant-404"
                }), "grant_not_found", "revoke missing grant");
            }),

        new(
            "T2-F12-05",
            2,
            ["F12"],
            "Enforce cross-project grant isolation, capability mismatch, and missing --operation-id on once allow grant",
            async ctx =>
            {
                var wsAlpha = ctx.CreateSubdirectory("alpha-ws");
                var wsBeta = ctx.CreateSubdirectory("beta-ws");
                await File.WriteAllTextAsync(Path.Combine(wsAlpha, "file.txt"), "Alpha", new UTF8Encoding(false));
                await File.WriteAllTextAsync(Path.Combine(wsBeta, "file.txt"), "Beta", new UTF8Encoding(false));

                var alphaId = await ctx.CreateProjectAsync("AlphaGrantIso", wsAlpha);
                var betaId = await ctx.CreateProjectAsync("BetaGrantIso", wsBeta);

                var alphaReadGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = alphaId,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant alpha read"), "grant");
                var alphaGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(alphaReadGrant, "id", "grantId"), "alphaGrantId");

                ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId,
                    ["path"] = "file.txt",
                    ["grant-id"] = alphaGrantId
                }), "permission_denied", "Alpha grant rejected on Beta");

                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["path"] = "file.txt",
                    ["content"] = "AlphaModified",
                    ["operation-id"] = "op-cap-mismatch"
                }), "stage alpha edit"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                ctx.RequireError(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId,
                    ["grant-id"] = alphaGrantId
                }), "permission_denied", "read grant rejected for write commit");

                ctx.RequireError(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = alphaId,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow"
                }), "invalid_argument", "once allow grant without operation-id");
            }),

        // ==================== F13 (5 tests) ====================
        new(
            "T2-F13-01",
            2,
            ["F13"],
            "Block work-stage targeting .., sibling-prefix, external path, or leaf/intermediate NTFS junction with outside_workspace_scope",
            async ctx =>
            {
                var extExisting = Path.Combine(ctx.ExternalDir, "ext.txt");
                await File.WriteAllTextAsync(extExisting, "KeepExternalUntouched", new UTF8Encoding(false));
                var extOrigSha = ctx.ComputeFileSha256Hex(extExisting);

                ctx.CreateDirectoryJunction(Path.Combine(ctx.WorkspaceDir, "junc_leaf"), ctx.ExternalDir);
                ctx.CreateDirectoryJunction(Path.Combine(ctx.WorkspaceDir, "nested", "junc_mid"), ctx.ExternalDir);

                var pid = await ctx.CreateProjectAsync("StageEscapeProj", ctx.WorkspaceDir);
                string[] forbiddenTargets =
                [
                    "../external/ext.txt",
                    Path.Combine(ctx.ExternalDir, "created_outside.txt"),
                    "junc_leaf/ext.txt",
                    "nested/junc_mid/new_outside.txt"
                ];

                foreach (var target in forbiddenTargets)
                {
                    var resp = await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = target,
                        ["content"] = "MaliciousStagePayload"
                    });
                    ctx.RequireError(resp, "outside_workspace_scope", $"work-stage blocked '{target}'");
                }

                ctx.Equal(ctx.ComputeFileSha256Hex(extExisting), extOrigSha, "External file SHA-256 unchanged");
                ctx.Equal(Directory.GetFiles(ctx.ExternalDir).Length, 1, "Zero new files created in ExternalDir");
            }),

        new(
            "T2-F13-02",
            2,
            ["F13"],
            "Concurrent external edit between work-stage and work-commit (existing edit & new-file creation race) fails with concurrent_modification",
            async ctx =>
            {
                var appPath = Path.Combine(ctx.WorkspaceDir, "App.cs");
                await File.WriteAllTextAsync(appPath, "// v1 baseline\n", new UTF8Encoding(false));

                var pid = await ctx.CreateProjectAsync("ConcurrentCommitProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant project_scope write");

                var stagedEdit = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "App.cs",
                    ["content"] = "// proposed v2\n",
                    ["operation-id"] = "op-race-existing"
                }), "stage existing file"), "stagedChange", "staged");
                var stagedEditId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stagedEdit, "id", "stagedChangeId"), "stagedEditId");

                const string externalEdit = "// external manual hotfix v1.5\n";
                await File.WriteAllTextAsync(appPath, externalEdit, new UTF8Encoding(false));
                var extSha = ctx.ComputeFileSha256Hex(appPath);

                var diffAfterExt = ctx.RequireOk(await ctx.BatchAsync("work-diff", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedEditId
                }), "work-diff after external edit");
                var diffObj = JsonWire.UnwrapObject(diffAfterExt, "stagedChange", "staged");
                var liveMatches = JsonWire.GetBool(diffObj, "liveMatchesSource") ?? JsonWire.GetBool(diffAfterExt, "liveMatchesSource");
                ctx.Equal(liveMatches, false, "liveMatchesSource == false after external edit");

                var conflictCommit = await ctx.SingleAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedEditId
                });
                ctx.RequireError(conflictCommit, "concurrent_modification", "commit existing file after external edit");
                ctx.Equal(ctx.ComputeFileSha256Hex(appPath), extSha, "External hotfix bytes preserved intact");

                // New-file creation race: sourceExists == false at stage time, then created externally before commit
                var racePath = Path.Combine(ctx.WorkspaceDir, "Race.cs");
                var stagedNew = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "Race.cs",
                    ["content"] = "// staged new file\n",
                    ["operation-id"] = "op-race-new"
                }), "stage new file"), "stagedChange", "staged");
                var stagedNewId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stagedNew, "id", "stagedChangeId"), "stagedNewId");

                await File.WriteAllTextAsync(racePath, "// externally created first\n", new UTF8Encoding(false));
                var raceExtSha = ctx.ComputeFileSha256Hex(racePath);

                var raceCommit = await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedNewId
                });
                ctx.RequireError(raceCommit, "concurrent_modification", "commit new file after external creation");
                ctx.Equal(ctx.ComputeFileSha256Hex(racePath), raceExtSha, "Externally created Race.cs preserved intact");
            }),

        new(
            "T2-F13-03",
            2,
            ["F13"],
            "Concurrent external edit AFTER work-commit blocks work-undo with concurrent_modification without overwriting manual changes",
            async ctx =>
            {
                var svcPath = Path.Combine(ctx.WorkspaceDir, "Service.cs");
                await File.WriteAllTextAsync(svcPath, "// v1\n", new UTF8Encoding(false));

                var pid = await ctx.CreateProjectAsync("UndoConflictProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant write");

                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "Service.cs",
                    ["content"] = "// v2 committed\n",
                    ["operation-id"] = "op-undo-race"
                }), "stage v2"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                }), "commit v2");

                const string v3Manual = "// v3 manual post-commit edit\n";
                await File.WriteAllTextAsync(svcPath, v3Manual, new UTF8Encoding(false));
                var manualSha = ctx.ComputeFileSha256Hex(svcPath);

                var undoResp = await ctx.SingleAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                });
                ctx.RequireError(undoResp, "concurrent_modification", "work-undo after manual post-commit edit");
                ctx.Equal(ctx.ComputeFileSha256Hex(svcPath), manualSha, "Manual post-commit bytes preserved on undo conflict");
            }),

        new(
            "T2-F13-04",
            2,
            ["F13"],
            "Reject ungranted work-commit (permission_denied), reject committing denied change leaving disk SHA-256 unchanged, and reject double commit (already_committed)",
            async ctx =>
            {
                var filePath = Path.Combine(ctx.WorkspaceDir, "StateGuard.cs");
                await File.WriteAllTextAsync(filePath, "// v1 original\n", new UTF8Encoding(false));
                var origSha = ctx.ComputeFileSha256Hex(filePath);

                var pid = await ctx.CreateProjectAsync("CommitStateGuardsProj", ctx.WorkspaceDir);

                // 1. Ungranted commit -> permission_denied
                var s1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "StateGuard.cs",
                    ["content"] = "// ungranted edit\n",
                    ["operation-id"] = "op-state-1"
                }), "stage s1"), "stagedChange", "staged");
                var s1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s1, "id", "stagedChangeId"), "s1Id");

                ctx.RequireError(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = s1Id
                }), "permission_denied", "ungranted work-commit");
                ctx.Equal(ctx.ComputeFileSha256Hex(filePath), origSha, "Disk unchanged after ungranted commit");

                // 2. Deny s1 then attempt commit with project_scope write grant -> rejected, disk SHA-256 unchanged
                ctx.RequireOk(await ctx.BatchAsync("work-deny", new Dictionary<string, string?>
                {
                    ["staged-id"] = s1Id,
                    ["reason"] = "Declined"
                }), "deny s1");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant write");

                var commitAfterDeny = await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = s1Id
                });
                ctx.RequireErrorOneOf(commitAfterDeny, ["invalid_step_state", "invalid_argument", "already_committed"], "commit denied staged change");
                ctx.Equal(ctx.ComputeFileSha256Hex(filePath), origSha, "Denied staged write left disk SHA-256 unchanged");

                // 3. Valid commit followed by second commit on same stagedId -> already_committed
                var s2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "StateGuard.cs",
                    ["content"] = "// v2 legitimate\n",
                    ["operation-id"] = "op-state-2"
                }), "stage s2"), "stagedChange", "staged");
                var s2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s2, "id", "stagedChangeId"), "s2Id");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = s2Id
                }), "first commit s2");

                ctx.RequireError(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = s2Id
                }), "already_committed", "double work-commit on s2");
            }),

        new(
            "T2-F13-05",
            2,
            ["F13"],
            "Reject unknown --staged-id (staged_change_not_found) across diff/commit/deny/undo and reject work-undo before commit",
            async ctx =>
            {
                var filePath = Path.Combine(ctx.WorkspaceDir, "UncommittedUndo.txt");
                await File.WriteAllTextAsync(filePath, "UncommittedBaseline", new UTF8Encoding(false));
                var origSha = ctx.ComputeFileSha256Hex(filePath);

                foreach (var cmd in new[] { "work-diff", "work-commit", "work-deny", "work-undo" })
                {
                    var missing = await ctx.BatchAsync(cmd, new Dictionary<string, string?>
                    {
                        ["staged-id"] = "missing-staged-404"
                    });
                    ctx.RequireError(missing, "staged_change_not_found", $"{cmd} missing staged-id");
                }

                var pid = await ctx.CreateProjectAsync("UndoBeforeCommitProj", ctx.WorkspaceDir);
                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "UncommittedUndo.txt",
                    ["content"] = "ProposedButNotCommitted"
                }), "stage uncommitted"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                var prematureUndo = await ctx.BatchAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                });
                ctx.RequireErrorOneOf(prematureUndo, ["invalid_step_state", "invalid_argument"], "work-undo before commit");
                ctx.Equal(ctx.ComputeFileSha256Hex(filePath), origSha, "Disk untouched after rejected premature undo");
            }),

        // ==================== F14 (5 tests) ====================
        new(
            "T2-F14-01",
            2,
            ["F14"],
            "Block work-command preview when --working-dir escapes via .., external path, or NTFS junction, or on rootless project",
            async ctx =>
            {
                ctx.CreateDirectoryJunction(Path.Combine(ctx.WorkspaceDir, "junc_cwd"), ctx.ExternalDir);
                var pid = await ctx.CreateProjectAsync("CmdCwdEscapeProj", ctx.WorkspaceDir);

                foreach (var badCwd in new[] { "../external", ctx.ExternalDir, "junc_cwd" })
                {
                    var resp = await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "preview",
                        ["project-id"] = pid,
                        ["executable"] = ctx.MockWorkerExe,
                        ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "hi" }),
                        ["working-dir"] = badCwd,
                        ["expected-effects"] = "Should fail scope validation"
                    });
                    ctx.RequireError(resp, "outside_workspace_scope", $"work-command preview working-dir '{badCwd}'");
                }

                var rootlessId = await ctx.CreateProjectAsync("RootlessCmdProj", rootPath: null);
                var rootlessResp = await ctx.SingleAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = rootlessId,
                    ["executable"] = ctx.MockWorkerExe,
                    ["expected-effects"] = "Rootless preview"
                });
                ctx.RequireError(rootlessResp, "project_has_no_root", "rootless work-command preview");
            }),

        new(
            "T2-F14-02",
            2,
            ["F14"],
            "Reject ungranted work-command run/start (permission_denied), missing command-run-id, and blank executable/expected-effects",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("CmdValidationProj", ctx.WorkspaceDir);

                ctx.RequireError(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = "   ",
                    ["expected-effects"] = "Non-empty"
                }), "invalid_argument", "blank executable");

                ctx.RequireError(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["expected-effects"] = "   "
                }), "invalid_argument", "blank expected-effects");

                foreach (var act in new[] { "run", "status", "cancel" })
                {
                    ctx.RequireError(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = act,
                        ["command-run-id"] = "missing-cmdrun-404"
                    }), "command_run_not_found", $"work-command {act} missing ID");
                }

                // Grant read & write ONLY (no command grant)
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
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant write");

                var prev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--write-file", "forbidden.txt", "boom" }),
                    ["expected-effects"] = "Must not execute without command grant"
                }), "valid preview"), "preview", "commandRun");
                var cmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId", "id"), "cmdRunId");

                ctx.RequireError(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmdRunId
                }), "permission_denied", "ungranted work-command run");

                ctx.RequireError(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "start",
                    ["command-run-id"] = cmdRunId
                }), "permission_denied", "ungranted work-command start");

                ctx.Require(!File.Exists(Path.Combine(ctx.WorkspaceDir, "forbidden.txt")), "Zero side effects when command denied");
            }),

        new(
            "T2-F14-03",
            2,
            ["F14"],
            "Enforce wall-clock --timeout-ms (timedOut == true) and terminate hung child + grandchild process tree cleanly",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("CmdTimeoutProj", ctx.WorkspaceDir);
                var childPidFile = Path.Combine(ctx.TempRoot, "timeout_child.pid");
                var grandchildPidFile = Path.Combine(ctx.TempRoot, "timeout_grandchild.pid");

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
                    ["expected-effects"] = "Sleep past 800ms timeout",
                    ["timeout-ms"] = "800",
                    ["operation-id"] = "op-cmd-timeout"
                }), "preview hung command"), "preview", "commandRun");
                var cmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId", "id"), "cmdRunId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-cmd-timeout"
                }), "grant command");

                var childPid = 0;
                var grandchildPid = 0;
                try
                {
                    var sw = Stopwatch.StartNew();
                    var runResp = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["command-run-id"] = cmdRunId
                    }, timeoutOverride: TimeSpan.FromSeconds(10)), "run timed-out command");
                    sw.Stop();

                    var runObj = JsonWire.UnwrapObject(runResp, "commandRun");
                    ctx.Equal(JsonWire.GetBool(runObj, "timedOut"), true, "timedOut == true");
                    ctx.Require(sw.Elapsed < TimeSpan.FromSeconds(7), $"Command timed out promptly ({sw.ElapsedMilliseconds} ms)");

                    childPid = await ctx.WaitForPidFileAsync(childPidFile, TimeSpan.FromSeconds(3));
                    grandchildPid = await ctx.WaitForPidFileAsync(grandchildPidFile, TimeSpan.FromSeconds(3));
                    await ctx.AssertProcessExitedAsync(childPid, TimeSpan.FromSeconds(3), "Timed-out child process killed");
                    await ctx.AssertProcessExitedAsync(grandchildPid, TimeSpan.FromSeconds(3), "Timed-out grandchild process killed");
                }
                finally
                {
                    TestContext.TryKillProcessById(childPid);
                    TestContext.TryKillProcessById(grandchildPid);
                }
            }),

        new(
            "T2-F14-04",
            2,
            ["F14"],
            "Enforce --max-output-bytes truncation (outputTruncated == true) when child command emits 64 KiB stdout against 4 KiB cap",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("CmdOutputCapProj", ctx.WorkspaceDir);
                var prev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--emit-bytes", "65536" }),
                    ["expected-effects"] = "Emit 64 KiB stdout against 4096-byte cap",
                    ["max-output-bytes"] = "4096",
                    ["timeout-ms"] = "10000",
                    ["operation-id"] = "op-cmd-trunc"
                }), "preview noisy command"), "preview", "commandRun");
                var cmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId", "id"), "cmdRunId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-cmd-trunc"
                }), "grant command");

                var runObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmdRunId
                }), "run noisy command"), "commandRun");

                ctx.Equal(JsonWire.GetBool(runObj, "outputTruncated"), true, "outputTruncated == true");
                ctx.Equal(JsonWire.GetBool(runObj, "timedOut"), false, "timedOut == false");
                ctx.Equal(JsonWire.GetInt32(runObj, "exitCode"), 0, "exitCode == 0");
                var stdout = JsonWire.GetString(runObj, "stdout") ?? string.Empty;
                ctx.Require(stdout.Length > 0 && Encoding.UTF8.GetByteCount(stdout) <= 8192, $"Captured stdout bounded (got {Encoding.UTF8.GetByteCount(stdout)} bytes)");
            }),

        new(
            "T2-F14-05",
            2,
            ["F14"],
            "Block duplicate execution of an already-completed commandRunId and enforce once command grant single-use exhaustion",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("CmdOnceExhaustProj", ctx.WorkspaceDir);

                var prev1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "one" }),
                    ["expected-effects"] = "Echo one",
                    ["operation-id"] = "op-cmd-once-1"
                }), "preview cmd1"), "preview", "commandRun");
                var cmd1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev1, "commandRunId", "id"), "cmd1Id");

                var prev2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "two" }),
                    ["expected-effects"] = "Echo two",
                    ["operation-id"] = "op-cmd-once-2"
                }), "preview cmd2"), "preview", "commandRun");
                var cmd2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev2, "commandRunId", "id"), "cmd2Id");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-cmd-once-1"
                }), "grant once for cmd1");

                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmd1Id
                }), "run cmd1");

                var rerunCmd1 = await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmd1Id
                });
                ctx.RequireErrorOneOf(rerunCmd1, ["invalid_step_state", "invalid_argument", "permission_denied", "already_committed"], "duplicate run on cmd1");

                var runCmd2 = await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmd2Id
                });
                ctx.RequireError(runCmd2, "permission_denied", "cmd2 blocked after once grant consumed");
            }),

        // ==================== F15 (5 tests) ====================
        new(
            "T2-F15-01",
            2,
            ["F15"],
            "Declined (decline) and cancelled (cancel) Codex native approvals send refusal decisions over JSON-RPC (modern & legacy) and journal refusal in task history",
            async ctx =>
            {
                var (declineExe, declineTrace) = ctx.CreateMockCodexAppServerExe(
                    "codex-decline",
                    [
                        new MockCodexApprovalItem("item/commandExecution/requestApproval", "cmd_dec_1", Command: "rm -rf build", Reason: "Clean build"),
                        new MockCodexApprovalItem("applyPatchApproval", "patch_dec_2", Reason: "Legacy patch")
                    ],
                    assistantReply: "Handled declined approvals.");

                var (cancelExe, cancelTrace) = ctx.CreateMockCodexAppServerExe(
                    "codex-cancel",
                    [
                        new MockCodexApprovalItem("item/fileChange/requestApproval", "file_can_1", Reason: "Overwrite config"),
                        new MockCodexApprovalItem("execCommandApproval", "cmd_can_2", Command: "git clean -fdx", Reason: "Legacy exec")
                    ],
                    assistantReply: "Handled cancelled approvals.");

                var pid = await ctx.CreateProjectAsync("CodexRefusalProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Codex Refusal Audit"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var decTurn = ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["codex-exe"] = declineExe,
                    ["prompt"] = "Attempt risky action",
                    ["decision"] = "decline"
                }), "codex-turn decline");
                var decApprovals = JsonWire.GetArray(decTurn, "approvals");
                ctx.Equal(decApprovals.Count, 2, "2 declined approvals recorded");
                var decTraceText = await File.ReadAllTextAsync(declineTrace);
                ctx.Contains(decTraceText, "decline", "Modern RPC received decline");
                ctx.Contains(decTraceText, "denied", "Legacy RPC received denied");

                var canTurn = ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["codex-exe"] = cancelExe,
                    ["prompt"] = "Attempt second risky action",
                    ["decision"] = "cancel"
                }), "codex-turn cancel");
                var canApprovals = JsonWire.GetArray(canTurn, "approvals");
                ctx.Equal(canApprovals.Count, 2, "2 cancelled approvals recorded");
                var canTraceText = await File.ReadAllTextAsync(cancelTrace);
                ctx.Contains(canTraceText, "cancel", "Modern RPC received cancel");
                ctx.Contains(canTraceText, "abort", "Legacy RPC received abort");

                var allList = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["task-id"] = taskId
                }), "list all approvals"), "approvals");
                ctx.Equal(allList.Count, 4, "All 4 refusal approvals persisted on task");
            }),

        new(
            "T2-F15-02",
            2,
            ["F15"],
            "Reject unknown --approval-id (approval_not_found), invalid --decision (invalid_argument), and missing --codex-exe binary",
            async ctx =>
            {
                ctx.RequireError(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "decide",
                    ["approval-id"] = "missing-approval-404",
                    ["decision"] = "accept"
                }), "approval_not_found", "decide unknown approval-id");

                var pid = await ctx.CreateProjectAsync("BadApprovalArgsProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Approval Validation Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var (validExe, _) = ctx.CreateMockCodexAppServerExe("codex-unused", []);
                ctx.RequireError(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["codex-exe"] = validExe,
                    ["prompt"] = "Test",
                    ["decision"] = "maybe_later"
                }), "invalid_argument", "invalid approval decision");

                var missingCodexResp = await ctx.SingleAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["codex-exe"] = Path.Combine(ctx.TempRoot, "missing-dir", "codex-missing.exe"),
                    ["prompt"] = "Test",
                    ["decision"] = "accept"
                });
                ctx.RequireErrorOneOf(missingCodexResp, ["provider_unavailable", "invalid_argument", "file_not_found"], "missing codex-exe binary");
            }),

        new(
            "T2-F15-03",
            2,
            ["F15"],
            "work-task resume halts at awaiting_approval on an ungranted write step without executing it or subsequent steps",
            async ctx =>
            {
                var readDoc = Path.Combine(ctx.WorkspaceDir, "read_ok.txt");
                var guardDoc = Path.Combine(ctx.WorkspaceDir, "guard.txt");
                await File.WriteAllTextAsync(readDoc, "Readable text", new UTF8Encoding(false));
                await File.WriteAllTextAsync(guardDoc, "OriginalProtectedGuard", new UTF8Encoding(false));
                var guardOrigSha = ctx.ComputeFileSha256Hex(guardDoc);

                var pid = await ctx.CreateProjectAsync("ResumeHaltProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Ungranted Halt Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var s1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step 1 Granted Read",
                    ["kind"] = "read",
                    ["target-path"] = "read_ok.txt",
                    ["operation-id"] = "op-halt-1"
                }), "add s1"), "step");
                var s1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s1, "id", "stepId"), "s1Id");

                var s2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step 2 Ungranted Write",
                    ["kind"] = "write",
                    ["target-path"] = "guard.txt",
                    ["operation-id"] = "op-halt-2"
                }), "add s2"), "step");
                var s2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s2, "id", "stepId"), "s2Id");

                var s3 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Step 3 Subsequent Read",
                    ["kind"] = "read",
                    ["target-path"] = "read_ok.txt",
                    ["operation-id"] = "op-halt-3"
                }), "add s3"), "step");
                var s3Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s3, "id", "stepId"), "s3Id");

                // Grant read for s1 and s3, stage s2 WITHOUT granting write!
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant read");

                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = s2Id,
                    ["operation-id"] = "op-halt-2",
                    ["path"] = "guard.txt",
                    ["content"] = "UnauthorizedMutation"
                }), "stage s2 without write grant");

                var resumeData = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = taskId
                }), "resume halting on s2");

                ctx.Equal(JsonWire.GetString(resumeData, "haltedStepId"), s2Id, "haltedStepId == s2Id");
                var resumedTask = JsonWire.UnwrapObject(resumeData, "task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(resumedTask, "status"), "awaiting_approval"), "task.status == awaiting_approval");

                var steps = JsonWire.GetArray(resumedTask, "steps");
                var gotS1 = steps.First(s => JsonWire.GetString(s, "id", "stepId") == s1Id);
                var gotS2 = steps.First(s => JsonWire.GetString(s, "id", "stepId") == s2Id);
                var gotS3 = steps.First(s => JsonWire.GetString(s, "id", "stepId") == s3Id);

                ctx.Equal(JsonWire.GetInt32(gotS1, "executionCount"), 1, "s1 executed once before halt");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(gotS2, "status"), "awaiting_approval"), "s2 status == awaiting_approval");
                ctx.Equal(JsonWire.GetInt32(gotS2, "executionCount") ?? 0, 0, "s2 executionCount == 0");
                ctx.Equal(JsonWire.GetInt32(gotS3, "executionCount") ?? 0, 0, "s3 not executed past halted s2");
                ctx.Equal(ctx.ComputeFileSha256Hex(guardDoc), guardOrigSha, "guard.txt SHA-256 unchanged on disk");
            }),

        new(
            "T2-F15-04",
            2,
            ["F15"],
            "work-mode rejects unknown --thread-id (thread_not_found), unsupported --mode, and negative selection/caret/scroll offsets (invalid_argument)",
            async ctx =>
            {
                ctx.RequireError(await ctx.SingleAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["thread-id"] = "missing-thread-404"
                }), "thread_not_found", "work-mode get missing thread");

                var pid = await ctx.CreateProjectAsync("ModeNegProj", ctx.WorkspaceDir);
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Mode Validation Thread"
                }), "thread-create"), "threadId", "id"), "tid");

                ctx.RequireError(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tid,
                    ["mode"] = "terminal"
                }), "invalid_argument", "unsupported mode terminal");

                ctx.RequireError(await ctx.SingleAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tid,
                    ["mode"] = "work",
                    ["draft"] = "Hello world",
                    ["selection-start"] = "-3",
                    ["selection-end"] = "5"
                }), "invalid_argument", "negative selection-start");

                ctx.RequireError(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tid,
                    ["mode"] = "work",
                    ["draft"] = "Hello world",
                    ["selection-start"] = "0",
                    ["selection-end"] = "-2"
                }), "invalid_argument", "negative selection-end");

                ctx.RequireError(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tid,
                    ["mode"] = "work",
                    ["draft"] = "Hello world",
                    ["chat-scroll-y"] = "-10.5"
                }), "invalid_argument", "negative chat-scroll-y");

                ctx.RequireError(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tid,
                    ["mode"] = "work",
                    ["draft"] = "Hello world",
                    ["caret-index"] = "-1"
                }), "invalid_argument", "negative caret-index");
            }),

        new(
            "T2-F15-05",
            2,
            ["F15"],
            "library-trial rejects blank/whitespace --note and unknown --action with invalid_argument (exit code 2) without polluting overview",
            async ctx =>
            {
                var blankSingle = await ctx.SingleAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["note"] = "   "
                });
                ctx.RequireError(blankSingle, "invalid_argument", "single blank library-trial note");

                ctx.RequireError(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "record"
                }), "invalid_argument", "missing library-trial note");

                ctx.RequireError(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "bogus_action"
                }), "invalid_argument", "unknown library-trial action");

                var overview = ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "overview"
                }), "library-trial overview clean");
                ctx.Equal(JsonWire.GetArray(overview, "trialEvents").Count, 0, "Zero corrupt trialEvents recorded");
            }),
        ..M5AgenticTests.GetTier2Tests()
    ];
}
