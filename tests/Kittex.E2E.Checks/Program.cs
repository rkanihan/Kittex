using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

internal static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (CliHarness.TryRunMockVersionIfConfigured(out var mockExitCode))
        {
            return mockExitCode;
        }

        if (CliHarness.TryRunMockCodexAppServerIfConfigured(args, out var codexFuture))
        {
            return await codexFuture.ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0].Equals("--mock-worker", StringComparison.OrdinalIgnoreCase))
        {
            return await CliHarness.RunMockWorkerCommandAsync(args).ConfigureAwait(false);
        }

        if (args.Length > 0 && args[0].Equals("--mock-gui-window", StringComparison.OrdinalIgnoreCase))
        {
            return await M8AutomationTests.RunMockGuiWindowProcessAsync(args).ConfigureAwait(false);
        }

        if (args.Any(static a => a.Equals("--mock-cli-responder", StringComparison.OrdinalIgnoreCase)))
        {
            return await CliHarness.RunMockCliResponderAsync(args).ConfigureAwait(false);
        }

        var selfCheck = false;
        var tierArg = "all";
        string? explicitTarget = null;
        string? filter = null;
        var timeoutMs = 8000;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg.Equals("--self-check", StringComparison.OrdinalIgnoreCase))
            {
                selfCheck = true;
            }
            else if (arg.Equals("--tier", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("[FAIL] Missing value for argument '--tier'.");
                    return 1;
                }
                tierArg = args[++i];
            }
            else if (arg.Equals("--target", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("[FAIL] Missing value for argument '--target'.");
                    return 1;
                }
                explicitTarget = args[++i];
            }
            else if (arg.Equals("--filter", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("[FAIL] Missing value for argument '--filter'.");
                    return 1;
                }
                filter = args[++i];
            }
            else if (arg.Equals("--timeout-ms", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                {
                    Console.Error.WriteLine("[FAIL] Missing value for argument '--timeout-ms'.");
                    return 1;
                }

                var rawTimeout = args[++i];
                if (!int.TryParse(rawTimeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTimeout) || parsedTimeout <= 0)
                {
                    Console.Error.WriteLine($"[FAIL] Invalid --timeout-ms value '{rawTimeout}'. Expected a positive integer.");
                    return 1;
                }
                timeoutMs = parsedTimeout;
            }
            else
            {
                Console.Error.WriteLine($"[FAIL] Unknown CLI argument '{arg}'.");
                return 1;
            }
        }

        var allTests = BuildFullRegistry();

        if (selfCheck)
        {
            return await RunSelfCheckAsync(allTests).ConfigureAwait(false);
        }

        IReadOnlyList<E2ETestCase> selectedTests;
        switch (tierArg.ToLowerInvariant())
        {
            case "all":
                selectedTests = allTests;
                break;
            case "1":
                selectedTests = allTests.Where(static t => t.Tier == 1).ToArray();
                break;
            case "2":
                selectedTests = allTests.Where(static t => t.Tier == 2).ToArray();
                break;
            case "3":
                selectedTests = allTests.Where(static t => t.Tier == 3).ToArray();
                break;
            case "4":
                selectedTests = allTests.Where(static t => t.Tier == 4).ToArray();
                break;
            case "5":
                selectedTests = allTests.Where(static t => t.Tier == 5).ToArray();
                break;
            default:
                Console.Error.WriteLine($"[FAIL] Invalid --tier value '{tierArg}'. Expected 1, 2, 3, 4, 5, or all.");
                return 1;
        }

        if (!string.IsNullOrWhiteSpace(filter))
        {
            selectedTests = selectedTests
                .Where(t => t.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                            t.Description.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }

        if (selectedTests.Count == 0)
        {
            Console.Error.WriteLine($"[FAIL] Zero tests matched --tier '{tierArg}' --filter '{filter ?? "*"}'.");
            return 1;
        }

        string repoRoot;
        string targetExe;
        try
        {
            repoRoot = CliHarness.FindRepoRoot();
            targetExe = CliHarness.ResolveTargetExecutable(explicitTarget);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[FAIL] Target resolution failed: {ex.Message}");
            return 1;
        }

        var commandTimeout = TimeSpan.FromMilliseconds(timeoutMs);
        Console.WriteLine($"Kittex E2E Runner — Target: {targetExe}");
        Console.WriteLine($"Tier: {tierArg} | Selected Tests: {selectedTests.Count} | Per-Command Timeout: {timeoutMs} ms");
        Console.WriteLine(new string('-', 78));

        var passed = 0;
        var failed = 0;
        var failures = new List<(string Id, string Error)>();
        var suiteSw = Stopwatch.StartNew();

        foreach (var test in selectedTests)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var assertions = await ExecuteTestCaseAsync(test, targetExe, repoRoot, commandTimeout).ConfigureAwait(false);
                sw.Stop();
                passed++;
                Console.WriteLine($"[PASS] {test.Id} ({sw.ElapsedMilliseconds} ms, {assertions} assertions) — {test.Description}");
            }
            catch (Exception ex)
            {
                sw.Stop();
                failed++;
                failures.Add((test.Id, ex.Message));
                Console.WriteLine($"[FAIL] {test.Id} ({sw.ElapsedMilliseconds} ms) — {ex.Message}");
            }
        }

        suiteSw.Stop();
        Console.WriteLine(new string('-', 78));
        Console.WriteLine($"Summary: {passed} passed, {failed} failed, {selectedTests.Count} total ({suiteSw.ElapsedMilliseconds} ms)");

        if (failures.Count > 0)
        {
            Console.WriteLine("Failures:");
            foreach (var (id, err) in failures)
            {
                Console.WriteLine($"  - {id}: {err}");
            }

            return 1;
        }

        return 0;
    }

    public static IReadOnlyList<E2ETestCase> BuildFullRegistry()
    {
        var list = new List<E2ETestCase>(350);
        list.AddRange(Tier1FeatureTests.GetTests());
        list.AddRange(Tier2BoundaryTests.GetTests());
        list.AddRange(Tier3PairwiseTests.GetTests());
        list.AddRange(Tier4ScenarioTests.GetTests());
        list.AddRange(Tier5AdversarialTests.GetTests());
        list.AddRange(M6ArtifactTests.GetTests());
        list.AddRange(M7ConnectorTests.GetTests());
        list.AddRange(M8AutomationTests.GetTests());
        list.AddRange(M10RemoteControlTests.GetTests());
        return list;
    }

    public static async Task<int> ExecuteTestCaseAsync(
        E2ETestCase testCase,
        string targetExe,
        string repoRoot,
        TimeSpan commandTimeout)
    {
        await using var ctx = new TestContext(testCase.Id, targetExe, repoRoot, commandTimeout);
        await testCase.ExecuteAsync(ctx).ConfigureAwait(false);
        if (ctx.AssertionCount <= 0)
        {
            throw new TestAssertionException(
                $"Vacuous test rejected: '{testCase.Id}' completed with 0 assertions.");
        }

        return ctx.AssertionCount;
    }

    private static async Task<int> RunSelfCheckAsync(IReadOnlyList<E2ETestCase> allTests)
    {
        Console.WriteLine("Kittex.E2E.Checks — Running Empirical Harness & Registry Self-Check");
        Console.WriteLine(new string('-', 78));

        var checksPassed = 0;
        var checksFailed = 0;

        async Task RunStepAsync(string name, Func<Task> action)
        {
            try
            {
                await action().ConfigureAwait(false);
                checksPassed++;
                Console.WriteLine($"[PASS] Self-Check: {name}");
            }
            catch (Exception ex)
            {
                checksFailed++;
                Console.WriteLine($"[FAIL] Self-Check: {name} — {ex.Message}");
            }
        }

        // (a) Registry integrity & zero-assertion guard
        await RunStepAsync("Registry counts, feature coverage (F1..F24), uniqueness, and zero-assertion guard", async () =>
        {
            string[] expectedFeatures =
            [
                "F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10",
                "F11", "F12", "F13", "F14", "F15", "F16", "F17", "F18", "F19", "F20", "F21", "F22", "F23", "F24"
            ];
            var t1 = allTests.Where(static t => t.Tier == 1).ToArray();
            var t2 = allTests.Where(static t => t.Tier == 2).ToArray();
            var t3 = allTests.Where(static t => t.Tier == 3).ToArray();
            var t4 = allTests.Where(static t => t.Tier == 4).ToArray();
            var t5 = allTests.Where(static t => t.Tier == 5).ToArray();

            SelfRequire(t1.Length == 127, $"Tier 1 requires == 127 tests, found {t1.Length}");
            SelfRequire(t2.Length == 124, $"Tier 2 requires == 124 tests, found {t2.Length}");
            SelfRequire(t3.Length == 29, $"Tier 3 requires == 29 tests, found {t3.Length}");
            SelfRequire(t4.Length == 26, $"Tier 4 requires == 26 tests, found {t4.Length}");
            SelfRequire(t5.Length == 36, $"Tier 5 requires == 36 tests, found {t5.Length}");
            SelfRequire(allTests.Count == 342, $"Total registry requires == 342 tests, found {allTests.Count}");

            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var test in allTests)
            {
                SelfRequire(!string.IsNullOrWhiteSpace(test.Id), "Test ID must be non-empty");
                SelfRequire(seenIds.Add(test.Id), $"Duplicate test ID '{test.Id}'");
                SelfRequire(!string.IsNullOrWhiteSpace(test.Description), $"Empty description on '{test.Id}'");
                SelfRequire(test.ExecuteAsync is not null, $"Null ExecuteAsync delegate on '{test.Id}'");
                SelfRequire(test.Features is { Count: > 0 }, $"Empty feature tags on '{test.Id}'");
                foreach (var f in test.Features)
                {
                    SelfRequire(expectedFeatures.Contains(f, StringComparer.Ordinal), $"Unknown feature tag '{f}' on '{test.Id}'");
                }
            }

            foreach (var f in expectedFeatures)
            {
                var c1 = t1.Count(t => t.Features.Contains(f, StringComparer.Ordinal));
                var c2 = t2.Count(t => t.Features.Contains(f, StringComparer.Ordinal));
                var c3 = t3.Count(t => t.Features.Contains(f, StringComparer.Ordinal));
                var c4 = t4.Count(t => t.Features.Contains(f, StringComparer.Ordinal));
                var c5 = t5.Count(t => t.Features.Contains(f, StringComparer.Ordinal));

                SelfRequire(c1 >= 5, $"Tier 1 feature {f} requires >= 5 tests, found {c1}");
                SelfRequire(c2 >= 5, $"Tier 2 feature {f} requires >= 5 tests, found {c2}");
                SelfRequire(c3 >= 1, $"Tier 3 must exercise feature {f}, found {c3}");
                SelfRequire(c4 >= 1, $"Tier 4 must exercise feature {f}, found {c4}");
                SelfRequire(c5 >= 1, $"Tier 5 must exercise feature {f}, found {c5}");
            }

            // Verify ChecklistAuditor mathematical partitioning (157 + 17 == 174, zero overlap)
            SelfRequire(ChecklistAuditor.ExpectedCheckedTaskIds.Count == 157, "ExpectedCheckedTaskIds must be 157");
            SelfRequire(ChecklistAuditor.ExpectedUncheckedTaskIds.Count == 17, "ExpectedUncheckedTaskIds must be 17");
            var overlap = ChecklistAuditor.ExpectedCheckedTaskIds
                .Intersect(ChecklistAuditor.ExpectedUncheckedTaskIds, StringComparer.Ordinal)
                .ToArray();
            SelfRequire(overlap.Length == 0, "Zero overlap between checked and unchecked task lists");

            // Verify ChecklistAuditor HTML regex handles self-closing checked/> and ignores quoted attribute values like aria-label="not checked"
            const string edgeCaseHtml = """
                <strong id="task-count">2 of 3 tasks complete</strong>
                <span id="milestone-count">0 of 1 milestones complete</span>
                <progress id="progress" value="2" max="3"></progress>
                <input type="checkbox" id="m3-custom" checked/>
                <input type="checkbox" id="m3-gemini" aria-label="not checked" data-note='still not checked'>
                <input type="checkbox" id="m3-overlap" title="checked when done" checked="checked"/>
                """;
            var parsedEdge = ChecklistAuditor.ParseChecklistHtml(edgeCaseHtml);
            SelfRequire(parsedEdge.Checkboxes.TryGetValue("m3-custom", out var customChecked) && customChecked, "Self-closing checked/> must parse as checked");
            SelfRequire(parsedEdge.Checkboxes.TryGetValue("m3-gemini", out var geminiChecked) && !geminiChecked, "aria-label=\"not checked\" must NOT parse as checked");
            SelfRequire(parsedEdge.Checkboxes.TryGetValue("m3-overlap", out var overlapChecked) && overlapChecked, "checked=\"checked\" must parse as checked");

            // Empirical test that 0-assertion test is rejected
            var repoRoot = CliHarness.FindRepoRoot();
            var selfExe = GetSelfExecutablePath();
            var vacuous = new E2ETestCase("VACUOUS-00", 1, ["F1"], "Vacuous 0-assertion probe", static _ => Task.CompletedTask);
            var rejected = false;
            try
            {
                await ExecuteTestCaseAsync(vacuous, selfExe, repoRoot, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (TestAssertionException)
            {
                rejected = true;
            }

            SelfRequire(rejected, "ExecuteTestCaseAsync MUST reject a 0-assertion test case");
            Console.WriteLine($"       -> Verified {allTests.Count} total tests (T1={t1.Length}, T2={t2.Length}, T3={t3.Length}, T4={t4.Length}, T5={t5.Length}).");
        });

        // (b) LoopbackOpenAiServer live 127.0.0.1 verification
        await RunStepAsync("LoopbackOpenAiServer live HTTP/1.1 models, capabilities, SSE streaming, 401/402, and 302 redirect guard", async () =>
        {
            await using var primary = new LoopbackOpenAiServer();
            await using var secondary = new LoopbackOpenAiServer();

            primary.ConfigureModelsAndCapabilities(
                models: ["selfcheck-model-1"],
                capabilities: new LoopbackCapabilities(Text: true, Streaming: true, Vision: true, Tools: true));
            primary.ConfigureStreamReply(["Alpha-", "Beta-", "Gamma"]);

            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
            http.DefaultRequestHeaders.Add("Authorization", "Bearer sk-selfcheck-token");

            // 1. /v1/models
            using (var modelsResp = await http.GetAsync($"{primary.BaseUrl}/v1/models").ConfigureAwait(false))
            {
                SelfRequire(modelsResp.StatusCode == HttpStatusCode.OK, $"/v1/models status {modelsResp.StatusCode}");
                var body = await modelsResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                SelfRequire(body.Contains("selfcheck-model-1", StringComparison.Ordinal), "Model listed");
            }

            // 2. /v1/capabilities
            using (var capResp = await http.GetAsync($"{primary.BaseUrl}/v1/capabilities").ConfigureAwait(false))
            {
                SelfRequire(capResp.StatusCode == HttpStatusCode.OK, $"/v1/capabilities status {capResp.StatusCode}");
                using var doc = JsonDocument.Parse(await capResp.Content.ReadAsStringAsync().ConfigureAwait(false));
                SelfRequire(JsonWire.GetBool(doc.RootElement, "vision") == true, "vision capability true");
            }

            // 3. SSE /v1/chat/completions
            using (var chatReq = new HttpRequestMessage(HttpMethod.Post, $"{primary.BaseUrl}/v1/chat/completions")
            {
                Content = new StringContent("""{"model":"selfcheck-model-1","stream":true,"messages":[{"role":"user","content":"hi"}]}""", Encoding.UTF8, "application/json")
            })
            using (var chatResp = await http.SendAsync(chatReq, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                SelfRequire(chatResp.StatusCode == HttpStatusCode.OK, "SSE status 200");
                SelfRequire(chatResp.Content.Headers.ContentType?.MediaType == "text/event-stream", "SSE content-type");
                var sseBody = await chatResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                SelfRequire(sseBody.Contains("data: [DONE]", StringComparison.Ordinal), "SSE terminal [DONE]");
                SelfRequire(sseBody.Contains("Alpha-", StringComparison.Ordinal) && sseBody.Contains("Gamma", StringComparison.Ordinal), "SSE chunks streamed");
            }

            // 4. Verify recorded Authorization header
            SelfRequire(primary.Requests.All(r => r.AuthorizationHeader == "Bearer sk-selfcheck-token"), "Authorization header captured");

            // 5. 401 and 402 simulation
            primary.ConfigureHttpError(401, "authentication_error", "invalid_api_key", "Bad key");
            using (var r401 = await http.GetAsync($"{primary.BaseUrl}/v1/models").ConfigureAwait(false))
            {
                SelfRequire(r401.StatusCode == HttpStatusCode.Unauthorized, "401 status verified");
            }

            primary.ConfigureHttpError(402, "insufficient_balance", "insufficient_balance", "Insufficient Balance");
            using (var r402 = await http.PostAsync($"{primary.BaseUrl}/v1/chat/completions", new StringContent("{}")).ConfigureAwait(false))
            {
                SelfRequire(r402.StatusCode == HttpStatusCode.PaymentRequired, "402 status verified");
                var errBody = await r402.Content.ReadAsStringAsync().ConfigureAwait(false);
                SelfRequire(errBody.Contains("insufficient_balance", StringComparison.Ordinal), "402 body contains insufficient_balance");
            }

            // 6. 302 cross-origin redirect with AllowAutoRedirect = false -> zero leak to secondary
            primary.ConfigureRedirect(302, $"{secondary.BaseUrl}/v1/chat/completions");
            using (var r302 = await http.PostAsync($"{primary.BaseUrl}/v1/chat/completions", new StringContent("{}")).ConfigureAwait(false))
            {
                SelfRequire(r302.StatusCode == HttpStatusCode.Found, "302 status returned");
                SelfRequire(r302.Headers.Location?.ToString() == $"{secondary.BaseUrl}/v1/chat/completions", "302 Location header");
            }

            SelfRequire(secondary.Requests.Count == 0, "Zero requests or Authorization headers leaked to secondary server");
        });

        // (c) CliHarness live subprocess verification, batch .db.lock release, mock --version PE exe, NTFS junction safe cleanup, and timeout kill
        await RunStepAsync("CliHarness single-command exit 0/2, batch NDJSON + .db.lock release, RequireError lock guard, Win32 mock --version, NTFS junction cleanup, and timeout kill", async () =>
        {
            var repoRoot = CliHarness.FindRepoRoot();
            var selfExe = GetSelfExecutablePath();
            var scratchRoot = Path.Combine(Path.GetTempPath(), $"kittex-e2e-selfcheck-{Guid.NewGuid():N}");
            var profileDir = Path.Combine(scratchRoot, "profile");
            Directory.CreateDirectory(profileDir);

            try
            {
                string[] responderPrefix = ["--mock-cli-responder"];

                // 1. Single-command ok=true (exit 0)
                var singleOk = await CliHarness.RunSingleCommandAsync(
                    selfExe,
                    profileDir,
                    "mock-ok",
                    new Dictionary<string, string?> { ["value"] = "hello-single" },
                    TimeSpan.FromSeconds(5),
                    responderPrefix).ConfigureAwait(false);
                SelfRequire(singleOk.Ok && singleOk.ExitCode == 0, "Single-command ok=true exit 0");
                SelfRequire(JsonWire.GetString(singleOk.Data, "echo") == "hello-single", "Single-command echo payload");

                // 2. Single-command ok=false (exit 2)
                var singleFail = await CliHarness.RunSingleCommandAsync(
                    selfExe,
                    profileDir,
                    "mock-fail",
                    null,
                    TimeSpan.FromSeconds(5),
                    responderPrefix).ConfigureAwait(false);
                SelfRequire(!singleFail.Ok && singleFail.ExitCode == 2, "Single-command ok=false exit 2");
                SelfRequire(singleFail.ErrorCode == "mock_single_error", "Single-command snake_case error code");

                // 3. Persistent batch NDJSON session + real FileShare.None conversations.db.lock verification
                CliResponse contendedWhileBatchOpen;
                await using (var batch = CliHarness.StartBatchSession(selfExe, profileDir, TimeSpan.FromSeconds(5), responderPrefix))
                {
                    var b1 = await batch.SendAsync("ping-1", new Dictionary<string, string?> { ["value"] = "v1" }).ConfigureAwait(false);
                    var b2 = await batch.SendAsync("mock-fail").ConfigureAwait(false);
                    var b3 = await batch.SendAsync("ping-2", new Dictionary<string, string?> { ["value"] = "v2" }).ConfigureAwait(false);

                    SelfRequire(b1.Ok && JsonWire.GetString(b1.Data, "echo") == "v1", "Batch exchange 1");
                    SelfRequire(!b2.Ok && b2.ErrorCode == "mock_batch_error", "Batch domain error exchange 2");
                    SelfRequire(b3.Ok && JsonWire.GetString(b3.Data, "echo") == "v2", "Batch exchange 3 after error");

                    // Raw concurrent single-command while batch holds FileShare.None conversations.db.lock must return profile_locked (exit 2)
                    contendedWhileBatchOpen = await CliHarness.RunSingleCommandAsync(
                        selfExe,
                        profileDir,
                        "mock-ok",
                        null,
                        TimeSpan.FromSeconds(5),
                        responderPrefix).ConfigureAwait(false);
                    SelfRequire(
                        !contendedWhileBatchOpen.Ok &&
                        contendedWhileBatchOpen.ExitCode == 2 &&
                        contendedWhileBatchOpen.ErrorCode == "profile_locked",
                        "Raw concurrent single-command during active batch session must observe FileShare.None profile_locked");
                }

                // 3b. TestContext BatchAsync -> SingleAsync -> AssertNoPlaintextSecretInDirectory & RequireError lock-contention guard
                await using (var lockCtx = new TestContext("SELF-CHECK-LOCK", selfExe, repoRoot, TimeSpan.FromSeconds(5), responderPrefix))
                {
                    var batchData = lockCtx.RequireOk(
                        await lockCtx.BatchAsync("ping-batch", new Dictionary<string, string?> { ["value"] = "batch-ok" }).ConfigureAwait(false),
                        "TestContext BatchAsync");
                    SelfRequire(JsonWire.GetString(batchData, "echo") == "batch-ok", "TestContext BatchAsync echo");

                    var singleAfterBatchData = lockCtx.RequireOk(
                        await lockCtx.SingleAsync("ping-single", new Dictionary<string, string?> { ["value"] = "single-ok" }).ConfigureAwait(false),
                        "TestContext SingleAsync directly after BatchAsync");
                    SelfRequire(JsonWire.GetString(singleAfterBatchData, "echo") == "single-ok", "TestContext SingleAsync released batch lock cleanly");

                    // Reopen batch session and verify AssertNoPlaintextSecretInDirectory cleanly disposes _batchSession and skips .lock files
                    lockCtx.RequireOk(
                        await lockCtx.BatchAsync("ping-reopen", new Dictionary<string, string?> { ["value"] = "reopen-ok" }).ConfigureAwait(false),
                        "TestContext reopened BatchAsync");
                    lockCtx.AssertNoPlaintextSecretInDirectory(lockCtx.ProfileDir, "sk-selfcheck-secret");

                    // RequireError(expectedExactCode: null) must reject profile_locked and .db.lock contention errors
                    var rejectedProfileLocked = false;
                    try
                    {
                        lockCtx.RequireError(contendedWhileBatchOpen, expectedExactCode: null, "simulated lock contention");
                    }
                    catch (TestAssertionException)
                    {
                        rejectedProfileLocked = true;
                    }
                    SelfRequire(rejectedProfileLocked, "RequireError(expectedExactCode: null) must reject profile_locked error");

                    var simulatedDbLockMsg = CliResponse.Parse(
                        """{"ok":false,"error":{"code":"io_failure","message":"The process cannot access the file 'workspace.db.lock' because it is being used by another process."}}""",
                        exitCode: 2);
                    var rejectedDbLockMsg = false;
                    try
                    {
                        lockCtx.RequireError(simulatedDbLockMsg, expectedExactCode: null, "simulated .db.lock message");
                    }
                    catch (TestAssertionException)
                    {
                        rejectedDbLockMsg = true;
                    }
                    SelfRequire(rejectedDbLockMsg, "RequireError(expectedExactCode: null) must reject .db.lock sharing violation message");
                }

                // 4. Genuine Win32 PE mock --version executable
                var mockExe = CliHarness.CreateMockClientExecutable(scratchRoot, "mock-codex", "codex-cli 9.4.2", "", 0);
                var psi = CliHarness.CreateBaseStartInfo(mockExe);
                psi.ArgumentList.Add("--version");
                using (var proc = Process.Start(psi)!)
                {
                    proc.StandardInput.Close();
                    var verOut = await proc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                    await proc.WaitForExitAsync().ConfigureAwait(false);
                    SelfRequire(proc.ExitCode == 0, $"Mock --version exit code {proc.ExitCode}");
                    SelfRequire(verOut.Trim() == "codex-cli 9.4.2", $"Mock --version stdout '{verOut.Trim()}'");
                }

                // 5. NTFS directory junction safe creation & non-recursive cleanup preserving target
                var externalTarget = Path.Combine(scratchRoot, "junction-target");
                var sentinelFile = Path.Combine(externalTarget, "do_not_delete.txt");
                Directory.CreateDirectory(externalTarget);
                File.WriteAllText(sentinelFile, "precious-outside-data");

                var workspaceWithJunction = Path.Combine(scratchRoot, "workspace-with-junction");
                Directory.CreateDirectory(workspaceWithJunction);
                var junctionDir = Path.Combine(workspaceWithJunction, "linked_outside");
                TestContext.CreateDirectoryJunctionStatic(junctionDir, externalTarget);
                SelfRequire((File.GetAttributes(junctionDir) & FileAttributes.ReparsePoint) != 0, "Junction ReparsePoint created");

                TestContext.SafeDeleteDirectory(workspaceWithJunction);
                SelfRequire(!Directory.Exists(workspaceWithJunction), "Workspace with junction deleted");
                SelfRequire(File.Exists(sentinelFile), "Junction target sentinel file preserved intact!");

                // 6. Hang timeout + process-tree termination
                var timedOut = false;
                var hangSw = Stopwatch.StartNew();
                try
                {
                    await CliHarness.RunSingleCommandAsync(
                        selfExe,
                        profileDir,
                        "mock-hang",
                        null,
                        TimeSpan.FromMilliseconds(450),
                        responderPrefix).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    timedOut = true;
                }
                hangSw.Stop();
                SelfRequire(timedOut && hangSw.ElapsedMilliseconds < 5000, "Hang process timed out and killed promptly");

                // 7. Runner CLI argument validation (--tier 99, --unknown-flag, malformed --timeout-ms, missing value exit 1 cleanly without unhandled exception)
                foreach (var badArgs in new string[][] { ["--tier", "99"], ["--unknown-flag"], ["--timeout-ms", "abc"], ["--tier"] })
                {
                    var cliPsi = CliHarness.CreateBaseStartInfo(selfExe);
                    foreach (var badArg in badArgs)
                    {
                        cliPsi.ArgumentList.Add(badArg);
                    }

                    using var cliProc = Process.Start(cliPsi)!;
                    cliProc.StandardInput.Close();
                    var cliOutTask = cliProc.StandardOutput.ReadToEndAsync();
                    var cliErrTask = cliProc.StandardError.ReadToEndAsync();
                    await cliProc.WaitForExitAsync().ConfigureAwait(false);
                    var cliOut = await cliOutTask.ConfigureAwait(false);
                    var cliErr = await cliErrTask.ConfigureAwait(false);

                    SelfRequire(cliProc.ExitCode == 1, $"Expected exit code 1 for '{string.Join(' ', badArgs)}', got {cliProc.ExitCode}");
                    SelfRequire(cliErr.Contains("[FAIL]", StringComparison.Ordinal), $"Expected '[FAIL]' on stderr for '{string.Join(' ', badArgs)}', got '{cliErr.Trim()}'");
                    SelfRequire(
                        !cliErr.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase) &&
                        !cliOut.Contains("Unhandled exception", StringComparison.OrdinalIgnoreCase),
                        $"Unexpected unhandled exception output for '{string.Join(' ', badArgs)}'");
                }

                // 8. Empirical --mock-worker verification (echo, stderr, cwd, write-file, emit-bytes, child+grandchild tree kill)
                var workerWorkDir = Path.Combine(scratchRoot, "worker-cwd");
                Directory.CreateDirectory(workerWorkDir);
                var workerPsi = CliHarness.CreateBaseStartInfo(selfExe);
                workerPsi.WorkingDirectory = workerWorkDir;
                foreach (var wArg in new[]
                {
                    "--mock-worker",
                    "--echo", "WorkerOut_1",
                    "--stderr", "WorkerErr_2",
                    "--print-cwd",
                    "--write-file", "written.txt", "WorkerFileBytes",
                    "--exit-code", "7"
                })
                {
                    workerPsi.ArgumentList.Add(wArg);
                }

                using (var workerProc = Process.Start(workerPsi)!)
                {
                    workerProc.StandardInput.Close();
                    var wOut = await workerProc.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
                    var wErr = await workerProc.StandardError.ReadToEndAsync().ConfigureAwait(false);
                    await workerProc.WaitForExitAsync().ConfigureAwait(false);
                    SelfRequire(workerProc.ExitCode == 7, $"--mock-worker exit code {workerProc.ExitCode}");
                    SelfRequire(wOut.Contains("WorkerOut_1", StringComparison.Ordinal), "--mock-worker stdout");
                    SelfRequire(wOut.Contains("CWD=", StringComparison.Ordinal), "--mock-worker print-cwd");
                    SelfRequire(wErr.Contains("WorkerErr_2", StringComparison.Ordinal), "--mock-worker stderr");
                    SelfRequire(File.ReadAllText(Path.Combine(workerWorkDir, "written.txt")) == "WorkerFileBytes", "--mock-worker write-file");
                }

                var parentPidFile = Path.Combine(scratchRoot, "parent.pid");
                var childPidFile = Path.Combine(scratchRoot, "grandchild.pid");
                var treePsi = CliHarness.CreateBaseStartInfo(selfExe);
                foreach (var tArg in new[] { "--mock-worker", "--pid-file", parentPidFile, "--spawn-child", childPidFile, "--sleep-ms", "25000" })
                {
                    treePsi.ArgumentList.Add(tArg);
                }

                var parsedParentPid = 0;
                var parsedChildPid = 0;
                using (var treeProc = Process.Start(treePsi)!)
                {
                    try
                    {
                        parsedParentPid = await TestContext.WaitForPidFileStaticAsync(parentPidFile, TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                        parsedChildPid = await TestContext.WaitForPidFileStaticAsync(childPidFile, TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                        SelfRequire(parsedParentPid > 0 && parsedChildPid > 0, "--mock-worker spawned parent & grandchild PID files");
                        SelfRequire(TestContext.IsProcessAlive(parsedChildPid), "Spawned grandchild process alive");

                        await CliHarness.TryKillProcessTreeAsync(treeProc).ConfigureAwait(false);
                        var killWaitSw = Stopwatch.StartNew();
                        while (TestContext.IsProcessAlive(parsedChildPid) && killWaitSw.ElapsedMilliseconds < 2500)
                        {
                            await Task.Delay(30).ConfigureAwait(false);
                        }

                        SelfRequire(!TestContext.IsProcessAlive(parsedChildPid), "Process tree kill terminated spawned grandchild");
                    }
                    finally
                    {
                        TestContext.TryKillProcessById(parsedParentPid);
                        TestContext.TryKillProcessById(parsedChildPid);
                    }
                }

                // Rapid 10-iteration concurrent PID-file write/poll check proving zero IOException sharing violations
                for (var iter = 0; iter < 10; iter++)
                {
                    var racePidFile = Path.Combine(scratchRoot, $"pid_race_{iter}.pid");
                    var racePsi = CliHarness.CreateBaseStartInfo(selfExe);
                    racePsi.ArgumentList.Add("--mock-worker");
                    racePsi.ArgumentList.Add("--pid-file");
                    racePsi.ArgumentList.Add(racePidFile);
                    racePsi.ArgumentList.Add("--exit-code");
                    racePsi.ArgumentList.Add("0");

                    var readerTask = TestContext.WaitForPidFileStaticAsync(racePidFile, TimeSpan.FromSeconds(4));
                    using var raceProc = Process.Start(racePsi)!;
                    raceProc.StandardInput.Close();
                    var observedPid = await readerTask.ConfigureAwait(false);
                    await raceProc.WaitForExitAsync().ConfigureAwait(false);
                    SelfRequire(observedPid > 0, $"Concurrent PID-file iteration {iter} read positive PID {observedPid}");
                }

                // 9. Empirical Codex stdio JSON-RPC 2.0 mocks (both PE apphost CreateMockCodexAppServerExe & offline PowerShell CreateCodexRpcMockScript)
                await using (var mockCtx = new TestContext("SELF-CHECK-CODEX", selfExe, repoRoot, TimeSpan.FromSeconds(8)))
                {
                    var (peCodexExe, peTracePath) = mockCtx.CreateMockCodexAppServerExe(
                        "codex-pe-selfcheck",
                        [
                            new MockCodexApprovalItem("item/commandExecution/requestApproval", "item_pe_1", Command: "dotnet --info", Reason: "PE check"),
                            new MockCodexApprovalItem("applyPatchApproval", "call_pe_2", Reason: "Legacy patch check", RequestId: "str-pe-2")
                        ],
                        assistantReply: "PE Codex Mock Reply OK");

                    await VerifyCodexJsonRpcMockRoundTripAsync(
                        peCodexExe,
                        [],
                        decisionForModern: "acceptForSession",
                        decisionForLegacy: "approved_for_session",
                        expectedDeltaSubstring: "PE Codex Mock Reply OK").ConfigureAwait(false);
                    var peTraceJson = await File.ReadAllTextAsync(peTracePath).ConfigureAwait(false);
                    SelfRequire(
                        peTraceJson.Contains("acceptForSession", StringComparison.Ordinal) &&
                        peTraceJson.Contains("approved_for_session", StringComparison.Ordinal),
                        $"PE Codex mock trace recorded decisions: {peTraceJson}");

                    var (psCodexExe, psArgsJson, psReceiptsPath) = mockCtx.CreateCodexRpcMockScript(
                        "codex-ps-selfcheck",
                        scenario: "modern_both",
                        replyText: "PS Codex Mock Reply OK");
                    var psArgs = JsonSerializer.Deserialize<string[]>(psArgsJson) ?? [];
                    await VerifyCodexJsonRpcMockRoundTripAsync(
                        psCodexExe,
                        psArgs,
                        decisionForModern: "accept",
                        decisionForLegacy: "approved",
                        expectedDeltaSubstring: "PS Codex Mock Reply OK").ConfigureAwait(false);
                    var psReceipts = await File.ReadAllLinesAsync(psReceiptsPath).ConfigureAwait(false);
                    SelfRequire(psReceipts.Length == 2, $"PowerShell Codex mock recorded 2 approval receipts, got {psReceipts.Length}");
                    SelfRequire(psReceipts.All(static l => l.Contains("\"accept\"", StringComparison.Ordinal)), "PowerShell Codex mock recorded accept decisions");
                }
            }
            finally
            {
                TestContext.SafeDeleteDirectory(scratchRoot);
            }
        });

        Console.WriteLine(new string('-', 78));
        Console.WriteLine($"Self-Check Summary: {checksPassed} passed, {checksFailed} failed");
        return checksFailed == 0 ? 0 : 1;
    }

    private static async Task VerifyCodexJsonRpcMockRoundTripAsync(
        string executable,
        IReadOnlyList<string> extraArgs,
        string decisionForModern,
        string decisionForLegacy,
        string expectedDeltaSubstring)
    {
        var psi = CliHarness.CreateBaseStartInfo(executable);
        foreach (var arg in extraArgs)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to launch Codex mock '{executable}'.");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            async Task WriteRpcAsync(string rawJson)
            {
                await proc.StandardInput.WriteLineAsync(rawJson.AsMemory(), cts.Token).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);
            }

            await WriteRpcAsync("\uFEFF[diagnostic] non-json banner before initialize {malformed").ConfigureAwait(false);
            await WriteRpcAsync("""{"id":1,"method":"initialize","params":{"clientInfo":{"name":"kittex","title":"Kittex","version":"0.1.0"},"capabilities":{"experimentalApi":true}}}""").ConfigureAwait(false);
            var initReply = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
            SelfRequire(!string.IsNullOrWhiteSpace(initReply) && initReply.Contains("userAgent", StringComparison.Ordinal), $"initialize reply: {initReply}");

            await WriteRpcAsync("""{"method":"initialized"}""").ConfigureAwait(false);

            // Verify string client request IDs and leading UTF-8 BOM tolerance
            await WriteRpcAsync("""{"id":"str-client-model-77","method":"model/list","params":{}}""").ConfigureAwait(false);
            var modelReply = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
            SelfRequire(!string.IsNullOrWhiteSpace(modelReply), "model/list string-ID reply non-empty");
            using (var modelDoc = JsonDocument.Parse(modelReply!))
            {
                SelfRequire(
                    modelDoc.RootElement.TryGetProperty("id", out var mId) &&
                    mId.ValueKind == JsonValueKind.String &&
                    mId.GetString() == "str-client-model-77",
                    $"model/list preserved string ID: {modelReply}");
                SelfRequire(modelReply!.Contains("gpt-5-codex", StringComparison.Ordinal), $"model/list payload: {modelReply}");
            }

            await WriteRpcAsync("\uFEFF{\"id\":\"str-bom-acct-88\",\"method\":\"account/read\",\"params\":{}}").ConfigureAwait(false);
            var acctReply = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
            SelfRequire(!string.IsNullOrWhiteSpace(acctReply), "account/read BOM + string-ID reply non-empty");
            using (var acctDoc = JsonDocument.Parse(acctReply!))
            {
                SelfRequire(
                    acctDoc.RootElement.TryGetProperty("id", out var aId) &&
                    aId.ValueKind == JsonValueKind.String &&
                    aId.GetString() == "str-bom-acct-88",
                    $"account/read preserved BOM + string ID: {acctReply}");
            }

            await WriteRpcAsync("""{"id":2,"method":"thread/start","params":{"model":"gpt-5-codex","cwd":"C:\\Temp"}}""").ConfigureAwait(false);
            var threadReply = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
            SelfRequire(!string.IsNullOrWhiteSpace(threadReply) && threadReply.Contains("thr_mock_1", StringComparison.Ordinal), $"thread/start reply: {threadReply}");

            await WriteRpcAsync("""{"id":3,"method":"turn/start","params":{"threadId":"thr_mock_1","cwd":"C:\\Temp","input":[{"type":"text","text":"hi"}]}}""").ConfigureAwait(false);

            var sawDelta = false;
            var sawCompleted = false;
            var approvalsHandled = 0;

            while (!sawCompleted)
            {
                var line = await proc.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Codex mock closed stdout before turn/completed.");
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var hasMethod = root.TryGetProperty("method", out var mProp) && mProp.ValueKind == JsonValueKind.String;
                var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

                if (hasMethod && hasId)
                {
                    if (approvalsHandled == 0)
                    {
                        await WriteRpcAsync("\uFEFF[diagnostic] malformed noise during approval wait {{{").ConfigureAwait(false);
                    }

                    var methodName = mProp.GetString() ?? string.Empty;
                    var isLegacy = methodName is "execCommandApproval" or "applyPatchApproval";
                    var wireDecision = isLegacy ? decisionForLegacy : decisionForModern;
                    var rawIdJson = idProp.GetRawText();
                    await WriteRpcAsync($"{{\"id\":{rawIdJson},\"result\":{{\"decision\":\"{wireDecision}\"}}}}").ConfigureAwait(false);
                    approvalsHandled++;
                }
                else if (hasMethod)
                {
                    var methodName = mProp.GetString() ?? string.Empty;
                    if (methodName == "item/agentMessage/delta" && line.Contains(expectedDeltaSubstring, StringComparison.Ordinal))
                    {
                        sawDelta = true;
                    }
                    else if (methodName == "turn/completed")
                    {
                        sawCompleted = true;
                    }
                }
            }

            SelfRequire(approvalsHandled == 2, $"Expected 2 server-initiated approval requests, got {approvalsHandled}");
            SelfRequire(sawDelta, $"Expected delta containing '{expectedDeltaSubstring}'");
            SelfRequire(sawCompleted, "Expected turn/completed notification");
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        finally
        {
            if (!proc.HasExited)
            {
                await CliHarness.TryKillProcessTreeAsync(proc).ConfigureAwait(false);
            }
        }
    }

    internal static string GetSelfExecutablePath()
    {
        var baseName = typeof(Program).Assembly.GetName().Name ?? "Kittex.E2E.Checks";
        var candidate = Path.Combine(AppContext.BaseDirectory, baseName + ".exe");
        if (File.Exists(candidate))
        {
            return candidate;
        }

        var procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath) &&
            procPath.EndsWith(baseName + ".exe", StringComparison.OrdinalIgnoreCase) &&
            File.Exists(procPath))
        {
            return procPath;
        }

        throw new FileNotFoundException($"Compiled test runner executable not found at '{candidate}'.");
    }

    private static void SelfRequire(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
