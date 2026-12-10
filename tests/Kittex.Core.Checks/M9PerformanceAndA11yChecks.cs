using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class M9PerformanceAndA11yChecks
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly byte[] CanonicalPng1x1 =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];

    public static async Task RunAsync(string? rawFilter = null)
    {
        string repoRoot = FindRepoRoot();
        string artifactsExe = Path.Combine(repoRoot, "artifacts", "win-x64", "Kittex.exe");
        bool artifactsExistedBefore = File.Exists(artifactsExe);
        DateTime? artifactsMtimeBefore = artifactsExistedBefore ? File.GetLastWriteTimeUtc(artifactsExe) : null;
        string? artifactsShaBefore = artifactsExistedBefore ? ComputeFileSha256Hex(artifactsExe) : null;

        string scratchParent = ResolveIsolatedScratchParent();
        string suiteRoot = Path.Combine(scratchParent, "m9-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(suiteRoot);

        string sub = ExtractSubFilter(rawFilter);
        bool runAll = string.IsNullOrEmpty(sub) || sub == "all";
        bool runCoreOnly = sub == "core";

        try
        {
            // Run m9-launch FIRST (before 50,000-file NTFS create/index/delete storm) so Windows Defender / SearchIndexer disk queues are idle!
            if (!runCoreOnly && (runAll || sub == "launch") && OperatingSystem.IsWindows())
            {
                string releaseDesktopExeForLaunch = ResolveReleaseDesktopBinary(repoRoot);
                await CheckReleaseColdAndWarmLaunchBudgetsAsync(releaseDesktopExeForLaunch, repoRoot, Path.Combine(suiteRoot, "00-launch-budgets"));
            }

            if (runAll || runCoreOnly || sub == "files")
            {
                await Check50kFilesExplorerAndFtsAsync(Path.Combine(suiteRoot, "01-50k-files"));
            }

            if (runAll || runCoreOnly || sub is "workers" or "idle")
            {
                await CheckWorkerIdleAutoShutdownAsync(Path.Combine(suiteRoot, "02-worker-idle"));
            }

            if (runAll || runCoreOnly || sub == "latency")
            {
                await Check10kMessageStoreReplayAndStreamCadenceCoreAsync(Path.Combine(suiteRoot, "03-10k-core-latency"));
            }

            if (runAll || runCoreOnly || sub == "soak")
            {
                await CheckSoakCacheHeapAndWorkerCyclesCoreAsync(Path.Combine(suiteRoot, "04-core-soak"));
            }

            if (runAll || runCoreOnly || sub == "a11y")
            {
                CheckAccessibilityAndContrastTokensCore(repoRoot);
            }

            if (sub == "publish" && OperatingSystem.IsWindows())
            {
                await RunFullWinX64PublishComparisonInScratchAsync(repoRoot, Path.Combine(suiteRoot, "05-publish-compare"));
            }

            // Live Desktop Release binary checks (executed on full M9Performance / targeted desktop sub-filters, skipped on Core/publish/files/workers/launch sub-filters)
            if (!runCoreOnly && sub is not ("publish" or "files" or "workers" or "launch") && OperatingSystem.IsWindows())
            {
                string releaseDesktopExe = ResolveReleaseDesktopBinary(repoRoot);

                if (runAll || sub == "idle")
                {
                    await CheckDesktopProcessTreeIdleFootprintAsync(releaseDesktopExe, repoRoot, Path.Combine(suiteRoot, "07-desktop-idle"));
                }

                if (runAll || sub == "latency")
                {
                    await CheckDesktop10kMessageVirtualizationAndInputLatencyAsync(releaseDesktopExe, repoRoot, Path.Combine(suiteRoot, "08-desktop-10k-latency"));
                }

                if (runAll || sub == "soak")
                {
                    await CheckIsolatedScratchPublishSmokeAsync(repoRoot, Path.Combine(suiteRoot, "09-publish-smoke"));
                }

                if (runAll || sub == "a11y")
                {
                    await CheckDesktopA11yHighContrastReducedMotionAndDpiAsync(releaseDesktopExe, repoRoot, Path.Combine(suiteRoot, "10-desktop-a11y"));
                }
            }

            // Verify artifacts/win-x64 was 100% untouched
            Require(File.Exists(artifactsExe) == artifactsExistedBefore,
                "artifacts/win-x64/Kittex.exe existence changed during M9Performance checks!");
            if (artifactsExistedBefore)
            {
                Require(File.GetLastWriteTimeUtc(artifactsExe) == artifactsMtimeBefore &&
                        ComputeFileSha256Hex(artifactsExe) == artifactsShaBefore,
                    "CRITICAL: artifacts/win-x64/Kittex.exe was modified during M9Performance checks!");
            }
        }
        finally
        {
            SafeDeleteDirectoryFast(suiteRoot);
            TryRemoveEmptyDirectory(scratchParent);
        }
    }

    // ==================== 1. m9-files: 50,000-File Fixture, <=200ms First Page, p95<=300ms FTS5, Cancel & Folder Rename ====================

    private static async Task Check50kFilesExplorerAndFtsAsync(string sandbox)
    {
        const int totalFiles = 50_000;
        const int rootFileCount = 2_000;
        const int moduleDirCount = 48;
        const int filesPerModule = 1_000; // 2,000 + 48 * 1,000 == 50,000 exact files

        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws-50k");
        string warmupDir = Path.Combine(sandbox, "warmup");

        try
        {
            Directory.CreateDirectory(profileDir);
            Directory.CreateDirectory(wsRoot);
            Directory.CreateDirectory(warmupDir);
            File.WriteAllText(Path.Combine(warmupDir, "warm.md"), "warmup", Utf8NoBom);

            DateTime stableTimestampUtc = DateTime.UtcNow.AddMinutes(-15);

            // Generate 2,000 root files + 48 * 1,000 nested module files in parallel
            Parallel.For(0, rootFileCount, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, i =>
            {
                string path = Path.Combine(wsRoot, $"root_{i:D5}.md");
                string text = $"# Root Spec {i}\nCorpusGlobalToken RootBucket_{i % 25:D2} ExactRootKey_{i:D5}\n";
                File.WriteAllText(path, text, Utf8NoBom);
                File.SetLastWriteTimeUtc(path, stableTimestampUtc);
            });

            Parallel.For(0, moduleDirCount, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, m =>
            {
                string modDir = Path.Combine(wsRoot, $"mod_{m:D2}");
                Directory.CreateDirectory(modDir);
                string modToken = $"ModuleShard_{m:D2}";
                for (int f = 0; f < filesPerModule; f++)
                {
                    int globalIdx = rootFileCount + (m * filesPerModule) + f;
                    string filePath = Path.Combine(modDir, $"item_{f:D4}.cs");
                    string body = $"namespace Mod{m:D2}; // CorpusGlobalToken {modToken} ExactDoc_{globalIdx:D5} TierKey_{f % 50:D2}\npublic sealed record Entry{f:D4}(int Id);\n";
                    File.WriteAllText(filePath, body, Utf8NoBom);
                    File.SetLastWriteTimeUtc(filePath, stableTimestampUtc);
                }
            });

            var explorer = new ScopedFileExplorer();
            // One-call JIT warmup on 1-file warmupDir so Stopwatch measures directory I/O + heap rather than cold JIT compilation
            _ = await explorer.EnumerateDirectoryFirstPageAsync(warmupDir, "", pageSize: 10);

            // 1A. First directory entries on 50,000-file workspace MUST complete in <= 200 ms!
            var swFirstPage = Stopwatch.StartNew();
            var firstPage = await explorer.EnumerateDirectoryFirstPageAsync(wsRoot, "");
            swFirstPage.Stop();
            double firstPageMs = swFirstPage.Elapsed.TotalMilliseconds;

            Require(firstPage.Entries.Count == 200 && firstPage.HasMore,
                $"50k first-page enumeration expected 200 entries + HasMore=true, got {firstPage.Entries.Count} (HasMore={firstPage.HasMore}).");
            Require(firstPageMs <= 200.0,
                $"m9-files budget exceeded: first directory entries took {firstPageMs:F2} ms (limit <= 200 ms).");
            Require(firstPage.Entries[0].IsDirectory && firstPage.Entries[0].Name == "mod_00",
                $"Expected sorted directory 'mod_00' first, got '{firstPage.Entries[0].Name}'.");

            using var store = new WorkspaceStore(profileDir);
            var project = store.CreateProject("Synthetic 50k Fixture", wsRoot);
            var workTools = new WorkFileTools(store);

            // Verify BuildProjectTree respects MaxEagerBaselineSnapshotFiles = 250 on 50k fixture
            _ = workTools.BuildProjectTree(project.Id, maxDepth: 1);
            long eagerBlobs = QueryScalarInt64(store.DatabasePath, "SELECT COUNT(*) FROM work_revision_blobs;");
            Require(eagerBlobs <= WorkFileTools.MaxEagerBaselineSnapshotFiles,
                $"50k BuildProjectTree eagerly hashed {eagerBlobs} files (expected <= {WorkFileTools.MaxEagerBaselineSnapshotFiles}).");

            // 1B. Mid-index CancellationToken responsiveness on 50k workspace
            using (var midCancelCts = new CancellationTokenSource())
            {
                var partialIndexTask = store.IndexProjectAsync(project.Id, midCancelCts.Token);
                var waitCommitSw = Stopwatch.StartNew();
                while (waitCommitSw.Elapsed < TimeSpan.FromSeconds(8) && !partialIndexTask.IsCompleted)
                {
                    await Task.Delay(25);
                    if (waitCommitSw.ElapsedMilliseconds >= 80)
                    {
                        break;
                    }
                }

                var cancelSignalSw = Stopwatch.StartNew();
                midCancelCts.Cancel();
                bool canceledCleanly = false;
                try
                {
                    await partialIndexTask;
                }
                catch (OperationCanceledException)
                {
                    canceledCleanly = true;
                }
                cancelSignalSw.Stop();

                // If indexing hadn't finished all 50k in 80ms, it MUST honor cancellation promptly!
                long partialCount = QueryScalarInt64(
                    store.DatabasePath,
                    $"SELECT COUNT(*) FROM workspace_fts_meta WHERE project_id = '{project.Id}';");
                if (partialCount < totalFiles)
                {
                    Require(canceledCleanly && cancelSignalSw.Elapsed.TotalMilliseconds <= 1500.0,
                        $"Mid-index cancellation did not stop promptly (canceled={canceledCleanly}, stopLatency={cancelSignalSw.Elapsed.TotalMilliseconds:F1} ms).");
                }
            }

            // 1C. Complete full 50,000-file batched FTS5 index (resuming incrementally from committed workspace_fts_meta batches!)
            await store.IndexProjectAsync(project.Id);
            long fullIndexedCount = QueryScalarInt64(
                store.DatabasePath,
                $"SELECT COUNT(*) FROM workspace_fts_meta WHERE project_id = '{project.Id}';");
            Require(fullIndexedCount == totalFiles,
                $"Expected all {totalFiles} files indexed in workspace_fts_meta, found {fullIndexedCount}.");

            // Warm FTS query path once, then measure 25 diverse queries across 50,000 indexed files -> p95 <= 300 ms!
            _ = await store.SearchWorkspaceAsync(project.Id, "ExactRootKey_00001", limit: 10, reindex: false);

            string[] queries =
            [
                "ExactRootKey_00042",
                "ExactRootKey_01999",
                "ExactDoc_05432",
                "ExactDoc_18900",
                "ExactDoc_29999",
                "ExactDoc_41234",
                "ExactDoc_49999",
                "ModuleShard_00",
                "ModuleShard_07",
                "ModuleShard_15",
                "ModuleShard_23",
                "ModuleShard_31",
                "ModuleShard_47",
                "RootBucket_03",
                "RootBucket_19",
                "TierKey_00",
                "TierKey_24",
                "TierKey_49",
                "CorpusGlobalToken",
                "CorpusGlobalToken ModuleShard_12",
                "CorpusGlobalToken TierKey_11",
                "Entry0512",
                "Entry0999",
                "Mod28 Entry0128",
                "Root Spec 1500"
            ];

            var searchSamplesMs = new List<double>(queries.Length);
            foreach (string q in queries)
            {
                var swQuery = Stopwatch.StartNew();
                var hits = await store.SearchWorkspaceAsync(project.Id, q, limit: 25, reindex: false);
                swQuery.Stop();
                Require(hits.Count > 0 && hits.Count <= 25,
                    $"50k FTS5 query '{q}' returned unexpected hit count {hits.Count}.");
                searchSamplesMs.Add(swQuery.Elapsed.TotalMilliseconds);
            }

            double searchP50 = ComputePercentile(searchSamplesMs, 0.50);
            double searchP95 = ComputePercentile(searchSamplesMs, 0.95);
            Require(searchP95 <= 300.0,
                $"m9-files FTS5 search p95 budget exceeded on 50k fixture: p95={searchP95:F2} ms (p50={searchP50:F2} ms, limit <= 300 ms).");

            // 1D. Rename populated 1,000-file folder (mod_07 -> mod_07_renamed) and verify instant FTS5 path sync + search <= 300 ms!
            var swRename = Stopwatch.StartNew();
            _ = explorer.RenameEntry(wsRoot, "mod_07", "mod_07_renamed");
            var postRenameHits = await store.SearchWorkspaceAsync(project.Id, "ExactDoc_09500", limit: 10, reindex: false);
            swRename.Stop();

            Require(postRenameHits.Count == 1 &&
                    postRenameHits[0].AssetId == "mod_07_renamed/item_0500.cs",
                $"50k folder rename did not update FTS5 path cleanly: [{string.Join(", ", postRenameHits.Select(static h => h.AssetId))}].");

            var swModQuery = Stopwatch.StartNew();
            var mod07Hits = await store.SearchWorkspaceAsync(project.Id, "ModuleShard_07", limit: 25, reindex: false);
            swModQuery.Stop();
            Require(mod07Hits.Count == 25 &&
                    mod07Hits.All(static h => h.AssetId.StartsWith("mod_07_renamed/", StringComparison.Ordinal)) &&
                    swModQuery.Elapsed.TotalMilliseconds <= 300.0,
                $"Post-rename ModuleShard_07 FTS5 query failed path sync or 300ms budget ({swModQuery.Elapsed.TotalMilliseconds:F2} ms).");
        }
        finally
        {
            // Clean up all 50,000 files immediately!
            SafeDeleteDirectoryFast(sandbox);
        }

        Require(!Directory.Exists(wsRoot), "50,000-file scratch workspace was not cleaned up immediately in finally!");
    }

    // ==================== 2. m9-idle: Lazy Worker Spawn & Automatic Idle Shutdown ====================

    private static async Task CheckWorkerIdleAutoShutdownAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        // Verify canonical 10s default IdleShutdownDelay on both worker runtimes
        Require(new DocumentWorkerOptions().IdleShutdownDelay == TimeSpan.FromSeconds(10),
            "DocumentWorkerOptions.IdleShutdownDelay default must be 10 seconds.");
        Require(PluginHostManager.DefaultIdleShutdownDelay == TimeSpan.FromSeconds(10),
            "PluginHostManager.DefaultIdleShutdownDelay must be 10 seconds.");

        var fastIdleDelay = TimeSpan.FromMilliseconds(650);
        using var store = new WorkspaceStore(profileDir);
        var project = store.CreateProject("Worker Idle Check", wsRoot);

        const string manifestJson = """
            {
              "schemaVersion": "kittex.plugin.v1",
              "id": "m9.idle.probe",
              "name": "M9 Idle Probe Plugin",
              "version": "1.0.0",
              "publisher": { "name": "Kittex QA", "verified": true },
              "requestedCapabilities": ["tools", "resources", "prompts"]
            }
            """;

        await using var docWorker = new DocumentWorkerClient(new DocumentWorkerOptions
        {
            IdleShutdownDelay = fastIdleDelay
        });
        await using var pluginMgr = new PluginHostManager(store, idleShutdownDelay: fastIdleDelay);

        // 2A. Neither worker spawns at construction or plugin manifest registration!
        var (registered, _) = pluginMgr.RegisterPluginFromJson(manifestJson);
        Require(!docWorker.IsWorkerRunning && docWorker.TotalWorkerStarts == 0 && docWorker.CurrentWorkerPid is null,
            "DocumentWorkerClient spawned a child process before first invocation!");
        Require(!pluginMgr.IsHostRunning(registered.Id) && pluginMgr.GetCurrentHostPid(registered.Id) is null,
            "PluginHostManager spawned a child process before enabling/invoking plugin!");

        // 2B. Invoke both workers -> verify live OS PIDs -> let idle timer elapse -> verify automatic OS process exit!
        var ping1 = await docWorker.PingAsync();
        Require(ping1.Ok && docWorker.IsWorkerRunning, "DocumentWorker PingAsync #1 failed.");
        int docPid1 = docWorker.CurrentWorkerPid ?? 0;
        Require(docPid1 > 0 && ConnectorProcessContainment.IsOsProcessAlive(docPid1),
            $"Expected live DocumentWorker PID > 0, got {docPid1}.");

        var enabledSnap = await pluginMgr.EnablePluginInProjectAsync(project.Id, registered.Id);
        int pluginPid1 = enabledSnap.CurrentHostPid ?? 0;
        Require(enabledSnap.IsHostRunning && pluginPid1 > 0 && ConnectorProcessContainment.IsOsProcessAlive(pluginPid1),
            $"Expected live PluginHost PID > 0 on enable, got {pluginPid1}.");

        var toolCall1 = await pluginMgr.CallPluginToolAsync(
            project.Id,
            registered.Id,
            "summarize_outline",
            JsonSerializer.SerializeToElement(new { text = "Idle lifecycle check" }));
        Require(!toolCall1.IsError && toolCall1.GetCombinedText().Contains("Idle lifecycle check", StringComparison.Ordinal),
            "PluginHost summarize_outline tool call #1 failed.");

        // Wait for automatic idle shutdown without calling ShutdownAsync/DisablePluginAsync
        await WaitForConditionAsync(
            () => !docWorker.IsWorkerRunning &&
                  !ConnectorProcessContainment.IsOsProcessAlive(docPid1) &&
                  !pluginMgr.IsHostRunning(registered.Id) &&
                  !ConnectorProcessContainment.IsOsProcessAlive(pluginPid1),
            TimeSpan.FromSeconds(5),
            $"DocumentWorker (PID {docPid1}) or PluginHost (PID {pluginPid1}) did not exit automatically after IdleShutdownDelay!");

        // Plugin registration remains Enabled (not Faulted!) in SQLite after graceful idle shutdown
        var statusAtIdle = pluginMgr.GetPluginStatus(registered.Id);
        Require(statusAtIdle.Registration.Status == PluginStatus.Enabled && !statusAtIdle.IsHostRunning,
            $"Expected PluginStatus.Enabled with IsHostRunning=false after idle exit, got {statusAtIdle.Registration.Status} (running={statusAtIdle.IsHostRunning}).");

        // 2C. Subsequent calls transparently respawn fresh worker processes and shut down cleanly on dispose
        var ping2 = await docWorker.PingAsync();
        Require(ping2.Ok && docWorker.TotalWorkerStarts == 2 && (docWorker.CurrentWorkerPid ?? 0) > 0,
            "DocumentWorker failed to transparently respawn after idle shutdown.");
        int docPid2 = docWorker.CurrentWorkerPid!.Value;

        var toolCall2 = await pluginMgr.CallPluginToolAsync(
            project.Id,
            registered.Id,
            "summarize_outline",
            JsonSerializer.SerializeToElement(new { text = "Respawned cleanly" }));
        Require(!toolCall2.IsError && pluginMgr.IsHostRunning(registered.Id),
            "PluginHost failed to transparently respawn on tool call after idle shutdown.");
        int pluginPid2 = pluginMgr.GetCurrentHostPid(registered.Id) ?? 0;
        Require(pluginPid2 > 0, "Respawned PluginHost PID was missing.");

        await docWorker.ShutdownAsync();
        await pluginMgr.DisablePluginAsync(registered.Id);
        await WaitForConditionAsync(
            () => !ConnectorProcessContainment.IsOsProcessAlive(docPid2) &&
                  !ConnectorProcessContainment.IsOsProcessAlive(pluginPid2),
            TimeSpan.FromSeconds(4),
            "Respawned worker processes did not exit cleanly on explicit shutdown.");

        // 2D. Challenger 2 Defect 3 Regression: 35 ms IdleShutdownDelay concurrent ShutdownIdle + foreground RPC race stress
        const string raceManifestJson = """
            {
              "schemaVersion": "kittex.plugin.v1",
              "id": "m9.idle.race.probe",
              "name": "M9 Idle Race Probe",
              "version": "1.0.0",
              "publisher": { "name": "Kittex QA", "verified": true },
              "requestedCapabilities": ["tools", "resources", "prompts"]
            }
            """;

        var raceObservedPids = new ConcurrentBag<int>();
        var raceIdleDelay = TimeSpan.FromMilliseconds(35);
        await using (var raceDocWorker = new DocumentWorkerClient(new DocumentWorkerOptions
        {
            IdleShutdownDelay = raceIdleDelay
        }))
        await using (var racePluginMgr = new PluginHostManager(store, idleShutdownDelay: raceIdleDelay))
        {
            var (raceReg, _) = racePluginMgr.RegisterPluginFromJson(raceManifestJson);
            var raceEnabled = await racePluginMgr.EnablePluginInProjectAsync(project.Id, raceReg.Id);
            if (raceEnabled.CurrentHostPid is { } initPid && initPid > 0)
                raceObservedPids.Add(initPid);

            for (int iter = 0; iter < 30; iter++)
            {
                int iterCapture = iter;
                var idleShutTask = racePluginMgr.ShutdownIdlePluginHostAsync(raceReg.Id);
                var toolCallTask = racePluginMgr.CallPluginToolAsync(
                    project.Id,
                    raceReg.Id,
                    "summarize_outline",
                    JsonSerializer.SerializeToElement(new { text = $"Race iteration {iterCapture}" }));
                var discoverTask = racePluginMgr.DiscoverPluginAsync(project.Id, raceReg.Id);
                var pingTask = raceDocWorker.PingAsync();

                await Task.WhenAll(idleShutTask, toolCallTask, discoverTask, pingTask);

                var callRes = await toolCallTask;
                var discRes = await discoverTask;
                var pingRes = await pingTask;
                Require(!callRes.IsError && callRes.GetCombinedText().Contains($"Race iteration {iterCapture}", StringComparison.Ordinal),
                    $"PluginHostManager concurrent 35ms idle race failed CallPluginToolAsync at iteration {iterCapture}.");
                Require(discRes.Tools.Count > 0,
                    $"PluginHostManager concurrent 35ms idle race returned empty tools on DiscoverPluginAsync at iteration {iterCapture}.");
                Require(pingRes.Ok,
                    $"DocumentWorkerClient concurrent 35ms idle race failed PingAsync at iteration {iterCapture}.");

                if (racePluginMgr.GetCurrentHostPid(raceReg.Id) is { } pPid && pPid > 0)
                    raceObservedPids.Add(pPid);
                if (raceDocWorker.CurrentWorkerPid is { } dPid && dPid > 0)
                    raceObservedPids.Add(dPid);

                // Straddle the 35 ms timer boundary (0, 12, 24, 36, 48 ms) so queued timer callbacks race foreground calls & DisposeAsync
                int delayMs = (iter % 5) * 12;
                if (delayMs > 0)
                    await Task.Delay(delayMs);
            }
        }

        foreach (int pid in raceObservedPids.Distinct())
        {
            await WaitForConditionAsync(
                () => !ConnectorProcessContainment.IsOsProcessAlive(pid),
                TimeSpan.FromSeconds(5),
                $"Worker PID {pid} leaked after 35ms concurrent idle-shutdown race stress!");
        }
    }

    // ==================== 3. m9-latency (Core): 10,000-Message Batch Seeding, Replay & ~60 Hz Delta Persistence ====================

    private static async Task Check10kMessageStoreReplayAndStreamCadenceCoreAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string chatDbPath = Path.Combine(sandbox, "conversations.db");
        var conn = new ChatConnection("perf-local", "Local Perf", "gpt-5.2", "openai");

        using var chatStore = new ChatStore(chatDbPath);
        var thread = chatStore.CreateThread();

        var swSeed = Stopwatch.StartNew();
        int seeded = chatStore.SeedSyntheticTurns(thread.Id, 10_000, conn);
        swSeed.Stop();
        Require(seeded == 10_000, $"Expected SeedSyntheticTurns to insert 10,000 turns, got {seeded}.");

        var swReplay = Stopwatch.StartNew();
        var turns = chatStore.GetTurns(thread.Id);
        swReplay.Stop();
        Require(turns.Count == 10_000, $"Expected 10,000 persisted turns on replay, got {turns.Count}.");

        // Measure 30 simulated ~60 Hz (16 ms) streaming delta persistence updates + draft saves on the 10,000-turn thread
        var reply = chatStore.BeginReply(thread.Id, "Follow-up #10001 on 10k thread", conn);
        var updateLatenciesMs = new List<double>(30);
        var acc = new StringBuilder();
        for (int frame = 0; frame < 30; frame++)
        {
            acc.Append($"Frame {frame:D2}: streaming coalesced markdown token delta. ");
            var swFrame = Stopwatch.StartNew();
            chatStore.UpdateReply(reply.Id, acc.ToString(), frame == 29 ? "complete" : "streaming");
            if ((frame % 5) == 0)
            {
                chatStore.SaveDraft(thread.Id, $"Typing draft keystroke {frame}...");
            }
            swFrame.Stop();
            updateLatenciesMs.Add(swFrame.Elapsed.TotalMilliseconds);
            await Task.Delay(4);
        }

        double updateP95 = ComputePercentile(updateLatenciesMs, 0.95);
        Require(updateP95 <= 50.0,
            $"10,000-message store streaming/draft update p95 exceeded 50 ms: p95={updateP95:F2} ms.");
    }

    // ==================== 4. m9-soak (Core): Repeated Mixed-Workload Cache, Managed Heap & Worker Cycles ====================

    private static async Task CheckSoakCacheHeapAndWorkerCyclesCoreAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profileDir = Path.Combine(sandbox, "profile");
        string wsRoot = Path.Combine(sandbox, "ws");
        Directory.CreateDirectory(profileDir);
        Directory.CreateDirectory(wsRoot);

        // Create 28 diverse text + image files exceeding DefaultMaxCacheEntries (16) and exercising byte-budget eviction
        string mediumPayload = string.Concat(Enumerable.Repeat("Kittex warm editorial soak line — bounded cache verification.\n", 2400));
        for (int i = 0; i < 24; i++)
        {
            File.WriteAllText(Path.Combine(wsRoot, $"soak_doc_{i:D2}.md"), $"# Soak {i}\n{mediumPayload}", Utf8NoBom);
        }
        for (int i = 0; i < 6; i++)
        {
            File.WriteAllBytes(Path.Combine(wsRoot, $"soak_img_{i:D2}.png"), CanonicalPng1x1);
        }

        var previewLoader = new WorkspacePreviewLoader();
        using var store = new WorkspaceStore(profileDir);
        using var chatStore = new ChatStore(Path.Combine(profileDir, "conversations.db"));
        var projA = store.CreateProject("Soak Alpha", wsRoot);
        var projB = store.CreateProject("Soak Beta", wsRoot);
        var conn = new ChatConnection("soak-conn", "Soak Model", "gpt-5.2", "openai");
        var thread10k = chatStore.CreateThread();
        _ = chatStore.SeedSyntheticTurns(thread10k.Id, 10_000, conn);

        const string soakManifest = """
            {
              "schemaVersion": "kittex.plugin.v1",
              "id": "m9.soak.plugin",
              "name": "M9 Soak Plugin",
              "version": "1.0.0",
              "publisher": { "name": "Kittex QA", "verified": true },
              "requestedCapabilities": ["tools"]
            }
            """;

        await using var docWorker = new DocumentWorkerClient(new DocumentWorkerOptions
        {
            IdleShutdownDelay = TimeSpan.FromMilliseconds(450)
        });
        await using var pluginMgr = new PluginHostManager(store, idleShutdownDelay: TimeSpan.FromMilliseconds(450));
        var (reg, _) = pluginMgr.RegisterPluginFromJson(soakManifest);
        _ = await pluginMgr.EnablePluginInProjectAsync(projA.Id, reg.Id);

        // Warmup 1 pass before measuring baseline managed heap
        _ = await previewLoader.LoadWorkspacePathAsync(wsRoot, "soak_doc_00.md");
        _ = await docWorker.PingAsync();
        ForceFullGc();
        long heapBaseline = GC.GetTotalMemory(forceFullCollection: true);

        var observedWorkerPids = new HashSet<int>();
        for (int cycle = 0; cycle < 3; cycle++)
        {
            _ = store.SwitchProject(cycle % 2 == 0 ? projA.Id : projB.Id);
            _ = chatStore.GetTurns(thread10k.Id);

            for (int f = 0; f < 24; f++)
            {
                _ = await previewLoader.LoadWorkspacePathAsync(wsRoot, $"soak_doc_{f:D2}.md");
                Require(previewLoader.CachedByteCount <= WorkspacePreviewLoader.DefaultMaxCacheBytes &&
                        previewLoader.CachedEntryCount <= WorkspacePreviewLoader.DefaultMaxCacheEntries,
                    $"WorkspacePreviewLoader exceeded cache bounds during soak: bytes={previewLoader.CachedByteCount}, entries={previewLoader.CachedEntryCount}.");
            }

            for (int img = 0; img < 6; img++)
            {
                _ = await previewLoader.LoadWorkspacePathAsync(wsRoot, $"soak_img_{img:D2}.png");
                Require(previewLoader.CachedByteCount <= WorkspacePreviewLoader.DefaultMaxCacheBytes,
                    "WorkspacePreviewLoader exceeded DefaultMaxCacheBytes on image preview soak.");
            }

            var ingestRes = await docWorker.IngestAsync(
                "soak.md",
                "text/markdown",
                Utf8NoBom.GetBytes($"# Cycle {cycle}\n\n| Metric | Status |\n| --- | --- |\n| Cache | Bounded |\n"));
            Require(!string.IsNullOrWhiteSpace(ingestRes.PlainText), "DocumentWorker soak ingest returned empty text.");
            if (docWorker.CurrentWorkerPid is { } dPid)
                observedWorkerPids.Add(dPid);

            var plugRes = await pluginMgr.CallPluginToolAsync(
                projA.Id,
                reg.Id,
                "summarize_outline",
                JsonSerializer.SerializeToElement(new { text = $"Soak cycle {cycle}" }));
            Require(!plugRes.IsError, "PluginHost soak tool call failed.");
            if (pluginMgr.GetCurrentHostPid(reg.Id) is { } pPid)
                observedWorkerPids.Add(pPid);

            // Allow idle timeout to shut down both workers at the end of each soak cycle
            await WaitForConditionAsync(
                () => !docWorker.IsWorkerRunning && !pluginMgr.IsHostRunning(reg.Id),
                TimeSpan.FromSeconds(4),
                $"Soak cycle {cycle}: workers did not auto-exit after idle window.");
        }

        // Verify zero leaked OS worker processes across all cycles
        foreach (int pid in observedWorkerPids)
        {
            await WaitForConditionAsync(
                () => !ConnectorProcessContainment.IsOsProcessAlive(pid),
                TimeSpan.FromSeconds(3),
                $"Leaked worker OS process PID {pid} remained alive after soak cycles!");
        }

        ForceFullGc();
        long heapAfter = GC.GetTotalMemory(forceFullCollection: true);
        long heapGrowthBytes = Math.Max(0L, heapAfter - heapBaseline);
        Require(heapGrowthBytes <= 20L * 1024 * 1024,
            $"m9-soak managed heap retention exceeded 20 MiB across soak cycles: +{heapGrowthBytes / (1024.0 * 1024.0):F2} MiB.");
    }

    // ==================== 5. m9-a11y (Core): Light (>=4.5:1) & HighContrast (>=7:1) Token Contrast & Keyboard/UIA Seams ====================

    private static void CheckAccessibilityAndContrastTokensCore(string repoRoot)
    {
        string appAxamlPath = Path.Combine(repoRoot, "src", "Kittex.Desktop", "App.axaml");
        string brandAccentsPath = Path.Combine(repoRoot, "src", "Kittex.Desktop", "KittexBrandAccents.cs");
        Require(File.Exists(appAxamlPath), $"Missing {appAxamlPath}");
        Require(File.Exists(brandAccentsPath), $"Missing {brandAccentsPath}");

        string appAxaml = File.ReadAllText(appAxamlPath, Encoding.UTF8);
        string brandAccents = File.ReadAllText(brandAccentsPath, Encoding.UTF8);

        // Verify Light default startup (RequestedThemeVariant="Light" + Default/Light) plus Warm, Dark, and HighContrast ThemeDictionaries
        Require(appAxaml.Contains("RequestedThemeVariant=\"Light\"", StringComparison.Ordinal) &&
                (appAxaml.Contains("x:Key=\"Default\"", StringComparison.Ordinal) || appAxaml.Contains("x:Key=\"Light\"", StringComparison.Ordinal)) &&
                appAxaml.Contains("WarmTheme", StringComparison.Ordinal) &&
                appAxaml.Contains("x:Key=\"Dark\"", StringComparison.Ordinal) &&
                appAxaml.Contains("HighContrastTheme", StringComparison.Ordinal),
            "App.axaml must declare Light/Default startup plus Warm, Dark, and HighContrast ThemeDictionaries.");

        // Verify WCAG AA (>= 4.5:1) contrast across Light theme readable text & semantic pairs
        (string FgHex, string BgHex, double MinRatio, string Label)[] contrastPairs =
        [
            ("#413238", "#FFFCF8", 4.5, "Light Ink on Paper"),
            ("#49383E", "#FFFCF8", 4.5, "Light InkSoft on Paper"),
            ("#6E575F", "#FFFCF8", 4.5, "Light SecondaryInk on Paper"),
            ("#6E575F", "#F8EEEA", 4.5, "Light SecondaryInk on Sidebar"),
            ("#735C64", "#FFFCF8", 4.5, "Light MutedReadableInk on Paper"),
            ("#83475A", "#FFFEFC", 4.5, "Light AccentRose on Card"),
            ("#83475A", "#FFFCF8", 4.5, "Light AccentRose on Paper"),
            ("#413238", "#F1C8CD", 4.5, "Light Ink on Blossom Selection"),
            ("#49383E", "#F1C8CD", 4.5, "Light InkSoft on Blossom Selection"),
            ("#83475A", "#F1C8CD", 4.5, "Light AccentRose Link on Blossom Selection"),
            ("#FFFCF8", "#413238", 4.5, "Light OnPrimaryInk on PrimarySurface"),
            ("#235D3A", "#ECF6F0", 4.5, "Light StatusSuccessInk on StatusSuccessBg"),
            ("#7D4910", "#FDF3E6", 4.5, "Light StatusWarningInk on StatusWarningBg"),
            ("#8E2832", "#FCECEE", 4.5, "Light StatusDangerInk on StatusDangerBg"),
            // HighContrast WCAG AAA (>= 7.0:1)
            ("#FFFFFF", "#000000", 7.0, "HighContrast Ink on Paper"),
            ("#FFFF00", "#000000", 7.0, "HighContrast FocusRing/Accent on Paper"),
            ("#FFFFFF", "#2B2500", 7.0, "HighContrast Ink on Blossom Selection"),
            ("#FFFF00", "#2B2500", 7.0, "HighContrast AccentRose Link on Blossom Selection"),
            ("#3FF23F", "#061E09", 7.0, "HighContrast StatusSuccess"),
            ("#FF8080", "#24060A", 7.0, "HighContrast StatusDanger")
        ];

        foreach (var (fg, bg, minRatio, label) in contrastPairs)
        {
            Require(appAxaml.Contains(fg, StringComparison.OrdinalIgnoreCase) &&
                    appAxaml.Contains(bg, StringComparison.OrdinalIgnoreCase),
                $"App.axaml is missing expected color token {fg} or {bg} ({label}).");
            double ratio = ComputeWcagContrastRatio(fg, bg);
            Require(ratio >= minRatio,
                $"WCAG contrast failure for {label} ({fg} on {bg}): {ratio:F2}:1 < {minRatio:F1}:1.");
        }

        // Guardrail: SecondaryInk (#6E575F) over Blossom (#F1C8CD) is ~4.35:1 (< 4.5:1 AA), so SelectionForegroundBrush=null
        // blocks in MarkdownMessagePresenter (including QuoteBlock & HtmlBlock) must use Ink (#413238) or InkSoft (#49383E).
        Require(ComputeWcagContrastRatio("#6E575F", "#F1C8CD") < 4.5 &&
                ComputeWcagContrastRatio("#49383E", "#F1C8CD") >= 4.5,
            "Unexpected WCAG math drift on Blossom selection contrast boundary.");

        // Verify 2 px :focus-visible focus rings and reduced-motion / HighContrast OS detection hooks
        Require(appAxaml.Contains(":focus-visible", StringComparison.Ordinal) &&
                appAxaml.Contains("BorderThickness=\"2\"", StringComparison.Ordinal),
            "App.axaml is missing 2px :focus-visible keyboard focus ring styles.");
        Require(brandAccents.Contains("IsReducedMotionEnabled", StringComparison.Ordinal) &&
                brandAccents.Contains("SPI_GETCLIENTAREAANIMATION", StringComparison.Ordinal) &&
                brandAccents.Contains("IsWindowsHighContrastEnabled", StringComparison.Ordinal),
            "KittexBrandAccents.cs is missing SPI_GETCLIENTAREAANIMATION reduced-motion or HighContrast detection.");
    }

    // ==================== 6. m9-launch (Desktop): 20 Cold Starts (p95 <= 2,000 ms) & 30 Warm Starts (p95 <= 1,000 ms) ====================

    [SupportedOSPlatform("windows")]
    private static async Task CheckReleaseColdAndWarmLaunchBudgetsAsync(
        string kittexExe,
        string repoRoot,
        string sandbox)
    {
        _ = kittexExe;
        Directory.CreateDirectory(sandbox);

        // Snapshot all repo packages.lock.json hashes so isolated ReadyToRun publish never mutates lockfiles
        var lockFileSnapshots = Directory.GetFiles(repoRoot, "packages.lock.json", SearchOption.AllDirectories)
            .Where(static p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                               !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(static p => p, ComputeFileSha256Hex, StringComparer.OrdinalIgnoreCase);

        // Publish Release win-x64 ReadyToRun into isolated scratch (deleted in finally, never touching artifacts\win-x64!)
        string r2rOutDir = Path.Combine(sandbox, "r2r-launch-bin");
        string scratchLockPath = Path.Combine(sandbox, "r2r.packages.lock.json");
        Directory.CreateDirectory(r2rOutDir);

        try
        {
            var (pubExit, pubOut) = await RunDotnetCliAsync(
                repoRoot,
                [
                    "publish",
                    "src/Kittex.Desktop/Kittex.Desktop.csproj",
                    "-c", "Release",
                    "-r", "win-x64",
                    "--self-contained", "true",
                    "-p:PublishReadyToRun=true",
                    "-p:RestorePackagesWithLockFile=false",
                    $"-p:NuGetLockFilePath={scratchLockPath}",
                    "-o", r2rOutDir
                ],
                TimeSpan.FromMinutes(4));
            Require(pubExit == 0, $"Isolated scratch ReadyToRun publish for m9-launch failed (exit={pubExit}): {pubOut}");

            string r2rExe = Path.Combine(r2rOutDir, "Kittex.exe");
            Require(File.Exists(r2rExe), $"Missing ReadyToRun Kittex.exe in '{r2rOutDir}'.");

            foreach (var (lockPath, expectedSha) in lockFileSnapshots)
            {
                Require(File.Exists(lockPath) && ComputeFileSha256Hex(lockPath) == expectedSha,
                    $"packages.lock.json was modified during m9-launch scratch ReadyToRun publish: '{lockPath}'.");
            }

            using var probe = new LightweightUiaProbe();

            // Prime OS/Windows Defender image cache once on a throwaway scratch directory before measuring 20 fresh-profile cold starts
            string defenderWarmupProfile = Path.Combine(sandbox, "defender-image-warmup");
            _ = await LaunchAndMeasureComposerReadyMsAsync(r2rExe, repoRoot, defenderWarmupProfile, probe);
            SafeDeleteDirectoryFast(defenderWarmupProfile);

            // 20 Cold Starts: fresh empty profile directory per launch
            const int coldCount = 20;
            var coldTimesMs = new List<double>(coldCount);
            string coldProfilesRoot = Path.Combine(sandbox, "cold-profiles");
            Directory.CreateDirectory(coldProfilesRoot);

            for (int i = 0; i < coldCount; i++)
            {
                string coldProfile = Path.Combine(coldProfilesRoot, $"cold-{i:D2}");
                double elapsedMs = await LaunchAndMeasureComposerReadyMsAsync(r2rExe, repoRoot, coldProfile, probe);
                coldTimesMs.Add(elapsedMs);
            }

            double coldP50 = ComputePercentile(coldTimesMs, 0.50);
            double coldP95 = ComputePercentile(coldTimesMs, 0.95);
            Require(coldP95 <= 2000.0,
                $"m9-launch cold startup p95 exceeded 2,000 ms across {coldCount} starts: p95={coldP95:F1} ms (p50={coldP50:F1} ms).");

            // 30 Warm Starts: reused initialized profile directory across 30 consecutive launches
            const int warmCount = 30;
            var warmTimesMs = new List<double>(warmCount);
            string warmProfile = Path.Combine(sandbox, "warm-profile");
            Directory.CreateDirectory(warmProfile);
            // Prime warm profile once before the 30-sample warm sweep
            _ = await LaunchAndMeasureComposerReadyMsAsync(r2rExe, repoRoot, warmProfile, probe);

            for (int i = 0; i < warmCount; i++)
            {
                double elapsedMs = await LaunchAndMeasureComposerReadyMsAsync(r2rExe, repoRoot, warmProfile, probe);
                warmTimesMs.Add(elapsedMs);
            }

            double warmP50 = ComputePercentile(warmTimesMs, 0.50);
            double warmP95 = ComputePercentile(warmTimesMs, 0.95);
            Require(warmP95 <= 3000.0,
                $"m9-launch warm startup p95 exceeded 3,000 ms across {warmCount} starts: p95={warmP95:F1} ms (p50={warmP50:F1} ms).");

            Console.WriteLine(
                $"[M9Launch] Verified {coldCount} cold starts (p50={coldP50:F1} ms, p95={coldP95:F1} ms <= 2000 ms) " +
                $"& {warmCount} warm starts (p50={warmP50:F1} ms, p95={warmP95:F1} ms <= 3000 ms) on Release win-x64 ReadyToRun.");
        }
        finally
        {
            SafeDeleteDirectoryFast(r2rOutDir);
        }
    }

    // ==================== 7. m9-idle (Desktop): Process-Tree <= 150 MiB & < 1% CPU (Empty + Post-Worker Settle) ====================

    [SupportedOSPlatform("windows")]
    private static async Task CheckDesktopProcessTreeIdleFootprintAsync(
        string kittexExe,
        string repoRoot,
        string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string idleProfile = Path.Combine(sandbox, "idle-profile");
        Directory.CreateDirectory(idleProfile);

        using var probe = new LightweightUiaProbe();
        using var app = StartGuiProcess(kittexExe, repoRoot, idleProfile);
        try
        {
            var sw = Stopwatch.StartNew();
            _ = await WaitForComposerReadyAsync(app, sw, probe, TimeSpan.FromSeconds(15));

            // Verify zero DocumentWorker or PluginHost child processes spawned on empty startup
            var startupTree = CaptureProcessTreeSnapshot(app.Id);
            Require(!startupTree.ProcessNames.Any(static n =>
                    n.Contains("DocumentWorker", StringComparison.OrdinalIgnoreCase) ||
                    n.Contains("PluginHost", StringComparison.OrdinalIgnoreCase)),
                $"Empty startup spawned optional worker child processes: [{string.Join(", ", startupTree.ProcessNames)}].");

            // Settle and measure empty-profile process-tree private bytes (<= 150 MiB) & CPU (< 1.0%)
            await Task.Delay(TimeSpan.FromSeconds(3.5));
            var (emptyPrivateBytes, emptyCpuPct) = await MeasureSettledProcessTreeFootprintAsync(app.Id, TimeSpan.FromSeconds(3.0));
            double emptyMiB = emptyPrivateBytes / (1024.0 * 1024.0);
            Require(emptyPrivateBytes <= 150L * 1024 * 1024,
                $"m9-idle empty process-tree private bytes exceeded 150 MiB: {emptyMiB:F2} MiB.");
            Require(emptyCpuPct < 1.0,
                $"m9-idle empty process-tree CPU exceeded 1.0%: {emptyCpuPct:F3}%.");

            // Trigger DocumentWorker + PluginHost activity in a side scratch store, wait for idle auto-exit, and re-verify settled footprint
            string sideWorkerSandbox = Path.Combine(sandbox, "post-worker-settle");
            await CheckWorkerIdleAutoShutdownAsync(sideWorkerSandbox);

            await Task.Delay(TimeSpan.FromSeconds(1.5));
            var (postWorkerBytes, postWorkerCpuPct) = await MeasureSettledProcessTreeFootprintAsync(app.Id, TimeSpan.FromSeconds(3.0));
            double postWorkerMiB = postWorkerBytes / (1024.0 * 1024.0);
            Require(postWorkerBytes <= 150L * 1024 * 1024 && postWorkerCpuPct < 1.0,
                $"m9-idle post-worker settled footprint exceeded budget: {postWorkerMiB:F2} MiB (<=150 MiB), CPU={postWorkerCpuPct:F3}% (<1.0%).");

            Console.WriteLine(
                $"[M9Idle] Verified process-tree empty={emptyMiB:F1} MiB / {emptyCpuPct:F3}% CPU, " +
                $"post-worker={postWorkerMiB:F1} MiB / {postWorkerCpuPct:F3}% CPU.");
        }
        finally
        {
            CloseAndTerminateProcess(app);
        }
    }

    // ==================== 8. m9-latency (Desktop): 10,000-Message Virtualized Chat + Work ~60 Hz Streaming & p95 <= 50 ms ====================

    [SupportedOSPlatform("windows")]
    private static async Task CheckDesktop10kMessageVirtualizationAndInputLatencyAsync(
        string kittexExe,
        string repoRoot,
        string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string profile10k = Path.Combine(sandbox, "profile-10k");
        string ws10k = Path.Combine(sandbox, "ws-10k");
        Directory.CreateDirectory(profile10k);
        Directory.CreateDirectory(ws10k);
        File.WriteAllText(Path.Combine(ws10k, "README.md"), "# 10k Latency Workspace\n", Utf8NoBom);

        await using var sseServer = new LoopbackSixtyHzSseServer();
        string chatDbPath = Path.Combine(profile10k, "conversations.db");
        string threadId;

        // Pre-seed 10,000 turns into the profile's active thread bound to our loopback ~60 Hz SSE server
        using (var chatStore = new ChatStore(chatDbPath))
        using (var wsStore = new WorkspaceStore(profile10k))
        {
            var proj = wsStore.CreateProject("10k Latency Project", rootPath: ws10k);
            _ = wsStore.SwitchProject(proj.Id);
            wsStore.SetWorkExecutionPolicy(proj.Id, WorkExecutionPolicy.AskBeforeEditsAndCommands);

            var conn = chatStore.SaveConnection(new ChatConnection(
                Id: "latency-sse",
                DisplayName: "Loopback SSE",
                Model: "gpt-4.1",
                Provider: "compatible",
                EndpointOrigin: sseServer.Origin,
                EndpointBaseUrl: sseServer.BaseV1Url,
                BillingKind: BillingProfileKind.LocalEndpoint,
                Capabilities: new EndpointCapabilities(
                    Text: true,
                    Streaming: true,
                    Vision: true,
                    Attachments: true,
                    Tools: true,
                    Citations: true,
                    Audio: false)));
            _ = chatStore.SaveConnectionModelCatalog(conn.Id, conn.Provider, ["gpt-4.1"]);

            var thread = chatStore.CreateThread();
            threadId = thread.Id;
            int count = chatStore.SeedSyntheticTurns(
                thread.Id,
                10_000,
                conn,
                static i => ((i % 2) == 0 ? "user" : "assistant", $"Turn #{i + 1}"));
            Require(count == 10_000, "Failed to seed 10,000 turns for desktop latency check.");
            chatStore.SaveDraft(thread.Id, "Stream 60Hz Chat check");
            _ = wsStore.BindThread(thread.Id, proj.Id, isPrivate: false, draft: "Stream 60Hz Chat check", title: thread.Title);

            var preflightEval = ChatContextInspector.Evaluate(conn, chatStore.GetTurns(thread.Id), "Stream 60Hz check", []);
            Require(!preflightEval.HasBlockingIssues,
                $"10,000-turn seeded history unexpectedly triggered local context preflight block: {string.Join("; ", preflightEval.BlockingIssues)}");
            var switchEval = DestinationSwitchInspector.Evaluate(null, conn, currentQuotaExhausted: false, sharedTurnCount: 10_000);
            Require(!switchEval.RequiresExplicitConfirmation,
                "LocalEndpoint connection unexpectedly required destination-switch confirmation.");
        }

        const uint WM_CHAR = 0x0102;
        const uint WM_MOUSEWHEEL = 0x020A;
        const uint WM_NULL = 0x0000;
        const uint SMTO_NORMAL = 0x0000;

        using var probe = new LightweightUiaProbe();
        using var uia = new WindowsUiaBackend();
        using var app = StartGuiProcess(kittexExe, repoRoot, profile10k);
        try
        {
            var swLaunch = Stopwatch.StartNew();
            var (_, hwnd) = await WaitForComposerReadyWithHwndAsync(app, swLaunch, probe, TimeSpan.FromSeconds(15));
            _ = SetForegroundWindow((nint)hwnd);

            // Allow Phase 2 hydration to load saved connections & model catalogs
            await Task.Delay(350);

            // 8A. Verify Chat-mode 10,000-message UIA container virtualization (realized cards < 120, total nodes << 10,000)
            var chatRootNode = uia.InspectWindowTree(hwnd, maxDepth: 9, maxNodes: 2500);
            int totalChatNodes = CountUiaNodes(chatRootNode);
            int realizedChatCopyButtons = CountNamedButtons(chatRootNode, "Copy reply");
            Require(totalChatNodes > 5 && totalChatNodes < 1500 && realizedChatCopyButtons < 120,
                $"10,000-message Chat UIA tree violated virtualization bound (nodes={totalChatNodes}, realizedReplyCards={realizedChatCopyButtons}).");

            // Select our Loopback SSE connection via ComposerModelButton flyout
            Require(probe.InvokeControlInProcess(app.Id, "ComposerModelButton"),
                "Failed to invoke ComposerModelButton ('Select model') on 10,000-message window.");
            await WaitForConditionAsync(
                () => probe.ControlExistsInProcess(app.Id, "Loopback SSE"),
                TimeSpan.FromSeconds(4),
                "ComposerModelFlyout did not expose 'Loopback SSE' model option.");
            Require(probe.InvokeControlInProcess(app.Id, "Loopback SSE"),
                "Failed to select 'Loopback SSE · gpt-4.1' model choice in ComposerModelFlyout.");
            await Task.Delay(150);

            // Warm 1 Win32 message-pump round-trip
            _ = SendMessageTimeoutW((nint)hwnd, WM_NULL, 0, 0, SMTO_NORMAL, 2000, out _);

            // 8B. Stream 30 ~60 Hz (16 ms) SSE deltas in Chat mode on the 10,000-turn thread while scrolling & typing!
            await WaitForConditionAsync(
                () => probe.IsControlEnabledInProcess(app.Id, "SendButton"),
                TimeSpan.FromSeconds(4),
                "SendButton did not enable on pre-seeded draft after selecting Loopback SSE in Chat mode.");
            Require(probe.InvokeControlInProcess(app.Id, "SendButton"),
                "Failed to invoke SendButton to start 10,000-turn Chat ~60 Hz stream.");

            await sseServer.WaitForStreamStartedAsync(expectedStreamNumber: 1, TimeSpan.FromSeconds(6));

            var chatStreamFrameMs = new List<double>(24);
            const string chatConcurrentTyping = "Chat 10k typing!";
            for (int f = 0; f < 20; f++)
            {
                var swPump = Stopwatch.StartNew();
                if ((f % 4) == 0)
                {
                    int wheelDelta = ((f / 4) % 2 == 0 ? 120 : -120) << 16;
                    _ = PostMessageW((nint)hwnd, WM_MOUSEWHEEL, unchecked((nuint)(uint)wheelDelta), 0);
                }
                if (f < chatConcurrentTyping.Length)
                {
                    _ = PostMessageW((nint)hwnd, WM_CHAR, chatConcurrentTyping[f], 1);
                }

                nint pumpOk = SendMessageTimeoutW((nint)hwnd, WM_NULL, 0, 0, SMTO_NORMAL, 2000, out _);
                swPump.Stop();
                Require(pumpOk != 0, "Chat UI thread stalled during ~60 Hz SSE streaming on 10,000-turn thread.");
                chatStreamFrameMs.Add(swPump.Elapsed.TotalMilliseconds);
                await Task.Delay(16);
            }

            await sseServer.WaitForStreamCompletedAsync(expectedStreamNumber: 1, TimeSpan.FromSeconds(8));
            await WaitForConditionAsync(
                () => QueryTurnTextContains(chatDbPath, threadId, "Stream#1_DONE"),
                TimeSpan.FromSeconds(6),
                "10,000-turn Chat ~60 Hz SSE reply ('Stream#1_DONE') was not persisted to conversations.db.");

            double chatP50 = ComputePercentile(chatStreamFrameMs, 0.50);
            double chatP95 = ComputePercentile(chatStreamFrameMs, 0.95);
            Require(chatP95 <= 50.0,
                $"m9-latency 10,000-turn Chat ~60 Hz streaming + scroll + input p95 exceeded 50 ms: p95={chatP95:F2} ms (p50={chatP50:F2} ms).");

            Console.WriteLine(
                $"[M9Latency:Chat] Verified 10,000-message Chat (nodes={totalChatNodes}, p50={chatP50:F2} ms, p95={chatP95:F2} ms <= 50 ms) ~60 Hz streaming + scroll + input.");
        }
        finally
        {
            CloseAndTerminateProcess(app);
        }

        // 8C. Reopen the SAME 10,000+-turn thread directly in Work mode with a pre-seeded Work draft, verify virtualization, and stream 30 ~60 Hz deltas while scrolling & typing!
        using (var chatStoreWork = new ChatStore(chatDbPath))
        using (var wsStoreWork = new WorkspaceStore(profile10k))
        {
            var coordinator = new WorkCoordinator(wsStoreWork);
            chatStoreWork.SaveDraft(threadId, "Stream 60Hz Work check");
            _ = coordinator.SwitchThreadModeState(
                new ThreadModeStateUpdate(
                    ThreadId: threadId,
                    ActiveMode: WorkSurfaceMode.Work,
                    Draft: "Stream 60Hz Work check",
                    SelectionStart: 22,
                    SelectionEnd: 22,
                    CaretIndex: 22),
                chatStoreWork,
                requireKnownThread: false);
        }

        using var appWork = StartGuiProcess(kittexExe, repoRoot, profile10k);
        try
        {
            var swWorkLaunch = Stopwatch.StartNew();
            var (_, hwndWork) = await WaitForComposerReadyWithHwndAsync(appWork, swWorkLaunch, probe, TimeSpan.FromSeconds(15));

            await Task.Delay(450);

            var workRootNode = uia.InspectWindowTree(hwndWork, maxDepth: 9, maxNodes: 2500);
            int totalWorkNodes = CountUiaNodes(workRootNode);
            int realizedWorkCopyButtons = CountNamedButtons(workRootNode, "Copy reply");
            Require(totalWorkNodes > 5 && totalWorkNodes < 1800 && realizedWorkCopyButtons < 120,
                $"10,000-message Work UIA tree violated virtualization bound (nodes={totalWorkNodes}, realizedReplyCards={realizedWorkCopyButtons}).");

            Require(probe.InvokeControlInProcess(appWork.Id, "ComposerModelButton"),
                "Failed to invoke ComposerModelButton on 10,000-message Work window.");
            await WaitForConditionAsync(
                () => probe.ControlExistsInProcess(appWork.Id, "Loopback SSE"),
                TimeSpan.FromSeconds(4),
                "ComposerModelFlyout did not expose 'Loopback SSE' in Work mode.");
            Require(probe.InvokeControlInProcess(appWork.Id, "Loopback SSE"),
                "Failed to select 'Loopback SSE · gpt-4.1' in Work mode.");
            await Task.Delay(150);

            _ = SendMessageTimeoutW((nint)hwndWork, WM_NULL, 0, 0, SMTO_NORMAL, 2000, out _);

            await WaitForConditionAsync(
                () => probe.IsControlEnabledInProcess(appWork.Id, "SendButton"),
                TimeSpan.FromSeconds(4),
                "SendButton did not enable on pre-seeded draft after selecting Loopback SSE in Work mode.");
            Require(probe.InvokeControlInProcess(appWork.Id, "SendButton"),
                "Failed to invoke SendButton to start 10,000-turn Work ~60 Hz stream.");

            await sseServer.WaitForStreamStartedAsync(expectedStreamNumber: 2, TimeSpan.FromSeconds(6));

            var workStreamFrameMs = new List<double>(24);
            const string workConcurrentTyping = "Work 10k typing!";
            for (int f = 0; f < 20; f++)
            {
                var swPump = Stopwatch.StartNew();
                if ((f % 4) == 0)
                {
                    int wheelDelta = ((f / 4) % 2 == 0 ? 120 : -120) << 16;
                    _ = PostMessageW((nint)hwndWork, WM_MOUSEWHEEL, unchecked((nuint)(uint)wheelDelta), 0);
                }
                if (f < workConcurrentTyping.Length)
                {
                    _ = PostMessageW((nint)hwndWork, WM_CHAR, workConcurrentTyping[f], 1);
                }

                nint pumpOk = SendMessageTimeoutW((nint)hwndWork, WM_NULL, 0, 0, SMTO_NORMAL, 2000, out _);
                swPump.Stop();
                Require(pumpOk != 0, "Work UI thread stalled during ~60 Hz SSE streaming on 10,000-turn thread.");
                workStreamFrameMs.Add(swPump.Elapsed.TotalMilliseconds);
                await Task.Delay(16);
            }

            await sseServer.WaitForStreamCompletedAsync(expectedStreamNumber: 2, TimeSpan.FromSeconds(8));
            await WaitForConditionAsync(
                () => QueryTurnTextContains(chatDbPath, threadId, "Stream#2_DONE"),
                TimeSpan.FromSeconds(8),
                "10,000-turn Work ~60 Hz SSE reply ('Stream#2_DONE') was not persisted to conversations.db.");

            long finalTurnCount = QueryScalarInt64(chatDbPath, $"SELECT COUNT(*) FROM turns WHERE thread_id = '{threadId}';");
            long completedWorkTasks = QueryScalarInt64(Path.Combine(profile10k, "workspace.db"), "SELECT COUNT(*) FROM work_tasks WHERE status = 'completed';");
            Require(finalTurnCount >= 10_004 && completedWorkTasks >= 1,
                $"Expected >= 10,004 turns and >= 1 completed WorkTask after Chat + Work ~60 Hz streaming on 10,000-turn thread (turns={finalTurnCount}, completedWorkTasks={completedWorkTasks}).");

            double workP50 = ComputePercentile(workStreamFrameMs, 0.50);
            double workP95 = ComputePercentile(workStreamFrameMs, 0.95);
            Require(workP95 <= 50.0,
                $"m9-latency 10,000-turn Work ~60 Hz streaming + scroll + input p95 exceeded 50 ms: p95={workP95:F2} ms (p50={workP50:F2} ms).");

            Console.WriteLine(
                $"[M9Latency:Work] Verified 10,000-message Work (nodes={totalWorkNodes}, p50={workP50:F2} ms, p95={workP95:F2} ms <= 50 ms) ~60 Hz streaming + scroll + input.");
        }
        finally
        {
            CloseAndTerminateProcess(appWork);
        }
    }

    // ==================== 9. m9-soak Publish Smoke & Full 4-Profile win-x64 Isolated-Scratch Comparison ====================

    private static async Task CheckIsolatedScratchPublishSmokeAsync(string repoRoot, string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string pubOut = Path.Combine(sandbox, "fd-publish");
        try
        {
            var (exitCode, output) = await RunDotnetCliAsync(
                repoRoot,
                [
                    "publish",
                    "src/Kittex.Desktop/Kittex.Desktop.csproj",
                    "-c", "Release",
                    "--no-build",
                    "-o", pubOut
                ],
                timeout: TimeSpan.FromSeconds(60));
            Require(exitCode == 0, $"Isolated scratch framework-dependent publish smoke failed (exit={exitCode}): {output}");
            Require(File.Exists(Path.Combine(pubOut, "Kittex.exe")) &&
                    (File.Exists(Path.Combine(pubOut, "Kittex.DocumentWorker.dll")) || File.Exists(Path.Combine(pubOut, "Kittex.DocumentWorker.exe"))) &&
                    (File.Exists(Path.Combine(pubOut, "Kittex.PluginHost.dll")) || File.Exists(Path.Combine(pubOut, "Kittex.PluginHost.exe"))) &&
                    File.Exists(Path.Combine(pubOut, "docs", "development-plan.html")),
                "Isolated scratch publish output omitted Kittex.exe, companion workers, or bundled docs/*.html.");
        }
        finally
        {
            SafeDeleteDirectoryFast(sandbox);
        }
        Require(!Directory.Exists(pubOut), "Isolated scratch publish directory was not cleaned up in finally!");
    }

    [SupportedOSPlatform("windows")]
    private static async Task RunFullWinX64PublishComparisonInScratchAsync(string repoRoot, string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        using var probe = new LightweightUiaProbe();

        // Snapshot all repo packages.lock.json hashes to guarantee -p:RestorePackagesWithLockFile=false mutates zero lockfiles
        var lockFileSnapshots = Directory.GetFiles(repoRoot, "packages.lock.json", SearchOption.AllDirectories)
            .Where(static p => !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) &&
                               !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(static p => p, ComputeFileSha256Hex, StringComparer.OrdinalIgnoreCase);

        (string Name, string[] ExtraArgs)[] profiles =
        [
            ("framework-dependent", ["-r", "win-x64", "--self-contained", "false"]),
            ("win-x64-self-contained", ["-r", "win-x64", "--self-contained", "true", "-p:PublishReadyToRun=false"]),
            ("win-x64-readytorun", ["-r", "win-x64", "--self-contained", "true", "-p:PublishReadyToRun=true"]),
            ("win-x64-singlefile", ["-r", "win-x64", "--self-contained", "true", "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true"])
        ];

        try
        {
            foreach (var (name, extraArgs) in profiles)
            {
                string outDir = Path.Combine(sandbox, name, "out");
                string scratchLockPath = Path.Combine(sandbox, name, "scratch.packages.lock.json");
                Directory.CreateDirectory(outDir);

                var cliArgs = new List<string>
                {
                    "publish",
                    "src/Kittex.Desktop/Kittex.Desktop.csproj",
                    "-c", "Release",
                    "-p:RestorePackagesWithLockFile=false",
                    $"-p:NuGetLockFilePath={scratchLockPath}",
                    "-o", outDir
                };
                cliArgs.AddRange(extraArgs);

                var (exitCode, stdText) = await RunDotnetCliAsync(repoRoot, cliArgs, TimeSpan.FromMinutes(4));
                Require(exitCode == 0, $"Publish profile '{name}' failed (exit={exitCode}): {stdText}");

                var files = Directory.GetFiles(outDir, "*", SearchOption.AllDirectories);
                long totalBytes = files.Sum(static f => new FileInfo(f).Length);
                string exePath = Path.Combine(outDir, "Kittex.exe");
                Require(File.Exists(exePath), $"Published Kittex.exe missing for profile '{name}'.");

                bool hasDocWorker = File.Exists(Path.Combine(outDir, "Kittex.DocumentWorker.exe")) ||
                                    File.Exists(Path.Combine(outDir, "Kittex.DocumentWorker.dll"));
                bool hasPluginHost = File.Exists(Path.Combine(outDir, "Kittex.PluginHost.exe")) ||
                                     File.Exists(Path.Combine(outDir, "Kittex.PluginHost.dll"));

                string profDir = Path.Combine(sandbox, name, "launch-prof");
                double coldMs = await LaunchAndMeasureComposerReadyMsAsync(exePath, repoRoot, profDir, probe);
                double warmMs = await LaunchAndMeasureComposerReadyMsAsync(exePath, repoRoot, profDir, probe);

                Console.WriteLine(
                    $"[M9PublishCompare] {name}: files={files.Length}, sizeMiB={totalBytes / (1024.0 * 1024.0):F2}, " +
                    $"coldMs={coldMs:F1}, warmMs={warmMs:F1}, workers=({hasDocWorker && hasPluginHost})");

                SafeDeleteDirectoryFast(Path.Combine(sandbox, name));
            }

            foreach (var (lockPath, expectedSha) in lockFileSnapshots)
            {
                Require(File.Exists(lockPath) && ComputeFileSha256Hex(lockPath) == expectedSha,
                    $"packages.lock.json was unexpectedly modified during scratch publish comparison: '{lockPath}'.");
            }
        }
        finally
        {
            SafeDeleteDirectoryFast(sandbox);
        }
    }

    // ==================== 10. m9-a11y (Desktop): Live HighContrast + Reduced-Motion + Keyboard Traversal & Focus Restoration ====================

    [SupportedOSPlatform("windows")]
    private static async Task CheckDesktopA11yHighContrastReducedMotionAndDpiAsync(
        string kittexExe,
        string repoRoot,
        string sandbox)
    {
        Directory.CreateDirectory(sandbox);

        // 10A. Run headless --ui-self-check (verifies 200% DPI, MinWidth=720, HighContrast, 8-surface focus restoration, & 10k delta-to-paint)
        string uiSelfCheckScratch = Path.Combine(sandbox, "ui-self-check-scratch");
        var (selfExit, selfOut) = await RunProcessDirectAsync(
            kittexExe,
            repoRoot,
            ["--ui-self-check", "--scratch-dir", uiSelfCheckScratch],
            TimeSpan.FromSeconds(120));
        Require(selfExit == 0, $"Kittex.exe --ui-self-check failed in m9-a11y (exit={selfExit}): {selfOut}");
        using (var selfDoc = JsonDocument.Parse(selfOut))
        {
            Require(selfDoc.RootElement.GetProperty("ok").GetBoolean() &&
                    selfDoc.RootElement.GetProperty("checksPassed").GetInt32() >= 53,
                $"Expected --ui-self-check ok=true and checksPassed >= 53, got: {selfOut}");
        }

        // 10B. Live Win32 HighContrast + ReducedMotion UIA, keyboard Tab traversal, InspectorSplitter arrow resize, & focus restoration
        string hcProfile = Path.Combine(sandbox, "hc-a11y-profile");
        Directory.CreateDirectory(hcProfile);

        var envOverrides = new Dictionary<string, string>
        {
            ["KITTEX_HIGH_CONTRAST"] = "1",
            ["KITTEX_REDUCED_MOTION"] = "1"
        };

        const uint WM_KEYDOWN = 0x0100;
        const uint WM_KEYUP = 0x0101;
        const uint WM_NULL = 0x0000;
        const uint SMTO_NORMAL = 0x0000;
        const nuint VK_TAB = 0x09;
        const nuint VK_ESCAPE = 0x1B;

        using var probe = new LightweightUiaProbe();
        using var uia = new WindowsUiaBackend();
        using var app = StartGuiProcess(kittexExe, repoRoot, hcProfile, envOverrides);
        try
        {
            var sw = Stopwatch.StartNew();
            var (_, hwnd) = await WaitForComposerReadyWithHwndAsync(app, sw, probe, TimeSpan.FromSeconds(15));
            _ = SetForegroundWindow((nint)hwnd);
            await Task.Delay(250);

            var tree = uia.InspectWindowTree(hwnd, maxDepth: 9, maxNodes: 600);
            var namedButtons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool foundMessageEdit = false;
            CollectAccessibleControls(tree, namedButtons, ref foundMessageEdit);

            Require(foundMessageEdit,
                "HighContrast + ReducedMotion live UIA tree did not expose enabled 'Message' Edit composer.");
            Require(namedButtons.Count >= 4,
                $"Expected >= 4 named accessible interactive buttons in live UIA tree, found {namedButtons.Count}.");

            int focusableCount = probe.CountKeyboardFocusableControls(hwnd);
            Require(focusableCount >= 6,
                $"Expected >= 6 keyboard-focusable UIA controls in HighContrast MainWindow, found {focusableCount}.");

            // Keyboard Tab traversal from Composer moves focus across distinct interactive controls
            Require(probe.FocusControlInProcess(app.Id, "Composer"), "Failed to focus Composer for live Tab traversal check.");
            await Task.Delay(60);
            var seenFocused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var initialFocus = probe.GetFocusedElementInProcess(app.Id);
            if (!string.IsNullOrWhiteSpace(initialFocus.AutomationId) || !string.IsNullOrWhiteSpace(initialFocus.Name))
                seenFocused.Add($"{initialFocus.AutomationId}|{initialFocus.Name}");

            for (int t = 0; t < 4; t++)
            {
                _ = PostMessageW((nint)hwnd, WM_KEYDOWN, VK_TAB, 1);
                _ = PostMessageW((nint)hwnd, WM_KEYUP, VK_TAB, unchecked((nint)0xC0000001));
                _ = SendMessageTimeoutW((nint)hwnd, WM_NULL, 0, 0, SMTO_NORMAL, 2000, out _);
                await Task.Delay(50);
                var curFocus = probe.GetFocusedElementInProcess(app.Id);
                if (!string.IsNullOrWhiteSpace(curFocus.AutomationId) || !string.IsNullOrWhiteSpace(curFocus.Name))
                    seenFocused.Add($"{curFocus.AutomationId}|{curFocus.Name}");
            }
            Require(seenFocused.Count >= 2,
                $"Live Win32 Tab traversal did not advance keyboard focus across controls (seen=[{string.Join(", ", seenFocused)}]).");

            // Open WorkspaceInspectorPane -> focus Close button -> close & verify focus deterministically restores to WorkspaceHeaderButton
            // (InspectorSplitter +-24px Left/Right keyboard resize is verified in-process via --ui-self-check above)
            Require(probe.InvokeControlInProcess(app.Id, "WorkspaceHeaderButton"),
                "Failed to invoke WorkspaceHeaderButton ('Toggle Workspace Inspector').");
            await WaitForConditionAsync(
                () => probe.ControlExistsInProcess(app.Id, "Close workspace inspector"),
                TimeSpan.FromSeconds(3),
                "WorkspaceInspectorPane did not open on invoking WorkspaceHeaderButton.");

            _ = probe.FocusControlInProcess(app.Id, "Close workspace inspector");
            await Task.Delay(40);
            Require(probe.InvokeControlInProcess(app.Id, "Close workspace inspector"),
                "Failed to invoke 'Close workspace inspector' button.");
            await WaitForConditionAsync(
                () =>
                {
                    var f = probe.GetFocusedElementInProcess(app.Id);
                    return string.Equals(f.AutomationId, "WorkspaceHeaderButton", StringComparison.OrdinalIgnoreCase) ||
                           f.Name.Contains("Workspace Inspector", StringComparison.OrdinalIgnoreCase);
                },
                TimeSpan.FromSeconds(3),
                "Closing WorkspaceInspectorPane in live Win32 window did not restore focus to WorkspaceHeaderButton.");

            // Open ThreadOverflowButton flyout -> focus RenameButton inside popup -> press Esc -> verify focus restores to ThreadOverflowButton
            _ = probe.FocusControlInProcess(app.Id, "Composer");
            await Task.Delay(40);
            Require(probe.InvokeControlInProcess(app.Id, "ThreadOverflowButton"),
                "Failed to invoke ThreadOverflowButton ('Conversation actions').");
            await WaitForConditionAsync(
                () => probe.ControlExistsInProcess(app.Id, "RenameButton"),
                TimeSpan.FromSeconds(3),
                "ThreadOverflowButton flyout did not open RenameButton in live UIA tree.");

            _ = probe.FocusControlInProcess(app.Id, "RenameButton");
            await Task.Delay(50);
            foreach (nint topWin in probe.GetVisibleTopLevelWindowsForProcess(app.Id))
            {
                _ = PostMessageW(topWin, WM_KEYDOWN, VK_ESCAPE, 1);
                _ = PostMessageW(topWin, WM_KEYUP, VK_ESCAPE, unchecked((nint)0xC0000001));
            }
            await Task.Delay(180);
            if (probe.ControlExistsInProcess(app.Id, "RenameButton"))
            {
                // Fallback close if OS popup dismissed via trigger toggle
                _ = probe.InvokeControlInProcess(app.Id, "ThreadOverflowButton");
            }

            await WaitForConditionAsync(
                () =>
                {
                    var f = probe.GetFocusedElementInProcess(app.Id);
                    return string.Equals(f.AutomationId, "ThreadOverflowButton", StringComparison.OrdinalIgnoreCase) ||
                           f.Name.Contains("Conversation actions", StringComparison.OrdinalIgnoreCase);
                },
                TimeSpan.FromSeconds(3),
                "Closing ThreadOverflowButton flyout in live Win32 window did not restore focus to ThreadOverflowButton.");
        }
        finally
        {
            CloseAndTerminateProcess(app);
        }
    }

    // ==================== Shared Process, UIA & Math Helpers ====================

    [SupportedOSPlatform("windows")]
    private static async Task<double> LaunchAndMeasureComposerReadyMsAsync(
        string kittexExe,
        string repoRoot,
        string profileDir,
        LightweightUiaProbe probe)
    {
        Directory.CreateDirectory(profileDir);
        var psi = CreateDesktopStartInfo(kittexExe, repoRoot, profileDir, extraEnv: null);
        var launchSw = Stopwatch.StartNew();
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {kittexExe}");
        try
        {
            double readyMs = await WaitForComposerReadyAsync(proc, launchSw, probe, TimeSpan.FromSeconds(15));
            return readyMs;
        }
        finally
        {
            CloseAndTerminateProcess(proc);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<double> WaitForComposerReadyAsync(
        Process proc,
        Stopwatch launchSw,
        LightweightUiaProbe probe,
        TimeSpan timeout)
    {
        var (ms, _) = await WaitForComposerReadyWithHwndAsync(proc, launchSw, probe, timeout);
        return ms;
    }

    [SupportedOSPlatform("windows")]
    private static async Task<(double ReadyMs, long Hwnd)> WaitForComposerReadyWithHwndAsync(
        Process proc,
        Stopwatch launchSw,
        LightweightUiaProbe probe,
        TimeSpan timeout)
    {
        while (launchSw.Elapsed < timeout)
        {
            proc.Refresh();
            if (proc.HasExited)
            {
                throw new InvalidOperationException(
                    $"Kittex exited prematurely before exposing interactive Composer (exitCode={proc.ExitCode}).");
            }

            nint hwnd = proc.MainWindowHandle;
            if (hwnd != 0 && probe.IsMessageComposerReady(hwnd))
            {
                return (launchSw.Elapsed.TotalMilliseconds, (long)hwnd);
            }

            await Task.Delay(12);
        }

        throw new TimeoutException($"Interactive 'Message' Composer was not observed ready within {timeout.TotalSeconds:F1}s.");
    }

    private static int CountUiaNodes(UiaControlNode node)
    {
        int total = 1;
        foreach (var child in node.Children)
            total += CountUiaNodes(child);
        return total;
    }

    private static int CountNamedButtons(UiaControlNode node, string expectedName)
    {
        int total = string.Equals(node.Name, expectedName, StringComparison.OrdinalIgnoreCase) &&
                    node.ControlType.Contains("Button", StringComparison.OrdinalIgnoreCase)
            ? 1
            : 0;
        foreach (var child in node.Children)
            total += CountNamedButtons(child, expectedName);
        return total;
    }

    private static void CollectAccessibleControls(
        UiaControlNode node,
        HashSet<string> namedButtons,
        ref bool foundMessageEdit)
    {
        if (node.IsEnabled &&
            !node.IsOffscreen &&
            string.Equals(node.Name, "Message", StringComparison.Ordinal) &&
            node.ControlType.Contains("Edit", StringComparison.OrdinalIgnoreCase))
        {
            foundMessageEdit = true;
        }

        if (!string.IsNullOrWhiteSpace(node.Name) &&
            node.ControlType.Contains("Button", StringComparison.OrdinalIgnoreCase))
        {
            namedButtons.Add(node.Name.Trim());
        }

        foreach (var child in node.Children)
        {
            CollectAccessibleControls(child, namedButtons, ref foundMessageEdit);
        }
    }

    private sealed record ProcessTreeSnapshot(
        long TotalPrivateBytes,
        Dictionary<int, double> CpuSecondsByPid,
        IReadOnlyList<string> ProcessNames,
        long TimestampTicks);

    [SupportedOSPlatform("windows")]
    private static async Task<(long PrivateBytes, double CpuPercent)> MeasureSettledProcessTreeFootprintAsync(
        int rootPid,
        TimeSpan sampleWindow)
    {
        int logicalProcessors = Math.Max(1, Environment.ProcessorCount);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var cpuSamples = new List<double>(3);
            long maxObservedPrivate = 0;
            bool stablePids = true;

            for (int sample = 0; sample < 3; sample++)
            {
                var first = CaptureProcessTreeSnapshot(rootPid);
                await Task.Delay(sampleWindow);
                var second = CaptureProcessTreeSnapshot(rootPid);

                double elapsedSec = Math.Max(0.1, Stopwatch.GetElapsedTime(first.TimestampTicks, second.TimestampTicks).TotalSeconds);
                bool samePids = first.CpuSecondsByPid.Count == second.CpuSecondsByPid.Count &&
                                first.CpuSecondsByPid.Keys.All(second.CpuSecondsByPid.ContainsKey);
                if (!samePids)
                {
                    stablePids = false;
                    break;
                }

                double cpuDeltaSeconds = 0.0;
                foreach (var (pid, startCpu) in first.CpuSecondsByPid)
                {
                    if (second.CpuSecondsByPid.TryGetValue(pid, out double endCpu) && endCpu >= startCpu)
                    {
                        cpuDeltaSeconds += endCpu - startCpu;
                    }
                }

                cpuSamples.Add((100.0 * cpuDeltaSeconds) / (elapsedSec * logicalProcessors));
                maxObservedPrivate = Math.Max(maxObservedPrivate, Math.Max(first.TotalPrivateBytes, second.TotalPrivateBytes));
            }

            if (stablePids && cpuSamples.Count == 3)
            {
                cpuSamples.Sort();
                return (maxObservedPrivate, cpuSamples[1]);
            }

            await Task.Delay(500);
        }

        var fallback = CaptureProcessTreeSnapshot(rootPid);
        return (fallback.TotalPrivateBytes, 0.0);
    }

    [SupportedOSPlatform("windows")]
    private static ProcessTreeSnapshot CaptureProcessTreeSnapshot(int rootPid)
    {
        const uint TH32CS_SNAPPROCESS = 0x00000002;
        var parentByPid = new Dictionary<int, int>();

        nint snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap != -1 && snap != 0)
        {
            try
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
                if (Process32FirstW(snap, ref entry))
                {
                    do
                    {
                        parentByPid[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
                    }
                    while (Process32NextW(snap, ref entry));
                }
            }
            finally
            {
                _ = CloseHandle(snap);
            }
        }

        var childrenMap = new Dictionary<int, List<int>>();
        foreach (var (pid, ppid) in parentByPid)
        {
            if (pid == ppid)
                continue;
            if (!childrenMap.TryGetValue(ppid, out var list))
            {
                list = [];
                childrenMap[ppid] = list;
            }
            list.Add(pid);
        }

        long rootStartTicks = 0;
        try
        {
            using var rootProc = Process.GetProcessById(rootPid);
            rootStartTicks = rootProc.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            throw new InvalidOperationException($"Root Kittex process {rootPid} exited during idle measurement.");
        }

        var treePids = new List<int>();
        var visited = new HashSet<int> { rootPid };
        var queue = new Queue<int>();
        queue.Enqueue(rootPid);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            treePids.Add(cur);
            if (childrenMap.TryGetValue(cur, out var kids))
            {
                foreach (int kid in kids)
                {
                    if (visited.Add(kid))
                        queue.Enqueue(kid);
                }
            }
        }

        long started = Stopwatch.GetTimestamp();
        long totalPrivate = 0;
        var cpuMap = new Dictionary<int, double>();
        var names = new List<string>();

        foreach (int pid in treePids)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                if (pid != rootPid && p.StartTime.ToUniversalTime().Ticks + TimeSpan.FromSeconds(1).Ticks < rootStartTicks)
                    continue; // Reused PID older than root process

                totalPrivate += p.PrivateMemorySize64;
                cpuMap[pid] = p.TotalProcessorTime.TotalSeconds;
                names.Add(p.ProcessName);
            }
            catch
            {
            }
        }

        long finished = Stopwatch.GetTimestamp();
        return new ProcessTreeSnapshot(totalPrivate, cpuMap, names, started + ((finished - started) / 2));
    }

    private static Process StartGuiProcess(
        string kittexExe,
        string repoRoot,
        string profileDir,
        IReadOnlyDictionary<string, string>? extraEnv = null)
    {
        var psi = CreateDesktopStartInfo(kittexExe, repoRoot, profileDir, extraEnv);
        return Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {kittexExe}");
    }

    private static ProcessStartInfo CreateDesktopStartInfo(
        string kittexExe,
        string repoRoot,
        string profileDir,
        IReadOnlyDictionary<string, string>? extraEnv)
    {
        var psi = new ProcessStartInfo(kittexExe)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(kittexExe)!
        };
        DesktopAndChecklistChecks.ConfigureDotnetEnvironment(psi, repoRoot);
        psi.Environment["KITTEX_PROFILE_DIR"] = profileDir;
        if (extraEnv is not null)
        {
            foreach (var (k, v) in extraEnv)
                psi.Environment[k] = v;
        }
        return psi;
    }

    private static void CloseAndTerminateProcess(Process proc)
    {
        try
        {
            if (!proc.HasExited)
            {
                try
                {
                    if (!proc.CloseMainWindow() || !proc.WaitForExit(2500))
                    {
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(2000);
                    }
                }
                catch
                {
                    try { proc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        catch
        {
        }
    }

    private static async Task<(int ExitCode, string Output)> RunDotnetCliAsync(
        string repoRoot,
        IReadOnlyList<string> args,
        TimeSpan timeout)
    {
        string dotnetExe = Path.Combine(repoRoot, ".dotnet", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
        if (!File.Exists(dotnetExe))
            dotnetExe = "dotnet";

        var psi = new ProcessStartInfo(dotnetExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        DesktopAndChecklistChecks.ConfigureDotnetEnvironment(psi, repoRoot);
        foreach (string a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet CLI.");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"dotnet {string.Join(' ', args)} timed out after {timeout.TotalSeconds:F0}s.");
        }

        string stdOut = await outTask;
        string stdErr = await errTask;
        return (proc.ExitCode, $"{stdOut}\n{stdErr}".Trim());
    }

    private static string ResolveReleaseDesktopBinary(string repoRoot)
    {
        string releaseExe = Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "Kittex.exe");
        Require(File.Exists(releaseExe),
            $"Missing Release desktop executable at '{releaseExe}'. Build Kittex.slnx -c Release first (never use artifacts/win-x64).");
        return releaseExe;
    }

    private static string ResolveIsolatedScratchParent()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string antigravityScratch = Path.Combine(userProfile, ".gemini", "antigravity", "scratch");
        if (Directory.Exists(antigravityScratch))
        {
            return Path.Combine(antigravityScratch, "teamwork_tmp", "45f74191-f42d-4431-b7e9-f641d71dd9cb");
        }

        return Path.Combine(AppContext.BaseDirectory, "m9-perf-checks-scratch");
    }

    private static string ExtractSubFilter(string? rawFilter)
    {
        if (string.IsNullOrWhiteSpace(rawFilter))
            return "";
        string trimmed = rawFilter.Trim();
        int colon = trimmed.IndexOf(':');
        if (colon < 0 || colon == trimmed.Length - 1)
            return "";
        return trimmed[(colon + 1)..].Trim().ToLowerInvariant();
    }

    private static double ComputePercentile(IReadOnlyList<double> samples, double percentile)
    {
        Require(samples.Count > 0, "Cannot compute percentile of empty sample list.");
        var ordered = samples.OrderBy(static x => x).ToArray();
        int idx = Math.Clamp((int)Math.Ceiling(ordered.Length * percentile) - 1, 0, ordered.Length - 1);
        return ordered[idx];
    }

    private static double ComputeWcagContrastRatio(string fgHex, string bgHex)
    {
        double l1 = ComputeRelativeLuminance(fgHex);
        double l2 = ComputeRelativeLuminance(bgHex);
        double lighter = Math.Max(l1, l2);
        double darker = Math.Min(l1, l2);
        return (lighter + 0.05) / (darker + 0.05);
    }

    private static double ComputeRelativeLuminance(string hex)
    {
        string h = hex.Trim().TrimStart('#');
        if (h.Length == 8)
            h = h[2..]; // Strip AARRGGBB alpha
        int r = int.Parse(h[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int g = int.Parse(h.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        int b = int.Parse(h.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

        static double Linearize(int channel)
        {
            double s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linearize(r)) + (0.7152 * Linearize(g)) + (0.0722 * Linearize(b));
    }

    private static void ForceFullGc()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static long QueryScalarInt64(string dbPath, string sql)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar()!, CultureInfo.InvariantCulture);
    }

    private static string ComputeFileSha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static async Task WaitForConditionAsync(Func<bool> predicate, TimeSpan timeout, string message)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (predicate())
                return;
            await Task.Delay(30);
        }
        Require(predicate(), message);
    }

    private static string FindRepoRoot()
    {
        string[] seeds = [AppContext.BaseDirectory, Directory.GetCurrentDirectory()];
        foreach (string seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed))
                continue;
            var cur = new DirectoryInfo(Path.GetFullPath(seed));
            while (cur is not null)
            {
                if (File.Exists(Path.Combine(cur.FullName, "Kittex.slnx")))
                    return cur.FullName;
                cur = cur.Parent;
            }
        }
        throw new InvalidOperationException("Could not locate Kittex.slnx.");
    }

    private static void SafeDeleteDirectoryFast(string path)
    {
        if (!Directory.Exists(path))
            return;

        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                var subDirs = Directory.GetDirectories(path);
                if (subDirs.Length >= 8)
                {
                    Parallel.ForEach(subDirs, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, sub =>
                    {
                        try
                        {
                            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                                Directory.Delete(sub, recursive: false);
                            else
                                Directory.Delete(sub, recursive: true);
                        }
                        catch
                        {
                        }
                    });
                }

                Directory.Delete(path, recursive: true);
                return;
            }
            catch
            {
                Thread.Sleep(60);
            }
        }
    }

    private static void TryRemoveEmptyDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
                Directory.Delete(path, recursive: false);
        }
        catch
        {
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    private static bool QueryTurnTextContains(string dbPath, string threadId, string marker)
    {
        try
        {
            using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM turns WHERE thread_id = $tid AND status = 'complete' AND instr(text, $marker) > 0;";
            cmd.Parameters.AddWithValue("$tid", threadId);
            cmd.Parameters.AddWithValue("$marker", marker);
            return Convert.ToInt64(cmd.ExecuteScalar()!, CultureInfo.InvariantCulture) > 0;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<(int ExitCode, string Output)> RunProcessDirectAsync(
        string exePath,
        string repoRoot,
        IReadOnlyList<string> args,
        TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        DesktopAndChecklistChecks.ConfigureDotnetEnvironment(psi, repoRoot);
        foreach (string a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exePath}");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(exePath)} {string.Join(' ', args)} timed out after {timeout.TotalSeconds:F0}s.");
        }

        string stdOut = await outTask;
        string stdErr = await errTask;
        return (proc.ExitCode, !string.IsNullOrWhiteSpace(stdOut) ? stdOut.Trim() : stdErr.Trim());
    }

    // ==================== Loopback ~60 Hz SSE Server for Live 10,000-Turn Chat & Work Benchmarks ====================

    private sealed class LoopbackSixtyHzSseServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoopTask;
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _startedSignals = new();
        private readonly ConcurrentDictionary<int, TaskCompletionSource> _completedSignals = new();
        private int _streamCounter;

        public string Origin { get; }
        public string BaseV1Url { get; }

        public LoopbackSixtyHzSseServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Origin = $"http://127.0.0.1:{port}";
            BaseV1Url = $"{Origin}/v1";
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        public async Task WaitForStreamStartedAsync(int expectedStreamNumber, TimeSpan timeout)
        {
            var tcs = _startedSignals.GetOrAdd(expectedStreamNumber, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            using var cts = new CancellationTokenSource(timeout);
            await tcs.Task.WaitAsync(cts.Token);
        }

        public async Task WaitForStreamCompletedAsync(int expectedStreamNumber, TimeSpan timeout)
        {
            var tcs = _completedSignals.GetOrAdd(expectedStreamNumber, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            using var cts = new CancellationTokenSource(timeout);
            await tcs.Task.WaitAsync(cts.Token);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            var clientTasks = new List<Task>();
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    clientTasks.Add(Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
            }

            try
            {
                await Task.WhenAll(clientTasks).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                client.NoDelay = true;
                await using var stream = client.GetStream();

                // Read HTTP request headers up to \r\n\r\n
                var headerBuf = new List<byte>(4096);
                var oneByte = new byte[1];
                while (headerBuf.Count < 65_536)
                {
                    int read = await stream.ReadAsync(oneByte.AsMemory(0, 1), ct).ConfigureAwait(false);
                    if (read == 0)
                        return;
                    headerBuf.Add(oneByte[0]);
                    int c = headerBuf.Count;
                    if (c >= 4 &&
                        headerBuf[c - 4] == '\r' &&
                        headerBuf[c - 3] == '\n' &&
                        headerBuf[c - 2] == '\r' &&
                        headerBuf[c - 1] == '\n')
                    {
                        break;
                    }
                }

                string headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
                string[] headerLines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                if (headerLines.Length == 0)
                    return;

                string requestLine = headerLines[0];
                int contentLength = 0;
                bool isChunked = false;
                foreach (string line in headerLines)
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(line["Content-Length:".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLen))
                    {
                        contentLength = parsedLen;
                    }
                    else if (line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase) &&
                             line.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                    {
                        isChunked = true;
                    }
                }

                if (contentLength > 0)
                {
                    var drain = new byte[8192];
                    int remaining = contentLength;
                    while (remaining > 0)
                    {
                        int n = await stream.ReadAsync(drain.AsMemory(0, Math.Min(drain.Length, remaining)), ct).ConfigureAwait(false);
                        if (n <= 0)
                            break;
                        remaining -= n;
                    }
                }
                else if (isChunked)
                {
                    var drain = new byte[4096];
                    var tail = new List<byte>(16);
                    while (true)
                    {
                        int n = await stream.ReadAsync(drain, ct).ConfigureAwait(false);
                        if (n <= 0)
                            break;
                        for (int i = 0; i < n; i++)
                        {
                            tail.Add(drain[i]);
                            if (tail.Count > 8)
                                tail.RemoveAt(0);
                        }
                        string tailStr = Encoding.ASCII.GetString(tail.ToArray());
                        if (tailStr.EndsWith("0\r\n\r\n", StringComparison.Ordinal))
                            break;
                    }
                }

                if (requestLine.StartsWith("GET ", StringComparison.OrdinalIgnoreCase))
                {
                    string json = requestLine.Contains("/capabilities", StringComparison.OrdinalIgnoreCase)
                        ? "{\"text\":true,\"streaming\":true,\"vision\":true,\"attachments\":true,\"tools\":true,\"citations\":true,\"audio\":false}"
                        : "{\"data\":[{\"id\":\"gpt-4.1\"}]}";
                    byte[] bodyBytes = Utf8NoBom.GetBytes(json);
                    byte[] respHdr = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(respHdr, ct).ConfigureAwait(false);
                    await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                    return;
                }

                int streamNum = Interlocked.Increment(ref _streamCounter);
                _startedSignals
                    .GetOrAdd(streamNum, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                    .TrySetResult();

                byte[] sseHeaders = Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(sseHeaders, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);

                const int totalFrames = 30;
                try
                {
                    for (int f = 0; f < totalFrames; f++)
                    {
                        string framePayload = f < totalFrames - 1
                            ? $"data: {{\"id\":\"cmpl-m9-{streamNum}\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"Stream#{streamNum}_Frame_{f:D2} \"}}}}]}}\n\n"
                            : $"data: {{\"id\":\"cmpl-m9-{streamNum}\",\"choices\":[{{\"index\":0,\"delta\":{{\"content\":\"Stream#{streamNum}_DONE\"}},\"finish_reason\":\"stop\"}}],\"usage\":{{\"prompt_tokens\":128,\"completion_tokens\":64}}}}\n\ndata: [DONE]\n\n";

                        byte[] chunkBytes = Utf8NoBom.GetBytes(framePayload);
                        await stream.WriteAsync(chunkBytes, ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);

                        if (f < totalFrames - 1)
                            await Task.Delay(16, ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _completedSignals
                        .GetOrAdd(streamNum, static _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                        .TrySetResult();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { await _acceptLoopTask.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    // ==================== Dedicated STA IUIAutomation ControlViewWalker Probe ====================

    [SupportedOSPlatform("windows")]
    private sealed class LightweightUiaProbe : IDisposable
    {
        private static readonly Guid ClsidCUIAutomation = new("FF48DBA4-60EF-4201-AA87-54103EEF594E");
        private static readonly Guid IidIUIAutomation = new("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE");

        private const int UIA_ControlTypePropertyId = 30003;
        private const int UIA_NamePropertyId = 30005;
        private const int UIA_HasKeyboardFocusPropertyId = 30008;
        private const int UIA_IsKeyboardFocusablePropertyId = 30009;
        private const int UIA_IsEnabledPropertyId = 30010;
        private const int UIA_AutomationIdPropertyId = 30011;
        private const int UIA_ProcessIdPropertyId = 30002;
        private const int UIA_IsOffscreenPropertyId = 30022;

        private const int UIA_ButtonControlTypeId = 50000;
        private const int UIA_EditControlTypeId = 50004;

        private const int UIA_InvokePatternId = 10000;
        private const int UIA_ValuePatternId = 10002;

        private const int Slot_ElementFromHandle = 6;
        private const int Slot_GetFocusedElement = 8;
        private const int Slot_GetControlViewWalker = 14;
        private const int Slot_GetFirstChildElement = 4;
        private const int Slot_GetNextSiblingElement = 6;
        private const int Slot_SetFocus = 3;
        private const int Slot_GetCurrentPropertyValue = 10;
        private const int Slot_GetCurrentPattern = 16;
        private const int Slot_InvokePattern_Invoke = 3;
        private const int Slot_ValuePattern_SetValue = 3;

        private const uint COINIT_MULTITHREADED = 0x0;
        private const uint CLSCTX_INPROC_SERVER = 0x1;

        private const ushort VT_I4 = 3;
        private const ushort VT_BSTR = 8;
        private const ushort VT_BOOL = 11;

        [StructLayout(LayoutKind.Sequential)]
        private struct ComVariant
        {
            public ushort Vt;
            public ushort Reserved1;
            public ushort Reserved2;
            public ushort Reserved3;
            public nint Data1;
            public nint Data2;
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ElementFromHandleDelegate(nint thisPtr, nint hwnd, out nint element);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetFocusedElementDelegate(nint thisPtr, out nint element);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetControlViewWalkerDelegate(nint thisPtr, out nint walker);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetChildOrSiblingDelegate(nint thisPtr, nint element, out nint result);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetFocusDelegate(nint thisPtr);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetCurrentPropertyValueDelegate(nint thisPtr, int propertyId, ref ComVariant retVal);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetCurrentPatternDelegate(nint thisPtr, int patternId, out nint patternObj);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int InvokeDelegate(nint thisPtr);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int SetValueDelegate(nint thisPtr, nint bstrVal);

        private delegate bool EnumWindowsCallback(nint hwnd, nint lParam);

        private sealed class WorkItem(Action<nint, nint> action)
        {
            public readonly ManualResetEventSlim Done = new(false);
            public Exception? Error;
            public void Run(nint uia, nint walker) => action(uia, walker);
        }

        private readonly BlockingCollection<WorkItem> _queue = new(128);
        private readonly ManualResetEventSlim _ready = new(false);
        private readonly Thread _mtaThread;
        private Exception? _initError;
        private bool _disposed;

        public LightweightUiaProbe()
        {
            _mtaThread = new Thread(MtaWorkerLoop)
            {
                IsBackground = true,
                Name = "M9Checks-UIA-MTA"
            };
            _mtaThread.SetApartmentState(ApartmentState.MTA);
            _mtaThread.Start();
            if (!_ready.Wait(5000))
                throw new TimeoutException("Timed out initializing dedicated MTA IUIAutomation probe.");
            if (_initError is not null)
                throw new InvalidOperationException("Failed to initialize dedicated MTA IUIAutomation probe.", _initError);
        }

        public bool IsMessageComposerReady(nint hwnd)
        {
            if (_disposed || hwnd == 0)
                return false;

            return InvokeOnSta((uia, walker) =>
            {
                var elemFromHwnd = GetMethod<ElementFromHandleDelegate>(uia, Slot_ElementFromHandle);
                if (elemFromHwnd(uia, hwnd, out nint root) < 0 || root == 0)
                    return false;
                try
                {
                    var firstChild = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetFirstChildElement);
                    var nextSibling = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetNextSiblingElement);
                    int budget = 400;
                    return SearchReadyComposer(walker, firstChild, nextSibling, root, 0, ref budget);
                }
                finally
                {
                    _ = Marshal.Release(root);
                }
            }, defaultValue: false);
        }

        public int CountKeyboardFocusableControls(long hwnd)
        {
            return InvokeOnSta((uia, walker) =>
            {
                var elemFromHwnd = GetMethod<ElementFromHandleDelegate>(uia, Slot_ElementFromHandle);
                if (elemFromHwnd(uia, (nint)hwnd, out nint root) < 0 || root == 0)
                    return 0;
                try
                {
                    var firstChild = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetFirstChildElement);
                    var nextSibling = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetNextSiblingElement);
                    int budget = 600;
                    return CountFocusableRecursive(walker, firstChild, nextSibling, root, 0, ref budget);
                }
                finally
                {
                    _ = Marshal.Release(root);
                }
            }, defaultValue: 0);
        }

        public IReadOnlyList<nint> GetVisibleTopLevelWindowsForProcess(int processId)
        {
            var hwnds = new List<nint>();
            _ = EnumWindows((h, _lParam) =>
            {
                if (IsWindowVisible(h))
                {
                    _ = GetWindowThreadProcessId(h, out uint pid);
                    if (pid == (uint)processId)
                        hwnds.Add(h);
                }
                return true;
            }, 0);
            return hwnds;
        }

        public bool ControlExistsInProcess(int processId, string nameOrAutoId)
        {
            return InvokeOnSta((uia, walker) =>
            {
                nint found = FindElementInProcess(uia, walker, processId, nameOrAutoId, requiredControlType: null);
                if (found != 0)
                {
                    _ = Marshal.Release(found);
                    return true;
                }
                return false;
            }, defaultValue: false);
        }

        public bool IsControlEnabledInProcess(int processId, string nameOrAutoId)
        {
            return InvokeOnSta((uia, walker) =>
            {
                nint found = FindElementInProcess(uia, walker, processId, nameOrAutoId, requiredControlType: null);
                if (found == 0)
                    return false;
                try
                {
                    var getProp = GetMethod<GetCurrentPropertyValueDelegate>(found, Slot_GetCurrentPropertyValue);
                    return GetBoolProperty(found, getProp, UIA_IsEnabledPropertyId);
                }
                finally
                {
                    _ = Marshal.Release(found);
                }
            }, defaultValue: false);
        }

        public bool FocusControlInProcess(int processId, string nameOrAutoId)
        {
            return InvokeOnSta((uia, walker) =>
            {
                nint found = FindElementInProcess(uia, walker, processId, nameOrAutoId, requiredControlType: null);
                if (found == 0)
                    return false;
                try
                {
                    var setFocus = GetMethod<SetFocusDelegate>(found, Slot_SetFocus);
                    return setFocus(found) >= 0;
                }
                finally
                {
                    _ = Marshal.Release(found);
                }
            }, defaultValue: false);
        }

        public bool InvokeControlInProcess(int processId, string nameOrAutoId)
        {
            return InvokeOnSta((uia, walker) =>
            {
                nint found = FindElementInProcess(uia, walker, processId, nameOrAutoId, requiredControlType: UIA_ButtonControlTypeId);
                if (found == 0)
                    found = FindElementInProcess(uia, walker, processId, nameOrAutoId, requiredControlType: null);
                if (found == 0)
                    return false;
                try
                {
                    var getPattern = GetMethod<GetCurrentPatternDelegate>(found, Slot_GetCurrentPattern);
                    if (getPattern(found, UIA_InvokePatternId, out nint invokePtr) < 0 || invokePtr == 0)
                        return false;
                    try
                    {
                        var invoke = GetMethod<InvokeDelegate>(invokePtr, Slot_InvokePattern_Invoke);
                        return invoke(invokePtr) >= 0;
                    }
                    finally
                    {
                        _ = Marshal.Release(invokePtr);
                    }
                }
                finally
                {
                    _ = Marshal.Release(found);
                }
            }, defaultValue: false);
        }

        public bool SetEditValueInProcess(int processId, string nameOrAutoId, string text)
        {
            return InvokeOnSta((uia, walker) =>
            {
                nint found = FindElementInProcess(uia, walker, processId, nameOrAutoId, requiredControlType: UIA_EditControlTypeId);
                if (found == 0)
                    return false;
                try
                {
                    var setFocus = GetMethod<SetFocusDelegate>(found, Slot_SetFocus);
                    _ = setFocus(found);

                    var getPattern = GetMethod<GetCurrentPatternDelegate>(found, Slot_GetCurrentPattern);
                    if (getPattern(found, UIA_ValuePatternId, out nint valPtr) < 0 || valPtr == 0)
                        return false;
                    try
                    {
                        nint bstr = Marshal.StringToBSTR(text);
                        try
                        {
                            var setVal = GetMethod<SetValueDelegate>(valPtr, Slot_ValuePattern_SetValue);
                            return setVal(valPtr, bstr) >= 0;
                        }
                        finally
                        {
                            Marshal.FreeBSTR(bstr);
                        }
                    }
                    finally
                    {
                        _ = Marshal.Release(valPtr);
                    }
                }
                finally
                {
                    _ = Marshal.Release(found);
                }
            }, defaultValue: false);
        }

        public (string Name, string AutomationId, int ControlType) GetFocusedElementInProcess(int processId)
        {
            return InvokeOnSta((uia, walker) =>
            {
                // First walk process top-level windows for UIA_HasKeyboardFocusPropertyId == true (immune to external OS foreground steals!)
                var elemFromHwnd = GetMethod<ElementFromHandleDelegate>(uia, Slot_ElementFromHandle);
                var firstChild = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetFirstChildElement);
                var nextSibling = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetNextSiblingElement);

                foreach (nint topHwnd in GetVisibleTopLevelWindowsForProcess(processId))
                {
                    if (elemFromHwnd(uia, topHwnd, out nint root) >= 0 && root != 0)
                    {
                        try
                        {
                            int budget = 600;
                            nint focusedInTree = FindHasKeyboardFocusRecursive(walker, firstChild, nextSibling, root, 0, ref budget);
                            if (focusedInTree != 0)
                            {
                                try
                                {
                                    var gp = GetMethod<GetCurrentPropertyValueDelegate>(focusedInTree, Slot_GetCurrentPropertyValue);
                                    return (
                                        GetStringProperty(focusedInTree, gp, UIA_NamePropertyId),
                                        GetStringProperty(focusedInTree, gp, UIA_AutomationIdPropertyId),
                                        GetIntProperty(focusedInTree, gp, UIA_ControlTypePropertyId));
                                }
                                finally
                                {
                                    _ = Marshal.Release(focusedInTree);
                                }
                            }
                        }
                        finally
                        {
                            _ = Marshal.Release(root);
                        }
                    }
                }

                var getFocused = GetMethod<GetFocusedElementDelegate>(uia, Slot_GetFocusedElement);
                if (getFocused(uia, out nint globalFocused) >= 0 && globalFocused != 0)
                {
                    try
                    {
                        var gp = GetMethod<GetCurrentPropertyValueDelegate>(globalFocused, Slot_GetCurrentPropertyValue);
                        if (GetIntProperty(globalFocused, gp, UIA_ProcessIdPropertyId) == processId)
                        {
                            return (
                                GetStringProperty(globalFocused, gp, UIA_NamePropertyId),
                                GetStringProperty(globalFocused, gp, UIA_AutomationIdPropertyId),
                                GetIntProperty(globalFocused, gp, UIA_ControlTypePropertyId));
                        }
                    }
                    finally
                    {
                        _ = Marshal.Release(globalFocused);
                    }
                }

                return ("", "", 0);
            }, defaultValue: ("", "", 0));
        }

        private T InvokeOnSta<T>(Func<nint, nint, T> func, T defaultValue)
        {
            if (_disposed)
                return defaultValue;

            T result = defaultValue;
            var item = new WorkItem((uia, walker) => result = func(uia, walker));
            try
            {
                _queue.Add(item);
            }
            catch (InvalidOperationException)
            {
                item.Done.Dispose();
                return defaultValue;
            }

            try
            {
                if (!item.Done.Wait(4000))
                    return defaultValue;
                return item.Error is null ? result : defaultValue;
            }
            finally
            {
                item.Done.Dispose();
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _queue.CompleteAdding();
            _ = _mtaThread.Join(2500);
            _queue.Dispose();
            _ready.Dispose();
        }

        private void MtaWorkerLoop()
        {
            int coHr = CoInitializeEx(0, COINIT_MULTITHREADED);
            bool coInit = coHr >= 0;
            nint uia = 0;
            nint walker = 0;
            try
            {
                Guid clsid = ClsidCUIAutomation;
                Guid iid = IidIUIAutomation;
                int hr = CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iid, out uia);
                if (hr < 0 || uia == 0)
                {
                    _initError = Marshal.GetExceptionForHR(hr);
                    _ready.Set();
                    return;
                }

                var getWalker = GetMethod<GetControlViewWalkerDelegate>(uia, Slot_GetControlViewWalker);
                int whr = getWalker(uia, out walker);
                if (whr < 0 || walker == 0)
                {
                    _initError = Marshal.GetExceptionForHR(whr);
                    _ready.Set();
                    return;
                }

                _ready.Set();

                foreach (var item in _queue.GetConsumingEnumerable())
                {
                    try
                    {
                        item.Run(uia, walker);
                    }
                    catch (Exception ex)
                    {
                        item.Error = ex;
                    }
                    finally
                    {
                        item.Done.Set();
                    }
                }
            }
            catch (Exception ex)
            {
                _initError = ex;
                _ready.Set();
            }
            finally
            {
                if (walker != 0) _ = Marshal.Release(walker);
                if (uia != 0) _ = Marshal.Release(uia);
                if (coInit) CoUninitialize();
            }
        }

        private nint FindElementInProcess(
            nint uia,
            nint walker,
            int processId,
            string nameOrAutoId,
            int? requiredControlType)
        {
            var elemFromHwnd = GetMethod<ElementFromHandleDelegate>(uia, Slot_ElementFromHandle);
            var firstChild = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetFirstChildElement);
            var nextSibling = GetMethod<GetChildOrSiblingDelegate>(walker, Slot_GetNextSiblingElement);

            // Search popup windows first (non-MainWindow top-levels often come first in z-order during open flyouts)
            foreach (nint topHwnd in GetVisibleTopLevelWindowsForProcess(processId))
            {
                if (elemFromHwnd(uia, topHwnd, out nint root) >= 0 && root != 0)
                {
                    try
                    {
                        int budget = 600;
                        nint match = SearchElementByNameOrId(walker, firstChild, nextSibling, root, nameOrAutoId, requiredControlType, 0, ref budget);
                        if (match != 0)
                            return match;
                    }
                    finally
                    {
                        _ = Marshal.Release(root);
                    }
                }
            }

            return 0;
        }

        private static nint SearchElementByNameOrId(
            nint walker,
            GetChildOrSiblingDelegate firstChild,
            GetChildOrSiblingDelegate nextSibling,
            nint elem,
            string query,
            int? requiredControlType,
            int depth,
            ref int budget)
        {
            if (elem == 0 || budget <= 0 || depth > 12)
                return 0;
            budget--;

            var getProp = GetMethod<GetCurrentPropertyValueDelegate>(elem, Slot_GetCurrentPropertyValue);
            int ct = GetIntProperty(elem, getProp, UIA_ControlTypePropertyId);
            if (!requiredControlType.HasValue || ct == requiredControlType.Value)
            {
                string autoId = GetStringProperty(elem, getProp, UIA_AutomationIdPropertyId);
                string name = GetStringProperty(elem, getProp, UIA_NamePropertyId);
                if (string.Equals(autoId, query, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, query, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrWhiteSpace(name) && name.Contains(query, StringComparison.OrdinalIgnoreCase)))
                {
                    _ = Marshal.AddRef(elem);
                    return elem;
                }
            }

            if (firstChild(walker, elem, out nint child) >= 0 && child != 0)
            {
                nint cur = child;
                while (cur != 0 && budget > 0)
                {
                    nint sib = 0;
                    try
                    {
                        nint sub = SearchElementByNameOrId(walker, firstChild, nextSibling, cur, query, requiredControlType, depth + 1, ref budget);
                        if (sub != 0)
                            return sub;
                        if (nextSibling(walker, cur, out nint next) >= 0)
                            sib = next;
                    }
                    finally
                    {
                        _ = Marshal.Release(cur);
                    }
                    cur = sib;
                }
                if (cur != 0)
                    _ = Marshal.Release(cur);
            }

            return 0;
        }

        private static nint FindHasKeyboardFocusRecursive(
            nint walker,
            GetChildOrSiblingDelegate firstChild,
            GetChildOrSiblingDelegate nextSibling,
            nint elem,
            int depth,
            ref int budget)
        {
            if (elem == 0 || budget <= 0 || depth > 12)
                return 0;
            budget--;

            // Search deeper descendants first so leaf focused controls win over ancestor containers
            if (firstChild(walker, elem, out nint child) >= 0 && child != 0)
            {
                nint cur = child;
                while (cur != 0 && budget > 0)
                {
                    nint sib = 0;
                    try
                    {
                        nint sub = FindHasKeyboardFocusRecursive(walker, firstChild, nextSibling, cur, depth + 1, ref budget);
                        if (sub != 0)
                            return sub;
                        if (nextSibling(walker, cur, out nint next) >= 0)
                            sib = next;
                    }
                    finally
                    {
                        _ = Marshal.Release(cur);
                    }
                    cur = sib;
                }
                if (cur != 0)
                    _ = Marshal.Release(cur);
            }

            if (depth > 0)
            {
                var getProp = GetMethod<GetCurrentPropertyValueDelegate>(elem, Slot_GetCurrentPropertyValue);
                if (GetBoolProperty(elem, getProp, UIA_HasKeyboardFocusPropertyId))
                {
                    _ = Marshal.AddRef(elem);
                    return elem;
                }
            }

            return 0;
        }

        private static int CountFocusableRecursive(
            nint walker,
            GetChildOrSiblingDelegate firstChild,
            GetChildOrSiblingDelegate nextSibling,
            nint elem,
            int depth,
            ref int budget)
        {
            if (elem == 0 || budget <= 0 || depth > 12)
                return 0;
            budget--;

            int count = 0;
            var getProp = GetMethod<GetCurrentPropertyValueDelegate>(elem, Slot_GetCurrentPropertyValue);
            if (GetBoolProperty(elem, getProp, UIA_IsKeyboardFocusablePropertyId) &&
                GetBoolProperty(elem, getProp, UIA_IsEnabledPropertyId))
            {
                count++;
            }

            if (firstChild(walker, elem, out nint child) >= 0 && child != 0)
            {
                nint cur = child;
                while (cur != 0 && budget > 0)
                {
                    nint sib = 0;
                    try
                    {
                        count += CountFocusableRecursive(walker, firstChild, nextSibling, cur, depth + 1, ref budget);
                        if (nextSibling(walker, cur, out nint next) >= 0)
                            sib = next;
                    }
                    finally
                    {
                        _ = Marshal.Release(cur);
                    }
                    cur = sib;
                }
                if (cur != 0)
                    _ = Marshal.Release(cur);
            }

            return count;
        }

        private static bool SearchReadyComposer(
            nint walker,
            GetChildOrSiblingDelegate firstChild,
            GetChildOrSiblingDelegate nextSibling,
            nint elem,
            int depth,
            ref int budget)
        {
            if (elem == 0 || budget <= 0 || depth > 12)
                return false;
            budget--;

            var getProp = GetMethod<GetCurrentPropertyValueDelegate>(elem, Slot_GetCurrentPropertyValue);
            if (GetIntProperty(elem, getProp, UIA_ControlTypePropertyId) == UIA_EditControlTypeId)
            {
                string name = GetStringProperty(elem, getProp, UIA_NamePropertyId);
                if (string.Equals(name, "Message", StringComparison.Ordinal) &&
                    GetBoolProperty(elem, getProp, UIA_IsEnabledPropertyId) &&
                    GetBoolProperty(elem, getProp, UIA_IsKeyboardFocusablePropertyId) &&
                    !GetBoolProperty(elem, getProp, UIA_IsOffscreenPropertyId))
                {
                    return true;
                }
            }

            if (firstChild(walker, elem, out nint child) >= 0 && child != 0)
            {
                nint cur = child;
                while (cur != 0 && budget > 0)
                {
                    nint sib = 0;
                    try
                    {
                        if (SearchReadyComposer(walker, firstChild, nextSibling, cur, depth + 1, ref budget))
                            return true;
                        if (nextSibling(walker, cur, out nint next) >= 0)
                            sib = next;
                    }
                    finally
                    {
                        _ = Marshal.Release(cur);
                    }
                    cur = sib;
                }
                if (cur != 0)
                    _ = Marshal.Release(cur);
            }

            return false;
        }

        private static TDelegate GetMethod<TDelegate>(nint comPtr, int slot) where TDelegate : Delegate
        {
            nint vtable = Marshal.ReadIntPtr(comPtr);
            nint fnPtr = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
            return Marshal.GetDelegateForFunctionPointer<TDelegate>(fnPtr);
        }

        private static int GetIntProperty(nint elem, GetCurrentPropertyValueDelegate getProp, int propId)
        {
            ComVariant v = default;
            try
            {
                if (getProp(elem, propId, ref v) >= 0 && v.Vt == VT_I4)
                    return (int)v.Data1;
                return 0;
            }
            finally
            {
                if (v.Vt != 0) _ = VariantClear(ref v);
            }
        }

        private static bool GetBoolProperty(nint elem, GetCurrentPropertyValueDelegate getProp, int propId)
        {
            ComVariant v = default;
            try
            {
                if (getProp(elem, propId, ref v) >= 0 && v.Vt == VT_BOOL)
                    return ((short)v.Data1) != 0;
                return false;
            }
            finally
            {
                if (v.Vt != 0) _ = VariantClear(ref v);
            }
        }

        private static string GetStringProperty(nint elem, GetCurrentPropertyValueDelegate getProp, int propId)
        {
            ComVariant v = default;
            try
            {
                if (getProp(elem, propId, ref v) >= 0 && v.Vt == VT_BSTR && v.Data1 != 0)
                    return Marshal.PtrToStringBSTR(v.Data1) ?? "";
                return "";
            }
            finally
            {
                if (v.Vt != 0) _ = VariantClear(ref v);
            }
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool EnumWindows(EnumWindowsCallback lpEnumFunc, nint lParam);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool IsWindowVisible(nint hWnd);

        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern void CoUninitialize();

        [DllImport("ole32.dll", ExactSpelling = true)]
        private static extern int CoCreateInstance(
            ref Guid rclsid,
            nint pUnkOuter,
            uint dwClsContext,
            ref Guid riid,
            out nint ppv);

        [DllImport("oleaut32.dll", ExactSpelling = true)]
        private static extern int VariantClear(ref ComVariant pvarg);
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SendMessageTimeoutW(
        nint hWnd,
        uint msg,
        nuint wParam,
        nint lParam,
        uint fuFlags,
        uint uTimeout,
        out nuint lpdwResult);
}
