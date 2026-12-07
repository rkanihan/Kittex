using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Kittex.Core;

public enum ClientAvailability
{
    Available,
    Missing,
    IncompatibleVersion,
    ProbeFailed
}

public sealed record ClientStatusReport(
    string ClientKind,
    ClientAvailability Availability,
    string? DetectedVersion,
    string MinimumVersion,
    string StatusMessage,
    string FallbackGuidance,
    string? PreservedWorkspacePath,
    string RouteBadge);

public sealed record ProcessExecutionResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false,
    bool NotFound = false);

public interface IProcessRunner
{
    Task<ProcessExecutionResult> RunAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        TimeSpan timeout,
        CancellationToken cancellationToken = default);
}

public sealed record ClientLaunchDescriptor(
    string ClientKind,
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    ConnectionAccessKind AccessKind,
    string RouteBadge,
    bool UsesVendorCredentialStore);

public sealed partial class ExternalClientManager
{
    public const string CodexClientKind = "codex";
    public const string ClaudeCodeClientKind = "claude-code";
    public const string MinimumCodexVersion = "0.1.0";
    public const string MinimumClaudeCodeVersion = "0.2.0";

    private static readonly IReadOnlyDictionary<string, string> EmptyEnvironment =
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(StringComparer.Ordinal));

    private static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(5);

    private readonly IProcessRunner _processRunner;
    private readonly TimeSpan _probeTimeout;

    public ExternalClientManager(IProcessRunner? processRunner = null, TimeSpan? probeTimeout = null)
    {
        _processRunner = processRunner ?? DefaultProcessRunner.Instance;
        _probeTimeout = probeTimeout is { TotalMilliseconds: > 0 } valid ? valid : DefaultProbeTimeout;
    }

    public static string GetRouteBadge(ConnectionAccessKind kind) => kind switch
    {
        ConnectionAccessKind.NativeChat => "Native chat",
        ConnectionAccessKind.SubscriptionSession => "Subscription session",
        ConnectionAccessKind.ExternalHandoff => "External handoff",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static string FormatAvailability(ClientAvailability availability) => availability switch
    {
        ClientAvailability.Available => "available",
        ClientAvailability.Missing => "missing",
        ClientAvailability.IncompatibleVersion => "incompatible_version",
        ClientAvailability.ProbeFailed => "probe_failed",
        _ => throw new ArgumentOutOfRangeException(nameof(availability))
    };

    public ClientStatusReport InspectClient(
        string clientKind,
        string? selectedWorkspacePath,
        string? customExecutablePath = null) =>
        InspectClientAsync(clientKind, selectedWorkspacePath, customExecutablePath, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

    public async Task<ClientStatusReport> InspectClientAsync(
        string clientKind,
        string? selectedWorkspacePath,
        string? customExecutablePath = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (normalizedKind, defaultCommand, minimumVersion, accessKind, displayTitle, installGuidance, firstPartyFallback) =
            ResolveClientMetadata(clientKind);

        string routeBadge = GetRouteBadge(accessKind);
        string executable = string.IsNullOrWhiteSpace(customExecutablePath)
            ? defaultCommand
            : customExecutablePath.Trim();

        ProcessExecutionResult result;
        try
        {
            result = await _processRunner.RunAsync(
                executable,
                ["--version"],
                workingDirectory: null,
                _probeTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (IsMissingExecutableException(error))
        {
            result = new ProcessExecutionResult(-1, "", error.Message, TimedOut: false, NotFound: true);
        }
        catch (Exception)
        {
            return new ClientStatusReport(
                ClientKind: normalizedKind,
                Availability: ClientAvailability.ProbeFailed,
                DetectedVersion: null,
                MinimumVersion: minimumVersion,
                StatusMessage: $"{displayTitle} could not be inspected with --version.",
                FallbackGuidance: firstPartyFallback,
                PreservedWorkspacePath: selectedWorkspacePath,
                RouteBadge: routeBadge);
        }

        if (result.NotFound)
        {
            return new ClientStatusReport(
                ClientKind: normalizedKind,
                Availability: ClientAvailability.Missing,
                DetectedVersion: null,
                MinimumVersion: minimumVersion,
                StatusMessage: $"{displayTitle} is not installed or could not be found on PATH.",
                FallbackGuidance: $"{installGuidance} {firstPartyFallback}",
                PreservedWorkspacePath: selectedWorkspacePath,
                RouteBadge: routeBadge);
        }

        if (result.TimedOut)
        {
            return new ClientStatusReport(
                ClientKind: normalizedKind,
                Availability: ClientAvailability.ProbeFailed,
                DetectedVersion: null,
                MinimumVersion: minimumVersion,
                StatusMessage: $"{displayTitle} timed out while reporting its version.",
                FallbackGuidance: firstPartyFallback,
                PreservedWorkspacePath: selectedWorkspacePath,
                RouteBadge: routeBadge);
        }

        if (result.ExitCode != 0)
        {
            return new ClientStatusReport(
                ClientKind: normalizedKind,
                Availability: ClientAvailability.ProbeFailed,
                DetectedVersion: null,
                MinimumVersion: minimumVersion,
                StatusMessage: $"{displayTitle} exited with code {result.ExitCode} during version check.",
                FallbackGuidance: firstPartyFallback,
                PreservedWorkspacePath: selectedWorkspacePath,
                RouteBadge: routeBadge);
        }

        string combinedOutput = string.IsNullOrWhiteSpace(result.StandardOutput)
            ? result.StandardError
            : result.StandardOutput;

        if (!TryExtractSemanticVersion(combinedOutput, out var detectedVersion, out var normalizedVersionText))
        {
            return new ClientStatusReport(
                ClientKind: normalizedKind,
                Availability: ClientAvailability.ProbeFailed,
                DetectedVersion: null,
                MinimumVersion: minimumVersion,
                StatusMessage: $"{displayTitle} returned an unrecognized version string.",
                FallbackGuidance: firstPartyFallback,
                PreservedWorkspacePath: selectedWorkspacePath,
                RouteBadge: routeBadge);
        }

        var minimumParsed = ParseThreePartVersion(minimumVersion);
        if (detectedVersion < minimumParsed)
        {
            return new ClientStatusReport(
                ClientKind: normalizedKind,
                Availability: ClientAvailability.IncompatibleVersion,
                DetectedVersion: normalizedVersionText,
                MinimumVersion: minimumVersion,
                StatusMessage: $"{displayTitle} {normalizedVersionText} is older than the minimum supported version {minimumVersion}.",
                FallbackGuidance: $"Update {displayTitle} to {minimumVersion} or newer. {firstPartyFallback}",
                PreservedWorkspacePath: selectedWorkspacePath,
                RouteBadge: routeBadge);
        }

        return new ClientStatusReport(
            ClientKind: normalizedKind,
            Availability: ClientAvailability.Available,
            DetectedVersion: normalizedVersionText,
            MinimumVersion: minimumVersion,
            StatusMessage: $"{displayTitle} {normalizedVersionText} is ready ({routeBadge}).",
            FallbackGuidance: firstPartyFallback,
            PreservedWorkspacePath: selectedWorkspacePath,
            RouteBadge: routeBadge);
    }

    public static ClientLaunchDescriptor BuildCodexManagedSessionLaunch(
        string? selectedWorkspacePath,
        string? customExecutablePath = null)
    {
        string executable = string.IsNullOrWhiteSpace(customExecutablePath) ? "codex" : customExecutablePath.Trim();
        return new ClientLaunchDescriptor(
            ClientKind: CodexClientKind,
            ExecutablePath: executable,
            Arguments: ["app-server"],
            WorkingDirectory: selectedWorkspacePath,
            EnvironmentVariables: EmptyEnvironment,
            AccessKind: ConnectionAccessKind.SubscriptionSession,
            RouteBadge: GetRouteBadge(ConnectionAccessKind.SubscriptionSession),
            UsesVendorCredentialStore: true);
    }

    public static ClientLaunchDescriptor BuildClaudeCodeHandoffLaunch(
        string? selectedWorkspacePath,
        string? customExecutablePath = null)
    {
        string executable = string.IsNullOrWhiteSpace(customExecutablePath) ? "claude" : customExecutablePath.Trim();
        return new ClientLaunchDescriptor(
            ClientKind: ClaudeCodeClientKind,
            ExecutablePath: executable,
            Arguments: [],
            WorkingDirectory: selectedWorkspacePath,
            EnvironmentVariables: EmptyEnvironment,
            AccessKind: ConnectionAccessKind.ExternalHandoff,
            RouteBadge: GetRouteBadge(ConnectionAccessKind.ExternalHandoff),
            UsesVendorCredentialStore: true);
    }

    public static SessionLifecycleState ParseLifecycleAction(string action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        return action.Trim().ToLowerInvariant() switch
        {
            "activate" => SessionLifecycleState.Active,
            "cancel" => SessionLifecycleState.Cancelled,
            "expire" => SessionLifecycleState.Expired,
            "revoke" => SessionLifecycleState.Revoked,
            "exhaust-quota" or "exhaust_quota" => SessionLifecycleState.QuotaExhausted,
            "remove" or "sign-out" or "sign_out" => SessionLifecycleState.SignedOut,
            _ => throw new ArgumentException($"Unsupported connection lifecycle action '{action}'.", nameof(action))
        };
    }

    public static ChatConnection TransitionLifecycle(ChatConnection connection, string action)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var nextState = ParseLifecycleAction(action);
        return connection with { LifecycleState = nextState };
    }

    public static (SessionLifecycleState LifecycleState, bool Removed, ChatConnection? Connection) ApplyLifecycleAction(
        ChatStore store,
        string connectionId,
        string action)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);

        string normalizedAction = action.Trim().ToLowerInvariant();
        if (normalizedAction == "remove")
        {
            bool existed = store.RemoveConnection(connectionId);
            if (!existed)
                throw new InvalidOperationException("The account no longer exists.");
            return (SessionLifecycleState.SignedOut, Removed: true, Connection: null);
        }

        var nextState = ParseLifecycleAction(normalizedAction);
        var updated = store.UpdateConnectionLifecycle(connectionId, nextState);
        return (updated.LifecycleState, Removed: false, Connection: updated);
    }

    public static string NormalizeClientKind(string clientKind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientKind);
        return clientKind.Trim().ToLowerInvariant() switch
        {
            "codex" => CodexClientKind,
            "claude-code" or "claude_code" or "claude" => ClaudeCodeClientKind,
            _ => throw new ArgumentException($"Unsupported external client kind '{clientKind}'.", nameof(clientKind))
        };
    }

    private static (
        string NormalizedKind,
        string DefaultCommand,
        string MinimumVersion,
        ConnectionAccessKind AccessKind,
        string DisplayTitle,
        string InstallGuidance,
        string FirstPartyFallback) ResolveClientMetadata(string clientKind)
    {
        string normalized = NormalizeClientKind(clientKind);
        return normalized == CodexClientKind
            ? (
                NormalizedKind: CodexClientKind,
                DefaultCommand: "codex",
                MinimumVersion: MinimumCodexVersion,
                AccessKind: ConnectionAccessKind.SubscriptionSession,
                DisplayTitle: "OpenAI Codex CLI",
                InstallGuidance: "Install the official OpenAI Codex CLI (`npm install -g @openai/codex`) or configure its executable path.",
                FirstPartyFallback: "Use an OpenAI Responses API key in Native chat or open https://chatgpt.com directly.")
            : (
                NormalizedKind: ClaudeCodeClientKind,
                DefaultCommand: "claude",
                MinimumVersion: MinimumClaudeCodeVersion,
                AccessKind: ConnectionAccessKind.ExternalHandoff,
                DisplayTitle: "Anthropic Claude Code",
                InstallGuidance: "Install the official Anthropic Claude Code client (`npm install -g @anthropic-ai/claude-code`) or configure its executable path.",
                FirstPartyFallback: "Open the official Claude Code client directly or use a Claude Console API key in Native chat.");
    }

    private static bool IsMissingExecutableException(Exception error) =>
        error is FileNotFoundException or DirectoryNotFoundException ||
        (error is Win32Exception win32 && win32.NativeErrorCode is 2 or 3);

    private static Version ParseThreePartVersion(string versionText)
    {
        var parts = versionText.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int major = int.Parse(parts[0], CultureInfo.InvariantCulture);
        int minor = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0;
        int patch = parts.Length > 2 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 0;
        return new Version(major, minor, patch);
    }

    internal static bool TryExtractSemanticVersion(
        string? rawOutput,
        out Version parsedVersion,
        out string normalizedVersion)
    {
        parsedVersion = new Version(0, 0, 0);
        normalizedVersion = "";
        if (string.IsNullOrWhiteSpace(rawOutput))
            return false;

        var match = SemanticVersionPattern().Match(rawOutput);
        if (!match.Success)
            return false;

        if (!int.TryParse(match.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int major) ||
            !int.TryParse(match.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int minor))
        {
            return false;
        }

        int patch = 0;
        if (match.Groups["patch"].Success &&
            !int.TryParse(match.Groups["patch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out patch))
        {
            return false;
        }

        parsedVersion = new Version(major, minor, patch);
        normalizedVersion = string.Create(CultureInfo.InvariantCulture, $"{major}.{minor}.{patch}");
        return true;
    }

    [GeneratedRegex(@"(?<![\d.])v?(?<major>\d+)\.(?<minor>\d+)(?:\.(?<patch>\d+))?", RegexOptions.CultureInvariant)]
    private static partial Regex SemanticVersionPattern();

    private sealed class DefaultProcessRunner : IProcessRunner
    {
        public static readonly DefaultProcessRunner Instance = new();

        public async Task<ProcessExecutionResult> RunAsync(
            string executable,
            IReadOnlyList<string> arguments,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(executable);
            ArgumentNullException.ThrowIfNull(arguments);

            var resolved = ResolveWindowsExecutable(executable, arguments);
            if (resolved.MissingExplicitFile)
                return new ProcessExecutionResult(-1, "", "Executable file does not exist.", TimedOut: false, NotFound: true);
            if (resolved.InvalidBatchCommand)
                return new ProcessExecutionResult(-1, "", "Batch shim path or arguments contained disallowed shell characters.", TimedOut: false, NotFound: false);

            var startInfo = new ProcessStartInfo
            {
                FileName = resolved.FileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
                startInfo.WorkingDirectory = workingDirectory;

            if (resolved.BatchShimPath is not null)
                startInfo.Environment[CmdBatchShimEnvVar] = resolved.BatchShimPath;

            if (resolved.CmdBatchArguments is not null)
            {
                startInfo.Arguments = resolved.CmdBatchArguments;
            }
            else
            {
                foreach (var arg in arguments)
                    startInfo.ArgumentList.Add(arg);
            }

            using var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                    return new ProcessExecutionResult(-1, "", "Failed to start process.", TimedOut: false, NotFound: false);
            }
            catch (Exception error) when (IsMissingExecutableException(error))
            {
                return new ProcessExecutionResult(-1, "", error.Message, TimedOut: false, NotFound: true);
            }

            var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKillProcessTree(process);
                return new ProcessExecutionResult(-1, "", "Process timed out.", TimedOut: true, NotFound: false);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                throw;
            }

            string stdout = await stdoutTask.ConfigureAwait(false);
            string stderr = await stderrTask.ConfigureAwait(false);
            return new ProcessExecutionResult(process.ExitCode, stdout, stderr, TimedOut: false, NotFound: false);
        }

        private const string CmdBatchShimEnvVar = "__KITTEX_CMD_SHIM";

        private readonly record struct ResolvedProcessCommand(
            string FileName,
            string? CmdBatchArguments,
            string? BatchShimPath,
            bool MissingExplicitFile,
            bool InvalidBatchCommand = false);

        private static ResolvedProcessCommand ResolveWindowsExecutable(
            string executable,
            IReadOnlyList<string> arguments)
        {
            if (!OperatingSystem.IsWindows())
                return new(executable, null, null, MissingExplicitFile: false);

            if (!IsSafeBatchShimPath(executable))
                return new(executable, null, null, MissingExplicitFile: false, InvalidBatchCommand: true);

            bool hasPathSeparator = executable.Contains(Path.DirectorySeparatorChar) ||
                                    executable.Contains(Path.AltDirectorySeparatorChar) ||
                                    Path.IsPathRooted(executable);
            if (hasPathSeparator)
            {
                if (!File.Exists(executable))
                    return new(executable, null, null, MissingExplicitFile: true);

                if (IsBatchShim(executable))
                {
                    if (!IsSafeBatchShimPath(executable) || !AllArgumentsSafeForCmd(arguments))
                        return new(executable, null, null, MissingExplicitFile: false, InvalidBatchCommand: true);

                    return new(GetComSpec(), BuildCmdBatchArguments(arguments), executable, MissingExplicitFile: false);
                }

                return new(executable, null, null, MissingExplicitFile: false);
            }

            string? pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (!string.IsNullOrWhiteSpace(pathEnv))
            {
                bool hasExtension = Path.HasExtension(executable);
                string[] extensions = hasExtension ? [""] : [".exe", ".cmd", ".bat"];

                foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string dir = rawDir.Trim().Trim('"');
                    if (dir.Length == 0)
                        continue;

                    foreach (var ext in extensions)
                    {
                        try
                        {
                            string candidate = Path.Combine(dir, executable + ext);
                            if (!File.Exists(candidate))
                                continue;

                            if (IsBatchShim(candidate))
                            {
                                if (IsSafeBatchShimPath(candidate) && AllArgumentsSafeForCmd(arguments))
                                    return new(GetComSpec(), BuildCmdBatchArguments(arguments), candidate, MissingExplicitFile: false);
                                continue;
                            }

                            return new(candidate, null, null, MissingExplicitFile: false);
                        }
                        catch (ArgumentException)
                        {
                        }
                    }
                }
            }

            return new(executable, null, null, MissingExplicitFile: false);
        }

        private static bool IsBatchShim(string path) =>
            path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        private static bool IsSafeBatchShimPath(string path) =>
            !string.IsNullOrWhiteSpace(path) && path.IndexOfAny(['"', '\r', '\n', '\0']) < 0;

        private static string BuildCmdBatchArguments(IReadOnlyList<string> arguments) =>
            arguments.Count == 0
                ? $"/d /v:off /s /c \"\"%{CmdBatchShimEnvVar}%\"\""
                : $"/d /v:off /s /c \"\"%{CmdBatchShimEnvVar}%\" {string.Join(' ', arguments)}\"";

        private static bool AllArgumentsSafeForCmd(IReadOnlyList<string> arguments) =>
            arguments.All(arg => arg.Length > 0 && arg.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '='));

        private static string GetComSpec() =>
            Path.Combine(Environment.SystemDirectory, "cmd.exe");

        private static void TryKillProcessTree(Process process)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch (Exception)
            {
            }
        }
    }
}

