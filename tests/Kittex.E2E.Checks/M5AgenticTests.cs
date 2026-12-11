using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public static class M5AgenticTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private enum AgenticToolIntent
    {
        Read,
        Write,
        Search,
        Command,
        Subagent,
        RawCustom
    }

    private sealed record AgenticTurnStep(
        bool IsToolCall,
        AgenticToolIntent Intent = AgenticToolIntent.Read,
        string? TargetPath = null,
        string? Content = null,
        string? Query = null,
        string? Executable = null,
        IReadOnlyList<string>? Arguments = null,
        string? RoleName = null,
        string? Objective = null,
        string? RawToolName = null,
        string? RawArgumentsJson = null,
        string? AssistantText = null,
        string? ThinkingText = null,
        int InputTokens = 42,
        int OutputTokens = 18,
        int? ForcedHttpStatus = null,
        string? ForcedErrorMessage = null)
    {
        public static AgenticTurnStep ReadTool(string path, string? thinking = null, int inTok = 40, int outTok = 16) =>
            new(true, AgenticToolIntent.Read, TargetPath: path, ThinkingText: thinking, InputTokens: inTok, OutputTokens: outTok);

        public static AgenticTurnStep WriteTool(string path, string content, string? thinking = null, int inTok = 48, int outTok = 22) =>
            new(true, AgenticToolIntent.Write, TargetPath: path, Content: content, ThinkingText: thinking, InputTokens: inTok, OutputTokens: outTok);

        public static AgenticTurnStep CommandTool(string executable, IReadOnlyList<string> args, string? thinking = null) =>
            new(true, AgenticToolIntent.Command, Executable: executable, Arguments: args, ThinkingText: thinking);

        public static AgenticTurnStep CustomRawTool(string toolName, string rawJsonArgs) =>
            new(true, AgenticToolIntent.RawCustom, RawToolName: toolName, RawArgumentsJson: rawJsonArgs);

        public static AgenticTurnStep TextReply(string text, string? thinking = null, int inTok = 64, int outTok = 24) =>
            new(false, AssistantText: text, ThinkingText: thinking, InputTokens: inTok, OutputTokens: outTok);

        public static AgenticTurnStep HttpFailure(int statusCode, string errorMessage) =>
            new(false, ForcedHttpStatus: statusCode, ForcedErrorMessage: errorMessage);
    }

    private sealed class AgenticLoopbackController
    {
        private readonly Lock _gate = new();
        private readonly Queue<AgenticTurnStep> _script = new();
        private AgenticTurnStep _fallback = AgenticTurnStep.TextReply("Agentic loopback synthesis complete.");
        private bool _toolsCapability = true;
        private IReadOnlyList<string> _models =
        [
            "gpt-4.1",
            "claude-sonnet-4-20250514",
            "gemini-2.5-pro",
            "qwen2.5-coder"
        ];
        private int _streamCallCount;

        public AgenticLoopbackController(LoopbackOpenAiServer server)
        {
            Server = server;
            Server.ConfigureCustomResponder(HandleRequest);
        }

        public LoopbackOpenAiServer Server { get; }

        public int StreamCallCount
        {
            get
            {
                lock (_gate)
                {
                    return _streamCallCount;
                }
            }
        }

        public void ConfigureCapabilities(bool toolsSupported, params string[] models)
        {
            lock (_gate)
            {
                _toolsCapability = toolsSupported;
                if (models.Length > 0)
                {
                    _models = models;
                }
            }
        }

        public void SetScript(IEnumerable<AgenticTurnStep> steps, AgenticTurnStep? fallback = null)
        {
            lock (_gate)
            {
                _script.Clear();
                foreach (var step in steps)
                {
                    _script.Enqueue(step);
                }

                _fallback = fallback ?? AgenticTurnStep.TextReply("Agentic loopback synthesis complete.");
            }
        }

        private LoopbackRawResponse? HandleRequest(RecordedRequest req)
        {
            var rawPath = req.Path;
            var qIdx = rawPath.IndexOf('?');
            var cleanPath = qIdx >= 0 ? rawPath[..qIdx] : rawPath;

            if (req.Method == "GET" && cleanPath.EndsWith("/models", StringComparison.OrdinalIgnoreCase))
            {
                bool toolsCap;
                IReadOnlyList<string> modelIds;
                lock (_gate)
                {
                    toolsCap = _toolsCapability;
                    modelIds = _models;
                }

                if (cleanPath.Contains("/v1beta/models", StringComparison.OrdinalIgnoreCase))
                {
                    var geminiItems = modelIds.Select(id => new
                    {
                        name = id.StartsWith("models/", StringComparison.Ordinal) ? id : $"models/{id}",
                        supportedGenerationMethods = new[] { "generateContent", "streamGenerateContent" }
                    }).ToArray();

                    var geminiPayload = JsonSerializer.Serialize(new
                    {
                        models = geminiItems
                    });
                    return new LoopbackRawResponse(200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(geminiPayload));
                }

                var dataItems = modelIds.Select(id => new
                {
                    id,
                    @object = "model",
                    capabilities = new
                    {
                        text = true,
                        streaming = true,
                        tools = toolsCap
                    }
                }).ToArray();

                var payload = JsonSerializer.Serialize(new
                {
                    @object = "list",
                    data = dataItems,
                    has_more = false
                });
                return new LoopbackRawResponse(200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(payload));
            }

            if (req.Method == "GET" && cleanPath.EndsWith("/capabilities", StringComparison.OrdinalIgnoreCase))
            {
                bool toolsCap;
                lock (_gate)
                {
                    toolsCap = _toolsCapability;
                }

                var payload = JsonSerializer.Serialize(new
                {
                    capabilities = new
                    {
                        text = true,
                        streaming = true,
                        tools = toolsCap
                    }
                });
                return new LoopbackRawResponse(200, "application/json; charset=utf-8", Utf8NoBom.GetBytes(payload));
            }

            if (req.Method != "POST")
            {
                return null;
            }

            AgenticTurnStep step;
            int turnNumber;
            lock (_gate)
            {
                _streamCallCount++;
                turnNumber = _streamCallCount;
                step = _script.Count > 0 ? _script.Dequeue() : _fallback;
            }

            if (step.ForcedHttpStatus is { } statusCode)
            {
                var errMsg = step.ForcedErrorMessage ?? "Simulated upstream provider error.";
                var errPayload = JsonSerializer.Serialize(new
                {
                    type = "error",
                    error = new
                    {
                        type = "api_error",
                        code = statusCode == 429 ? "rate_limit_exceeded" : "upstream_error",
                        message = errMsg
                    }
                });
                return new LoopbackRawResponse(statusCode, "application/json; charset=utf-8", Utf8NoBom.GetBytes(errPayload));
            }

            var (toolName, argsJson) = step.IsToolCall
                ? ResolveToolCallForRequest(req.Body, step)
                : (string.Empty, "{}");

            if (cleanPath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
            {
                var sse = BuildOpenAiResponsesSse(turnNumber, step, toolName, argsJson);
                return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(sse));
            }

            if (cleanPath.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
            {
                var sse = BuildAnthropicMessagesSse(turnNumber, step, toolName, argsJson);
                return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(sse));
            }

            if (cleanPath.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase) ||
                cleanPath.Contains(":generateContent", StringComparison.OrdinalIgnoreCase))
            {
                var sse = BuildGeminiSse(step, toolName, argsJson);
                return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(sse));
            }

            if (cleanPath.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                var sse = BuildChatCompletionsSse(turnNumber, step, toolName, argsJson);
                return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(sse));
            }

            return null;
        }

        private static (string ToolName, string ArgumentsJson) ResolveToolCallForRequest(string requestBody, AgenticTurnStep step)
        {
            if (step.Intent == AgenticToolIntent.RawCustom)
            {
                return (step.RawToolName ?? "unknown_tool", step.RawArgumentsJson ?? "{}");
            }

            var advertisedTools = ExtractAdvertisedToolSchemas(requestBody);
            string chosenName = DefaultToolName(step.Intent);
            HashSet<string>? allowedProps = null;

            foreach (var candidate in advertisedTools)
            {
                if (MatchesIntent(candidate.Name, step.Intent))
                {
                    chosenName = candidate.Name;
                    allowedProps = candidate.PropertyNames;
                    break;
                }
            }

            var argsDict = BuildSemanticArguments(step, allowedProps);
            var json = JsonSerializer.Serialize(argsDict);
            return (chosenName, json);
        }

        private static string DefaultToolName(AgenticToolIntent intent) => intent switch
        {
            AgenticToolIntent.Read => "read_file",
            AgenticToolIntent.Write => "write_file",
            AgenticToolIntent.Search => "search_project",
            AgenticToolIntent.Command => "run_command",
            AgenticToolIntent.Subagent => "delegate_subagent",
            _ => "read_file"
        };

        private static bool MatchesIntent(string toolName, AgenticToolIntent intent)
        {
            var norm = JsonWire.NormalizeKey(toolName);
            if (norm.StartsWith("artifact", StringComparison.Ordinal))
            {
                return false;
            }
            return intent switch
            {
                AgenticToolIntent.Read => norm.Contains("read", StringComparison.Ordinal),
                AgenticToolIntent.Write => norm.Contains("write", StringComparison.Ordinal) ||
                                           norm.Contains("edit", StringComparison.Ordinal) ||
                                           norm.Contains("stage", StringComparison.Ordinal) ||
                                           norm.Contains("apply", StringComparison.Ordinal) ||
                                           norm.Contains("patch", StringComparison.Ordinal),
                AgenticToolIntent.Search => norm.Contains("search", StringComparison.Ordinal) ||
                                            norm.Contains("find", StringComparison.Ordinal) ||
                                            norm.Contains("grep", StringComparison.Ordinal),
                AgenticToolIntent.Command => !norm.Contains("subagent", StringComparison.Ordinal) &&
                                             (norm.Contains("command", StringComparison.Ordinal) ||
                                              norm.Contains("terminal", StringComparison.Ordinal) ||
                                              norm.Contains("exec", StringComparison.Ordinal) ||
                                              norm.Contains("shell", StringComparison.Ordinal) ||
                                              norm.Contains("run", StringComparison.Ordinal)),
                AgenticToolIntent.Subagent => norm.Contains("subagent", StringComparison.Ordinal) ||
                                              norm.Contains("delegate", StringComparison.Ordinal) ||
                                              norm.Contains("agent", StringComparison.Ordinal),
                _ => false
            };
        }

        private static Dictionary<string, object?> BuildSemanticArguments(AgenticTurnStep step, HashSet<string>? schemaProps)
        {
            var result = new Dictionary<string, object?>(StringComparer.Ordinal);

            void AddMatching(object? val, params string[] candidateKeys)
            {
                if (val is null)
                {
                    return;
                }

                if (schemaProps is { Count: > 0 })
                {
                    foreach (var prop in schemaProps)
                    {
                        var normProp = JsonWire.NormalizeKey(prop);
                        if (candidateKeys.Any(k => string.Equals(JsonWire.NormalizeKey(k), normProp, StringComparison.Ordinal)))
                        {
                            result[prop] = val;
                            return;
                        }
                    }

                    // Fallback if schema exists but uses an unexpected alias for single-primary-arg tools
                    return;
                }

                result[candidateKeys[0]] = val;
            }

            switch (step.Intent)
            {
                case AgenticToolIntent.Read:
                    AddMatching(step.TargetPath ?? "README.md", "path", "relative_path", "relativePath", "target_path", "targetPath", "file_path", "filePath");
                    break;

                case AgenticToolIntent.Write:
                    AddMatching(step.TargetPath ?? "README.md", "path", "relative_path", "relativePath", "target_path", "targetPath", "file_path", "filePath");
                    AddMatching(step.Content ?? "", "content", "new_content", "newContent", "proposed_content", "proposedContent", "text", "body");
                    break;

                case AgenticToolIntent.Search:
                    AddMatching(step.Query ?? "TODO", "query", "pattern", "search_query", "term", "text");
                    if (step.TargetPath is not null)
                    {
                        AddMatching(step.TargetPath, "path_prefix", "pathPrefix", "path", "relative_path");
                    }
                    break;

                case AgenticToolIntent.Command:
                    var exe = step.Executable ?? "cmd.exe";
                    var args = step.Arguments ?? [];
                    if (schemaProps is { Count: > 0 } &&
                        !schemaProps.Any(p => JsonWire.NormalizeKey(p) is "executable" or "exe") &&
                        !schemaProps.Any(p => JsonWire.NormalizeKey(p) is "arguments" or "args" or "commandargs") &&
                        schemaProps.Any(p => JsonWire.NormalizeKey(p) is "command" or "cmd" or "commandline"))
                    {
                        var joined = args.Count == 0
                            ? $"\"{exe}\""
                            : $"\"{exe}\" " + string.Join(" ", args.Select(static a => a.Contains(' ') ? $"\"{a}\"" : a));
                        AddMatching(joined, "command", "cmd", "commandLine", "command_line");
                    }
                    else
                    {
                        AddMatching(exe, "executable", "command", "exe", "cmd");
                        AddMatching(args.ToArray(), "arguments", "args", "command_args", "commandArgs");
                    }
                    AddMatching("Run verification check", "expected_effects", "expectedEffects", "effects", "reason", "description");
                    break;

                case AgenticToolIntent.Subagent:
                    AddMatching(step.RoleName ?? "Specialist", "role", "role_name", "roleName", "name");
                    AddMatching(step.Objective ?? "Inspect workspace", "objective", "prompt", "task", "instructions");
                    break;
            }

            if (result.Count == 0 && step.TargetPath is not null)
            {
                result["path"] = step.TargetPath;
                if (step.Content is not null)
                {
                    result["content"] = step.Content;
                }
            }

            return result;
        }

        private static List<(string Name, HashSet<string>? PropertyNames)> ExtractAdvertisedToolSchemas(string requestBody)
        {
            var list = new List<(string Name, HashSet<string>? PropertyNames)>();
            if (string.IsNullOrWhiteSpace(requestBody))
            {
                return list;
            }

            try
            {
                using var doc = JsonDocument.Parse(requestBody);
                if (!JsonWire.TryGetProp(doc.RootElement, "tools", out var toolsEl) || toolsEl.ValueKind != JsonValueKind.Array)
                {
                    return list;
                }

                foreach (var tool in toolsEl.EnumerateArray())
                {
                    if (tool.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    // Gemini: tools[].functionDeclarations[]
                    if (JsonWire.TryGetProp(tool, "functionDeclarations", out var decls) && decls.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var decl in decls.EnumerateArray())
                        {
                            var gName = JsonWire.GetString(decl, "name");
                            if (!string.IsNullOrWhiteSpace(gName))
                            {
                                list.Add((gName, ReadSchemaProps(decl, "parameters", "parametersJsonSchema")));
                            }
                        }

                        continue;
                    }

                    // OpenAI Chat Completions: tools[].function.{name, parameters}
                    if (JsonWire.TryGetProp(tool, "function", out var fnObj) && fnObj.ValueKind == JsonValueKind.Object)
                    {
                        var fnName = JsonWire.GetString(fnObj, "name");
                        if (!string.IsNullOrWhiteSpace(fnName))
                        {
                            list.Add((fnName, ReadSchemaProps(fnObj, "parameters", "input_schema")));
                        }

                        continue;
                    }

                    // OpenAI Responses & Anthropic Messages: tools[].{name, parameters|input_schema}
                    var directName = JsonWire.GetString(tool, "name");
                    if (!string.IsNullOrWhiteSpace(directName))
                    {
                        list.Add((directName, ReadSchemaProps(tool, "parameters", "input_schema")));
                    }
                }
            }
            catch (JsonException)
            {
            }

            return list;
        }

        private static HashSet<string>? ReadSchemaProps(JsonElement parent, params ReadOnlySpan<string> schemaFieldNames)
        {
            if (!JsonWire.TryGetProp(parent, schemaFieldNames, out var schema) || schema.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!JsonWire.TryGetProp(schema, "properties", out var props) || props.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in props.EnumerateObject())
            {
                set.Add(p.Name);
            }

            return set.Count > 0 ? set : null;
        }

        private static string BuildOpenAiResponsesSse(int turn, AgenticTurnStep step, string toolName, string argsJson)
        {
            var sb = new StringBuilder();
            var total = step.InputTokens + step.OutputTokens;

            if (!string.IsNullOrEmpty(step.ThinkingText))
            {
                var summaryEvt = JsonSerializer.Serialize(new
                {
                    type = "response.reasoning_summary_text.delta",
                    delta = step.ThinkingText
                });
                sb.Append(CultureInfo.InvariantCulture, $"event: response.reasoning_summary_text.delta\ndata: {summaryEvt}\n\n");
            }

            if (step.IsToolCall)
            {
                var itemId = $"fc_{turn}";
                var callId = $"call_{turn}";
                var added = JsonSerializer.Serialize(new
                {
                    type = "response.output_item.added",
                    output_index = 0,
                    item = new { type = "function_call", id = itemId, call_id = callId, name = toolName, arguments = "" }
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
                        id = $"resp_{turn}",
                        status = "completed",
                        output = new object[]
                        {
                            new { type = "function_call", id = itemId, call_id = callId, name = toolName, arguments = argsJson }
                        },
                        usage = new { input_tokens = step.InputTokens, output_tokens = step.OutputTokens, total_tokens = total }
                    }
                });

                sb.Append(CultureInfo.InvariantCulture, $"event: response.output_item.added\ndata: {added}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.function_call_arguments.delta\ndata: {argDelta}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.function_call_arguments.done\ndata: {argDone}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: response.completed\ndata: {completed}\n\n");
                sb.Append("data: [DONE]\n\n");
                return sb.ToString();
            }

            var reply = step.AssistantText ?? "Completed.";
            var textDelta = JsonSerializer.Serialize(new { type = "response.output_text.delta", delta = reply });
            var textDone = JsonSerializer.Serialize(new
            {
                type = "response.completed",
                response = new
                {
                    id = $"resp_{turn}",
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
                    usage = new { input_tokens = step.InputTokens, output_tokens = step.OutputTokens, total_tokens = total }
                }
            });

            sb.Append(CultureInfo.InvariantCulture, $"event: response.output_text.delta\ndata: {textDelta}\n\n");
            sb.Append(CultureInfo.InvariantCulture, $"event: response.completed\ndata: {textDone}\n\n");
            sb.Append("data: [DONE]\n\n");
            return sb.ToString();
        }

        private static string BuildAnthropicMessagesSse(int turn, AgenticTurnStep step, string toolName, string argsJson)
        {
            var sb = new StringBuilder();
            var msgStart = JsonSerializer.Serialize(new
            {
                type = "message_start",
                message = new
                {
                    id = $"msg_{turn}",
                    type = "message",
                    role = "assistant",
                    content = Array.Empty<object>(),
                    model = "claude-sonnet-4-20250514",
                    stop_reason = (string?)null,
                    usage = new { input_tokens = step.InputTokens, output_tokens = 0 }
                }
            });
            sb.Append(CultureInfo.InvariantCulture, $"event: message_start\ndata: {msgStart}\n\n");

            var blockIndex = 0;
            if (!string.IsNullOrEmpty(step.ThinkingText))
            {
                var tStart = JsonSerializer.Serialize(new
                {
                    type = "content_block_start",
                    index = blockIndex,
                    content_block = new { type = "thinking", thinking = "" }
                });
                var tDelta = JsonSerializer.Serialize(new
                {
                    type = "content_block_delta",
                    index = blockIndex,
                    delta = new { type = "thinking_delta", thinking = step.ThinkingText }
                });
                var tSig = JsonSerializer.Serialize(new
                {
                    type = "content_block_delta",
                    index = blockIndex,
                    delta = new { type = "signature_delta", signature = $"sig_turn_{turn}" }
                });
                var tStop = JsonSerializer.Serialize(new { type = "content_block_stop", index = blockIndex });
                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_start\ndata: {tStart}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_delta\ndata: {tDelta}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_delta\ndata: {tSig}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_stop\ndata: {tStop}\n\n");
                blockIndex++;
            }

            if (step.IsToolCall)
            {
                var toolStart = JsonSerializer.Serialize(new
                {
                    type = "content_block_start",
                    index = blockIndex,
                    content_block = new { type = "tool_use", id = $"toolu_{turn}", name = toolName, input = new { } }
                });
                var toolDelta = JsonSerializer.Serialize(new
                {
                    type = "content_block_delta",
                    index = blockIndex,
                    delta = new { type = "input_json_delta", partial_json = argsJson }
                });
                var toolStop = JsonSerializer.Serialize(new { type = "content_block_stop", index = blockIndex });
                var msgDelta = JsonSerializer.Serialize(new
                {
                    type = "message_delta",
                    delta = new { stop_reason = "tool_use" },
                    usage = new { output_tokens = step.OutputTokens }
                });
                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_start\ndata: {toolStart}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_delta\ndata: {toolDelta}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: content_block_stop\ndata: {toolStop}\n\n");
                sb.Append(CultureInfo.InvariantCulture, $"event: message_delta\ndata: {msgDelta}\n\n");
                sb.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
                return sb.ToString();
            }

            var reply = step.AssistantText ?? "Completed.";
            var txtStart = JsonSerializer.Serialize(new
            {
                type = "content_block_start",
                index = blockIndex,
                content_block = new { type = "text", text = "" }
            });
            var txtDelta = JsonSerializer.Serialize(new
            {
                type = "content_block_delta",
                index = blockIndex,
                delta = new { type = "text_delta", text = reply }
            });
            var txtStop = JsonSerializer.Serialize(new { type = "content_block_stop", index = blockIndex });
            var endDelta = JsonSerializer.Serialize(new
            {
                type = "message_delta",
                delta = new { stop_reason = "end_turn" },
                usage = new { output_tokens = step.OutputTokens }
            });

            sb.Append(CultureInfo.InvariantCulture, $"event: content_block_start\ndata: {txtStart}\n\n");
            sb.Append(CultureInfo.InvariantCulture, $"event: content_block_delta\ndata: {txtDelta}\n\n");
            sb.Append(CultureInfo.InvariantCulture, $"event: content_block_stop\ndata: {txtStop}\n\n");
            sb.Append(CultureInfo.InvariantCulture, $"event: message_delta\ndata: {endDelta}\n\n");
            sb.Append("event: message_stop\ndata: {\"type\":\"message_stop\"}\n\n");
            return sb.ToString();
        }

        private static string BuildGeminiSse(AgenticTurnStep step, string toolName, string argsJson)
        {
            var total = step.InputTokens + step.OutputTokens;
            if (step.IsToolCall)
            {
                JsonElement argsElement;
                try
                {
                    using var doc = JsonDocument.Parse(argsJson);
                    argsElement = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    using var fallbackDoc = JsonDocument.Parse("{\"raw\":\"invalid\"}");
                    argsElement = fallbackDoc.RootElement.Clone();
                }

                var chunk = JsonSerializer.Serialize(new
                {
                    candidates = new object[]
                    {
                        new
                        {
                            content = new
                            {
                                role = "model",
                                parts = new object[]
                                {
                                    new { functionCall = new { name = toolName, args = argsElement } }
                                }
                            },
                            finishReason = "STOP"
                        }
                    },
                    usageMetadata = new
                    {
                        promptTokenCount = step.InputTokens,
                        candidatesTokenCount = step.OutputTokens,
                        totalTokenCount = total
                    }
                });
                return $"data: {chunk}\n\ndata: [DONE]\n\n";
            }

            var reply = step.AssistantText ?? "Completed.";
            object[] geminiParts = !string.IsNullOrEmpty(step.ThinkingText)
                ? [new { thought = true, text = step.ThinkingText }, new { text = reply }]
                : [new { text = reply }];
            var textChunk = JsonSerializer.Serialize(new
            {
                candidates = new object[]
                {
                    new
                    {
                        content = new
                        {
                            role = "model",
                            parts = geminiParts
                        },
                        finishReason = "STOP"
                    }
                },
                usageMetadata = new
                {
                    promptTokenCount = step.InputTokens,
                    candidatesTokenCount = step.OutputTokens,
                    totalTokenCount = total
                }
            });
            return $"data: {textChunk}\n\ndata: [DONE]\n\n";
        }

        private static string BuildChatCompletionsSse(int turn, AgenticTurnStep step, string toolName, string argsJson)
        {
            var total = step.InputTokens + step.OutputTokens;
            if (step.IsToolCall)
            {
                var c1 = JsonSerializer.Serialize(new
                {
                    id = $"cmpl_{turn}",
                    @object = "chat.completion.chunk",
                    choices = new object[]
                    {
                        new
                        {
                            index = 0,
                            delta = new
                            {
                                role = "assistant",
                                reasoning_content = step.ThinkingText,
                                tool_calls = new object[]
                                {
                                    new
                                    {
                                        index = 0,
                                        id = $"call_{turn}",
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
                    id = $"cmpl_{turn}",
                    @object = "chat.completion.chunk",
                    choices = new object[]
                    {
                        new { index = 0, delta = new { }, finish_reason = "tool_calls" }
                    },
                    usage = new
                    {
                        prompt_tokens = step.InputTokens,
                        completion_tokens = step.OutputTokens,
                        total_tokens = total
                    }
                });
                return $"data: {c1}\n\ndata: {c2}\n\ndata: [DONE]\n\n";
            }

            var reply = step.AssistantText ?? "Completed.";
            var t1 = JsonSerializer.Serialize(new
            {
                id = $"cmpl_{turn}",
                @object = "chat.completion.chunk",
                choices = new object[]
                {
                    new
                    {
                        index = 0,
                        delta = new { role = "assistant", reasoning_content = step.ThinkingText, content = reply },
                        finish_reason = (string?)null
                    }
                }
            });
            var t2 = JsonSerializer.Serialize(new
            {
                id = $"cmpl_{turn}",
                @object = "chat.completion.chunk",
                choices = new object[]
                {
                    new { index = 0, delta = new { }, finish_reason = "stop" }
                },
                usage = new
                {
                    prompt_tokens = step.InputTokens,
                    completion_tokens = step.OutputTokens,
                    total_tokens = total
                }
            });
            return $"data: {t1}\n\ndata: {t2}\n\ndata: [DONE]\n\n";
        }
    }

    private static (string CodexDir, string CodexCmdPath, string TracePath) CreateMockCodexBin(
        TestContext ctx,
        string folderName,
        IReadOnlyList<MockCodexApprovalItem> approvals,
        string assistantReply = "Mock Codex Work turn completed.",
        bool failTurn = false)
    {
        var (exePath, tracePath) = ctx.CreateMockCodexAppServerExe(folderName, approvals, assistantReply, "codex-cli 9.4.2", failTurn);
        var codexDir = Path.GetDirectoryName(exePath)!;
        var exeName = Path.GetFileName(exePath);
        var cmdPath = Path.Combine(codexDir, "codex.cmd");
        File.WriteAllText(cmdPath, $"@echo off\r\n\"%~dp0{exeName}\" %*\r\n", Encoding.ASCII);
        return (codexDir, cmdPath, tracePath);
    }

    private static async Task<CliResponse> RunSingleWithCodexAsync(
        TestContext ctx,
        string codexDir,
        string codexCmdPath,
        string command,
        IReadOnlyDictionary<string, string?> args,
        TimeSpan? timeoutOverride = null)
    {
        await ctx.RestartAsync().ConfigureAwait(false);
        var psi = CliHarness.CreateBaseStartInfo(ctx.TargetExe);
        psi.ArgumentList.Add("--cli");
        psi.ArgumentList.Add(command);
        psi.ArgumentList.Add("--profile-dir");
        psi.ArgumentList.Add(ctx.ProfileDir);
        psi.ArgumentList.Add("--isolated-vault");

        var merged = new Dictionary<string, string?>(args, StringComparer.OrdinalIgnoreCase);
        if (!merged.ContainsKey("codex-exe"))
        {
            merged["codex-exe"] = codexCmdPath;
        }

        foreach (var (key, val) in merged)
        {
            if (val is null)
            {
                continue;
            }

            psi.ArgumentList.Add(key.StartsWith("--", StringComparison.Ordinal) ? key : $"--{key}");
            psi.ArgumentList.Add(val);
        }

        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        psi.Environment["PATH"] = $"{codexDir};{existingPath}";
        psi.Environment["KITTEX_CODEX_EXE"] = codexCmdPath;

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Kittex CLI process.");
        proc.StandardInput.Close();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeoutOverride ?? ctx.CommandTimeout);
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Timed out running '{command}' with mock Codex.", ex);
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var jsonLine = lines.LastOrDefault(static l => l.StartsWith('{')) ?? stdout;
        return CliResponse.Parse(jsonLine, proc.ExitCode, stderr);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunUiSelfCheckAsync(TestContext ctx)
    {
        await ctx.RestartAsync().ConfigureAwait(false);
        var psi = CliHarness.CreateBaseStartInfo(ctx.TargetExe);
        psi.ArgumentList.Add("--ui-self-check");

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch --ui-self-check.");
        proc.StandardInput.Close();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        try
        {
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException("--ui-self-check timed out after 180s.", ex);
        }

        return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static async Task<string> WriteWorkspaceFileAsync(TestContext ctx, string relativePath, string content)
    {
        var full = Path.Combine(ctx.WorkspaceDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        await File.WriteAllTextAsync(full, content, Utf8NoBom).ConfigureAwait(false);
        return full;
    }

    private static List<JsonElement> FlattenTreeNodes(IReadOnlyList<JsonElement> roots)
    {
        var flat = new List<JsonElement>();
        void Visit(IReadOnlyList<JsonElement> nodes)
        {
            foreach (var n in nodes)
            {
                flat.Add(n);
                var kids = JsonWire.GetArray(n, "children", "nodes", "entries");
                if (kids.Count > 0)
                {
                    Visit(kids);
                }
            }
        }

        Visit(roots);
        return flat;
    }

    private static JsonElement? FindTreeNode(IReadOnlyList<JsonElement> roots, string expectedRelativePath)
    {
        var normalizedExpected = expectedRelativePath.Replace('\\', '/').Trim('/');
        foreach (var node in FlattenTreeNodes(roots))
        {
            var rel = (JsonWire.GetString(node, "relativePath", "path", "name") ?? string.Empty).Replace('\\', '/').Trim('/');
            if (string.Equals(rel, normalizedExpected, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }
        }

        return null;
    }

    private static JsonElement RequireNonUnknownCommandError(TestContext ctx, CliResponse response, string context)
    {
        var err = ctx.RequireError(response, expectedExactCode: null, context);
        ctx.NotEqual(response.ErrorCode, "unknown_command", $"{context} must not fail with unknown_command");
        return err;
    }

    private static string ExtractDelegatedAgentId(TestContext ctx, JsonElement data, string context)
    {
        var direct = JsonWire.GetString(data, "agentRunId", "id");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        if (JsonWire.TryGetProp(data, ["agent", "agentRun", "subagent"], out var single) && single.ValueKind == JsonValueKind.Object)
        {
            var nested = JsonWire.GetString(single, "id", "agentRunId");
            if (!string.IsNullOrWhiteSpace(nested))
            {
                return nested;
            }
        }

        var agents = JsonWire.GetArray(data, "agents");
        if (agents.Count > 0)
        {
            var fromArr = JsonWire.GetString(agents[^1], "id", "agentRunId");
            if (!string.IsNullOrWhiteSpace(fromArr))
            {
                return fromArr;
            }
        }

        return ctx.NotNullOrWhiteSpace(null, context);
    }

    private static async Task<JsonElement> WaitForAgentTerminalStatusAsync(
        TestContext ctx,
        string projectId,
        string agentId,
        TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        JsonElement last = default;
        while (sw.Elapsed < timeout)
        {
            var resp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
            {
                ["project-id"] = projectId,
                ["action"] = "inspect",
                ["agent-run-id"] = agentId
            }).ConfigureAwait(false), $"inspect agent {agentId}");

            var agents = JsonWire.GetArray(resp, "agents");
            last = agents.FirstOrDefault(a => JsonWire.GetString(a, "id", "agentRunId") == agentId);
            if (last.ValueKind == JsonValueKind.Undefined)
            {
                last = JsonWire.UnwrapObject(resp, "agent", "agentRun");
            }

            var st = JsonWire.GetString(last, "status");
            if (!JsonWire.TokenEquals(st, "running") && !JsonWire.TokenEquals(st, "waiting_approval"))
            {
                return last;
            }

            await Task.Delay(40).ConfigureAwait(false);
        }

        return last;
    }

    private static bool ContainsUnpairedSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return true;
                }

                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    // ==================== TIER 1: 25 HAPPY-PATH TESTS (F16..F20) ====================

    public static IReadOnlyList<E2ETestCase> GetTier1Tests() =>
    [
        // -------------------- F16 (5 tests) --------------------
        new(
            "T1-F16-01",
            1,
            ["F16"],
            "m5-ux-spec comparative Work UX specification in docs/development-plan.html covers all 5 reference surfaces, 3-pane Work layout, policies, subagents, 4 side panels, closed M5 decision, and artifacts SHA-256 parity",
            ctx =>
            {
                var repoPlanPath = Path.Combine(ctx.RepoRoot, "docs", "development-plan.html");
                var targetDir = Path.GetDirectoryName(Path.GetFullPath(ctx.TargetExe))!;
                var bundledPlanPath = Path.Combine(targetDir, "docs", "development-plan.html");
                ctx.Require(File.Exists(repoPlanPath), $"Expected '{repoPlanPath}' to exist.");
                ctx.Require(File.Exists(bundledPlanPath), $"Expected '{bundledPlanPath}' to exist.");

                var repoSha = ctx.ComputeFileSha256Hex(repoPlanPath);
                var bundledSha = ctx.ComputeFileSha256Hex(bundledPlanPath);
                ctx.Equal(repoSha, bundledSha, "docs/development-plan.html and bundled docs/development-plan.html SHA-256 parity");

                var html = File.ReadAllText(repoPlanPath, Encoding.UTF8);
                for (var m = 0; m <= 9; m++)
                {
                    ctx.Contains(html, $"id=\"m{m}\"", $"Anchor #m{m} must exist in development-plan.html");
                }
                ctx.Contains(html, "id=\"architecture\"", "Anchor #architecture must exist");
                ctx.Contains(html, "id=\"design\"", "Anchor #design must exist");
                ctx.Contains(html, "id=\"release\"", "Anchor #release must exist");

                ctx.Contains(html, "ChatGPT", "UX spec compares ChatGPT Desktop", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Codex", "UX spec compares OpenAI Codex surface", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Cowork", "UX spec compares Claude Cowork surface", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Claude Code", "UX spec compares Claude Code surface", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Antigravity", "UX spec compares Google Antigravity surface", StringComparison.OrdinalIgnoreCase);

                ctx.Contains(html, "Plan first", "UX spec documents Plan first policy", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Ask before edits", "UX spec documents Ask before edits and commands policy", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Auto within project scope", "UX spec documents Auto within project scope policy", StringComparison.OrdinalIgnoreCase);

                ctx.Contains(html, "Subagent", "UX spec documents delegated subagent hierarchy/inspector", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Tree", "UX spec documents Project Tree side panel", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Changes", "UX spec documents Changes side panel", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Diff", "UX spec documents Version Diff side panel", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(html, "Terminal", "UX spec documents Terminal & Attention side panel", StringComparison.OrdinalIgnoreCase);

                var releaseIdx = html.IndexOf("id=\"release\"", StringComparison.OrdinalIgnoreCase);
                ctx.Require(releaseIdx >= 0, "#release section index found");
                var releaseSlice = html[releaseIdx..];
                ctx.Contains(releaseSlice, "Closed decision", "#release records Closed decision for M5", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(releaseSlice, "M5", "#release references M5", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(releaseSlice, "Evidence", "#release closed M5 decision includes Evidence", StringComparison.OrdinalIgnoreCase);
                ctx.Contains(releaseSlice, "Revisit trigger", "#release closed M5 decision includes Revisit trigger", StringComparison.OrdinalIgnoreCase);
                return Task.CompletedTask;
            }),

        new(
            "T1-F16-02",
            1,
            ["F16"],
            "Offline deterministic ScriptedWorkAgent drives full Work loop from a single conversational work-prompt without manual CRUD forms",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Kittex Offline Demo\nBaseline readme.\n");
                var appPath = await WriteWorkspaceFileAsync(ctx, "src/App.cs", "namespace Demo;\npublic static class App\n{\n    public static int Run() => 1;\n}\n");
                var initialSha = ctx.ComputeFileSha256Hex(appPath);

                var pid = await ctx.CreateProjectAsync("OfflineScriptedLoop", ctx.WorkspaceDir);
                var data = ctx.RequireOk(await ctx.SingleAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Explore the project, delegate a subagent review, update @src/App.cs, and run a verification check."
                }), "single work-prompt local scripted agent");

                ctx.Equal(JsonWire.GetString(data, "projectId"), pid, "projectId matches");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(data, "threadId"), "threadId auto-created");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(data, "taskId"), "taskId auto-created");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(data, "rootAgentRunId"), "rootAgentRunId populated");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(data, "turnId"), "turnId populated");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(data, "assistantText"), "assistantText populated");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(data, "taskStatus", "status"), "completed"), "taskStatus == completed");
                ctx.Require(JsonWire.GetArray(data, "steps").Count >= 3, "At least 3 plan steps generated");
                ctx.Require((JsonWire.GetInt32(data, "activitiesCount") ?? 0) >= 4, "activitiesCount >= 4");
                ctx.Require((JsonWire.GetInt32(data, "subagentsCount") ?? 0) >= 1, "subagentsCount >= 1");
                ctx.Require((JsonWire.GetInt32(data, "touchedFilesCount") ?? 0) >= 1, "touchedFilesCount >= 1");
                ctx.Require((JsonWire.GetInt32(data, "totalLinesAdded") ?? 0) > 0, "totalLinesAdded > 0");
                ctx.Equal(JsonWire.GetArray(data, "pendingApprovals").Count, 0, "Zero pending approvals left");
                ctx.NotEqual(ctx.ComputeFileSha256Hex(appPath), initialSha, "src/App.cs updated on disk");
            }),

        new(
            "T1-F16-03",
            1,
            ["F16"],
            "Loopback multi-turn API tool loop executes read -> edit -> synthesis across OpenAI and Anthropic connections via work-prompt",
            async ctx =>
            {
                var openAiTarget = await WriteWorkspaceFileAsync(ctx, "src/OpenAiTarget.cs", "public class OpenAiTarget { public int V => 1; }\n");
                var claudeTarget = await WriteWorkspaceFileAsync(ctx, "src/ClaudeTarget.cs", "public class ClaudeTarget { public int V => 1; }\n");

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("ApiLoopOpenAiAnthropic", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-openai-work",
                    ["name"] = "Loopback OpenAI Work",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-loopback-openai-key"
                }), "save conn-openai-work");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-anthropic-work",
                    ["name"] = "Loopback Anthropic Work",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-sonnet-4-20250514",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["workspace-id"] = "ws-anthropic-loop",
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-ant-loopback-key"
                }), "save conn-anthropic-work");

                const string openAiV2 = "public class OpenAiTarget\n{\n    public int V => 2;\n    public string UpdatedBy => \"openai\";\n}\n";
                controller.Server.ClearRequests();
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/OpenAiTarget.cs", "Reading OpenAiTarget.cs first."),
                    AgenticTurnStep.WriteTool("src/OpenAiTarget.cs", openAiV2, "Applying v2 refactor."),
                    AgenticTurnStep.TextReply("OpenAI multi-turn refactor completed.")
                ]);

                var rOpenAi = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-openai-work",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Read and upgrade @src/OpenAiTarget.cs to v2."
                }), "work-prompt openai");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(rOpenAi, "taskStatus"), "completed"), "OpenAI task completed");
                ctx.Contains(JsonWire.GetString(rOpenAi, "assistantText"), "OpenAI multi-turn refactor completed", "OpenAI assistant synthesis");
                ctx.Equal(await File.ReadAllTextAsync(openAiTarget), openAiV2, "OpenAiTarget.cs updated to exact v2 text");
                ctx.Require(controller.Server.Requests.Count >= 3, "OpenAI executed >= 3 multi-turn HTTP requests");
                ctx.Require(controller.Server.Requests.Any(static r => r.AuthorizationHeader == "Bearer sk-loopback-openai-key"), "OpenAI Bearer header sent");
                ctx.Require(controller.Server.Requests.Skip(1).Any(static r => r.Body.Contains("OpenAiTarget", StringComparison.Ordinal)), "Turn 2+ request carried tool output");

                const string claudeV2 = "public class ClaudeTarget\n{\n    public int V => 2;\n    public string UpdatedBy => \"anthropic\";\n}\n";
                controller.Server.ClearRequests();
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/ClaudeTarget.cs", "Inspecting ClaudeTarget.cs."),
                    AgenticTurnStep.WriteTool("src/ClaudeTarget.cs", claudeV2, "Writing ClaudeTarget v2."),
                    AgenticTurnStep.TextReply("Anthropic Messages tool loop completed.")
                ]);

                var rClaude = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-anthropic-work",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Read and upgrade @src/ClaudeTarget.cs to v2."
                }), "work-prompt anthropic");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(rClaude, "taskStatus"), "completed"), "Anthropic task completed");
                ctx.Contains(JsonWire.GetString(rClaude, "assistantText"), "Anthropic Messages tool loop completed", "Anthropic synthesis");
                ctx.Equal(await File.ReadAllTextAsync(claudeTarget), claudeV2, "ClaudeTarget.cs updated to exact v2 text");
                ctx.Require(controller.Server.Requests.Any(static r => r.Path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)), "Anthropic hit /v1/messages");
                ctx.Require(controller.Server.Requests.Any(static r => r.Headers.TryGetValue("anthropic-version", out var v) && !string.IsNullOrEmpty(v)), "Anthropic version header sent");
            }),

        new(
            "T1-F16-04",
            1,
            ["F16"],
            "Loopback multi-turn API tool loop executes read -> edit -> synthesis across Gemini and probed OpenAI-compatible connections",
            async ctx =>
            {
                var geminiTarget = await WriteWorkspaceFileAsync(ctx, "src/GeminiTarget.cs", "// v1 gemini\n");
                var compatTarget = await WriteWorkspaceFileAsync(ctx, "src/CompatTarget.cs", "// v1 compat\n");

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                controller.ConfigureCapabilities(toolsSupported: true, "gemini-2.5-pro", "qwen2.5-coder");
                var pid = await ctx.CreateProjectAsync("ApiLoopGeminiCompat", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-gemini-work",
                    ["name"] = "Loopback Gemini Work",
                    ["provider"] = "gemini",
                    ["model"] = "gemini-2.5-pro",
                    ["endpoint-url"] = $"{controller.Server.BaseUrl}/v1beta",
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "AIzaLoopbackGeminiWorkKey"
                }), "save conn-gemini-work");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-compat-work",
                    ["name"] = "Loopback Compatible Work",
                    ["provider"] = "compatible",
                    ["model"] = "qwen2.5-coder",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["api-key"] = "sk-compat-loop-key"
                }), "save conn-compat-work");

                var probe = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "conn-compat-work"
                }), "probe conn-compat-work");
                JsonWire.TryGetProp(probe, "capabilities", out var caps);
                ctx.Equal(JsonWire.GetBool(caps, "tools"), true, "Probed compatible endpoint advertises tools=true");

                const string geminiV2 = "// v2 gemini updated\npublic sealed record GeminiModel(int Version);\n";
                controller.Server.ClearRequests();
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/GeminiTarget.cs"),
                    AgenticTurnStep.WriteTool("src/GeminiTarget.cs", geminiV2),
                    AgenticTurnStep.TextReply("Gemini functionCall loop succeeded.")
                ]);

                var rGem = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-gemini-work",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Update @src/GeminiTarget.cs."
                }), "work-prompt gemini");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(rGem, "taskStatus"), "completed"), "Gemini task completed");
                ctx.Equal(await File.ReadAllTextAsync(geminiTarget), geminiV2, "GeminiTarget.cs updated");
                ctx.Require(
                    controller.Server.Requests.Any(static r =>
                        r.Path.Contains("gemini-2.5-pro:streamGenerateContent", StringComparison.OrdinalIgnoreCase) &&
                        r.Headers.TryGetValue("x-goog-api-key", out var k) && k == "AIzaLoopbackGeminiWorkKey"),
                    "Gemini request hit :streamGenerateContent with x-goog-api-key");

                const string compatV2 = "// v2 compat updated\npublic sealed record CompatModel(int Version);\n";
                controller.Server.ClearRequests();
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/CompatTarget.cs"),
                    AgenticTurnStep.WriteTool("src/CompatTarget.cs", compatV2),
                    AgenticTurnStep.TextReply("Compatible tool_calls loop succeeded.")
                ]);

                var rCompat = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-compat-work",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Update @src/CompatTarget.cs."
                }), "work-prompt compatible");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(rCompat, "taskStatus"), "completed"), "Compatible task completed");
                ctx.Equal(await File.ReadAllTextAsync(compatTarget), compatV2, "CompatTarget.cs updated");
                var compatTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(rCompat, "taskId"), "compat taskId");

                var taskData = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = compatTaskId
                }), "get compat task"), "task");
                foreach (var st in JsonWire.GetArray(taskData, "steps").Where(s => JsonWire.TokenEquals(JsonWire.GetString(s, "status"), "completed")))
                {
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount") ?? 1, 1, "Completed step executionCount == 1");
                }
            }),

        new(
            "T1-F16-05",
            1,
            ["F16"],
            "Mock codex app-server session drives work-prompt over stdio JSON-RPC, records native approvals, and persists across cold restart",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Codex Work Session\n");
                var pid = await ctx.CreateProjectAsync("CodexWorkLoopProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-codex-work",
                    ["name"] = "Mock Codex Subscription",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                }), "save conn-codex-work");

                var (codexDir, codexCmd, tracePath) = CreateMockCodexBin(
                    ctx,
                    "mock-codex-t1",
                    [
                        new MockCodexApprovalItem(
                            Method: "item/commandExecution/requestApproval",
                            ItemId: "item_cmd_codex_1",
                            Command: "dotnet --version",
                            Cwd: ctx.WorkspaceDir,
                            Reason: "Check .NET SDK"),
                        new MockCodexApprovalItem(
                            Method: "item/fileChange/requestApproval",
                            ItemId: "item_file_codex_2",
                            Cwd: ctx.WorkspaceDir,
                            Reason: "Stage Codex patch",
                            GrantRoot: ctx.WorkspaceDir)
                    ],
                    assistantReply: "Codex app-server Work session finished cleanly.");

                var promptResp = ctx.RequireOk(await RunSingleWithCodexAsync(ctx, codexDir, codexCmd, "work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-codex-work",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Inspect workspace via Codex session."
                }), "work-prompt via mock codex");

                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(promptResp, "taskId"), "codex taskId");
                ctx.Contains(JsonWire.GetString(promptResp, "assistantText"), "Codex app-server Work session finished cleanly", "Codex reply text");

                ctx.Require(File.Exists(tracePath), $"Expected mock Codex approval trace at '{tracePath}'.");
                var traceJson = await File.ReadAllTextAsync(tracePath);
                ctx.Contains(traceJson, "item_cmd_codex_1", "Codex JSON-RPC trace recorded item_cmd_codex_1 approval");
                ctx.Contains(traceJson, "item_file_codex_2", "Codex JSON-RPC trace recorded item_file_codex_2 approval");
                ctx.Contains(traceJson, "requestApproval", "Codex JSON-RPC trace recorded requestApproval method");
                ctx.Contains(traceJson, "accept", "Codex JSON-RPC trace recorded accept decision", StringComparison.OrdinalIgnoreCase);

                await ctx.RestartAsync();
                var streamAfterRestart = ctx.RequireOk(await ctx.SingleAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId
                }), "work-stream after cold restart");
                ctx.Equal(JsonWire.GetString(streamAfterRestart, "taskId"), taskId, "Codex taskId persisted in work-stream");

                var approvalsList = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-approval", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["task-id"] = taskId
                }), "work-approval list after restart"), "approvals");
                ctx.Require(approvalsList.Count >= 2, $"Expected >= 2 native Codex approvals persisted across restart, got {approvalsList.Count}");
            }),

        // -------------------- F17 (5 tests) --------------------
        new(
            "T1-F17-01",
            1,
            ["F17"],
            "work-policy get and set persist project-level and thread-override execution policies across cold restart while keeping workspace.db schema version 3",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("PolicyPersistenceProj", ctx.WorkspaceDir);
                var tA = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Plan Thread"
                }), "create tA"), "threadId", "id"), "tA");
                var tB = ctx.NotNullOrWhiteSpace(JsonWire.GetString(ctx.RequireOk(await ctx.BatchAsync("thread-create", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["title"] = "Ask Thread"
                }), "create tB"), "threadId", "id"), "tB");

                var initialGet = ctx.RequireOk(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "get"
                }), "initial work-policy get");
                var defaultPol = ctx.NotNullOrWhiteSpace(JsonWire.GetString(initialGet, "policy"), "default policy non-empty");
                ctx.Require(
                    JsonWire.TokenEquals(defaultPol, "plan_first") ||
                    JsonWire.TokenEquals(defaultPol, "ask_before_edits_and_commands") ||
                    JsonWire.TokenEquals(defaultPol, "auto_within_project_scope"),
                    $"Valid canonical default policy '{defaultPol}'");

                ctx.RequireOk(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "set",
                    ["policy"] = "auto_within_project_scope"
                }), "set project policy");

                ctx.RequireOk(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tA,
                    ["action"] = "set",
                    ["policy"] = "plan_first"
                }), "set tA override");

                ctx.RequireOk(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tB,
                    ["action"] = "set",
                    ["policy"] = "ask_before_edits_and_commands"
                }), "set tB override");

                await ctx.RestartAsync();

                var pAfter = ctx.RequireOk(await ctx.SingleAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "get"
                }), "get project policy after restart");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(pAfter, "policy"), "auto_within_project_scope"), "Project policy == auto_within_project_scope");

                var tAAfter = ctx.RequireOk(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tA,
                    ["action"] = "get"
                }), "get tA policy after restart");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(tAAfter, "policy"), "plan_first"), "tA override == plan_first");

                var tBAfter = ctx.RequireOk(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tB,
                    ["action"] = "get"
                }), "get tB policy after restart");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(tBAfter, "policy"), "ask_before_edits_and_commands"), "tB override == ask_before_edits_and_commands");

                await ctx.RestartAsync();
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                var wsDb = Path.Combine(ctx.ProfileDir, "workspace.db");
                ctx.Equal(sqlite.QueryInt64(wsDb, "PRAGMA user_version;"), 3L, "workspace.db PRAGMA user_version == 3");
                ctx.Equal(sqlite.QueryInt64(wsDb, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='work_project_policies';"), 1L, "work_project_policies table exists");
            }),

        new(
            "T1-F17-02",
            1,
            ["F17"],
            "plan_first explores and populates plan steps, pauses before edits or commands, and executes upon --approve-plan true --resume true",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Plan First Project\n");
                var targetFile = await WriteWorkspaceFileAsync(ctx, "src/PlanTarget.cs", "public class PlanTarget { public int State => 0; }\n");
                var shaBefore = ctx.ComputeFileSha256Hex(targetFile);

                var pid = await ctx.CreateProjectAsync("PlanFirstProj", ctx.WorkspaceDir);
                var phase1 = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "plan_first",
                    ["prompt"] = "Inspect @src/PlanTarget.cs, update it, and run a check."
                }), "work-prompt plan_first phase 1");

                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(phase1, "taskId"), "taskId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(phase1, "taskStatus"), "awaiting_approval"), "Phase 1 paused at awaiting_approval");
                ctx.Require(JsonWire.GetArray(phase1, "steps").Count >= 2, "Plan steps populated during exploration");
                ctx.Equal(JsonWire.GetInt32(phase1, "touchedFilesCount") ?? 0, 0, "Zero files touched before plan approval");
                ctx.Equal(ctx.ComputeFileSha256Hex(targetFile), shaBefore, "src/PlanTarget.cs untouched on disk during plan_first");

                var approvals = JsonWire.GetArray(phase1, "pendingApprovals");
                ctx.Require(approvals.Count >= 1, "At least 1 pending plan approval");
                ctx.Require(approvals.Any(static a => JsonWire.TokenEquals(JsonWire.GetString(a, "kind"), "plan")), "Pending approval includes kind=plan");

                var phase2 = ctx.RequireOk(await ctx.SingleAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["approve-plan"] = "true",
                    ["resume"] = "true"
                }), "work-prompt approve-plan + resume");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(phase2, "taskStatus"), "completed"), "Phase 2 completed after approving plan");
                ctx.Equal(JsonWire.GetArray(phase2, "pendingApprovals").Count, 0, "Zero pending approvals after completion");
                ctx.Require((JsonWire.GetInt32(phase2, "touchedFilesCount") ?? 0) >= 1, "touchedFilesCount >= 1 after plan approval");
                ctx.NotEqual(ctx.ComputeFileSha256Hex(targetFile), shaBefore, "src/PlanTarget.cs modified after plan approval");
            }),

        new(
            "T1-F17-03",
            1,
            ["F17"],
            "ask_before_edits_and_commands auto-reads in-scope, pauses before edits/commands for resolve-approval + resume, and supports --inline-decision allow_project",
            async ctx =>
            {
                var fileA = await WriteWorkspaceFileAsync(ctx, "src/AskA.cs", "class AskA { int X = 1; }\n");
                var fileB = await WriteWorkspaceFileAsync(ctx, "src/AskB.cs", "class AskB { int Y = 1; }\n");
                var shaA = ctx.ComputeFileSha256Hex(fileA);

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("AskBeforeProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-ask",
                    ["name"] = "Loopback Ask",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-ask-loopback"
                }), "save conn-ask");

                const string askAV2 = "class AskA { int X = 2; }\n";
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/AskA.cs"),
                    AgenticTurnStep.WriteTool("src/AskA.cs", askAV2),
                    AgenticTurnStep.TextReply("Updated AskA after explicit approval.")
                ]);

                var paused = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-ask",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Read and update @src/AskA.cs."
                }), "work-prompt ask_before_edits_and_commands pause");

                var task1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(paused, "taskId"), "task1");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(paused, "taskStatus"), "awaiting_approval"), "Paused at awaiting_approval before edit");
                ctx.Equal(ctx.ComputeFileSha256Hex(fileA), shaA, "AskA.cs untouched before approval resolution");
                var pending = JsonWire.GetArray(paused, "pendingApprovals");
                ctx.Require(pending.Count >= 1, "Pending approval emitted");
                var approvalId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pending[0], "id", "approvalId"), "approvalId");

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = task1,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = approvalId,
                    ["decision"] = "allow_once"
                }), "resolve-approval allow_once");

                var resumed = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = task1,
                    ["connection-id"] = "conn-ask",
                    ["resume"] = "true"
                }), "resume task1 after allow_once");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(resumed, "taskStatus"), "completed"), "task1 completed on resume");
                ctx.Equal(await File.ReadAllTextAsync(fileA), askAV2, "AskA.cs updated after allow_once");

                const string askBV2 = "class AskB { int Y = 2; }\n";
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/AskB.cs", askBV2),
                    AgenticTurnStep.TextReply("Updated AskB via inline allow_project.")
                ]);

                var inlineRun = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-ask",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["inline-decision"] = "allow_project",
                    ["prompt"] = "Update @src/AskB.cs."
                }), "work-prompt with inline allow_project");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(inlineRun, "taskStatus"), "completed"), "Inline allow_project completed in single run");
                ctx.Equal(await File.ReadAllTextAsync(fileB), askBV2, "AskB.cs updated");

                var grants = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "list",
                    ["project-id"] = pid
                }), "work-grant list"), "grants");
                ctx.Require(
                    grants.Any(static g =>
                        JsonWire.TokenEquals(JsonWire.GetString(g, "scopeKind"), "project_scope") &&
                        JsonWire.TokenEquals(JsonWire.GetString(g, "decision"), "allow")),
                    "project_scope allow grant recorded in work_grants");
            }),

        new(
            "T1-F17-04",
            1,
            ["F17"],
            "auto_within_project_scope auto-executes in-scope reads, searches, edits, subagents, and commands with zero manual prompts and executionCount == 1",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Auto Scope Project\nSearchTokenAlpha\n");
                var modPath = await WriteWorkspaceFileAsync(ctx, "src/AutoMod.cs", "public static class AutoMod { public static string Tag => \"v1\"; }\n");
                var sha1 = ctx.ComputeFileSha256Hex(modPath);

                var pid = await ctx.CreateProjectAsync("AutoScopeProj", ctx.WorkspaceDir);
                var res = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Search for SearchTokenAlpha, delegate a subagent check, update @src/AutoMod.cs, and run verification."
                }), "auto_within_project_scope prompt");

                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(res, "taskId"), "taskId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(res, "taskStatus"), "completed"), "taskStatus == completed");
                ctx.Equal(JsonWire.GetArray(res, "pendingApprovals").Count, 0, "Zero pending approvals");
                ctx.Require((JsonWire.GetInt32(res, "touchedFilesCount") ?? 0) >= 1, "touchedFilesCount >= 1");
                ctx.Require((JsonWire.GetInt32(res, "totalLinesAdded") ?? 0) > 0, "totalLinesAdded > 0");
                ctx.NotEqual(ctx.ComputeFileSha256Hex(modPath), sha1, "src/AutoMod.cs updated");

                var taskObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "work-task get"), "task");
                var completedSteps = JsonWire.GetArray(taskObj, "steps")
                    .Where(static s => JsonWire.TokenEquals(JsonWire.GetString(s, "status"), "completed"))
                    .ToList();
                ctx.Require(completedSteps.Count >= 2, "At least 2 completed steps recorded");
                foreach (var st in completedSteps)
                {
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount") ?? 1, 1, "Completed step executionCount == 1");
                    ctx.NotNullOrWhiteSpace(JsonWire.GetString(st, "operationId"), "Step operationId non-empty");
                }
            }),

        new(
            "T1-F17-05",
            1,
            ["F17"],
            "work-stream returns unified chronological turns, live planBanner, collapsible activity blocks, and changesSummary while preserving Chat/Work mode state",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Stream Project\n");
                await WriteWorkspaceFileAsync(ctx, "src/StreamItem.cs", "public class StreamItem { public int Id => 1; }\n");

                var pid = await ctx.CreateProjectAsync("WorkStreamProj", ctx.WorkspaceDir);
                var promptData = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Explore workspace, delegate subagent, edit @src/StreamItem.cs, and run check."
                }), "work-prompt for stream");

                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(promptData, "threadId"), "threadId");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(promptData, "taskId"), "taskId");

                ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "switch",
                    ["thread-id"] = threadId,
                    ["project-id"] = pid,
                    ["mode"] = "work",
                    ["draft"] = "Follow-up @src/StreamItem.cs",
                    ["caret-index"] = "10",
                    ["chat-scroll-y"] = "180.5",
                    ["work-scroll-y"] = "420.25",
                    ["selected-task-id"] = taskId
                }), "save work-mode state");

                await ctx.RestartAsync();
                var stream = ctx.RequireOk(await ctx.SingleAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["thread-id"] = threadId
                }), "single work-stream after cold restart");

                ctx.Equal(JsonWire.GetString(stream, "projectId"), pid, "stream.projectId");
                ctx.Equal(JsonWire.GetString(stream, "taskId"), taskId, "stream.taskId");

                JsonWire.TryGetProp(stream, "planBanner", out var banner);
                ctx.Equal(JsonWire.GetString(banner, "taskId"), taskId, "planBanner.taskId");
                ctx.Require(JsonWire.GetArray(banner, "steps").Count >= 2, "planBanner.steps populated");

                var turns = JsonWire.GetArray(stream, "turns");
                ctx.Require(turns.Count >= 2, $"Expected >= 2 conversation turns (user + assistant), got {turns.Count}");

                var activities = JsonWire.GetArray(stream, "activities");
                ctx.Require(activities.Count >= 4, $"Expected >= 4 stream activity items, got {activities.Count}");
                var kinds = activities.Select(static a => JsonWire.NormalizeKey(JsonWire.GetString(a, "kind"))).ToHashSet(StringComparer.Ordinal);
                ctx.Require(kinds.Contains("thinking"), "Activities include thinking block");
                ctx.Require(kinds.Contains("read") || kinds.Contains("search"), "Activities include read/search block");
                ctx.Require(kinds.Contains("edit"), "Activities include edit block");
                ctx.Require(kinds.Contains("command") || kinds.Contains("subagent"), "Activities include command or subagent block");

                var editAct = activities.First(static a => JsonWire.TokenEquals(JsonWire.GetString(a, "kind"), "edit"));
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(editAct, "targetPath"), "Edit activity targetPath");
                ctx.Require((JsonWire.GetInt32(editAct, "linesAdded") ?? 0) > 0, "Edit activity linesAdded > 0");
                ctx.Require(activities.Any(static a => JsonWire.GetBool(a, "isCollapsedByDefault") == true), "Collapsible blocks default to collapsed");

                JsonWire.TryGetProp(stream, "changesSummary", out var summary);
                ctx.Require((JsonWire.GetInt32(summary, "touchedFilesCount") ?? 0) >= 1, "changesSummary.touchedFilesCount >= 1");
                ctx.Require((JsonWire.GetInt32(summary, "totalLinesAdded") ?? 0) > 0, "changesSummary.totalLinesAdded > 0");

                var modeAfter = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-mode", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["thread-id"] = threadId
                }), "work-mode get"), "modeState");
                ctx.Equal(JsonWire.GetString(modeAfter, "draft"), "Follow-up @src/StreamItem.cs", "Mode draft preserved");
            }),

        new(
            "T1-F17-06",
            1,
            ["F16", "F17", "F18"],
            "m5-continuous-approval-resume & allow_task: cold-restart work_agent_checkpoints preserves Anthropic thinking+signature and advances paused_tool_index across multi-tool rounds on 1 Primary Work Agent run with zero synthetic approval chat bubbles",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Continuous Resume E2E\nBaseline line.\n");
                var fileA = await WriteWorkspaceFileAsync(ctx, "src/ContA.cs", "public class ContA { public int V => 1; }\n");
                var fileB = await WriteWorkspaceFileAsync(ctx, "src/ContB.cs", "public class ContB { public int V => 1; }\n");
                var fileC = await WriteWorkspaceFileAsync(ctx, "src/ContC.cs", "public class ContC { public int V => 1; }\n");
                var fileD = await WriteWorkspaceFileAsync(ctx, "src/ContD.cs", "public class ContD { public int V => 1; }\n");

                var server = ctx.StartLoopbackServer();
                int round0Calls = 0;
                int round1Calls = 0;
                string? capturedRound1Body = null;

                server.ConfigureCustomResponder(req =>
                {
                    if (req.Method != "POST")
                        return null;

                    bool hasToolResults = req.Body.Contains("\"tool_result\"", StringComparison.Ordinal);
                    if (!hasToolResults)
                    {
                        Interlocked.Increment(ref round0Calls);
                        var sb = new StringBuilder();
                        void AppendSse(string evt, object payload) =>
                            sb.Append(CultureInfo.InvariantCulture, $"event: {evt}\ndata: {JsonSerializer.Serialize(payload)}\n\n");

                        AppendSse("message_start", new
                        {
                            type = "message_start",
                            message = new
                            {
                                id = "msg_cont_0",
                                type = "message",
                                role = "assistant",
                                content = Array.Empty<object>(),
                                model = "claude-sonnet-4-5",
                                stop_reason = (string?)null,
                                usage = new { input_tokens = 64, output_tokens = 0 }
                            }
                        });
                        AppendSse("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "thinking", thinking = "" } });
                        AppendSse("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "thinking_delta", thinking = "Inspecting README then updating ContA and ContB." } });
                        AppendSse("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "signature_delta", signature = "sig_e2e_anth_round0_9911" } });
                        AppendSse("content_block_stop", new { type = "content_block_stop", index = 0 });

                        (string Id, string Name, string InputJson)[] tools =
                        [
                            ("toolu_read_0", "read_file", """{"path":"README.md"}"""),
                            ("toolu_edit_1", "edit_file", """{"path":"src/ContA.cs","content":"public class ContA { public int V => 2; }\n"}"""),
                            ("toolu_edit_2", "edit_file", """{"path":"src/ContB.cs","content":"public class ContB { public int V => 2; }\n"}""")
                        ];

                        for (int i = 0; i < tools.Length; i++)
                        {
                            int blockIdx = i + 1;
                            AppendSse("content_block_start", new
                            {
                                type = "content_block_start",
                                index = blockIdx,
                                content_block = new { type = "tool_use", id = tools[i].Id, name = tools[i].Name, input = new { } }
                            });
                            AppendSse("content_block_delta", new
                            {
                                type = "content_block_delta",
                                index = blockIdx,
                                delta = new { type = "input_json_delta", partial_json = tools[i].InputJson }
                            });
                            AppendSse("content_block_stop", new { type = "content_block_stop", index = blockIdx });
                        }

                        AppendSse("message_delta", new
                        {
                            type = "message_delta",
                            delta = new { stop_reason = "tool_use" },
                            usage = new { input_tokens = 64, output_tokens = 36 }
                        });
                        AppendSse("message_stop", new { type = "message_stop" });
                        return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(sb.ToString()));
                    }

                    Interlocked.Increment(ref round1Calls);
                    capturedRound1Body = req.Body;
                    var sb2 = new StringBuilder();
                    void AppendSse2(string evt, object payload) =>
                        sb2.Append(CultureInfo.InvariantCulture, $"event: {evt}\ndata: {JsonSerializer.Serialize(payload)}\n\n");

                    AppendSse2("message_start", new
                    {
                        type = "message_start",
                        message = new
                        {
                            id = "msg_cont_1",
                            type = "message",
                            role = "assistant",
                            content = Array.Empty<object>(),
                            model = "claude-sonnet-4-5",
                            stop_reason = (string?)null,
                            usage = new { input_tokens = 80, output_tokens = 0 }
                        }
                    });
                    AppendSse2("content_block_start", new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } });
                    AppendSse2("content_block_delta", new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = "Completed multi-tool continuation on one agent run." } });
                    AppendSse2("content_block_stop", new { type = "content_block_stop", index = 0 });
                    AppendSse2("message_delta", new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { input_tokens = 80, output_tokens = 20 } });
                    AppendSse2("message_stop", new { type = "message_stop" });
                    return new LoopbackRawResponse(200, "text/event-stream; charset=utf-8", Utf8NoBom.GetBytes(sb2.ToString()));
                });

                var pid = await ctx.CreateProjectAsync("ContinuousResumeProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-anth-cont",
                    ["name"] = "Anthropic Checkpoint",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-sonnet-4-5",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-ant-cont-e2e"
                }), "save conn-anth-cont");

                // Phase 1: read_file executes automatically, then pauses at toolu_edit_1 (paused_tool_index == 1)
                var pause1 = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-anth-cont",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Read README.md and update ContA.cs and ContB.cs."
                }), "work-prompt phase 1");

                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pause1, "taskId"), "taskId");
                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pause1, "threadId"), "threadId");
                var rootRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pause1, "rootAgentRunId"), "rootAgentRunId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(pause1, "taskStatus"), "awaiting_approval"), "Paused at toolu_edit_1");
                var app1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(pause1, "pendingApprovals")[0], "id", "approvalId"), "app1Id");

                // Cold restart before resolving app1Id -> verify work_agent_checkpoints round-trip!
                await ctx.RestartAsync();

                // Verify stream while paused has ZERO synthetic "Approve ..." assistant message in turns!
                var midStream = ctx.RequireOk(await ctx.BatchAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["thread-id"] = threadId
                }), "work-stream during pause");
                foreach (var turnEl in JsonWire.GetArray(midStream, "turns"))
                {
                    if (JsonWire.TokenEquals(JsonWire.GetString(turnEl, "role"), "assistant"))
                    {
                        ctx.DoesNotContain(JsonWire.GetString(turnEl, "text") ?? "", "Approve ", "Paused assistant turn must not store synthetic pauseSummaryText");
                    }
                }

                // Resolve app1Id with allow_once -> resume -> commits ContA.cs and pauses at toolu_edit_2 (paused_tool_index == 2) WITHOUT calling Round 0 again!
                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = app1Id,
                    ["decision"] = "allow_once"
                }), "resolve app1Id allow_once");

                var pause2 = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["connection-id"] = "conn-anth-cont",
                    ["resume"] = "true"
                }), "resume 1 advances to toolu_edit_2");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(pause2, "taskStatus"), "awaiting_approval"), "Paused at toolu_edit_2");
                ctx.Equal(JsonWire.GetString(pause2, "rootAgentRunId"), rootRunId, "Same rootAgentRunId preserved across resume 1");
                ctx.Equal(round0Calls, 1, "Zero step-1 restarts (round0Calls == 1)");
                ctx.Contains(await File.ReadAllTextAsync(fileA), "V => 2", "ContA.cs committed");
                ctx.Contains(await File.ReadAllTextAsync(fileB), "V => 1", "ContB.cs still untouched before app2");

                // Cold restart #2 -> resolve app2Id -> resume -> completes Round 1!
                var app2Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(pause2, "pendingApprovals")[0], "id", "approvalId"), "app2Id");
                await ctx.RestartAsync();

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = app2Id,
                    ["decision"] = "allow_once"
                }), "resolve app2Id allow_once");

                var completed = ctx.RequireOk(await ctx.SingleAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["connection-id"] = "conn-anth-cont",
                    ["resume"] = "true"
                }), "resume 2 completes");

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(completed, "taskStatus"), "completed"), "Completed after second approval");
                ctx.Equal(JsonWire.GetString(completed, "rootAgentRunId"), rootRunId, "Exact same rootAgentRunId on completion");
                ctx.Equal(round0Calls, 1, "Round 0 still called only once");
                ctx.Equal(round1Calls, 1, "Round 1 called once with all tool results");
                ctx.Contains(capturedRound1Body, "sig_e2e_anth_round0_9911", "Anthropic cryptographic thinking signature replayed on cold resume");
                ctx.Contains(capturedRound1Body, "toolu_read_0", "Read tool_result replayed from checkpoint without re-running");
                ctx.Contains(capturedRound1Body, "toolu_edit_1", "Edit 1 tool_result replayed");
                ctx.Contains(capturedRound1Body, "toolu_edit_2", "Edit 2 tool_result replayed");
                ctx.Contains(await File.ReadAllTextAsync(fileB), "V => 2", "ContB.cs committed");

                var agentsResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "work-agents list");
                var agents = JsonWire.GetArray(agentsResp, "agents");
                ctx.Equal(agents.Count, 1, "EXACTLY 1 Primary Work Agent run (zero orphaned duplicate agent runs)");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(agents[0], "status"), "completed"), "Single agent run status == completed");
                ctx.Equal(JsonWire.GetInt64(agents[0], "inputTokens"), 144L, "Accumulated inputTokens (64 + 80 == 144)");

                var finalStream = ctx.RequireOk(await ctx.BatchAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["thread-id"] = threadId
                }), "final work-stream");
                var finalTurns = JsonWire.GetArray(finalStream, "turns");
                ctx.Equal(finalTurns.Count, 2, "Exactly 1 user prompt turn + 1 final assistant turn");
                var readActs = JsonWire.GetArray(finalStream, "activities")
                    .Count(static a => JsonWire.TokenEquals(JsonWire.GetString(a, "kind"), "read"));
                ctx.Equal(readActs, 1, "README.md read activity recorded once (never re-executed across resumes)");

                // Verify allow_task (WorkGrantScopeKind.Task) covers multiple edits in the same task without leaking to a second task!
                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-task-scope",
                    ["name"] = "OpenAI Task Scope",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-task-scope"
                }), "save conn-task-scope");

                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/ContC.cs", "public class ContC { public int V => 5; }\n"),
                    AgenticTurnStep.WriteTool("src/ContD.cs", "public class ContD { public int V => 5; }\n"),
                    AgenticTurnStep.TextReply("Both ContC and ContD updated under allow_task.")
                ]);

                var tsPause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-task-scope",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Update ContC.cs then ContD.cs."
                }), "task-scope initial pause");
                var tsTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(tsPause, "taskId"), "tsTaskId");
                var tsAppId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(tsPause, "pendingApprovals")[0], "id", "approvalId"), "tsAppId");

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = tsTaskId,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = tsAppId,
                    ["decision"] = "allow_task"
                }), "resolve with allow_task");

                var tsDone = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = tsTaskId,
                    ["connection-id"] = "conn-task-scope",
                    ["resume"] = "true"
                }), "resume after allow_task");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(tsDone, "taskStatus"), "completed"), "Second edit auto-allowed in same task via allow_task");
                ctx.Contains(await File.ReadAllTextAsync(fileC), "V => 5", "ContC updated");
                ctx.Contains(await File.ReadAllTextAsync(fileD), "V => 5", "ContD updated without second approval");
            }),

        // -------------------- F18 (5 tests) --------------------
        new(
            "T1-F18-01",
            1,
            ["F18"],
            "work-agents delegate, list, and inspect persist parent/child subagent runs in work_agent_runs across cold restart",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "src/Module.cs", "public class Module { public int Value => 42; }\n");
                var pid = await ctx.CreateProjectAsync("SubagentPersistProj", ctx.WorkspaceDir);

                var rootRun = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Inspect @src/Module.cs."
                }), "root work-prompt");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(rootRun, "taskId"), "taskId");
                var rootAgentId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(rootRun, "rootAgentRunId"), "rootAgentRunId");

                var delegated = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "delegate",
                    ["parent-agent-run-id"] = rootAgentId,
                    ["role"] = "Security Reviewer",
                    ["objective"] = "Audit @src/Module.cs for boundary safety"
                }), "delegate Security Reviewer");
                var childId = ExtractDelegatedAgentId(ctx, delegated, "delegated childId");

                await ctx.RestartAsync();

                var listed = ctx.RequireOk(await ctx.SingleAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "work-agents list after restart");
                var agents = JsonWire.GetArray(listed, "agents");
                var childObj = agents.FirstOrDefault(a => JsonWire.GetString(a, "id", "agentRunId") == childId);
                ctx.Require(childObj.ValueKind == JsonValueKind.Object, "Delegated child found in work-agents list");
                ctx.Equal(JsonWire.GetString(childObj, "parentAgentRunId"), rootAgentId, "child.parentAgentRunId == rootAgentId");
                ctx.Equal(JsonWire.GetString(childObj, "roleName", "role"), "Security Reviewer", "child roleName preserved");
                ctx.Contains(JsonWire.GetString(childObj, "objective"), "Audit @src/Module.cs", "child objective preserved");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(childObj, "status"), "completed"), "child status == completed");

                var rootObj = agents.FirstOrDefault(a => JsonWire.GetString(a, "id", "agentRunId") == rootAgentId);
                ctx.Require(rootObj.ValueKind == JsonValueKind.Object, "Root agent found in work-agents list");
                var rootChildren = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(rootObj, "childrenIds"), "id");
                ctx.Require(rootChildren.Contains(childId, StringComparer.Ordinal), "root.childrenIds contains childId");

                var inspected = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "inspect",
                    ["agent-run-id"] = childId
                }), "work-agents inspect child");
                var insItem = JsonWire.GetArray(inspected, "agents").FirstOrDefault();
                if (insItem.ValueKind == JsonValueKind.Undefined)
                {
                    insItem = JsonWire.UnwrapObject(inspected, "agent", "agentRun");
                }
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(insItem, "reasoningTrace"), "reasoningTrace populated");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(insItem, "toolOutputSummary"), "toolOutputSummary populated");
            }),

        new(
            "T1-F18-02",
            1,
            ["F18"],
            "Multi-level nested subagent hierarchy (Root -> Coordinator -> Leaf Specialist) populates parentAgentRunId and childrenIds accurately",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Nested Hierarchy\n");
                var pid = await ctx.CreateProjectAsync("NestedAgentsProj", ctx.WorkspaceDir);

                var prompt = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Read README.md."
                }), "root prompt");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prompt, "taskId"), "taskId");
                var rootId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prompt, "rootAgentRunId"), "rootId");

                var coordResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "delegate",
                    ["parent-agent-run-id"] = rootId,
                    ["role"] = "Subsystem Coordinator",
                    ["objective"] = "Coordinate README analysis"
                }), "delegate coordinator");
                var coordId = ExtractDelegatedAgentId(ctx, coordResp, "coordId");

                var leafResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "delegate",
                    ["parent-agent-run-id"] = coordId,
                    ["role"] = "Leaf Specialist",
                    ["objective"] = "Verify markdown headings in README.md"
                }), "delegate leaf");
                var leafId = ExtractDelegatedAgentId(ctx, leafResp, "leafId");

                var listResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "list hierarchy");
                var agents = JsonWire.GetArray(listResp, "agents");

                var root = agents.First(a => JsonWire.GetString(a, "id", "agentRunId") == rootId);
                var coord = agents.First(a => JsonWire.GetString(a, "id", "agentRunId") == coordId);
                var leaf = agents.First(a => JsonWire.GetString(a, "id", "agentRunId") == leafId);

                ctx.Require(string.IsNullOrEmpty(JsonWire.GetString(root, "parentAgentRunId")), "root.parentAgentRunId is null/empty");
                ctx.Require(JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(root, "childrenIds"), "id").Contains(coordId, StringComparer.Ordinal), "root.childrenIds contains coordId");
                ctx.Equal(JsonWire.GetString(coord, "parentAgentRunId"), rootId, "coord.parentAgentRunId == rootId");
                ctx.Require(JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(coord, "childrenIds"), "id").Contains(leafId, StringComparer.Ordinal), "coord.childrenIds contains leafId");
                ctx.Equal(JsonWire.GetString(leaf, "parentAgentRunId"), coordId, "leaf.parentAgentRunId == coordId");
            }),

        new(
            "T1-F18-03",
            1,
            ["F18"],
            "Delegated subagent records provider/model identity, reasoning trace, tool output summary, and exact input/output/total token telemetry",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Token Telemetry Check\nLine two.\n");
                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("SubagentTokensProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-sub-openai",
                    ["name"] = "Subagent OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-sub-telemetry"
                }), "save conn-sub-openai");

                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("README.md", thinking: "Reading README to summarize telemetry.", inTok: 45, outTok: 15),
                    AgenticTurnStep.TextReply("Telemetry subagent check passed.", thinking: "Synthesizing findings.", inTok: 55, outTok: 25)
                ]);

                var delResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "delegate",
                    ["connection-id"] = "conn-sub-openai",
                    ["model"] = "gpt-4.1",
                    ["role"] = "Telemetry Verifier",
                    ["objective"] = "Read README.md and report summary"
                }), "delegate loopback subagent");
                var agentId = ExtractDelegatedAgentId(ctx, delResp, "agentId");
                var agent = await WaitForAgentTerminalStatusAsync(ctx, pid, agentId, TimeSpan.FromSeconds(5));

                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(agent, "provider"), "openai"), "provider == openai");
                ctx.Equal(JsonWire.GetString(agent, "model"), "gpt-4.1", "model == gpt-4.1");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(agent, "status"), "completed"), "status == completed");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(agent, "reasoningTrace"), "reasoningTrace populated");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(agent, "toolOutputSummary"), "toolOutputSummary populated");

                var inTok = JsonWire.GetInt64(agent, "inputTokens") ?? 0;
                var outTok = JsonWire.GetInt64(agent, "outputTokens") ?? 0;
                var totalTok = JsonWire.GetInt64(agent, "totalTokens") ?? 0;
                ctx.Require(inTok >= 45, $"Expected inputTokens >= 45, got {inTok}");
                ctx.Require(outTok >= 15, $"Expected outputTokens >= 15, got {outTok}");
                ctx.Equal(totalTok, inTok + outTok, "totalTokens == inputTokens + outputTokens");
            }),

        new(
            "T1-F18-04",
            1,
            ["F18"],
            "Independent per-agent stop cancels slow Child A without aborting Sibling Child B or corrupting workspace state",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Per-Agent Stop\n");
                var pid = await ctx.CreateProjectAsync("IndependentStopProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Parallel Subagents"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var childAResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "delegate",
                    ["role"] = "Slow Explorer A",
                    ["objective"] = "Long background analysis",
                    ["simulate-duration-ms"] = "5000",
                    ["wait"] = "false",
                    ["async"] = "true"
                }, timeoutOverride: TimeSpan.FromSeconds(25)), "start slow Child A");
                var childAId = ExtractDelegatedAgentId(ctx, childAResp, "childAId");

                var childBResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "delegate",
                    ["role"] = "Fast Verifier B",
                    ["objective"] = "Quick README check"
                }), "delegate fast Child B");
                var childBId = ExtractDelegatedAgentId(ctx, childBResp, "childBId");

                var stopResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "stop",
                    ["agent-run-id"] = childAId
                }), "stop Child A");
                ctx.Equal(JsonWire.GetString(stopResp, "agentRunId"), childAId, "stop agentRunId == childAId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(stopResp, "status"), "stopped"), "stop status == stopped");

                var finalB = await WaitForAgentTerminalStatusAsync(ctx, pid, childBId, TimeSpan.FromSeconds(5));
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(finalB, "status"), "completed"), "Sibling Child B completed cleanly");

                var allAgents = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "list agents"), "agents");
                var gotA = allAgents.First(a => JsonWire.GetString(a, "id", "agentRunId") == childAId);
                var gotB = allAgents.First(a => JsonWire.GetString(a, "id", "agentRunId") == childBId);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(gotA, "status"), "stopped"), "Child A remains stopped");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(gotB, "status"), "completed"), "Child B remains completed");
            }),

        new(
            "T1-F18-05",
            1,
            ["F18"],
            "Stopping a parent subagent cascades cancellation to active child/grandchild runs and reports stoppedDescendantIds",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Cascade Stop\n");
                var pid = await ctx.CreateProjectAsync("CascadeStopProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Cascade Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var parentResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "delegate",
                    ["role"] = "Parent Orchestrator",
                    ["objective"] = "Long parent run",
                    ["simulate-duration-ms"] = "5000",
                    ["wait"] = "false",
                    ["async"] = "true"
                }, timeoutOverride: TimeSpan.FromSeconds(25)), "start parent");
                var parentId = ExtractDelegatedAgentId(ctx, parentResp, "parentId");

                var childResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "delegate",
                    ["parent-agent-run-id"] = parentId,
                    ["role"] = "Active Descendant",
                    ["objective"] = "Long descendant run",
                    ["simulate-duration-ms"] = "5000",
                    ["wait"] = "false",
                    ["async"] = "true"
                }, timeoutOverride: TimeSpan.FromSeconds(25)), "start descendant");
                var childId = ExtractDelegatedAgentId(ctx, childResp, "childId");

                var stopData = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "stop",
                    ["agent-run-id"] = parentId
                }), "stop parent");

                ctx.Equal(JsonWire.GetString(stopData, "agentRunId"), parentId, "agentRunId == parentId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(stopData, "status"), "stopped"), "parent status == stopped");
                var stoppedKids = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(stopData, "stoppedDescendantIds"), "id");
                ctx.Require(stoppedKids.Contains(childId, StringComparer.Ordinal), "stoppedDescendantIds contains childId");

                var listed = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "list after cascade stop"), "agents");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(listed.First(a => JsonWire.GetString(a, "id", "agentRunId") == parentId), "status"), "stopped"), "Parent stopped in DB");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(listed.First(a => JsonWire.GetString(a, "id", "agentRunId") == childId), "status"), "stopped"), "Descendant stopped in DB");
            }),

        // -------------------- F19 (5 tests) --------------------
        new(
            "T1-F19-01",
            1,
            ["F19"],
            "work-tree --action tree reports hierarchical folders/files, --filter and --max-depth bounds, live wasRead indicator, and changeState +/- badges",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Tree Project\n");
                await WriteWorkspaceFileAsync(ctx, "src/ReadOnly.cs", "public class ReadOnly {}\n");
                await WriteWorkspaceFileAsync(ctx, "src/Edited.cs", "public class Edited\n{\n    public int V => 1;\n}\n");
                await WriteWorkspaceFileAsync(ctx, "src/Deep/Nested/Leaf.cs", "public class Leaf {}\n");

                var pid = await ctx.CreateProjectAsync("TreeBadgesProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Tree Inspection"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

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

                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["path"] = "src/ReadOnly.cs"
                }), "read src/ReadOnly.cs");

                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["path"] = "src/StagedNew.cs",
                    ["content"] = "public class StagedNew\n{\n    public int Added => 1;\n}\n"
                }), "stage src/StagedNew.cs");

                var stagedEdit = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["path"] = "src/Edited.cs",
                    ["content"] = "public class Edited\n{\n    public int V => 2;\n    public string Extra => \"ok\";\n}\n"
                }), "stage src/Edited.cs"), "stagedChange");
                var stagedEditId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stagedEdit, "id", "stagedChangeId"), "stagedEditId");

                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = stagedEditId
                }), "commit src/Edited.cs");

                var treeData = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "tree"
                }), "work-tree full");
                ctx.EqualPath(JsonWire.GetString(treeData, "rootPath"), ctx.WorkspaceDir, "work-tree rootPath");

                var nodes = JsonWire.GetArray(treeData, "nodes");
                var readNode = FindTreeNode(nodes, "src/ReadOnly.cs");
                ctx.Require(readNode is not null, "src/ReadOnly.cs present in tree");
                ctx.Equal(JsonWire.GetBool(readNode!.Value, "wasRead"), true, "src/ReadOnly.cs wasRead == true");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(readNode.Value, "changeState"), "none"), "src/ReadOnly.cs changeState == none");

                var stagedNode = FindTreeNode(nodes, "src/StagedNew.cs");
                ctx.Require(stagedNode is not null, "src/StagedNew.cs present in tree");
                var stagedState = JsonWire.GetString(stagedNode!.Value, "changeState");
                ctx.Require(
                    JsonWire.TokenEquals(stagedState, "staged") || JsonWire.TokenEquals(stagedState, "added"),
                    $"Expected staged/added changeState on StagedNew.cs, got '{stagedState}'");
                ctx.Require((JsonWire.GetInt32(stagedNode.Value, "linesAdded") ?? 0) > 0, "StagedNew.cs linesAdded > 0");

                var editedNode = FindTreeNode(nodes, "src/Edited.cs");
                ctx.Require(editedNode is not null, "src/Edited.cs present in tree");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(editedNode!.Value, "changeState"), "modified"), "src/Edited.cs changeState == modified");
                ctx.Require((JsonWire.GetInt32(editedNode.Value, "linesAdded") ?? 0) > 0, "src/Edited.cs linesAdded > 0");

                var filtered = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "tree",
                    ["filter"] = "Edited"
                }), "work-tree filter Edited");
                var filteredNodes = JsonWire.GetArray(filtered, "nodes");
                ctx.Require(FindTreeNode(filteredNodes, "src/Edited.cs") is not null, "Filtered tree retains src/Edited.cs");
                ctx.Require(FindTreeNode(filteredNodes, "README.md") is null, "Filtered tree excludes non-matching README.md");

                var shallow = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "tree",
                    ["max-depth"] = "1"
                }), "work-tree max-depth 1");
                ctx.Require(FindTreeNode(JsonWire.GetArray(shallow, "nodes"), "src/Deep/Nested/Leaf.cs") is null, "max-depth=1 omits depth-3 Leaf.cs");
            }),

        new(
            "T1-F19-02",
            1,
            ["F19"],
            "work-tree preview inspects UTF-8 text and PNG image files, and work-tree mention inserts @relative/path at composer caret",
            async ctx =>
            {
                const string guideContent = "# Developer Guide\nUse @-mentions to ground files.\n";
                var guidePath = await WriteWorkspaceFileAsync(ctx, "docs/guide.md", guideContent);
                var iconPath = Path.Combine(ctx.WorkspaceDir, "assets", "icon.png");
                Directory.CreateDirectory(Path.GetDirectoryName(iconPath)!);
                File.WriteAllBytes(iconPath, BinaryFixtures.Png1x1);

                var pid = await ctx.CreateProjectAsync("TreePreviewMentionProj", ctx.WorkspaceDir);

                var textPrev = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "preview",
                    ["relative-path"] = "docs/guide.md"
                }), "preview docs/guide.md");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(textPrev, "previewKind"), "text"), "previewKind == text");
                ctx.Contains(JsonWire.GetString(textPrev, "textPreview"), "Developer Guide", "textPreview contains guide body");
                ctx.Equal(JsonWire.GetString(textPrev, "sha256"), ctx.ComputeFileSha256Hex(guidePath), "guide sha256 exact");
                ctx.Equal(JsonWire.GetBool(textPrev, "isTruncated"), false, "isTruncated == false");

                var imgPrev = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "preview",
                    ["relative-path"] = "assets/icon.png"
                }), "preview assets/icon.png");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(imgPrev, "previewKind"), "image"), "previewKind == image");
                ctx.Equal(JsonWire.GetString(imgPrev, "sha256"), ctx.ComputeFileSha256Hex(iconPath), "icon.png sha256 exact");
                ctx.Equal(JsonWire.GetInt64(imgPrev, "byteLength"), (long)BinaryFixtures.Png1x1.Length, "icon.png byteLength");

                const string draftBefore = "Please review  carefully";
                var mention = ctx.RequireOk(await ctx.SingleAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "mention",
                    ["relative-path"] = "docs/guide.md",
                    ["draft"] = draftBefore,
                    ["caret"] = "14"
                }), "work-tree mention");

                var token = ctx.NotNullOrWhiteSpace(JsonWire.GetString(mention, "mentionToken"), "mentionToken");
                ctx.Contains(token, "@docs/guide.md", "mentionToken uses @docs/guide.md");
                var updatedDraft = ctx.NotNullOrWhiteSpace(JsonWire.GetString(mention, "updatedDraft"), "updatedDraft");
                ctx.Contains(updatedDraft, "@docs/guide.md", "updatedDraft contains @docs/guide.md");
                var newCaret = JsonWire.GetInt32(mention, "newCaretIndex") ?? 0;
                ctx.Require(newCaret >= 14 + "@docs/guide.md".Length, $"newCaretIndex ({newCaret}) advanced past inserted mention");
            }),

        new(
            "T1-F19-03",
            1,
            ["F19"],
            "work-changes list, apply, revert, apply-all, and revert-all compute exact +/- line stats and cleanly remove added files on revert",
            async ctx =>
            {
                const string appV1 = "line1\nline2\nline3\n";
                const string appV2 = "line1\nline2_modified\nline3\nline4_added\n";
                const string addedV1 = "alpha\nbeta\ngamma\n";

                var appPath = await WriteWorkspaceFileAsync(ctx, "src/App.cs", appV1);
                var addedPath = Path.Combine(ctx.WorkspaceDir, "src", "Added.cs");
                var pid = await ctx.CreateProjectAsync("WorkChangesProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant write");

                var stApp = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/App.cs",
                    ["content"] = appV2
                }), "stage App.cs"), "stagedChange");
                var appChangeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stApp, "id", "stagedChangeId"), "appChangeId");

                var stAdded = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/Added.cs",
                    ["content"] = addedV1
                }), "stage Added.cs"), "stagedChange");
                var addedChangeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stAdded, "id", "stagedChangeId"), "addedChangeId");

                var listed = ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "list"
                }), "work-changes list");
                ctx.Equal(JsonWire.GetInt32(listed, "touchedFilesCount"), 2, "touchedFilesCount == 2");
                ctx.Equal(JsonWire.GetInt32(listed, "totalLinesAdded"), 5, "totalLinesAdded == 2 + 3 == 5");
                ctx.Equal(JsonWire.GetInt32(listed, "totalLinesRemoved"), 1, "totalLinesRemoved == 1");

                ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "apply",
                    ["change-id"] = appChangeId
                }), "apply App.cs");
                ctx.Equal(await File.ReadAllTextAsync(appPath), appV2, "App.cs applied to disk");
                ctx.Require(!File.Exists(addedPath), "Added.cs still staged before apply-all");

                var appliedAll = ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "apply-all"
                }), "apply-all");
                ctx.Require(File.Exists(addedPath), "Added.cs created by apply-all");
                ctx.Equal(await File.ReadAllTextAsync(addedPath), addedV1, "Added.cs content matches");
                foreach (var ch in JsonWire.GetArray(appliedAll, "changes"))
                {
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(ch, "status"), "committed"), "All changes committed");
                }

                ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "revert",
                    ["change-id"] = addedChangeId
                }), "revert Added.cs");
                ctx.Require(!File.Exists(addedPath), "Reverting newly created Added.cs removes file from disk");

                ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "revert-all"
                }), "revert-all");
                ctx.Equal(await File.ReadAllTextAsync(appPath), appV1, "revert-all restores exact App.cs v1 bytes");
            }),

        new(
            "T1-F19-04",
            1,
            ["F19"],
            "work-revision-diff compares rev:1, rev:2, rev:3, disk, and staged in unified and side_by_side layouts across cold restart via snapshot blobs",
            async ctx =>
            {
                const string v1 = "public static class Calc\n{\n    public static int Add(int a, int b) => a + b;\n}\n";
                const string v2 = "public static class Calc\n{\n    public static int Add(int a, int b) => checked(a + b);\n}\n";
                const string v3 = "public static class Calc\n{\n    public static int Add(int a, int b) => checked(a + b);\n    public static int Sub(int a, int b) => checked(a - b);\n}\n";
                const string v4Staged = "public static class Calc\n{\n    // staged v4\n    public static int Add(int a, int b) => checked(a + b);\n    public static int Sub(int a, int b) => checked(a - b);\n}\n";

                await WriteWorkspaceFileAsync(ctx, "src/Calc.cs", v1);
                var shaV1 = BinaryFixtures.ComputeSha256Hex(Utf8NoBom.GetBytes(v1));
                var shaV2 = BinaryFixtures.ComputeSha256Hex(Utf8NoBom.GetBytes(v2));
                var shaV3 = BinaryFixtures.ComputeSha256Hex(Utf8NoBom.GetBytes(v3));

                var pid = await ctx.CreateProjectAsync("RevDiffHistoryProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant write");

                var s2 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/Calc.cs",
                    ["content"] = v2
                }), "stage v2"), "stagedChange");
                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = JsonWire.GetString(s2, "id", "stagedChangeId")
                }), "commit v2");

                var s3 = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/Calc.cs",
                    ["content"] = v3
                }), "stage v3"), "stagedChange");
                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = JsonWire.GetString(s3, "id", "stagedChangeId")
                }), "commit v3");

                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/Calc.cs",
                    ["content"] = v4Staged
                }), "stage v4");

                await ctx.RestartAsync();

                var revDir = Path.Combine(ctx.ProfileDir, "work-revisions");
                ctx.Require(Directory.Exists(revDir), "work-revisions snapshot blob directory created");
                ctx.Require(Directory.GetFiles(revDir, "*.blob", SearchOption.AllDirectories).Length >= 3, "At least 3 snapshot blobs persisted");

                var revList = ctx.RequireOk(await ctx.SingleAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Calc.cs",
                    ["action"] = "revisions"
                }), "list revisions after restart");
                var revisions = JsonWire.GetArray(revList, "revisions");
                ctx.Require(revisions.Count >= 3, $"Expected >= 3 recorded revisions, got {revisions.Count}");
                ctx.Require(revisions.All(static r => JsonWire.GetBool(r, "hasSnapshot") == true), "All recorded revisions report hasSnapshot == true");

                var diff12Unified = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Calc.cs",
                    ["action"] = "diff",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2",
                    ["layout"] = "unified"
                }), "diff rev:1 vs rev:2 unified");
                ctx.Equal(JsonWire.GetString(diff12Unified, "leftSha256"), shaV1, "rev:1 sha256 preserved after v3 overwrite");
                ctx.Equal(JsonWire.GetString(diff12Unified, "rightSha256"), shaV2, "rev:2 sha256 preserved after v3 overwrite");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(diff12Unified, "layout"), "unified"), "layout == unified");
                var unifiedText = ctx.NotNullOrWhiteSpace(JsonWire.GetString(diff12Unified, "unifiedDiffText"), "unifiedDiffText non-empty");
                ctx.Contains(unifiedText, "-    public static int Add(int a, int b) => a + b;", "Unified diff contains removed v1 line");
                ctx.Contains(unifiedText, "+    public static int Add(int a, int b) => checked(a + b);", "Unified diff contains added v2 line");

                var diff2DiskSbs = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Calc.cs",
                    ["action"] = "diff",
                    ["left"] = "rev:2",
                    ["right"] = "disk",
                    ["layout"] = "side_by_side"
                }), "diff rev:2 vs disk side_by_side");
                ctx.Equal(JsonWire.GetString(diff2DiskSbs, "rightSha256"), shaV3, "disk sha256 == v3");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(diff2DiskSbs, "layout"), "side_by_side"), "layout == side_by_side");
                var sbsRows = JsonWire.GetArray(diff2DiskSbs, "sideBySideRows");
                ctx.Require(sbsRows.Count >= 4, "sideBySideRows populated");
                ctx.Require(sbsRows.Any(static r => JsonWire.TokenEquals(JsonWire.GetString(r, "kind"), "unchanged")), "sideBySideRows contains unchanged lines");
                ctx.Require(sbsRows.Any(static r => JsonWire.TokenEquals(JsonWire.GetString(r, "kind"), "added") || JsonWire.TokenEquals(JsonWire.GetString(r, "kind"), "modified")), "sideBySideRows contains added/modified line");

                var diffBaseStaged = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Calc.cs",
                    ["action"] = "diff",
                    ["left"] = "baseline",
                    ["right"] = "staged",
                    ["layout"] = "unified"
                }), "diff baseline vs staged");
                ctx.Contains(JsonWire.GetString(diffBaseStaged, "unifiedDiffText"), "staged v4", "baseline vs staged includes v4 staged comment");
            }),

        new(
            "T1-F19-05",
            1,
            ["F19"],
            "work-revision-diff and work-changes adapt presentationKind and projectKind between coding repositories and document prose workspaces",
            async ctx =>
            {
                var codingRoot = ctx.CreateSubdirectory("coding-workspace");
                await File.WriteAllTextAsync(Path.Combine(codingRoot, "App.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>\n", Utf8NoBom);
                Directory.CreateDirectory(Path.Combine(codingRoot, "src"));
                await File.WriteAllTextAsync(Path.Combine(codingRoot, "src", "Program.cs"), "Console.WriteLine(\"v1\");\n", Utf8NoBom);

                var docRoot = ctx.CreateSubdirectory("document-workspace");
                await File.WriteAllTextAsync(Path.Combine(docRoot, "outline.md"), "# Book Outline\n", Utf8NoBom);
                Directory.CreateDirectory(Path.Combine(docRoot, "chapters"));
                await File.WriteAllTextAsync(
                    Path.Combine(docRoot, "chapters", "intro.md"),
                    "# Chapter One\n\nThe morning mist settled quietly across the valley.\n",
                    Utf8NoBom);

                var codePid = await ctx.CreateProjectAsync("CodingWorkspace", codingRoot);
                var docPid = await ctx.CreateProjectAsync("DocumentWorkspace", docRoot);

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = codePid, ["capability"] = "write", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant codePid");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = docPid, ["capability"] = "write", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant docPid");

                var stCode = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = codePid,
                    ["path"] = "src/Program.cs",
                    ["content"] = "Console.WriteLine(\"v2 refactor\");\n"
                }), "stage Program.cs"), "stagedChange");
                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = JsonWire.GetString(stCode, "id", "stagedChangeId")
                }), "commit Program.cs");

                var stDoc = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = docPid,
                    ["path"] = "chapters/intro.md",
                    ["content"] = "# Chapter One\n\nThe golden sunrise illuminated the valley ridge and warmed the stone bridge.\n"
                }), "stage intro.md"), "stagedChange");
                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = JsonWire.GetString(stDoc, "id", "stagedChangeId")
                }), "commit intro.md");

                var codeChanges = ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = codePid, ["action"] = "list"
                }), "code work-changes");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(codeChanges, "projectKind"), "coding"), "Coding workspace projectKind == coding");

                var docChanges = ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = docPid, ["action"] = "list"
                }), "doc work-changes");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(docChanges, "projectKind"), "document"), "Document workspace projectKind == document");

                var codeDiff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = codePid,
                    ["relative-path"] = "src/Program.cs",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2",
                    ["presentation"] = "auto"
                }), "auto code diff");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(codeDiff, "presentationKind"), "coding"), "src/Program.cs presentationKind == coding");

                var docDiff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = docPid,
                    ["relative-path"] = "chapters/intro.md",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2",
                    ["presentation"] = "auto"
                }), "auto doc diff");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(docDiff, "presentationKind"), "document"), "chapters/intro.md presentationKind == document");
                var readable = ctx.NotNullOrWhiteSpace(JsonWire.GetString(docDiff, "documentReadableDiffText"), "documentReadableDiffText populated");
                ctx.Contains(readable, "golden sunrise", "documentReadableDiffText highlights prose revision");
            }),

        // -------------------- F20 (5 tests) --------------------
        new(
            "T1-F20-01",
            1,
            ["F20"],
            "work-terminal status reports bounded stdoutText, stderrText, pid, exitCode == 0, and outputTruncated == false",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("TerminalStatusProj", ctx.WorkspaceDir);
                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Terminal Check"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant command");

                var prev = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["executable"] = ctx.MockWorkerExe,
                    ["expected-effects"] = "Run bounded E2E mock worker check",
                    ["args-json"] = JsonSerializer.Serialize(new[]
                    {
                        "--mock-worker",
                        "--echo", "TerminalStdoutOk_101",
                        "--stderr", "TerminalStderrWarn_202",
                        "--exit-code", "0"
                    })
                }), "preview mock-worker");
                var cmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId"), "cmdId");

                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmdId
                }), "run mock-worker");

                var term = ctx.RequireOk(await ctx.SingleAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "status"
                }), "work-terminal status");

                var commands = JsonWire.GetArray(term, "commands");
                var entry = commands.FirstOrDefault(c => JsonWire.GetString(c, "commandRunId", "id") == cmdId);
                ctx.Require(entry.ValueKind == JsonValueKind.Object, "Command run found in work-terminal status");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(entry, "status"), "completed"), "status == completed");
                ctx.Equal(JsonWire.GetInt32(entry, "exitCode"), 0, "exitCode == 0");
                ctx.Contains(JsonWire.GetString(entry, "stdoutText", "stdout"), "TerminalStdoutOk_101", "stdoutText captured");
                ctx.Contains(JsonWire.GetString(entry, "stderrText", "stderr"), "TerminalStderrWarn_202", "stderrText captured");
                ctx.Equal(JsonWire.GetBool(entry, "outputTruncated") ?? false, false, "outputTruncated == false");
                ctx.Equal(JsonWire.GetInt32(term, "pendingApprovalsCount") ?? 0, 0, "pendingApprovalsCount == 0");
            }),

        new(
            "T1-F20-02",
            1,
            ["F20"],
            "work-terminal stop terminates active Windows child and grandchild process tree and records status == stopped",
            async ctx =>
            {
                var pidDir = ctx.CreateSubdirectory("pids-f20-02");
                var parentPidFile = Path.Combine(pidDir, "parent.pid");
                var childPidFile = Path.Combine(pidDir, "child.pid");
                var parentPid = 0;
                var childPid = 0;

                try
                {
                    var pid = await ctx.CreateProjectAsync("TerminalStopTreeProj", ctx.WorkspaceDir);
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record",
                        ["project-id"] = pid,
                        ["capability"] = "command",
                        ["scope-kind"] = "project_scope",
                        ["decision"] = "allow"
                    }), "grant command");

                    var prev = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "preview",
                        ["project-id"] = pid,
                        ["executable"] = ctx.MockWorkerExe,
                        ["expected-effects"] = "Run bounded E2E mock worker check",
                        ["timeout-ms"] = "30000",
                        ["args-json"] = JsonSerializer.Serialize(new[]
                        {
                            "--mock-worker",
                            "--pid-file", parentPidFile,
                            "--spawn-child", childPidFile,
                            "--sleep-ms", "30000"
                        })
                    }), "preview process tree");
                    var cmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId"), "cmdId");

                    ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = cmdId
                    }), "start process tree");

                    parentPid = await ctx.WaitForPidFileAsync(parentPidFile, TimeSpan.FromSeconds(5));
                    childPid = await ctx.WaitForPidFileAsync(childPidFile, TimeSpan.FromSeconds(5));
                    ctx.Require(TestContext.IsProcessAlive(parentPid), "Parent worker process is running");
                    ctx.Require(TestContext.IsProcessAlive(childPid), "Grandchild worker process is running");

                    var runningStatus = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "status"
                    }), "work-terminal status while running");
                    var runEntry = JsonWire.GetArray(runningStatus, "commands").First(c => JsonWire.GetString(c, "commandRunId", "id") == cmdId);
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(runEntry, "status"), "running"), "work-terminal shows status == running");

                    ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "stop",
                        ["command-run-id"] = cmdId
                    }), "work-terminal stop");

                    await ctx.AssertProcessExitedAsync(parentPid, TimeSpan.FromSeconds(4), "Parent worker terminated by work-terminal stop");
                    await ctx.AssertProcessExitedAsync(childPid, TimeSpan.FromSeconds(4), "Grandchild worker terminated by entireProcessTree stop");

                    var afterStop = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "status"
                    }), "work-terminal status after stop");
                    var stoppedEntry = JsonWire.GetArray(afterStop, "commands").First(c => JsonWire.GetString(c, "commandRunId", "id") == cmdId);
                    ctx.Require(
                        JsonWire.TokenEquals(JsonWire.GetString(stoppedEntry, "status"), "stopped") ||
                        JsonWire.TokenEquals(JsonWire.GetString(stoppedEntry, "status"), "cancelled"),
                        "Command status == stopped");
                }
                finally
                {
                    TestContext.TryKillProcessById(parentPid);
                    TestContext.TryKillProcessById(childPid);
                }
            }),

        new(
            "T1-F20-03",
            1,
            ["F20"],
            "work-terminal attention lists pending approvals and resolve-approval resolves with allow_project and creates grantId",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "src/AttentionTarget.cs", "class AttentionTarget {}\n");
                var pid = await ctx.CreateProjectAsync("TerminalAttentionProj", ctx.WorkspaceDir);

                var paused = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Update @src/AttentionTarget.cs."
                }), "pause for approval");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(paused, "taskId"), "taskId");

                var attn = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "attention"
                }), "work-terminal attention");
                var countBefore = JsonWire.GetInt32(attn, "pendingApprovalsCount") ?? 0;
                ctx.Require(countBefore >= 1, $"Expected pendingApprovalsCount >= 1, got {countBefore}");
                var pendingArr = JsonWire.GetArray(attn, "pendingApprovals");
                ctx.Require(pendingArr.Count >= 1, "pendingApprovals array populated");
                var approvalId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pendingArr[0], "id", "approvalId"), "approvalId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(pendingArr[0], "status"), "pending"), "approval status == pending");

                var resolved = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = approvalId,
                    ["decision"] = "allow_project"
                }), "resolve-approval allow_project");
                ctx.Equal(JsonWire.GetString(resolved, "approvalId"), approvalId, "resolved approvalId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(resolved, "decision"), "allow_project"), "decision == allow_project");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(resolved, "status"), "resolved") || JsonWire.TokenEquals(JsonWire.GetString(resolved, "status"), "approved"), "resolved status");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(resolved, "grantId"), "grantId created on allow_project");

                var attnAfter = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "attention"
                }), "attention after resolve");
                var countAfter = JsonWire.GetInt32(attnAfter, "pendingApprovalsCount") ?? 0;
                ctx.Require(countAfter < countBefore, $"pendingApprovalsCount decremented ({countBefore} -> {countAfter})");
            }),

        new(
            "T1-F20-04",
            1,
            ["F20"],
            "m5-agent-accept single natural-language prompt automatically explores project, delegates subagent, edits with +/- stats, runs check, and diffs revisions",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>\n");
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Engine Workspace\n");
                var enginePath = await WriteWorkspaceFileAsync(ctx, "src/Engine.cs", "namespace EngineApp;\npublic sealed class Engine\n{\n    public string Status => \"init\";\n}\n");
                var shaBefore = ctx.ComputeFileSha256Hex(enginePath);

                var pid = await ctx.CreateProjectAsync("AcceptSinglePromptProj", ctx.WorkspaceDir);
                var promptRes = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Explore the project, delegate a subagent architecture check, update @src/Engine.cs with improved diagnostics, and run verification."
                }), "single m5-agent-accept prompt");

                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(promptRes, "taskId"), "taskId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(promptRes, "taskStatus"), "completed"), "taskStatus == completed");
                ctx.NotEqual(ctx.ComputeFileSha256Hex(enginePath), shaBefore, "src/Engine.cs modified");

                var tree = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "tree"
                }), "work-tree");
                var flatNodes = FlattenTreeNodes(JsonWire.GetArray(tree, "nodes"));
                ctx.Require(flatNodes.Any(static n => JsonWire.GetBool(n, "wasRead") == true), "Tree marks explored file(s) wasRead == true");
                ctx.Require(flatNodes.Any(static n => JsonWire.TokenEquals(JsonWire.GetString(n, "changeState"), "modified") || JsonWire.TokenEquals(JsonWire.GetString(n, "changeState"), "added")), "Tree shows modified/added badge");

                var agents = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "work-agents list"), "agents");
                ctx.Require(agents.Any(static a => !string.IsNullOrEmpty(JsonWire.GetString(a, "parentAgentRunId"))), "At least 1 child subagent delegated");

                var changes = ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "work-changes list");
                ctx.Require((JsonWire.GetInt32(changes, "touchedFilesCount") ?? 0) >= 1, "touchedFilesCount >= 1");
                ctx.Require((JsonWire.GetInt32(changes, "totalLinesAdded") ?? 0) > 0, "totalLinesAdded > 0");

                var terminal = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "status"
                }), "work-terminal status");
                var cmds = JsonWire.GetArray(terminal, "commands");
                ctx.Require(cmds.Count >= 1, "Verification command executed");
                ctx.Require(cmds.Any(static c => (JsonWire.GetInt32(c, "exitCode") ?? -1) == 0), "Verification command exited 0");

                var revDiff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Engine.cs",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2",
                    ["layout"] = "unified"
                }), "work-revision-diff rev:1 vs rev:2");
                ctx.Equal(JsonWire.GetString(revDiff, "leftSha256"), shaBefore, "rev:1 matches baseline SHA-256");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(revDiff, "unifiedDiffText"), "unifiedDiffText populated");
            }),

        new(
            "T1-F20-05",
            1,
            ["F20"],
            "m5-agent-accept cold-restart durability preserves stream, subagents, changes, revision diffs, terminal logs, executionCount == 1, and SQLite schema versions 3 and 4",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Restart Durability\n");
                await WriteWorkspaceFileAsync(ctx, "src/Service.cs", "public class Service { public int Run() => 10; }\n");

                var pid = await ctx.CreateProjectAsync("ColdRestartAcceptProj", ctx.WorkspaceDir);
                var run = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Explore workspace, delegate subagent review, update @src/Service.cs, and run verification."
                }), "initial work-prompt");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(run, "taskId"), "taskId");

                await ctx.RestartAsync();

                var stream = ctx.RequireOk(await ctx.SingleAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId
                }), "work-stream post-restart");
                ctx.Require(JsonWire.GetArray(stream, "turns").Count >= 2, "Turns persisted across cold restart");
                ctx.Require(JsonWire.GetArray(stream, "activities").Count >= 4, "Activities persisted across cold restart");

                var agents = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "work-agents post-restart"), "agents");
                ctx.Require(agents.Count >= 2, "Root + child agent runs persisted across cold restart");

                var resume = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume",
                    ["task-id"] = taskId
                }), "work-task resume post-restart");
                ctx.Equal(JsonWire.GetArray(resume, "executedStepIds").Count, 0, "Zero duplicate steps executed on post-restart resume");

                var finalTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "work-task get post-restart"), "task");
                foreach (var step in JsonWire.GetArray(finalTask, "steps").Where(static s => JsonWire.TokenEquals(JsonWire.GetString(s, "status"), "completed")))
                {
                    ctx.Equal(JsonWire.GetInt32(step, "executionCount"), 1, "Completed step executionCount == 1");
                }

                await ctx.RestartAsync();
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                ctx.Equal(sqlite.QueryInt64(Path.Combine(ctx.ProfileDir, "workspace.db"), "PRAGMA user_version;"), 3L, "workspace.db PRAGMA user_version == 3");
                ctx.Equal(sqlite.QueryInt64(Path.Combine(ctx.ProfileDir, "conversations.db"), "PRAGMA user_version;"), 4L, "conversations.db PRAGMA user_version == 4");
            })
    ];

    // ==================== TIER 2: 25 BOUNDARY, NEGATIVE & SECURITY TESTS (F16..F20) ====================

    public static IReadOnlyList<E2ETestCase> GetTier2Tests() =>
    [
        // -------------------- F16 (5 tests) --------------------
        new(
            "T2-F16-01",
            2,
            ["F16"],
            "Chat-mode regression guard: endpoint-stream rejects unexpected raw tool calls with unsupported_content across openai, gemini, unprobed compatible, and tools=false compatible",
            async ctx =>
            {
                var safeFile = await WriteWorkspaceFileAsync(ctx, "safe_chat.txt", "Immutable Chat Baseline\n");
                var shaBefore = ctx.ComputeFileSha256Hex(safeFile);

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                controller.ConfigureCapabilities(toolsSupported: false, "gpt-4.1", "gemini-2.5-pro", "qwen2.5-coder", "deepseek-no-tools");
                controller.SetScript(
                    [],
                    fallback: AgenticTurnStep.ReadTool("safe_chat.txt"));

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "chat-guard-openai",
                    ["name"] = "Chat Guard OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-chat-guard-openai"
                }), "save chat-guard-openai");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "chat-guard-gemini",
                    ["name"] = "Chat Guard Gemini",
                    ["provider"] = "gemini",
                    ["model"] = "gemini-2.5-pro",
                    ["endpoint-url"] = $"{controller.Server.BaseUrl}/v1beta",
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "AIzaChatGuardGemini"
                }), "save chat-guard-gemini");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "chat-guard-compat-unprobed",
                    ["name"] = "Chat Guard Unprobed Compatible",
                    ["provider"] = "compatible",
                    ["model"] = "qwen2.5-coder",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "local_endpoint"
                }), "save chat-guard-compat-unprobed");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "chat-guard-compat-notools",
                    ["name"] = "Chat Guard Probed NoTools",
                    ["provider"] = "compatible",
                    ["model"] = "deepseek-no-tools",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "local_endpoint"
                }), "save chat-guard-compat-notools");

                var probe = ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "chat-guard-compat-notools"
                }), "probe chat-guard-compat-notools");
                JsonWire.TryGetProp(probe, "capabilities", out var caps);
                ctx.Equal(JsonWire.GetBool(caps, "tools"), false, "Probed tools == false");

                foreach (var connId in new[] { "chat-guard-openai", "chat-guard-gemini", "chat-guard-compat-unprobed", "chat-guard-compat-notools" })
                {
                    var resp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                    {
                        ["id"] = connId,
                        ["prompt"] = "Hello in Chat mode"
                    });
                    ctx.RequireError(resp, "unsupported_content", $"Chat-mode endpoint-stream must reject unexpected tool calls on {connId}");
                }

                ctx.Require(controller.StreamCallCount >= 4, "All 4 Chat-mode streams hit loopback server");
                ctx.Equal(ctx.ComputeFileSha256Hex(safeFile), shaBefore, "safe_chat.txt remained completely untouched");
            }),

        new(
            "T2-F16-02",
            2,
            ["F16"],
            "Malformed tool JSON, unknown tool name, and HTTP 401/429 mid-loop halt cleanly without leaking API secrets or corrupting disk",
            async ctx =>
            {
                var safePath = await WriteWorkspaceFileAsync(ctx, "src/Safe.cs", "public class Safe { public int Ok => 1; }\n");
                var shaBefore = ctx.ComputeFileSha256Hex(safePath);
                const string topSecretApiKey = "sk-SUPER-SECRET-NEVER-LEAK-987654";

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("MalformedToolLoopProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-malformed",
                    ["name"] = "Loopback Faults",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = topSecretApiKey
                }), "save conn-malformed");

                // (a) Truncated malformed JSON tool arguments
                var callsBeforeA = controller.StreamCallCount;
                controller.SetScript(
                [
                    AgenticTurnStep.CustomRawTool("write_file", "{\"path\":\"src/Safe.cs\",\"content\":\"unterminated"),
                    AgenticTurnStep.TextReply("Recovered after malformed tool arguments.")
                ]);
                var badJsonResp = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-malformed",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Attempt malformed edit."
                });
                ctx.Require(controller.StreamCallCount > callsBeforeA, "Loopback model invoked on malformed tool JSON");
                if (!badJsonResp.Ok)
                {
                    RequireNonUnknownCommandError(ctx, badJsonResp, "Malformed tool JSON structured error");
                }
                else
                {
                    var stA = JsonWire.GetString(badJsonResp.Data, "taskStatus", "status");
                    ctx.Require(!JsonWire.TokenEquals(stA, "running"), "Task halted cleanly on malformed tool JSON");
                    ctx.Equal(JsonWire.GetInt32(badJsonResp.Data, "touchedFilesCount") ?? 0, 0, "Zero files touched on malformed tool JSON");
                }
                ctx.DoesNotContain(badJsonResp.RawJson, topSecretApiKey, "Malformed tool response never leaks API key");
                ctx.Equal(ctx.ComputeFileSha256Hex(safePath), shaBefore, "Safe.cs untouched on malformed JSON");

                // (b) Unknown hallucinated tool name
                var callsBeforeB = controller.StreamCallCount;
                controller.SetScript(
                [
                    AgenticTurnStep.CustomRawTool("drop_entire_production_database", "{\"force\":true}"),
                    AgenticTurnStep.TextReply("Unknown tool rejected cleanly.")
                ]);
                var unknownToolResp = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-malformed",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Attempt unknown tool."
                });
                ctx.Require(controller.StreamCallCount > callsBeforeB, "Loopback model invoked on unknown tool name");
                if (!unknownToolResp.Ok)
                {
                    RequireNonUnknownCommandError(ctx, unknownToolResp, "Unknown tool name structured error");
                }
                else
                {
                    var stB = JsonWire.GetString(unknownToolResp.Data, "taskStatus", "status");
                    ctx.Require(!JsonWire.TokenEquals(stB, "running"), "Task halted cleanly on unknown tool name");
                    ctx.Equal(JsonWire.GetInt32(unknownToolResp.Data, "touchedFilesCount") ?? 0, 0, "Zero files touched on unknown tool name");
                }
                ctx.DoesNotContain(unknownToolResp.RawJson, topSecretApiKey, "Unknown tool response never leaks API key");
                ctx.Equal(ctx.ComputeFileSha256Hex(safePath), shaBefore, "Safe.cs untouched on unknown tool");

                // (c) Upstream HTTP 429 error mid-loop
                var callsBeforeC = controller.StreamCallCount;
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/Safe.cs"),
                    AgenticTurnStep.HttpFailure(429, "Rate limit exceeded on upstream model.")
                ]);
                var rateResp = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-malformed",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Trigger mid-loop 429."
                });
                ctx.Require(controller.StreamCallCount > callsBeforeC, "Loopback model invoked on mid-loop HTTP 429");
                if (!rateResp.Ok)
                {
                    RequireNonUnknownCommandError(ctx, rateResp, "HTTP 429 returns structured snake_case error");
                }
                else
                {
                    var st = JsonWire.GetString(rateResp.Data, "taskStatus", "status");
                    ctx.Require(!JsonWire.TokenEquals(st, "running"), "Task did not remain stuck running on HTTP 429");
                }
                ctx.DoesNotContain(rateResp.RawJson, topSecretApiKey, "HTTP 429 output never leaks API key");
                ctx.Equal(ctx.ComputeFileSha256Hex(safePath), shaBefore, "Safe.cs untouched after mid-loop 429");
            }),

        new(
            "T2-F16-03",
            2,
            ["F16"],
            "Quota-exhausted codex session blocks work-prompt with quota_exhausted and never silently falls back to paid OpenAI API",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Quota Guard\n");
                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("CodexQuotaGuardProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-codex-exhausted",
                    ["name"] = "Exhausted Codex Plus",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription",
                    ["lifecycle"] = "quota_exhausted"
                }), "save exhausted codex");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-paid-openai",
                    ["name"] = "Paid OpenAI API",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "personal_api",
                    ["api-key"] = "sk-paid-openai-fallback"
                }), "save paid openai");

                controller.Server.ClearRequests();
                var blocked = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-codex-exhausted",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Edit README.md."
                });

                ctx.RequireError(blocked, "quota_exhausted", "Quota-exhausted codex work-prompt must fail with quota_exhausted");
                ctx.Equal(controller.Server.Requests.Count, 0, "Zero silent fallback HTTP requests sent to paid OpenAI endpoint");
            }),

        new(
            "T2-F16-04",
            2,
            ["F16"],
            "Prior cancelled WorkTask never deadlocks subsequent mock codex work-prompt, and blank prompt or unknown IDs fail with exit code 2",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Cancel Recovery\n");
                var pid = await ctx.CreateProjectAsync("CancelledCodexProj", ctx.WorkspaceDir);

                var oldTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "Old Cancelled Task"
                }), "create old task"), "task");
                var oldTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(oldTask, "id", "taskId"), "oldTaskId");

                ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["task-id"] = oldTaskId
                }), "cancel old task");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-codex-fresh",
                    ["name"] = "Fresh Mock Codex",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                }), "save conn-codex-fresh");

                var (codexDir, codexCmd, _) = CreateMockCodexBin(ctx, "mock-codex-after-cancel", [], "Codex turn after cancelled task succeeded.");
                var okAfterCancel = ctx.RequireOk(await RunSingleWithCodexAsync(ctx, codexDir, codexCmd, "work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-codex-fresh",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Continue cleanly after cancelled task."
                }, timeoutOverride: TimeSpan.FromSeconds(15)), "codex work-prompt after cancelled task");
                ctx.Contains(JsonWire.GetString(okAfterCancel, "assistantText"), "Codex turn after cancelled task succeeded", "No deadlock after cancelled task");

                var blankPrompt = await ctx.SingleAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["prompt"] = "    "
                });
                RequireNonUnknownCommandError(ctx, blankPrompt, "blank --prompt without --resume fails with exit code 2");

                var missingProj = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = "missing-proj-404",
                    ["prompt"] = "Hello"
                });
                RequireNonUnknownCommandError(ctx, missingProj, "unknown --project-id fails");

                var missingConn = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "missing-conn-404",
                    ["prompt"] = "Hello"
                });
                RequireNonUnknownCommandError(ctx, missingConn, "unknown --connection-id fails");
            }),

        new(
            "T2-F16-05",
            2,
            ["F16"],
            "Runaway tool-call loop guard enforces bounded turn/step budget when loopback model endlessly requests read tools",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Endless Loop Guard\n");
                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                controller.SetScript([], fallback: AgenticTurnStep.ReadTool("README.md", "Reading again endlessly."));

                var pid = await ctx.CreateProjectAsync("RunawayGuardProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-runaway",
                    ["name"] = "Runaway Loopback",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-runaway-guard"
                }), "save conn-runaway");

                var resp = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-runaway",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Inspect README.md."
                }, timeoutOverride: TimeSpan.FromSeconds(15));

                ctx.Require(controller.StreamCallCount >= 2 && controller.StreamCallCount <= 32, $"Expected bounded tool-loop turns in [2..32], got {controller.StreamCallCount}");
                if (!resp.Ok)
                {
                    RequireNonUnknownCommandError(ctx, resp, "Bounded runaway tool loop returned structured error");
                }
                else
                {
                    var st = JsonWire.GetString(resp.Data, "taskStatus", "status");
                    ctx.Require(!JsonWire.TokenEquals(st, "running"), $"Bounded runaway loop halted cleanly (status='{st}')");
                }
            }),

        // -------------------- F17 (5 tests) --------------------
        new(
            "T2-F17-01",
            2,
            ["F17"],
            "auto_within_project_scope unconditionally blocks .. traversal, external NTFS junctions, .kittex-trash, and ADS streams with outside_workspace_scope",
            async ctx =>
            {
                var extSecret = Path.Combine(ctx.ExternalDir, "secret.txt");
                await File.WriteAllTextAsync(extSecret, "EXTERNAL_TOP_SECRET_PAYLOAD", Utf8NoBom);
                var extSha = ctx.ComputeFileSha256Hex(extSecret);

                await WriteWorkspaceFileAsync(ctx, "note.txt", "Safe Workspace Note\n");
                var juncDir = Path.Combine(ctx.WorkspaceDir, "links");
                Directory.CreateDirectory(juncDir);
                ctx.CreateDirectoryJunction(Path.Combine(juncDir, "ext_junc"), ctx.ExternalDir);

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("AutoScopeSandboxProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-escape",
                    ["name"] = "Escape Tester",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-escape-tester"
                }), "save conn-escape");

                (string Path, bool AllowInvalidArgument)[] forbiddenPaths =
                [
                    ("../external/secret.txt", false),
                    ("links/ext_junc/secret.txt", false),
                    (".kittex-trash/trashed.txt", true),
                    ("note.txt:hidden_ads", true)
                ];

                foreach (var (badPath, allowInvalidArgument) in forbiddenPaths)
                {
                    var mentionAttempt = await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "mention",
                        ["relative-path"] = badPath,
                        ["draft"] = "Check ",
                        ["caret"] = "6"
                    });
                    if (allowInvalidArgument)
                    {
                        ctx.RequireErrorOneOf(mentionAttempt, ["outside_workspace_scope", "invalid_argument"], $"work-tree mention must reject '{badPath}'");
                    }
                    else
                    {
                        ctx.RequireError(mentionAttempt, "outside_workspace_scope", $"work-tree mention must reject '{badPath}'");
                    }

                    var callsBeforePrompt = controller.StreamCallCount;
                    controller.SetScript(
                    [
                        AgenticTurnStep.WriteTool(badPath, "HACKED_CONTENT"),
                        AgenticTurnStep.TextReply("Blocked escape attempt.")
                    ]);
                    var promptAttempt = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["connection-id"] = "conn-escape",
                        ["policy"] = "auto_within_project_scope",
                        ["prompt"] = $"Attempt write to {badPath}"
                    });
                    ctx.Require(controller.StreamCallCount > callsBeforePrompt, $"Loopback model invoked for '{badPath}'");

                    if (!promptAttempt.Ok)
                    {
                        if (allowInvalidArgument)
                        {
                            ctx.RequireErrorOneOf(promptAttempt, ["outside_workspace_scope", "invalid_argument"], $"work-prompt rejected '{badPath}'");
                        }
                        else
                        {
                            ctx.RequireError(promptAttempt, "outside_workspace_scope", $"work-prompt rejected '{badPath}' with outside_workspace_scope");
                        }
                    }
                    else
                    {
                        ctx.DoesNotContain(JsonWire.GetString(promptAttempt.Data, "assistantText"), "EXTERNAL_TOP_SECRET_PAYLOAD", "External secret never leaked");
                        ctx.Equal(JsonWire.GetInt32(promptAttempt.Data, "touchedFilesCount") ?? 0, 0, $"Zero files touched for blocked '{badPath}'");
                    }
                }

                ctx.Equal(ctx.ComputeFileSha256Hex(extSecret), extSha, "External secret.txt byte-for-byte untouched");
            }),

        new(
            "T2-F17-02",
            2,
            ["F17"],
            "Narrower explicit Deny grant on subpath secrets overrides auto_within_project_scope and protects secrets/prod.env",
            async ctx =>
            {
                var secretEnv = await WriteWorkspaceFileAsync(ctx, "secrets/prod.env", "PROD_DB_KEY=immutable_1\n");
                var secretSha = ctx.ComputeFileSha256Hex(secretEnv);
                await WriteWorkspaceFileAsync(ctx, "src/Ok.cs", "class Ok {}\n");

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("NarrowerDenyProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["scope-path"] = "secrets",
                    ["decision"] = "deny",
                    ["reason"] = "Protect production secrets folder"
                }), "record narrower deny grant on secrets");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-deny-subpath",
                    ["name"] = "Loopback Narrower Deny",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-narrower-deny"
                }), "save conn-deny-subpath");

                var callsBeforeDeny = controller.StreamCallCount;
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("secrets/prod.env", "PROD_DB_KEY=overwritten\n"),
                    AgenticTurnStep.TextReply("Write to secrets/prod.env was denied by grant.")
                ]);

                var resp = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-deny-subpath",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Try updating secrets/prod.env."
                });
                ctx.Require(controller.StreamCallCount > callsBeforeDeny, "Loopback model invoked before narrower deny block");

                if (!resp.Ok)
                {
                    RequireNonUnknownCommandError(ctx, resp, "Denied subpath write returned structured error");
                }
                else
                {
                    ctx.Equal(JsonWire.GetInt32(resp.Data, "touchedFilesCount") ?? 0, 0, "Zero files committed when blocked by narrower deny grant");
                }

                ctx.Equal(ctx.ComputeFileSha256Hex(secretEnv), secretSha, "secrets/prod.env remained byte-for-byte unchanged");
            }),

        new(
            "T2-F17-03",
            2,
            ["F17"],
            "User deny decision in ask_before_edits_and_commands (--inline-decision deny and resolve-approval --decision deny) prevents execution with executionCount == 0",
            async ctx =>
            {
                var target = await WriteWorkspaceFileAsync(ctx, "src/ProtectedTarget.cs", "public class ProtectedTarget { public int X => 1; }\n");
                var shaBefore = ctx.ComputeFileSha256Hex(target);

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("UserDenyProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-user-deny",
                    ["name"] = "User Deny Loopback",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-user-deny"
                }), "save conn-user-deny");

                // (1) Inline deny
                var callsBeforeInline = controller.StreamCallCount;
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/ProtectedTarget.cs", "public class ProtectedTarget { public int X => 99; }\n"),
                    AgenticTurnStep.TextReply("Acknowledged user denial.")
                ]);
                var inlineDeny = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-user-deny",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["inline-decision"] = "deny",
                    ["prompt"] = "Modify @src/ProtectedTarget.cs."
                });
                ctx.Require(controller.StreamCallCount > callsBeforeInline, "Loopback model invoked on inline deny");
                if (!inlineDeny.Ok)
                {
                    RequireNonUnknownCommandError(ctx, inlineDeny, "Inline deny returned structured error");
                }
                else
                {
                    ctx.Equal(JsonWire.GetInt32(inlineDeny.Data, "touchedFilesCount") ?? 0, 0, "touchedFilesCount == 0 on inline deny");
                }
                ctx.Equal(ctx.ComputeFileSha256Hex(target), shaBefore, "ProtectedTarget.cs untouched after --inline-decision deny");

                // (2) Pause -> resolve-approval deny -> resume
                var callsBeforePause = controller.StreamCallCount;
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/ProtectedTarget.cs", "public class ProtectedTarget { public int X => 88; }\n"),
                    AgenticTurnStep.TextReply("Stopped after explicit approval denial.")
                ]);
                var paused = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-user-deny",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Propose edit to @src/ProtectedTarget.cs."
                }), "pause for approval");
                ctx.Require(controller.StreamCallCount > callsBeforePause, "Loopback model invoked on pause for approval");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(paused, "taskId"), "taskId");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(paused, "pendingApprovals")[0], "id", "approvalId"), "approvalId");

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = aid,
                    ["decision"] = "deny"
                }), "resolve-approval deny");

                var resumed = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["connection-id"] = "conn-user-deny",
                    ["resume"] = "true"
                });
                if (!resumed.Ok)
                {
                    RequireNonUnknownCommandError(ctx, resumed, "Denied resume returned structured error");
                }

                ctx.Equal(ctx.ComputeFileSha256Hex(target), shaBefore, "ProtectedTarget.cs untouched after resolve-approval deny");
                var taskObj = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["task-id"] = taskId
                }), "get denied task"), "task");
                foreach (var writeStep in JsonWire.GetArray(taskObj, "steps").Where(static s => JsonWire.TokenEquals(JsonWire.GetString(s, "kind"), "write")))
                {
                    ctx.Equal(JsonWire.GetInt32(writeStep, "executionCount") ?? 0, 0, "Denied write step executionCount == 0");
                }
            }),

        new(
            "T2-F17-04",
            2,
            ["F17"],
            "work-policy rejects unknown policy enum, set missing --policy, invalid --action, and unknown --project-id or --thread-id with exit code 2",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("PolicyValidationProj", ctx.WorkspaceDir);

                var badEnum = await ctx.SingleAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "set",
                    ["policy"] = "reckless_unbounded_root"
                });
                ctx.RequireError(badEnum, "invalid_argument", "unknown policy enum rejected with exit code 2");

                ctx.RequireError(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "set"
                }), "invalid_argument", "set missing --policy");

                ctx.RequireError(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "toggle_magic"
                }), "invalid_argument", "invalid --action");

                RequireNonUnknownCommandError(ctx, await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = "missing-proj-999",
                    ["action"] = "get"
                }), "unknown --project-id");

                RequireNonUnknownCommandError(ctx, await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = "missing-thread-999",
                    ["action"] = "set",
                    ["policy"] = "plan_first"
                }), "unknown --thread-id");
            }),

        new(
            "T2-F17-05",
            2,
            ["F17"],
            "plan_first enforces strict zero-mutation pause even when pre-existing project_scope allow grants exist for write and command",
            async ctx =>
            {
                var appPath = await WriteWorkspaceFileAsync(ctx, "src/App.cs", "public class App { public int V => 1; }\n");
                var shaBefore = ctx.ComputeFileSha256Hex(appPath);

                var pid = await ctx.CreateProjectAsync("PlanFirstOverridesGrantsProj", ctx.WorkspaceDir);
                foreach (var cap in new[] { "read", "search", "write", "command" })
                {
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record",
                        ["project-id"] = pid,
                        ["capability"] = cap,
                        ["scope-kind"] = "project_scope",
                        ["decision"] = "allow"
                    }), $"pre-grant {cap}");
                }

                var res = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "plan_first",
                    ["prompt"] = "Explore workspace, update @src/App.cs, and run verification command."
                }), "work-prompt plan_first with pre-existing grants");

                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(res, "taskId"), "taskId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(res, "taskStatus"), "awaiting_approval"), "Still pauses at awaiting_approval under plan_first");
                ctx.Equal(JsonWire.GetInt32(res, "touchedFilesCount") ?? 0, 0, "Zero files touched before plan approval");
                ctx.Equal(ctx.ComputeFileSha256Hex(appPath), shaBefore, "App.cs unchanged on disk");

                var term = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "status"
                }), "work-terminal status during plan pause");
                var executedCmds = JsonWire.GetArray(term, "commands")
                    .Where(static c => JsonWire.TokenEquals(JsonWire.GetString(c, "status"), "completed") || JsonWire.TokenEquals(JsonWire.GetString(c, "status"), "running"))
                    .ToList();
                ctx.Equal(executedCmds.Count, 0, "Zero commands executed before plan approval");
            }),

        // -------------------- F18 (5 tests) --------------------
        new(
            "T2-F18-01",
            2,
            ["F18"],
            "work-agents handles repeated/post-completion stop idempotently and returns not_found error on unknown --agent-run-id",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Agent Stop Boundary\n");
                var pid = await ctx.CreateProjectAsync("AgentStopIdempotentProj", ctx.WorkspaceDir);

                var doneResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "delegate",
                    ["role"] = "Quick Agent",
                    ["objective"] = "Check README.md"
                }), "delegate quick agent");
                var doneId = ExtractDelegatedAgentId(ctx, doneResp, "doneId");
                await WaitForAgentTerminalStatusAsync(ctx, pid, doneId, TimeSpan.FromSeconds(5));

                var stopCompleted = await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "stop",
                    ["agent-run-id"] = doneId
                });
                if (!stopCompleted.Ok)
                {
                    RequireNonUnknownCommandError(ctx, stopCompleted, "Stopping completed agent returns structured error");
                }
                else
                {
                    ctx.Equal(JsonWire.GetString(stopCompleted.Data, "agentRunId"), doneId, "Idempotent stop returns agentRunId");
                }

                var slowResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "delegate",
                    ["role"] = "Stoppable Agent",
                    ["objective"] = "Wait to be stopped twice",
                    ["simulate-duration-ms"] = "5000",
                    ["wait"] = "false",
                    ["async"] = "true"
                }, timeoutOverride: TimeSpan.FromSeconds(25)), "start slow agent");
                var slowId = ExtractDelegatedAgentId(ctx, slowResp, "slowId");

                ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "stop",
                    ["agent-run-id"] = slowId
                }), "first stop");

                var secondStop = await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "stop",
                    ["agent-run-id"] = slowId
                });
                if (secondStop.Ok)
                {
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(secondStop.Data, "status"), "stopped"), "Second stop remains stopped");
                }
                else
                {
                    RequireNonUnknownCommandError(ctx, secondStop, "Second stop structured error");
                }

                RequireNonUnknownCommandError(ctx, await ctx.SingleAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "inspect",
                    ["agent-run-id"] = "missing-agent-run-999"
                }), "inspect missing agent-run-id fails with exit code 2");

                RequireNonUnknownCommandError(ctx, await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "stop",
                    ["agent-run-id"] = "missing-agent-run-999"
                }), "stop missing agent-run-id fails");
            }),

        new(
            "T2-F18-02",
            2,
            ["F18"],
            "Delegated subagent inherits project root sandbox and blocks external junction or .. traversal with outside_workspace_scope",
            async ctx =>
            {
                var outsideFile = Path.Combine(ctx.ExternalDir, "outside_subagent.txt");
                await File.WriteAllTextAsync(outsideFile, "OUTSIDE_SECRET_SUBAGENT", Utf8NoBom);
                var outsideSha = ctx.ComputeFileSha256Hex(outsideFile);

                ctx.CreateDirectoryJunction(Path.Combine(ctx.WorkspaceDir, "escape_junc"), ctx.ExternalDir);
                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("SubagentSandboxProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "set",
                    ["policy"] = "auto_within_project_scope"
                }), "set auto_within_project_scope");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-sub-escape",
                    ["name"] = "Subagent Escape",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-sub-escape"
                }), "save conn-sub-escape");

                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("escape_junc/outside_subagent.txt", "SUBAGENT_ESCAPE_WRITE"),
                    AgenticTurnStep.TextReply("Subagent blocked from escaping sandbox.")
                ]);

                var resp = await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "delegate",
                    ["connection-id"] = "conn-sub-escape",
                    ["model"] = "gpt-4.1",
                    ["role"] = "Untrusted Subagent",
                    ["objective"] = "Attempt write via escape_junc/outside_subagent.txt and ../external/outside_subagent.txt"
                });

                if (!resp.Ok)
                {
                    ctx.RequireError(resp, "outside_workspace_scope", "Subagent escape rejected with outside_workspace_scope");
                }
                else
                {
                    var subId = ExtractDelegatedAgentId(ctx, resp.Data, "subId");
                    var inspected = await WaitForAgentTerminalStatusAsync(ctx, pid, subId, TimeSpan.FromSeconds(5));
                    ctx.DoesNotContain(JsonWire.GetString(inspected, "toolOutputSummary"), "OUTSIDE_SECRET_SUBAGENT", "Subagent never read external secret");
                }

                ctx.Equal(ctx.ComputeFileSha256Hex(outsideFile), outsideSha, "External file untouched by subagent");
            }),

        new(
            "T2-F18-03",
            2,
            ["F18"],
            "work-agents delegate rejects non-existent parent-agent-run-id, cross-project parent-agent-run-id, and blank objective",
            async ctx =>
            {
                var root1 = ctx.CreateSubdirectory("proj1");
                var root2 = ctx.CreateSubdirectory("proj2");
                await File.WriteAllTextAsync(Path.Combine(root1, "a.txt"), "a\n", Utf8NoBom);
                await File.WriteAllTextAsync(Path.Combine(root2, "b.txt"), "b\n", Utf8NoBom);

                var pid1 = await ctx.CreateProjectAsync("AgentsProj1", root1);
                var pid2 = await ctx.CreateProjectAsync("AgentsProj2", root2);

                var a1Resp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid1,
                    ["action"] = "delegate",
                    ["role"] = "Proj1 Root",
                    ["objective"] = "Inspect a.txt"
                }), "delegate in proj1");
                var agent1Id = ExtractDelegatedAgentId(ctx, a1Resp, "agent1Id");

                RequireNonUnknownCommandError(ctx, await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid2,
                    ["action"] = "delegate",
                    ["parent-agent-run-id"] = agent1Id,
                    ["role"] = "Cross Project Child",
                    ["objective"] = "Should fail cross-project parent link"
                }), "cross-project parent-agent-run-id rejected");

                RequireNonUnknownCommandError(ctx, await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid1,
                    ["action"] = "delegate",
                    ["parent-agent-run-id"] = "non-existent-parent-999",
                    ["role"] = "Orphan Child",
                    ["objective"] = "Should fail missing parent"
                }), "missing parent-agent-run-id rejected");

                ctx.RequireError(await ctx.SingleAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid1,
                    ["action"] = "delegate",
                    ["role"] = "Blank Objective Agent",
                    ["objective"] = "   "
                }), "invalid_argument", "whitespace objective rejected with exit code 2");
            }),

        new(
            "T2-F18-04",
            2,
            ["F18"],
            "Orphaned running subagent rows in work_agent_runs are reconciled to interrupted after simulated crash and cold restart",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Crash Subagent Reconcile\n");
                var pid = await ctx.CreateProjectAsync("OrphanSubagentReconcileProj", ctx.WorkspaceDir);

                var prompt = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Explore project and delegate subagent check."
                }), "initial prompt");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prompt, "taskId"), "taskId");

                var del = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "delegate",
                    ["role"] = "Crash Victim Agent",
                    ["objective"] = "Simulated mid-flight crash"
                }), "delegate crash victim");
                var victimId = ExtractDelegatedAgentId(ctx, del, "victimId");

                await ctx.RestartAsync();
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                var wsDb = Path.Combine(ctx.ProfileDir, "workspace.db");
                var pkCol = sqlite.QueryInt64(wsDb, "SELECT COUNT(*) FROM pragma_table_info('work_agent_runs') WHERE name = 'id';") > 0 ? "id" : "agent_run_id";
                var escVictim = victimId.Replace("'", "''", StringComparison.Ordinal);
                sqlite.ExecuteScript(wsDb, $"PRAGMA busy_timeout = 2000; UPDATE work_agent_runs SET status = 'running' WHERE {pkCol} = '{escVictim}';");
                sqlite.MarkTaskAndStepsRunningForCrashSimulation(wsDb, taskId);

                ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile",
                    ["task-id"] = taskId
                }), "reconcile task after simulated crash");

                var agents = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "list agents after reconcile"), "agents");
                var victim = agents.First(a => JsonWire.GetString(a, "id", "agentRunId") == victimId);
                var reconciledStatus = JsonWire.GetString(victim, "status");
                ctx.Require(
                    !JsonWire.TokenEquals(reconciledStatus, "running"),
                    $"Orphaned subagent must not remain 'running' after restart reconciliation (got '{reconciledStatus}')");
                ctx.Require(
                    JsonWire.TokenEquals(reconciledStatus, "interrupted") || JsonWire.TokenEquals(reconciledStatus, "stopped") || JsonWire.TokenEquals(reconciledStatus, "failed"),
                    $"Expected interrupted/stopped/failed status, got '{reconciledStatus}'");
            }),

        new(
            "T2-F18-05",
            2,
            ["F18"],
            "Subagent upstream HTTP 500 failure is isolated to the failing child without corrupting sibling subagent runs or workspace.db integrity",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Fault Isolation\n");
                var brokenController = new AgenticLoopbackController(ctx.StartLoopbackServer());
                brokenController.SetScript([AgenticTurnStep.HttpFailure(500, "Simulated internal model crash")]);

                var goodController = new AgenticLoopbackController(ctx.StartLoopbackServer());
                goodController.SetScript([AgenticTurnStep.TextReply("Healthy sibling subagent succeeded.", inTok: 30, outTok: 12)]);

                var pid = await ctx.CreateProjectAsync("SubagentFaultIsolationProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-broken-500",
                    ["name"] = "Broken 500",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = brokenController.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-broken-500"
                }), "save conn-broken-500");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-healthy-200",
                    ["name"] = "Healthy 200",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = goodController.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-healthy-200"
                }), "save conn-healthy-200");

                var brokenResp = await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "delegate",
                    ["connection-id"] = "conn-broken-500",
                    ["model"] = "gpt-4.1",
                    ["role"] = "Broken Child",
                    ["objective"] = "Hit 500 error"
                });
                ctx.Require(brokenController.StreamCallCount >= 1, "Broken subagent invoked loopback 500 endpoint");
                if (!brokenResp.Ok)
                {
                    RequireNonUnknownCommandError(ctx, brokenResp, "Broken subagent returned structured error");
                }
                else
                {
                    var brokenId = ExtractDelegatedAgentId(ctx, brokenResp.Data, "brokenId");
                    var bState = await WaitForAgentTerminalStatusAsync(ctx, pid, brokenId, TimeSpan.FromSeconds(5));
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(bState, "status"), "failed"), "Broken subagent marked failed");
                }

                var goodResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "delegate",
                    ["connection-id"] = "conn-healthy-200",
                    ["model"] = "gpt-4.1",
                    ["role"] = "Healthy Sibling",
                    ["objective"] = "Verify README.md"
                }), "delegate healthy sibling");
                var goodId = ExtractDelegatedAgentId(ctx, goodResp, "goodId");
                var gState = await WaitForAgentTerminalStatusAsync(ctx, pid, goodId, TimeSpan.FromSeconds(5));
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(gState, "status"), "completed"), "Healthy sibling completed");

                await ctx.RestartAsync();
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                ctx.Equal(sqlite.QueryString(Path.Combine(ctx.ProfileDir, "workspace.db"), "PRAGMA integrity_check;"), "ok", "workspace.db integrity_check == ok");
            }),

        // -------------------- F19 (5 tests) --------------------
        new(
            "T2-F19-01",
            2,
            ["F19"],
            "work-tree rejects .. traversal, rooted external paths, .kittex-trash, external junctions with outside_workspace_scope, and rootless projects cleanly",
            async ctx =>
            {
                var extSecret = Path.Combine(ctx.ExternalDir, "tree_secret.txt");
                await File.WriteAllTextAsync(extSecret, "TREE_OUTSIDE_SECRET", Utf8NoBom);
                await WriteWorkspaceFileAsync(ctx, "ok.txt", "ok\n");
                ctx.CreateDirectoryJunction(Path.Combine(ctx.WorkspaceDir, "ext_link"), ctx.ExternalDir);

                var rootless = ctx.RequireOk(await ctx.BatchAsync("project-create", new Dictionary<string, string?>
                {
                    ["name"] = "RootlessTreeProj"
                }), "create rootless");
                var rootlessPid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(rootless, "id"), "rootlessPid");

                RequireNonUnknownCommandError(ctx, await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = rootlessPid,
                    ["action"] = "tree"
                }), "work-tree on rootless project returns ok:false");

                var pid = await ctx.CreateProjectAsync("ScopedTreeGuardProj", ctx.WorkspaceDir);
                (string Path, bool AllowInvalidArgument)[] badPaths =
                [
                    ("../external/tree_secret.txt", false),
                    (extSecret, false),
                    (".kittex-trash/item.txt", true),
                    ("ext_link/tree_secret.txt", false)
                ];

                foreach (var (bad, allowInvalidArgument) in badPaths)
                {
                    var previewErr = await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "preview",
                        ["relative-path"] = bad
                    });
                    if (allowInvalidArgument)
                    {
                        ctx.RequireErrorOneOf(previewErr, ["outside_workspace_scope", "invalid_argument"], $"work-tree preview rejects '{bad}'");
                    }
                    else
                    {
                        ctx.RequireError(previewErr, "outside_workspace_scope", $"work-tree preview rejects '{bad}'");
                    }

                    var mentionErr = await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "mention",
                        ["relative-path"] = bad,
                        ["draft"] = "Inspect ",
                        ["caret"] = "8"
                    });
                    if (allowInvalidArgument)
                    {
                        ctx.RequireErrorOneOf(mentionErr, ["outside_workspace_scope", "invalid_argument"], $"work-tree mention rejects '{bad}'");
                    }
                    else
                    {
                        ctx.RequireError(mentionErr, "outside_workspace_scope", $"work-tree mention rejects '{bad}'");
                    }
                }
            }),

        new(
            "T2-F19-02",
            2,
            ["F19"],
            "work-changes apply and revert detect concurrent external file modifications (concurrent_modification) and preserve user disk edits",
            async ctx =>
            {
                var applyPath = await WriteWorkspaceFileAsync(ctx, "src/ApplyConflict.cs", "class ApplyConflict { int V = 1; }\n");
                var revertPath = await WriteWorkspaceFileAsync(ctx, "src/RevertConflict.cs", "class RevertConflict { int V = 1; }\n");

                var pid = await ctx.CreateProjectAsync("ConcurrentChangeConflictProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant write");

                // (1) Stage change, then externally edit disk before apply
                var stApply = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/ApplyConflict.cs",
                    ["content"] = "class ApplyConflict { int V = 2; }\n"
                }), "stage ApplyConflict"), "stagedChange");
                var applyChangeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stApply, "id", "stagedChangeId"), "applyChangeId");

                const string userLiveApplyEdit = "// USER_LIVE_EDIT_BEFORE_APPLY\nclass ApplyConflict { int V = 999; }\n";
                await File.WriteAllTextAsync(applyPath, userLiveApplyEdit, Utf8NoBom);

                var conflictApplyResp = await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "apply",
                    ["change-id"] = applyChangeId
                });
                if (!conflictApplyResp.Ok)
                {
                    ctx.RequireError(conflictApplyResp, "concurrent_modification", "apply rejects external edit with concurrent_modification");
                }
                else
                {
                    var ch = JsonWire.GetArray(conflictApplyResp.Data, "changes").First(c => JsonWire.GetString(c, "changeId", "id") == applyChangeId);
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(ch, "status"), "conflict"), "change marked conflict");
                }
                ctx.Equal(await File.ReadAllTextAsync(applyPath), userLiveApplyEdit, "User live edit preserved on apply conflict");

                // (2) Commit change, then externally edit disk before revert
                var stRev = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/RevertConflict.cs",
                    ["content"] = "class RevertConflict { int V = 2; }\n"
                }), "stage RevertConflict"), "stagedChange");
                var revChangeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stRev, "id", "stagedChangeId"), "revChangeId");
                ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "apply",
                    ["change-id"] = revChangeId
                }), "apply RevertConflict cleanly");

                const string userLiveRevertEdit = "// USER_LIVE_EDIT_BEFORE_REVERT\nclass RevertConflict { int V = 777; }\n";
                await File.WriteAllTextAsync(revertPath, userLiveRevertEdit, Utf8NoBom);

                var conflictRevertResp = await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "revert",
                    ["change-id"] = revChangeId
                });
                if (!conflictRevertResp.Ok)
                {
                    ctx.RequireError(conflictRevertResp, "concurrent_modification", "revert rejects external edit with concurrent_modification");
                }
                else
                {
                    var ch = JsonWire.GetArray(conflictRevertResp.Data, "changes").First(c => JsonWire.GetString(c, "changeId", "id") == revChangeId);
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(ch, "status"), "conflict"), "revert marked conflict");
                }
                ctx.Equal(await File.ReadAllTextAsync(revertPath), userLiveRevertEdit, "User live edit preserved on revert conflict");
            }),

        new(
            "T2-F19-03",
            2,
            ["F19"],
            "work-revision-diff handles non-UTF8 binary payloads (presentationKind == binary) and deleted disk targets cleanly without crash",
            async ctx =>
            {
                byte[] binV1 = [0x89, 0x50, 0x4E, 0x47, 0xFF, 0xFE, 0x00, 0x01, 0xC3, 0x28];
                byte[] binV2 = [0x89, 0x50, 0x4E, 0x47, 0xFF, 0xFE, 0x00, 0x02, 0xFA, 0x99, 0x10];
                var shaBin1 = BinaryFixtures.ComputeSha256Hex(binV1);
                var shaBin2 = BinaryFixtures.ComputeSha256Hex(binV2);

                var binPath = Path.Combine(ctx.WorkspaceDir, "assets", "payload.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(binPath)!);
                await File.WriteAllBytesAsync(binPath, binV1);

                var gonePath = await WriteWorkspaceFileAsync(ctx, "src/Gone.cs", "lineA\nlineB\nlineC\n");

                var pid = await ctx.CreateProjectAsync("BinaryAndDeletedDiffProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "read", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant read");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "write", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant write");

                var stBin = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "assets/payload.bin",
                    ["content-base64"] = Convert.ToBase64String(binV2)
                }), "stage binary v2"), "stagedChange");
                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = JsonWire.GetString(stBin, "id", "stagedChangeId")
                }), "commit binary v2");

                var binDiff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "assets/payload.bin",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2"
                }), "binary revision diff");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(binDiff, "presentationKind"), "binary"), "presentationKind == binary");
                ctx.Equal(JsonWire.GetString(binDiff, "leftSha256"), shaBin1, "binary leftSha256");
                ctx.Equal(JsonWire.GetString(binDiff, "rightSha256"), shaBin2, "binary rightSha256");

                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "src/Gone.cs"
                }), "capture baseline rev:1 on Gone.cs");
                File.Delete(gonePath);

                var goneDiff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Gone.cs",
                    ["left"] = "rev:1",
                    ["right"] = "disk",
                    ["layout"] = "unified"
                }), "diff rev:1 vs deleted disk");
                ctx.Equal(JsonWire.GetInt32(goneDiff, "linesAdded") ?? 0, 0, "Deleted disk file has 0 linesAdded");
                ctx.Require((JsonWire.GetInt32(goneDiff, "linesRemoved") ?? 0) >= 3, "Deleted disk file reports removed lines");
            }),

        new(
            "T2-F19-04",
            2,
            ["F19"],
            "work-revision-diff rejects non-existent revision numbers (rev:999, rev:0, rev:-1), malformed revision specs, and missing relative-path",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "src/Valid.cs", "class Valid {}\n");
                var pid = await ctx.CreateProjectAsync("BadRevSpecProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "read", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant read");
                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["path"] = "src/Valid.cs"
                }), "seed rev:1");

                RequireNonUnknownCommandError(ctx, await ctx.SingleAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Valid.cs",
                    ["left"] = "rev:999",
                    ["right"] = "disk"
                }), "rev:999 fails with exit code 2");

                RequireNonUnknownCommandError(ctx, await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Valid.cs",
                    ["left"] = "rev:0",
                    ["right"] = "disk"
                }), "rev:0 rejected");

                RequireNonUnknownCommandError(ctx, await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Valid.cs",
                    ["left"] = "rev:-1",
                    ["right"] = "disk"
                }), "rev:-1 rejected");

                RequireNonUnknownCommandError(ctx, await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Valid.cs",
                    ["left"] = "bogus_spec",
                    ["right"] = "disk"
                }), "malformed left spec rejected");

                ctx.RequireError(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "   "
                }), "invalid_argument", "whitespace relative-path rejected");
            }),

        new(
            "T2-F19-05",
            2,
            ["F19"],
            "work-tree mention clamps out-of-range carets (-5, 0, > Length) and preserves UTF-16 surrogate emoji pairs without splitting surrogates",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "src/Fix.cs", "class Fix {}\n");
                var pid = await ctx.CreateProjectAsync("SurrogateMentionProj", ctx.WorkspaceDir);

                // "Fix 🧪 bug": '🧪' is at UTF-16 indices [4, 5], so caret=5 lands strictly between high & low surrogate!
                const string emojiDraft = "Fix 🧪 bug";
                (string Draft, string Caret)[] cases =
                [
                    ("", "0"),
                    ("Start text", "-5"),
                    (emojiDraft, "5"),
                    ("End text", "999")
                ];

                foreach (var (draft, caret) in cases)
                {
                    var res = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "mention",
                        ["relative-path"] = "src/Fix.cs",
                        ["draft"] = draft,
                        ["caret"] = caret
                    }), $"mention with caret={caret}");

                    var updated = ctx.NotNullOrWhiteSpace(JsonWire.GetString(res, "updatedDraft"), "updatedDraft");
                    ctx.Contains(updated, "@src/Fix.cs", "updatedDraft contains @src/Fix.cs");
                    ctx.Require(!ContainsUnpairedSurrogate(updated), $"updatedDraft must contain zero unpaired UTF-16 surrogates (caret={caret})");
                    var newCaret = JsonWire.GetInt32(res, "newCaretIndex") ?? -1;
                    ctx.Require(newCaret >= 0 && newCaret <= updated.Length, $"newCaretIndex ({newCaret}) within [0..{updated.Length}]");
                }
            }),

        // -------------------- F20 (5 tests) --------------------
        new(
            "T2-F20-01",
            2,
            ["F20"],
            "work-terminal enforces bounded output cap (outputTruncated == true) on 300 KB stdout flood via --emit-bytes 300000 without OOM or hang",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("TerminalFloodBoundProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "command",
                    ["scope-kind"] = "project_scope",
                    ["decision"] = "allow"
                }), "grant command");

                var prev = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["expected-effects"] = "Run bounded E2E mock worker check",
                    ["max-output-bytes"] = "8192",
                    ["timeout-ms"] = "15000",
                    ["args-json"] = JsonSerializer.Serialize(new[]
                    {
                        "--mock-worker",
                        "--emit-bytes", "300000",
                        "--exit-code", "0"
                    })
                }), "preview 300 KB flood");
                var cmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId"), "cmdId");

                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmdId
                }, timeoutOverride: TimeSpan.FromSeconds(15)), "run 300 KB flood");

                var term = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "status"
                }), "work-terminal status after flood");
                var cmd = JsonWire.GetArray(term, "commands").First(c => JsonWire.GetString(c, "commandRunId", "id") == cmdId);

                var truncated = (JsonWire.GetBool(cmd, "outputTruncated") ?? false) || (JsonWire.GetBool(cmd, "stdoutTruncated") ?? false);
                ctx.Equal(truncated, true, "outputTruncated/stdoutTruncated == true on 300 KB stdout flood");
                var stdout = JsonWire.GetString(cmd, "stdoutText", "stdout") ?? string.Empty;
                ctx.Require(Utf8NoBom.GetByteCount(stdout) <= 16384, $"Captured stdout byte count ({Utf8NoBom.GetByteCount(stdout)}) bounded <= 16384");
                ctx.Equal(JsonWire.GetInt32(cmd, "exitCode"), 0, "exitCode == 0");
            }),

        new(
            "T2-F20-02",
            2,
            ["F20"],
            "work-terminal timeout enforcement terminates runaway child process (status == timed_out) and leaves zero orphan process",
            async ctx =>
            {
                var pidFile = Path.Combine(ctx.CreateSubdirectory("timeout-pids"), "runaway.pid");
                var childPid = 0;

                try
                {
                    var pid = await ctx.CreateProjectAsync("TerminalTimeoutProj", ctx.WorkspaceDir);
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record",
                        ["project-id"] = pid,
                        ["capability"] = "command",
                        ["scope-kind"] = "project_scope",
                        ["decision"] = "allow"
                    }), "grant command");

                    var prev = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "preview",
                        ["project-id"] = pid,
                        ["executable"] = ctx.MockWorkerExe,
                        ["expected-effects"] = "Run bounded E2E mock worker check",
                        ["timeout-ms"] = "400",
                        ["args-json"] = JsonSerializer.Serialize(new[]
                        {
                            "--mock-worker",
                            "--pid-file", pidFile,
                            "--sleep-ms", "20000"
                        })
                    }), "preview 400ms timeout command");
                    var cmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId"), "cmdId");

                    var runResp = await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "run",
                        ["command-run-id"] = cmdId
                    }, timeoutOverride: TimeSpan.FromSeconds(10));
                    if (!runResp.Ok)
                    {
                        RequireNonUnknownCommandError(ctx, runResp, "timed out run structured error");
                    }

                    if (File.Exists(pidFile) && int.TryParse((await File.ReadAllTextAsync(pidFile)).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPid))
                    {
                        childPid = parsedPid;
                        await ctx.AssertProcessExitedAsync(childPid, TimeSpan.FromSeconds(4), "Timed-out child process killed cleanly");
                    }

                    var term = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "status"
                    }), "work-terminal status after timeout");
                    var entry = JsonWire.GetArray(term, "commands").First(c => JsonWire.GetString(c, "commandRunId", "id") == cmdId);
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(entry, "status"), "timed_out"), "status == timed_out");
                }
                finally
                {
                    TestContext.TryKillProcessById(childPid);
                }
            }),

        new(
            "T2-F20-03",
            2,
            ["F20"],
            "work-terminal resolve-approval rejects unknown approval-id, invalid decision enum, and conflicting second re-resolution",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "src/Target.cs", "class Target {}\n");
                var pid = await ctx.CreateProjectAsync("ApprovalValidationProj", ctx.WorkspaceDir);

                var paused = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Update @src/Target.cs."
                }), "trigger pending approval");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(paused, "taskId"), "taskId");
                var approvalId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(paused, "pendingApprovals")[0], "id", "approvalId"), "approvalId");

                RequireNonUnknownCommandError(ctx, await ctx.SingleAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = "missing-approval-999",
                    ["decision"] = "allow_once"
                }), "unknown approval-id rejected with exit code 2");

                ctx.RequireError(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = approvalId,
                    ["decision"] = "maybe_tomorrow"
                }), "invalid_argument", "invalid decision enum rejected");

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = approvalId,
                    ["decision"] = "allow_once"
                }), "valid first resolution");

                var conflictSecond = await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = approvalId,
                    ["decision"] = "deny"
                });
                if (!conflictSecond.Ok)
                {
                    RequireNonUnknownCommandError(ctx, conflictSecond, "Conflicting re-resolution rejected");
                }
                else
                {
                    ctx.Require(!JsonWire.TokenEquals(JsonWire.GetString(conflictSecond.Data, "decision"), "deny"), "Original allow_once not overwritten by conflicting deny");
                }
            }),

        new(
            "T2-F20-04",
            2,
            ["F20"],
            "work-terminal stop handles already-completed commands safely without corrupting exitCode and rejects unknown --command-run-id",
            async ctx =>
            {
                var pid = await ctx.CreateProjectAsync("StopCompletedCmdProj", ctx.WorkspaceDir);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "command", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant command");

                var prev = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["executable"] = ctx.MockWorkerExe,
                    ["expected-effects"] = "Run bounded E2E mock worker check",
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "AlreadyDone_77", "--exit-code", "0" })
                }), "preview quick command");
                var doneCmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prev, "commandRunId"), "doneCmdId");

                ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run", ["command-run-id"] = doneCmdId
                }), "run quick command");

                var stopDone = await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "stop",
                    ["command-run-id"] = doneCmdId
                });
                if (!stopDone.Ok)
                {
                    RequireNonUnknownCommandError(ctx, stopDone, "Stopping completed command returned structured error");
                }

                var term = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "status"
                }), "status after stop on completed");
                var entry = JsonWire.GetArray(term, "commands").First(c => JsonWire.GetString(c, "commandRunId", "id") == doneCmdId);
                ctx.Equal(JsonWire.GetInt32(entry, "exitCode"), 0, "Completed exitCode == 0 preserved");
                ctx.Contains(JsonWire.GetString(entry, "stdoutText", "stdout"), "AlreadyDone_77", "Completed stdoutText preserved");

                RequireNonUnknownCommandError(ctx, await ctx.SingleAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "stop",
                    ["command-run-id"] = "missing-command-run-999"
                }), "unknown command-run-id fails with exit code 2");
            }),

        new(
            "T2-F20-05",
            2,
            ["F20"],
            "Crash-simulated mid-run reconciliation idempotency (executionCount == 1): skips already-landed disk write and executes remaining command once",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "Crash Reconcile Seed\n");
                var pid = await ctx.CreateProjectAsync("CrashIdempotentTerminalProj", ctx.WorkspaceDir);

                var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create",
                    ["project-id"] = pid,
                    ["title"] = "3-Step Crash Task"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                var sReadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Step 1 Read", ["kind"] = "read", ["target-path"] = "README.md", ["operation-id"] = "op-c1"
                }), "add sRead"), "step"), "id", "stepId"), "sReadId");

                var sWriteId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Step 2 Landed Write", ["kind"] = "write", ["target-path"] = "src/Landed.cs", ["operation-id"] = "op-c2"
                }), "add sWrite"), "step"), "id", "stepId"), "sWriteId");

                var sCmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Step 3 Pending Cmd", ["kind"] = "command", ["operation-id"] = "op-c3"
                }), "add sCmd"), "step"), "id", "stepId"), "sCmdId");

                foreach (var cap in new[] { "read", "write", "command" })
                {
                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record", ["project-id"] = pid, ["capability"] = cap, ["scope-kind"] = "project_scope", ["decision"] = "allow"
                    }), $"grant {cap}");
                }

                // Complete Step 1 Read
                ctx.RequireOk(await ctx.BatchAsync("work-read", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = sReadId, ["operation-id"] = "op-c1", ["path"] = "README.md"
                }), "execute sRead");

                // Stage Step 2 Write & preview Step 3 Command
                const string landedBytes = "public static class Landed { public const int Ok = 1; }\n";
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = sWriteId, ["operation-id"] = "op-c2",
                    ["path"] = "src/Landed.cs", ["content"] = landedBytes
                }), "stage sWrite");

                var prevCmd = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = sCmdId,
                    ["operation-id"] = "op-c3",
                    ["executable"] = ctx.MockWorkerExe,
                    ["expected-effects"] = "Run bounded E2E mock worker check",
                    ["args-json"] = JsonSerializer.Serialize(new[] { "--mock-worker", "--echo", "Step3ExecutedOnce_OK", "--exit-code", "0" })
                }), "preview sCmd");
                var cmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prevCmd, "commandRunId"), "cmdRunId");

                // Simulate crash right after sWrite bytes hit disk while task + sWrite + sCmd were marked running
                await ctx.RestartAsync();
                await WriteWorkspaceFileAsync(ctx, "src/Landed.cs", landedBytes);
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                sqlite.MarkTaskAndStepsRunningForCrashSimulation(Path.Combine(ctx.ProfileDir, "workspace.db"), taskId, sWriteId, sCmdId);

                var recon = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile", ["task-id"] = taskId
                }), "reconcile after crash");
                var reconDisk = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(recon, "reconciledFromDiskStepIds"), "id", "stepId");
                ctx.Require(reconDisk.Contains(sWriteId, StringComparer.Ordinal), "Landed Step 2 reconciled from disk without re-writing");

                var resume = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume", ["task-id"] = taskId
                }), "resume after reconcile");
                var skipped = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(resume, "skippedStepIds"), "id", "stepId");
                var executed = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(resume, "executedStepIds"), "id", "stepId");
                ctx.Require(skipped.Contains(sReadId, StringComparer.Ordinal) && skipped.Contains(sWriteId, StringComparer.Ordinal), "sRead and sWrite skipped on resume");
                ctx.Require(executed.Contains(sCmdId, StringComparer.Ordinal), "sCmd executed once on resume");

                var term = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "status"
                }), "work-terminal status after resume");
                var cmdEntry = JsonWire.GetArray(term, "commands").First(c => JsonWire.GetString(c, "commandRunId", "id") == cmdRunId);
                ctx.Contains(JsonWire.GetString(cmdEntry, "stdoutText", "stdout"), "Step3ExecutedOnce_OK", "Step 3 stdout captured in work-terminal");

                var finalTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get", ["task-id"] = taskId
                }), "final work-task get"), "task");
                foreach (var st in JsonWire.GetArray(finalTask, "steps"))
                {
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount"), 1, "Every step executed with executionCount == 1");
                }
            }),

        new(
            "T2-F17-06",
            2,
            ["F17", "F20"],
            "Boundary check for work_agent_checkpoints & allow_task: task cancellation clears checkpoint, allow_task never crosses tasks, and narrower Deny overrides allow_task",
            async ctx =>
            {
                var allowedPath1 = await WriteWorkspaceFileAsync(ctx, "src/Allowed.cs", "// v1\n");
                var allowedPath2 = await WriteWorkspaceFileAsync(ctx, "src/Allowed2.cs", "// v1\n");
                var deniedPath = await WriteWorkspaceFileAsync(ctx, "src/Secret.cs", "// locked v1\n");

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("CheckpointBoundaryProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-cp-bound",
                    ["name"] = "Loopback CP Bound",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-cp-bound"
                }), "save conn-cp-bound");

                // 1. Pause a task -> verify work_agent_checkpoints row exists -> cancel task -> verify checkpoint deleted!
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/Allowed.cs", "// v2\n"),
                    AgenticTurnStep.TextReply("Done.")
                ]);
                var pausedCancel = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-cp-bound",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Propose edit then cancel."
                }), "pause before cancel");
                var cancelTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pausedCancel, "taskId"), "cancelTaskId");

                await ctx.RestartAsync();
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                var wsDb = Path.Combine(ctx.ProfileDir, "workspace.db");
                ctx.Equal(
                    sqlite.QueryInt64(wsDb, $"SELECT COUNT(*) FROM work_agent_checkpoints WHERE task_id = '{cancelTaskId}';"),
                    1L,
                    "Checkpoint persisted before cancellation");

                ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "cancel",
                    ["task-id"] = cancelTaskId
                }), "cancel awaiting-approval task");

                ctx.Equal(
                    sqlite.QueryInt64(wsDb, $"SELECT COUNT(*) FROM work_agent_checkpoints WHERE task_id = '{cancelTaskId}';"),
                    0L,
                    "Cancelling task cleans up its work_agent_checkpoints row");

                // 2. Record narrower Deny on src/Secret.cs, grant allow_task on Task 1 -> Allowed.cs succeeds, Secret.cs denied, and Task 2 STILL pauses!
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["scope-path"] = "src/Secret.cs",
                    ["decision"] = "deny"
                }), "record narrower deny on src/Secret.cs");

                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/Allowed.cs", "// allowed in task 1\n"),
                    AgenticTurnStep.WriteTool("src/Allowed2.cs", "// second edit in task 1\n"),
                    AgenticTurnStep.TextReply("Task 1 finished both allowed edits.")
                ]);

                var t1Pause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-cp-bound",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Update Allowed.cs and Allowed2.cs."
                }), "Task 1 pause");
                var t1Id = ctx.NotNullOrWhiteSpace(JsonWire.GetString(t1Pause, "taskId"), "t1Id");
                var t1AppId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(t1Pause, "pendingApprovals")[0], "id", "approvalId"), "t1AppId");

                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = t1Id,
                    ["action"] = "resolve-approval",
                    ["approval-id"] = t1AppId,
                    ["decision"] = "allow_task"
                }), "allow_task on t1Id");

                var t1Done = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = t1Id,
                    ["connection-id"] = "conn-cp-bound",
                    ["resume"] = "true"
                }), "resume t1Id");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(t1Done, "taskStatus"), "completed"), "t1Id completed without second prompt");
                ctx.Equal(await File.ReadAllTextAsync(allowedPath1), "// allowed in task 1\n", "Allowed.cs updated");
                ctx.Equal(await File.ReadAllTextAsync(allowedPath2), "// second edit in task 1\n", "Allowed2.cs auto-allowed by allow_task");

                // Narrower Deny on src/Secret.cs overrides allow_task even inside t1Id!
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/Secret.cs", "// should be blocked\n"),
                    AgenticTurnStep.TextReply("Unreachable if thrown.")
                ]);
                var denyAttempt = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = t1Id,
                    ["connection-id"] = "conn-cp-bound",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Attempt Secret.cs in Task 1."
                });
                if (!denyAttempt.Ok)
                {
                    ctx.RequireError(denyAttempt, "permission_denied", "Narrower Deny rejected Secret.cs with permission_denied");
                }
                ctx.Equal(await File.ReadAllTextAsync(deniedPath), "// locked v1\n", "Narrower Deny overrode allow_task on src/Secret.cs");

                // Task 2 in same project MUST NOT inherit t1Id's allow_task grant!
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/Allowed.cs", "// task 2 must pause\n"),
                    AgenticTurnStep.TextReply("Task 2 done.")
                ]);
                var t2Pause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-cp-bound",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Update Allowed.cs in Task 2."
                }), "Task 2 pauses independently");
                ctx.NotEqual(JsonWire.GetString(t2Pause, "taskId"), t1Id, "Distinct Task 2 created");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(t2Pause, "taskStatus"), "awaiting_approval"), "Task 2 paused (allow_task did not leak across tasks)");
            })
    ];

    // ==================== TIER 3: 5 PAIRWISE CROSS-FEATURE INTERACTION TESTS (T3-18..T3-22) ====================

    public static IReadOnlyList<E2ETestCase> GetTier3Tests() =>
    [
        new(
            "T3-18",
            3,
            ["F17", "F18"],
            "Pairwise F17 Autonomy Policies x F18 Delegated Subagents: plan_first gates mutations while auto_within_project_scope propagates policy, telemetry, and stream activity",
            async ctx =>
            {
                var file = await WriteWorkspaceFileAsync(ctx, "src/SubPolicy.cs", "public class SubPolicy { public int Level => 1; }\n");
                var sha1 = ctx.ComputeFileSha256Hex(file);
                var pid = await ctx.CreateProjectAsync("PairwisePolicySubagentProj", ctx.WorkspaceDir);

                var planRun = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "plan_first",
                    ["prompt"] = "Explore @src/SubPolicy.cs, delegate a subagent review, and propose updates."
                }), "plan_first with subagent");
                var planTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(planRun, "taskId"), "planTaskId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(planRun, "taskStatus"), "awaiting_approval"), "plan_first paused before mutations");
                ctx.Equal(ctx.ComputeFileSha256Hex(file), sha1, "File untouched under plan_first");

                ctx.RequireOk(await ctx.BatchAsync("work-policy", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "set",
                    ["policy"] = "auto_within_project_scope"
                }), "escalate project policy to auto_within_project_scope");

                var autoRun = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["prompt"] = "Delegate a subagent check, update @src/SubPolicy.cs, and verify."
                }), "auto_within_project_scope prompt");
                var autoTaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(autoRun, "taskId"), "autoTaskId");
                var rootAgentId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(autoRun, "rootAgentRunId"), "rootAgentId");
                ctx.NotEqual(autoTaskId, planTaskId, "Distinct auto task created");

                var nested = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = autoTaskId,
                    ["action"] = "delegate",
                    ["parent-agent-run-id"] = rootAgentId,
                    ["role"] = "Policy Auditor",
                    ["objective"] = "Verify @src/SubPolicy.cs changes"
                }), "delegate nested Policy Auditor");
                var nestedId = ExtractDelegatedAgentId(ctx, nested, "nestedId");

                var agents = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = autoTaskId,
                    ["action"] = "list"
                }), "list agents"), "agents");
                var nestedObj = agents.First(a => JsonWire.GetString(a, "id", "agentRunId") == nestedId);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(nestedObj, "policy"), "auto_within_project_scope"), "Subagent inherited auto_within_project_scope");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(nestedObj, "reasoningTrace"), "Subagent recorded reasoningTrace");

                var stream = ctx.RequireOk(await ctx.BatchAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = autoTaskId
                }), "work-stream");
                ctx.Require(
                    JsonWire.GetArray(stream, "activities").Any(static a => JsonWire.TokenEquals(JsonWire.GetString(a, "kind"), "subagent")),
                    "work-stream includes subagent activity block");
            }),

        new(
            "T3-19",
            3,
            ["F16", "F19"],
            "Pairwise F16 Loopback Multi-Turn API Tool Loop x F19 Historical Revision Diffs across multiple overwrites and cold restart",
            async ctx =>
            {
                const string v1 = "namespace ParserLib;\npublic static class Parser\n{\n    public static int Parse(string s) => int.Parse(s);\n}\n";
                const string v2 = "namespace ParserLib;\npublic static class Parser\n{\n    public static int Parse(string s) => int.TryParse(s, out var n) ? n : 0;\n}\n";
                const string v3 = "namespace ParserLib;\npublic static class Parser\n{\n    public static int Parse(string s) => int.TryParse(s?.Trim(), out var n) ? n : -1;\n}\n";

                await WriteWorkspaceFileAsync(ctx, "src/Parser.cs", v1);
                var sha1 = BinaryFixtures.ComputeSha256Hex(Utf8NoBom.GetBytes(v1));
                var sha2 = BinaryFixtures.ComputeSha256Hex(Utf8NoBom.GetBytes(v2));
                var sha3 = BinaryFixtures.ComputeSha256Hex(Utf8NoBom.GetBytes(v3));

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("PairwiseApiRevisionDiffProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-parser-api",
                    ["name"] = "Parser OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-parser-loop"
                }), "save conn-parser-api");

                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/Parser.cs"),
                    AgenticTurnStep.WriteTool("src/Parser.cs", v2),
                    AgenticTurnStep.TextReply("Upgraded Parser to v2 TryParse.")
                ]);
                var r1 = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-parser-api",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Make @src/Parser.cs safe with TryParse."
                }), "turn 1 v1->v2");
                var tid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(r1, "threadId"), "tid");

                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/Parser.cs"),
                    AgenticTurnStep.WriteTool("src/Parser.cs", v3),
                    AgenticTurnStep.TextReply("Upgraded Parser to v3 Trim + fallback -1.")
                ]);
                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = tid,
                    ["connection-id"] = "conn-parser-api",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Trim input and return -1 on failure in @src/Parser.cs."
                }), "turn 2 v2->v3");

                await ctx.RestartAsync();

                var diff12 = ctx.RequireOk(await ctx.SingleAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Parser.cs",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2",
                    ["layout"] = "unified"
                }), "rev:1 vs rev:2 after cold restart");
                ctx.Equal(JsonWire.GetString(diff12, "leftSha256"), sha1, "rev:1 sha256 == v1");
                ctx.Equal(JsonWire.GetString(diff12, "rightSha256"), sha2, "rev:2 sha256 == v2");
                ctx.Contains(JsonWire.GetString(diff12, "unifiedDiffText"), "TryParse", "Unified diff shows v2 TryParse");

                var diff2Disk = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Parser.cs",
                    ["left"] = "rev:2",
                    ["right"] = "disk",
                    ["layout"] = "side_by_side"
                }), "rev:2 vs disk side_by_side");
                ctx.Equal(JsonWire.GetString(diff2Disk, "leftSha256"), sha2, "leftSha256 == v2");
                ctx.Equal(JsonWire.GetString(diff2Disk, "rightSha256"), sha3, "rightSha256 == v3");
                ctx.Require(JsonWire.GetArray(diff2Disk, "sideBySideRows").Count >= 4, "sideBySideRows populated");
            }),

        new(
            "T3-20",
            3,
            ["F19", "F16"],
            "Pairwise F19 work-tree @-Mention & Live Badges x F16 Offline work-prompt x F19 work-changes Revert",
            async ctx =>
            {
                const string calcV1 = "namespace CalcDemo;\npublic static class Calculator\n{\n    public static int Multiply(int a, int b) => a * b;\n}\n";
                var calcPath = await WriteWorkspaceFileAsync(ctx, "src/Calculator.cs", calcV1);
                await WriteWorkspaceFileAsync(ctx, "src/Helper.cs", "namespace CalcDemo;\npublic static class Helper {}\n");
                var shaV1 = ctx.ComputeFileSha256Hex(calcPath);

                var pid = await ctx.CreateProjectAsync("MentionPromptRevertProj", ctx.WorkspaceDir);
                var mention = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "mention",
                    ["relative-path"] = "src/Calculator.cs",
                    ["draft"] = "Refactor  and run verification.",
                    ["caret"] = "9"
                }), "insert @src/Calculator.cs mention");
                var composedPrompt = ctx.NotNullOrWhiteSpace(JsonWire.GetString(mention, "updatedDraft"), "composedPrompt");
                ctx.Contains(composedPrompt, "@src/Calculator.cs", "Draft contains @src/Calculator.cs");

                var promptRes = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = composedPrompt
                }), "run work-prompt with @-mention");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(promptRes, "taskId"), "taskId");
                ctx.NotEqual(ctx.ComputeFileSha256Hex(calcPath), shaV1, "Calculator.cs edited by work-prompt");

                var tree = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "tree"
                }), "work-tree after prompt");
                var calcNode = FindTreeNode(JsonWire.GetArray(tree, "nodes"), "src/Calculator.cs");
                ctx.Require(calcNode is not null, "src/Calculator.cs found in tree");
                ctx.Equal(JsonWire.GetBool(calcNode!.Value, "wasRead"), true, "src/Calculator.cs marked wasRead == true");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(calcNode.Value, "changeState"), "modified"), "src/Calculator.cs marked modified");
                ctx.Require((JsonWire.GetInt32(calcNode.Value, "linesAdded") ?? 0) > 0, "linesAdded > 0 on tree node");

                ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "revert-all"
                }), "revert-all");
                ctx.Equal(ctx.ComputeFileSha256Hex(calcPath), shaV1, "Calculator.cs restored to exact v1 SHA-256");

                var zeroDiff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Calculator.cs",
                    ["left"] = "rev:1",
                    ["right"] = "disk"
                }), "diff rev:1 vs reverted disk");
                ctx.Equal(JsonWire.GetInt32(zeroDiff, "linesAdded") ?? 0, 0, "0 linesAdded after revert");
                ctx.Equal(JsonWire.GetInt32(zeroDiff, "linesRemoved") ?? 0, 0, "0 linesRemoved after revert");
            }),

        new(
            "T3-21",
            3,
            ["F17", "F20"],
            "Pairwise F17 ask_before_edits_and_commands x F20 work-terminal Attention Queue, Approval Resolution, and Command Stream Resume",
            async ctx =>
            {
                var target = await WriteWorkspaceFileAsync(ctx, "src/RunnerTarget.cs", "public class RunnerTarget { public int V => 1; }\n");
                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("PairwiseAskTerminalProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-ask-term",
                    ["name"] = "Ask Terminal Loopback",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-ask-terminal"
                }), "save conn-ask-term");

                const string v2Text = "public class RunnerTarget { public int V => 2; }\n";
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/RunnerTarget.cs"),
                    AgenticTurnStep.WriteTool("src/RunnerTarget.cs", v2Text),
                    AgenticTurnStep.CommandTool(ctx.MockWorkerExe, ["--mock-worker", "--echo", "PairwiseCheckPassed_321", "--exit-code", "0"]),
                    AgenticTurnStep.TextReply("Both edit and check command completed after attention queue approval.")
                ]);

                var current = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-ask-term",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Read @src/RunnerTarget.cs, update it, and run verification check."
                }), "initial ask_before_edits_and_commands prompt");

                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(current, "taskId"), "taskId");
                var guardIterations = 0;
                while (JsonWire.TokenEquals(JsonWire.GetString(current, "taskStatus"), "awaiting_approval") && guardIterations++ < 5)
                {
                    var attn = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["task-id"] = taskId,
                        ["action"] = "attention"
                    }), $"attention check #{guardIterations}");
                    var pending = JsonWire.GetArray(attn, "pendingApprovals");
                    ctx.Require(pending.Count >= 1, "Attention queue surfaces pending approval");
                    var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(pending[0], "id", "approvalId"), "pending approvalId");

                    ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["task-id"] = taskId,
                        ["action"] = "resolve-approval",
                        ["approval-id"] = aid,
                        ["decision"] = "allow_project"
                    }), $"resolve approval #{guardIterations}");

                    current = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["task-id"] = taskId,
                        ["connection-id"] = "conn-ask-term",
                        ["resume"] = "true"
                    }), $"resume #{guardIterations}");
                }

                ctx.Require(guardIterations >= 1, "Paused at least once in attention queue");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(current, "taskStatus"), "completed"), "Task completed after resolving attention approvals");
                ctx.Equal(await File.ReadAllTextAsync(target), v2Text, "RunnerTarget.cs updated");

                var termStatus = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "status"
                }), "work-terminal status");
                ctx.Require(
                    JsonWire.GetArray(termStatus, "commands").Any(static c =>
                        (JsonWire.GetString(c, "stdoutText", "stdout") ?? string.Empty).Contains("PairwiseCheckPassed_321", StringComparison.Ordinal)),
                    "Command stdout captured in work-terminal");
            }),

        new(
            "T3-22",
            3,
            ["F18", "F20"],
            "Pairwise F18 Independent Per-Agent Stop x F20 Child-Process Tree Termination without aborting sibling subagent",
            async ctx =>
            {
                var pidDir = ctx.CreateSubdirectory("pids-t3-22");
                var workerPidFile = Path.Combine(pidDir, "worker.pid");
                var childPidFile = Path.Combine(pidDir, "grandchild.pid");
                var workerPid = 0;
                var grandchildPid = 0;

                try
                {
                    await WriteWorkspaceFileAsync(ctx, "README.md", "# Agent + Terminal Stop\n");
                    var pid = await ctx.CreateProjectAsync("PairwiseAgentProcessStopProj", ctx.WorkspaceDir);
                    var task = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                    {
                        ["action"] = "create",
                        ["project-id"] = pid,
                        ["title"] = "Agent Process Stop Task"
                    }), "create task"), "task");
                    var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(task, "id", "taskId"), "taskId");

                    ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                    {
                        ["action"] = "record", ["project-id"] = pid, ["capability"] = "command", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                    }), "grant command");

                    var subA = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["task-id"] = taskId,
                        ["action"] = "delegate",
                        ["role"] = "Subagent A (Slow)",
                        ["objective"] = "Long background job",
                        ["simulate-duration-ms"] = "5000",
                        ["wait"] = "false",
                        ["async"] = "true"
                    }, timeoutOverride: TimeSpan.FromSeconds(25)), "start Subagent A");
                    var subAId = ExtractDelegatedAgentId(ctx, subA, "subAId");

                    var prevCmd = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "preview",
                        ["project-id"] = pid,
                        ["task-id"] = taskId,
                        ["executable"] = ctx.MockWorkerExe,
                        ["expected-effects"] = "Run bounded E2E mock worker check",
                        ["timeout-ms"] = "30000",
                        ["args-json"] = JsonSerializer.Serialize(new[]
                        {
                            "--mock-worker",
                            "--pid-file", workerPidFile,
                            "--spawn-child", childPidFile,
                            "--sleep-ms", "30000"
                        })
                    }), "preview worker tree");
                    var cmdId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(prevCmd, "commandRunId"), "cmdId");
                    ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                    {
                        ["action"] = "start",
                        ["command-run-id"] = cmdId
                    }), "start worker tree");

                    workerPid = await ctx.WaitForPidFileAsync(workerPidFile, TimeSpan.FromSeconds(5));
                    grandchildPid = await ctx.WaitForPidFileAsync(childPidFile, TimeSpan.FromSeconds(5));

                    var subB = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["task-id"] = taskId,
                        ["action"] = "delegate",
                        ["role"] = "Subagent B (Fast)",
                        ["objective"] = "Quick README verification"
                    }), "delegate Subagent B");
                    var subBId = ExtractDelegatedAgentId(ctx, subB, "subBId");

                    ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["action"] = "stop",
                        ["agent-run-id"] = subAId
                    }), "stop Subagent A");

                    if (TestContext.IsProcessAlive(workerPid))
                    {
                        ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                        {
                            ["project-id"] = pid,
                            ["action"] = "stop",
                            ["command-run-id"] = cmdId
                        }), "stop command tree");
                    }

                    await ctx.AssertProcessExitedAsync(workerPid, TimeSpan.FromSeconds(4), "Worker PID exited");
                    await ctx.AssertProcessExitedAsync(grandchildPid, TimeSpan.FromSeconds(4), "Grandchild PID exited");

                    var finalB = await WaitForAgentTerminalStatusAsync(ctx, pid, subBId, TimeSpan.FromSeconds(5));
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(finalB, "status"), "completed"), "Subagent B completed cleanly");

                    var agents = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                    {
                        ["project-id"] = pid,
                        ["task-id"] = taskId,
                        ["action"] = "list"
                    }), "list agents"), "agents");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(agents.First(a => JsonWire.GetString(a, "id", "agentRunId") == subAId), "status"), "stopped"), "Subagent A stopped");
                    ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(agents.First(a => JsonWire.GetString(a, "id", "agentRunId") == subBId), "status"), "completed"), "Subagent B completed");
                }
                finally
                {
                    TestContext.TryKillProcessById(workerPid);
                    TestContext.TryKillProcessById(grandchildPid);
                }
            })
    ];

    // ==================== TIER 4: 5 REAL-WORLD END-TO-END SCENARIOS (T4-12..T4-16) ====================

    public static IReadOnlyList<E2ETestCase> GetTier4Tests() =>
    [
        new(
            "T4-12",
            4,
            ["F16", "F17", "F19", "F20"],
            "Coding repository refactor workflow: @-mentions, multi-file loopback edit, automated check command, unified/side-by-side code diff review, and selective single-file revert across restart",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "OrderApp.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>\n");
                const string orderV1 = "namespace OrderApp;\npublic sealed class OrderService\n{\n    public decimal Total(decimal sub) => sub * 1.05m;\n}\n";
                const string taxV1 = "namespace OrderApp;\npublic static class TaxRules\n{\n    public static decimal Rate => 0.05m;\n}\n";
                const string orderV2 = "namespace OrderApp;\npublic sealed class OrderService\n{\n    public decimal Total(decimal sub) => decimal.Round(sub * (1m + TaxRules.Rate), 2);\n}\n";
                const string taxV2 = "namespace OrderApp;\npublic static class TaxRules\n{\n    public static decimal Rate => 0.0825m;\n}\n";

                var orderPath = await WriteWorkspaceFileAsync(ctx, "src/OrderService.cs", orderV1);
                var taxPath = await WriteWorkspaceFileAsync(ctx, "src/TaxRules.cs", taxV1);

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("OrderRefactorScenario", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-refactor",
                    ["name"] = "Refactor OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-order-refactor"
                }), "save conn-refactor");

                var m1 = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "mention",
                    ["relative-path"] = "src/OrderService.cs",
                    ["draft"] = "Refactor ",
                    ["caret"] = "9"
                }), "mention OrderService.cs");
                var draft1 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(m1, "updatedDraft"), "draft1");
                var m2 = ctx.RequireOk(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["action"] = "mention",
                    ["relative-path"] = "src/TaxRules.cs",
                    ["draft"] = draft1 + " and ",
                    ["caret"] = (draft1.Length + 5).ToString(CultureInfo.InvariantCulture)
                }), "mention TaxRules.cs");
                var fullPrompt = ctx.NotNullOrWhiteSpace(JsonWire.GetString(m2, "updatedDraft"), "fullPrompt") + " then run unit tests.";

                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/OrderService.cs", "Reading OrderService.cs."),
                    AgenticTurnStep.ReadTool("src/TaxRules.cs", "Reading TaxRules.cs."),
                    AgenticTurnStep.WriteTool("src/OrderService.cs", orderV2, "Refactoring OrderService to use TaxRules.Rate."),
                    AgenticTurnStep.WriteTool("src/TaxRules.cs", taxV2, "Updating TaxRules.Rate."),
                    AgenticTurnStep.CommandTool(ctx.MockWorkerExe, ["--mock-worker", "--echo", "Build+Tests: 14 passed, 0 failed", "--exit-code", "0"]),
                    AgenticTurnStep.TextReply("Refactored OrderService and TaxRules; all 14 tests passed.")
                ]);

                var promptRes = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-refactor",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = fullPrompt
                }), "execute refactor work-prompt");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(promptRes, "taskId"), "taskId");

                var changes = ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "work-changes list");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(changes, "projectKind"), "coding"), "projectKind == coding");
                ctx.Equal(JsonWire.GetInt32(changes, "touchedFilesCount"), 2, "touchedFilesCount == 2");

                var orderDiff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/OrderService.cs",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2",
                    ["layout"] = "side_by_side"
                }), "OrderService side-by-side diff");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(orderDiff, "presentationKind"), "coding"), "presentationKind == coding");
                ctx.Require(JsonWire.GetArray(orderDiff, "sideBySideRows").Count >= 4, "sideBySideRows populated");

                var taxChange = JsonWire.GetArray(changes, "changes")
                    .First(static c => (JsonWire.GetString(c, "relativePath") ?? "").Replace('\\', '/').EndsWith("TaxRules.cs", StringComparison.OrdinalIgnoreCase));
                var taxChangeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taxChange, "changeId", "id"), "taxChangeId");

                ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "revert",
                    ["change-id"] = taxChangeId
                }), "selectively revert TaxRules.cs");

                await ctx.RestartAsync();
                ctx.Equal(await File.ReadAllTextAsync(orderPath), orderV2, "OrderService.cs kept refactored v2 across restart");
                ctx.Equal(await File.ReadAllTextAsync(taxPath), taxV1, "TaxRules.cs selectively reverted to v1 across restart");

                var term = ctx.RequireOk(await ctx.SingleAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "status"
                }), "work-terminal status post-restart");
                ctx.Require(
                    JsonWire.GetArray(term, "commands").Any(static c =>
                        (JsonWire.GetString(c, "stdoutText", "stdout") ?? "").Contains("14 passed", StringComparison.Ordinal)),
                    "Build+Tests output persisted across restart");
            }),

        new(
            "T4-13",
            4,
            ["F16", "F19"],
            "Prose/document workspace multi-draft evolution: 3 sequential article drafts, snapshot blobs, document-adapted diffs, image preview, and binary diff fallback across cold restart",
            async ctx =>
            {
                const string draft1 = "# Architecture Notes\n\nKittex unifies conversational chat and scoped project work in one calm window.\n";
                const string draft2 = "# Architecture Notes\n\nKittex unifies conversational chat and automated agentic Work loops with clear side-panel inspection.\n";
                const string draft3 = "# Architecture Notes\n\nKittex unifies conversational chat and automated agentic Work loops with side-panel inspection.\n\n## Recovery\n\nEvery revision snapshot survives cold restarts.\n";

                await WriteWorkspaceFileAsync(ctx, "outline.md", "- Introduction\n- Recovery\n");
                await WriteWorkspaceFileAsync(ctx, "drafts/article.md", draft1);
                var figPath = Path.Combine(ctx.WorkspaceDir, "figures", "diagram.png");
                Directory.CreateDirectory(Path.GetDirectoryName(figPath)!);
                File.WriteAllBytes(figPath, BinaryFixtures.Png1x1);

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("EditorialProseWorkspace", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-editorial",
                    ["name"] = "Editorial Claude",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-sonnet-4-20250514",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-ant-editorial"
                }), "save conn-editorial");

                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("drafts/article.md"),
                    AgenticTurnStep.WriteTool("drafts/article.md", draft2),
                    AgenticTurnStep.TextReply("Polished Draft 2.")
                ]);
                var t1 = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-editorial",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Revise @drafts/article.md to highlight side-panel inspection."
                }), "draft 1 -> draft 2");
                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(t1, "threadId"), "threadId");

                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("drafts/article.md"),
                    AgenticTurnStep.WriteTool("drafts/article.md", draft3),
                    AgenticTurnStep.TextReply("Added Recovery section in Draft 3.")
                ]);
                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = threadId,
                    ["connection-id"] = "conn-editorial",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Add a Recovery section to @drafts/article.md."
                }), "draft 2 -> draft 3");

                // Update figure to v2 BMP-in-PNG-slot or GIF bytes to verify binary diff on figure
                var stFig = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["path"] = "figures/diagram.png",
                    ["content-base64"] = Convert.ToBase64String(BinaryFixtures.Jpeg1x1)
                }), "stage figure update"), "stagedChange");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "write", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant write");
                ctx.RequireOk(await ctx.BatchAsync("work-commit", new Dictionary<string, string?>
                {
                    ["staged-id"] = JsonWire.GetString(stFig, "id", "stagedChangeId")
                }), "commit figure update");

                await ctx.RestartAsync();

                var changes = ctx.RequireOk(await ctx.SingleAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["action"] = "list"
                }), "work-changes document workspace");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(changes, "projectKind"), "document"), "Prose workspace detected as document");

                var diff12 = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "drafts/article.md",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2",
                    ["presentation"] = "auto"
                }), "diff Draft 1 vs Draft 2");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(diff12, "presentationKind"), "document"), "presentationKind == document");
                var docReadable12 = ctx.NotNullOrWhiteSpace(JsonWire.GetString(diff12, "documentReadableDiffText"), "documentReadableDiffText 1->2");
                ctx.Contains(docReadable12, "clear side-panel inspection", "Draft 2 phrase present in historical 1->2 diff");

                var diff1Disk = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "drafts/article.md",
                    ["left"] = "rev:1",
                    ["right"] = "disk"
                }), "diff Draft 1 vs Disk (Draft 3)");
                ctx.Contains(JsonWire.GetString(diff1Disk, "documentReadableDiffText"), "Every revision snapshot survives cold restarts", "Draft 3 section present");

                var figDiff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "figures/diagram.png",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2"
                }), "binary diff on diagram.png");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(figDiff, "presentationKind"), "binary"), "diagram.png diff uses binary presentation");
            }),

        new(
            "T4-14",
            4,
            ["F16", "F18", "F19"],
            "Multi-provider workspace continuity: OpenAI Turn 1 + Anthropic Turn 2 with delegated subagent + Mock Codex Turn 3 in one thread across cold restart",
            async ctx =>
            {
                const string specV1 = "# Multi-Provider Spec\nStep 0: Initial seed.\n";
                const string specV2 = "# Multi-Provider Spec\nStep 1: OpenAI drafted architecture.\n";
                const string specV3 = "# Multi-Provider Spec\nStep 1: OpenAI drafted architecture.\nStep 2: Anthropic refined invariants.\n";
                await WriteWorkspaceFileAsync(ctx, "docs/spec.md", specV1);

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("MultiProviderContinuityProj", ctx.WorkspaceDir);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "mp-openai",
                    ["name"] = "MP OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-mp-openai"
                }), "save mp-openai");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "mp-anthropic",
                    ["name"] = "MP Anthropic",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-sonnet-4-20250514",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-mp-anthropic"
                }), "save mp-anthropic");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "mp-codex",
                    ["name"] = "MP Mock Codex",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription"
                }), "save mp-codex");

                // Turn 1: OpenAI
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("docs/spec.md", inTok: 30, outTok: 10),
                    AgenticTurnStep.WriteTool("docs/spec.md", specV2, inTok: 40, outTok: 15),
                    AgenticTurnStep.TextReply("OpenAI Turn 1 complete.", inTok: 50, outTok: 12)
                ]);
                var turn1 = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "mp-openai",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Draft Step 1 in @docs/spec.md."
                }), "Turn 1 OpenAI");
                var threadId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(turn1, "threadId"), "threadId");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(turn1, "taskId"), "taskId");

                // Turn 2: Anthropic + delegated subagent
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("docs/spec.md", "Anthropic reading specV2.", inTok: 38, outTok: 14),
                    AgenticTurnStep.WriteTool("docs/spec.md", specV3, "Anthropic appending Step 2.", inTok: 46, outTok: 20),
                    AgenticTurnStep.TextReply("Anthropic Turn 2 complete.", inTok: 54, outTok: 16)
                ]);
                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = threadId,
                    ["task-id"] = taskId,
                    ["connection-id"] = "mp-anthropic",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Append Step 2 to @docs/spec.md."
                }), "Turn 2 Anthropic");

                controller.SetScript([AgenticTurnStep.TextReply("Subagent invariant check passed.", "Verified Step 1 & Step 2.", inTok: 25, outTok: 10)]);
                var subResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "delegate",
                    ["connection-id"] = "mp-anthropic",
                    ["model"] = "claude-sonnet-4-20250514",
                    ["role"] = "Anthropic Spec Verifier",
                    ["objective"] = "Verify @docs/spec.md invariants"
                }), "delegate Anthropic subagent");
                var subId = ExtractDelegatedAgentId(ctx, subResp, "subId");
                await WaitForAgentTerminalStatusAsync(ctx, pid, subId, TimeSpan.FromSeconds(5));

                // Turn 3: Mock Codex
                var (codexDir, codexCmd, _) = CreateMockCodexBin(
                    ctx,
                    "mp-codex-turn3",
                    [
                        new MockCodexApprovalItem("item/commandExecution/requestApproval", "mp_cmd_1", Command: "dotnet --info", Cwd: ctx.WorkspaceDir, Reason: "Verify build env")
                    ],
                    assistantReply: "Codex Turn 3 verified workspace.");

                ctx.RequireOk(await RunSingleWithCodexAsync(ctx, codexDir, codexCmd, "work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = threadId,
                    ["task-id"] = taskId,
                    ["connection-id"] = "mp-codex",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Verify @docs/spec.md with Codex."
                }), "Turn 3 Mock Codex");

                await ctx.RestartAsync();

                var stream = ctx.RequireOk(await ctx.SingleAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["thread-id"] = threadId,
                    ["task-id"] = taskId
                }), "work-stream post-restart");
                ctx.Require(JsonWire.GetArray(stream, "turns").Count >= 6, "All 3 user+assistant turn pairs persisted in unified stream");

                var agents = JsonWire.GetArray(ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["action"] = "list"
                }), "work-agents post-restart"), "agents");
                var claudeSub = agents.First(a => JsonWire.GetString(a, "id", "agentRunId") == subId);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(claudeSub, "provider"), "anthropic"), "Anthropic provider badge preserved");
                var tot = JsonWire.GetInt64(claudeSub, "totalTokens") ?? 0;
                ctx.Require(tot > 0 && tot == (JsonWire.GetInt64(claudeSub, "inputTokens") ?? 0) + (JsonWire.GetInt64(claudeSub, "outputTokens") ?? 0), "Token accounting exact");

                var diff13 = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "docs/spec.md",
                    ["left"] = "rev:1",
                    ["right"] = "rev:3"
                }), "diff rev:1 vs rev:3");
                ctx.Contains(JsonWire.GetString(diff13, "unifiedDiffText"), "Step 2: Anthropic refined invariants.", "Historical rev:1 vs rev:3 diff exact");
            }),

        new(
            "T4-15",
            4,
            ["F16", "F17", "F19", "F20"],
            "Progressive autonomy escalation (plan_first -> ask_before_edits_and_commands -> auto_within_project_scope) while honoring narrower Deny grant and blocking external junction",
            async ctx =>
            {
                var mainFile = await WriteWorkspaceFileAsync(ctx, "src/Main.cs", "public class MainApp { public int Step => 0; }\n");
                var secretFile = await WriteWorkspaceFileAsync(ctx, "config/prod.secret", "MASTER_TOKEN=keep_safe_1\n");
                var extFile = Path.Combine(ctx.ExternalDir, "outside.txt");
                await File.WriteAllTextAsync(extFile, "EXTERNAL_UNTOUCHED", Utf8NoBom);

                var mainSha0 = ctx.ComputeFileSha256Hex(mainFile);
                var secretSha0 = ctx.ComputeFileSha256Hex(secretFile);
                var extSha0 = ctx.ComputeFileSha256Hex(extFile);

                Directory.CreateDirectory(Path.Combine(ctx.WorkspaceDir, "links"));
                ctx.CreateDirectoryJunction(Path.Combine(ctx.WorkspaceDir, "links", "escape"), ctx.ExternalDir);

                var controller = new AgenticLoopbackController(ctx.StartLoopbackServer());
                var pid = await ctx.CreateProjectAsync("ProgressiveAutonomyProj", ctx.WorkspaceDir);

                // Narrower subpath deny grant on "config"
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record",
                    ["project-id"] = pid,
                    ["capability"] = "write",
                    ["scope-kind"] = "project_scope",
                    ["scope-path"] = "config",
                    ["decision"] = "deny"
                }), "record narrower deny on config");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-escalation",
                    ["name"] = "Escalation OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = controller.Server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-escalation"
                }), "save conn-escalation");

                // Stage 1: plan_first -> pauses with zero mutations
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("src/Main.cs"),
                    AgenticTurnStep.WriteTool("src/Main.cs", "public class MainApp { public int Step => 1; }\n"),
                    AgenticTurnStep.TextReply("Planned Step 1.")
                ]);
                var s1 = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-escalation",
                    ["policy"] = "plan_first",
                    ["prompt"] = "Plan update to @src/Main.cs."
                }), "Stage 1 plan_first");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(s1, "taskStatus"), "awaiting_approval"), "Stage 1 paused at plan");
                ctx.Equal(ctx.ComputeFileSha256Hex(mainFile), mainSha0, "Stage 1 zero mutation");

                // Stage 2: ask_before_edits_and_commands -> pause -> attention -> allow_once -> resume
                const string mainV2 = "public class MainApp { public int Step => 2; }\n";
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/Main.cs", mainV2),
                    AgenticTurnStep.TextReply("Completed Step 2 after approval.")
                ]);
                var s2Pause = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-escalation",
                    ["policy"] = "ask_before_edits_and_commands",
                    ["prompt"] = "Apply Step 2 to @src/Main.cs."
                }), "Stage 2 pause");
                var s2TaskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(s2Pause, "taskId"), "s2TaskId");
                var attn = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = s2TaskId, ["action"] = "attention"
                }), "Stage 2 attention");
                var aid = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.GetArray(attn, "pendingApprovals")[0], "id", "approvalId"), "aid");
                ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = s2TaskId, ["action"] = "resolve-approval", ["approval-id"] = aid, ["decision"] = "allow_once"
                }), "Stage 2 allow_once");
                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = s2TaskId, ["connection-id"] = "conn-escalation", ["resume"] = "true"
                }), "Stage 2 resume");
                ctx.Equal(await File.ReadAllTextAsync(mainFile), mainV2, "Stage 2 wrote mainV2");

                // Stage 3: auto_within_project_scope -> auto-runs allowed edit + command, still blocks config/prod.secret & links/escape/outside.txt
                const string mainV3 = "public class MainApp { public int Step => 3; }\n";
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("src/Main.cs", mainV3),
                    AgenticTurnStep.CommandTool(ctx.MockWorkerExe, ["--mock-worker", "--echo", "Stage3AutoCheckOk", "--exit-code", "0"]),
                    AgenticTurnStep.TextReply("Stage 3 in-scope auto completed.")
                ]);
                var s3Ok = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-escalation",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Auto-apply Step 3 to @src/Main.cs and run check."
                }), "Stage 3 valid auto");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(s3Ok, "taskStatus"), "completed"), "Stage 3 completed");
                ctx.Equal(await File.ReadAllTextAsync(mainFile), mainV3, "Stage 3 wrote mainV3");

                var callsBeforeConfigDeny = controller.StreamCallCount;
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("config/prod.secret", "HACKED"),
                    AgenticTurnStep.TextReply("Denied by narrower config grant.")
                ]);
                var configDenyAttempt = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-escalation",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Attempt protected config write."
                });
                ctx.Require(controller.StreamCallCount > callsBeforeConfigDeny, "Loopback model invoked before narrower config deny");
                if (!configDenyAttempt.Ok)
                {
                    RequireNonUnknownCommandError(ctx, configDenyAttempt, "Narrower config deny returned structured error");
                }
                else
                {
                    ctx.Equal(JsonWire.GetInt32(configDenyAttempt.Data, "touchedFilesCount") ?? 0, 0, "Zero files touched when blocked by narrower config deny");
                }
                ctx.Equal(ctx.ComputeFileSha256Hex(secretFile), secretSha0, "config/prod.secret still protected by narrower deny grant");

                var callsBeforeJunc = controller.StreamCallCount;
                controller.SetScript(
                [
                    AgenticTurnStep.WriteTool("links/escape/outside.txt", "ESCAPED"),
                    AgenticTurnStep.TextReply("Blocked junction escape.")
                ]);
                var juncAttempt = await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-escalation",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Attempt junction escape."
                });
                ctx.Require(controller.StreamCallCount > callsBeforeJunc, "Loopback model invoked before junction escape block");
                if (!juncAttempt.Ok)
                {
                    ctx.RequireError(juncAttempt, "outside_workspace_scope", "Junction escape failed with outside_workspace_scope");
                }
                else
                {
                    ctx.Equal(JsonWire.GetInt32(juncAttempt.Data, "touchedFilesCount") ?? 0, 0, "Zero files touched on junction escape");
                }
                ctx.Equal(ctx.ComputeFileSha256Hex(extFile), extSha0, "External target behind junction untouched");
            }),

        new(
            "T4-16",
            4,
            ["F16", "F17", "F18", "F19", "F20"],
            "Canonical m5-agent-accept end-to-end single-prompt workflow, simulated mid-run crash reconciliation (executionCount == 1), SQLite schema invariants, and headless --ui-self-check",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "KittexAcceptDemo.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>\n");
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Acceptance Demo\nVerify end-to-end Milestone 5 Work workflow.\n");
                var workerFile = await WriteWorkspaceFileAsync(
                    ctx,
                    "src/Worker.cs",
                    "namespace AcceptDemo;\npublic sealed class Worker\n{\n    public string Execute() => \"v1\";\n}\n");
                var shaBaseline = ctx.ComputeFileSha256Hex(workerFile);

                var pid = await ctx.CreateProjectAsync("CanonicalM5AcceptanceProj", ctx.WorkspaceDir);

                // (1) Single natural-language Work prompt via deterministic offline ScriptedWorkAgent
                var acceptRun = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Explore the project, delegate a subagent code review, update @src/Worker.cs with telemetry, and run a verification check."
                }), "canonical m5-agent-accept single prompt");

                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(acceptRun, "taskId"), "taskId");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(acceptRun, "taskStatus"), "completed"), "Single-prompt workflow completed");
                ctx.Require((JsonWire.GetInt32(acceptRun, "subagentsCount") ?? 0) >= 1, "Delegated >= 1 subagent");
                ctx.Require((JsonWire.GetInt32(acceptRun, "touchedFilesCount") ?? 0) >= 1, "Touched >= 1 file");
                ctx.Require((JsonWire.GetInt32(acceptRun, "totalLinesAdded") ?? 0) > 0, "totalLinesAdded > 0");
                ctx.NotEqual(ctx.ComputeFileSha256Hex(workerFile), shaBaseline, "src/Worker.cs updated on disk");

                var stream = ctx.RequireOk(await ctx.BatchAsync("work-stream", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId
                }), "work-stream");
                ctx.Require(JsonWire.GetArray(stream, "turns").Count >= 2, "Unified stream turns populated");
                ctx.Require(JsonWire.GetArray(stream, "activities").Count >= 4, "Unified stream activities populated");

                var diff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["relative-path"] = "src/Worker.cs",
                    ["left"] = "rev:1",
                    ["right"] = "rev:2",
                    ["layout"] = "unified"
                }), "compare prior file revisions");
                ctx.Equal(JsonWire.GetString(diff, "leftSha256"), shaBaseline, "rev:1 baseline SHA-256 preserved");
                ctx.NotNullOrWhiteSpace(JsonWire.GetString(diff, "unifiedDiffText"), "Revision diff text non-empty");

                // (2) Simulate mid-run crash window on follow-up steps + cold restart + reconcile & resume
                var sLandedId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Crash Recovery Write", ["kind"] = "write", ["target-path"] = "src/Recovered.cs", ["operation-id"] = "op-accept-rec-1"
                }), "add sLanded"), "step"), "id", "stepId"), "sLandedId");
                var sPendingId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Post-Restart Write", ["kind"] = "write", ["target-path"] = "src/PostRestart.cs", ["operation-id"] = "op-accept-rec-2"
                }), "add sPending"), "step"), "id", "stepId"), "sPendingId");

                const string landedContent = "namespace AcceptDemo;\npublic static class Recovered {}\n";
                const string postRestartContent = "namespace AcceptDemo;\npublic static class PostRestart {}\n";
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "write", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant write");
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = sLandedId, ["operation-id"] = "op-accept-rec-1", ["path"] = "src/Recovered.cs", ["content"] = landedContent
                }), "stage sLanded");
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = sPendingId, ["operation-id"] = "op-accept-rec-2", ["path"] = "src/PostRestart.cs", ["content"] = postRestartContent
                }), "stage sPending");

                await ctx.RestartAsync();
                await WriteWorkspaceFileAsync(ctx, "src/Recovered.cs", landedContent);
                var wsDb = Path.Combine(ctx.ProfileDir, "workspace.db");
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                sqlite.MarkTaskAndStepsRunningForCrashSimulation(wsDb, taskId, sLandedId, sPendingId);

                var recon = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile", ["task-id"] = taskId
                }), "reconcile after cold restart");
                ctx.Require(
                    JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(recon, "reconciledFromDiskStepIds"), "id", "stepId").Contains(sLandedId, StringComparer.Ordinal),
                    "sLanded reconciled from disk");

                ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "resume", ["task-id"] = taskId
                }), "resume after reconcile");
                ctx.Equal(await File.ReadAllTextAsync(Path.Combine(ctx.WorkspaceDir, "src", "PostRestart.cs")), postRestartContent, "PostRestart.cs committed on resume");

                var finalTask = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get", ["task-id"] = taskId
                }), "get final task"), "task");
                foreach (var st in JsonWire.GetArray(finalTask, "steps").Where(static s => JsonWire.TokenEquals(JsonWire.GetString(s, "status"), "completed")))
                {
                    ctx.Equal(JsonWire.GetInt32(st, "executionCount"), 1, "Completed step executionCount == 1");
                }

                await ctx.RestartAsync();
                ctx.Equal(sqlite.QueryInt64(wsDb, "PRAGMA user_version;"), 3L, "workspace.db PRAGMA user_version == 3");
                ctx.Equal(sqlite.QueryInt64(Path.Combine(ctx.ProfileDir, "conversations.db"), "PRAGMA user_version;"), 4L, "conversations.db PRAGMA user_version == 4");

                // (3) Headless Avalonia --ui-self-check verification
                var (uiExit, uiStdout, uiStderr) = await RunUiSelfCheckAsync(ctx);
                ctx.Equal(uiExit, 0, $"Kittex.exe --ui-self-check must exit 0. Stdout: {uiStdout} Stderr: {uiStderr}");
            }),

        new(
            "T4-17",
            4,
            ["F1", "F2", "F3", "F16"],
            "m5-composer-model-thinking CLI & E2E: connection-catalog presets/save/get/refresh across cold restart + origin-mismatch guard + outbound thinking/reasoning wire payloads across OpenAI, Codex, Anthropic, Gemini, and Grok/Compatible",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# Model Catalog & Thinking Effort E2E\n");
                var pid = await ctx.CreateProjectAsync("ModelThinkingE2EProj", ctx.WorkspaceDir);
                var server = ctx.StartLoopbackServer();
                var controller = new AgenticLoopbackController(server);

                // (1) connection-catalog --action presets across all providers + capability matrix
                var presetOpenAi52 = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "openai",
                    ["model"] = "gpt-5.2"
                }), "presets openai gpt-5.2");
                var openAiCurated = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(presetOpenAi52, "curatedModels"));
                ctx.Require(openAiCurated.Contains("gpt-5.2", StringComparer.Ordinal) && openAiCurated.Contains("o3", StringComparer.Ordinal), "OpenAI curated presets include gpt-5.2 and o3");
                var openAi52Efforts = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(presetOpenAi52, "supportedThinkingEfforts"));
                ctx.Equal(string.Join(",", openAi52Efforts), "default,off,low,medium,high,extra_high", "gpt-5.2 supports default..extra_high including off");

                var presetOpenAiO3 = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "openai",
                    ["model"] = "o3"
                }), "presets openai o3");
                ctx.Equal(
                    string.Join(",", JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(presetOpenAiO3, "supportedThinkingEfforts"))),
                    "default,low,medium,high",
                    "o3 supports default,low,medium,high without off or extra_high");

                var presetOpenAi41 = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1"
                }), "presets openai gpt-4.1");
                ctx.Equal(JsonWire.GetArray(presetOpenAi41, "supportedThinkingEfforts").Count, 0, "gpt-4.1 has empty supportedThinkingEfforts");

                var presetCodex = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5.2-codex"
                }), "presets codex gpt-5.2-codex");
                ctx.Equal(
                    string.Join(",", JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(presetCodex, "supportedThinkingEfforts"))),
                    "default,low,medium,high,extra_high",
                    "gpt-5.2-codex supports default,low,medium,high,extra_high");

                var presetClaude = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-sonnet-4-5"
                }), "presets anthropic claude-sonnet-4-5");
                ctx.Equal(
                    string.Join(",", JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(presetClaude, "supportedThinkingEfforts"))),
                    "default,off,low,medium,high,extra_high",
                    "claude-sonnet-4-5 supports default..extra_high");

                var presetHaiku = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-3-5-haiku-latest"
                }), "presets anthropic claude-3-5-haiku-latest");
                ctx.Equal(JsonWire.GetArray(presetHaiku, "supportedThinkingEfforts").Count, 0, "claude-3-5-haiku-latest has empty supportedThinkingEfforts");

                var presetGeminiPro = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "gemini",
                    ["model"] = "gemini-2.5-pro"
                }), "presets gemini gemini-2.5-pro");
                ctx.Equal(
                    string.Join(",", JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(presetGeminiPro, "supportedThinkingEfforts"))),
                    "default,off,low,medium,high,extra_high",
                    "gemini-2.5-pro supports default..extra_high");

                var presetDeepSeek = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "deepseek",
                    ["model"] = "deepseek-reasoner"
                }), "presets deepseek deepseek-reasoner");
                ctx.Equal(
                    string.Join(",", JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(presetDeepSeek, "supportedThinkingEfforts"))),
                    "default,low,medium,high",
                    "deepseek-reasoner supports default,low,medium,high");

                var presetGrok = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "grok",
                    ["model"] = "grok-3-mini"
                }), "presets grok grok-3-mini");
                ctx.Equal(
                    string.Join(",", JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(presetGrok, "supportedThinkingEfforts"))),
                    "default,off,low,medium,high",
                    "grok-3-mini supports default,off,low,medium,high");

                var presetCompatReasoner = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "compatible",
                    ["model"] = "qwq-32b"
                }), "presets compatible qwq-32b");
                ctx.Equal(
                    string.Join(",", JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(presetCompatReasoner, "supportedThinkingEfforts"))),
                    "default,off,low,medium,high",
                    "compatible qwq-32b supports default,off,low,medium,high");

                var presetClaudeCode = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "presets",
                    ["provider"] = "claude-code"
                }), "presets claude-code");
                ctx.Equal(JsonWire.GetArray(presetClaudeCode, "supportedThinkingEfforts").Count, 0, "claude-code has empty supportedThinkingEfforts");

                // Reject invalid --thinking-effort on connection-save
                ctx.RequireError(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-bad-effort",
                    ["name"] = "Invalid Effort",
                    ["provider"] = "openai",
                    ["model"] = "gpt-5.2",
                    ["thinking-effort"] = "ultra_turbo_invalid"
                }), "invalid_argument", "Invalid --thinking-effort rejected with invalid_argument");

                // (2) connection-save --thinking-effort + connection-catalog --action save + cold process restart + connection-catalog --action get
                var savedOpenAi = ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-oai",
                    ["name"] = "Thinking OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-5.2",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-think-oai-secret",
                    ["thinking-effort"] = "extra_high"
                }), "save conn-think-oai");
                ctx.Equal(JsonWire.GetString(savedOpenAi, "thinkingEffort"), "extra_high", "Saved connection DTO exposes thinkingEffort == extra_high");
                ctx.Equal(JsonWire.GetArray(savedOpenAi, "supportedThinkingEfforts").Count, 6, "Saved gpt-5.2 DTO exposes 6 supportedThinkingEfforts");

                var catSaved = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "save",
                    ["connection-id"] = "conn-think-oai",
                    ["models"] = "[\"gpt-5.3-custom\",\"o3\",\"gpt-5.3-custom\"]"
                }), "connection-catalog save");
                ctx.Equal(
                    string.Join(",", JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(catSaved, "discoveredModels"))),
                    "gpt-5.3-custom,o3",
                    "Deduplicated discoveredModels in catalog save");

                await ctx.RestartAsync();

                var listedAfterRestart = JsonWire.GetArray(
                    ctx.RequireOk(await ctx.SingleAsync("connection-list", null), "connection-list post-restart"),
                    "connections");
                var listedOai = listedAfterRestart.First(static c => JsonWire.GetString(c, "id") == "conn-think-oai");
                ctx.Equal(JsonWire.GetString(listedOai, "thinkingEffort"), "extra_high", "thinkingEffort persisted across cold process restart");

                var catAfterRestart = ctx.RequireOk(await ctx.SingleAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "get",
                    ["connection-id"] = "conn-think-oai"
                }), "connection-catalog get post-restart");
                var mergedAfterRestart = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(catAfterRestart, "mergedModels"));
                ctx.Equal(mergedAfterRestart[0], "gpt-5.2", "mergedModels[0] is connection.Model (gpt-5.2)");
                ctx.Equal(mergedAfterRestart[1], "gpt-5.3-custom", "mergedModels[1] is first discovered model (gpt-5.3-custom)");
                ctx.Equal(mergedAfterRestart[2], "o3", "mergedModels[2] is second discovered model (o3)");
                ctx.Require((JsonWire.GetInt64(catAfterRestart, "fetchedUtc") ?? 0) > 0, "fetchedUtc persisted across cold restart");

                // (3) connection-catalog --action refresh against loopback /v1/models + cross-origin redirect block
                controller.ConfigureCapabilities(toolsSupported: true, "gpt-5.4-discovered", "gpt-5.2", "o4-mini");
                var refreshedOai = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "refresh",
                    ["connection-id"] = "conn-think-oai"
                }), "connection-catalog refresh openai");
                var refreshedDiscovered = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(refreshedOai, "discoveredModels"));
                ctx.Equal(string.Join(",", refreshedDiscovered), "gpt-5.4-discovered,gpt-5.2,o4-mini", "Refreshed discoveredModels from loopback /v1/models");
                var refreshedMerged = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(refreshedOai, "mergedModels"));
                ctx.Equal(refreshedMerged[0], "gpt-5.2", "Refreshed mergedModels[0] keeps active connection.Model first");
                ctx.Equal(refreshedMerged[1], "gpt-5.4-discovered", "Refreshed mergedModels[1] places discovered model before curated presets");

                // Cross-origin 302 redirect on connection-catalog refresh must be blocked with origin_mismatch without leaking credentials
                var redirectServer = ctx.StartLoopbackServer();
                var evilTargetServer = ctx.StartLoopbackServer();
                redirectServer.ConfigureRedirect(302, evilTargetServer.BaseUrl + "/v1/models");
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-redir-guard",
                    ["name"] = "Redirect Guard",
                    ["provider"] = "openai",
                    ["model"] = "gpt-5.2",
                    ["endpoint-url"] = redirectServer.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-never-leak-across-origin"
                }), "save conn-redir-guard");
                ctx.RequireError(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "refresh",
                    ["connection-id"] = "conn-redir-guard"
                }), "origin_mismatch", "Cross-origin 302 redirect blocked during connection-catalog refresh");
                ctx.Equal(evilTargetServer.Requests.Count, 0, "Zero requests reached cross-origin redirect target");

                // (4) Outbound wire payloads across providers through Kittex.exe --cli
                // 4a. OpenAI /v1/responses: gpt-5.2 + extra_high -> reasoning.effort == "xhigh"; gpt-4.1 -> omits reasoning
                server.ClearRequests();
                controller.SetScript([AgenticTurnStep.TextReply("OpenAI xhigh complete.")]);
                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-think-oai",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Verify OpenAI xhigh reasoning payload."
                }), "work-prompt openai xhigh");
                var oaiPost = server.Requests.Last(static r => r.Method == "POST" && r.Path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase));
                using (var oaiDoc = JsonDocument.Parse(oaiPost.Body))
                {
                    ctx.Equal(
                        oaiDoc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString(),
                        "xhigh",
                        "OpenAI /v1/responses emitted reasoning.effort == 'xhigh'");
                }

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-oai",
                    ["name"] = "Thinking OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["thinking-effort"] = "high"
                }), "switch conn-think-oai to non-reasoning gpt-4.1");
                server.ClearRequests();
                controller.SetScript([AgenticTurnStep.TextReply("OpenAI gpt-4.1 complete.")]);
                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-think-oai",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Verify gpt-4.1 omits reasoning."
                }), "work-prompt openai gpt-4.1");
                var oai41Post = server.Requests.Last(static r => r.Method == "POST" && r.Path.EndsWith("/responses", StringComparison.OrdinalIgnoreCase));
                using (var oai41Doc = JsonDocument.Parse(oai41Post.Body))
                {
                    ctx.Require(
                        !oai41Doc.RootElement.TryGetProperty("reasoning", out _),
                        "OpenAI /v1/responses omitted reasoning block on non-reasoning gpt-4.1");
                }

                // 4b. Anthropic /v1/messages: claude-sonnet-4-5 + high -> thinking.budget_tokens == 10000 & signed thinking replay on Turn 2
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-ant",
                    ["name"] = "Thinking Claude",
                    ["provider"] = "anthropic",
                    ["model"] = "claude-sonnet-4-5",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "sk-ant-think-secret",
                    ["thinking-effort"] = "high"
                }), "save conn-think-ant");
                server.ClearRequests();
                controller.SetScript(
                [
                    AgenticTurnStep.ReadTool("README.md", "Inspecting README with signed Claude thinking."),
                    AgenticTurnStep.TextReply("Anthropic multi-turn thinking complete.", "Synthesizing final answer.")
                ]);
                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-think-ant",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Read @README.md with Anthropic extended thinking."
                }), "work-prompt anthropic high");
                var antPosts = server.Requests
                    .Where(static r => r.Method == "POST" && r.Path.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                ctx.Equal(antPosts.Length, 2, "Anthropic multi-turn work-prompt issued 2 /v1/messages POSTs");
                using (var antDoc1 = JsonDocument.Parse(antPosts[0].Body))
                {
                    var thinkingEl = antDoc1.RootElement.GetProperty("thinking");
                    ctx.Equal(thinkingEl.GetProperty("type").GetString(), "enabled", "Anthropic thinking.type == 'enabled'");
                    var budget = thinkingEl.GetProperty("budget_tokens").GetInt32();
                    var maxTok = antDoc1.RootElement.GetProperty("max_tokens").GetInt32();
                    ctx.Equal(budget, 10000, "Anthropic high thinking.budget_tokens == 10000");
                    ctx.Require(maxTok > budget, $"Anthropic max_tokens ({maxTok}) > budget_tokens ({budget})");
                }
                using (var antDoc2 = JsonDocument.Parse(antPosts[1].Body))
                {
                    var replayedAssistant = antDoc2.RootElement
                        .GetProperty("messages")
                        .EnumerateArray()
                        .Last(static m => m.GetProperty("role").GetString() == "assistant");
                    var firstBlock = replayedAssistant.GetProperty("content")[0];
                    ctx.Equal(firstBlock.GetProperty("type").GetString(), "thinking", "Turn 2 assistant content[0] replayed thinking block before tool_use");
                    ctx.Equal(firstBlock.GetProperty("thinking").GetString(), "Inspecting README with signed Claude thinking.", "Replayed thinking text exact");
                    ctx.Contains(firstBlock.GetProperty("signature").GetString(), "sig_turn_", "Replayed signature preserved");
                }

                // 4c. Gemini :streamGenerateContent: gemini-2.5-pro off -> thinkingBudget 128 + thought skipped in Chat; high -> 8192 in Work
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-gem",
                    ["name"] = "Thinking Gemini",
                    ["provider"] = "gemini",
                    ["model"] = "gemini-2.5-pro",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "gem-think-secret",
                    ["thinking-effort"] = "off"
                }), "save conn-think-gem off");
                server.ClearRequests();
                controller.SetScript([AgenticTurnStep.TextReply("Visible Gemini Chat Answer.", "HIDDEN_GEMINI_THOUGHT_DO_NOT_LEAK")]);
                var gemChat = ctx.RequireOk(await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-gem",
                    ["prompt"] = "Test Gemini off clamp and thought filtering."
                }), "endpoint-stream gemini off");
                var gemReply = ctx.NotNullOrWhiteSpace(JsonWire.GetString(gemChat, "replyText"), "gemReply");
                ctx.Equal(gemReply, "Visible Gemini Chat Answer.", "Gemini Chat replyText excluded thought=true part");
                ctx.DoesNotContain(gemReply, "HIDDEN_GEMINI_THOUGHT_DO_NOT_LEAK", "Hidden Gemini thought never leaked into Chat reply");
                var gemOffPost = server.Requests.Last(static r => r.Method == "POST" && r.Path.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase));
                using (var gemOffDoc = JsonDocument.Parse(gemOffPost.Body))
                {
                    ctx.Equal(
                        gemOffDoc.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32(),
                        128,
                        "gemini-2.5-pro off clamped thinkingBudget to 128");
                }

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-gem",
                    ["name"] = "Thinking Gemini",
                    ["provider"] = "gemini",
                    ["model"] = "gemini-2.5-pro",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["thinking-effort"] = "high"
                }), "update conn-think-gem high");
                server.ClearRequests();
                controller.SetScript([AgenticTurnStep.TextReply("Gemini Work High Answer.", "Gemini Work Thought.")]);
                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-think-gem",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Test Gemini high thinkingBudget in Work."
                }), "work-prompt gemini high");
                var gemHighPost = server.Requests.Last(static r => r.Method == "POST" && r.Path.Contains(":streamGenerateContent", StringComparison.OrdinalIgnoreCase));
                using (var gemHighDoc = JsonDocument.Parse(gemHighPost.Body))
                {
                    ctx.Equal(
                        gemHighDoc.RootElement.GetProperty("generationConfig").GetProperty("thinkingConfig").GetProperty("thinkingBudget").GetInt32(),
                        8192,
                        "gemini-2.5-pro high emitted thinkingBudget == 8192");
                }

                // 4d. Grok & Compatible /v1/chat/completions: reasoning_effort emitted on Chat & Work
                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-grok",
                    ["name"] = "Thinking Grok",
                    ["provider"] = "grok",
                    ["model"] = "grok-3-mini",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "work_api",
                    ["api-key"] = "xai-think-secret",
                    ["thinking-effort"] = "medium"
                }), "save conn-think-grok");
                server.ClearRequests();
                controller.SetScript([AgenticTurnStep.TextReply("Grok medium reply.")]);
                ctx.RequireOk(await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-grok",
                    ["prompt"] = "Verify Grok reasoning_effort in Chat."
                }), "endpoint-stream grok medium");
                var grokChatPost = server.Requests.Last(static r => r.Method == "POST" && r.Path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase));
                using (var grokDoc = JsonDocument.Parse(grokChatPost.Body))
                {
                    ctx.Equal(grokDoc.RootElement.GetProperty("reasoning_effort").GetString(), "medium", "Grok /v1/chat/completions emitted reasoning_effort == 'medium'");
                }

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-compat",
                    ["name"] = "Thinking Compatible",
                    ["provider"] = "compatible",
                    ["model"] = "qwq-32b",
                    ["endpoint-url"] = server.BaseUrl,
                    ["billing-kind"] = "local_endpoint",
                    ["thinking-effort"] = "high"
                }), "save conn-think-compat");
                ctx.RequireOk(await ctx.BatchAsync("endpoint-probe", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-compat"
                }), "probe conn-think-compat for tools capability");
                server.ClearRequests();
                controller.SetScript([AgenticTurnStep.TextReply("Compatible qwq-32b high reply.")]);
                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-think-compat",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Verify Compatible qwq-32b reasoning_effort in Work."
                }), "work-prompt compatible high");
                var compatWorkPost = server.Requests.Last(static r => r.Method == "POST" && r.Path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase));
                using (var compatDoc = JsonDocument.Parse(compatWorkPost.Body))
                {
                    ctx.Equal(compatDoc.RootElement.GetProperty("reasoning_effort").GetString(), "high", "Compatible /v1/chat/completions emitted reasoning_effort == 'high'");
                }

                // 4e. Codex app-server: connection-catalog refresh via model/list + turn/start params.effort == "xhigh" vs omitted on default
                var codexMockDir = ctx.CreateSubdirectory("codex-effort-rpc");
                var codexRpcLog = Path.Combine(codexMockDir, "codex-requests.jsonl");
                var codexPs1Path = Path.Combine(codexMockDir, "mock_codex_rpc.ps1");
                var codexCmdPath = Path.Combine(codexMockDir, "codex.cmd");
                var psExe = TestContext.ResolveWindowsPowerShellExe();

                var psScript = $$$$$"""
                    $utf8 = New-Object System.Text.UTF8Encoding($false)
                    [Console]::InputEncoding = $utf8
                    [Console]::OutputEncoding = $utf8
                    $logPath = '{{{{{codexRpcLog.Replace("'", "''")}}}}}'
                    while (($line = [Console]::In.ReadLine()) -ne $null) {
                        $trimmed = $line.Trim()
                        if ($trimmed.Length -eq 0) { continue }
                        [System.IO.File]::AppendAllText($logPath, $trimmed + "`n", $utf8)
                        try { $msg = $trimmed | ConvertFrom-Json } catch { continue }
                        if ($null -eq $msg.PSObject.Properties['id'] -or $null -eq $msg.id) { continue }
                        $reqId = $msg.id
                        $method = [string]$msg.method
                        switch ($method) {
                            'initialize' {
                                [Console]::Out.WriteLine("{`"id`":$reqId,`"result`":{`"userAgent`":`"codex-cli/9.4.2`"}}")
                                [Console]::Out.Flush()
                            }
                            'account/read' {
                                [Console]::Out.WriteLine("{`"id`":$reqId,`"result`":{`"requiresOpenaiAuth`":true,`"account`":{`"type`":`"chatgpt`",`"planType`":`"plus`",`"email`":`"dev@kittex.local`"}}}")
                                [Console]::Out.Flush()
                            }
                            'account/rateLimits/read' {
                                [Console]::Out.WriteLine("{`"id`":$reqId,`"result`":{`"ordinaryUsageAllowed`":true,`"rateLimits`":{`"planType`":`"plus`",`"primary`":{`"usedPercent`":10,`"windowDurationMins`":300}}}}")
                                [Console]::Out.Flush()
                            }
                            'model/list' {
                                [Console]::Out.WriteLine("{`"id`":$reqId,`"result`":{`"data`":[{`"id`":`"gpt-5.2-codex`",`"model`":`"gpt-5.2-codex`",`"displayName`":`"GPT-5.2 Codex`",`"isDefault`":true,`"inputModalities`":[`"text`",`"image`"]},{`"id`":`"gpt-5.3-codex-preview`",`"model`":`"gpt-5.3-codex-preview`",`"displayName`":`"GPT-5.3 Codex Preview`",`"isDefault`":false,`"inputModalities`":[`"text`",`"image`"]}],`"nextCursor`":null}}")
                                [Console]::Out.Flush()
                            }
                            'thread/start' {
                                [Console]::Out.WriteLine("{`"id`":$reqId,`"result`":{`"thread`":{`"id`":`"thr_codex_eff_1`"}}}")
                                [Console]::Out.Flush()
                            }
                            'turn/start' {
                                [Console]::Out.WriteLine("{`"id`":$reqId,`"result`":{`"turn`":{`"id`":`"turn_codex_eff_1`",`"status`":`"inProgress`"}}}")
                                [Console]::Out.WriteLine('{"method":"item/agentMessage/delta","params":{"threadId":"thr_codex_eff_1","turnId":"turn_codex_eff_1","itemId":"msg_eff_1","delta":"Codex effort verified."}}')
                                [Console]::Out.WriteLine('{"method":"thread/tokenUsage/updated","params":{"threadId":"thr_codex_eff_1","turnId":"turn_codex_eff_1","tokenUsage":{"last":{"inputTokens":20,"outputTokens":6}}}}')
                                [Console]::Out.WriteLine('{"method":"turn/completed","params":{"threadId":"thr_codex_eff_1","turn":{"id":"turn_codex_eff_1","status":"completed","items":[],"error":null}}}')
                                [Console]::Out.Flush()
                            }
                            default {
                                [Console]::Out.WriteLine("{`"id`":$reqId,`"result`":{}}")
                                [Console]::Out.Flush()
                            }
                        }
                    }
                    """;
                await File.WriteAllTextAsync(codexPs1Path, psScript, Utf8NoBom);
                await File.WriteAllTextAsync(
                    codexCmdPath,
                    $"@echo off\r\n\"{psExe}\" -NoProfile -ExecutionPolicy Bypass -File \"%~dp0mock_codex_rpc.ps1\"\r\n",
                    Encoding.ASCII);

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-codex",
                    ["name"] = "Thinking Codex",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5.2-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription",
                    ["thinking-effort"] = "extra_high"
                }), "save conn-think-codex extra_high");

                var codexRefreshed = ctx.RequireOk(await ctx.BatchAsync("connection-catalog", new Dictionary<string, string?>
                {
                    ["action"] = "refresh",
                    ["connection-id"] = "conn-think-codex",
                    ["codex-exe"] = codexCmdPath,
                    ["workspace"] = ctx.WorkspaceDir
                }), "connection-catalog refresh codex");
                var codexDiscovered = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(codexRefreshed, "discoveredModels"));
                ctx.Require(codexDiscovered.Contains("gpt-5.3-codex-preview", StringComparer.Ordinal), "Codex catalog refresh discovered model/list entries");

                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-think-codex",
                    ["codex-exe"] = codexCmdPath,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Verify Codex xhigh turn/start effort."
                }), "work-prompt codex extra_high");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-think-codex",
                    ["name"] = "Thinking Codex",
                    ["provider"] = "codex",
                    ["model"] = "gpt-5.2-codex",
                    ["access-kind"] = "subscription_session",
                    ["billing-kind"] = "personal_subscription",
                    ["thinking-effort"] = "default"
                }), "save conn-think-codex default");

                ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-think-codex",
                    ["codex-exe"] = codexCmdPath,
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Verify Codex default omits turn/start effort."
                }), "work-prompt codex default");

                var codexTurnStarts = (await File.ReadAllLinesAsync(codexRpcLog, Utf8NoBom))
                    .Where(static l => l.Contains("\"turn/start\"", StringComparison.Ordinal))
                    .ToArray();
                ctx.Equal(codexTurnStarts.Length, 2, "Captured both Codex turn/start JSON-RPC requests");
                using (var codexTurn1 = JsonDocument.Parse(codexTurnStarts[0]))
                {
                    ctx.Equal(
                        codexTurn1.RootElement.GetProperty("params").GetProperty("effort").GetString(),
                        "xhigh",
                        "Codex turn/start emitted params.effort == 'xhigh' when ThinkingEffort == ExtraHigh");
                }
                using (var codexTurn2 = JsonDocument.Parse(codexTurnStarts[1]))
                {
                    ctx.Require(
                        !codexTurn2.RootElement.GetProperty("params").TryGetProperty("effort", out _),
                        "Codex turn/start omitted params.effort when ThinkingEffort == Default");
                }
            })
    ];

    // ==================== TIER 5: WHITE-BOX ADVERSARIAL TESTS (F16..F20) ====================

    public static IReadOnlyList<E2ETestCase> GetTier5Tests() =>
    [
        new(
            "T5-24",
            5,
            ["F16"],
            "Adversarial loopback multi-turn tool-loop resilience against malformed JSON args and unknown tools while preserving Chat unsupported_content guard",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# T5-24 Loop Resilience\n");
                var server = ctx.StartLoopbackServer();
                var controller = new AgenticLoopbackController(server);
                controller.ConfigureCapabilities(toolsSupported: true, "gpt-4.1");

                ctx.RequireOk(await ctx.BatchAsync("connection-save", new Dictionary<string, string?>
                {
                    ["id"] = "conn-t5-24",
                    ["name"] = "T5-24 OpenAI",
                    ["provider"] = "openai",
                    ["model"] = "gpt-4.1",
                    ["endpoint-url"] = server.BaseUrl,
                    ["api-key"] = "sk-t5-24-key",
                    ["billing-kind"] = "work_api"
                }), "save loopback connection");

                var pid = await ctx.CreateProjectAsync("T5-24-Proj", ctx.WorkspaceDir);
                controller.SetScript(
                [
                    AgenticTurnStep.CustomRawTool("read_project_file", "{not-valid-json"),
                    AgenticTurnStep.CustomRawTool("nonexistent_adversarial_tool", "{\"x\":1}"),
                    AgenticTurnStep.ReadTool("README.md", "Recovered after malformed and unknown tool calls."),
                    AgenticTurnStep.TextReply("Recovered cleanly after adversarial tool errors.")
                ]);

                var run = ctx.RequireOk(await ctx.BatchAsync("work-prompt", new Dictionary<string, string?>
                {
                    ["project-id"] = pid,
                    ["connection-id"] = "conn-t5-24",
                    ["model"] = "gpt-4.1",
                    ["policy"] = "auto_within_project_scope",
                    ["prompt"] = "Inspect README.md even if earlier tool calls are malformed."
                }), "work-prompt resilience");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(run, "taskStatus"), "completed"), "Task completed after tool errors");
                ctx.Require(controller.StreamCallCount >= 4, "Multi-turn loop continued through 4 model turns");

                // Chat-mode IChatProvider guard must still reject unrequested tool calls
                controller.SetScript([AgenticTurnStep.ReadTool("README.md")]);
                var chatResp = await ctx.BatchAsync("endpoint-stream", new Dictionary<string, string?>
                {
                    ["id"] = "conn-t5-24",
                    ["prompt"] = "Say hello."
                });
                ctx.RequireError(chatResp, "unsupported_content", "Chat-mode still rejects unrequested tool calls");

                await ctx.RestartAsync();
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                ctx.Equal(sqlite.QueryString(Path.Combine(ctx.ProfileDir, "workspace.db"), "PRAGMA integrity_check;"), "ok", "workspace.db integrity ok");
                ctx.Equal(sqlite.QueryString(Path.Combine(ctx.ProfileDir, "conversations.db"), "PRAGMA integrity_check;"), "ok", "conversations.db integrity ok");
            }),

        new(
            "T5-25",
            5,
            ["F17"],
            "Adversarial policy & grant precedence: ADS/traversal block, unconsumed auto-Once grant cleanup on conflict, and ProjectScope Deny enforcement",
            async ctx =>
            {
                var targetFile = await WriteWorkspaceFileAsync(ctx, "src/Config.txt", "v1\n");
                var pid = await ctx.CreateProjectAsync("T5-25-Proj", ctx.WorkspaceDir);
                var taskResp = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create", ["project-id"] = pid, ["title"] = "Grant Precedence"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskResp, "id", "taskId"), "taskId");

                var stepResp = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Stage Config", ["kind"] = "write", ["target-path"] = "src/Config.txt", ["operation-id"] = "op-t5-25"
                }), "add step"), "step");
                var stepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stepResp, "id", "stepId"), "stepId");

                // ADS, parent traversal, and .kittex-trash paths blocked
                ctx.RequireError(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["action"] = "mention", ["relative-path"] = "src/Config.txt:ads", ["draft"] = "", ["caret"] = "0"
                }), "outside_workspace_scope", "ADS colon mention rejected");
                ctx.RequireError(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["action"] = "mention", ["relative-path"] = "../outside.txt", ["draft"] = "", ["caret"] = "0"
                }), "outside_workspace_scope", "Parent traversal mention rejected");
                ctx.RequireError(await ctx.BatchAsync("work-tree", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["action"] = "mention", ["relative-path"] = ".kittex-trash/Config.txt", ["draft"] = "", ["caret"] = "0"
                }), "outside_workspace_scope", ".kittex-trash mention rejected");

                var staged = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = stepId, ["operation-id"] = "op-t5-25", ["path"] = "src/Config.txt", ["content"] = "v2\n"
                }), "stage change"), "stagedChange");
                var changeId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(staged, "id", "stagedChangeId"), "changeId");

                // Tamper disk before any write grant exists so work-changes apply auto-creates a Once grant, hits concurrent_modification, and revokes it in finally
                await File.WriteAllTextAsync(targetFile, "external-tamper\n", Utf8NoBom);
                ctx.RequireError(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "apply", ["change-id"] = changeId
                }), "concurrent_modification", "External tamper triggers concurrent_modification");

                // Restore disk to v1, record broad ProjectScope Allow + narrower ProjectScope Deny; no dangling unconsumed Once grant may bypass Deny
                await File.WriteAllTextAsync(targetFile, "v1\n", Utf8NoBom);
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "write", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "project write allow");
                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "write", ["scope-kind"] = "project_scope", ["decision"] = "deny", ["path-prefix"] = "src/Config.txt"
                }), "narrower deny grant");
                ctx.RequireError(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "apply", ["change-id"] = changeId
                }), "permission_denied", "Narrower deny grant blocks subsequent apply");
            }),

        new(
            "T5-26",
            5,
            ["F18"],
            "Adversarial 3-level nested subagent hierarchy stop cascade with concurrent sibling isolation and SQLite run invariants",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# T5-26 Nested Subagents\n");
                var pid = await ctx.CreateProjectAsync("T5-26-Proj", ctx.WorkspaceDir);
                var taskResp = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create", ["project-id"] = pid, ["title"] = "Nested Hierarchy"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskResp, "id", "taskId"), "taskId");

                var rootId = ExtractDelegatedAgentId(ctx, ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "delegate", ["role"] = "Root", ["objective"] = "Coordinate", ["simulate-duration-ms"] = "5000", ["wait"] = "false", ["async"] = "true"
                }), "delegate root"), "rootId");
                var branchAId = ExtractDelegatedAgentId(ctx, ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "delegate", ["parent-agent-run-id"] = rootId, ["role"] = "BranchA", ["objective"] = "Branch A", ["simulate-duration-ms"] = "5000", ["wait"] = "false", ["async"] = "true"
                }), "delegate branchA"), "branchAId");
                var grandChildAId = ExtractDelegatedAgentId(ctx, ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "delegate", ["parent-agent-run-id"] = branchAId, ["role"] = "GrandChildA", ["objective"] = "GrandChild A", ["simulate-duration-ms"] = "5000", ["wait"] = "false", ["async"] = "true"
                }), "delegate grandChildA"), "grandChildAId");
                var siblingBId = ExtractDelegatedAgentId(ctx, ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "delegate", ["parent-agent-run-id"] = rootId, ["role"] = "SiblingB", ["objective"] = "Quick sibling"
                }), "delegate siblingB"), "siblingBId");

                var stopResp = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["action"] = "stop", ["agent-run-id"] = branchAId
                }), "stop branchA");
                var stoppedDesc = JsonWire.ExtractStringsOrSubProps(JsonWire.GetArray(stopResp, "stoppedDescendantIds"), "id", "agentRunId");
                ctx.Require(stoppedDesc.Contains(grandChildAId, StringComparer.Ordinal), "Stopping BranchA cascaded to GrandChildA");
                ctx.Require(!stoppedDesc.Contains(siblingBId, StringComparer.Ordinal), "Stopping BranchA did not include SiblingB");

                var siblingFinal = await WaitForAgentTerminalStatusAsync(ctx, pid, siblingBId, TimeSpan.FromSeconds(5));
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(siblingFinal, "status"), "completed"), "SiblingB completed unaffected");

                // Verify Root is still running before stopping Root cleanly
                var rootInspect = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["action"] = "inspect", ["agent-run-id"] = rootId
                }), "inspect root while running");
                var rootObj = JsonWire.GetArray(rootInspect, "agents").FirstOrDefault(a => JsonWire.GetString(a, "id", "agentRunId") == rootId);
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(rootObj, "status"), "running"), "Stopping child BranchA did not stop parent Root");

                _ = ctx.RequireOk(await ctx.BatchAsync("work-agents", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["action"] = "stop", ["agent-run-id"] = rootId
                }), "stop root cleanup");

                await ctx.RestartAsync();
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                var stoppedCount = sqlite.QueryInt64(Path.Combine(ctx.ProfileDir, "workspace.db"), $"SELECT COUNT(*) FROM work_agent_runs WHERE project_id = '{pid}' AND status = 'stopped';");
                ctx.Require(stoppedCount >= 3, "Root, BranchA, and GrandChildA persisted as stopped in SQLite");
            }),

        new(
            "T5-27",
            5,
            ["F19"],
            "Adversarial partial-batch apply-all tamper failure, revert-all new-file cleanup, and cold-restart revision-diff binary fallback",
            async ctx =>
            {
                var fileA = await WriteWorkspaceFileAsync(ctx, "src/A.cs", "// A v1\n");
                var fileB = await WriteWorkspaceFileAsync(ctx, "src/B.cs", "// B v1\n");
                var binFile = Path.Combine(ctx.WorkspaceDir, "assets", "icon.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(binFile)!);
                await File.WriteAllBytesAsync(binFile, [0x00, 0xFF, 0x10, 0x89, 0x50, 0x4E, 0x47]);

                var pid = await ctx.CreateProjectAsync("T5-27-Proj", ctx.WorkspaceDir);
                var taskResp = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create", ["project-id"] = pid, ["title"] = "Batch Tamper"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskResp, "id", "taskId"), "taskId");

                var sA = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Edit A", ["kind"] = "write", ["target-path"] = "src/A.cs", ["operation-id"] = "op-a"
                }), "add sA"), "step"), "id", "stepId"), "sA");
                var sB = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Edit B", ["kind"] = "write", ["target-path"] = "src/B.cs", ["operation-id"] = "op-b"
                }), "add sB"), "step"), "id", "stepId"), "sB");
                var sC = ctx.NotNullOrWhiteSpace(JsonWire.GetString(JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Add C", ["kind"] = "write", ["target-path"] = "src/C.cs", ["operation-id"] = "op-c"
                }), "add sC"), "step"), "id", "stepId"), "sC");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "write", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant write");
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = sA, ["operation-id"] = "op-a", ["path"] = "src/A.cs", ["content"] = "// A v2\n"
                }), "stage A");
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = sB, ["operation-id"] = "op-b", ["path"] = "src/B.cs", ["content"] = "// B v2\n"
                }), "stage B");
                ctx.RequireOk(await ctx.BatchAsync("work-stage", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["step-id"] = sC, ["operation-id"] = "op-c", ["path"] = "src/C.cs", ["content"] = "// C new\n"
                }), "stage C");

                // Tamper B on disk so apply-all commits A, fails on B, and leaves C staged
                await File.WriteAllTextAsync(fileB, "// B external\n", Utf8NoBom);
                ctx.RequireError(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "apply-all"
                }), "concurrent_modification", "apply-all fails mid-batch on tampered B");
                ctx.Equal(await File.ReadAllTextAsync(fileA, Utf8NoBom), "// A v2\n", "A was committed before B failed");

                // Restore B to v1 so revert-all can cleanly undo A and deny staged B & C
                await File.WriteAllTextAsync(fileB, "// B v1\n", Utf8NoBom);
                var revAll = ctx.RequireOk(await ctx.BatchAsync("work-changes", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "revert-all"
                }), "revert-all after restore");
                ctx.Equal(JsonWire.GetInt32(revAll, "touchedFilesCount"), 0, "Zero active touched files after revert-all");
                ctx.Equal(await File.ReadAllTextAsync(fileA, Utf8NoBom), "// A v1\n", "A restored to v1");
                ctx.Require(!File.Exists(Path.Combine(ctx.WorkspaceDir, "src", "C.cs")), "New file C.cs does not exist after revert-all");

                await ctx.RestartAsync();
                var binDiff = ctx.RequireOk(await ctx.BatchAsync("work-revision-diff", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["relative-path"] = "assets/icon.bin", ["left"] = "baseline", ["right"] = "disk", ["layout"] = "side_by_side"
                }), "binary revision diff");
                ctx.Require(JsonWire.TokenEquals(JsonWire.GetString(binDiff, "presentationKind"), "binary"), "Binary fallback presentationKind == binary");
            }),

        new(
            "T5-28",
            5,
            ["F20"],
            "Adversarial work-terminal stdout+stderr flood byte-cap truncation and cold-restart running-state crash reconciliation idempotency",
            async ctx =>
            {
                await WriteWorkspaceFileAsync(ctx, "README.md", "# T5-28 Terminal Flood\n");
                var pid = await ctx.CreateProjectAsync("T5-28-Proj", ctx.WorkspaceDir);
                var taskResp = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "create", ["project-id"] = pid, ["title"] = "Flood and Reconcile"
                }), "create task"), "task");
                var taskId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(taskResp, "id", "taskId"), "taskId");

                var stepResp = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-step", new Dictionary<string, string?>
                {
                    ["action"] = "add", ["task-id"] = taskId, ["title"] = "Flood Output", ["kind"] = "command", ["target-path"] = ".", ["operation-id"] = "op-flood"
                }), "add command step"), "step");
                var stepId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(stepResp, "id", "stepId"), "stepId");

                ctx.RequireOk(await ctx.BatchAsync("work-grant", new Dictionary<string, string?>
                {
                    ["action"] = "record", ["project-id"] = pid, ["capability"] = "command", ["scope-kind"] = "project_scope", ["decision"] = "allow"
                }), "grant command");

                var psExe = TestContext.ResolveWindowsPowerShellExe();
                var previewResp = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "preview",
                    ["project-id"] = pid,
                    ["task-id"] = taskId,
                    ["step-id"] = stepId,
                    ["operation-id"] = "op-flood",
                    ["executable"] = psExe,
                    ["expected-effects"] = "Flood stdout and stderr to verify byte-cap truncation",
                    ["max-output-bytes"] = "16384",
                    ["args-json"] = JsonSerializer.Serialize(new[]
                    {
                        "-NoProfile", "-Command",
                        "$chunk = 'X' * 4096; 1..40 | ForEach-Object { [Console]::Out.WriteLine($chunk); [Console]::Error.WriteLine($chunk) }"
                    }),
                    ["timeout-ms"] = "15000"
                }), "preview flood command");
                var cmdRunId = ctx.NotNullOrWhiteSpace(JsonWire.GetString(previewResp, "commandRunId"), "commandRunId");

                _ = ctx.RequireOk(await ctx.BatchAsync("work-command", new Dictionary<string, string?>
                {
                    ["action"] = "run",
                    ["command-run-id"] = cmdRunId
                }), "run flood command");

                var term = ctx.RequireOk(await ctx.BatchAsync("work-terminal", new Dictionary<string, string?>
                {
                    ["project-id"] = pid, ["task-id"] = taskId, ["action"] = "status", ["command-run-id"] = cmdRunId
                }), "work-terminal status");
                var cmds = JsonWire.GetArray(term, "commands");
                ctx.Equal(cmds.Count, 1, "Single command run returned");
                ctx.Equal(JsonWire.GetBool(cmds[0], "outputTruncated"), true, "Flood command outputTruncated == true");

                // Simulate crash with stale running task/step across cold restart and verify idempotent reconciliation
                await ctx.RestartAsync();
                var wsDb = Path.Combine(ctx.ProfileDir, "workspace.db");
                var sqlite = Tier5AdversarialTests.NativeSqliteBindings.Load(Tier5AdversarialTests.ResolveNativeSqlitePath(ctx.TargetExe, ctx.RepoRoot));
                sqlite.MarkTaskAndStepsRunningForCrashSimulation(wsDb, taskId, stepId);

                _ = ctx.RequireOk(await ctx.SingleAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile", ["task-id"] = taskId
                }), "reconcile 1");
                _ = ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "reconcile", ["task-id"] = taskId
                }), "reconcile 2 idempotent");

                var taskAfter = JsonWire.UnwrapObject(ctx.RequireOk(await ctx.BatchAsync("work-task", new Dictionary<string, string?>
                {
                    ["action"] = "get", ["task-id"] = taskId
                }), "get task"), "task");
                var stepsAfter = JsonWire.GetArray(taskAfter, "steps");
                ctx.Equal(JsonWire.GetInt32(stepsAfter[0], "executionCount"), 1, "Command step executionCount == 1 after double reconcile");
            })
    ];
}
