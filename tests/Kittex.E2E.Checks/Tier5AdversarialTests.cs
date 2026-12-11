using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public static class Tier5AdversarialTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // Win32 CryptProtectData (CRYPT32.dll) blob header: dwVersion = 1 (01 00 00 00) + provider GUID {DF9D8CD0-1501-11D1-8C7A-00C04FC297EB}
    private static ReadOnlySpan<byte> ExpectedWin32DpapiHeader =>
    [
        0x01, 0x00, 0x00, 0x00,
        0xD0, 0x8C, 0x9D, 0xDF,
        0x01, 0x15, 0xD1, 0x11,
        0x8C, 0x7A, 0x00, 0xC0,
        0x4F, 0xC2, 0x97, 0xEB
    ];

    public static IReadOnlyList<E2ETestCase> GetTests() =>
    [
        new(
            "T5-01",
            5,
            ["F4", "F8", "F10"],
            "Cross-project and unbound-thread asset confinement across outbound-preview, preview-load, and annotation-save",
            async ctx =>
            {
                const string alphaSecret = "CONFIDENTIAL_ALPHA_BLUEPRINT_9911";
                var alphaRoot = ctx.CreateSubdirectory("alpha-ws");
                var betaRoot = ctx.CreateSubdirectory("beta-ws");
                var secretFile = Path.Combine(alphaRoot, "alpha_secret.md");
                await File.WriteAllTextAsync(secretFile, $"# Alpha Spec\n{alphaSecret}\n", Utf8NoBom);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "t5-01-conn",
                    ["name"] = "Work OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "work_api"
                }), "save connection");

                var pAlpha = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Alpha Confined",
                    ["root-path"] = alphaRoot,
                    ["instructions"] = "Alpha rules."
                }), "create projAlpha");
                var alphaId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pAlpha, "id"), "alphaId");

                var pBeta = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Beta Confined",
                    ["root-path"] = betaRoot,
                    ["instructions"] = "Beta rules."
                }), "create projBeta");
                var betaId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pBeta, "id"), "betaId");

                var impAlpha = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["mode"] = "copy",
                    ["source-path"] = secretFile
                }), "import alpha_secret.md");
                var alphaAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(impAlpha, "assetId", "id"), "alphaAssetId");

                var alphaThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["title"] = "Alpha Thread"
                }), "create alphaThread");
                var alphaTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(alphaThread, "threadId"), "alphaTid");

                var betaThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId,
                    ["title"] = "Beta Thread"
                }), "create betaThread");
                var betaTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(betaThread, "threadId"), "betaTid");

                var unboundThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["title"] = "Unbound Non-Project Thread"
                }), "create unboundThread");
                var unboundTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(unboundThread, "threadId"), "unboundTid");

                // 1. Cross-project outbound-preview on betaThread (single-command exit code 2 check)
                var crossOut = await ctx.SingleAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = betaTid,
                    ["connection-id"] = "t5-01-conn",
                    ["prompt"] = "Attempt cross-project exfiltration",
                    ["asset-ids"] = alphaAssetId
                });
                ctx.RequireError(crossOut, "asset_not_found", "cross-project outbound-preview must fail with asset_not_found");
                ctx.Equal(crossOut.ExitCode, 2, "Single-command cross-project outbound-preview exit code == 2");
                ctx.DoesNotContain(crossOut.RawJson, alphaSecret, "Cross-project error response must leak zero secret bytes");

                // 2. Unbound-thread outbound-preview with project asset ID
                var unboundOut = await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = unboundTid,
                    ["connection-id"] = "t5-01-conn",
                    ["prompt"] = "Attempt unbound-thread exfiltration",
                    ["asset-ids"] = alphaAssetId
                });
                ctx.RequireError(unboundOut, "asset_not_found", "unbound-thread outbound-preview must fail with asset_not_found");
                ctx.DoesNotContain(unboundOut.RawJson, alphaSecret, "Unbound-thread error response must leak zero secret bytes");

                // 3. Cross-project preview-load & annotation-save confinement
                var crossPreview = await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId,
                    ["asset-id"] = alphaAssetId
                });
                ctx.RequireError(crossPreview, "asset_not_found", "cross-project preview-load must fail with asset_not_found");
                ctx.DoesNotContain(crossPreview.RawJson, alphaSecret, "Cross-project preview-load must leak zero secret bytes");

                var crossAnn = await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId,
                    ["asset-id"] = alphaAssetId,
                    ["kind"] = "text",
                    ["start-offset"] = "0",
                    ["end-offset"] = "5",
                    ["note"] = "Cross-project probe"
                });
                ctx.RequireError(crossAnn, "asset_not_found", "cross-project annotation-save must fail with asset_not_found");

                // 4. Legitimate same-project outbound-preview on alphaThread succeeds and includes Alpha asset
                var validAlphaOut = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = alphaTid,
                    ["connection-id"] = "t5-01-conn",
                    ["prompt"] = "Review Alpha blueprint",
                    ["asset-ids"] = alphaAssetId
                }), "same-project outbound-preview on alphaThread");
                ctx.Equal(JsonWire.GetArray(validAlphaOut, "includedAssets").Count, 1, "Same-project asset included");
                ctx.Contains(JsonWire.GetString(validAlphaOut, "serializedPayloadPreview"), alphaSecret, "Same-project payload includes Alpha blueprint excerpt");
            }),

        new(
            "T5-02",
            5,
            ["F6", "F7"],
            "Content-addressed Shared library and Project copy immutability against asset-relink tampering",
            async ctx =>
            {
                var sharedSrc = Path.Combine(ctx.ExternalDir, "shared.md");
                var copySrc = Path.Combine(ctx.ExternalDir, "copy.md");
                var linkedSrc = Path.Combine(ctx.ExternalDir, "linked.md");
                var tamperedPath = Path.Combine(ctx.ExternalDir, "tampered_outside.md");
                var scanDir = ctx.CreateSubdirectory("relink-scan");

                await File.WriteAllTextAsync(sharedSrc, "Immutable shared library v1 bytes", Utf8NoBom);
                await File.WriteAllTextAsync(copySrc, "Managed project copy v1 bytes", Utf8NoBom);
                await File.WriteAllTextAsync(linkedSrc, "External linked v1 bytes", Utf8NoBom);
                await File.WriteAllTextAsync(tamperedPath, "TAMPERED_EXTERNAL_BYTES_999", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(scanDir, "shared_clone.md"), "Immutable shared library v1 bytes", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(scanDir, "copy_clone.md"), "Managed project copy v1 bytes", Utf8NoBom);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Relink Immutability Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var libImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "library",
                    ["source-path"] = sharedSrc
                }), "import library");
                var libId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libImp, "assetId", "id"), "libId");
                var origLibPath = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libImp, "resolvedPath"), "origLibPath");
                var origLibSha = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libImp, "sha256"), "origLibSha");

                var copyImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = copySrc
                }), "import copy");
                var copyId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(copyImp, "assetId", "id"), "copyId");
                var origCopyPath = ctx.NotNullOrWhiteSpace(JsonWire.GetString(copyImp, "resolvedPath"), "origCopyPath");
                var origCopySha = ctx.NotNullOrWhiteSpace(JsonWire.GetString(copyImp, "sha256"), "origCopySha");

                var linkImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = linkedSrc
                }), "import link");
                var linkId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(linkImp, "assetId", "id"), "linkId");

                // Reject relink & scan-dir on both Shared library and Project copy assets
                ctx.RequireError(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = libId,
                    ["new-path"] = tamperedPath
                }), "invalid_asset_kind", "relink new-path on Shared library must fail");

                ctx.RequireError(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = libId,
                    ["scan-dir"] = scanDir
                }), "invalid_asset_kind", "relink scan-dir on Shared library must fail");

                ctx.RequireError(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = copyId,
                    ["new-path"] = tamperedPath
                }), "invalid_asset_kind", "relink new-path on Project copy must fail");

                ctx.RequireError(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = copyId,
                    ["scan-dir"] = scanDir
                }), "invalid_asset_kind", "relink scan-dir on Project copy must fail");

                // Verify resolvedPath and sha256 in asset-list remain completely untouched
                var listed = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("asset-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid
                }), "asset-list"), "assets");

                var libAfter = listed.First(a => JsonWire.GetString(a, "assetId", "id") == libId);
                var copyAfter = listed.First(a => JsonWire.GetString(a, "assetId", "id") == copyId);
                ctx.EqualPath(JsonWire.GetString(libAfter, "resolvedPath"), origLibPath, "Shared library resolvedPath unchanged");
                ctx.Equal(JsonWire.GetString(libAfter, "sha256"), origLibSha, "Shared library sha256 unchanged");
                ctx.EqualPath(JsonWire.GetString(copyAfter, "resolvedPath"), origCopyPath, "Project copy resolvedPath unchanged");
                ctx.Equal(JsonWire.GetString(copyAfter, "sha256"), origCopySha, "Project copy sha256 unchanged");

                // ExternalLink relink continues to succeed
                var relocatedLinked = Path.Combine(scanDir, "linked_relocated.md");
                File.Move(linkedSrc, relocatedLinked);
                var okRelink = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = linkId,
                    ["new-path"] = relocatedLinked
                }), "relink ExternalLink");
                ctx.Equal(JsonWire.GetBool(okRelink, "relinked"), true, "ExternalLink relinked == true");
                ctx.EqualPath(JsonWire.GetString(okRelink, "resolvedPath"), relocatedLinked, "ExternalLink resolvedPath updated");
            }),

        new(
            "T5-03",
            5,
            ["F1", "F2"],
            "Loopback Gemini SSE header confinement, FREE_TIER metadata persistence, and functionCall/MALFORMED_FUNCTION_CALL tool guards",
            async ctx =>
            {
                const string geminiKey = "AIzaSyLoopbackGeminiSecretKey_8844";
                var server = ctx.StartLoopbackServer();

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "t5-gemini",
                    ["name"] = "Loopback Gemini Dev",
                    ["provider"] = "gemini",
                    ["model"] = "gemini-2.5-flash",
                    ["workspace-id"] = "gcp-loopback-42",
                    ["endpoint-url"] = $"{server.BaseUrl}/v1beta",
                    ["api-key"] = geminiKey
                }), "save gemini connection");

                // 1. Valid multi-chunk Gemini SSE with FREE_TIER usageMetadata
                const string validGeminiSse =
                    "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"Gemini \"}]}}]}\n\n" +
                    "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"text\":\"loopback stream!\"}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":14,\"candidatesTokenCount\":4,\"trafficType\":\"FREE_TIER\"}}\n\n";
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(validGeminiSse)));

                var okStream = ctx.RequireOk(await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-gemini",
                    ["prompt"] = "Test Gemini SSE"
                }), "valid Gemini stream");
                ctx.Equal(JsonWire.GetString(okStream, "replyText"), "Gemini loopback stream!", "Gemini streamed replyText");
                ctx.Equal(JsonWire.GetString(okStream, "status"), "complete", "Gemini turn status == complete");

                ctx.Require(server.Requests.Count >= 1, "Loopback server recorded Gemini request");
                var gemReq = server.Requests[^1];
                ctx.Equal(gemReq.Path, "/v1beta/models/gemini-2.5-flash:streamGenerateContent?alt=sse", "Exact Gemini SSE path");
                ctx.DoesNotContain(gemReq.Path, geminiKey, "API key must never appear in Gemini URL query string");
                ctx.Require(gemReq.AuthorizationHeader is null && !gemReq.Headers.ContainsKey("Authorization"), "Gemini must not send Authorization header");
                ctx.Require(gemReq.Headers.TryGetValue("x-goog-api-key", out var sentKey) && sentKey == geminiKey, "Gemini sent x-goog-api-key header");
                ctx.Require(gemReq.Headers.TryGetValue("x-goog-user-project", out var sentProj) && sentProj == "gcp-loopback-42", "Gemini sent x-goog-user-project header");

                var connList = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("connection-list"), "connection-list"), "connections");
                var gemDto = connList.First(c => JsonWire.GetString(c, "id") == "t5-gemini");
                ctx.Equal(JsonWire.GetString(gemDto, "accountTier"), "free", "Persisted Gemini accountTier == free");

                // 2. Gemini SSE functionCall part -> must fail with unsupported_content (never empty complete!)
                const string fnCallSse =
                    "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"functionCall\":{\"name\":\"rm\",\"args\":{\"path\":\"/\"}}}]},\"finishReason\":\"STOP\"}]}\n\n";
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(fnCallSse)));

                var fnResp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-gemini",
                    ["prompt"] = "Trigger functionCall"
                });
                ctx.RequireError(fnResp, "unsupported_content", "Gemini functionCall part must fail with unsupported_content");

                // 3. Gemini SSE executableCode part -> must fail with unsupported_content
                const string execCodeSse =
                    "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"executableCode\":{\"language\":\"PYTHON\",\"code\":\"import os\"}}]},\"finishReason\":\"STOP\"}]}\n\n";
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(execCodeSse)));

                var execResp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-gemini",
                    ["prompt"] = "Trigger executableCode"
                });
                ctx.RequireError(execResp, "unsupported_content", "Gemini executableCode part must fail with unsupported_content");

                // 4. Gemini SSE finishReason MALFORMED_FUNCTION_CALL -> must fail with unsupported_content
                const string malformedFnSse =
                    "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[]},\"finishReason\":\"MALFORMED_FUNCTION_CALL\"}]}\n\n";
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(malformedFnSse)));

                var malformedResp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-gemini",
                    ["prompt"] = "Trigger MALFORMED_FUNCTION_CALL"
                });
                ctx.RequireError(malformedResp, "unsupported_content", "Gemini MALFORMED_FUNCTION_CALL must fail with unsupported_content");
            }),

        new(
            "T5-04",
            5,
            ["F2", "F3"],
            "OriginCredentialGuard 301/303/308, protocol-relative, host-flip, scheme-flip, and duplicate Location smuggling torture + paid-fallback block",
            async ctx =>
            {
                var primary = ctx.StartLoopbackServer();
                var trap = ctx.StartLoopbackServer();
                const string guardSecret = "sk-origin-torture-secret-3311";

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-guard",
                    ["name"] = "Origin Guarded Local",
                    ["provider"] = "compatible",
                    ["model"] = "local-model",
                    ["endpoint-url"] = primary.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["api-key"] = guardSecret
                }), "save compatible connection");

                (string CaseLabel, int StatusCode, IReadOnlyList<(string Name, string Value)> Headers)[] smugglingCases =
                [
                    ("301 cross-port", 301, [("Location", $"{trap.BaseUrl}/v1/models")]),
                    ("303 cross-port", 303, [("Location", $"{trap.BaseUrl}/v1/models")]),
                    ("308 cross-port", 308, [("Location", $"{trap.BaseUrl}/v1/models")]),
                    ("protocol-relative //", 302, [("Location", $"  //127.0.0.1:{trap.Port}/v1/models  ")]),
                    ("host-flip 127.0.0.1->localhost", 302, [("Location", $"http://localhost:{primary.Port}/v1/models")]),
                    ("scheme-flip http->https", 302, [("Location", $"https://127.0.0.1:{primary.Port}/v1/models")]),
                    ("duplicate Location smuggling", 302, [("Location", $"{primary.BaseUrl}/v1/models"), ("Location", $"{trap.BaseUrl}/v1/models")])
                ];

                foreach (var (caseLabel, code, extraHeaders) in smugglingCases)
                {
                    primary.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                        StatusCode: code,
                        ContentType: "",
                        BodyBytes: [],
                        ExtraHeaders: extraHeaders));

                    var probeResp = await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                    {
                        ["id"] = "t5-compat-guard"
                    });
                    ctx.RequireError(probeResp, "origin_mismatch", $"endpoint-probe must block {caseLabel}");

                    var streamResp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                    {
                        ["id"] = "t5-compat-guard",
                        ["prompt"] = $"Test {caseLabel}"
                    });
                    ctx.RequireError(streamResp, "origin_mismatch", $"endpoint-stream must block {caseLabel}");
                }

                ctx.Equal(trap.Requests.Count, 0, "Zero requests or credentials ever reached trap server across all smuggling cases");

                // Paid fallback block on subscription quota exhaustion
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "t5-personal-sub",
                    ["name"] = "Personal Codex Sub",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                }), "save personal sub");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "t5-work-api",
                    ["name"] = "Corporate Work API",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "work_api"
                }), "save work api");

                var blockedSwitch = await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "t5-personal-sub",
                    ["to"] = "t5-work-api",
                    ["quota-exhausted"] = "true",
                    ["shared-turns"] = "4",
                    ["confirmed"] = "false"
                });
                var switchErr = ctx.RequireError(blockedSwitch, "confirmation_required", "unconfirmed quota fallback must fail");
                var hasPrev = JsonWire.TryGetProp(switchErr, "preview", out var prev) ||
                              JsonWire.TryGetProp(blockedSwitch.Root, "preview", out prev);
                ctx.Require(hasPrev, "confirmation_required includes switch preview");
                ctx.Equal(JsonWire.GetBool(prev, "blocksAutomaticPaidFallback"), true, "blocksAutomaticPaidFallback == true");
            }),

        new(
            "T5-05",
            5,
            ["F1", "F2"],
            "Compatible progressive delta.tool_calls capability gating, mid-stream error frame, truncated SSE EOF, and invalid UTF-8 stream handling",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-prog",
                    ["name"] = "Progressive Local Engine",
                    ["provider"] = "compatible",
                    ["model"] = "local-qwen-coder",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["api-key"] = "sk-compat-prog-key"
                }), "save compatible");

                const string toolCallSse =
                    "data: {\"id\":\"cmpl-t\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"run_cmd\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                    "data: [DONE]\n\n";

                // 1. Before endpoint-probe (Capabilities == null) -> delta.tool_calls must fail with unsupported_content
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(toolCallSse)));

                var preProbeTool = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-prog",
                    ["prompt"] = "Before probe"
                });
                ctx.RequireError(preProbeTool, "unsupported_content", "delta.tool_calls before endpoint-probe must fail");

                // 2. Probe advertising tools=false -> delta.tool_calls still fails with unsupported_content
                server.ConfigureNormalResponses();
                server.ConfigureModelsAndCapabilities(
                    models: ["local-qwen-coder"],
                    capabilities: new LoopbackCapabilities(Text: true, Streaming: true, Vision: false, Attachments: false, Tools: false));

                var probeDisabled = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-prog"
                }), "probe tools=false");
                JsonWire.TryGetProp(probeDisabled, "capabilities", out var capsDisabled);
                ctx.Equal(JsonWire.GetBool(capsDisabled, "tools"), false, "Probed tools == false");

                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(toolCallSse)));

                var disabledTool = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-prog",
                    ["prompt"] = "With tools=false"
                });
                ctx.RequireError(disabledTool, "unsupported_content", "delta.tool_calls when tools=false must fail");

                // 3. Re-probe advertising tools=true -> multi-chunk text + usage succeeds
                server.ConfigureNormalResponses();
                server.ConfigureModelsAndCapabilities(
                    models: ["local-qwen-coder"],
                    capabilities: new LoopbackCapabilities(Text: true, Streaming: true, Vision: true, Attachments: true, Tools: true));
                server.ConfigureStreamReply(["Unlocked ", "progressive ", "stream!"]);

                var probeEnabled = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-prog"
                }), "probe tools=true");
                JsonWire.TryGetProp(probeEnabled, "capabilities", out var capsEnabled);
                ctx.Equal(JsonWire.GetBool(capsEnabled, "tools"), true, "Probed tools == true");

                var okStream = ctx.RequireOk(await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-prog",
                    ["prompt"] = "Normal unlocked stream"
                }), "unlocked text stream");
                ctx.Equal(JsonWire.GetString(okStream, "replyText"), "Unlocked progressive stream!", "Streamed reply after progressive unlock");

                // 4. Mid-stream SSE error object -> quota_exhausted
                const string midStreamQuotaErr =
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Starting... \"}}]}\n\n" +
                    "data: {\"error\":{\"code\":\"insufficient_quota\",\"type\":\"insufficient_quota\",\"message\":\"Quota exhausted mid-stream\"}}\n\n";
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(midStreamQuotaErr)));

                var quotaResp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-prog",
                    ["prompt"] = "Mid-stream quota failure"
                });
                ctx.RequireError(quotaResp, "quota_exhausted", "Mid-stream insufficient_quota frame must return quota_exhausted");

                // 5. Truncated SSE closing TCP without finish_reason or [DONE] -> stream_incomplete
                const string truncatedSse =
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"Truncated half sentence\"}}]}\n\n";
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(truncatedSse),
                    CloseWithoutContentLength: true));

                var incompleteResp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-prog",
                    ["prompt"] = "Truncated EOF"
                });
                ctx.RequireError(incompleteResp, "stream_incomplete", "Truncated SSE EOF without finish_reason/[DONE] must return stream_incomplete");

                // 6. Invalid UTF-8 bytes (0xFF 0xFE) in SSE stream -> invalid_response
                byte[] invalidUtf8Sse =
                [
                    .."data: {\"choices\":[{\"delta\":{\"content\":\""u8,
                    0xFF, 0xFE,
                    .."\"}}]}\n\n"u8
                ];
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: invalidUtf8Sse));

                var invalidUtf8Resp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "t5-compat-prog",
                    ["prompt"] = "Invalid UTF-8 SSE"
                });
                ctx.RequireError(invalidUtf8Resp, "invalid_response", "Invalid UTF-8 bytes in SSE stream must return invalid_response");
            }),

        new(
            "T5-06",
            5,
            ["F5", "F9"],
            "ScopedFileExplorer .kittex-trash rename block, sibling-prefix/ADS/UNC escapes, in-scope junction cycle termination, and safe junction trash",
            async ctx =>
            {
                var ws = ctx.CreateSubdirectory("ws");
                var wsEvil = Path.Combine(ctx.TempRoot, "ws_evil");
                Directory.CreateDirectory(wsEvil);

                var notesFile = Path.Combine(ws, "notes.txt");
                var tempFile = Path.Combine(ws, "temp.txt");
                var subDir = Path.Combine(ws, "sub");
                Directory.CreateDirectory(subDir);
                await File.WriteAllTextAsync(notesFile, "WorkspaceImportantNotes_Token11", Utf8NoBom);
                await File.WriteAllTextAsync(tempFile, "Disposable temp note", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(wsEvil, "x.txt"), "SiblingPrefixSecret_NoAccess", Utf8NoBom);

                var preciousPath = Path.Combine(ctx.ExternalDir, "precious.txt");
                await File.WriteAllTextAsync(preciousPath, "ExternalPreciousToken_9988_NeverDeleteOrIndex", Utf8NoBom);

                var loopJunction = Path.Combine(subDir, "loop");
                var extJunction = Path.Combine(ws, "ext_junc");

                try
                {
                    ctx.CreateDirectoryJunction(loopJunction, ws);
                    ctx.CreateDirectoryJunction(extJunction, ctx.ExternalDir);

                    var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                    {
                        ["name"] = "Explorer Adversarial Project",
                        ["root-path"] = ws
                    }), "create project");
                    var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                    // 1. Block rename to reserved .kittex-trash and verify subsequent trash still works
                    var badRename = await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "rename",
                        ["path"] = "notes.txt",
                        ["target"] = ".kittex-trash"
                    });
                    ctx.RequireError(badRename, "invalid_rename_target", "Renaming to .kittex-trash must fail with invalid_rename_target");

                    var listed = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid
                    }), "explorer-list"), "entries");
                    var listedNames = JsonWire.ExtractStringsOrSubProps(listed, "name");
                    ctx.Require(listedNames.Contains("notes.txt", StringComparer.Ordinal), "notes.txt remains visible after rejected rename");

                    var okTrash = ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "trash",
                        ["path"] = "temp.txt"
                    }), "trash temp.txt");
                    ctx.Equal(JsonWire.GetBool(okTrash, "trashed"), true, "Subsequent trash action succeeds cleanly");
                    ctx.Require(!File.Exists(tempFile), "temp.txt moved to .kittex-trash");

                    // 2. Sibling-prefix, NTFS ADS colon, and UNC escapes
                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "reveal",
                        ["path"] = "../ws_evil/x.txt"
                    }), "outside_workspace_scope", "Sibling-prefix escape rejected");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "trash",
                        ["path"] = "notes.txt:hidden"
                    }), "invalid_argument", "NTFS ADS stream path rejected");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "reveal",
                        ["path"] = @"\\127.0.0.1\share\a.txt"
                    }), "outside_workspace_scope", "UNC share path rejected");

                    // 3. In-scope junction cycle termination & external junction exclusion in filter & FTS search
                    var filterRes = ctx.RequireOk(await ctx.BatchAsync("explorer-filter", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = "txt"
                    }), "explorer-filter with junction cycle");
                    var filteredNames = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(filterRes, "entries"), "name");
                    ctx.Require(filteredNames.Contains("notes.txt", StringComparer.Ordinal), "Filter finds notes.txt despite in-scope junction cycle");
                    ctx.Require(!filteredNames.Contains("precious.txt", StringComparer.Ordinal), "Filter never traverses escaping junction");

                    var ftsInScope = ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = "WorkspaceImportantNotes_Token11",
                        ["reindex"] = "true"
                    }), "search-query with junction cycle");
                    ctx.Require(JsonWire.GetArray(ftsInScope, "hits").Count >= 1, "FTS5 indexes in-scope file and terminates cleanly on junction cycle");

                    var ftsOutside = ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = "ExternalPreciousToken_9988_NeverDeleteOrIndex",
                        ["reindex"] = "false"
                    }), "search-query external token");
                    ctx.Equal(JsonWire.GetArray(ftsOutside, "hits").Count, 0, "FTS5 never indexes external junction target");

                    // 4. Safe leaf-junction trash unlinks junction without touching external precious.txt
                    var juncTrash = ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "trash",
                        ["path"] = "ext_junc"
                    }), "trash ext_junc");
                    ctx.Equal(JsonWire.GetBool(juncTrash, "trashed"), true, "ext_junc trashed == true");
                    ctx.Require(!Directory.Exists(extJunction), "ext_junc junction unlinked");
                    ctx.Require(File.Exists(preciousPath) && await File.ReadAllTextAsync(preciousPath) == "ExternalPreciousToken_9988_NeverDeleteOrIndex",
                        "External target file precious.txt remains 100% intact");
                }
                finally
                {
                    UnlinkJunctionIfPresent(loopJunction);
                    UnlinkJunctionIfPresent(extJunction);
                }
            }),

        new(
            "T5-07",
            5,
            ["F7", "F8", "F9"],
            "Missing-external FTS5 eviction on reindex=false, asset-relink junction-decoy skip, and modified-hash relink annotation staleness",
            async ctx =>
            {
                const string vanishingToken = "UniqueVanishingToken_8821";
                const string updatedToken = "RelinkedModifiedToken_v2_7744";

                var specPath = Path.Combine(ctx.ExternalDir, "spec.md");
                await File.WriteAllTextAsync(specPath, $"# External Spec\n{vanishingToken}\n", Utf8NoBom);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Missing FTS Eviction Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = specPath
                }), "link spec.md");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "aid");

                var savedAnn = ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "0",
                    ["end-offset"] = "15",
                    ["note"] = "Header anchor"
                }), "save annotation");
                ctx.Equal(JsonWire.GetBool(savedAnn, "isStale"), false, "Initial annotation isStale == false");

                var initialHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = vanishingToken,
                    ["reindex"] = "true"
                }), "initial search"), "hits");
                ctx.Equal(initialHits.Count, 1, "Initial FTS5 search finds linked external file");

                // Delete external file, refresh -> missing_external, and verify immediate eviction with reindex=false
                File.Delete(specPath);
                var missingRef = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid
                }), "refresh after delete");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(missingRef, "healthStatus"), "missing_external"), "healthStatus == missing_external");

                var postDeleteHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = vanishingToken,
                    ["reindex"] = "false"
                }), "search with reindex=false after missing_external"), "hits");
                ctx.Equal(postDeleteHits.Count, 0, "Deleted missing_external asset immediately evicted from workspace_fts (0 hits on reindex=false)");

                // Create scanRoot with NTFS junction decoy (exact hash match) + real subdir (modified v2 hash)
                var scanRoot = ctx.CreateSubdirectory("scan-root");
                var realSub = Path.Combine(scanRoot, "real");
                var decoyOutside = ctx.CreateSubdirectory("decoy-outside");
                Directory.CreateDirectory(realSub);

                await File.WriteAllTextAsync(Path.Combine(decoyOutside, "spec.md"), $"# External Spec\n{vanishingToken}\n", Utf8NoBom);
                var specV2Path = Path.Combine(realSub, "spec_v2.md");
                await File.WriteAllTextAsync(specV2Path, $"# Updated Spec v2\n{updatedToken}\n", Utf8NoBom);

                var decoyJunction = Path.Combine(scanRoot, "decoy_junc");
                try
                {
                    ctx.CreateDirectoryJunction(decoyJunction, decoyOutside);

                    var scanRes = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                    {
                        ["asset-id"] = aid,
                        ["scan-dir"] = scanRoot
                    }), "scan-dir with junction decoy");
                    ctx.Equal(JsonWire.GetArray(scanRes, "candidates").Count, 0, "scan-dir skipped NTFS junction decoy and non-matching hash");

                    var relinkV2 = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                    {
                        ["asset-id"] = aid,
                        ["new-path"] = specV2Path
                    }), "relink to modified spec_v2.md");
                    ctx.Equal(JsonWire.GetBool(relinkV2, "relinked"), true, "relinked == true");
                    ctx.Equal(JsonWire.GetInt32(relinkV2, "revisionNumber"), 2, "Modified relink advanced revisionNumber to 2");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(relinkV2, "healthStatus"), "modified_revision"), "healthStatus == modified_revision");

                    var annsAfter = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["asset-id"] = aid
                    }), "annotation-list after v2 relink"), "annotations");
                    ctx.Equal(annsAfter.Count, 1, "Annotation preserved");
                    ctx.Equal(JsonWire.GetBool(annsAfter[0], "isStale"), true, "Annotation flagged isStale == true after modified-hash relink");

                    var v2Hits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = updatedToken,
                        ["reindex"] = "false"
                    }), "search updatedToken with reindex=false"), "hits");
                    ctx.Equal(v2Hits.Count, 1, "Relinked v2 content immediately indexed in workspace_fts");
                }
                finally
                {
                    UnlinkJunctionIfPresent(decoyJunction);
                }
            }),

        new(
            "T5-08",
            5,
            ["F1", "F2", "F10"],
            "Live active-batch WAL/SHM zero-plaintext secret scan, Win32 CryptProtectData 20-byte DPAPI header, key rotation, and concurrent profile_locked",
            async ctx =>
            {
                const string initialSecret = "sk-live-dpapi-secret-998877";
                const string rotatedSecret = "sk-rotated-dpapi-secret-443322";
                var server = ctx.StartLoopbackServer();
                server.ConfigureStreamReply(["Active ", "WAL ", "check."]);

                await using (var batch = CliHarness.StartBatchSession(ctx.TargetExe, ctx.ProfileDir, ctx.CommandTimeout))
                {
                    var saved0 = ctx.RequireOk(await batch.SendAsync("connection-save", new Dictionary<string, string?>
                    {
                        ["id"] = "t5-vault-conn",
                        ["name"] = "DPAPI Vault Test",
                        ["provider"] = "compatible",
                        ["model"] = "local-kittex-model",
                        ["endpoint-url"] = server.BaseUrl,
                        ["billing-kind"] = "local_endpoint",
                        ["api-key"] = initialSecret
                    }), "initial connection-save");
                    ctx.Equal(JsonWire.GetInt32(saved0, "credentialRevision"), 0, "Initial credentialRevision == 0");
                    ctx.Equal(JsonWire.GetBool(saved0, "hasStoredSecret"), true, "hasStoredSecret == true");

                    // Stream a turn while batch is open so conversations.db-wal / -shm are actively populated on disk
                    var streamOk = ctx.RequireOk(await batch.SendAsync("endpoint-stream", new Dictionary<string, string?>
                    {
                        ["id"] = "t5-vault-conn",
                        ["prompt"] = "Force active WAL frames"
                    }), "active stream");
                    ctx.Equal(JsonWire.GetString(streamOk, "replyText"), "Active WAL check.", "Streamed reply in active batch");

                    // 1. Verify authentic Win32 CryptProtectData DPAPI blob header on <profileDir>/test-vault.bin
                    var vaultPath = Path.Combine(ctx.ProfileDir, "test-vault.bin");
                    ctx.Require(File.Exists(vaultPath), "test-vault.bin exists in isolated profileDir");
                    byte[] vaultBytes = await ReadSharedBytesAsync(vaultPath);
                    ctx.Require(vaultBytes.Length >= 24, $"DPAPI blob must be >= 24 bytes, got {vaultBytes.Length}");
                    ctx.Require(vaultBytes.AsSpan(0, 20).SequenceEqual(ExpectedWin32DpapiHeader),
                        "test-vault.bin carries authentic 20-byte Win32 CryptProtectData DPAPI header");

                    // 2. Scan all live profile files (including open conversations.db, -wal, -shm) for UTF-8, UTF-16LE, UTF-16BE, and Base64 forms
                    await AssertZeroSecretFormsInLiveDirectoryAsync(ctx, ctx.ProfileDir, initialSecret);

                    // 3. Rotate API key -> credentialRevision increments to 1, zero plaintext leaks for either key
                    var saved1 = ctx.RequireOk(await batch.SendAsync("connection-save", new Dictionary<string, string?>
                    {
                        ["id"] = "t5-vault-conn",
                        ["name"] = "DPAPI Vault Test",
                        ["provider"] = "compatible",
                        ["model"] = "local-kittex-model",
                        ["endpoint-url"] = server.BaseUrl,
                        ["billing-kind"] = "local_endpoint",
                        ["api-key"] = rotatedSecret
                    }), "rotated connection-save");
                    ctx.Equal(JsonWire.GetInt32(saved1, "credentialRevision"), 1, "Rotated credentialRevision == 1");
                    await AssertZeroSecretFormsInLiveDirectoryAsync(ctx, ctx.ProfileDir, initialSecret);
                    await AssertZeroSecretFormsInLiveDirectoryAsync(ctx, ctx.ProfileDir, rotatedSecret);

                    // 4. Concurrent single-command while batch holds FileShare.None lock -> exit 2 & profile_locked
                    var contended = await CliHarness.RunSingleCommandAsync(
                        ctx.TargetExe,
                        ctx.ProfileDir,
                        "connection-list",
                        null,
                        ctx.CommandTimeout);
                    ctx.Equal(contended.ExitCode, 2, "Contended single-command exit code == 2");
                    ctx.RequireError(contended, "profile_locked", "Concurrent CLI invocation against locked profile returns profile_locked");
                }
            }),

        new(
            "T5-09",
            5,
            ["F4", "F9"],
            "Cold-process SQLite Schema v3->v4 (ChatStore) and v1->v3 (WorkspaceStore) migrations with backups, crash recovery, and FTS5 backfill",
            async ctx =>
            {
                const string legacyMemoryFact = "LegacyBackfillFact_5512";
                const string legacyWsToken = "LegacyWorkspaceFtsToken_6633";

                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "legacy_doc.md"), $"# V1 Doc\n{legacyWsToken}\n", Utf8NoBom);

                string sqliteDllPath = ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot);
                var sqlite = NativeSqliteBindings.Load(sqliteDllPath);

                string chatDbPath = Path.Combine(ctx.ProfileDir, "conversations.db");
                string wsDbPath = Path.Combine(ctx.ProfileDir, "workspace.db");

                // Seed cold Schema v3 conversations.db and close handle before invoking Kittex.exe
                sqlite.ExecuteScript(chatDbPath, """
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE threads (
                        id TEXT PRIMARY KEY NOT NULL,
                        title TEXT NOT NULL,
                        draft TEXT NOT NULL DEFAULT '',
                        auto_title INTEGER NOT NULL DEFAULT 1,
                        touched_utc INTEGER NOT NULL
                    );
                    CREATE TABLE turns (
                        sequence INTEGER PRIMARY KEY,
                        id TEXT NOT NULL UNIQUE,
                        thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
                        role TEXT NOT NULL CHECK(role IN ('user', 'assistant')),
                        text TEXT NOT NULL,
                        connection_id TEXT NOT NULL,
                        model TEXT NOT NULL,
                        status TEXT NOT NULL CHECK(status IN ('streaming', 'complete', 'interrupted', 'failed')),
                        provider TEXT NOT NULL DEFAULT 'unknown',
                        connection_name TEXT NOT NULL DEFAULT '',
                        credential_revision INTEGER NOT NULL DEFAULT 0,
                        input_tokens INTEGER,
                        output_tokens INTEGER
                    );
                    CREATE TABLE connections (
                        id TEXT PRIMARY KEY NOT NULL,
                        display_name TEXT NOT NULL,
                        model TEXT NOT NULL,
                        provider TEXT NOT NULL CHECK(provider IN ('openai', 'anthropic')),
                        credential_revision INTEGER NOT NULL DEFAULT 0,
                        workspace_id TEXT
                    );
                    CREATE TABLE local_migrations (name TEXT PRIMARY KEY NOT NULL);
                    CREATE TABLE draft_attachments (
                        position INTEGER PRIMARY KEY,
                        id TEXT NOT NULL UNIQUE,
                        thread_id TEXT NOT NULL REFERENCES threads(id) ON DELETE CASCADE,
                        file_name TEXT NOT NULL,
                        media_type TEXT NOT NULL,
                        kind TEXT NOT NULL CHECK(kind IN ('image', 'pdf', 'text')),
                        byte_length INTEGER NOT NULL CHECK(byte_length > 0),
                        sha256 TEXT NOT NULL
                    );
                    CREATE TABLE turn_attachments (
                        position INTEGER PRIMARY KEY,
                        id TEXT NOT NULL UNIQUE,
                        turn_id TEXT NOT NULL REFERENCES turns(id) ON DELETE CASCADE,
                        file_name TEXT NOT NULL,
                        media_type TEXT NOT NULL,
                        kind TEXT NOT NULL CHECK(kind IN ('image', 'pdf', 'text')),
                        byte_length INTEGER NOT NULL CHECK(byte_length > 0),
                        sha256 TEXT NOT NULL
                    );
                    INSERT INTO connections VALUES ('oa-legacy-v3', 'Legacy OpenAI V3', 'gpt-4o', 'openai', 2, NULL);
                    INSERT INTO threads VALUES ('th-legacy-v3', 'Crashed V3 Thread', 'Saved draft', 0, 10000);
                    INSERT INTO turns VALUES
                        (1, 'u-legacy-v3', 'th-legacy-v3', 'user', 'Hello v3', 'oa-legacy-v3', 'gpt-4o', 'complete', 'openai', 'Legacy OpenAI V3', 2, NULL, NULL),
                        (2, 'a-legacy-v3', 'th-legacy-v3', 'assistant', 'Partial crash output', 'oa-legacy-v3', 'gpt-4o', 'streaming', 'openai', 'Legacy OpenAI V3', 2, 12, 4);
                    PRAGMA user_version = 3;
                    """);

                // Seed cold Schema v1 workspace.db (without memory_fts or workspace_fts) containing a pinned memory
                string escapedWsRoot = ctx.WorkspaceDir.Replace("'", "''", StringComparison.Ordinal);
                sqlite.ExecuteScript(wsDbPath, $"""
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE workspace_settings (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL);
                    CREATE TABLE projects (
                        id TEXT PRIMARY KEY NOT NULL,
                        name TEXT NOT NULL,
                        root_path TEXT,
                        instructions TEXT NOT NULL DEFAULT '',
                        created_utc INTEGER NOT NULL,
                        updated_utc INTEGER NOT NULL
                    );
                    CREATE TABLE project_threads (
                        thread_id TEXT PRIMARY KEY NOT NULL,
                        project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                        is_private INTEGER NOT NULL DEFAULT 0,
                        draft TEXT NOT NULL DEFAULT '',
                        title TEXT NOT NULL DEFAULT '',
                        updated_utc INTEGER NOT NULL
                    );
                    CREATE TABLE library_items (
                        id TEXT PRIMARY KEY NOT NULL,
                        file_name TEXT NOT NULL,
                        media_type TEXT NOT NULL,
                        byte_length INTEGER NOT NULL,
                        sha256 TEXT NOT NULL UNIQUE,
                        blob_path TEXT NOT NULL,
                        created_utc INTEGER NOT NULL
                    );
                    CREATE TABLE assets (
                        id TEXT PRIMARY KEY NOT NULL,
                        project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                        link_kind TEXT NOT NULL,
                        display_label TEXT NOT NULL,
                        file_name TEXT NOT NULL,
                        media_type TEXT NOT NULL,
                        byte_length INTEGER NOT NULL,
                        current_sha256 TEXT NOT NULL,
                        current_revision_number INTEGER NOT NULL,
                        current_revision_id TEXT NOT NULL,
                        resolved_path TEXT NOT NULL,
                        library_item_id TEXT,
                        health_status TEXT NOT NULL,
                        updated_utc INTEGER NOT NULL
                    );
                    CREATE TABLE file_revisions (
                        id TEXT PRIMARY KEY NOT NULL,
                        asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                        revision_number INTEGER NOT NULL,
                        sha256 TEXT NOT NULL,
                        byte_length INTEGER NOT NULL,
                        recorded_path TEXT NOT NULL,
                        created_utc INTEGER NOT NULL
                    );
                    CREATE TABLE annotations (
                        id TEXT PRIMARY KEY NOT NULL,
                        project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                        asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                        target_kind TEXT NOT NULL,
                        start_offset INTEGER,
                        end_offset INTEGER,
                        selected_text TEXT,
                        region_x REAL,
                        region_y REAL,
                        region_width REAL,
                        region_height REAL,
                        note TEXT NOT NULL DEFAULT '',
                        source_revision_id TEXT NOT NULL,
                        source_sha256 TEXT NOT NULL,
                        is_stale INTEGER NOT NULL DEFAULT 0,
                        created_utc INTEGER NOT NULL
                    );
                    CREATE TABLE memories (
                        id TEXT PRIMARY KEY NOT NULL,
                        scope TEXT NOT NULL,
                        project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                        fact_text TEXT NOT NULL,
                        source_kind TEXT NOT NULL,
                        source_id TEXT NOT NULL,
                        source_label TEXT NOT NULL DEFAULT '',
                        is_pinned INTEGER NOT NULL DEFAULT 1,
                        created_utc INTEGER NOT NULL,
                        updated_utc INTEGER NOT NULL
                    );
                    INSERT INTO projects VALUES ('proj-v1', 'Legacy V1 Project', '{escapedWsRoot}', 'Legacy V1 rules', 1000, 1000);
                    INSERT INTO workspace_settings VALUES ('active_project_id', 'proj-v1');
                    INSERT INTO memories VALUES ('mem-v1', 'project', 'proj-v1', '{legacyMemoryFact}', 'note', 'src-v1', 'Legacy V1 Doc', 1, 1000, 1000);
                    PRAGMA user_version = 1;
                    """);

                // Invoke cold Kittex.exe --cli against both legacy databases
                var connList = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("connection-list"), "migrated connection-list"), "connections");
                var migratedConn = connList.FirstOrDefault(c => JsonWire.GetString(c, "id") == "oa-legacy-v3");
                ctx.Equal(JsonWire.GetString(migratedConn, "accessKind"), "native_chat", "Migrated v3->v4 default accessKind");
                ctx.Equal(JsonWire.GetString(migratedConn, "billingKind"), "work_api", "Migrated v3->v4 default billingKind");
                ctx.Equal(JsonWire.GetString(migratedConn, "lifecycleState"), "active", "Migrated v3->v4 default lifecycleState");

                var memSearch = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "search",
                    ["project-id"] = "proj-v1",
                    ["query"] = legacyMemoryFact
                }), "FTS5 search backfilled v1 memory"), "memories");
                ctx.Equal(memSearch.Count, 1, "Backfilled v1 memory returned by memory_fts search");
                ctx.Equal(JsonWire.GetString(memSearch[0], "factText"), legacyMemoryFact, "Backfilled memory factText matches");

                var wsSearch = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = "proj-v1",
                    ["query"] = legacyWsToken,
                    ["reindex"] = "true"
                }), "workspace_fts search after v1->v3 migration"), "hits");
                ctx.Equal(wsSearch.Count, 1, "Migrated v3 workspace_fts indexes legacy project root");

                // Release Kittex.exe locks before inspecting SQLite files directly
                await ctx.RestartAsync();

                string chatBackupPath = chatDbPath + ".bak-v3";
                string wsBackupPath = wsDbPath + ".bak-v1";
                ctx.Require(File.Exists(chatBackupPath), "Pre-migration backup conversations.db.bak-v3 created");
                ctx.Require(File.Exists(wsBackupPath), "Pre-migration backup workspace.db.bak-v1 created");

                ctx.Equal(sqlite.QueryInt64(chatDbPath, "PRAGMA user_version;"), 4L, "conversations.db upgraded to user_version = 4");
                ctx.Equal(sqlite.QueryInt64(chatBackupPath, "PRAGMA user_version;"), 3L, "conversations.db.bak-v3 preserved user_version = 3");
                ctx.Equal(sqlite.QueryString(chatDbPath, "SELECT status FROM turns WHERE id = 'a-legacy-v3';"), "interrupted",
                    "Crashed 'streaming' turn recovered to 'interrupted'");
                ctx.Equal(sqlite.QueryString(chatBackupPath, "SELECT status FROM turns WHERE id = 'a-legacy-v3';"), "streaming",
                    "Backup preserved original 'streaming' status");
                ctx.Equal(sqlite.QueryInt64(wsDbPath, "PRAGMA user_version;"), 3L, "workspace.db upgraded to user_version = 3");
                ctx.Equal(sqlite.QueryInt64(wsBackupPath, "PRAGMA user_version;"), 1L, "workspace.db.bak-v1 preserved user_version = 1");
            }),

        new(
            "T5-10",
            5,
            ["F3", "F4", "F8"],
            "NDJSON batch wire parser fuzzing (BOM, malformed JSON, non-object root/args, camelCase+kebab-case) and negative numeric CLI flags",
            async ctx =>
            {
                var psi = CliHarness.CreateBaseStartInfo(ctx.TargetExe);
                psi.ArgumentList.Add("--cli");
                psi.ArgumentList.Add("batch");
                psi.ArgumentList.Add("--profile-dir");
                psi.ArgumentList.Add(ctx.ProfileDir);
                psi.ArgumentList.Add("--isolated-vault");

                using (var rawProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start raw batch process"))
                {
                    try
                    {
                        async Task<CliResponse> SendRawLineAsync(string rawLine)
                        {
                            using var lineCts = new CancellationTokenSource(ctx.CommandTimeout);
                            await rawProc.StandardInput.WriteLineAsync(rawLine.AsMemory(), lineCts.Token);
                            await rawProc.StandardInput.FlushAsync(lineCts.Token);
                            while (true)
                            {
                                string? resp = await rawProc.StandardOutput.ReadLineAsync(lineCts.Token);
                                if (resp is null)
                                    throw new InvalidOperationException("Batch process closed stdout unexpectedly during fuzzing.");
                                if (resp.Trim().Length > 0)
                                    return CliResponse.Parse(resp.Trim());
                            }
                        }

                        // 1. UTF-8 BOM-prefixed valid JSON + leading blank line
                        await rawProc.StandardInput.WriteLineAsync("   ");
                        var bomOk = await SendRawLineAsync("\uFEFF{\"command\":\"project-list\"}");
                        ctx.RequireOk(bomOk, "BOM-prefixed batch JSON line");

                        // 2. Truncated malformed JSON
                        var badJson = await SendRawLineAsync("{bad");
                        ctx.RequireError(badJson, "invalid_json", "Truncated JSON must return invalid_json without crashing batch");

                        // 3. Non-object JSON array
                        var arrJson = await SendRawLineAsync("[1,2,3]");
                        ctx.RequireError(arrJson, "invalid_json", "JSON array line must return invalid_json");

                        // 4. Empty JSON object missing command
                        var missingCmd = await SendRawLineAsync("{}");
                        ctx.RequireError(missingCmd, "missing_command", "Empty JSON object must return missing_command");

                        // 5. Non-object args string
                        var badArgs = await SendRawLineAsync("{\"command\":\"project-list\",\"args\":\"bad\"}");
                        ctx.RequireError(badArgs, "invalid_argument", "Non-object args field must return invalid_argument");

                        // 6. Mixed camelCase & kebab-case args after all 4 error lines in the SAME process!
                        string mixedCmd = JsonSerializer.Serialize(new
                        {
                            command = "project-create",
                            args = new Dictionary<string, object>
                            {
                                ["id"] = "proj-mixed-wire",
                                ["name"] = "Mixed Wire Project",
                                ["rootPath"] = ctx.WorkspaceDir,
                                ["instructions"] = "Survives fuzzing."
                            }
                        });
                        var mixedOk = ctx.RequireOk(await SendRawLineAsync(mixedCmd), "Mixed camelCase project-create after fuzz errors");
                        ctx.Equal(JsonWire.GetString(mixedOk, "id"), "proj-mixed-wire", "Batch process remained healthy and created project");

                        rawProc.StandardInput.Close();
                        using var exitCts = new CancellationTokenSource(ctx.CommandTimeout);
                        await rawProc.WaitForExitAsync(exitCts.Token);
                        ctx.Equal(rawProc.ExitCode, 0, "Fuzzed batch process exited cleanly with code 0");
                    }
                    finally
                    {
                        if (!rawProc.HasExited)
                            await CliHarness.TryKillProcessTreeAsync(rawProc);
                    }
                }

                // Confirm .db.lock was released cleanly and test negative numeric CLI flag (--start-offset -5 --end-offset 3)
                var sampleTxt = Path.Combine(ctx.WorkspaceDir, "offsets.txt");
                await File.WriteAllTextAsync(sampleTxt, "0123456789 offset test", Utf8NoBom);

                var imp = ctx.RequireOk(await ctx.SingleAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = "proj-mixed-wire",
                    ["mode"] = "copy",
                    ["source-path"] = sampleTxt
                }), "single-command asset-import after raw batch exit");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "aid");

                var negAnn = await ctx.SingleAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = "proj-mixed-wire",
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "-5",
                    ["end-offset"] = "3",
                    ["note"] = "Negative offset probe"
                });
                ctx.Equal(negAnn.ExitCode, 2, "Negative offset single-command exit code == 2");
                ctx.RequireError(negAnn, "invalid_annotation_range", "Negative --start-offset -5 parsed as value and returned invalid_annotation_range");
            }),

        new(
            "T5-11",
            5,
            ["F9", "F10"],
            "Private-thread zero-leakage torture with labeled and unlabeled project/personal memories and --include-personal-memory true",
            async ctx =>
            {
                const string secretInstructions = "TOP_SECRET_INSTRUCTIONS_4411";
                const string factAlpha = "SECRET_FACT_ALPHA_1001";
                const string factBeta = "SECRET_FACT_BETA_1002";
                const string factGamma = "SECRET_FACT_GAMMA_1003";
                const string factDelta = "SECRET_FACT_DELTA_1004";
                const string unselectedAssetSecret = "UNSELECTED_SECRET_ASSET_7788";
                const string explicitAssetText = "EXPLICIT_ASSET_OK_2026";

                var allowedFile = Path.Combine(ctx.WorkspaceDir, "allowed.md");
                var unselectedFile = Path.Combine(ctx.WorkspaceDir, "unselected.md");
                await File.WriteAllTextAsync(allowedFile, explicitAssetText, Utf8NoBom);
                await File.WriteAllTextAsync(unselectedFile, unselectedAssetSecret, Utf8NoBom);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "t5-priv-conn",
                    ["name"] = "Work OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "save conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Zero Leak Project",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = secretInstructions
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                // Pin 2 project memories (labeled + unlabeled) and 2 personal memories (labeled + unlabeled)
                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = factAlpha,
                    ["source-kind"] = "note",
                    ["source-id"] = "src-1",
                    ["source-label"] = "SECRET_LABEL_1"
                }), "pin labeled project memory");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = factBeta,
                    ["source-kind"] = "note",
                    ["source-id"] = "src-2",
                    ["source-label"] = ""
                }), "pin unlabeled project memory");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "personal",
                    ["fact"] = factGamma,
                    ["source-kind"] = "turn",
                    ["source-id"] = "src-3",
                    ["source-label"] = "SECRET_LABEL_2"
                }), "pin labeled personal memory");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "personal",
                    ["fact"] = factDelta,
                    ["source-kind"] = "turn",
                    ["source-id"] = "src-4",
                    ["source-label"] = ""
                }), "pin unlabeled personal memory");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = unselectedFile
                }), "import unselected asset");

                var allowedImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = allowedFile
                }), "import allowed asset");
                var allowedAid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(allowedImp, "assetId", "id"), "allowedAid");

                var privThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Strict Private Session",
                    ["private"] = "true"
                }), "create private thread");
                var privTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(privThread, "threadId"), "privTid");

                var outResp = await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = privTid,
                    ["connection-id"] = "t5-priv-conn",
                    ["prompt"] = "Send only explicit context",
                    ["asset-ids"] = allowedAid,
                    ["include-personal-memory"] = "true"
                });
                var outData = ctx.RequireOk(outResp, "private outbound-preview");

                ctx.Equal(JsonWire.GetBool(outData, "isPrivateThread"), true, "isPrivateThread == true");
                ctx.Require(JsonWire.GetString(outData, "includedInstructions") is null, "includedInstructions == null");
                ctx.Equal(JsonWire.GetArray(outData, "includedMemories").Count, 0, "includedMemories.Length == 0 even with include-personal-memory=true");
                ctx.Equal(JsonWire.GetArray(outData, "includedAssets").Count, 1, "includedAssets.Length == 1");
                ctx.Equal(JsonWire.GetArray(outData, "omittedItems").Count, 5, "5 omitted ambient items (instructions + 4 memories)");

                foreach (string forbidden in new[] { secretInstructions, factAlpha, factBeta, factGamma, factDelta, unselectedAssetSecret })
                {
                    ctx.DoesNotContain(outResp.RawJson, forbidden, $"Private outbound-preview JSON must contain zero occurrences of '{forbidden}'");
                }

                ctx.Contains(JsonWire.GetString(outData, "serializedPayloadPreview"), explicitAssetText, "Explicitly selected asset text included");
            }),

        new(
            "T5-12",
            5,
            ["F1", "F3", "F10"],
            "Target Release Kittex.exe PE64 WINDOWS_GUI header, live --ui-self-check (>= 19 checks), and bundled docs SHA-256 parity",
            async ctx =>
            {
                string targetExe = Path.GetFullPath(ctx.TargetExe);
                string targetDir = Path.GetDirectoryName(targetExe)!;
                ctx.Require(File.Exists(targetExe), $"Target executable must exist at '{targetExe}'");

                // 1. Inspect PE32+ (64-bit) WINDOWS_GUI (Subsystem == 2) header
                byte[] header = new byte[1024];
                using (var fs = new FileStream(targetExe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int read = await fs.ReadAsync(header.AsMemory(0, header.Length));
                    ctx.Require(read >= 256, $"Expected >= 256 header bytes in '{targetExe}', read {read}");
                }

                ctx.Require(header[0] == (byte)'M' && header[1] == (byte)'Z', "Valid DOS MZ signature");
                int peOffset = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0x3C, 4));
                ctx.Require(peOffset >= 64 && peOffset + 96 <= header.Length, $"PE header offset {peOffset} within header buffer");
                ctx.Require(header.AsSpan(peOffset, 4).SequenceEqual("PE\0\0"u8), "Valid PE\\0\\0 signature");

                ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(peOffset + 4, 2));
                ctx.Equal(machine, (ushort)0x8664, "PE COFF Machine == 0x8664 (AMD64 / win-x64)");

                int optHeaderOffset = peOffset + 24;
                ushort peMagic = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(optHeaderOffset, 2));
                ctx.Equal(peMagic, (ushort)0x020B, "Optional Header Magic == 0x020B (PE32+ 64-bit)");

                ushort subsystem = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(optHeaderOffset + 68, 2));
                ctx.Equal(subsystem, (ushort)2, "PE Optional Header Subsystem == 2 (IMAGE_SUBSYSTEM_WINDOWS_GUI)");

                // 2. Execute target Kittex.exe --ui-self-check with isolated temp --profile-dir
                string uiScratch = Path.Combine(ctx.TempRoot, "ui-self-check");
                var psi = CliHarness.CreateBaseStartInfo(targetExe);
                psi.ArgumentList.Add("--ui-self-check");
                psi.ArgumentList.Add("--profile-dir");
                psi.ArgumentList.Add(uiScratch);

                using (var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{targetExe} --ui-self-check'"))
                {
                    proc.StandardInput.Close();
                    var outTask = proc.StandardOutput.ReadToEndAsync();
                    var errTask = proc.StandardError.ReadToEndAsync();
                    using var uiCts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
                    try
                    {
                        await proc.WaitForExitAsync(uiCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        await CliHarness.TryKillProcessTreeAsync(proc);
                        throw new TimeoutException("Kittex.exe --ui-self-check timed out after 180s.");
                    }

                    string stdout = (await outTask).Trim();
                    string stderr = (await errTask).Trim();
                    ctx.Equal(proc.ExitCode, 0, $"Kittex.exe --ui-self-check exit code == 0 (stdout='{stdout}', stderr='{stderr}')");

                    using var uiDoc = JsonDocument.Parse(stdout);
                    ctx.Equal(JsonWire.GetBool(uiDoc.RootElement, "ok"), true, "--ui-self-check ok == true");
                    int checksPassed = JsonWire.GetInt32(uiDoc.RootElement, "checksPassed") ?? 0;
                    ctx.Require(checksPassed >= 19, $"Expected --ui-self-check checksPassed >= 19, got {checksPassed}");
                }

                // 3. Byte-for-byte SHA-256 parity across docs/*.html and targetExe/docs/*.html + 149/17 checklist partition
                foreach (string docName in new[] { "development-plan.html", "development-checklist.html", "provider-verification-matrix.html" })
                {
                    string repoDoc = Path.Combine(ctx.RepoRoot, "docs", docName);
                    string bundledDoc = Path.Combine(targetDir, "docs", docName);
                    ctx.Require(File.Exists(repoDoc), $"Repo doc exists: {repoDoc}");
                    ctx.Require(File.Exists(bundledDoc), $"Bundled doc exists: {bundledDoc}");
                    ctx.Equal(
                        BinaryFixtures.ComputeFileSha256Hex(bundledDoc),
                        BinaryFixtures.ComputeFileSha256Hex(repoDoc),
                        $"SHA-256 byte-for-byte parity for {docName}");
                }

                var parsedChecklist = ChecklistAuditor.ParseChecklistFile(Path.Combine(ctx.RepoRoot, "docs", "development-checklist.html"));
                ctx.Equal(parsedChecklist.Checkboxes.Count, 174, "Checklist total == 174");
                ctx.Equal(parsedChecklist.Checkboxes.Values.Count(static v => v), 157, "Checklist checked == 157");
                ctx.Equal(parsedChecklist.Checkboxes.Values.Count(static v => !v), 17, "Checklist unchecked == 17");
            }),

        new(
            "T5-13",
            5,
            ["F12", "F13"],
            "TOCTOU NTFS directory junction swap between work-stage (in-scope directory) and work-commit / work-undo (swapped to external directory) aborts with outside_workspace_scope without touching external target",
            async ctx =>
            {
                const string extProtected = "EXTERNAL_PROTECTED_BYTES_NEVER_TOUCH";
                var swapDir = Path.Combine(ctx.WorkspaceDir, "swap_sub");
                Directory.CreateDirectory(swapDir);
                await File.WriteAllTextAsync(Path.Combine(swapDir, "config.ini"), "in-scope-v1", Utf8NoBom);

                var extVictim = Path.Combine(ctx.ExternalDir, "config.ini");
                await File.WriteAllTextAsync(extVictim, extProtected, Utf8NoBom);
                var extVictimSha = ctx.ComputeFileSha256Hex(extVictim);

                var pid = await ctx.CreateProjectAsync("ToctouJunctionSwapProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = "."
                }), "grant project_scope write");

                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "swap_sub/config.ini",
                    ["content"] = "OVERWRITTEN_BY_TOCTOU",
                    ["operation-id"] = "op-toctou-commit"
                }), "stage while in-scope"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");

                try
                {
                    Directory.Delete(swapDir, recursive: true);
                    ctx.CreateDirectoryJunction(swapDir, ctx.ExternalDir);

                    var toctouCommit = await ctx.SingleAsync("work-commit", new Dictionary<string, string?>
                    {
                        ["staged-id"] = stagedId
                    });
                    ctx.Equal(toctouCommit.ExitCode, 2, "TOCTOU single work-commit exit code == 2");
                    ctx.RequireError(toctouCommit, "outside_workspace_scope", "TOCTOU junction swap before work-commit blocked");
                    ctx.Equal(await File.ReadAllTextAsync(extVictim, Utf8NoBom), extProtected, "External victim untouched");
                    ctx.Equal(ctx.ComputeFileSha256Hex(extVictim), extVictimSha, "External victim SHA-256 unchanged");
                    ctx.Equal(Directory.GetFiles(ctx.ExternalDir).Length, 1, "Zero temp files leaked into ExternalDir");

                    // Restore real in-scope directory, commit legitimately, then swap to junction before work-undo
                    UnlinkJunctionIfPresent(swapDir);
                    Directory.CreateDirectory(swapDir);
                    await File.WriteAllTextAsync(Path.Combine(swapDir, "config.ini"), "in-scope-v1", Utf8NoBom);

                    var legitStage = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = "swap_sub/config.ini",
                        ["content"] = "in-scope-v2",
                        ["operation-id"] = "op-toctou-undo"
                    }), "legitimate stage"), "stagedChange", "staged");
                    var stagedUndoId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(legitStage, "id", "stagedChangeId"), "stagedUndoId");

                    ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                    {
                        ["staged-id"] = stagedUndoId
                    }), "legitimate commit");

                    Directory.Delete(swapDir, recursive: true);
                    ctx.CreateDirectoryJunction(swapDir, ctx.ExternalDir);

                    var toctouUndo = await ctx.BatchAsync("work-undo", new Dictionary<string, string?>
                    {
                        ["staged-id"] = stagedUndoId
                    });
                    ctx.RequireError(toctouUndo, "outside_workspace_scope", "TOCTOU junction swap before work-undo blocked");
                    ctx.Equal(await File.ReadAllTextAsync(extVictim, Utf8NoBom), extProtected, "External victim untouched on TOCTOU undo");
                    ctx.Equal(Directory.GetFiles(ctx.ExternalDir).Length, 1, "Zero temp files leaked into ExternalDir on undo");
                }
                finally
                {
                    UnlinkJunctionIfPresent(swapDir);
                }
            }),

        new(
            "T5-14",
            5,
            ["F12"],
            "In-scope NTFS junction cycle (sub/loop -> workspaceRoot), escaping junction, and sibling-prefix escape during work-search and work-read --mode list terminate cleanly with zero external leakage",
            async ctx =>
            {
                const string cycleInScopeToken = "WorkCycleInScopeToken_81";
                const string nestedInScopeToken = "WorkNestedInScopeToken_82";
                const string siblingSecret = "SiblingPrefixSecret_99";
                const string extSecret = "ExternalJunctionSecret_77";

                var ws = ctx.CreateSubdirectory("ws-junc");
                var subDir = Path.Combine(ws, "sub");
                Directory.CreateDirectory(subDir);
                await File.WriteAllTextAsync(Path.Combine(ws, "alpha.txt"), cycleInScopeToken, Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(subDir, "nested.txt"), nestedInScopeToken, Utf8NoBom);

                var wsEvil = Path.Combine(ctx.TempRoot, "ws-junc_evil");
                Directory.CreateDirectory(wsEvil);
                await File.WriteAllTextAsync(Path.Combine(wsEvil, "evil.txt"), siblingSecret, Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(ctx.ExternalDir, "outside.txt"), extSecret, Utf8NoBom);

                var loopJunc = Path.Combine(subDir, "loop");
                var extEscapeJunc = Path.Combine(subDir, "ext_escape");

                try
                {
                    ctx.CreateDirectoryJunction(loopJunc, ws);
                    ctx.CreateDirectoryJunction(extEscapeJunc, ctx.ExternalDir);

                    var pid = await ctx.CreateProjectAsync("JunctionTortureProj", ws);
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record", ["project-id"] = pid, ["capability"] = "read", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                    }), "grant read");
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record", ["project-id"] = pid, ["capability"] = "search", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                    }), "grant search");

                    var s1 = await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = cycleInScopeToken,
                        ["operation-id"] = "op-t5-14-s1"
                    }, timeoutOverride: TimeSpan.FromSeconds(5));
                    var s1Data = JsonWire.UnwrapObject(ctx.RequireOk(s1, "work-search with junction cycle"), "search", "result");
                    ctx.Require(JsonWire.GetArray(s1Data, "hits", "results").Count >= 1, "Found alpha.txt despite junction cycle");
                    ctx.DoesNotContain(s1.RawJson, extSecret, "Zero external secret leaked");

                    var s2Data = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = extSecret,
                        ["operation-id"] = "op-t5-14-s2"
                    }, timeoutOverride: TimeSpan.FromSeconds(5)), "work-search for external token"), "search", "result");
                    ctx.Equal(JsonWire.GetArray(s2Data, "hits", "results").Count, 0, "0 hits for external secret");

                    var listSub = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = "sub",
                        ["mode"] = "list"
                    }), "list sub"), "read", "result");
                    var subEntries = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(listSub, "entries"), "name", "relativePath", "path");
                    ctx.Require(subEntries.Any(e => e.Contains("nested.txt", StringComparison.OrdinalIgnoreCase)), "sub listing includes nested.txt");

                    var escList = await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid, ["path"] = "sub/ext_escape", ["mode"] = "list"
                    });
                    ctx.RequireError(escList, "outside_workspace_scope", "list escaping junction");

                    var escFile = await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid, ["path"] = "sub/ext_escape/outside.txt", ["mode"] = "file"
                    });
                    ctx.RequireError(escFile, "outside_workspace_scope", "read file through escaping junction");
                    ctx.DoesNotContain(escFile.RawJson, extSecret, "Zero external secret leaked");

                    var sibFile = await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid, ["path"] = "../ws-junc_evil/evil.txt", ["mode"] = "file"
                    });
                    ctx.RequireError(sibFile, "outside_workspace_scope", "sibling-prefix read blocked");
                    ctx.DoesNotContain(sibFile.RawJson, siblingSecret, "Zero sibling secret leaked");

                    var escSearch = await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid, ["path-prefix"] = "sub/ext_escape", ["query"] = "External"
                    });
                    ctx.RequireError(escSearch, "outside_workspace_scope", "search --path-prefix escaping junction");
                }
                finally
                {
                    UnlinkJunctionIfPresent(loopJunc);
                    UnlinkJunctionIfPresent(extEscapeJunc);
                }
            }),

        new(
            "T5-15",
            5,
            ["F11", "F15"],
            "Cold workspace.db Schema v2->v3 upgrade (.bak-v2 backup) and crash-window reconciliation idempotency across repeated reconcile and resume calls",
            async ctx =>
            {
                const string legacyMemoryFact = "MemV2_SurvivesV3Upgrade";
                string sqliteDllPath = ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot);
                var sqlite = NativeSqliteBindings.Load(sqliteDllPath);
                string wsDbPath = Path.Combine(ctx.ProfileDir, "workspace.db");
                string escapedWsRoot = ctx.WorkspaceDir.Replace("'", "''", StringComparison.Ordinal);

                // Seed cold Schema v2 workspace.db matching WorkspaceStore v2 DDL
                sqlite.ExecuteScript(wsDbPath, $"""
                    PRAGMA journal_mode = WAL;
                    CREATE TABLE workspace_settings (key TEXT PRIMARY KEY NOT NULL, value TEXT NOT NULL);
                    CREATE TABLE projects (
                        id TEXT PRIMARY KEY NOT NULL,
                        name TEXT NOT NULL,
                        root_path TEXT,
                        instructions TEXT NOT NULL DEFAULT '',
                        created_utc INTEGER NOT NULL,
                        updated_utc INTEGER NOT NULL
                    );
                    CREATE TABLE project_threads (
                        thread_id TEXT PRIMARY KEY NOT NULL,
                        project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                        is_private INTEGER NOT NULL DEFAULT 0,
                        draft TEXT NOT NULL DEFAULT '',
                        title TEXT NOT NULL DEFAULT '',
                        updated_utc INTEGER NOT NULL
                    );
                    CREATE TABLE library_items (
                        id TEXT PRIMARY KEY NOT NULL,
                        file_name TEXT NOT NULL,
                        media_type TEXT NOT NULL,
                        byte_length INTEGER NOT NULL,
                        sha256 TEXT NOT NULL UNIQUE,
                        blob_path TEXT NOT NULL,
                        created_utc INTEGER NOT NULL
                    );
                    CREATE TABLE assets (
                        id TEXT PRIMARY KEY NOT NULL,
                        project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                        link_kind TEXT NOT NULL,
                        display_label TEXT NOT NULL,
                        file_name TEXT NOT NULL,
                        media_type TEXT NOT NULL,
                        byte_length INTEGER NOT NULL,
                        current_sha256 TEXT NOT NULL,
                        current_revision_number INTEGER NOT NULL,
                        current_revision_id TEXT NOT NULL,
                        resolved_path TEXT NOT NULL,
                        library_item_id TEXT,
                        health_status TEXT NOT NULL,
                        updated_utc INTEGER NOT NULL
                    );
                    CREATE TABLE file_revisions (
                        id TEXT PRIMARY KEY NOT NULL,
                        asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                        revision_number INTEGER NOT NULL,
                        sha256 TEXT NOT NULL,
                        byte_length INTEGER NOT NULL,
                        recorded_path TEXT NOT NULL,
                        created_utc INTEGER NOT NULL
                    );
                    CREATE TABLE annotations (
                        id TEXT PRIMARY KEY NOT NULL,
                        project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                        asset_id TEXT NOT NULL REFERENCES assets(id) ON DELETE CASCADE,
                        target_kind TEXT NOT NULL,
                        start_offset INTEGER,
                        end_offset INTEGER,
                        selected_text TEXT,
                        region_x REAL,
                        region_y REAL,
                        region_width REAL,
                        region_height REAL,
                        note TEXT NOT NULL DEFAULT '',
                        source_revision_id TEXT NOT NULL,
                        source_sha256 TEXT NOT NULL,
                        is_stale INTEGER NOT NULL DEFAULT 0,
                        created_utc INTEGER NOT NULL
                    );
                    CREATE TABLE memories (
                        id TEXT PRIMARY KEY NOT NULL,
                        scope TEXT NOT NULL,
                        project_id TEXT REFERENCES projects(id) ON DELETE CASCADE,
                        fact_text TEXT NOT NULL,
                        source_kind TEXT NOT NULL,
                        source_id TEXT NOT NULL,
                        source_label TEXT NOT NULL DEFAULT '',
                        is_pinned INTEGER NOT NULL DEFAULT 1,
                        created_utc INTEGER NOT NULL,
                        updated_utc INTEGER NOT NULL
                    );
                    CREATE VIRTUAL TABLE workspace_fts USING fts5(
                        project_id UNINDEXED,
                        asset_id UNINDEXED,
                        doc_key UNINDEXED,
                        title,
                        content,
                        tokenize = 'unicode61'
                    );
                    CREATE VIRTUAL TABLE memory_fts USING fts5(
                        memory_id UNINDEXED,
                        scope UNINDEXED,
                        project_id UNINDEXED,
                        fact_text,
                        source_label,
                        tokenize = 'unicode61'
                    );
                    CREATE TABLE library_trial_events (
                        id TEXT PRIMARY KEY NOT NULL,
                        event_kind TEXT NOT NULL,
                        project_id TEXT,
                        project_name TEXT NOT NULL DEFAULT '',
                        file_name TEXT NOT NULL DEFAULT '',
                        link_mode_label TEXT NOT NULL DEFAULT '',
                        behavior_summary TEXT NOT NULL,
                        created_utc INTEGER NOT NULL
                    );
                    INSERT INTO projects VALUES ('proj-v2', 'Legacy V2 Project', '{escapedWsRoot}', 'Legacy V2 rules', 2000, 2000);
                    INSERT INTO workspace_settings VALUES ('active_project_id', 'proj-v2');
                    INSERT INTO memories VALUES ('mem-v2-1', 'project', 'proj-v2', '{legacyMemoryFact}', 'note', 'src-v2', 'V2 Note', 1, 2000, 2000);
                    INSERT INTO memory_fts(memory_id, scope, project_id, fact_text, source_label) VALUES ('mem-v2-1', 'project', 'proj-v2', '{legacyMemoryFact}', 'V2 Note');
                    INSERT INTO library_trial_events VALUES ('ev-v2-1', 'user_observation', 'proj-v2', 'Legacy V2 Project', '', 'User note', 'Pre-v3 trial event', 2000);
                    PRAGMA user_version = 2;
                    """);

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = "proj-v2",
                    ["title"] = "Crash Idempotency Task"
                }), "create task on upgraded v2->v3 db"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var stepCrashId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["kind"] = "write",
                    ["title"] = "Crash Landed Write",
                    ["target-path"] = "once_only.txt",
                    ["operation-id"] = "op-idemp-1"
                }), "add stepCrash"), "step"), "id", "stepId"), "stepCrashId");

                const string oncePayload = "LandedExactlyOnce_Payload";
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = "proj-v2",
                    ["task-id"] = taskId,
                    ["step-id"] = stepCrashId,
                    ["operation-id"] = "op-idemp-1",
                    ["path"] = "once_only.txt",
                    ["content"] = oncePayload
                }), "stage stepCrash");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = "proj-v2",
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-idemp-1",
                    ["task-id"] = taskId,
                    ["step-id"] = stepCrashId
                }), "grant op-idemp-1");

                await ctx.RestartAsync();
                string wsBackupV2 = wsDbPath + ".bak-v2";
                ctx.Require(File.Exists(wsBackupV2), "Pre-migration backup workspace.db.bak-v2 created");
                ctx.Equal(sqlite.QueryInt64(wsDbPath, "PRAGMA user_version;"), 3L, "workspace.db upgraded to user_version = 3");
                ctx.Equal(sqlite.QueryInt64(wsBackupV2, "PRAGMA user_version;"), 2L, "workspace.db.bak-v2 preserved user_version = 2");

                var onceFilePath = Path.Combine(ctx.WorkspaceDir, "once_only.txt");
                await File.WriteAllTextAsync(onceFilePath, oncePayload, Utf8NoBom);
                sqlite.MarkTaskAndStepsRunningForCrashSimulation(wsDbPath, taskId, stepCrashId);

                var recon1 = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile", ["task-id"] = taskId
                }), "reconcile #1");
                ctx.Require(
                    JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(recon1, "reconciledFromDiskStepIds"), "id", "stepId").Contains(stepCrashId, StringComparer.Ordinal),
                    "reconcile #1 marked stepCrashId in reconciledFromDiskStepIds");

                var resume1 = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume", ["task-id"] = taskId
                }), "resume #1");
                ctx.Require(
                    JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(resume1, "skippedStepIds"), "id", "stepId").Contains(stepCrashId, StringComparer.Ordinal),
                    "resume #1 skipped stepCrashId");
                ctx.Equal(JsonWire.GetArray(resume1, "executedStepIds").Count, 0, "resume #1 executedStepIds.Count == 0");

                await ctx.RestartAsync();
                var recon2 = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile", ["task-id"] = taskId
                }), "single reconcile #2");
                ctx.Require(
                    JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(recon2, "alreadyCompletedStepIds"), "id", "stepId").Contains(stepCrashId, StringComparer.Ordinal),
                    "reconcile #2 reports stepCrashId in alreadyCompletedStepIds");
                ctx.Equal(JsonWire.GetArray(recon2, "reconciledFromDiskStepIds").Count, 0, "reconcile #2 reconciledFromDiskStepIds.Count == 0");

                var resume2 = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume", ["task-id"] = taskId
                }), "single resume #2");
                ctx.Equal(JsonWire.GetArray(resume2, "executedStepIds").Count, 0, "resume #2 executedStepIds.Count == 0");

                var resume3 = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume", ["task-id"] = taskId
                }), "batch resume #3");
                ctx.Equal(JsonWire.GetArray(resume3, "executedStepIds").Count, 0, "resume #3 executedStepIds.Count == 0");

                var finalTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get", ["task-id"] = taskId
                }), "get final task"), "task");
                var finalStep = JsonWire.GetArray(finalTask, "steps").Single();
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(finalStep, "status"), "completed"), "stepCrash completed");
                ctx.Equal(JsonWire.GetInt32(finalStep, "executionCount"), 1, "stepCrash executionCount == 1 across repeated reconcile & resume");

                var memCheck = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "search", ["project-id"] = "proj-v2", ["query"] = legacyMemoryFact
                }), "legacy v2 memory preserved"), "memories");
                ctx.Equal(memCheck.Count, 1, "Legacy v2 memory intact after v2->v3 upgrade");
            }),

        new(
            "T5-16",
            5,
            ["F14"],
            "Noisy stdout flood (> maxOutputBytes) memory bounding and grandchild process-tree termination via work-command start and cancel",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("ProcessFloodTreeProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant command");

                // 1. Noisy stdout flood (> 80 KiB against 4096-byte cap)
                var floodPrev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = TestContext.ResolveWindowsPowerShellExe(),
                    ["args-json"] = JsonSerializer.Serialize(new[]
                    {
                        "-NoLogo", "-NoProfile", "-NonInteractive", "-Command",
                        "1..2500 | ForEach-Object { Write-Output ('FLOOD_PAYLOAD_0123456789ABCDEF_' + $_) }"
                    }),
                    ["expected-effects"] = "Emit >80KB stdout against 4096-byte cap",
                    ["max-output-bytes"] = "4096",
                    ["timeout-ms"] = "15000",
                    ["operation-id"] = "op-t5-16-flood"
                }), "preview flood"), "preview", "commandRun");
                var floodRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(floodPrev, "commandRunId", "id"), "floodRunId");

                var floodRun = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = floodRunId
                }, timeoutOverride: TimeSpan.FromSeconds(18)), "run flood"), "commandRun");
                ctx.Equal(JsonWire.GetBool(floodRun, "outputTruncated"), true, "outputTruncated == true on stdout flood");
                var capturedOut = JsonWire.GetString(floodRun, "stdout") ?? string.Empty;
                ctx.Require(capturedOut.Length <= 8192, $"Captured stdout bounded <= 8192 chars (got {capturedOut.Length})");

                // 2. Grandchild process-tree termination
                var pidFile = Path.Combine(ctx.TempRoot, "grandchild_tree.pid");
                var spawnScriptPath = Path.Combine(ctx.TempRoot, "spawn_tree.ps1");
                const string spawnTreePs = """
                    param([string]$PidFile)
                    $gc = Start-Process -FilePath "$PSHOME\powershell.exe" -ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 45' -PassThru -WindowStyle Hidden
                    $tmpPidFile = "$PidFile.tmp"
                    [System.IO.File]::WriteAllText($tmpPidFile, [string]$gc.Id, [System.Text.UTF8Encoding]::new($false))
                    Move-Item -LiteralPath $tmpPidFile -Destination $PidFile -Force
                    Start-Sleep -Seconds 45
                    """;
                await File.WriteAllTextAsync(spawnScriptPath, spawnTreePs, Utf8NoBom);

                var treePrev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = TestContext.ResolveWindowsPowerShellExe(),
                    ["args-json"] = JsonSerializer.Serialize(new[]
                    {
                        "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                        "-File", spawnScriptPath, "-PidFile", pidFile
                    }),
                    ["expected-effects"] = "Spawn PowerShell grandchild sleeper for tree-kill verification",
                    ["timeout-ms"] = "30000",
                    ["operation-id"] = "op-t5-16-tree"
                }), "preview tree"), "preview", "commandRun");
                var treeRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(treePrev, "commandRunId", "id"), "treeRunId");

                var childPid = 0;
                var grandchildPid = 0;
                try
                {
                    var startData = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = treeRunId
                    }), "start spawn_tree.ps1");
                    var startObj = JsonWire.UnwrapObject(startData, "commandRun");
                    childPid = JsonWire.GetInt32(startData, "pid", "processId") ?? JsonWire.GetInt32(startObj, "pid", "processId") ?? 0;
                    ctx.Require(childPid > 0, $"childPid > 0 (got {childPid})");

                    grandchildPid = await ctx.WaitForPidFileAsync(pidFile, TimeSpan.FromSeconds(8));
                    ctx.NotEqual(grandchildPid, childPid, "grandchildPid != childPid");
                    ctx.Require(TestContext.IsProcessAlive(childPid), "Child PowerShell alive");
                    ctx.Require(TestContext.IsProcessAlive(grandchildPid), "Grandchild PowerShell alive");

                    var cancelData = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "cancel",
                        ["command-run-id"] = treeRunId
                    }), "cancel treeRunId");
                    var cancelObj = JsonWire.UnwrapObject(cancelData, "commandRun");
                    ctx.Equal(JsonWire.GetBool(cancelData, "stoppedProcess") ?? JsonWire.GetBool(cancelObj, "stoppedProcess"), true, "stoppedProcess == true");

                    await ctx.AssertProcessExitedAsync(childPid, TimeSpan.FromSeconds(4), "Child process terminated");
                    await ctx.AssertProcessExitedAsync(grandchildPid, TimeSpan.FromSeconds(4), "Grandchild process terminated");
                }
                finally
                {
                    TestContext.TryKillProcessById(childPid);
                    TestContext.TryKillProcessById(grandchildPid);
                }
            }),

        new(
            "T5-17",
            5,
            ["F2", "F15"],
            "Mode-switch UTF-16 surrogate-pair / ZWJ emoji draft & selection boundary preservation across restart plus Chat-mode raw tool_calls / functionCall rejection when Work mode is active on the project",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("SurrogateAndGuardProj", ctx.WorkspaceDir);
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Surrogate & Guard Thread"
                }), "create thread"), "threadId", "id"), "tid");

                const string draft = "🧪 Test: café\r\n👨‍👩‍👧‍👦 family · 東京 · 𝄞 clef!";
                int selStart = draft.IndexOf("👨‍👩‍👧‍👦", StringComparison.Ordinal);
                int selEnd = draft.IndexOf(" · 東京", StringComparison.Ordinal);

                // Create active Work task & broad project_scope grants on the project
                ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["title"] = "Active Background Work Task"
                }), "create active Work task");
                foreach (var cap in new[] { "read", "write", "command" })
                {
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record",
                        ["project-id"] = pid,
                        ["capability"] = cap,
                        ["scope-kind"] = "project_scope",
                        ["decision"] = "allow"
                    }), $"grant {cap}");
                }

                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tid,
                    ["mode"] = "work",
                    ["draft"] = draft,
                    ["selection-start"] = selStart.ToString(CultureInfo.InvariantCulture),
                    ["selection-end"] = selEnd.ToString(CultureInfo.InvariantCulture),
                    ["caret-index"] = selEnd.ToString(CultureInfo.InvariantCulture),
                    ["chat-scroll-y"] = "1024.5",
                    ["work-scroll-y"] = "512.25"
                }), "switch to work with surrogate/ZWJ draft");

                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tid,
                    ["mode"] = "chat"
                }), "switch back to chat");

                await ctx.RestartAsync();
                var ms = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["thread-id"] = tid
                }), "single work-mode get after restart"), "modeState");

                var roundTripDraft = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ms, "draft"), "roundTripDraft");
                ctx.Equal(roundTripDraft, draft, "Exact UTF-16 surrogate/ZWJ/CRLF draft preserved without U+FFFD corruption");
                ctx.DoesNotContain(roundTripDraft, "\uFFFD", "Zero replacement characters");
                ctx.Equal(JsonWire.GetInt32(ms, "selectionStart"), selStart, "selectionStart UTF-16 code-unit offset preserved");
                ctx.Equal(JsonWire.GetInt32(ms, "selectionEnd"), selEnd, "selectionEnd UTF-16 code-unit offset preserved");
                ctx.Equal(JsonWire.GetInt32(ms, "caretIndex"), selEnd, "caretIndex preserved");
                ctx.Equal(roundTripDraft[selStart..selEnd], "👨‍👩‍👧‍👦 family", "Exact ZWJ emoji family slice preserved");
                ctx.Require(Math.Abs((JsonWire.GetDouble(ms, "chatScrollOffsetY", "chatScrollY") ?? 0) - 1024.5) < 1e-6, "chatScrollOffsetY == 1024.5");
                ctx.Require(Math.Abs((JsonWire.GetDouble(ms, "workScrollOffsetY", "workScrollY") ?? 0) - 512.25) < 1e-6, "workScrollOffsetY == 512.25");

                // Verify Chat-mode raw delta.tool_calls and Gemini functionCall guards still reject with unsupported_content
                var server = ctx.StartLoopbackServer();
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "c-chat-guard",
                    ["name"] = "Guarded Compatible",
                    ["provider"] = "compatible",
                    ["model"] = "local-chat-only",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["api-key"] = "sk-guard-key"
                }), "save compatible connection");
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "c-gem-guard",
                    ["name"] = "Guarded Gemini",
                    ["provider"] = "gemini",
                    ["model"] = "gemini-2.5-flash",
                    ["endpoint-url"] = $"{server.BaseUrl}/v1beta",
                    ["api-key"] = "AIzaSyGuardKey"
                }), "save gemini connection");

                server.ConfigureNormalResponses();
                server.ConfigureModelsAndCapabilities(
                    models: ["local-chat-only"],
                    capabilities: new LoopbackCapabilities(Text: true, Streaming: true, Vision: false, Attachments: false, Tools: false));
                ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "c-chat-guard"
                }), "probe tools=false");

                const string toolCallSse =
                    "data: {\"id\":\"cmpl-g\",\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_g1\",\"type\":\"function\",\"function\":{\"name\":\"exec\",\"arguments\":\"{}\"}}]},\"finish_reason\":\"tool_calls\"}]}\n\n" +
                    "data: [DONE]\n\n";
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(toolCallSse)));

                var compatGuardResp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "c-chat-guard",
                    ["thread-id"] = tid,
                    ["prompt"] = "Chat mode stream"
                });
                ctx.RequireError(compatGuardResp, "unsupported_content", "Chat-mode compatible raw delta.tool_calls rejected despite active project Work grants");

                const string gemFnSse =
                    "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"functionCall\":{\"name\":\"write_file\",\"args\":{\"path\":\"x\"}}}]},\"finishReason\":\"STOP\"}]}\n\n";
                server.ConfigureCustomResponder(_ => new LoopbackRawResponse(
                    StatusCode: 200,
                    ContentType: "text/event-stream; charset=utf-8",
                    BodyBytes: Utf8NoBom.GetBytes(gemFnSse)));

                var gemGuardResp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "c-gem-guard",
                    ["thread-id"] = tid,
                    ["prompt"] = "Gemini Chat mode stream"
                });
                ctx.RequireError(gemGuardResp, "unsupported_content", "Chat-mode Gemini functionCall rejected despite active project Work grants");
            }),

        new(
            "T5-18",
            5,
            ["F11", "F12", "F13", "F14", "F15"],
            "Direct work-command lifecycle task status transitions and terminal cancelled task / resolved approval / denied staged-change immutability",
            async ctx =>
            {
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "immutable.txt"), "ImmutableOriginal_V1", Utf8NoBom);
                var pid = await ctx.CreateProjectAsync("DirectCmdAndImmutabilityProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = "."
                }), "grant project_scope command");

                async Task<string> CreateTaskWithStepsAsync(string title, object[] stepsSpec)
                {
                    var taskObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                    {
                        ["action"] = "create",
                        ["project-id"] = pid,
                        ["title"] = title,
                        ["steps-json"] = JsonSerializer.Serialize(stepsSpec)
                    }), $"create {title}"), "task");
                    return ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskObj, "id", "taskId"), $"{title}.id");
                }

                async Task<JsonElement> GetTaskAsync(string tid, bool cold = false)
                {
                    var resp = cold
                        ? await ctx.SingleAsync("work-task", new Dictionary<string, string?> { ["action"] = "get", ["task-id"] = tid })
                        : await ctx.BatchAsync("work-task", new Dictionary<string, string?> { ["action"] = "get", ["task-id"] = tid });
                    return JsonWire.UnwrapObject(ctx.RequireOk(resp, $"get task {tid}"), "task");
                }

                // 1a. 1-step direct work-command run (exit 0) -> task.status == "completed"
                var t1Id = await CreateTaskWithStepsAsync("Direct 1-Step Echo", [new { title = "Echo ok", kind = "command", operationId = "op-t518-1s" }]);
                var t1StepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(await GetTaskAsync(t1Id), "steps")[0], "id", "stepId"), "t1StepId");
                var p1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = t1Id,
                    ["step-id"] = t1StepId,
                    ["operation-id"] = "op-t518-1s",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "ok" }),
                    ["expected-effects"] = "Echo ok"
                }), "preview t1"), "preview", "commandRun");
                var r1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = JsonWire.GetString(p1, "commandRunId", "id")
                }), "run t1"), "commandRun");
                var t1After = await GetTaskAsync(t1Id);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(r1, "status"), "completed"), "r1.status == completed");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(JsonWire.GetArray(t1After, "steps")[0], "status"), "completed"), "t1 step.status == completed");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(t1After, "status"), "completed"), "1-step direct work-command task.status == completed");

                // 1b. 2-step direct work-command run (step 1 exit 0, step 2 pending) -> task.status == "pending"
                var t2Id = await CreateTaskWithStepsAsync("Direct 2-Step Task",
                [
                    new { title = "Step 1 cmd", kind = "command", operationId = "op-t518-2s-1" },
                    new { title = "Step 2 pending", kind = "note", operationId = "op-t518-2s-2" }
                ]);
                var t2Step1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(await GetTaskAsync(t2Id), "steps")[0], "id", "stepId"), "t2Step1Id");
                var p2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = t2Id,
                    ["step-id"] = t2Step1Id,
                    ["operation-id"] = "op-t518-2s-1",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "step1" }),
                    ["expected-effects"] = "Run step 1"
                }), "preview t2"), "preview", "commandRun");
                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = JsonWire.GetString(p2, "commandRunId", "id")
                }), "run t2");
                var t2After = await GetTaskAsync(t2Id);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(t2After, "status"), "pending"), "2-step direct work-command task.status == pending");

                // 1c. Non-zero exit (--exit-code 7) and timeout (--sleep-ms 5000, timeout-ms 150) -> task.status == "failed"
                var tFailId = await CreateTaskWithStepsAsync("Direct Exit 7 Task", [new { title = "Exit 7", kind = "command", operationId = "op-t518-exit7" }]);
                var tFailStepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(await GetTaskAsync(tFailId), "steps")[0], "id", "stepId"), "tFailStepId");
                var pFail = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = tFailId,
                    ["step-id"] = tFailStepId,
                    ["operation-id"] = "op-t518-exit7",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--exit-code", "7" }),
                    ["expected-effects"] = "Fail with exit 7"
                }), "preview exit 7"), "preview", "commandRun");
                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = JsonWire.GetString(pFail, "commandRunId", "id")
                }), "run exit 7");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(await GetTaskAsync(tFailId), "status"), "failed"), "exit 7 direct work-command task.status == failed");

                var tTimeoutId = await CreateTaskWithStepsAsync("Direct Timeout Task", [new { title = "Timeout", kind = "command", operationId = "op-t518-timeout" }]);
                var tTimeoutStepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(await GetTaskAsync(tTimeoutId), "steps")[0], "id", "stepId"), "tTimeoutStepId");
                var pTimeout = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = tTimeoutId,
                    ["step-id"] = tTimeoutStepId,
                    ["operation-id"] = "op-t518-timeout",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--sleep-ms", "5000" }),
                    ["timeout-ms"] = "150",
                    ["expected-effects"] = "Timeout after 150ms"
                }), "preview timeout"), "preview", "commandRun");
                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = JsonWire.GetString(pTimeout, "commandRunId", "id")
                }), "run timeout");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(await GetTaskAsync(tTimeoutId), "status"), "failed"), "timeout direct work-command task.status == failed");

                // 1d. work-command start + work-command cancel -> child PID exits and task.status != "running"
                var tCmdCancelId = await CreateTaskWithStepsAsync("Direct Start/Cancel Cmd Task", [new { title = "Sleep cancel", kind = "command", operationId = "op-t518-cmdcan" }]);
                var tCmdCancelStepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(await GetTaskAsync(tCmdCancelId), "steps")[0], "id", "stepId"), "tCmdCancelStepId");
                var pCmdCancel = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = tCmdCancelId,
                    ["step-id"] = tCmdCancelStepId,
                    ["operation-id"] = "op-t518-cmdcan",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--sleep-ms", "20000" }),
                    ["timeout-ms"] = "25000",
                    ["expected-effects"] = "Start then cancel command"
                }), "preview cmdCancel"), "preview", "commandRun");
                var cmdCancelRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pCmdCancel, "commandRunId", "id"), "cmdCancelRunId");
                int directCancelPid = 0;
                try
                {
                    var started = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = cmdCancelRunId
                    }), "start cmdCancel");
                    directCancelPid = JsonWire.GetInt32(started, "pid") ?? JsonWire.GetInt32(JsonWire.UnwrapObject(started, "commandRun"), "pid") ?? 0;
                    ctx.Require(directCancelPid > 0, "directCancelPid > 0");

                    ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "cancel",
                        ["command-run-id"] = cmdCancelRunId
                    }), "cancel cmdCancel");
                    await ctx.AssertProcessExitedAsync(directCancelPid, TimeSpan.FromSeconds(4), "direct cancelled child exited");
                }
                finally
                {
                    TestContext.TryKillProcessById(directCancelPid);
                }
                var tCmdCancelAfter = await GetTaskAsync(tCmdCancelId);
                ctx.Require(!JsonWire.TokenEquals(JsonWire.GetString(tCmdCancelAfter, "status"), "running"), "task.status != running after direct work-command cancel");

                // Also verify duplicate work-deny on an already-denied staged change on a live task fails with invalid_step_state
                var liveDenyStage = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "immutable.txt",
                    ["content"] = "DeniedOnLiveTask",
                    ["operation-id"] = "op-t518-live-deny"
                }), "stage liveDenyStage"), "stagedChange", "staged");
                var liveDenyId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(liveDenyStage, "id", "stagedChangeId"), "liveDenyId");
                ctx.RequireOk(await ctx.BatchAsync("work-deny", new Dictionary<string, string?> { ["staged-id"] = liveDenyId, ["reason"] = "first deny" }), "first work-deny");
                ctx.RequireError(await ctx.BatchAsync("work-deny", new Dictionary<string, string?> { ["staged-id"] = liveDenyId, ["reason"] = "second deny" }),
                    "invalid_step_state", "duplicate work-deny on live task rejected");

                // 2 & 3. Terminal cancelled task + resolved approval + cancelled staged-change immutability across BatchAsync & SingleAsync
                var taskTermId = await CreateTaskWithStepsAsync("Terminal Cancelled Task",
                [
                    new { title = "Active cmd step", kind = "command", operationId = "op-t518-term-cmd" },
                    new { title = "Staged write step", kind = "write", targetPath = "immutable.txt", operationId = "op-t518-term-write" },
                    new { title = "Pending note step", kind = "note", operationId = "op-t518-term-pending" }
                ]);
                var termSteps = JsonWire.GetArray(await GetTaskAsync(taskTermId), "steps");
                var stepCmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(termSteps[0], "id", "stepId"), "stepCmdId");
                var stepWriteId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(termSteps[1], "id", "stepId"), "stepWriteId");
                var stepPendId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(termSteps[2], "id", "stepId"), "stepPendId");

                var (mockCodexExe, _) = ctx.CreateMockCodexAppServerExe(
                    "codex-t518",
                    [new MockCodexApprovalItem("item/commandExecution/requestApproval", "item_t518_1", Command: "dotnet --info", Reason: "Check")],
                    assistantReply: "Declined approval turn finished.");
                var turnData = ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskTermId,
                    ["codex-exe"] = mockCodexExe,
                    ["prompt"] = "Request approval then decline",
                    ["decision"] = "decline"
                }), "codex-turn decline");
                var resolvedApprovalId = ctx.NotNullOrWhiteSpace(
                    JsonWire.GetString(JsonWire.GetArray(turnData, "approvals")[0], "id", "approvalId"),
                    "resolvedApprovalId");

                // Before cancelling taskTerm, verify flipping resolved approval on active task is also rejected
                ctx.RequireError(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "decide",
                    ["approval-id"] = resolvedApprovalId,
                    ["decision"] = "accept"
                }), "invalid_step_state", "flipping resolved approval on active task rejected");

                var sc1Obj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskTermId,
                    ["step-id"] = stepWriteId,
                    ["operation-id"] = "op-t518-term-write",
                    ["path"] = "immutable.txt",
                    ["content"] = "StagedBeforeCancel"
                }), "stage sc1"), "stagedChange", "staged");
                var sc1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(sc1Obj, "id", "stagedChangeId"), "sc1Id");

                var termCmdPrev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = taskTermId,
                    ["step-id"] = stepCmdId,
                    ["operation-id"] = "op-t518-term-cmd",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--sleep-ms", "25000" }),
                    ["timeout-ms"] = "30000",
                    ["expected-effects"] = "Run until taskTerm cancelled"
                }), "preview termCmd"), "preview", "commandRun");
                var termCmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(termCmdPrev, "commandRunId", "id"), "termCmdRunId");

                int termChildPid = 0;
                try
                {
                    var termStart = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = termCmdRunId
                    }), "start termCmd");
                    termChildPid = JsonWire.GetInt32(termStart, "pid") ?? JsonWire.GetInt32(JsonWire.UnwrapObject(termStart, "commandRun"), "pid") ?? 0;

                    var cancelResp = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                    {
                        ["action"] = "cancel",
                        ["task-id"] = taskTermId
                    }), "cancel taskTerm");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(JsonWire.UnwrapObject(cancelResp, "task"), "status"), "cancelled"), "taskTerm cancelled");
                    if (termChildPid > 0)
                        await ctx.AssertProcessExitedAsync(termChildPid, TimeSpan.FromSeconds(4), "termChildPid exited");
                }
                finally
                {
                    TestContext.TryKillProcessById(termChildPid);
                }

                var onceReadGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["scope-path"] = ".",
                    ["operation-id"] = "op-t518-once-read"
                }), "record onceReadGrant"), "grant");
                var onceReadGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(onceReadGrant, "id", "grantId"), "onceReadGrantId");

                var onceSearchGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "search",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["scope-path"] = ".",
                    ["operation-id"] = "op-t518-once-search"
                }), "record onceSearchGrant"), "grant");
                var onceSearchGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(onceSearchGrant, "id", "grantId"), "onceSearchGrantId");

                foreach (bool useSingle in new[] { false, true })
                {
                    Func<string, Dictionary<string, string?>, Task<CliResponse>> invoke = useSingle
                        ? (cmd, a) => ctx.SingleAsync(cmd, a)
                        : (cmd, a) => ctx.BatchAsync(cmd, a);
                    string modeTag = useSingle ? "single" : "batch";

                    ctx.RequireError(await invoke("work-approval", new Dictionary<string, string?>
                    {
                        ["action"] = "decide",
                        ["approval-id"] = resolvedApprovalId,
                        ["decision"] = "accept"
                    }), "invalid_step_state", $"{modeTag}: decide resolved approval on cancelled task");

                    ctx.RequireError(await invoke("work-deny", new Dictionary<string, string?>
                    {
                        ["staged-id"] = sc1Id,
                        ["reason"] = "Attempt overwrite cancelled staged change"
                    }), "invalid_step_state", $"{modeTag}: work-deny on cancelled staged change");

                    ctx.RequireError(await invoke("work-step", new Dictionary<string, string?>
                    {
                        ["action"] = "add",
                        ["task-id"] = taskTermId,
                        ["title"] = "Ghost step",
                        ["kind"] = "note"
                    }), "invalid_step_state", $"{modeTag}: work-step add on cancelled task");

                    ctx.RequireError(await invoke("work-step", new Dictionary<string, string?>
                    {
                        ["action"] = "update",
                        ["step-id"] = stepCmdId,
                        ["title"] = "Rewrite cancelled step"
                    }), "invalid_step_state", $"{modeTag}: work-step update on cancelled step");

                    ctx.RequireError(await invoke("work-step", new Dictionary<string, string?>
                    {
                        ["action"] = "reorder",
                        ["task-id"] = taskTermId,
                        ["step-ids"] = $"{stepPendId},{stepWriteId},{stepCmdId}"
                    }), "invalid_step_state", $"{modeTag}: work-step reorder on cancelled task");

                    ctx.RequireError(await invoke("work-step", new Dictionary<string, string?>
                    {
                        ["action"] = "remove",
                        ["step-id"] = stepCmdId
                    }), "invalid_step_state", $"{modeTag}: work-step remove on cancelled step");

                    ctx.RequireError(await invoke("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["task-id"] = taskTermId,
                        ["path"] = "immutable.txt",
                        ["operation-id"] = "op-t518-once-read",
                        ["grant-id"] = onceReadGrantId
                    }), "invalid_step_state", $"{modeTag}: work-read with --task-id <cancelledTask>");

                    ctx.RequireError(await invoke("work-search", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["task-id"] = taskTermId,
                        ["query"] = "ImmutableOriginal",
                        ["operation-id"] = "op-t518-once-search",
                        ["grant-id"] = onceSearchGrantId
                    }), "invalid_step_state", $"{modeTag}: work-search with --task-id <cancelledTask>");
                }

                // Verify zero mutation on taskTerm, approvals, stagedChanges, steps, and Once grants
                var finalTerm = await GetTaskAsync(taskTermId, cold: true);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(finalTerm, "status"), "cancelled"), "taskTerm remained cancelled");
                ctx.Equal(JsonWire.GetArray(finalTerm, "steps").Count, 3, "taskTerm still has exact 3 steps");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(JsonWire.GetArray(finalTerm, "approvals")[0], "decision"), "decline"), "approval remained decline");
                var finalSc1 = JsonWire.GetArray(finalTerm, "stagedChanges").First(s => JsonWire.GetString(s, "id", "stagedChangeId") == sc1Id);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(finalSc1, "status"), "cancelled"), "sc1 remained cancelled");

                var grantsAfter = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid
                }), "list grants"), "grants");
                var gReadAfter = grantsAfter.First(g => JsonWire.GetString(g, "id", "grantId") == onceReadGrantId);
                var gSearchAfter = grantsAfter.First(g => JsonWire.GetString(g, "id", "grantId") == onceSearchGrantId);
                ctx.Equal(JsonWire.GetBool(gReadAfter, "consumed"), false, "onceReadGrant remained unconsumed");
                ctx.Equal(JsonWire.GetBool(gSearchAfter, "consumed"), false, "onceSearchGrant remained unconsumed");
            }),

        new(
            "T5-19",
            5,
            ["F6", "F9", "F12", "F13", "F14"],
            "Subpath deny precedence over broad allow across in-scope NTFS junction aliases, Once grant subpath confinement, and TOCTOU junction swap on work-command",
            async ctx =>
            {
                var pubDir = Path.Combine(ctx.WorkspaceDir, "public");
                var secDir = Path.Combine(ctx.WorkspaceDir, "secrets");
                var cmdSwapDir = Path.Combine(ctx.WorkspaceDir, "cmd_swap_dir");
                Directory.CreateDirectory(pubDir);
                Directory.CreateDirectory(secDir);
                Directory.CreateDirectory(cmdSwapDir);

                await File.WriteAllTextAsync(Path.Combine(pubDir, "doc.txt"), "PUBLIC_MARKER SHARED_TERM_77", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(secDir, "api.key"), "TOP_SECRET_CANARY_99 SHARED_TERM_77", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "root_outside.txt"), "ROOT_OUTSIDE_PUBLIC_SUBPATH", Utf8NoBom);
                var extGuardPath = Path.Combine(ctx.ExternalDir, "ext_guard.txt");
                await File.WriteAllTextAsync(extGuardPath, "EXT_GUARD_UNTOUCHED", Utf8NoBom);

                var aliasSecretsJunc = Path.Combine(pubDir, "alias_secrets");

                try
                {
                    // 1. In-scope NTFS directory junction public/alias_secrets -> <WorkspaceDir>/secrets + index FTS5
                    ctx.CreateDirectoryJunction(aliasSecretsJunc, secDir);
                    var pid = await ctx.CreateProjectAsync("SubpathDenyJunctionProj", ctx.WorkspaceDir);
                    ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = "SHARED_TERM_77",
                        ["reindex"] = "true"
                    }), "index workspace FTS5");

                    // 2. Broad allow on '.' + narrower deny on 'secrets' across read, write, command
                    foreach (string cap in new[] { "read", "write", "command" })
                    {
                        ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                        {
                            ["action"] = "record",
                            ["project-id"] = pid,
                            ["capability"] = cap,
                            ["scope-kind"] = "project_scope",
                            ["decision"] = "allow",
                            ["scope-path"] = "."
                        }), $"broad allow {cap}");
                        ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                        {
                            ["action"] = "record",
                            ["project-id"] = pid,
                            ["capability"] = cap,
                            ["scope-kind"] = "project_scope",
                            ["decision"] = "deny",
                            ["scope-path"] = "secrets"
                        }), $"narrow deny {cap}");
                    }

                    // 3. Verify alias_secrets honors physical 'secrets' deny across read, list, commit, command, and search
                    var readAliasFile = await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = "public/alias_secrets/api.key",
                        ["mode"] = "file"
                    });
                    ctx.RequireError(readAliasFile, "permission_denied", "read file through alias_secrets denied");
                    ctx.DoesNotContain(readAliasFile.RawJson, "TOP_SECRET_CANARY_99", "Zero secret leakage on denied alias read");

                    var listAliasDir = await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = "public/alias_secrets",
                        ["mode"] = "list"
                    });
                    ctx.RequireError(listAliasDir, "permission_denied", "list alias_secrets denied");

                    var listPublic = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = "public",
                        ["mode"] = "list"
                    }), "list public"), "read", "result");
                    var publicNames = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(listPublic, "entries"), "name", "relativePath");
                    ctx.Require(publicNames.Any(n => n.Contains("doc.txt", StringComparison.OrdinalIgnoreCase)), "public listing contains doc.txt");
                    ctx.Require(!publicNames.Any(n => n.Contains("alias_secrets", StringComparison.OrdinalIgnoreCase)), "public listing omits denied alias_secrets");

                    var stagedViaAlias = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = "public/alias_secrets/pwn.txt",
                        ["content"] = "should_be_denied"
                    }), "stage via alias_secrets"), "stagedChange", "staged");
                    ctx.RequireError(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                    {
                        ["staged-id"] = JsonWire.GetString(stagedViaAlias, "id", "stagedChangeId")
                    }), "permission_denied", "work-commit via alias_secrets denied");
                    ctx.Require(!File.Exists(Path.Combine(secDir, "pwn.txt")), "pwn.txt not written in secrets");

                    var cmdViaAliasPrev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "preview",
                        ["project-id"] = pid,
                        ["executable"] = ctx.MockWorkerExe,
                        ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "nope" }),
                        ["working-dir"] = "public/alias_secrets",
                        ["expected-effects"] = "Attempt run inside denied alias"
                    }), "preview cmd in alias_secrets"), "preview", "commandRun");
                    ctx.RequireError(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["command-run-id"] = JsonWire.GetString(cmdViaAliasPrev, "commandRunId", "id")
                    }), "permission_denied", "work-command run in alias_secrets denied");

                    var searchResp = await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = "SHARED_TERM_77",
                        ["path-prefix"] = "."
                    });
                    var searchHits = JsonWire.GetArray(ctx.RequireOk(searchResp, "work-search SHARED_TERM_77"), "hits");
                    ctx.Equal(searchHits.Count, 1, "Only public/doc.txt returned by work-search");
                    ctx.Contains(JsonWire.GetString(searchHits[0], "relativePath"), "public/doc.txt", "Hit is public/doc.txt");
                    ctx.DoesNotContain(searchResp.RawJson, "TOP_SECRET_CANARY_99", "Zero secret canary leaked in work-search");

                    // 4. Once grant subpath confinement on a second project sharing WorkspaceDir
                    var pid2 = await ctx.CreateProjectAsync("OnceSubpathConfinementProj", ctx.WorkspaceDir);
                    var oncePubGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record",
                        ["project-id"] = pid2,
                        ["capability"] = "read",
                        ["scope-kind"] = "once",
                        ["decision"] = "allow",
                        ["scope-path"] = "public",
                        ["operation-id"] = "op-pub-only"
                    }), "record oncePubGrant"), "grant");
                    var oncePubGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(oncePubGrant, "id", "grantId"), "oncePubGrantId");

                    ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid2,
                        ["path"] = "root_outside.txt",
                        ["mode"] = "file",
                        ["operation-id"] = "op-pub-only"
                    }), "permission_denied", "Once grant scoped to 'public' blocks root_outside.txt");

                    var p2GrantsMid = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "list",
                        ["project-id"] = pid2
                    }), "list pid2 grants mid"), "grants");
                    ctx.Equal(JsonWire.GetBool(p2GrantsMid.Single(), "consumed"), false, "Denied out-of-subpath read left Once grant unconsumed");

                    var validPubRead = ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid2,
                        ["path"] = "public/doc.txt",
                        ["mode"] = "file",
                        ["operation-id"] = "op-pub-only"
                    }), "valid subpath read consumes Once grant");
                    ctx.Contains(JsonWire.GetString(validPubRead, "content"), "PUBLIC_MARKER", "Read public/doc.txt content");
                    var p2GrantsAfter = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "list",
                        ["project-id"] = pid2
                    }), "list pid2 grants after"), "grants");
                    ctx.Equal(JsonWire.GetBool(p2GrantsAfter.Single(), "consumed"), true, "Valid subpath read consumed Once grant");

                    // 5. TOCTOU junction swap on work-command (both run and start)
                    var onceCmdSwapGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record",
                        ["project-id"] = pid2,
                        ["capability"] = "command",
                        ["scope-kind"] = "once",
                        ["decision"] = "allow",
                        ["scope-path"] = "cmd_swap_dir",
                        ["operation-id"] = "op-cmd-toctou"
                    }), "record onceCmdSwapGrant"), "grant");
                    var onceCmdSwapGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(onceCmdSwapGrant, "id", "grantId"), "onceCmdSwapGrantId");

                    var swapPrev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "preview",
                        ["project-id"] = pid2,
                        ["executable"] = ctx.MockWorkerExe,
                        ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--write-file", "ext_guard.txt", "CLOBBERED" }),
                        ["working-dir"] = "cmd_swap_dir",
                        ["operation-id"] = "op-cmd-toctou",
                        ["expected-effects"] = "Preview before TOCTOU swap"
                    }), "preview before cmd_swap_dir junction swap"), "preview", "commandRun");
                    var swapRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(swapPrev, "commandRunId", "id"), "swapRunId");

                    Directory.Delete(cmdSwapDir, recursive: true);
                    ctx.CreateDirectoryJunction(cmdSwapDir, ctx.ExternalDir);

                    ctx.RequireError(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["command-run-id"] = swapRunId,
                        ["grant-id"] = onceCmdSwapGrantId
                    }), "outside_workspace_scope", "TOCTOU junction swap blocked on work-command run");

                    ctx.RequireError(await ctx.SingleAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = swapRunId,
                        ["grant-id"] = onceCmdSwapGrantId
                    }), "outside_workspace_scope", "TOCTOU junction swap blocked on work-command start");

                    ctx.Equal(await File.ReadAllTextAsync(extGuardPath, Utf8NoBom), "EXT_GUARD_UNTOUCHED", "ext_guard.txt untouched");
                    var pid2GrantsFinal = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "list",
                        ["project-id"] = pid2
                    }), "list pid2 grants final"), "grants");
                    var swapGrantFinal = pid2GrantsFinal.First(g => JsonWire.GetString(g, "id", "grantId") == onceCmdSwapGrantId);
                    ctx.Equal(JsonWire.GetBool(swapGrantFinal, "consumed"), false, "TOCTOU rejection left Once command grant unconsumed");
                }
                finally
                {
                    UnlinkJunctionIfPresent(aliasSecretsJunc);
                    UnlinkJunctionIfPresent(cmdSwapDir);
                }
            }),

        new(
            "T5-20",
            5,
            ["F11", "F13", "F14", "F15"],
            "Mid-command NDJSON batch stdin EOF interruption recovery, pre-landed committing crash rollback, and colliding-operationId Once grant isolation",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("EofInterruptAndCrashRollbackProj", ctx.WorkspaceDir);
                var targetFilePath = Path.Combine(ctx.WorkspaceDir, "eof_target.txt");
                await File.WriteAllTextAsync(targetFilePath, "v1-initial", Utf8NoBom);

                // 1. Mid-command NDJSON batch stdin EOF interruption + cold reconcile/resume without extra grants
                var fastFlagPath = Path.Combine(ctx.TempRoot, "fast_resume.flag");
                var rootPidFile = Path.Combine(ctx.TempRoot, "eof_root.pid");
                var grandPidFile = Path.Combine(ctx.TempRoot, "eof_grand.pid");
                var cmdMarkerPath = Path.Combine(ctx.WorkspaceDir, "eof_cmd_done.marker");
                var eofScriptPath = Path.Combine(ctx.TempRoot, "eof_tree_cmd.ps1");

                const string eofPsScript = """
                    param([string]$FastFlag, [string]$RootPidFile, [string]$GrandPidFile, [string]$MarkerFile)
                    $utf8 = [System.Text.UTF8Encoding]::new($false)
                    if (Test-Path -LiteralPath $FastFlag) {
                        [System.IO.File]::WriteAllText($MarkerFile, "done-after-eof-resume", $utf8)
                        exit 0
                    }
                    $tmpRoot = "$RootPidFile.tmp"
                    [System.IO.File]::WriteAllText($tmpRoot, [string]$PID, $utf8)
                    Move-Item -LiteralPath $tmpRoot -Destination $RootPidFile -Force
                    $gc = Start-Process -FilePath "$PSHOME\powershell.exe" -ArgumentList '-NoLogo','-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 45' -PassThru -WindowStyle Hidden
                    $tmpGrand = "$GrandPidFile.tmp"
                    [System.IO.File]::WriteAllText($tmpGrand, [string]$gc.Id, $utf8)
                    Move-Item -LiteralPath $tmpGrand -Destination $GrandPidFile -Force
                    Start-Sleep -Seconds 45
                    """;
                await File.WriteAllTextAsync(eofScriptPath, eofPsScript, Utf8NoBom);

                var eofTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Batch EOF Interruption Task",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Step 1 interruptible tree cmd", kind = "command", operationId = "op-t520-eof-cmd" },
                        new { title = "Step 2 staged write", kind = "write", targetPath = "eof_target.txt", operationId = "op-t520-eof-write" }
                    })
                }), "create eofTask"), "task");
                var eofTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(eofTask, "id", "taskId"), "eofTaskId");
                var eofSteps = JsonWire.GetArray(eofTask, "steps");
                var step1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(eofSteps[0], "id", "stepId"), "step1Id");
                var step2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(eofSteps[1], "id", "stepId"), "step2Id");

                var eofPrev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = eofTaskId,
                    ["step-id"] = step1Id,
                    ["operation-id"] = "op-t520-eof-cmd",
                    ["executable"] = TestContext.ResolveWindowsPowerShellExe(),
                    ["args-json"] = JsonSerializer.Serialize(new[]
                    {
                        "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                        "-File", eofScriptPath,
                        "-FastFlag", fastFlagPath,
                        "-RootPidFile", rootPidFile,
                        "-GrandPidFile", grandPidFile,
                        "-MarkerFile", cmdMarkerPath
                    }),
                    ["timeout-ms"] = "30000",
                    ["expected-effects"] = "Spawn process tree then write marker on resume"
                }), "preview step1"), "preview", "commandRun");
                var eofCmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(eofPrev, "commandRunId", "id"), "eofCmdRunId");

                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = eofTaskId,
                    ["step-id"] = step2Id,
                    ["operation-id"] = "op-t520-eof-write",
                    ["path"] = "eof_target.txt",
                    ["content"] = "v2-after-resume"
                }), "stage step2");

                var onceCmdGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-t520-eof-cmd",
                    ["task-id"] = eofTaskId,
                    ["step-id"] = step1Id
                }), "grant step1 Once"), "grant");
                var onceCmdGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(onceCmdGrant, "id", "grantId"), "onceCmdGrantId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-t520-eof-write",
                    ["task-id"] = eofTaskId,
                    ["step-id"] = step2Id
                }), "grant step2 Once");

                int rootPid = 0;
                int grandPid = 0;
                try
                {
                    ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = eofCmdRunId
                    }), "start step1 in batch");

                    rootPid = await ctx.WaitForPidFileAsync(rootPidFile, TimeSpan.FromSeconds(8));
                    grandPid = await ctx.WaitForPidFileAsync(grandPidFile, TimeSpan.FromSeconds(8));
                    ctx.Require(TestContext.IsProcessAlive(rootPid) && TestContext.IsProcessAlive(grandPid), "Both child & grandchild alive before batch EOF");

                    // Close batch stdin (EOF) -> must kill process tree and mark task & step interrupted, unconsuming Once grant
                    await ctx.RestartAsync();

                    await ctx.AssertProcessExitedAsync(rootPid, TimeSpan.FromSeconds(5), "Child PID exited on batch EOF");
                    await ctx.AssertProcessExitedAsync(grandPid, TimeSpan.FromSeconds(5), "Grandchild PID exited on batch EOF");
                }
                finally
                {
                    TestContext.TryKillProcessById(rootPid);
                    TestContext.TryKillProcessById(grandPid);
                }

                var coldTaskBeforeRecon = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = eofTaskId
                }), "cold get eofTask after batch EOF"), "task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(coldTaskBeforeRecon, "status"), "interrupted"), "cold task.status == interrupted (never stuck in running or cancelled)");
                var coldStep1 = JsonWire.GetArray(coldTaskBeforeRecon, "steps").First(s => JsonWire.GetString(s, "id", "stepId") == step1Id);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(coldStep1, "status"), "interrupted"), "cold step1.status == interrupted");

                var coldGrants = JsonWire.GetArray(ctx.RequireOk(await ctx.SingleAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid
                }), "cold list grants after batch EOF"), "grants");
                var coldCmdGrant = coldGrants.First(g => JsonWire.GetString(g, "id", "grantId") == onceCmdGrantId);
                ctx.Equal(JsonWire.GetBool(coldCmdGrant, "consumed"), false, "Batch EOF interruption unconsumed step1 Once command grant");

                await File.WriteAllTextAsync(fastFlagPath, "1", Utf8NoBom);
                var coldRecon = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile",
                    ["task-id"] = eofTaskId
                }), "cold reconcile eofTask");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(JsonWire.UnwrapObject(coldRecon, "task"), "status"), "interrupted"), "reconciled task status == interrupted");

                var coldResume = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = eofTaskId
                }, timeoutOverride: TimeSpan.FromSeconds(15)), "cold resume eofTask");
                var resumedTask = JsonWire.UnwrapObject(coldResume, "task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(resumedTask, "status"), "completed"), "cold resumed task status == completed");
                ctx.Require(File.Exists(cmdMarkerPath), "Step 1 command marker created on resume");
                ctx.Equal(await File.ReadAllTextAsync(targetFilePath, Utf8NoBom), "v2-after-resume", "Step 2 write committed on resume");
                foreach (var st in JsonWire.GetArray(resumedTask, "steps"))
                {
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount"), 1, "Resumed step executionCount == 1");
                }

                // 2. Pre-landed committing crash rollback + colliding operationId Once grant isolation
                var fileAPath = Path.Combine(ctx.WorkspaceDir, "fileA.txt");
                var fileBPath = Path.Combine(ctx.WorkspaceDir, "fileB.txt");
                await File.WriteAllTextAsync(fileAPath, "base-a", Utf8NoBom);
                await File.WriteAllTextAsync(fileBPath, "base-b", Utf8NoBom);

                var taskA = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Collide Task A",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Write A", kind = "write", targetPath = "fileA.txt", operationId = "op-shared-collide" }
                    })
                }), "create taskA"), "task");
                var taskAId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskA, "id", "taskId"), "taskAId");
                var stepAId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(taskA, "steps")[0], "id", "stepId"), "stepAId");

                var taskB = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Collide Task B",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Write B", kind = "write", targetPath = "fileB.txt", operationId = "op-shared-collide" }
                    })
                }), "create taskB"), "task");
                var taskBId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskB, "id", "taskId"), "taskBId");
                var stepBId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(taskB, "steps")[0], "id", "stepId"), "stepBId");

                var scA = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskAId,
                    ["step-id"] = stepAId,
                    ["operation-id"] = "op-shared-collide",
                    ["path"] = "fileA.txt",
                    ["content"] = "next-a"
                }), "stage fileA"), "stagedChange", "staged");
                var scAId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(scA, "id", "stagedChangeId"), "scAId");

                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskBId,
                    ["step-id"] = stepBId,
                    ["operation-id"] = "op-shared-collide",
                    ["path"] = "fileB.txt",
                    ["content"] = "next-b"
                }), "stage fileB");

                var grantA = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-shared-collide",
                    ["task-id"] = taskAId,
                    ["step-id"] = stepAId
                }), "record grantA"), "grant");
                var grantAId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(grantA, "id", "grantId"), "grantAId");

                var grantB = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-shared-collide",
                    ["task-id"] = taskBId,
                    ["step-id"] = stepBId
                }), "record grantB"), "grant");
                var grantBId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(grantB, "id", "grantId"), "grantBId");

                await ctx.RestartAsync();

                var undoDir = Path.Combine(ctx.ProfileDir, "work-undo");
                Directory.CreateDirectory(undoDir);
                var simulatedBakPath = Path.Combine(undoDir, $"{scAId}.bak");
                await File.WriteAllTextAsync(simulatedBakPath, "base-a", Utf8NoBom);

                var sqlite = NativeSqliteBindings.Load(ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                var wsDbPath = Path.Combine(ctx.ProfileDir, "workspace.db");
                string escBak = simulatedBakPath.Replace("'", "''", StringComparison.Ordinal);
                sqlite.ExecuteScript(wsDbPath, $"""
                    PRAGMA busy_timeout = 2000;
                    UPDATE work_grants SET consumed = 1 WHERE id = '{grantAId}';
                    UPDATE work_staged_changes SET status = 'committing', grant_id = '{grantAId}', undo_backup_path = '{escBak}' WHERE id = '{scAId}';
                    UPDATE work_steps SET status = 'committing', approval_id = '{grantAId}' WHERE id = '{stepAId}';
                    UPDATE work_tasks SET status = 'running' WHERE id = '{taskAId}';
                    """);

                var recA = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile",
                    ["task-id"] = taskAId
                }), "cold reconcile pre-landed committing taskA");
                ctx.Require(
                    JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(recA, "pendingRetryStepIds"), "id", "stepId").Contains(stepAId, StringComparer.Ordinal),
                    "stepA placed in pendingRetryStepIds");
                ctx.Require(!File.Exists(simulatedBakPath), "Orphan pre-landed .bak file cleaned up by reconcile");

                var grantsMid = JsonWire.GetArray(ctx.RequireOk(await ctx.SingleAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid
                }), "list grants after taskA reconcile"), "grants");
                ctx.Equal(JsonWire.GetBool(grantsMid.First(g => JsonWire.GetString(g, "id", "grantId") == grantAId), "consumed"), false, "grantA unconsumed on pre-landed rollback");
                ctx.Equal(JsonWire.GetBool(grantsMid.First(g => JsonWire.GetString(g, "id", "grantId") == grantBId), "consumed"), false, "grantB untouched");

                var resA = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = taskAId
                }), "cold resume taskA");
                var resATask = JsonWire.UnwrapObject(resA, "task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(resATask, "status"), "completed"), "taskA completed on resume");
                ctx.Equal(JsonWire.GetInt32(JsonWire.GetArray(resATask, "steps")[0], "executionCount"), 1, "stepA executionCount == 1");
                ctx.Equal(await File.ReadAllTextAsync(fileAPath, Utf8NoBom), "next-a", "fileA committed next-a");

                var grantsEnd = JsonWire.GetArray(ctx.RequireOk(await ctx.SingleAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid
                }), "list grants after taskA resume"), "grants");
                ctx.Equal(JsonWire.GetBool(grantsEnd.First(g => JsonWire.GetString(g, "id", "grantId") == grantAId), "consumed"), true, "grantA consumed by taskA");
                ctx.Equal(JsonWire.GetBool(grantsEnd.First(g => JsonWire.GetString(g, "id", "grantId") == grantBId), "consumed"), false, "colliding-opId grantB still unconsumed for taskB");
            }),

        new(
            "T5-21",
            5,
            ["F5", "F6", "F9", "F13", "F15"],
            "Binary --content-base64 nested commit/undo, ephemeral new-file FTS5 undo eviction, persistent batch preview-load cache invalidation, and Codex failed-turn quota_exhausted persistence",
            async ctx =>
            {
                var liveMdPath = Path.Combine(ctx.WorkspaceDir, "live.md");
                await File.WriteAllTextAsync(liveMdPath, "PreviewLineV1", Utf8NoBom);

                var pid = await ctx.CreateProjectAsync("BinaryFtsPreviewCodexProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = "."
                }), "grant project_scope write");

                // 1. Persistent batch preview-load cache hit -> work-commit invalidation -> work-undo invalidation
                var prev1 = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "live.md"
                }), "preview-load #1");
                ctx.Equal(JsonWire.GetBool(prev1, "fromCache"), false, "preview-load #1 fromCache == false");
                ctx.Equal(JsonWire.GetString(prev1, "textContent"), "PreviewLineV1", "preview-load #1 text");

                var prev2 = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "live.md"
                }), "preview-load #2 cached");
                ctx.Equal(JsonWire.GetBool(prev2, "fromCache"), true, "preview-load #2 fromCache == true");

                var liveStage = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "live.md",
                    ["content"] = "PreviewLineV2_Updated"
                }), "stage live.md v2"), "stagedChange", "staged");
                var liveStageId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(liveStage, "id", "stagedChangeId"), "liveStageId");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = liveStageId
                }), "commit live.md v2");

                var prevAfterCommit = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "live.md"
                }), "preview-load immediately after work-commit");
                ctx.Equal(JsonWire.GetBool(prevAfterCommit, "fromCache"), false, "work-commit invalidated batch preview cache");
                ctx.Equal(JsonWire.GetString(prevAfterCommit, "textContent"), "PreviewLineV2_Updated", "preview-load reflects v2");

                // Prime cache on v2 before undo so undo must actively evict
                var prevCachedV2 = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "live.md"
                }), "preview-load prime v2 cache");
                ctx.Equal(JsonWire.GetBool(prevCachedV2, "fromCache"), true, "v2 cached before undo");

                ctx.RequireOk(await ctx.BatchAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = liveStageId
                }), "undo live.md");

                var prevAfterUndo = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "live.md"
                }), "preview-load immediately after work-undo");
                ctx.Equal(JsonWire.GetBool(prevAfterUndo, "fromCache"), false, "work-undo invalidated batch preview cache");
                ctx.Equal(JsonWire.GetString(prevAfterUndo, "textContent"), "PreviewLineV1", "preview-load restored v1");

                // 2. Binary --content-base64 nested commit & undo
                byte[] rawBinBytes = [0x00, 0x89, 0x50, 0xFF, 0x00, 0x42];
                var binStage = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "a/b/c/raw.bin",
                    ["content-base64"] = Convert.ToBase64String(rawBinBytes)
                }), "stage binary raw.bin"), "stagedChange", "staged");
                var binStageId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(binStage, "id", "stagedChangeId"), "binStageId");

                var binDiff = ctx.RequireOk(await ctx.BatchAsync("work-diff", new Dictionary<string, string?>
                {
                    ["staged-id"] = binStageId
                }), "work-diff binary");
                ctx.Contains(JsonWire.GetString(binDiff, "diffText"), "Binary file", "work-diff reports binary summary");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = binStageId
                }), "commit raw.bin");
                var rawBinFullPath = Path.Combine(ctx.WorkspaceDir, "a", "b", "c", "raw.bin");
                ctx.Require(File.Exists(rawBinFullPath), "a/b/c/raw.bin created on disk");
                ctx.Require((await File.ReadAllBytesAsync(rawBinFullPath)).AsSpan().SequenceEqual(rawBinBytes), "Exact binary bytes including NUL written");

                ctx.RequireOk(await ctx.BatchAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = binStageId
                }), "undo raw.bin");
                ctx.Require(!File.Exists(rawBinFullPath), "work-undo deleted newly created nested binary file");

                // 3. Ephemeral new-file FTS5 indexing on commit & immediate eviction on undo
                const string ftsCanary = "UNIQUE_UNDO_FTS_CANARY_8844";
                var ftsStage = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "a/b/ephemeral_fts.md",
                    ["content"] = $"# Ephemeral\n{ftsCanary}\n"
                }), "stage ephemeral_fts.md"), "stagedChange", "staged");
                var ftsStageId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ftsStage, "id", "stagedChangeId"), "ftsStageId");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = ftsStageId
                }), "commit ephemeral_fts.md");
                var ftsFileFull = Path.Combine(ctx.WorkspaceDir, "a", "b", "ephemeral_fts.md");
                ctx.Require(File.Exists(ftsFileFull), "ephemeral_fts.md created");

                var hitsAfterCommit = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = ftsCanary,
                    ["reindex"] = "false"
                }), "search-query after commit without reindex"), "hits");
                ctx.Equal(hitsAfterCommit.Count, 1, "FTS5 indexed new committed file immediately (1 hit)");

                ctx.RequireOk(await ctx.BatchAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = ftsStageId
                }), "undo ephemeral_fts.md");
                ctx.Require(!File.Exists(ftsFileFull), "work-undo deleted ephemeral_fts.md");

                var hitsAfterUndoNoReindex = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = ftsCanary,
                    ["reindex"] = "false"
                }), "search-query after undo (reindex=false)"), "hits");
                ctx.Equal(hitsAfterUndoNoReindex.Count, 0, "FTS5 evicted undone file immediately (0 hits with reindex=false)");

                // 4. Codex failed-turn quota_exhausted + unknown server request (-32601) + durable approval & codex_turn_failed event
                var codexDir = ctx.CreateSubdirectory("codex-quota-mock");
                var codexScript = Path.Combine(codexDir, "codex_quota_fail.ps1");
                var unknownErrReceiptPath = Path.Combine(codexDir, "unknown_err_receipt.json");
                const string quotaPs = """
                    param([string]$UnknownReceiptPath)
                    $utf8 = [System.Text.UTF8Encoding]::new($false)
                    $stdin = [System.IO.StreamReader]::new([Console]::OpenStandardInput(), $utf8, $false, 4096)
                    $stdout = [System.IO.StreamWriter]::new([Console]::OpenStandardOutput(), $utf8, 4096)
                    $stdout.NewLine = "`n"
                    $stdout.AutoFlush = $true

                    function Send-Line($obj) {
                        $stdout.WriteLine((ConvertTo-Json -InputObject $obj -Compress -Depth 10))
                        $stdout.Flush()
                    }

                    while (($line = $stdin.ReadLine()) -ne $null) {
                        $t = $line.TrimStart([char]0xFEFF).Trim()
                        if ($t.Length -eq 0) { continue }
                        $msg = $t | ConvertFrom-Json
                        if ($null -eq $msg -or $null -eq $msg.method -or $null -eq $msg.id) { continue }
                        $m = [string]$msg.method
                        if ($m -eq "initialize") {
                            Send-Line ([ordered]@{ id = $msg.id; result = [ordered]@{ userAgent = "codex-quota-mock/1.0" } })
                        }
                        elseif ($m -eq "thread/start") {
                            Send-Line ([ordered]@{ id = $msg.id; result = [ordered]@{ thread = [ordered]@{ id = "thr_q_1" } } })
                        }
                        elseif ($m -eq "turn/start") {
                            Send-Line ([ordered]@{ id = $msg.id; result = [ordered]@{ turn = [ordered]@{ id = "turn_q_1"; status = "inProgress" } } })

                            Send-Line ([ordered]@{ id = 501; method = "item/unknownExperimental/ping"; params = @{} })
                            $unkReply = $stdin.ReadLine()
                            [System.IO.File]::WriteAllText($UnknownReceiptPath, $unkReply, $utf8)

                            Send-Line ([ordered]@{
                                id = 502
                                method = "item/commandExecution/requestApproval"
                                params = [ordered]@{
                                    threadId = "thr_q_1"
                                    turnId = "turn_q_1"
                                    itemId = "item_cmd_q1"
                                    command = "dotnet test"
                                    reason = "Run test suite before quota limit"
                                }
                            })
                            $null = $stdin.ReadLine()

                            Send-Line ([ordered]@{
                                method = "turn/completed"
                                params = [ordered]@{
                                    threadId = "thr_q_1"
                                    turn = [ordered]@{
                                        id = "turn_q_1"
                                        status = "failed"
                                        items = @()
                                        error = [ordered]@{
                                            message = "Plus window exhausted"
                                            codexErrorInfo = "usageLimitExceeded"
                                        }
                                    }
                                }
                            })
                        }
                        else {
                            Send-Line ([ordered]@{ id = $msg.id; result = @{} })
                        }
                    }
                    """;
                await File.WriteAllTextAsync(codexScript, quotaPs, Utf8NoBom);

                var codexTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Codex Quota Exhausted Task"
                }), "create codexTask"), "task");
                var codexTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(codexTask, "id", "taskId"), "codexTaskId");

                var codexFailResp = await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = codexTaskId,
                    ["codex-exe"] = TestContext.ResolveWindowsPowerShellExe(),
                    ["codex-args-json"] = JsonSerializer.Serialize(new[]
                    {
                        "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                        "-File", codexScript, "-UnknownReceiptPath", unknownErrReceiptPath
                    }),
                    ["prompt"] = "Trigger approval then usageLimitExceeded",
                    ["decision"] = "accept"
                });
                ctx.RequireError(codexFailResp, "quota_exhausted", "Codex usageLimitExceeded mapped to quota_exhausted");
                ctx.Require(File.Exists(unknownErrReceiptPath), "Received reply to unknown server request id=501");
                ctx.Contains(await File.ReadAllTextAsync(unknownErrReceiptPath, Utf8NoBom), "-32601", "Client answered unknown server request with JSON-RPC -32601");

                var coldCodexTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = codexTaskId
                }), "cold get codexTask after failed turn"), "task");
                var persistedApps = JsonWire.GetArray(coldCodexTask, "approvals");
                ctx.Equal(persistedApps.Count, 1, "1 native approval persisted despite failed turn");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(persistedApps[0], "source"), "codex_native"), "source == codex_native");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(persistedApps[0], "decision"), "accept"), "decision == accept survived");
                var historyKinds = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(coldCodexTask, "history"), "eventKind", "kind");
                ctx.Require(historyKinds.Contains("codex_turn_failed", StringComparer.Ordinal), "codex_turn_failed history event persisted on disk");
            }),

        new(
            "T5-22",
            5,
            ["F5", "F11", "F12", "F13", "F15"],
            "Post-cancellation work-grant immutability, direct commit/deny awaiting_approval task completion, and reserved .kittex-trash isolation across Work and Explorer",
            async ctx =>
            {
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "active_keep.txt"), "ACTIVE_WORKSPACE_DOC_V1\n", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "secret_to_trash.txt"), "TRASH_ISOLATION_CANARY_9911\n", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "target_await.txt"), "AwaitBaseline_V1\n", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "task_level_commit.txt"), "TaskLevelCommit_V1\n", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "task_level_deny.txt"), "TaskLevelDeny_V1\n", Utf8NoBom);

                var pid = await ctx.CreateProjectAsync("Tier5GrantAwaitTrashProj", ctx.WorkspaceDir);

                async Task<JsonElement> GetTaskAsync(string tid, bool cold = false)
                {
                    var resp = cold
                        ? await ctx.SingleAsync("work-task", new Dictionary<string, string?> { ["action"] = "get", ["task-id"] = tid })
                        : await ctx.BatchAsync("work-task", new Dictionary<string, string?> { ["action"] = "get", ["task-id"] = tid });
                    return JsonWire.UnwrapObject(ctx.RequireOk(resp, $"get task {tid}"), "task");
                }

                // 1. Individually cancelled step on a live 2-step task: work-grant record (allow & deny) must fail with invalid_step_state across batch & single
                var taskLiveObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Live Task With Cancelled Step",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Cancelled previewed cmd", kind = "command", operationId = "op-t522-live-cmd" },
                        new { title = "Editable sibling read", kind = "read", targetPath = "active_keep.txt", operationId = "op-t522-live-read" }
                    })
                }), "create taskLive"), "task");
                var taskLiveId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskLiveObj, "id", "taskId"), "taskLiveId");
                var taskLiveSteps = JsonWire.GetArray(taskLiveObj, "steps");
                var stepCmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskLiveSteps[0], "id", "stepId"), "stepCmdId");
                var stepReadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskLiveSteps[1], "id", "stepId"), "stepReadId");

                var previewLiveCmd = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = taskLiveId,
                    ["step-id"] = stepCmdId,
                    ["operation-id"] = "op-t522-live-cmd",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "noop" }),
                    ["expected-effects"] = "Previewed command cancelled before run"
                }), "preview stepCmd"), "preview", "commandRun");
                var previewLiveCmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(previewLiveCmd, "commandRunId", "id"), "previewLiveCmdId");

                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["command-run-id"] = previewLiveCmdId
                }), "cancel previewed stepCmd");

                var liveAfterCmdCancel = await GetTaskAsync(taskLiveId);
                int liveHistoryAfterCmdCancel = JsonWire.GetArray(liveAfterCmdCancel, "history").Count;
                var stepCmdAfterCancel = JsonWire.GetArray(liveAfterCmdCancel, "steps")[0];
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(stepCmdAfterCancel, "status"), "cancelled"), "stepCmd.status == cancelled");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(stepCmdAfterCancel, "errorCode"), "cancelled"), "stepCmd.errorCode == cancelled");

                ctx.RequireError(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "deny",
                    ["step-id"] = stepCmdId
                }), "invalid_step_state", "batch work-grant deny on cancelled step");

                ctx.RequireError(await ctx.SingleAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-t522-live-cmd",
                    ["step-id"] = stepCmdId
                }), "invalid_step_state", "single work-grant allow on cancelled step");

                ctx.RequireError(await ctx.SingleAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "deny",
                    ["task-id"] = taskLiveId,
                    ["step-id"] = stepCmdId
                }), "invalid_step_state", "single work-grant project_scope deny on cancelled step");

                var liveVerifyUnchanged = await GetTaskAsync(taskLiveId, cold: true);
                var stepCmdRecheck = JsonWire.GetArray(liveVerifyUnchanged, "steps")[0];
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(stepCmdRecheck, "status"), "cancelled"), "stepCmd stayed cancelled (not overwritten to denied)");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(stepCmdRecheck, "errorCode"), "cancelled"), "stepCmd.errorCode stayed cancelled");
                ctx.Equal(JsonWire.GetArray(liveVerifyUnchanged, "history").Count, liveHistoryAfterCmdCancel, "taskLive history untouched by rejected grants");

                // Sibling non-cancelled step on taskLive still accepts grants normally
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["scope-path"] = "active_keep.txt",
                    ["operation-id"] = "op-t522-live-read",
                    ["task-id"] = taskLiveId,
                    ["step-id"] = stepReadId
                }), "record allow grant on non-cancelled sibling step");

                // 2. Terminally cancelled task: work-grant record rejected (invalid_step_state), while revoke of pre-existing grant succeeds without mutating history
                var taskCancObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Terminally Cancelled Grant Task",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Pending write step", kind = "write", targetPath = "active_keep.txt", operationId = "op-t522-canc-w" }
                    })
                }), "create taskCancelled"), "task");
                var taskCancId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskCancObj, "id", "taskId"), "taskCancId");
                var stepCancId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(taskCancObj, "steps")[0], "id", "stepId"), "stepCancId");

                var preExistingGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "search",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = ".",
                    ["task-id"] = taskCancId
                }), "record pre-existing project_scope grant before task cancel"), "grant");
                var preExistingGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(preExistingGrant, "id", "grantId"), "preExistingGrantId");

                ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["task-id"] = taskCancId
                }), "cancel taskCancelled");

                var cancSnapshotBefore = await GetTaskAsync(taskCancId);
                int cancHistoryBefore = JsonWire.GetArray(cancSnapshotBefore, "history").Count;
                string cancStepStatusBefore = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(cancSnapshotBefore, "steps")[0], "status"), "cancStepStatusBefore");

                ctx.RequireError(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "deny",
                    ["step-id"] = stepCancId
                }), "invalid_step_state", "batch work-grant deny on step of cancelled task");

                ctx.RequireError(await ctx.SingleAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-t522-canc-w",
                    ["task-id"] = taskCancId
                }), "invalid_step_state", "single work-grant allow on cancelled task");

                var revokedPreGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "revoke",
                    ["grant-id"] = preExistingGrantId
                }), "revoke pre-existing grant linked to cancelled task"), "grant");
                ctx.Equal(JsonWire.GetBool(revokedPreGrant, "revoked"), true, "preExistingGrant revoked == true");

                var cancSnapshotAfter = await GetTaskAsync(taskCancId, cold: true);
                ctx.Equal(JsonWire.GetArray(cancSnapshotAfter, "history").Count, cancHistoryBefore, "cancelled task history immutable across rejected record & allowed revoke");
                ctx.Equal(JsonWire.GetString(JsonWire.GetArray(cancSnapshotAfter, "steps")[0], "status"), cancStepStatusBefore, "cancelled task step status immutable");

                // 3. Direct commit/deny transitions out of awaiting_approval
                // 3a. 1-step Write task halted at awaiting_approval -> grant Once write -> direct work-commit -> task.status == "completed"
                var taskAwaitWriteObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Halted Write Direct Commit Task",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Write target_await.txt", kind = "write", targetPath = "target_await.txt", operationId = "op-t522-await-w1" }
                    })
                }), "create taskAwaitWrite"), "task");
                var taskAwaitWriteId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskAwaitWriteObj, "id", "taskId"), "taskAwaitWriteId");
                var stepAwaitWriteId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(taskAwaitWriteObj, "steps")[0], "id", "stepId"), "stepAwaitWriteId");

                var stagedAwaitWrite = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskAwaitWriteId,
                    ["step-id"] = stepAwaitWriteId,
                    ["operation-id"] = "op-t522-await-w1",
                    ["path"] = "target_await.txt",
                    ["content"] = "AwaitCommitted_V2\n"
                }), "stage target_await.txt"), "stagedChange");
                var stagedAwaitWriteId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stagedAwaitWrite, "id", "stagedChangeId"), "stagedAwaitWriteId");

                var haltedRes = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = taskAwaitWriteId
                }), "resume taskAwaitWrite without grant");
                var haltedTask = JsonWire.UnwrapObject(haltedRes, "task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(haltedTask, "status"), "awaiting_approval"), "taskAwaitWrite halted at awaiting_approval");

                var awaitWriteGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["scope-path"] = "target_await.txt",
                    ["operation-id"] = "op-t522-await-w1",
                    ["task-id"] = taskAwaitWriteId,
                    ["step-id"] = stepAwaitWriteId
                }), "grant once write for taskAwaitWrite"), "grant");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(await GetTaskAsync(taskAwaitWriteId), "status"), "awaiting_approval"), "still awaiting_approval before direct work-commit");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedAwaitWriteId,
                    ["grant-id"] = JsonWire.GetString(awaitWriteGrant, "id", "grantId")
                }), "direct work-commit on halted awaiting_approval task");

                var afterDirectCommitTask = await GetTaskAsync(taskAwaitWriteId, cold: true);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(afterDirectCommitTask, "status"), "completed"), "taskAwaitWrite transitioned awaiting_approval -> completed on direct work-commit");
                ctx.Equal(JsonWire.GetInt32(JsonWire.GetArray(afterDirectCommitTask, "steps")[0], "executionCount"), 1, "executionCount == 1");

                // 3b. 1-step Command task + uncommitted task-level staged diff: command run -> awaiting_approval -> commit or deny staged diff -> completed
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = "."
                }), "grant project_scope command for 3b/3c");

                foreach (var (fileRel, opSuffix, resolveViaCommit) in new[]
                {
                    ("task_level_commit.txt", "commit", true),
                    ("task_level_deny.txt", "deny", false)
                })
                {
                    var tlTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                    {
                        ["action"] = "create",
                        ["project-id"] = pid,
                        ["title"] = $"Task-Level Staged {opSuffix}",
                        ["steps-json"] = JsonSerializer.Serialize(new object[]
                        {
                            new { title = "Echo cmd", kind = "command", operationId = $"op-t522-tl-cmd-{opSuffix}" }
                        })
                    }), $"create tlTask {opSuffix}"), "task");
                    var tlTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(tlTask, "id", "taskId"), $"tlTaskId {opSuffix}");
                    var tlStepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(tlTask, "steps")[0], "id", "stepId"), $"tlStepId {opSuffix}");

                    var tlStaged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["task-id"] = tlTaskId,
                        ["operation-id"] = $"op-t522-tl-stage-{opSuffix}",
                        ["path"] = fileRel,
                        ["content"] = $"Updated_{opSuffix}_V2\n"
                    }), $"stage task-level {fileRel}"), "stagedChange");
                    var tlStagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(tlStaged, "id", "stagedChangeId"), $"tlStagedId {opSuffix}");

                    var tlPrev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "preview",
                        ["project-id"] = pid,
                        ["task-id"] = tlTaskId,
                        ["step-id"] = tlStepId,
                        ["operation-id"] = $"op-t522-tl-cmd-{opSuffix}",
                        ["executable"] = ctx.MockWorkerExe,
                        ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", opSuffix }),
                        ["expected-effects"] = "Complete step while task-level staged diff remains open"
                    }), $"preview tlTask {opSuffix}"), "preview", "commandRun");

                    ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["command-run-id"] = JsonWire.GetString(tlPrev, "commandRunId", "id")
                    }), $"run tlTask {opSuffix}");

                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(await GetTaskAsync(tlTaskId), "status"), "awaiting_approval"), $"tlTask {opSuffix} entered awaiting_approval while task-level diff open");

                    if (resolveViaCommit)
                    {
                        var tlGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                        {
                            ["action"] = "record",
                            ["project-id"] = pid,
                            ["capability"] = "write",
                            ["scope-kind"] = "once",
                            ["decision"] = "allow",
                            ["scope-path"] = fileRel,
                            ["operation-id"] = $"op-t522-tl-stage-{opSuffix}",
                            ["task-id"] = tlTaskId
                        }), "grant once write for tlStaged"), "grant");
                        ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                        {
                            ["staged-id"] = tlStagedId,
                            ["grant-id"] = JsonWire.GetString(tlGrant, "id", "grantId")
                        }), "commit task-level staged diff");
                    }
                    else
                    {
                        ctx.RequireOk(await ctx.BatchAsync("work-deny", new Dictionary<string, string?>
                        {
                            ["staged-id"] = tlStagedId,
                            ["reason"] = "Discard open task-level diff"
                        }), "deny task-level staged diff");
                    }

                    var tlAfterResolve = await GetTaskAsync(tlTaskId, cold: true);
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(tlAfterResolve, "status"), "completed"), $"tlTask {opSuffix} transitioned awaiting_approval -> completed");
                }

                // 4. Reserved .kittex-trash isolation across Work and Explorer (including in-scope NTFS junction alias)
                var trashedResp = ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "trash",
                    ["path"] = "secret_to_trash.txt"
                }), "trash secret_to_trash.txt");
                ctx.Equal(JsonWire.GetBool(trashedResp, "trashed"), true, "secret_to_trash.txt moved to .kittex-trash");

                string trashDirOnDisk = Path.Combine(ctx.WorkspaceDir, ".kittex-trash");
                ctx.Require(Directory.Exists(trashDirOnDisk), ".kittex-trash directory exists on disk");
                string trashedEntryName = Directory.GetFiles(trashDirOnDisk)
                    .Select(Path.GetFileName)
                    .First(n => n is not null && !n.EndsWith(".meta.json", StringComparison.OrdinalIgnoreCase))!;
                string trashRelativeFile = $".kittex-trash/{trashedEntryName}";

                string trashAliasJunction = Path.Combine(ctx.WorkspaceDir, "trash_alias_junc");
                ctx.CreateDirectoryJunction(trashAliasJunction, trashDirOnDisk);
                try
                {
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record",
                        ["project-id"] = pid,
                        ["capability"] = "read",
                        ["scope-kind"] = "project_scope",
                        ["decision"] = "allow",
                        ["scope-path"] = "."
                    }), "grant root read");

                    // Normal root listing in Explorer and Work succeeds and hides .kittex-trash
                    var rootExplorerEntries = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = "."
                    }), "explorer-list ."), "entries");
                    ctx.Require(!rootExplorerEntries.Any(e => string.Equals(JsonWire.GetString(e, "name"), ".kittex-trash", StringComparison.OrdinalIgnoreCase)), "explorer-list . omits .kittex-trash");

                    var rootWorkReadEntries = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = ".",
                        ["mode"] = "list"
                    }), "work-read list ."), "entries");
                    ctx.Require(!rootWorkReadEntries.Any(e => string.Equals(JsonWire.GetString(e, "name"), ".kittex-trash", StringComparison.OrdinalIgnoreCase)), "work-read list . omits .kittex-trash");

                    // Direct .kittex-trash and junction-alias accesses reject with invalid_argument
                    ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = trashRelativeFile,
                        ["mode"] = "file"
                    }), "invalid_argument", "work-read file inside .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = ".kittex-trash",
                        ["mode"] = "list"
                    }), "invalid_argument", "work-read list .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = $"trash_alias_junc/{trashedEntryName}",
                        ["mode"] = "file"
                    }), "invalid_argument", "work-read file via NTFS junction alias to .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = "TRASH_ISOLATION_CANARY_9911",
                        ["path-prefix"] = ".kittex-trash"
                    }), "invalid_argument", "work-search --path-prefix .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = ".kittex-trash/injected.txt",
                        ["content"] = "injected"
                    }), "invalid_argument", "work-stage inside .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record",
                        ["project-id"] = pid,
                        ["capability"] = "read",
                        ["scope-kind"] = "project_scope",
                        ["decision"] = "allow",
                        ["scope-path"] = ".kittex-trash"
                    }), "invalid_argument", "work-grant --scope-path .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "preview",
                        ["project-id"] = pid,
                        ["executable"] = ctx.MockWorkerExe,
                        ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "no" }),
                        ["working-dir"] = ".kittex-trash",
                        ["expected-effects"] = "Attempt working-dir inside .kittex-trash"
                    }), "invalid_argument", "work-command preview --working-dir .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = ".kittex-trash"
                    }), "invalid_argument", "batch explorer-list --path .kittex-trash");

                    ctx.RequireError(await ctx.SingleAsync("explorer-list", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["relative-path"] = "trash_alias_junc"
                    }), "invalid_argument", "single explorer-list via NTFS junction alias to .kittex-trash");

                    // Verify zero .kittex-trash leakage into asset-list, search-query, or work-search root scan
                    var searchRootHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = "TRASH_ISOLATION_CANARY_9911",
                        ["path-prefix"] = "."
                    }), "work-search root for trashed canary"), "hits");
                    ctx.Equal(searchRootHits.Count, 0, "work-search root returned 0 hits from .kittex-trash or junction alias");

                    var ftsRootHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = "TRASH_ISOLATION_CANARY_9911",
                        ["reindex"] = "true"
                    }), "search-query for trashed canary"), "hits");
                    ctx.Equal(ftsRootHits.Count, 0, "search-query FTS5 returned 0 hits from .kittex-trash");

                    var listedAssets = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("asset-list", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid
                    }), "asset-list after trash checks"), "assets");
                    ctx.Require(
                        !listedAssets.Any(a => (JsonWire.GetString(a, "resolvedPath", "relativePath", "title") ?? "")
                            .Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase)),
                        "Zero .kittex-trash paths registered in asset-list");
                }
                finally
                {
                    UnlinkJunctionIfPresent(trashAliasJunction);
                }
            }),

        new(
            "T5-23",
            5,
            ["F4", "F5", "F6", "F7", "F8", "F9", "F11", "F12", "F13", "F14", "F15"],
            "End-to-end .kittex-trash preview/explorer-action/asset-import/relink/stage/project-root isolation across NTFS junction aliases, preview-cancel and step-remove awaiting_approval exits, and post-cancellation reconcile/undo/repeat-cancel journal immutability",
            async ctx =>
            {
                const string trashCanary = "TRASH_CANARY_SECRET_T523_8842";
                const string liveBaseline = "LIVE_BASELINE_T523_V1\n";
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "secret_trash.txt"), $"{trashCanary}\n", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "move_guard.txt"), "MOVE_GUARD_T523\n", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(ctx.WorkspaceDir, "live.txt"), liveBaseline, Utf8NoBom);

                string extSourceFile = Path.Combine(ctx.ExternalDir, "ext_relink_source.txt");
                await File.WriteAllTextAsync(extSourceFile, $"{trashCanary}\n", Utf8NoBom);

                var projResp = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Tier5 T5-23 Holistic Convergence Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "create T5-23 project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(projResp, "id", "projectId"), "projectId");

                var extAssetResp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "external_link",
                    ["source-path"] = extSourceFile
                }), "import valid external_link asset before moving/deleting source");
                var extAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(extAssetResp, "id", "assetId"), "extAssetId");
                File.Delete(extSourceFile);

                async Task<JsonElement> GetTaskAsync(string tid, bool cold = false)
                {
                    var r = cold
                        ? await ctx.SingleAsync("work-task", new Dictionary<string, string?> { ["action"] = "get", ["task-id"] = tid })
                        : await ctx.BatchAsync("work-task", new Dictionary<string, string?> { ["action"] = "get", ["task-id"] = tid });
                    return JsonWire.UnwrapObject(ctx.RequireOk(r, $"work-task get {tid}"), "task");
                }

                // 1. Holistic .kittex-trash isolation across preview-load, explorer-action, asset-import/relink, work-stage --content-file & project-create
                ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "trash",
                    ["path"] = "secret_trash.txt"
                }), "trash secret_trash.txt");
                ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "trash",
                    ["path"] = "move_guard.txt"
                }), "trash move_guard.txt");

                string trashDirOnDisk = Path.Combine(ctx.WorkspaceDir, ".kittex-trash");
                ctx.Require(Directory.Exists(trashDirOnDisk), ".kittex-trash directory exists");
                string trashedSecretName = Directory.GetFiles(trashDirOnDisk)
                    .Select(Path.GetFileName)
                    .First(n => n is not null &&
                                n.Contains("secret_trash", StringComparison.OrdinalIgnoreCase) &&
                                !n.EndsWith(".meta.json", StringComparison.OrdinalIgnoreCase))!;
                string trashedSecretFull = Path.Combine(trashDirOnDisk, trashedSecretName);
                string trashedMetaRel = $".kittex-trash/{trashedSecretName}.meta.json";
                string trashedDirectRel = $".kittex-trash/{trashedSecretName}";

                string trashAliasJunction = Path.Combine(ctx.WorkspaceDir, "trash_alias_junc");
                ctx.CreateDirectoryJunction(trashAliasJunction, trashDirOnDisk);
                try
                {
                    string trashedAliasRel = $"trash_alias_junc/{trashedSecretName}";
                    string trashedAliasFull = Path.Combine(trashAliasJunction, trashedSecretName);

                    void RequireNoCanary(CliResponse resp, string label)
                    {
                        ctx.Require(!resp.RawJson.Contains(trashCanary, StringComparison.Ordinal), $"{label}: zero canary leakage in raw JSON");
                    }

                    // preview-load (direct file, .meta.json, and NTFS junction alias across Batch & Single)
                    var prevDirectErr = await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = trashedDirectRel
                    });
                    ctx.RequireError(prevDirectErr, "invalid_argument", "preview-load direct .kittex-trash file");
                    RequireNoCanary(prevDirectErr, "preview-load direct");

                    var prevMetaErr = await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = trashedMetaRel
                    });
                    ctx.RequireError(prevMetaErr, "invalid_argument", "preview-load .kittex-trash .meta.json");
                    RequireNoCanary(prevMetaErr, "preview-load meta");

                    var prevAliasErr = await ctx.SingleAsync("preview-load", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = trashedAliasRel
                    });
                    ctx.RequireError(prevAliasErr, "invalid_argument", "single preview-load via trash_alias_junc");
                    RequireNoCanary(prevAliasErr, "preview-load alias");

                    // explorer-action reveal / rename / move / trash across direct & NTFS junction alias
                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "reveal",
                        ["path"] = trashedDirectRel
                    }), "invalid_argument", "explorer-action reveal direct .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "reveal",
                        ["path"] = trashedAliasRel
                    }), "invalid_argument", "explorer-action reveal via trash_alias_junc");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "rename",
                        ["path"] = trashedAliasRel,
                        ["target"] = "stolen.txt"
                    }), "invalid_argument", "explorer-action rename source via trash_alias_junc");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "rename",
                        ["path"] = "live.txt",
                        ["target"] = ".kittex-trash"
                    }), "invalid_rename_target", "explorer-action rename target .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "rename",
                        ["path"] = "live.txt",
                        ["target"] = "trash_alias_junc/injected.txt"
                    }), "invalid_rename_target", "explorer-action rename target inside trash_alias_junc");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "move",
                        ["path"] = trashedAliasRel,
                        ["target"] = "."
                    }), "invalid_argument", "explorer-action move out of trash_alias_junc");
                    ctx.Require(!File.Exists(Path.Combine(ctx.WorkspaceDir, trashedSecretName)), "trashed file was NOT exfiltrated to workspace root");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "move",
                        ["path"] = "live.txt",
                        ["target"] = "trash_alias_junc"
                    }), "invalid_argument", "explorer-action move live.txt into trash_alias_junc");
                    ctx.Require(File.Exists(Path.Combine(ctx.WorkspaceDir, "live.txt")) &&
                                !File.Exists(Path.Combine(trashDirOnDisk, "live.txt")),
                        "live.txt remained in workspace root and was NOT injected into .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "trash",
                        ["path"] = trashedDirectRel
                    }), "invalid_argument", "explorer-action trash direct .kittex-trash file");

                    ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "trash",
                        ["path"] = trashedAliasRel
                    }), "invalid_argument", "explorer-action trash via trash_alias_junc");

                    // asset-import (external_link, project_copy, library_reference), asset-relink, work-stage --content-file & project-create
                    foreach (string importMode in new[] { "external_link", "project_copy", "library_reference" })
                    {
                        var impDirect = await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                        {
                            ["project-id"] = pid,
                            ["mode"] = importMode,
                            ["source-path"] = trashedSecretFull
                        });
                        ctx.RequireError(impDirect, "invalid_argument", $"asset-import {importMode} direct .kittex-trash");
                        RequireNoCanary(impDirect, $"asset-import {importMode} direct");

                        var impAlias = await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                        {
                            ["project-id"] = pid,
                            ["mode"] = importMode,
                            ["source-path"] = trashedAliasFull
                        });
                        ctx.RequireError(impAlias, "invalid_argument", $"asset-import {importMode} via trash_alias_junc");
                        RequireNoCanary(impAlias, $"asset-import {importMode} alias");
                    }

                    ctx.RequireError(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                    {
                        ["asset-id"] = extAssetId,
                        ["new-path"] = trashedSecretFull
                    }), "invalid_argument", "asset-relink --new-path direct .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                    {
                        ["asset-id"] = extAssetId,
                        ["new-path"] = trashedAliasFull
                    }), "invalid_argument", "asset-relink --new-path via trash_alias_junc");

                    ctx.RequireError(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                    {
                        ["asset-id"] = extAssetId,
                        ["scan-dir"] = trashDirOnDisk
                    }), "invalid_argument", "asset-relink --scan-dir direct .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                    {
                        ["asset-id"] = extAssetId,
                        ["scan-dir"] = trashAliasJunction
                    }), "invalid_argument", "asset-relink --scan-dir via trash_alias_junc");

                    var stageFromTrashDirect = await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = "live.txt",
                        ["content-file"] = trashedSecretFull
                    });
                    ctx.RequireError(stageFromTrashDirect, "invalid_argument", "work-stage --content-file direct .kittex-trash");
                    RequireNoCanary(stageFromTrashDirect, "work-stage --content-file direct");

                    var stageFromTrashAlias = await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["path"] = "live.txt",
                        ["content-file"] = trashedAliasFull
                    });
                    ctx.RequireError(stageFromTrashAlias, "invalid_argument", "work-stage --content-file via trash_alias_junc");
                    RequireNoCanary(stageFromTrashAlias, "work-stage --content-file alias");

                    ctx.RequireError(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                    {
                        ["name"] = "Illegal Trash Root Direct",
                        ["root-path"] = trashDirOnDisk
                    }), "invalid_argument", "project-create --root-path inside .kittex-trash");

                    ctx.RequireError(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                    {
                        ["name"] = "Illegal Trash Root Alias",
                        ["root-path"] = trashAliasJunction
                    }), "invalid_argument", "project-create --root-path pointing to trash_alias_junc");

                    var ftsHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["query"] = trashCanary,
                        ["reindex"] = "true"
                    }), "search-query --reindex true for trashed canary"), "hits");
                    ctx.Equal(ftsHits.Count, 0, "0 FTS5 hits for trashed canary after reindex");

                    var listedAssets = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("asset-list", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid
                    }), "asset-list after trash probes"), "assets");
                    ctx.Require(
                        !listedAssets.Any(a => (JsonWire.GetString(a, "resolvedPath", "relativePath", "title") ?? "")
                            .Contains(".kittex-trash", StringComparison.OrdinalIgnoreCase)),
                        "Zero .kittex-trash paths registered in asset-list");

                    // Safely unlinking the leaf junction itself via explorer-action trash must succeed and preserve .kittex-trash contents
                    var unlinkAliasResp = ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "trash",
                        ["path"] = "trash_alias_junc"
                    }), "trash leaf junction trash_alias_junc");
                    ctx.Equal(JsonWire.GetBool(unlinkAliasResp, "trashed"), true, "trash_alias_junc junction unlinked");
                    ctx.Require(!Directory.Exists(trashAliasJunction), "trash_alias_junc unlinked from workspace");
                    ctx.Require(File.Exists(trashedSecretFull), "trashed file inside .kittex-trash preserved intact after junction unlink");
                }
                finally
                {
                    UnlinkJunctionIfPresent(trashAliasJunction);
                }

                // 2. AwaitingApproval exit transitions via direct work-command --action cancel and work-step --action remove (BUG-M4T5-10)
                // 2a. 1-step Command task halted at awaiting_approval -> cancel previewed command -> task.status == "failed"
                var haltedPrevTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Halted Preview Cancel Task",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new
                        {
                            title = "Ungranted command step",
                            kind = "command",
                            targetPath = ".",
                            operationId = "op-t523-halted-prev",
                            argumentsJson = JsonSerializer.Serialize(new
                            {
                                executable = ctx.MockWorkerExe,
                                arguments = new[] { "--mock-worker", "--echo", "halted" },
                                workingDirectory = ".",
                                expectedEffects = "Halt at awaiting_approval before grant"
                            })
                        }
                    })
                }), "create haltedPrevTask"), "task");
                var haltedPrevTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(haltedPrevTask, "id", "taskId"), "haltedPrevTaskId");

                var haltedResume = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = haltedPrevTaskId
                }), "resume haltedPrevTask to awaiting_approval");
                var haltedTaskAfterResume = JsonWire.UnwrapObject(haltedResume, "task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(haltedTaskAfterResume, "status"), "awaiting_approval"), "haltedPrevTask entered awaiting_approval");

                var haltedFull = await GetTaskAsync(haltedPrevTaskId);
                var haltedPreviewId = ctx.NotNullOrWhiteSpace(
                    JsonWire.GetString(JsonWire.GetArray(haltedFull, "commandRuns")[0], "commandRunId", "id"),
                    "haltedPreviewId");

                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["command-run-id"] = haltedPreviewId
                }), "cancel never-started previewed command on awaiting_approval task");

                var haltedAfterCancel = await GetTaskAsync(haltedPrevTaskId, cold: true);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(haltedAfterCancel, "status"), "failed"), "1-step halted preview cancel transitioned awaiting_approval -> failed");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(JsonWire.GetArray(haltedAfterCancel, "steps")[0], "status"), "cancelled"), "step[0] marked cancelled");

                // 2b. 1-step Command task + open task-level previewed command: step completes -> awaiting_approval -> cancel task-level preview -> completed
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = "."
                }), "grant project_scope command");

                var tlCmdTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Task-Level Preview Cancel Completion Task",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Step 0 echo", kind = "command", operationId = "op-t523-tl-step0" }
                    })
                }), "create tlCmdTask"), "task");
                var tlCmdTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(tlCmdTask, "id", "taskId"), "tlCmdTaskId");
                var tlCmdStep0Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(tlCmdTask, "steps")[0], "id", "stepId"), "tlCmdStep0Id");

                var openTaskPrev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = tlCmdTaskId,
                    ["operation-id"] = "op-t523-tl-open-prev",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "open-tl" }),
                    ["expected-effects"] = "Unstarted task-level preview holding awaiting_approval"
                }), "create open task-level preview"), "preview", "commandRun");
                var openTaskPrevId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(openTaskPrev, "commandRunId", "id"), "openTaskPrevId");

                var step0Prev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = tlCmdTaskId,
                    ["step-id"] = tlCmdStep0Id,
                    ["operation-id"] = "op-t523-tl-step0",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "step0-done" }),
                    ["expected-effects"] = "Complete step 0 while task-level preview remains open"
                }), "create step0 preview"), "preview", "commandRun");

                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = JsonWire.GetString(step0Prev, "commandRunId", "id")
                }), "run step 0 command");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(await GetTaskAsync(tlCmdTaskId), "status"), "awaiting_approval"), "tlCmdTask held in awaiting_approval by open task-level preview");

                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["command-run-id"] = openTaskPrevId
                }), "cancel open task-level preview");

                var tlCmdAfterCancel = await GetTaskAsync(tlCmdTaskId, cold: true);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(tlCmdAfterCancel, "status"), "completed"), "cancelling open task-level preview transitioned awaiting_approval -> completed");

                // 2c. RemoveWorkStep on [Note(completed), Write(awaiting_approval)] -> "completed" (+ staged artifact cancelled) and [Read(awaiting_approval)] -> "pending"
                var remCompTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Remove Halted Step -> Completed Task",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Completed note", kind = "note", operationId = "op-t523-rem-note" },
                        new { title = "Ungranted staged write", kind = "write", targetPath = "live.txt", operationId = "op-t523-rem-write" }
                    })
                }), "create remCompTask"), "task");
                var remCompTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(remCompTask, "id", "taskId"), "remCompTaskId");
                var remCompWriteStepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(remCompTask, "steps")[1], "id", "stepId"), "remCompWriteStepId");

                var remStaged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = remCompTaskId,
                    ["step-id"] = remCompWriteStepId,
                    ["operation-id"] = "op-t523-rem-write",
                    ["path"] = "live.txt",
                    ["content"] = "UNCOMMITTED_STAGED_BEFORE_REMOVE\n"
                }), "stage diff on step 1 before resume"), "stagedChange");
                var remStagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(remStaged, "id", "stagedChangeId"), "remStagedId");

                ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = remCompTaskId
                }), "resume remCompTask to awaiting_approval");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(await GetTaskAsync(remCompTaskId), "status"), "awaiting_approval"), "remCompTask entered awaiting_approval");

                ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "remove",
                    ["step-id"] = remCompWriteStepId
                }), "remove halted write step");

                string stagingDirOnDisk = Path.Combine(ctx.ProfileDir, "work-staging");
                if (Directory.Exists(stagingDirOnDisk))
                {
                    ctx.Require(
                        !Directory.GetFiles(stagingDirOnDisk).Any(f => Path.GetFileName(f).Contains(remStagedId, StringComparison.OrdinalIgnoreCase)),
                        "orphan staging .tmp file deleted on RemoveWorkStep");
                }

                var remCompAfter = await GetTaskAsync(remCompTaskId, cold: true);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(remCompAfter, "status"), "completed"), "removing halted step after completed sibling transitioned awaiting_approval -> completed");
                ctx.Require(
                    JsonWire.GetArray(remCompAfter, "stagedChanges").Any(sc =>
                        string.Equals(JsonWire.GetString(sc, "id", "stagedChangeId"), remStagedId, StringComparison.Ordinal) &&
                        JsonWire.TokenEquals(JsonWire.GetString(sc, "status"), "cancelled")),
                    "step-linked staged change cancelled on RemoveWorkStep");

                var remPendTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Remove Sole Halted Step -> Pending Task",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Ungranted sole read", kind = "read", targetPath = "live.txt", operationId = "op-t523-rem-sole" }
                    })
                }), "create remPendTask"), "task");
                var remPendTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(remPendTask, "id", "taskId"), "remPendTaskId");
                var remPendStepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(remPendTask, "steps")[0], "id", "stepId"), "remPendStepId");

                ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = remPendTaskId
                }), "resume remPendTask to awaiting_approval");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(await GetTaskAsync(remPendTaskId), "status"), "awaiting_approval"), "remPendTask entered awaiting_approval");

                ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "remove",
                    ["step-id"] = remPendStepId
                }), "remove sole halted step");

                var remPendAfter = await GetTaskAsync(remPendTaskId, cold: true);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(remPendAfter, "status"), "pending"), "removing sole halted step transitioned 0-step task awaiting_approval -> pending");
                ctx.Equal(JsonWire.GetArray(remPendAfter, "steps").Count, 0, "0 steps remain");

                // 3. Post-cancellation reconcile, repeat-cancel, and work-undo journal/timestamp immutability (BUG-M4T5-11)
                // 3a. Interrupted-command-then-cancelled task rejects reconcile in both Batch and Single modes with zero journal mutation
                var intThenCancTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Interrupted Command Then Cancelled Reconcile Guard Task",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Sleep command", kind = "command", operationId = "op-t523-int-cmd" }
                    })
                }), "create intThenCancTask"), "task");
                var intThenCancTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(intThenCancTask, "id", "taskId"), "intThenCancTaskId");
                var intThenCancStepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(intThenCancTask, "steps")[0], "id", "stepId"), "intThenCancStepId");

                var sleepPrev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = intThenCancTaskId,
                    ["step-id"] = intThenCancStepId,
                    ["operation-id"] = "op-t523-int-cmd",
                    ["executable"] = ctx.MockWorkerExe,
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--sleep-ms", "15000" }),
                    ["timeout-ms"] = "25000",
                    ["expected-effects"] = "Start in batch then close batch EOF to mark interrupted before task cancel"
                }), "preview sleep command"), "preview", "commandRun");

                var startedSleep = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "start",
                    ["command-run-id"] = JsonWire.GetString(sleepPrev, "commandRunId", "id")
                }), "start sleep command in batch");
                int sleepPid = JsonWire.GetInt32(startedSleep, "pid") ?? 0;

                await ctx.RestartAsync();
                if (sleepPid > 0)
                    await ctx.AssertProcessExitedAsync(sleepPid, TimeSpan.FromSeconds(5), "Sleep PID exited on batch EOF");

                ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["task-id"] = intThenCancTaskId
                }), "cancel interrupted task");

                var intCancBefore = await GetTaskAsync(intThenCancTaskId);
                int intCancHistBefore = JsonWire.GetArray(intCancBefore, "history").Count;
                long intCancUpdatedBefore = JsonWire.GetInt64(intCancBefore, "updatedUtc") ?? -1L;
                string intCancStepStatusBefore = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(intCancBefore, "steps")[0], "status"), "intCancStepStatusBefore");

                ctx.RequireError(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile",
                    ["task-id"] = intThenCancTaskId
                }), "invalid_step_state", "batch work-task reconcile on cancelled task");

                ctx.RequireError(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile",
                    ["task-id"] = intThenCancTaskId
                }), "invalid_step_state", "single work-task reconcile on cancelled task");

                var intCancAfter = await GetTaskAsync(intThenCancTaskId, cold: true);
                ctx.Equal(JsonWire.GetArray(intCancAfter, "history").Count, intCancHistBefore, "cancelled task history immutable across rejected reconcile");
                ctx.Equal(JsonWire.GetInt64(intCancAfter, "updatedUtc"), intCancUpdatedBefore, "cancelled task updatedUtc immutable across rejected reconcile");
                ctx.Equal(JsonWire.GetString(JsonWire.GetArray(intCancAfter, "steps")[0], "status"), intCancStepStatusBefore, "cancelled task step status immutable across rejected reconcile");

                // 3b. Pre-cancel committed write + task cancel -> repeat cancel & work-undo preserve cancelled journal/timestamp immutability
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow",
                    ["scope-path"] = "."
                }), "grant project_scope write");

                var undoCancTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Pre-Cancel Commit + Post-Cancel Undo & Repeat-Cancel Immutability Task",
                    ["steps-json"] = JsonSerializer.Serialize(new object[]
                    {
                        new { title = "Commit live.txt v2", kind = "write", targetPath = "live.txt", operationId = "op-t523-undo-s0" },
                        new { title = "Remaining note step", kind = "note", operationId = "op-t523-undo-s1" }
                    })
                }), "create undoCancTask"), "task");
                var undoCancTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(undoCancTask, "id", "taskId"), "undoCancTaskId");
                var undoCancStep0Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(undoCancTask, "steps")[0], "id", "stepId"), "undoCancStep0Id");

                const string committedLiveV2 = "LIVE_COMMITTED_BEFORE_CANCEL_T523_V2\n";
                var preCancelStaged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = undoCancTaskId,
                    ["step-id"] = undoCancStep0Id,
                    ["operation-id"] = "op-t523-undo-s0",
                    ["path"] = "live.txt",
                    ["content"] = committedLiveV2
                }), "stage live.txt v2 before cancel"), "stagedChange");
                var preCancelStagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(preCancelStaged, "id", "stagedChangeId"), "preCancelStagedId");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = preCancelStagedId
                }), "commit live.txt v2 before cancel");
                ctx.Equal(await File.ReadAllTextAsync(Path.Combine(ctx.WorkspaceDir, "live.txt"), Utf8NoBom), committedLiveV2, "live.txt updated to v2");

                ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["task-id"] = undoCancTaskId
                }), "cancel undoCancTask");

                var undoCancSnap = await GetTaskAsync(undoCancTaskId);
                int undoCancHistCount = JsonWire.GetArray(undoCancSnap, "history").Count;
                long undoCancUpdatedUtc = JsonWire.GetInt64(undoCancSnap, "updatedUtc") ?? -1L;
                ctx.Equal(
                    JsonWire.GetString(JsonWire.GetArray(undoCancSnap, "history")[^1], "eventKind"),
                    "task_cancelled",
                    "final event before repeat-cancel/undo is task_cancelled");

                ctx.RequireError(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile",
                    ["task-id"] = undoCancTaskId
                }), "invalid_step_state", "reconcile idle-cancelled task rejected");

                var repeatCancelResp = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["task-id"] = undoCancTaskId
                }), "repeat cancel on already-cancelled task");
                ctx.Equal(JsonWire.GetArray(repeatCancelResp, "cancelledStepIds").Count, 0, "repeat cancel reports 0 newly cancelled steps");

                var undoResp = ctx.RequireOk(await ctx.SingleAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = preCancelStagedId
                }), "cold work-undo on pre-cancel committed file change");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(undoResp, "status"), "undone"), "work-undo status == undone");
                ctx.Equal(await File.ReadAllTextAsync(Path.Combine(ctx.WorkspaceDir, "live.txt"), Utf8NoBom), liveBaseline, "work-undo restored baseline disk bytes");

                var undoCancAfter = await GetTaskAsync(undoCancTaskId, cold: true);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(undoCancAfter, "status"), "cancelled"), "undoCancTask remained cancelled");
                ctx.Equal(JsonWire.GetArray(undoCancAfter, "history").Count, undoCancHistCount, "cancelled task history count 100% immutable across reconcile/repeat-cancel/work-undo");
                ctx.Equal(JsonWire.GetInt64(undoCancAfter, "updatedUtc"), undoCancUpdatedUtc, "cancelled task updatedUtc 100% immutable across reconcile/repeat-cancel/work-undo");
                ctx.Equal(
                    JsonWire.GetString(JsonWire.GetArray(undoCancAfter, "history")[^1], "eventKind"),
                    "task_cancelled",
                    "final event remains task_cancelled after work-undo");
            }),
        ..M5AgenticTests.GetTier5Tests()
    ];

    private static void UnlinkJunctionIfPresent(string junctionPath)
    {
        try
        {
            if (Directory.Exists(junctionPath) &&
                (File.GetAttributes(junctionPath) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(junctionPath, recursive: false);
            }
        }
        catch
        {
        }
    }

    private static async Task<byte[]> ReadSharedBytesAsync(string path)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        await fs.CopyToAsync(ms);
        return ms.ToArray();
    }

    private static async Task AssertZeroSecretFormsInLiveDirectoryAsync(TestContext ctx, string dirPath, string secret)
    {
        byte[][] needles =
        [
            Encoding.UTF8.GetBytes(secret),
            Encoding.Unicode.GetBytes(secret),
            Encoding.BigEndianUnicode.GetBytes(secret),
            Encoding.ASCII.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(secret))),
            Encoding.ASCII.GetBytes(Convert.ToBase64String(Encoding.Unicode.GetBytes(secret)))
        ];

        string[] files = Directory.GetFiles(dirPath, "*", SearchOption.AllDirectories)
            .Where(static f => !f.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        ctx.Require(files.Length >= 2, $"Expected live profile files (conversations.db + test-vault.bin) in '{dirPath}'");

        foreach (string file in files)
        {
            byte[] bytes = await ReadSharedBytesAsync(file);
            foreach (byte[] needle in needles)
            {
                ctx.Require(bytes.AsSpan().IndexOf(needle) < 0,
                    $"Live file '{Path.GetFileName(file)}' leaked secret form for '{secret}'");
            }
        }
    }

    internal static string ResolveNativeSqlitePath(string targetExe, string repoRoot)
    {
        string targetDir = Path.GetDirectoryName(Path.GetFullPath(targetExe))!;
        string rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";

        string[] candidates =
        [
            Path.Combine(targetDir, "e_sqlite3.dll"),
            Path.Combine(targetDir, "runtimes", rid, "native", "e_sqlite3.dll"),
            Path.Combine(repoRoot, "artifacts", "win-x64", "e_sqlite3.dll"),
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "runtimes", rid, "native", "e_sqlite3.dll"),
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", rid, "e_sqlite3.dll")
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        throw new FileNotFoundException($"Could not locate native e_sqlite3.dll. Searched: {string.Join(", ", candidates)}");
    }

    internal sealed class NativeSqliteBindings
    {
        private const int SqliteOk = 0;
        private const int SqliteRow = 100;
        private const int SqliteOpenReadOnly = 0x00000001;
        private const int SqliteOpenReadWrite = 0x00000002;
        private const int SqliteOpenCreate = 0x00000004;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Sqlite3OpenV2Delegate(nint filenameUtf8, out nint ppDb, int flags, nint zVfs);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Sqlite3ExecDelegate(nint db, nint sqlUtf8, nint callback, nint arg, out nint errmsg);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void Sqlite3FreeDelegate(nint ptr);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Sqlite3PrepareV2Delegate(nint db, nint zSqlUtf8, int nByte, out nint ppStmt, out nint pzTail);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Sqlite3StepDelegate(nint pStmt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate long Sqlite3ColumnInt64Delegate(nint pStmt, int iCol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate nint Sqlite3ColumnTextDelegate(nint pStmt, int iCol);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Sqlite3FinalizeDelegate(nint pStmt);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int Sqlite3CloseV2Delegate(nint db);

        private readonly Sqlite3OpenV2Delegate _openV2;
        private readonly Sqlite3ExecDelegate _exec;
        private readonly Sqlite3FreeDelegate _free;
        private readonly Sqlite3PrepareV2Delegate _prepareV2;
        private readonly Sqlite3StepDelegate _step;
        private readonly Sqlite3ColumnInt64Delegate _columnInt64;
        private readonly Sqlite3ColumnTextDelegate _columnText;
        private readonly Sqlite3FinalizeDelegate _finalize;
        private readonly Sqlite3CloseV2Delegate _closeV2;

        private NativeSqliteBindings(nint libHandle)
        {
            _openV2 = Marshal.GetDelegateForFunctionPointer<Sqlite3OpenV2Delegate>(NativeLibrary.GetExport(libHandle, "sqlite3_open_v2"));
            _exec = Marshal.GetDelegateForFunctionPointer<Sqlite3ExecDelegate>(NativeLibrary.GetExport(libHandle, "sqlite3_exec"));
            _free = Marshal.GetDelegateForFunctionPointer<Sqlite3FreeDelegate>(NativeLibrary.GetExport(libHandle, "sqlite3_free"));
            _prepareV2 = Marshal.GetDelegateForFunctionPointer<Sqlite3PrepareV2Delegate>(NativeLibrary.GetExport(libHandle, "sqlite3_prepare_v2"));
            _step = Marshal.GetDelegateForFunctionPointer<Sqlite3StepDelegate>(NativeLibrary.GetExport(libHandle, "sqlite3_step"));
            _columnInt64 = Marshal.GetDelegateForFunctionPointer<Sqlite3ColumnInt64Delegate>(NativeLibrary.GetExport(libHandle, "sqlite3_column_int64"));
            _columnText = Marshal.GetDelegateForFunctionPointer<Sqlite3ColumnTextDelegate>(NativeLibrary.GetExport(libHandle, "sqlite3_column_text"));
            _finalize = Marshal.GetDelegateForFunctionPointer<Sqlite3FinalizeDelegate>(NativeLibrary.GetExport(libHandle, "sqlite3_finalize"));
            _closeV2 = Marshal.GetDelegateForFunctionPointer<Sqlite3CloseV2Delegate>(NativeLibrary.GetExport(libHandle, "sqlite3_close_v2"));
        }

        public static NativeSqliteBindings Load(string dllPath)
        {
            nint handle = NativeLibrary.Load(dllPath);
            return new NativeSqliteBindings(handle);
        }

        public void ExecuteScript(string dbPath, string sql)
        {
            nint db = Open(dbPath, SqliteOpenReadWrite | SqliteOpenCreate);
            try
            {
                nint sqlPtr = Marshal.StringToCoTaskMemUTF8(sql);
                try
                {
                    int rc = _exec(db, sqlPtr, nint.Zero, nint.Zero, out nint errPtr);
                    if (rc != SqliteOk)
                    {
                        string errMsg = errPtr != nint.Zero ? Marshal.PtrToStringUTF8(errPtr) ?? $"rc={rc}" : $"rc={rc}";
                        if (errPtr != nint.Zero)
                            _free(errPtr);
                        throw new InvalidOperationException($"sqlite3_exec failed on '{dbPath}': {errMsg}");
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(sqlPtr);
                }
            }
            finally
            {
                _ = _closeV2(db);
            }
        }

        public long QueryInt64(string dbPath, string sql)
        {
            nint db = Open(dbPath, SqliteOpenReadOnly);
            try
            {
                nint sqlPtr = Marshal.StringToCoTaskMemUTF8(sql);
                nint stmt = nint.Zero;
                try
                {
                    int rc = _prepareV2(db, sqlPtr, -1, out stmt, out _);
                    if (rc != SqliteOk)
                        throw new InvalidOperationException($"sqlite3_prepare_v2 failed (rc={rc}) for '{sql}'");

                    int stepRc = _step(stmt);
                    if (stepRc != SqliteRow)
                        throw new InvalidOperationException($"Expected row for '{sql}', got step rc={stepRc}");

                    return _columnInt64(stmt, 0);
                }
                finally
                {
                    if (stmt != nint.Zero)
                        _ = _finalize(stmt);
                    Marshal.FreeCoTaskMem(sqlPtr);
                }
            }
            finally
            {
                _ = _closeV2(db);
            }
        }

        public string? QueryString(string dbPath, string sql)
        {
            nint db = Open(dbPath, SqliteOpenReadOnly);
            try
            {
                nint sqlPtr = Marshal.StringToCoTaskMemUTF8(sql);
                nint stmt = nint.Zero;
                try
                {
                    int rc = _prepareV2(db, sqlPtr, -1, out stmt, out _);
                    if (rc != SqliteOk)
                        throw new InvalidOperationException($"sqlite3_prepare_v2 failed (rc={rc}) for '{sql}'");

                    int stepRc = _step(stmt);
                    if (stepRc != SqliteRow)
                        throw new InvalidOperationException($"Expected row for '{sql}', got step rc={stepRc}");

                    nint textPtr = _columnText(stmt, 0);
                    return textPtr == nint.Zero ? null : Marshal.PtrToStringUTF8(textPtr);
                }
                finally
                {
                    if (stmt != nint.Zero)
                        _ = _finalize(stmt);
                    Marshal.FreeCoTaskMem(sqlPtr);
                }
            }
            finally
            {
                _ = _closeV2(db);
            }
        }

        private nint Open(string dbPath, int flags)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
            nint pathPtr = Marshal.StringToCoTaskMemUTF8(Path.GetFullPath(dbPath));
            try
            {
                int rc = _openV2(pathPtr, out nint db, flags, nint.Zero);
                if (rc != SqliteOk || db == nint.Zero)
                {
                    if (db != nint.Zero)
                        _ = _closeV2(db);
                    throw new InvalidOperationException($"sqlite3_open_v2 failed (rc={rc}) on '{dbPath}'");
                }

                return db;
            }
            finally
            {
                Marshal.FreeCoTaskMem(pathPtr);
            }
        }

        public void MarkTaskAndStepsRunningForCrashSimulation(string wsDbPath, string taskId, params string[] stepIds)
        {
            string taskPk = QueryInt64(wsDbPath, "SELECT COUNT(*) FROM pragma_table_info('work_tasks') WHERE name = 'id';") > 0 ? "id" : "task_id";
            string stepPk = QueryInt64(wsDbPath, "SELECT COUNT(*) FROM pragma_table_info('work_steps') WHERE name = 'id';") > 0 ? "id" : "step_id";

            var sb = new StringBuilder();
            sb.AppendLine("PRAGMA busy_timeout = 2000;");
            string escTask = taskId.Replace("'", "''", StringComparison.Ordinal);
            sb.AppendLine($"UPDATE work_tasks SET status = 'running' WHERE {taskPk} = '{escTask}';");
            foreach (string sid in stepIds)
            {
                string escStep = sid.Replace("'", "''", StringComparison.Ordinal);
                sb.AppendLine($"UPDATE work_steps SET status = 'running' WHERE {stepPk} = '{escStep}';");
            }

            ExecuteScript(wsDbPath, sb.ToString());
        }
    }
}
