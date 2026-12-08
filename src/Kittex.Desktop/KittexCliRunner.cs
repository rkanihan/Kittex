using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kittex.Core;
using Microsoft.Data.Sqlite;

namespace Kittex.Desktop;

internal sealed class CliCommandException(string errorCode, string message, object? previewPayload = null)
    : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
    public object? PreviewPayload { get; } = previewPayload;
}

internal static class ProviderRoutingHelper
{
    public static readonly string[] AllProviders =
    [
        "openai", "anthropic", "gemini", "deepseek", "grok", "compatible", "codex", "claude-code"
    ];

    public static ConnectionAccessKind DefaultAccessKindForProvider(string provider) => provider switch
    {
        "codex" => ConnectionAccessKind.SubscriptionSession,
        "claude-code" => ConnectionAccessKind.ExternalHandoff,
        _ => ConnectionAccessKind.NativeChat
    };

    public static BillingProfileKind DefaultBillingKindForProvider(string provider) => provider switch
    {
        "codex" or "claude-code" => BillingProfileKind.PersonalSubscription,
        "compatible" => BillingProfileKind.LocalEndpoint,
        _ => BillingProfileKind.WorkApi
    };

    public static void ValidateProjectRootNotFile(string? rootPath)
    {
        string cleaned = WorkspaceStore.StripSurroundingQuotes(rootPath);
        if (string.IsNullOrWhiteSpace(cleaned))
            return;

        if (cleaned.IndexOf('\0') >= 0)
            throw new WorkspaceValidationException("invalid_argument", "Workspace root path contains invalid characters.");

        string fullPath;
        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cleaned));
        }
        catch (Exception ex)
        {
            throw new WorkspaceValidationException("invalid_argument", $"Invalid workspace root path '{rootPath}'.", ex);
        }

        if (File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            throw new WorkspaceValidationException(
                "not_a_directory",
                $"Workspace root path '{fullPath}' is an existing file, not a directory.");
        }

        if (ScopedFileExplorer.ContainsTrashDirectorySegment(fullPath))
        {
            throw new WorkspaceValidationException(
                "invalid_argument",
                "Cannot use internal workspace trash ('.kittex-trash') as a workspace root.");
        }
    }

    public static IChatProvider CreateStreamingProvider(
        ChatConnection connection,
        HttpClient originBoundHttp,
        Func<string?> readKey,
        Action<GeminiAccountMetadata>? onGeminiMetadata = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(originBoundHttp);
        ArgumentNullException.ThrowIfNull(readKey);

        return connection.Provider switch
        {
            "openai" when string.IsNullOrWhiteSpace(connection.EndpointBaseUrl) =>
                new OpenAiChatProvider(originBoundHttp, readKey),
            "openai" =>
                new OpenAiCompatibleChatProvider(originBoundHttp, readKey),
            "anthropic" =>
                new AnthropicChatProvider(originBoundHttp, readKey),
            "gemini" =>
                new GeminiChatProvider(originBoundHttp, readKey, onGeminiMetadata),
            "deepseek" or "grok" or "compatible" =>
                new OpenAiCompatibleChatProvider(originBoundHttp, readKey),
            "codex" =>
                throw new ProviderException(
                    ProviderErrorKind.RequestRejected,
                    "Codex subscription sessions execute through the managed Codex app server rather than direct HTTP chat streaming."),
            "claude-code" =>
                throw new ProviderException(
                    ProviderErrorKind.RequestRejected,
                    "Claude Code connections open as an external workspace handoff in Anthropic's official client."),
            _ =>
                throw new ProviderException(
                    ProviderErrorKind.RequestRejected,
                    $"Unsupported provider '{connection.Provider}'.")
        };
    }
}

