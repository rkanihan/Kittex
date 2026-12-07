using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Kittex.E2E.Checks;

public sealed record MockClientSpec(string Stdout, string Stderr = "", int ExitCode = 0);

public sealed record MockCodexApprovalItem(
    string Method,
    string ItemId,
    string? Command = null,
    string? Cwd = null,
    string? Reason = null,
    string? GrantRoot = null,
    string? RequestId = null);

public sealed record MockCodexAppServerSpec(
    IReadOnlyList<MockCodexApprovalItem> Approvals,
    string AssistantReply = "Mock Codex Work turn completed.",
    string VersionBanner = "codex-cli 9.4.2",
    bool FailTurn = false);

public sealed class CliResponse
{
    public required bool Ok { get; init; }
    public required JsonElement Root { get; init; }
    public required JsonElement Data { get; init; }
    public required JsonElement Error { get; init; }
    public required string? ErrorCode { get; init; }
    public required string? ErrorMessage { get; init; }
    public required string RawJson { get; init; }
    public int? ExitCode { get; init; }
    public string Stderr { get; init; } = string.Empty;

    public static CliResponse Parse(string rawLine, int? exitCode = null, string stderr = "")
    {
        if (string.IsNullOrWhiteSpace(rawLine))
        {
            throw new InvalidOperationException(
                $"CLI returned empty stdout (exitCode={exitCode?.ToString() ?? "batch"}). Stderr: {stderr}");
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(rawLine);
            root = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"CLI returned invalid JSON: '{rawLine}' (exitCode={exitCode?.ToString() ?? "batch"}). Stderr: {stderr}",
                ex);
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"CLI JSON root must be an object, got {root.ValueKind}: {rawLine}");
        }

        if (!JsonWire.TryGetProp(root, "ok", out var okProp) ||
            okProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new InvalidOperationException($"CLI JSON envelope missing boolean 'ok' field: {rawLine}");
        }

        var ok = okProp.GetBoolean();
        JsonElement data = default;
        JsonElement error = default;
        string? errorCode = null;
        string? errorMessage = null;

        if (ok)
        {
            if (JsonWire.TryGetProp(root, "data", out var dataProp))
            {
                data = dataProp;
            }
        }
        else
        {
            if (JsonWire.TryGetProp(root, "error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
            {
                error = errProp;
                errorCode = JsonWire.GetString(errProp, "code");
                errorMessage = JsonWire.GetString(errProp, "message");
            }
        }

        return new CliResponse
        {
            Ok = ok,
            Root = root,
            Data = data,
            Error = error,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            RawJson = rawLine,
            ExitCode = exitCode,
            Stderr = stderr
        };
    }
}

