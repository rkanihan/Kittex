using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public static class Tier4ScenarioTests
{
    public static IReadOnlyList<E2ETestCase> GetTests() =>
    [
        new(
            "T4-01",
            4,
            ["F4", "F6", "F7", "F8", "F9", "F10"],
            "m4-accept full workflow: two projects sharing one library file, text & image annotations surviving restart, relinking moved external file, revision staleness flagging, private thread isolation, and forgotten memory purge",
            async ctx =>
            {
                // 1. Save connection for outbound-preview checks
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "accept-conn",
                    ["name"] = "Work OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "work_api"
                }), "save accept-conn");

                // 2. Create Project Alpha and Project Beta
                var alphaRoot = ctx.CreateSubdirectory("alpha-root");
                var betaRoot = ctx.CreateSubdirectory("beta-root");

                var pAlpha = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Project Alpha",
                    ["root-path"] = alphaRoot,
                    ["instructions"] = "AlphaInternalInstructions_Confidential"
                }), "create Project Alpha");
                var alphaId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pAlpha, "id"), "alphaId");

                var pBeta = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Project Beta",
                    ["root-path"] = betaRoot,
                    ["instructions"] = "BetaInternalInstructions"
                }), "create Project Beta");
                var betaId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pBeta, "id"), "betaId");

                // 3. Import shared library file into Alpha and attach same library-id to Beta
                var sharedDocSrc = Path.Combine(ctx.ExternalDir, "shared_handbook.md");
                var sharedBytes = Encoding.UTF8.GetBytes("# Kittex Shared Architecture\nReusable library spec across Alpha and Beta.");
                File.WriteAllBytes(sharedDocSrc, sharedBytes);

                var libAlpha = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["mode"] = "library",
                    ["source-path"] = sharedDocSrc
                }), "import library Alpha");
                var alphaSharedAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libAlpha, "assetId", "id"), "alphaSharedAssetId");
                var libraryItemId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libAlpha, "libraryItemId"), "libraryItemId");

                var libBeta = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId,
                    ["mode"] = "library",
                    ["library-id"] = libraryItemId
                }), "attach library Beta");
                var betaSharedAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libBeta, "assetId", "id"), "betaSharedAssetId");

                var libFiles = Directory.GetFiles(Path.Combine(ctx.ProfileDir, "library"), "*", SearchOption.AllDirectories)
                    .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                ctx.Equal(libFiles.Length, 1, "Zero physical duplication: exactly 1 blob in <profileDir>/library");

                // 4. Import PNG image into Beta & external linked text file into Alpha; save annotations on all
                var betaImgSrc = Path.Combine(betaRoot, "wireframe.png");
                File.WriteAllBytes(betaImgSrc, BinaryFixtures.Png1x1);
                var betaImgImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId,
                    ["mode"] = "copy",
                    ["source-path"] = betaImgSrc
                }), "import beta image");
                var betaImgAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(betaImgImp, "assetId", "id"), "betaImgAssetId");

                var extNotesPath = Path.Combine(ctx.ExternalDir, "external_roadmap.md");
                File.WriteAllText(extNotesPath, "Milestone 4 external linked roadmap notes v1.");
                var extLinkImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["mode"] = "link",
                    ["source-path"] = extNotesPath
                }), "link external_roadmap.md");
                var extAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(extLinkImp, "assetId", "id"), "extAssetId");

                var sharedAnn = ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["asset-id"] = alphaSharedAssetId,
                    ["kind"] = "text",
                    ["start-offset"] = "2",
                    ["end-offset"] = "28",
                    ["note"] = "Shared spec heading"
                }), "save shared text annotation");
                var sharedAnnId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(sharedAnn, "annotationId", "id"), "sharedAnnId");

                var extAnn = ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["asset-id"] = extAssetId,
                    ["kind"] = "text",
                    ["start-offset"] = "0",
                    ["end-offset"] = "11",
                    ["note"] = "Milestone 4 anchor"
                }), "save external text annotation");
                var extAnnId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(extAnn, "annotationId", "id"), "extAnnId");

                ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId,
                    ["asset-id"] = betaImgAssetId,
                    ["kind"] = "image",
                    ["x"] = "0.1",
                    ["y"] = "0.2",
                    ["width"] = "0.6",
                    ["height"] = "0.5",
                    ["note"] = "Composer region"
                }), "save beta image annotation");

                // 5. Pin two memories in Alpha, then forget one
                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = alphaId,
                    ["fact"] = "RetainedAlphaFact_KeepMe",
                    ["source-kind"] = "annotation",
                    ["source-id"] = sharedAnnId
                }), "pin retained memory");

                var doomedMem = ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = alphaId,
                    ["fact"] = "ForgottenAlphaFact_MustNeverReturn",
                    ["source-kind"] = "note",
                    ["source-id"] = "n-doomed"
                }), "pin doomed memory");
                var doomedMemId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(doomedMem, "memoryId", "id"), "doomedMemId");

                var forgetRes = ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "forget",
                    ["memory-id"] = doomedMemId
                }), "forget doomed memory");
                ctx.Equal(JsonWire.GetBool(forgetRes, "forgotten"), true, "doomed memory forgotten");

                // 6. Cold restart #1: recover both projects, library references, and annotations
                await ctx.RestartAsync();

                var alphaAssetsAfterRestart = JsonWire.GetArray(
                    ctx.RequireOk(await ctx.BatchAsync("asset-list", new Dictionary<string, string?> { ["project-id"] = alphaId }), "alpha assets"),
                    "assets");
                var betaAssetsAfterRestart = JsonWire.GetArray(
                    ctx.RequireOk(await ctx.BatchAsync("asset-list", new Dictionary<string, string?> { ["project-id"] = betaId }), "beta assets"),
                    "assets");
                ctx.Equal(alphaAssetsAfterRestart.Count, 2, "Alpha recovered 2 assets");
                ctx.Equal(betaAssetsAfterRestart.Count, 2, "Beta recovered 2 assets");
                ctx.Require(
                    betaAssetsAfterRestart.Any(a => JsonWire.GetString(a, "assetId", "id") == betaSharedAssetId && JsonWire.GetString(a, "displayLabel") == "Shared library"),
                    "Beta recovered shared library asset");

                var betaAnnsAfterRestart = JsonWire.GetArray(
                    ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?> { ["project-id"] = betaId }), "beta annotations"),
                    "annotations");
                ctx.Equal(betaAnnsAfterRestart.Count, 1, "Beta image annotation survived restart");
                ctx.Equal(JsonWire.GetBool(betaAnnsAfterRestart[0], "isStale"), false, "Beta image annotation is not stale");

                // 7. Move external linked file -> detect missing_external -> scan & relink -> modify & flag stale annotation
                var movedFolder = ctx.CreateSubdirectory("relocated-external");
                var movedExtPath = Path.Combine(movedFolder, "roadmap_relocated.md");
                File.Move(extNotesPath, movedExtPath);

                var missingRefresh = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = extAssetId
                }), "refresh moved external");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(missingRefresh, "healthStatus"), "missing_external"), "Detected missing_external");

                var scanCandidates = JsonWire.ExtractStringsOrSubProps(
                    JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                    {
                        ["asset-id"] = extAssetId,
                        ["scan-dir"] = movedFolder
                    }), "scan movedFolder"), "candidates"),
                    "path", "fullPath", "resolvedPath");
                ctx.Equal(scanCandidates.Count, 1, "Found relocated external file by hash");

                var relinked = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = extAssetId,
                    ["new-path"] = movedExtPath
                }), "relink movedExtPath");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(relinked, "healthStatus"), "ok"), "Relink restored healthStatus ok");

                File.WriteAllText(movedExtPath, "Milestone 4 external linked roadmap notes v2 — edited after relink!");
                var modRefresh = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = extAssetId
                }), "refresh edited external");
                ctx.Equal(JsonWire.GetInt32(modRefresh, "revisionNumber"), 2, "Revision incremented to 2");

                var alphaAnns = JsonWire.GetArray(
                    ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?> { ["project-id"] = alphaId }), "alpha annotations"),
                    "annotations");
                var extAnnAfterEdit = alphaAnns.First(a => JsonWire.GetString(a, "annotationId", "id") == extAnnId);
                var sharedAnnAfterEdit = alphaAnns.First(a => JsonWire.GetString(a, "annotationId", "id") == sharedAnnId);
                ctx.Equal(JsonWire.GetBool(extAnnAfterEdit, "isStale"), true, "Edited external asset annotation flagged isStale=true");
                ctx.Equal(JsonWire.GetBool(sharedAnnAfterEdit, "isStale"), false, "Unchanged library asset annotation stays isStale=false");

                // 8. Verify private thread sends ONLY explicitly selected context & forgotten memory stays purged
                var privThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["title"] = "Alpha Private Session",
                    ["private"] = "true"
                }), "create private thread");
                var privTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(privThread, "threadId"), "privTid");

                var privPreview = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = privTid,
                    ["connection-id"] = "accept-conn",
                    ["prompt"] = "Review only shared handbook",
                    ["asset-ids"] = alphaSharedAssetId
                }), "outbound-preview private");

                ctx.Equal(JsonWire.GetBool(privPreview, "isPrivateThread"), true, "isPrivateThread == true");
                ctx.Require(string.IsNullOrEmpty(JsonWire.GetString(privPreview, "includedInstructions")), "Private thread omits Alpha instructions");
                ctx.Equal(JsonWire.GetArray(privPreview, "includedMemories").Count, 0, "Private thread omits Alpha project memories");
                var privAssets = JsonWire.GetArray(privPreview, "includedAssets");
                ctx.Equal(privAssets.Count, 1, "Private thread includes ONLY explicitly selected shared asset");

                var normThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["title"] = "Alpha Normal Session",
                    ["private"] = "false"
                }), "create normal thread");
                var normPreview = ctx.RequireOk(await ctx.SingleAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = JsonWire.GetString(normThread, "threadId"),
                    ["connection-id"] = "accept-conn",
                    ["prompt"] = "Check memories"
                }), "outbound-preview normal");

                var normMemFacts = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(normPreview, "includedMemories"), "factText", "fact");
                ctx.Require(normMemFacts.Contains("RetainedAlphaFact_KeepMe", StringComparer.Ordinal), "Retained memory included in normal thread");
                ctx.Require(!normMemFacts.Contains("ForgottenAlphaFact_MustNeverReturn", StringComparer.Ordinal), "Forgotten memory excluded");

                var ftsMemCheck = ctx.RequireOk(await ctx.SingleAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "search",
                    ["project-id"] = alphaId,
                    ["query"] = "ForgottenAlphaFact_MustNeverReturn"
                }), "memory search forgotten");
                ctx.Equal(JsonWire.GetArray(ftsMemCheck, "memories").Count, 0, "Forgotten memory stays out of retrieval after restart");
            }),

        new(
            "T4-02",
            4,
            ["F1", "F3", "F4", "F10"],
            "Multi-account personal-subscription quota exhaustion blocks automatic paid fallback until confirmed work-API switch and outbound preview",
            async ctx =>
            {
                const string workSecret = "sk-work-enterprise-vault-key-2026";

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "plus-sub",
                    ["name"] = "Personal ChatGPT Plus",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription",
                    ["lifecycle"] = "active"
                }), "save plus-sub");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "enterprise-api",
                    ["name"] = "Enterprise Work OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["access-kind"] = "native_chat",
                    ["billing-kind"] = "work_api",
                    ["api-key"] = workSecret
                }), "save enterprise-api");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Billing Transition Workspace",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = "Respect enterprise billing confirmation."
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var thread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Quota Transition Thread"
                }), "create thread");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(thread, "threadId"), "tid");

                // Exhaust subscription allowance
                var exhausted = ctx.RequireOk(await ctx.BatchAsync("connection-lifecycle", new Dictionary<string, string?>
                {
                    ["id"] = "plus-sub",
                    ["action"] = "exhaust-quota"
                }), "exhaust-quota");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(exhausted, "lifecycleState"), "quota_exhausted"), "plus-sub is quota_exhausted");

                // Unconfirmed fallback must be blocked
                var unconfirmed = await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "plus-sub",
                    ["to"] = "enterprise-api",
                    ["quota-exhausted"] = "true",
                    ["shared-turns"] = "6",
                    ["confirmed"] = "false"
                });
                var err = ctx.RequireError(unconfirmed, "confirmation_required", "unconfirmed paid fallback blocked");
                var hasPreview = JsonWire.TryGetProp(err, "preview", out var switchPreview) ||
                                 JsonWire.TryGetProp(unconfirmed.Root, "preview", out switchPreview);
                ctx.Require(hasPreview, "Switch confirmation preview returned");
                ctx.Equal(JsonWire.GetBool(switchPreview, "blocksAutomaticPaidFallback"), true, "blocksAutomaticPaidFallback == true");
                ctx.Equal(JsonWire.GetInt32(switchPreview, "sharedContextTurnCount", "sharedTurns"), 6, "sharedContextTurnCount == 6");

                // Explicit user confirmation completes switch
                var confirmed = ctx.RequireOk(await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "plus-sub",
                    ["to"] = "enterprise-api",
                    ["quota-exhausted"] = "true",
                    ["shared-turns"] = "6",
                    ["confirmed"] = "true"
                }), "confirmed switch");
                ctx.Equal(JsonWire.GetString(confirmed, "activeConnectionId"), "enterprise-api", "Switched to enterprise-api");

                // Outbound preview reflects new Work API destination before sending
                var outPrev = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "enterprise-api",
                    ["prompt"] = "Continue work session on API"
                }), "outbound-preview on enterprise-api");
                var destLabel = ctx.NotNullOrWhiteSpace(JsonWire.GetString(outPrev, "destinationLabel"), "destinationLabel");
                ctx.Require(
                    destLabel.Contains("Enterprise", StringComparison.OrdinalIgnoreCase) ||
                    destLabel.Contains("Work", StringComparison.OrdinalIgnoreCase) ||
                    destLabel.Contains("openai", StringComparison.OrdinalIgnoreCase),
                    $"Destination label '{destLabel}' identifies Work API destination");

                await ctx.RestartAsync();
                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, workSecret);
            }),

        new(
            "T4-03",
            4,
            ["F1", "F2", "F6", "F8", "F10"],
            "Local loopback OpenAI-compatible server progressive capability upgrade, workspace asset outbound preview, SSE streaming, and redirect guard",
            async ctx =>
            {
                var loopback = ctx.StartLoopbackServer();
                var untrusted = ctx.StartLoopbackServer();
                const string localKey = "sk-local-engine-secret-5511";

                loopback.ConfigureModelsAndCapabilities(
                    models: ["llama-local-8b"],
                    capabilities: new LoopbackCapabilities(Text: true, Streaming: true, Vision: false, Attachments: false, Tools: false));
                loopback.ConfigureStreamReply(["Baseline ", "local ", "stream ", "ok."]);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "local-engine",
                    ["name"] = "Local Engine",
                    ["provider"] = "compatible",
                    ["model"] = "llama-local-8b",
                    ["endpoint-url"] = loopback.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["api-key"] = localKey
                }), "save local-engine");

                var probe1 = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?> { ["id"] = "local-engine" }), "probe 1");
                JsonWire.TryGetProp(probe1, "capabilities", out var caps1);
                ctx.Equal(JsonWire.GetBool(caps1, "vision"), false, "Initially vision=false");
                ctx.Equal(JsonWire.GetBool(caps1, "tools"), false, "Initially tools=false");

                var stream1 = ctx.RequireOk(await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "local-engine",
                    ["prompt"] = "Ping baseline"
                }), "stream 1");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stream1, "threadId"), "tid");
                ctx.Equal(JsonWire.GetString(stream1, "replyText"), "Baseline local stream ok.", "Baseline stream reply");

                // Upgrade capabilities on loopback server
                loopback.ConfigureModelsAndCapabilities(
                    models: ["llama-local-8b", "llava-local-vision"],
                    capabilities: new LoopbackCapabilities(Text: true, Streaming: true, Vision: true, Attachments: true, Tools: true));

                var probe2 = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?> { ["id"] = "local-engine" }), "probe 2");
                JsonWire.TryGetProp(probe2, "capabilities", out var caps2);
                ctx.Equal(JsonWire.GetBool(caps2, "vision"), true, "Upgraded vision=true");
                ctx.Equal(JsonWire.GetBool(caps2, "attachments"), true, "Upgraded attachments=true");
                ctx.Equal(JsonWire.GetBool(caps2, "tools"), true, "Upgraded tools=true");

                // Create workspace image & text assets, preview them, and attach to outbound preview
                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Local Multimodal Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imgPath = Path.Combine(ctx.WorkspaceDir, "chart.webp");
                File.WriteAllBytes(imgPath, BinaryFixtures.Webp1x1);
                var imgImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = imgPath
                }), "import webp");
                var imgAid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imgImp, "assetId", "id"), "imgAid");

                var imgPrev = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "chart.webp"
                }), "preview webp");
                ctx.Equal(JsonWire.GetInt32(imgPrev, "imageWidth"), 1, "WebP width == 1");

                var pThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Multimodal Turn"
                }), "thread");
                var outPrev = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = JsonWire.GetString(pThread, "threadId"),
                    ["connection-id"] = "local-engine",
                    ["prompt"] = "Inspect chart.webp",
                    ["asset-ids"] = imgAid
                }), "outbound-preview with webp");
                ctx.Equal(JsonWire.GetArray(outPrev, "includedAssets").Count, 1, "chart.webp included in outbound preview");

                // Reconfigure loopback to cross-origin redirect -> must fail with origin_mismatch and zero leak
                loopback.ConfigureRedirect(302, $"{untrusted.BaseUrl}/v1/chat/completions");
                var redirectAttempt = await ctx.SingleAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "local-engine",
                    ["thread-id"] = tid,
                    ["prompt"] = "Attempt redirect"
                });
                ctx.RequireError(redirectAttempt, "origin_mismatch", "redirect blocked");
                ctx.Equal(untrusted.Requests.Count, 0, "Zero requests/credentials sent to untrusted redirect origin");
            }),

        new(
            "T4-04",
            4,
            ["F4", "F6", "F8", "F9", "F10"],
            "End-to-end project FTS5 indexing, annotation-sourced memory pinning, JSON & Markdown export, and atomic forget purge across restart",
            async ctx =>
            {
                const string docToken = "NebulaBridgeTokenizer_AssetToken";
                const string memToken = "VelvetOrbitInvariant_MemoryToken";

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "fts-conn",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Knowledge Retrieval Workspace",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var specFile = Path.Combine(ctx.WorkspaceDir, "retrieval_spec.md");
                File.WriteAllText(specFile, $"# Retrieval Spec\nThe {docToken} indexes workspace documents cleanly.");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = specFile
                }), "import spec");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "aid");

                var ann = ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "0",
                    ["end-offset"] = "16",
                    ["note"] = "Verified retrieval header"
                }), "save annotation");
                var annId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ann, "annotationId", "id"), "annId");

                var pinned = ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = $"Remember {memToken} from lab review.",
                    ["source-kind"] = "annotation",
                    ["source-id"] = annId,
                    ["source-label"] = "retrieval_spec.md"
                }), "pin memory");
                var mid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pinned, "memoryId", "id"), "mid");

                // FTS search finds document token & memory search finds memory token
                var docHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = docToken
                }), "search docToken"), "hits");
                ctx.Require(docHits.Count >= 1, "Workspace FTS5 finds docToken");

                var memHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "search",
                    ["project-id"] = pid,
                    ["query"] = memToken
                }), "search memToken"), "memories");
                ctx.Equal(memHits.Count, 1, "Memory FTS5 finds memToken");

                // Export JSON and Markdown
                var expJson = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "export",
                    ["project-id"] = pid,
                    ["format"] = "json"
                }), "export json"), "exportedContent"), "json content");
                using (var doc = JsonDocument.Parse(expJson))
                {
                    ctx.Require(doc.RootElement.ValueKind is JsonValueKind.Array or JsonValueKind.Object, "Valid JSON export");
                }
                ctx.Contains(expJson, memToken, "JSON export includes memToken");

                var expMd = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "export",
                    ["project-id"] = pid,
                    ["format"] = "markdown"
                }), "export md"), "exportedContent"), "md content");
                ctx.Contains(expMd, memToken, "Markdown export includes memToken");

                // Forget memory and verify purge before & after cold restart
                ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "forget",
                    ["memory-id"] = mid
                }), "forget memory");

                await ctx.RestartAsync();

                ctx.Equal(JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid
                }), "list after forget"), "memories").Count, 0, "Zero memories in list");

                ctx.Equal(JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "search",
                    ["project-id"] = pid,
                    ["query"] = memToken
                }), "memory search after forget"), "memories").Count, 0, "Zero memories in memory_fts");

                ctx.Equal(JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = memToken
                }), "workspace search memToken"), "hits").Count, 0, "Zero workspace hits for forgotten memToken");

                var thread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Post-Forget Thread"
                }), "thread");
                var outPrev = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = JsonWire.GetString(thread, "threadId"),
                    ["connection-id"] = "fts-conn",
                    ["prompt"] = "Check context"
                }), "outbound-preview");
                ctx.DoesNotContain(outPrev.GetRawText(), memToken, "Forgotten memory absent from outbound preview");
            }),

        new(
            "T4-05",
            4,
            ["F4", "F5", "F6", "F7", "F8"],
            "Scoped explorer lazy list, filter, rename, move, junction confinement, trash, and OS reveal + external linked asset revision & relink lifecycle",
            async ctx =>
            {
                var docsDir = Path.Combine(ctx.WorkspaceDir, "docs");
                var srcDir = Path.Combine(ctx.WorkspaceDir, "src");
                Directory.CreateDirectory(docsDir);
                Directory.CreateDirectory(srcDir);
                File.WriteAllText(Path.Combine(docsDir, "spec_alpha.md"), "# Alpha Spec");
                File.WriteAllText(Path.Combine(srcDir, "Engine.cs"), "public class Engine {}");
                File.WriteAllText(Path.Combine(ctx.WorkspaceDir, "scratch.txt"), "temporary note");

                var outsideProtected = Path.Combine(ctx.ExternalDir, "outside_protected.txt");
                File.WriteAllText(outsideProtected, "protected");
                ctx.CreateDirectoryJunction(Path.Combine(ctx.WorkspaceDir, "ext_junction"), ctx.ExternalDir);

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Explorer Lifecycle Project",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                // 1. Lazy root listing
                var rootEntries = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid
                }), "list root"), "entries");
                var rootNames = JsonWire.ExtractStringsOrSubProps(rootEntries, "name");
                ctx.Require(rootNames.Contains("docs", StringComparer.Ordinal) && rootNames.Contains("src", StringComparer.Ordinal), "Root lists docs & src");
                ctx.Require(!rootNames.Contains("Engine.cs", StringComparer.Ordinal), "Root does not eagerly flatten src/Engine.cs");

                // 2. Filter
                var filtered = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("explorer-filter", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "spec_alpha"
                }), "filter"), "entries");
                ctx.Equal(filtered.Count, 1, "Filter matched spec_alpha.md");

                // 3. Rename & Move inside workspace
                ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "rename",
                    ["path"] = "scratch.txt",
                    ["target"] = "notes_renamed.txt"
                }), "rename");
                ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "move",
                    ["path"] = "notes_renamed.txt",
                    ["target"] = "docs"
                }), "move");
                ctx.Require(File.Exists(Path.Combine(docsDir, "notes_renamed.txt")), "Moved into docs/notes_renamed.txt");

                // 4. Escape & junction attempts rejected
                ctx.RequireError(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "move",
                    ["path"] = Path.Combine("docs", "notes_renamed.txt"),
                    ["target"] = "../external"
                }), "outside_workspace_scope", "move outside root blocked");

                ctx.RequireError(await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "ext_junction"
                }), "outside_workspace_scope", "junction escape blocked");

                // 5. Reveal & Trash
                var reveal = ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "reveal",
                    ["path"] = Path.Combine("src", "Engine.cs")
                }), "reveal");
                ctx.Contains(JsonWire.GetString(reveal, "revealExecutable"), "explorer.exe", "revealExecutable", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(JsonWire.GetString(reveal, "revealArguments"), "/select", "revealArguments", StringComparison.OrdinalIgnoreCase);

                var trashed = ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "trash",
                    ["path"] = Path.Combine("docs", "notes_renamed.txt")
                }), "trash");
                ctx.Equal(JsonWire.GetBool(trashed, "trashed"), true, "trashed == true");
                ctx.Require(!File.Exists(Path.Combine(docsDir, "notes_renamed.txt")), "Trashed file removed from docs/");

                // 6. External linked asset edit, move, and relink
                var extDataPath = Path.Combine(ctx.ExternalDir, "dataset.csv");
                File.WriteAllText(extDataPath, "id,val\n1,alpha\n");
                var extImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = extDataPath
                }), "link dataset.csv");
                var extAid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(extImp, "assetId", "id"), "extAid");

                File.WriteAllText(extDataPath, "id,val\n1,alpha\n2,beta\n");
                var rev2 = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?> { ["asset-id"] = extAid }), "refresh rev2");
                ctx.Equal(JsonWire.GetInt32(rev2, "revisionNumber"), 2, "dataset.csv at revision 2");

                var relocatedDir = ctx.CreateSubdirectory("dataset-relocated");
                var newExtPath = Path.Combine(relocatedDir, "dataset_moved.csv");
                File.Move(extDataPath, newExtPath);

                var miss = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?> { ["asset-id"] = extAid }), "refresh missing");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(miss, "healthStatus"), "missing_external"), "missing_external detected");

                var scan = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = extAid,
                    ["scan-dir"] = relocatedDir
                }), "scan relocatedDir");
                var cands = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(scan, "candidates"), "path", "fullPath", "resolvedPath");
                ctx.Equal(cands.Count, 1, "Candidate found");

                var relinked = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = extAid,
                    ["new-path"] = newExtPath
                }), "relink dataset");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(relinked, "healthStatus"), "ok"), "Relink restored ok");
                ctx.Equal(JsonWire.GetInt32(relinked, "revisionNumber"), 2, "Revision lineage preserved across relink");
            }),

        new(
            "T4-06",
            4,
            ["F1", "F3", "F10"],
            "Full mathematical & live-task gate audit across development-checklist.html, development-plan.html, provider-verification-matrix.html, and Kittex.exe",
            ctx =>
            {
                var checklistPath = Path.Combine(ctx.RepoRoot, "docs", "development-checklist.html");
                var planPath = Path.Combine(ctx.RepoRoot, "docs", "development-plan.html");
                var matrixPath = Path.Combine(ctx.RepoRoot, "docs", "provider-verification-matrix.html");
                var publishedExe = Path.Combine(ctx.RepoRoot, "artifacts", "win-x64", "Kittex.exe");
                var exePath = File.Exists(ctx.TargetExe) ? ctx.TargetExe : publishedExe;

                ctx.Require(File.Exists(checklistPath), "development-checklist.html exists");
                ctx.Require(File.Exists(planPath), "development-plan.html exists");
                ctx.Require(File.Exists(matrixPath), "provider-verification-matrix.html exists");
                ctx.Require(File.Exists(exePath), "Target Kittex.exe exists");

                var parsed = ChecklistAuditor.ParseChecklistFile(checklistPath);
                ctx.Equal(parsed.TaskCountText, "157 of 174 tasks complete", "#task-count exact text");
                ctx.Equal(parsed.MilestoneCountText, "8 of 11 milestones complete", "#milestone-count exact text");
                ctx.Equal(parsed.ProgressValue, 157, "progress.value == 157");
                ctx.Equal(parsed.ProgressMax, 174, "progress.max == 174");
                ctx.Equal(parsed.Checkboxes.Count, 174, "174 total checkboxes");
                ctx.Equal(parsed.Checkboxes.Values.Count(static c => c), 157, "157 total checked checkboxes");

                foreach (var (mId, (done, total)) in ChecklistAuditor.ExpectedMilestoneCounts)
                {
                    ctx.Require(parsed.MilestoneSummaryCounts.TryGetValue(mId, out var summary), $"Milestone {mId} summary exists");
                    ctx.Equal(summary, $"{done} of {total} complete", $"Milestone {mId} count parity");
                }

                foreach (var checkedId in ChecklistAuditor.ExpectedCheckedTaskIds)
                {
                    ctx.Require(parsed.Checkboxes.TryGetValue(checkedId, out var isChecked), $"Checkbox '{checkedId}' found in checklist");
                    ctx.Equal(isChecked, true, $"Expected '{checkedId}' to be checked");
                }

                foreach (var uncheckedId in ChecklistAuditor.ExpectedUncheckedTaskIds)
                {
                    ctx.Require(parsed.Checkboxes.TryGetValue(uncheckedId, out var isChecked), $"Checkbox '{uncheckedId}' found in checklist");
                    ctx.Equal(isChecked, false, $"Expected '{uncheckedId}' to remain UNCHECKED");
                }

                var planHtml = File.ReadAllText(planPath, Encoding.UTF8);
                for (var m = 0; m <= 10; m++)
                {
                    ctx.Contains(planHtml, $"id=\"m{m}\"", $"development-plan.html contains anchor #m{m}");
                }

                var matrixHtml = File.ReadAllText(matrixPath, Encoding.UTF8);
                ctx.Contains(matrixHtml, "<table", "Matrix contains HTML table", StringComparison.OrdinalIgnoreCase);
                foreach (var provider in new[] { "OpenAI", "Codex", "Claude", "Gemini", "DeepSeek", "Grok" })
                {
                    ctx.Contains(matrixHtml, provider, $"Matrix covers {provider}", StringComparison.OrdinalIgnoreCase);
                }

                var exeInfo = new FileInfo(exePath);
                ctx.Require(exeInfo.Length > 100_000, $"Kittex.exe size ({exeInfo.Length}) > 100 KB");
                using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                ctx.Equal(fs.ReadByte(), (int)'M', "PE MZ[0]");
                ctx.Equal(fs.ReadByte(), (int)'Z', "PE MZ[1]");

                return Task.CompletedTask;
            }),

        new(
            "T4-07",
            4,
            ["F4", "F7", "F11", "F12", "F13", "F15"],
            "m5-accept end-to-end acceptance workflow: scoped read/search, editable plan, staged diff review & atomic commit, FileRevision increment, undo & re-apply, write denial, concurrent external edit conflict, cross-project isolation, crash-window reconciliation, and single execution",
            async ctx =>
            {
                // 1. Projects & Baseline
                var alphaRoot = ctx.CreateSubdirectory("alpha-root");
                var betaRoot = ctx.CreateSubdirectory("beta-root");
                Directory.CreateDirectory(Path.Combine(alphaRoot, "src"));

                const string v1Text = "// v1\npublic class Service { public int V => 1; }\n";
                const string v2Text = "// v2\npublic class Service { public int V => 2; }\n";
                var servicePath = Path.Combine(alphaRoot, "src", "service.cs");
                var alphaReadme = Path.Combine(alphaRoot, "README.md");
                var betaFile = Path.Combine(betaRoot, "beta.txt");

                await File.WriteAllTextAsync(servicePath, v1Text, new UTF8Encoding(false));
                await File.WriteAllTextAsync(alphaReadme, "# Alpha\nAlphaAcceptSearchToken_701\n", new UTF8Encoding(false));
                await File.WriteAllTextAsync(betaFile, "BetaIsolatedBaseline", new UTF8Encoding(false));
                var sha1 = ctx.ComputeFileSha256Hex(servicePath);
                var sha2 = BinaryFixtures.ComputeSha256Hex(Encoding.UTF8.GetBytes(v2Text));

                var alphaId = await ctx.CreateProjectAsync("Project Alpha", alphaRoot);
                var betaId = await ctx.CreateProjectAsync("Project Beta", betaRoot);

                var svcImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["mode"] = "link",
                    ["source-path"] = servicePath
                }), "import service.cs link");
                var serviceAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(svcImp, "assetId", "id"), "serviceAssetId");
                ctx.Equal(JsonWire.GetInt32(svcImp, "revisionNumber"), 1, "Initial revisionNumber == 1");

                // 2. Scoped Folder Inspection
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = alphaId,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant alpha read");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = alphaId,
                    ["capability"] = "search",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant alpha search");

                var dirList = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["path"] = "src",
                    ["mode"] = "list"
                }), "list src"), "read", "result");
                var srcEntries = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(dirList, "entries"), "name", "relativePath", "path");
                ctx.Require(srcEntries.Any(e => e.Contains("service.cs", StringComparison.OrdinalIgnoreCase)), "src listing includes service.cs");

                var fileInspect = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["path"] = "src/service.cs",
                    ["mode"] = "file"
                }), "read service.cs"), "read", "result");
                ctx.Equal(JsonWire.GetString(fileInspect, "sha256")?.ToLowerInvariant(), sha1, "Inspected sha256 == sha1");

                var searchRes = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["query"] = "AlphaAcceptSearchToken_701"
                }), "search AlphaAcceptSearchToken_701"), "search", "result");
                ctx.Require(JsonWire.GetArray(searchRes, "hits", "results").Count >= 1, "Scoped search found AlphaAcceptSearchToken_701");

                // 3. Editable Plan
                var alphaTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = alphaId,
                    ["title"] = "M5 Acceptance"
                }), "create alphaTask"), "task");
                var alphaTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(alphaTask, "id", "taskId"), "alphaTaskId");

                var sCommitId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = alphaTaskId, ["title"] = "Commit Draft", ["kind"] = "write", ["target-path"] = "src/service.cs", ["operation-id"] = "op-m5-1"
                }), "add sCommit"), "step"), "id", "stepId"), "sCommitId");
                var sReapplyId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = alphaTaskId, ["title"] = "Reapply v2", ["kind"] = "write", ["target-path"] = "src/service.cs", ["operation-id"] = "op-m5-2"
                }), "add sReapply"), "step"), "id", "stepId"), "sReapplyId");
                var sScratchId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = alphaTaskId, ["title"] = "Scratch Note", ["kind"] = "note"
                }), "add sScratch"), "step"), "id", "stepId"), "sScratchId");

                ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "update", ["step-id"] = sCommitId, ["title"] = "Commit Service v2"
                }), "update sCommit");
                ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "reorder", ["task-id"] = alphaTaskId, ["step-ids"] = JsonSerializer.Serialize(new[] { sCommitId, sReapplyId, sScratchId })
                }), "reorder plan");
                var remScratch = ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "remove", ["step-id"] = sScratchId
                }), "remove sScratch");
                ctx.Equal(JsonWire.GetBool(remScratch, "removed"), true, "sScratch removed");

                // 4. Stage, Diff & Atomic Commit
                var staged1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["task-id"] = alphaTaskId,
                    ["step-id"] = sCommitId,
                    ["operation-id"] = "op-m5-1",
                    ["path"] = "src/service.cs",
                    ["content"] = v2Text
                }), "stage v2"), "stagedChange", "staged");
                var staged1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged1, "id", "stagedChangeId"), "staged1Id");

                var diff1Data = ctx.RequireOk(await ctx.BatchAsync("work-diff", new Dictionary<string, string?>
                {
                    ["staged-id"] = staged1Id
                }), "diff staged1");
                var diff1Obj = JsonWire.UnwrapObject(diff1Data, "stagedChange", "staged");
                ctx.Equal(JsonWire.GetBool(diff1Obj, "liveMatchesSource") ?? JsonWire.GetBool(diff1Data, "liveMatchesSource"), true, "liveMatchesSource == true");
                ctx.Contains(JsonWire.GetString(diff1Obj, "diffText") ?? JsonWire.GetString(diff1Data, "diffText"), "-// v1", "diff removes v1");
                ctx.Contains(JsonWire.GetString(diff1Obj, "diffText") ?? JsonWire.GetString(diff1Data, "diffText"), "+// v2", "diff adds v2");
                ctx.Equal(await File.ReadAllTextAsync(servicePath), v1Text, "Live disk untouched before commit");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = alphaId, ["capability"] = "write", ["scope-kind"] = "once", ["decision"] = "allow",
                    ["operation-id"] = "op-m5-1", ["task-id"] = alphaTaskId, ["step-id"] = sCommitId
                }), "grant op-m5-1");

                var cm1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = staged1Id
                }), "commit staged1"), "commit", "stagedChange");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(cm1, "status"), "committed"), "staged1 committed");
                ctx.Equal(JsonWire.GetInt32(cm1, "executionCount"), 1, "staged1 executionCount == 1");

                var refV2 = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = serviceAssetId
                }), "refresh serviceAssetId v2");
                ctx.Equal(JsonWire.GetInt32(refV2, "revisionNumber"), 2, "revisionNumber == 2");
                ctx.Equal(JsonWire.GetString(refV2, "sha256")?.ToLowerInvariant(), sha2, "asset sha256 == sha2");

                // 5. Undo & Re-apply
                var undo1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = staged1Id
                }), "undo staged1"), "undo", "stagedChange");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(undo1, "status"), "undone"), "staged1 undone");
                ctx.Equal(JsonWire.GetString(undo1, "restoredSha256")?.ToLowerInvariant(), sha1, "restoredSha256 == sha1");
                ctx.Equal(await File.ReadAllTextAsync(servicePath), v1Text, "Disk reverted to v1Text");

                var stagedReapply = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId, ["task-id"] = alphaTaskId, ["step-id"] = sReapplyId,
                    ["operation-id"] = "op-m5-2", ["path"] = "src/service.cs", ["content"] = v2Text
                }), "stage reapply"), "stagedChange", "staged");
                var stagedReapplyId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stagedReapply, "id", "stagedChangeId"), "stagedReapplyId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = alphaId, ["capability"] = "write", ["scope-kind"] = "once", ["decision"] = "allow",
                    ["operation-id"] = "op-m5-2", ["task-id"] = alphaTaskId, ["step-id"] = sReapplyId
                }), "grant op-m5-2");

                var cm2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedReapplyId
                }), "commit reapply"), "commit", "stagedChange");
                ctx.Equal(JsonWire.GetInt32(cm2, "executionCount"), 1, "reapply executionCount == 1");
                ctx.Equal(ctx.ComputeFileSha256Hex(servicePath), sha2, "Disk updated back to sha2");
                var refV3 = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = serviceAssetId
                }), "refresh after reapply");
                ctx.Require((JsonWire.GetInt32(refV3, "revisionNumber") ?? 0) >= 3, "revisionNumber >= 3 after undo + reapply");

                // 6. Write Denial
                var sDenyId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = alphaTaskId, ["title"] = "Denied Edit", ["kind"] = "write", ["target-path"] = "src/service.cs", ["operation-id"] = "op-m5-3"
                }), "add sDeny"), "step"), "id", "stepId"), "sDenyId");
                var stagedDeny = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId, ["task-id"] = alphaTaskId, ["step-id"] = sDenyId,
                    ["operation-id"] = "op-m5-3", ["path"] = "src/service.cs", ["content"] = "// denied\n"
                }), "stage denied"), "stagedChange", "staged");
                var stagedDenyId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stagedDeny, "id", "stagedChangeId"), "stagedDenyId");

                var denyRes = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-deny", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedDenyId, ["reason"] = "Rejected"
                }), "work-deny"), "stagedChange");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(denyRes, "status"), "denied"), "status == denied");
                ctx.Equal(ctx.ComputeFileSha256Hex(servicePath), sha2, "Disk still sha2 after denial");

                // 7. Concurrent External Edit Conflict
                var sConflictId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = alphaTaskId, ["title"] = "Conflicting Edit", ["kind"] = "write", ["target-path"] = "src/service.cs", ["operation-id"] = "op-m5-4"
                }), "add sConflict"), "step"), "id", "stepId"), "sConflictId");
                var stagedConflict = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId, ["task-id"] = alphaTaskId, ["step-id"] = sConflictId,
                    ["operation-id"] = "op-m5-4", ["path"] = "src/service.cs", ["content"] = "// staged v3\n"
                }), "stage conflict"), "stagedChange", "staged");
                var stagedConflictId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stagedConflict, "id", "stagedChangeId"), "stagedConflictId");

                const string extHotfix = "// external concurrent edit v2.5\n";
                await File.WriteAllTextAsync(servicePath, extHotfix, new UTF8Encoding(false));
                var shaExt = ctx.ComputeFileSha256Hex(servicePath);

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = alphaId, ["capability"] = "write", ["scope-kind"] = "once", ["decision"] = "allow",
                    ["operation-id"] = "op-m5-4", ["task-id"] = alphaTaskId, ["step-id"] = sConflictId
                }), "grant op-m5-4");

                ctx.RequireError(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedConflictId
                }), "concurrent_modification", "concurrent external edit blocks commit");
                ctx.Equal(ctx.ComputeFileSha256Hex(servicePath), shaExt, "External hotfix preserved intact");

                var conflictDeny = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-deny", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedConflictId,
                    ["reason"] = "Keep manual hotfix after conflict"
                }), "work-deny conflicted staged change"), "stagedChange");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(conflictDeny, "status"), "denied"), "Conflicted staged change marked denied");
                ctx.Equal(ctx.ComputeFileSha256Hex(servicePath), shaExt, "External hotfix still preserved after conflict denial");

                // 8. Project Switching Isolation
                ctx.RequireOk(await ctx.BatchAsync("project-switch", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId
                }), "switch to Beta");

                var betaTasks = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "list", ["project-id"] = betaId
                }), "list Beta tasks"), "tasks");
                ctx.Equal(betaTasks.Count, 0, "Beta has 0 tasks");

                ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId, ["path"] = "beta.txt"
                }), "permission_denied", "Alpha grants never leak to Beta");

                ctx.RequireError(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId, ["path"] = "../beta-root/beta.txt"
                }), "outside_workspace_scope", "Alpha cannot read Beta via ..");

                ctx.RequireOk(await ctx.BatchAsync("project-switch", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId
                }), "switch back to Alpha");

                // 9. Crash-Window Simulation + Cold Restart + Reconcile & Resume
                var sCrashLandedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = alphaTaskId, ["title"] = "Crash Landed Write", ["kind"] = "write", ["target-path"] = "src/landed_crash.cs", ["operation-id"] = "op-m5-5"
                }), "add sCrashLanded"), "step"), "id", "stepId"), "sCrashLandedId");
                var sPendingResumeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = alphaTaskId, ["title"] = "Pending Resume Write", ["kind"] = "write", ["target-path"] = "src/pending_resume.cs", ["operation-id"] = "op-m5-6"
                }), "add sPendingResume"), "step"), "id", "stepId"), "sPendingResumeId");

                const string landedText = "// landed before crash\n";
                const string resumeText = "// committed on resume\n";
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId, ["task-id"] = alphaTaskId, ["step-id"] = sCrashLandedId,
                    ["operation-id"] = "op-m5-5", ["path"] = "src/landed_crash.cs", ["content"] = landedText
                }), "stage sCrashLanded");
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId, ["task-id"] = alphaTaskId, ["step-id"] = sPendingResumeId,
                    ["operation-id"] = "op-m5-6", ["path"] = "src/pending_resume.cs", ["content"] = resumeText
                }), "stage sPendingResume");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = alphaId, ["capability"] = "write", ["scope-kind"] = "once", ["decision"] = "allow",
                    ["operation-id"] = "op-m5-5", ["task-id"] = alphaTaskId, ["step-id"] = sCrashLandedId
                }), "grant op-m5-5");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = alphaId, ["capability"] = "write", ["scope-kind"] = "once", ["decision"] = "allow",
                    ["operation-id"] = "op-m5-6", ["task-id"] = alphaTaskId, ["step-id"] = sPendingResumeId
                }), "grant op-m5-6");

                await ctx.RestartAsync();
                var landedCrashPath = Path.Combine(alphaRoot, "src", "landed_crash.cs");
                var pendingResumePath = Path.Combine(alphaRoot, "src", "pending_resume.cs");
                await File.WriteAllTextAsync(landedCrashPath, landedText, new UTF8Encoding(false));

                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                sqlite.MarkTaskAndStepsRunningForCrashSimulation(
                    Path.Combine(ctx.ProfileDir, "workspace.db"),
                    alphaTaskId,
                    sCrashLandedId,
                    sPendingResumeId);

                var recon = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile", ["task-id"] = alphaTaskId
                }), "single reconcile");
                var alreadyDone = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(recon, "alreadyCompletedStepIds"), "id", "stepId");
                var reconDisk = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(recon, "reconciledFromDiskStepIds"), "id", "stepId");
                var pendingRetry = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(recon, "pendingRetryStepIds"), "id", "stepId");

                ctx.Require(alreadyDone.Contains(sCommitId, StringComparer.Ordinal) && alreadyDone.Contains(sReapplyId, StringComparer.Ordinal), "sCommit & sReapply in alreadyCompletedStepIds");
                ctx.Require(reconDisk.Contains(sCrashLandedId, StringComparer.Ordinal), "sCrashLanded in reconciledFromDiskStepIds");
                ctx.Require(pendingRetry.Contains(sPendingResumeId, StringComparer.Ordinal), "sPendingResume in pendingRetryStepIds");

                var resume = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume", ["task-id"] = alphaTaskId
                }), "resume alphaTask");
                var skipped = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(resume, "skippedStepIds"), "id", "stepId");
                var executed = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(resume, "executedStepIds"), "id", "stepId");
                ctx.Require(skipped.Contains(sCommitId, StringComparer.Ordinal) &&
                            skipped.Contains(sReapplyId, StringComparer.Ordinal) &&
                            skipped.Contains(sCrashLandedId, StringComparer.Ordinal), "Completed & crash-landed steps skipped");
                ctx.Require(executed.Contains(sPendingResumeId, StringComparer.Ordinal), "sPendingResume executed");

                // 10. Single-Execution & File Audit
                ctx.Equal(await File.ReadAllTextAsync(servicePath), extHotfix, "service.cs retains extHotfix");
                ctx.Equal(await File.ReadAllTextAsync(landedCrashPath), landedText, "landed_crash.cs exact bytes");
                ctx.Equal(await File.ReadAllTextAsync(pendingResumePath), resumeText, "pending_resume.cs exact bytes");
                ctx.Equal(await File.ReadAllTextAsync(betaFile), "BetaIsolatedBaseline", "beta.txt untouched");

                var finalTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get", ["task-id"] = alphaTaskId
                }), "get final alphaTask"), "task");
                var finalSteps = JsonWire.GetArray(finalTask, "steps");
                foreach (var approvedId in new[] { sCommitId, sReapplyId, sCrashLandedId, sPendingResumeId })
                {
                    var st = finalSteps.First(s => JsonWire.GetString(s, "id", "stepId") == approvedId);
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount"), 1, $"Approved step {approvedId} executionCount == 1");
                }
                foreach (var unexecutedId in new[] { sDenyId, sConflictId })
                {
                    var st = finalSteps.First(s => JsonWire.GetString(s, "id", "stepId") == unexecutedId);
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount") ?? 0, 0, $"Denied/conflicted step {unexecutedId} executionCount == 0");
                }
            }),

        new(
            "T4-08",
            4,
            ["F11", "F12", "F14"],
            "Interactive batch work-command start, live child PID verification, task pause and cancel with OS child-process termination, untouched workspace files, and journaled state across restart",
            async ctx =>
            {
                var safePath = Path.Combine(ctx.WorkspaceDir, "safe.txt");
                await File.WriteAllTextAsync(safePath, "UntouchedBeforeAndAfterCancel", new UTF8Encoding(false));
                var pid = await ctx.CreateProjectAsync("LiveBatchCancelProj", ctx.WorkspaceDir);

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Cancelable Command Workflow"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var stepCmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Long PowerShell Command", ["kind"] = "command", ["operation-id"] = "op-cmd-live"
                }), "add stepCmd"), "step"), "id", "stepId"), "stepCmdId");
                var stepAfterId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Subsequent Write", ["kind"] = "write", ["target-path"] = "safe.txt", ["operation-id"] = "op-write-after"
                }), "add stepAfter"), "step"), "id", "stepId"), "stepAfterId");

                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = stepAfterId,
                    ["operation-id"] = "op-write-after", ["path"] = "safe.txt", ["content"] = "ShouldNotLand"
                }), "stage stepAfter");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "command", ["scope-kind"] = "once", ["decision"] = "allow",
                    ["operation-id"] = "op-cmd-live", ["task-id"] = taskId, ["step-id"] = stepCmdId
                }), "grant op-cmd-live");

                var prev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepCmdId,
                    ["operation-id"] = "op-cmd-live",
                    ["executable"] = TestContext.ResolveWindowsPowerShellExe(),
                    ["args-json"] = JsonSerializer.Serialize(new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30" }),
                    ["working-dir"] = ".",
                    ["expected-effects"] = "Hold child process open for live cancellation verification",
                    ["timeout-ms"] = "25000",
                    ["max-output-bytes"] = "65536"
                }), "preview command"), "preview", "commandRun");
                var commandRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId", "id"), "commandRunId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(prev, "status"), "previewed"), "status == previewed");
                ctx.EqualPath(JsonWire.GetString(prev, "workingDirectory"), ctx.WorkspaceDir, "workingDirectory == WorkspaceDir");

                var childPid = 0;
                try
                {
                    var startData = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = commandRunId
                    }), "start command");
                    var startObj = JsonWire.UnwrapObject(startData, "commandRun");
                    childPid = JsonWire.GetInt32(startData, "pid", "processId") ?? JsonWire.GetInt32(startObj, "pid", "processId") ?? 0;
                    ctx.Require(childPid > 0, $"childPid > 0 (got {childPid})");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(startData, "status") ?? JsonWire.GetString(startObj, "status"), "running"), "status == running");
                    ctx.Require(TestContext.IsProcessAlive(childPid), "OS child process is running");

                    var statusResp = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "status",
                        ["command-run-id"] = commandRunId
                    }), "status while running");
                    ctx.Equal(JsonWire.GetBool(statusResp, "isRunning"), true, "isRunning == true");

                    var paused = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                    {
                        ["action"] = "pause",
                        ["task-id"] = taskId
                    }), "pause task"), "task");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(paused, "status"), "paused"), "task.status == paused");

                    var cancelled = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                    {
                        ["action"] = "cancel",
                        ["task-id"] = taskId
                    }), "cancel task");
                    var cancelledTask = JsonWire.UnwrapObject(cancelled, "task");
                    ctx.Equal(JsonWire.GetBool(cancelled, "stoppedProcess") ?? JsonWire.GetBool(cancelledTask, "stoppedProcess"), true, "stoppedProcess == true");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(cancelledTask, "status"), "cancelled"), "task.status == cancelled");
                    var cancelledIds = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(cancelled, "cancelledStepIds", "cancelledSteps"), "id", "stepId");
                    ctx.Require(cancelledIds.Contains(stepCmdId, StringComparer.Ordinal), "stepCmdId in cancelledStepIds");

                    await ctx.AssertProcessExitedAsync(childPid, TimeSpan.FromSeconds(3), "Child process terminated on task cancel");
                }
                finally
                {
                    TestContext.TryKillProcessById(childPid);
                }

                ctx.Equal(await File.ReadAllTextAsync(safePath), "UntouchedBeforeAndAfterCancel", "safe.txt untouched");

                await ctx.RestartAsync();
                var afterRestart = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get task after restart"), "task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(afterRestart, "status"), "cancelled"), "cancelled status persisted across restart");
                var pSteps = JsonWire.GetArray(afterRestart, "steps");
                var pCmd = pSteps.First(s => JsonWire.GetString(s, "id", "stepId") == stepCmdId);
                var pAfter = pSteps.First(s => JsonWire.GetString(s, "id", "stepId") == stepAfterId);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(pCmd, "status"), "cancelled"), "stepCmd status == cancelled");
                ctx.Equal(JsonWire.GetInt32(pAfter, "executionCount") ?? 0, 0, "stepAfter executionCount == 0");
            }),

        new(
            "T4-09",
            4,
            ["F6", "F7", "F9", "F12", "F15"],
            "m4-library-trial cross-project file sharing observation, link/copy behavior lifecycle, Work-mode scoped inspection, and Markdown/JSON report persistence across cold restart",
            async ctx =>
            {
                var designRoot = ctx.CreateSubdirectory("design-root");
                var firmwareRoot = ctx.CreateSubdirectory("firmware-root");
                var relocatedDir = ctx.CreateSubdirectory("relocated-ext");

                var tokensPath = Path.Combine(designRoot, "tokens.json");
                var halPath = Path.Combine(firmwareRoot, "hal.c");
                var sharedSpecPath = Path.Combine(ctx.ExternalDir, "wire_spec.md");
                var extPinoutPath = Path.Combine(ctx.ExternalDir, "pinout.csv");

                await File.WriteAllTextAsync(tokensPath, "{\"theme\":\"plum\",\"token\":\"DesignScopeToken_91\"}", new UTF8Encoding(false));
                await File.WriteAllTextAsync(halPath, "// FirmwareScopeToken_92\n", new UTF8Encoding(false));
                var sharedBytes = Encoding.UTF8.GetBytes("# Wire Spec v1\nCross-project hardware/UI wire framing specification shared across Design and Firmware.\n");
                await File.WriteAllBytesAsync(sharedSpecPath, sharedBytes);
                await File.WriteAllTextAsync(extPinoutPath, "pin,signal\n1,VCC\n2,GND\n", new UTF8Encoding(false));

                var designId = await ctx.CreateProjectAsync("Design", designRoot);
                var firmwareId = await ctx.CreateProjectAsync("Firmware", firmwareRoot);

                var libImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = designId,
                    ["mode"] = "library",
                    ["source-path"] = sharedSpecPath
                }), "import library Design");
                var libId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libImp, "libraryItemId"), "libId");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = firmwareId,
                    ["mode"] = "library",
                    ["library-id"] = libId
                }), "attach library Firmware");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = designId,
                    ["mode"] = "copy",
                    ["source-path"] = tokensPath
                }), "import copy Design");

                var linkImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = firmwareId,
                    ["mode"] = "link",
                    ["source-path"] = extPinoutPath
                }), "import link Firmware");
                var linkAid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(linkImp, "assetId", "id"), "linkAid");

                var movedPinoutPath = Path.Combine(relocatedDir, "pinout_v2.csv");
                File.Move(extPinoutPath, movedPinoutPath);

                var refMissing = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = linkAid
                }), "refresh missing link");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(refMissing, "healthStatus"), "missing_external"), "missing_external detected");

                var midOverview = ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "overview"
                }), "overview with missing external");
                ctx.Equal(JsonWire.GetInt32(midOverview, "missingExternalCount"), 1, "missingExternalCount == 1");

                var relinked = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = linkAid,
                    ["new-path"] = movedPinoutPath
                }), "relink moved pinout");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(relinked, "healthStatus"), "ok"), "healthStatus == ok after relink");

                foreach (var projId in new[] { designId, firmwareId })
                {
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record", ["project-id"] = projId, ["capability"] = "read", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                    }), $"grant read {projId}");
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record", ["project-id"] = projId, ["capability"] = "search", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                    }), $"grant search {projId}");
                }

                var dRead = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = designId, ["path"] = "tokens.json"
                }), "work-read Design"), "read", "result");
                ctx.Contains(JsonWire.GetString(dRead, "content"), "DesignScopeToken_91", "Design read");

                var fSearch = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = firmwareId, ["query"] = "FirmwareScopeToken_92"
                }), "work-search Firmware"), "search", "result");
                ctx.Require(JsonWire.GetArray(fSearch, "hits", "results").Count >= 1, "Firmware search hit");

                const string designNote = "Design project copy stayed isolated from external edits.";
                const string crossNote = "Shared library original saved duplicate storage across Design and Firmware.";
                ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = designId,
                    ["note"] = designNote
                }), "record design note");
                ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["note"] = crossNote
                }), "record cross-project note");

                await ctx.RestartAsync();
                var finalOverview = ctx.RequireOk(await ctx.SingleAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "overview"
                }), "single overview after restart");

                ctx.Equal(JsonWire.GetInt32(finalOverview, "totalProjects"), 2, "totalProjects == 2");
                ctx.Equal(JsonWire.GetInt32(finalOverview, "sharedLibraryOriginalsCount"), 1, "sharedLibraryOriginalsCount == 1");
                ctx.Equal(JsonWire.GetInt32(finalOverview, "crossProjectSharedOriginalsCount"), 1, "crossProjectSharedOriginalsCount == 1");
                ctx.Equal(JsonWire.GetInt64(finalOverview, "totalDeduplicatedBytesSaved"), sharedBytes.LongLength, "totalDeduplicatedBytesSaved");
                ctx.Equal(JsonWire.GetInt32(finalOverview, "projectCopyCount"), 1, "projectCopyCount == 1");
                ctx.Equal(JsonWire.GetInt32(finalOverview, "externalLinkCount"), 1, "externalLinkCount == 1");
                ctx.Equal(JsonWire.GetInt32(finalOverview, "missingExternalCount"), 0, "missingExternalCount == 0 after relink");

                var events = JsonWire.GetArray(finalOverview, "trialEvents");
                var kinds = JsonWire.ExtractStringsOrSubProps(events, "eventKind");
                ctx.Require(kinds.Contains("library_shared_across_projects", StringComparer.Ordinal), "library_shared_across_projects persisted");
                ctx.Require(kinds.Contains("external_link_missing", StringComparer.Ordinal), "external_link_missing persisted");
                ctx.Require(kinds.Contains("external_link_relinked", StringComparer.Ordinal), "external_link_relinked persisted");
                ctx.Require(kinds.Count(k => k == "user_observation") >= 2, "2 user_observation events persisted");

                var md = JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "export", ["format"] = "markdown"
                }), "export md"), "content");
                ctx.Contains(md, designNote, "Markdown export contains designNote");
                ctx.Contains(md, crossNote, "Markdown export contains crossNote");

                var js = JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "export", ["format"] = "json"
                }), "export json"), "content");
                using var doc = JsonDocument.Parse(ctx.NotNullOrWhiteSpace(js, "json export"));
                ctx.Equal(JsonWire.GetInt64(doc.RootElement, "totalDeduplicatedBytesSaved"), sharedBytes.LongLength, "JSON export saved bytes parity");
            }),

        new(
            "T4-10",
            4,
            ["F1", "F11", "F14", "F15"],
            "Provider-native Codex commandExecution and fileChange approval workflow (accept, accept_for_session, decline) across modern and legacy RPC methods persisted in Work task history across cold restart and reconciliation",
            async ctx =>
            {
                var mockModern = ctx.CreateCodexRpcMockScript("codex-t4-modern", scenario: "modern_both", replyText: "Turn 1 modern accepted.");
                var mockLegacy = ctx.CreateCodexRpcMockScript("codex-t4-legacy", scenario: "legacy_both", replyText: "Turn 2 legacy session accepted.");
                var mockDecline = ctx.CreateCodexRpcMockScript("codex-t4-decline", scenario: "modern_file_only", replyText: "Turn 3 file change declined.");

                var pid = await ctx.CreateProjectAsync("CodexScenarioProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Codex Native Approvals E2E"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var s1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Turn 1 Modern", ["kind"] = "note", ["operation-id"] = "op-codex-s1"
                }), "s1"), "step"), "id", "stepId"), "s1");
                var s2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Turn 2 Legacy", ["kind"] = "note", ["operation-id"] = "op-codex-s2"
                }), "s2"), "step"), "id", "stepId"), "s2");
                var s3 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Turn 3 Decline", ["kind"] = "note", ["operation-id"] = "op-codex-s3"
                }), "s3"), "step"), "id", "stepId"), "s3");

                var t1 = ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = s1,
                    ["codex-exe"] = mockModern.CodexExe,
                    ["codex-args-json"] = mockModern.CodexArgsJson,
                    ["prompt"] = "Modern turn",
                    ["decision"] = "accept"
                }, timeoutOverride: TimeSpan.FromSeconds(15)), "codex-turn 1 modern");
                ctx.Equal(JsonWire.GetArray(t1, "approvals").Count, 2, "Turn 1 recorded 2 modern approvals");
                var r1 = await File.ReadAllTextAsync(mockModern.ReceiptsPath);
                ctx.Contains(r1, "9001", "Numeric request ID 9001 handled");
                ctx.Contains(r1, "req-file-9002", "String request ID req-file-9002 handled");
                ctx.Contains(r1, "\"accept\"", "Modern decision=accept");

                var t2 = ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = s2,
                    ["codex-exe"] = mockLegacy.CodexExe,
                    ["codex-args-json"] = mockLegacy.CodexArgsJson,
                    ["prompt"] = "Legacy turn",
                    ["decision"] = "accept_for_session"
                }, timeoutOverride: TimeSpan.FromSeconds(15)), "codex-turn 2 legacy");
                ctx.Equal(JsonWire.GetArray(t2, "approvals").Count, 2, "Turn 2 recorded 2 legacy approvals");
                var r2 = await File.ReadAllTextAsync(mockLegacy.ReceiptsPath);
                ctx.Contains(r2, "approved_for_session", "Legacy wire decision=approved_for_session");

                var t3 = ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = s3,
                    ["codex-exe"] = mockDecline.CodexExe,
                    ["codex-args-json"] = mockDecline.CodexArgsJson,
                    ["prompt"] = "Decline turn",
                    ["decision"] = "decline"
                }, timeoutOverride: TimeSpan.FromSeconds(15)), "codex-turn 3 decline");
                ctx.Equal(JsonWire.GetArray(t3, "approvals").Count, 1, "Turn 3 recorded 1 declined approval");
                var r3 = await File.ReadAllTextAsync(mockDecline.ReceiptsPath);
                ctx.Contains(r3, "\"decline\"", "Decline wire decision=decline");

                await ctx.RestartAsync();
                var allApprovals = JsonWire.GetArray(ctx.RequireOk(await ctx.SingleAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["task-id"] = taskId
                }), "single work-approval list"), "approvals");
                ctx.Equal(allApprovals.Count, 5, "All 5 approvals survived cold restart");
                ctx.Equal(allApprovals.Count(a => JsonWire.TokenEquals(JsonWire.GetString(a, "decision"), "accept")), 2, "2 accept decisions persisted");
                ctx.Equal(allApprovals.Count(a => JsonWire.TokenEquals(JsonWire.GetString(a, "decision"), "accept_for_session")), 2, "2 accept_for_session decisions persisted");
                ctx.Equal(allApprovals.Count(a => JsonWire.TokenEquals(JsonWire.GetString(a, "decision"), "decline")), 1, "1 decline decision persisted");

                var gotTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get task"), "task");
                ctx.Equal(JsonWire.GetArray(gotTask, "approvals").Count, 5, "All 5 native approvals present on task before reconcile");
                ctx.Require(JsonWire.GetArray(gotTask, "history", "historyEvents", "events").Count >= 5, "All native approvals visible in task history");

                var recon = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile",
                    ["task-id"] = taskId
                }), "reconcile task");
                ctx.Equal(JsonWire.GetArray(recon, "reconciledFromDiskStepIds").Count, 0, "Zero phantom disk-reconciled steps for Codex turns");
                var reconTask = JsonWire.UnwrapObject(recon, "task");
                ctx.Equal(JsonWire.GetArray(reconTask, "approvals").Count, 5, "All 5 native approvals preserved in task.approvals after reconcile");
                ctx.Require(JsonWire.GetArray(reconTask, "history", "historyEvents", "events").Count >= 5, "Task history preserved after reconcile");

                var approvalsAfterRecon = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["task-id"] = taskId
                }), "work-approval list after reconcile"), "approvals");
                ctx.Equal(approvalsAfterRecon.Count, 5, "All 5 Codex approvals intact after reconcile");
            }),

        new(
            "T4-11",
            4,
            ["F4", "F10", "F11", "F13", "F15"],
            "Multi-thread Chat <-> Work mode-switching workflow preserving Unicode draft, selection [start..end], caret, Chat & Work scroll offsets, selected assets, and active task/step across threads and cold restarts",
            async ctx =>
            {
                var doc1 = Path.Combine(ctx.WorkspaceDir, "doc1.md");
                var doc2 = Path.Combine(ctx.WorkspaceDir, "doc2.md");
                await File.WriteAllTextAsync(doc1, "# Doc 1 v1\n", new UTF8Encoding(false));
                await File.WriteAllTextAsync(doc2, "# Doc 2 v1\n", new UTF8Encoding(false));

                var pid = await ctx.CreateProjectAsync("MultiThreadModeProj", ctx.WorkspaceDir, "Mode switch instructions");
                var aid1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["mode"] = "link", ["source-path"] = doc1
                }), "import doc1"), "assetId", "id"), "aid1");
                var aid2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["mode"] = "link", ["source-path"] = doc2
                }), "import doc2"), "assetId", "id"), "aid2");

                var tAlpha = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["title"] = "Alpha Thread", ["private"] = "false"
                }), "create tAlpha"), "threadId", "id"), "tAlpha");
                var tBeta = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["title"] = "Beta Private Thread", ["private"] = "true"
                }), "create tBeta"), "threadId", "id"), "tBeta");

                var taskAId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create", ["project-id"] = pid, ["thread-id"] = tAlpha, ["title"] = "Task A"
                }), "taskA"), "task"), "id", "taskId"), "taskAId");
                var stepA1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskAId, ["title"] = "Edit doc1", ["kind"] = "write", ["target-path"] = "doc1.md", ["operation-id"] = "op-t411-a1"
                }), "stepA1"), "step"), "id", "stepId"), "stepA1Id");
                var stepA2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskAId, ["title"] = "Review doc2", ["kind"] = "read", ["target-path"] = "doc2.md"
                }), "stepA2"), "step"), "id", "stepId"), "stepA2Id");

                var taskBId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create", ["project-id"] = pid, ["thread-id"] = tBeta, ["title"] = "Task B"
                }), "taskB"), "task"), "id", "taskId"), "taskBId");
                var stepB1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskBId, ["title"] = "Step B1", ["kind"] = "note"
                }), "stepB1"), "step"), "id", "stepId"), "stepB1Id");

                const string draftAlpha = "Ship 🚀 café feature — diff ready";
                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tAlpha,
                    ["mode"] = "work",
                    ["draft"] = draftAlpha,
                    ["selection-start"] = "5",
                    ["selection-end"] = "19",
                    ["caret-index"] = "19",
                    ["chat-scroll-y"] = "310.5",
                    ["work-scroll-y"] = "145.75",
                    ["selected-task-id"] = taskAId,
                    ["selected-step-id"] = stepA2Id,
                    ["selected-asset-ids-json"] = JsonSerializer.Serialize(new[] { aid1, aid2 }),
                    ["selected-explorer-path"] = "doc1.md"
                }), "configure tAlpha work mode");

                var stg = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskAId, ["step-id"] = stepA1Id,
                    ["operation-id"] = "op-t411-a1", ["path"] = "doc1.md", ["content"] = "# Doc 1 v2\n"
                }), "stage doc1"), "stagedChange", "staged");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "write", ["scope-kind"] = "once", ["decision"] = "allow",
                    ["operation-id"] = "op-t411-a1", ["task-id"] = taskAId, ["step-id"] = stepA1Id
                }), "grant write doc1");
                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = JsonWire.GetString(stg, "id", "stagedChangeId")
                }), "commit doc1");

                const string draftBeta = "Private thread draft 🔒";
                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = tBeta,
                    ["mode"] = "chat",
                    ["draft"] = draftBeta,
                    ["selection-start"] = "0",
                    ["selection-end"] = "7",
                    ["caret-index"] = "7",
                    ["chat-scroll-y"] = "42.0",
                    ["work-scroll-y"] = "0",
                    ["selected-task-id"] = taskBId,
                    ["selected-step-id"] = stepB1Id,
                    ["selected-asset-ids-json"] = JsonSerializer.Serialize(new[] { aid2 })
                }), "configure tBeta chat mode");

                // Non-destructive toggle work -> chat -> work on tAlpha
                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch", ["thread-id"] = tAlpha, ["mode"] = "chat"
                }), "toggle tAlpha -> chat");
                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch", ["thread-id"] = tAlpha, ["mode"] = "work"
                }), "toggle tAlpha -> work");

                await ctx.RestartAsync();
                var msAlpha = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "get", ["thread-id"] = tAlpha
                }), "get tAlpha after restart"), "modeState");
                var msBeta = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "get", ["thread-id"] = tBeta
                }), "get tBeta after restart"), "modeState");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(msAlpha, "activeMode", "mode"), "work"), "tAlpha activeMode == work");
                ctx.Equal(JsonWire.GetString(msAlpha, "draft"), draftAlpha, "tAlpha Unicode draft preserved");
                ctx.Equal(JsonWire.GetInt32(msAlpha, "selectionStart"), 5, "tAlpha selectionStart == 5");
                ctx.Equal(JsonWire.GetInt32(msAlpha, "selectionEnd"), 19, "tAlpha selectionEnd == 19");
                ctx.Equal(JsonWire.GetInt32(msAlpha, "caretIndex"), 19, "tAlpha caretIndex == 19");
                ctx.Require(Math.Abs((JsonWire.GetDouble(msAlpha, "chatScrollOffsetY", "chatScrollY") ?? 0) - 310.5) < 1e-6, "tAlpha chatScrollOffsetY");
                ctx.Require(Math.Abs((JsonWire.GetDouble(msAlpha, "workScrollOffsetY", "workScrollY") ?? 0) - 145.75) < 1e-6, "tAlpha workScrollOffsetY");
                ctx.Equal(JsonWire.GetString(msAlpha, "selectedTaskId"), taskAId, "tAlpha selectedTaskId");
                ctx.Equal(JsonWire.GetString(msAlpha, "selectedStepId"), stepA2Id, "tAlpha selectedStepId");
                ctx.Equal(JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(msAlpha, "selectedAssetIds"), "id", "assetId").Count, 2, "tAlpha 2 selected assets");
                ctx.Equal(JsonWire.GetString(msAlpha, "selectedExplorerRelativePath", "selectedExplorerPath"), "doc1.md", "tAlpha explorer path");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(msBeta, "activeMode", "mode"), "chat"), "tBeta activeMode == chat");
                ctx.Equal(JsonWire.GetString(msBeta, "draft"), draftBeta, "tBeta Unicode draft isolated");
                ctx.Equal(JsonWire.GetInt32(msBeta, "selectionStart"), 0, "tBeta selectionStart == 0");
                ctx.Equal(JsonWire.GetInt32(msBeta, "selectionEnd"), 7, "tBeta selectionEnd == 7");
                ctx.Equal(JsonWire.GetString(msBeta, "selectedTaskId"), taskBId, "tBeta selectedTaskId isolated");
                ctx.Equal(JsonWire.GetString(msBeta, "selectedStepId"), stepB1Id, "tBeta selectedStepId isolated");
                ctx.Equal(string.Join(",", JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(msBeta, "selectedAssetIds"), "id", "assetId")), aid2, "tBeta selectedAssetIds == [aid2]");
            }),
        ..M5AgenticTests.GetTier4Tests()
    ];
}