internal static partial class KittexCliRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions WireJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false
    };

    public static int Run(string[] args, int cliFlagIndex = 0) =>
        RunAsync(args, cliFlagIndex, CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<int> RunAsync(string[] args, int cliFlagIndex, CancellationToken cancellationToken)
    {
        Console.InputEncoding = Utf8NoBom;
        Console.OutputEncoding = Utf8NoBom;

        if (!TryParseInvocation(args, cliFlagIndex, out string? modeOrCommand, out string? profileDir, out bool isolatedVault, out var cliArgs, out string? parseError))
        {
            await WriteEnvelopeAsync(BuildErrorJson("invalid_argument", parseError ?? "Invalid CLI arguments.")).ConfigureAwait(false);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(modeOrCommand))
        {
            await WriteEnvelopeAsync(BuildErrorJson("missing_command", "Specify a CLI command after --cli.")).ConfigureAwait(false);
            return 2;
        }

        if (string.IsNullOrWhiteSpace(profileDir) &&
            string.Equals(NormalizeKey(modeOrCommand), "remote", StringComparison.Ordinal))
        {
            profileDir = MainWindow.ResolveDefaultProfileDirectory();
        }

        if (string.IsNullOrWhiteSpace(profileDir))
        {
            await WriteEnvelopeAsync(BuildErrorJson("invalid_argument", "The --profile-dir option is required in --cli mode.")).ConfigureAwait(false);
            return 2;
        }

        string fullProfileDir;
        try
        {
            fullProfileDir = Path.GetFullPath(profileDir.Trim());
            Directory.CreateDirectory(fullProfileDir);
        }
        catch (Exception ex)
        {
            await WriteEnvelopeAsync(BuildErrorJson("invalid_argument", $"Invalid --profile-dir '{profileDir}': {ex.Message}")).ConfigureAwait(false);
            return 2;
        }

        bool isBatchMode = string.Equals(modeOrCommand, "batch", StringComparison.OrdinalIgnoreCase);
        await using var session = new CliSessionContext(fullProfileDir, isolatedVault, isBatchMode);

        if (isBatchMode)
        {
            string? line;
            while ((line = await Console.In.ReadLineAsync(cancellationToken).ConfigureAwait(false)) is not null)
            {
                string trimmed = line.TrimStart('\uFEFF').Trim();
                if (trimmed.Length == 0)
                    continue;

                string responseJson = await ExecuteBatchLineAsync(session, trimmed, cancellationToken).ConfigureAwait(false);
                await WriteEnvelopeAsync(responseJson).ConfigureAwait(false);
            }

            return 0;
        }

        if (string.Equals(NormalizeKey(modeOrCommand), "remote", StringComparison.Ordinal) &&
            string.Equals(NormalizeKey(cliArgs.Get("action")), "servetest", StringComparison.Ordinal))
        {
            return await RunRemoteServeTestCliAsync(session, cliArgs, cancellationToken).ConfigureAwait(false);
        }

        var (ok, json) = await ExecuteCommandSafeAsync(session, modeOrCommand, cliArgs, cancellationToken).ConfigureAwait(false);
        await WriteEnvelopeAsync(json).ConfigureAwait(false);
        return ok ? 0 : 2;
    }

    private static async Task<string> ExecuteBatchLineAsync(
        CliSessionContext session,
        string rawJsonLine,
        CancellationToken cancellationToken)
    {
        string? command;
        CliArgBag bag;
        try
        {
            using var doc = JsonDocument.Parse(rawJsonLine);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return BuildErrorJson("invalid_json", "Batch command line must be a JSON object.");

            command = ReadJsonPropString(doc.RootElement, "command");
            if (string.IsNullOrWhiteSpace(command))
                return BuildErrorJson("missing_command", "Batch JSON object must include a non-empty 'command' string.");

            bag = new CliArgBag();
            if (TryGetJsonProp(doc.RootElement, "args", out var argsElement))
            {
                if (argsElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in argsElement.EnumerateObject())
                    {
                        string? converted = ConvertJsonElementToString(prop.Value);
                        if (converted is not null)
                            bag.Set(prop.Name, converted);
                    }
                }
                else if (argsElement.ValueKind != JsonValueKind.Null && argsElement.ValueKind != JsonValueKind.Undefined)
                {
                    return BuildErrorJson("invalid_argument", "Batch 'args' field must be an object when present.");
                }
            }
        }
        catch (JsonException ex)
        {
            return BuildErrorJson("invalid_json", $"Malformed batch JSON input: {ex.Message}");
        }

        var (_, responseJson) = await ExecuteCommandSafeAsync(session, command, bag, cancellationToken).ConfigureAwait(false);
        return responseJson;
    }

    private static bool IsM2AgenticWorkCommand(string? command) =>
        NormalizeKey(command) is
            "workpolicy" or
            "workprompt" or
            "workstream" or
            "workagents" or
            "worktree" or
            "workchanges" or
            "workrevisiondiff" or
            "workterminal" or
            "docworker" or
            "artifactingest" or
            "artifactcreate" or
            "artifactrevise" or
            "artifactlist" or
            "artifactget" or
            "artifactcompare" or
            "artifactannotate" or
            "artifactexport" or
            "artifactverifyindependent" or
            "chatartifactturn" or
            "connectioncatalog" or
            "mcpserver" or
            "mcpdiscover" or
            "mcpread" or
            "mcpprompt" or
            "mcpcall" or
            "pluginmanifest" or
            "pluginmanage" or
            "connectoroauth" or
            "connectorfiles" or
            "connectorread" or
            "connectorwrite" or
            "citationlist" or
            "browsersession" or
            "browsertool" or
            "computeruse" or
            "uiacontrol" or
            "screencapture" or
            "hostaccess" or
            "hostfile" or
            "powershellrun" or
            "voiceinput" or
            "automationstop" or
            "remote";

    private static string SerializeDualSuccessJson(object data)
    {
        byte[] dataBytes = JsonSerializer.SerializeToUtf8Bytes(data, WireJsonOptions);
        using var dataDoc = JsonDocument.Parse(dataBytes);
        if (dataDoc.RootElement.ValueKind != JsonValueKind.Object)
        {
            return JsonSerializer.Serialize(new { ok = true, data }, WireJsonOptions);
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok", true);
            writer.WritePropertyName("data");
            dataDoc.RootElement.WriteTo(writer);

            foreach (var prop in dataDoc.RootElement.EnumerateObject())
            {
                if (prop.Name is "ok" or "data")
                    continue;
                prop.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static string BuildDualErrorJson(string code, string message, object? preview = null)
    {
        string safeCode = EnsureSnakeCase(code);
        string safeMessage = string.IsNullOrWhiteSpace(message) ? safeCode : message;
        if (preview is not null)
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                errorCode = safeCode,
                error = new
                {
                    code = safeCode,
                    message = safeMessage,
                    preview
                }
            }, WireJsonOptions);
        }

        return JsonSerializer.Serialize(new
        {
            ok = false,
            errorCode = safeCode,
            error = new
            {
                code = safeCode,
                message = safeMessage
            }
        }, WireJsonOptions);
    }

    private static async Task<(bool Ok, string Json)> ExecuteCommandSafeAsync(
        CliSessionContext session,
        string command,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        bool isAgenticWorkCmd = IsM2AgenticWorkCommand(command);
        try
        {
            object data = await DispatchCommandAsync(session, command.Trim(), args, cancellationToken).ConfigureAwait(false);
            string okJson = isAgenticWorkCmd
                ? SerializeDualSuccessJson(data)
                : JsonSerializer.Serialize(new { ok = true, data }, WireJsonOptions);
            return (true, okJson);
        }
        catch (Exception ex)
        {
            var (code, message, preview) = MapException(ex);
            string errJson = isAgenticWorkCmd
                ? BuildDualErrorJson(code, message, preview)
                : BuildErrorJson(code, message, preview);
            return (false, errJson);
        }
    }

    private static async Task<object> DispatchCommandAsync(
        CliSessionContext session,
        string command,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        return NormalizeKey(command) switch
        {
            "clientstatus" => await HandleClientStatusAsync(session, args, cancellationToken).ConfigureAwait(false),
            "codexaccount" => await HandleCodexAccountAsync(session, args, cancellationToken).ConfigureAwait(false),
            "codexturn" => await HandleCodexTurnAsync(session, args, cancellationToken).ConfigureAwait(false),
            "connectionsave" => HandleConnectionSave(session, args),
            "connectionlist" => HandleConnectionList(session),
            "connectionlifecycle" => HandleConnectionLifecycle(session, args),
            "connectioncatalog" => await HandleConnectionCatalogAsync(session, args, cancellationToken).ConfigureAwait(false),
            "endpointprobe" => await HandleEndpointProbeAsync(session, args, cancellationToken).ConfigureAwait(false),
            "endpointstream" => await HandleEndpointStreamAsync(session, args, cancellationToken).ConfigureAwait(false),
            "destinationswitch" => HandleDestinationSwitch(session, args),
            "projectcreate" => HandleProjectCreate(session, args),
            "projectupdate" => HandleProjectUpdate(session, args),
            "projectlist" => HandleProjectList(session),
            "projectswitch" => HandleProjectSwitch(session, args),
            "threadcreate" => HandleThreadCreate(session, args),
            "explorerlist" => await HandleExplorerListAsync(session, args, cancellationToken).ConfigureAwait(false),
            "explorerfilter" => await HandleExplorerFilterAsync(session, args, cancellationToken).ConfigureAwait(false),
            "exploreraction" => HandleExplorerAction(session, args),
            "assetimport" => HandleAssetImport(session, args),
            "assetlist" => HandleAssetList(session, args),
            "assetrefresh" => HandleAssetRefresh(session, args),
            "assetrelink" => HandleAssetRelink(session, args, cancellationToken),
            "previewload" => await HandlePreviewLoadAsync(session, args, cancellationToken).ConfigureAwait(false),
            "annotationsave" => HandleAnnotationSave(session, args),
            "annotationlist" => HandleAnnotationList(session, args),
            "searchquery" or "search" => await HandleSearchQueryAsync(session, args, cancellationToken).ConfigureAwait(false),
            "memorypin" => HandleMemoryPin(session, args),
            "memorymanage" => HandleMemoryManage(session, args),
            "outboundpreview" => HandleOutboundPreview(session, args),
            "librarytrial" => HandleLibraryTrial(session, args),
            "assetremove" => HandleAssetRemove(session, args),
            "worktask" => await HandleWorkTaskAsync(session, args, cancellationToken).ConfigureAwait(false),
            "workstep" => HandleWorkStep(session, args),
            "workgrant" => HandleWorkGrant(session, args),
            "workread" => HandleWorkRead(session, args),
            "worksearch" => await HandleWorkSearchAsync(session, args, cancellationToken).ConfigureAwait(false),
            "workstage" => await HandleWorkStageAsync(session, args, cancellationToken).ConfigureAwait(false),
            "workdiff" => HandleWorkDiff(session, args),
            "workcommit" => HandleWorkCommit(session, args),
            "workdeny" => HandleWorkDeny(session, args),
            "workundo" => HandleWorkUndo(session, args),
            "workcommand" => await HandleWorkCommandAsync(session, args, cancellationToken).ConfigureAwait(false),
            "workapproval" => await HandleWorkApprovalAsync(session, args, cancellationToken).ConfigureAwait(false),
            "workmode" => HandleWorkMode(session, args),
            "workpolicy" => HandleWorkPolicy(session, args),
            "workprompt" => await HandleWorkPromptAsync(session, args, cancellationToken).ConfigureAwait(false),
            "workstream" => HandleWorkStream(session, args),
            "workagents" => await HandleWorkAgentsAsync(session, args, cancellationToken).ConfigureAwait(false),
            "worktree" => HandleWorkTree(session, args),
            "workchanges" => HandleWorkChanges(session, args),
            "workrevisiondiff" => HandleWorkRevisionDiff(session, args),
            "workterminal" => await HandleWorkTerminalAsync(session, args, cancellationToken).ConfigureAwait(false),
            "docworker" => await HandleDocWorkerAsync(session, args, cancellationToken).ConfigureAwait(false),
            "artifactingest" => await HandleArtifactIngestAsync(session, args, cancellationToken).ConfigureAwait(false),
            "artifactcreate" => await HandleArtifactCreateAsync(session, args, cancellationToken).ConfigureAwait(false),
            "artifactrevise" => await HandleArtifactReviseAsync(session, args, cancellationToken).ConfigureAwait(false),
            "artifactlist" => HandleArtifactList(session, args),
            "artifactget" => await HandleArtifactGetAsync(session, args, cancellationToken).ConfigureAwait(false),
            "artifactcompare" => await HandleArtifactCompareAsync(session, args, cancellationToken).ConfigureAwait(false),
            "artifactannotate" => await HandleArtifactAnnotateAsync(session, args, cancellationToken).ConfigureAwait(false),
            "artifactexport" => HandleArtifactExport(session, args),
            "artifactverifyindependent" => await HandleArtifactVerifyIndependentAsync(session, args, cancellationToken).ConfigureAwait(false),
            "chatartifactturn" => args.GetBool("enable-automation-tools", defaultValue: false)
                ? await HandleChatArtifactTurnWithAutomationAsync(session, args, cancellationToken).ConfigureAwait(false)
                : await HandleChatArtifactTurnAsync(session, args, cancellationToken).ConfigureAwait(false),
            "mcpserver" => await HandleMcpServerAsync(session, args, cancellationToken).ConfigureAwait(false),
            "mcpdiscover" => await HandleMcpDiscoverAsync(session, args, cancellationToken).ConfigureAwait(false),
            "mcpread" => await HandleMcpReadAsync(session, args, cancellationToken).ConfigureAwait(false),
            "mcpprompt" => await HandleMcpPromptAsync(session, args, cancellationToken).ConfigureAwait(false),
            "mcpcall" => await HandleMcpCallAsync(session, args, cancellationToken).ConfigureAwait(false),
            "pluginmanifest" => HandlePluginManifest(session, args),
            "pluginmanage" => await HandlePluginManageAsync(session, args, cancellationToken).ConfigureAwait(false),
            "connectoroauth" => await HandleConnectorOAuthAsync(session, args, cancellationToken).ConfigureAwait(false),
            "connectorfiles" => await HandleConnectorFilesAsync(session, args, cancellationToken).ConfigureAwait(false),
            "connectorread" => await HandleConnectorReadAsync(session, args, cancellationToken).ConfigureAwait(false),
            "connectorwrite" => await HandleConnectorWriteAsync(session, args, cancellationToken).ConfigureAwait(false),
            "citationlist" => HandleCitationList(session, args),
            "browsersession" => await HandleBrowserSessionAsync(session, args, cancellationToken).ConfigureAwait(false),
            "browsertool" => await HandleBrowserToolAsync(session, args, cancellationToken).ConfigureAwait(false),
            "computeruse" => await HandleComputerUseAsync(session, args, cancellationToken).ConfigureAwait(false),
            "uiacontrol" => await HandleUiaControlAsync(session, args, cancellationToken).ConfigureAwait(false),
            "screencapture" => await HandleScreenCaptureAsync(session, args, cancellationToken).ConfigureAwait(false),
            "hostaccess" => HandleHostAccess(session, args),
            "hostfile" => await HandleHostFileAsync(session, args, cancellationToken).ConfigureAwait(false),
            "powershellrun" => await HandlePowerShellRunAsync(session, args, cancellationToken).ConfigureAwait(false),
            "voiceinput" => await HandleVoiceInputAsync(session, args, cancellationToken).ConfigureAwait(false),
            "automationstop" => await HandleAutomationStopAsync(session, args, cancellationToken).ConfigureAwait(false),
            "remote" => await HandleRemoteCommandAsync(session, args, cancellationToken).ConfigureAwait(false),
            _ => throw new CliCommandException("unknown_command", $"Unsupported CLI command '{command}'.")
        };
    }

    // ==================== F1–F3 Handlers ====================

    private static async Task<object> HandleClientStatusAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string client = args.RequireNonEmpty("client");
        string? workspace = args.Get("workspace");
        string? exe = args.Get("exe");

        var report = await session.ExternalClients
            .InspectClientAsync(client, workspace, exe, cancellationToken)
            .ConfigureAwait(false);

        return new
        {
            clientKind = report.ClientKind,
            availability = ExternalClientManager.FormatAvailability(report.Availability),
            detectedVersion = report.DetectedVersion,
            minimumVersion = report.MinimumVersion,
            statusMessage = report.StatusMessage,
            fallbackGuidance = report.FallbackGuidance,
            preservedWorkspacePath = report.PreservedWorkspacePath,
            routeBadge = report.RouteBadge
        };
    }

    private static async Task<object> HandleCodexAccountAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string? exe = args.Get("exe");
        string? workspace = args.Get("workspace");
        string? connectionId = args.Get("id");

        await using var client = await CodexAppServerClient
            .StartAsync(exe, workspace, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var snapshot = await client.InspectStatusAsync(cancellationToken).ConfigureAwait(false);
        string defaultModel = snapshot.Models.Count > 0
            ? (snapshot.Models.FirstOrDefault(m => m.IsDefault) ?? snapshot.Models[0]).Model
            : "";

        if (!string.IsNullOrWhiteSpace(connectionId))
        {
            var chatStore = session.GetChatStore();
            var existing = RequireConnection(chatStore, connectionId.Trim());
            if (!string.Equals(existing.Provider, "codex", StringComparison.Ordinal))
                throw new CliCommandException("invalid_argument", $"Connection '{connectionId}' is not a 'codex' connection.");

            var nextLifecycle = !snapshot.Account.IsSignedIn && snapshot.Account.RequiresOpenaiAuth
                ? SessionLifecycleState.SignedOut
                : snapshot.RateLimits is { IsQuotaExhausted: true }
                    ? SessionLifecycleState.QuotaExhausted
                    : SessionLifecycleState.Active;

            var updated = existing with
            {
                Model = string.IsNullOrWhiteSpace(existing.Model) ? defaultModel : existing.Model,
                AccountTier = snapshot.Account.IsSignedIn ? snapshot.Account.FormatEntitlementBadge() : null,
                LifecycleState = nextLifecycle
            };
            chatStore.SaveConnection(updated);
        }

        return new
        {
            serverUserAgent = snapshot.ServerUserAgent,
            isSignedIn = snapshot.Account.IsSignedIn,
            authType = snapshot.Account.AuthType,
            planType = snapshot.Account.PlanType,
            entitlementBadge = snapshot.Account.FormatEntitlementBadge(),
            requiresOpenaiAuth = snapshot.Account.RequiresOpenaiAuth,
            hasWorkspaceName = !string.IsNullOrWhiteSpace(snapshot.Account.WorkspaceName),
            defaultModel,
            models = snapshot.Models.Select(m => new
            {
                id = m.Id,
                model = m.Model,
                displayName = m.DisplayName,
                isDefault = m.IsDefault,
                supportsImages = m.SupportsImages
            }).ToArray(),
            rateLimits = snapshot.RateLimits is null
                ? null
                : new
                {
                    ordinaryUsageAllowed = snapshot.RateLimits.OrdinaryUsageAllowed,
                    isQuotaExhausted = snapshot.RateLimits.IsQuotaExhausted,
                    summary = snapshot.RateLimits.FormatSummary(),
                    primaryUsedPercent = snapshot.RateLimits.Primary?.UsedPercent,
                    primaryWindowMins = snapshot.RateLimits.Primary?.WindowDurationMins,
                    secondaryUsedPercent = snapshot.RateLimits.Secondary?.UsedPercent,
                    secondaryWindowMins = snapshot.RateLimits.Secondary?.WindowDurationMins,
                    availableResetCredits = snapshot.RateLimits.AvailableResetCredits
                }
        };
    }

    private static async Task<object> HandleCodexTurnAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string id = args.RequireNonEmpty("id");
        string prompt = args.RequireNonEmpty("prompt");
        string? requestedThreadId = args.Get("thread-id");
        string? exe = args.Get("exe");
        string? workspace = args.Get("workspace");
        string approvalPolicy = args.Get("approval-policy") ?? "untrusted";
        string rawDecision = (args.Get("approval-decision") ?? "accept").Trim().ToLowerInvariant();

        CodexApprovalDecision configuredDecision = rawDecision switch
        {
            "accept" or "approve" => CodexApprovalDecision.Accept,
            "accept-session" or "accept_for_session" => CodexApprovalDecision.AcceptForSession,
            "decline" or "deny" => CodexApprovalDecision.Decline,
            "cancel" => CodexApprovalDecision.Cancel,
            _ => throw new CliCommandException("invalid_argument", $"Unsupported --approval-decision '{rawDecision}'.")
        };

        var chatStore = session.GetChatStore();
        var conn = RequireConnection(chatStore, id);
        if (!string.Equals(conn.Provider, "codex", StringComparison.Ordinal))
            throw new CliCommandException("invalid_argument", $"Connection '{id}' must use provider 'codex'.");

        if (conn.LifecycleState == SessionLifecycleState.QuotaExhausted)
        {
            throw new ProviderException(
                ProviderErrorKind.QuotaExhausted,
                $"Subscription allowance on '{conn.DisplayName}' is exhausted. Paid API fallback is paused until an explicit switch is confirmed.");
        }

        if (conn.LifecycleState != SessionLifecycleState.Active)
        {
            throw new ProviderException(
                ProviderErrorKind.SessionInactive,
                $"Connection '{conn.DisplayName}' is {ChatStore.FormatLifecycleState(conn.LifecycleState)} and cannot start a Codex session.");
        }

        string threadId;
        if (!string.IsNullOrWhiteSpace(requestedThreadId))
        {
            threadId = requestedThreadId.Trim();
            bool exists = chatStore.ListThreads().Any(t => string.Equals(t.Id, threadId, StringComparison.Ordinal));
            if (!exists)
                throw new CliCommandException("thread_not_found", $"Thread '{threadId}' was not found.");
        }
        else
        {
            threadId = chatStore.CreateThread().Id;
        }

        CodexAccountSnapshot? observedAccount = null;
        CodexRateLimitsSnapshot? observedLimits = null;
        var approvals = new List<object>();

        var provider = new CodexChatProvider(
            customExecutablePath: exe,
            workingDirectory: workspace ?? conn.WorkspaceId,
            approvalPolicy: approvalPolicy,
            approvalHandler: (req, _) => Task.FromResult(configuredDecision),
            onSessionMetadata: (acct, limits) =>
            {
                observedAccount = acct;
                observedLimits = limits;
            },
            onApprovalResolved: (req, decision) =>
            {
                approvals.Add(new
                {
                    kind = req.Kind == CodexApprovalKind.CommandExecution ? "command" : "file_change",
                    command = req.Command,
                    workingDirectory = req.WorkingDirectory,
                    reason = req.Reason,
                    grantRoot = req.GrantRoot,
                    decision = decision.ToString()
                });
            });

        var replyTurn = chatStore.BeginReply(threadId, prompt, conn);
        var promptHistory = ChatContextInspector.PrepareHistory(conn, chatStore.GetPromptHistory(threadId));
        var replyBuilder = new StringBuilder();
        TokenUsage? usage = null;

        try
        {
            await foreach (var evt in provider.StreamAsync(conn, promptHistory, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(evt.Delta))
                    replyBuilder.Append(evt.Delta);
                if (evt.Usage is { } reported)
                {
                    usage = new TokenUsage(
                        reported.InputTokens ?? usage?.InputTokens,
                        reported.OutputTokens ?? usage?.OutputTokens);
                }
            }

            chatStore.UpdateReply(replyTurn.Id, replyBuilder.ToString(), "complete", usage);
            if (observedAccount is { IsSignedIn: true })
                chatStore.UpdateConnectionAccountTier(conn.Id, observedAccount.FormatEntitlementBadge());
        }
        catch (ProviderServiceException ex) when (ex.Kind == ProviderErrorKind.QuotaExhausted)
        {
            TryUpdateReplySafe(chatStore, replyTurn.Id, replyBuilder.ToString(), "failed", usage);
            chatStore.UpdateConnectionLifecycle(conn.Id, SessionLifecycleState.QuotaExhausted);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryUpdateReplySafe(chatStore, replyTurn.Id, replyBuilder.ToString(), "interrupted", usage);
            throw;
        }
        catch (Exception)
        {
            TryUpdateReplySafe(chatStore, replyTurn.Id, replyBuilder.ToString(), "failed", usage);
            throw;
        }

        return new
        {
            threadId,
            turnId = replyTurn.Id,
            replyText = replyBuilder.ToString(),
            status = "complete",
            provider = conn.Provider,
            model = conn.Model,
            connectionId = conn.Id,
            entitlementBadge = observedAccount?.FormatEntitlementBadge(),
            rateLimitsSummary = observedLimits?.FormatSummary(),
            inputTokens = usage?.InputTokens,
            outputTokens = usage?.OutputTokens,
            approvals
        };
    }

    private static object HandleConnectionSave(CliSessionContext session, CliArgBag args)
    {
        string id = args.RequireNonEmpty("id");
        string name = args.RequireNonEmpty("name");
        string provider = args.RequireNonEmpty("provider").ToLowerInvariant();
        string model = (args.Get("model") ?? "").Trim();

        if (!ProviderRoutingHelper.AllProviders.Contains(provider, StringComparer.Ordinal))
        {
            throw new CliCommandException("invalid_argument", $"Unsupported provider '{provider}'.");
        }

        var chatStore = session.GetChatStore();
        var existing = chatStore.GetConnection(id);

        ConnectionAccessKind accessKind = args.Get("access-kind") is { Length: > 0 } rawAccess
            ? ParseAccessKindArg(rawAccess)
            : existing?.AccessKind ?? ProviderRoutingHelper.DefaultAccessKindForProvider(provider);

        BillingProfileKind billingKind = args.Get("billing-kind") is { Length: > 0 } rawBilling
            ? ParseBillingKindArg(rawBilling)
            : existing?.BillingKind ?? ProviderRoutingHelper.DefaultBillingKindForProvider(provider);

        SessionLifecycleState lifecycle = args.Get("lifecycle") is { Length: > 0 } rawLifecycle
            ? ParseLifecycleArg(rawLifecycle)
            : existing?.LifecycleState ?? SessionLifecycleState.Active;

        string? endpointUrl = args.Get("endpoint-url", "endpoint", "base-url");
        string? endpointOrigin = args.Get("endpoint-origin");
        string? accountTier = args.Get("account-tier") ?? existing?.AccountTier;
        string? workspaceId = args.Get("workspace-id") ?? existing?.WorkspaceId;
        string? apiKey = args.Get("api-key");

        string? resolvedBaseUrl = existing?.EndpointBaseUrl;
        string? resolvedOrigin = existing?.EndpointOrigin;

        if (!string.IsNullOrWhiteSpace(endpointUrl))
        {
            string trimmedUrl = endpointUrl.Trim();
            if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var parsedUri))
            {
                throw new ProviderException(ProviderErrorKind.OriginMismatch, $"Invalid endpoint URL '{endpointUrl}'.");
            }

            string normalized = OriginCredentialGuard.NormalizeOrigin(parsedUri);
            if (!string.IsNullOrEmpty(parsedUri.Query) || !string.IsNullOrEmpty(parsedUri.Fragment))
            {
                throw new CliCommandException("invalid_endpoint_url", "Endpoint URL must not include query parameters or fragments.");
            }

            resolvedBaseUrl = trimmedUrl;
            resolvedOrigin = !string.IsNullOrWhiteSpace(endpointOrigin)
                ? OriginCredentialGuard.NormalizeOrigin(endpointOrigin)
                : normalized;
        }
        else if (!string.IsNullOrWhiteSpace(endpointOrigin))
        {
            resolvedOrigin = OriginCredentialGuard.NormalizeOrigin(endpointOrigin);
            resolvedBaseUrl ??= resolvedOrigin;
        }
        else if (provider == "compatible" && string.IsNullOrWhiteSpace(resolvedBaseUrl))
        {
            throw new ProviderException(ProviderErrorKind.OriginMismatch, "Compatible endpoints require --endpoint-url.");
        }

        if (!string.IsNullOrEmpty(apiKey))
        {
            if (apiKey.Any(c => c is < '!' or > '~'))
                throw new CliCommandException("invalid_argument", "API key must not contain whitespace or control characters.");
        }

        ThinkingEffort thinkingEffort;
        if (args.Get("thinking-effort", "effort") is { Length: > 0 } rawEffort)
        {
            if (!ThinkingEffortFormatters.TryParseWireValue(rawEffort, out var parsedEffort))
            {
                throw new CliCommandException("invalid_argument", $"Unsupported thinking-effort '{rawEffort}'.");
            }
            thinkingEffort = parsedEffort;
        }
        else
        {
            thinkingEffort = existing?.ThinkingEffort ?? ThinkingEffort.Default;
        }

        var toSave = new ChatConnection(
            Id: id,
            DisplayName: name,
            Model: model,
            Provider: provider,
            CredentialRevision: existing?.CredentialRevision ?? 0,
            WorkspaceId: string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim(),
            AccessKind: accessKind,
            BillingKind: billingKind,
            EndpointOrigin: resolvedOrigin,
            EndpointBaseUrl: resolvedBaseUrl,
            LifecycleState: lifecycle,
            Capabilities: existing?.Capabilities,
            AccountTier: string.IsNullOrWhiteSpace(accountTier) ? null : accountTier.Trim(),
            ThinkingEffort: thinkingEffort);

        var saved = chatStore.SaveConnection(toSave);
        if (!string.IsNullOrEmpty(apiKey))
        {
            session.Vault.SaveKey(saved.Id, apiKey);
            if (existing is not null)
                saved = chatStore.AdvanceCredentialRevision(saved.Id);
        }

        return FormatConnectionDto(saved, session.Vault);
    }

    private static object HandleConnectionList(CliSessionContext session)
    {
        var chatStore = session.GetChatStore();
        var connections = chatStore.ListConnections();
        return new
        {
            connections = connections.Select(c => FormatConnectionDto(c, session.Vault)).ToArray()
        };
    }

    private static async Task<object> HandleConnectionCatalogAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string? rawConnectionId = args.Get("connection-id", "id");
        string? rawProvider = args.Get("provider");
        string? rawModel = args.Get("model");
        string defaultAction = !string.IsNullOrWhiteSpace(rawConnectionId) ? "get" : "presets";
        string action = NormalizeKey(args.Get("action") ?? defaultAction);

        var chatStore = session.GetChatStore();

        switch (action)
        {
            case "presets":
            {
                ChatConnection? existingConn = null;
                if (!string.IsNullOrWhiteSpace(rawConnectionId))
                    existingConn = chatStore.GetConnection(rawConnectionId.Trim());

                string provider = !string.IsNullOrWhiteSpace(rawProvider)
                    ? rawProvider.Trim().ToLowerInvariant()
                    : existingConn?.Provider
                      ?? throw new CliCommandException("invalid_argument", "Either '--provider' or '--connection-id' is required for 'presets'.");

                if (!ProviderRoutingHelper.AllProviders.Contains(provider, StringComparer.Ordinal))
                    throw new CliCommandException("invalid_argument", $"Unsupported provider '{provider}'.");

                var curated = ProviderModelCatalog.GetCuratedModels(provider);
                var existingCatalog = existingConn is not null ? chatStore.GetConnectionModelCatalog(existingConn.Id) : null;
                var discovered = existingCatalog?.Models ?? [];
                string effectiveModel = !string.IsNullOrWhiteSpace(rawModel)
                    ? rawModel.Trim()
                    : existingConn?.Model is { Length: > 0 } cm ? cm : (curated.FirstOrDefault() ?? "");
                var syntheticConn = existingConn ?? new ChatConnection(
                    Id: rawConnectionId?.Trim() ?? $"preset-{provider}",
                    DisplayName: provider,
                    Model: effectiveModel,
                    Provider: provider);
                var merged = ProviderModelCatalog.MergeAvailableModels(syntheticConn, discovered);
                var supportedEfforts = ProviderModelCatalog.GetSupportedThinkingEfforts(provider, effectiveModel)
                    .Select(ThinkingEffortFormatters.FormatWireValue)
                    .ToArray();

                return new
                {
                    connectionId = existingConn?.Id ?? rawConnectionId?.Trim(),
                    provider,
                    model = effectiveModel,
                    discoveredModels = discovered,
                    curatedModels = curated,
                    mergedModels = merged,
                    supportedThinkingEfforts = supportedEfforts,
                    fetchedUtc = existingCatalog?.FetchedUtc
                };
            }

            case "get":
            {
                string connId = args.RequireNonEmpty("connection-id", "id");
                var conn = RequireConnection(chatStore, connId);
                var catalog = chatStore.GetConnectionModelCatalog(conn.Id);
                var discovered = catalog?.Models ?? [];
                var curated = ProviderModelCatalog.GetCuratedModels(conn.Provider);
                var merged = ProviderModelCatalog.MergeAvailableModels(conn, discovered);
                string effectiveModel = !string.IsNullOrWhiteSpace(rawModel) ? rawModel.Trim() : conn.Model;
                var supportedEfforts = ProviderModelCatalog.GetSupportedThinkingEfforts(conn.Provider, effectiveModel)
                    .Select(ThinkingEffortFormatters.FormatWireValue)
                    .ToArray();

                return new
                {
                    connectionId = conn.Id,
                    provider = conn.Provider,
                    model = effectiveModel,
                    discoveredModels = discovered,
                    curatedModels = curated,
                    mergedModels = merged,
                    supportedThinkingEfforts = supportedEfforts,
                    fetchedUtc = catalog?.FetchedUtc
                };
            }

            case "save":
            {
                string connId = args.RequireNonEmpty("connection-id", "id");
                var existingConn = chatStore.GetConnection(connId);
                string provider = !string.IsNullOrWhiteSpace(rawProvider)
                    ? rawProvider.Trim().ToLowerInvariant()
                    : existingConn?.Provider
                      ?? throw new CliCommandException("connection_not_found", $"Connection '{connId}' was not found and '--provider' was not specified.");

                if (!ProviderRoutingHelper.AllProviders.Contains(provider, StringComparer.Ordinal))
                    throw new CliCommandException("invalid_argument", $"Unsupported provider '{provider}'.");

                string rawModels = args.Get("models", "models-json") ?? "";
                var parsedModels = ParseCatalogModelsArg(rawModels);
                var saved = chatStore.SaveConnectionModelCatalog(connId, provider, parsedModels);
                var curated = ProviderModelCatalog.GetCuratedModels(provider);
                var baseConn = existingConn ?? new ChatConnection(connId, connId, rawModel?.Trim() ?? "", provider);
                var merged = ProviderModelCatalog.MergeAvailableModels(baseConn, saved.Models);
                string effectiveModel = !string.IsNullOrWhiteSpace(rawModel) ? rawModel.Trim() : baseConn.Model;
                var supportedEfforts = ProviderModelCatalog.GetSupportedThinkingEfforts(provider, effectiveModel)
                    .Select(ThinkingEffortFormatters.FormatWireValue)
                    .ToArray();

                return new
                {
                    connectionId = saved.ConnectionId,
                    provider = saved.Provider,
                    model = effectiveModel,
                    discoveredModels = saved.Models,
                    curatedModels = curated,
                    mergedModels = merged,
                    supportedThinkingEfforts = supportedEfforts,
                    fetchedUtc = saved.FetchedUtc
                };
            }

            case "refresh":
            {
                string connId = args.RequireNonEmpty("connection-id", "id");
                var conn = RequireConnection(chatStore, connId);
                IReadOnlyList<string> discovered;

                if (conn.Provider is "local" or "claude-code")
                {
                    discovered = ProviderModelCatalog.GetCuratedModels(conn.Provider);
                }
                else if (conn.Provider == "codex")
                {
                    string? exe = args.Get("codex-exe", "exe");
                    string? workspace = args.Get("workspace") ?? conn.WorkspaceId;
                    await using var codexClient = await CodexAppServerClient
                        .StartAsync(exe, workspace, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                    var codexModels = await codexClient.ListModelsAsync(cancellationToken).ConfigureAwait(false);
                    discovered = codexModels
                        .Select(static m => m.Model)
                        .Where(static s => !string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.Ordinal)
                        .ToArray();
                }
                else if (conn.Provider == "compatible")
                {
                    var compat = new OpenAiCompatibleChatProvider(
                        session.OriginBoundHttp,
                        () => session.Vault.ReadKey(conn.Id));
                    var probe = await compat
                        .ProbeEndpointAsync(conn, cancellationToken, probeCapabilitiesEndpoint: true)
                        .ConfigureAwait(false);
                    conn = chatStore.UpdateConnectionCapabilities(conn.Id, probe.Capabilities);
                    discovered = probe.Models;
                }
                else
                {
                    string? apiKey = session.Vault.ReadKey(conn.Id);
                    string? normOrigin = !string.IsNullOrWhiteSpace(conn.EndpointOrigin)
                        ? conn.EndpointOrigin
                        : (!string.IsNullOrWhiteSpace(conn.EndpointBaseUrl)
                            ? OriginCredentialGuard.NormalizeOrigin(conn.EndpointBaseUrl)
                            : null);
                    discovered = await ProviderModelCatalog.ListAsync(
                        session.OriginBoundHttp,
                        conn.Provider,
                        apiKey,
                        cancellationToken,
                        conn.WorkspaceId,
                        conn.EndpointBaseUrl,
                        normOrigin).ConfigureAwait(false);
                }

                var saved = chatStore.SaveConnectionModelCatalog(conn.Id, conn.Provider, discovered);
                var curated = ProviderModelCatalog.GetCuratedModels(conn.Provider);
                var merged = ProviderModelCatalog.MergeAvailableModels(conn, saved.Models);
                string effectiveModel = !string.IsNullOrWhiteSpace(rawModel) ? rawModel.Trim() : conn.Model;
                var supportedEfforts = ProviderModelCatalog.GetSupportedThinkingEfforts(conn.Provider, effectiveModel)
                    .Select(ThinkingEffortFormatters.FormatWireValue)
                    .ToArray();

                return new
                {
                    connectionId = saved.ConnectionId,
                    provider = saved.Provider,
                    model = effectiveModel,
                    discoveredModels = saved.Models,
                    curatedModels = curated,
                    mergedModels = merged,
                    supportedThinkingEfforts = supportedEfforts,
                    fetchedUtc = saved.FetchedUtc
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported connection-catalog action '{action}'. Expected 'get', 'save', 'refresh', or 'presets'.");
        }
    }

    private static IReadOnlyList<string> ParseCatalogModelsArg(string rawModels)
    {
        if (string.IsNullOrWhiteSpace(rawModels))
            return [];

        string trimmed = rawModels.Trim();
        if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var items = new List<string>();
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString()))
                            items.Add(el.GetString()!.Trim());
                    }
                    return items;
                }
            }
            catch (JsonException ex)
            {
                throw new CliCommandException("invalid_argument", $"Invalid JSON array for '--models': {ex.Message}");
            }
        }

        return trimmed
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static object HandleConnectionLifecycle(CliSessionContext session, CliArgBag args)
    {
        string id = args.RequireNonEmpty("id");
        string action = args.RequireNonEmpty("action");
        var chatStore = session.GetChatStore();

        if (string.Equals(action.Trim(), "remove", StringComparison.OrdinalIgnoreCase))
        {
            session.Vault.RemoveKey(id);
            var (removedState, removed, _) = ExternalClientManager.ApplyLifecycleAction(chatStore, id, "remove");
            return new
            {
                id,
                lifecycleState = ChatStore.FormatLifecycleState(removedState),
                removed,
                hasStoredSecret = session.Vault.HasKey(id)
            };
        }

        var (nextState, wasRemoved, _) = ExternalClientManager.ApplyLifecycleAction(chatStore, id, action);
        return new
        {
            id,
            lifecycleState = ChatStore.FormatLifecycleState(nextState),
            removed = wasRemoved,
            hasStoredSecret = session.Vault.HasKey(id)
        };
    }

    private static async Task<object> HandleEndpointProbeAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string id = args.RequireNonEmpty("id");
        var chatStore = session.GetChatStore();
        var conn = RequireConnection(chatStore, id);

        var provider = new OpenAiCompatibleChatProvider(
            session.OriginBoundHttp,
            () => session.Vault.ReadKey(conn.Id));

        var probe = await provider
            .ProbeEndpointAsync(conn, cancellationToken, probeCapabilitiesEndpoint: true)
            .ConfigureAwait(false);

        chatStore.UpdateConnectionCapabilities(conn.Id, probe.Capabilities);

        return new
        {
            id = conn.Id,
            endpointOrigin = probe.NormalizedOrigin,
            models = probe.Models,
            capabilities = FormatCapabilitiesDto(probe.Capabilities)
        };
    }

    private static async Task<object> HandleEndpointStreamAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string id = args.RequireNonEmpty("id");
        string prompt = args.RequireNonEmpty("prompt");
        string? requestedThreadId = args.Get("thread-id");

        var chatStore = session.GetChatStore();
        var conn = RequireConnection(chatStore, id);

        if (conn.LifecycleState != SessionLifecycleState.Active)
        {
            throw new ProviderException(
                ProviderErrorKind.SessionInactive,
                $"Connection '{conn.DisplayName}' is {ChatStore.FormatLifecycleState(conn.LifecycleState)} and cannot stream requests.");
        }

        string threadId;
        if (!string.IsNullOrWhiteSpace(requestedThreadId))
        {
            threadId = requestedThreadId.Trim();
            bool exists = chatStore.ListThreads().Any(t => string.Equals(t.Id, threadId, StringComparison.Ordinal));
            if (!exists)
                throw new CliCommandException("thread_not_found", $"Thread '{threadId}' was not found.");
        }
        else
        {
            threadId = chatStore.CreateThread().Id;
        }

        GeminiAccountMetadata? observedGeminiMeta = null;
        var provider = ProviderRoutingHelper.CreateStreamingProvider(
            conn,
            session.OriginBoundHttp,
            () => session.Vault.ReadKey(conn.Id),
            meta => observedGeminiMeta = meta);

        var replyTurn = chatStore.BeginReply(threadId, prompt, conn);
        var promptHistory = ChatContextInspector.PrepareHistory(conn, chatStore.GetPromptHistory(threadId));
        var replyBuilder = new StringBuilder();
        TokenUsage? usage = null;

        try
        {
            await foreach (var evt in provider.StreamAsync(conn, promptHistory, cancellationToken).ConfigureAwait(false))
            {
                if (!string.IsNullOrEmpty(evt.Delta))
                    replyBuilder.Append(evt.Delta);

                if (evt.Usage is { } reported)
                {
                    usage = new TokenUsage(
                        reported.InputTokens ?? usage?.InputTokens,
                        reported.OutputTokens ?? usage?.OutputTokens);
                }
            }

            chatStore.UpdateReply(replyTurn.Id, replyBuilder.ToString(), "complete", usage);
            if (observedGeminiMeta is { ApiTier: not "unknown" } geminiMeta)
            {
                chatStore.UpdateConnectionAccountTier(conn.Id, geminiMeta.ApiTier);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryUpdateReplySafe(chatStore, replyTurn.Id, replyBuilder.ToString(), "interrupted", usage);
            throw;
        }
        catch (Exception)
        {
            TryUpdateReplySafe(chatStore, replyTurn.Id, replyBuilder.ToString(), "failed", usage);
            throw;
        }

        return new
        {
            threadId,
            turnId = replyTurn.Id,
            replyText = replyBuilder.ToString(),
            status = "complete",
            provider = conn.Provider,
            model = conn.Model,
            connectionId = conn.Id
        };
    }

    private static object HandleDestinationSwitch(CliSessionContext session, CliArgBag args)
    {
        string toId = args.RequireNonEmpty("to");
        string? fromId = args.Get("from");
        bool quotaExhausted = args.GetBool("quota-exhausted", defaultValue: false);
        int sharedTurns = args.GetInt32("shared-turns", defaultValue: 0);
        bool confirmed = args.GetBool("confirmed", defaultValue: false);
        bool dryRun = args.GetBool("dry-run", defaultValue: false);

        var chatStore = session.GetChatStore();
        var target = RequireConnection(chatStore, toId);
        ChatConnection? current = null;
        if (!string.IsNullOrWhiteSpace(fromId))
        {
            current = RequireConnection(chatStore, fromId.Trim());
        }

        bool isSelfSwitch = current is not null &&
                            string.Equals(current.Id, target.Id, StringComparison.Ordinal) &&
                            !quotaExhausted;

        var preview = DestinationSwitchInspector.Evaluate(current, target, quotaExhausted, sharedTurns);
        bool requiresConfirmation = !isSelfSwitch && preview.RequiresExplicitConfirmation;

        var previewDto = new
        {
            requiresExplicitConfirmation = requiresConfirmation,
            destinationConnectionId = preview.DestinationConnectionId,
            destinationDisplayName = preview.DestinationDisplayName,
            destinationProvider = preview.DestinationProvider,
            destinationOrigin = preview.DestinationOrigin,
            destinationBillingKind = ChatStore.FormatBillingKind(preview.DestinationBillingKind),
            dataDestinationLabel = preview.DataDestinationLabel,
            costSummary = preview.CostAndPrivacySummary,
            costAndPrivacySummary = preview.CostAndPrivacySummary,
            sharedContextTurnCount = preview.SharedContextTurnCount,
            blocksAutomaticPaidFallback = preview.BlocksAutomaticPaidFallback
        };

        if (dryRun)
            return previewDto;

        if (requiresConfirmation && !confirmed)
        {
            throw new CliCommandException(
                "confirmation_required",
                $"Switching to '{target.DisplayName}' ({preview.DataDestinationLabel}) requires explicit user confirmation.",
                previewDto);
        }

        session.SetActiveConnectionId(target.Id);

        return new
        {
            activeConnectionId = target.Id,
            requiresConfirmation,
            dataDestinationLabel = preview.DataDestinationLabel,
            billingKind = ChatStore.FormatBillingKind(preview.DestinationBillingKind),
            endpointOrigin = preview.DestinationOrigin,
            costSummary = preview.CostAndPrivacySummary,
            sharedContextTurnCount = preview.SharedContextTurnCount,
            blocksAutomaticPaidFallback = preview.BlocksAutomaticPaidFallback
        };
    }

    // ==================== F4–F10 Workspace Handlers ====================

    private static object HandleProjectCreate(CliSessionContext session, CliArgBag args)
    {
        string name = args.Get("name") ?? "";
        string? rootPath = args.Get("root-path");
        string? instructions = args.Get("instructions");
        string? id = args.Get("id");

        ProviderRoutingHelper.ValidateProjectRootNotFile(rootPath);

        var workspaceStore = session.GetWorkspaceStore();
        var created = workspaceStore.CreateProject(name, rootPath, instructions, id);
        return new
        {
            id = created.Id,
            name = created.Name,
            rootPath = created.RootPath,
            instructions = created.Instructions,
            activeProjectId = workspaceStore.GetActiveProjectId()
        };
    }

    private static object HandleProjectUpdate(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id", "id");
        string? name = args.Get("name");
        string? rootPath = args.Get("root-path");
        string? instructions = args.Get("instructions");

        ProviderRoutingHelper.ValidateProjectRootNotFile(rootPath);

        var workspaceStore = session.GetWorkspaceStore();
        var updated = workspaceStore.UpdateProject(projectId, name, rootPath, instructions);
        return new
        {
            id = updated.Id,
            name = updated.Name,
            rootPath = updated.RootPath,
            instructions = updated.Instructions
        };
    }

    private static object HandleProjectList(CliSessionContext session)
    {
        var workspaceStore = session.GetWorkspaceStore();
        var projects = workspaceStore.ListProjects();
        return new
        {
            activeProjectId = workspaceStore.GetActiveProjectId(),
            projects = projects.Select(static p => new
            {
                id = p.Id,
                name = p.Name,
                rootPath = p.RootPath,
                instructions = p.Instructions
            }).ToArray()
        };
    }

    private static object HandleProjectSwitch(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id", "id");
        var workspaceStore = session.GetWorkspaceStore();
        var (project, threadIds) = workspaceStore.SwitchProject(projectId);
        return new
        {
            activeProjectId = project.Id,
            project = new
            {
                id = project.Id,
                name = project.Name,
                rootPath = project.RootPath,
                instructions = project.Instructions
            },
            threadIds
        };
    }

    private static object HandleThreadCreate(CliSessionContext session, CliArgBag args)
    {
        string? rawTitle = args.Get("title");
        string? projectId = args.Get("project-id");
        bool isPrivate = args.GetBool("private", defaultValue: false);
        string draft = args.Get("draft") ?? "";

        var workspaceStore = session.GetWorkspaceStore();
        if (!string.IsNullOrWhiteSpace(projectId) && workspaceStore.GetProject(projectId) is null)
        {
            throw new WorkspaceNotFoundException("project_not_found", $"Project '{projectId}' was not found.");
        }

        var chatStore = session.GetChatStore();
        var createdThread = chatStore.CreateThread();
        string effectiveTitle = string.IsNullOrWhiteSpace(rawTitle) ? createdThread.Title : rawTitle.Trim();
        if (!string.IsNullOrWhiteSpace(rawTitle))
        {
            chatStore.RenameThread(createdThread.Id, effectiveTitle);
        }

        if (draft.Length > 0)
        {
            chatStore.SaveDraft(createdThread.Id, draft);
        }

        var binding = workspaceStore.BindThread(createdThread.Id, projectId, isPrivate, draft, effectiveTitle);
        return new
        {
            threadId = binding.ThreadId,
            title = binding.Title,
            projectId = binding.ProjectId,
            isPrivate = binding.IsPrivate,
            draft = binding.Draft
        };
    }

    private static async Task<object> HandleExplorerListAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string relativePath = args.Get("relative-path", "path") ?? "";
        var project = RequireProject(session.GetWorkspaceStore(), projectId);

        var entries = await session.Explorer
            .EnumerateDirectoryAsync(project.RootPath, relativePath, cancellationToken)
            .ConfigureAwait(false);

        return new
        {
            entries = entries.Select(FormatExplorerEntryDto).ToArray()
        };
    }

    private static async Task<object> HandleExplorerFilterAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string query = args.Get("query") ?? "";
        int limit = args.GetInt32("limit", defaultValue: 100);
        var project = RequireProject(session.GetWorkspaceStore(), projectId);

        var entries = await session.Explorer
            .FilterEntriesAsync(project.RootPath, query, limit, cancellationToken)
            .ConfigureAwait(false);

        return new
        {
            entries = entries.Select(FormatExplorerEntryDto).ToArray()
        };
    }

    private static object HandleExplorerAction(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string action = args.RequireNonEmpty("action");
        string path = args.RequireNonEmpty("path");
        string? target = args.Get("target");

        var project = RequireProject(session.GetWorkspaceStore(), projectId);
        var res = session.Explorer.ExecuteAction(project.RootPath, action, path, target, launchRevealProcess: false);

        return new
        {
            action = res.Action,
            resultPath = res.ResultPath,
            trashed = res.Trashed,
            revealExecutable = res.RevealExecutable,
            revealArguments = res.RevealArguments
        };
    }

    private static object HandleAssetImport(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string mode = args.RequireNonEmpty("mode");
        string? sourcePath = args.Get("source-path");
        string? libraryId = args.Get("library-id");

        var asset = session.GetWorkspaceStore().ImportAsset(projectId, mode, sourcePath, libraryId);
        return FormatAssetDto(asset);
    }

    private static object HandleAssetList(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        var assets = session.GetWorkspaceStore().ListAssets(projectId);
        return new
        {
            assets = assets.Select(FormatAssetDto).ToArray()
        };
    }

    private static object HandleAssetRefresh(CliSessionContext session, CliArgBag args)
    {
        string assetId = args.RequireNonEmpty("asset-id", "id");
        var workspaceStore = session.GetWorkspaceStore();
        var updated = workspaceStore.RefreshAssetStatus(assetId);
        session.PreviewLoader.Invalidate(updated.ResolvedPath);
        var revisions = workspaceStore.GetAssetRevisions(updated.Id);

        return new
        {
            assetId = updated.Id,
            healthStatus = WorkspaceFormatters.FormatHealthStatus(updated.HealthStatus),
            sha256 = updated.CurrentSha256,
            revisionNumber = updated.CurrentRevisionNumber,
            revisionId = updated.CurrentRevisionId,
            revisions = revisions.Select(static r => new
            {
                id = r.Id,
                revisionNumber = r.RevisionNumber,
                sha256 = r.Sha256,
                byteLength = r.ByteLength,
                recordedPath = r.RecordedPath
            }).ToArray()
        };
    }

    private static object HandleAssetRelink(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string assetId = args.RequireNonEmpty("asset-id", "id");
        string? newPath = args.Get("new-path");
        string? scanDir = args.Get("scan-dir");
        var workspaceStore = session.GetWorkspaceStore();

        if (!string.IsNullOrWhiteSpace(newPath))
        {
            string? priorPath = workspaceStore.GetAsset(assetId)?.ResolvedPath;
            var relinked = workspaceStore.RelinkExternalAsset(assetId, newPath);
            if (!string.IsNullOrWhiteSpace(priorPath))
                session.PreviewLoader.Invalidate(priorPath);
            session.PreviewLoader.Invalidate(relinked.ResolvedPath);
            return new
            {
                assetId = relinked.Id,
                relinked = true,
                resolvedPath = relinked.ResolvedPath,
                healthStatus = WorkspaceFormatters.FormatHealthStatus(relinked.HealthStatus),
                sha256 = relinked.CurrentSha256,
                revisionNumber = relinked.CurrentRevisionNumber,
                revisionId = relinked.CurrentRevisionId,
                candidates = Array.Empty<string>()
            };
        }

        if (!string.IsNullOrWhiteSpace(scanDir))
        {
            var candidates = workspaceStore.FindRelinkCandidates(assetId, scanDir, cancellationToken);
            var current = workspaceStore.GetAsset(assetId)
                ?? throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{assetId}' was not found.");
            return new
            {
                assetId = current.Id,
                relinked = false,
                resolvedPath = current.ResolvedPath,
                healthStatus = WorkspaceFormatters.FormatHealthStatus(current.HealthStatus),
                sha256 = current.CurrentSha256,
                revisionNumber = current.CurrentRevisionNumber,
                revisionId = current.CurrentRevisionId,
                candidates
            };
        }

        throw new WorkspaceValidationException("invalid_argument", "Provide --new-path or --scan-dir for asset-relink.");
    }

    private static async Task<object> HandlePreviewLoadAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? assetId = args.Get("asset-id");
        string? path = args.Get("path");
        var workspaceStore = session.GetWorkspaceStore();

        WorkspacePreview preview;
        if (!string.IsNullOrWhiteSpace(assetId))
        {
            preview = await session.PreviewLoader
                .LoadAssetAsync(workspaceStore, assetId, projectId, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (!string.IsNullOrWhiteSpace(path))
        {
            var project = RequireProject(workspaceStore, projectId);
            preview = await session.PreviewLoader
                .LoadWorkspacePathAsync(project.RootPath, path, cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            throw new WorkspaceValidationException("invalid_argument", "Provide --path or --asset-id for preview-load.");
        }

        return new
        {
            kind = WorkspaceFormatters.FormatPreviewKind(preview.Kind),
            mediaType = preview.MediaType,
            byteLength = preview.ByteLength,
            textContent = preview.TextContent,
            lineCount = preview.LineCount,
            truncated = preview.Truncated,
            imageWidth = preview.ImageWidth,
            imageHeight = preview.ImageHeight,
            fromCache = preview.FromCache
        };
    }

    private static object HandleAnnotationSave(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string assetId = args.RequireNonEmpty("asset-id");
        string kindRaw = args.RequireNonEmpty("kind");
        string note = args.Get("note") ?? "";

        var targetKind = WorkspaceFormatters.ParseAnnotationKind(kindRaw);
        var workspaceStore = session.GetWorkspaceStore();

        WorkspaceAnnotation saved;
        if (targetKind == AnnotationTargetKind.TextRange)
        {
            int startOffset = args.RequireInt32("start-offset");
            int endOffset = args.RequireInt32("end-offset");
            string? selectedText = args.Get("selected-text");
            saved = workspaceStore.SaveTextAnnotation(projectId, assetId, startOffset, endOffset, note, selectedText);
        }
        else
        {
            double x = args.RequireDouble("x");
            double y = args.RequireDouble("y");
            double width = args.RequireDouble("width");
            double height = args.RequireDouble("height");
            saved = workspaceStore.SaveImageAnnotation(projectId, assetId, new NormalizedRect(x, y, width, height), note);
        }

        return FormatAnnotationDto(saved);
    }

    private static object HandleAnnotationList(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? assetId = args.Get("asset-id");
        var annotations = session.GetWorkspaceStore().ListAnnotations(projectId, assetId, refreshAssets: true);
        return new
        {
            annotations = annotations.Select(FormatAnnotationDto).ToArray()
        };
    }

    private static async Task<object> HandleSearchQueryAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string query = args.Get("query") ?? "";
        bool reindex = args.GetBool("reindex", defaultValue: true);
        int limit = args.GetInt32("limit", defaultValue: 25);

        var hits = await session.GetWorkspaceStore()
            .SearchWorkspaceAsync(projectId, query, limit, reindex, cancellationToken)
            .ConfigureAwait(false);

        return new
        {
            hits = hits.Select(static h => new
            {
                projectId = h.ProjectId,
                assetId = h.AssetId,
                title = h.Title,
                snippet = h.Snippet,
                rank = h.Rank
            }).ToArray()
        };
    }

    private static object HandleMemoryPin(CliSessionContext session, CliArgBag args)
    {
        string scope = args.RequireNonEmpty("scope");
        string? projectId = args.Get("project-id");
        string fact = args.Get("fact") ?? "";
        string sourceKind = args.RequireNonEmpty("source-kind");
        string sourceId = args.RequireNonEmpty("source-id");
        string? sourceLabel = args.Get("source-label");

        var pinned = session.GetWorkspaceStore().PinMemory(scope, projectId, fact, sourceKind, sourceId, sourceLabel);
        return FormatMemoryDto(pinned);
    }

    private static object HandleMemoryManage(CliSessionContext session, CliArgBag args)
    {
        string action = args.RequireNonEmpty("action");
        string? memoryId = args.Get("memory-id", "id");
        string? fact = args.Get("fact");
        string? scopeRaw = args.Get("scope");
        string? projectId = args.Get("project-id");
        string? format = args.Get("format");
        string? query = args.Get("query");
        string? sourceLabel = args.Get("source-label");
        int limit = args.GetInt32("limit", defaultValue: 50);

        MemoryScope? scope = string.IsNullOrWhiteSpace(scopeRaw)
            ? null
            : WorkspaceFormatters.ParseMemoryScope(scopeRaw);

        var workspaceStore = session.GetWorkspaceStore();
        return NormalizeKey(action) switch
        {
            "edit" => new
            {
                memory = (object?)FormatMemoryDto(workspaceStore.EditMemory(memoryId ?? "", fact ?? "", sourceLabel)),
                memories = Array.Empty<object>(),
                exportedContent = (string?)null,
                forgotten = false
            },
            "forget" => new
            {
                memory = (object?)null,
                memories = Array.Empty<object>(),
                exportedContent = (string?)null,
                forgotten = workspaceStore.ForgetMemory(memoryId ?? "")
            },
            "export" => new
            {
                memory = (object?)null,
                memories = Array.Empty<object>(),
                exportedContent = (string?)workspaceStore.ExportMemories(format ?? "json", projectId, scope),
                forgotten = false
            },
            "list" => new
            {
                memory = (object?)null,
                memories = workspaceStore.ListMemories(projectId, scope).Select(FormatMemoryDto).ToArray(),
                exportedContent = (string?)null,
                forgotten = false
            },
            "search" => new
            {
                memory = (object?)null,
                memories = workspaceStore.SearchMemories(query, projectId, scope, limit).Select(FormatMemoryDto).ToArray(),
                exportedContent = (string?)null,
                forgotten = false
            },
            _ => throw new WorkspaceValidationException("invalid_argument", $"Unsupported memory-manage action '{action}'.")
        };
    }

    private static object HandleOutboundPreview(CliSessionContext session, CliArgBag args)
    {
        string threadId = args.RequireNonEmpty("thread-id");
        string connectionId = args.RequireNonEmpty("connection-id");
        string prompt = args.Get("prompt") ?? "";
        string? assetIdsRaw = args.Get("asset-ids");
        string? citationIdsRaw = args.Get("citation-ids", "citation-id");
        bool includePersonalMemory = args.GetBool("include-personal-memory", defaultValue: false);

        IReadOnlyList<string> assetIds = string.IsNullOrWhiteSpace(assetIdsRaw)
            ? []
            : ParseFlexibleStringList(assetIdsRaw, "asset-ids");
        IReadOnlyList<string> citationIds = string.IsNullOrWhiteSpace(citationIdsRaw)
            ? []
            : ParseFlexibleStringList(citationIdsRaw, "citation-ids");

        var workspaceStore = session.GetWorkspaceStore();
        var chatStore = session.GetChatStore();
        var draftAttachments = chatStore.GetDraftAttachments(threadId.Trim());

        var preview = OutboundContextAssembler.AssembleForThread(
            workspaceStore,
            chatStore,
            threadId,
            connectionId,
            prompt,
            assetIds,
            draftAttachments,
            includePersonalMemory,
            citationIds);

        return new
        {
            threadId = threadId.Trim(),
            projectId = preview.ProjectId,
            isPrivateThread = preview.IsPrivateThread,
            destinationLabel = preview.DestinationLabel,
            includedInstructions = preview.IncludedInstructions,
            includedAssets = preview.IncludedAssets.Select(static a => new
            {
                assetId = a.Id,
                fileName = a.FileName,
                displayLabel = a.DisplayLabel,
                mediaType = a.MediaType,
                byteLength = a.ByteLength,
                sha256 = a.CurrentSha256
            }).ToArray(),
            includedExternalResources = (preview.IncludedExternalResources ?? [])
                .Select(FormatExternalCitationDto)
                .ToArray(),
            includedMemories = preview.IncludedMemories.Select(static m => new
            {
                memoryId = m.Id,
                factText = m.FactText,
                scope = WorkspaceFormatters.FormatMemoryScope(m.Scope),
                sourceKind = WorkspaceFormatters.FormatMemorySourceKind(m.SourceKind),
                sourceId = m.SourceId,
                sourceLabel = m.SourceLabel
            }).ToArray(),
            omittedItems = preview.OmittedItems.Select(static o => new
            {
                itemKind = o.ItemKind,
                itemLabel = o.ItemLabel,
                reason = o.Reason
            }).ToArray(),
            serializedPayloadPreview = preview.SerializedPayloadPreview,
            estimatedBytes = preview.EstimatedBytes,
            estimatedTokens = preview.EstimatedTokens
        };
    }

    // ==================== DTO Formatters & Parsing ====================

    private static object FormatConnectionDto(ChatConnection conn, ICredentialStore vault)
    {
        string resolvedOrigin = DestinationSwitchInspector.ResolveDestinationOrigin(conn);
        return new
        {
            id = conn.Id,
            name = conn.DisplayName,
            provider = conn.Provider,
            model = conn.Model,
            accessKind = ChatStore.FormatAccessKind(conn.AccessKind),
            billingKind = ChatStore.FormatBillingKind(conn.BillingKind),
            endpointOrigin = conn.EndpointOrigin ?? resolvedOrigin,
            endpointBaseUrl = conn.EndpointBaseUrl,
            lifecycleState = ChatStore.FormatLifecycleState(conn.LifecycleState),
            accountTier = conn.AccountTier,
            workspaceId = conn.WorkspaceId,
            routeBadge = ExternalClientManager.GetRouteBadge(conn.AccessKind),
            dataDestinationLabel = DestinationSwitchInspector.FormatDataDestinationLabel(conn, resolvedOrigin),
            credentialRevision = conn.CredentialRevision,
            hasStoredSecret = vault.HasKey(conn.Id),
            thinkingEffort = ThinkingEffortFormatters.FormatWireValue(conn.ThinkingEffort),
            supportedThinkingEfforts = ProviderModelCatalog.GetSupportedThinkingEfforts(conn.Provider, conn.Model)
                .Select(ThinkingEffortFormatters.FormatWireValue)
                .ToArray(),
            capabilities = conn.Capabilities is null ? null : FormatCapabilitiesDto(conn.Capabilities)
        };
    }

    private static object FormatCapabilitiesDto(EndpointCapabilities capabilities) => new
    {
        text = capabilities.Text,
        streaming = capabilities.Streaming,
        vision = capabilities.Vision,
        attachments = capabilities.Attachments,
        tools = capabilities.Tools,
        citations = capabilities.Citations,
        audio = capabilities.Audio
    };

    private static object FormatExplorerEntryDto(ExplorerEntry entry) => new
    {
        name = entry.Name,
        relativePath = entry.RelativePath,
        fullPath = entry.FullPath,
        isDirectory = entry.IsDirectory,
        byteLength = entry.ByteLength,
        lastWriteUtc = entry.LastWriteUtc
    };

    private static object FormatAssetDto(WorkspaceAsset asset) => new
    {
        assetId = asset.Id,
        projectId = asset.ProjectId,
        linkKind = WorkspaceFormatters.FormatLinkKind(asset.LinkKind),
        displayLabel = asset.DisplayLabel,
        fileName = asset.FileName,
        mediaType = asset.MediaType,
        byteLength = asset.ByteLength,
        sha256 = asset.CurrentSha256,
        revisionNumber = asset.CurrentRevisionNumber,
        revisionId = asset.CurrentRevisionId,
        resolvedPath = asset.ResolvedPath,
        libraryItemId = asset.LibraryItemId,
        healthStatus = WorkspaceFormatters.FormatHealthStatus(asset.HealthStatus)
    };

    private static object FormatAnnotationDto(WorkspaceAnnotation annotation) => new
    {
        annotationId = annotation.Id,
        projectId = annotation.ProjectId,
        assetId = annotation.AssetId,
        kind = WorkspaceFormatters.FormatAnnotationKind(annotation.TargetKind),
        sourceRevisionId = annotation.SourceRevisionId,
        sourceSha256 = annotation.SourceSha256,
        isStale = annotation.IsStale,
        note = annotation.Note,
        startOffset = annotation.StartOffset,
        endOffset = annotation.EndOffset,
        selectedText = annotation.SelectedText,
        region = annotation.ImageRegion is null ? null : new
        {
            x = annotation.ImageRegion.X,
            y = annotation.ImageRegion.Y,
            width = annotation.ImageRegion.Width,
            height = annotation.ImageRegion.Height
        }
    };

    private static object FormatMemoryDto(MemoryRecord memory) => new
    {
        memoryId = memory.Id,
        scope = WorkspaceFormatters.FormatMemoryScope(memory.Scope),
        projectId = memory.ProjectId,
        factText = memory.FactText,
        sourceKind = WorkspaceFormatters.FormatMemorySourceKind(memory.SourceKind),
        sourceId = memory.SourceId,
        sourceLabel = memory.SourceLabel,
        isPinned = memory.IsPinned
    };

    private static ChatConnection RequireConnection(ChatStore store, string id) =>
        store.GetConnection(id)
        ?? throw new CliCommandException("connection_not_found", $"Connection '{id}' was not found.");

    private static WorkspaceProject RequireProject(WorkspaceStore store, string projectId) =>
        store.GetProject(projectId)
        ?? throw new WorkspaceNotFoundException("project_not_found", $"Project '{projectId}' was not found.");

    private static object HandleAssetRemove(CliSessionContext session, CliArgBag args)
    {
        string assetId = args.RequireNonEmpty("asset-id");
        var wsStore = session.GetWorkspaceStore();
        bool removed = wsStore.RemoveAsset(assetId);
        if (!removed)
            throw new WorkspaceNotFoundException("asset_not_found", $"Asset '{assetId}' was not found.");
        return new { assetId, removed = true };
    }

    private static object HandleLibraryTrial(CliSessionContext session, CliArgBag args)
    {
        string action = NormalizeKey(args.Get("action") ?? "overview");
        var wsStore = session.GetWorkspaceStore();

        switch (action)
        {
            case "overview":
                return wsStore.GetLibrarySharingOverview();

            case "record":
            {
                string note = args.RequireNonEmpty("note");
                string? pid = args.Get("project-id");
                var recorded = wsStore.RecordLibraryTrialObservation(pid, note);
                return new { recorded };
            }

            case "export":
            {
                string format = args.Get("format") ?? "markdown";
                string content = wsStore.ExportLibraryTrialReport(format);
                return new { format = format.Trim().ToLowerInvariant(), content };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported library-trial action '{action}'.");
        }
    }

    private static void TryUpdateReplySafe(ChatStore store, string turnId, string text, string status, TokenUsage? usage)
    {
        try
        {
            store.UpdateReply(turnId, text, status, usage);
        }
        catch (Exception)
        {
        }
    }

    private static ConnectionAccessKind ParseAccessKindArg(string raw) => NormalizeKey(raw) switch
    {
        "nativechat" or "native" => ConnectionAccessKind.NativeChat,
        "subscriptionsession" or "subscription" or "session" => ConnectionAccessKind.SubscriptionSession,
        "externalhandoff" or "handoff" => ConnectionAccessKind.ExternalHandoff,
        _ => throw new CliCommandException("invalid_argument", $"Unsupported access-kind '{raw}'.")
    };

    private static BillingProfileKind ParseBillingKindArg(string raw) => NormalizeKey(raw) switch
    {
        "workapi" or "work" => BillingProfileKind.WorkApi,
        "personalsubscription" or "subscription" => BillingProfileKind.PersonalSubscription,
        "personalapi" or "personal" => BillingProfileKind.PersonalApi,
        "localendpoint" or "local" => BillingProfileKind.LocalEndpoint,
        _ => throw new CliCommandException("invalid_argument", $"Unsupported billing-kind '{raw}'.")
    };

    private static SessionLifecycleState ParseLifecycleArg(string raw) => NormalizeKey(raw) switch
    {
        "active" => SessionLifecycleState.Active,
        "signedout" => SessionLifecycleState.SignedOut,
        "cancelled" or "canceled" => SessionLifecycleState.Cancelled,
        "expired" => SessionLifecycleState.Expired,
        "revoked" => SessionLifecycleState.Revoked,
        "quotaexhausted" => SessionLifecycleState.QuotaExhausted,
        _ => throw new CliCommandException("invalid_argument", $"Unsupported lifecycle state '{raw}'.")
    };

    private static (string Code, string Message, object? Preview) MapException(Exception ex)
    {
        switch (ex)
        {
            case CliCommandException cmdEx:
                return (EnsureSnakeCase(cmdEx.ErrorCode), cmdEx.Message, cmdEx.PreviewPayload);

            case ConnectorScopeConsentRequiredException scopeEx:
                return (
                    "scope_consent_required",
                    scopeEx.Message,
                    new
                    {
                        connectorId = scopeEx.ConnectorId,
                        currentScopes = scopeEx.CurrentScopes,
                        requiredScopes = scopeEx.RequiredScopes,
                        missingScopes = scopeEx.MissingScopes
                    });

            case WorkspaceException wsEx:
                return (EnsureSnakeCase(wsEx.ErrorCode), wsEx.Message, null);

            case ProviderServiceException provEx:
            {
                string code = provEx.Kind switch
                {
                    ProviderErrorKind.OriginMismatch => "origin_mismatch",
                    ProviderErrorKind.InvalidKey => "authentication_failed",
                    ProviderErrorKind.BalanceExhausted => "balance_exhausted",
                    ProviderErrorKind.SessionInactive => "session_inactive",
                    ProviderErrorKind.QuotaExhausted => "quota_exhausted",
                    ProviderErrorKind.RateLimited => "rate_limited",
                    ProviderErrorKind.AccessDenied => "access_denied",
                    ProviderErrorKind.ContextTooLarge => "context_too_large",
                    ProviderErrorKind.UnsupportedContent => "unsupported_content",
                    ProviderErrorKind.Unavailable => "provider_unavailable",
                    ProviderErrorKind.InvalidResponse => "invalid_response",
                    ProviderErrorKind.Incomplete => "stream_incomplete",
                    _ => "request_rejected"
                };
                return (code, provEx.Message, null);
            }

            case OpenAiChatException openAiEx:
            {
                string code = openAiEx.Category switch
                {
                    OpenAiChatError.Unauthorized => "authentication_failed",
                    OpenAiChatError.Forbidden => "access_denied",
                    OpenAiChatError.QuotaExhausted => "quota_exhausted",
                    OpenAiChatError.RateLimit => "rate_limited",
                    OpenAiChatError.ContextTooLarge => "context_too_large",
                    OpenAiChatError.UnsupportedContent => "unsupported_content",
                    OpenAiChatError.ModelNotFound => "model_not_found",
                    OpenAiChatError.Unavailable or OpenAiChatError.Transport => "provider_unavailable",
                    OpenAiChatError.Incomplete => "stream_incomplete",
                    _ => "request_rejected"
                };
                return (code, openAiEx.Message, null);
            }

            case SqliteException sqliteEx when sqliteEx.SqliteErrorCode is 5 or 6:
                return ("database_locked", sqliteEx.Message, null);

            case SqliteException sqliteEx:
                return ("database_error", sqliteEx.Message, null);

            case ArgumentException argEx:
                return ("invalid_argument", argEx.Message, null);

            case InvalidOperationException invEx when invEx.Message.Contains("no longer exists", StringComparison.OrdinalIgnoreCase):
                return ("connection_not_found", invEx.Message, null);

            case InvalidOperationException invEx:
                return ("invalid_operation", invEx.Message, null);

            case IOException ioEx:
                return ("io_error", ioEx.Message, null);

            case OperationCanceledException oce:
                return ("cancelled", oce.Message, null);

            default:
                return ("internal_error", ex.Message, null);
        }
    }

    private static string EnsureSnakeCase(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "internal_error";

        var sb = new StringBuilder(raw.Length);
        bool prevUnderscore = false;
        foreach (char c in raw.Trim())
        {
            if (c is (>= 'a' and <= 'z') or (>= '0' and <= '9'))
            {
                sb.Append(c);
                prevUnderscore = false;
            }
            else if (c is >= 'A' and <= 'Z')
            {
                sb.Append(char.ToLowerInvariant(c));
                prevUnderscore = false;
            }
            else if (!prevUnderscore && sb.Length > 0)
            {
                sb.Append('_');
                prevUnderscore = true;
            }
        }

        while (sb.Length > 0 && sb[^1] == '_')
            sb.Length--;

        if (sb.Length == 0 || sb[0] is < 'a' or > 'z')
            return "error_" + sb;

        return sb.ToString();
    }

    private static string BuildErrorJson(string code, string message, object? preview = null)
    {
        string safeCode = EnsureSnakeCase(code);
        string safeMessage = string.IsNullOrWhiteSpace(message) ? safeCode : message;
        if (preview is not null)
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                error = new
                {
                    code = safeCode,
                    message = safeMessage,
                    preview
                }
            }, WireJsonOptions);
        }

        return JsonSerializer.Serialize(new
        {
            ok = false,
            error = new
            {
                code = safeCode,
                message = safeMessage
            }
        }, WireJsonOptions);
    }

    private static async Task WriteEnvelopeAsync(string jsonLine)
    {
        await Console.Out.WriteLineAsync(jsonLine).ConfigureAwait(false);
        await Console.Out.FlushAsync().ConfigureAwait(false);
    }

    private static bool TryParseInvocation(
        string[] args,
        int cliIndex,
        out string? modeOrCommand,
        out string? profileDir,
        out bool isolatedVault,
        out CliArgBag bag,
        out string? parseError)
    {
        modeOrCommand = null;
        profileDir = null;
        isolatedVault = false;
        bag = new CliArgBag();
        parseError = null;

        int i = cliIndex + 1;
        while (i < args.Length)
        {
            string token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                string rawOption = token[2..];
                if (rawOption.Length == 0)
                {
                    parseError = "Empty '--' flag is not allowed.";
                    return false;
                }

                string keyName;
                string? inlineVal = null;
                int eqIdx = rawOption.IndexOf('=');
                if (eqIdx >= 0)
                {
                    keyName = rawOption[..eqIdx];
                    inlineVal = rawOption[(eqIdx + 1)..];
                }
                else
                {
                    keyName = rawOption;
                }

                string normalized = NormalizeKey(keyName);
                if (normalized == "isolatedvault")
                {
                    if (inlineVal is not null)
                    {
                        isolatedVault = !string.Equals(inlineVal, "false", StringComparison.OrdinalIgnoreCase) && inlineVal != "0";
                        i++;
                        continue;
                    }

                    if (i + 1 < args.Length &&
                        (string.Equals(args[i + 1], "true", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(args[i + 1], "false", StringComparison.OrdinalIgnoreCase)))
                    {
                        isolatedVault = string.Equals(args[i + 1], "true", StringComparison.OrdinalIgnoreCase);
                        i += 2;
                        continue;
                    }

                    isolatedVault = true;
                    i++;
                    continue;
                }

                if (SwitchCapableBooleanKeys.Contains(normalized))
                {
                    if (inlineVal is not null)
                    {
                        bag.Set(keyName, inlineVal);
                        i++;
                        continue;
                    }

                    if (i + 1 < args.Length &&
                        (string.Equals(args[i + 1], "true", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(args[i + 1], "false", StringComparison.OrdinalIgnoreCase) ||
                         args[i + 1] is "1" or "0" ||
                         string.Equals(args[i + 1], "yes", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(args[i + 1], "no", StringComparison.OrdinalIgnoreCase)))
                    {
                        bag.Set(keyName, args[i + 1]);
                        i += 2;
                        continue;
                    }

                    bag.Set(keyName, "true");
                    i++;
                    continue;
                }

                string value;
                if (inlineVal is not null)
                {
                    value = inlineVal;
                    i++;
                }
                else
                {
                    if (i + 1 >= args.Length)
                    {
                        parseError = $"Missing value for option '--{keyName}'.";
                        return false;
                    }

                    // Negative numbers ("-3", "-0.1") and free-text/non-flag payloads starting with "--"
                    // (e.g., "--content" followed by "-- SQL comment" or "---\nyaml: 1") are consumed cleanly,
                    // while omitting a non-free-text option's value right before a real CLI "--flag" is caught.
                    if (LooksLikeSubsequentCliFlag(args[i + 1], normalized))
                    {
                        parseError = $"Missing value for option '--{keyName}' before '{args[i + 1]}'.";
                        return false;
                    }

                    value = args[i + 1];
                    i += 2;
                }

                if (normalized == "profiledir")
                {
                    profileDir = value;
                }
                else
                {
                    bag.Set(keyName, value);
                }

                continue;
            }

            if (modeOrCommand is null && !token.StartsWith('-'))
            {
                modeOrCommand = token;
                i++;
                continue;
            }

            if (string.Equals(NormalizeKey(modeOrCommand), "remote", StringComparison.Ordinal) &&
                !bag.Has("action") &&
                !token.StartsWith('-'))
            {
                bag.Set("action", token);
                i++;
                continue;
            }

            parseError = $"Unexpected positional or malformed argument '{token}'.";
            return false;
        }

        return true;
    }

    private static readonly HashSet<string> SwitchCapableBooleanKeys = new(StringComparer.Ordinal)
    {
        "approveplan",
        "resume",
        "background",
        "nowait",
        "wait",
        "async",
        "includepreview",
        "embed",
        "allowoverwriteoriginal",
        "ignorecancel",
        "approve",
        "enabled",
        "markrevoked",
        "forcerefresh",
        "usebuiltinfixture",
        "useloopbackfixture",
        "headless",
        "capturescreenshot",
        "activatewindow",
        "includeminimized",
        "includerevoked",
        "pauseonmissinggrant",
        "requiregrant",
        "acknowledgewarning",
        "acknowledgedisclosure",
        "acknowledgelocaldisclosure",
        "acknowledgeproviderdisclosure",
        "confirmdestructive",
        "destructiveconfirmed",
        "pressenter",
        "clearfirst",
        "submit",
        "fullpage",
        "allowprivateprovideraudio",
        "enableautomationtools",
        "allowloopbacktest",
        "allowloopback",
        "autoshareprojects",
        "autoshare"
    };

    private static readonly HashSet<string> FreeTextValueKeys = new(StringComparer.Ordinal)
    {
        "content",
        "prompt",
        "draft",
        "title",
        "description",
        "reason",
        "note",
        "fact",
        "query",
        "filter",
        "objective",
        "role",
        "rolename",
        "expectedeffects",
        "effects",
        "instructions",
        "selectedtext",
        "sourcelabel",
        "changesummary",
        "specjson",
        "operationsjson",
        "modelsjson",
        "manifestjson",
        "text",
        "value",
        "url",
        "selector",
        "simulatetranscript",
        "fieldsjson",
        "windowtitle"
    };

    private static readonly HashSet<string> KnownCliOptionKeys = new(StringComparer.Ordinal)
    {
        "cli", "uiselfcheck", "uisnapshotdir", "profiledir", "isolatedvault", "documentworker",
        "pluginhost", "mcpfixtureserver",
        "client", "workspace", "exe", "id", "prompt", "threadid", "approvalpolicy", "approvaldecision",
        "name", "provider", "model", "models", "modelsjson", "thinkingeffort", "effort", "accesskind", "billingkind", "lifecycle", "endpointurl", "endpoint", "baseurl", "endpointorigin",
        "accounttier", "workspaceid", "apikey", "action", "to", "from", "quotaexhausted", "sharedturns",
        "confirmed", "dryrun", "rootpath", "instructions", "projectid", "private", "draft", "title",
        "relativepath", "path", "query", "limit", "target", "mode", "sourcepath", "libraryid", "assetid",
        "newpath", "scandir", "kind", "note", "startoffset", "endoffset", "selectedtext", "x", "y",
        "width", "height", "reindex", "scope", "fact", "sourcekind", "sourceid", "sourcelabel", "memoryid",
        "format", "connectionid", "connection", "assetids", "includepersonalmemory",
        "stepsjson", "steps", "taskid", "targetpath", "description", "operationid", "argumentsjson", "arguments",
        "stepid", "stepids", "orderedstepids", "capability", "scopekind", "decision", "scopepath", "reason",
        "grantid", "maxbytes", "pathprefix", "content", "contentbase64", "contentfile", "stagedid",
        "stagedchangeid", "executable", "command", "workingdir", "workingdirectory", "cwd", "expectedeffects",
        "effects", "timeoutms", "timeout", "maxoutputbytes", "commandrunid", "codexexe", "codexargsjson",
        "codexargs", "argsjson", "args", "approvalid", "activemode", "selectedassetidsjson", "selectedassetids",
        "selectionstart", "selectionend", "caretindex", "chatscrolly", "chatscrolloffsety",
        "selectedtaskid", "selectedstepid", "selectedexplorerpath", "selectedexplorerrelativepath",
        "workscrolly", "workscrolloffsety",
        "policy", "approveplan", "resume", "inlinedecision",
        "agentrunid", "parentagentrunid", "role", "rolename", "objective",
        "simulatedurationms", "background", "nowait", "wait", "async",
        "filter", "maxdepth", "caret", "changeid", "left", "right", "layout", "presentation",
        "protocolversion", "maxmemorybytes", "idlems", "faultkind", "hangms", "allocatebytes", "ignorecancel", "corpusdir",
        "attachmentpath", "attachmentpaths", "libraryitemid", "libraryitemids", "filename", "specjson", "spec",
        "artifactid", "sourceassetid", "sourceattachmentid", "sourcelibraryitemid", "operationsjson", "operations",
        "changesummary", "authorkind", "author", "revisionnumber", "revision", "includepreview",
        "leftrevision", "rightrevision", "anchorkind", "anchorref", "rect", "embed", "outputpath",
        "allowoverwriteoriginal", "baselinepath", "targetartifactid", "selectionanchor",
        "transport", "bearertoken", "serverid", "providerid", "uri", "resourceuri", "promptname",
        "tool", "cancelafterms", "manifestpath", "manifestjson", "pluginid", "approvedcapabilities", "capabilities",
        "connectorid", "authurl", "tokenurl", "revokeurl", "clientid", "scopes", "redirecturi",
        "sessionid", "code", "state", "enabled", "fileid", "baserevision", "citationid", "citationids",
        "writebackid", "approve", "markrevoked", "forcerefresh", "usebuiltinfixture",
        "negotiateversion", "tracefile", "exitcode", "pagesize",
        "profilename", "cdpurl", "cdpport", "useloopbackfixture", "browserexe", "headless", "url",
        "tabid", "historyentryid", "selector", "refid", "text", "clearfirst", "pressenter", "fieldsjson",
        "submit", "deltax", "deltay", "direction", "fullpage", "button", "stopafterms", "takeoverafterms",
        "hwnd", "actionkind", "endx", "endy", "key", "dpiscale", "capturescreenshot", "activatewindow",
        "sessionowner", "processname", "exepath", "executablepath", "windowtitle", "uiaaction",
        "automationid", "controlname", "controltype", "value", "grantdecision", "displayindex",
        "highlightx", "highlighty", "requiregrant", "pauseonmissinggrant", "maxnodes", "traceid",
        "includeminimized", "includerevoked", "holdms",
        "acknowledgewarning", "destpath", "destinationpath", "confirmdestructive", "destructiveconfirmed",
        "scriptpath", "shell", "journalid", "category",
        "deviceid", "devicename", "acknowledgedisclosure", "acknowledgelocaldisclosure",
        "acknowledgeproviderdisclosure", "wavpath", "simulatetranscript", "simulatefault",
        "silencetimeoutms", "maxrecordms", "allowprivateprovideraudio", "enableautomationtools",
        "host", "port", "allowloopbacktest", "allowloopback", "autoshareprojects", "autoshare",
        "sharedprojectids", "sharedprojectidsjson", "capabilityceiling"
    };

    private static bool LooksLikeSubsequentCliFlag(string token, string currentNormalizedKey)
    {
        if (FreeTextValueKeys.Contains(currentNormalizedKey))
            return false;

        if (!token.StartsWith("--", StringComparison.Ordinal) || token.Length <= 2)
            return false;

        foreach (char ch in token)
        {
            if (char.IsWhiteSpace(ch))
                return false;
        }

        int eqIdx = token.IndexOf('=', 2);
        ReadOnlySpan<char> flagSpan = eqIdx >= 0 ? token.AsSpan(2, eqIdx - 2) : token.AsSpan(2);
        if (flagSpan.IsEmpty)
            return false;

        foreach (char ch in flagSpan)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
                return false;
        }

        return KnownCliOptionKeys.Contains(NormalizeKey(flagSpan.ToString()));
    }

    internal static string NormalizeKey(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return "";

        Span<char> buf = raw.Length <= 128 ? stackalloc char[raw.Length] : new char[raw.Length];
        int len = 0;
        foreach (char ch in raw)
        {
            if (ch is '-' or '_' or ' ')
                continue;
            buf[len++] = char.ToLowerInvariant(ch);
        }

        return new string(buf[..len]);
    }

    private static bool TryGetJsonProp(JsonElement obj, string targetName, out JsonElement value)
    {
        if (obj.TryGetProperty(targetName, out value))
            return true;

        string targetNorm = NormalizeKey(targetName);
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(NormalizeKey(prop.Name), targetNorm, StringComparison.Ordinal))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ReadJsonPropString(JsonElement obj, string name) =>
        TryGetJsonProp(obj, name, out var val) ? ConvertJsonElementToString(val) : null;

    private static string? ConvertJsonElementToString(JsonElement val) => val.ValueKind switch
    {
        JsonValueKind.String => val.GetString(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => val.GetRawText(),
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => val.GetRawText()
    };

    private sealed class CliArgBag
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public void Set(string key, string value)
        {
            string norm = NormalizeKey(key);
            if (norm.Length > 0)
                _values[norm] = value;
        }

        public string? Get(params ReadOnlySpan<string> keys)
        {
            foreach (var key in keys)
            {
                if (_values.TryGetValue(NormalizeKey(key), out var val))
                    return val;
            }

            return null;
        }

        public bool Has(params ReadOnlySpan<string> keys)
        {
            foreach (var key in keys)
            {
                if (_values.ContainsKey(NormalizeKey(key)))
                    return true;
            }

            return false;
        }

        public int? GetOptionalInt32(params ReadOnlySpan<string> keys)
        {
            string? raw = Get(keys);
            if (string.IsNullOrWhiteSpace(raw))
            {
                if (raw is not null)
                {
                    string primary = keys.Length > 0 ? keys[0] : "argument";
                    throw new CliCommandException("invalid_argument", $"Invalid integer value '{raw}' for '--{primary}'.");
                }

                return null;
            }

            if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                string primary = keys.Length > 0 ? keys[0] : "argument";
                throw new CliCommandException("invalid_argument", $"Invalid integer value '{raw}' for '--{primary}'.");
            }

            return parsed;
        }

        public long? GetOptionalInt64(params ReadOnlySpan<string> keys)
        {
            string? raw = Get(keys);
            if (string.IsNullOrWhiteSpace(raw))
            {
                if (raw is not null)
                {
                    string primary = keys.Length > 0 ? keys[0] : "argument";
                    throw new CliCommandException("invalid_argument", $"Invalid integer value '{raw}' for '--{primary}'.");
                }

                return null;
            }

            if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
            {
                string primary = keys.Length > 0 ? keys[0] : "argument";
                throw new CliCommandException("invalid_argument", $"Invalid integer value '{raw}' for '--{primary}'.");
            }

            return parsed;
        }

        public double? GetOptionalDouble(params ReadOnlySpan<string> keys)
        {
            string? raw = Get(keys);
            if (string.IsNullOrWhiteSpace(raw))
            {
                if (raw is not null)
                {
                    string primary = keys.Length > 0 ? keys[0] : "argument";
                    throw new CliCommandException("invalid_argument", $"Invalid number value '{raw}' for '--{primary}'.");
                }

                return null;
            }

            if (!double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ||
                !double.IsFinite(parsed))
            {
                string primary = keys.Length > 0 ? keys[0] : "argument";
                throw new CliCommandException("invalid_argument", $"Invalid finite number value '{raw}' for '--{primary}'.");
            }

            return parsed;
        }

        public string RequireNonEmpty(params ReadOnlySpan<string> keys)
        {
            string? val = Get(keys);
            if (string.IsNullOrWhiteSpace(val))
            {
                string primary = keys.Length > 0 ? keys[0] : "argument";
                throw new CliCommandException("invalid_argument", $"Required argument '--{primary}' is missing or empty.");
            }

            return val.Trim();
        }

        public bool GetBool(string key, bool defaultValue)
        {
            string? raw = Get(key);
            if (string.IsNullOrWhiteSpace(raw))
                return defaultValue;

            return raw.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "yes" => true,
                "false" or "0" or "no" => false,
                _ => throw new CliCommandException("invalid_argument", $"Invalid boolean value '{raw}' for '--{key}'.")
            };
        }

        public int GetInt32(string key, int defaultValue)
        {
            string? raw = Get(key);
            if (string.IsNullOrWhiteSpace(raw))
                return defaultValue;

            if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                throw new CliCommandException("invalid_argument", $"Invalid integer value '{raw}' for '--{key}'.");

            return parsed;
        }

        public int RequireInt32(string key)
        {
            string? raw = Get(key);
            if (string.IsNullOrWhiteSpace(raw) ||
                !int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                throw new CliCommandException("invalid_argument", $"Valid integer '--{key}' is required.");
            }

            return parsed;
        }

        public double RequireDouble(string key)
        {
            string? raw = Get(key);
            if (string.IsNullOrWhiteSpace(raw) ||
                !double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ||
                !double.IsFinite(parsed))
            {
                throw new CliCommandException("invalid_argument", $"Valid finite number '--{key}' is required.");
            }

            return parsed;
        }
    }

    private sealed class CliSessionContext : IAsyncDisposable, IDisposable
    {
        private readonly string _profileDir;
        private ChatStore? _chatStore;
        private WorkspaceStore? _workspaceStore;
        private WorkCoordinator? _workCoordinator;
        private ConnectorRuntimeManager? _connectorRuntime;
        private M8AutomationRuntime? _automationRuntime;
        private DesktopLockLease? _heldDesktopLease;
        private WorkAgentRunner? _workAgentRunner;
        private DocumentWorkerClient? _documentWorker;
        private ChatArtifactCoordinator? _chatArtifactCoordinator;
        private bool _disposed;

        public CliSessionContext(string profileDir, bool isolatedVault, bool isBatchSession = false)
        {
            _profileDir = profileDir;
            IsBatchSession = isBatchSession;
            Vault = isolatedVault
                ? new DpapiIsolatedCredentialStore(profileDir)
                : WindowsCredentialManagerStore.Instance;
            OriginBoundHttp = OriginCredentialGuard.CreateOriginBoundHttpClient();
            ExternalClients = new ExternalClientManager();
            Explorer = new ScopedFileExplorer();
            PreviewLoader = new WorkspacePreviewLoader();
        }

        public string ProfileDirectory => _profileDir;
        public bool IsBatchSession { get; }
        public ICredentialStore Vault { get; }
        public HttpClient OriginBoundHttp { get; }
        public ExternalClientManager ExternalClients { get; }
        public ScopedFileExplorer Explorer { get; }
        public WorkspacePreviewLoader PreviewLoader { get; }
        public string? ActiveConnectionId { get; private set; }

        public void SetActiveConnectionId(string connectionId) => ActiveConnectionId = connectionId;

        public ChatStore GetChatStore()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_chatStore is not null)
                return _chatStore;

            try
            {
                _chatStore = new ChatStore(Path.Combine(_profileDir, "conversations.db"));
                return _chatStore;
            }
            catch (IOException ex)
            {
                throw new CliCommandException("profile_locked", $"Profile chat database is locked by another process: {ex.Message}");
            }
        }

        public WorkspaceStore GetWorkspaceStore()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_workspaceStore is not null)
                return _workspaceStore;

            try
            {
                _workspaceStore = new WorkspaceStore(_profileDir);
                return _workspaceStore;
            }
            catch (IOException ex)
            {
                throw new CliCommandException("profile_locked", $"Profile workspace database is locked by another process: {ex.Message}");
            }
        }

        public WorkCoordinator GetWorkCoordinator()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _workCoordinator ??= new WorkCoordinator(GetWorkspaceStore());
        }

        public ConnectorRuntimeManager GetConnectorRuntime()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _connectorRuntime ??= new ConnectorRuntimeManager(
                store: GetWorkspaceStore(),
                secretStore: new DelegateConnectorSecretStore(
                    readSecret: keyId => Vault.ReadKey(keyId),
                    saveSecret: (keyId, encoded) => Vault.SaveKey(keyId, encoded),
                    removeSecret: keyId => Vault.RemoveKey(keyId),
                    hasSecret: keyId => Vault.HasKey(keyId)),
                coordinator: GetWorkCoordinator(),
                httpClient: OriginBoundHttp);
        }

        public DocumentWorkerClient GetDocumentWorker()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _documentWorker ??= new DocumentWorkerClient();
        }

        public (bool IsRunning, int? CurrentPid, int TotalStarts) PeekDocumentWorkerStatus() =>
            (_documentWorker?.IsWorkerRunning ?? false,
             _documentWorker?.CurrentWorkerPid,
             _documentWorker?.TotalWorkerStarts ?? 0);

        public async Task<DocumentWorkerClient> ConfigureDocumentWorkerAsync(int? customIdleMs, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!customIdleMs.HasValue)
                return GetDocumentWorker();

            var desiredIdle = TimeSpan.FromMilliseconds(Math.Max(50, customIdleMs.Value));
            if (_documentWorker is not null && _documentWorker.Options.IdleShutdownDelay == desiredIdle)
                return _documentWorker;

            if (_chatArtifactCoordinator is not null)
            {
                await _chatArtifactCoordinator.DisposeAsync().ConfigureAwait(false);
                _chatArtifactCoordinator = null;
            }

            if (_workAgentRunner is not null)
            {
                await _workAgentRunner.DisposeAsync().ConfigureAwait(false);
                _workAgentRunner = null;
            }

            if (_documentWorker is not null)
            {
                await _documentWorker.ShutdownAsync(cancellationToken).ConfigureAwait(false);
                await _documentWorker.DisposeAsync().ConfigureAwait(false);
            }

            _documentWorker = new DocumentWorkerClient(new DocumentWorkerOptions
            {
                IdleShutdownDelay = desiredIdle
            });
            return _documentWorker;
        }

        public M8AutomationRuntime GetAutomationRuntime()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _automationRuntime ??= new M8AutomationRuntime(
                store: GetWorkspaceStore(),
                coordinator: GetWorkCoordinator(),
                httpClient: OriginBoundHttp,
                readApiKey: connId => Vault.ReadKey(connId));
        }

        public DesktopLockLease AcquireAndHoldDesktopLease(
            string sessionOwnerId,
            string? projectId = null,
            string? taskId = null,
            string? threadId = null,
            string? agentRunId = null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var runtime = GetAutomationRuntime();
            var lease = runtime.DesktopLock.Acquire(sessionOwnerId, projectId, taskId, threadId, agentRunId);
            _heldDesktopLease?.Dispose();
            _heldDesktopLease = lease;
            return lease;
        }

        public bool ReleaseHeldDesktopLease()
        {
            if (_heldDesktopLease is null)
                return false;

            _heldDesktopLease.Dispose();
            _heldDesktopLease = null;
            return true;
        }

        public ChatArtifactCoordinator GetChatArtifactCoordinator()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _chatArtifactCoordinator ??= new ChatArtifactCoordinator(
                workspaceStore: GetWorkspaceStore(),
                chatStore: GetChatStore(),
                worker: GetDocumentWorker(),
                httpClient: OriginBoundHttp,
                readApiKey: connId => Vault.ReadKey(connId),
                connectorRuntime: GetConnectorRuntime(),
                automationRuntime: GetAutomationRuntime(),
                ownsAutomationRuntime: false);
        }

        public WorkAgentRunner GetWorkAgentRunner()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_workAgentRunner is not null)
                return _workAgentRunner;

            var store = GetWorkspaceStore();
            _ = store.ReconcileOrphanedRunningAgentRuns();
            _workAgentRunner = new WorkAgentRunner(
                store: store,
                chatStore: GetChatStore(),
                coordinator: GetWorkCoordinator(),
                httpClient: OriginBoundHttp,
                readApiKey: connId => Vault.ReadKey(connId),
                documentWorker: GetDocumentWorker(),
                connectorRuntime: GetConnectorRuntime(),
                automationRuntime: GetAutomationRuntime(),
                ownsAutomationRuntime: false);
            return _workAgentRunner;
        }

        public async Task ReleaseStoresAsync()
        {
            ReleaseHeldDesktopLease();

            if (_chatArtifactCoordinator is not null)
            {
                await _chatArtifactCoordinator.DisposeAsync().ConfigureAwait(false);
                _chatArtifactCoordinator = null;
            }

            if (_workAgentRunner is not null)
            {
                await _workAgentRunner.DisposeAsync().ConfigureAwait(false);
                _workAgentRunner = null;
            }

            if (_automationRuntime is not null)
            {
                await _automationRuntime.DisposeAsync().ConfigureAwait(false);
                _automationRuntime = null;
            }

            if (_connectorRuntime is not null)
            {
                await _connectorRuntime.DisposeAsync().ConfigureAwait(false);
                _connectorRuntime = null;
            }

            if (_documentWorker is not null)
            {
                await _documentWorker.DisposeAsync().ConfigureAwait(false);
                _documentWorker = null;
            }

            try
            {
                await DocumentIngestionService.Shared.Worker.ShutdownAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            if (_workCoordinator is not null)
            {
                await _workCoordinator.DisposeAsync().ConfigureAwait(false);
                _workCoordinator = null;
            }

            _workspaceStore?.Dispose();
            _workspaceStore = null;

            _chatStore?.Dispose();
            _chatStore = null;
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                ReleaseHeldDesktopLease();
            }
            catch
            {
            }

            try
            {
                if (_chatArtifactCoordinator is not null)
                    await _chatArtifactCoordinator.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (_workAgentRunner is not null)
                        await _workAgentRunner.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        if (_automationRuntime is not null)
                            await _automationRuntime.DisposeAsync().ConfigureAwait(false);
                    }
                    finally
                    {
                        try
                        {
                            if (_connectorRuntime is not null)
                                await _connectorRuntime.DisposeAsync().ConfigureAwait(false);
                        }
                        finally
                        {
                            try
                            {
                                if (_documentWorker is not null)
                                    await _documentWorker.DisposeAsync().ConfigureAwait(false);
                            }
                            finally
                            {
                                try
                                {
                                    await DocumentIngestionService.Shared.Worker.ShutdownAsync().ConfigureAwait(false);
                                }
                                catch
                                {
                                }

                                try
                                {
                                    if (_workCoordinator is not null)
                                        await _workCoordinator.DisposeAsync().ConfigureAwait(false);
                                }
                                finally
                                {
                                    try
                                    {
                                        _workspaceStore?.Dispose();
                                    }
                                    finally
                                    {
                                        try
                                        {
                                            _chatStore?.Dispose();
                                        }
                                        finally
                                        {
                                            OriginBoundHttp.Dispose();
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        public void Dispose() =>
            DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
