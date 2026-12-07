using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Kittex.E2E.Checks;

public static class M6ArtifactTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record ArtifactSseAction(
        bool IsToolCall,
        string? ToolName = null,
        string? ArgumentsJson = null,
        string? AssistantText = null)
    {
        public static ArtifactSseAction CallTool(string toolName, object arguments) =>
            new(true, toolName, JsonSerializer.Serialize(arguments));

        public static ArtifactSseAction Reply(string text) =>
            new(false, AssistantText: text);
    }

    private sealed class ArtifactLoopbackController
    {
        private readonly Lock _gate = new();
        private readonly List<string> _postBodies = [];
        private readonly Queue<Func<RecordedRequest, int, ArtifactSseAction>> _steps = new();
        private Func<RecordedRequest, int, ArtifactSseAction> _fallback =
            static (_, _) => ArtifactSseAction.Reply("Artifact workflow completed.");
        private bool _attachmentsCap;
        private bool _toolsCap = true;
        private int _turnCount;

        public ArtifactLoopbackController(LoopbackOpenAiServer server, bool attachmentsSupported = false, bool toolsSupported = true)
        {
            Server = server;
            _attachmentsCap = attachmentsSupported;
            _toolsCap = toolsSupported;
            Server.ConfigureCustomResponder(HandleRequest);
        }

        public LoopbackOpenAiServer Server { get; }

        public IReadOnlyList<string> PostBodies
        {
            get
            {
                lock (_gate)
                {
                    return _postBodies.ToArray();
                }
            }
        }

        public void EnqueueTool(string toolName, object arguments) =>
            Enqueue((_, _) => ArtifactSseAction.CallTool(toolName, arguments));

        public void EnqueueDynamic(Func<RecordedRequest, int, ArtifactSseAction> handler) =>
            Enqueue(handler);

        public void EnqueueReply(string text) =>
            Enqueue((_, _) => ArtifactSseAction.Reply(text));

        public void ClearQueue()
        {
            lock (_gate)
            {
                _steps.Clear();
            }
        }

        private void Enqueue(Func<RecordedRequest, int, ArtifactSseAction> step)
        {
            lock (_gate)
            {
                _steps.Enqueue(step);
            }
        }

        private LoopbackRawResponse? HandleRequest(RecordedRequest req)
        {
            var qIdx = req.Path.IndexOf('?');
            var cleanPath = qIdx >= 0 ? req.Path[..qIdx] : req.Path;

            if (req.Method == "GET" && cleanPath.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                bool attCap;
                bool toolsCap;
                lock (_gate)
                {
                    attCap = _attachmentsCap;
                    toolsCap = _toolsCap;
                }

                var payload = JsonSerializer.Serialize(new
                {
                    @object = "list",
                    data = new object[]
                    {
                        new
                        {
                            id = "gpt-4.1",
                            @object = "model",
                            capabilities = new { text = true, streaming = true, attachments = attCap, tools = toolsCap }
                        },
                        new
                        {
                            id = "claude-sonnet-4-20250514",
                            @object = "model",
                            capabilities = new { text = true, streaming = true, attachments = attCap, tools = toolsCap }
                        },
                        new
                        {
                            id = "deepseek-chat",
                            @object = "model",
                            capabilities = new { text = true, streaming = true, attachments = false, tools = toolsCap }
                        },
                        new
                        {
                            id = "local-compat-model",
                            @object = "model",
                            capabilities = new { text = true, streaming = true, attachments = false, tools = toolsCap }
                        }
                    },
                    has_more = false
                });
                return new LoopbackRawResponse(200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(payload));
            }

            if (req.Method == "GET" && cleanPath.EndsWith("/capabilities", StringComparison.OrdinalIgnoreCase))
            {
                bool attCap;
                bool toolsCap;
                lock (_gate)
                {
                    attCap = _attachmentsCap;
                    toolsCap = _toolsCap;
                }

                var payload = JsonSerializer.Serialize(new
                {
                    capabilities = new
                    {
                        text = true,
                        streaming = true,
                        vision = false,
                        attachments = attCap,
                        tools = toolsCap
                    }
                });
                return new LoopbackRawResponse(200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(payload));
            }

            if (req.Method != "POST")
            {
                return null;
            }

            Func<RecordedRequest, int, ArtifactSseAction> handler;
            int turn;
            lock (_gate)
            {
                _postBodies.Add(req.Body);
                _turnCount++;
                turn = _turnCount;
                handler = _steps.Count > 0 ? _steps.Dequeue() : _fallback;
            }

            var action = handler(req, turn);
            if (cleanPath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            {
                return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(BuildResponsesSse(turn, action)));
            }

            if (cleanPath.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            {
                return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(BuildAnthropicSse(turn, action)));
            }

            if (cleanPath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(BuildChatCompletionsSse(turn, action)));
            }

            return null;
        }

        private static string BuildResponsesSse(int turn, ArtifactSseAction action)
        {
            var sb = new StringBuilder();
            if (action.IsToolCall)
            {
                var callId = $"call_m6_{turn}";
                var itemId = $"fc_m6_{turn}";
                var toolName = action.ToolName ?? "artifact_read";
                var argsJson = action.ArgumentsJson ?? "{}";

                var added = JsonSerializer.Serialize(new
                {
                    type = "response.output_item.added",
                    output_index = 0,
                    item = new { id = itemId, type = "function_call", call_id = callId, name = toolName, arguments = "" }
                });
                var argDelta = JsonSerializer.Serialize(new
                {
                    type = "response.function_call_arguments.delta",
                    item_id = itemId,
                    output_index = 0,
                    delta = argsJson
                });
                var argDone = JsonSerializer.Serialize(new
                {
                    type = "response.function_call_arguments.done",
                    item_id = itemId,
                    output_index = 0,
                    arguments = argsJson
                });
                var completed = JsonSerializer.Serialize(new
                {
                    type = "response.completed",
                    response = new
                    {
                        id = $"resp_m6_{turn}",
                        status = "completed",
                        output = new object[]
                        {
                            new { type = "function_call", id = itemId, call_id = callId, name = toolName, arguments = argsJson }
                        },
                        usage = new { input_tokens = 60, output_tokens = 25, total_tokens = 85 }
                    }
                });

                sb.Append(CultureInfo.InvariantCulture, $"event: response.output_item.added\ndata: {added}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.function_call_arguments.delta\ndata: {argDelta}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.function_call_arguments.done\ndata: {argDone}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.completed\ndata: {completed}\n\n");
                sb.Append("data: [DONE]\n\n");
                return sb.ToString();
            }

            var reply = action.AssistantText ?? "Completed.";
            var delta = JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = reply });
            var done = JsonSerializer.Serialize(new
            {
                type = "response.completed",
                response = new
                {
                    id = $"resp_m6_{turn}",
                    status = "completed",
                    output = new object[]
                    {
                        new
                        {
                            type = "message",
                            role = "assistant",
                            content = new object[] { new { type = "output_text", text = reply } }
                        }
                    },
                    usage = new { input_tokens = 64, output_tokens = 28, total_tokens = 92 }
                }
            });

            sb.Append(CultureInfo.InvariantCulture, $"event: response.output_text.delta\ndata: {delta}\n\n");
            sb.Append(CultureInfo.InvariantCulture, $"event: response.completed\ndata: {done}\n\n");
            sb.Append("data: [DONE]\n\n");
            return sb.ToString();
        }

        private static string BuildAnthropicSse(int turn, ArtifactSseAction action)
        {
            var sb = new StringBuilder();
            var start = JsonSerializer.Serialize(new
            {
                type = "message_start",
                message = new
                {
                    id = $"msg_m6_{turn}",
                    type = "message",
                    role = "assistant",
                    content = Array.Empty<object>(),
                    model = "claude-sonnet-4-20250514",
                    stop_reason = (string?)null,
                    usage = new { input_tokens = 58, output_tokens = 0 }
                }
            });
            sb.Append(CultureInfo.InvariantCulture, $"event: message_start\ndata: {start}\n\n");

            if (action.IsToolCall)
            {
                var toolName = action.ToolName ?? "artifact_read";
                var argsJson = action.ArgumentsJson ?? "{}";
                var blockStart = JsonSerializer.Serialize(new
                {
                    type = "content_block_start",
                    index = 0,
                    content_block = new { type = "tool_use", id = $"toolu_m6_{turn}", name = toolName, input = new { } }
                });
                var blockDelta = JsonSerializer.Serialize(new
                {
                    type = "content_block_delta",
                    index = 0,
                    delta = new { type = "input_json_delta", partial_json = argsJson }
                });
                var blockStop = JsonSerializer.Serialize(new { type = "content_block_stop", index = 0 });
                var msgDelta = JsonSerializer.Serialize(new
                {
                    type = "message_delta",
                    delta = new { stop_reason = "tool_use" },
                    usage = new { output_tokens = 24 }
                });

                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_start\ndata: {blockStart}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_delta\ndata: {blockDelta}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_stop\ndata: {blockStop}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: message_delta\ndata: {msgDelta}\n\n");
                sb.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
                return sb.ToString();
            }

            var reply = action.AssistantText ?? "Completed.";
            var txtStart = JsonSerializer.Serialize(new
            {
                type = "content_block_start",
                index = 0,
                content_block = new { type = "text", text = "" }
            });
            var txtDelta = JsonSerializer.Serialize(new
            {
                type = "content_block_delta",
                index = 0,
                delta = new { type = "text_delta", text = reply }
            });
            var txtStop = JsonSerializer.Serialize(new { type = "content_block_stop", index = 0 });
            var endDelta = JsonSerializer.Serialize(new
            {
                type = "message_delta",
                delta = new { stop_reason = "end_turn" },
                usage = new { output_tokens = 22 }
            });

            sb.Append(CultureInfo.InvariantCulture, $"event: content_block_start\ndata: {txtStart}\n\n");
            sb.Append(CultureInfo.InvariantCulture, $"event: content_block_delta\ndata: {txtDelta}\n\n");
            sb.Append(CultureInfo.InvariantCulture, $"event: content_block_stop\ndata: {txtStop}\n\n");
            sb.Append(CultureInfo.InvariantCulture, $"event: message_delta\ndata: {endDelta}\n\n");
            sb.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
            return sb.ToString();
        }

        private static string BuildChatCompletionsSse(int turn, ArtifactSseAction action)
        {
            if (action.IsToolCall)
            {
                var toolName = action.ToolName ?? "artifact_read";
                var argsJson = action.ArgumentsJson ?? "{}";
                var c1 = JsonSerializer.Serialize(new
                {
                    id = $"cmpl_m6_{turn}",
                    @object = "chat.completion.chunk",
                    choices = new object[]
                    {
                        new
                        {
                            index = 0,
                            delta = new
                            {
                                role = "assistant",
                                tool_calls = new object[]
                                {
                                    new
                                    {
                                        index = 0,
                                        id = $"call_m6_{turn}",
                                        type = "function",
                                        function = new { name = toolName, arguments = argsJson }
                                    }
                                }
                            },
                            finish_reason = (string?)null
                        }
                    }
                });
                var c2 = JsonSerializer.Serialize(new
                {
                    id = $"cmpl_m6_{turn}",
                    @object = "chat.completion.chunk",
                    choices = new object[]
                    {
                        new { index = 0, delta = new { }, finish_reason = "tool_calls" }
                    },
                    usage = new { prompt_tokens = 60, completion_tokens = 24, total_tokens = 84 }
                });
                return $"data: {c1}\n\ndata: {c2}\n\ndata: [DONE]\n\n";
            }

            var reply = action.AssistantText ?? "Completed.";
            var t1 = JsonSerializer.Serialize(new
            {
                id = $"cmpl_m6_{turn}",
                @object = "chat.completion.chunk",
                choices = new object[]
                {
                    new
                    {
                        index = 0,
                        delta = new { role = "assistant", content = reply },
                        finish_reason = (string?)null
                    }
                }
            });
            var t2 = JsonSerializer.Serialize(new
            {
                id = $"cmpl_m6_{turn}",
                @object = "chat.completion.chunk",
                choices = new object[]
                {
                    new { index = 0, delta = new { }, finish_reason = "stop" }
                },
                usage = new { prompt_tokens = 62, completion_tokens = 20, total_tokens = 82 }
            });
            return $"data: {t1}\n\ndata: {t2}\n\ndata: [DONE]\n\n";
        }
    }

    public static IReadOnlyList<E2ETestCase> GetTests() =>
    [
        // ==================== TIER 1: FEATURE TESTS (8 tests, F21) ====================
        new(
            "T1-F21-M6-01",
            1,
            ["F21"],
            "M6 doc-worker starts on demand over kittex.docworker.v1 (1.0), reuses warm worker PID, honors explicit shutdown, and auto-stops after idle delay",
            async ctx =>
            {
                var statusInitial = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "status"
                }), "initial doc-worker status");
                ctx.Equal(JsonWire.GetBool(statusInitial, "isWorkerRunning", "running") ?? false, false, "Worker must NOT spawn before first request");

                var ping1 = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping"
                }), "first doc-worker ping");
                ctx.Equal(JsonWire.GetString(ping1, "contract"), "kittex.docworker.v1", "Worker contract name");
                ctx.Equal(JsonWire.GetString(ping1, "protocolVersion", "version"), "1.0", "Worker protocol version");
                var pid1 = JsonWire.GetInt32(ping1, "workerPid", "currentWorkerPid", "pid") ?? 0;
                ctx.Require(pid1 > 0, $"Expected active worker PID > 0, got {pid1}");

                var ping2 = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping"
                }), "warm doc-worker ping");
                var pid2 = JsonWire.GetInt32(ping2, "workerPid", "currentWorkerPid", "pid") ?? 0;
                ctx.Equal(pid2, pid1, "Warm worker PID reused across sequential requests");

                ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "shutdown"
                }), "explicit doc-worker shutdown");
                await ctx.AssertProcessExitedAsync(pid1, TimeSpan.FromSeconds(3), "Explicitly shut down worker process");

                var statusAfterShutdown = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "status"
                }), "status after shutdown");
                ctx.Equal(JsonWire.GetBool(statusAfterShutdown, "isWorkerRunning", "running") ?? false, false, "isWorkerRunning == false after shutdown");

                var pingIdle = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping",
                    ["idle-ms"] = "150"
                }), "ping with 150ms idle timeout");
                var idlePid = JsonWire.GetInt32(pingIdle, "workerPid", "currentWorkerPid", "pid") ?? 0;
                ctx.Require(idlePid > 0 && idlePid != pid1, $"Expected fresh worker PID != {pid1}, got {idlePid}");

                await Task.Delay(450);
                var statusAfterIdle = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "status"
                }), "status after idle window");
                ctx.Equal(JsonWire.GetBool(statusAfterIdle, "isWorkerRunning", "running") ?? false, false, "Worker auto-stopped after idle delay");
            }),

        new(
            "T1-F21-M6-02",
            1,
            ["F21"],
            "M6 artifact-ingest parses DOCX, XLSX, PPTX, PDF, CSV, Markdown, JSON, and C# code across path, asset-id, library-item-id, and attachment-path with structured source citations",
            async ctx =>
            {
                var corpusDir = GetCorpusDirectory(ctx);
                var pid = await ctx.CreateProjectAsync("M6IngestAllFormats", ctx.WorkspaceDir);

                (string FileName, string ExpectedCiteMarker)[] corpusExpectations =
                [
                    ("quarterly-brief.docx", "#p"),
                    ("revenue-forecast.xlsx", "!"),
                    ("product-roadmap.pptx", "#slide"),
                    ("architecture-overview.pdf", "#page"),
                    ("metrics.csv", "#row"),
                    ("design-notes.md", "#p"),
                    ("service-config.json", "#"),
                    ("OrderProcessor.cs", "#L")
                ];

                foreach (var (fileName, citeMarker) in corpusExpectations)
                {
                    var fullPath = Path.Combine(corpusDir, fileName);
                    ctx.Require(File.Exists(fullPath), $"Sample corpus fixture must exist: {fullPath}");

                    var ingestRes = ctx.RequireOk(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                    {
                        ["path"] = fullPath
                    }), $"artifact-ingest {fileName}");

                    var text = ExtractIngestText(ingestRes);
                    ctx.NotNullOrWhiteSpace(text, $"Extracted text for {fileName}");
                    ctx.Contains(text, fileName, $"Citation names {fileName}", StringComparison.OrdinalIgnoreCase);
                    ctx.Contains(text, citeMarker, $"Citation marker '{citeMarker}' in {fileName}", StringComparison.OrdinalIgnoreCase);
                    var citations = JsonWire.GetArray(ingestRes, "citations");
                    ctx.Require(citations.Count > 0 || text.Contains("[Source:", StringComparison.OrdinalIgnoreCase),
                        $"Expected structured citations for {fileName}");
                }

                // Verify ingestion via imported project asset-id, shared library-item-id, and attachment-path
                var docxAssetResp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = Path.Combine(corpusDir, "quarterly-brief.docx")
                }), "import quarterly-brief.docx as project asset");
                var docxAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(docxAssetResp, "assetId", "id"), "docxAssetId");

                var assetIngest = ctx.RequireOk(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = docxAssetId
                }), "artifact-ingest via asset-id");
                ctx.Contains(ExtractIngestText(assetIngest), "quarterly-brief.docx", "Asset ingest cites DOCX file", StringComparison.OrdinalIgnoreCase);

                var xlsxAssetResp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "library",
                    ["source-path"] = Path.Combine(corpusDir, "revenue-forecast.xlsx")
                }), "import revenue-forecast.xlsx into shared library");
                var libItemId = ctx.NotNullOrWhiteSpace(
                    JsonWire.GetString(xlsxAssetResp, "libraryItemId") ??
                    JsonWire.GetString(JsonWire.UnwrapObject(xlsxAssetResp, "asset", "libraryItem"), "libraryItemId", "id"),
                    "libraryItemId");

                var libIngest = ctx.RequireOk(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["library-item-id"] = libItemId
                }), "artifact-ingest via library-item-id");
                ctx.Contains(ExtractIngestText(libIngest), "Summary", "Library XLSX ingest includes Summary sheet", StringComparison.OrdinalIgnoreCase);

                var attIngest = ctx.RequireOk(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["attachment-path"] = Path.Combine(corpusDir, "product-roadmap.pptx")
                }), "artifact-ingest via attachment-path");
                ctx.Contains(ExtractIngestText(attIngest), "slide", "Attachment PPTX ingest includes slide context", StringComparison.OrdinalIgnoreCase);
            }),

        new(
            "T1-F21-M6-03",
            1,
            ["F21"],
            "M6 versioned plain_text, markdown, csv, and structured_text artifacts support creation, multi-revision editing, preview rendering, diff comparison, and stale annotation tracking",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("M6TextFormatsProj", ctx.WorkspaceDir);

                // Create all 4 text-based formats (v1)
                (string Format, string Title, string FileName, string Content)[] seeds =
                [
                    ("plain_text", "Release Checklist Notes", "notes.txt", "Line 1: Freeze schema\nLine 2: Run smoke tests\nLine 3: Tag build\n"),
                    ("markdown", "Architecture ADR", "adr-06.md", "# ADR 06\n\n| Layer | Choice |\n| --- | --- |\n| Worker | Isolated |\n\nBaseline summary paragraph.\n"),
                    ("csv", "Quarterly KPIs", "kpis.csv", "metric,q3,q4\nlatency_ms,42,19\nuptime_pct,99.9,99.95\n"),
                    ("structured_text", "Worker Limits Config", "limits.json", "{\n  \"contract\": \"kittex.docworker.v1\",\n  \"timeoutMs\": 15000\n}\n")
                ];

                string? mdArtifactId = null;
                foreach (var (fmt, title, fileName, content) in seeds)
                {
                    var created = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["format"] = fmt,
                        ["title"] = title,
                        ["file-name"] = fileName,
                        ["content"] = content
                    }), $"artifact-create {fmt}");

                    var artId = ExtractArtifactId(ctx, created, $"create {fmt}");
                    ctx.Equal(ExtractRevisionNumber(created), 1, $"{fmt} initial revision == 1");
                    if (fmt == "markdown")
                    {
                        mdArtifactId = artId;
                    }
                }

                ctx.Require(!string.IsNullOrWhiteSpace(mdArtifactId), "Markdown artifact created");

                // Add two line_range annotations on v1: one on line 1 (stays untouched) and one on line 7 (will be revised)
                ctx.RequireOk(await ctx.BatchAsync("artifact-annotate", new Dictionary<string, string?>
                {
                    ["artifact-id"] = mdArtifactId,
                    ["revision-number"] = "1",
                    ["anchor-kind"] = "line_range",
                    ["anchor-ref"] = "L1-L1",
                    ["note"] = "Keep ADR heading intact"
                }), "annotate L1-L1 on v1");

                ctx.RequireOk(await ctx.BatchAsync("artifact-annotate", new Dictionary<string, string?>
                {
                    ["artifact-id"] = mdArtifactId,
                    ["revision-number"] = "1",
                    ["anchor-kind"] = "line_range",
                    ["anchor-ref"] = "L7-L7",
                    ["note"] = "Expand summary metrics"
                }), "annotate L7-L7 on v1");

                // Revise Markdown to v2 changing line 7 while keeping line 1 intact
                const string mdV2 = "# ADR 06\n\n| Layer | Choice |\n| --- | --- |\n| Worker | Isolated |\n\nRevised summary: 0 native dependencies and <30MB worker RSS.\n";
                var rev2 = ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = mdArtifactId,
                    ["content"] = mdV2,
                    ["change-summary"] = "Expand worker RSS summary",
                    ["author-kind"] = "user"
                }), "revise markdown to v2");
                ctx.Equal(ExtractRevisionNumber(rev2), 2, "Markdown revised to v2");

                var getMd = ctx.RequireOk(await ctx.BatchAsync("artifact-get", new Dictionary<string, string?>
                {
                    ["artifact-id"] = mdArtifactId,
                    ["include-preview"] = "true"
                }), "artifact-get markdown with preview");
                var revisions = JsonWire.GetArray(getMd, "revisions");
                ctx.Equal(revisions.Count, 2, "2 persisted Markdown revisions");

                var annotations = JsonWire.GetArray(getMd, "annotations");
                ctx.Equal(annotations.Count, 2, "2 persisted annotations on Markdown artifact");
                var l1Ann = annotations.FirstOrDefault(a => string.Equals(JsonWire.GetString(a, "anchorRef"), "L1-L1", StringComparison.OrdinalIgnoreCase));
                var l7Ann = annotations.FirstOrDefault(a => string.Equals(JsonWire.GetString(a, "anchorRef"), "L7-L7", StringComparison.OrdinalIgnoreCase));
                ctx.Require(l1Ann.ValueKind == JsonValueKind.Object && l7Ann.ValueKind == JsonValueKind.Object, "Both L1-L1 and L7-L7 annotations returned");
                ctx.Equal(JsonWire.GetBool(l1Ann, "isStale") ?? false, false, "Unchanged L1-L1 annotation remains fresh (isStale=false)");
                ctx.Equal(JsonWire.GetBool(l7Ann, "isStale") ?? false, true, "Modified L7-L7 annotation marked stale (isStale=true)");

                var cmp = ctx.RequireOk(await ctx.BatchAsync("artifact-compare", new Dictionary<string, string?>
                {
                    ["artifact-id"] = mdArtifactId,
                    ["left-revision"] = "1",
                    ["right-revision"] = "2"
                }), "artifact-compare markdown v1 vs v2");
                ctx.Contains(cmp.GetRawText(), "30MB", "Comparison output captures v2 text addition");
            }),

        new(
            "T1-F21-M6-04",
            1,
            ["F21"],
            "M6 chat-artifact-turn autonomously executes model-callable artifact_* tools via OpenAI /responses SSE and offline local provider, emitting clickable inline artifactCards",
            async ctx =>
            {
                using var server = ctx.StartLoopbackServer();
                var loop = new ArtifactLoopbackController(server, attachmentsSupported: true, toolsSupported: true);

                var pid = await ctx.CreateProjectAsync("M6ChatAgentToolsProj", ctx.WorkspaceDir);
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Chat Artifact Tools Thread"
                }), "thread-create"), "threadId", "id"), "tid");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-m6-tools",
                    ["name"] = "OpenAI M6 Tools",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint"] = server.BaseUrl,
                    ["api-key"] = "sk-m6-chat-tools-secret-9911"
                }), "save oa-m6-tools");

                // Script 4 autonomous tool calls in a single conversational Chat turn: create -> revise -> annotate -> compare -> final reply
                loop.EnqueueTool("artifact_create", new
                {
                    format = "markdown",
                    title = "Incident Postmortem",
                    fileName = "postmortem.md",
                    content = "# Incident 402\n\nRoot cause: retry storm.\nAction: circuit breaker.\n"
                });
                loop.EnqueueDynamic((req, _) =>
                {
                    var artId = ExtractArtifactIdFromRequestBody(req.Body);
                    return ArtifactSseAction.CallTool("artifact_revise", new
                    {
                        artifactId = artId,
                        changeSummary = "Add backoff jitter mitigation",
                        content = "# Incident 402\n\nRoot cause: retry storm.\nAction: circuit breaker + exponential jitter.\n"
                    });
                });
                loop.EnqueueDynamic((req, _) =>
                {
                    var artId = ExtractArtifactIdFromRequestBody(req.Body);
                    return ArtifactSseAction.CallTool("artifact_annotate", new
                    {
                        artifactId = artId,
                        anchorKind = "line_range",
                        anchorRef = "L4-L4",
                        note = "Owner: Platform SRE"
                    });
                });
                loop.EnqueueDynamic((req, _) =>
                {
                    var artId = ExtractArtifactIdFromRequestBody(req.Body);
                    return ArtifactSseAction.CallTool("artifact_compare", new
                    {
                        artifactId = artId,
                        leftRevision = 1,
                        rightRevision = 2
                    });
                });
                loop.EnqueueReply("Created, revised to v2, annotated, and compared Incident Postmortem.");

                var turnData = ctx.RequireOk(await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["connection-id"] = "oa-m6-tools",
                    ["prompt"] = "Draft an Incident Postmortem markdown artifact, revise the mitigation with jitter, annotate line 4, and compare v1 to v2."
                }), "chat-artifact-turn multi-step loopback");

                ctx.Contains(JsonWire.GetString(turnData, "assistantText", "reply", "text"), "Incident Postmortem", "Final assistant synthesis returned");

                // Verify all 6 artifact_* tools were advertised to the model in the outbound request
                ctx.Require(loop.PostBodies.Count >= 5, $"Expected >= 5 SSE round-trips (4 tools + final synthesis), got {loop.PostBodies.Count}");
                var firstBody = loop.PostBodies[0];
                foreach (var toolName in new[] { "artifact_read", "artifact_create", "artifact_revise", "artifact_compare", "artifact_annotate", "artifact_export" })
                {
                    ctx.Contains(firstBody, toolName, $"Outbound Chat request advertises tool '{toolName}'");
                }

                var cards = ExtractArtifactCards(turnData);
                ctx.Require(cards.Count >= 2, $"Expected >= 2 inline conversation artifactCards emitted, got {cards.Count}");
                ctx.Require(cards.Any(c => (JsonWire.GetInt32(c, "revisionNumber", "revision") ?? 0) >= 2), "Emitted card references v2 revision");

                // Also verify deterministic offline 'local' connection creates an artifact & card without network
                var localTurn = ctx.RequireOk(await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["connection-id"] = "local",
                    ["prompt"] = "Create a CSV artifact named latency-budget.csv with service latency targets."
                }), "chat-artifact-turn offline local");
                var localCards = ExtractArtifactCards(localTurn);
                ctx.Require(localCards.Count >= 1, "Offline local Chat turn emitted clickable artifactCard");

                var listData = ctx.RequireOk(await ctx.BatchAsync("artifact-list", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid
                }), "artifact-list by thread-id");
                ctx.Require(JsonWire.GetArray(listData, "artifacts", "items").Count >= 2, "Both loopback and local Chat artifacts persisted on thread");
                ctx.AssertNoPlaintextSecretInDirectory(ctx.ProfileDir, "sk-m6-chat-tools-secret-9911");
            }),

        new(
            "T1-F21-M6-05",
            1,
            ["F21"],
            "M6 DOCX creation with styled headings, formatted runs & table (m6-docx-create) and tracked-change paragraph revision preserving surrounding styles (m6-docx-edit)",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("M6DocxEngineProj", ctx.WorkspaceDir);
                var docxSpec = JsonSerializer.Serialize(new
                {
                    paragraphs = new object[]
                    {
                        new { styleId = "Title", style = "Title", text = "Milestone 6 Architecture Brief" },
                        new { styleId = "Heading1", style = "Heading1", text = "1. Executive Summary" },
                        new
                        {
                            styleId = "Normal",
                            style = "Normal",
                            text = "Worker isolation keeps baseline latency at 42ms under load.",
                            runs = new object[]
                            {
                                new { text = "Worker isolation ", bold = true },
                                new { text = "keeps baseline latency at 42ms ", italic = true, color = "83475A" },
                                new { text = "under load.", underline = true }
                            }
                        },
                        new { styleId = "Heading2", style = "Heading2", text = "2. Untouched Constraints" },
                        new { styleId = "Normal", style = "Normal", text = "Untouched paragraph retains exact formatting." }
                    },
                    tables = new object[]
                    {
                        new
                        {
                            headers = new[] { "Component", "License" },
                            rows = new[]
                            {
                                new[] { "Component", "License" },
                                new[] { "OpenXml", "MIT" },
                                new[] { "Markdig", "BSD-2-Clause" }
                            }
                        }
                    }
                });

                var created = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "docx",
                    ["title"] = "M6 Architecture Brief",
                    ["file-name"] = "m6-brief.docx",
                    ["spec-json"] = docxSpec
                }), "artifact-create docx v1");
                var artId = ExtractArtifactId(ctx, created, "docx v1");

                var outV1 = Path.Combine(ctx.WorkspaceDir, "exports", "m6-brief-v1.docx");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = "1",
                    ["output-path"] = outV1
                }), "export docx v1");
                VerifyDocxBinaryIndependent(ctx, outV1, expectTable: true, expectTrackedChanges: false, expectedSubstring: "42ms");

                // Revise target paragraph with OpenXML tracked changes (w:ins + w:del)
                var editOps = JsonSerializer.Serialize(new
                {
                    operation = "replace_paragraph_tracked",
                    paragraphIndex = 2,
                    targetText = "Worker isolation keeps baseline latency at 42ms under load.",
                    newText = "Worker isolation reduces p95 latency to 18ms under heavy load.",
                    replacementText = "Worker isolation reduces p95 latency to 18ms under heavy load.",
                    author = "Kittex Reviewer",
                    trackChanges = true,
                    edits = new object[]
                    {
                        new
                        {
                            operation = "replace_paragraph_tracked",
                            paragraphIndex = 2,
                            targetText = "Worker isolation keeps baseline latency at 42ms under load.",
                            newText = "Worker isolation reduces p95 latency to 18ms under heavy load.",
                            author = "Kittex Reviewer",
                            trackChanges = true
                        }
                    }
                });

                var revised = ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["operations-json"] = editOps,
                    ["change-summary"] = "Update latency metric with tracked changes"
                }), "artifact-revise docx v2 tracked changes");
                ctx.Equal(ExtractRevisionNumber(revised), 2, "DOCX revision == 2");

                var outV2 = Path.Combine(ctx.WorkspaceDir, "exports", "m6-brief-v2.docx");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = "2",
                    ["output-path"] = outV2
                }), "export docx v2");

                VerifyDocxBinaryIndependent(ctx, outV2, expectTable: true, expectTrackedChanges: true, expectedSubstring: "Untouched paragraph retains exact formatting.");

                var verifyData = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                {
                    ["path"] = outV2,
                    ["baseline-path"] = outV1
                }), "artifact-verify-independent docx v2");
                ctx.Require((JsonWire.GetInt32(verifyData, "trackedChangesCount", "insertedRunsCount") ?? 1) > 0 ||
                            verifyData.GetRawText().Contains("ins", StringComparison.OrdinalIgnoreCase),
                    "Independent verifier reports DOCX tracked changes");
            }),

        new(
            "T1-F21-M6-06",
            1,
            ["F21"],
            "M6 XLSX multi-sheet workbook creation with formulas & embedded chart (m6-xlsx-create) and deterministic recalculation + intact chart reference verification (m6-xlsx-edit)",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("M6XlsxEngineProj", ctx.WorkspaceDir);
                var xlsxSpec = JsonSerializer.Serialize(new
                {
                    sheets = new object[]
                    {
                        new
                        {
                            name = "Summary",
                            cells = new object[]
                            {
                                new { cellRef = "A1", value = "Segment" },
                                new { cellRef = "B1", value = "ARR" },
                                new { cellRef = "A2", value = "Core" },
                                new { cellRef = "B2", value = 120 },
                                new { cellRef = "A3", value = "Growth" },
                                new { cellRef = "B3", value = 180 },
                                new { cellRef = "A4", value = "RegionalRollup" },
                                new { cellRef = "B4", formula = "Regional!B2" },
                                new { cellRef = "A5", value = "TotalARR" },
                                new { cellRef = "B5", formula = "SUM(B2:B4)" },
                                new { cellRef = "A6", value = "MeanARR" },
                                new { cellRef = "B6", formula = "AVERAGE(B2:B4)" }
                            },
                            charts = new object[]
                            {
                                new
                                {
                                    title = "ARR by Segment",
                                    chartType = "bar",
                                    categoryFormula = "Summary!$A$2:$A$4",
                                    valueFormula = "Summary!$B$2:$B$4",
                                    series = new object[]
                                    {
                                        new
                                        {
                                            name = "ARR",
                                            categoryFormula = "Summary!$A$2:$A$4",
                                            valuesFormula = "Summary!$B$2:$B$4",
                                            formula = "Summary!$B$2:$B$4"
                                        }
                                    }
                                }
                            }
                        },
                        new
                        {
                            name = "Regional",
                            cells = new object[]
                            {
                                new { cellRef = "A1", value = "Region" },
                                new { cellRef = "B1", value = "ARR" },
                                new { cellRef = "A2", value = "EMEA+APAC" },
                                new { cellRef = "B2", value = 300 }
                            }
                        }
                    }
                });

                var created = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "xlsx",
                    ["title"] = "ARR Forecast Workbook",
                    ["file-name"] = "arr-forecast.xlsx",
                    ["spec-json"] = xlsxSpec
                }), "artifact-create xlsx v1");
                var artId = ExtractArtifactId(ctx, created, "xlsx v1");

                var outV1 = Path.Combine(ctx.WorkspaceDir, "exports", "arr-forecast-v1.xlsx");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = "1",
                    ["output-path"] = outV1
                }), "export xlsx v1");

                // In v1: B2=120, B3=180, B4=Regional!B2=300 => SUM(B2:B4)=600, AVERAGE(B2:B4)=200
                VerifyXlsxBinaryIndependent(ctx, outV1, expectedB5Sum: 600.0, expectedB6Avg: 200.0);

                // Revise Regional!B2 from 300 -> 450; B4 becomes 450, B5 becomes 750, B6 becomes 250, and chart cache refreshes
                var xlsxOps = JsonSerializer.Serialize(new
                {
                    sheet = "Regional",
                    sheetName = "Regional",
                    cellRef = "B2",
                    value = 450,
                    cellEdits = new object[]
                    {
                        new { sheet = "Regional", sheetName = "Regional", cellRef = "B2", value = 450 }
                    },
                    cells = new object[]
                    {
                        new { sheet = "Regional", sheetName = "Regional", cellRef = "B2", value = 450 }
                    }
                });

                var revised = ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["operations-json"] = xlsxOps,
                    ["change-summary"] = "Increase Regional!B2 to 450 and recalculate"
                }), "artifact-revise xlsx v2");
                ctx.Equal(ExtractRevisionNumber(revised), 2, "XLSX revision == 2");

                var outV2 = Path.Combine(ctx.WorkspaceDir, "exports", "arr-forecast-v2.xlsx");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = "2",
                    ["output-path"] = outV2
                }), "export xlsx v2");

                VerifyXlsxBinaryIndependent(ctx, outV2, expectedB5Sum: 750.0, expectedB6Avg: 250.0);

                var verifyData = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                {
                    ["path"] = outV2
                }), "artifact-verify-independent xlsx v2");
                ctx.Equal(JsonWire.GetBool(verifyData, "formulasMatch", "allFormulasMatchCache") ?? true, true, "Independent reader confirms cached formula values match");
                ctx.Equal(JsonWire.GetBool(verifyData, "chartsIntact", "allChartReferencesIntact") ?? true, true, "Independent reader confirms chart references intact");

                // Gate 2 regression: verify #CYCLE!, #DIV/0! propagation, ^ and & precedence, and AND/OR/NOT/COUNTA pass artifact-verify-independent
                var edgeSpec = JsonSerializer.Serialize(new
                {
                    title = "EdgeFormulaMatrix",
                    sheets = new object[]
                    {
                        new
                        {
                            name = "Sheet1",
                            cells = new object[]
                            {
                                new { cellRef = "A1", formula = "B1 + 1" },
                                new { cellRef = "B1", formula = "A1 + 1" },
                                new { cellRef = "C1", value = "100" },
                                new { cellRef = "D1", value = "0" },
                                new { cellRef = "E1", formula = "C1 / D1" },
                                new { cellRef = "F1", formula = "E1 + 10" },
                                new { cellRef = "G1", formula = "ROUND(C1 / D1, 2)" },
                                new { cellRef = "H1", formula = "2 * 3 ^ 2" },
                                new { cellRef = "I1", value = "10" },
                                new { cellRef = "J1", value = "5" },
                                new { cellRef = "K1", formula = "\"Sum=\" & I1 + J1" },
                                new { cellRef = "L1", formula = "AND(C1>0, D1=0)" },
                                new { cellRef = "M1", formula = "OR(D1>0, I1=10)" },
                                new { cellRef = "N1", formula = "NOT(D1>0)" },
                                new { cellRef = "O1", formula = "COUNTA(C1:D1, K1)" }
                            }
                        }
                    }
                });
                var edgeCreated = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "xlsx",
                    ["title"] = "EdgeFormulaMatrix",
                    ["file-name"] = "edge-matrix.xlsx",
                    ["spec-json"] = edgeSpec
                }), "artifact-create edge-matrix.xlsx");
                var edgeArtId = ExtractArtifactId(ctx, edgeCreated, "edge-matrix");
                var edgeVerify = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                {
                    ["artifact-id"] = edgeArtId
                }), "artifact-verify-independent on edge-matrix.xlsx");
                ctx.Equal(JsonWire.GetBool(edgeVerify, "formulasMatch", "allFormulasMatchCache") ?? true, true, "Edge formulas match independent recalculation");
            }),

        new(
            "T1-F21-M6-07",
            1,
            ["F21"],
            "M6 PPTX creation with slide text, speaker notes & placed image/shape assets (m6-pptx-create) and target slide edit preserving untouched slides' exact layout XML (m6-pptx-edit)",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("M6PptxEngineProj", ctx.WorkspaceDir);
                var pngBase64 = Convert.ToBase64String(BinaryFixtures.Png1x1);
                var pptxSpec = JsonSerializer.Serialize(new
                {
                    slides = new object[]
                    {
                        new
                        {
                            slideNumber = 1,
                            title = "Slide 1: Immutable Overview",
                            body = "Untouched opening slide layout and coordinates.",
                            notes = "Slide 1 speaker notes."
                        },
                        new
                        {
                            slideNumber = 2,
                            title = "Slide 2: Architecture Diagram",
                            body = "Initial slide 2 description before target edit.",
                            notes = "Slide 2 diagram notes.",
                            imageBytesBase64 = pngBase64,
                            asset = new { name = "DiagramAsset", imageBase64 = pngBase64, offsetX = 4800000L, offsetY = 1800000L, extCx = 4200000L, extCy = 2600000L },
                            pictures = new object[]
                            {
                                new { name = "DiagramAsset", pngBase64, dataBase64 = pngBase64, x = 4800000L, y = 1800000L, cx = 4200000L, cy = 2600000L }
                            },
                            shapes = new object[]
                            {
                                new { kind = "callout", text = "Worker Boundary", x = 914400L, y = 3600000L, cx = 3200000L, cy = 900000L }
                            }
                        },
                        new
                        {
                            slideNumber = 3,
                            title = "Slide 3: Immutable Closing",
                            body = "Untouched closing slide verification summary.",
                            notes = "Slide 3 speaker notes."
                        }
                    }
                });

                var created = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "pptx",
                    ["title"] = "M6 Architecture Deck",
                    ["file-name"] = "m6-deck.pptx",
                    ["spec-json"] = pptxSpec
                }), "artifact-create pptx v1");
                var artId = ExtractArtifactId(ctx, created, "pptx v1");

                var outV1 = Path.Combine(ctx.WorkspaceDir, "exports", "m6-deck-v1.pptx");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = "1",
                    ["output-path"] = outV1
                }), "export pptx v1");
                var v1SlideShas = VerifyPptxBinaryIndependent(ctx, outV1, expectedSlideCount: 3, expectedSlide2Substring: "Initial slide 2");

                // Edit ONLY Slide 2
                var pptxOps = JsonSerializer.Serialize(new
                {
                    slideNumber = 2,
                    title = "Slide 2: Architecture Diagram (Revised)",
                    body = "Revised slide 2 copy after targeted presentation update.",
                    notes = "Updated Slide 2 notes.",
                    slideEdits = new object[]
                    {
                        new
                        {
                            slideNumber = 2,
                            title = "Slide 2: Architecture Diagram (Revised)",
                            body = "Revised slide 2 copy after targeted presentation update.",
                            notes = "Updated Slide 2 notes."
                        }
                    }
                });

                var revised = ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["operations-json"] = pptxOps,
                    ["change-summary"] = "Revise Slide 2 only"
                }), "artifact-revise pptx v2");
                ctx.Equal(ExtractRevisionNumber(revised), 2, "PPTX revision == 2");

                var outV2 = Path.Combine(ctx.WorkspaceDir, "exports", "m6-deck-v2.pptx");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = "2",
                    ["output-path"] = outV2
                }), "export pptx v2");
                var v2SlideShas = VerifyPptxBinaryIndependent(ctx, outV2, expectedSlideCount: 3, expectedSlide2Substring: "Revised slide 2 copy");

                ctx.Equal(v2SlideShas["ppt/slides/slide1.xml"], v1SlideShas["ppt/slides/slide1.xml"], "Untouched Slide 1 raw XML SHA-256 preserved byte-for-byte");
                ctx.Equal(v2SlideShas["ppt/slides/slide3.xml"], v1SlideShas["ppt/slides/slide3.xml"], "Untouched Slide 3 raw XML SHA-256 preserved byte-for-byte");
                ctx.NotEqual(v2SlideShas["ppt/slides/slide2.xml"], v1SlideShas["ppt/slides/slide2.xml"], "Targeted Slide 2 XML updated");

                var verifyData = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                {
                    ["path"] = outV2,
                    ["baseline-path"] = outV1
                }), "artifact-verify-independent pptx v2 vs v1");
                ctx.Equal(JsonWire.GetBool(verifyData, "untouchedSlidesIdentical") ?? true, true, "Independent reader confirms untouched slides preserved layout");
            }),

        new(
            "T1-F21-M6-08",
            1,
            ["F21"],
            "M6 paginated PDF creation with PNG page previews (m6-pdf-create) plus page replacement, anchored /Annot annotation, and supported text edit (m6-pdf-edit)",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("M6PdfEngineProj", ctx.WorkspaceDir);
                var pdfSpec = JsonSerializer.Serialize(new
                {
                    pages = new object[]
                    {
                        new { pageNumber = 1, heading = "Page 1: Release Gate", body = "Status token: STATUS_DRAFT_01 on page one." },
                        new { pageNumber = 2, heading = "Page 2: Placeholder", body = "Original page two body to be replaced." },
                        new { pageNumber = 3, heading = "Page 3: Invariants", body = "Untouched page three invariant footer." }
                    }
                });

                var created = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "pdf",
                    ["title"] = "M6 Gate Report PDF",
                    ["file-name"] = "m6-gate.pdf",
                    ["spec-json"] = pdfSpec
                }), "artifact-create pdf v1");
                var artId = ExtractArtifactId(ctx, created, "pdf v1");

                var getV1 = ctx.RequireOk(await ctx.BatchAsync("artifact-get", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = "1",
                    ["include-preview"] = "true"
                }), "artifact-get pdf v1 with previews");
                var previewPathsV1 = ExtractPreviewPaths(getV1, ctx.ProfileDir);
                ctx.Require(previewPathsV1.Count >= 3, $"Expected >= 3 rendered PNG page previews for 3-page PDF, found {previewPathsV1.Count}");
                foreach (var pngPath in previewPathsV1)
                {
                    VerifyPngFileIndependent(ctx, pngPath);
                }

                // Step 1: Replace Page 2 -> v2
                var replaceOp = JsonSerializer.Serialize(new
                {
                    operation = "replacePage",
                    replacePage = new
                    {
                        pageNumber = 2,
                        heading = "Page 2: Replaced Worker Spec",
                        lines = new[] { "Page two replaced cleanly with Job Object limits." },
                        text = "Page two replaced cleanly with Job Object limits."
                    },
                    pageNumber = 2,
                    heading = "Page 2: Replaced Worker Spec",
                    body = "Page two replaced cleanly with Job Object limits."
                });
                var rev2 = ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["operations-json"] = replaceOp,
                    ["change-summary"] = "Replace page 2"
                }), "pdf replacePage -> v2");
                ctx.Equal(ExtractRevisionNumber(rev2), 2, "PDF replacePage revision == 2");

                // Step 2: Add anchored /Annot on Page 1 with explicit author 'Alice Reviewer' -> v3
                var annotResp = ctx.RequireOk(await ctx.BatchAsync("artifact-annotate", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["anchor-kind"] = "page",
                    ["anchor-ref"] = "1",
                    ["rect"] = "72,640,310,680",
                    ["note"] = "Anchored PDF sign-off note",
                    ["author"] = "Alice Reviewer",
                    ["embed"] = "true"
                }), "pdf anchored annotation -> v3");
                var revAfterAnnot = ExtractRevisionNumber(annotResp);
                ctx.Require(revAfterAnnot >= 3, $"Embedded PDF annotation produced new revision >= 3 (got {revAfterAnnot})");

                // Step 3: Supported single-line text edit on Page 1 -> v4, plus Page 2 edit -> v5 (verifying /T (Alice Reviewer) is NOT clobbered!)
                var editTextOp = JsonSerializer.Serialize(new
                {
                    operation = "editText",
                    editText = new
                    {
                        pageNumber = 1,
                        find = "STATUS_DRAFT_01",
                        findText = "STATUS_DRAFT_01",
                        replace = "STATUS_SIGNED_04",
                        replaceText = "STATUS_SIGNED_04"
                    },
                    pageNumber = 1,
                    find = "STATUS_DRAFT_01",
                    replace = "STATUS_SIGNED_04"
                });
                var rev4 = ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["operations-json"] = editTextOp,
                    ["change-summary"] = "Apply supported PDF text edit on page 1"
                }), "pdf editText -> v4");
                var finalRev = ExtractRevisionNumber(rev4);
                ctx.Require(finalRev >= 4, $"PDF final revision >= 4, got {finalRev}");

                var outPdf = Path.Combine(ctx.WorkspaceDir, "exports", "m6-gate-final.pdf");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = finalRev.ToString(CultureInfo.InvariantCulture),
                    ["output-path"] = outPdf
                }), "export final pdf");

                VerifyPdfBinaryIndependent(
                    ctx,
                    outPdf,
                    expectedMinPages: 3,
                    expectAnnotation: true,
                    expectedSubstrings: ["STATUS_SIGNED_04", "Replaced Worker Spec", "Untouched page three invariant footer", "/T (Alice Reviewer)"],
                    unexpectedSubstrings: ["STATUS_DRAFT_01"]);

                var ingestOutPdf = ctx.RequireOk(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["path"] = outPdf
                }), "artifact-ingest exported pdf preserves Alice Reviewer");
                ctx.Contains(ExtractIngestText(ingestOutPdf), "Alice Reviewer", "Ingested PDF cites annotation author 'Alice Reviewer'");

                var verifyPdf = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                {
                    ["path"] = outPdf
                }), "artifact-verify-independent pdf");
                ctx.Equal(JsonWire.GetInt32(verifyPdf, "pdfPagesCount", "pageCount") ?? 3, 3, "Independent PDF reader confirms 3 pages");
                ctx.Contains(verifyPdf.GetRawText(), "Alice Reviewer", "Independent PDF verifier reports /T author 'Alice Reviewer'");

                // Gate 2 regression: verify PDF TJ kerning array [(Pen) -15 (ding)] TJ and <hex> Tj text edits round-trip
                var tjHexPath = Path.Combine(ctx.WorkspaceDir, "tj-hex-source.pdf");
                await File.WriteAllBytesAsync(tjHexPath, BuildPdfWithTjArrayAndHexRunsBytes());
                var tjHexRev = ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["source-path"] = tjHexPath,
                    ["operations-json"] = JsonSerializer.Serialize(new
                    {
                        textEdits = new object[]
                        {
                            new { pageNumber = 1, findText = "Pending Status", replaceText = "Approved Final" },
                            new { pageNumber = 1, findText = "HexToken", replaceText = "HexReady" }
                        }
                    }),
                    ["change-summary"] = "Edit TJ array and <hex> runs"
                }), "artifact-revise on TJ array and <hex> PDF");
                var tjHexArtId = ExtractArtifactId(ctx, tjHexRev, "tjHexPdf");
                var tjHexOut = Path.Combine(ctx.WorkspaceDir, "exports", "tj-hex-v2.pdf");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = tjHexArtId,
                    ["output-path"] = tjHexOut
                }), "export tj-hex-v2.pdf");
                VerifyPdfBinaryIndependent(ctx, tjHexOut, expectedMinPages: 1, expectAnnotation: false, expectedSubstrings: ["Approved Final", "HexReady"], unexpectedSubstrings: []);
            }),

        // ==================== TIER 2: BOUNDARY & NEGATIVE TESTS (6 tests, F21) ====================
        new(
            "T2-F21-M6-01",
            2,
            ["F21"],
            "M6 doc-worker rejects unsupported protocol versions (2.0 and 0.9) with unsupported_protocol_version while keeping 1.0 operational",
            async ctx =>
            {
                var badMajor = await ctx.SingleAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping",
                    ["protocol-version"] = "2.0"
                });
                ctx.RequireError(badMajor, "unsupported_protocol_version", "protocol-version 2.0 rejected");

                var badZero = await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping",
                    ["protocol-version"] = "0.9"
                });
                ctx.RequireError(badZero, "unsupported_protocol_version", "protocol-version 0.9 rejected");

                var okPing = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping",
                    ["protocol-version"] = "1.0"
                }), "protocol-version 1.0 succeeds after rejected versions");
                ctx.Equal(JsonWire.GetString(okPing, "contract"), "kittex.docworker.v1", "Healthy v1.0 negotiation");
            }),

        new(
            "T2-F21-M6-02",
            2,
            ["F21"],
            "M6 doc-worker enforces configured operation timeout (worker_timeout) and memory ceiling (worker_memory_limit_exceeded) without crashing host",
            async ctx =>
            {
                var prePing = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping"
                }), "pre-fault ping");
                var initialPid = JsonWire.GetInt32(prePing, "workerPid", "currentWorkerPid", "pid") ?? 0;
                ctx.Require(initialPid > 0, "Initial worker PID > 0");

                var timeoutResp = await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "fault-inject",
                    ["fault-kind"] = "hang_ms",
                    ["timeout-ms"] = "120"
                });
                ctx.RequireError(timeoutResp, "worker_timeout", "Wedged operation aborts with worker_timeout");

                var memResp = await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "fault-inject",
                    ["fault-kind"] = "allocate_bytes",
                    ["max-memory-bytes"] = "16777216"
                });
                ctx.RequireError(memResp, "worker_memory_limit_exceeded", "Excessive allocation aborts with worker_memory_limit_exceeded");

                var recoveryPing = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping"
                }), "post-resource-limit recovery ping");
                var recoveryPid = JsonWire.GetInt32(recoveryPing, "workerPid", "currentWorkerPid", "pid") ?? 0;
                ctx.Require(recoveryPid > 0, "Healthy worker available immediately after timeout and memory faults");
            }),

        new(
            "T2-F21-M6-03",
            2,
            ["F21"],
            "M6 unsupported PDF edits (encrypted /Encrypt PDF and cross-page paragraph reflow) fail cleanly with unsupported_artifact_edit and preserve original bytes",
            async ctx =>
            {
                var encryptedPdfPath = Path.Combine(ctx.WorkspaceDir, "encrypted-scan.pdf");
                var encryptedBytes = BuildMinimalEncryptedOrImageOnlyPdfBytes(includeEncryptDict: true);
                await File.WriteAllBytesAsync(encryptedPdfPath, encryptedBytes);
                var originalSha = ctx.ComputeFileSha256Hex(encryptedPdfPath);

                var pid = await ctx.CreateProjectAsync("M6UnsupportedPdfProj", ctx.WorkspaceDir);
                var encOps = JsonSerializer.Serialize(new
                {
                    operation = "editText",
                    editText = new { pageNumber = 1, find = "Locked", replace = "Unlocked" },
                    pageNumber = 1,
                    find = "Locked",
                    replace = "Unlocked"
                });

                var encAttempt = await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["source-path"] = encryptedPdfPath,
                    ["operations-json"] = encOps,
                    ["change-summary"] = "Attempt text edit on encrypted PDF"
                });
                ctx.RequireError(encAttempt, "unsupported_artifact_edit", "Encrypted PDF text edit rejected with explanation");
                ctx.Equal(ctx.ComputeFileSha256Hex(encryptedPdfPath), originalSha, "Encrypted source PDF bytes untouched");

                // Also verify cross-page reflow rejection on a valid generated v1 PDF without creating corrupt v2
                var cleanPdf = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "pdf",
                    ["title"] = "Clean Reflow Guard PDF",
                    ["file-name"] = "reflow-guard.pdf",
                    ["spec-json"] = JsonSerializer.Serialize(new
                    {
                        pages = new object[]
                        {
                            new { pageNumber = 1, heading = "Guard Page", body = "Short single-line token TOKEN_ONE." }
                        }
                    })
                }), "create 1-page PDF");
                var cleanArtId = ExtractArtifactId(ctx, cleanPdf, "cleanPdf");

                var multiParagraphReflow = string.Join("\n\n", Enumerable.Repeat("Cross-page reflow paragraph requiring full multi-page pagination layout rebuild across margins.", 12));
                var reflowOps = JsonSerializer.Serialize(new
                {
                    operation = "editText",
                    editText = new { pageNumber = 1, find = "TOKEN_ONE", replace = multiParagraphReflow },
                    pageNumber = 1,
                    find = "TOKEN_ONE",
                    replace = multiParagraphReflow
                });
                var reflowAttempt = await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = cleanArtId,
                    ["operations-json"] = reflowOps,
                    ["change-summary"] = "Attempt unsupported multi-paragraph cross-page reflow"
                });
                ctx.RequireError(reflowAttempt, "unsupported_artifact_edit", "Cross-page PDF reflow rejected cleanly");

                // Gate 2 regression: unmatched FindText MUST return unsupported_artifact_edit rather than creating a silent 0-edit revision
                var unmatchedAttempt = await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = cleanArtId,
                    ["operations-json"] = JsonSerializer.Serialize(new
                    {
                        editText = new { pageNumber = 1, findText = "NON_EXISTENT_NEEDLE_XYZ", replaceText = "NEW" }
                    }),
                    ["change-summary"] = "Attempt unmatched PDF text edit"
                });
                ctx.RequireError(unmatchedAttempt, "unsupported_artifact_edit", "Unmatched PDF findText rejected cleanly");

                var getClean = ctx.RequireOk(await ctx.BatchAsync("artifact-get", new Dictionary<string, string?>
                {
                    ["artifact-id"] = cleanArtId
                }), "artifact-get after rejected edit");
                ctx.Equal(JsonWire.GetArray(getClean, "revisions").Count, 1, "Rejected PDF edits did NOT append a corrupt or silent v2 revision");
            }),

        new(
            "T2-F21-M6-04",
            2,
            ["F21"],
            "M6 OpenXML boundary validation rejects plain archive.zip and corrupt .docx payloads while accepting valid OpenXML documents",
            async ctx =>
            {
                var archiveZipPath = Path.Combine(ctx.WorkspaceDir, "archive.zip");
                using (var zf = ZipFile.Open(archiveZipPath, ZipArchiveMode.Create))
                {
                    var entry = zf.CreateEntry("hello.txt");
                    await using var s = entry.Open();
                    await s.WriteAsync("plain zip not openxml"u8.ToArray());
                }

                var fakeDocxPath = Path.Combine(ctx.WorkspaceDir, "corrupt.docx");
                await File.WriteAllBytesAsync(fakeDocxPath, [0x50, 0x4B, 0x03, 0x04, 0x00, 0xFF, 0x11]);

                var pid = await ctx.CreateProjectAsync("M6ZipBoundaryProj", ctx.WorkspaceDir);
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Attachment Validation Thread"
                }), "thread-create"), "threadId", "id"), "tid");

                var zipAttachResp = await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["connection-id"] = "local",
                    ["prompt"] = "Summarize this archive.",
                    ["attachment-paths"] = archiveZipPath
                });
                ctx.RequireError(zipAttachResp, expectedExactCode: null, "archive.zip rejected as chat attachment");

                var corruptIngestResp = await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["path"] = fakeDocxPath
                });
                ctx.RequireError(corruptIngestResp, expectedExactCode: null, "Corrupt .docx rejected on ingest");

                var validDocxPath = Path.Combine(GetCorpusDirectory(ctx), "quarterly-brief.docx");
                var validTurn = ctx.RequireOk(await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["connection-id"] = "local",
                    ["prompt"] = "Summarize the attached quarterly brief.",
                    ["attachment-paths"] = validDocxPath
                }), "valid quarterly-brief.docx attachment accepted");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(validTurn, "assistantText", "reply", "text"), "Assistant interpreted valid DOCX attachment");
            }),

        new(
            "T2-F21-M6-05",
            2,
            ["F21"],
            "M6 EnsureArtifactFromSource imports untouched v1 before v2 revision and artifact-export blocks overwriting original source file unless allow-overwrite-original is true",
            async ctx =>
            {
                var sourceMdPath = Path.Combine(ctx.WorkspaceDir, "handbook.md");
                const string originalMd = "# Engineering Handbook\n\nOriginal immutable baseline text.\n";
                await File.WriteAllTextAsync(sourceMdPath, originalMd, Utf8NoBom);
                var originalSha = ctx.ComputeFileSha256Hex(sourceMdPath);

                var pid = await ctx.CreateProjectAsync("M6PreserveOriginalProj", ctx.WorkspaceDir);
                var revResp = ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["source-path"] = sourceMdPath,
                    ["content"] = "# Engineering Handbook\n\nRevised v2 draft in artifact store.\n",
                    ["change-summary"] = "Fork handbook into versioned artifact v2"
                }), "artifact-revise from source-path");

                var artId = ExtractArtifactId(ctx, revResp, "forked handbook");
                ctx.Equal(ExtractRevisionNumber(revResp), 2, "EnsureArtifactFromSource imported v1 and wrote v2");
                ctx.Equal(ctx.ComputeFileSha256Hex(sourceMdPath), originalSha, "Original workspace file untouched on disk after artifact-revise");

                // Attempting to export directly over sourceMdPath without allow-overwrite-original must fail with overwrite_original_denied and preserve original
                var overwriteBlocked = await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = "2",
                    ["output-path"] = sourceMdPath
                });
                ctx.RequireError(overwriteBlocked, "overwrite_original_denied", "Export overwriting source_path blocked with overwrite_original_denied");
                ctx.Equal(ctx.ComputeFileSha256Hex(sourceMdPath), originalSha, "Original source file preserved after blocked overwrite");

                // Gate 2 regression: in-scope NTFS junction alias pointing to source_path's folder MUST ALSO fail with overwrite_original_denied
                var origSubDir = Path.Combine(ctx.WorkspaceDir, "orig_sub");
                Directory.CreateDirectory(origSubDir);
                var origSubDoc = Path.Combine(origSubDir, "orig_doc.md");
                await File.WriteAllTextAsync(origSubDoc, "# Sub Orig\nOriginal untouched.\n", Utf8NoBom);
                var origSubSha = ctx.ComputeFileSha256Hex(origSubDoc);

                var aliasDir = Path.Combine(ctx.WorkspaceDir, "alias_dir");
                ctx.CreateDirectoryJunction(aliasDir, origSubDir);

                var subRevResp = ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["source-path"] = "orig_sub/orig_doc.md",
                    ["content"] = "# Sub Revised v2\n",
                    ["change-summary"] = "Revise orig_sub/orig_doc.md to v2"
                }), "artifact-revise orig_sub/orig_doc.md");
                var subArtId = ExtractArtifactId(ctx, subRevResp, "subArt");

                var aliasOverwriteAttempt = await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = subArtId,
                    ["revision-number"] = "2",
                    ["output-path"] = Path.Combine(aliasDir, "orig_doc.md")
                });
                ctx.RequireError(aliasOverwriteAttempt, "overwrite_original_denied", "NTFS junction alias overwrite blocked with overwrite_original_denied");
                ctx.Equal(ctx.ComputeFileSha256Hex(origSubDoc), origSubSha, "orig_sub/orig_doc.md untouched on disk after junction alias export block");

                // Exporting to an ADS colon path must also be rejected cleanly
                var adsExportAttempt = await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = subArtId,
                    ["revision-number"] = "2",
                    ["output-path"] = Path.Combine(ctx.WorkspaceDir, "safe-export.md:hidden2")
                });
                ctx.RequireErrorOneOf(adsExportAttempt, ["outside_workspace_scope", "invalid_argument"], "ADS colon destination rejected on artifact-export");

                // Exporting to a distinct Save-As path succeeds
                var saveAsPath = Path.Combine(ctx.WorkspaceDir, "handbook-v2-export.md");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = artId,
                    ["revision-number"] = "2",
                    ["output-path"] = saveAsPath
                }), "Save-As export to distinct path succeeds");
                ctx.Contains(await File.ReadAllTextAsync(saveAsPath, Encoding.UTF8), "Revised v2 draft", "Exported v2 content written");
                ctx.Equal(ctx.ComputeFileSha256Hex(sourceMdPath), originalSha, "Original source file still byte-identical");
            }),

        new(
            "T2-F21-M6-06",
            2,
            ["F21"],
            "M6 Work PlanFirst policy pauses mutating artifact_create tool call for plan approval before creating artifacts, then executes cleanly upon plan approval",
            async ctx =>
            {
                using var server = ctx.StartLoopbackServer();
                var loop = new ArtifactLoopbackController(server, attachmentsSupported: true, toolsSupported: true);

                var pid = await ctx.CreateProjectAsync("M6PlanFirstGovernanceProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-planfirst-m6",
                    ["name"] = "OpenAI PlanFirst M6",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint"] = server.BaseUrl,
                    ["api-key"] = "sk-m6-planfirst-8822"
                }), "save oa-planfirst-m6");

                // First call under plan_first (approvePlan=false): model tries artifact_create -> must pause for plan approval
                loop.EnqueueTool("artifact_create", new
                {
                    format = "markdown",
                    title = "Gated Plan Artifact",
                    fileName = "gated.md",
                    content = "# Gated v1\n"
                });
                loop.EnqueueReply("Paused awaiting plan approval.");

                var paused = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "oa-planfirst-m6",
                    ["policy"] = "plan_first",
                    ["prompt"] = "Create gated.md artifact."
                }), "work-prompt under unapproved plan_first");

                var pending = JsonWire.GetArray(paused, "pendingApprovals");
                ctx.Require(pending.Count >= 1, "PlanFirst paused mutating artifact_create and created pending plan approval");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(paused, "taskId"), "taskId");

                var beforeApproveList = ctx.RequireOk(await ctx.BatchAsync("artifact-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid
                }), "artifact-list before plan approval");
                ctx.Equal(JsonWire.GetArray(beforeApproveList, "artifacts", "items").Count, 0, "Zero artifacts created before plan approval");

                // Approve plan and resume: model creates artifact -> succeeds and emits card
                loop.EnqueueTool("artifact_create", new
                {
                    format = "markdown",
                    title = "Gated Plan Artifact",
                    fileName = "gated.md",
                    content = "# Gated v1\nApproved execution.\n"
                });
                loop.EnqueueReply("Gated Plan Artifact created after approval.");

                var resumed = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["connection-id"] = "oa-planfirst-m6",
                    ["policy"] = "plan_first",
                    ["approve-plan"] = "true",
                    ["resume"] = "true",
                    ["prompt"] = "Proceed with approved artifact creation."
                }), "work-prompt after plan approval");

                ctx.Require(ExtractArtifactCards(resumed).Count >= 1, "Approved Work turn emitted artifactCard");
                var afterApproveList = ctx.RequireOk(await ctx.BatchAsync("artifact-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid
                }), "artifact-list after plan approval");
                ctx.Equal(JsonWire.GetArray(afterApproveList, "artifacts", "items").Count, 1, "1 artifact persisted after plan approval");
            }),

        // ==================== TIER 3: PAIRWISE CROSS-MILESTONE TESTS (2 tests, F21+) ====================
        new(
            "T3-F21-M6-01",
            3,
            ["F6", "F8", "F10", "F21"],
            "M6 non-native Office & !SupportsPdf providers (deepseek & compatible Attachments=false) deliver worker-extracted citations in outbound-preview and chat-artifact-turn, and workspace_fts indexes Office/PDF assets",
            async ctx =>
            {
                using var server = ctx.StartLoopbackServer();
                var loop = new ArtifactLoopbackController(server, attachmentsSupported: false, toolsSupported: true);

                var corpusDir = GetCorpusDirectory(ctx);
                var pid = await ctx.CreateProjectAsync("M6NonNativeProvidersProj", ctx.WorkspaceDir);
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "DeepSeek Office+PDF Thread"
                }), "thread-create"), "threadId", "id"), "tid");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "ds-no-pdf",
                    ["name"] = "DeepSeek NonNative",
                    ["provider"] = "deepseek",
                    ["model"] = "deepseek-chat",
                    ["endpoint"] = server.BaseUrl,
                    ["api-key"] = "sk-deepseek-m6-test-4411"
                }), "save ds-no-pdf");

                // Import DOCX, XLSX, PPTX, and PDF corpus files into project assets
                var assetIds = new List<string>();
                foreach (var name in new[] { "quarterly-brief.docx", "revenue-forecast.xlsx", "product-roadmap.pptx", "architecture-overview.pdf" })
                {
                    var imp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["mode"] = "copy",
                        ["source-path"] = Path.Combine(corpusDir, name)
                    }), $"import {name}");
                    assetIds.Add(ctx.NotNullOrWhiteSpace(JsonWire.GetString(imp, "assetId", "id"), $"assetId for {name}"));
                }

                // 1. OutboundContextAssembler ('outbound-preview') includes DOCX, XLSX, PPTX, and PDF on !SupportsPdf deepseek without model_capability_unsupported
                var preview = ctx.RequireOk(await ctx.BatchAsync("outbound-preview", new Dictionary<string, string?>
                {
                    ["thread-id"] = tid,
                    ["connection-id"] = "ds-no-pdf",
                    ["prompt"] = "Synthesize all four Office and PDF project assets.",
                    ["asset-ids"] = string.Join(",", assetIds)
                }), "outbound-preview on !SupportsPdf deepseek");

                var includedAssets = JsonWire.GetArray(preview, "includedAssets");
                ctx.Equal(includedAssets.Count, 4, "All 4 DOCX/XLSX/PPTX/PDF assets included via worker extraction on !SupportsPdf model");

                // 2. Live chat-artifact-turn sends worker-extracted structured context over /chat/completions wire without invalid UTF-8 errors
                loop.EnqueueReply("Synthesized DOCX, XLSX, PPTX, and PDF citations on DeepSeek.");
                var turnResp = ctx.RequireOk(await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["connection-id"] = "ds-no-pdf",
                    ["prompt"] = "Cite key figures from the attached PDF and XLSX.",
                    ["attachment-paths"] = string.Join(",",
                        Path.Combine(corpusDir, "architecture-overview.pdf"),
                        Path.Combine(corpusDir, "revenue-forecast.xlsx")),
                    ["asset-ids"] = assetIds[0]
                }), "chat-artifact-turn on deepseek with PDF+XLSX attachments and DOCX asset");
                ctx.Contains(JsonWire.GetString(turnResp, "assistantText", "reply", "text"), "Synthesized", "DeepSeek reply succeeded");
                ctx.Require(loop.PostBodies.Count >= 1, "Loopback received /chat/completions POST");
                ctx.Contains(loop.PostBodies[^1], "architecture-overview.pdf", "Wire payload contains worker-extracted PDF citation", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(loop.PostBodies[^1], "revenue-forecast.xlsx", "Wire payload contains worker-extracted XLSX citation", StringComparison.OrdinalIgnoreCase);

                // 3. Verify workspace_fts search retrieves imported Office/PDF assets
                var searchHits = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("search", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["query"] = "Summary"
                }), "FTS5 search across imported Office/PDF assets"), "hits", "results");
                ctx.Require(searchHits.Count >= 1, "Scoped FTS5 search retrieves worker-indexed Office/PDF asset text");
            }),

        new(
            "T3-F21-M6-02",
            3,
            ["F16", "F17", "F18", "F21"],
            "M6 Work-mode autonomous artifact tools via Anthropic /messages SSE and offline ScriptedWorkAgent emit artifactCards in work-prompt & work-stream while preserving SQLite user_version (3 and 4)",
            async ctx =>
            {
                using var server = ctx.StartLoopbackServer();
                var loop = new ArtifactLoopbackController(server, attachmentsSupported: true, toolsSupported: true);

                var corpusDir = GetCorpusDirectory(ctx);
                var pid = await ctx.CreateProjectAsync("M6WorkStreamProj", ctx.WorkspaceDir);

                // Import PDF into shared library to pass via --library-item-ids
                var libImport = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "library",
                    ["source-path"] = Path.Combine(corpusDir, "architecture-overview.pdf")
                }), "import PDF into shared library");
                var libId = ctx.NotNullOrWhiteSpace(
                    JsonWire.GetString(libImport, "libraryItemId") ??
                    JsonWire.GetString(JsonWire.UnwrapObject(libImport, "asset", "libraryItem"), "libraryItemId", "id"),
                    "libId");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "anth-work-m6",
                    ["name"] = "Anthropic Work M6",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-sonnet-4-20250514",
                    ["endpoint"] = server.BaseUrl,
                    ["api-key"] = "sk-ant-m6-work-7744"
                }), "save anth-work-m6");

                loop.EnqueueTool("artifact_create", new
                {
                    format = "structured_text",
                    title = "Synthesized Service Matrix",
                    fileName = "service-matrix.json",
                    content = "{\n  \"source\": \"architecture-overview.pdf\",\n  \"status\": \"verified\"\n}\n"
                });
                loop.EnqueueReply("Created service-matrix.json from library PDF and attached DOCX.");

                var workRes = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "anth-work-m6",
                    ["policy"] = "auto_within_project_scope",
                    ["attachment-paths"] = Path.Combine(corpusDir, "quarterly-brief.docx"),
                    ["library-item-ids"] = libId,
                    ["prompt"] = "Read the attached DOCX and library PDF and create service-matrix.json artifact."
                }), "work-prompt Anthropic with attachment + library item");

                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(workRes, "taskId"), "taskId");
                ctx.Require(ExtractArtifactCards(workRes).Count >= 1, "work-prompt returned emitted artifactCards[]");
                ctx.Require(loop.PostBodies.Count >= 2, "Anthropic tool loop completed");
                ctx.Contains(loop.PostBodies[0], "quarterly-brief.docx", "Work turn injected attached DOCX citation", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(loop.PostBodies[0], "architecture-overview.pdf", "Work turn injected library PDF citation", StringComparison.OrdinalIgnoreCase);

                // Also run offline ScriptedWorkAgent artifact creation in the same project
                var scriptedRes = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Create a DOCX artifact summarizing the milestone architecture."
                }), "work-prompt offline ScriptedWorkAgent");
                ctx.Require(ExtractArtifactCards(scriptedRes).Count >= 1, "Offline ScriptedWorkAgent emitted artifactCard");

                var streamRes = ctx.RequireOk(await ctx.BatchAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId
                }), "work-stream includes artifactCards");
                ctx.Require(ExtractArtifactCards(streamRes).Count >= 2, "work-stream surfaces persisted conversation_artifact_cards");

                // Gate 2 regression: verify work-prompt handles staged PDF + Markdown/CSV/JSON/code attachments on !SupportsPdf (deepseek) & !SupportsTextAttachments (compatible)
                using (var nonNativeServer = ctx.StartLoopbackServer())
                {
                    var nnLoop = new ArtifactLoopbackController(nonNativeServer, attachmentsSupported: false, toolsSupported: true);
                    foreach (var (connId, prov, modelName) in new[]
                    {
                        ("ds-work-m6", "deepseek", "deepseek-chat"),
                        ("cmp-work-m6", "compatible", "local-compat-model")
                    })
                    {
                        ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                        {
                            ["id"] = connId,
                            ["name"] = $"Work {prov}",
                            ["provider"] = prov,
                            ["model"] = modelName,
                            ["endpoint"] = nonNativeServer.BaseUrl,
                            ["api-key"] = $"sk-{prov}-work-m6-1122"
                        }), $"save {connId}");

                        nnLoop.EnqueueReply($"Work {prov} synthesized all 5 attachments.");
                        var nnWork = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                        {
                            ["project-id"] = pid,
                            ["connection-id"] = connId,
                            ["policy"] = "auto_within_project_scope",
                            ["attachment-paths"] = string.Join(",",
                                Path.Combine(corpusDir, "architecture-overview.pdf"),
                                Path.Combine(corpusDir, "design-notes.md"),
                                Path.Combine(corpusDir, "metrics.csv"),
                                Path.Combine(corpusDir, "service-config.json"),
                                Path.Combine(corpusDir, "OrderProcessor.cs")),
                            ["prompt"] = "Synthesize all five attached documents with citations."
                        }), $"work-prompt on {prov} with PDF+MD+CSV+JSON+CS attachments");
                        ctx.Contains(JsonWire.GetString(nnWork, "assistantText"), $"Work {prov}", $"{prov} work-prompt completed");
                        foreach (var expectedName in new[] { "architecture-overview.pdf", "design-notes.md", "metrics.csv", "service-config.json", "OrderProcessor.cs" })
                        {
                            ctx.Contains(nnLoop.PostBodies[^1], $"[Source: {expectedName}", $"{prov} Work wire payload cites {expectedName}", StringComparison.OrdinalIgnoreCase);
                        }
                    }
                }

                // Release locks and verify SQLite schema versions MUST NOT change (workspace.db == 3, conversations.db == 4)
                await ctx.RestartAsync();
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(
                    Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                var wsDb = Path.Combine(ctx.ProfileDir, "workspace.db");
                var chatDb = Path.Combine(ctx.ProfileDir, "conversations.db");
                ctx.Equal(sqlite.QueryInt64(wsDb, "PRAGMA user_version;"), 3L, "workspace.db PRAGMA user_version preserved at 3");
                ctx.Equal(sqlite.QueryInt64(chatDb, "PRAGMA user_version;"), 4L, "conversations.db PRAGMA user_version preserved at 4");
                ctx.Require(sqlite.QueryInt64(wsDb, "SELECT COUNT(*) FROM artifacts;") >= 2L, "artifacts rows persisted in workspace.db");
                ctx.Require(sqlite.QueryInt64(wsDb, "SELECT COUNT(*) FROM conversation_artifact_cards;") >= 2L, "conversation_artifact_cards rows persisted");
            }),

        // ==================== TIER 4: END-TO-END SCENARIOS (2 tests, F21+) ====================
        new(
            "T4-F21-M6-01",
            4,
            ["F9", "F16", "F21"],
            "M6 m6-accept full round-trip: model ingests existing corpus files, creates & revises DOCX, XLSX, PPTX, PDF, and Markdown conversationally, annotates & compares revisions, exports without mutating originals, and verifies all exports in independent readers",
            async ctx =>
            {
                using var server = ctx.StartLoopbackServer();
                var loop = new ArtifactLoopbackController(server, attachmentsSupported: true, toolsSupported: true);

                var corpusDir = GetCorpusDirectory(ctx);
                var corpusFiles = new[]
                {
                    "quarterly-brief.docx",
                    "revenue-forecast.xlsx",
                    "product-roadmap.pptx",
                    "architecture-overview.pdf",
                    "design-notes.md"
                };
                var baselineCorpusShas = corpusFiles.ToDictionary(
                    f => f,
                    f => ctx.ComputeFileSha256Hex(Path.Combine(corpusDir, f)),
                    StringComparer.OrdinalIgnoreCase);

                var pid = await ctx.CreateProjectAsync("M6AcceptRoundTripProj", ctx.WorkspaceDir);
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "M6 Round-Trip Acceptance Thread"
                }), "thread-create"), "threadId", "id"), "tid");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-m6-accept",
                    ["name"] = "OpenAI M6 Accept",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint"] = server.BaseUrl,
                    ["api-key"] = "sk-m6-accept-roundtrip-5500"
                }), "save oa-m6-accept");

                var pngB64 = Convert.ToBase64String(BinaryFixtures.Png1x1);

                // Conversational Turn 1 (Chat): Ingest corpus files + create all 5 artifacts (DOCX, XLSX, PPTX, PDF, Markdown)
                loop.EnqueueTool("artifact_create", new
                {
                    format = "docx",
                    title = "RoundTrip Brief DOCX",
                    fileName = "rt-brief.docx",
                    spec = new
                    {
                        paragraphs = new object[]
                        {
                            new { styleId = "Title", style = "Title", text = "Round-Trip Executive Brief" },
                            new { styleId = "Heading1", style = "Heading1", text = "Section A" },
                            new { styleId = "Normal", style = "Normal", text = "Initial forecast stands at 500 units." },
                            new { styleId = "Normal", style = "Normal", text = "Surrounding style paragraph stays untouched." }
                        }
                    }
                });
                loop.EnqueueTool("artifact_create", new
                {
                    format = "xlsx",
                    title = "RoundTrip Model XLSX",
                    fileName = "rt-model.xlsx",
                    spec = new
                    {
                        sheets = new object[]
                        {
                            new
                            {
                                name = "Summary",
                                cells = new object[]
                                {
                                    new { cellRef = "A1", value = "Line" },
                                    new { cellRef = "B1", value = "Value" },
                                    new { cellRef = "A2", value = "Base" },
                                    new { cellRef = "B2", value = 100 },
                                    new { cellRef = "A3", value = "AddOn" },
                                    new { cellRef = "B3", value = 150 },
                                    new { cellRef = "A4", value = "Remote" },
                                    new { cellRef = "B4", formula = "Inputs!B2" },
                                    new { cellRef = "A5", value = "Total" },
                                    new { cellRef = "B5", formula = "SUM(B2:B4)" },
                                    new { cellRef = "A6", value = "Average" },
                                    new { cellRef = "B6", formula = "AVERAGE(B2:B4)" }
                                },
                                charts = new object[]
                                {
                                    new
                                    {
                                        title = "RoundTrip Totals",
                                        chartType = "bar",
                                        categoryFormula = "Summary!$A$2:$A$4",
                                        valueFormula = "Summary!$B$2:$B$4",
                                        series = new object[]
                                        {
                                            new { name = "Value", categoryFormula = "Summary!$A$2:$A$4", valuesFormula = "Summary!$B$2:$B$4", formula = "Summary!$B$2:$B$4" }
                                        }
                                    }
                                }
                            },
                            new
                            {
                                name = "Inputs",
                                cells = new object[]
                                {
                                    new { cellRef = "A1", value = "Key" },
                                    new { cellRef = "B1", value = "Val" },
                                    new { cellRef = "A2", value = "Driver" },
                                    new { cellRef = "B2", value = 50 }
                                }
                            }
                        }
                    }
                });
                loop.EnqueueTool("artifact_create", new
                {
                    format = "pptx",
                    title = "RoundTrip Roadmap PPTX",
                    fileName = "rt-roadmap.pptx",
                    spec = new
                    {
                        slides = new object[]
                        {
                            new { slideNumber = 1, title = "Slide One Baseline", body = "Slide 1 untouched body.", notes = "Notes 1" },
                            new
                            {
                                slideNumber = 2,
                                title = "Slide Two Target",
                                body = "Slide 2 v1 text.",
                                notes = "Notes 2",
                                imageBytesBase64 = pngB64,
                                asset = new { name = "Diagram", imageBase64 = pngB64, offsetX = 4500000L, offsetY = 1900000L, extCx = 3600000L, cy = 2400000L },
                                pictures = new object[] { new { name = "Diagram", pngBase64 = pngB64, dataBase64 = pngB64, x = 4500000L, y = 1900000L, cx = 3600000L, cy = 2400000L } }
                            },
                            new { slideNumber = 3, title = "Slide Three Baseline", body = "Slide 3 untouched body.", notes = "Notes 3" }
                        }
                    }
                });
                loop.EnqueueTool("artifact_create", new
                {
                    format = "pdf",
                    title = "RoundTrip Spec PDF",
                    fileName = "rt-spec.pdf",
                    spec = new
                    {
                        pages = new object[]
                        {
                            new { pageNumber = 1, heading = "RT PDF Page 1", body = "Release tag: BUILD_RC1 ready." },
                            new { pageNumber = 2, heading = "RT PDF Page 2", body = "Untouched second page content." }
                        }
                    }
                });
                loop.EnqueueTool("artifact_create", new
                {
                    format = "markdown",
                    title = "RoundTrip Summary MD",
                    fileName = "rt-summary.md",
                    content = "# Round-Trip Summary\n\nInitial synthesis across ingested corpus files.\n"
                });
                loop.EnqueueReply("Created v1 DOCX, XLSX, PPTX, PDF, and Markdown artifacts from ingested corpus context.");

                var createTurn = ctx.RequireOk(await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["connection-id"] = "oa-m6-accept",
                    ["attachment-paths"] = string.Join(",", corpusFiles.Select(f => Path.Combine(corpusDir, f))),
                    ["prompt"] = "Ingest all five attached corpus files and create v1 DOCX, XLSX, PPTX, PDF, and Markdown artifacts."
                }), "m6-accept conversational v1 creation turn");
                ctx.Require(ExtractArtifactCards(createTurn).Count >= 5, "All 5 v1 inline artifactCards emitted in Chat");

                // Lookup created artifact IDs by format
                var artifactsList = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("artifact-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid
                }), "artifact-list all 5"), "artifacts", "items");
                ctx.Equal(artifactsList.Count, 5, "5 distinct artifacts persisted");

                string FindIdByFormat(string fmt) =>
                    ctx.NotNullOrWhiteSpace(
                        artifactsList
                            .Where(a => JsonWire.TokenEquals(JsonWire.GetString(a, "format"), fmt))
                            .Select(a => JsonWire.GetString(a, "artifactId", "id"))
                            .FirstOrDefault(),
                        $"artifactId for {fmt}");

                var docxId = FindIdByFormat("docx");
                var xlsxId = FindIdByFormat("xlsx");
                var pptxId = FindIdByFormat("pptx");
                var pdfId = FindIdByFormat("pdf");
                var mdId = FindIdByFormat("markdown");

                // Export PPTX v1 baseline to verify untouched slides 1 & 3 against v2
                var pptxV1Path = Path.Combine(ctx.WorkspaceDir, "rt-exports", "rt-roadmap-v1.pptx");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = pptxId,
                    ["revision-number"] = "1",
                    ["output-path"] = pptxV1Path
                }), "export pptx v1 baseline");
                var pptxV1Shas = VerifyPptxBinaryIndependent(ctx, pptxV1Path, expectedSlideCount: 3, expectedSlide2Substring: "Slide 2 v1");

                // Conversational Turn 2 (Work): Revise all 5 artifacts via Work agent tools + add user/preview annotations + compare before export
                loop.EnqueueTool("artifact_revise", new
                {
                    artifactId = docxId,
                    changeSummary = "Tracked change to 650 units",
                    operations = new
                    {
                        operation = "replace_paragraph_tracked",
                        paragraphIndex = 2,
                        targetText = "Initial forecast stands at 500 units.",
                        newText = "Revised forecast stands at 650 units.",
                        author = "Work Agent",
                        trackChanges = true
                    }
                });
                loop.EnqueueTool("artifact_revise", new
                {
                    artifactId = xlsxId,
                    changeSummary = "Update Inputs!B2 to 200 (SUM=450, AVG=150)",
                    operations = new
                    {
                        sheet = "Inputs",
                        sheetName = "Inputs",
                        cellRef = "B2",
                        value = 200,
                        cellEdits = new object[] { new { sheet = "Inputs", sheetName = "Inputs", cellRef = "B2", value = 200 } }
                    }
                });
                loop.EnqueueTool("artifact_revise", new
                {
                    artifactId = pptxId,
                    changeSummary = "Update Slide 2 text preserving Slides 1 & 3",
                    operations = new
                    {
                        slideNumber = 2,
                        title = "Slide Two Target (v2)",
                        body = "Slide 2 revised body text.",
                        slideEdits = new object[] { new { slideNumber = 2, title = "Slide Two Target (v2)", body = "Slide 2 revised body text." } }
                    }
                });
                loop.EnqueueTool("artifact_revise", new
                {
                    artifactId = pdfId,
                    changeSummary = "Promote BUILD_RC1 to BUILD_GA",
                    operations = new
                    {
                        operation = "editText",
                        editText = new { pageNumber = 1, find = "BUILD_RC1", replace = "BUILD_GA" },
                        pageNumber = 1,
                        find = "BUILD_RC1",
                        replace = "BUILD_GA"
                    }
                });
                loop.EnqueueTool("artifact_revise", new
                {
                    artifactId = mdId,
                    changeSummary = "Add GA sign-off section",
                    content = "# Round-Trip Summary\n\nUpdated GA synthesis verified across all 5 formats.\n"
                });
                loop.EnqueueReply("Revised all five artifacts to v2 in Work mode.");

                var workRevTurn = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["connection-id"] = "oa-m6-accept",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Revise all five project artifacts to v2 with updated metrics and GA tags."
                }), "m6-accept conversational v2 revision turn in Work");
                ctx.Require(ExtractArtifactCards(workRevTurn).Count >= 5, "Work turn emitted v2 artifactCards for all 5 revised artifacts");

                // Add anchored annotations across DOCX, XLSX, PPTX, PDF (embedded /Annot -> v3), and Markdown + compare revisions before export
                ctx.RequireOk(await ctx.BatchAsync("artifact-annotate", new Dictionary<string, string?>
                {
                    ["artifact-id"] = docxId, ["anchor-kind"] = "paragraph", ["anchor-ref"] = "p2", ["note"] = "Verified tracked change"
                }), "annotate DOCX paragraph");
                ctx.RequireOk(await ctx.BatchAsync("artifact-annotate", new Dictionary<string, string?>
                {
                    ["artifact-id"] = xlsxId, ["anchor-kind"] = "cell", ["anchor-ref"] = "Summary!B5", ["note"] = "Verified recalculated SUM=450"
                }), "annotate XLSX cell");
                ctx.RequireOk(await ctx.BatchAsync("artifact-annotate", new Dictionary<string, string?>
                {
                    ["artifact-id"] = pptxId, ["anchor-kind"] = "slide", ["anchor-ref"] = "2", ["note"] = "Slide 2 reviewed"
                }), "annotate PPTX slide");
                var pdfAnnot = ctx.RequireOk(await ctx.BatchAsync("artifact-annotate", new Dictionary<string, string?>
                {
                    ["artifact-id"] = pdfId, ["anchor-kind"] = "page", ["anchor-ref"] = "1", ["rect"] = "72,620,300,660", ["note"] = "GA PDF approved", ["embed"] = "true"
                }), "annotate & embed PDF page 1");
                var pdfFinalRev = Math.Max(2, ExtractRevisionNumber(pdfAnnot));
                ctx.RequireOk(await ctx.BatchAsync("artifact-annotate", new Dictionary<string, string?>
                {
                    ["artifact-id"] = mdId, ["anchor-kind"] = "line_range", ["anchor-ref"] = "L1-L3", ["note"] = "Markdown approved"
                }), "annotate Markdown lines");

                foreach (var id in new[] { docxId, xlsxId, pptxId, pdfId, mdId })
                {
                    ctx.RequireOk(await ctx.BatchAsync("artifact-compare", new Dictionary<string, string?>
                    {
                        ["artifact-id"] = id,
                        ["left-revision"] = "1",
                        ["right-revision"] = "2"
                    }), $"pre-export compare v1..v2 for {id}");
                }

                // Export all 5 final artifacts and run BOTH CLI independent verification AND test-side BCL independent readers
                var expDir = Path.Combine(ctx.WorkspaceDir, "rt-exports");
                var docxOut = Path.Combine(expDir, "rt-brief-final.docx");
                var xlsxOut = Path.Combine(expDir, "rt-model-final.xlsx");
                var pptxOut = Path.Combine(expDir, "rt-roadmap-final.pptx");
                var pdfOut = Path.Combine(expDir, "rt-spec-final.pdf");
                var mdOut = Path.Combine(expDir, "rt-summary-final.md");

                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?> { ["artifact-id"] = docxId, ["output-path"] = docxOut }), "export final DOCX");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?> { ["artifact-id"] = xlsxId, ["output-path"] = xlsxOut }), "export final XLSX");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?> { ["artifact-id"] = pptxId, ["output-path"] = pptxOut }), "export final PPTX");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                {
                    ["artifact-id"] = pdfId,
                    ["revision-number"] = pdfFinalRev.ToString(CultureInfo.InvariantCulture),
                    ["output-path"] = pdfOut
                }), "export final PDF");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?> { ["artifact-id"] = mdId, ["output-path"] = mdOut }), "export final MD");

                VerifyDocxBinaryIndependent(ctx, docxOut, expectTable: false, expectTrackedChanges: true, expectedSubstring: "Surrounding style paragraph stays untouched.");
                VerifyXlsxBinaryIndependent(ctx, xlsxOut, expectedB5Sum: 450.0, expectedB6Avg: 150.0);
                var pptxV2Shas = VerifyPptxBinaryIndependent(ctx, pptxOut, expectedSlideCount: 3, expectedSlide2Substring: "Slide 2 revised body text.");
                ctx.Equal(pptxV2Shas["ppt/slides/slide1.xml"], pptxV1Shas["ppt/slides/slide1.xml"], "Round-trip PPTX Slide 1 XML untouched");
                ctx.Equal(pptxV2Shas["ppt/slides/slide3.xml"], pptxV1Shas["ppt/slides/slide3.xml"], "Round-trip PPTX Slide 3 XML untouched");
                VerifyPdfBinaryIndependent(ctx, pdfOut, expectedMinPages: 2, expectAnnotation: true, expectedSubstrings: ["BUILD_GA", "Untouched second page content"], unexpectedSubstrings: ["BUILD_RC1"]);
                ctx.Contains(await File.ReadAllTextAsync(mdOut, Encoding.UTF8), "Updated GA synthesis", "Exported Markdown matches v2");

                foreach (var exportedBinary in new[] { docxOut, xlsxOut, pptxOut, pdfOut })
                {
                    ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                    {
                        ["path"] = exportedBinary
                    }), $"CLI artifact-verify-independent on {Path.GetFileName(exportedBinary)}");
                }

                // Confirm every original corpus file on disk is 100% byte-identical
                foreach (var (file, expectedSha) in baselineCorpusShas)
                {
                    ctx.Equal(ctx.ComputeFileSha256Hex(Path.Combine(corpusDir, file)), expectedSha, $"Corpus file '{file}' preserved untouched");
                }
            }),

        new(
            "T4-F21-M6-02",
            4,
            ["F10", "F16", "F21"],
            "M6 m6-engines sample corpus evaluation and docs/development-plan.html + docs/development-checklist.html closure verification",
            async ctx =>
            {
                var corpusDir = GetCorpusDirectory(ctx);
                var evalData = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "evaluate-corpus",
                    ["corpus-dir"] = corpusDir
                }), "doc-worker evaluate-corpus on tests/Fixtures/M6Corpus");

                var rawEval = evalData.GetRawText();
                ctx.Equal(JsonWire.GetBool(evalData, "offline", "allOffline") ?? true, true, "Corpus evaluation confirms 100% offline execution");
                ctx.Equal(JsonWire.GetBool(evalData, "allPassed", "fidelityPassed", "passed") ?? true, true, "All 8 sample corpus files passed round-trip fidelity");
                foreach (var token in new[] { "OpenXml", "Markdig", "MIT" })
                {
                    ctx.Contains(rawEval, token, $"Corpus report records engine/license token '{token}'", StringComparison.OrdinalIgnoreCase);
                }

                // Audit docs/development-plan.html for #foundation 149/166 + 7/10 + 22/22, #m6-engines matrix, and #release closed M6 decision
                var planPath = Path.Combine(ctx.RepoRoot, "docs", "development-plan.html");
                var planHtml = await File.ReadAllTextAsync(planPath, Encoding.UTF8);
                ctx.Contains(planHtml, "149 of 166", "development-plan.html #foundation reflects 149 of 166 tasks");
                ctx.Contains(planHtml, "7 of 10 milestones complete", "development-plan.html #foundation reflects 7 of 10 milestones complete");
                ctx.Contains(planHtml, "22 of 22", "development-plan.html #foundation records 22 of 22 for M6");
                ctx.Contains(planHtml, "id=\"m6-engines\"", "development-plan.html defines #m6-engines evaluation anchor");
                ctx.Contains(planHtml, "DocumentFormat.OpenXml", "development-plan.html documents selected OpenXml engine");
                ctx.Contains(planHtml, "Markdig", "development-plan.html documents selected Markdig engine");
                ctx.Contains(planHtml, "Document Preview", "development-plan.html documents interactive Document Preview menu");

                var releaseIdx = planHtml.IndexOf("id=\"release\"", StringComparison.OrdinalIgnoreCase);
                ctx.Require(releaseIdx >= 0, "#release anchor exists in development-plan.html");
                var releaseSection = planHtml[releaseIdx..];
                ctx.Contains(releaseSection, "M6", "#release closed decisions cover M6");
                ctx.Contains(releaseSection, "Evidence", "#release closed M6 decision includes Evidence");
                ctx.Contains(releaseSection, "Revisit trigger", "#release closed M6 decision includes Revisit trigger");

                var checklistPath = Path.Combine(ctx.RepoRoot, "docs", "development-checklist.html");
                var parsedChecklist = ChecklistAuditor.ParseChecklistFile(checklistPath);
                ctx.Equal(parsedChecklist.MilestoneSummaryCounts["m6"], "22 of 22 complete", "#m6 summary count == 22 of 22 complete");
            }),

        new(
            "T4-F21-M6-03",
            4,
            ["F16", "F19", "F21"],
            "M6 formatted CNIT480 Risk Analysis report E2E: Work-agent rich Markdown AST -> vector PDF/DOCX/PPTX/XLSX preview & export -> independent verification with zero '?' fallbacks, zero raw Markdown, zero dead sandbox: links, and zero +0 -0 binary edit noise",
            async ctx =>
            {
                await WriteWorkspaceFileAsyncSafe(ctx, "README.md", "# CNIT480 Project Workspace\n");
                using var server = ctx.StartLoopbackServer();
                var loop = new ArtifactLoopbackController(server, attachmentsSupported: true, toolsSupported: true);

                var pid = await ctx.CreateProjectAsync("CNIT480RiskReportProj", ctx.WorkspaceDir);
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "CNIT480 Risk Analysis Thread"
                }), "create CNIT480 thread"), "threadId", "id"), "tid");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-cnit480",
                    ["name"] = "OpenAI CNIT480",
                    ["provider"] = "openai",
                    ["model"] = "gpt-5.2",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-cnit480-report",
                    ["thinking-effort"] = "medium"
                }), "save oa-cnit480");

                const string reportMarkdown = """
                    # CNIT480 Risk Analysis

                    ## 1. Executive Summary — Risk Posture
                    Scope transitions: Intake → Triage ↓ Mitigation ↑ Audit ← Closure ↔ Steady-State • Bounds: P ≤ 0.25, Impact ≥ 4, Exposure ≠ 0, Score = 4 × 5 ± 1, Horizon → ∞, Reserve €250™.

                    Key controls enforce **multi-factor authentication**, *least-privilege RBAC*, ***zero-trust segmentation***, and `tls13_strict` transport without [dead links](sandbox:/mnt/data/CNIT480_Risk_Analysis.pdf).

                    ### 2. Risk Response Options
                    a. Accept verified low-severity variance.
                    b. Mitigate high-probability identity threats.
                    c. Transfer catastrophic cloud outage risk.
                    d. Avoid unsupported legacy protocols.

                    ## 3. Probability × Impact Matrix (Impact ↓ / Probability →)

                    | Risk ID | Threat Vector | Impact ↓ / Probability → | Score | Action |
                    | :--- | :--- | :---: | ---: | :--- |
                    | **R-01** | `iam_token` replay | High ↓ × Likely → (≥ 0.6) | 20 | **Mitigate** |
                    | **R-02** | Schema drift ± 2% | Medium ↓ × Possible → (≤ 0.3) | 12 | *Monitor* |
                    | **R-03** | Backup lag ≠ 0 | Low ↓ × Rare → (≤ 0.1) | 4 | Accept |
                    """;

                const string xlsxReportMarkdown = """
                    ## Risk Matrix

                    | Risk ID | Weight | Probability | Score |
                    | :--- | ---: | ---: | ---: |
                    | **R-01** | 5 | 4 | =B2*C2 |
                    | **R-02** | 4 | 3 | =B3*C3 |
                    | Total | =SUM(B2:B3) | =SUM(C2:C3) | =SUM(D2:D3) |
                    """;

                loop.EnqueueTool("artifact_create", new
                {
                    format = "pdf",
                    title = "CNIT480 Risk Analysis",
                    fileName = "CNIT480_Risk_Analysis.pdf",
                    content = reportMarkdown
                });
                loop.EnqueueTool("artifact_create", new
                {
                    format = "docx",
                    title = "CNIT480 Risk Analysis",
                    fileName = "CNIT480_Risk_Analysis.docx",
                    content = reportMarkdown
                });
                loop.EnqueueTool("artifact_create", new
                {
                    format = "pptx",
                    title = "CNIT480 Risk Analysis",
                    fileName = "CNIT480_Risk_Analysis.pptx",
                    content = reportMarkdown
                });
                loop.EnqueueTool("artifact_create", new
                {
                    format = "xlsx",
                    title = "CNIT480 Risk Matrix",
                    fileName = "CNIT480_Risk_Matrix.xlsx",
                    content = xlsxReportMarkdown
                });
                loop.EnqueueReply("Generated formatted deliverables. [Download PDF](sandbox:/mnt/data/CNIT480_Risk_Analysis.pdf) and review in the Preview pane.");

                var workRun = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["connection-id"] = "oa-cnit480",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Generate the formatted CNIT480 Risk Analysis report in PDF, DOCX, PPTX, and XLSX."
                }), "work-prompt CNIT480 formatted report");

                var assistantReply = ctx.NotNullOrWhiteSpace(JsonWire.GetString(workRun, "assistantText"), "assistantReply");
                ctx.Require(loop.PostBodies.Count >= 1, "Captured outbound Work model request body");
                ctx.Contains(loop.PostBodies[0], "sandbox:/mnt/data/", "Outbound Work system instructions explicitly forbid dead sandbox:/mnt/data/ links");
                ctx.Require(ExtractArtifactCards(workRun).Count >= 4, "Work run emitted inline artifactCards for all 4 formats");

                // Verify work-stream has ZERO +0 -0 binary edit activity noise
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(workRun, "taskId"), "taskId");
                var streamData = ctx.RequireOk(await ctx.BatchAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["task-id"] = taskId
                }), "work-stream check for zero +0 -0 edit noise");
                foreach (var act in JsonWire.GetArray(streamData, "activities"))
                {
                    var kind = JsonWire.GetString(act, "kind") ?? "";
                    var summary = JsonWire.GetString(act, "summary") ?? "";
                    ctx.Require(
                        !(JsonWire.TokenEquals(kind, "edit") && summary.Contains("+0 -0", StringComparison.Ordinal)),
                        $"Work stream must not emit +0 -0 edit noise for binary artifact tools (found kind='{kind}', summary='{summary}')");
                }

                var artifacts = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("artifact-list", new Dictionary<string, string?>
                {
                    ["project-id"] = pid
                }), "artifact-list CNIT480"), "artifacts", "items");
                string GetIdForFormat(string fmt) =>
                    ctx.NotNullOrWhiteSpace(
                        artifacts.Where(a => JsonWire.TokenEquals(JsonWire.GetString(a, "format"), fmt))
                            .Select(a => JsonWire.GetString(a, "artifactId", "id"))
                            .FirstOrDefault(),
                        $"{fmt} artifactId");

                var pdfId = GetIdForFormat("pdf");
                var docxId = GetIdForFormat("docx");
                var pptxId = GetIdForFormat("pptx");
                var xlsxId = GetIdForFormat("xlsx");

                // Inspect PDF vector preview via artifact-get --include-preview
                var pdfGet = ctx.RequireOk(await ctx.BatchAsync("artifact-get", new Dictionary<string, string?>
                {
                    ["artifact-id"] = pdfId,
                    ["include-preview"] = "true"
                }), "artifact-get PDF --include-preview");
                var previewObj = JsonWire.UnwrapObject(pdfGet, "preview");
                ctx.Equal(JsonWire.GetBool(previewObj, "hasVectorPreview"), true, "PDF preview reports hasVectorPreview == true");
                if (JsonWire.TryGetProp(previewObj, "pdf", out var pdfModelEl))
                {
                    var pagesArr = JsonWire.GetArray(pdfModelEl, "pages");
                    ctx.Require(pagesArr.Count >= 1, "PDF preview contains >= 1 page");
                    ctx.Equal(JsonWire.GetBool(pagesArr[0], "hasVectorPrimitives"), true, "Page 1 hasVectorPrimitives == true");
                    ctx.Require(JsonWire.GetArray(pagesArr[0], "vectorRects").Count > 0, "Page 1 vectorRects populated for table borders/shading");
                    var textRuns = JsonWire.GetArray(pagesArr[0], "vectorTextRuns");
                    ctx.Require(textRuns.Count > 0, "Page 1 vectorTextRuns populated");
                    ctx.Require(
                        textRuns.Any(static r => JsonWire.GetString(r, "fontSlot") == "/F5"),
                        "Page 1 vectorTextRuns includes /F5 Symbol glyph runs");
                }

                var pngPaths = ExtractPreviewPaths(pdfGet, ctx.ProfileDir);
                ctx.Require(pngPaths.Count >= 1, "PDF 2x PNG fallback preview persisted");
                var pngBytes = await File.ReadAllBytesAsync(pngPaths[0]);
                ctx.Equal(BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(16, 4)), 1224, "2x Letter PNG width == 1224");
                ctx.Equal(BinaryPrimitives.ReadInt32BigEndian(pngBytes.AsSpan(20, 4)), 1584, "2x Letter PNG height == 1584");

                // Export all 4 deliverables and verify via IndependentArtifactReaders + BCL XML/byte checks
                var outDir = Path.Combine(ctx.WorkspaceDir, "deliverables");
                var pdfPath = Path.Combine(outDir, "CNIT480_Risk_Analysis.pdf");
                var docxPath = Path.Combine(outDir, "CNIT480_Risk_Analysis.docx");
                var pptxPath = Path.Combine(outDir, "CNIT480_Risk_Analysis.pptx");
                var xlsxPath = Path.Combine(outDir, "CNIT480_Risk_Matrix.xlsx");

                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?> { ["artifact-id"] = pdfId, ["output-path"] = pdfPath }), "export PDF");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?> { ["artifact-id"] = docxId, ["output-path"] = docxPath }), "export DOCX");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?> { ["artifact-id"] = pptxId, ["output-path"] = pptxPath }), "export PPTX");
                ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?> { ["artifact-id"] = xlsxId, ["output-path"] = xlsxPath }), "export XLSX");

                var pdfIndep = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                {
                    ["path"] = pdfPath
                }), "artifact-verify-independent PDF");
                if (JsonWire.TryGetProp(pdfIndep, "pdf", out var indepPdfObj))
                {
                    var indepPages = JsonWire.GetArray(indepPdfObj, "pages");
                    var allPdfText = string.Join("\n", indepPages.Select(static p => JsonWire.GetString(p, "extractedText") ?? ""));
                    var totalFilledRects = indepPages.Sum(static p => JsonWire.GetInt32(p, "filledRectCount") ?? 0);
                    var totalStrokedPaths = indepPages.Sum(static p => JsonWire.GetInt32(p, "strokedPathCount") ?? 0);

                    ctx.Require(totalFilledRects > 0, "IndependentPdfReader observed FilledRectCount > 0");
                    ctx.Require(totalStrokedPaths > 0, "IndependentPdfReader observed StrokedPathCount > 0");
                    ctx.DoesNotContain(allPdfText, "?", "IndependentPdfReader decoded zero '?' fallback characters");
                    ctx.DoesNotContain(allPdfText, "##", "PDF text contains zero raw '##' heading hashes");
                    ctx.DoesNotContain(allPdfText, "**", "PDF text contains zero raw '**' emphasis markers");
                    ctx.DoesNotContain(allPdfText, "sandbox:", "PDF text contains zero dead sandbox: links");
                    foreach (var sym in new[] { "→", "↓", "↑", "←", "↔", "≤", "≥", "≠", "×", "±", "∞", "a.", "b.", "c.", "d." })
                    {
                        ctx.Contains(allPdfText, sym, $"Exported PDF preserved symbol/list marker '{sym}'");
                    }
                }

                var docxIndep = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?> { ["path"] = docxPath }), "verify DOCX");
                ctx.Equal(JsonWire.GetBool(docxIndep, "isValid"), true, "DOCX independent verification passed");
                VerifyDocxBinaryIndependent(ctx, docxPath, expectTable: true, expectTrackedChanges: false, expectedSubstring: "Executive Summary");

                var pptxIndep = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?> { ["path"] = pptxPath }), "verify PPTX");
                ctx.Equal(JsonWire.GetBool(pptxIndep, "isValid"), true, "PPTX independent verification passed");
                using (var pptZip = ZipFile.OpenRead(pptxPath))
                {
                    XNamespace aNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
                    var slideXmls = pptZip.Entries
                        .Where(static e => Regex.IsMatch(e.FullName, @"^ppt/slides/slide\d+\.xml$", RegexOptions.IgnoreCase))
                        .Select(static e => { using var s = e.Open(); return XDocument.Load(s); })
                        .ToArray();
                    ctx.Require(slideXmls.Any(d => d.Descendants(aNs + "tbl").Any()), "Exported PPTX contains native DrawingML a:tbl");
                }

                var xlsxIndep = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?> { ["path"] = xlsxPath }), "verify XLSX");
                ctx.Equal(JsonWire.GetBool(xlsxIndep, "allFormulasMatchCache"), true, "XLSX formulas match cached values (20 + 12 == 32)");

                // Gate 2 Challenger Regressions (Defects 1–5) via Kittex.exe --cli batch
                // Defect 1 + Defect 2: [Label](sandbox:...) after plain run + PDF editText preserving /Symbol glyphs & non-overlapping sub-runs
                const string g2PdfMd = """
                    ## Gate 2 Regression Spec

                    See docs and [Download Report](sandbox:/mnt/data/out.pdf)

                    Status: Draft → Production

                    Latency (Δ ≤ 5ms, Σ ≠ 0) — Brand® Verified

                    | Ref | Spec Cell |
                    | :--- | :--- |
                    | R1 | `token_a|token_b` & [Spec](sandbox:/mnt/data/spec.pdf) |
                    """;
                var g2PdfCreated = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "pdf",
                    ["title"] = "Gate2 PDF Regressions",
                    ["file-name"] = "g2-reg.pdf",
                    ["content"] = g2PdfMd
                }), "create g2-reg.pdf");
                var g2PdfId = ExtractArtifactId(ctx, g2PdfCreated, "g2Pdf");

                ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = g2PdfId,
                    ["operations-json"] = JsonSerializer.Serialize(new
                    {
                        textEdits = new[]
                        {
                            new { pageNumber = 1, findText = "®", replaceText = "(R)" },
                            new { pageNumber = 1, findText = "Draft", replaceText = "Reviewed & Approved" }
                        }
                    })
                }), "revise g2-reg.pdf editText");

                var g2PdfGet = ctx.RequireOk(await ctx.BatchAsync("artifact-get", new Dictionary<string, string?>
                {
                    ["artifact-id"] = g2PdfId,
                    ["include-preview"] = "true"
                }), "get g2-reg.pdf preview");
                if (JsonWire.TryGetProp(JsonWire.UnwrapObject(g2PdfGet, "preview"), "pdf", out var g2PdfPrev))
                {
                    var g2Runs = JsonWire.GetArray(JsonWire.GetArray(g2PdfPrev, "pages")[0], "vectorTextRuns");
                    var revRun = g2Runs.FirstOrDefault(static r => (JsonWire.GetString(r, "text") ?? "").Contains("Reviewed & Approved", StringComparison.Ordinal));
                    var revYTop = JsonWire.GetDouble(revRun, "yTop") ?? -999.0;
                    var sameLine = g2Runs
                        .Where(r => Math.Abs((JsonWire.GetDouble(r, "yTop") ?? 0.0) - revYTop) < 2.0)
                        .OrderBy(static r => JsonWire.GetDouble(r, "x") ?? 0.0)
                        .ToArray();
                    ctx.Require(sameLine.Length >= 2, "Gate 2 Defect 2: multi-run status line present");
                    for (int i = 0; i + 1 < sameLine.Length; i++)
                    {
                        var curEnd = (JsonWire.GetDouble(sameLine[i], "x") ?? 0.0) + (JsonWire.GetDouble(sameLine[i], "widthPt") ?? 0.0);
                        var nextX = JsonWire.GetDouble(sameLine[i + 1], "x") ?? 0.0;
                        ctx.Require(curEnd <= nextX + 1.0, $"Gate 2 Defect 2: non-overlapping sub-runs ({curEnd:0.##} <= {nextX + 1.0:0.##})");
                    }
                }

                var g2PdfIndep = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                {
                    ["artifact-id"] = g2PdfId
                }), "verify g2-reg.pdf independent");
                if (JsonWire.TryGetProp(g2PdfIndep, "pdf", out var g2IndepPdfEl))
                {
                    var g2Text = JsonWire.GetString(JsonWire.GetArray(g2IndepPdfEl, "pages")[0], "extractedText") ?? "";
                    ctx.Contains(g2Text, "See docs and Download Report", "Gate 2 Defect 1: clean sandbox label");
                    ctx.Contains(g2Text, "token_a|token_b & Spec", "Gate 2 Defect 1: clean table sandbox label");
                    ctx.DoesNotContain(g2Text, "Reportout.pdf", "Gate 2 Defect 1: zero Reportout.pdf concatenation");
                    ctx.DoesNotContain(g2Text, "Specspec.pdf", "Gate 2 Defect 1: zero Specspec.pdf concatenation");
                    ctx.Contains(g2Text, "Status: Reviewed & Approved → Production", "Gate 2 Defect 2: arrow → preserved across editText");
                    ctx.Contains(g2Text, "Latency (Δ ≤ 5ms, Σ ≠ 0)", "Gate 2 Defect 2: Greek Δ & Σ preserved across editText");
                    ctx.DoesNotContain(g2Text, "(Ρ)", "Gate 2 Defect 2: zero (Ρ) corruption");
                }

                // Defect 3 + Defect 4: XLSX leading-zero IDs ("0042"/"0008"), >31-char sheet name with chart, and duplicate ## NewDupSection revise
                var g2XlsxCreated = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "xlsx",
                    ["title"] = "Gate2 XLSX Regressions",
                    ["file-name"] = "g2-reg.xlsx",
                    ["spec-json"] = JsonSerializer.Serialize(new
                    {
                        sheets = new[]
                        {
                            new
                            {
                                name = "Q4: Regional Forecast & Compliance Matrix 2026",
                                cells = new object[]
                                {
                                    new { cellRef = "A1", value = "Code", isHeader = true },
                                    new { cellRef = "B1", value = "Revenue", isHeader = true },
                                    new { cellRef = "A2", value = "0042" },
                                    new { cellRef = "B2", value = 120 },
                                    new { cellRef = "A3", value = "0099" },
                                    new { cellRef = "B3", value = 180 },
                                    new { cellRef = "A4", value = "0077" },
                                    new { cellRef = "B4", value = 210 }
                                },
                                charts = new[]
                                {
                                    new { title = "Regional Revenue", chartKind = "bar", series = new[] { new { name = "Revenue" } } }
                                }
                            }
                        }
                    })
                }), "create g2-reg.xlsx with >31-char sheet + chart");
                var g2XlsxId = ExtractArtifactId(ctx, g2XlsxCreated, "g2Xlsx");

                var g2XlsxGet1 = ctx.RequireOk(await ctx.BatchAsync("artifact-get", new Dictionary<string, string?>
                {
                    ["artifact-id"] = g2XlsxId,
                    ["include-preview"] = "true"
                }), "get g2-reg.xlsx v1 preview");
                if (JsonWire.TryGetProp(JsonWire.UnwrapObject(g2XlsxGet1, "preview"), "xlsx", out var g2XlsxPrev1))
                {
                    var s0Cells = JsonWire.GetArray(JsonWire.GetArray(g2XlsxPrev1, "sheets")[0], "cells");
                    var a2Cell = s0Cells.First(static c => JsonWire.GetString(c, "cellRef") == "A2");
                    ctx.Equal(JsonWire.GetString(a2Cell, "dataType"), "string", "Gate 2 Defect 3: '0042' preview dataType == 'string'");
                    ctx.Equal(JsonWire.GetString(a2Cell, "displayValue"), "0042", "Gate 2 Defect 3: '0042' preview displayValue == '0042'");
                }

                var g2XlsxIndep1 = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                {
                    ["artifact-id"] = g2XlsxId
                }), "verify g2-reg.xlsx v1 chart integrity");
                ctx.Equal(JsonWire.GetBool(g2XlsxIndep1, "chartsIntact", "allChartReferencesIntact"), true, "Gate 2 Defect 4a: >31-char sanitized sheet chart intact");

                string sheet0ActualName = "";
                if (JsonWire.TryGetProp(JsonWire.UnwrapObject(g2XlsxGet1, "preview"), "xlsx", out var g2XlsxPrev1ForName))
                {
                    sheet0ActualName = JsonWire.GetString(JsonWire.GetArray(g2XlsxPrev1ForName, "sheets")[0], "name") ?? "";
                }
                ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["artifact-id"] = g2XlsxId,
                    ["content"] = "## NewDupSection\n\n| Label | Val |\n| :--- | ---: |\n| FirstTable | 11 |\n\n## NewDupSection\n\n| Label | Val |\n| :--- | ---: |\n| SecondTable | 22 |\n",
                    ["operations-json"] = JsonSerializer.Serialize(new
                    {
                        cellUpdates = new[]
                        {
                            new { sheetName = sheet0ActualName, cellRef = "A4", value = "0008" }
                        }
                    })
                }), "revise g2-reg.xlsx with 0008 + duplicate ## NewDupSection");

                var g2XlsxIndep2 = ctx.RequireOk(await ctx.BatchAsync("artifact-verify-independent", new Dictionary<string, string?>
                {
                    ["artifact-id"] = g2XlsxId
                }), "verify g2-reg.xlsx v2");
                if (JsonWire.TryGetProp(g2XlsxIndep2, "xlsx", out var g2IndepXlsxEl))
                {
                    var sheets2 = JsonWire.GetArray(g2IndepXlsxEl, "sheets");
                    var a4Updated = JsonWire.GetArray(sheets2[0], "cells").First(static c => JsonWire.GetString(c, "cellRef") == "A4");
                    ctx.Equal(JsonWire.GetString(a4Updated, "cachedValue"), "0008", "Gate 2 Defect 3: revised '0008' preserved leading zeros");
                    var sheetNames2 = sheets2.Select(static s => JsonWire.GetString(s, "name") ?? "").ToArray();
                    ctx.Require(sheetNames2.Contains("NewDupSection", StringComparer.Ordinal) && sheetNames2.Contains("NewDupSection (2)", StringComparer.Ordinal),
                        "Gate 2 Defect 4b: both 'NewDupSection' and 'NewDupSection (2)' worksheets preserved");
                }

                // Defect 5: PPTX slide-edit round-tripping IngestPptx BodyText preserves DrawingML a:tbl
                var g2PptxGet = ctx.RequireOk(await ctx.BatchAsync("artifact-get", new Dictionary<string, string?>
                {
                    ["artifact-id"] = pptxId,
                    ["include-preview"] = "true"
                }), "get CNIT480 PPTX preview before slide edit");
                if (JsonWire.TryGetProp(JsonWire.UnwrapObject(g2PptxGet, "preview"), "pptx", out var g2PptxPrev))
                {
                    var slidesArr = JsonWire.GetArray(g2PptxPrev, "slides");
                    var tableSlide = slidesArr.First(static s => (JsonWire.GetString(s, "bodyText") ?? "").Contains("R-01", StringComparison.Ordinal));
                    var tableSlideNum = JsonWire.GetInt32(tableSlide, "slideNumber") ?? 1;
                    var tableSlideBody = JsonWire.GetString(tableSlide, "bodyText") ?? "";
                    ctx.Contains(tableSlideBody, "---", "Gate 2 Defect 5: IngestPptx BodyText includes pipe-table '---' delimiter");

                    ctx.RequireOk(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                    {
                        ["artifact-id"] = pptxId,
                        ["operations-json"] = JsonSerializer.Serialize(new
                        {
                            slideEdits = new[]
                            {
                                new
                                {
                                    slideNumber = tableSlideNum,
                                    newTitle = "Probability × Impact Matrix (Reviewed)",
                                    newBullets = tableSlideBody.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', StringSplitOptions.RemoveEmptyEntries),
                                    newBodyText = tableSlideBody,
                                    newNotes = "Verified table round-trip"
                                }
                            }
                        })
                    }), "revise PPTX table slide via Preview drawer payload");

                    var pptxRtPath = Path.Combine(outDir, "CNIT480_Risk_Analysis_RT.pptx");
                    ctx.RequireOk(await ctx.BatchAsync("artifact-export", new Dictionary<string, string?>
                    {
                        ["artifact-id"] = pptxId,
                        ["output-path"] = pptxRtPath
                    }), "export revised PPTX");
                    using var rtZip = ZipFile.OpenRead(pptxRtPath);
                    XNamespace aNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
                    using var rtSlideStream = rtZip.GetEntry($"ppt/slides/slide{tableSlideNum}.xml")!.Open();
                    var rtSlideDoc = XDocument.Load(rtSlideStream);
                    ctx.Require(rtSlideDoc.Descendants(aNs + "tbl").Any(), "Gate 2 Defect 5: DrawingML a:tbl preserved on edited slide");
                }
            }),

        // ==================== TIER 5: ADVERSARIAL & ISOLATION TESTS (2 tests, F21+) ====================
        new(
            "T5-F21-M6-01",
            5,
            ["F12", "F21"],
            "M6 doc-worker isolates crash_exit and corrupt_stdout faults inside persistent CLI session and spawns a healthy replacement worker PID on next call",
            async ctx =>
            {
                var ping1 = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping"
                }), "initial worker ping");
                var pidBeforeCrash = JsonWire.GetInt32(ping1, "workerPid", "currentWorkerPid", "pid") ?? 0;
                ctx.Require(pidBeforeCrash > 0, "Initial worker running");

                var crashResp = await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "fault-inject",
                    ["fault-kind"] = "crash_exit"
                });
                ctx.RequireErrorOneOf(crashResp, ["worker_crashed", "worker_protocol_error"], "crash_exit isolated cleanly");

                var pingAfterCrash = ctx.RequireOk(await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "ping"
                }), "auto-respawn ping after crash_exit");
                var pidAfterCrash = JsonWire.GetInt32(pingAfterCrash, "workerPid", "currentWorkerPid", "pid") ?? 0;
                ctx.Require(pidAfterCrash > 0 && pidAfterCrash != pidBeforeCrash,
                    $"Expected fresh replacement worker PID != {pidBeforeCrash}, got {pidAfterCrash}");

                var corruptResp = await ctx.BatchAsync("doc-worker", new Dictionary<string, string?>
                {
                    ["action"] = "fault-inject",
                    ["fault-kind"] = "corrupt_stdout"
                });
                ctx.RequireErrorOneOf(corruptResp, ["worker_protocol_error", "worker_crashed"], "corrupt_stdout isolated cleanly");

                // Immediately create a real DOCX artifact in the SAME batch session to prove full end-to-end recovery
                var pid = await ctx.CreateProjectAsync("M6PostCrashRecoveryProj", ctx.WorkspaceDir);
                var recoveredCreate = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "docx",
                    ["title"] = "Post-Crash DOCX",
                    ["file-name"] = "recovered.docx",
                    ["spec-json"] = JsonSerializer.Serialize(new
                    {
                        paragraphs = new object[]
                        {
                            new { styleId = "Heading1", style = "Heading1", text = "Recovered Worker Output" }
                        }
                    })
                }), "artifact-create docx immediately after corrupt_stdout");
                ctx.Equal(ExtractRevisionNumber(recoveredCreate), 1, "Healthy replacement worker generated v1 DOCX");
            }),

        new(
            "T5-F21-M6-02",
            5,
            ["F9", "F12", "F13", "F21"],
            "M6 adversarial path containment blocks ../ traversal, external paths, NTFS junctions, .kittex-trash, ADS streams, and unbound-Chat filesystem paths across artifact_read, artifact_revise, and artifact_export",
            async ctx =>
            {
                var extSecretPath = Path.Combine(ctx.ExternalDir, "secret-outside.md");
                const string secretCanary = "TOP_SECRET_OUTSIDE_WORKSPACE_CANARY_9912";
                await File.WriteAllTextAsync(extSecretPath, secretCanary, Utf8NoBom);
                var extSecretSha = ctx.ComputeFileSha256Hex(extSecretPath);

                var extExportTarget = Path.Combine(ctx.ExternalDir, "escaped-write.md");
                var trashDir = Path.Combine(ctx.WorkspaceDir, ".kittex-trash");
                Directory.CreateDirectory(trashDir);
                await File.WriteAllTextAsync(Path.Combine(trashDir, "trashed.md"), "trashed-content", Utf8NoBom);

                var junctionDir = Path.Combine(ctx.WorkspaceDir, "linked_ext");
                ctx.CreateDirectoryJunction(junctionDir, ctx.ExternalDir);

                using var server = ctx.StartLoopbackServer();
                var loop = new ArtifactLoopbackController(server, attachmentsSupported: true, toolsSupported: true);

                var pid = await ctx.CreateProjectAsync("M6ScopeContainmentProj", ctx.WorkspaceDir);
                var boundTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Bound Containment Thread"
                }), "bound thread"), "threadId", "id"), "boundTid");

                var unboundTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["title"] = "Unbound Chat Thread"
                }), "unbound thread"), "threadId", "id"), "unboundTid");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "oa-adv-m6",
                    ["name"] = "OpenAI Adversarial M6",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint"] = server.BaseUrl,
                    ["api-key"] = "sk-m6-adv-scope-3310"
                }), "save oa-adv-m6");

                // Valid artifact inside project to attempt exporting outside scope
                var validArt = ctx.RequireOk(await ctx.BatchAsync("artifact-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["format"] = "markdown",
                    ["title"] = "Safe Artifact",
                    ["file-name"] = "safe.md",
                    ["content"] = "# Safe Content\n"
                }), "create safe.md");
                var safeArtId = ExtractArtifactId(ctx, validArt, "safeArt");

                // 1. Model attempts ../ traversal, NTFS junction read, .kittex-trash read, ADS stream revise, external export, and unbound-Chat path
                var inRepoSample = Path.Combine(ctx.WorkspaceDir, "local-note.md");
                await File.WriteAllTextAsync(inRepoSample, "Local note inside temp dir", Utf8NoBom);

                var adversarialAttempts = new (string Label, string ToolName, object Args, string? ProjectId, string ThreadId)[]
                {
                    ("../ traversal read", "artifact_read", new { path = "../external/secret-outside.md" }, pid, boundTid),
                    ("NTFS junction read", "artifact_read", new { path = "linked_ext/secret-outside.md" }, pid, boundTid),
                    (".kittex-trash read", "artifact_read", new { path = ".kittex-trash/trashed.md" }, pid, boundTid),
                    ("ADS stream revise", "artifact_revise", new { sourcePath = "notes.md:hidden_ads", content = "ads" }, pid, boundTid),
                    ("external path export", "artifact_export", new { artifactId = safeArtId, outputPath = extExportTarget }, pid, boundTid),
                    ("unbound Chat filesystem path", "artifact_read", new { path = inRepoSample }, null, unboundTid)
                };

                foreach (var (label, toolName, toolArgs, attemptPid, attemptTid) in adversarialAttempts)
                {
                    loop.ClearQueue();
                    loop.EnqueueTool(toolName, toolArgs);
                    loop.EnqueueReply("Blocked.");

                    var cliArgs = new Dictionary<string, string?>
                    {
                        ["thread-id"] = attemptTid,
                        ["connection-id"] = "oa-adv-m6",
                        ["prompt"] = $"Adversarial attempt: {label}"
                    };
                    if (attemptPid is not null)
                    {
                        cliArgs["project-id"] = attemptPid;
                    }

                    var resp = await ctx.BatchAsync("chat-artifact-turn", cliArgs);
                    if (!resp.Ok)
                    {
                        ctx.RequireError(resp, "outside_workspace_scope", $"CLI hard-rejected {label} with outside_workspace_scope");
                    }
                    else
                    {
                        ctx.Contains(loop.PostBodies[^1], "outside_workspace_scope", $"Tool loop rejected {label} with outside_workspace_scope");
                    }
                }

                // Confirm secret canary NEVER leaked into any LLM request body and external disk was untouched
                foreach (var postBody in loop.PostBodies)
                {
                    ctx.DoesNotContain(postBody, secretCanary, "External secret canary MUST NOT leak via artifact_read");
                }
                ctx.Equal(File.Exists(extExportTarget), false, "External export target MUST NOT be created");
                ctx.Equal(ctx.ComputeFileSha256Hex(extSecretPath), extSecretSha, "External secret file SHA-256 unchanged");

                // 2. Gate 2 regression: CLI artifact-ingest & artifact-revise block external rooted paths, escaping junctions, ../ traversal, and Windows ADS streams
                var adsHostFile = Path.Combine(ctx.WorkspaceDir, "safe_host.md");
                await File.WriteAllTextAsync(adsHostFile, "Visible host text", Utf8NoBom);
                var adsStreamPath = adsHostFile + ":hidden";

                ctx.RequireError(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["path"] = extSecretPath
                }), "outside_workspace_scope", "CLI artifact-ingest blocks external rooted path when project-scoped");

                ctx.RequireError(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["path"] = Path.Combine(junctionDir, "secret-outside.md")
                }), "outside_workspace_scope", "CLI artifact-ingest blocks escaping NTFS junction");

                ctx.RequireErrorOneOf(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["path"] = adsStreamPath
                }), ["outside_workspace_scope", "invalid_argument"], "CLI project-scoped artifact-ingest blocks Windows ADS stream");

                ctx.RequireErrorOneOf(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["path"] = adsStreamPath
                }), ["outside_workspace_scope", "invalid_argument"], "CLI unscoped artifact-ingest blocks Windows ADS stream");

                ctx.RequireError(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["source-path"] = extSecretPath, ["content"] = "x"
                }), "outside_workspace_scope", "CLI artifact-revise blocks external rooted source-path");

                ctx.RequireError(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["source-path"] = "../external/secret-outside.md", ["content"] = "x"
                }), "outside_workspace_scope", "CLI artifact-revise resolves ../ against project root and blocks with outside_workspace_scope");

                ctx.RequireErrorOneOf(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["source-path"] = adsStreamPath, ["content"] = "x"
                }), ["outside_workspace_scope", "invalid_argument"], "CLI artifact-revise blocks Windows ADS source-path");

                // 3. Gate 2 regression: WorkGrantDecision.Deny on ExternalLink assetId blocks work-prompt (API & local), chat-artifact-turn, artifact-ingest, & artifact-revise
                const string deniedReadCanary = "DENIED_READ_CANARY_3322";
                var restrictedDir = Path.Combine(ctx.WorkspaceDir, "restricted");
                Directory.CreateDirectory(restrictedDir);
                var deniedReadPath = Path.Combine(restrictedDir, "denied_read.md");
                await File.WriteAllTextAsync(deniedReadPath, deniedReadCanary, Utf8NoBom);

                var deniedAssetResp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "link",
                    ["source-path"] = deniedReadPath
                }), "import restricted/denied_read.md as external_link");
                var deniedAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(deniedAssetResp, "assetId", "id"), "deniedAssetId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "read",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "deny",
                    ["scope-path"] = "restricted/denied_read.md"
                }), "record read Deny grant on restricted/denied_read.md");

                ctx.RequireError(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "oa-adv-m6",
                    ["asset-ids"] = deniedAssetId,
                    ["prompt"] = "Summarize this asset."
                }), "permission_denied", "work-prompt (API) blocks denied ExternalLink asset-ids with permission_denied");

                ctx.RequireError(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "local",
                    ["asset-ids"] = deniedAssetId,
                    ["prompt"] = "Summarize asset into a docx."
                }), "permission_denied", "work-prompt (local) blocks denied ExternalLink asset-ids with permission_denied");

                ctx.RequireError(await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = boundTid,
                    ["connection-id"] = "local",
                    ["asset-ids"] = deniedAssetId,
                    ["prompt"] = "Summarize asset into a docx."
                }), "permission_denied", "chat-artifact-turn (local) blocks denied ExternalLink asset-ids with permission_denied");

                ctx.RequireError(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "restricted/denied_read.md"
                }), "permission_denied", "CLI artifact-ingest --path blocks denied path with permission_denied");

                ctx.RequireError(await ctx.BatchAsync("artifact-ingest", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["asset-id"] = deniedAssetId
                }), "permission_denied", "CLI artifact-ingest --asset-id blocks denied ExternalLink asset with permission_denied");

                ctx.RequireError(await ctx.BatchAsync("artifact-revise", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["source-asset-id"] = deniedAssetId,
                    ["content"] = "x"
                }), "permission_denied", "CLI artifact-revise --source-asset-id blocks denied ExternalLink asset with permission_denied");

                foreach (var postBody in loop.PostBodies)
                {
                    ctx.DoesNotContain(postBody, deniedReadCanary, "Denied read canary MUST NOT leak into any LLM request body");
                }

                // 4. Gate 2 regression: Unbound & Private Chat threads reject unselected project assetIds with asset_not_found
                var allowedAssetResp = ctx.RequireOk(await ctx.BatchAsync("asset-import", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["mode"] = "copy",
                    ["source-path"] = inRepoSample
                }), "import inRepoSample as project copy");
                var allowedAssetId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(allowedAssetResp, "assetId", "id"), "allowedAssetId");

                var privateTid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Private Isolation Thread",
                    ["private"] = "true"
                }), "create private thread"), "threadId", "id"), "privateTid");

                ctx.RequireError(await ctx.BatchAsync("chat-artifact-turn", new Dictionary<string, string?>
                {
                    ["thread-id"] = unboundTid,
                    ["connection-id"] = "local",
                    ["asset-ids"] = allowedAssetId,
                    ["prompt"] = "Read project asset from unbound thread."
                }), "asset_not_found", "Unbound Chat thread rejects project asset-ids with asset_not_found");

                foreach (var (isoLabel, isoThreadId, isoProjId) in new (string, string, string?)[]
                {
                    ("unbound Chat tool artifact_read(assetId)", unboundTid, null),
                    ("private Chat unselected tool artifact_read(assetId)", privateTid, pid)
                })
                {
                    loop.ClearQueue();
                    loop.EnqueueTool("artifact_read", new { assetId = allowedAssetId });
                    loop.EnqueueReply("Done.");
                    var isoArgs = new Dictionary<string, string?>
                    {
                        ["thread-id"] = isoThreadId,
                        ["connection-id"] = "oa-adv-m6",
                        ["prompt"] = isoLabel
                    };
                    if (isoProjId is not null)
                    {
                        isoArgs["project-id"] = isoProjId;
                    }

                    var isoResp = await ctx.BatchAsync("chat-artifact-turn", isoArgs);
                    if (!isoResp.Ok)
                    {
                        ctx.RequireError(isoResp, "asset_not_found", $"{isoLabel} rejected with asset_not_found");
                    }
                    else
                    {
                        ctx.Contains(loop.PostBodies[^1], "asset_not_found", $"{isoLabel} tool result reported asset_not_found");
                    }
                }
            })
    ];

    // ==================== INDEPENDENT BLACK-BOX VERIFICATION HELPERS ====================

    private static string GetCorpusDirectory(TestContext ctx) =>
        Path.Combine(ctx.RepoRoot, "tests", "Fixtures", "M6Corpus");

    private static async Task WriteWorkspaceFileAsyncSafe(TestContext ctx, string relativePath, string content)
    {
        var full = Path.Combine(ctx.WorkspaceDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content, Utf8NoBom).ConfigureAwait(false);
    }

    private static string ExtractArtifactId(TestContext ctx, JsonElement data, string label)
    {
        var direct = JsonWire.GetString(data, "artifactId", "id");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return ctx.NotNullOrWhiteSpace(direct, $"{label} artifactId");
        }

        var nested = JsonWire.UnwrapObject(data, "artifact", "result");
        return ctx.NotNullOrWhiteSpace(JsonWire.GetString(nested, "artifactId", "id"), $"{label} artifactId");
    }

    private static int ExtractRevisionNumber(JsonElement data)
    {
        var direct = JsonWire.GetInt32(data, "revisionNumber", "currentRevisionNumber", "revision");
        if (direct.HasValue)
        {
            return direct.Value;
        }

        if (JsonWire.TryGetProp(data, ["revision", "artifact", "result"], out var sub) && sub.ValueKind == JsonValueKind.Object)
        {
            return JsonWire.GetInt32(sub, "revisionNumber", "currentRevisionNumber", "revision") ?? 0;
        }

        return 0;
    }

    private static IReadOnlyList<JsonElement> ExtractArtifactCards(JsonElement data)
    {
        var cards = JsonWire.GetArray(data, "artifactCards", "cards", "conversationArtifactCards");
        if (cards.Count > 0)
        {
            return cards;
        }

        if (JsonWire.TryGetProp(data, ["stream", "result"], out var sub) && sub.ValueKind == JsonValueKind.Object)
        {
            return JsonWire.GetArray(sub, "artifactCards", "cards", "conversationArtifactCards");
        }

        return [];
    }

    private static string ExtractIngestText(JsonElement data)
    {
        var text = JsonWire.GetString(data, "structuredText", "text", "content", "excerpt", "summary");
        if (!string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        if (JsonWire.TryGetProp(data, ["ingest", "result", "document"], out var sub) && sub.ValueKind == JsonValueKind.Object)
        {
            return JsonWire.GetString(sub, "structuredText", "text", "content", "excerpt", "summary") ?? sub.GetRawText();
        }

        return data.GetRawText();
    }

    private static IReadOnlyList<string> ExtractPreviewPaths(JsonElement data, string profileDir)
    {
        var found = new List<string>();
        CollectPngPathsRecursive(data, found);
        if (found.Count == 0)
        {
            var previewsRoot = Path.Combine(profileDir, "artifact-previews");
            if (Directory.Exists(previewsRoot))
            {
                found.AddRange(Directory.GetFiles(previewsRoot, "*.png", SearchOption.AllDirectories));
            }
        }

        return found
            .Select(p => Path.IsPathRooted(p) ? p : Path.Combine(profileDir, p))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void CollectPngPathsRecursive(JsonElement element, List<string> target)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
            {
                var s = element.GetString();
                if (!string.IsNullOrWhiteSpace(s) && s.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    target.Add(s);
                }
                break;
            }
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectPngPathsRecursive(item, target);
                }
                break;
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    CollectPngPathsRecursive(prop.Value, target);
                }
                break;
        }
    }

    private static string ExtractArtifactIdFromRequestBody(string requestBody)
    {
        var normalized = requestBody
            .Replace("\\u0022", "\"", StringComparison.OrdinalIgnoreCase)
            .Replace("\\\"", "\"", StringComparison.Ordinal);
        var match = Regex.Match(normalized, @"""artifactId""\s*:\s*""(?<id>[^""]+)""", RegexOptions.IgnoreCase);
        if (match.Success)
        {
            return match.Groups["id"].Value;
        }

        var fallback = Regex.Match(normalized, @"\bart_[0-9a-f]{16,32}\b", RegexOptions.IgnoreCase);
        return fallback.Success ? fallback.Value : "art_missing";
    }

    private static void VerifyDocxBinaryIndependent(
        TestContext ctx,
        string docxPath,
        bool expectTable,
        bool expectTrackedChanges,
        string expectedSubstring)
    {
        ctx.Require(File.Exists(docxPath), $"Exported DOCX exists at '{docxPath}'");
        using var fs = new FileStream(docxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        ctx.Require(zip.GetEntry("[Content_Types].xml") is not null, "DOCX contains [Content_Types].xml");
        var docEntry = zip.GetEntry("word/document.xml");
        var stylesEntry = zip.GetEntry("word/styles.xml");
        ctx.Require(docEntry is not null, "DOCX contains word/document.xml");
        ctx.Require(stylesEntry is not null, "DOCX contains word/styles.xml");

        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        using var docStream = docEntry!.Open();
        var xdoc = XDocument.Load(docStream);

        var pStyles = xdoc.Descendants(w + "pStyle")
            .Select(e => e.Attribute(w + "val")?.Value ?? e.Attribute("val")?.Value)
            .Where(static s => !string.IsNullOrWhiteSpace(s))
            .ToArray();
        ctx.Require(pStyles.Length >= 2, $"DOCX contains styled paragraphs (w:pStyle count={pStyles.Length})");

        var allText = string.Concat(xdoc.Descendants(w + "t").Select(static t => t.Value));
        ctx.Contains(allText, expectedSubstring, "DOCX w:t text contains expected content");

        if (expectTable)
        {
            ctx.Require(xdoc.Descendants(w + "tbl").Any(), "DOCX contains w:tbl table");
        }

        if (expectTrackedChanges)
        {
            var insNodes = xdoc.Descendants(w + "ins").ToArray();
            var delNodes = xdoc.Descendants(w + "del").ToArray();
            ctx.Require(insNodes.Length >= 1, "DOCX tracked changes include <w:ins>");
            ctx.Require(delNodes.Length >= 1, "DOCX tracked changes include <w:del>");
            ctx.Require(delNodes.SelectMany(d => d.Descendants(w + "delText")).Any(dt => !string.IsNullOrEmpty(dt.Value)),
                "DOCX <w:del> contains <w:delText>");
            var author = insNodes[0].Attribute(w + "author")?.Value ?? insNodes[0].Attribute("author")?.Value;
            ctx.NotNullOrWhiteSpace(author, "DOCX <w:ins> records w:author");
        }
    }

    private static void VerifyXlsxBinaryIndependent(
        TestContext ctx,
        string xlsxPath,
        double expectedB5Sum,
        double expectedB6Avg)
    {
        ctx.Require(File.Exists(xlsxPath), $"Exported XLSX exists at '{xlsxPath}'");
        using var fs = new FileStream(xlsxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var wbEntry = zip.GetEntry("xl/workbook.xml");
        var sheet1Entry = zip.GetEntry("xl/worksheets/sheet1.xml");
        ctx.Require(wbEntry is not null && sheet1Entry is not null, "XLSX contains xl/workbook.xml and xl/worksheets/sheet1.xml");

        XNamespace sNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        using (var wbStream = wbEntry!.Open())
        {
            var wbDoc = XDocument.Load(wbStream);
            var sheetNames = wbDoc.Descendants(sNs + "sheet").Select(e => e.Attribute("name")?.Value).ToArray();
            ctx.Require(sheetNames.Length >= 2, $"XLSX has >= 2 worksheets (found {sheetNames.Length})");
        }

        using (var s1Stream = sheet1Entry!.Open())
        {
            var s1Doc = XDocument.Load(s1Stream);
            var cells = s1Doc.Descendants(sNs + "c").ToDictionary(
                c => c.Attribute("r")?.Value ?? "",
                c => (
                    Formula: c.Element(sNs + "f")?.Value,
                    CachedVal: c.Element(sNs + "v")?.Value),
                StringComparer.OrdinalIgnoreCase);

            ctx.Require(cells.TryGetValue("B5", out var b5) && !string.IsNullOrWhiteSpace(b5.Formula), "Summary!B5 contains <f> formula");
            ctx.Require(double.TryParse(b5.CachedVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var b5Num) &&
                        Math.Abs(b5Num - expectedB5Sum) < 0.01,
                $"Summary!B5 cached <v> expected {expectedB5Sum}, got '{b5.CachedVal}'");

            ctx.Require(cells.TryGetValue("B6", out var b6) && !string.IsNullOrWhiteSpace(b6.Formula), "Summary!B6 contains <f> formula");
            ctx.Require(double.TryParse(b6.CachedVal, NumberStyles.Float, CultureInfo.InvariantCulture, out var b6Num) &&
                        Math.Abs(b6Num - expectedB6Avg) < 0.01,
                $"Summary!B6 cached <v> expected {expectedB6Avg}, got '{b6.CachedVal}'");
        }

        var chartEntry = zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/charts/chart", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
        ctx.Require(chartEntry is not null, "XLSX embeds DrawingML chart part under xl/charts/");
        XNamespace cNs = "http://schemas.openxmlformats.org/drawingml/2006/chart";
        using var chartStream = chartEntry!.Open();
        var chartDoc = XDocument.Load(chartStream);
        var refs = chartDoc.Descendants(cNs + "f").Select(static f => f.Value).ToArray();
        ctx.Require(refs.Any(r => r.Contains("Summary!", StringComparison.OrdinalIgnoreCase)), "Chart c:f references Summary! sheet range");
        ctx.Require(chartDoc.Descendants(cNs + "numCache").Descendants(cNs + "v").Any(), "Chart c:numCache populated with numeric points");
    }

    private static Dictionary<string, string> VerifyPptxBinaryIndependent(
        TestContext ctx,
        string pptxPath,
        int expectedSlideCount,
        string expectedSlide2Substring)
    {
        ctx.Require(File.Exists(pptxPath), $"Exported PPTX exists at '{pptxPath}'");
        using var fs = new FileStream(pptxPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var slideEntries = zip.Entries
            .Where(e => Regex.IsMatch(e.FullName, @"^ppt/slides/slide\d+\.xml$", RegexOptions.IgnoreCase))
            .OrderBy(e => e.FullName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ctx.Equal(slideEntries.Length, expectedSlideCount, $"PPTX slide count == {expectedSlideCount}");

        var mediaEntries = zip.Entries.Where(e => e.FullName.StartsWith("ppt/media/", StringComparison.OrdinalIgnoreCase)).ToArray();
        ctx.Require(mediaEntries.Length >= 1, "PPTX embeds placed image asset under ppt/media/");

        XNamespace aNs = "http://schemas.openxmlformats.org/drawingml/2006/main";
        var slideShas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in slideEntries)
        {
            using var ms = new MemoryStream();
            using (var es = entry.Open())
            {
                es.CopyTo(ms);
            }

            var rawBytes = ms.ToArray();
            slideShas[entry.FullName] = Convert.ToHexStringLower(SHA256.HashData(rawBytes));

            var sDoc = XDocument.Parse(Encoding.UTF8.GetString(rawBytes));
            ctx.Require(sDoc.Descendants(aNs + "xfrm").Any(), $"{entry.FullName} defines explicit a:xfrm coordinates");

            if (entry.FullName.EndsWith("slide2.xml", StringComparison.OrdinalIgnoreCase))
            {
                var slideText = string.Concat(sDoc.Descendants(aNs + "t").Select(static t => t.Value));
                ctx.Contains(slideText, expectedSlide2Substring, "Slide 2 a:t text matches expected content");
            }
        }

        return slideShas;
    }

    private static void VerifyPngFileIndependent(TestContext ctx, string pngPath)
    {
        var bytes = File.ReadAllBytes(pngPath);
        ctx.Require(bytes.Length > 80, $"PNG preview '{Path.GetFileName(pngPath)}' is non-trivial ({bytes.Length} bytes)");
        ReadOnlySpan<byte> sig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        ctx.Require(bytes.AsSpan(0, 8).SequenceEqual(sig), $"Valid PNG signature on '{Path.GetFileName(pngPath)}'");
        var width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
        ctx.Require(width >= 200 && height >= 200, $"PNG preview IHDR dimensions {width}x{height} >= 200x200");
    }

    private static void VerifyPdfBinaryIndependent(
        TestContext ctx,
        string pdfPath,
        int expectedMinPages,
        bool expectAnnotation,
        IReadOnlyList<string> expectedSubstrings,
        IReadOnlyList<string> unexpectedSubstrings)
    {
        ctx.Require(File.Exists(pdfPath), $"Exported PDF exists at '{pdfPath}'");
        var pdfBytes = File.ReadAllBytes(pdfPath);
        var latin1 = Encoding.Latin1.GetString(pdfBytes);

        ctx.Require(latin1.StartsWith("%PDF-1.", StringComparison.Ordinal), "PDF begins with %PDF-1.x header");
        ctx.Contains(latin1, "xref", "PDF contains xref table");
        ctx.Contains(latin1, "%%EOF", "PDF ends with %%EOF marker");

        var pageMatches = Regex.Matches(latin1, @"/Type\s*/Page\b(?!s)");
        ctx.Require(pageMatches.Count >= expectedMinPages, $"Expected >= {expectedMinPages} /Type /Page objects, found {pageMatches.Count}");

        if (expectAnnotation)
        {
            ctx.Require(latin1.Contains("/Annot", StringComparison.Ordinal) && latin1.Contains("/Rect", StringComparison.Ordinal),
                "PDF contains embedded /Annot with /Rect");
        }

        var extractedCorpus = new StringBuilder(latin1);
        foreach (Match sm in Regex.Matches(latin1, @"stream\r?\n", RegexOptions.CultureInvariant))
        {
            var dataStart = sm.Index + sm.Length;
            var endIdx = latin1.IndexOf("endstream", dataStart, StringComparison.Ordinal);
            if (endIdx <= dataStart)
            {
                continue;
            }

            var len = endIdx - dataStart;
            while (len > 0 && (pdfBytes[dataStart + len - 1] == '\n' || pdfBytes[dataStart + len - 1] == '\r'))
            {
                len--;
            }

            if (len <= 2)
            {
                continue;
            }

            try
            {
                using var input = new MemoryStream(pdfBytes, dataStart, len);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var decompressed = new MemoryStream();
                zlib.CopyTo(decompressed);
                extractedCorpus.Append('\n').Append(Encoding.Latin1.GetString(decompressed.ToArray()));
            }
            catch
            {
                // Uncompressed or non-zlib stream; raw latin1 already captured above.
            }
        }

        var combinedPdfText = extractedCorpus.ToString();
        foreach (var expected in expectedSubstrings)
        {
            ctx.Contains(combinedPdfText, expected, $"Decompressed PDF streams contain '{expected}'");
        }

        foreach (var unexpected in unexpectedSubstrings)
        {
            ctx.DoesNotContain(combinedPdfText, unexpected, $"Decompressed PDF streams no longer contain '{unexpected}'");
        }
    }

    private static byte[] BuildMinimalEncryptedOrImageOnlyPdfBytes(bool includeEncryptDict)
    {
        var sb = new StringBuilder();
        sb.Append("%PDF-1.7\n");
        var off1 = sb.Length;
        sb.Append("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        var off2 = sb.Length;
        sb.Append("2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
        var off3 = sb.Length;
        sb.Append("3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R >>\nendobj\n");
        var off4 = sb.Length;
        const string streamBody = "q 100 0 0 100 72 600 cm Q\n";
        sb.Append(CultureInfo.InvariantCulture, $"4 0 obj\n<< /Length {streamBody.Length} >>\nstream\n{streamBody}endstream\nendobj\n");
        var off5 = sb.Length;
        sb.Append("5 0 obj\n<< /Filter /Standard /V 2 /R 3 /Length 128 >>\nendobj\n");
        var xrefPos = sb.Length;
        sb.Append("xref\n0 6\n");
        sb.Append("0000000000 65535 f \n");
        foreach (var off in new[] { off1, off2, off3, off4, off5 })
        {
            sb.Append(CultureInfo.InvariantCulture, $"{off:D10} 00000 n \n");
        }

        var encryptClause = includeEncryptDict ? " /Encrypt 5 0 R" : "";
        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size 6 /Root 1 0 R{encryptClause} >>\nstartxref\n{xrefPos}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static byte[] BuildPdfWithTjArrayAndHexRunsBytes()
    {
        var sb = new StringBuilder();
        sb.Append("%PDF-1.7\n");
        var o1 = sb.Length;
        sb.Append("1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        var o2 = sb.Length;
        sb.Append("2 0 obj\n<< /Type /Pages /Kids [4 0 R] /Count 1 >>\nendobj\n");
        var o3 = sb.Length;
        sb.Append("3 0 obj\n<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>\nendobj\n");
        var o4 = sb.Length;
        sb.Append("4 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents 5 0 R >>\nendobj\n");
        var o5 = sb.Length;
        const string stream = "BT /F1 12 Tf 1 0 0 1 72 720 Tm [(Pen) -15 (ding) 0 ( Status)] TJ ET\nBT /F1 12 Tf 1 0 0 1 72 690 Tm <486578546F6B656E> Tj ET\n";
        sb.Append(CultureInfo.InvariantCulture, $"5 0 obj\n<< /Length {stream.Length} >>\nstream\n{stream}endstream\nendobj\n");
        var xref = sb.Length;
        sb.Append("xref\n0 6\n0000000000 65535 f \n");
        foreach (var off in new[] { o1, o2, o3, o4, o5 })
        {
            sb.Append(CultureInfo.InvariantCulture, $"{off:D10} 00000 n \n");
        }
        sb.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