public static class CliHarness
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string FindRepoRoot()
    {
        string[] seeds = [Environment.CurrentDirectory, AppContext.BaseDirectory];
        foreach (var seed in seeds)
        {
            if (string.IsNullOrWhiteSpace(seed))
            {
                continue;
            }

            var current = new DirectoryInfo(Path.GetFullPath(seed));
            while (current is not null)
            {
                if (File.Exists(Path.Combine(current.FullName, "Kittex.slnx")))
                {
                    return current.FullName;
                }

                current = current.Parent;
            }
        }

        throw new DirectoryNotFoundException(
            $"Unable to locate repository root containing 'Kittex.slnx' from '{Environment.CurrentDirectory}' or '{AppContext.BaseDirectory}'.");
    }

    public static string ResolveTargetExecutable(string? explicitTarget = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitTarget))
        {
            var fullExplicit = Path.GetFullPath(explicitTarget);
            if (!File.Exists(fullExplicit))
            {
                throw new FileNotFoundException($"Explicit --target executable does not exist: '{fullExplicit}'", fullExplicit);
            }

            return fullExplicit;
        }

        var repoRoot = FindRepoRoot();
        string[] relativeCandidates =
        [
            Path.Combine("src", "Kittex.Desktop", "bin", "Release", "net10.0", "Kittex.exe"),
            Path.Combine("src", "Kittex.Desktop", "bin", "Release", "net10.0", "Kittex.Desktop.exe"),
            Path.Combine("src", "Kittex.Desktop", "bin", "Release", "net10.0", "win-x64", "Kittex.exe"),
            Path.Combine("src", "Kittex.Desktop", "bin", "Release", "net10.0", "win-x64", "Kittex.Desktop.exe"),
            Path.Combine("artifacts", "win-x64", "Kittex.exe")
        ];

        var fullCandidates = relativeCandidates
            .Select(rel => Path.Combine(repoRoot, rel))
            .ToArray();

        var existing = fullCandidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToList();

        if (existing.Count == 0)
        {
            throw new FileNotFoundException(
                $"No target Kittex executable found. Searched: {string.Join(", ", fullCandidates)}");
        }

        return existing[0];
    }

    public static ProcessStartInfo CreateBaseStartInfo(string executablePath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        ConfigureDotnetEnvironment(psi);
        return psi;
    }

    public static void ConfigureDotnetEnvironment(ProcessStartInfo psi)
    {
        var dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (string.IsNullOrWhiteSpace(dotnetRoot))
        {
            try
            {
                var candidate = Path.Combine(FindRepoRoot(), ".dotnet");
                if (Directory.Exists(candidate))
                {
                    dotnetRoot = candidate;
                }
            }
            catch
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(dotnetRoot) && Directory.Exists(dotnetRoot))
        {
            psi.Environment["DOTNET_ROOT"] = dotnetRoot;
            var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            if (!existingPath.Contains(dotnetRoot, StringComparison.OrdinalIgnoreCase))
            {
                psi.Environment["PATH"] = $"{dotnetRoot};{existingPath}";
            }
        }
    }

    public static async Task<CliResponse> RunSingleCommandAsync(
        string targetExe,
        string profileDir,
        string command,
        IReadOnlyDictionary<string, string?>? args,
        TimeSpan timeout,
        IReadOnlyList<string>? prefixArgs = null)
    {
        var psi = CreateBaseStartInfo(targetExe);
        if (prefixArgs is not null)
        {
            foreach (var p in prefixArgs)
            {
                psi.ArgumentList.Add(p);
            }
        }

        psi.ArgumentList.Add("--cli");
        psi.ArgumentList.Add(command);
        psi.ArgumentList.Add("--profile-dir");
        psi.ArgumentList.Add(profileDir);
        psi.ArgumentList.Add("--isolated-vault");

        if (args is not null)
        {
            foreach (var (key, value) in args)
            {
                if (value is null)
                {
                    continue;
                }

                var cliFlag = key.StartsWith("--", StringComparison.Ordinal) ? key : $"--{key}";
                psi.ArgumentList.Add(cliFlag);
                psi.ArgumentList.Add(value);
            }
        }

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start CLI process '{targetExe}'.");
        }

        // Single-command mode takes no stdin; close immediately so child never blocks waiting for EOF.
        try
        {
            process.StandardInput.Close();
        }
        catch
        {
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await TryKillProcessTreeAsync(process).ConfigureAwait(false);
            var partialErr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
            throw new TimeoutException(
                $"CLI single-command '{command}' against '{targetExe}' timed out after {timeout.TotalMilliseconds:F0} ms " +
                "(target binary may be pre-M3 without '--cli' support and blocking on GUI desktop startup). " +
                $"Process tree killed cleanly. Stderr: {partialErr}");
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var exitCode = process.ExitCode;

        var jsonLine = ExtractJsonLine(stdout);
        if (jsonLine is null)
        {
            throw new InvalidOperationException(
                $"CLI command '{command}' exited with code {exitCode} without emitting a JSON envelope on stdout. " +
                $"Stdout: '{stdout}'. Stderr: '{stderr}'.");
        }

        var response = CliResponse.Parse(jsonLine, exitCode, stderr);
        if (response.Ok && exitCode != 0)
        {
            throw new InvalidOperationException(
                $"CLI wire-contract violation on '{command}': response had ok=true but process exited with code {exitCode} (expected 0). Raw: {jsonLine}");
        }

        if (!response.Ok && exitCode != 2)
        {
            throw new InvalidOperationException(
                $"CLI wire-contract violation on '{command}': response had ok=false but process exited with code {exitCode} (expected 2). Raw: {jsonLine}");
        }

        return response;
    }

    public static CliBatchSession StartBatchSession(
        string targetExe,
        string profileDir,
        TimeSpan defaultTimeout,
        IReadOnlyList<string>? prefixArgs = null)
    {
        return new CliBatchSession(targetExe, profileDir, defaultTimeout, prefixArgs);
    }

    public static string? ExtractJsonLine(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var candidate = lines[i].TrimStart('\uFEFF');
            if (candidate.StartsWith('{') && candidate.EndsWith('}'))
            {
                return candidate;
            }
        }

        return lines.Length > 0 ? lines[^1].TrimStart('\uFEFF') : null;
    }

    public static async Task TryKillProcessTreeAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }

        try
        {
            using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public static string CreateMockClientExecutable(
        string parentDirectory,
        string folderName,
        string stdout,
        string stderr = "",
        int exitCode = 0)
    {
        var targetDir = Path.Combine(parentDirectory, folderName);
        Directory.CreateDirectory(targetDir);

        var sourceDir = AppContext.BaseDirectory;
        var assemblyBaseName = typeof(CliHarness).Assembly.GetName().Name ?? "Kittex.E2E.Checks";
        string[] extensions = [".exe", ".dll", ".runtimeconfig.json", ".deps.json"];

        foreach (var ext in extensions)
        {
            var srcFile = Path.Combine(sourceDir, assemblyBaseName + ext);
            if (File.Exists(srcFile))
            {
                File.Copy(srcFile, Path.Combine(targetDir, assemblyBaseName + ext), overwrite: true);
            }
        }

        var exePath = Path.Combine(targetDir, assemblyBaseName + ".exe");
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Expected compiled apphost at '{exePath}' after copying from '{sourceDir}'.", exePath);
        }

        var specJson = JsonSerializer.Serialize(new MockClientSpec(stdout, stderr, exitCode));
        File.WriteAllText(Path.Combine(targetDir, "mock-client.json"), specJson, Utf8NoBom);
        return exePath;
    }

    public static bool TryRunMockVersionIfConfigured(out int exitCode)
    {
        var specPath = Path.Combine(AppContext.BaseDirectory, "mock-client.json");
        if (!File.Exists(specPath))
        {
            exitCode = 0;
            return false;
        }

        var specJson = File.ReadAllText(specPath, Encoding.UTF8);
        var spec = JsonSerializer.Deserialize<MockClientSpec>(
            specJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? new MockClientSpec("1.0.0", "", 0);

        if (!string.IsNullOrEmpty(spec.Stdout))
        {
            Console.Out.WriteLine(spec.Stdout);
            Console.Out.Flush();
        }

        if (!string.IsNullOrEmpty(spec.Stderr))
        {
            Console.Error.WriteLine(spec.Stderr);
            Console.Error.Flush();
        }

        exitCode = spec.ExitCode;
        return true;
    }

    public static (string ExePath, string TracePath) CreateMockCodexAppServerExecutable(
        string parentDirectory,
        string folderName,
        IReadOnlyList<MockCodexApprovalItem> approvals,
        string assistantReply = "Mock Codex Work turn completed.",
        string versionBanner = "codex-cli 9.4.2",
        bool failTurn = false)
    {
        var targetDir = Path.Combine(parentDirectory, folderName);
        Directory.CreateDirectory(targetDir);

        var sourceDir = AppContext.BaseDirectory;
        var assemblyBaseName = typeof(CliHarness).Assembly.GetName().Name ?? "Kittex.E2E.Checks";
        string[] extensions = [".exe", ".dll", ".runtimeconfig.json", ".deps.json"];

        foreach (var ext in extensions)
        {
            var srcFile = Path.Combine(sourceDir, assemblyBaseName + ext);
            if (File.Exists(srcFile))
            {
                File.Copy(srcFile, Path.Combine(targetDir, assemblyBaseName + ext), overwrite: true);
            }
        }

        var exePath = Path.Combine(targetDir, assemblyBaseName + ".exe");
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Expected compiled apphost at '{exePath}' after copying from '{sourceDir}'.", exePath);
        }

        var spec = new MockCodexAppServerSpec(approvals, assistantReply, versionBanner, failTurn);
        var specJson = JsonSerializer.Serialize(spec);
        File.WriteAllText(Path.Combine(targetDir, "mock-codex-appserver.json"), specJson, Utf8NoBom);
        var tracePath = Path.Combine(targetDir, "codex-rpc-trace.json");
        File.WriteAllText(tracePath, "[]", Utf8NoBom);
        return (exePath, tracePath);
    }

    public static bool TryRunMockCodexAppServerIfConfigured(string[] args, out Task<int> runnerTask)
    {
        var specPath = Path.Combine(AppContext.BaseDirectory, "mock-codex-appserver.json");
        if (!File.Exists(specPath))
        {
            runnerTask = Task.FromResult(0);
            return false;
        }

        runnerTask = RunMockCodexAppServerCoreAsync(args, specPath);
        return true;
    }

    private static async Task<int> RunMockCodexAppServerCoreAsync(string[] args, string specPath)
    {
        var specJson = await File.ReadAllTextAsync(specPath, Encoding.UTF8).ConfigureAwait(false);
        var spec = JsonSerializer.Deserialize<MockCodexAppServerSpec>(
            specJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? new MockCodexAppServerSpec([]);

        if (args.Any(static a => a.Equals("--version", StringComparison.OrdinalIgnoreCase) ||
                                 a.Equals("-v", StringComparison.OrdinalIgnoreCase)))
        {
            await Console.Out.WriteLineAsync(spec.VersionBanner).ConfigureAwait(false);
            await Console.Out.FlushAsync().ConfigureAwait(false);
            return 0;
        }

        var tracePath = Path.Combine(Path.GetDirectoryName(specPath)!, "codex-rpc-trace.json");
        var traceEntries = new List<object>();

        using var stdin = new StreamReader(Console.OpenStandardInput(), Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096);
        using var stdout = new StreamWriter(Console.OpenStandardOutput(), Utf8NoBom, bufferSize: 4096)
        {
            NewLine = "\n",
            AutoFlush = true
        };

        async Task SendLineAsync(object payload)
        {
            var json = JsonSerializer.Serialize(payload);
            await stdout.WriteLineAsync(json).ConfigureAwait(false);
            await stdout.FlushAsync().ConfigureAwait(false);
        }

        var activeThreadId = "thr_mock_1";
        var activeTurnId = "turn_mock_1";
        var effectiveCwd = Environment.CurrentDirectory;

        string? rawLine;
        while ((rawLine = await stdin.ReadLineAsync().ConfigureAwait(false)) is not null)
        {
            var trimmed = rawLine.Trim().TrimStart('\uFEFF').Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(trimmed);
            }
            catch (JsonException)
            {
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (!root.TryGetProperty("method", out var methodProp) || methodProp.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var method = methodProp.GetString() ?? string.Empty;
                if (!root.TryGetProperty("id", out var idProp) ||
                    idProp.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                {
                    continue;
                }

                var reqId = idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var numericId)
                    ? (object)numericId
                    : idProp.GetString() ?? "1";

                root.TryGetProperty("params", out var paramsEl);

                switch (method)
                {
                    case "initialize":
                        await SendLineAsync(new
                        {
                            id = reqId,
                            result = new { userAgent = "codex-cli/9.4.2" }
                        }).ConfigureAwait(false);
                        break;

                    case "account/read":
                        await SendLineAsync(new
                        {
                            id = reqId,
                            result = new
                            {
                                requiresOpenaiAuth = true,
                                account = new { type = "chatgpt", planType = "plus", email = "dev@kittex.local" }
                            }
                        }).ConfigureAwait(false);
                        break;

                    case "account/rateLimits/read":
                        await SendLineAsync(new
                        {
                            id = reqId,
                            result = new
                            {
                                ordinaryUsageAllowed = true,
                                rateLimits = new
                                {
                                    planType = "plus",
                                    primary = new { usedPercent = 10, windowDurationMins = 300 },
                                    secondary = new { usedPercent = 2, windowDurationMins = 10080 }
                                }
                            }
                        }).ConfigureAwait(false);
                        break;

                    case "model/list":
                        await SendLineAsync(new
                        {
                            id = reqId,
                            result = new
                            {
                                data = new[]
                                {
                                    new
                                    {
                                        id = "gpt-5-codex",
                                        model = "gpt-5-codex",
                                        displayName = "GPT-5 Codex",
                                        isDefault = true,
                                        inputModalities = new[] { "text", "image" }
                                    }
                                },
                                nextCursor = (string?)null
                            }
                        }).ConfigureAwait(false);
                        break;

                    case "thread/start":
                    {
                        if (paramsEl.ValueKind == JsonValueKind.Object &&
                            JsonWire.GetString(paramsEl, "cwd") is { Length: > 0 } cwdStr)
                        {
                            effectiveCwd = cwdStr;
                        }

                        await SendLineAsync(new
                        {
                            id = reqId,
                            result = new { thread = new { id = activeThreadId } }
                        }).ConfigureAwait(false);
                        break;
                    }

                    case "turn/start":
                    {
                        if (paramsEl.ValueKind == JsonValueKind.Object)
                        {
                            if (JsonWire.GetString(paramsEl, "threadId") is { Length: > 0 } tid)
                            {
                                activeThreadId = tid;
                            }

                            if (JsonWire.GetString(paramsEl, "cwd") is { Length: > 0 } cwd)
                            {
                                effectiveCwd = cwd;
                            }
                        }

                        await SendLineAsync(new
                        {
                            id = reqId,
                            result = new { turn = new { id = activeTurnId, status = "inProgress" } }
                        }).ConfigureAwait(false);

                        for (var idx = 0; idx < spec.Approvals.Count; idx++)
                        {
                            var app = spec.Approvals[idx];
                            object serverReqId = !string.IsNullOrWhiteSpace(app.RequestId)
                                ? app.RequestId!
                                : 701L + idx;

                            object approvalParams = app.Method switch
                            {
                                "execCommandApproval" => new
                                {
                                    conversationId = activeThreadId,
                                    callId = app.ItemId,
                                    command = string.IsNullOrWhiteSpace(app.Command)
                                        ? new[] { "cmd.exe", "/c", "echo", "ok" }
                                        : app.Command.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                                    cwd = app.Cwd ?? effectiveCwd,
                                    reason = app.Reason ?? "Execute command",
                                    grantRoot = app.GrantRoot
                                },
                                "applyPatchApproval" => new
                                {
                                    conversationId = activeThreadId,
                                    callId = app.ItemId,
                                    cwd = app.Cwd ?? effectiveCwd,
                                    reason = app.Reason ?? "Apply file patch",
                                    grantRoot = app.GrantRoot ?? effectiveCwd
                                },
                                _ => new
                                {
                                    threadId = activeThreadId,
                                    turnId = activeTurnId,
                                    itemId = app.ItemId,
                                    command = app.Command,
                                    cwd = app.Cwd ?? effectiveCwd,
                                    reason = app.Reason ?? "Request approval",
                                    grantRoot = app.GrantRoot
                                }
                            };

                            await SendLineAsync(new
                            {
                                id = serverReqId,
                                method = app.Method,
                                @params = approvalParams
                            }).ConfigureAwait(false);

                            string? respLine;
                            while ((respLine = await stdin.ReadLineAsync().ConfigureAwait(false)) is not null)
                            {
                                var respTrim = respLine.Trim().TrimStart('\uFEFF').Trim();
                                if (respTrim.Length == 0)
                                {
                                    continue;
                                }

                                JsonDocument respDoc;
                                try
                                {
                                    respDoc = JsonDocument.Parse(respTrim);
                                }
                                catch (JsonException)
                                {
                                    continue;
                                }

                                using (respDoc)
                                {
                                    var respRoot = respDoc.RootElement;
                                    if (respRoot.ValueKind != JsonValueKind.Object)
                                    {
                                        continue;
                                    }

                                    if (respRoot.TryGetProperty("method", out var innerMethodProp) &&
                                        innerMethodProp.ValueKind == JsonValueKind.String)
                                    {
                                        if (string.Equals(innerMethodProp.GetString(), "turn/interrupt", StringComparison.Ordinal) &&
                                            respRoot.TryGetProperty("id", out var intId))
                                        {
                                            var intIdObj = intId.ValueKind == JsonValueKind.Number && intId.TryGetInt64(out var intNum)
                                                ? (object)intNum
                                                : intId.GetString() ?? "0";
                                            await SendLineAsync(new { id = intIdObj, result = new { } }).ConfigureAwait(false);
                                        }

                                        continue;
                                    }

                                    string? decision = null;
                                    if (respRoot.TryGetProperty("result", out var resProp) && resProp.ValueKind == JsonValueKind.Object)
                                    {
                                        decision = JsonWire.GetString(resProp, "decision");
                                    }

                                    traceEntries.Add(new
                                    {
                                        requestId = serverReqId,
                                        method = app.Method,
                                        itemId = app.ItemId,
                                        decision
                                    });
                                    await File.WriteAllTextAsync(tracePath, JsonSerializer.Serialize(traceEntries), Utf8NoBom).ConfigureAwait(false);
                                    break;
                                }
                            }
                        }

                        if (spec.FailTurn)
                        {
                            await SendLineAsync(new
                            {
                                method = "turn/completed",
                                @params = new
                                {
                                    threadId = activeThreadId,
                                    turn = new
                                    {
                                        id = activeTurnId,
                                        status = "failed",
                                        items = Array.Empty<object>(),
                                        error = new { message = "Simulated Codex turn failure" }
                                    }
                                }
                            }).ConfigureAwait(false);
                            break;
                        }

                        await SendLineAsync(new
                        {
                            method = "item/agentMessage/delta",
                            @params = new
                            {
                                threadId = activeThreadId,
                                turnId = activeTurnId,
                                itemId = "msg_mock_1",
                                delta = spec.AssistantReply
                            }
                        }).ConfigureAwait(false);

                        await SendLineAsync(new
                        {
                            method = "thread/tokenUsage/updated",
                            @params = new
                            {
                                threadId = activeThreadId,
                                turnId = activeTurnId,
                                tokenUsage = new { last = new { inputTokens = 24, outputTokens = 8 } }
                            }
                        }).ConfigureAwait(false);

                        await SendLineAsync(new
                        {
                            method = "turn/completed",
                            @params = new
                            {
                                threadId = activeThreadId,
                                turn = new
                                {
                                    id = activeTurnId,
                                    status = "completed",
                                    items = Array.Empty<object>(),
                                    error = (object?)null
                                }
                            }
                        }).ConfigureAwait(false);
                        break;
                    }

                    default:
                        await SendLineAsync(new
                        {
                            id = reqId,
                            result = new { }
                        }).ConfigureAwait(false);
                        break;
                }
            }
        }

        return 0;
    }

    public static async Task<int> RunMockWorkerCommandAsync(string[] args)
    {
        Console.InputEncoding = Utf8NoBom;
        Console.OutputEncoding = Utf8NoBom;

        var exitCode = 0;
        var sleepMs = 0;
        Process? spawnedChild = null;

        try
        {
            for (var i = 1; i < args.Length; i++)
            {
                var flag = args[i];
                if (flag.Equals("--echo", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    await Console.Out.WriteLineAsync(args[++i]).ConfigureAwait(false);
                    await Console.Out.FlushAsync().ConfigureAwait(false);
                }
                else if (flag.Equals("--stderr", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    await Console.Error.WriteLineAsync(args[++i]).ConfigureAwait(false);
                    await Console.Error.FlushAsync().ConfigureAwait(false);
                }
                else if (flag.Equals("--print-cwd", StringComparison.OrdinalIgnoreCase))
                {
                    await Console.Out.WriteLineAsync($"CWD={Environment.CurrentDirectory}").ConfigureAwait(false);
                    await Console.Out.FlushAsync().ConfigureAwait(false);
                }
                else if (flag.Equals("--write-file", StringComparison.OrdinalIgnoreCase) && i + 2 < args.Length)
                {
                    var relOrFull = args[++i];
                    var content = args[++i];
                    var fullTarget = Path.IsPathRooted(relOrFull)
                        ? Path.GetFullPath(relOrFull)
                        : Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, relOrFull));
                    var dir = Path.GetDirectoryName(fullTarget);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    await File.WriteAllTextAsync(fullTarget, content, Utf8NoBom).ConfigureAwait(false);
                }
                else if (flag.Equals("--emit-bytes", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var byteCount) && byteCount > 0)
                    {
                        var pattern = "MOCK_FLOOD_0123456789ABCDEF_LINE\n"u8.ToArray();
                        using var stdoutStream = Console.OpenStandardOutput();
                        var remaining = byteCount;
                        while (remaining > 0)
                        {
                            var chunk = Math.Min(remaining, pattern.Length);
                            await stdoutStream.WriteAsync(pattern.AsMemory(0, chunk)).ConfigureAwait(false);
                            remaining -= chunk;
                        }

                        await stdoutStream.FlushAsync().ConfigureAwait(false);
                    }
                }
                else if (flag.Equals("--pid-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    var pidPath = Path.GetFullPath(args[++i]);
                    var pidDir = Path.GetDirectoryName(pidPath);
                    if (!string.IsNullOrEmpty(pidDir))
                    {
                        Directory.CreateDirectory(pidDir);
                    }

                    var tmpPidPath = pidPath + ".tmp";
                    var pidBytes = Utf8NoBom.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
                    await using (var pidStream = new FileStream(
                        tmpPidPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.ReadWrite))
                    {
                        await pidStream.WriteAsync(pidBytes).ConfigureAwait(false);
                        await pidStream.FlushAsync().ConfigureAwait(false);
                    }

                    File.Move(tmpPidPath, pidPath, overwrite: true);
                }
                else if (flag.Equals("--spawn-child", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    var childPidFile = Path.GetFullPath(args[++i]);
                    var childDir = Path.GetDirectoryName(childPidFile);
                    if (!string.IsNullOrEmpty(childDir))
                    {
                        Directory.CreateDirectory(childDir);
                    }

                    var selfExe = Program.GetSelfExecutablePath();
                    var childPsi = new ProcessStartInfo
                    {
                        FileName = selfExe,
                        CreateNoWindow = true,
                        UseShellExecute = false
                    };
                    ConfigureDotnetEnvironment(childPsi);
                    childPsi.ArgumentList.Add("--mock-worker");
                    childPsi.ArgumentList.Add("--pid-file");
                    childPsi.ArgumentList.Add(childPidFile);
                    childPsi.ArgumentList.Add("--sleep-ms");
                    childPsi.ArgumentList.Add("30000");

                    spawnedChild = Process.Start(childPsi);
                    try
                    {
                        _ = await TestContext.WaitForPidFileStaticAsync(childPidFile, TimeSpan.FromMilliseconds(2500)).ConfigureAwait(false);
                    }
                    catch (TestAssertionException)
                    {
                    }
                }
                else if (flag.Equals("--sleep-ms", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    _ = int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out sleepMs);
                }
                else if (flag.Equals("--exit-code", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    _ = int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out exitCode);
                }
            }

            if (sleepMs > 0)
            {
                await Task.Delay(sleepMs).ConfigureAwait(false);
            }

            return exitCode;
        }
        finally
        {
            spawnedChild?.Dispose();
        }
    }

    public static async Task<int> RunMockCliResponderAsync(string[] args)
    {
        Console.InputEncoding = Utf8NoBom;
        Console.OutputEncoding = Utf8NoBom;

        var cliIdx = Array.FindIndex(args, static a => a.Equals("--cli", StringComparison.OrdinalIgnoreCase));
        if (cliIdx < 0 || cliIdx + 1 >= args.Length)
        {
            Console.Out.WriteLine("""{"ok":false,"error":{"code":"missing_command","message":"Missing --cli command"}}""");
            return 2;
        }

        var modeOrCmd = args[cliIdx + 1];
        string? profileDir = null;
        for (var i = 0; i + 1 < args.Length; i++)
        {
            if (args[i].Equals("--profile-dir", StringComparison.OrdinalIgnoreCase))
            {
                profileDir = args[i + 1];
                break;
            }
        }

        if (modeOrCmd.Equals("batch", StringComparison.OrdinalIgnoreCase))
        {
            FileStream? profileLock = null;
            if (!string.IsNullOrWhiteSpace(profileDir))
            {
                Directory.CreateDirectory(profileDir);
                var lockPath = Path.Combine(profileDir, "conversations.db.lock");
                try
                {
                    profileLock = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException ex)
                {
                    var lockErr = JsonSerializer.Serialize(new
                    {
                        ok = false,
                        error = new
                        {
                            code = "profile_locked",
                            message = ex.Message
                        }
                    });
                    await Console.Out.WriteLineAsync(lockErr).ConfigureAwait(false);
                    await Console.Out.FlushAsync().ConfigureAwait(false);
                    return 2;
                }

                var vaultPath = Path.Combine(profileDir, "test-vault.bin");
                if (!File.Exists(vaultPath))
                {
                    await File.WriteAllBytesAsync(vaultPath, "DPAPI_MOCK_CIPHERTEXT_BLOB_V1"u8.ToArray()).ConfigureAwait(false);
                }
            }

            using (profileLock)
            {
                string? line;
                while ((line = await Console.In.ReadLineAsync().ConfigureAwait(false)) is not null)
                {
                    line = line.TrimStart('\uFEFF').Trim();
                    if (line.Length == 0)
                    {
                        continue;
                    }

                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var cmd = JsonWire.GetString(root, "command") ?? "unknown";
                    JsonWire.TryGetProp(root, "args", out var cmdArgs);

                    if (cmd.Equals("mock-hang", StringComparison.OrdinalIgnoreCase))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                        return 0;
                    }

                    if (cmd.Equals("mock-fail", StringComparison.OrdinalIgnoreCase))
                    {
                        var errResp = JsonSerializer.Serialize(new
                        {
                            ok = false,
                            error = new
                            {
                                code = "mock_batch_error",
                                message = "Simulated batch domain error"
                            }
                        });
                        await Console.Out.WriteLineAsync(errResp).ConfigureAwait(false);
                        await Console.Out.FlushAsync().ConfigureAwait(false);
                        continue;
                    }

                    var echoVal = cmdArgs.ValueKind == JsonValueKind.Object
                        ? JsonWire.GetString(cmdArgs, "value", "prompt") ?? "ack"
                        : "ack";

                    var okResp = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        data = new
                        {
                            command = cmd,
                            echo = echoVal
                        }
                    });
                    await Console.Out.WriteLineAsync(okResp).ConfigureAwait(false);
                    await Console.Out.FlushAsync().ConfigureAwait(false);
                }
            }

            return 0;
        }

        if (!string.IsNullOrWhiteSpace(profileDir))
        {
            Directory.CreateDirectory(profileDir);
            var lockPath = Path.Combine(profileDir, "conversations.db.lock");
            try
            {
                using var singleLock = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex)
            {
                var lockErr = JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = new
                    {
                        code = "profile_locked",
                        message = ex.Message
                    }
                });
                await Console.Out.WriteLineAsync(lockErr).ConfigureAwait(false);
                await Console.Out.FlushAsync().ConfigureAwait(false);
                return 2;
            }

            var vaultPath = Path.Combine(profileDir, "test-vault.bin");
            if (!File.Exists(vaultPath))
            {
                await File.WriteAllBytesAsync(vaultPath, "DPAPI_MOCK_CIPHERTEXT_BLOB_V1"u8.ToArray()).ConfigureAwait(false);
            }
        }

        if (modeOrCmd.Equals("mock-hang", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            return 0;
        }

        if (modeOrCmd.Equals("mock-fail", StringComparison.OrdinalIgnoreCase))
        {
            await Console.Out.WriteLineAsync(
                """{"ok":false,"error":{"code":"mock_single_error","message":"Simulated single-command failure"}}""").ConfigureAwait(false);
            await Console.Out.FlushAsync().ConfigureAwait(false);
            return 2;
        }

        string? parsedValue = null;
        for (var i = cliIdx + 2; i + 1 < args.Length; i++)
        {
            if (args[i].Equals("--value", StringComparison.OrdinalIgnoreCase))
            {
                parsedValue = args[i + 1];
            }
        }

        var singleOk = JsonSerializer.Serialize(new
        {
            ok = true,
            data = new
            {
                command = modeOrCmd,
                echo = parsedValue ?? "single-ack"
            }
        });
        await Console.Out.WriteLineAsync(singleOk).ConfigureAwait(false);
        await Console.Out.FlushAsync().ConfigureAwait(false);
        return 0;
    }
}

