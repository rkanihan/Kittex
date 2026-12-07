using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class AgenticWorkChecks
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task RunAsync()
    {
        string scratchParent = Path.Combine(AppContext.BaseDirectory, "agentic-work-checks-scratch");
        string suiteRoot = Path.Combine(scratchParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(suiteRoot);

        try
        {
            await CheckFourApiWorkProvidersChatGuardsAndPrivateIsolationAsync(Path.Combine(suiteRoot, "01-api-providers"));
            await CheckCodexWorkSessionAdapterApprovalsQuotaAndCancelNonDeadlockAsync(Path.Combine(suiteRoot, "02-codex-adapter"));
            await CheckScriptedWorkAgentEndToEndConversationalLoopAsync(Path.Combine(suiteRoot, "03-scripted-agent"));
            await CheckAutonomyPoliciesScopeContainmentAndNarrowerDenyAsync(Path.Combine(suiteRoot, "04-policies-security"));
            await CheckHierarchicalSubagentsPerAgentStopAndCrashReconciliationAsync(Path.Combine(suiteRoot, "05-subagents-reconcile"));
            await CheckHeadlessCliAndBatchAllEightVerbsAsync(Path.Combine(suiteRoot, "06-cli-verbs"));
            await CheckStreamCodexRpcTransportConcurrencyAsync();
            await CheckArtifactSandboxLinkGuardsAndZeroStatBinaryEditSuppressionAsync(Path.Combine(suiteRoot, "07-artifact-polish"));
            await CheckContinuousApprovalResumeCheckpointsAndTaskGrantsAsync(Path.Combine(suiteRoot, "08-continuous-approval-checkpoints"));
            await CheckChallengerD2D3D4RegressionsAsync(Path.Combine(suiteRoot, "09-challenger-d2-d3-d4"));
        }
        finally
        {
            SafeDeleteDirectory(scratchParent);
        }
    }

    // ==================== 1. Four API Providers, Chat Guards & IsPrivate Isolation ====================

    private static async Task CheckFourApiWorkProvidersChatGuardsAndPrivateIsolationAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        File.WriteAllText(Path.Combine(wsRoot, "App.cs"), "// v1\npublic class App {}\n", Utf8NoBom);

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));

        var project = store.CreateProject("API Loop Project", wsRoot, instructions: "SECRET_PROJECT_INSTRUCTION_TOKEN");
        _ = store.PinMemory("project", project.Id, "SECRET_PINNED_PROJECT_MEMORY", "turn", "turn-src-1", "TestMem");
        _ = store.PinMemory("personal", null, "SECRET_PINNED_PERSONAL_MEMORY", "turn", "turn-src-2", "PersonalMem");

        store.SetWorkExecutionPolicy(project.Id, WorkExecutionPolicy.AutoWithinProjectScope);

        // 1A. Verify Chat-mode IChatProvider.StreamAsync STILL rejects unrequested tool calls across all 4 providers
        await VerifyChatModeRejectsToolCallsAsync();

        // 1B. Verify multi-turn Work loop across OpenAI, Anthropic, Gemini, and Compatible (with loopback EndpointBaseUrl!)
        string[] providers = ["openai", "anthropic", "gemini", "compatible"];
        foreach (string prov in providers)
        {
            var capturedBodies = new List<string>();
            int callTurn = 0;
            using var http = new HttpClient(new DelegateSseHandler(async req =>
            {
                string body = req.Content is null ? "" : await req.Content.ReadAsStringAsync().ConfigureAwait(false);
                capturedBodies.Add(body);
                int step = Interlocked.Increment(ref callTurn);
                string sse = BuildProviderTurnSse(prov, step);
                return CreateSseResponse(sse);
            }));

            var conn = new ChatConnection(
                Id: $"conn-{prov}",
                DisplayName: $"Test {prov}",
                Model: prov switch
                {
                    "openai" => "gpt-4.1",
                    "anthropic" => "claude-sonnet-4-20250514",
                    "gemini" => "gemini-2.5-pro",
                    _ => "qwen-2.5-coder"
                },
                Provider: prov,
                EndpointOrigin: "http://127.0.0.1:18080",
                EndpointBaseUrl: prov == "gemini" ? "http://127.0.0.1:18080/v1beta" : "http://127.0.0.1:18080/v1",
                Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Tools: true));

            var savedConn = chatStore.SaveConnection(conn);
            var thread = chatStore.CreateThread();
            _ = store.BindThread(thread.Id, project.Id, isPrivate: false);

            await using var runner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                httpClient: http,
                readApiKey: _ => "sk-test-valid-key-12345");

            var res = await runner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                ThreadId: thread.Id,
                Connection: savedConn,
                Prompt: $"Inspect and update App.cs using {prov}",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));

            Require(res.TaskStatus == WorkTaskStatus.Completed, $"{prov} Work run did not complete: {res.TaskStatus}");
            Require(res.AssistantText.Contains($"Done via {prov}", StringComparison.Ordinal),
                $"{prov} final assistant text mismatch: '{res.AssistantText}'");
            Require(res.Activities.Any(a => a.Kind == WorkActivityKind.Thinking),
                $"{prov} did not record thinking activity.");
            Require(res.Activities.Any(a => a.Kind == WorkActivityKind.Read) &&
                    res.Activities.Any(a => a.Kind == WorkActivityKind.Edit),
                $"{prov} did not record read and edit activities.");
            Require(capturedBodies.Count >= 2 &&
                    capturedBodies[0].Contains("SECRET_PROJECT_INSTRUCTION_TOKEN", StringComparison.Ordinal) &&
                    capturedBodies[0].Contains("SECRET_PINNED_PROJECT_MEMORY", StringComparison.Ordinal),
                $"{prov} non-private thread did not include project instructions & pinned memory.");

            if (prov == "anthropic")
            {
                // Turn 1 yields message_start Usage(35, null) + message_delta Usage(35, 28);
                // Turn 2 yields message_start Usage(48, null) + message_delta Usage(48, 14).
                // Per-turn usage snapshot must sum to (35 + 48) = 83 input and (28 + 14) = 42 output without double-counting!
                var anthropicRun = store.GetWorkAgentRun(res.RootAgentRunId)!;
                Require(anthropicRun.InputTokens == 83 && anthropicRun.OutputTokens == 42 && anthropicRun.TotalTokens == 125,
                    $"Anthropic multi-event per-turn Usage was double-counted or miscomputed: got {anthropicRun.InputTokens}/{anthropicRun.OutputTokens}/{anthropicRun.TotalTokens}, expected 83/42/125.");
            }
        }

        // 1C. Verify Private Thread Isolation (IsPrivate == true omits instructions & memories, keeps explicit @mention!)
        string privateCapturedBody = "";
        using var privHttp = new HttpClient(new DelegateSseHandler(async req =>
        {
            privateCapturedBody = req.Content is null ? "" : await req.Content.ReadAsStringAsync().ConfigureAwait(false);
            return CreateSseResponse(BuildProviderTurnSse("openai", 2));
        }));

        var privThread = chatStore.CreateThread();
        _ = store.BindThread(privThread.Id, project.Id, isPrivate: true);
        var openAiConn = chatStore.GetConnection("conn-openai")!;

        await using (var privRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            httpClient: privHttp,
            readApiKey: _ => "sk-test-valid-key-12345"))
        {
            _ = await privRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                ThreadId: privThread.Id,
                Connection: openAiConn,
                Prompt: "Summarize @App.cs only",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));
        }

        Require(!privateCapturedBody.Contains("SECRET_PROJECT_INSTRUCTION_TOKEN", StringComparison.Ordinal) &&
                !privateCapturedBody.Contains("SECRET_PINNED_PROJECT_MEMORY", StringComparison.Ordinal) &&
                !privateCapturedBody.Contains("SECRET_PINNED_PERSONAL_MEMORY", StringComparison.Ordinal),
            "Private Work thread leaked project instructions or pinned memories into outbound request payload!");
        Require(privateCapturedBody.Contains("@App.cs", StringComparison.Ordinal),
            "Private Work thread omitted explicitly @-mentioned file context!");
    }

    private static async Task VerifyChatModeRejectsToolCallsAsync()
    {
        ChatTurn[] history = [new("u1", "user", "Hello", "c1", "gpt-4.1", "complete")];

        // OpenAI Chat
        using (var http = new HttpClient(new DelegateSseHandler(_ => Task.FromResult(CreateSseResponse(
            "data: {\"type\":\"response.output_item.added\",\"item\":{\"type\":\"function_call\",\"name\":\"read_file\"}}\n\n")))))
        {
            var p = new OpenAiChatProvider(http, () => "sk-test-key");
            bool threw = false;
            try
            {
                await foreach (var _ in p.StreamAsync(new ChatConnection("c1", "OpenAI", "gpt-4.1", "openai"), history, CancellationToken.None)) { }
            }
            catch (OpenAiChatException ex) when (ex.Category == OpenAiChatError.UnsupportedContent)
            {
                threw = true;
            }
            Require(threw, "OpenAiChatProvider.StreamAsync failed to reject unrequested tool call with UnsupportedContent.");
        }

        // Anthropic Chat
        using (var http = new HttpClient(new DelegateSseHandler(_ => Task.FromResult(CreateSseResponse(
            "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"id\":\"t1\",\"name\":\"read_file\"}}\n\n")))))
        {
            var p = new AnthropicChatProvider(http, () => "sk-ant-key");
            bool threw = false;
            try
            {
                await foreach (var _ in p.StreamAsync(new ChatConnection("c2", "Anthropic", "claude-sonnet-4-20250514", "anthropic"), history, CancellationToken.None)) { }
            }
            catch (ProviderServiceException ex) when (ex.Kind == ProviderErrorKind.UnsupportedContent)
            {
                threw = true;
            }
            Require(threw, "AnthropicChatProvider.StreamAsync failed to reject unrequested tool_use with UnsupportedContent.");
        }

        // Gemini Chat
        using (var http = new HttpClient(new DelegateSseHandler(_ => Task.FromResult(CreateSseResponse(
            "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"functionCall\":{\"name\":\"read_file\",\"args\":{}}}]}}]}\n\n")))))
        {
            var p = new GeminiChatProvider(http, () => "AIzaSyTestKey");
            bool threw = false;
            try
            {
                await foreach (var _ in p.StreamAsync(new ChatConnection("c3", "Gemini", "gemini-2.5-pro", "gemini"), history, CancellationToken.None)) { }
            }
            catch (ProviderServiceException ex) when (ex.Kind == ProviderErrorKind.UnsupportedContent)
            {
                threw = true;
            }
            Require(threw, "GeminiChatProvider.StreamAsync failed to reject unrequested functionCall with UnsupportedContent.");
        }

        // Compatible Chat (without Tools capability enabled)
        using (var http = new HttpClient(new DelegateSseHandler(_ => Task.FromResult(CreateSseResponse(
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{}\"}}]}}]}\n\n")))))
        {
            var p = new OpenAiCompatibleChatProvider(http, () => "sk-compat");
            bool threw = false;
            try
            {
                var compatConn = new ChatConnection(
                    "c4", "Compat", "local-model", "compatible",
                    EndpointOrigin: "http://127.0.0.1:18080",
                    EndpointBaseUrl: "http://127.0.0.1:18080/v1");
                await foreach (var _ in p.StreamAsync(compatConn, history, CancellationToken.None)) { }
            }
            catch (ProviderServiceException ex) when (ex.Kind == ProviderErrorKind.UnsupportedContent)
            {
                threw = true;
            }
            Require(threw, "OpenAiCompatibleChatProvider.StreamAsync failed to reject unexpected tool_calls with UnsupportedContent.");
        }
    }

    private static string BuildProviderTurnSse(string provider, int step)
    {
        if (step == 1)
        {
            return provider switch
            {
                "openai" => string.Concat(
                    "data: {\"type\":\"response.reasoning_summary_text.delta\",\"delta\":\"Planning OpenAI edit...\"}\n\n",
                    "data: {\"type\":\"response.output_item.added\",\"output_index\":0,\"item\":{\"id\":\"fc_1\",\"type\":\"function_call\",\"call_id\":\"call_oai_1\",\"name\":\"read_file\"}}\n\n",
                    "data: {\"type\":\"response.function_call_arguments.delta\",\"output_index\":0,\"delta\":\"{\\\"path\\\":\\\"App.cs\\\"}\"}\n\n",
                    "data: {\"type\":\"response.function_call_arguments.done\",\"output_index\":0,\"arguments\":\"{\\\"path\\\":\\\"App.cs\\\"}\"}\n\n",
                    "data: {\"type\":\"response.output_item.added\",\"output_index\":1,\"item\":{\"id\":\"fc_2\",\"type\":\"function_call\",\"call_id\":\"call_oai_2\",\"name\":\"edit_file\"}}\n\n",
                    "data: {\"type\":\"response.function_call_arguments.done\",\"output_index\":1,\"arguments\":\"{\\\"path\\\":\\\"App.cs\\\",\\\"content\\\":\\\"// updated by openai\\\\npublic class App { int X = 1; }\\\\n\\\"}\"}\n\n",
                    "data: {\"type\":\"response.output_item.added\",\"output_index\":2,\"item\":{\"id\":\"fc_bad\",\"type\":\"function_call\",\"call_id\":\"call_oai_bad\",\"name\":\"unknown_tool_xyz\"}}\n\n",
                    "data: {\"type\":\"response.function_call_arguments.done\",\"output_index\":2,\"arguments\":\"not-json\"}\n\n",
                    "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":42,\"output_tokens\":25}}}\n\n"),

                "anthropic" => string.Concat(
                    "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":35}}}\n\n",
                    "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"thinking\",\"thinking\":\"\"}}\n\n",
                    "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"thinking_delta\",\"thinking\":\"Planning Anthropic edit...\"}}\n\n",
                    "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n",
                    "data: {\"type\":\"content_block_start\",\"index\":1,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_1\",\"name\":\"read_file\",\"input\":{}}}\n\n",
                    "data: {\"type\":\"content_block_delta\",\"index\":1,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"path\\\":\\\"App.cs\\\"}\"}}\n\n",
                    "data: {\"type\":\"content_block_stop\",\"index\":1}\n\n",
                    "data: {\"type\":\"content_block_start\",\"index\":2,\"content_block\":{\"type\":\"tool_use\",\"id\":\"toolu_2\",\"name\":\"edit_file\",\"input\":{}}}\n\n",
                    "data: {\"type\":\"content_block_delta\",\"index\":2,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"path\\\":\\\"App.cs\\\",\\\"content\\\":\\\"// updated by anthropic\\\\npublic class App { int X = 2; }\\\\n\\\"}\"}}\n\n",
                    "data: {\"type\":\"content_block_stop\",\"index\":2}\n\n",
                    "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"tool_use\"},\"usage\":{\"output_tokens\":28}}\n\n",
                    "data: {\"type\":\"message_stop\"}\n\n"),

                "gemini" => string.Concat(
                    "data: {\"candidates\":[{\"content\":{\"role\":\"model\",\"parts\":[{\"thought\":true,\"text\":\"Planning Gemini edit...\"},{\"functionCall\":{\"name\":\"read_file\",\"args\":{\"path\":\"App.cs\"}}},{\"functionCall\":{\"name\":\"edit_file\",\"args\":{\"path\":\"App.cs\",\"content\":\"// updated by gemini\\npublic class App { int X = 3; }\\n\"}}}]},\"finishReason\":\"STOP\"}],\"usageMetadata\":{\"promptTokenCount\":30,\"candidatesTokenCount\":22}}\n\n",
                    "data: [DONE]\n\n"),

                _ => string.Concat(
                    "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Planning Compatible edit...\",\"tool_calls\":[{\"index\":0,\"id\":\"call_c1\",\"function\":{\"name\":\"read_file\",\"arguments\":\"{\\\"path\\\":\\\"App.cs\\\"}\"}},{\"index\":1,\"id\":\"call_c2\",\"function\":{\"name\":\"edit_file\",\"arguments\":\"{\\\"path\\\":\\\"App.cs\\\",\\\"content\\\":\\\"// updated by compatible\\\\npublic class App { int X = 4; }\\\\n\\\"}\"}}]},\"finish_reason\":\"tool_calls\"}],\"usage\":{\"prompt_tokens\":29,\"completion_tokens\":19}}\n\n",
                    "data: [DONE]\n\n")
            };
        }

        return provider switch
        {
            "openai" => string.Concat(
                $"data: {{\"type\":\"response.output_text.delta\",\"delta\":\"Done via {provider}!\"}}\n\n",
                "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"usage\":{\"input_tokens\":50,\"output_tokens\":12}}}\n\n"),
            "anthropic" => string.Concat(
                "data: {\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":48}}}\n\n",
                "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n",
                $"data: {{\"type\":\"content_block_delta\",\"index\":0,\"delta\":{{\"type\":\"text_delta\",\"text\":\"Done via {provider}!\"}}}}\n\n",
                "data: {\"type\":\"content_block_stop\",\"index\":0}\n\n",
                "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":14}}\n\n",
                "data: {\"type\":\"message_stop\"}\n\n"),
            "gemini" => string.Concat(
                $"data: {{\"candidates\":[{{\"content\":{{\"role\":\"model\",\"parts\":[{{\"text\":\"Done via {provider}!\"}}]}},\"finishReason\":\"STOP\"}}],\"usageMetadata\":{{\"promptTokenCount\":44,\"candidatesTokenCount\":11}}}}\n\n",
                "data: [DONE]\n\n"),
            _ => string.Concat(
                $"data: {{\"choices\":[{{\"delta\":{{\"content\":\"Done via {provider}!\"}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":41,\"completion_tokens\":10}}}}\n\n",
                "data: [DONE]\n\n")
        };
    }

    // ==================== 2. CodexWorkSessionAdapter, Quota Guard & Cancel Non-Deadlock ====================

    private static async Task CheckCodexWorkSessionAdapterApprovalsQuotaAndCancelNonDeadlockAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        File.WriteAllText(Path.Combine(wsRoot, "README.md"), "# Demo\n", Utf8NoBom);

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        await using var coordinator = new WorkCoordinator(store);

        var project = store.CreateProject("Codex Project", wsRoot);
        var codexConn = chatStore.SaveConnection(new ChatConnection(
            Id: "codex-main",
            DisplayName: "Codex Session",
            Model: "gpt-5-codex",
            Provider: "codex",
            AccessKind: ConnectionAccessKind.SubscriptionSession,
            BillingKind: BillingProfileKind.PersonalSubscription,
            LifecycleState: SessionLifecycleState.Active));

        // 2A. Happy-path turn with reasoning, command, fileChange, in-scope auto-approval, and token telemetry
        var observedDecisions = new ConcurrentQueue<string>();
        await using (var runner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            codexTransportFactory: (_, _, _) => Task.FromResult<ICodexRpcTransport>(new MockCodexWorkTransport(observedDecisions, exhaustQuota: false, stallApproval: false))))
        {
            var res = await runner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Connection: codexConn,
                Prompt: "Inspect and update README via Codex",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));

            Require(res.TaskStatus == WorkTaskStatus.Completed, "Codex Work turn did not complete.");
            Require(res.AssistantText.Contains("Codex session completed", StringComparison.Ordinal),
                $"Unexpected Codex assistant text: '{res.AssistantText}'");
            Require(res.Activities.Any(a => a.Kind == WorkActivityKind.Thinking) &&
                    res.Activities.Any(a => a.Kind == WorkActivityKind.Command) &&
                    res.Activities.Any(a => a.Kind == WorkActivityKind.Edit) &&
                    res.Activities.Any(a => a.Kind == WorkActivityKind.Approval),
                "Codex Work turn did not emit thinking, command, edit, and approval activities.");

            var rootRun = store.GetWorkAgentRun(res.RootAgentRunId)!;
            Require(rootRun.InputTokens == 120 && rootRun.OutputTokens == 45 && rootRun.TotalTokens == 165,
                $"Codex token usage telemetry mismatch: {rootRun.InputTokens}/{rootRun.OutputTokens}/{rootRun.TotalTokens}");
            Require(observedDecisions.Contains("acceptForSession"), "In-scope Codex request was not auto-approved in AutoWithinProjectScope.");
        }

        // 2B. Out-of-scope Codex approval is declined and throws outside_workspace_scope even in AutoWithinProjectScope!
        await using (var escapeRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            codexTransportFactory: (_, _, _) => Task.FromResult<ICodexRpcTransport>(new MockCodexWorkTransport(new ConcurrentQueue<string>(), exhaustQuota: false, stallApproval: false, requestOutsideScope: true))))
        {
            bool caughtOutsideScope = false;
            try
            {
                _ = await escapeRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: project.Id,
                    Connection: codexConn,
                    Prompt: "Attempt escape",
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            }
            catch (WorkspaceScopeException)
            {
                caughtOutsideScope = true;
            }
            Require(caughtOutsideScope, "Codex adapter did not reject out-of-scope approval request with WorkspaceScopeException.");
        }

        // 2C. Cancelled mid-approval task does NOT deadlock subsequent Codex turn (BUG-M4T5-05)
        using (var cancelCts = new CancellationTokenSource(120))
        {
            await using var cancelRunner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                coordinator: coordinator,
                codexTransportFactory: (_, _, _) => Task.FromResult<ICodexRpcTransport>(new MockCodexWorkTransport(new ConcurrentQueue<string>(), exhaustQuota: false, stallApproval: true)),
                interactiveCodexApprovalResolver: async (pending, ct) => await coordinator.WaitForApprovalDecisionAsync(pending.Id, ct).ConfigureAwait(false));

            bool cancelledCleanly = false;
            try
            {
                _ = await cancelRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: project.Id,
                    Connection: codexConn,
                    Prompt: "Stall on approval then cancel",
                    Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands),
                    cancellationToken: cancelCts.Token);
            }
            catch (OperationCanceledException)
            {
                cancelledCleanly = true;
            }
            Require(cancelledCleanly, "Mid-approval Codex cancellation did not throw OperationCanceledException cleanly.");
        }

        // Subsequent Codex turn right after cancellation must succeed without hanging
        await using (var postCancelRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            codexTransportFactory: (_, _, _) => Task.FromResult<ICodexRpcTransport>(new MockCodexWorkTransport(new ConcurrentQueue<string>(), exhaustQuota: false, stallApproval: false))))
        {
            var followUp = await postCancelRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Connection: codexConn,
                Prompt: "Follow-up turn after cancellation",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope)).WaitAsync(TimeSpan.FromSeconds(5));
            Require(followUp.TaskStatus == WorkTaskStatus.Completed, "Subsequent Codex turn deadlocked or failed after prior cancellation.");
        }

        // 2D. Subscription QuotaExhausted blocks pre-turn without paid fallback
        await using (var quotaRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            coordinator: coordinator,
            codexTransportFactory: (_, _, _) => Task.FromResult<ICodexRpcTransport>(new MockCodexWorkTransport(new ConcurrentQueue<string>(), exhaustQuota: true, stallApproval: false))))
        {
            bool blockedQuota = false;
            try
            {
                _ = await quotaRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: project.Id,
                    Connection: codexConn,
                    Prompt: "Blocked by quota",
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            }
            catch (ProviderServiceException ex) when (ex.Kind == ProviderErrorKind.QuotaExhausted)
            {
                blockedQuota = true;
            }
            Require(blockedQuota, "Codex adapter did not block exhausted subscription quota before starting turn.");
        }
    }

    // ==================== 3. Deterministic Offline ScriptedWorkAgent Full Loop ====================

    private static async Task CheckScriptedWorkAgentEndToEndConversationalLoopAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsRoot, "src"));
        File.WriteAllText(
            Path.Combine(wsRoot, "src", "Service.cs"),
            "// Initial Service header\nnamespace Demo;\npublic sealed class Service\n{\n    public int Run() => 1;\n}\n",
            Utf8NoBom);

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        var project = store.CreateProject("Scripted Acceptance Project", wsRoot);

        await using var runner = new WorkAgentRunner(store, chatStore);
        var res = await runner.RunPromptAsync(new WorkPromptRequest(
            ProjectId: project.Id,
            Prompt: "Explore @src/Service.cs, delegate a subagent, update the file, run a check, and compare prior revisions.",
            Policy: WorkExecutionPolicy.AutoWithinProjectScope));

        Require(res.TaskStatus == WorkTaskStatus.Completed, $"ScriptedWorkAgent task did not complete: {res.TaskStatus}");
        Require(res.Subagents.Count >= 1, "ScriptedWorkAgent did not delegate at least one child subagent.");
        var child = res.Subagents[0];
        Require(child.ParentAgentRunId == res.RootAgentRunId &&
                child.Status == WorkAgentRunStatus.Completed &&
                child.InputTokens > 0 &&
                child.OutputTokens > 0 &&
                child.TotalTokens == child.InputTokens + child.OutputTokens &&
                !string.IsNullOrWhiteSpace(child.ReasoningTrace) &&
                !string.IsNullOrWhiteSpace(child.ToolOutputSummary),
            "Delegated child subagent telemetry or attribution was incomplete.");

        Require(res.ChangesSummary.TouchedFilesCount >= 1 && res.ChangesSummary.TotalLinesAdded > 0,
            "ScriptedWorkAgent did not commit file edits with +added line stats.");

        var tree = runner.Coordinator.FileTools.BuildProjectTree(project.Id, res.TaskId);
        var srcDir = tree.Nodes.Single(n => n.Name == "src");
        var serviceNode = srcDir.Children.Single(n => n.Name == "Service.cs");
        Require(serviceNode.WasRead && serviceNode.ChangeState == "modified",
            $"Expected src/Service.cs WasRead=true and ChangeState='modified', got WasRead={serviceNode.WasRead}, ChangeState='{serviceNode.ChangeState}'.");

        var revDiff = runner.Coordinator.FileTools.CompareFileRevisions(project.Id, "src/Service.cs", "rev:1", "rev:2");
        Require(revDiff.Revisions.Count >= 2 && revDiff.LinesAdded > 0,
            "Expected >= 2 recorded revisions with non-zero diff on src/Service.cs.");

        var turns = chatStore.GetTurns(res.ThreadId);
        Require(turns.Count == 2 && turns[0].Role == "user" && turns[1].Role == "assistant" && turns[1].Status == "complete",
            "Expected persisted user and completed assistant ChatTurns.");
    }

    // ==================== 4. All 3 Execution Policies, Escape Containment & Narrower Deny ====================

    private static async Task CheckAutonomyPoliciesScopeContainmentAndNarrowerDenyAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        string externalDir = Path.Combine(sandbox, "external-secret");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsRoot, "restricted"));
        Directory.CreateDirectory(externalDir);

        string notesPath = Path.Combine(wsRoot, "notes.md");
        string secretPath = Path.Combine(wsRoot, "restricted", "secret.md");
        File.WriteAllText(notesPath, "# Notes\nBaseline paragraph.\n", Utf8NoBom);
        File.WriteAllText(secretPath, "DO NOT TOUCH\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(externalDir, "outside.txt"), "OUTSIDE SECRET\n", Utf8NoBom);

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        await using var runner = new WorkAgentRunner(store, chatStore);

        var project = store.CreateProject("Policy Project", wsRoot);

        // 4A. PlanFirst pauses before edits/commands, then --approve-plan --resume executes cleanly
        string baselineNotes = File.ReadAllText(notesPath, Utf8NoBom);
        var planPause = await runner.RunPromptAsync(new WorkPromptRequest(
            ProjectId: project.Id,
            Prompt: "Update @notes.md with summary",
            Policy: WorkExecutionPolicy.PlanFirst));

        Require(planPause.TaskStatus == WorkTaskStatus.AwaitingApproval &&
                planPause.PendingApprovals.Count == 1 &&
                WorkAgentRunner.FormatCliApprovalKind(planPause.PendingApprovals[0]) == "plan",
            "PlanFirst did not pause with a pending 'plan' approval.");
        Require(File.ReadAllText(notesPath, Utf8NoBom) == baselineNotes,
            "PlanFirst modified disk before plan approval!");

        var planResumed = await runner.RunPromptAsync(new WorkPromptRequest(
            ProjectId: project.Id,
            TaskId: planPause.TaskId,
            ApprovePlan: true,
            Resume: true));

        Require(planResumed.TaskStatus == WorkTaskStatus.Completed &&
                File.ReadAllText(notesPath, Utf8NoBom) != baselineNotes &&
                chatStore.GetTurns(planPause.ThreadId).Count == 2,
            "PlanFirst --approve-plan --resume did not complete cleanly without duplicating turns.");

        // 4B. AskBeforeEditsAndCommands pauses before write -> allow_once -> pauses before command -> deny -> completes without running command
        var askPauseWrite = await runner.RunPromptAsync(new WorkPromptRequest(
            ProjectId: project.Id,
            Prompt: "Refine @notes.md again",
            Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands));

        Require(askPauseWrite.TaskStatus == WorkTaskStatus.AwaitingApproval &&
                askPauseWrite.PendingApprovals.Count == 1 &&
                WorkAgentRunner.FormatCliApprovalKind(askPauseWrite.PendingApprovals[0]) == "write",
            "AskBeforeEditsAndCommands did not pause before write.");

        _ = runner.ResolveApprovalWithGrant(project.Id, askPauseWrite.PendingApprovals[0].Id, "allow_once");

        var askPauseCmd = await runner.RunPromptAsync(new WorkPromptRequest(
            ProjectId: project.Id,
            TaskId: askPauseWrite.TaskId,
            Resume: true));

        Require(askPauseCmd.TaskStatus == WorkTaskStatus.AwaitingApproval &&
                askPauseCmd.PendingApprovals.Count == 1 &&
                WorkAgentRunner.FormatCliApprovalKind(askPauseCmd.PendingApprovals[0]) == "command",
            "AskBeforeEditsAndCommands did not pause before command after write was approved once.");

        _ = runner.ResolveApprovalWithGrant(project.Id, askPauseCmd.PendingApprovals[0].Id, "deny");
        var askFinished = await runner.RunPromptAsync(new WorkPromptRequest(
            ProjectId: project.Id,
            TaskId: askPauseWrite.TaskId,
            Resume: true));
        Require(askFinished.TaskStatus == WorkTaskStatus.Completed &&
                askFinished.Task.CommandRuns.All(c => c.Status == WorkCommandStatus.Denied && c.ExecutionCount == 0),
            "Denied command in AskBeforeEditsAndCommands should be marked denied with ExecutionCount == 0.");

        // 4C. AutoWithinProjectScope escape blocks (.., .kittex-trash, ADS, NTFS junction) + narrower Deny grant
        string junctionPath = Path.Combine(wsRoot, "ext_junc");
        CreateDirectoryJunction(junctionPath, externalDir);

        string[] escapePrompts =
        [
            "Read @../external-secret/outside.txt",
            "Read @.kittex-trash/item.txt",
            "Read @notes.md:hiddenstream",
            "Read @ext_junc/outside.txt"
        ];

        foreach (string escPrompt in escapePrompts)
        {
            bool blocked = false;
            try
            {
                _ = await runner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: project.Id,
                    Prompt: escPrompt,
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            }
            catch (WorkspaceScopeException)
            {
                blocked = true;
            }
            Require(blocked, $"AutoWithinProjectScope failed to block escape prompt '{escPrompt}' with outside_workspace_scope!");
        }

        // Narrower Deny grant on restricted/ overrides AutoWithinProjectScope
        _ = runner.Coordinator.FileTools.RecordGrant(
            projectId: project.Id,
            capability: WorkCapability.Write,
            scopeKind: WorkGrantScopeKind.ProjectScope,
            decision: WorkGrantDecision.Deny,
            scopePath: "restricted",
            reason: "Protect restricted directory");

        bool deniedNarrower = false;
        try
        {
            _ = await runner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Prompt: "Update @restricted/secret.md",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));
        }
        catch (WorkspaceValidationException ex) when (ex.ErrorCode == "permission_denied")
        {
            deniedNarrower = true;
        }
        Require(deniedNarrower && File.ReadAllText(secretPath, Utf8NoBom) == "DO NOT TOUCH\n",
            "Narrower Deny grant did not block write under AutoWithinProjectScope!");

        // 4D. BUG-M2-CHAL-01 + Multi-event Usage regression:
        // Narrower Read Deny grant on secrets/ blocks @secrets/api.txt BEFORE reading bytes or invoking external/Codex providers!
        string secretsDir = Path.Combine(wsRoot, "secrets");
        Directory.CreateDirectory(secretsDir);
        File.WriteAllText(Path.Combine(secretsDir, "api.txt"), "SECRET_KEY=initial\n", Utf8NoBom);

        _ = runner.Coordinator.FileTools.RecordGrant(
            projectId: project.Id,
            capability: WorkCapability.Read,
            scopeKind: WorkGrantScopeKind.ProjectScope,
            decision: WorkGrantDecision.Deny,
            scopePath: "secrets",
            reason: "Deny reading secrets directory");

        int providerInvocations = 0;
        var observedInstructions = new List<string>();
        int codexTransportInvocations = 0;

        var mockApiConn = chatStore.SaveConnection(new ChatConnection(
            Id: "mock-api-guard",
            DisplayName: "Mock API Guard",
            Model: "mock-work-v1",
            Provider: "compatible",
            EndpointOrigin: "http://127.0.0.1:18080",
            EndpointBaseUrl: "http://127.0.0.1:18080/v1",
            Capabilities: new EndpointCapabilities(Text: true, Streaming: true, Tools: true)));

        var mockCodexConn = chatStore.SaveConnection(new ChatConnection(
            Id: "mock-codex-guard",
            DisplayName: "Mock Codex Guard",
            Model: "gpt-5-codex",
            Provider: "codex",
            AccessKind: ConnectionAccessKind.SubscriptionSession,
            BillingKind: BillingProfileKind.PersonalSubscription,
            LifecycleState: SessionLifecycleState.Active));

        await using (var guardRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
            {
                Interlocked.Increment(ref providerInvocations);
                observedInstructions.Add(turnReq.SystemInstructions ?? "");
                return
                [
                    new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(40, null)),
                    new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Summarized allowed notes."),
                    new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(40, 15)),
                    new WorkModelStreamEvent(WorkModelEventKind.Completed)
                ];
            }),
            codexTransportFactory: (_, _, _) =>
            {
                Interlocked.Increment(ref codexTransportInvocations);
                return Task.FromResult<ICodexRpcTransport>(new MockCodexWorkTransport(new ConcurrentQueue<string>(), exhaustQuota: false, stallApproval: false));
            }))
        {
            bool apiDenied = false;
            try
            {
                _ = await guardRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: project.Id,
                    Connection: mockApiConn,
                    Prompt: "Summarize @secrets/api.txt",
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "permission_denied")
            {
                apiDenied = true;
            }

            Require(apiDenied && providerInvocations == 0 && observedInstructions.Count == 0,
                $"Expected @secrets/api.txt on API route to throw permission_denied with 0 provider calls, got apiDenied={apiDenied}, providerInvocations={providerInvocations}.");

            bool subagentDenied = false;
            try
            {
                _ = await guardRunner.DelegateSubagentAsync(new WorkSubagentRequest(
                    ProjectId: project.Id,
                    RoleName: "Reviewer",
                    Objective: "Inspect @secrets/api.txt",
                    Connection: mockApiConn,
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "permission_denied")
            {
                subagentDenied = true;
            }

            Require(subagentDenied && providerInvocations == 0,
                $"Expected subagent delegation with @secrets/api.txt to throw permission_denied with 0 provider calls, got subagentDenied={subagentDenied}, providerInvocations={providerInvocations}.");

            bool codexDenied = false;
            try
            {
                _ = await guardRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: project.Id,
                    Connection: mockCodexConn,
                    Prompt: "Summarize @secrets/api.txt",
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "permission_denied")
            {
                codexDenied = true;
            }

            Require(codexDenied && codexTransportInvocations == 0,
                $"Expected @secrets/api.txt on Codex route to throw permission_denied with 0 transport calls, got codexDenied={codexDenied}, codexTransportInvocations={codexTransportInvocations}.");

            // Allowed @notes.md still works AND multi-event Usage in a single StreamWorkTurnAsync turn is NOT double-counted!
            var allowedRes = await guardRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Connection: mockApiConn,
                Prompt: "Summarize @notes.md",
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands));

            Require(allowedRes.TaskStatus == WorkTaskStatus.Completed &&
                    providerInvocations == 1 &&
                    observedInstructions.Count == 1 &&
                    observedInstructions[0].Contains("@notes.md", StringComparison.Ordinal) &&
                    !observedInstructions[0].Contains("SECRET_KEY=initial", StringComparison.Ordinal),
                "Allowed @notes.md prompt failed or leaked denied secret bytes.");

            var allowedRootRun = store.GetWorkAgentRun(allowedRes.RootAgentRunId)!;
            Require(allowedRootRun.InputTokens == 40 && allowedRootRun.OutputTokens == 15 && allowedRootRun.TotalTokens == 55,
                $"Multi-event Usage in single StreamWorkTurnAsync turn was double-counted: got {allowedRootRun.InputTokens}/{allowedRootRun.OutputTokens}/{allowedRootRun.TotalTokens}, expected 40/15/55.");
        }

        // Model compare_revisions tool call against Read-denied path must fail with permission_denied without leaking revision diff text
        _ = runner.Coordinator.FileTools.BuildProjectTree(project.Id);
        File.WriteAllText(Path.Combine(secretsDir, "api.txt"), "SECRET_KEY=rotated_v2\n", Utf8NoBom);

        int compareTurnCount = 0;
        var compareToolOutputsSeen = new List<string>();
        await using (var compareGuardRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
            {
                int turnNum = Interlocked.Increment(ref compareTurnCount);
                foreach (var msg in turnReq.Messages)
                {
                    if (msg.Role == "tool" && !string.IsNullOrEmpty(msg.Content))
                        compareToolOutputsSeen.Add(msg.Content);
                }

                if (turnNum == 1)
                {
                    return
                    [
                        new WorkModelStreamEvent(
                            WorkModelEventKind.ToolCall,
                            ToolCall: new ChatToolCall(
                                Id: "call_cmp_denied",
                                Name: "compare_revisions",
                                ArgumentsJson: "{\"path\":\"secrets/api.txt\",\"left\":\"baseline\",\"right\":\"disk\"}")),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                }

                return
                [
                    new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Done."),
                    new WorkModelStreamEvent(WorkModelEventKind.Completed)
                ];
            })))
        {
            bool compareDenied = false;
            try
            {
                _ = await compareGuardRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: project.Id,
                    Connection: mockApiConn,
                    Prompt: "Check recent revision changes",
                    Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            }
            catch (WorkspaceValidationException ex) when (ex.ErrorCode == "permission_denied")
            {
                compareDenied = true;
            }

            Require(compareDenied &&
                    compareTurnCount == 1 &&
                    compareToolOutputsSeen.All(static o => !o.Contains("SECRET_KEY=", StringComparison.Ordinal)),
                $"Expected compare_revisions on Read-denied secrets/api.txt to throw permission_denied on turn 1 without leaking diff text (compareDenied={compareDenied}, compareTurnCount={compareTurnCount}).");
        }
    }

    // ==================== 5. Hierarchical Subagents, Per-Agent Stop & Crash Reconciliation ====================

    private static async Task CheckHierarchicalSubagentsPerAgentStopAndCrashReconciliationAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        string targetFile = Path.Combine(wsRoot, "Reconcile.cs");
        File.WriteAllText(targetFile, "// v1\n", Utf8NoBom);

        string projectId;
        string crashTaskId;
        string crashStepId;
        string expectedLandedContent = "// v2 landed before crash\n";

        using (var store = new WorkspaceStore(profileDir))
        {
            await using var runner = new WorkAgentRunner(store);
            var project = store.CreateProject("Subagent Hierarchy Project", wsRoot);
            projectId = project.Id;
            var task = store.CreateWorkTask(projectId, "thread-h", "Subagent Stop Test");
            store.SetWorkExecutionPolicy(projectId, WorkExecutionPolicy.AutoWithinProjectScope);
            _ = runner.Coordinator.FileTools.RecordGrant(projectId, WorkCapability.Command, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");
            _ = runner.Coordinator.FileTools.RecordGrant(projectId, WorkCapability.Write, WorkGrantScopeKind.ProjectScope, WorkGrantDecision.Allow, ".");

            // Root -> Child A (with Grandchild A1 + live ping process) + Sibling Child B
            var rootStarted = runner.StartSubagentInBackground(new WorkSubagentRequest(
                ProjectId: projectId,
                TaskId: task.Id,
                RoleName: "Root Orchestrator",
                Objective: "Coordinate parallel subagents",
                SimulateDurationMs: 10_000));

            var childA = runner.StartSubagentInBackground(new WorkSubagentRequest(
                ProjectId: projectId,
                TaskId: task.Id,
                ParentAgentRunId: rootStarted.Id,
                RoleName: "Child A",
                Objective: "Long child A",
                SimulateDurationMs: 10_000));

            var grandchildA1 = runner.StartSubagentInBackground(new WorkSubagentRequest(
                ProjectId: projectId,
                TaskId: task.Id,
                ParentAgentRunId: childA.Id,
                RoleName: "Grandchild A1",
                Objective: "Nested grandchild under A",
                SimulateDurationMs: 10_000));

            // Attach a real long-running child process to Child A
            string pingExe = Path.Combine(Environment.SystemDirectory, "PING.EXE");
            var cmdPreview = runner.Coordinator.CommandRunner.CreatePreview(
                projectId, pingExe, ["-n", "20", "127.0.0.1"], ".", "Background ping under Child A", timeoutMs: 30_000, taskId: task.Id);
            var startedPing = runner.Coordinator.CommandRunner.Start(cmdPreview.CommandRunId);
            runner.RegisterAgentCommandRun(childA.Id, startedPing.CommandRunId);

            var siblingBTask = runner.DelegateSubagentAsync(new WorkSubagentRequest(
                ProjectId: projectId,
                TaskId: task.Id,
                ParentAgentRunId: rootStarted.Id,
                RoleName: "Sibling B",
                Objective: "Fast sibling B",
                SimulateDurationMs: 180));

            // Stop ONLY Child A -> must stop Child A + Grandchild A1 + Child A's ping process, leaving Sibling B & Root alive!
            var (stoppedOk, stoppedTarget, stoppedDescendants) = await runner.StopAgentRunDetailedAsync(childA.Id);
            Require(stoppedOk &&
                    stoppedTarget.Status == WorkAgentRunStatus.Stopped &&
                    stoppedDescendants.Contains(grandchildA1.Id),
                "Stopping Child A did not stop Child A and Grandchild A1.");

            var pingAfterStop = store.RequireWorkCommandRun(startedPing.CommandRunId);
            Require(pingAfterStop.Status == WorkCommandStatus.Cancelled,
                $"Expected Child A's command run to be cancelled on agent stop, got {pingAfterStop.Status}.");

            var completedSiblingB = await siblingBTask;
            Require(completedSiblingB.Status == WorkAgentRunStatus.Completed,
                $"Stopping Child A unexpectedly aborted Sibling B ({completedSiblingB.Status})!");
            Require(store.GetWorkAgentRun(rootStarted.Id)!.Status == WorkAgentRunStatus.Running,
                "Stopping Child A unexpectedly stopped Parent Root run!");

            // Now stop Root -> cascades to any newly spawned child C
            var childC = runner.StartSubagentInBackground(new WorkSubagentRequest(
                ProjectId: projectId,
                TaskId: task.Id,
                ParentAgentRunId: rootStarted.Id,
                RoleName: "Child C",
                Objective: "Active child C",
                SimulateDurationMs: 10_000));

            var (_, stoppedRoot, rootStoppedDesc) = await runner.StopAgentRunDetailedAsync(rootStarted.Id);
            Require(stoppedRoot.Status == WorkAgentRunStatus.Stopped && rootStoppedDesc.Contains(childC.Id),
                "Stopping Root did not cascade to active Child C.");

            // Set up mid-commit crash state for cold-restart reconciliation check
            var crashTask = store.CreateWorkTask(projectId, "thread-crash", "Mid-Commit Crash Task",
                [new WorkStepDraft("Write Reconcile.cs", WorkStepKind.Write, "Reconcile.cs")]);
            crashTaskId = crashTask.Id;
            crashStepId = crashTask.Steps[0].Id;

            var staged = runner.Coordinator.FileTools.StageFileChange(
                projectId, "Reconcile.cs", expectedLandedContent, crashTaskId, crashStepId, crashTask.Steps[0].OperationId);
            var writeGrant = runner.Coordinator.FileTools.RecordGrant(
                projectId, WorkCapability.Write, WorkGrantScopeKind.Once, WorkGrantDecision.Allow,
                "Reconcile.cs", staged.OperationId, crashTaskId, crashStepId);

            string stagedIdForCrash = staged.Id;
            string grantIdForCrash = writeGrant.Id;
            File.WriteAllText(targetFile, expectedLandedContent, Utf8NoBom); // Landed on disk right before simulated crash!
            _ = store.SetWorkTaskStatus(crashTaskId, WorkTaskStatus.Running);
            _ = store.UpsertWorkAgentRun(new WorkAgentRunRecord(
                Id: "crashed-agent-run",
                ProjectId: projectId,
                TaskId: crashTaskId,
                ThreadId: "thread-crash",
                ParentAgentRunId: null,
                RoleName: "Primary Work Agent",
                Objective: "Crash test",
                Provider: "local",
                ConnectionId: "local-work",
                Model: "scripted",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                Status: WorkAgentRunStatus.Running,
                ReasoningTrace: "In flight",
                ToolOutputSummary: "",
                InputTokens: 10,
                OutputTokens: 5,
                TotalTokens: 15,
                ErrorCode: null,
                StartedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                CompletedUtc: null,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            _ = stagedIdForCrash;
            _ = grantIdForCrash;
        }

        // Inject mid-commit SQLite crash state (step & staged change in 'committing', grant consumed, disk bytes already written)
        using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(profileDir, "workspace.db"),
            Pooling = false
        }.ToString()))
        {
            rawConn.Open();
            using var sql = rawConn.CreateCommand();
            sql.CommandText = """
                UPDATE work_staged_changes SET status = 'committing' WHERE task_id = $tid;
                UPDATE work_steps SET status = 'committing' WHERE id = $sid;
                UPDATE work_grants SET consumed = 1 WHERE task_id = $tid AND scope_kind = 'once';
                """;
            sql.Parameters.AddWithValue("$tid", crashTaskId);
            sql.Parameters.AddWithValue("$sid", crashStepId);
            sql.ExecuteNonQuery();
        }

        // Cold reopen & reconcile
        using (var reopened = new WorkspaceStore(profileDir))
        {
            await using var runner = new WorkAgentRunner(reopened);
            var report = runner.ReconcileProjectOrTask(projectId, crashTaskId);
            Require(report is not null && report.ReconciledFromDiskStepIds.Contains(crashStepId),
                "Cold-restart reconciliation did not reconcile landed disk SHA-256 without re-executing.");

            var reconciledStep = reopened.RequireWorkStep(crashStepId);
            Require(reconciledStep.Status == WorkStepStatus.Completed && reconciledStep.ExecutionCount == 1,
                $"Expected reconciled step Completed with ExecutionCount==1, got {reconciledStep.Status} / {reconciledStep.ExecutionCount}.");

            var crashedAgent = reopened.GetWorkAgentRun("crashed-agent-run")!;
            Require(crashedAgent.Status == WorkAgentRunStatus.Interrupted,
                $"Expected in-flight agent run to reconcile to Interrupted, got {crashedAgent.Status}.");
        }
    }

    // ==================== 6. Headless --cli & --batch Across All 8 work-* Verbs ====================

    private static async Task CheckHeadlessCliAndBatchAllEightVerbsAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(Path.Combine(wsRoot, "src"));
        File.WriteAllText(Path.Combine(wsRoot, "src", "Widget.cs"), "// v1\npublic class Widget {}\n", Utf8NoBom);

        string kittexExe = ResolveKittexDesktopExecutable();

        // Single-command project creation + work-policy set/get
        using var projDoc = await RunCliSingleAsync(kittexExe, profileDir,
            ["project-create", "--name", "CLI Work Repo", "--root-path", wsRoot]);
        string projectId = projDoc.RootElement.GetProperty("data").GetProperty("id").GetString()!;

        using var polSet = await RunCliSingleAsync(kittexExe, profileDir,
            ["work-policy", "--project-id", projectId, "--action", "set", "--policy", "auto_within_project_scope"]);
        Require(polSet.RootElement.GetProperty("ok").GetBoolean() &&
                polSet.RootElement.GetProperty("policy").GetString() == "auto_within_project_scope" &&
                polSet.RootElement.GetProperty("data").GetProperty("policy").GetString() == "auto_within_project_scope",
            "work-policy dual JSON envelope failed.");

        // work-tree mention + preview
        using var mentionDoc = await RunCliSingleAsync(kittexExe, profileDir,
            ["work-tree", "--project-id", projectId, "--action", "mention", "--relative-path", "src/Widget.cs", "--draft", "Update ", "--caret", "7"]);
        Require(mentionDoc.RootElement.GetProperty("mentionToken").GetString() == "@src/Widget.cs" &&
                mentionDoc.RootElement.GetProperty("updatedDraft").GetString()!.Contains("@src/Widget.cs", StringComparison.Ordinal),
            "work-tree --action mention failed.");

        // work-prompt single-command run
        using var promptDoc = await RunCliSingleAsync(kittexExe, profileDir,
            ["work-prompt", "--project-id", projectId, "--prompt", "Explore @src/Widget.cs, edit it, and compare revisions"]);
        Require(promptDoc.RootElement.GetProperty("taskStatus").GetString() == "completed" &&
                promptDoc.RootElement.GetProperty("subagentsCount").GetInt32() >= 1 &&
                promptDoc.RootElement.GetProperty("touchedFilesCount").GetInt32() >= 1,
            "work-prompt single-command failed.");
        string taskId = promptDoc.RootElement.GetProperty("taskId").GetString()!;

        // work-stream, work-tree, work-revision-diff, work-terminal, and --cli batch live delegate/inspect/stop + revert-all!
        string[] batchLines =
        [
            JsonSerializer.Serialize(new { command = "work-stream", args = new { projectId, taskId } }),
            JsonSerializer.Serialize(new { command = "work-tree", args = new { projectId, taskId, action = "tree" } }),
            JsonSerializer.Serialize(new { command = "work-revision-diff", args = new { projectId, relativePath = "src/Widget.cs", left = "rev:1", right = "rev:2", layout = "side_by_side" } }),
            JsonSerializer.Serialize(new { command = "work-terminal", args = new { projectId, taskId, action = "status" } }),
            JsonSerializer.Serialize(new { command = "work-agents", args = new { projectId, taskId, action = "delegate", role = "BgTester", objective = "Long simulated run", simulateDurationMs = 5000, wait = false, @async = true } })
        ];

        var batchDocs1 = await RunCliBatchAsync(kittexExe, profileDir, batchLines);
        Require(batchDocs1.Count == 5, $"Expected 5 batch responses, got {batchDocs1.Count}.");
        Require(batchDocs1[0].RootElement.GetProperty("planBanner").GetProperty("taskId").GetString() == taskId &&
                batchDocs1[0].RootElement.GetProperty("activities").GetArrayLength() >= 5,
            "work-stream batch check failed.");
        Require(batchDocs1[2].RootElement.GetProperty("layout").GetString() == "side_by_side" &&
                batchDocs1[2].RootElement.GetProperty("sideBySideRows").GetArrayLength() > 0,
            "work-revision-diff batch check failed.");
        Require(batchDocs1[3].RootElement.GetProperty("commands").GetArrayLength() >= 1,
            "work-terminal --action status batch check failed.");
        Require(batchDocs1[4].RootElement.GetProperty("status").GetString() == "running",
            "work-agents --action delegate --wait false --async true did not return running status immediately.");
        foreach (var d in batchDocs1) d.Dispose();

        // Test in-session batch delegate -> inspect running -> stop -> inspect stopped + revert-all in one continuous batch session!
        using var batchProc = StartCliBatchProcess(kittexExe, profileDir);
        try
        {
            await batchProc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                command = "work-agents",
                args = new { projectId, taskId, action = "delegate", role = "LiveStopTarget", objective = "Wait to be stopped", simulateDurationMs = 8000, wait = false, @async = true }
            }));
            await batchProc.StandardInput.FlushAsync();
            using var delResp = JsonDocument.Parse((await batchProc.StandardOutput.ReadLineAsync())!);
            string liveRunId = delResp.RootElement.GetProperty("agentRunId").GetString()!;
            Require(delResp.RootElement.GetProperty("status").GetString() == "running", "Expected live batch subagent to start in running status.");

            await batchProc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                command = "work-agents",
                args = new { projectId, action = "inspect", agentRunId = liveRunId }
            }));
            await batchProc.StandardInput.FlushAsync();
            using var inspResp = JsonDocument.Parse((await batchProc.StandardOutput.ReadLineAsync())!);
            Require(inspResp.RootElement.GetProperty("agents")[0].GetProperty("status").GetString() == "running",
                "Expected work-agents --action inspect to observe live 'running' status.");

            await batchProc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                command = "work-agents",
                args = new { projectId, action = "stop", agentRunId = liveRunId }
            }));
            await batchProc.StandardInput.FlushAsync();
            using var stopResp = JsonDocument.Parse((await batchProc.StandardOutput.ReadLineAsync())!);
            Require(stopResp.RootElement.GetProperty("status").GetString() == "stopped",
                "Expected work-agents --action stop to transition subagent to 'stopped'.");

            await batchProc.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                command = "work-changes",
                args = new { projectId, taskId, action = "revert-all" }
            }));
            await batchProc.StandardInput.FlushAsync();
            using var revAllResp = JsonDocument.Parse((await batchProc.StandardOutput.ReadLineAsync())!);
            Require(revAllResp.RootElement.GetProperty("touchedFilesCount").GetInt32() == 0,
                "Expected work-changes --action revert-all to restore touchedFilesCount == 0.");

            batchProc.StandardInput.Close();
            await batchProc.WaitForExitAsync();
        }
        finally
        {
            if (!batchProc.HasExited)
                batchProc.Kill(entireProcessTree: true);
        }

        Require(File.ReadAllText(Path.Combine(wsRoot, "src", "Widget.cs"), Utf8NoBom) == "// v1\npublic class Widget {}\n",
            "work-changes --action revert-all did not restore original Widget.cs bytes.");
    }

    // ==================== Test Fixtures & Helpers ====================

    private static string ResolveKittexDesktopExecutable()
    {
        string repoRoot = FindRepoRoot();
        VerifyFindRepoRootFallback(repoRoot);
        string[] candidates =
        [
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "Kittex.exe"),
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Debug", "net10.0", "Kittex.exe")
        ];

        foreach (string c in candidates)
        {
            if (File.Exists(c))
                return c;
        }

        throw new FileNotFoundException("Could not locate built Kittex.exe for CLI integration check.");
    }

    private static async Task<JsonDocument> RunCliSingleAsync(string exePath, string profileDir, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Utf8NoBom
        };
        psi.ArgumentList.Add("--cli");
        foreach (string a in args)
            psi.ArgumentList.Add(a);
        psi.ArgumentList.Add("--profile-dir");
        psi.ArgumentList.Add(profileDir);
        psi.ArgumentList.Add("--isolated-vault");

        using var proc = Process.Start(psi)!;
        string stdout = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);
        string firstLine = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault()
            ?? throw new InvalidOperationException($"CLI returned empty stdout for {string.Join(' ', args)}.");
        return JsonDocument.Parse(firstLine);
    }

    private static async Task<List<JsonDocument>> RunCliBatchAsync(string exePath, string profileDir, IReadOnlyList<string> jsonLines)
    {
        using var proc = StartCliBatchProcess(exePath, profileDir);
        foreach (string line in jsonLines)
            await proc.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
        proc.StandardInput.Close();

        string stdout = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await proc.WaitForExitAsync().ConfigureAwait(false);

        var docs = new List<JsonDocument>();
        foreach (string line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            docs.Add(JsonDocument.Parse(line));
        return docs;
    }

    private static Process StartCliBatchProcess(string exePath, string profileDir)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom
        };
        psi.ArgumentList.Add("--cli");
        psi.ArgumentList.Add("batch");
        psi.ArgumentList.Add("--profile-dir");
        psi.ArgumentList.Add(profileDir);
        psi.ArgumentList.Add("--isolated-vault");
        return Process.Start(psi)!;
    }

    private static void CreateDirectoryJunction(string linkPath, string targetDir)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("mklink");
        psi.ArgumentList.Add("/J");
        psi.ArgumentList.Add(linkPath);
        psi.ArgumentList.Add(targetDir);
        using var p = Process.Start(psi)!;
        p.WaitForExit(5000);
        Require(p.ExitCode == 0 && Directory.Exists(linkPath), $"Failed to create test directory junction at {linkPath}.");
    }

    private static void VerifyFindRepoRootFallback(string expectedRepoRoot)
    {
        string outOfTreeDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kittex-AgenticOutOfTreeProbe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outOfTreeDir);
        try
        {
            string resolvedViaCwd = FindRepoRoot(outOfTreeDir, Path.Combine(expectedRepoRoot, "tests"));
            Require(string.Equals(Path.GetFullPath(resolvedViaCwd), Path.GetFullPath(expectedRepoRoot), StringComparison.OrdinalIgnoreCase),
                $"FindRepoRoot fallback failed to resolve '{expectedRepoRoot}' via currentDirectory when baseDirectory was out-of-tree.");

            bool threwWhenBothOutside = false;
            try
            {
                _ = FindRepoRoot(outOfTreeDir, outOfTreeDir);
            }
            catch (InvalidOperationException)
            {
                threwWhenBothOutside = true;
            }
            Require(threwWhenBothOutside, "FindRepoRoot did not throw InvalidOperationException when neither seed had Kittex.slnx.");
        }
        finally
        {
            SafeDeleteDirectory(outOfTreeDir);
        }
    }

    private static string FindRepoRoot() =>
        FindRepoRoot(AppContext.BaseDirectory, Directory.GetCurrentDirectory());

    private static string FindRepoRoot(string? baseDirectory, string? currentDirectory)
    {
        string[] seeds = [baseDirectory ?? "", currentDirectory ?? ""];
        foreach (string seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed))
                continue;

            var dir = new DirectoryInfo(Path.GetFullPath(seed));
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "Kittex.slnx")))
                    return dir.FullName;
                dir = dir.Parent;
            }
        }

        throw new InvalidOperationException(
            $"Could not locate Kittex.slnx from AppContext.BaseDirectory ('{baseDirectory}') or Directory.GetCurrentDirectory ('{currentDirectory}').");
    }

    private static HttpResponseMessage CreateSseResponse(string ssePayload)
    {
        var resp = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Utf8NoBom.GetBytes(ssePayload))
        };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        return resp;
    }

    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return;

            foreach (var sub in new DirectoryInfo(path).EnumerateDirectories("*", SearchOption.AllDirectories))
            {
                if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    try { sub.Delete(recursive: false); } catch { }
                }
            }

            Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException($"[AgenticWorkChecks] {message}");
    }

    private sealed class DelegateSseHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }

    private sealed class CallbackWorkModelProvider(Func<WorkModelTurnRequest, IReadOnlyList<WorkModelStreamEvent>> handler) : IWorkModelProvider
    {
        public async IAsyncEnumerable<WorkModelStreamEvent> StreamWorkTurnAsync(
            WorkModelTurnRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var ev in handler(request))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return ev;
                await Task.Yield();
            }
        }
    }

    private sealed class MockCodexWorkTransport : ICodexRpcTransport
    {
        private readonly Channel<string> _toClient = Channel.CreateUnbounded<string>();
        private readonly ConcurrentQueue<string> _observedDecisions;
        private readonly bool _exhaustQuota;
        private readonly bool _stallApproval;
        private readonly bool _requestOutsideScope;
        private TaskCompletionSource<string>? _approvalWaiter;

        public MockCodexWorkTransport(
            ConcurrentQueue<string> observedDecisions,
            bool exhaustQuota,
            bool stallApproval,
            bool requestOutsideScope = false)
        {
            _observedDecisions = observedDecisions;
            _exhaustQuota = exhaustQuota;
            _stallApproval = stallApproval;
            _requestOutsideScope = requestOutsideScope;
        }

        public async Task WriteLineAsync(string jsonLine, CancellationToken cancellationToken = default)
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;

            if (root.TryGetProperty("method", out var methodProp))
            {
                string method = methodProp.GetString() ?? "";
                long id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : 0;

                switch (method)
                {
                    case "initialize":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { userAgent = "codex-mock/1.0" } }));
                        break;

                    case "account/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new
                            {
                                requiresOpenaiAuth = true,
                                account = new { type = "chatgpt", planType = "plus", email = "dev@example.com" }
                            }
                        }));
                        break;

                    case "account/rateLimits/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new
                            {
                                ordinaryUsageAllowed = !_exhaustQuota,
                                rateLimits = new
                                {
                                    planType = "plus",
                                    spendControlReached = _exhaustQuota,
                                    primary = new { usedPercent = _exhaustQuota ? 100 : 20, windowDurationMins = 300 }
                                }
                            }
                        }));
                        break;

                    case "thread/start":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { thread = new { id = "codex-thread-1" } }
                        }));
                        break;

                    case "turn/start":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { turn = new { id = "codex-turn-1", status = "inProgress" } }
                        }));
                        _ = Task.Run(DriveServerTurnAsync);
                        break;

                    case "turn/interrupt":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { } }));
                        break;
                }
            }
            else if (root.TryGetProperty("result", out var resEl) &&
                     resEl.ValueKind == JsonValueKind.Object &&
                     resEl.TryGetProperty("decision", out var decEl))
            {
                string dec = decEl.GetString() ?? "";
                _observedDecisions.Enqueue(dec);
                _approvalWaiter?.TrySetResult(dec);
            }

            await Task.CompletedTask;
        }

        private async Task DriveServerTurnAsync()
        {
            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "item/reasoning/summaryTextDelta",
                @params = new { threadId = "codex-thread-1", delta = "Inspecting repository via Codex..." }
            }));

            _approvalWaiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                id = 9001,
                method = "item/fileChange/requestApproval",
                @params = new
                {
                    threadId = "codex-thread-1",
                    turnId = "codex-turn-1",
                    itemId = "item-fc-1",
                    grantRoot = _requestOutsideScope ? "../outside-escape" : "README.md",
                    reason = "Update README.md"
                }
            }));

            if (_stallApproval)
            {
                await _approvalWaiter.Task.ConfigureAwait(false);
                return;
            }

            _ = await _approvalWaiter.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);

            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "item/completed",
                @params = new
                {
                    threadId = "codex-thread-1",
                    item = new { id = "item-cmd-1", type = "commandExecution", command = "dotnet --version", aggregatedOutput = "10.0.404\n", exitCode = 0, status = "completed" }
                }
            }));

            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "item/completed",
                @params = new
                {
                    threadId = "codex-thread-1",
                    item = new { id = "item-fc-1", type = "fileChange", path = "README.md", diff = "@@ -1 +1,2 @@\n # Demo\n+Updated\n", linesAdded = 1, linesRemoved = 0, status = "completed" }
                }
            }));

            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "thread/tokenUsage/updated",
                @params = new
                {
                    threadId = "codex-thread-1",
                    tokenUsage = new { last = new { inputTokens = 120, outputTokens = 45 } }
                }
            }));

            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "item/agentMessage/delta",
                @params = new { threadId = "codex-thread-1", delta = "Codex session completed successfully." }
            }));

            _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
            {
                method = "turn/completed",
                @params = new { threadId = "codex-thread-1", turn = new { id = "codex-turn-1", status = "completed" } }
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

    private static async Task CheckStreamCodexRpcTransportConcurrencyAsync()
    {
        for (int round = 0; round < 40; round++)
        {
            using var clientToServer = new MemoryStream();
            using var serverToClient = new MemoryStream();
            var transport = new StreamCodexRpcTransport(clientToServer, serverToClient, leaveOpen: true);

            using var startGate = new ManualResetEventSlim(false);
            var tasks = new List<Task>(33);

            for (int w = 0; w < 30; w++)
            {
                int writerIndex = w;
                tasks.Add(Task.Run(async () =>
                {
                    startGate.Wait();
                    try
                    {
                        await transport.WriteLineAsync($"{{\"round\":{round},\"w\":{writerIndex}}}").ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }));
            }

            for (int d = 0; d < 3; d++)
            {
                tasks.Add(Task.Run(async () =>
                {
                    startGate.Wait();
                    await transport.DisposeAsync().ConfigureAwait(false);
                }));
            }

            startGate.Set();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
    }

    // ==================== 7. Sandbox Link Guards & Zero-Stat Binary Artifact Edit Suppression ====================

    private static async Task CheckArtifactSandboxLinkGuardsAndZeroStatBinaryEditSuppressionAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        File.WriteAllText(Path.Combine(wsRoot, "notes.md"), "# Initial Notes\nLine one.\n", Utf8NoBom);

        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        await using var docWorker = new DocumentWorkerClient();

        var project = store.CreateProject("Artifact Polish Project", wsRoot, instructions: "Keep executive deliverables concise.");
        store.SetWorkExecutionPolicy(project.Id, WorkExecutionPolicy.AutoWithinProjectScope);

        string expectedNoSandboxRule = ChatArtifactCoordinator.ArtifactNoSandboxLinksInstruction;
        Require(!string.IsNullOrWhiteSpace(expectedNoSandboxRule) &&
                expectedNoSandboxRule.Contains("sandbox:/mnt/data/", StringComparison.Ordinal) &&
                expectedNoSandboxRule.Contains("attachment://", StringComparison.Ordinal) &&
                expectedNoSandboxRule.Contains("file://", StringComparison.Ordinal),
            "ChatArtifactCoordinator.ArtifactNoSandboxLinksInstruction did not contain expected URI guard guidance.");

        // 7A. Verify ArtifactNoSandboxLinksInstruction across ChatArtifactCoordinator (including UNBOUND artifact-intent turns!),
        //     WorkAgentRunner (root + subagent), and CodexWorkSessionAdapter (both via WorkAgentRunner and direct null-instructions call).
        var apiConn = chatStore.SaveConnection(new ChatConnection(
            Id: "art-polish-api",
            DisplayName: "OpenAI Polish",
            Model: "gpt-5.2",
            Provider: "openai",
            ThinkingEffort: ThinkingEffort.High));

        var capturedChatInstructions = new List<string>();
        var mockChatWorkProvider = new CallbackWorkModelProvider(req =>
        {
            capturedChatInstructions.Add(req.SystemInstructions ?? "");
            return
            [
                new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Prepared clean response without fake links."),
                new WorkModelStreamEvent(WorkModelEventKind.Completed)
            ];
        });

        await using (var chatCoordinator = new ChatArtifactCoordinator(store, chatStore, worker: docWorker))
        {
            // Unbound thread (no project binding!) with artifact-intent prompt MUST include ArtifactNoSandboxLinksInstruction
            var unboundArtifactThread = chatStore.CreateThread();
            _ = await chatCoordinator.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: unboundArtifactThread.Id,
                Prompt: "Create a quarterly risk analysis report PDF with mitigation tables",
                Connection: apiConn,
                ModelProviderOverride: mockChatWorkProvider));

            Require(capturedChatInstructions.Count == 1 &&
                    capturedChatInstructions[0].Contains(expectedNoSandboxRule, StringComparison.Ordinal),
                $"Unbound artifact-intent Chat turn omitted ArtifactNoSandboxLinksInstruction: '{capturedChatInstructions.FirstOrDefault()}'");

            // Unbound thread with plain non-artifact greeting stays clean (empty system instructions)
            var unboundPlainThread = chatStore.CreateThread();
            _ = await chatCoordinator.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: unboundPlainThread.Id,
                Prompt: "Good morning!",
                Connection: apiConn,
                ModelProviderOverride: mockChatWorkProvider));
            Require(capturedChatInstructions.Count == 2 && string.IsNullOrEmpty(capturedChatInstructions[1]),
                "Plain non-artifact unbound Chat greeting should not inject heavy artifact instructions.");

            // Project-bound Chat thread includes both ArtifactNoSandboxLinksInstruction and project instructions
            var boundChatThread = chatStore.CreateThread();
            _ = store.BindThread(boundChatThread.Id, project.Id, isPrivate: false);
            _ = await chatCoordinator.RunTurnAsync(new ChatArtifactTurnRequest(
                ThreadId: boundChatThread.Id,
                Prompt: "Check workspace status",
                Connection: apiConn,
                ModelProviderOverride: mockChatWorkProvider));
            Require(capturedChatInstructions.Count == 3 &&
                    capturedChatInstructions[2].Contains(expectedNoSandboxRule, StringComparison.Ordinal) &&
                    capturedChatInstructions[2].Contains("Keep executive deliverables concise.", StringComparison.Ordinal),
                "Project-bound Chat turn omitted ArtifactNoSandboxLinksInstruction or project instructions.");
        }

        // WorkAgentRunner system instructions (BuildSystemInstructions + live RunPromptAsync + DelegateSubagentAsync)
        var capturedWorkInstructions = new List<string>();
        await using (var sysCheckRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            providerFactory: _ => new CallbackWorkModelProvider(req =>
            {
                capturedWorkInstructions.Add(req.SystemInstructions ?? "");
                return
                [
                    new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Work turn done."),
                    new WorkModelStreamEvent(WorkModelEventKind.Completed)
                ];
            }),
            documentWorker: docWorker))
        {
            string builtSys = sysCheckRunner.BuildSystemInstructions(project, null, apiConn, "Draft report");
            Require(builtSys.Contains(expectedNoSandboxRule, StringComparison.Ordinal),
                "WorkAgentRunner.BuildSystemInstructions omitted ArtifactNoSandboxLinksInstruction.");

            _ = await sysCheckRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Connection: apiConn,
                Prompt: "Draft report",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));

            _ = await sysCheckRunner.DelegateSubagentAsync(new WorkSubagentRequest(
                ProjectId: project.Id,
                RoleName: "ArtifactWriter",
                Objective: "Prepare appendix section",
                Connection: apiConn,
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));

            Require(capturedWorkInstructions.Count == 2 &&
                    capturedWorkInstructions.All(s => s.Contains(expectedNoSandboxRule, StringComparison.Ordinal)),
                "WorkAgentRunner root or subagent turn omitted ArtifactNoSandboxLinksInstruction.");
        }

        // CodexWorkSessionAdapter developerInstructions (both via WorkAgentRunner and direct ExecuteTurnAsync with null systemInstructions)
        var capturedCodexDevInstructions = new ConcurrentQueue<string>();
        var capturedCodexEfforts = new ConcurrentQueue<string?>();
        var codexConn = chatStore.SaveConnection(new ChatConnection(
            Id: "codex-polish",
            DisplayName: "Codex Polish",
            Model: "gpt-5.2-codex",
            Provider: "codex",
            AccessKind: ConnectionAccessKind.SubscriptionSession,
            BillingKind: BillingProfileKind.PersonalSubscription,
            ThinkingEffort: ThinkingEffort.ExtraHigh));

        await using (var codexRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            codexTransportFactory: (_, _, _) => Task.FromResult<ICodexRpcTransport>(
                new InspectingCodexWorkTransport(capturedCodexDevInstructions, capturedCodexEfforts)),
            documentWorker: docWorker))
        {
            var codexRes = await codexRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Connection: codexConn,
                Prompt: "Generate architecture brief via Codex",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));
            Require(codexRes.TaskStatus == WorkTaskStatus.Completed, "Codex polish check turn failed.");

            // Direct CodexWorkSessionAdapter call with null systemInstructions
            var directAdapter = new CodexWorkSessionAdapter(
                store: store,
                coordinator: codexRunner.Coordinator,
                chatStore: chatStore,
                transportFactory: (_, _, _) => Task.FromResult<ICodexRpcTransport>(
                    new InspectingCodexWorkTransport(capturedCodexDevInstructions, capturedCodexEfforts)),
                documentWorker: docWorker);
            var directTask = store.CreateWorkTask(project.Id, codexRes.ThreadId, "Direct Adapter Null Instructions");
            var directAgentRun = store.UpsertWorkAgentRun(new WorkAgentRunRecord(
                Id: $"direct_codex_{Guid.NewGuid():N}",
                ProjectId: project.Id,
                TaskId: directTask.Id,
                ThreadId: codexRes.ThreadId,
                ParentAgentRunId: null,
                RoleName: "Codex Direct",
                Objective: "Direct check",
                Provider: "codex",
                ConnectionId: codexConn.Id,
                Model: codexConn.Model,
                Policy: WorkExecutionPolicy.AutoWithinProjectScope,
                Status: WorkAgentRunStatus.Running,
                ReasoningTrace: "",
                ToolOutputSummary: "",
                InputTokens: 0,
                OutputTokens: 0,
                TotalTokens: 0,
                ErrorCode: null,
                StartedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                CompletedUtc: null,
                UpdatedUtc: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

            _ = await directAdapter.ExecuteTurnAsync(
                project: project,
                task: directTask,
                threadId: codexRes.ThreadId,
                connection: codexConn with { ThinkingEffort = ThinkingEffort.Default },
                prompt: "Direct adapter turn",
                systemInstructions: null,
                policy: WorkExecutionPolicy.AutoWithinProjectScope,
                approvePlan: false,
                inlineDecision: null,
                rootAgentRun: directAgentRun,
                turnId: null,
                onProgress: null,
                cancellationToken: CancellationToken.None);
        }

        var devInstArray = capturedCodexDevInstructions.ToArray();
        var codexEffortArray = capturedCodexEfforts.ToArray();
        Require(devInstArray.Length == 2 &&
                devInstArray.All(d => d.Contains(expectedNoSandboxRule, StringComparison.Ordinal)),
            "CodexWorkSessionAdapter failed to include ArtifactNoSandboxLinksInstruction in thread/start developerInstructions.");
        Require(codexEffortArray.Length == 2 &&
                codexEffortArray[0] == "xhigh" &&
                codexEffortArray[1] is null,
            $"CodexWorkSessionAdapter turn/start effort forwarding mismatch: [{string.Join(", ", codexEffortArray.Select(static e => e ?? "null"))}]");

        // 7B. Verify IsSandboxOrLocalArtifactUri, MatchArtifactCardForSandboxUri, and RewriteOrStripSandboxLinks
        var uriMatrix = new (string? RawUri, bool ExpectedMatch, string? ExpectedHint)[]
        {
            ("sandbox:/mnt/data/CNIT480_Risk_Report.pdf", true, "CNIT480_Risk_Report.pdf"),
            ("sandbox:///mnt/data/exports/Risk%20Matrix%20v2.xlsx?download=1#Summary", true, "Risk Matrix v2.xlsx"),
            ("attachment://turn-42/Executive-Deck.pptx", true, "Executive-Deck.pptx"),
            ("file:///C:/Users/Ryan/Documents/Quarterly_Brief.docx", true, "Quarterly_Brief.docx"),
            ("/mnt/data/Architecture_Overview.pdf", true, "Architecture_Overview.pdf"),
            ("<sandbox:/mnt/data/Wrapped.pdf>", true, "Wrapped.pdf"),
            ("https://example.com/mnt/data/Public.pdf", false, null),
            ("mailto:security@example.com", false, null),
            ("", false, null),
            (null, false, null)
        };

        foreach (var (rawUri, expectedMatch, expectedHint) in uriMatrix)
        {
            bool actualMatch = ChatArtifactCoordinator.IsSandboxOrLocalArtifactUri(rawUri, out string? actualHint);
            Require(actualMatch == expectedMatch && actualHint == expectedHint,
                $"IsSandboxOrLocalArtifactUri('{rawUri}') expected ({expectedMatch}, '{expectedHint}'), got ({actualMatch}, '{actualHint}').");
        }

        var cardDocx = new ConversationArtifactCard(
            "card-1", "th-1", "t-1", project.Id, null, null, "art-1", "rev-1", 1,
            "Quarterly Brief", "Quarterly_Brief.docx", ArtifactFormat.Docx, "Created DOCX · v1", "Brief v1", 100);
        var cardPdf = new ConversationArtifactCard(
            "card-2", "th-1", "t-1", project.Id, null, null, "art-2", "rev-2", 2,
            "CNIT480 Risk Report", "CNIT480_Risk_Report.pdf", ArtifactFormat.Pdf, "Revised PDF · v2", "Report v2", 200);
        var cardXlsx = new ConversationArtifactCard(
            "card-3", "th-1", "t-1", project.Id, null, null, "art-3", "rev-3", 1,
            "Budget Matrix", "Budget_Matrix.xlsx", ArtifactFormat.Xlsx, "Created XLSX · v1", "Sheet v1", 300);
        var sampleCards = new[] { cardDocx, cardPdf, cardXlsx };

        Require(ChatArtifactCoordinator.MatchArtifactCardForSandboxUri("sandbox:/mnt/data/Quarterly_Brief.docx", sampleCards) == cardDocx,
            "MatchArtifactCardForSandboxUri failed exact filename match.");
        Require(ChatArtifactCoordinator.MatchArtifactCardForSandboxUri("attachment://turn/CNIT480_Risk_Report", sampleCards) == cardPdf &&
                ChatArtifactCoordinator.MatchArtifactCardForSandboxUri("sandbox:/mnt/data/CNIT480%20Risk%20Report", sampleCards) == cardPdf,
            "MatchArtifactCardForSandboxUri failed stem/title match.");
        Require(ChatArtifactCoordinator.MatchArtifactCardForSandboxUri("file:///tmp/different_name.pdf", sampleCards) == cardPdf,
            "MatchArtifactCardForSandboxUri failed extension fallback match.");
        Require(ChatArtifactCoordinator.MatchArtifactCardForSandboxUri("sandbox:/mnt/data/unknown.bin", sampleCards) == cardXlsx,
            "MatchArtifactCardForSandboxUri should fall back to latest card when hint does not match.");
        Require(ChatArtifactCoordinator.MatchArtifactCardForSandboxUri("sandbox:/mnt/data/a.pdf", null) is null &&
                ChatArtifactCoordinator.MatchArtifactCardForSandboxUri("sandbox:/mnt/data/a.pdf", []) is null,
            "MatchArtifactCardForSandboxUri must return null when card list is null or empty.");

        string rawAssistantMarkdown =
            "Here is your [Risk Report PDF](sandbox:/mnt/data/CNIT480_Risk_Report.pdf), " +
            "the raw link [sandbox:/mnt/data/Quarterly_Brief.docx](sandbox:/mnt/data/Quarterly_Brief.docx), " +
            "an attachment [](attachment://123/Budget_Matrix.xlsx), " +
            "a local file ref file:///C:/temp/Quarterly_Brief.docx, " +
            "a bare path sandbox:/mnt/data/CNIT480_Risk_Report.pdf, " +
            "and a valid web reference [NIST Guide](https://nist.gov/guide.pdf).";

        string cleanedMarkdown = ChatArtifactCoordinator.RewriteOrStripSandboxLinks(rawAssistantMarkdown, sampleCards);
        Require(!cleanedMarkdown.Contains("sandbox:", StringComparison.OrdinalIgnoreCase) &&
                !cleanedMarkdown.Contains("attachment:", StringComparison.OrdinalIgnoreCase) &&
                !cleanedMarkdown.Contains("file://", StringComparison.OrdinalIgnoreCase) &&
                !cleanedMarkdown.Contains("/mnt/data/", StringComparison.OrdinalIgnoreCase) &&
                cleanedMarkdown.Contains("Risk Report PDF", StringComparison.Ordinal) &&
                cleanedMarkdown.Contains("Quarterly_Brief.docx", StringComparison.Ordinal) &&
                cleanedMarkdown.Contains("Budget_Matrix.xlsx", StringComparison.Ordinal) &&
                cleanedMarkdown.Contains("[NIST Guide](https://nist.gov/guide.pdf)", StringComparison.Ordinal),
            $"RewriteOrStripSandboxLinks failed to sanitize dead URIs while preserving normal links: '{cleanedMarkdown}'");

        // 7C. Verify IsZeroStatBinaryArtifactEdit & WorkAgentRunner suppression of +0 -0 Edit items on artifact_* tools
        static WorkActivityItemRecord MakeActivity(WorkActivityKind kind, string? targetPath, int added, int removed) =>
            new(
                Id: "act-test",
                ProjectId: "p1",
                TaskId: "t1",
                ThreadId: "th1",
                TurnId: null,
                AgentRunId: "a1",
                SequenceOrder: 0,
                Kind: kind,
                Title: "Test",
                Summary: "Test",
                BodyText: "",
                TargetPath: targetPath,
                LinesAdded: added,
                LinesRemoved: removed,
                Status: "completed",
                IsCollapsedByDefault: true,
                StagedChangeId: null,
                CommandRunId: null,
                ApprovalId: null,
                CreatedUtc: 0,
                UpdatedUtc: 0);

        foreach (string binPath in new[] { "Report.pdf", "docs/Brief.DOCX", "sheets/Forecast.xlsx", "slides/Deck.Pptx" })
        {
            Require(WorkAgentRunner.HasBinaryDocumentExtension(binPath), $"Expected HasBinaryDocumentExtension=true for '{binPath}'.");
            Require(WorkAgentRunner.IsZeroStatBinaryArtifactEdit(MakeActivity(WorkActivityKind.Edit, binPath, 0, 0)),
                $"IsZeroStatBinaryArtifactEdit should return true for zero-stat Edit on '{binPath}'.");
            Require(!WorkAgentRunner.IsZeroStatBinaryArtifactEdit(MakeActivity(WorkActivityKind.Read, binPath, 0, 0)),
                $"IsZeroStatBinaryArtifactEdit must return false for non-Edit activity on '{binPath}'.");
            Require(!WorkAgentRunner.IsZeroStatBinaryArtifactEdit(MakeActivity(WorkActivityKind.Edit, binPath, 3, 0)),
                $"IsZeroStatBinaryArtifactEdit must return false when line stats are non-zero on '{binPath}'.");
        }

        foreach (var nonMatch in new[]
        {
            MakeActivity(WorkActivityKind.Edit, "src/App.cs", 5, 2),
            MakeActivity(WorkActivityKind.Edit, "src/App.cs", 0, 0),
            MakeActivity(WorkActivityKind.Edit, "notes.md", 1, 0),
            MakeActivity(WorkActivityKind.Edit, "data.csv", 0, 0),
            MakeActivity(WorkActivityKind.Edit, null, 0, 0),
            MakeActivity(WorkActivityKind.Edit, "", 0, 0)
        })
        {
            Require(!WorkAgentRunner.IsZeroStatBinaryArtifactEdit(nonMatch),
                $"IsZeroStatBinaryArtifactEdit must return false for text/code or pathless edit ('{nonMatch.TargetPath}', +{nonMatch.LinesAdded} -{nonMatch.LinesRemoved}).");
        }
        Require(!WorkAgentRunner.IsZeroStatBinaryArtifactEdit(null), "IsZeroStatBinaryArtifactEdit(null) must return false.");

        // End-to-end WorkAgentRunner loop executing artifact_create -> artifact_revise -> artifact_annotate -> artifact_export + real edit_file
        int toolLoopTurn = 0;
        string? createdArtifactId = null;
        await using (var artWorkRunner = new WorkAgentRunner(
            store: store,
            chatStore: chatStore,
            providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
            {
                int step = Interlocked.Increment(ref toolLoopTurn);
                if (step == 1)
                {
                    return
                    [
                        new WorkModelStreamEvent(
                            WorkModelEventKind.ToolCall,
                            ToolCall: new ChatToolCall(
                                "call_art_create",
                                "artifact_create",
                                JsonSerializer.Serialize(new
                                {
                                    format = "docx",
                                    title = "Executive Security Brief",
                                    fileName = "Executive_Security_Brief.docx",
                                    content = "# Executive Summary\n\nBaseline posture verified."
                                }))),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                }

                if (step == 2)
                {
                    var createResultMsg = turnReq.Messages.Last(static m => m.Role == "tool" && m.ToolName == "artifact_create");
                    using var createdDoc = JsonDocument.Parse(createResultMsg.Content);
                    createdArtifactId = createdDoc.RootElement.GetProperty("artifactId").GetString()!;

                    return
                    [
                        new WorkModelStreamEvent(
                            WorkModelEventKind.ToolCall,
                            ToolCall: new ChatToolCall(
                                "call_art_revise",
                                "artifact_revise",
                                JsonSerializer.Serialize(new
                                {
                                    artifactId = createdArtifactId,
                                    changeSummary = "Append remediation roadmap",
                                    content = "# Executive Summary\n\nBaseline posture verified.\n\n## Remediation\n\nRotate keys quarterly."
                                }))),
                        new WorkModelStreamEvent(
                            WorkModelEventKind.ToolCall,
                            ToolCall: new ChatToolCall(
                                "call_art_annotate",
                                "artifact_annotate",
                                JsonSerializer.Serialize(new
                                {
                                    artifactId = createdArtifactId,
                                    anchorKind = "paragraph",
                                    anchorRef = "p:1",
                                    note = "Confirmed with security lead."
                                }))),
                        new WorkModelStreamEvent(
                            WorkModelEventKind.ToolCall,
                            ToolCall: new ChatToolCall(
                                "call_art_export",
                                "artifact_export",
                                JsonSerializer.Serialize(new
                                {
                                    artifactId = createdArtifactId,
                                    outputPath = "exports/Executive_Security_Brief.docx"
                                }))),
                        new WorkModelStreamEvent(
                            WorkModelEventKind.ToolCall,
                            ToolCall: new ChatToolCall(
                                "call_real_edit",
                                "edit_file",
                                JsonSerializer.Serialize(new
                                {
                                    path = "notes.md",
                                    content = "# Initial Notes\nLine one.\nAdded linked summary line.\n"
                                }))),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                }

                return
                [
                    new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Created, revised, annotated, and exported the brief alongside notes.md."),
                    new WorkModelStreamEvent(WorkModelEventKind.Completed)
                ];
            }),
            documentWorker: docWorker))
        {
            var artRunResult = await artWorkRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: project.Id,
                Connection: apiConn,
                Prompt: "Produce, revise, annotate, and export Executive_Security_Brief.docx and update notes.md",
                Policy: WorkExecutionPolicy.AutoWithinProjectScope));

            Require(artRunResult.TaskStatus == WorkTaskStatus.Completed && !string.IsNullOrWhiteSpace(createdArtifactId),
                "Artifact tool Work run did not complete cleanly.");
            Require(File.Exists(Path.Combine(wsRoot, "exports", "Executive_Security_Brief.docx")),
                "artifact_export did not write exports/Executive_Security_Brief.docx inside workspace.");
            Require(artRunResult.ArtifactCards is { Count: >= 3 },
                $"Expected >= 3 ConversationArtifactCards (create, revise, annotate), got {artRunResult.ArtifactCards?.Count ?? 0}.");

            var editActivities = artRunResult.Activities.Where(static a => a.Kind == WorkActivityKind.Edit).ToList();
            Require(editActivities.Count == 1 &&
                    editActivities[0].TargetPath == "notes.md" &&
                    editActivities[0].LinesAdded > 0 &&
                    !WorkAgentRunner.IsZeroStatBinaryArtifactEdit(editActivities[0]),
                $"Expected ONLY the real notes.md edit (+lines) in WorkActivityKind.Edit items with ZERO +0 -0 artifact edit noise, got {editActivities.Count} edit item(s): " +
                string.Join(", ", editActivities.Select(static e => $"{e.TargetPath}(+{e.LinesAdded}/-{e.LinesRemoved})")));

            Require(!artRunResult.Activities.Any(WorkAgentRunner.IsZeroStatBinaryArtifactEdit),
                "WorkAgentRunner emitted a zero-stat binary artifact edit activity!");
        }
    }

    // ==================== 8. Continuous Approval Resume, Cold-Restart Checkpoints & Task Grants (m5-continuous-approval-resume, allow_task) ====================

    private static async Task CheckContinuousApprovalResumeCheckpointsAndTaskGrantsAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(Path.Combine(wsRoot, "src"));
        File.WriteAllText(Path.Combine(wsRoot, "README.md"), "# Continuous Agent Check\nBaseline readme.\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "src", "StepOne.cs"), "public class StepOne { public int V => 1; }\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "src", "StepTwo.cs"), "public class StepTwo { public int V => 1; }\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "src", "ColdA.cs"), "public class ColdA { public int V => 1; }\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "src", "ColdB.cs"), "public class ColdB { public int V => 1; }\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "src", "TaskScoped1.cs"), "public class TaskScoped1 { public int V => 1; }\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "src", "TaskScoped2.cs"), "public class TaskScoped2 { public int V => 1; }\n", Utf8NoBom);
        File.WriteAllText(Path.Combine(wsRoot, "src", "Protected.cs"), "public class Protected { public int V => 1; }\n", Utf8NoBom);

        // 8A. Verify idempotent SQLite CHECK constraint upgrade on legacy v3 work_grants table lacking 'task'
        string legacyProfile = Path.Combine(sandbox, "legacy-v3-work-grants");
        Directory.CreateDirectory(legacyProfile);
        using (var initStore = new WorkspaceStore(legacyProfile))
        {
            _ = initStore.CreateProject("Legacy Seed", wsRoot, id: "proj-legacy");
        }
        using (var rawConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(legacyProfile, "workspace.db"),
            Pooling = false
        }.ToString()))
        {
            rawConn.Open();
            using var cmd = rawConn.CreateCommand();
            cmd.CommandText = """
                DROP TABLE work_grants;
                CREATE TABLE work_grants (
                    id TEXT PRIMARY KEY NOT NULL,
                    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
                    task_id TEXT,
                    step_id TEXT,
                    operation_id TEXT,
                    scope_kind TEXT NOT NULL CHECK(scope_kind IN ('once', 'project_scope')),
                    capability TEXT NOT NULL CHECK(capability IN ('read', 'search', 'write', 'command')),
                    resolved_scope_path TEXT NOT NULL,
                    decision TEXT NOT NULL CHECK(decision IN ('allow', 'deny')),
                    reason TEXT NOT NULL DEFAULT '',
                    consumed INTEGER NOT NULL DEFAULT 0 CHECK(consumed IN (0, 1)),
                    revoked INTEGER NOT NULL DEFAULT 0 CHECK(revoked IN (0, 1)),
                    created_utc INTEGER NOT NULL,
                    updated_utc INTEGER NOT NULL
                );
                INSERT INTO work_grants VALUES ('wg-old-1', 'proj-legacy', NULL, NULL, NULL, 'project_scope', 'write', 'docs', 'allow', 'legacy', 0, 0, 100, 100);
                """;
            cmd.ExecuteNonQuery();
        }
        using (var upgradedStore = new WorkspaceStore(legacyProfile))
        {
            Require(upgradedStore.ListWorkGrants("proj-legacy").Any(static g => g.Id == "wg-old-1"),
                "Idempotent work_grants 'task' schema upgrade lost existing grant row.");
            var taskForLegacy = upgradedStore.CreateWorkTask("proj-legacy", null, "Legacy Task Scope Check");
            var workToolsLegacy = new WorkFileTools(upgradedStore);
            var taskGrant = workToolsLegacy.RecordGrant("proj-legacy", "write", "task", "allow", ".", taskId: taskForLegacy.Id);
            Require(taskGrant.ScopeKind == WorkGrantScopeKind.Task && taskGrant.TaskId == taskForLegacy.Id,
                "Upgraded work_grants table rejected 'task' scope_kind.");
        }
        using (var verifyConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(legacyProfile, "workspace.db"),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString()))
        {
            verifyConn.Open();
            using var verCmd = verifyConn.CreateCommand();
            verCmd.CommandText = "PRAGMA user_version;";
            Require(Convert.ToInt64(verCmd.ExecuteScalar()!) == 3L,
                "Idempotent work_grants upgrade altered WorkspaceStore PRAGMA user_version from 3!");
        }

        // 8B. Live In-Place Multi-Approval Continuation (WaitForLiveApproval: true + TrySubmitLiveApprovalDecision)
        int liveRound0Calls = 0;
        int liveRound1Calls = 0;
        int liveRound2Calls = 0;
        var observedRunStatuses = new ConcurrentQueue<(string AgentRunId, WorkAgentRunStatus Status, string EventType)>();

        using (var store = new WorkspaceStore(profileDir))
        using (var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db")))
        {
            var project = store.CreateProject("Continuous Approval Project", wsRoot);
            var apiConn = chatStore.SaveConnection(new ChatConnection(
                Id: "conn-continuous-anth",
                DisplayName: "Anthropic Continuous",
                Model: "claude-sonnet-4-5",
                Provider: "anthropic",
                ThinkingEffort: ThinkingEffort.High));
            var liveThread = chatStore.CreateThread();
            _ = store.BindThread(liveThread.Id, project.Id, isPrivate: false);

            await using var liveRunner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
                {
                    int toolResultCount = turnReq.Messages.Count(static m => m.Role == "tool");
                    if (toolResultCount == 0)
                    {
                        Interlocked.Increment(ref liveRound0Calls);
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ThinkingDelta,
                                Delta: "Planning two-file edit in round 0.",
                                ThinkingBlock: new AnthropicThinkingBlock("thinking", "Planning two-file edit in round 0.", "sig_live_r0_abc")),
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall(
                                    "call_live_1",
                                    "edit_file",
                                    JsonSerializer.Serialize(new { path = "src/StepOne.cs", content = "public class StepOne { public int V => 2; }\n" }))),
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall(
                                    "call_live_2",
                                    "edit_file",
                                    JsonSerializer.Serialize(new { path = "src/StepTwo.cs", content = "public class StepTwo { public int V => 2; }\n" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(40, 20)),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }

                    if (toolResultCount == 2)
                    {
                        Interlocked.Increment(ref liveRound1Calls);
                        var assistantTurn0 = turnReq.Messages.First(static m => m.Role == "assistant" && m.ToolCalls is { Count: 2 });
                        Require(assistantTurn0.ThinkingBlocks is { Count: >= 1 } &&
                                assistantTurn0.ThinkingBlocks[0].Signature == "sig_live_r0_abc",
                            "Live round 1 lost AnthropicThinkingBlock cryptographic signature from round 0.");
                        Require(turnReq.Messages.Any(static m => m.Role == "tool" && m.ToolCallId == "call_live_1") &&
                                turnReq.Messages.Any(static m => m.Role == "tool" && m.ToolCallId == "call_live_2"),
                            "Live round 1 missing prior completed tool results call_live_1 and call_live_2.");

                        string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall(
                                    "call_live_cmd_3",
                                    "run_command",
                                    JsonSerializer.Serialize(new
                                    {
                                        executable = cmdExe,
                                        arguments = new[] { "/c", "echo LIVE_STEP_3_OK" },
                                        expectedEffects = "Echo live step 3 confirmation"
                                    }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(55, 18)),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }

                    Interlocked.Increment(ref liveRound2Calls);
                    Require(toolResultCount == 3 &&
                            turnReq.Messages.Any(static m => m.Role == "tool" && m.ToolCallId == "call_live_cmd_3"),
                        $"Live round 2 expected 3 tool results, got {toolResultCount}.");

                    return
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Completed all three gated actions in one continuous run."),
                        new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(70, 22)),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                }));

            var liveRunTask = liveRunner.RunPromptAsync(
                new WorkPromptRequest(
                    ProjectId: project.Id,
                    ThreadId: liveThread.Id,
                    Connection: apiConn,
                    Prompt: "Update StepOne.cs and StepTwo.cs, then run verification.",
                    Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                    WaitForLiveApproval: true),
                onProgress: upd =>
                {
                    if (upd.AgentRun is not null)
                    {
                        observedRunStatuses.Enqueue((upd.AgentRun.Id, upd.AgentRun.Status, upd.EventType));
                    }
                });

            // Wait for 1st live approval pause (call_live_1)
            WorkApprovalRecord app1 = await WaitForLiveApprovalAsync(store, liveRunner, project.Id, expectedPausedToolIndex: 0);
            Require(!liveRunTask.IsCompleted, "RunPromptAsync(WaitForLiveApproval: true) exited prematurely on first approval!");
            var turnsDuringPause = chatStore.GetTurns(liveThread.Id);
            Require(!turnsDuringPause.Any(static t => t.Role == "assistant" && t.Text.Contains("Approve", StringComparison.OrdinalIgnoreCase)),
                "ChatStore recorded a synthetic 'Approve ...' assistant message during live approval wait!");

            Require(liveRunner.TrySubmitLiveApprovalDecision(project.Id, app1.Id, "allow_once", out var resolved1) &&
                    resolved1.NormalizedDecision == "allow_once",
                "TrySubmitLiveApprovalDecision failed on first live approval.");

            // Wait for 2nd live approval pause (call_live_2 in the SAME round, paused_tool_index == 1)
            WorkApprovalRecord app2 = await WaitForLiveApprovalAsync(store, liveRunner, project.Id, expectedPausedToolIndex: 1);
            Require(File.ReadAllText(Path.Combine(wsRoot, "src", "StepOne.cs")).Contains("V => 2", StringComparison.Ordinal),
                "StepOne.cs was not committed immediately after first live approval.");
            var cpMidRound = store.GetWorkAgentCheckpoint(app2.TaskId);
            Require(cpMidRound is not null &&
                    cpMidRound.PausedToolIndex == 1 &&
                    cpMidRound.Messages.Any(static m => m.Role == "tool" && m.ToolCallId == "call_live_1"),
                "Mid-round checkpoint before second tool pause did not record PausedToolIndex==1 and call_live_1 output.");

            Require(liveRunner.TrySubmitLiveApprovalDecision(project.Id, app2.Id, "allow_once", out _),
                "TrySubmitLiveApprovalDecision failed on second live approval.");

            // Wait for 3rd live approval pause (call_live_cmd_3 in round 1)
            WorkApprovalRecord app3 = await WaitForLiveApprovalAsync(store, liveRunner, project.Id, expectedPausedToolIndex: 0);
            Require(liveRunner.TrySubmitLiveApprovalDecision(project.Id, app3.Id, "allow_once", out _),
                "TrySubmitLiveApprovalDecision failed on third live approval.");

            var liveResult = await liveRunTask.WaitAsync(TimeSpan.FromSeconds(15));
            Require(liveResult.TaskStatus == WorkTaskStatus.Completed,
                $"Expected live continuous run to complete, got {liveResult.TaskStatus}.");
            Require(liveRound0Calls == 1 && liveRound1Calls == 1 && liveRound2Calls == 1,
                $"Expected zero step-1 restarts (1/1/1 round calls), got ({liveRound0Calls}/{liveRound1Calls}/{liveRound2Calls}).");

            var allLiveRuns = store.ListWorkAgentRuns(project.Id, liveResult.TaskId);
            Require(allLiveRuns.Count == 1 &&
                    allLiveRuns[0].Id == liveResult.RootAgentRunId &&
                    allLiveRuns[0].Status == WorkAgentRunStatus.Completed &&
                    allLiveRuns[0].InputTokens == 165 &&
                    allLiveRuns[0].OutputTokens == 60,
                $"Expected EXACTLY 1 Primary Work Agent run with accumulated tokens (165/60), found {allLiveRuns.Count} run(s).");

            var statusList = observedRunStatuses.Where(s => s.AgentRunId == liveResult.RootAgentRunId).Select(static s => s.Status).ToList();
            Require(statusList.Contains(WorkAgentRunStatus.Running) &&
                    statusList.Contains(WorkAgentRunStatus.WaitingApproval) &&
                    statusList.Last() == WorkAgentRunStatus.Completed,
                $"Expected Running -> WaitingApproval -> Running -> Completed transitions on single agent run, got [{string.Join(" -> ", statusList)}].");

            var finalChatTurns = chatStore.GetTurns(liveThread.Id);
            Require(finalChatTurns.Count == 2 &&
                    finalChatTurns[0].Role == "user" &&
                    finalChatTurns[1].Role == "assistant" &&
                    finalChatTurns[1].Status == "complete" &&
                    finalChatTurns[1].Text == "Completed all three gated actions in one continuous run.",
                $"Expected 1 user turn + 1 clean assistant turn with zero synthetic approval text, got {finalChatTurns.Count} turns.");

            Require(liveResult.Activities.Count(static a => a.Kind == WorkActivityKind.UserPrompt) <= 1,
                "Work activities contained duplicate UserPrompt items!");
            Require(liveResult.Task.Steps.All(static s => s.ExecutionCount <= 1),
                "A step executed more than once during live multi-approval continuation!");
            Require(store.GetWorkAgentCheckpoint(liveResult.TaskId) is null,
                "Completed task failed to clean up its work_agent_checkpoints row.");

            // 8C. Clean cancellation while awaiting live approval (StopAgentRunAsync & Coordinator.CancelTaskAsync)
            foreach (bool cancelViaCoordinator in new[] { false, true })
            {
                var cancelThread = chatStore.CreateThread();
                _ = store.BindThread(cancelThread.Id, project.Id, isPrivate: false);

                await using var cancelRunner = new WorkAgentRunner(
                    store: store,
                    chatStore: chatStore,
                    providerFactory: _ => new CallbackWorkModelProvider(_ =>
                    [
                        new WorkModelStreamEvent(
                            WorkModelEventKind.ToolCall,
                            ToolCall: new ChatToolCall(
                                "call_cancel_edit",
                                "edit_file",
                                JsonSerializer.Serialize(new { path = "src/Protected.cs", content = "// cancelled\n" }))),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ]));

                var pendingCancelRun = cancelRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: project.Id,
                    ThreadId: cancelThread.Id,
                    Connection: apiConn,
                    Prompt: "Propose edit then cancel while waiting",
                    Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                    WaitForLiveApproval: true));

                var pausedCancelApp = await WaitForLiveApprovalAsync(store, cancelRunner, project.Id, expectedPausedToolIndex: 0);
                var activeCancelAgent = store.ListWorkAgentRuns(project.Id, pausedCancelApp.TaskId).Single();

                if (cancelViaCoordinator)
                {
                    _ = await cancelRunner.Coordinator.CancelTaskAsync(pausedCancelApp.TaskId);
                    try
                    {
                        _ = await pendingCancelRun.WaitAsync(TimeSpan.FromSeconds(5));
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    Require(store.RequireWorkTask(pausedCancelApp.TaskId).Status == WorkTaskStatus.Cancelled,
                        "CancelTaskAsync did not mark awaiting-approval task Cancelled.");
                }
                else
                {
                    bool stoppedOk = await cancelRunner.StopAgentRunAsync(activeCancelAgent.Id);
                    Require(stoppedOk, "StopAgentRunAsync returned false on WaitingApproval agent run.");
                    var stoppedRes = await pendingCancelRun.WaitAsync(TimeSpan.FromSeconds(5));
                    Require(store.GetWorkAgentRun(stoppedRes.RootAgentRunId)!.Status == WorkAgentRunStatus.Stopped,
                        "StopAgentRunAsync did not transition WaitingApproval agent run to Stopped.");
                }

                Require(!cancelRunner.HasLiveApprovalWaiter(pausedCancelApp.Id),
                    "Live approval waiter leaked after cancellation/stop!");
                Require(store.GetWorkAgentCheckpoint(pausedCancelApp.TaskId) is null ||
                        store.RequireWorkTask(pausedCancelApp.TaskId).Status is WorkTaskStatus.Paused or WorkTaskStatus.Cancelled,
                    "Unexpected task/checkpoint state after cancellation.");
            }
        }

        // 8D. Cold-Restart Checkpoint Round-Trip (AnthropicThinkingBlock + Signature + Multi-Tool PausedToolIndex Advancement + Deny)
        int coldReadExecutions = 0;
        string coldTaskId;
        string coldRootRunId;
        string coldThreadId;
        string coldProjectId;
        string coldApprovalBId;

        using (var store1 = new WorkspaceStore(profileDir))
        using (var chatStore1 = new ChatStore(Path.Combine(profileDir, "conversations.db")))
        {
            coldProjectId = store1.ListProjects()[0].Id;
            var conn1 = chatStore1.GetConnection("conn-continuous-anth")!;
            var th = chatStore1.CreateThread();
            coldThreadId = th.Id;
            _ = store1.BindThread(coldThreadId, coldProjectId, isPrivate: false);

            await using var runner1 = new WorkAgentRunner(
                store: store1,
                chatStore: chatStore1,
                providerFactory: _ => new CallbackWorkModelProvider(_ =>
                [
                    new WorkModelStreamEvent(
                        WorkModelEventKind.ThinkingDelta,
                        Delta: "Cryptographic reasoning before multi-tool batch.",
                        ThinkingBlock: new AnthropicThinkingBlock("thinking", "Cryptographic reasoning before multi-tool batch.", "sig_cold_ed25519_xyz")),
                    new WorkModelStreamEvent(
                        WorkModelEventKind.ToolCall,
                        ToolCall: new ChatToolCall("tc_read_0", "read_file", JsonSerializer.Serialize(new { path = "README.md" }))),
                    new WorkModelStreamEvent(
                        WorkModelEventKind.ToolCall,
                        ToolCall: new ChatToolCall("tc_edit_1", "edit_file", JsonSerializer.Serialize(new { path = "src/ColdA.cs", content = "public class ColdA { public int V => 9; }\n" }))),
                    new WorkModelStreamEvent(
                        WorkModelEventKind.ToolCall,
                        ToolCall: new ChatToolCall("tc_edit_2", "edit_file", JsonSerializer.Serialize(new { path = "src/ColdB.cs", content = "public class ColdB { public int V => 9; }\n" }))),
                    new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(60, 30)),
                    new WorkModelStreamEvent(WorkModelEventKind.Completed)
                ]));

            var pausedCold1 = await runner1.RunPromptAsync(new WorkPromptRequest(
                ProjectId: coldProjectId,
                ThreadId: coldThreadId,
                Connection: conn1,
                Prompt: "Read README, then update ColdA.cs and ColdB.cs.",
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                WaitForLiveApproval: false));

            Require(pausedCold1.TaskStatus == WorkTaskStatus.AwaitingApproval,
                $"Expected cold run phase 1 to pause in AwaitingApproval, got {pausedCold1.TaskStatus}.");
            coldTaskId = pausedCold1.TaskId;
            coldRootRunId = pausedCold1.RootAgentRunId;
            coldApprovalBId = pausedCold1.PendingApprovals.Single(static a => a.Status == WorkApprovalStatus.Pending).Id;
            coldReadExecutions = pausedCold1.Activities.Count(static a => a.Kind == WorkActivityKind.Read);
            Require(coldReadExecutions == 1, $"Expected tc_read_0 to execute once before tc_edit_1 paused, got {coldReadExecutions}.");

            var cp1 = store1.GetWorkAgentCheckpoint(coldTaskId);
            Require(cp1 is not null &&
                    cp1.PausedToolIndex == 1 &&
                    cp1.PendingToolCalls.Count == 3 &&
                    cp1.Messages.Any(static m => m.ThinkingBlocks is { Count: >= 1 } && m.ThinkingBlocks[0].Signature == "sig_cold_ed25519_xyz") &&
                    cp1.Messages.Any(static m => m.Role == "tool" && m.ToolCallId == "tc_read_0"),
                "Cold checkpoint 1 missing PausedToolIndex==1, Anthropic signature, or tc_read_0 tool output!");

            var turnsAtPause = chatStore1.GetTurns(coldThreadId);
            Require(turnsAtPause.Count == 2 &&
                    turnsAtPause[1].Status == "interrupted" &&
                    !turnsAtPause[1].Text.Contains("Approve", StringComparison.OrdinalIgnoreCase),
                "Paused cold turn persisted synthetic 'Approve ...' text into ChatStore!");
        }

        // Full cold reopen -> resume tc_edit_1 (allow_once) -> pauses at tc_edit_2 (PausedToolIndex == 2) -> deny tc_edit_2 -> completes!
        using (var store2 = new WorkspaceStore(profileDir))
        using (var chatStore2 = new ChatStore(Path.Combine(profileDir, "conversations.db")))
        {
            var conn2 = chatStore2.GetConnection("conn-continuous-anth")!;
            bool verifiedRound1Payload = false;

            await using var runner2 = new WorkAgentRunner(
                store: store2,
                chatStore: chatStore2,
                providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
                {
                    var assistantMsg = turnReq.Messages.First(static m => m.Role == "assistant" && m.ToolCalls is { Count: 3 });
                    Require(assistantMsg.ThinkingBlocks is { Count: 1 } &&
                            assistantMsg.ThinkingBlocks[0].Thinking == "Cryptographic reasoning before multi-tool batch." &&
                            assistantMsg.ThinkingBlocks[0].Signature == "sig_cold_ed25519_xyz",
                        "Cold-restarted round 1 lost AnthropicThinkingBlock Thinking or Signature!");

                    var toolMsgs = turnReq.Messages.Where(static m => m.Role == "tool").ToList();
                    Require(toolMsgs.Count == 3 &&
                            toolMsgs[0].ToolCallId == "tc_read_0" &&
                            toolMsgs[1].ToolCallId == "tc_edit_1" &&
                            toolMsgs[2].ToolCallId == "tc_edit_2" &&
                            toolMsgs[2].Content.Contains("permission_denied", StringComparison.OrdinalIgnoreCase),
                        "Cold-restarted round 1 did not receive exact [tc_read_0, tc_edit_1, tc_edit_2(denied)] tool results!");
                    verifiedRound1Payload = true;

                    return
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "ColdA updated; ColdB skipped per user denial."),
                        new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(45, 15)),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                }));

            // Cold-restarted runner has no in-memory waiter -> TrySubmitLiveApprovalDecision returns false without mutating SQLite
            Require(!runner2.TrySubmitLiveApprovalDecision(coldProjectId, coldApprovalBId, "allow_once", out _),
                "TrySubmitLiveApprovalDecision must return false after cold restart when no live waiter exists.");
            Require(store2.ListWorkApprovals(coldTaskId).Single(a => a.Id == coldApprovalBId).Status == WorkApprovalStatus.Pending,
                "TrySubmitLiveApprovalDecision mutated SQLite approval when returning false!");

            _ = runner2.ResolveApprovalWithGrant(coldProjectId, coldApprovalBId, "allow_once");
            var pausedCold2 = await runner2.RunPromptAsync(new WorkPromptRequest(
                ProjectId: coldProjectId,
                ThreadId: coldThreadId,
                TaskId: coldTaskId,
                Connection: conn2,
                Resume: true));

            Require(pausedCold2.TaskStatus == WorkTaskStatus.AwaitingApproval &&
                    pausedCold2.RootAgentRunId == coldRootRunId,
                "Cold resume 1 did not pause on tc_edit_2 on the exact same RootAgentRunId!");
            Require(pausedCold2.Activities.Count(static a => a.Kind == WorkActivityKind.Read) == 1,
                "Cold resume re-executed tc_read_0 instead of resuming strictly at PausedToolIndex==1!");
            Require(File.ReadAllText(Path.Combine(wsRoot, "src", "ColdA.cs")).Contains("V => 9", StringComparison.Ordinal),
                "ColdA.cs was not written on cold resume 1.");
            Require(store2.GetWorkAgentCheckpoint(coldTaskId)?.PausedToolIndex == 2,
                "Checkpoint PausedToolIndex did not advance to 2 for tc_edit_2!");

            string coldApprovalCId = pausedCold2.PendingApprovals.Single(static a => a.Status == WorkApprovalStatus.Pending).Id;
            _ = runner2.ResolveApprovalWithGrant(coldProjectId, coldApprovalCId, "deny");

            var completedCold = await runner2.RunPromptAsync(new WorkPromptRequest(
                ProjectId: coldProjectId,
                ThreadId: coldThreadId,
                TaskId: coldTaskId,
                Connection: conn2,
                Resume: true));

            Require(completedCold.TaskStatus == WorkTaskStatus.Completed && verifiedRound1Payload,
                "Cold resume 2 after denying tc_edit_2 did not complete cleanly with full checkpoint history.");
            Require(File.ReadAllText(Path.Combine(wsRoot, "src", "ColdB.cs")).Contains("V => 1", StringComparison.Ordinal),
                "Denied tc_edit_2 modified ColdB.cs!");
            var coldAgentRuns = store2.ListWorkAgentRuns(coldProjectId, coldTaskId);
            Require(coldAgentRuns.Count == 1 &&
                    coldAgentRuns[0].Id == coldRootRunId &&
                    coldAgentRuns[0].Status == WorkAgentRunStatus.Completed &&
                    coldAgentRuns[0].InputTokens == 105 &&
                    coldAgentRuns[0].OutputTokens == 45,
                $"Expected 1 continuous WorkAgentRunRecord across cold restarts with tokens 105/45, got count={coldAgentRuns.Count}.");
            Require(chatStore2.GetTurns(coldThreadId).Count == 2,
                "Cold-restart resumes created duplicate user/assistant ChatTurns!");
            Require(store2.GetWorkAgentCheckpoint(coldTaskId) is null,
                "Checkpoint was not deleted after cold-restart task completion.");

            // 8E. WorkGrantScopeKind.Task (allow_task): covers follow-ups in SAME task, isolates OTHER tasks, and respects Deny > Allow
            int taskScopeStep = 0;
            await using var taskScopeRunner = new WorkAgentRunner(
                store: store2,
                chatStore: chatStore2,
                providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
                {
                    string latestUserPrompt = turnReq.Messages.LastOrDefault(static m => m.Role == "user")?.Content ?? "";
                    if (latestUserPrompt.Contains("Touch Protected.cs", StringComparison.Ordinal))
                    {
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("ts_deny", "edit_file", JsonSerializer.Serialize(new { path = "src/Protected.cs", content = "public class Protected { public int V => 999; }\n" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }

                    int doneTools = turnReq.Messages.Count(static m => m.Role == "tool");
                    if (doneTools == 0)
                    {
                        Interlocked.Increment(ref taskScopeStep);
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("ts_1", "edit_file", JsonSerializer.Serialize(new { path = "src/TaskScoped1.cs", content = "public class TaskScoped1 { public int V => 7; }\n" }))),
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("ts_2", "edit_file", JsonSerializer.Serialize(new { path = "src/TaskScoped2.cs", content = "public class TaskScoped2 { public int V => 7; }\n" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }

                    return
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Task-scoped grant verified."),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                }));

            // Record narrower Deny grant on src/Protected.cs -> must override allow_task!
            var wt = new WorkFileTools(store2);
            _ = wt.RecordGrant(coldProjectId, "write", "project_scope", "deny", "src/Protected.cs", reason: "Protect Protected.cs");

            var tsPause = await taskScopeRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: coldProjectId,
                Connection: conn2,
                Prompt: "Edit TaskScoped1 and TaskScoped2.",
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands));
            Require(tsPause.TaskStatus == WorkTaskStatus.AwaitingApproval, "Expected initial pause before allow_task.");

            var (_, normTaskDec, taskGrantId) = taskScopeRunner.ResolveApprovalWithGrant(
                coldProjectId,
                tsPause.PendingApprovals[0].Id,
                "allow_task");
            Require(normTaskDec == "allow_task" && !string.IsNullOrWhiteSpace(taskGrantId),
                "ResolveApprovalWithGrant('allow_task') did not create task grant.");

            var tsDone = await taskScopeRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: coldProjectId,
                TaskId: tsPause.TaskId,
                Connection: conn2,
                Resume: true));
            Require(tsDone.TaskStatus == WorkTaskStatus.Completed,
                $"Expected allow_task to auto-allow ts_2 without a second prompt and complete, got {tsDone.TaskStatus}.");
            Require(File.ReadAllText(Path.Combine(wsRoot, "src", "TaskScoped1.cs")).Contains("V => 7", StringComparison.Ordinal) &&
                    File.ReadAllText(Path.Combine(wsRoot, "src", "TaskScoped2.cs")).Contains("V => 7", StringComparison.Ordinal),
                "allow_task did not cover both TaskScoped1.cs and TaskScoped2.cs within the same task.");

            // Narrower Deny on src/Protected.cs MUST block edit even inside tsPause.TaskId with active allow_task!
            bool denyBlocked = false;
            try
            {
                _ = await taskScopeRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: coldProjectId,
                    TaskId: tsPause.TaskId,
                    Connection: conn2,
                    Prompt: "Touch Protected.cs",
                    Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands));
            }
            catch (WorkspaceValidationException wex) when (wex.ErrorCode == "permission_denied")
            {
                denyBlocked = true;
            }
            Require(denyBlocked &&
                    File.ReadAllText(Path.Combine(wsRoot, "src", "Protected.cs")).Contains("V => 1", StringComparison.Ordinal),
                "allow_task bypassed narrower Deny grant on src/Protected.cs!");

            var persistedTaskGrant = store2.ListWorkGrants(coldProjectId).First(g => g.Id == taskGrantId);
            Require(persistedTaskGrant.ScopeKind == WorkGrantScopeKind.Task &&
                    persistedTaskGrant.TaskId == tsPause.TaskId &&
                    !persistedTaskGrant.Consumed,
                "WorkGrantScopeKind.Task grant was unexpectedly marked Consumed or lost TaskId.");

            // Separate task in the SAME project MUST NOT inherit tsPause.TaskId's allow_task grant!
            var otherTaskPause = await taskScopeRunner.RunPromptAsync(new WorkPromptRequest(
                ProjectId: coldProjectId,
                Connection: conn2,
                Prompt: "Edit TaskScoped1 in a brand new task.",
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands));
            Require(otherTaskPause.TaskId != tsPause.TaskId &&
                    otherTaskPause.TaskStatus == WorkTaskStatus.AwaitingApproval &&
                    otherTaskPause.PendingApprovals.Count == 1,
                "WorkGrantScopeKind.Task leaked across tasks to a subsequent WorkTask!");
        }
    }

    // ==================== 9. Challenger D2, D3 & D4 Permanent Regressions ====================

    private static async Task CheckChallengerD2D3D4RegressionsAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);
        Directory.CreateDirectory(Path.Combine(wsRoot, "src"));
        File.WriteAllText(Path.Combine(wsRoot, "README.md"), "# D2-D4 Regression Suite\n", Utf8NoBom);

        // -------------------- D2 (Live & Cold Same-Millisecond Multi-Tool Checkpoint Replay) --------------------
        using (var store = new WorkspaceStore(profileDir))
        using (var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db")))
        {
            var proj = store.CreateProject("D2-D4 Project", wsRoot);
            var conn = chatStore.SaveConnection(new ChatConnection("d2-oai", "D2 OpenAI", "gpt-5.2", Provider: "openai"));

            // D2-Live: [edit_file("src/d2_live_a.txt"), edit_file("src/d2_live_b.txt")] in 1 round -> both commit cleanly
            await using (var d2LiveRunner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
                {
                    if (!turnReq.Messages.Any(static m => m.Role == "tool"))
                    {
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d2_l0", "edit_file", JsonSerializer.Serialize(new { path = "src/d2_live_a.txt", content = "Live A\n" }))),
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d2_l1", "edit_file", JsonSerializer.Serialize(new { path = "src/d2_live_b.txt", content = "Live B\n" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }

                    return
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "D2 live completed."),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                })))
            {
                var d2LiveTask = d2LiveRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: proj.Id,
                    Connection: conn,
                    Prompt: "Write d2_live_a and d2_live_b.",
                    Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                    WaitForLiveApproval: true));

                var appL0 = await WaitForLiveApprovalAsync(store, d2LiveRunner, proj.Id, expectedPausedToolIndex: 0);
                Require(d2LiveRunner.TrySubmitLiveApprovalDecision(proj.Id, appL0.Id, "allow_once", out _),
                    "D2-Live failed submitting approval 0.");

                var appL1 = await WaitForLiveApprovalAsync(store, d2LiveRunner, proj.Id, expectedPausedToolIndex: 1);
                Require(appL1.Id != appL0.Id, "D2-Live expected distinct second approval.");
                Require(d2LiveRunner.TrySubmitLiveApprovalDecision(proj.Id, appL1.Id, "allow_once", out _),
                    "D2-Live failed submitting approval 1.");

                var d2LiveRes = await d2LiveTask;
                Require(d2LiveRes.TaskStatus == WorkTaskStatus.Completed,
                    $"D2-Live expected Completed, got {d2LiveRes.TaskStatus}.");
                Require(File.Exists(Path.Combine(wsRoot, "src", "d2_live_a.txt")) &&
                        File.ReadAllText(Path.Combine(wsRoot, "src", "d2_live_a.txt")) == "Live A\n" &&
                        File.Exists(Path.Combine(wsRoot, "src", "d2_live_b.txt")) &&
                        File.ReadAllText(Path.Combine(wsRoot, "src", "d2_live_b.txt")) == "Live B\n",
                    "D2-Live skipped second tool call on fast/same-millisecond multi-tool approval!");
                var liveWriteSteps = store.RequireWorkTask(d2LiveRes.TaskId).Steps.Where(static s => s.Kind == WorkStepKind.Write).ToList();
                Require(liveWriteSteps.Count == 2 && liveWriteSteps.All(static s => s.Status == WorkStepStatus.Completed && s.ExecutionCount == 1),
                    "D2-Live did not complete both write steps with ExecutionCount == 1.");
            }
        }

        // D2-Cold: force exact same-millisecond CreatedUtc tie in SQLite before cold-restart --resume on PausedToolIndex == 1
        string d2ColdProfile = Path.Combine(sandbox, "d2-cold-profile");
        Directory.CreateDirectory(d2ColdProfile);
        string d2ColdProjectId;
        string d2ColdTaskId;
        string d2ColdApp1Id;
        using (var cStore1 = new WorkspaceStore(d2ColdProfile))
        using (var cChat1 = new ChatStore(Path.Combine(d2ColdProfile, "conversations.db")))
        {
            var cProj = cStore1.CreateProject("D2 Cold", wsRoot);
            d2ColdProjectId = cProj.Id;
            var cConn = cChat1.SaveConnection(new ChatConnection("d2-cold", "D2 Cold", "gpt-5.2", Provider: "openai"));

            await using var runnerC1 = new WorkAgentRunner(
                store: cStore1,
                chatStore: cChat1,
                providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
                {
                    if (!turnReq.Messages.Any(static m => m.Role == "tool"))
                    {
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d2_c0", "edit_file", JsonSerializer.Serialize(new { path = "src/d2_cold_a.txt", content = "Cold A\n" }))),
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d2_c1", "edit_file", JsonSerializer.Serialize(new { path = "src/d2_cold_b.txt", content = "Cold B\n" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }

                    return
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "D2 cold completed."),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                }));

            var pause0 = await runnerC1.RunPromptAsync(new WorkPromptRequest(
                ProjectId: d2ColdProjectId,
                Connection: cConn,
                Prompt: "Write d2_cold_a and d2_cold_b.",
                Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                WaitForLiveApproval: false));
            d2ColdTaskId = pause0.TaskId;
            _ = runnerC1.ResolveApprovalWithGrant(d2ColdProjectId, pause0.PendingApprovals[0].Id, "allow_once");

            var pause1 = await runnerC1.RunPromptAsync(new WorkPromptRequest(
                ProjectId: d2ColdProjectId,
                TaskId: d2ColdTaskId,
                Connection: cConn,
                Resume: true,
                WaitForLiveApproval: false));
            Require(pause1.TaskStatus == WorkTaskStatus.AwaitingApproval && pause1.PendingApprovals.Count == 1,
                "D2-Cold expected pause at tool index 1.");
            d2ColdApp1Id = pause1.PendingApprovals[0].Id;
        }

        // Force exact CreatedUtc millisecond tie across both approvals on d2ColdTaskId
        using (var tieConn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(d2ColdProfile, "workspace.db"),
            Pooling = false
        }.ToString()))
        {
            tieConn.Open();
            using var tieCmd = tieConn.CreateCommand();
            tieCmd.CommandText = "UPDATE work_approvals SET created_utc = 1700000000000 WHERE task_id = $tid;";
            tieCmd.Parameters.AddWithValue("$tid", d2ColdTaskId);
            tieCmd.ExecuteNonQuery();
        }

        using (var cStore2 = new WorkspaceStore(d2ColdProfile))
        using (var cChat2 = new ChatStore(Path.Combine(d2ColdProfile, "conversations.db")))
        {
            var cConn2 = cChat2.ListConnections().Single();
            await using var runnerC2 = new WorkAgentRunner(
                store: cStore2,
                chatStore: cChat2,
                providerFactory: _ => new CallbackWorkModelProvider(_ =>
                [
                    new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "D2 cold resumed cleanly."),
                    new WorkModelStreamEvent(WorkModelEventKind.Completed)
                ]));

            _ = runnerC2.ResolveApprovalWithGrant(d2ColdProjectId, d2ColdApp1Id, "allow_once");
            var coldDone = await runnerC2.RunPromptAsync(new WorkPromptRequest(
                ProjectId: d2ColdProjectId,
                TaskId: d2ColdTaskId,
                Connection: cConn2,
                Resume: true));
            Require(coldDone.TaskStatus == WorkTaskStatus.Completed,
                $"D2-Cold expected Completed, got {coldDone.TaskStatus}.");
            Require(File.Exists(Path.Combine(wsRoot, "src", "d2_cold_a.txt")) &&
                    File.ReadAllText(Path.Combine(wsRoot, "src", "d2_cold_a.txt")) == "Cold A\n" &&
                    File.Exists(Path.Combine(wsRoot, "src", "d2_cold_b.txt")) &&
                    File.ReadAllText(Path.Combine(wsRoot, "src", "d2_cold_b.txt")) == "Cold B\n",
                "D2-Cold same-millisecond CreatedUtc tie skipped committing d2_cold_b.txt!");
            var coldWriteSteps = cStore2.RequireWorkTask(d2ColdTaskId).Steps.Where(static s => s.Kind == WorkStepKind.Write).ToList();
            Require(coldWriteSteps.Count == 2 && coldWriteSteps.All(static s => s.Status == WorkStepStatus.Completed && s.ExecutionCount == 1),
                "D2-Cold did not mark both write steps Completed.");
        }

        // -------------------- D3 (PlanFirst Mid-Round Deny & Cold Checkpoint Deny) --------------------
        using (var store = new WorkspaceStore(profileDir))
        using (var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db")))
        {
            var proj = store.ListProjects().First();
            var conn = chatStore.ListConnections().First();

            // D3-A: PlanFirst [read_file, edit_file, run_command] with "deny" on plan:{taskId} -> 1 plan approval, auto-denies remaining mutating tools, pairs all 3 tool_call_ids
            IReadOnlyList<WorkConversationMessage>? capturedRound1Messages = null;
            await using (var d3PlanRunner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
                {
                    if (!turnReq.Messages.Any(static m => m.Role == "tool"))
                    {
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d3_r0", "read_file", JsonSerializer.Serialize(new { path = "README.md" }))),
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d3_e1", "edit_file", JsonSerializer.Serialize(new { path = "src/d3_denied.txt", content = "Should not exist\n" }))),
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d3_c2", "run_command", JsonSerializer.Serialize(new { executable = "dotnet", arguments = new[] { "--version" }, expectedEffects = "Check version" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }

                    capturedRound1Messages = turnReq.Messages.ToList();
                    return
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Plan denial acknowledged."),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                })))
            {
                var d3PlanTask = d3PlanRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: proj.Id,
                    Connection: conn,
                    Prompt: "Read README, propose edit, and run check under PlanFirst.",
                    Policy: WorkExecutionPolicy.PlanFirst,
                    WaitForLiveApproval: true));

                var planApproval = await WaitForLiveApprovalForTaskPredicateAsync(
                    store,
                    d3PlanRunner,
                    proj.Id,
                    static a => a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase));
                Require(d3PlanRunner.TrySubmitLiveApprovalDecision(proj.Id, planApproval.Id, "deny", out _),
                    "D3-A failed submitting 'deny' on plan approval.");

                var d3PlanRes = await d3PlanTask;
                var allPlanApprovals = store.ListWorkApprovals(d3PlanRes.TaskId)
                    .Where(static a => a.RequestIdKey.StartsWith("plan:", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                Require(allPlanApprovals.Count == 1,
                    $"D3-A expected exactly 1 plan approval after denying plan, found {allPlanApprovals.Count}.");
                Require(!File.Exists(Path.Combine(wsRoot, "src", "d3_denied.txt")),
                    "D3-A wrote d3_denied.txt despite plan denial!");

                var d3Steps = store.RequireWorkTask(d3PlanRes.TaskId).Steps;
                var mutatingSteps = d3Steps.Where(static s => s.Kind is WorkStepKind.Write or WorkStepKind.Command).ToList();
                Require(mutatingSteps.Count == 2 && mutatingSteps.All(static s => s.Status == WorkStepStatus.Denied),
                    $"D3-A expected both mutating steps Denied after PlanFirst denial, got [{string.Join(", ", mutatingSteps.Select(static s => $"{s.Kind}:{s.Status}"))}].");

                Require(capturedRound1Messages is not null, "D3-A did not invoke model round 1 with paired tool results.");
                var toolIds = capturedRound1Messages!
                    .Where(static m => m.Role == "tool")
                    .Select(static m => m.ToolCallId)
                    .ToHashSet(StringComparer.Ordinal);
                Require(toolIds.Contains("d3_r0") && toolIds.Contains("d3_e1") && toolIds.Contains("d3_c2"),
                    $"D3-A round-1 tool results missed one or more tool_call_ids: [{string.Join(", ", toolIds)}].");
            }

            // D3-B: Cold checkpoint "deny" drains remaining tool calls and clears AwaitingApproval
            string coldDenyTaskId;
            string coldDenyFirstAppId;
            await using (var d3ColdSeed = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
                {
                    if (!turnReq.Messages.Any(static m => m.Role == "tool"))
                    {
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d3b_0", "read_file", JsonSerializer.Serialize(new { path = "README.md" }))),
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d3b_1", "edit_file", JsonSerializer.Serialize(new { path = "src/d3_cold_1.txt", content = "1\n" }))),
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d3b_2", "edit_file", JsonSerializer.Serialize(new { path = "src/d3_cold_2.txt", content = "2\n" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }

                    return
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Cold deny drained."),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                })))
            {
                var p1 = await d3ColdSeed.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: proj.Id,
                    Connection: conn,
                    Prompt: "Cold checkpoint deny test.",
                    Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                    WaitForLiveApproval: false));
                coldDenyTaskId = p1.TaskId;
                coldDenyFirstAppId = p1.PendingApprovals[0].Id;
            }

            await using (var d3ColdFresh = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                providerFactory: _ => new CallbackWorkModelProvider(_ =>
                [
                    new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Cold deny drained."),
                    new WorkModelStreamEvent(WorkModelEventKind.Completed)
                ])))
            {
                _ = d3ColdFresh.ResolveApprovalWithGrant(proj.Id, coldDenyFirstAppId, "deny");
                var afterFirstDeny = await d3ColdFresh.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: proj.Id,
                    TaskId: coldDenyTaskId,
                    Connection: conn,
                    Resume: true,
                    WaitForLiveApproval: false));

                if (afterFirstDeny.TaskStatus == WorkTaskStatus.AwaitingApproval && afterFirstDeny.PendingApprovals.Count > 0)
                {
                    _ = d3ColdFresh.ResolveApprovalWithGrant(proj.Id, afterFirstDeny.PendingApprovals[0].Id, "deny");
                    afterFirstDeny = await d3ColdFresh.RunPromptAsync(new WorkPromptRequest(
                        ProjectId: proj.Id,
                        TaskId: coldDenyTaskId,
                        Connection: conn,
                        Resume: true,
                        WaitForLiveApproval: false));
                }

                Require(store.RequireWorkTask(coldDenyTaskId).Status != WorkTaskStatus.AwaitingApproval,
                    "D3-B cold checkpoint deny left task stuck in AwaitingApproval!");
                Require(store.GetWorkAgentCheckpoint(coldDenyTaskId) is null,
                    "D3-B cold checkpoint was not cleaned up after draining denied tool calls!");
                Require(!File.Exists(Path.Combine(wsRoot, "src", "d3_cold_1.txt")),
                    "D3-B denied edit d3_cold_1.txt was written to disk!");
            }

            // -------------------- D4 (Concurrent Double-Submit Races & StopAgentRunAsync Cleanup) --------------------
            var raceProj = store.CreateProject("D4 Race Project", wsRoot);

            // D4-A1: Concurrent "allow_once" + "allow_once" records at most 1 grant and never auto-approves a subsequent mutation
            await using (var d4DupRunner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
                {
                    int toolsDone = turnReq.Messages.Count(static m => m.Role == "tool");
                    if (toolsDone == 0)
                    {
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d4_dup_0", "edit_file", JsonSerializer.Serialize(new { path = "src/d4_dup_1.txt", content = "Dup 1\n" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }
                    if (toolsDone == 1)
                    {
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d4_dup_1", "edit_file", JsonSerializer.Serialize(new { path = "src/d4_dup_2.txt", content = "Dup 2\n" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }
                    return
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "D4 dup done."),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                })))
            {
                var dupRunTask = d4DupRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: raceProj.Id,
                    Connection: conn,
                    Prompt: "D4 concurrent allow_once race.",
                    Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                    WaitForLiveApproval: true));

                var dupApp1 = await WaitForLiveApprovalAsync(store, d4DupRunner, raceProj.Id, expectedPausedToolIndex: 0);
                using (var gate = new ManualResetEventSlim(false))
                {
                    var tA = Task.Run(() =>
                    {
                        gate.Wait();
                        return d4DupRunner.TrySubmitLiveApprovalDecision(raceProj.Id, dupApp1.Id, "allow_once", out _);
                    });
                    var tB = Task.Run(() =>
                    {
                        gate.Wait();
                        return d4DupRunner.TrySubmitLiveApprovalDecision(raceProj.Id, dupApp1.Id, "allow_once", out _);
                    });
                    gate.Set();
                    bool[] dupOutcomes = await Task.WhenAll(tA, tB);
                    Require(dupOutcomes.Any(static x => x), "D4-A1 concurrent allow_once had zero winners.");
                }

                // Round 1's second edit MUST still pause (proving at most 1 Once grant was minted!)
                var dupApp2 = await WaitForLiveApprovalAsync(store, d4DupRunner, raceProj.Id, expectedPausedToolIndex: 0);
                Require(dupApp2.Id != dupApp1.Id, "D4-A1 expected second round edit to pause on a fresh approval.");
                Require(store.ListWorkGrants(raceProj.Id).Count == 1,
                    $"D4-A1 concurrent allow_once minted duplicate grants (count={store.ListWorkGrants(raceProj.Id).Count})!");
                _ = d4DupRunner.TrySubmitLiveApprovalDecision(raceProj.Id, dupApp2.Id, "allow_once", out _);
                var dupDone = await dupRunTask;
                Require(dupDone.TaskStatus == WorkTaskStatus.Completed, "D4-A1 run did not complete cleanly.");
            }

            // D4-A2: Concurrent "allow_once" + "deny" never throws invalid_step_state
            var conflictProj = store.CreateProject("D4 Conflict Project", wsRoot);
            await using (var d4ConflictRunner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                providerFactory: _ => new CallbackWorkModelProvider(turnReq =>
                {
                    if (!turnReq.Messages.Any(static m => m.Role == "tool"))
                    {
                        return
                        [
                            new WorkModelStreamEvent(
                                WorkModelEventKind.ToolCall,
                                ToolCall: new ChatToolCall("d4_cf_0", "edit_file", JsonSerializer.Serialize(new { path = "src/d4_conflict.txt", content = "Conflict\n" }))),
                            new WorkModelStreamEvent(WorkModelEventKind.Completed)
                        ];
                    }
                    return
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "D4 conflict done."),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
                })))
            {
                var cfRunTask = d4ConflictRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: conflictProj.Id,
                    Connection: conn,
                    Prompt: "D4 concurrent allow_once vs deny race.",
                    Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                    WaitForLiveApproval: true));

                var cfApp = await WaitForLiveApprovalAsync(store, d4ConflictRunner, conflictProj.Id, expectedPausedToolIndex: 0);
                using (var gate = new ManualResetEventSlim(false))
                {
                    var tAllow = Task.Run(() =>
                    {
                        gate.Wait();
                        return d4ConflictRunner.TrySubmitLiveApprovalDecision(conflictProj.Id, cfApp.Id, "allow_once", out _);
                    });
                    var tDeny = Task.Run(() =>
                    {
                        gate.Wait();
                        return d4ConflictRunner.TrySubmitLiveApprovalDecision(conflictProj.Id, cfApp.Id, "deny", out _);
                    });
                    gate.Set();
                    bool[] cfOutcomes = await Task.WhenAll(tAllow, tDeny);
                    Require(cfOutcomes.Count(static x => x) == 1,
                        $"D4-A2 expected exactly 1 winner between concurrent allow_once and deny, got {cfOutcomes.Count(static x => x)}.");
                }

                _ = await cfRunTask;
                Require(store.ListWorkGrants(conflictProj.Id).Count <= 1,
                    "D4-A2 recorded more than 1 grant during concurrent allow_once + deny.");
            }

            // D4-B: StopAgentRunAsync while WaitingApproval cancels pending approvals and deletes checkpoint
            var stopProj = store.CreateProject("D4 Stop Project", wsRoot);
            await using (var d4StopRunner = new WorkAgentRunner(
                store: store,
                chatStore: chatStore,
                providerFactory: _ => new CallbackWorkModelProvider(_ =>
                [
                    new WorkModelStreamEvent(
                        WorkModelEventKind.ToolCall,
                        ToolCall: new ChatToolCall("d4_st_0", "edit_file", JsonSerializer.Serialize(new { path = "src/d4_stop.txt", content = "Never\n" }))),
                    new WorkModelStreamEvent(WorkModelEventKind.Completed)
                ])))
            {
                var stopRunTask = d4StopRunner.RunPromptAsync(new WorkPromptRequest(
                    ProjectId: stopProj.Id,
                    Connection: conn,
                    Prompt: "Pause then StopAgentRunAsync.",
                    Policy: WorkExecutionPolicy.AskBeforeEditsAndCommands,
                    WaitForLiveApproval: true));

                var stopApp = await WaitForLiveApprovalAsync(store, d4StopRunner, stopProj.Id, expectedPausedToolIndex: 0);
                string stopTaskId = stopApp.TaskId!;
                var rootRun = store.ListWorkAgentRuns(stopProj.Id, stopTaskId).Single(static r => r.ParentAgentRunId is null);
                Require(store.GetWorkAgentCheckpoint(stopTaskId) is not null, "Expected checkpoint while WaitingApproval.");

                bool stoppedOk = await d4StopRunner.StopAgentRunAsync(rootRun.Id);
                Require(stoppedOk, "StopAgentRunAsync returned false on WaitingApproval run.");
                var stoppedRes = await stopRunTask;
                Require(store.GetWorkAgentRun(rootRun.Id)!.Status == WorkAgentRunStatus.Stopped,
                    "Stopped run was not marked WorkAgentRunStatus.Stopped.");
                Require(store.ListWorkApprovals(stopTaskId).Count(static a => a.Status == WorkApprovalStatus.Pending) == 0,
                    "D4-B: StopAgentRunAsync while WaitingApproval left orphaned Pending work_approvals!");
                Require(store.GetWorkAgentCheckpoint(stopTaskId) is null,
                    "D4-B: StopAgentRunAsync while WaitingApproval did not delete work_agent_checkpoints row!");
                _ = stoppedRes;
            }
        }
    }

    private static async Task<WorkApprovalRecord> WaitForLiveApprovalForTaskPredicateAsync(
        WorkspaceStore store,
        WorkAgentRunner runner,
        string projectId,
        Func<WorkApprovalRecord, bool> predicate)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(8))
        {
            foreach (var task in store.ListWorkTasks(projectId))
            {
                var pending = store.ListWorkApprovals(task.Id)
                    .FirstOrDefault(a => a.Status == WorkApprovalStatus.Pending && runner.HasLiveApprovalWaiter(a.Id) && predicate(a));
                if (pending is not null)
                    return pending;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("Timed out waiting for matching live approval waiter.");
    }

    private static async Task<WorkApprovalRecord> WaitForLiveApprovalAsync(
        WorkspaceStore store,
        WorkAgentRunner runner,
        string projectId,
        int expectedPausedToolIndex)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(8))
        {
            foreach (var task in store.ListWorkTasks(projectId))
            {
                var pending = store.ListWorkApprovals(task.Id)
                    .FirstOrDefault(a => a.Status == WorkApprovalStatus.Pending && runner.HasLiveApprovalWaiter(a.Id));
                if (pending is not null)
                {
                    var cp = store.GetWorkAgentCheckpoint(task.Id);
                    if (cp is null || cp.PausedToolIndex == expectedPausedToolIndex)
                    {
                        return pending;
                    }
                }
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"Timed out waiting for live approval waiter (expectedPausedToolIndex={expectedPausedToolIndex}).");
    }

    private sealed class InspectingCodexWorkTransport(
        ConcurrentQueue<string> capturedDeveloperInstructions,
        ConcurrentQueue<string?> capturedTurnEfforts) : ICodexRpcTransport
    {
        private readonly Channel<string> _toClient = Channel.CreateUnbounded<string>();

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
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { userAgent = "codex-inspect/1.0" } }));
                        break;
                    case "account/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { requiresOpenaiAuth = true, account = new { type = "chatgpt", planType = "plus" } }
                        }));
                        break;
                    case "account/rateLimits/read":
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { ordinaryUsageAllowed = true } }));
                        break;
                    case "thread/start":
                    {
                        var p = root.GetProperty("params");
                        string devInst = p.TryGetProperty("developerInstructions", out var di) && di.ValueKind == JsonValueKind.String
                            ? di.GetString()!
                            : "";
                        capturedDeveloperInstructions.Enqueue(devInst);
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new { id, result = new { thread = new { id = "thr-inspect-1" } } }));
                        break;
                    }
                    case "turn/start":
                    {
                        var p = root.GetProperty("params");
                        string? eff = p.TryGetProperty("effort", out var effEl) && effEl.ValueKind == JsonValueKind.String
                            ? effEl.GetString()
                            : null;
                        capturedTurnEfforts.Enqueue(eff);
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            id,
                            result = new { turn = new { id = "turn-inspect-1", status = "inProgress" } }
                        }));
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            method = "item/agentMessage/delta",
                            @params = new { threadId = "thr-inspect-1", turnId = "turn-inspect-1", itemId = "m1", delta = "Codex ok." }
                        }));
                        _toClient.Writer.TryWrite(JsonSerializer.Serialize(new
                        {
                            method = "turn/completed",
                            @params = new { threadId = "thr-inspect-1", turn = new { id = "turn-inspect-1", status = "completed" } }
                        }));
                        break;
                    }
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
}