public sealed record DestinationSwitchPreview(
    bool RequiresExplicitConfirmation,
    string DestinationConnectionId,
    string DestinationDisplayName,
    string DestinationProvider,
    string DestinationOrigin,
    BillingProfileKind DestinationBillingKind,
    string DataDestinationLabel,
    string CostAndPrivacySummary,
    int SharedContextTurnCount,
    bool BlocksAutomaticPaidFallback);

public static class DestinationSwitchInspector
{
    public static DestinationSwitchPreview Evaluate(
        ChatConnection? current,
        ChatConnection target,
        bool currentQuotaExhausted,
        int sharedTurnCount)
    {
        ArgumentNullException.ThrowIfNull(target);

        int clampedTurns = Math.Max(0, sharedTurnCount);
        bool effectiveQuotaExhausted = currentQuotaExhausted ||
                                       current?.LifecycleState == SessionLifecycleState.QuotaExhausted;

        string targetOrigin = ResolveDestinationOrigin(target);
        string? currentOrigin = current is null ? null : ResolveDestinationOrigin(current);

        bool targetIsPaidApi = target.BillingKind is BillingProfileKind.WorkApi or BillingProfileKind.PersonalApi;
        bool blocksAutomaticPaidFallback = effectiveQuotaExhausted && targetIsPaidApi;

        bool switchingPersonalAndWork = current is not null &&
            ((current.BillingKind == BillingProfileKind.PersonalSubscription && target.BillingKind == BillingProfileKind.WorkApi) ||
             (current.BillingKind == BillingProfileKind.WorkApi && target.BillingKind == BillingProfileKind.PersonalSubscription));

        bool switchingAccountsOrOrigins = current is not null &&
            (current.BillingKind != target.BillingKind ||
             !string.Equals(currentOrigin, targetOrigin, StringComparison.Ordinal) ||
             (current.Id != target.Id && target.Provider != "local"));

        bool requiresExplicitConfirmation = effectiveQuotaExhausted ||
                                            switchingPersonalAndWork ||
                                            switchingAccountsOrOrigins;

        string destinationLabel = FormatDataDestinationLabel(target, targetOrigin);
        string costSummary = BuildCostAndPrivacySummary(target, targetOrigin, effectiveQuotaExhausted, clampedTurns);

        return new DestinationSwitchPreview(
            RequiresExplicitConfirmation: requiresExplicitConfirmation,
            DestinationConnectionId: target.Id,
            DestinationDisplayName: target.DisplayName,
            DestinationProvider: target.Provider,
            DestinationOrigin: targetOrigin,
            DestinationBillingKind: target.BillingKind,
            DataDestinationLabel: destinationLabel,
            CostAndPrivacySummary: costSummary,
            SharedContextTurnCount: clampedTurns,
            BlocksAutomaticPaidFallback: blocksAutomaticPaidFallback);
    }