public sealed class CliBatchSession : IAsyncDisposable, IDisposable
{
    private readonly Process _process;
    private readonly string _targetExe;
    private readonly TimeSpan _defaultTimeout;
    private readonly Task<string> _stderrTask;
    private bool _disposed;

    public CliBatchSession(
        string targetExe,
        string profileDir,
        TimeSpan defaultTimeout,
        IReadOnlyList<string>? prefixArgs = null)
    {
        _targetExe = targetExe;
        _defaultTimeout = defaultTimeout;

        var psi = CliHarness.CreateBaseStartInfo(targetExe);
        if (prefixArgs is not null)
        {
            foreach (var p in prefixArgs)
            {
                psi.ArgumentList.Add(p);
            }
        }

        psi.ArgumentList.Add("--cli");
        psi.ArgumentList.Add("batch");
        psi.ArgumentList.Add("--profile-dir");
        psi.ArgumentList.Add(profileDir);
        psi.ArgumentList.Add("--isolated-vault");

        _process = new Process { StartInfo = psi };
        if (!_process.Start())
        {
            throw new InvalidOperationException($"Failed to start CLI batch session for '{targetExe}'.");
        }

        _stderrTask = _process.StandardError.ReadToEndAsync();
    }

    public bool HasExited => _process.HasExited;

