using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public static class Tier3PairwiseTests
{
    public static IReadOnlyList<E2ETestCase> GetTests() =>
    [
        new(
            "T3-01",
            3,
            ["F1", "F3"],
            "F1+F3: Client route badge and billing profile surface in destination-switch confirmation preview and confirmed switch",
            async ctx =>
            {
                var claudeExe = ctx.CreateMockClientExe("claude-pair", "2.1.0 (Claude Code)");
                var status = ctx.RequireOk(await ctx.BatchAsync("client-status", new Dictionary<string, string?>
                {
                    ["client"] = "claude-code",
                    ["workspace"] = ctx.WorkspaceDir,
                    ["exe"] = claudeExe
                }), "client-status");
                ctx.Equal(JsonWire.GetString(status, "routeBadge"), "External handoff", "Claude Code routeBadge");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "claude-max",
                    ["name"] = "Personal Claude Max",
                    ["provider"] = "claude-code",
                    ["model"] = "claude-opus-4",
                    ["access-kind"] = "external_handoff",
                    ["billing-kind"] = "personal_subscription"
                }), "save claude-max");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "corp-anthropic",
                    ["name"] = "Enterprise Console API",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-sonnet-4",
                    ["access-kind"] = "native_chat",
                    ["billing-kind"] = "work_api"
                }), "save corp-anthropic");

                var unconfirmed = await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "claude-max",
                    ["to"] = "corp-anthropic",
                    ["shared-turns"] = "5"
                });
                var err = ctx.RequireError(unconfirmed, "confirmation_required", "switch handoff->work_api");
                var hasPreview = JsonWire.TryGetProp(err, "preview", out var preview) ||
                                 JsonWire.TryGetProp(unconfirmed.Root, "preview", out preview);
                ctx.Require(hasPreview, "Preview included");
                ctx.Equal(JsonWire.GetInt32(preview, "sharedContextTurnCount", "sharedTurns"), 5, "sharedContextTurnCount == 5");

                var confirmed = ctx.RequireOk(await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "claude-max",
                    ["to"] = "corp-anthropic",
                    ["shared-turns"] = "5",
                    ["confirmed"] = "true"
                }), "confirmed switch");
                ctx.Equal(JsonWire.GetString(confirmed, "activeConnectionId"), "corp-anthropic", "Active connection switched");
            }),

        new(
            "T3-02",
            3,
            ["F1", "F2"],
            "F1+F2: Custom loopback endpoint stores Native chat routeBadge, updates probed capabilities, and survives restart",
            async ctx =>
            {
                var server = ctx.StartLoopbackServer();
                server.ConfigureModelsAndCapabilities(
                    models: ["gemma-3-local"],
                    capabilities: new LoopbackCapabilities(Text: true, Streaming: true, Vision: true, Tools: true));

                var saved = ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "pair-local",
                    ["name"] = "Local Gemma",
                    ["provider"] = "compatible",
                    ["model"] = "gemma-3-local",
                    ["access-kind"] = "native_chat",
                    ["billing-kind"] = "local_endpoint",
                    ["endpoint-url"] = server.BaseUrl,
                    ["api-key"] = "sk-pair-local-key"
                }), "save pair-local");
                ctx.Equal(JsonWire.GetString(saved, "routeBadge"), "Native chat", "Native chat badge");

                var probe = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "pair-local"
                }), "probe");
                JsonWire.TryGetProp(probe, "capabilities", out var caps);
                ctx.Equal(JsonWire.GetBool(caps, "vision"), true, "vision enabled");
                ctx.Equal(JsonWire.GetBool(caps, "tools"), true, "tools enabled");

                await ctx.RestartAsync();
                var list = ctx.RequireOk(await ctx.BatchAsync("connection-list"), "connection-list");
                var conn = JsonWire.GetArray(list, "connections")
                    .FirstOrDefault(c => JsonWire.GetString(c, "id") == "pair-local");
                ctx.Equal(JsonWire.GetString(conn, "endpointOrigin"), server.Origin, "Persisted origin");
                ctx.Equal(JsonWire.GetString(conn, "routeBadge"), "Native chat", "Persisted routeBadge");
            }),

        new(
            "T3-03",
            3,
            ["F2", "F10"],
            "F2+F10: Outbound preview identifies loopback origin destination, streams cleanly, and rejects cross-origin redirect",
            async ctx =>
            {
                var primary = ctx.StartLoopbackServer();
                var evil = ctx.StartLoopbackServer();
                primary.ConfigureStreamReply(["Verified ", "origin ", "stream."]);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "origin-out",
                    ["name"] = "Trusted Loopback",
                    ["provider"] = "compatible",
                    ["model"] = "local-kittex-model",
                    ["endpoint-url"] = primary.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["api-key"] = "sk-origin-out-token"
                }), "save origin-out");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Origin Preview Project",
                    ["instructions"] = "Keep requests strictly local."
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var thread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Local Thread"
                }), "thread");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(thread, "threadId"), "tid");

                var preview = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "origin-out",
                    ["prompt"] = "Hello local"
                }), "outbound-preview");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(preview, "destinationLabel"), "destinationLabel populated");
                ctx.Contains(JsonWire.GetString(preview, "includedInstructions"), "Keep requests strictly local.", "Instructions included");

                var okStream = ctx.RequireOk(await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "origin-out",
                    ["thread-id"] = tid,
                    ["prompt"] = "Hello local"
                }), "same-origin stream");
                ctx.Equal(JsonWire.GetString(okStream, "replyText"), "Verified origin stream.", "Stream reply");

                primary.ConfigureRedirect(302, $"{evil.BaseUrl}/v1/chat/completions");
                var blocked = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "origin-out",
                    ["thread-id"] = tid,
                    ["prompt"] = "Redirect attempt"
                });
                ctx.RequireError(blocked, "origin_mismatch", "cross-origin redirect blocked");
                ctx.Equal(evil.Requests.Count, 0, "Zero requests reached untrusted server");
            }),

        new(
            "T3-04",
            3,
            ["F3", "F4"],
            "F3+F4: Rejected unconfirmed destination switch leaves project threads and drafts intact across project switches",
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
                }), "p-sub");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "w-api",
                    ["name"] = "Work OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["billing-kind"] = "work_api"
                }), "w-api");

                var pA = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "ProjectA" }), "pA");
                var pB = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "ProjectB" }), "pB");
                var pidA = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pA, "id"), "pidA");
                var pidB = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pB, "id"), "pidB");

                var tA = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pidA,
                    ["title"] = "A Thread",
                    ["draft"] = "Draft in A"
                }), "tA");
                var tidA = ctx.NotNullOrWhiteSpace(JsonWire.GetString(tA, "threadId"), "tidA");

                var rejected = await ctx.BatchAsync("destination-switch", new Dictionary<string, string?>
                {
                    ["from"] = "p-sub",
                    ["to"] = "w-api",
                    ["confirmed"] = "false"
                });
                ctx.RequireError(rejected, "confirmation_required", "unconfirmed switch");

                var swB = ctx.RequireOk(await ctx.BatchAsync("project-switch", new Dictionary<string, string?> { ["project-id"] = pidB }), "switch B");
                ctx.Equal(JsonWire.GetString(swB, "activeProjectId"), pidB, "Switched to B");

                var swA = ctx.RequireOk(await ctx.BatchAsync("project-switch", new Dictionary<string, string?> { ["project-id"] = pidA }), "switch A");
                var threadsA = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(swA, "threadIds"), "id", "threadId");
                ctx.Require(threadsA.Contains(tidA, StringComparer.Ordinal), "Thread A preserved after switching projects");
            }),

        new(
            "T3-05",
            3,
            ["F4", "F5"],
            "F4+F5: Project root-path anchors scoped explorer listing and updates confinement boundary when project root changes",
            async ctx =>
            {
                var root1 = ctx.CreateSubdirectory("root1");
                var root2 = ctx.CreateSubdirectory("root2");
                File.WriteAllText(Path.Combine(root1, "only_in_root1.txt"), "r1");
                File.WriteAllText(Path.Combine(root2, "only_in_root2.txt"), "r2");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "Root Anchor Project",
                    ["root-path"] = root1
                }), "create project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var list1 = ctx.RequireOk(await ctx.BatchAsync("explorer-list", new Dictionary<string, string?> { ["project-id"] = pid }), "list root1");
                var names1 = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(list1, "entries"), "name");
                ctx.Require(names1.Contains("only_in_root1.txt", StringComparer.Ordinal), "Lists root1 file");

                var escapeToRoot2 = await ctx.BatchAsync("explorer-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "../root2"
                });
                ctx.RequireError(escapeToRoot2, "outside_workspace_scope", "cannot traverse from root1 to root2");

                ctx.RequireOk(await ctx.BatchAsync("project-update", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["name"] = "Root Anchor Project",
                    ["root-path"] = root2
                }), "update root to root2");

                var list2 = ctx.RequireOk(await ctx.BatchAsync("explorer-list", new Dictionary<string, string?> { ["project-id"] = pid }), "list root2");
                var names2 = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(list2, "entries"), "name");
                ctx.Require(names2.Contains("only_in_root2.txt", StringComparer.Ordinal), "Lists root2 file after project-update");
            }),

        new(
            "T3-06",
            3,
            ["F4", "F6"],
            "F4+F6: Shared library asset attached to two projects persists single SHA-256 blob and badges across cold restart",
            async ctx =>
            {
                var sharedSrc = Path.Combine(ctx.ExternalDir, "shared_design.md");
                File.WriteAllText(sharedSrc, "# Shared Design Across Two Workspaces");

                var p1 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "DesignP1" }), "p1");
                var p2 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "DesignP2" }), "p2");
                var pid1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p1, "id"), "pid1");
                var pid2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p2, "id"), "pid2");

                var imp1 = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid1,
                    ["mode"] = "library",
                    ["source-path"] = sharedSrc
                }), "import P1");
                var libId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp1, "libraryItemId"), "libId");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid2,
                    ["mode"] = "library",
                    ["library-id"] = libId
                }), "attach P2");

                await ctx.RestartAsync();

                var a1 = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("asset-list", new Dictionary<string, string?> { ["project-id"] = pid1 }), "list P1"), "assets");
                var a2 = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("asset-list", new Dictionary<string, string?> { ["project-id"] = pid2 }), "list P2"), "assets");
                ctx.Equal(a1.Count, 1, "P1 has 1 asset");
                ctx.Equal(a2.Count, 1, "P2 has 1 asset");
                ctx.Equal(JsonWire.GetString(a1[0], "displayLabel"), "Shared library", "P1 badge");
                ctx.Equal(JsonWire.GetString(a2[0], "displayLabel"), "Shared library", "P2 badge");

                var blobs = Directory.GetFiles(Path.Combine(ctx.ProfileDir, "library"), "*", SearchOption.AllDirectories)
                    .Where(f => !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                ctx.Equal(blobs.Length, 1, "Single physical blob after restart");
            }),

        new(
            "T3-07",
            3,
            ["F5", "F7"],
            "F5+F7: Moving a linked file via explorer-action triggers missing_external health and relinks cleanly via scan-dir",
            async ctx =>
            {
                var subDir = Path.Combine(ctx.WorkspaceDir, "relocated");
                Directory.CreateDirectory(subDir);
                var fileInRoot = Path.Combine(ctx.WorkspaceDir, "config.json");
                File.WriteAllText(fileInRoot, """{"port":8080,"mode":"offline"}""");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "ExplorerRelink",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = fileInRoot
                }), "link fileInRoot");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "aid");

                ctx.RequireOk(await ctx.BatchAsync("explorer-action", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "move",
                    ["path"] = "config.json",
                    ["target"] = "relocated"
                }), "explorer move");

                var refreshed = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?> { ["asset-id"] = aid }), "refresh");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(refreshed, "healthStatus"), "missing_external"), "Marked missing_external after move");

                var scan = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid,
                    ["scan-dir"] = ctx.WorkspaceDir
                }), "scan workspace");
                var candidates = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(scan, "candidates"), "path", "fullPath", "resolvedPath");
                ctx.Equal(candidates.Count, 1, "Found moved file inside relocated/");

                var relinked = ctx.RequireOk(await ctx.BatchAsync("asset-relink", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid,
                    ["new-path"] = candidates[0]
                }), "relink");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(relinked, "healthStatus"), "ok"), "Health restored to ok");
            }),

        new(
            "T3-08",
            3,
            ["F6", "F8"],
            "F6+F8: Shared library PNG image and Markdown file support preview-load and independent per-project annotations",
            async ctx =>
            {
                var imgSrc = Path.Combine(ctx.ExternalDir, "shared_logo.png");
                File.WriteAllBytes(imgSrc, BinaryFixtures.Png1x1);

                var p1 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "AnnP1" }), "p1");
                var p2 = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "AnnP2" }), "p2");
                var pid1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p1, "id"), "pid1");
                var pid2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(p2, "id"), "pid2");

                var imp1 = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid1,
                    ["mode"] = "library",
                    ["source-path"] = imgSrc
                }), "imp1");
                var aid1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp1, "assetId", "id"), "aid1");
                var libId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp1, "libraryItemId"), "libId");

                var imp2 = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid2,
                    ["mode"] = "library",
                    ["library-id"] = libId
                }), "imp2");
                var aid2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp2, "assetId", "id"), "aid2");

                var prev1 = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid1,
                    ["asset-id"] = aid1
                }), "preview by asset-id");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(prev1, "kind"), "image"), "Preview kind == image");
                ctx.Equal(JsonWire.GetInt32(prev1, "imageWidth"), 1, "PNG width == 1");

                ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid1,
                    ["asset-id"] = aid1,
                    ["kind"] = "image",
                    ["x"] = "0.1",
                    ["y"] = "0.1",
                    ["width"] = "0.8",
                    ["height"] = "0.8",
                    ["note"] = "P1 exclusive annotation"
                }), "save P1 annotation");

                var annsP2 = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid2,
                    ["asset-id"] = aid2
                }), "list P2 annotations"), "annotations");
                ctx.Equal(annsP2.Count, 0, "Project 2 has 0 annotations despite sharing library original");
            }),

        new(
            "T3-09",
            3,
            ["F7", "F8"],
            "F7+F8: Modifying source file and refreshing asset revision flags saved text annotation with isStale=true",
            async ctx =>
            {
                var doc = Path.Combine(ctx.ExternalDir, "living_spec.txt");
                File.WriteAllText(doc, "Initial revision text for annotation tracking.");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "StaleCheck" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = doc
                }), "link");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "aid");
                var rev1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "revisionId"), "rev1Id");

                var ann = ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "0",
                    ["end-offset"] = "7",
                    ["note"] = "Check Initial word"
                }), "save annotation");
                ctx.Equal(JsonWire.GetBool(ann, "isStale"), false, "Initially isStale == false");
                ctx.Equal(JsonWire.GetString(ann, "sourceRevisionId"), rev1Id, "Bound to rev1Id");

                File.WriteAllText(doc, "Updated revision text that invalidates old character offsets!");
                var refreshed = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?> { ["asset-id"] = aid }), "refresh");
                ctx.Equal(JsonWire.GetInt32(refreshed, "revisionNumber"), 2, "Asset now at revision 2");

                var anns = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid
                }), "list annotations"), "annotations");
                ctx.Equal(anns.Count, 1, "Annotation retained");
                ctx.Equal(JsonWire.GetBool(anns[0], "isStale"), true, "Annotation automatically flagged isStale == true");
                ctx.Equal(JsonWire.GetString(anns[0], "sourceRevisionId"), rev1Id, "sourceRevisionId still points to original revision");
            }),

        new(
            "T3-10",
            3,
            ["F8", "F9"],
            "F8+F9: Pinning project memory sourced from a workspace annotation preserves source linkage and indexes in FTS",
            async ctx =>
            {
                var doc = Path.Combine(ctx.WorkspaceDir, "findings.md");
                File.WriteAllText(doc, "Benchmark result: 42ms p95 frame latency.");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "AnnotationMemoryProj",
                    ["root-path"] = ctx.WorkspaceDir
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = doc
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "aid");

                var ann = ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "0",
                    ["end-offset"] = "16",
                    ["note"] = "Verified 42ms frame latency"
                }), "annotation");
                var annId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ann, "annotationId", "id"), "annId");

                var mem = ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = "AnnotationDerivedFact_Latency42ms",
                    ["source-kind"] = "annotation",
                    ["source-id"] = annId,
                    ["source-label"] = "findings.md#L1"
                }), "pin from annotation");

                ctx.Equal(JsonWire.GetString(mem, "sourceId"), annId, "Memory sourceId links to annotationId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(mem, "sourceKind"), "annotation"), "sourceKind == annotation");

                var memHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "search",
                    ["project-id"] = pid,
                    ["query"] = "AnnotationDerivedFact_Latency42ms"
                }), "memory search"), "memories");
                ctx.Equal(memHits.Count, 1, "Annotation-backed memory searchable via memory_fts");
            }),

        new(
            "T3-11",
            3,
            ["F9", "F10"],
            "F9+F10: Outbound preview includes pinned project memory initially and excludes it without text leak once forgotten",
            async ctx =>
            {
                const string fact = "TransientArchitectureRule_8821";
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "c-mem-out",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?> { ["name"] = "MemOutProj" }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");
                var thread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "MemOutThread"
                }), "thread");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(thread, "threadId"), "tid");

                var mem = ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = fact,
                    ["source-kind"] = "note",
                    ["source-id"] = "n1"
                }), "pin");
                var mid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(mem, "memoryId", "id"), "mid");

                var before = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "c-mem-out",
                    ["prompt"] = "Hello"
                }), "preview before forget");
                var beforeFacts = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(before, "includedMemories"), "factText", "fact");
                ctx.Require(beforeFacts.Contains(fact, StringComparer.Ordinal), "Memory included before forget");

                ctx.RequireOk(await ctx.BatchAsync("memory-manage", new Dictionary<string, string?>
                {
                    ["action"] = "forget",
                    ["memory-id"] = mid
                }), "forget");

                var after = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "c-mem-out",
                    ["prompt"] = "Hello"
                }), "preview after forget");
                ctx.Equal(JsonWire.GetArray(after, "includedMemories").Count, 0, "Memory excluded after forget");
                ctx.DoesNotContain(after.GetRawText(), fact, "Forgotten memory text does not leak anywhere in outbound-preview JSON");
            }),

        new(
            "T3-12",
            3,
            ["F4", "F10"],
            "F4+F10: Normal vs private threads in the same project enforce full context vs strict explicit-only isolation",
            async ctx =>
            {
                var assetFile = Path.Combine(ctx.WorkspaceDir, "public_doc.md");
                File.WriteAllText(assetFile, "Explicitly shareable doc");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "c-dual",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "conn");

                var proj = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "DualThreadProj",
                    ["root-path"] = ctx.WorkspaceDir,
                    ["instructions"] = "SharedProjectInstructions_Dual"
                }), "project");
                var pid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(proj, "id"), "pid");

                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = assetFile
                }), "import");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "aid");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = "SharedProjectMemory_Dual",
                    ["source-kind"] = "note",
                    ["source-id"] = "n1"
                }), "pin");

                var normalThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Normal",
                    ["private"] = "false"
                }), "normal thread");
                var privThread = ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Private",
                    ["private"] = "true"
                }), "private thread");

                var normPrev = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = JsonWire.GetString(normalThread, "threadId"),
                    ["connection-id"] = "c-dual",
                    ["prompt"] = "Compare",
                    ["asset-ids"] = aid
                }), "normal preview");
                ctx.Contains(JsonWire.GetString(normPrev, "includedInstructions"), "SharedProjectInstructions_Dual", "Normal includes instructions");
                ctx.Equal(JsonWire.GetArray(normPrev, "includedMemories").Count, 1, "Normal includes project memory");
                ctx.Equal(JsonWire.GetArray(normPrev, "includedAssets").Count, 1, "Normal includes selected asset");

                var privPrev = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = JsonWire.GetString(privThread, "threadId"),
                    ["connection-id"] = "c-dual",
                    ["prompt"] = "Compare",
                    ["asset-ids"] = aid
                }), "private preview");
                ctx.Require(string.IsNullOrEmpty(JsonWire.GetString(privPrev, "includedInstructions")), "Private omits instructions");
                ctx.Equal(JsonWire.GetArray(privPrev, "includedMemories").Count, 0, "Private omits project memory");
                ctx.Equal(JsonWire.GetArray(privPrev, "includedAssets").Count, 1, "Private sends ONLY explicitly selected asset");
            }),

        new(
            "T3-13",
            3,
            ["F7", "F8", "F11", "F13"],
            "F7+F8+F11+F13: Staged Work edit, atomic commit, and undo synchronize WorkspaceAsset FileRevisions, text preview, and stale text-range annotations",
            async ctx =>
            {
                const string v1Text = "# Module v1\nBaseline implementation details.";
                const string v2Text = "# Module v2 — Rewritten\nUpdated body shifting character offsets.";
                var specPath = Path.Combine(ctx.WorkspaceDir, "living_module.md");
                await File.WriteAllTextAsync(specPath, v1Text, new UTF8Encoding(false));
                var sha1 = ctx.ComputeFileSha256Hex(specPath);

                var pid = await ctx.CreateProjectAsync("PairwiseRevAnnotation", ctx.WorkspaceDir);
                var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = specPath
                }), "asset-import link");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), "aid");
                var rev1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "revisionId"), "rev1Id");
                ctx.Equal(JsonWire.GetInt32(imp, "revisionNumber"), 1, "Initial revisionNumber == 1");

                var annSave = ctx.RequireOk(await ctx.BatchAsync("annotation-save", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid,
                    ["kind"] = "text",
                    ["start-offset"] = "0",
                    ["end-offset"] = "11",
                    ["selected-text"] = "# Module v1",
                    ["note"] = "Track v1 header"
                }), "annotation-save");
                ctx.Equal(JsonWire.GetBool(annSave, "isStale"), false, "Annotation initially fresh");
                ctx.Equal(JsonWire.GetString(annSave, "sourceRevisionId"), rev1Id, "sourceRevisionId == rev1Id");

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Update living_module.md"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var step = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["kind"] = "write",
                    ["title"] = "Write v2",
                    ["target-path"] = "living_module.md",
                    ["operation-id"] = "op-t3-13-1"
                }), "add step"), "step");
                var stepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(step, "id", "stepId"), "stepId");

                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepId,
                    ["operation-id"] = "op-t3-13-1",
                    ["path"] = "living_module.md",
                    ["content"] = v2Text
                }), "work-stage"), "stagedChange", "staged");
                var stagedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "stagedId");
                ctx.Equal(JsonWire.GetString(staged, "sourceSha256")?.ToLowerInvariant(), sha1, "staged.sourceSha256 == sha1");
                ctx.Contains(JsonWire.GetString(staged, "diffText"), "-# Module v1", "diffText removes v1");
                ctx.Contains(JsonWire.GetString(staged, "diffText"), "+# Module v2", "diffText adds v2");
                ctx.Equal(ctx.ComputeFileSha256Hex(specPath), sha1, "Live disk unchanged while staged");

                var preAnns = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid
                }), "annotation-list while staged"), "annotations");
                ctx.Equal(JsonWire.GetBool(preAnns[0], "isStale"), false, "Annotation stays non-stale while uncommitted");

                var grant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-t3-13-1",
                    ["task-id"] = taskId,
                    ["step-id"] = stepId
                }), "record write grant"), "grant");
                var grantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(grant, "id", "grantId"), "grantId");

                var commit = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId,
                    ["grant-id"] = grantId
                }), "work-commit"), "commit", "stagedChange");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(commit, "status"), "committed"), "status == committed");
                ctx.Equal(JsonWire.GetInt32(commit, "executionCount"), 1, "executionCount == 1");
                var sha2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(commit, "committedSha256", "proposedSha256"), "sha2").ToLowerInvariant();
                ctx.NotEqual(sha2, sha1, "sha2 != sha1");

                var refAfterCommit = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid
                }), "asset-refresh after commit");
                ctx.Equal(JsonWire.GetInt32(refAfterCommit, "revisionNumber"), 2, "revisionNumber == 2");
                ctx.Equal(JsonWire.GetString(refAfterCommit, "sha256")?.ToLowerInvariant(), sha2, "asset sha256 == sha2");

                var postCommitAnns = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid
                }), "annotation-list after commit"), "annotations");
                ctx.Equal(postCommitAnns.Count, 1, "1 annotation");
                ctx.Equal(JsonWire.GetBool(postCommitAnns[0], "isStale"), true, "Annotation marked stale after commit");

                var undo = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-undo", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedId
                }), "work-undo"), "undo", "stagedChange");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(undo, "status"), "undone"), "status == undone");
                ctx.Equal(JsonWire.GetBool(undo, "restoredExists"), true, "restoredExists == true");
                ctx.Equal(JsonWire.GetString(undo, "restoredSha256")?.ToLowerInvariant(), sha1, "restoredSha256 == sha1");
                ctx.Equal(ctx.ComputeFileSha256Hex(specPath), sha1, "Disk bytes restored to v1");

                var refAfterUndo = ctx.RequireOk(await ctx.BatchAsync("asset-refresh", new Dictionary<string, string?>
                {
                    ["asset-id"] = aid
                }), "asset-refresh after undo");
                ctx.Equal(JsonWire.GetString(refAfterUndo, "sha256")?.ToLowerInvariant(), sha1, "Refreshed asset sha256 == sha1");
                ctx.Require(JsonWire.GetArray(refAfterUndo, "revisions").Count >= 2, "Revision lineage preserved");

                var prevAfterUndo = ctx.RequireOk(await ctx.BatchAsync("preview-load", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "living_module.md"
                }), "preview-load after undo");
                ctx.Equal(JsonWire.GetString(prevAfterUndo, "textContent"), v1Text, "Preview reflects restored v1 text");

                var finalAnns = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("annotation-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = aid
                }), "annotation-list after undo"), "annotations");
                ctx.Equal(finalAnns.Count, 1, "Annotation preserved across undo");
                ctx.Equal(JsonWire.GetInt32(finalAnns[0], "startOffset"), 0, "startOffset == 0");
                ctx.Equal(JsonWire.GetInt32(finalAnns[0], "endOffset"), 11, "endOffset == 11");
                ctx.Equal(JsonWire.GetString(finalAnns[0], "selectedText"), "# Module v1", "selectedText matches restored v1 header");
            }),

        new(
            "T3-14",
            3,
            ["F6", "F7", "F9", "F12", "F15"],
            "F6+F7+F9+F12+F15: Shared library deduplication, external link, and FTS5 search pair with scoped work-search and library-trial report export",
            async ctx =>
            {
                var alphaRoot = ctx.CreateSubdirectory("alpha-root");
                var betaRoot = ctx.CreateSubdirectory("beta-root");
                var alphaEngine = Path.Combine(alphaRoot, "alpha_engine.cs");
                var sharedSrc = Path.Combine(ctx.ExternalDir, "shared_protocol.md");
                var extSrc = Path.Combine(ctx.ExternalDir, "ext_notes.txt");

                await File.WriteAllTextAsync(alphaEngine, "// QuantumSchedulerToken_Alpha42\n", new UTF8Encoding(false));
                await File.WriteAllTextAsync(sharedSrc, "# Shared Protocol\nSharedProtocolToken_Cross77\n", new UTF8Encoding(false));
                await File.WriteAllTextAsync(extSrc, "ExternalLinkedNote_88\n", new UTF8Encoding(false));

                var alphaId = await ctx.CreateProjectAsync("PairAlpha", alphaRoot);
                var betaId = await ctx.CreateProjectAsync("PairBeta", betaRoot);

                var libImp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["mode"] = "library",
                    ["source-path"] = sharedSrc
                }), "import library alpha");
                var libId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(libImp, "libraryItemId"), "libId");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId,
                    ["mode"] = "library",
                    ["library-id"] = libId
                }), "attach library beta");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["mode"] = "copy",
                    ["source-path"] = alphaEngine
                }), "import copy alpha");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = betaId,
                    ["mode"] = "link",
                    ["source-path"] = extSrc
                }), "import link beta");

                var ftsHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search-query", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["query"] = "QuantumSchedulerToken_Alpha42",
                    ["reindex"] = "true"
                }), "M4 search-query"), "hits");
                ctx.Require(ftsHits.Count >= 1, "M4 FTS5 search found QuantumSchedulerToken_Alpha42");

                ctx.RequireError(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["query"] = "QuantumSchedulerToken_Alpha42"
                }), "permission_denied", "ungranted work-search blocked");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = alphaId,
                    ["capability"] = "search",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant search alpha");

                var workHits = JsonWire.GetArray(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["query"] = "QuantumSchedulerToken_Alpha42",
                    ["operation-id"] = "op-t3-14-search"
                }), "granted work-search"), "search", "result"), "hits", "results");
                ctx.Require(workHits.Count >= 1, "Scoped work-search found QuantumSchedulerToken_Alpha42");

                var externalCheck = JsonWire.GetArray(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-search", new Dictionary<string, string?>
                {
                    ["project-id"] = alphaId,
                    ["query"] = "ExternalLinkedNote_88",
                    ["operation-id"] = "op-t3-14-search2"
                }), "work-search cross-project isolation"), "search", "result"), "hits", "results");
                ctx.Equal(externalCheck.Count, 0, "Beta external link never leaks into Alpha scoped work-search");

                const string noteText = "Verified deduplicated library + scoped Work search.";
                var rec = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = alphaId,
                    ["note"] = noteText
                }), "library-trial record"), "recorded");
                ctx.Equal(JsonWire.GetString(rec, "eventKind"), "user_observation", "eventKind == user_observation");

                var overview = ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "overview"
                }), "library-trial overview");
                ctx.Equal(JsonWire.GetInt32(overview, "totalProjects"), 2, "totalProjects == 2");
                ctx.Equal(JsonWire.GetInt32(overview, "sharedLibraryOriginalsCount"), 1, "sharedLibraryOriginalsCount == 1");
                ctx.Equal(JsonWire.GetInt32(overview, "crossProjectSharedOriginalsCount"), 1, "crossProjectSharedOriginalsCount == 1");
                ctx.Require((JsonWire.GetInt64(overview, "totalDeduplicatedBytesSaved") ?? 0L) > 0L, "totalDeduplicatedBytesSaved > 0");
                ctx.Equal(JsonWire.GetInt32(overview, "projectCopyCount"), 1, "projectCopyCount == 1");
                ctx.Equal(JsonWire.GetInt32(overview, "externalLinkCount"), 1, "externalLinkCount == 1");

                var eventKinds = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(overview, "trialEvents"), "eventKind");
                ctx.Require(eventKinds.Contains("library_shared_across_projects", StringComparer.Ordinal), "Recorded library_shared_across_projects");
                ctx.Require(eventKinds.Contains("user_observation", StringComparer.Ordinal), "Recorded user_observation");

                var md = ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "export",
                    ["format"] = "markdown"
                }), "export markdown");
                ctx.Contains(JsonWire.GetString(md, "content"), "# Kittex Cross-Project File Sharing, Link & Copy Trial Log", "Markdown title");
                ctx.Contains(JsonWire.GetString(md, "content"), noteText, "Markdown contains recorded note");

                var js = ctx.RequireOk(await ctx.BatchAsync("library-trial", new Dictionary<string, string?>
                {
                    ["action"] = "export",
                    ["format"] = "json"
                }), "export json");
                using var doc = JsonDocument.Parse(ctx.NotNullOrWhiteSpace(JsonWire.GetString(js, "content"), "json content"));
                ctx.Equal(JsonWire.GetInt32(doc.RootElement, "crossProjectSharedOriginalsCount"), 1, "JSON export crossProjectSharedOriginalsCount == 1");
            }),

        new(
            "T3-15",
            3,
            ["F4", "F10", "F15"],
            "F4+F10+F15: Private thread explicit-only outbound context isolation holds across Chat/Work mode switches preserving draft, selection, caret, scroll offsets, and selected assets",
            async ctx =>
            {
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "c-t3-15",
                    ["name"] = "OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "save connection");

                var pid = await ctx.CreateProjectAsync("PrivateModeProj", ctx.WorkspaceDir, "SecretInstructions_T315");

                var selFile = Path.Combine(ctx.WorkspaceDir, "selected.md");
                var unselFile = Path.Combine(ctx.WorkspaceDir, "unselected.md");
                await File.WriteAllTextAsync(selFile, "ExplicitSelectedBody_T315", new UTF8Encoding(false));
                await File.WriteAllTextAsync(unselFile, "HiddenUnselectedBody_T315", new UTF8Encoding(false));

                var selAid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = selFile
                }), "import selected"), "assetId", "id"), "selAid");

                ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = unselFile
                }), "import unselected");

                ctx.RequireOk(await ctx.BatchAsync("memory-pin", new Dictionary<string, string?>
                {
                    ["scope"] = "project",
                    ["project-id"] = pid,
                    ["fact"] = "SecretProjectMemory_T315",
                    ["source-kind"] = "note",
                    ["source-id"] = "n-t315"
                }), "pin memory");

                var privTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Private Mode Thread",
                    ["private"] = "true",
                    ["draft"] = "Initial"
                }), "create private thread"), "threadId", "id"), "privTid");

                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = privTid,
                    ["mode"] = "work",
                    ["draft"] = "Review selected.md in Work",
                    ["selection-start"] = "7",
                    ["selection-end"] = "18",
                    ["caret-index"] = "18",
                    ["chat-scroll-y"] = "240.5",
                    ["work-scroll-y"] = "88.25",
                    ["selected-asset-ids-json"] = JsonSerializer.Serialize(new[] { selAid }),
                    ["selected-explorer-path"] = "selected.md"
                }), "switch to work");

                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = privTid,
                    ["mode"] = "chat"
                }), "switch work -> chat");

                await ctx.RestartAsync();
                var ms = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["thread-id"] = privTid
                }), "single work-mode get"), "modeState");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(ms, "activeMode", "mode"), "chat"), "activeMode == chat");
                ctx.Equal(JsonWire.GetString(ms, "draft"), "Review selected.md in Work", "draft preserved");
                ctx.Equal(JsonWire.GetInt32(ms, "selectionStart"), 7, "selectionStart == 7");
                ctx.Equal(JsonWire.GetInt32(ms, "selectionEnd"), 18, "selectionEnd == 18");
                ctx.Equal(JsonWire.GetInt32(ms, "caretIndex"), 18, "caretIndex == 18");
                ctx.Require(Math.Abs((JsonWire.GetDouble(ms, "chatScrollOffsetY", "chatScrollY") ?? 0) - 240.5) < 1e-6, "chatScrollOffsetY == 240.5");
                ctx.Require(Math.Abs((JsonWire.GetDouble(ms, "workScrollOffsetY", "workScrollY") ?? 0) - 88.25) < 1e-6, "workScrollOffsetY == 88.25");
                var selAssets = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(ms, "selectedAssetIds"), "id", "assetId");
                ctx.Equal(string.Join(",", selAssets), selAid, "selectedAssetIds == [selAid]");
                ctx.Equal(JsonWire.GetString(ms, "selectedExplorerRelativePath", "selectedExplorerPath"), "selected.md", "selectedExplorerRelativePath");

                var outResp = await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = privTid,
                    ["connection-id"] = "c-t3-15",
                    ["prompt"] = "Send",
                    ["asset-ids"] = selAid,
                    ["include-personal-memory"] = "true"
                });
                var outData = ctx.RequireOk(outResp, "outbound-preview private");
                ctx.Equal(JsonWire.GetBool(outData, "isPrivateThread"), true, "isPrivateThread == true");
                ctx.Require(string.IsNullOrEmpty(JsonWire.GetString(outData, "includedInstructions")), "includedInstructions empty");
                ctx.Equal(JsonWire.GetArray(outData, "includedMemories").Count, 0, "includedMemories.Count == 0");
                ctx.Equal(JsonWire.GetArray(outData, "includedAssets").Count, 1, "includedAssets.Count == 1");
                ctx.DoesNotContain(outResp.RawJson, "SecretInstructions_T315", "Zero instructions leak");
                ctx.DoesNotContain(outResp.RawJson, "SecretProjectMemory_T315", "Zero project memory leak");
                ctx.DoesNotContain(outResp.RawJson, "HiddenUnselectedBody_T315", "Zero unselected asset leak");
            }),

        new(
            "T3-16",
            3,
            ["F11", "F12", "F13", "F14"],
            "F11+F12+F13+F14: One-operation grant single-use consumption vs project-scope grant reuse and revocation across work-commit, work-command, and step journal",
            async ctx =>
            {
                var aPath = Path.Combine(ctx.WorkspaceDir, "a.txt");
                var bPath = Path.Combine(ctx.WorkspaceDir, "b.txt");
                await File.WriteAllTextAsync(aPath, "a-v1", new UTF8Encoding(false));
                await File.WriteAllTextAsync(bPath, "b-v1", new UTF8Encoding(false));

                var pid = await ctx.CreateProjectAsync("GrantMatrixProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Grant Matrix"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var stepW1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["kind"] = "write", ["title"] = "Write A", ["target-path"] = "a.txt", ["operation-id"] = "op-w1"
                }), "stepW1"), "step"), "id", "stepId"), "stepW1");
                var stepW2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["kind"] = "write", ["title"] = "Write B", ["target-path"] = "b.txt", ["operation-id"] = "op-w2"
                }), "stepW2"), "step"), "id", "stepId"), "stepW2");
                var stepC1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["kind"] = "command", ["title"] = "Cmd 1", ["operation-id"] = "op-c1"
                }), "stepC1"), "step"), "id", "stepId"), "stepC1");
                var stepC2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["kind"] = "command", ["title"] = "Cmd 2", ["operation-id"] = "op-c2"
                }), "stepC2"), "step"), "id", "stepId"), "stepC2");

                var staged1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = stepW1, ["operation-id"] = "op-w1", ["path"] = "a.txt", ["content"] = "a-v2"
                }), "stage a"), "stagedChange", "staged"), "id", "stagedChangeId"), "staged1");
                var staged2 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = stepW2, ["operation-id"] = "op-w2", ["path"] = "b.txt", ["content"] = "b-v2"
                }), "stage b"), "stagedChange", "staged"), "id", "stagedChangeId"), "staged2");

                var onceGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-w1",
                    ["task-id"] = taskId,
                    ["step-id"] = stepW1
                }), "record once write grant"), "grant");
                var onceGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(onceGrant, "id", "grantId"), "onceGrantId");

                var cm1 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = staged1,
                    ["grant-id"] = onceGrantId
                }), "commit staged1"), "commit", "stagedChange");
                ctx.Equal(JsonWire.GetInt32(cm1, "executionCount"), 1, "staged1 executionCount == 1");

                var grantsAfterW1 = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "list", ["project-id"] = pid
                }), "list grants"), "grants");
                ctx.Equal(JsonWire.GetBool(grantsAfterW1.First(g => JsonWire.GetString(g, "id", "grantId") == onceGrantId), "consumed"), true, "onceGrant consumed == true");

                ctx.RequireError(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = staged2
                }), "permission_denied", "staged2 rejected after once grant consumed");
                ctx.Equal(await File.ReadAllTextAsync(bPath), "b-v1", "b.txt unchanged");

                var projGrant = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "record project_scope command grant"), "grant");
                var projGrantId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(projGrant, "id", "grantId"), "projGrantId");

                var c1Prev = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview", ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = stepC1, ["operation-id"] = "op-c1",
                    ["executable"] = ctx.MockWorkerExe, ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "first" }),
                    ["expected-effects"] = "Echo first"
                }), "preview c1"), "preview", "commandRun"), "commandRunId", "id"), "c1Prev");
                var c1Run = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run", ["command-run-id"] = c1Prev
                }), "run c1"), "commandRun");
                ctx.Contains(JsonWire.GetString(c1Run, "stdout"), "first", "c1 stdout");

                var c2Prev = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview", ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = stepC2, ["operation-id"] = "op-c2",
                    ["executable"] = ctx.MockWorkerExe, ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "second" }),
                    ["expected-effects"] = "Echo second"
                }), "preview c2"), "preview", "commandRun"), "commandRunId", "id"), "c2Prev");
                var c2Run = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run", ["command-run-id"] = c2Prev
                }), "run c2"), "commandRun");
                ctx.Contains(JsonWire.GetString(c2Run, "stdout"), "second", "c2 stdout");

                var revResp = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "revoke", ["grant-id"] = projGrantId
                }), "revoke projGrant"), "grant");
                ctx.Equal(JsonWire.GetBool(revResp, "revoked"), true, "revoked == true");

                var checkAfterRev = ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "check", ["project-id"] = pid, ["capability"] = "command", ["target-path"] = "."
                }), "check after revoke");
                ctx.Equal(JsonWire.GetBool(checkAfterRev, "allowed"), false, "allowed == false after revoke");

                var c3Prev = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview", ["project-id"] = pid, ["operation-id"] = "op-c3",
                    ["executable"] = ctx.MockWorkerExe, ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "third" }),
                    ["expected-effects"] = "Echo third"
                }), "preview c3"), "preview", "commandRun"), "commandRunId", "id"), "c3Prev");
                ctx.RequireError(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run", ["command-run-id"] = c3Prev
                }), "permission_denied", "c3 blocked after revoke");

                await ctx.RestartAsync();
                var persistedTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get", ["task-id"] = taskId
                }), "get task after restart"), "task");
                var pSteps = JsonWire.GetArray(persistedTask, "steps");
                foreach (var doneId in new[] { stepW1, stepC1, stepC2 })
                {
                    var st = pSteps.First(s => JsonWire.GetString(s, "id", "stepId") == doneId);
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount"), 1, $"Step {doneId} executionCount == 1");
                    ctx.NotNullOrWhiteSpace(JsonWire.GetString(st, "approvalId", "grantId"), $"Step {doneId} approvalId persisted");
                }
            }),

        new(
            "T3-17",
            3,
            ["F1", "F11", "F15"],
            "F1+F11+F15: Offline Codex stdio JSON-RPC native approvals persist in task history and pair with interrupted multi-step task reconciliation and resume",
            async ctx =>
            {
                var (codexExe, codexArgsJson, receiptsPath) = ctx.CreateCodexRpcMockScript(
                    "codex-pair",
                    scenario: "modern_both",
                    replyText: "Pairwise Codex check complete.");

                var followupPath = Path.Combine(ctx.WorkspaceDir, "followup.txt");
                await File.WriteAllTextAsync(followupPath, "before-resume", new UTF8Encoding(false));
                var pid = await ctx.CreateProjectAsync("CodexResumePairProj", ctx.WorkspaceDir);

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Codex + Resume Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var step1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Codex Inspection Step",
                    ["kind"] = "note",
                    ["operation-id"] = "op-codex-turn-1"
                }), "add step1"), "step"), "id", "stepId"), "step1Id");

                var step2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add",
                    ["task-id"] = taskId,
                    ["title"] = "Resume Write Step",
                    ["kind"] = "write",
                    ["target-path"] = "followup.txt",
                    ["operation-id"] = "op-resume-write-2"
                }), "add step2"), "step"), "id", "stepId"), "step2Id");

                var turnResp = ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "codex-turn",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = step1Id,
                    ["codex-exe"] = codexExe,
                    ["codex-args-json"] = codexArgsJson,
                    ["prompt"] = "Inspect SDK and patch",
                    ["decision"] = "accept"
                }, timeoutOverride: TimeSpan.FromSeconds(15)), "codex-turn via PowerShell mock");

                ctx.Contains(JsonWire.GetString(turnResp, "assistantText", "replyText"), "Pairwise Codex check complete.", "Codex assistantText");
                var turnApprovals = JsonWire.GetArray(turnResp, "approvals");
                ctx.Equal(turnApprovals.Count, 2, "2 native approvals recorded");

                var receiptLines = (await File.ReadAllLinesAsync(receiptsPath))
                    .Where(static l => !string.IsNullOrWhiteSpace(l))
                    .ToArray();
                ctx.Equal(receiptLines.Length, 2, "2 JSON-RPC approval responses received by PowerShell mock");
                ctx.Require(receiptLines.All(static l => l.Contains("\"accept\"", StringComparison.Ordinal)), "Both wire replies carried decision=accept");

                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = step2Id,
                    ["operation-id"] = "op-resume-write-2",
                    ["path"] = "followup.txt",
                    ["content"] = "after-resume"
                }), "stage followup.txt");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "once",
                    ["decision"] = "allow",
                    ["operation-id"] = "op-resume-write-2",
                    ["task-id"] = taskId,
                    ["step-id"] = step2Id
                }), "grant step2 write");

                ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "pause",
                    ["task-id"] = taskId
                }), "pause task");

                await ctx.RestartAsync();
                var persistedApprovals = JsonWire.GetArray(ctx.RequireOk(await ctx.SingleAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["task-id"] = taskId
                }), "list approvals after restart"), "approvals");
                ctx.Equal(persistedApprovals.Count, 2, "2 native approvals survived cold restart");

                var resumeData = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = taskId
                }), "resume task");
                var executedIds = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(resumeData, "executedStepIds"), "id", "stepId");
                ctx.Require(executedIds.Contains(step2Id, StringComparer.Ordinal), "step2 executed on resume");
                ctx.Equal(await File.ReadAllTextAsync(followupPath), "after-resume", "followup.txt committed on resume");

                var finalTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get final task"), "task");
                var gotStep2 = JsonWire.GetArray(finalTask, "steps").First(s => JsonWire.GetString(s, "id", "stepId") == step2Id);
                ctx.Equal(JsonWire.GetInt32(gotStep2, "executionCount"), 1, "step2 executionCount == 1");
            }),
        ..M5AgenticTests.GetTier3Tests()
    ];
}
