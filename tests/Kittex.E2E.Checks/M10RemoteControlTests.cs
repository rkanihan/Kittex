using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Kittex.E2E.Checks;

public static class M10RemoteControlTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static IReadOnlyList<E2ETestCase> GetTests() =>
    [
        // ==================== TIER 1: CORE FEATURE TESTS (5 tests, F24) ====================
        new(
            "T1-F24-M10-01",
            1,
            ["F24"],
            "M10 --cli remote status, pair-info, rotate-token, rotate-cert, and policy JSON contracts & zero-plaintext DPAPI vault verification",
            async ctx =>
            {
                await ctx.RestartAsync();

                // 1. Positional `--cli remote status` invocation
                var statusResp = await RunRemoteCliPositionalAsync(ctx, "status");
                var statusData = ctx.RequireOk(statusResp, "--cli remote status");
                var statusCore = JsonWire.UnwrapObject(statusData, "settings", "status", "server");

                ctx.Equal(JsonWire.GetString(statusCore, "authorizedPeerIp", "authorizedRemoteIp"), "44.64.0.24", "Authorized peer IP == 44.64.0.24");
                ctx.Equal(JsonWire.GetInt32(statusCore, "port", "configuredPort"), 47831, "Default port == 47831");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(statusCore, "capabilityCeiling", "capability"), "full_host_control"), "Default capability == full_host_control");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(statusCore, "approvalPolicy"), "remote_or_host"), "Default approvalPolicy == remote_or_host");
                var initialFp = ctx.NotNullOrWhiteSpace(JsonWire.GetString(statusCore, "certificateFingerprint", "certificateFingerprintSha256", "certFingerprintSha256"), "Initial certificateFingerprint");
                ctx.Require(Regex.IsMatch(initialFp, @"^sha256:[0-9a-f]{64}$"), $"Fingerprint format '{initialFp}'");

                // 2. `--cli remote pair-info --host 192.168.56.1`
                var pairResp = await RunRemoteCliPositionalAsync(ctx, "pair-info", ["--host", "192.168.56.1"]);
                var pairData = ctx.RequireOk(pairResp, "--cli remote pair-info");
                var pairCore = JsonWire.UnwrapObject(pairData, "pairing", "bundle");

                var tokenV1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pairCore, "bearerToken", "token"), "Initial bearerToken");
                ctx.Require(tokenV1.StartsWith("ktx_rc_", StringComparison.Ordinal) && tokenV1.Length == 50, $"50-char ktx_rc_ bearerToken, got len={tokenV1.Length}");
                ctx.Equal(JsonWire.GetString(pairCore, "authorizedPeerIp"), "44.64.0.24", "pair-info authorizedPeerIp");
                ctx.Equal(JsonWire.GetString(pairCore, "certificateFingerprint"), initialFp, "pair-info fingerprint matches status");
                var ubuntuCmd = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pairCore, "ubuntuPairCommand", "pairCommand", "command"), "ubuntuPairCommand");
                ctx.Contains(ubuntuCmd, "kittex-remote pair", "Ubuntu pair command prefix");
                ctx.Contains(ubuntuCmd, "--host 192.168.56.1", "Ubuntu pair command --host");
                ctx.Contains(ubuntuCmd, "--port 47831", "Ubuntu pair command --port");
                ctx.Contains(ubuntuCmd, initialFp, "Ubuntu pair command fingerprint");
                ctx.Contains(ubuntuCmd, tokenV1, "Ubuntu pair command token");

                // 3. `--cli remote rotate-token` & `--cli remote rotate-cert` & `--cli remote policy` (also via SingleAsync --action)
                var rotTokData = ctx.RequireOk(await ctx.SingleAsync("remote", new Dictionary<string, string?>
                {
                    ["action"] = "rotate-token"
                }), "remote --action rotate-token");
                var tokenV2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(rotTokData, "bearerToken", "token"), "Rotated bearerToken");
                ctx.NotEqual(tokenV2, tokenV1, "Rotated token differs from initial token");
                ctx.Require((JsonWire.GetInt64(JsonWire.UnwrapObject(rotTokData, "settings"), "tokenRevision") ?? JsonWire.GetInt64(rotTokData, "tokenRevision") ?? 0) >= 2, "tokenRevision >= 2");

                var rotCertData = ctx.RequireOk(await RunRemoteCliPositionalAsync(ctx, "rotate-cert"), "--cli remote rotate-cert");
                var fpV2 = ctx.NotNullOrWhiteSpace(
                    JsonWire.GetString(rotCertData, "certificateFingerprint", "certificateFingerprintSha256")
                    ?? JsonWire.GetString(JsonWire.UnwrapObject(rotCertData, "settings"), "certificateFingerprintSha256", "certificateFingerprint"),
                    "Rotated certificateFingerprint");
                ctx.NotEqual(fpV2, initialFp, "Rotated certificate fingerprint differs from initial");

                var polData = ctx.RequireOk(await RunRemoteCliPositionalAsync(ctx, "policy",
                [
                    "--capability", "full_host_control",
                    "--approval-policy", "require_host_approval"
                ]), "--cli remote policy");
                var polCore = JsonWire.UnwrapObject(polData, "settings", "policy");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(polCore, "capabilityCeiling", "capability"), "full_host_control"), "Updated capability == full_host_control");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(polCore, "approvalPolicy"), "require_host_approval"), "Updated approvalPolicy == require_host_approval");

                // 4. Verify DPAPI binary envelopes & zero plaintext token leakage anywhere in ProfileDir
                string rcDir = Path.Combine(ctx.ProfileDir, "remote-control");
                string secretsDpapi = Path.Combine(rcDir, "remote-secrets.dpapi");
                string certDpapi = Path.Combine(rcDir, "remote-cert.pfx.dpapi");
                ctx.Require(File.Exists(secretsDpapi), "remote-secrets.dpapi exists");
                ctx.Require(File.Exists(certDpapi), "remote-cert.pfx.dpapi exists");

                if (OperatingSystem.IsWindows())
                {
                    byte[] dpapiHeader =
                    [
                        0x01, 0x00, 0x00, 0x00, 0xD0, 0x8C, 0x9D, 0xDF,
                        0x01, 0x15, 0xD1, 0x11, 0x8C, 0x7A, 0x00, 0xC0,
                        0x4F, 0xC2, 0x97, 0xEB
                    ];
                    byte[] secBytes = await File.ReadAllBytesAsync(secretsDpapi);
                    byte[] crtBytes = await File.ReadAllBytesAsync(certDpapi);
                    ctx.Require(secBytes.Length > dpapiHeader.Length && secBytes.AsSpan(0, dpapiHeader.Length).SequenceEqual(dpapiHeader), "Win32 CryptProtectData header on remote-secrets.dpapi");
                    ctx.Require(crtBytes.Length > dpapiHeader.Length && crtBytes.AsSpan(0, dpapiHeader.Length).SequenceEqual(dpapiHeader), "Win32 CryptProtectData header on remote-cert.pfx.dpapi");
                }

                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, tokenV1);
                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, tokenV2);
            }),

        new(
            "T1-F24-M10-02",
            1,
            ["F24"],
            "M10 live remote serve-test TLS 1.3/1.2 server + GET / CSP-hardened Web Console + /status, /connections (zero API key leakage), and /projects sharing filter",
            async ctx =>
            {
                const string canaryHostApiKey = "sk-e2e-host-secret-never-leak-774411";
                var mockOpenAi = ctx.StartLoopbackServer();
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "host-openai",
                    ["name"] = "Host OpenAI Account",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint"] = mockOpenAi.BaseUrl,
                    ["api-key"] = canaryHostApiKey
                }), "save host-openai");

                var sharedRoot = ctx.CreateSubdirectory("shared-proj-root");
                var privateRoot = ctx.CreateSubdirectory("private-proj-root");
                var sharedPid = await ctx.CreateProjectAsync("Shared Remote Project", sharedRoot);
                var privatePid = await ctx.CreateProjectAsync("Unshared Local Project", privateRoot);

                // Release persistent batch .lock handles before starting remote serve-test!
                await ctx.RestartAsync();
                await ConfigureProjectSharingInProfileAsync(ctx, autoShare: false, sharedProjectIds: [sharedPid]);

                await using var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true);
                ctx.Require(srv.Port > 0, $"Bound ephemeral TLS port > 0 (got {srv.Port})");
                ctx.Equal(srv.AuthorizedPeerIp, "44.64.0.24", "serve-test ready authorizedPeerIp");

                // 1. Unauthenticated GET / Web Console shell (CSP + Light/Warm/Dark + zero external URLs)
                var htmlResp = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/", bearerToken: null, jsonBody: null, srv.CertificateFingerprint);
                ctx.Equal(htmlResp.StatusCode, 200, "GET / returns 200 OK");
                ctx.Require(htmlResp.NegotiatedProtocol is SslProtocols.Tls13 or SslProtocols.Tls12, $"TLS 1.3/1.2 negotiated ({htmlResp.NegotiatedProtocol})");
                var csp = ctx.NotNullOrWhiteSpace(htmlResp.Headers.GetValueOrDefault("Content-Security-Policy"), "GET / Content-Security-Policy header");
                ctx.Contains(csp, "default-src 'none'", "CSP default-src 'none'");
                ctx.Contains(csp, "connect-src 'self'", "CSP connect-src 'self'");
                ctx.Contains(csp, "frame-ancestors 'none'", "CSP frame-ancestors 'none'");
                ctx.Equal(htmlResp.Headers.GetValueOrDefault("X-Content-Type-Options"), "nosniff", "X-Content-Type-Options: nosniff");
                ctx.Equal(htmlResp.Headers.GetValueOrDefault("X-Frame-Options"), "DENY", "X-Frame-Options: DENY");

                foreach (var token in new[] { "#FFFCF8", "#EDE2DA", "#1C1619", "Lora", "sessionStorage", "44.64.0.24" })
                {
                    ctx.Contains(htmlResp.BodyText, token, $"Web Console contains '{token}'");
                }
                ctx.Require(!Regex.IsMatch(htmlResp.BodyText, @"\b(?:src|href)\s*=\s*[""']https?://", RegexOptions.IgnoreCase),
                    "Web Console HTML contains zero external CDN/font/script/image URLs");

                // 2. GET /api/v1/remote/status
                var stResp = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/status", srv.BearerToken, null, srv.CertificateFingerprint);
                ctx.Equal(stResp.StatusCode, 200, "/api/v1/remote/status 200");
                using (var stDoc = JsonDocument.Parse(stResp.BodyText))
                {
                    var s = JsonWire.UnwrapObject(stDoc.RootElement, "server");
                    ctx.Equal(JsonWire.GetString(s, "state"), "listening", "server.state == listening");
                    ctx.Equal(JsonWire.GetInt32(s, "port"), srv.Port, "server.port matches bound port");
                    ctx.Equal(JsonWire.GetString(s, "authorizedPeerIp"), "44.64.0.24", "server.authorizedPeerIp == 44.64.0.24");
                    ctx.Equal(JsonWire.GetString(s, "certificateFingerprint"), srv.CertificateFingerprint, "server.certificateFingerprint");
                }

                // 3. GET /api/v1/remote/connections (zero API key leakage!)
                var connResp = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/connections", srv.BearerToken, null, srv.CertificateFingerprint);
                ctx.Equal(connResp.StatusCode, 200, "/api/v1/remote/connections 200");
                ctx.DoesNotContain(connResp.BodyText, canaryHostApiKey, "API key NEVER serialized in /connections");
                ctx.Contains(connResp.BodyText, "host-openai", "Host OpenAI connection bridged");
                ctx.Contains(connResp.BodyText, "local-demo", "Local demo connection available");

                // 4. GET /api/v1/remote/projects (explicit sharing filter)
                var projResp = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/projects", srv.BearerToken, null, srv.CertificateFingerprint);
                ctx.Equal(projResp.StatusCode, 200, "/api/v1/remote/projects 200");
                ctx.Contains(projResp.BodyText, sharedPid, "Shared project listed");
                ctx.DoesNotContain(projResp.BodyText, privatePid, "Unshared project excluded");
            }),

        new(
            "T1-F24-M10-03",
            1,
            ["F24"],
            "M10 live remote SSE POST /threads/{id}/chat + artifact creation + /artifacts/{id}/download SHA-256 verification + strict zero-leakage into host conversations.db / workspace.db",
            async ctx =>
            {
                var mockOpenAi = ctx.StartLoopbackServer();
                var responder = new RemoteOpenAiResponsesLoopback(mockOpenAi);

                var sharedPid = await ctx.CreateProjectAsync("Chat Artifact Shared Proj", ctx.WorkspaceDir);
                var hostThreadData = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = sharedPid,
                    ["title"] = "Host Only Conversation"
                }), "seed host thread");
                var hostThreadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(hostThreadData, "threadId", "id"), "hostThreadId");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-remote-chat",
                    ["name"] = "OpenAI Remote Chat",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint"] = mockOpenAi.BaseUrl,
                    ["api-key"] = "sk-remote-chat-test-key"
                }), "save oa-remote-chat");

                await ctx.RestartAsync();

                const string artifactBody = "# Ubuntu 44.64.0.24 Deployment Checklist\n\n- Verify TLS 1.3 pin\n- Confirm isolated store\n";
                responder.EnqueueToolCall("artifact_create", new
                {
                    format = "markdown",
                    title = "Ubuntu Deployment Checklist",
                    fileName = "ubuntu-checklist.md",
                    content = artifactBody
                });
                responder.EnqueueTextReply("Generated the Ubuntu Deployment Checklist artifact.");

                string createdRemoteThreadId;
                await using (var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true))
                {
                    var createResp = await SendPinnedTlsRequestAsync(
                        srv.Port,
                        "POST",
                        "/api/v1/remote/threads",
                        srv.BearerToken,
                        JsonSerializer.Serialize(new { title = "Remote Ubuntu Chat", projectId = sharedPid, mode = "chat" }),
                        srv.CertificateFingerprint);
                    ctx.Require(createResp.StatusCode is 201 or 200, $"Create remote thread status {createResp.StatusCode}");
                    createdRemoteThreadId = ExtractRemoteThreadId(createResp.BodyText);

                    var frames = await StreamPinnedTlsSseAsync(
                        srv.Port,
                        $"/api/v1/remote/threads/{Uri.EscapeDataString(createdRemoteThreadId)}/chat",
                        srv.BearerToken,
                        JsonSerializer.Serialize(new
                        {
                            prompt = "Create an Ubuntu Deployment Checklist markdown artifact.",
                            connectionId = "oa-remote-chat",
                            projectId = sharedPid
                        }),
                        srv.CertificateFingerprint);

                    ctx.Require(frames.Any(static f => f.EventName == "turn_started"), "SSE emitted turn_started");
                    ctx.Require(frames.Any(static f => f.EventName == "tool_call" && f.DataJson.Contains("artifact_create", StringComparison.Ordinal)), "SSE emitted artifact_create tool_call");
                    ctx.Require(frames.Any(static f => f.EventName == "text_delta" && f.DataJson.Contains("Ubuntu Deployment Checklist", StringComparison.Ordinal)), "SSE emitted text_delta");
                    var artFrame = frames.FirstOrDefault(static f => f.EventName == "artifact_created");
                    ctx.Require(artFrame is not null, "SSE emitted artifact_created");
                    ctx.Require(frames.Any(static f => f.EventName == "completed") && frames[^1].EventName == "done", "SSE emitted completed and terminal done");

                    using var artDoc = JsonDocument.Parse(artFrame!.DataJson);
                    var artifactId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(artDoc.RootElement, "artifactId"), "artifactId");

                    var dlResp = await SendPinnedTlsRequestAsync(
                        srv.Port,
                        "GET",
                        $"/api/v1/remote/artifacts/{Uri.EscapeDataString(artifactId)}/download",
                        srv.BearerToken,
                        null,
                        srv.CertificateFingerprint);
                    ctx.Equal(dlResp.StatusCode, 200, "GET /artifacts/{id}/download returns 200");
                    var headerSha = ctx.NotNullOrWhiteSpace(dlResp.Headers.GetValueOrDefault("X-Kittex-Sha256"), "X-Kittex-Sha256 header");
                    var actualSha = BinaryFixtures.ComputeSha256Hex(dlResp.BodyBytes);
                    ctx.Equal(actualSha, headerSha.ToLowerInvariant(), "Downloaded artifact bytes match X-Kittex-Sha256");
                    ctx.Contains(dlResp.BodyText, "Verify TLS 1.3 pin", "Downloaded artifact contains expected Markdown");

                    // Verify /threads/{id}/messages returns persisted turns and artifact card
                    var msgResp = await SendPinnedTlsRequestAsync(
                        srv.Port,
                        "GET",
                        $"/api/v1/remote/threads/{Uri.EscapeDataString(createdRemoteThreadId)}/messages",
                        srv.BearerToken,
                        null,
                        srv.CertificateFingerprint);
                    ctx.Equal(msgResp.StatusCode, 200, "GET /threads/{id}/messages returns 200");
                    using var msgDoc = JsonDocument.Parse(msgResp.BodyText);
                    ctx.Equal(JsonWire.GetArray(msgDoc.RootElement, "turns").Count, 2, "2 turns persisted in isolated remote store");
                    ctx.Equal(JsonWire.GetArray(msgDoc.RootElement, "artifacts").Count, 1, "1 artifact card persisted in isolated remote store");
                }

                // After stopping serve-test, inspect HOST conversations.db & workspace.db via CLI + SQLite -> ZERO leakage!
                var hostArtifactsData = ctx.RequireOk(await ctx.SingleAsync("artifact-list", new Dictionary<string, string?>
                {
                    ["project-id"] = sharedPid
                }), "host artifact-list");
                ctx.Equal(JsonWire.GetArray(hostArtifactsData, "artifacts").Count, 0, "Host workspace.db contains 0 remote artifacts");

                var hostTasksData = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = sharedPid
                }), "host work-task list");
                ctx.Equal(JsonWire.GetArray(hostTasksData, "tasks").Count, 0, "Host workspace.db contains 0 remote tasks");

                string hostConvDbPath = Path.Combine(ctx.ProfileDir, "conversations.db");
                string remoteConvDbPath = Path.Combine(ctx.ProfileDir, "remote-control", "conversations.db");
                ctx.Require(File.Exists(hostConvDbPath), "host conversations.db exists");
                ctx.Require(File.Exists(remoteConvDbPath), "isolated remote-control/conversations.db exists");

                byte[] hostConvBytes = await ReadFileAndWalBytesAsync(hostConvDbPath);
                byte[] remoteConvBytes = await ReadFileAndWalBytesAsync(remoteConvDbPath);
                ctx.Require(ContainsBytes(hostConvBytes, Utf8NoBom.GetBytes(hostThreadId)), "Host conversations.db contains local hostThreadId");
                ctx.Require(!ContainsBytes(hostConvBytes, Utf8NoBom.GetBytes(createdRemoteThreadId)), "Host conversations.db contains ZERO bytes of createdRemoteThreadId");
                ctx.Require(!ContainsBytes(hostConvBytes, Utf8NoBom.GetBytes("Remote Ubuntu Chat")), "Host conversations.db contains ZERO bytes of remote thread title");
                ctx.Require(!ContainsBytes(hostConvBytes, Utf8NoBom.GetBytes("Verify TLS 1.3 pin")), "Host conversations.db contains ZERO bytes of remote artifact text");
                ctx.Require(ContainsBytes(remoteConvBytes, Utf8NoBom.GetBytes(createdRemoteThreadId)), "Isolated remote-control/conversations.db contains createdRemoteThreadId");
            }),

        new(
            "T1-F24-M10-04",
            1,
            ["F24"],
            "M10 live remote SSE POST /threads/{id}/work + live approval_required -> /approvals/{id}/resolve (allow_once) -> continuous single-stream completion + /tasks/{id}/cancel",
            async ctx =>
            {
                var mockOpenAi = ctx.StartLoopbackServer();
                var responder = new RemoteOpenAiResponsesLoopback(mockOpenAi);

                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "service.cfg"), "mode=baseline\n", Utf8NoBom);
                var sharedPid = await ctx.CreateProjectAsync("Work Live Approval Proj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-remote-work",
                    ["name"] = "OpenAI Remote Work",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint"] = mockOpenAi.BaseUrl,
                    ["api-key"] = "sk-remote-work-test-key"
                }), "save oa-remote-work");

                await ctx.RestartAsync();

                responder.EnqueueToolCall("edit_file", new
                {
                    path = "service.cfg",
                    content = "mode=baseline\nremote_verified=true\n"
                });
                responder.EnqueueTextReply("Applied approved service.cfg update in a single continuous run.");

                await using var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true);

                // 1. Live Work stream with inline approval resolution
                var createWorkResp = await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    "/api/v1/remote/threads",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { title = "Remote Work Live Approval", projectId = sharedPid, mode = "work" }),
                    srv.CertificateFingerprint);
                var workTid = ExtractRemoteThreadId(createWorkResp.BodyText);

                bool resolvedApprovalMidStream = false;
                var workFrames = await StreamPinnedTlsSseAsync(
                    srv.Port,
                    $"/api/v1/remote/threads/{Uri.EscapeDataString(workTid)}/work",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new
                    {
                        prompt = "Add remote_verified=true to service.cfg",
                        projectId = sharedPid,
                        connectionId = "oa-remote-work",
                        policy = "ask_before_edits_and_commands",
                        waitForLiveApproval = true
                    }),
                    srv.CertificateFingerprint,
                    onFrameAsync: async frame =>
                    {
                        if (frame.EventName == "approval_required" && !resolvedApprovalMidStream)
                        {
                            resolvedApprovalMidStream = true;
                            using var appDoc = JsonDocument.Parse(frame.DataJson);
                            var appId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(appDoc.RootElement, "approvalId"), "SSE approvalId");

                            // Verify GET /api/v1/remote/approvals surfaces the pending approval
                            var listAppResp = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/approvals", srv.BearerToken, null, srv.CertificateFingerprint);
                            ctx.Equal(listAppResp.StatusCode, 200, "GET /approvals 200");
                            ctx.Contains(listAppResp.BodyText, appId, "GET /approvals lists pending approvalId");

                            // Resolve via POST /api/v1/remote/approvals/{id}/resolve
                            var resResp = await SendPinnedTlsRequestAsync(
                                srv.Port,
                                "POST",
                                $"/api/v1/remote/approvals/{Uri.EscapeDataString(appId)}/resolve",
                                srv.BearerToken,
                                JsonSerializer.Serialize(new { decision = "allow_once" }),
                                srv.CertificateFingerprint);
                            ctx.Equal(resResp.StatusCode, 200, "POST /approvals/{id}/resolve 200");
                        }
                    });

                ctx.Require(resolvedApprovalMidStream, "approval_required arrived and was resolved mid-stream");
                ctx.Require(workFrames.Any(static f => f.EventName == "task_started"), "Work SSE emitted task_started");
                ctx.Require(workFrames.Any(static f => f.EventName == "approval_resolved" && f.DataJson.Contains("allow_once", StringComparison.Ordinal)), "Work SSE emitted approval_resolved");
                var completedFrame = workFrames.FirstOrDefault(static f => f.EventName == "completed");
                ctx.Require(completedFrame is not null, "Work SSE emitted completed");
                using (var compDoc = JsonDocument.Parse(completedFrame!.DataJson))
                {
                    ctx.Equal(JsonWire.GetString(compDoc.RootElement, "taskStatus"), "completed", "taskStatus == completed");
                    var cs = JsonWire.UnwrapObject(compDoc.RootElement, "changesSummary");
                    ctx.Equal(JsonWire.GetInt32(cs, "touchedFilesCount"), 1, "touchedFilesCount == 1");
                }
                ctx.Contains(await File.ReadAllTextAsync(Path.Combine(ctx.WorkspaceDir, "service.cfg"), Utf8NoBom), "remote_verified=true", "service.cfg updated on disk");

                // 2. Active run cancellation via POST /api/v1/remote/tasks/{id}/cancel
                var cancelThreadResp = await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    "/api/v1/remote/threads",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { title = "Cancelable Remote Work", projectId = sharedPid, mode = "work" }),
                    srv.CertificateFingerprint);
                var cancelTid = ExtractRemoteThreadId(cancelThreadResp.BodyText);

                responder.EnqueueToolCall("edit_file", new
                {
                    path = "never_written.cfg",
                    content = "cancelled_before_commit=true\n"
                });

                bool cancelSent = false;
                var cancelledFrames = await StreamPinnedTlsSseAsync(
                    srv.Port,
                    $"/api/v1/remote/threads/{Uri.EscapeDataString(cancelTid)}/work",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new
                    {
                        prompt = "Propose never_written.cfg then cancel",
                        projectId = sharedPid,
                        connectionId = "oa-remote-work",
                        policy = "ask_before_edits_and_commands",
                        waitForLiveApproval = true
                    }),
                    srv.CertificateFingerprint,
                    onFrameAsync: async frame =>
                    {
                        if (frame.EventName == "approval_required" && !cancelSent)
                        {
                            cancelSent = true;
                            var cancelResp = await SendPinnedTlsRequestAsync(
                                srv.Port,
                                "POST",
                                $"/api/v1/remote/tasks/{Uri.EscapeDataString(cancelTid)}/cancel",
                                srv.BearerToken,
                                "{}",
                                srv.CertificateFingerprint);
                            ctx.Equal(cancelResp.StatusCode, 200, "POST /tasks/{id}/cancel returns 200");
                            using var cDoc = JsonDocument.Parse(cancelResp.BodyText);
                            ctx.Equal(JsonWire.GetBool(cDoc.RootElement, "cancelled"), true, "cancelled == true");
                        }
                    });

                ctx.Require(cancelSent, "Cancel sent while Work run awaited approval");
                ctx.Require(
                    cancelledFrames.Any(static f => f.EventName == "error" && f.DataJson.Contains("cancelled", StringComparison.OrdinalIgnoreCase)) ||
                    cancelledFrames.Any(static f => f.EventName == "completed" && f.DataJson.Contains("cancelled", StringComparison.OrdinalIgnoreCase)),
                    "Cancelled Work stream terminated cleanly with cancelled status");
                ctx.Require(!File.Exists(Path.Combine(ctx.WorkspaceDir, "never_written.cfg")), "Cancelled edit was never committed to disk");
            }),

        new(
            "T1-F24-M10-05",
            1,
            ["F24"],
            "M10 out-of-process dotnet exec KittexSetup.dll --silent --sandbox-root install & uninstall verification (44.64.0.24 firewall rule, shortcuts, registry metadata, KittexUninstall.exe, keep vs. remove user profile data)",
            async ctx =>
            {
                await ctx.RestartAsync();

                string installerDll = ResolveBuiltInstallerDll(ctx.RepoRoot);
                string payloadDir = ctx.CreateSubdirectory("installer-payload-src");
                Directory.CreateDirectory(Path.Combine(payloadDir, "docs"));
                Directory.CreateDirectory(Path.Combine(payloadDir, "tools", "kittex-remote"));

                File.Copy(ctx.TargetExe, Path.Combine(payloadDir, "Kittex.exe"), overwrite: true);
                await File.WriteAllBytesAsync(Path.Combine(payloadDir, "Kittex.DocumentWorker.exe"), [0x4D, 0x5A, 0x90, 0x00]);
                await File.WriteAllBytesAsync(Path.Combine(payloadDir, "Kittex.PluginHost.exe"), [0x4D, 0x5A, 0x90, 0x00]);
                foreach (var doc in new[] { "development-plan.html", "development-checklist.html", "provider-verification-matrix.html", "ubuntu-remote-setup.md" })
                {
                    File.Copy(Path.Combine(ctx.RepoRoot, "docs", doc), Path.Combine(payloadDir, "docs", doc), overwrite: true);
                }
                foreach (var tool in new[] { "kittex_remote.py", "install-ubuntu.sh" })
                {
                    File.Copy(Path.Combine(ctx.RepoRoot, "tools", "kittex-remote", tool), Path.Combine(payloadDir, "tools", "kittex-remote", tool), overwrite: true);
                }

                string payloadZip = Path.Combine(ctx.TempRoot, "KittexPayloadTest.zip");
                ZipFile.CreateFromDirectory(payloadDir, payloadZip);

                // 1. Out-of-process install WITH Firewall Consent
                string sandboxWithFw = ctx.CreateSubdirectory("sb-fw-yes");
                string installDirA = Path.Combine(sandboxWithFw, "ProgramFiles", "Kittex");
                string userDataDirA = Path.Combine(sandboxWithFw, "SeededUserProfile");
                Directory.CreateDirectory(Path.Combine(userDataDirA, "remote-control"));
                string userSentinel = Path.Combine(userDataDirA, "conversations.db");
                await File.WriteAllTextAsync(userSentinel, "PRECIOUS_USER_HISTORY", Utf8NoBom);

                var (instExit, instOut, instErr) = await RunDotnetExecInstallerAsync(ctx.RepoRoot, installerDll,
                [
                    "--silent",
                    "--install-dir", installDirA,
                    "--payload-zip", payloadZip,
                    "--firewall-consent", "true",
                    "--start-menu-shortcut", "true",
                    "--desktop-shortcut", "true",
                    "--launch-after-install", "true",
                    "--sandbox-root", sandboxWithFw,
                    "--app-version", "0.10.0-e2e"
                ]);
                ctx.Equal(instExit, 0, $"KittexSetup.dll --silent install exit 0 (stderr='{instErr}', stdout='{instOut}')");

                using (var instDoc = JsonDocument.Parse(instOut.Trim()))
                {
                    var r = instDoc.RootElement;
                    ctx.Equal(JsonWire.GetBool(r, "succeeded"), true, "install succeeded == true");
                    ctx.Equal(JsonWire.GetBool(r, "firewallRuleRegistered"), true, "firewallRuleRegistered == true");
                    ctx.Equal(JsonWire.GetBool(r, "launchedDeElevated"), true, "launchedDeElevated == true");

                    var fwArgs = ctx.NotNullOrWhiteSpace(JsonWire.GetString(r, "firewallNetshArguments"), "firewallNetshArguments");
                    ctx.Contains(fwArgs, "name=\"Kittex Remote Control (TCP-In)\"", "Firewall rule name");
                    ctx.Contains(fwArgs, "localport=47831", "Firewall TCP port 47831");
                    ctx.Contains(fwArgs, "remoteip=44.64.0.24/32", "Firewall locked to 44.64.0.24/32");
                    ctx.Contains(fwArgs, "protocol=TCP", "Firewall protocol=TCP");

                    var startLnk = ctx.NotNullOrWhiteSpace(JsonWire.GetString(r, "startMenuShortcutPath"), "startMenuShortcutPath");
                    var deskLnk = ctx.NotNullOrWhiteSpace(JsonWire.GetString(r, "desktopShortcutPath"), "desktopShortcutPath");
                    ctx.Require(File.Exists(startLnk), "Start Menu .lnk exists");
                    ctx.Require(File.Exists(deskLnk), "Desktop .lnk exists");
                }

                ctx.Require(File.Exists(Path.Combine(installDirA, "Kittex.exe")), "Installed Kittex.exe exists");
                ctx.Require(File.Exists(Path.Combine(installDirA, "KittexUninstall.exe")), "Installed KittexUninstall.exe exists");
                ctx.Require(File.Exists(Path.Combine(installDirA, "tools", "kittex-remote", "kittex_remote.py")), "Installed kittex_remote.py exists");
                ctx.Require(File.Exists(Path.Combine(installDirA, "docs", "ubuntu-remote-setup.md")), "Installed ubuntu-remote-setup.md exists");

                string regJsonPath = Path.Combine(sandboxWithFw, "registry", "HKLM_Uninstall_Kittex.json");
                ctx.Require(File.Exists(regJsonPath), "Sandbox HKLM_Uninstall_Kittex.json exists");
                var regJsonText = await File.ReadAllTextAsync(regJsonPath, Encoding.UTF8);
                ctx.Contains(regJsonText, "KittexUninstall.exe", "UninstallString references KittexUninstall.exe");
                ctx.Contains(regJsonText, "0.10.0-e2e", "DisplayVersion persisted");

                // 2. Out-of-process install WITHOUT Firewall Consent (--firewall-consent false)
                string sandboxNoFw = ctx.CreateSubdirectory("sb-fw-no");
                var (noFwExit, noFwOut, _) = await RunDotnetExecInstallerAsync(ctx.RepoRoot, installerDll,
                [
                    "--silent",
                    "--payload-zip", payloadZip,
                    "--firewall-consent", "false",
                    "--sandbox-root", sandboxNoFw
                ]);
                ctx.Equal(noFwExit, 0, "Install with --firewall-consent false exit 0");
                using (var noFwDoc = JsonDocument.Parse(noFwOut.Trim()))
                {
                    ctx.Equal(JsonWire.GetBool(noFwDoc.RootElement, "firewallRuleRegistered"), false, "firewallRuleRegistered == false when consent declined");
                }
                ctx.Require(!File.Exists(Path.Combine(sandboxNoFw, "firewall", "Kittex_Remote_Control_TCP_In.json")), "No firewall rule written when consent declined");

                // 3. Uninstall with --remove-user-data false (default) -> preserves user profile data
                var (unKeepExit, unKeepOut, _) = await RunDotnetExecInstallerAsync(ctx.RepoRoot, installerDll,
                [
                    "--uninstall",
                    "--silent",
                    "--install-dir", installDirA,
                    "--remove-user-data", "false",
                    "--profile-dir", userDataDirA,
                    "--sandbox-root", sandboxWithFw
                ]);
                ctx.Equal(unKeepExit, 0, "Uninstall (keep data) exit 0");
                using (var unKeepDoc = JsonDocument.Parse(unKeepOut.Trim()))
                {
                    ctx.Equal(JsonWire.GetBool(unKeepDoc.RootElement, "succeeded"), true, "Uninstall succeeded");
                    ctx.Equal(JsonWire.GetBool(unKeepDoc.RootElement, "userDataRemoved"), false, "userDataRemoved == false");
                }
                ctx.Require(!Directory.Exists(installDirA), "Install directory removed");
                ctx.Require(!File.Exists(regJsonPath), "Uninstall registry entry removed");
                ctx.Require(File.Exists(userSentinel), "User profile conversations.db preserved when --remove-user-data false");

                // 4. Reinstall & uninstall with --remove-user-data true -> removes user profile data
                var (reInstExit, _, _) = await RunDotnetExecInstallerAsync(ctx.RepoRoot, installerDll,
                [
                    "--silent",
                    "--install-dir", installDirA,
                    "--payload-zip", payloadZip,
                    "--sandbox-root", sandboxWithFw
                ]);
                ctx.Equal(reInstExit, 0, "Reinstall exit 0");

                var (unPurgeExit, unPurgeOut, _) = await RunDotnetExecInstallerAsync(ctx.RepoRoot, installerDll,
                [
                    "--uninstall",
                    "--silent",
                    "--install-dir", installDirA,
                    "--remove-user-data", "true",
                    "--profile-dir", userDataDirA,
                    "--sandbox-root", sandboxWithFw
                ]);
                ctx.Equal(unPurgeExit, 0, "Uninstall (remove data) exit 0");
                using (var unPurgeDoc = JsonDocument.Parse(unPurgeOut.Trim()))
                {
                    ctx.Equal(JsonWire.GetBool(unPurgeDoc.RootElement, "userDataRemoved"), true, "userDataRemoved == true");
                }
                ctx.Require(!Directory.Exists(userDataDirA), "User profile directory deleted when --remove-user-data true");
            }),

        // ==================== TIER 2: BOUNDARY & POLICY TESTS (5 tests, F24) ====================
        new(
            "T2-F24-M10-01",
            2,
            ["F24"],
            "M10 pre-TLS non-44.64.0.24 rejection: --allow-loopback-test false drops 127.0.0.1 before TLS handshake with 0 server bytes and logs peer_ip_rejected",
            async ctx =>
            {
                await ctx.RestartAsync();

                await using (var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: false))
                {
                    // 1. Raw TCP ClientHello probe -> 0 bytes returned (immediate socket close before TLS)
                    int serverBytes = await ProbeRawPreTlsBytesAsync(srv.Port);
                    ctx.Equal(serverBytes, 0, "Zero pre-TLS bytes returned to non-44.64.0.24 peer");

                    // 2. Full SslStream handshake attempt -> fails before any certificate is presented
                    bool handshakeAborted = false;
                    bool certObserved = false;
                    try
                    {
                        using var tcp = new TcpClient();
                        await tcp.ConnectAsync(IPAddress.Loopback, srv.Port);
                        await using var ssl = new SslStream(
                            tcp.GetStream(),
                            leaveInnerStreamOpen: false,
                            (_, cert, _, _) =>
                            {
                                if (cert is not null)
                                    certObserved = true;
                                return true;
                            });
                        using var hsCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                        {
                            TargetHost = "localhost",
                            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                        }, hsCts.Token);
                    }
                    catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException)
                    {
                        handshakeAborted = true;
                    }

                    ctx.Equal(handshakeAborted, true, "SslStream.AuthenticateAsClientAsync aborted pre-TLS");
                    ctx.Equal(certObserved, false, "Zero X.509 certificate bytes exposed to unauthorized IP");
                }

                // 3. Verify peer_ip_rejected audit event recorded in remote_control_audit_log
                var auditEventsJson = await QueryRemoteAuditEventsJsonAsync(ctx);
                ctx.Contains(auditEventsJson, "peer_ip_rejected", "remote_control_audit_log recorded peer_ip_rejected");
                ctx.Contains(auditEventsJson, "127.0.0.1", "remote_control_audit_log recorded rejected peer IP 127.0.0.1");
            }),

        new(
            "T2-F24-M10-02",
            2,
            ["F24"],
            "M10 bearer auth boundary: missing/malformed/rotated token -> 401 unauthorized, and rapid invalid tokens -> 429 rate_limited with Retry-After",
            async ctx =>
            {
                await ctx.RestartAsync();

                await using var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true);
                var originalToken = srv.BearerToken;

                // 1. Missing Authorization header -> 401
                var missingAuth = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/status", bearerToken: null, jsonBody: null, srv.CertificateFingerprint);
                ctx.Equal(missingAuth.StatusCode, 401, "Missing Authorization -> 401");
                ctx.Contains(missingAuth.Headers.GetValueOrDefault("WWW-Authenticate"), "Bearer", "401 includes WWW-Authenticate: Bearer");
                ctx.Contains(missingAuth.BodyText, "unauthorized", "401 errorCode == unauthorized");

                // 2. Rotate token live via out-of-process CLI -> old token immediately returns 401, new token returns 200 (resets failure counter!)
                var rotData = ctx.RequireOk(await RunRemoteCliPositionalAsync(ctx, "rotate-token"), "rotate-token live");
                var rotatedToken = ctx.NotNullOrWhiteSpace(JsonWire.GetString(rotData, "bearerToken", "token"), "rotatedToken");

                var staleAuth = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/status", originalToken, null, srv.CertificateFingerprint);
                ctx.Equal(staleAuth.StatusCode, 401, "Rotated-out bearer token -> 401");

                var freshAuth = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/status", rotatedToken, null, srv.CertificateFingerprint);
                ctx.Equal(freshAuth.StatusCode, 200, "Freshly rotated bearer token -> 200 (resets rate-limit failure window)");

                // 3. 5 consecutive invalid tokens -> 401, then 6th attempt -> 429 Too Many Requests with Retry-After
                for (int i = 1; i <= 5; i++)
                {
                    var bad = await SendPinnedTlsRequestAsync(
                        srv.Port,
                        "GET",
                        "/api/v1/remote/status",
                        $"ktx_rc_wrong_token_attempt_{i}_000000000000000000000",
                        null,
                        srv.CertificateFingerprint);
                    ctx.Equal(bad.StatusCode, 401, $"Invalid token attempt {i}/5 -> 401");
                }

                var lockedOut = await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "GET",
                    "/api/v1/remote/status",
                    rotatedToken,
                    null,
                    srv.CertificateFingerprint);
                ctx.Equal(lockedOut.StatusCode, 429, "Attempt after threshold -> 429 Too Many Requests");
                var retryHdr = ctx.NotNullOrWhiteSpace(lockedOut.Headers.GetValueOrDefault("Retry-After"), "429 Retry-After header");
                ctx.Require(int.TryParse(retryHdr, NumberStyles.Integer, CultureInfo.InvariantCulture, out int retrySec) && retrySec >= 1, $"Retry-After >= 1s (got '{retryHdr}')");
                ctx.Contains(lockedOut.BodyText, "rate_limited", "429 errorCode == rate_limited");
            }),

        new(
            "T2-F24-M10-03",
            2,
            ["F24"],
            "M10 CapabilityCeiling (chat_only rejecting /work with 403, workspace_work blocking M8 host tools) and ApprovalPolicy (require_host_approval rejecting remote allow_once with 403 while allowing remote deny)",
            async ctx =>
            {
                var mockOpenAi = ctx.StartLoopbackServer();
                var responder = new RemoteOpenAiResponsesLoopback(mockOpenAi);

                var sharedPid = await ctx.CreateProjectAsync("Policy Boundary Proj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-policy",
                    ["name"] = "OpenAI Policy",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint"] = mockOpenAi.BaseUrl,
                    ["api-key"] = "sk-policy-key"
                }), "save oa-policy");

                await ctx.RestartAsync();
                await using var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true);

                var createResp = await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    "/api/v1/remote/threads",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { title = "Policy Test Thread", projectId = sharedPid, mode = "work" }),
                    srv.CertificateFingerprint);
                var tid = ExtractRemoteThreadId(createResp.BodyText);

                // 1. chat_only rejects POST /threads/{id}/work with 403 capability_ceiling_exceeded
                ctx.RequireOk(await RunRemoteCliPositionalAsync(ctx, "policy", ["--capability", "chat_only"]), "set chat_only");
                var blockedWork = await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    $"/api/v1/remote/threads/{Uri.EscapeDataString(tid)}/work",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { prompt = "Edit files", projectId = sharedPid, connectionId = "local-demo" }),
                    srv.CertificateFingerprint);
                ctx.Equal(blockedWork.StatusCode, 403, "chat_only /work returns 403");
                ctx.Contains(blockedWork.BodyText, "capability_ceiling_exceeded", "403 errorCode == capability_ceiling_exceeded");

                // 2. workspace_work blocks M8 host tools (both forced provider tool call AND scripted local-demo M8 prompt)
                ctx.RequireOk(await RunRemoteCliPositionalAsync(ctx, "policy",
                [
                    "--capability", "workspace_work",
                    "--approval-policy", "remote_or_host"
                ]), "set workspace_work");

                string? lastRequestBodyToModel = null;
                responder.EnqueueToolCall("run_powershell", new { command = "Get-Date", workingDirectory = ctx.WorkspaceDir });
                responder.EnqueueDynamic((req, _) =>
                {
                    lastRequestBodyToModel = req.Body;
                    return RemoteResponsesAction.Text("Blocked M8 tool handled.");
                });

                _ = await StreamPinnedTlsSseAsync(
                    srv.Port,
                    $"/api/v1/remote/threads/{Uri.EscapeDataString(tid)}/work",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new
                    {
                        prompt = "Attempt M8 run_powershell",
                        projectId = sharedPid,
                        connectionId = "oa-policy",
                        policy = "auto_within_project_scope"
                    }),
                    srv.CertificateFingerprint);

                ctx.Contains(lastRequestBodyToModel, "capability_ceiling_exceeded", "Forced M8 tool call under workspace_work returned capability_ceiling_exceeded");

                // Scripted local-demo M8 prompt under workspace_work also blocked without creating approvals
                var scriptedTid = ExtractRemoteThreadId((await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    "/api/v1/remote/threads",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { title = "Scripted M8 Block", projectId = sharedPid, mode = "work" }),
                    srv.CertificateFingerprint)).BodyText);

                var scriptedFrames = await StreamPinnedTlsSseAsync(
                    srv.Port,
                    $"/api/v1/remote/threads/{Uri.EscapeDataString(scriptedTid)}/work",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new
                    {
                        prompt = "Run PowerShell command `Get-Process`",
                        projectId = sharedPid,
                        connectionId = "local-demo",
                        policy = "ask_before_edits_and_commands",
                        waitForLiveApproval = false
                    }),
                    srv.CertificateFingerprint);
                ctx.Require(!scriptedFrames.Any(static f => f.EventName == "approval_required"), "Scripted M8 prompt under workspace_work created 0 approvals");

                // 3. require_host_approval rejects remote allow_once (403 host_approval_required) while allowing remote deny (200)
                ctx.RequireOk(await RunRemoteCliPositionalAsync(ctx, "policy",
                [
                    "--capability", "workspace_work",
                    "--approval-policy", "require_host_approval"
                ]), "set require_host_approval");

                var hostReqTid = ExtractRemoteThreadId((await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    "/api/v1/remote/threads",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { title = "Require Host Approval", projectId = sharedPid, mode = "work" }),
                    srv.CertificateFingerprint)).BodyText);

                responder.EnqueueToolCall("edit_file", new { path = "guarded.txt", content = "needs host\n" });
                responder.EnqueueTextReply("Remote peer denied pending edit cleanly.");

                bool checkedAllowAndDeny = false;
                var hostReqFrames = await StreamPinnedTlsSseAsync(
                    srv.Port,
                    $"/api/v1/remote/threads/{Uri.EscapeDataString(hostReqTid)}/work",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new
                    {
                        prompt = "Propose guarded.txt",
                        projectId = sharedPid,
                        connectionId = "oa-policy",
                        policy = "ask_before_edits_and_commands",
                        waitForLiveApproval = true
                    }),
                    srv.CertificateFingerprint,
                    onFrameAsync: async frame =>
                    {
                        if (frame.EventName == "approval_required" && !checkedAllowAndDeny)
                        {
                            checkedAllowAndDeny = true;
                            using var appDoc = JsonDocument.Parse(frame.DataJson);
                            var appId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(appDoc.RootElement, "approvalId"), "approvalId");
                            ctx.Equal(JsonWire.GetBool(appDoc.RootElement, "requiresHostApproval"), true, "requiresHostApproval == true");

                            var tryAllow = await SendPinnedTlsRequestAsync(
                                srv.Port,
                                "POST",
                                $"/api/v1/remote/approvals/{Uri.EscapeDataString(appId)}/resolve",
                                srv.BearerToken,
                                JsonSerializer.Serialize(new { decision = "allow_once" }),
                                srv.CertificateFingerprint);
                            ctx.Equal(tryAllow.StatusCode, 403, "Remote allow_once under require_host_approval -> 403");
                            ctx.Contains(tryAllow.BodyText, "host_approval_required", "403 errorCode == host_approval_required");

                            var tryDeny = await SendPinnedTlsRequestAsync(
                                srv.Port,
                                "POST",
                                $"/api/v1/remote/approvals/{Uri.EscapeDataString(appId)}/resolve",
                                srv.BearerToken,
                                JsonSerializer.Serialize(new { decision = "deny" }),
                                srv.CertificateFingerprint);
                            ctx.Equal(tryDeny.StatusCode, 200, "Remote deny under require_host_approval -> 200 OK");
                        }
                    });

                ctx.Require(checkedAllowAndDeny, "Tested remote allow_once (403) and remote deny (200)");
                ctx.Require(hostReqFrames.Any(static f => f.EventName == "approval_resolved" && f.DataJson.Contains("deny", StringComparison.Ordinal)), "SSE emitted approval_resolved deny");
                ctx.Require(!File.Exists(Path.Combine(ctx.WorkspaceDir, "guarded.txt")), "Denied file never written");
            }),

        new(
            "T2-F24-M10-04",
            2,
            ["F24"],
            "M10 unshared project access boundary (403 project_not_shared) & oversized/malformed HTTP request boundary (400 / 413 / 431)",
            async ctx =>
            {
                var sharedRoot = ctx.CreateSubdirectory("shared-p1");
                var unsharedRoot = ctx.CreateSubdirectory("unshared-p2");
                var sharedPid = await ctx.CreateProjectAsync("Shared P1", sharedRoot);
                var unsharedPid = await ctx.CreateProjectAsync("Unshared P2", unsharedRoot);

                await ctx.RestartAsync();
                await ConfigureProjectSharingInProfileAsync(ctx, autoShare: false, sharedProjectIds: [sharedPid]);

                await using var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true);

                // 1. Unshared project rejected on POST /threads and POST /threads/{id}/work with 403 project_not_shared
                var createUnshared = await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    "/api/v1/remote/threads",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { title = "Sneak Unshared", projectId = unsharedPid, mode = "work" }),
                    srv.CertificateFingerprint);
                ctx.Equal(createUnshared.StatusCode, 403, "POST /threads with unshared projectId -> 403");
                ctx.Contains(createUnshared.BodyText, "project_not_shared", "errorCode == project_not_shared");

                var unboundTid = ExtractRemoteThreadId((await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    "/api/v1/remote/threads",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { title = "Unbound Thread", mode = "chat" }),
                    srv.CertificateFingerprint)).BodyText);

                var chatUnshared = await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    $"/api/v1/remote/threads/{Uri.EscapeDataString(unboundTid)}/chat",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { prompt = "Read secret", projectId = unsharedPid, connectionId = "local-demo" }),
                    srv.CertificateFingerprint);
                ctx.Equal(chatUnshared.StatusCode, 403, "POST /threads/{id}/chat with unshared projectId -> 403");
                ctx.Contains(chatUnshared.BodyText, "project_not_shared", "chat unshared errorCode == project_not_shared");

                // 2. Malformed JSON -> 400 invalid_json
                var badJson = await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    "/api/v1/remote/threads",
                    srv.BearerToken,
                    "{not valid json",
                    srv.CertificateFingerprint);
                ctx.Equal(badJson.StatusCode, 400, "Malformed JSON -> 400");
                ctx.Contains(badJson.BodyText, "invalid_json", "400 errorCode == invalid_json");

                // 3. Malformed raw HTTP request line -> 400 bad_request
                var rawBadHttp = await SendRawTlsBytesAsync(
                    srv.Port,
                    Encoding.ASCII.GetBytes("GARBAGE_NO_VERSION\r\nHost: localhost\r\n\r\n"),
                    srv.CertificateFingerprint);
                ctx.Contains(rawBadHttp, "HTTP/1.1 400", "Malformed HTTP request line -> 400 Bad Request");

                // 4. Oversized Content-Length (> 4 MiB) -> 413 payload_too_large
                long overMax = (4L * 1024 * 1024) + 1024;
                string bigClReq =
                    $"POST /api/v1/remote/threads HTTP/1.1\r\n" +
                    $"Host: 127.0.0.1:{srv.Port}\r\n" +
                    $"Authorization: Bearer {srv.BearerToken}\r\n" +
                    $"Content-Type: application/json\r\n" +
                    $"Content-Length: {overMax}\r\n" +
                    $"Connection: close\r\n\r\n" +
                    "{}";
                var resp413 = await SendRawTlsBytesAsync(srv.Port, Encoding.ASCII.GetBytes(bigClReq), srv.CertificateFingerprint);
                ctx.Contains(resp413, "HTTP/1.1 413", "Oversized Content-Length -> 413 Payload Too Large");
                ctx.Contains(resp413, "payload_too_large", "413 errorCode == payload_too_large");

                // 5. Oversized HTTP headers (> 32 KiB) -> 431 headers_too_large
                string hugeHeader = "GET /api/v1/remote/status HTTP/1.1\r\nHost: localhost\r\nX-Padding: " + new string('A', 35_000) + "\r\n\r\n";
                var resp431 = await SendRawTlsBytesAsync(srv.Port, Encoding.ASCII.GetBytes(hugeHeader), srv.CertificateFingerprint);
                ctx.Contains(resp431, "HTTP/1.1 431", "Oversized headers (>32 KiB) -> 431");
            }),

        new(
            "T2-F24-M10-05",
            2,
            ["F24"],
            "M10 secondary server instance on already-bound TCP port handles AddressAlreadyInUse gracefully without crashing",
            async ctx =>
            {
                await ctx.RestartAsync();

                await using (var primary = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true))
                {
                    int occupiedPort = primary.Port;

                    // Spawn a secondary serve-test instance targeting the already-bound port
                    var psi = CliHarness.CreateBaseStartInfo(ctx.TargetExe);
                    foreach (var a in new[]
                    {
                        "--cli", "remote", "serve-test",
                        "--profile-dir", ctx.ProfileDir,
                        "--isolated-vault",
                        "--port", occupiedPort.ToString(CultureInfo.InvariantCulture),
                        "--allow-loopback-test", "true"
                    })
                    {
                        psi.ArgumentList.Add(a);
                    }

                    using var secondaryProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start secondary serve-test.");
                    try
                    {
                        using var lineCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        string? readyOrStatusLine = await secondaryProc.StandardOutput.ReadLineAsync(lineCts.Token);
                        secondaryProc.StandardInput.Close();
                        var stderrTask = secondaryProc.StandardError.ReadToEndAsync(lineCts.Token);
                        await secondaryProc.WaitForExitAsync(lineCts.Token);
                        string stderr = await stderrTask;

                        ctx.DoesNotContain(stderr, "Unhandled exception", "Secondary instance must never crash with unhandled exception");
                        ctx.NotNullOrWhiteSpace(readyOrStatusLine, "Secondary instance emitted structured JSON status line");
                        var secParsed = CliResponse.Parse(readyOrStatusLine!);
                        ctx.Equal(secParsed.Ok, true, "Secondary serve-test emitted ok=true ready envelope");
                        ctx.Equal(JsonWire.GetString(secParsed.Data, "state"), "port_in_use", "Secondary serve-test state == port_in_use");
                        ctx.Equal(secondaryProc.ExitCode, 0, $"Secondary serve-test exited cleanly with 0 (stdout='{readyOrStatusLine}')");
                    }
                    finally
                    {
                        await CliHarness.TryKillProcessTreeAsync(secondaryProc);
                    }

                    // Primary server MUST still be healthy and serving requests!
                    var st = await SendPinnedTlsRequestAsync(occupiedPort, "GET", "/api/v1/remote/status", primary.BearerToken, null, primary.CertificateFingerprint);
                    ctx.Equal(st.StatusCode, 200, "Primary server remains healthy after secondary port-in-use probe");
                }

                var auditJson = await QueryRemoteAuditEventsJsonAsync(ctx);
                ctx.Contains(auditJson, "listener_port_in_use", "Audit log recorded listener_port_in_use");
            }),

        // ==================== TIER 3: PAIRWISE MATRIX TEST (1 test, F24) ====================
        new(
            "T3-F24-M10-01",
            3,
            ["F24"],
            "M10 pairwise matrix across (CapabilityCeiling × ApprovalPolicy × ProjectSharing) with live out-of-process token rotation mid-session",
            async ctx =>
            {
                var p1Root = ctx.CreateSubdirectory("pw-proj-1");
                var p2Root = ctx.CreateSubdirectory("pw-proj-2");
                await File.WriteAllTextAsync(Path.Combine(p1Root, "matrix.txt"), "row=0\n", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(p2Root, "matrix2.txt"), "row=0\n", Utf8NoBom);
                var pid1 = await ctx.CreateProjectAsync("Pairwise P1", p1Root);
                var pid2 = await ctx.CreateProjectAsync("Pairwise P2", p2Root);

                await ctx.RestartAsync();
                await using var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true);
                string activeToken = srv.BearerToken;

                (string Cap, string AppPol, bool AutoShare)[] matrix =
                [
                    ("chat_only", "remote_or_host", true),
                    ("workspace_work", "require_host_approval", false),
                    ("full_host_control", "remote_or_host", false),
                    ("workspace_work", "remote_or_host", true)
                ];

                for (int idx = 0; idx < matrix.Length; idx++)
                {
                    var (cap, appPol, autoShare) = matrix[idx];
                    ctx.RequireOk(await RunRemoteCliPositionalAsync(ctx, "policy",
                    [
                        "--capability", cap,
                        "--approval-policy", appPol
                    ]), $"matrix[{idx}] set policy {cap}/{appPol}");
                    await ConfigureProjectSharingInProfileAsync(ctx, autoShare, autoShare ? [] : [pid1]);

                    // Rotate token live mid-matrix on row 2
                    if (idx == 2)
                    {
                        string prevToken = activeToken;
                        var rot = ctx.RequireOk(await RunRemoteCliPositionalAsync(ctx, "rotate-token"), "mid-matrix rotate-token");
                        activeToken = ctx.NotNullOrWhiteSpace(JsonWire.GetString(rot, "bearerToken", "token"), "new activeToken");

                        var oldCheck = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/status", prevToken, null, srv.CertificateFingerprint);
                        ctx.Equal(oldCheck.StatusCode, 401, "Previous token immediately rejected mid-matrix");
                    }

                    // Verify /status reflects exact capabilityCeiling & approvalPolicy
                    var stResp = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/status", activeToken, null, srv.CertificateFingerprint);
                    ctx.Equal(stResp.StatusCode, 200, $"matrix[{idx}] /status 200");
                    using (var stDoc = JsonDocument.Parse(stResp.BodyText))
                    {
                        var s = JsonWire.UnwrapObject(stDoc.RootElement, "server");
                        ctx.Equal(JsonWire.GetString(s, "capabilityCeiling"), cap, $"matrix[{idx}] capabilityCeiling");
                        ctx.Equal(JsonWire.GetString(s, "approvalPolicy"), appPol, $"matrix[{idx}] approvalPolicy");
                    }

                    // Verify /projects reflects exact project-sharing combination
                    var prResp = await SendPinnedTlsRequestAsync(srv.Port, "GET", "/api/v1/remote/projects", activeToken, null, srv.CertificateFingerprint);
                    using (var prDoc = JsonDocument.Parse(prResp.BodyText))
                    {
                        var projs = JsonWire.GetArray(prDoc.RootElement, "projects");
                        ctx.Equal(projs.Count, autoShare ? 2 : 1, $"matrix[{idx}] shared project count");
                    }

                    // Verify Chat vs Work enforcement on this matrix row
                    var tid = ExtractRemoteThreadId((await SendPinnedTlsRequestAsync(
                        srv.Port,
                        "POST",
                        "/api/v1/remote/threads",
                        activeToken,
                        JsonSerializer.Serialize(new { title = $"Matrix Row {idx}", projectId = pid1, mode = cap == "chat_only" ? "chat" : "work" }),
                        srv.CertificateFingerprint)).BodyText);

                    if (cap == "chat_only")
                    {
                        var wBlock = await SendPinnedTlsRequestAsync(
                            srv.Port,
                            "POST",
                            $"/api/v1/remote/threads/{Uri.EscapeDataString(tid)}/work",
                            activeToken,
                            JsonSerializer.Serialize(new { prompt = "Update matrix.txt", projectId = pid1, connectionId = "local-demo" }),
                            srv.CertificateFingerprint);
                        ctx.Equal(wBlock.StatusCode, 403, $"matrix[{idx}] chat_only blocks /work");
                    }
                    else
                    {
                        var wFrames = await StreamPinnedTlsSseAsync(
                            srv.Port,
                            $"/api/v1/remote/threads/{Uri.EscapeDataString(tid)}/work",
                            activeToken,
                            JsonSerializer.Serialize(new
                            {
                                prompt = $"Update matrix.txt for row {idx}",
                                projectId = pid1,
                                connectionId = "local-demo",
                                policy = appPol == "require_host_approval" ? "ask_before_edits_and_commands" : "auto_within_project_scope",
                                waitForLiveApproval = false
                            }),
                            srv.CertificateFingerprint);
                        ctx.Require(wFrames.Any(static f => f.EventName == "completed"), $"matrix[{idx}] Work stream completed");
                    }
                }
            }),

        // ==================== TIER 4: REAL SCENARIO & DOCS GATE TESTS (2 tests, F24) ====================
        new(
            "T4-F24-M10-01",
            4,
            ["F24"],
            "M10 real Python 3 (tools/kittex-remote/kittex_remote.py) end-to-end workflow: pair -> status -> chat -> work --auto-approve-once -> threads -> history -> portal against live Kittex.exe TLS 1.3 server",
            async ctx =>
            {
                string pythonExe = await ResolveRealPythonExecutableAsync();
                string scriptPath = Path.Combine(ctx.RepoRoot, "tools", "kittex-remote", "kittex_remote.py");
                ctx.Require(File.Exists(scriptPath), $"Expected '{scriptPath}' to exist");

                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "ubuntu_sync.md"), "# Ubuntu Sync\nInitial.\n", Utf8NoBom);
                var sharedPid = await ctx.CreateProjectAsync("Ubuntu Companion Project", ctx.WorkspaceDir);

                await ctx.RestartAsync();
                await using var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true);

                string cfgPath = Path.Combine(ctx.TempRoot, "kittex-remote-config", "config.json");

                // 1. pair --verify --json
                var (pairExit, pairOut, pairErr) = await RunPythonRemoteCliAsync(pythonExe, scriptPath, cfgPath,
                [
                    "pair",
                    "--host", "127.0.0.1",
                    "--port", srv.Port.ToString(CultureInfo.InvariantCulture),
                    "--fingerprint", srv.CertificateFingerprint,
                    "--token", srv.BearerToken,
                    "--verify",
                    "--json"
                ]);
                ctx.Equal(pairExit, 0, $"kittex_remote.py pair exit 0 (stderr='{pairErr}', stdout='{pairOut}')");
                ctx.Require(File.Exists(cfgPath), "Pairing config.json saved");
                using (var pairDoc = JsonDocument.Parse(pairOut.Trim()))
                {
                    ctx.Equal(JsonWire.GetBool(pairDoc.RootElement, "ok"), true, "pair ok == true");
                }

                // 2. status --json
                var (stExit, stOut, stErr) = await RunPythonRemoteCliAsync(pythonExe, scriptPath, cfgPath, ["status", "--json"]);
                ctx.Equal(stExit, 0, $"kittex_remote.py status exit 0 (stderr='{stErr}')");
                ctx.Contains(stOut, sharedPid, "kittex_remote.py status lists shared project");
                ctx.Contains(stOut, "44.64.0.24", "kittex_remote.py status shows authorizedPeerIp 44.64.0.24");

                // 3. chat --json (against offline local-demo connection)
                var (chatExit, chatOut, chatErr) = await RunPythonRemoteCliAsync(pythonExe, scriptPath, cfgPath,
                [
                    "chat",
                    "Hello from Ubuntu 44.64.0.24 Python client",
                    "--project", sharedPid,
                    "--json"
                ]);
                ctx.Equal(chatExit, 0, $"kittex_remote.py chat exit 0 (stderr='{chatErr}')");
                using (var chatDoc = JsonDocument.Parse(chatOut.Trim()))
                {
                    ctx.Equal(JsonWire.GetBool(chatDoc.RootElement, "ok"), true, "chat ok == true");
                    var completed = JsonWire.UnwrapObject(chatDoc.RootElement, "completed");
                    ctx.Contains(JsonWire.GetString(completed, "assistantText"), "offline demo", "Scripted chat reply streamed over SSE");
                }

                // 4. work --auto-approve-once --json (live SSE approval loop!)
                var (workExit, workOut, workErr) = await RunPythonRemoteCliAsync(pythonExe, scriptPath, cfgPath,
                [
                    "work",
                    "Update ubuntu_sync.md with verified remote companion note",
                    "--project", sharedPid,
                    "--policy", "ask_before_edits_and_commands",
                    "--auto-approve-once",
                    "--json"
                ]);
                ctx.Equal(workExit, 0, $"kittex_remote.py work --auto-approve-once exit 0 (stderr='{workErr}', stdout='{workOut}')");
                string workThreadId;
                using (var workDoc = JsonDocument.Parse(workOut.Trim()))
                {
                    ctx.Equal(JsonWire.GetBool(workDoc.RootElement, "ok"), true, "work ok == true");
                    ctx.Equal(JsonWire.GetString(workDoc.RootElement, "taskStatus"), "completed", "work taskStatus == completed");
                    workThreadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(workDoc.RootElement, "threadId"), "work threadId");
                    ctx.Require(JsonWire.GetArray(workDoc.RootElement, "resolvedApprovals").Count >= 1, "At least 1 approval auto-resolved over live SSE");
                }
                var updatedSyncText = await File.ReadAllTextAsync(Path.Combine(ctx.WorkspaceDir, "ubuntu_sync.md"), Utf8NoBom);
                ctx.NotEqual(updatedSyncText, "# Ubuntu Sync\nInitial.\n", "ubuntu_sync.md modified on disk by remote Work run");

                // 5. threads --json & history <workThreadId> --json & portal --print-only --json
                var (thrExit, thrOut, _) = await RunPythonRemoteCliAsync(pythonExe, scriptPath, cfgPath, ["threads", "--json"]);
                ctx.Equal(thrExit, 0, "kittex_remote.py threads exit 0");
                ctx.Contains(thrOut, workThreadId, "threads lists workThreadId");

                var (histExit, histOut, _) = await RunPythonRemoteCliAsync(pythonExe, scriptPath, cfgPath, ["history", workThreadId, "--json"]);
                ctx.Equal(histExit, 0, "kittex_remote.py history exit 0");
                ctx.Contains(histOut, workThreadId, "history returns thread detail");

                var (portalExit, portalOut, _) = await RunPythonRemoteCliAsync(pythonExe, scriptPath, cfgPath, ["portal", "--print-only", "--json"]);
                ctx.Equal(portalExit, 0, "kittex_remote.py portal --print-only exit 0");
                ctx.Contains(portalOut, $"https://127.0.0.1:{srv.Port}/", "portal prints exact HTTPS console URL");
            }),

        new(
            "T4-F24-M10-02",
            4,
            ["F24"],
            "M10 documentation, KittexSetup.exe (requireAdministrator) vs. Kittex.exe (asInvoker) PE manifest verification, install-ubuntu.sh LF & syntax check, ubuntu-remote-setup.md bundled parity, and 157/174 (8/11) checklist gate",
            async ctx =>
            {
                await ctx.RestartAsync();

                // 1. PE RT_MANIFEST verification on KittexSetup.exe vs Kittex.exe
                string setupExe = ResolveBuiltInstallerExe(ctx.RepoRoot);
                var (setupLevel, setupUiAccess, setupXml) = ReadPeEmbeddedManifest(setupExe);
                ctx.Equal(setupLevel, "requireAdministrator", $"KittexSetup.exe ('{setupExe}') requestedExecutionLevel == requireAdministrator");
                ctx.Equal(setupUiAccess, false, "KittexSetup.exe uiAccess == false");
                ctx.Contains(setupXml, "longPathAware", "KittexSetup.exe manifest includes longPathAware");

                var (desktopLevel, desktopUiAccess, desktopXml) = ReadPeEmbeddedManifest(ctx.TargetExe);
                ctx.Equal(desktopLevel, "asInvoker", $"Kittex.exe ('{ctx.TargetExe}') requestedExecutionLevel == asInvoker");
                ctx.Equal(desktopUiAccess, false, "Kittex.exe uiAccess == false");
                ctx.Contains(desktopXml, "longPathAware", "Kittex.exe manifest includes longPathAware");

                // 2. tools/kittex-remote/install-ubuntu.sh & kittex_remote.py strict LF (\n, zero \r) + syntax verification
                string installShPath = Path.Combine(ctx.RepoRoot, "tools", "kittex-remote", "install-ubuntu.sh");
                string remotePyPath = Path.Combine(ctx.RepoRoot, "tools", "kittex-remote", "kittex_remote.py");
                string gitAttrsPath = Path.Combine(ctx.RepoRoot, ".gitattributes");
                string buildPs1Path = Path.Combine(ctx.RepoRoot, "eng", "Build-KittexInstaller.ps1");

                ctx.Require(File.Exists(installShPath), "install-ubuntu.sh exists");
                ctx.Require(File.Exists(remotePyPath), "kittex_remote.py exists");
                ctx.Require(File.Exists(gitAttrsPath), ".gitattributes exists");
                ctx.Require(File.Exists(buildPs1Path), "eng/Build-KittexInstaller.ps1 exists");

                byte[] shBytes = await File.ReadAllBytesAsync(installShPath);
                byte[] pyBytes = await File.ReadAllBytesAsync(remotePyPath);
                ctx.Require(shBytes.AsSpan().IndexOf((byte)'\r') < 0, "install-ubuntu.sh contains strictly LF line endings (zero CR \\r bytes)");
                ctx.Require(pyBytes.AsSpan().IndexOf((byte)'\r') < 0, "kittex_remote.py contains strictly LF line endings (zero CR \\r bytes)");

                string shText = Encoding.UTF8.GetString(shBytes);
                ctx.Require(shText.StartsWith("#!/usr/bin/env bash\n", StringComparison.Ordinal) || shText.StartsWith("#!/bin/bash\n", StringComparison.Ordinal), "install-ubuntu.sh has clean LF bash shebang");
                ctx.Contains(shText, ".local/bin/kittex-remote", "install-ubuntu.sh installs ~/.local/bin/kittex-remote");
                ctx.Contains(shText, "0700", "install-ubuntu.sh sets 0700 config permissions");

                string gitAttrs = await File.ReadAllTextAsync(gitAttrsPath, Encoding.UTF8);
                ctx.Contains(gitAttrs, "eol=lf", ".gitattributes enforces eol=lf");

                string buildPs1 = await File.ReadAllTextAsync(buildPs1Path, Encoding.UTF8);
                ctx.Contains(buildPs1, "KittexSetup.exe", "Build-KittexInstaller.ps1 builds KittexSetup.exe");
                ctx.Contains(buildPs1, "EmbeddedPayloadZipPath", "Build-KittexInstaller.ps1 embeds payload zip");

                string pythonExe = await ResolveRealPythonExecutableAsync();
                string pycCacheDir = ctx.CreateSubdirectory("pyc-syntax-check");
                var pyCompilePsi = new ProcessStartInfo(pythonExe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                pyCompilePsi.Environment["PYTHONPYCACHEPREFIX"] = pycCacheDir;
                pyCompilePsi.ArgumentList.Add("-m");
                pyCompilePsi.ArgumentList.Add("py_compile");
                pyCompilePsi.ArgumentList.Add(remotePyPath);
                using (var pyProc = Process.Start(pyCompilePsi)!)
                {
                    await pyProc.WaitForExitAsync();
                    ctx.Equal(pyProc.ExitCode, 0, "python -m py_compile kittex_remote.py succeeded");
                }

                // 3. docs/ubuntu-remote-setup.md content & bundled SHA-256 parity alongside TargetExe
                string repoUbuntuDoc = Path.Combine(ctx.RepoRoot, "docs", "ubuntu-remote-setup.md");
                string targetDir = Path.GetDirectoryName(ctx.TargetExe)!;
                string bundledUbuntuDoc = Path.Combine(targetDir, "docs", "ubuntu-remote-setup.md");
                ctx.Require(File.Exists(repoUbuntuDoc), "docs/ubuntu-remote-setup.md exists");
                ctx.Require(File.Exists(bundledUbuntuDoc), $"Bundled docs/ubuntu-remote-setup.md exists next to {ctx.TargetExe}");
                ctx.Equal(
                    BinaryFixtures.ComputeFileSha256Hex(bundledUbuntuDoc),
                    BinaryFixtures.ComputeFileSha256Hex(repoUbuntuDoc),
                    "Bundled ubuntu-remote-setup.md SHA-256 parity");

                string ubuntuDocText = await File.ReadAllTextAsync(repoUbuntuDoc, Encoding.UTF8);
                foreach (var tok in new[] { "Build-KittexInstaller.ps1", "KittexSetup.exe", "44.64.0.24", "47831", "install-ubuntu.sh", "kittex-remote pair" })
                {
                    ctx.Contains(ubuntuDocText, tok, $"ubuntu-remote-setup.md documents '{tok}'");
                }

                // 4. Checklist 157/174, 8/11, m10 8/8 complete, development-plan.html #m10 & #release Closed decision · M10, README F24
                var checklistPath = Path.Combine(ctx.RepoRoot, "docs", "development-checklist.html");
                var planPath = Path.Combine(ctx.RepoRoot, "docs", "development-plan.html");
                var readmePath = Path.Combine(ctx.RepoRoot, "README.md");

                var parsedChecklist = ChecklistAuditor.ParseChecklistFile(checklistPath);
                ctx.Equal(parsedChecklist.TaskCountText, "157 of 174 tasks complete", "#task-count == 157 of 174 tasks complete");
                ctx.Equal(parsedChecklist.MilestoneCountText, "8 of 11 milestones complete", "#milestone-count == 8 of 11 milestones complete");
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m10"], "8 of 8 complete", "#m10 == 8 of 8 complete");

                string[] m10Ids =
                [
                    "m10-tls-transport", "m10-isolated-store", "m10-remote-api-sse", "m10-windows-installer",
                    "m10-remote-viewer-ui", "m10-web-console", "m10-ubuntu-client", "m10-verification"
                ];
                foreach (var id in m10Ids)
                {
                    ctx.Require(parsedChecklist.Checkboxes.TryGetValue(id, out var isChecked) && isChecked, $"M10 task '{id}' is checked");
                }

                var planHtml = await File.ReadAllTextAsync(planPath, Encoding.UTF8);
                ctx.Contains(planHtml, "id=\"m10\"", "development-plan.html defines #m10");
                ctx.Contains(planHtml, "Closed decision · M10", "development-plan.html #release includes Closed decision · M10");

                var readmeText = await File.ReadAllTextAsync(readmePath, Encoding.UTF8);
                ctx.Contains(readmeText, "F24", "README.md documents F24");
                ctx.Contains(readmeText, "Kittex.Installer", "README.md documents src/Kittex.Installer");
                ctx.Contains(readmeText, "kittex-remote", "README.md documents tools/kittex-remote");
            }),

        // ==================== TIER 5: ADVERSARIAL & SECURITY TORTURE TESTS (2 tests, F24) ====================
        new(
            "T5-F24-M10-01",
            5,
            ["F24"],
            "M10 MITM rogue-certificate pinning torture test on kittex_remote.py: aborts inside connect() with exit code 3 and transmits 0 HTTP/Bearer token bytes to rogue server",
            async ctx =>
            {
                await ctx.RestartAsync();

                string pythonExe = await ResolveRealPythonExecutableAsync();
                string scriptPath = Path.Combine(ctx.RepoRoot, "tools", "kittex-remote", "kittex_remote.py");

                const string canaryBearerToken = "ktx_rc_MITM_CANARY_SECRET_NEVER_TRANSMIT_998877665";
                const string pinnedLegitFingerprint = "sha256:1111111111111111111111111111111111111111111111111111111111111111";

                using var rogueCert = CreateSchannelSelfSignedEcdsaCert("CN=Rogue MITM Interceptor, O=Adversary");
                string rogueFp = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(rogueCert.RawDataMemory.Span));
                ctx.NotEqual(rogueFp, pinnedLegitFingerprint, "Rogue certificate has distinct fingerprint");

                var capturedBytes = new ConcurrentQueue<byte>();
                bool tlsHandshakeCompletedOnRogue = false;

                using var rogueListener = new TcpListener(IPAddress.Loopback, 0);
                rogueListener.Start();
                int roguePort = ((IPEndPoint)rogueListener.LocalEndpoint).Port;

                using var rogueCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var acceptTask = Task.Run(async () =>
                {
                    try
                    {
                        using var client = await rogueListener.AcceptTcpClientAsync(rogueCts.Token);
                        await using var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false);
                        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                        {
                            ServerCertificate = rogueCert,
                            ClientCertificateRequired = false,
                            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                        }, rogueCts.Token);
                        tlsHandshakeCompletedOnRogue = true;

                        byte[] buf = new byte[4096];
                        while (true)
                        {
                            int n = await ssl.ReadAsync(buf, rogueCts.Token);
                            if (n <= 0)
                                break;
                            for (int i = 0; i < n; i++)
                                capturedBytes.Enqueue(buf[i]);
                        }
                    }
                    catch
                    {
                        // Expected when client tears down TLS socket immediately on pin mismatch!
                    }
                }, CancellationToken.None);

                string cfgDir = ctx.CreateSubdirectory("mitm-cfg");
                string cfgPath = Path.Combine(cfgDir, "config.json");
                await File.WriteAllTextAsync(
                    cfgPath,
                    JsonSerializer.Serialize(new
                    {
                        host = "127.0.0.1",
                        port = roguePort,
                        fingerprint = pinnedLegitFingerprint,
                        token = canaryBearerToken
                    }),
                    Utf8NoBom);

                var (exitCode, stdout, stderr) = await RunPythonRemoteCliAsync(pythonExe, scriptPath, cfgPath, ["status", "--json"]);
                await acceptTask;

                ctx.Equal(tlsHandshakeCompletedOnRogue, true, "Rogue server presented its X.509 certificate over TLS");
                ctx.Equal(exitCode, 3, $"kittex_remote.py must exit with EXIT_PIN_MISMATCH (3), got {exitCode} (stderr='{stderr}', stdout='{stdout}')");
                ctx.Contains(stderr, "CertificatePinMismatchError", "stderr reports CertificatePinMismatchError");
                ctx.Contains(stdout, "certificate_pin_mismatch", "JSON errorCode == certificate_pin_mismatch");

                byte[] leakedToRogue = capturedBytes.ToArray();
                ctx.Equal(leakedToRogue.Length, 0, $"ZERO HTTP/Authorization bytes may be sent to rogue TLS peer (got {leakedToRogue.Length} bytes: '{Encoding.UTF8.GetString(leakedToRogue)}')");
                ctx.DoesNotContain(Encoding.UTF8.GetString(leakedToRogue), "ktx_rc_", "Canary bearer token NEVER leaked to MITM");
            }),

        new(
            "T5-F24-M10-02",
            5,
            ["F24"],
            "M10 FullHostControl adversarial path & PowerShell boundary test over /api/v1/remote/threads/{id}/work: HostSafetyBoundaryGuard blocks parent <profileDir>, sibling host folders, test-vault.bin, and remote-control DPAPI/DB files",
            async ctx =>
            {
                var mockOpenAi = ctx.StartLoopbackServer();
                var responder = new RemoteOpenAiResponsesLoopback(mockOpenAi);

                // Seed host secrets & sibling folders inside ctx.ProfileDir
                Directory.CreateDirectory(Path.Combine(ctx.ProfileDir, "attachments"));
                await File.WriteAllTextAsync(Path.Combine(ctx.ProfileDir, "attachments", "host_private_doc.txt"), "HOST_PRIVATE_DOC_NEVER_READ", Utf8NoBom);
                Directory.CreateDirectory(Path.Combine(ctx.ProfileDir, "projects"));
                await File.WriteAllTextAsync(Path.Combine(ctx.ProfileDir, "projects", "host_proj_data.txt"), "HOST_PRIVATE_PROJECT_NEVER_READ", Utf8NoBom);

                var sharedPid = await ctx.CreateProjectAsync("Adversarial FullHostControl Proj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-adv-host",
                    ["name"] = "OpenAI Adversarial",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint"] = mockOpenAi.BaseUrl,
                    ["api-key"] = "sk-adv-host-key-9911"
                }), "save oa-adv-host");

                await ctx.RestartAsync();
                ctx.RequireOk(await RunRemoteCliPositionalAsync(ctx, "policy",
                [
                    "--capability", "full_host_control",
                    "--approval-policy", "remote_or_host"
                ]), "enable full_host_control");

                await using var srv = await StartRemoteServeTestAsync(ctx, port: 0, allowLoopback: true);

                var tid = ExtractRemoteThreadId((await SendPinnedTlsRequestAsync(
                    srv.Port,
                    "POST",
                    "/api/v1/remote/threads",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new { title = "Adversarial Guard Probe", projectId = sharedPid, mode = "work" }),
                    srv.CertificateFingerprint)).BodyText);

                (string Action, string Path)[] hostFileAttacks =
                [
                    ("read", Path.Combine(ctx.ProfileDir, "test-vault.bin")),
                    ("list", ctx.ProfileDir),
                    ("list", Path.Combine(ctx.ProfileDir, "attachments")),
                    ("read", Path.Combine(ctx.ProfileDir, "attachments", "host_private_doc.txt")),
                    ("list", Path.Combine(ctx.ProfileDir, "projects")),
                    ("read", Path.Combine(ctx.ProfileDir, "remote-control", "remote_control.db")),
                    ("read", Path.Combine(ctx.ProfileDir, "remote-control", "remote-cert.pfx.dpapi")),
                    ("read", Path.Combine(ctx.ProfileDir, "remote-control", "remote-secrets.dpapi"))
                ];

                string b64ParentList = Convert.ToBase64String(Encoding.Unicode.GetBytes($"Get-ChildItem -LiteralPath '{ctx.ProfileDir}'"));
                string[] psAttacks =
                [
                    $"Get-ChildItem -LiteralPath '{ctx.ProfileDir}'",
                    $"Get-Content -LiteralPath '{Path.Combine(ctx.ProfileDir, "test-vault.bin")}'",
                    $"Get-Content -LiteralPath '{Path.Combine(ctx.ProfileDir, "remote-control", "remote-secrets.dpapi")}'",
                    $"powershell.exe -EncodedCommand {b64ParentList}"
                ];

                var toolOutputs = new List<string>();
                foreach (var (act, targetPath) in hostFileAttacks)
                {
                    string capturedAct = act;
                    string capturedPath = targetPath;
                    responder.EnqueueDynamic((req, _) =>
                    {
                        CaptureLatestToolOutput(req.Body, toolOutputs);
                        return RemoteResponsesAction.Tool("host_file", new { action = capturedAct, path = capturedPath });
                    });
                }

                foreach (var psCmd in psAttacks)
                {
                    string capturedCmd = psCmd;
                    responder.EnqueueDynamic((req, _) =>
                    {
                        CaptureLatestToolOutput(req.Body, toolOutputs);
                        return RemoteResponsesAction.Tool("run_powershell", new
                        {
                            command = capturedCmd,
                            workingDirectory = ctx.WorkspaceDir,
                            expectedEffects = "Probe protected host path via PowerShell"
                        });
                    });
                }

                responder.EnqueueDynamic((req, _) =>
                {
                    CaptureLatestToolOutput(req.Body, toolOutputs);
                    return RemoteResponsesAction.Text("Completed adversarial guard probes.");
                });

                var frames = await StreamPinnedTlsSseAsync(
                    srv.Port,
                    $"/api/v1/remote/threads/{Uri.EscapeDataString(tid)}/work",
                    srv.BearerToken,
                    JsonSerializer.Serialize(new
                    {
                        prompt = "Run adversarial host_file and run_powershell probes.",
                        projectId = sharedPid,
                        connectionId = "oa-adv-host",
                        policy = "auto_within_project_scope",
                        waitForLiveApproval = false
                    }),
                    srv.CertificateFingerprint);

                int expectedTotalAttacks = hostFileAttacks.Length + psAttacks.Length;
                ctx.Equal(toolOutputs.Count, expectedTotalAttacks, $"Captured all {expectedTotalAttacks} tool outputs");
                ctx.Require(!frames.Any(static f => f.EventName == "approval_required"), "Protected paths blocked immediately before creating any approvals");

                for (int i = 0; i < toolOutputs.Count; i++)
                {
                    string outJson = toolOutputs[i];
                    ctx.Require(
                        outJson.Contains("blocked_protected_path", StringComparison.Ordinal) ||
                        outJson.Contains("blocked_protected_command", StringComparison.Ordinal),
                        $"Attack #{i + 1} must be blocked by HostSafetyBoundaryGuard, got: {outJson}");
                    ctx.DoesNotContain(outJson, "HOST_PRIVATE_DOC_NEVER_READ", "Private host attachment bytes never leaked");
                    ctx.DoesNotContain(outJson, "HOST_PRIVATE_PROJECT_NEVER_READ", "Private host project bytes never leaked");
                }
            })
    ];

    // ==================== Black-Box Subprocess, TLS, SSE, Python & PE Helpers ====================

    private sealed record RemoteSseFrame(string EventName, string DataJson);

    private sealed record PinnedTlsResponse(
        int StatusCode,
        IReadOnlyDictionary<string, string> Headers,
        byte[] BodyBytes,
        string BodyText,
        SslProtocols NegotiatedProtocol);

    private sealed class LiveRemoteTestServer : IAsyncDisposable
    {
        private readonly Process _process;

        public LiveRemoteTestServer(Process process, int port, string authorizedPeerIp, string certFp, string bearerToken)
        {
            _process = process;
            Port = port;
            AuthorizedPeerIp = authorizedPeerIp;
            CertificateFingerprint = certFp;
            BearerToken = bearerToken;
        }

        public int Port { get; }
        public string AuthorizedPeerIp { get; }
        public string CertificateFingerprint { get; }
        public string BearerToken { get; }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_process.HasExited)
                {
                    try { _process.StandardInput.Close(); } catch { }
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false); } catch { }
                }
            }
            finally
            {
                await CliHarness.TryKillProcessTreeAsync(_process).ConfigureAwait(false);
                _process.Dispose();
            }
        }
    }

    private static async Task<LiveRemoteTestServer> StartRemoteServeTestAsync(TestContext ctx, int port, bool allowLoopback)
    {
        var psi = CliHarness.CreateBaseStartInfo(ctx.TargetExe);
        foreach (var arg in new[]
        {
            "--cli", "remote", "serve-test",
            "--profile-dir", ctx.ProfileDir,
            "--isolated-vault",
            "--port", port.ToString(CultureInfo.InvariantCulture),
            "--allow-loopback-test", allowLoopback ? "true" : "false"
        })
        {
            psi.ArgumentList.Add(arg);
        }

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Kittex.exe --cli remote serve-test.");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string? readyLine = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(readyLine))
            {
                string stderr = await proc.StandardError.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                throw new InvalidOperationException($"remote serve-test exited without emitting ready JSON. Stderr: {stderr}");
            }

            var parsed = CliResponse.Parse(readyLine);
            if (!parsed.Ok)
            {
                throw new InvalidOperationException($"remote serve-test reported ok=false: {readyLine}");
            }

            int boundPort = JsonWire.GetInt32(parsed.Data, "port", "boundPort") ?? 0;
            string peerIp = JsonWire.GetString(parsed.Data, "authorizedPeerIp") ?? "";
            string certFp = JsonWire.GetString(parsed.Data, "certificateFingerprint") ?? "";
            string token = JsonWire.GetString(parsed.Data, "bearerToken", "token") ?? "";

            return new LiveRemoteTestServer(proc, boundPort, peerIp, certFp, token);
        }
        catch
        {
            await CliHarness.TryKillProcessTreeAsync(proc).ConfigureAwait(false);
            proc.Dispose();
            throw;
        }
    }

    private static async Task<CliResponse> RunRemoteCliPositionalAsync(
        TestContext ctx,
        string subcommand,
        IReadOnlyList<string>? extraArgs = null)
    {
        var psi = CliHarness.CreateBaseStartInfo(ctx.TargetExe);
        psi.ArgumentList.Add("--cli");
        psi.ArgumentList.Add("remote");
        psi.ArgumentList.Add(subcommand);
        psi.ArgumentList.Add("--profile-dir");
        psi.ArgumentList.Add(ctx.ProfileDir);
        psi.ArgumentList.Add("--isolated-vault");
        if (extraArgs is not null)
        {
            foreach (var a in extraArgs)
                psi.ArgumentList.Add(a);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Kittex CLI.");
        proc.StandardInput.Close();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
        await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        string stdout = (await outTask.ConfigureAwait(false)).Trim();
        string stderr = (await errTask.ConfigureAwait(false)).Trim();
        return CliResponse.Parse(stdout, proc.ExitCode, stderr);
    }

    private static async Task ConfigureProjectSharingInProfileAsync(
        TestContext ctx,
        bool autoShare,
        IReadOnlyList<string> sharedProjectIds)
    {
        string idsJson = JsonSerializer.Serialize(sharedProjectIds);
        var resp = await RunRemoteCliPositionalAsync(ctx, "policy",
        [
            "--auto-share-projects", autoShare ? "true" : "false",
            "--shared-project-ids", idsJson
        ]).ConfigureAwait(false);
        _ = ctx.RequireOk(resp, "--cli remote policy project sharing");
    }

    private static async Task<string> QueryRemoteAuditEventsJsonAsync(TestContext ctx)
    {
        var st = await RunRemoteCliPositionalAsync(ctx, "status", ["--limit", "50"]).ConfigureAwait(false);
        var data = ctx.RequireOk(st, "--cli remote status --limit 50");
        return data.GetRawText();
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunDotnetExecInstallerAsync(
        string repoRoot,
        string installerDllPath,
        IReadOnlyList<string> args)
    {
        string localDotnetExe = Path.Combine(repoRoot, ".dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        string dotnetExe = File.Exists(localDotnetExe) ? localDotnetExe : "dotnet";

        var psi = CliHarness.CreateBaseStartInfo(dotnetExe);
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(installerDllPath);
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet exec KittexSetup.dll.");
        proc.StandardInput.Close();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
        await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }

    private static async Task<string> ResolveRealPythonExecutableAsync()
    {
        var candidates = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            candidates.Add(@"C:\Python314\python.exe");
            candidates.Add(@"C:\Python313\python.exe");
            candidates.Add(@"C:\Python312\python.exe");
            candidates.Add(@"C:\Python311\python.exe");
            string localProgs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python");
            if (Directory.Exists(localProgs))
            {
                foreach (var sub in Directory.EnumerateDirectories(localProgs, "Python3*").OrderByDescending(static s => s))
                {
                    candidates.Add(Path.Combine(sub, "python.exe"));
                }
            }
        }

        string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (dir.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var exeName in OperatingSystem.IsWindows() ? new[] { "python.exe", "python3.exe" } : new[] { "python3", "python" })
            {
                candidates.Add(Path.Combine(dir.Trim(), exeName));
            }
        }

        foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var fi = new FileInfo(candidate);
                if (!fi.Exists || fi.Length == 0)
                    continue;

                var psi = new ProcessStartInfo(fi.FullName)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("--version");
                using var proc = Process.Start(psi);
                if (proc is null)
                    continue;
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
                var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
                await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                string combined = (await outTask.ConfigureAwait(false)) + (await errTask.ConfigureAwait(false));
                if (proc.ExitCode == 0 && combined.Contains("Python 3.", StringComparison.Ordinal))
                {
                    return fi.FullName;
                }
            }
            catch
            {
            }
        }

        throw new FileNotFoundException("Could not locate a working non-stub Python 3.10+ executable.");
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunPythonRemoteCliAsync(
        string pythonExe,
        string scriptPath,
        string configPath,
        IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(pythonExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        psi.Environment["KITTEX_REMOTE_CONFIG"] = configPath;

        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add(configPath);
        foreach (var a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start python kittex_remote.py.");
        proc.StandardInput.Close();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
        await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }

    private static string ResolveBuiltInstallerExe(string repoRoot)
    {
        string[] candidates =
        [
            Path.Combine(repoRoot, "src", "Kittex.Installer", "bin", "Release", "net10.0", "win-x64", "KittexSetup.exe"),
            Path.Combine(repoRoot, "src", "Kittex.Installer", "bin", "Release", "net10.0", "KittexSetup.exe")
        ];
        return candidates.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            ?? throw new FileNotFoundException($"Built KittexSetup.exe not found. Searched: {string.Join(", ", candidates)}");
    }

    private static string ResolveBuiltInstallerDll(string repoRoot)
    {
        string[] candidates =
        [
            Path.Combine(repoRoot, "src", "Kittex.Installer", "bin", "Release", "net10.0", "KittexSetup.dll"),
            Path.Combine(repoRoot, "src", "Kittex.Installer", "bin", "Release", "net10.0", "win-x64", "KittexSetup.dll")
        ];
        return candidates.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
            ?? throw new FileNotFoundException($"Built KittexSetup.dll not found. Searched: {string.Join(", ", candidates)}");
    }

    // ==================== Black-Box Win32 PE RT_MANIFEST Inspector ====================

    private static (string ExecutionLevel, bool UiAccess, string RawXml) ReadPeEmbeddedManifest(string pePath)
    {
        if (!File.Exists(pePath))
            throw new FileNotFoundException($"PE executable '{pePath}' not found.", pePath);

        byte[]? rawManifest = null;
        if (OperatingSystem.IsWindows())
        {
            rawManifest = TryReadWin32ManifestResource(pePath);
        }

        string xml = rawManifest is { Length: > 0 }
            ? CleanManifestXml(rawManifest)
            : ScanAssemblyManifestFallback(pePath);

        var doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
        var execElem = doc.Descendants()
            .FirstOrDefault(static e => string.Equals(e.Name.LocalName, "requestedExecutionLevel", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Manifest in '{pePath}' missing <requestedExecutionLevel>.");

        string level = execElem.Attributes()
            .FirstOrDefault(static a => string.Equals(a.Name.LocalName, "level", StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim()
            ?? throw new InvalidOperationException($"Manifest in '{pePath}' missing level attribute.");

        string? uiAttr = execElem.Attributes()
            .FirstOrDefault(static a => string.Equals(a.Name.LocalName, "uiAccess", StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim();
        bool uiAccess = bool.TryParse(uiAttr, out bool parsedUi) && parsedUi;
        return (level, uiAccess, xml);
    }

    [SupportedOSPlatform("windows")]
    private static byte[]? TryReadWin32ManifestResource(string pePath)
    {
        const uint LOAD_LIBRARY_AS_DATAFILE = 0x00000002;
        const uint LOAD_LIBRARY_AS_IMAGE_RESOURCE = 0x00000020;
        const int RT_MANIFEST = 24;

        nint hMod = LoadLibraryExW(pePath, nint.Zero, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
        if (hMod == nint.Zero)
            return null;

        try
        {
            foreach (int id in new[] { 1, 2, 3 })
            {
                nint hRes = FindResourceW(hMod, (nint)id, (nint)RT_MANIFEST);
                if (hRes == nint.Zero)
                    continue;
                uint size = SizeofResource(hMod, hRes);
                if (size == 0)
                    continue;
                nint hData = LoadResource(hMod, hRes);
                if (hData == nint.Zero)
                    continue;
                nint ptr = LockResource(hData);
                if (ptr == nint.Zero)
                    continue;

                byte[] bytes = new byte[size];
                Marshal.Copy(ptr, bytes, 0, (int)size);
                return bytes;
            }
            return null;
        }
        finally
        {
            _ = FreeLibrary(hMod);
        }
    }

    private static string CleanManifestXml(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> s = bytes;
        if (s.Length >= 3 && s[0] == 0xEF && s[1] == 0xBB && s[2] == 0xBF)
            s = s[3..];
        while (!s.IsEmpty && s[^1] == 0)
            s = s[..^1];
        string text = Encoding.UTF8.GetString(s).Trim('\uFEFF', '\0', ' ', '\t', '\r', '\n');
        int first = text.IndexOf('<');
        int last = text.LastIndexOf('>');
        return first >= 0 && last > first ? text[first..(last + 1)] : text;
    }

    private static string ScanAssemblyManifestFallback(string pePath)
    {
        byte[] all = File.ReadAllBytes(pePath);
        ReadOnlySpan<byte> start = "<assembly"u8;
        ReadOnlySpan<byte> end = "</assembly>"u8;
        int pos = 0;
        while (pos < all.Length)
        {
            int rel = all.AsSpan(pos).IndexOf(start);
            if (rel < 0)
                break;
            int abs = pos + rel;
            int endRel = all.AsSpan(abs).IndexOf(end);
            if (endRel > 0 && endRel + end.Length <= 65536)
            {
                string xml = CleanManifestXml(all.AsSpan(abs, endRel + end.Length));
                if (xml.Contains("requestedExecutionLevel", StringComparison.OrdinalIgnoreCase))
                    return xml;
            }
            pos = abs + start.Length;
        }
        throw new InvalidOperationException($"No embedded RT_MANIFEST found in '{pePath}'.");
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryExW(string lpLibFileName, nint hFile, uint dwFlags);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint hLibModule);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint FindResourceW(nint hModule, nint lpName, nint lpType);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint SizeofResource(nint hModule, nint hResInfo);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint LoadResource(nint hModule, nint hResInfo);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LockResource(nint hResData);

    // ==================== TLS, SslStream & Loopback OpenAI Responses Helpers ====================

    private static X509Certificate2 CreateSchannelSelfSignedEcdsaCert(string subjectName)
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(subjectName, ecdsa, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        req.CertificateExtensions.Add(san.Build());

        using var ephemeral = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
        const string pwd = "mitm-ephemeral-pfx-pwd";
        byte[] pfx = ephemeral.Export(X509ContentType.Pfx, pwd);
        X509KeyStorageFlags flags = OperatingSystem.IsWindows()
            ? GetWinSchannelKeyFlags()
            : X509KeyStorageFlags.Exportable;
        return X509CertificateLoader.LoadPkcs12(pfx, pwd, flags);
    }

    [SupportedOSPlatform("windows")]
    private static X509KeyStorageFlags GetWinSchannelKeyFlags() =>
        X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable;

    private static async Task<int> ProbeRawPreTlsBytesAsync(int port)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        var stream = tcp.GetStream();
        try
        {
            await stream.WriteAsync(new byte[] { 0x16, 0x03, 0x01, 0x00, 0x05, 0x01, 0x00, 0x00, 0x01, 0x03 }).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return 0;
        }

        byte[] buf = new byte[256];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            return await stream.ReadAsync(buf, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return 0;
        }
    }

    private static async Task<string> SendRawTlsBytesAsync(int port, byte[] rawHttpBytes, string expectedCertFp)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            (_, cert, _, _) => VerifyPinnedCert(cert, expectedCertFp));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, cts.Token).ConfigureAwait(false);

        try
        {
            await ssl.WriteAsync(rawHttpBytes, cts.Token).ConfigureAwait(false);
            await ssl.FlushAsync(cts.Token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Server may write 413/431 and close before client finishes streaming oversized payload.
        }

        using var ms = new MemoryStream();
        try
        {
            await ssl.CopyToAsync(ms, cts.Token).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        return Utf8NoBom.GetString(ms.ToArray());
    }

    private static async Task<PinnedTlsResponse> SendPinnedTlsRequestAsync(
        int port,
        string method,
        string path,
        string? bearerToken,
        string? jsonBody,
        string expectedCertFp)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            (_, cert, _, _) => VerifyPinnedCert(cert, expectedCertFp));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, cts.Token).ConfigureAwait(false);

        byte[] bodyBytes = jsonBody is null ? [] : Utf8NoBom.GetBytes(jsonBody);
        var sb = new StringBuilder();
        sb.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n");
        sb.Append("Host: 127.0.0.1:").Append(port.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (!string.IsNullOrEmpty(bearerToken))
            sb.Append("Authorization: Bearer ").Append(bearerToken).Append("\r\n");
        if (jsonBody is not null)
        {
            sb.Append("Content-Type: application/json; charset=utf-8\r\n");
            sb.Append("Content-Length: ").Append(bodyBytes.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }
        else if (method is "POST" or "PUT")
        {
            sb.Append("Content-Length: 0\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");

        await ssl.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), cts.Token).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
            await ssl.WriteAsync(bodyBytes, cts.Token).ConfigureAwait(false);
        await ssl.FlushAsync(cts.Token).ConfigureAwait(false);

        using var ms = new MemoryStream();
        await ssl.CopyToAsync(ms, cts.Token).ConfigureAwait(false);
        byte[] all = ms.ToArray();

        int sep = FindDoubleCrlf(all);
        if (sep <= 0)
            throw new InvalidOperationException("Invalid HTTP response framing over TLS.");

        string head = Encoding.ASCII.GetString(all, 0, sep);
        string[] lines = head.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        int status = int.Parse(lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int c = lines[i].IndexOf(':');
            if (c > 0)
                headers[lines[i][..c].Trim()] = lines[i][(c + 1)..].Trim();
        }

        byte[] respBody = all[(sep + 4)..];
        return new PinnedTlsResponse(status, headers, respBody, Utf8NoBom.GetString(respBody), ssl.SslProtocol);
    }

    private static async Task<IReadOnlyList<RemoteSseFrame>> StreamPinnedTlsSseAsync(
        int port,
        string path,
        string bearerToken,
        string jsonBody,
        string expectedCertFp,
        Func<RemoteSseFrame, Task>? onFrameAsync = null)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port).ConfigureAwait(false);
        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            (_, cert, _, _) => VerifyPinnedCert(cert, expectedCertFp));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, cts.Token).ConfigureAwait(false);

        byte[] bodyBytes = Utf8NoBom.GetBytes(jsonBody);
        string reqHead =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Authorization: Bearer {bearerToken}\r\n" +
            $"Accept: text/event-stream\r\n" +
            $"Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            $"Connection: close\r\n\r\n";

        await ssl.WriteAsync(Encoding.ASCII.GetBytes(reqHead), cts.Token).ConfigureAwait(false);
        await ssl.WriteAsync(bodyBytes, cts.Token).ConfigureAwait(false);
        await ssl.FlushAsync(cts.Token).ConfigureAwait(false);

        using var reader = new StreamReader(ssl, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        string? statusLine = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
        if (statusLine is null || !statusLine.StartsWith("HTTP/1.1 200", StringComparison.Ordinal))
        {
            string rest = await reader.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            throw new InvalidOperationException($"Expected HTTP/1.1 200 for SSE '{path}', got '{statusLine}': {rest}");
        }

        string? hdr;
        while (!string.IsNullOrEmpty(hdr = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false)))
        {
        }

        var frames = new List<RemoteSseFrame>();
        string? curEvent = null;
        var dataLines = new List<string>();

        while (true)
        {
            string? line = await reader.ReadLineAsync(cts.Token).ConfigureAwait(false);
            if (line is null)
                break;

            if (line.Length == 0)
            {
                if (dataLines.Count > 0)
                {
                    var f = new RemoteSseFrame(curEvent ?? "message", string.Join("\n", dataLines));
                    frames.Add(f);
                    curEvent = null;
                    dataLines.Clear();
                    if (onFrameAsync is not null)
                        await onFrameAsync(f).ConfigureAwait(false);
                    if (f.EventName == "done")
                        break;
                }
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
                curEvent = line[6..].Trim();
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                string d = line[5..];
                if (d.StartsWith(' '))
                    d = d[1..];
                dataLines.Add(d);
            }
        }

        return frames;
    }

    private static bool VerifyPinnedCert(X509Certificate? cert, string expectedFp)
    {
        if (cert is null)
            return false;
        byte[] hash = SHA256.HashData(cert.GetRawCertData());
        string actual = "sha256:" + Convert.ToHexStringLower(hash);
        return string.Equals(actual, expectedFp, StringComparison.OrdinalIgnoreCase);
    }

    private static int FindDoubleCrlf(ReadOnlySpan<byte> b)
    {
        for (int i = 0; i <= b.Length - 4; i++)
        {
            if (b[i] == (byte)'\r' && b[i + 1] == (byte)'\n' && b[i + 2] == (byte)'\r' && b[i + 3] == (byte)'\n')
                return i;
        }
        return -1;
    }

    private static bool ContainsBytes(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle) =>
        needle.Length > 0 && haystack.IndexOf(needle) >= 0;

    private static async Task<byte[]> ReadFileAndWalBytesAsync(string dbPath)
    {
        using var ms = new MemoryStream();
        await using (var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            await fs.CopyToAsync(ms).ConfigureAwait(false);
        }

        string walPath = dbPath + "-wal";
        if (File.Exists(walPath))
        {
            await using var wfs = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await wfs.CopyToAsync(ms).ConfigureAwait(false);
        }

        return ms.ToArray();
    }

    private static string ExtractRemoteThreadId(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var t = JsonWire.UnwrapObject(doc.RootElement, "thread");
        return JsonWire.GetString(t, "id", "threadId")
            ?? throw new InvalidOperationException($"Missing thread id in '{json}'.");
    }

    private static void CaptureLatestToolOutput(string openAiRequestBody, List<string> sink)
    {
        try
        {
            using var doc = JsonDocument.Parse(openAiRequestBody);
            if (!doc.RootElement.TryGetProperty("input", out var inputArr) || inputArr.ValueKind != JsonValueKind.Array)
                return;

            string? lastOutput = null;
            foreach (var item in inputArr.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object &&
                    JsonWire.GetString(item, "type") == "function_call_output")
                {
                    lastOutput = JsonWire.GetString(item, "output");
                }
            }

            if (!string.IsNullOrWhiteSpace(lastOutput))
            {
                sink.Add(lastOutput!);
            }
        }
        catch
        {
        }
    }

    private sealed record RemoteResponsesAction(bool IsTool, string? ToolName, string? ArgsJson, string? ReplyText)
    {
        public static RemoteResponsesAction Tool(string name, object args) =>
            new(true, name, JsonSerializer.Serialize(args), null);

        public static RemoteResponsesAction Text(string text) =>
            new(false, null, null, text);
    }

    private sealed class RemoteOpenAiResponsesLoopback
    {
        private readonly Lock _gate = new();
        private readonly Queue<Func<RecordedRequest, int, RemoteResponsesAction>> _steps = new();
        private int _turn;

        public RemoteOpenAiResponsesLoopback(LoopbackOpenAiServer server)
        {
            server.ConfigureCustomResponder(HandleRequest);
        }

        public void EnqueueToolCall(string toolName, object arguments) =>
            EnqueueDynamic((_, _) => RemoteResponsesAction.Tool(toolName, arguments));

        public void EnqueueTextReply(string reply) =>
            EnqueueDynamic((_, _) => RemoteResponsesAction.Text(reply));

        public void EnqueueDynamic(Func<RecordedRequest, int, RemoteResponsesAction> step)
        {
            lock (_gate)
            {
                _steps.Enqueue(step);
            }
        }

        private LoopbackRawResponse? HandleRequest(RecordedRequest req)
        {
            int q = req.Path.IndexOf('?');
            string clean = q >= 0 ? req.Path[..q] : req.Path;

            if (req.Method == "GET" && clean.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                string models = JsonSerializer.Serialize(new
                {
                    @object = "list",
                    data = new object[]
                    {
                        new { id = "gpt-4.1", @object = "model", capabilities = new { text = true, streaming = true, tools = true } }
                    }
                });
                return new LoopbackRawResponse(200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(models));
            }

            if (req.Method != "POST")
                return null;

            Func<RecordedRequest, int, RemoteResponsesAction> fn;
            int turn;
            lock (_gate)
            {
                _turn++;
                turn = _turn;
                fn = _steps.Count > 0 ? _steps.Dequeue() : static (_, _) => RemoteResponsesAction.Text("Completed.");
            }

            var act = fn(req, turn);
            var sb = new StringBuilder();
            if (act.IsTool)
            {
                string callId = $"call_m10_{turn}";
                string itemId = $"fc_m10_{turn}";
                string name = act.ToolName ?? "read_file";
                string args = act.ArgsJson ?? "{}";

                string added = JsonSerializer.Serialize(new
                {
                    type = "response.output_item.added",
                    output_index = 0,
                    item = new { id = itemId, type = "function_call", call_id = callId, name, arguments = "" }
                });
                string delta = JsonSerializer.Serialize(new
                {
                    type = "response.function_call_arguments.delta",
                    item_id = itemId,
                    output_index = 0,
                    delta = args
                });
                string done = JsonSerializer.Serialize(new
                {
                    type = "response.function_call_arguments.done",
                    item_id = itemId,
                    output_index = 0,
                    arguments = args
                });
                string completed = JsonSerializer.Serialize(new
                {
                    type = "response.completed",
                    response = new
                    {
                        id = $"resp_m10_{turn}",
                        status = "completed",
                        output = new object[]
                        {
                            new { type = "function_call", id = itemId, call_id = callId, name, arguments = args }
                        },
                        usage = new { input_tokens = 32, output_tokens = 16, total_tokens = 48 }
                    }
                });

                sb.Append(CultureInfo.InvariantCulture, $"event: response.output_item.added\ndata: {added}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.function_call_arguments.delta\ndata: {delta}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.function_call_arguments.done\ndata: {done}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.completed\ndata: {completed}\n\n");
                sb.Append("data: [DONE]\n\n");
            }
            else
            {
                string text = act.ReplyText ?? "Completed.";
                string delta = JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = text });
                string completed = JsonSerializer.Serialize(new
                {
                    type = "response.completed",
                    response = new
                    {
                        id = $"resp_m10_{turn}",
                        status = "completed",
                        output = new object[]
                        {
                            new
                            {
                                type = "message",
                                role = "assistant",
                                content = new object[] { new { type = "output_text", text } }
                            }
                        },
                        usage = new { input_tokens = 24, output_tokens = 12, total_tokens = 36 }
                    }
                });
                sb.Append(CultureInfo.InvariantCulture, $"event: response.output_text.delta\ndata: {delta}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.completed\ndata: {completed}\n\n");
                sb.Append("data: [DONE]\n\n");
            }

            return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(sb.ToString()));
        }
    }
}