    public static string ResolveDestinationOrigin(ChatConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!string.IsNullOrWhiteSpace(connection.EndpointOrigin))
            return OriginCredentialGuard.NormalizeOrigin(connection.EndpointOrigin);

        if (!string.IsNullOrWhiteSpace(connection.EndpointBaseUrl))
            return OriginCredentialGuard.NormalizeOrigin(connection.EndpointBaseUrl);

        return connection.Provider switch
        {
            ProviderHttp.OpenAi => "https://api.openai.com:443",
            ProviderHttp.Codex => "https://chatgpt.com:443",
            ProviderHttp.Anthropic => "https://api.anthropic.com:443",
            ProviderHttp.ClaudeCode => "https://claude.ai:443",
            ProviderHttp.Gemini => connection.AccessKind == ConnectionAccessKind.ExternalHandoff
                ? "https://gemini.google.com:443"
                : ProviderHttp.DefaultGeminiOrigin,
            ProviderHttp.DeepSeek => connection.AccessKind == ConnectionAccessKind.ExternalHandoff
                ? "https://chat.deepseek.com:443"
                : ProviderHttp.DefaultDeepSeekOrigin,
            ProviderHttp.Grok => connection.AccessKind == ConnectionAccessKind.ExternalHandoff
                ? "https://grok.com:443"
                : ProviderHttp.DefaultGrokOrigin,
            ProviderHttp.Compatible => "http://127.0.0.1:80",
            _ => "local://device"
        };
    }

    public static string FormatDataDestinationLabel(ChatConnection connection, string? resolvedOrigin = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        string origin = resolvedOrigin ?? ResolveDestinationOrigin(connection);
        string billingPrefix = connection.BillingKind switch
        {
            BillingProfileKind.PersonalSubscription => "Personal subscription",
            BillingProfileKind.WorkApi => "Work API",
            BillingProfileKind.PersonalApi => "Personal API",
            BillingProfileKind.LocalEndpoint => "Local endpoint",
            _ => "Connection"
        };
        string routeBadge = ExternalClientManager.GetRouteBadge(connection.AccessKind);
        return $"{billingPrefix} · {connection.DisplayName} · {routeBadge} ({origin})";
    }

    private static string BuildCostAndPrivacySummary(
        ChatConnection target,
        string targetOrigin,
        bool quotaExhausted,
        int sharedTurnCount)
    {
        string quotaPrefix = quotaExhausted
            ? "Subscription allowance exhausted; paid API requests wait for explicit confirmation. "
            : "";

        string turnClause = sharedTurnCount == 1
            ? $"1 saved conversation turn will be sent to {target.DisplayName} ({targetOrigin})."
            : $"{sharedTurnCount} saved conversation turns will be sent to {target.DisplayName} ({targetOrigin}).";

        string billingClause = target.BillingKind switch
        {
            BillingProfileKind.WorkApi =>
                "Per-token Work API charges apply to the selected organization account.",
            BillingProfileKind.PersonalApi =>
                "Per-token Personal API charges apply to your individual API balance.",
            BillingProfileKind.PersonalSubscription =>
                "Uses your personal subscription allowance without per-token API billing.",
            BillingProfileKind.LocalEndpoint =>
                "Executes against your configured local endpoint without cloud API per-token charges.",
            _ =>
                "Provider billing and data handling apply."
        };

        return $"{quotaPrefix}{billingClause} {turnClause}";
    }
}
