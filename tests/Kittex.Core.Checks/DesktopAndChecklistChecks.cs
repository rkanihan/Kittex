using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class DesktopAndChecklistChecks
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task RunAsync()
    {
        string repoRoot = FindRepoRoot();
        VerifyFindRepoRootFallback(repoRoot);
        VerifyConfigureDotnetEnvironment(repoRoot);
        VerifyAppAxamlDesignTokens(repoRoot);

        string? kittexExe = FindNewestDesktopExecutable(repoRoot);
        if (kittexExe is not null)
        {
            await VerifyDesktopUiSelfCheckAndCliAsync(kittexExe, repoRoot);
        }
    }

    private static void VerifyAppAxamlDesignTokens(string repoRoot)
    {
        string appAxamlPath = Path.Combine(repoRoot, "src", "Kittex.Desktop", "App.axaml");
        Require(File.Exists(appAxamlPath), $"Missing {appAxamlPath}");
        string axaml = File.ReadAllText(appAxamlPath, Encoding.UTF8);

        string[] requiredHexTokens =
        [
            "#FFFCF8", // Paper
            "#F8EEEA", // Sidebar
            "#FFFEFC", // Card
            "#F6ECE8", // UserBubble
            "#413238", // Ink
            "#49383E", // InkSoft
            "#6E575F", // SecondaryInk
            "#8C737B", // MutedInk
            "#83475A", // AccentRose / FocusRing
            "#F1C8CD", // Blossom
            "#F1E5E1", // Blush
            "#DFCECC"  // Rule
        ];

        foreach (string hex in requiredHexTokens)
        {
            Require(axaml.Contains(hex, StringComparison.OrdinalIgnoreCase),
                $"App.axaml is missing required R3.1 Kittex color token '{hex}'.");
        }

        string[] requiredStructuralTokens =
        [
            "x:Key=\"RadiusSm\">6<",
            "x:Key=\"RadiusMd\">10<",
            "x:Key=\"RadiusLg\">14<",
            "x:Key=\"Space1\">4<",
            "x:Key=\"Space2\">8<",
            "x:Key=\"Space3\">12<",
            "x:Key=\"Space4\">16<",
            "x:Key=\"Space5\">24<",
            "x:Key=\"Space6\">32<",
            "x:Key=\"ShadowCard\"",
            "x:Key=\"ShadowComposer\"",
            "x:Key=\"ShadowFlyout\"",
            "avares://Kittex/Assets#Lora",
            "x:Key=\"ProseLineHeight\">24<",
            "RequestedThemeVariant=\"Light\"",
            "HighContrastTheme",
            ":focus-visible"
        ];

        foreach (string token in requiredStructuralTokens)
        {
            Require(axaml.Contains(token, StringComparison.Ordinal),
                $"App.axaml is missing required R3.1 structural/theme token '{token}'.");
        }

        string desktopDir = Path.Combine(repoRoot, "src", "Kittex.Desktop");
        string csprojPath = Path.Combine(desktopDir, "Kittex.Desktop.csproj");
        string oflPath = Path.Combine(desktopDir, "Assets", "OFL.txt");
        Require(File.Exists(csprojPath), $"Missing {csprojPath}");
        Require(File.Exists(oflPath), $"Missing {oflPath}");

        string csprojXml = File.ReadAllText(csprojPath, Encoding.UTF8);
        Require(csprojXml.Contains("<AvaloniaResource", StringComparison.Ordinal),
            "Kittex.Desktop.csproj is missing <AvaloniaResource> registration.");

        foreach (string fontFile in new[] { "Lora-Regular.ttf", "Lora-Medium.ttf", "Lora-SemiBold.ttf", "InstrumentSerif-Regular.ttf" })
        {
            string fontPath = Path.Combine(desktopDir, "Assets", fontFile);
            Require(File.Exists(fontPath) && new FileInfo(fontPath).Length > 10_000,
                $"Missing or truncated bundled font asset '{fontPath}'.");
            Require(csprojXml.Contains($"Assets/{fontFile}", StringComparison.Ordinal),
                $"Kittex.Desktop.csproj <AvaloniaResource> is missing 'Assets/{fontFile}'.");
        }

        string oflText = File.ReadAllText(oflPath, Encoding.UTF8);
        Require(oflText.Contains("Lora", StringComparison.Ordinal) &&
                oflText.Contains("SIL OPEN FONT LICENSE Version 1.1", StringComparison.Ordinal),
            "Assets/OFL.txt must document the SIL OFL 1.1 attribution for Lora.");
    }

    private static async Task VerifyDesktopUiSelfCheckAndCliAsync(string kittexExe, string repoRoot)
    {
        string scratchBase = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kittex-CoreDesktopChecks-Tmp");
        string workDir = Path.Combine(scratchBase, "chk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            // 1. Run real Avalonia --ui-self-check
            var (uiExit, uiStdoutBytes) = await RunProcessAsync(
                kittexExe,
                ["--ui-self-check", "--scratch-dir", Path.Combine(workDir, "ui-scratch")],
                stdinLines: null,
                repoRoot: repoRoot);
            string uiText = Utf8NoBom.GetString(uiStdoutBytes).Trim();
            Require(uiExit == 0, $"Kittex.exe --ui-self-check exited with {uiExit}: {uiText}");
            using (var uiDoc = JsonDocument.Parse(uiText))
            {
                Require(uiDoc.RootElement.GetProperty("ok").GetBoolean(), $"--ui-self-check reported ok=false: {uiText}");
                Require(uiDoc.RootElement.GetProperty("checksPassed").GetInt32() >= 19, $"Unexpected checksPassed count in --ui-self-check: {uiText}");
            }

            // 2. Verify CLI DPAPI isolated vault, negative flag parsing, file-as-root guard, and BOM-free batch NDJSON
            string cliProfile = Path.Combine(workDir, "cli-profile");
            string sampleFile = Path.Combine(workDir, "sample.txt");
            await File.WriteAllTextAsync(sampleFile, "Hello world annotation range test", Utf8NoBom);

            const string canarySecret = "sk-corecheck-dpapi-secret-665544";
            var (saveExit, saveBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "connection-save",
                 "--id", "c1", "--name", "CoreCheck OpenAI", "--provider", "openai", "--model", "gpt-5", "--api-key", canarySecret],
                stdinLines: null,
                repoRoot: repoRoot);
            Require(saveExit == 0 && !HasUtf8Bom(saveBytes), "CLI connection-save failed or emitted UTF-8 BOM.");
            string vaultBin = Path.Combine(cliProfile, "test-vault.bin");
            Require(File.Exists(vaultBin), "CLI --isolated-vault did not create test-vault.bin.");
            byte[] rawVault = await File.ReadAllBytesAsync(vaultBin);
            Require(rawVault.AsSpan().IndexOf(Encoding.UTF8.GetBytes(canarySecret)) < 0 &&
                    rawVault.AsSpan().IndexOf(Encoding.Unicode.GetBytes(canarySecret)) < 0,
                "CLI test-vault.bin leaked plaintext secret bytes.");

            var (fileRootExit, fileRootBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "project-create",
                 "--name", "InvalidRoot", "--root-path", sampleFile],
                stdinLines: null,
                repoRoot: repoRoot);
            Require(fileRootExit == 2, $"Expected exit code 2 on file-as-root error, got {fileRootExit}.");
            using (var errDoc = JsonDocument.Parse(Utf8NoBom.GetString(fileRootBytes)))
            {
                Require(!errDoc.RootElement.GetProperty("ok").GetBoolean() &&
                        errDoc.RootElement.GetProperty("error").GetProperty("code").GetString() == "not_a_directory",
                    "Expected error.code == 'not_a_directory' when passing a file as project root.");
            }

            string[] batchLines =
            [
                JsonSerializer.Serialize(new { id = "1", command = "project-create", args = new Dictionary<string, string> { ["id"] = "p1", ["name"] = "BatchProj" } }),
                JsonSerializer.Serialize(new { id = "2", command = "asset-import", args = new Dictionary<string, string> { ["project-id"] = "p1", ["mode"] = "copy", ["source-path"] = sampleFile } })
            ];
            var (batchExit, batchBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "batch"],
                stdinLines: batchLines,
                repoRoot: repoRoot);
            Require(batchExit == 0 && !HasUtf8Bom(batchBytes), "Batch CLI failed or emitted UTF-8 BOM.");
            string[] outLines = Utf8NoBom.GetString(batchBytes).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Require(outLines.Length == 2, $"Expected 2 NDJSON batch responses, got {outLines.Length}.");

            using var secondLineDoc = JsonDocument.Parse(outLines[1]);
            string assetId = secondLineDoc.RootElement.GetProperty("data").GetProperty("assetId").GetString()!;

            // Negative numeric flag (--start-offset -3) must parse as value -3 and return exit code 2 + invalid_annotation_range
            var (negExit, negBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "annotation-save",
                 "--project-id", "p1", "--asset-id", assetId, "--kind", "text", "--start-offset", "-3", "--end-offset", "5", "--note", "bad"],
                stdinLines: null,
                repoRoot: repoRoot);
            Require(negExit == 2, $"Expected exit code 2 for negative start-offset, got {negExit}.");
            using (var negDoc = JsonDocument.Parse(Utf8NoBom.GetString(negBytes)))
            {
                Require(negDoc.RootElement.GetProperty("error").GetProperty("code").GetString() == "invalid_annotation_range",
                    "Negative --start-offset -3 did not produce invalid_annotation_range.");
            }

            // 3. Smoke-test M4 library-trial --action overview and M5 work-task -> work-grant -> work-stage -> work-commit
            string workProjectRoot = Path.Combine(workDir, "work-project-root");
            Directory.CreateDirectory(workProjectRoot);
            string targetFilePath = Path.Combine(workProjectRoot, "notes.md");
            const string initialNotes = "# Smoke Notes\nBaseline line.\n";
            const string committedNotes = "# Smoke Notes\nBaseline line.\nApproved Work commit.\n";
            await File.WriteAllTextAsync(targetFilePath, initialNotes, Utf8NoBom);
            string expectedSourceSha = Convert.ToHexStringLower(SHA256.HashData(Utf8NoBom.GetBytes(initialNotes)));
            string expectedCommittedSha = Convert.ToHexStringLower(SHA256.HashData(Utf8NoBom.GetBytes(committedNotes)));

            var (workProjExit, workProjBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "project-create",
                 "--id", "p-work", "--name", "WorkSmokeProj", "--root-path", workProjectRoot],
                stdinLines: null,
                repoRoot: repoRoot);
            Require(workProjExit == 0 && !HasUtf8Bom(workProjBytes),
                "CLI project-create for WorkSmokeProj failed or emitted UTF-8 BOM.");
            using (var workProjDoc = JsonDocument.Parse(Utf8NoBom.GetString(workProjBytes)))
            {
                Require(workProjDoc.RootElement.GetProperty("ok").GetBoolean() &&
                        workProjDoc.RootElement.GetProperty("data").GetProperty("id").GetString() == "p-work",
                    "CLI project-create for WorkSmokeProj returned unexpected payload.");
            }

            var (trialExit, trialBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "library-trial",
                 "--action", "overview"],
                stdinLines: null,
                repoRoot: repoRoot);
            Require(trialExit == 0 && !HasUtf8Bom(trialBytes),
                "CLI library-trial --action overview failed or emitted UTF-8 BOM.");
            using (var trialDoc = JsonDocument.Parse(Utf8NoBom.GetString(trialBytes)))
            {
                Require(trialDoc.RootElement.GetProperty("ok").GetBoolean(),
                    "CLI library-trial --action overview did not report ok=true.");
                JsonElement trialData = trialDoc.RootElement.GetProperty("data");
                Require(trialData.GetProperty("totalProjects").GetInt32() == 2 &&
                        trialData.GetProperty("projectCopyCount").GetInt32() == 1 &&
                        trialData.GetProperty("libraryUsage").ValueKind == JsonValueKind.Array &&
                        trialData.GetProperty("trialEvents").ValueKind == JsonValueKind.Array,
                    "CLI library-trial --action overview returned unexpected counts.");
            }

            const string smokeOpId = "op-corecheck-write-1";
            string smokeStepsJson = JsonSerializer.Serialize(new[]
            {
                new
                {
                    title = "Update notes.md",
                    kind = "write",
                    targetPath = "notes.md",
                    operationId = smokeOpId
                }
            });
            var (taskExit, taskBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "work-task",
                 "--action", "create", "--project-id", "p-work", "--title", "CoreCheck Work Smoke",
                 "--steps-json", smokeStepsJson],
                stdinLines: null,
                repoRoot: repoRoot);
            Require(taskExit == 0 && !HasUtf8Bom(taskBytes),
                "CLI work-task --action create failed or emitted UTF-8 BOM.");
            string workTaskId;
            string workStepId;
            using (var taskDoc = JsonDocument.Parse(Utf8NoBom.GetString(taskBytes)))
            {
                Require(taskDoc.RootElement.GetProperty("ok").GetBoolean(),
                    "CLI work-task --action create did not report ok=true.");
                JsonElement taskEl = taskDoc.RootElement.GetProperty("data").GetProperty("task");
                workTaskId = taskEl.GetProperty("id").GetString()
                    ?? throw new InvalidOperationException("work-task id was null.");
                Require(taskEl.GetProperty("projectId").GetString() == "p-work" &&
                        taskEl.GetProperty("status").GetString() == "pending",
                    "CLI work-task --action create returned unexpected projectId or status.");
                JsonElement stepsEl = taskEl.GetProperty("steps");
                Require(stepsEl.GetArrayLength() == 1,
                    "CLI work-task --action create did not return 1 step.");
                workStepId = stepsEl[0].GetProperty("id").GetString()
                    ?? throw new InvalidOperationException("work-task step id was null.");
                Require(stepsEl[0].GetProperty("operationId").GetString() == smokeOpId &&
                        stepsEl[0].GetProperty("kind").GetString() == "write",
                    "CLI work-task step metadata mismatch.");
            }

            var (grantExit, grantBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "work-grant",
                 "--action", "record", "--project-id", "p-work", "--capability", "write",
                 "--scope-kind", "once", "--decision", "allow", "--scope-path", ".",
                 "--operation-id", smokeOpId, "--task-id", workTaskId, "--step-id", workStepId],
                stdinLines: null,
                repoRoot: repoRoot);
            Require(grantExit == 0 && !HasUtf8Bom(grantBytes),
                "CLI work-grant --action record failed or emitted UTF-8 BOM.");
            string workGrantId;
            using (var grantDoc = JsonDocument.Parse(Utf8NoBom.GetString(grantBytes)))
            {
                Require(grantDoc.RootElement.GetProperty("ok").GetBoolean(),
                    "CLI work-grant --action record did not report ok=true.");
                JsonElement grantEl = grantDoc.RootElement.GetProperty("data").GetProperty("grant");
                workGrantId = grantEl.GetProperty("id").GetString()
                    ?? throw new InvalidOperationException("work-grant id was null.");
                Require(grantEl.GetProperty("capability").GetString() == "write" &&
                        grantEl.GetProperty("scopeKind").GetString() == "once" &&
                        grantEl.GetProperty("decision").GetString() == "allow" &&
                        !grantEl.GetProperty("consumed").GetBoolean(),
                    "CLI work-grant --action record returned unexpected grant state.");
            }

            var (stageExit, stageBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "work-stage",
                 "--project-id", "p-work", "--path", "notes.md", "--content", committedNotes,
                 "--task-id", workTaskId, "--step-id", workStepId, "--operation-id", smokeOpId],
                stdinLines: null,
                repoRoot: repoRoot);
            Require(stageExit == 0 && !HasUtf8Bom(stageBytes),
                "CLI work-stage failed or emitted UTF-8 BOM.");
            string stagedChangeId;
            using (var stageDoc = JsonDocument.Parse(Utf8NoBom.GetString(stageBytes)))
            {
                Require(stageDoc.RootElement.GetProperty("ok").GetBoolean(),
                    "CLI work-stage did not report ok=true.");
                JsonElement stagedEl = stageDoc.RootElement.GetProperty("data").GetProperty("stagedChange");
                stagedChangeId = stagedEl.GetProperty("id").GetString()
                    ?? throw new InvalidOperationException("work-stage stagedChange.id was null.");
                string diffText = stagedEl.GetProperty("diffText").GetString() ?? "";
                Require(stagedEl.GetProperty("status").GetString() == "staged" &&
                        stagedEl.GetProperty("sourceSha256").GetString() == expectedSourceSha &&
                        stagedEl.GetProperty("proposedSha256").GetString() == expectedCommittedSha &&
                        diffText.Contains("+Approved Work commit.", StringComparison.Ordinal),
                    "CLI work-stage metadata or unified diff mismatch.");
            }
            Require(await File.ReadAllTextAsync(targetFilePath, Utf8NoBom) == initialNotes,
                "CLI work-stage modified live workspace file before commit.");

            var (commitExit, commitBytes) = await RunProcessAsync(
                kittexExe,
                ["--cli", "--profile-dir", cliProfile, "--isolated-vault", "work-commit",
                 "--staged-id", stagedChangeId, "--grant-id", workGrantId],
                stdinLines: null,
                repoRoot: repoRoot);
            Require(commitExit == 0 && !HasUtf8Bom(commitBytes),
                "CLI work-commit failed or emitted UTF-8 BOM.");
            using (var commitDoc = JsonDocument.Parse(Utf8NoBom.GetString(commitBytes)))
            {
                Require(commitDoc.RootElement.GetProperty("ok").GetBoolean(),
                    "CLI work-commit did not report ok=true.");
                JsonElement commitData = commitDoc.RootElement.GetProperty("data");
                Require(commitData.GetProperty("stagedChangeId").GetString() == stagedChangeId &&
                        commitData.GetProperty("status").GetString() == "committed" &&
                        commitData.GetProperty("sourceSha256").GetString() == expectedSourceSha &&
                        commitData.GetProperty("committedSha256").GetString() == expectedCommittedSha &&
                        commitData.GetProperty("revisionNumber").GetInt32() == 2 &&
                        commitData.GetProperty("executionCount").GetInt32() == 1 &&
                        commitData.GetProperty("grantId").GetString() == workGrantId,
                    "CLI work-commit returned unexpected commit metadata.");
            }
            Require(await File.ReadAllTextAsync(targetFilePath, Utf8NoBom) == committedNotes,
                "CLI work-commit did not write approved content to target file.");
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                    Directory.Delete(workDir, recursive: true);
                if (Directory.Exists(scratchBase) && !Directory.EnumerateFileSystemEntries(scratchBase).Any())
                    Directory.Delete(scratchBase, recursive: false);
            }
            catch
            {
            }
        }
    }

    internal static void ConfigureDotnetEnvironment(ProcessStartInfo psi, string repoRoot)
    {
        ArgumentNullException.ThrowIfNull(psi);
        ArgumentException.ThrowIfNullOrWhiteSpace(repoRoot);

        psi.Environment.TryGetValue("DOTNET_ROOT", out string? dotnetRoot);
        if (string.IsNullOrWhiteSpace(dotnetRoot) || !Directory.Exists(dotnetRoot))
        {
            string localDotnet = Path.Combine(repoRoot, ".dotnet");
            if (Directory.Exists(localDotnet))
            {
                dotnetRoot = localDotnet;
                psi.Environment["DOTNET_ROOT"] = dotnetRoot;
                psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
                psi.Environment["DOTNET_NOLOGO"] = "1";
            }
        }

        if (!string.IsNullOrWhiteSpace(dotnetRoot) && Directory.Exists(dotnetRoot))
        {
            psi.Environment.TryGetValue("PATH", out string? currentPath);
            currentPath ??= string.Empty;
            if (!currentPath.Contains(dotnetRoot, StringComparison.OrdinalIgnoreCase))
            {
                psi.Environment["PATH"] = string.IsNullOrEmpty(currentPath)
                    ? dotnetRoot
                    : $"{dotnetRoot};{currentPath}";
            }
        }
    }

    private static void VerifyConfigureDotnetEnvironment(string repoRoot)
    {
        string expectedDotnet = Path.Combine(repoRoot, ".dotnet");
        if (!Directory.Exists(expectedDotnet))
            return;

        var dummyPsi = new ProcessStartInfo("Kittex.exe") { UseShellExecute = false };
        dummyPsi.Environment.Remove("DOTNET_ROOT");
        dummyPsi.Environment["PATH"] = @"C:\Windows\System32";

        ConfigureDotnetEnvironment(dummyPsi, repoRoot);

        Require(dummyPsi.Environment.TryGetValue("DOTNET_ROOT", out string? configuredRoot) &&
                string.Equals(configuredRoot, expectedDotnet, StringComparison.OrdinalIgnoreCase),
            "ConfigureDotnetEnvironment did not populate DOTNET_ROOT from repoRoot/.dotnet when unset.");
        Require(dummyPsi.Environment.TryGetValue("PATH", out string? configuredPath) &&
                configuredPath is not null &&
                configuredPath.StartsWith(expectedDotnet + ";", StringComparison.OrdinalIgnoreCase),
            "ConfigureDotnetEnvironment did not prepend repoRoot/.dotnet to PATH.");
        Require(dummyPsi.Environment.TryGetValue("DOTNET_MULTILEVEL_LOOKUP", out string? multi) && multi == "0" &&
                dummyPsi.Environment.TryGetValue("DOTNET_NOLOGO", out string? nologo) && nologo == "1",
            "ConfigureDotnetEnvironment did not set DOTNET_MULTILEVEL_LOOKUP=0 and DOTNET_NOLOGO=1.");
    }

    private static async Task<(int ExitCode, byte[] StdoutBytes)> RunProcessAsync(
        string exePath,
        IReadOnlyList<string> args,
        IReadOnlyList<string>? stdinLines,
        string repoRoot)
    {
        var psi = new ProcessStartInfo(exePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        ConfigureDotnetEnvironment(psi, repoRoot);
        foreach (string a in args)
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {exePath}");
        if (stdinLines is not null)
        {
            await using var writer = new StreamWriter(proc.StandardInput.BaseStream, Utf8NoBom, leaveOpen: false);
            foreach (string line in stdinLines)
                await writer.WriteLineAsync(line);
            await writer.FlushAsync();
        }
        else
        {
            proc.StandardInput.Close();
        }

        using var ms = new MemoryStream();
        var copyOut = proc.StandardOutput.BaseStream.CopyToAsync(ms);
        var readErr = proc.StandardError.ReadToEndAsync();
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            throw new TimeoutException($"Process '{exePath}' timed out after 120 seconds.");
        }

        await Task.WhenAll(copyOut, readErr);
        return (proc.ExitCode, ms.ToArray());
    }

    private static bool HasUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    private static void VerifyFindRepoRootFallback(string expectedRepoRoot)
    {
        string outOfTreeDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kittex-OutOfTreeProbe-" + Guid.NewGuid().ToString("N"));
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
            try
            {
                if (Directory.Exists(outOfTreeDir))
                    Directory.Delete(outOfTreeDir, recursive: true);
            }
            catch
            {
            }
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

            var current = new DirectoryInfo(Path.GetFullPath(seed));
            while (current is not null)
            {
                if (File.Exists(Path.Combine(current.FullName, "Kittex.slnx")))
                    return current.FullName;
                current = current.Parent;
            }
        }

        throw new InvalidOperationException(
            $"Could not locate Kittex.slnx from AppContext.BaseDirectory ('{baseDirectory}') or Directory.GetCurrentDirectory ('{currentDirectory}').");
    }

    private static string? FindNewestDesktopExecutable(string repoRoot)
    {
        // Prefer freshly built Release output over untouched artifacts/win-x64/Kittex.exe
        string releaseExe = Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "Kittex.exe");
        if (File.Exists(releaseExe))
            return releaseExe;

        string[] candidates =
        [
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "win-x64", "Kittex.exe"),
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Debug", "net10.0", "Kittex.exe"),
            Path.Combine(repoRoot, "artifacts", "win-x64", "Kittex.exe")
        ];

        return candidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