    public async Task<CliResponse> SendAsync(
        string command,
        IReadOnlyDictionary<string, string?>? args = null,
        TimeSpan? timeoutOverride = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var filteredArgs = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (args is not null)
        {
            foreach (var (k, v) in args)
            {
                if (v is not null)
                {
                    var normalizedFlag = k.StartsWith("--", StringComparison.Ordinal) ? k[2..] : k;
                    filteredArgs[normalizedFlag] = v;
                }
            }
        }

        var payload = JsonSerializer.Serialize(new
        {
            command,
            args = filteredArgs
        });

        var timeout = timeoutOverride ?? _defaultTimeout;
        using var cts = new CancellationTokenSource(timeout);

        try
        {
            await _process.StandardInput.WriteLineAsync(payload.AsMemory(), cts.Token).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);

            while (true)
            {
                var responseLine = await _process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                if (responseLine is null)
                {
                    var err = _stderrTask.IsCompletedSuccessfully ? _stderrTask.Result : string.Empty;
                    var exitInfo = _process.HasExited ? $"exited with code {_process.ExitCode}" : "closed stdout";
                    throw new InvalidOperationException(
                        $"CLI batch process '{_targetExe}' {exitInfo} before responding to '{command}'. Stderr: {err}");
                }

                var trimmed = responseLine.TrimStart('\uFEFF').Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (trimmed.StartsWith('{'))
                {
                    return CliResponse.Parse(trimmed);
                }
            }
        }
        catch (OperationCanceledException)
        {
            await CliHarness.TryKillProcessTreeAsync(_process).ConfigureAwait(false);
            var partialErr = _stderrTask.IsCompletedSuccessfully ? _stderrTask.Result : string.Empty;
            throw new TimeoutException(
                $"CLI batch command '{command}' against '{_targetExe}' timed out after {timeout.TotalMilliseconds:F0} ms " +
                "(target binary may be pre-M3 without '--cli' support and blocking on GUI desktop startup). " +
                $"Process tree killed cleanly. Stderr: {partialErr}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (!_process.HasExited)
            {
                try
                {
                    _process.StandardInput.Close();
                }
                catch
                {
                }

                using var exitCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    await _process.WaitForExitAsync(exitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    await CliHarness.TryKillProcessTreeAsync(_process).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            try
            {
                if (!_process.HasExited)
                {
                    await CliHarness.TryKillProcessTreeAsync(_process).ConfigureAwait(false);
                }
            }
            catch
            {
            }

            try
            {
                await _stderrTask.WaitAsync(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            }
            catch
            {
            }

            _process.Dispose();
        }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
