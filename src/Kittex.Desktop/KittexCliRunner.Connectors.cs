using System.Text;
using System.Text.Json;
using Kittex.Core;

namespace Kittex.Desktop;

internal static partial class KittexCliRunner
{
    private static readonly UTF8Encoding ConnectorUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    // ==================== 1. mcp-server ====================

    private static async Task<object> HandleMcpServerAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string defaultAction = args.Has("name") || args.Has("transport") || args.Has("command") || args.Has("endpoint-url", "endpoint")
            ? "save"
            : "list";
        string action = NormalizeKey(args.Get("action") ?? defaultAction);
        string? projectId = args.Get("project-id");

        var store = session.GetWorkspaceStore();
        var runtime = session.GetConnectorRuntime();

        if (!string.IsNullOrWhiteSpace(projectId))
            _ = store.RequireProject(projectId);

        switch (action)
        {
            case "save" or "create" or "add" or "update":
            {
                string? rawId = args.Get("id", "server-id");
                McpServerRecord? existing = !string.IsNullOrWhiteSpace(rawId) ? store.GetMcpServer(rawId) : null;

                string displayName = args.Get("name", "title")
                                     ?? existing?.DisplayName
                                     ?? (!string.IsNullOrWhiteSpace(rawId) ? rawId.Trim() : throw new CliCommandException("invalid_argument", "Required argument '--name' is missing or empty."));

                string? rawTransport = args.Get("transport", "kind");
                McpTransportKind transportKind = !string.IsNullOrWhiteSpace(rawTransport)
                    ? ConnectorFormatters.ParseMcpTransportKind(rawTransport)
                    : (existing?.TransportKind
                       ?? (args.Has("endpoint-url", "endpoint", "base-url")
                           ? McpTransportKind.StreamableHttp
                           : McpTransportKind.Stdio));

                string? command = null;
                IReadOnlyList<string>? cmdArgs = null;
                string? workingDir = args.Get("working-directory", "working-dir", "cwd") ?? existing?.WorkingDirectory;
                string? endpointUrl = null;

                if (transportKind == McpTransportKind.Stdio)
                {
                    string? rawCmd = args.Get("command", "exe", "executable");
                    string? negotiateVer = args.Get("negotiate-version");
                    string? traceFile = args.Get("trace-file");
                    int? pageSize = args.GetOptionalInt32("page-size");
                    bool useBuiltIn = args.GetBool("use-builtin-fixture", defaultValue: false) ||
                                      string.Equals(rawCmd?.Trim(), "builtin-fixture", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(rawCmd?.Trim(), "fixture", StringComparison.OrdinalIgnoreCase) ||
                                      (string.IsNullOrWhiteSpace(rawCmd) && existing?.Command is null);

                    if (useBuiltIn)
                    {
                        var (resolvedExe, resolvedArgs, _) = PluginHostExecutableResolver.ResolveMcpFixtureServerCommand(
                            negotiateVersion: negotiateVer,
                            traceFilePath: traceFile);
                        var argList = resolvedArgs.ToList();
                        if (pageSize.HasValue)
                        {
                            argList.Add("--page-size");
                            argList.Add(pageSize.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        }

                        var extraCmdArgs = ParseCommandArgsOption(args);
                        if (extraCmdArgs is { Count: > 0 })
                            argList.AddRange(extraCmdArgs);

                        command = resolvedExe;
                        cmdArgs = argList;
                    }
                    else
                    {
                        command = !string.IsNullOrWhiteSpace(rawCmd) ? rawCmd.Trim() : existing?.Command;
                        var parsedArgs = ParseCommandArgsOption(args) ?? existing?.Arguments ?? [];
                        var argList = parsedArgs.ToList();
                        if (!string.IsNullOrWhiteSpace(negotiateVer) && !argList.Contains("--negotiate-version", StringComparer.OrdinalIgnoreCase))
                        {
                            argList.Add("--negotiate-version");
                            argList.Add(negotiateVer.Trim());
                        }
                        if (!string.IsNullOrWhiteSpace(traceFile) && !argList.Contains("--trace-file", StringComparer.OrdinalIgnoreCase))
                        {
                            argList.Add("--trace-file");
                            argList.Add(traceFile.Trim());
                        }
                        if (pageSize.HasValue && !argList.Contains("--page-size", StringComparer.OrdinalIgnoreCase))
                        {
                            argList.Add("--page-size");
                            argList.Add(pageSize.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        }

                        cmdArgs = argList;
                    }
                }
                else
                {
                    endpointUrl = args.Get("endpoint-url", "endpoint", "base-url") ?? existing?.EndpointUrl;
                }

                string? bearerToken = args.Get("bearer-token", "api-key");
                string? requestedProtocolVersion = args.Get("protocol-version") ?? existing?.RequestedProtocolVersion;
                bool? enableInProject = !string.IsNullOrWhiteSpace(projectId)
                    ? args.GetBool("enabled", defaultValue: true)
                    : null;

                var saved = runtime.SaveMcpServer(
                    id: rawId,
                    displayName: displayName,
                    transportKind: transportKind,
                    command: command,
                    arguments: cmdArgs,
                    workingDirectory: workingDir,
                    endpointUrl: endpointUrl,
                    bearerToken: bearerToken,
                    requestedProtocolVersion: requestedProtocolVersion,
                    projectId: projectId,
                    enableInProject: enableInProject);

                var dto = FormatMcpServerDto(saved, runtime, projectId);
                return new
                {
                    id = saved.Id,
                    serverId = saved.Id,
                    status = ConnectorFormatters.FormatMcpServerStatus(saved.Status),
                    transport = ConnectorFormatters.FormatMcpTransportKind(saved.TransportKind),
                    credentialRevision = saved.CredentialRevision,
                    hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetMcpAuthKeyId(saved.Id)),
                    server = dto
                };
            }

            case "list":
            {
                var servers = store.ListMcpServers();
                return new
                {
                    projectId,
                    servers = servers.Select(s => FormatMcpServerDto(s, runtime, projectId)).ToArray()
                };
            }

            case "get" or "status":
            {
                string serverId = args.RequireNonEmpty("id", "server-id");
                var server = store.RequireMcpServer(serverId);
                return new
                {
                    id = server.Id,
                    serverId = server.Id,
                    status = ConnectorFormatters.FormatMcpServerStatus(server.Status),
                    negotiatedProtocolVersion = server.NegotiatedProtocolVersion,
                    hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetMcpAuthKeyId(server.Id)),
                    server = FormatMcpServerDto(server, runtime, projectId)
                };
            }

            case "connect":
            {
                string serverId = args.RequireNonEmpty("id", "server-id");
                if (!string.IsNullOrWhiteSpace(projectId) && args.Has("enabled"))
                {
                    store.SetProjectMcpBinding(projectId, serverId, args.GetBool("enabled", defaultValue: true));
                }

                var connected = await runtime.ConnectMcpServerAsync(serverId, cancellationToken).ConfigureAwait(false);
                return new
                {
                    id = connected.Id,
                    serverId = connected.Id,
                    status = ConnectorFormatters.FormatMcpServerStatus(connected.Status),
                    transport = ConnectorFormatters.FormatMcpTransportKind(connected.TransportKind),
                    requestedProtocolVersion = connected.RequestedProtocolVersion,
                    negotiatedProtocolVersion = connected.NegotiatedProtocolVersion,
                    serverName = connected.ServerName,
                    serverVersion = connected.ServerVersion,
                    lastPid = connected.LastPid,
                    hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetMcpAuthKeyId(connected.Id)),
                    server = FormatMcpServerDto(connected, runtime, projectId)
                };
            }

            case "disconnect":
            {
                string serverId = args.RequireNonEmpty("id", "server-id");
                bool markRevoked = args.GetBool("mark-revoked", defaultValue: false);
                var disconnected = await runtime.DisconnectMcpServerAsync(serverId, markRevoked, cancellationToken).ConfigureAwait(false);
                return new
                {
                    id = disconnected.Id,
                    serverId = disconnected.Id,
                    status = ConnectorFormatters.FormatMcpServerStatus(disconnected.Status),
                    credentialRevision = disconnected.CredentialRevision,
                    hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetMcpAuthKeyId(disconnected.Id)),
                    server = FormatMcpServerDto(disconnected, runtime, projectId)
                };
            }

            case "enable" or "disable" or "bind":
            {
                string serverId = args.RequireNonEmpty("id", "server-id");
                string reqProjectId = args.RequireNonEmpty("project-id");
                bool isEnabled = action == "enable" || (action == "bind" && args.GetBool("enabled", defaultValue: true));
                var binding = store.SetProjectMcpBinding(reqProjectId, serverId, isEnabled);
                var server = store.RequireMcpServer(serverId);
                return new
                {
                    projectId = binding.ProjectId,
                    serverId = binding.ServerId,
                    enabled = binding.IsEnabled,
                    isEnabled = binding.IsEnabled,
                    server = FormatMcpServerDto(server, runtime, binding.ProjectId)
                };
            }

            case "crash":
            {
                string serverId = args.RequireNonEmpty("id", "server-id");
                int exitCode = args.GetOptionalInt32("exit-code") ?? 137;
                var faulted = await runtime.CrashMcpServerAsync(serverId, exitCode, cancellationToken).ConfigureAwait(false);
                return new
                {
                    crashed = true,
                    id = faulted.Id,
                    serverId = faulted.Id,
                    status = ConnectorFormatters.FormatMcpServerStatus(faulted.Status),
                    lastErrorCode = faulted.LastErrorCode,
                    lastErrorMessage = faulted.LastErrorMessage,
                    server = FormatMcpServerDto(faulted, runtime, projectId)
                };
            }

            case "remove" or "delete":
            {
                string serverId = args.RequireNonEmpty("id", "server-id");
                if (store.GetMcpServer(serverId) is not null)
                {
                    await runtime.DisconnectMcpServerAsync(serverId, markRevoked: true, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    try { runtime.SecretStore.RemoveSecret(ConnectorSecretCodec.GetMcpAuthKeyId(serverId)); } catch { }
                }

                bool removed = store.DeleteMcpServer(serverId);
                if (!removed)
                    throw new WorkspaceNotFoundException("mcp_server_not_found", $"MCP server '{serverId}' was not found.");

                return new
                {
                    id = serverId.Trim(),
                    serverId = serverId.Trim(),
                    removed = true
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported mcp-server action '{action}'.");
        }
    }

    // ==================== 2. mcp-discover ====================

    private static async Task<object> HandleMcpDiscoverAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? serverId = args.Get("server-id");
        bool forceRefresh = args.GetBool("force-refresh", defaultValue: false);

        var runtime = session.GetConnectorRuntime();
        var catalog = await runtime.DiscoverProjectCatalogAsync(
            projectId: projectId,
            serverIdFilter: serverId,
            forceRefresh: forceRefresh,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var enabledConnectors = runtime.ListEnabledConnectorsForProject(catalog.ProjectId);

        return new
        {
            projectId = catalog.ProjectId,
            tools = catalog.Tools.Select(FormatDiscoveredToolDto).ToArray(),
            resources = catalog.Resources.Select(FormatDiscoveredResourceDto).ToArray(),
            prompts = catalog.Prompts.Select(FormatDiscoveredPromptDto).ToArray(),
            enabledServers = (catalog.EnabledServers ?? []).Select(s => FormatMcpServerDto(s, runtime, catalog.ProjectId)).ToArray(),
            enabledPlugins = (catalog.EnabledPlugins ?? []).Select(p => FormatPluginRegistrationDto(p, runtime, catalog.ProjectId)).ToArray(),
            enabledConnectors = enabledConnectors.Select(c => FormatCloudConnectorDto(c, runtime, catalog.ProjectId)).ToArray()
        };
    }

    // ==================== 3. mcp-read ====================

    private static async Task<object> HandleMcpReadAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string serverId = args.RequireNonEmpty("server-id", "provider-id", "id");
        string uri = args.RequireNonEmpty("uri", "resource-uri");
        string? threadId = args.Get("thread-id");
        string? taskId = args.Get("task-id");

        var store = session.GetWorkspaceStore();
        var runtime = session.GetConnectorRuntime();

        ExternalCitationRecord citation = store.GetMcpServer(serverId) is null && store.GetPluginRegistration(serverId) is not null
            ? await runtime.ReadPluginResourceAndCiteAsync(projectId, serverId, uri, threadId, turnId: null, taskId: taskId, cancellationToken).ConfigureAwait(false)
            : await runtime.ReadMcpResourceAndCiteAsync(projectId, serverId, uri, threadId, turnId: null, taskId: taskId, cancellationToken).ConfigureAwait(false);

        byte[] contentBytes = store.ReadExternalCitationBytes(citation.Id);
        string contentText = WorkDiffEngine.TryDecodeDiffText(contentBytes, out string decoded)
            ? decoded
            : citation.Excerpt;

        return new
        {
            projectId = citation.ProjectId,
            serverId = citation.ProviderId,
            uri = citation.ResourceUri,
            title = citation.Title,
            mediaType = citation.MediaType,
            remoteRevisionId = citation.RemoteRevisionId,
            byteLength = citation.ByteLength,
            sha256 = citation.ContentSha256,
            content = contentText,
            citationId = citation.Id,
            citation = FormatExternalCitationDto(citation)
        };
    }

    // ==================== 4. mcp-prompt ====================

    private static async Task<object> HandleMcpPromptAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string serverId = args.RequireNonEmpty("server-id", "provider-id", "id");
        string promptName = args.RequireNonEmpty("name", "prompt-name", "prompt");
        var promptArgs = ParseOptionalStringDictionaryJson(args.Get("arguments-json", "args-json", "arguments"), "arguments-json");

        var runtime = session.GetConnectorRuntime();
        var result = await runtime.GetProjectPromptAsync(
            projectId: projectId,
            providerId: serverId,
            promptName: promptName,
            arguments: promptArgs,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new
        {
            projectId,
            serverId,
            name = promptName,
            description = result.Description,
            messages = result.Messages.Select(static m => new
            {
                role = m.Role,
                text = m.Text,
                contentType = m.ContentType
            }).ToArray()
        };
    }

    // ==================== 5. mcp-call ====================

    private static async Task<object> HandleMcpCallAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string serverId = args.RequireNonEmpty("server-id", "id");
        string toolName = args.RequireNonEmpty("tool", "name");
        JsonElement? toolArgs = ParseOptionalJsonObjectArg(args.Get("arguments-json", "args-json", "arguments"), "arguments-json");
        string? taskId = args.Get("task-id");
        string? stepId = args.Get("step-id");
        string? threadId = args.Get("thread-id");
        WorkExecutionPolicy? policy = args.Has("policy")
            ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
            : null;
        string? decision = args.Get("decision", "inline-decision", "approval-decision");
        bool approvePlan = args.GetBool("approve-plan", defaultValue: false);
        string? grantId = args.Get("grant-id");
        int? cancelAfterMs = args.GetOptionalInt32("cancel-after-ms");
        if (cancelAfterMs is <= 0)
            throw new CliCommandException("invalid_argument", "Option '--cancel-after-ms' must be greater than 0.");

        var store = session.GetWorkspaceStore();
        var project = store.RequireProject(projectId);
        var runtime = session.GetConnectorRuntime();

        if (cancelAfterMs.HasValue && string.IsNullOrWhiteSpace(taskId))
        {
            var createdTask = store.CreateWorkTask(project.Id, threadId, $"MCP tool: {toolName}");
            taskId = createdTask.Id;
        }

        string? assignedRpcId = null;
        using var timerStopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? cancelTimerTask = null;
        if (cancelAfterMs.HasValue && !string.IsNullOrWhiteSpace(taskId))
        {
            string targetTaskId = taskId;
            int delayMs = cancelAfterMs.Value;
            cancelTimerTask = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, timerStopCts.Token).ConfigureAwait(false);
                    await runtime.CancelTaskOperationsAsync(targetTaskId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        ConnectorToolExecutionResult exec;
        try
        {
            exec = await runtime.InvokeMcpToolThroughWorkAsync(
                projectId: project.Id,
                serverId: serverId,
                toolName: toolName,
                arguments: toolArgs,
                taskId: taskId,
                stepId: stepId,
                threadId: threadId,
                policyOverride: policy,
                approvePlan: approvePlan,
                approvalDecision: decision,
                explicitGrantId: grantId,
                onRequestIdAssigned: rpcId => assignedRpcId = rpcId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { timerStopCts.Cancel(); } catch { }
            if (cancelTimerTask is not null)
            {
                try { await cancelTimerTask.ConfigureAwait(false); } catch { }
            }
        }

        return FormatConnectorToolExecutionDto(project, serverId, toolName, assignedRpcId, exec);
    }

    // ==================== 6. plugin-manifest ====================

    private static object HandlePluginManifest(CliSessionContext session, CliArgBag args)
    {
        string action = NormalizeKey(args.Get("action") ?? "inspect");
        string? manifestPath = args.Get("manifest-path", "path");
        string? manifestJson = args.Get("manifest-json");
        string? projectId = args.Get("project-id");

        var runtime = session.GetConnectorRuntime();

        switch (action)
        {
            case "inspect":
            {
                PluginManifestDocument doc = !string.IsNullOrWhiteSpace(manifestJson)
                    ? runtime.InspectPluginManifestJson(manifestJson, manifestPath)
                    : runtime.InspectPluginManifestFile(args.RequireNonEmpty("manifest-path", "path"));
                return FormatPluginManifestDto(doc);
            }

            case "register":
            {
                var (reg, doc) = !string.IsNullOrWhiteSpace(manifestJson)
                    ? runtime.RegisterPluginFromJson(manifestJson, manifestPath)
                    : runtime.RegisterPluginFromFile(args.RequireNonEmpty("manifest-path", "path"));

                return new
                {
                    id = reg.Id,
                    pluginId = reg.Id,
                    status = ConnectorFormatters.FormatPluginStatus(reg.Status),
                    isHostRunning = false,
                    hostPid = (int?)null,
                    registration = FormatPluginRegistrationDto(reg, runtime, projectId),
                    manifest = FormatPluginManifestDto(doc)
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported plugin-manifest action '{action}'. Expected 'inspect' or 'register'.");
        }
    }

    // ==================== 7. plugin-manage ====================

    private static async Task<object> HandlePluginManageAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string action = NormalizeKey(args.Get("action") ?? "list");
        string? projectId = args.Get("project-id");
        var store = session.GetWorkspaceStore();
        var runtime = session.GetConnectorRuntime();

        if (!string.IsNullOrWhiteSpace(projectId))
            _ = store.RequireProject(projectId);

        switch (action)
        {
            case "list":
            {
                var regs = store.ListPluginRegistrations();
                return new
                {
                    projectId,
                    plugins = regs.Select(r => FormatPluginRegistrationDto(r, runtime, projectId)).ToArray()
                };
            }

            case "status" or "get":
            {
                string pluginId = args.RequireNonEmpty("plugin-id", "id");
                var snap = runtime.Plugins.GetPluginStatus(pluginId);
                return new
                {
                    id = snap.Registration.Id,
                    pluginId = snap.Registration.Id,
                    status = ConnectorFormatters.FormatPluginStatus(snap.Registration.Status),
                    isHostRunning = snap.IsHostRunning,
                    hostPid = snap.CurrentHostPid,
                    lastHostPid = snap.Registration.LastHostPid,
                    lastErrorCode = snap.Registration.LastErrorCode,
                    lastErrorMessage = snap.Registration.LastErrorMessage,
                    publisher = new
                    {
                        name = snap.Registration.PublisherName,
                        domain = snap.Registration.PublisherDomain,
                        verified = snap.Registration.PublisherVerified,
                        contact = snap.Registration.PublisherContact
                    },
                    requestedCapabilities = snap.Registration.RequestedCapabilities,
                    capabilityDisclosures = snap.CapabilityDisclosures.Select(FormatCapabilityDisclosureDto).ToArray(),
                    plugin = FormatPluginRegistrationDto(snap.Registration, runtime, projectId)
                };
            }

            case "enable":
            {
                string pluginId = args.RequireNonEmpty("plugin-id", "id");
                string reqProjectId = args.RequireNonEmpty("project-id");
                IReadOnlyList<string>? approvedCaps = args.Has("approved-capabilities", "capabilities")
                    ? ParseFlexibleStringList(args.Get("approved-capabilities", "capabilities"), "approved-capabilities")
                    : null;

                var snap = await runtime.EnablePluginInProjectAsync(
                    reqProjectId,
                    pluginId,
                    approvedCaps,
                    cancellationToken).ConfigureAwait(false);

                return new
                {
                    id = snap.Registration.Id,
                    pluginId = snap.Registration.Id,
                    projectId = reqProjectId,
                    status = ConnectorFormatters.FormatPluginStatus(snap.Registration.Status),
                    isHostRunning = snap.IsHostRunning,
                    hostPid = snap.CurrentHostPid,
                    lastHostPid = snap.Registration.LastHostPid,
                    capabilityDisclosures = snap.CapabilityDisclosures.Select(FormatCapabilityDisclosureDto).ToArray(),
                    plugin = FormatPluginRegistrationDto(snap.Registration, runtime, reqProjectId)
                };
            }

            case "disable":
            {
                string pluginId = args.RequireNonEmpty("plugin-id", "id");
                var snap = await runtime.DisablePluginAsync(pluginId, projectId, cancellationToken).ConfigureAwait(false);
                return new
                {
                    id = snap.Registration.Id,
                    pluginId = snap.Registration.Id,
                    projectId,
                    status = ConnectorFormatters.FormatPluginStatus(snap.Registration.Status),
                    isHostRunning = snap.IsHostRunning,
                    hostPid = snap.CurrentHostPid,
                    lastHostPid = snap.Registration.LastHostPid,
                    plugin = FormatPluginRegistrationDto(snap.Registration, runtime, projectId)
                };
            }

            case "call":
            {
                string pluginId = args.RequireNonEmpty("plugin-id", "id");
                string reqProjectId = args.RequireNonEmpty("project-id");
                string toolName = args.RequireNonEmpty("tool", "name");
                JsonElement? toolArgs = ParseOptionalJsonObjectArg(args.Get("arguments-json", "args-json", "arguments"), "arguments-json");
                string? taskId = args.Get("task-id");
                string? stepId = args.Get("step-id");
                string? threadId = args.Get("thread-id");
                WorkExecutionPolicy? policy = args.Has("policy")
                    ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
                    : null;
                string? decision = args.Get("decision", "inline-decision", "approval-decision");
                bool approvePlan = args.GetBool("approve-plan", defaultValue: false);
                string? grantId = args.Get("grant-id");
                int? cancelAfterMs = args.GetOptionalInt32("cancel-after-ms");
                if (cancelAfterMs is <= 0)
                    throw new CliCommandException("invalid_argument", "Option '--cancel-after-ms' must be greater than 0.");

                var project = store.RequireProject(reqProjectId);
                if (cancelAfterMs.HasValue && string.IsNullOrWhiteSpace(taskId))
                {
                    taskId = store.CreateWorkTask(project.Id, threadId, $"Plugin tool: {toolName}").Id;
                }

                using var timerStopCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task? cancelTimerTask = null;
                if (cancelAfterMs.HasValue && !string.IsNullOrWhiteSpace(taskId))
                {
                    string targetTaskId = taskId;
                    int delayMs = cancelAfterMs.Value;
                    cancelTimerTask = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(delayMs, timerStopCts.Token).ConfigureAwait(false);
                            await runtime.CancelTaskOperationsAsync(targetTaskId, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                        }
                    });
                }

                ConnectorToolExecutionResult exec;
                try
                {
                    exec = await runtime.InvokePluginToolThroughWorkAsync(
                        projectId: project.Id,
                        pluginId: pluginId,
                        toolName: toolName,
                        arguments: toolArgs,
                        taskId: taskId,
                        stepId: stepId,
                        threadId: threadId,
                        policyOverride: policy,
                        approvePlan: approvePlan,
                        approvalDecision: decision,
                        explicitGrantId: grantId,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    try { timerStopCts.Cancel(); } catch { }
                    if (cancelTimerTask is not null)
                    {
                        try { await cancelTimerTask.ConfigureAwait(false); } catch { }
                    }
                }

                return FormatConnectorToolExecutionDto(project, pluginId, toolName, null, exec);
            }

            case "readresource" or "read":
            {
                string pluginId = args.RequireNonEmpty("plugin-id", "id");
                string reqProjectId = args.RequireNonEmpty("project-id");
                string uri = args.RequireNonEmpty("uri", "resource-uri");
                string? threadId = args.Get("thread-id");
                string? taskId = args.Get("task-id");

                var citation = await runtime.ReadPluginResourceAndCiteAsync(
                    reqProjectId, pluginId, uri, threadId, turnId: null, taskId: taskId, cancellationToken).ConfigureAwait(false);
                byte[] bytes = store.ReadExternalCitationBytes(citation.Id);
                string content = WorkDiffEngine.TryDecodeDiffText(bytes, out string decoded) ? decoded : citation.Excerpt;

                return new
                {
                    projectId = citation.ProjectId,
                    pluginId = citation.ProviderId,
                    uri = citation.ResourceUri,
                    title = citation.Title,
                    mediaType = citation.MediaType,
                    remoteRevisionId = citation.RemoteRevisionId,
                    byteLength = citation.ByteLength,
                    sha256 = citation.ContentSha256,
                    content,
                    citationId = citation.Id,
                    citation = FormatExternalCitationDto(citation)
                };
            }

            case "prompt":
            {
                string pluginId = args.RequireNonEmpty("plugin-id", "id");
                string reqProjectId = args.RequireNonEmpty("project-id");
                string promptName = args.RequireNonEmpty("name", "prompt-name", "prompt");
                var promptArgs = ParseOptionalStringDictionaryJson(args.Get("arguments-json", "args-json", "arguments"), "arguments-json");

                var res = await runtime.GetProjectPromptAsync(reqProjectId, pluginId, promptName, promptArgs, cancellationToken).ConfigureAwait(false);
                return new
                {
                    projectId = reqProjectId,
                    pluginId,
                    name = promptName,
                    description = res.Description,
                    messages = res.Messages.Select(static m => new
                    {
                        role = m.Role,
                        text = m.Text,
                        contentType = m.ContentType
                    }).ToArray()
                };
            }

            case "crash":
            {
                string pluginId = args.RequireNonEmpty("plugin-id", "id");
                string faultKind = args.Get("fault-kind") ?? "crash_exit";
                int exitCode = args.GetOptionalInt32("exit-code") ?? 137;
                var snap = await runtime.CrashPluginHostAsync(pluginId, faultKind, exitCode, cancellationToken).ConfigureAwait(false);

                return new
                {
                    crashed = true,
                    id = snap.Registration.Id,
                    pluginId = snap.Registration.Id,
                    status = ConnectorFormatters.FormatPluginStatus(snap.Registration.Status),
                    isHostRunning = snap.IsHostRunning,
                    hostPid = snap.CurrentHostPid,
                    lastErrorCode = snap.Registration.LastErrorCode,
                    lastErrorMessage = snap.Registration.LastErrorMessage,
                    plugin = FormatPluginRegistrationDto(snap.Registration, runtime, projectId)
                };
            }

            case "remove" or "delete":
            {
                string pluginId = args.RequireNonEmpty("plugin-id", "id");
                if (store.GetPluginRegistration(pluginId) is not null)
                {
                    await runtime.DisablePluginAsync(pluginId, projectId: null, cancellationToken).ConfigureAwait(false);
                }

                bool removed = store.DeletePluginRegistration(pluginId);
                if (!removed)
                    throw new WorkspaceNotFoundException("plugin_not_found", $"Plugin '{pluginId}' was not found.");

                return new
                {
                    id = pluginId.Trim(),
                    pluginId = pluginId.Trim(),
                    removed = true
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported plugin-manage action '{action}'.");
        }
    }

    // ==================== 8. connector-oauth ====================

    private static async Task<object> HandleConnectorOAuthAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string defaultAction = args.Has("endpoint-url", "endpoint", "base-url") ? "save" : "list";
        string action = NormalizeKey(args.Get("action") ?? defaultAction);
        string? projectId = args.Get("project-id");

        var store = session.GetWorkspaceStore();
        var runtime = session.GetConnectorRuntime();

        if (!string.IsNullOrWhiteSpace(projectId))
            _ = store.RequireProject(projectId);

        switch (action)
        {
            case "save" or "create" or "add" or "update":
            {
                string? rawId = args.Get("id", "connector-id");
                var existing = !string.IsNullOrWhiteSpace(rawId) ? store.GetCloudConnector(rawId) : null;
                string displayName = args.Get("name", "title")
                                     ?? existing?.DisplayName
                                     ?? "Pilot Cloud Files";
                string endpointUrl = args.Get("endpoint-url", "endpoint", "base-url")
                                     ?? existing?.EndpointBaseUrl
                                     ?? throw new CliCommandException("invalid_argument", "Required argument '--endpoint-url' is missing or empty.");

                string? authUrl = args.Get("auth-url") ?? existing?.AuthorizationEndpoint;
                string? tokenUrl = args.Get("token-url") ?? existing?.TokenEndpoint;
                string? revokeUrl = args.Get("revoke-url") ?? existing?.RevocationEndpoint;
                string? clientId = args.Get("client-id") ?? existing?.ClientId;
                bool? enableInProject = !string.IsNullOrWhiteSpace(projectId)
                    ? args.GetBool("enabled", defaultValue: true)
                    : null;

                var saved = runtime.SaveCloudConnector(
                    id: rawId,
                    displayName: displayName,
                    endpointBaseUrl: endpointUrl,
                    authorizationEndpoint: authUrl,
                    tokenEndpoint: tokenUrl,
                    revocationEndpoint: revokeUrl,
                    clientId: clientId,
                    projectId: projectId,
                    enableInProject: enableInProject);

                return new
                {
                    id = saved.Id,
                    connectorId = saved.Id,
                    lifecycleState = ConnectorFormatters.FormatConnectorLifecycleState(saved.LifecycleState),
                    grantedScopes = saved.GrantedScopes,
                    credentialRevision = saved.CredentialRevision,
                    hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(saved.Id)),
                    connector = FormatCloudConnectorDto(saved, runtime, projectId)
                };
            }

            case "list":
            {
                var connectors = store.ListCloudConnectors();
                return new
                {
                    projectId,
                    connectors = connectors.Select(c => FormatCloudConnectorDto(c, runtime, projectId)).ToArray()
                };
            }

            case "get" or "status":
            {
                string connectorId = args.RequireNonEmpty("id", "connector-id");
                var c = store.RequireCloudConnector(connectorId);
                return new
                {
                    id = c.Id,
                    connectorId = c.Id,
                    lifecycleState = ConnectorFormatters.FormatConnectorLifecycleState(c.LifecycleState),
                    grantedScopes = c.GrantedScopes,
                    accountLabel = c.AccountLabel,
                    credentialRevision = c.CredentialRevision,
                    hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(c.Id)),
                    connector = FormatCloudConnectorDto(c, runtime, projectId)
                };
            }

            case "enable" or "disable" or "bind":
            {
                string connectorId = args.RequireNonEmpty("id", "connector-id");
                string reqProjectId = args.RequireNonEmpty("project-id");
                bool isEnabled = action == "enable" || (action == "bind" && args.GetBool("enabled", defaultValue: true));
                var binding = store.SetProjectConnectorBinding(reqProjectId, connectorId, isEnabled);
                var c = store.RequireCloudConnector(connectorId);
                return new
                {
                    projectId = binding.ProjectId,
                    connectorId = binding.ConnectorId,
                    enabled = binding.IsEnabled,
                    isEnabled = binding.IsEnabled,
                    connector = FormatCloudConnectorDto(c, runtime, binding.ProjectId)
                };
            }

            case "beginconsent" or "requestscopes":
            {
                string connectorId = args.RequireNonEmpty("id", "connector-id");
                IReadOnlyList<string>? requestedScopes = args.Has("scopes", "scope")
                    ? ParseScopesArg(args.Get("scopes", "scope"))
                    : (action == "requestscopes"
                        ? [PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]
                        : [PilotCloudScopes.FilesRead]);

                string? redirectUri = args.Get("redirect-uri");
                var pending = runtime.BeginConnectorConsentFlow(connectorId, requestedScopes, redirectUri);
                var updated = store.RequireCloudConnector(pending.ConnectorId);

                return new
                {
                    sessionId = pending.SessionId,
                    connectorId = pending.ConnectorId,
                    authorizationUrl = pending.AuthorizationUrl,
                    state = pending.State,
                    codeChallenge = pending.CodeChallenge,
                    codeChallengeMethod = "S256",
                    redirectUri = pending.RedirectUri,
                    requestedScopes = pending.RequestedScopes,
                    lifecycleState = ConnectorFormatters.FormatConnectorLifecycleState(updated.LifecycleState),
                    connector = FormatCloudConnectorDto(updated, runtime, projectId)
                };
            }

            case "completeconsent":
            {
                string sessionId = args.RequireNonEmpty("session-id");
                string code = args.RequireNonEmpty("code");
                string? state = args.Get("state");

                var completed = await runtime.CompleteConnectorConsentFlowAsync(
                    sessionId: sessionId,
                    authorizationCode: code,
                    returnedState: state,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(projectId))
                {
                    store.SetProjectConnectorBinding(projectId, completed.Id, args.GetBool("enabled", defaultValue: true));
                }

                return new
                {
                    id = completed.Id,
                    connectorId = completed.Id,
                    lifecycleState = ConnectorFormatters.FormatConnectorLifecycleState(completed.LifecycleState),
                    grantedScopes = completed.GrantedScopes,
                    accountLabel = completed.AccountLabel,
                    credentialRevision = completed.CredentialRevision,
                    hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(completed.Id)),
                    connector = FormatCloudConnectorDto(completed, runtime, projectId)
                };
            }

            case "cancelconsent":
            {
                string sessionId = args.RequireNonEmpty("session-id");
                var restored = runtime.CancelConnectorConsentFlow(sessionId);
                return new
                {
                    id = restored.Id,
                    connectorId = restored.Id,
                    lifecycleState = ConnectorFormatters.FormatConnectorLifecycleState(restored.LifecycleState),
                    grantedScopes = restored.GrantedScopes,
                    connector = FormatCloudConnectorDto(restored, runtime, projectId)
                };
            }

            case "ensurescopes":
            {
                string connectorId = args.RequireNonEmpty("id", "connector-id");
                var required = ParseScopesArg(args.RequireNonEmpty("scopes", "scope"));
                var verified = runtime.EnsureConnectorScopes(connectorId, required);
                return new
                {
                    id = verified.Id,
                    connectorId = verified.Id,
                    grantedScopes = verified.GrantedScopes,
                    connector = FormatCloudConnectorDto(verified, runtime, projectId)
                };
            }

            case "disconnect" or "revoke":
            {
                string connectorId = args.RequireNonEmpty("id", "connector-id");
                bool markRevoked = args.GetBool("mark-revoked", defaultValue: true);
                var disconnected = await runtime.DisconnectCloudConnectorAsync(
                    connectorId,
                    markRevoked: markRevoked,
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                return new
                {
                    id = disconnected.Id,
                    connectorId = disconnected.Id,
                    lifecycleState = ConnectorFormatters.FormatConnectorLifecycleState(disconnected.LifecycleState),
                    grantedScopes = disconnected.GrantedScopes,
                    credentialRevision = disconnected.CredentialRevision,
                    hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(disconnected.Id)),
                    connector = FormatCloudConnectorDto(disconnected, runtime, projectId)
                };
            }

            case "remove" or "delete":
            {
                string connectorId = args.RequireNonEmpty("id", "connector-id");
                bool removed = await runtime.RemoveCloudConnectorAsync(connectorId, cancellationToken).ConfigureAwait(false);
                if (!removed)
                    throw new WorkspaceNotFoundException("connector_not_found", $"Cloud connector '{connectorId}' was not found.");

                return new
                {
                    id = connectorId.Trim(),
                    connectorId = connectorId.Trim(),
                    removed = true
                };
            }

            default:
                throw new CliCommandException("invalid_argument", $"Unsupported connector-oauth action '{action}'.");
        }
    }

    // ==================== 9. connector-files ====================

    private static async Task<object> HandleConnectorFilesAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string connectorId = args.RequireNonEmpty("connector-id", "id");

        var runtime = session.GetConnectorRuntime();
        var files = await runtime.ListCloudFilesAsync(projectId, connectorId, cancellationToken).ConfigureAwait(false);

        return new
        {
            projectId,
            connectorId,
            files = files.Select(FormatCloudFileSummaryDto).ToArray()
        };
    }

    // ==================== 10. connector-read ====================

    private static async Task<object> HandleConnectorReadAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string connectorId = args.RequireNonEmpty("connector-id", "id");
        string fileId = args.RequireNonEmpty("file-id");
        string? threadId = args.Get("thread-id");
        string? taskId = args.Get("task-id");

        var runtime = session.GetConnectorRuntime();
        var readResult = await runtime.ReadCloudFileAndCiteAsync(
            projectId: projectId,
            connectorId: connectorId,
            fileId: fileId,
            threadId: threadId,
            turnId: null,
            taskId: taskId,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return new
        {
            projectId = readResult.Citation.ProjectId,
            connectorId,
            fileId = readResult.File.FileId,
            fileName = readResult.File.Name,
            revisionId = readResult.File.RevisionId,
            mediaType = readResult.File.MediaType,
            byteLength = readResult.File.ByteLength,
            sha256 = readResult.Citation.ContentSha256,
            content = readResult.TextPreview,
            file = FormatCloudFileSummaryDto(readResult.File),
            citationId = readResult.Citation.Id,
            citation = FormatExternalCitationDto(readResult.Citation)
        };
    }

    // ==================== 11. connector-write ====================

    private static async Task<object> HandleConnectorWriteAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        string projectId = args.RequireNonEmpty("project-id");
        var store = session.GetWorkspaceStore();
        var project = store.RequireProject(projectId);
        var runtime = session.GetConnectorRuntime();

        if (args.Has("writeback-id") && !args.Has("content", "content-file", "content-base64"))
        {
            string wbId = args.RequireNonEmpty("writeback-id");
            var existingWb = store.GetConnectorWritebackRecord(wbId);
            if (existingWb is null || !string.Equals(existingWb.ProjectId, project.Id, StringComparison.Ordinal))
                throw new WorkspaceNotFoundException("writeback_not_found", $"Write-back '{wbId}' was not found in project '{project.Id}'.");

            string? commitGrantId = args.Get("grant-id");
            var committed = await runtime.CommitApprovedWritebackAsync(wbId, commitGrantId, cancellationToken).ConfigureAwait(false);
            return FormatWritebackResultDto(project, committed);
        }

        string connectorId = args.RequireNonEmpty("connector-id", "id");
        string fileId = args.RequireNonEmpty("file-id");
        string baseRevisionId = args.RequireNonEmpty("base-revision", "revision");
        byte[] proposedBytes = ResolveProposedWritebackBytes(args);
        string? citationId = args.Get("citation-id");
        string? taskId = args.Get("task-id");
        string? stepId = args.Get("step-id");
        string? grantId = args.Get("grant-id");
        bool approve = args.GetBool("approve", defaultValue: false);
        bool approvePlan = args.GetBool("approve-plan", defaultValue: false);
        string? decision = args.Get("decision", "inline-decision", "approval-decision");
        WorkExecutionPolicy? policy = args.Has("policy")
            ? WorkAgentFormatters.ParseExecutionPolicy(args.RequireNonEmpty("policy"))
            : null;

        var res = await runtime.StageOrWriteBackCloudFileAsync(
            projectId: project.Id,
            connectorId: connectorId,
            fileId: fileId,
            baseRevisionId: baseRevisionId,
            proposedBytes: proposedBytes,
            citationId: citationId,
            taskId: taskId,
            stepId: stepId,
            explicitGrantId: grantId,
            approveImmediately: approve,
            approvalDecision: decision,
            policyOverride: policy,
            planAlreadyApproved: approvePlan,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return FormatWritebackResultDto(project, res);
    }

    // ==================== 12. citation-list ====================

    private static object HandleCitationList(CliSessionContext session, CliArgBag args)
    {
        string projectId = args.RequireNonEmpty("project-id");
        string? threadId = args.Get("thread-id");
        string? taskId = args.Get("task-id");

        var store = session.GetWorkspaceStore();
        var citations = store.ListExternalCitations(projectId, threadId);
        if (!string.IsNullOrWhiteSpace(taskId))
        {
            string trimmedTask = taskId.Trim();
            citations = citations.Where(c => string.Equals(c.TaskId, trimmedTask, StringComparison.Ordinal)).ToList();
        }

        return new
        {
            projectId,
            threadId,
            taskId,
            citations = citations.Select(FormatExternalCitationDto).ToArray()
        };
    }

    // ==================== Parsing & DTO Formatters (Zero Plaintext Secrets) ====================

    private static byte[] ResolveProposedWritebackBytes(CliArgBag args)
    {
        if (args.Has("content-base64"))
        {
            string b64 = args.RequireNonEmpty("content-base64");
            try
            {
                return Convert.FromBase64String(b64);
            }
            catch (FormatException ex)
            {
                throw new CliCommandException("invalid_argument", $"Invalid Base64 in '--content-base64': {ex.Message}");
            }
        }

        if (args.Has("content-file"))
        {
            string filePath = Path.GetFullPath(WorkspaceStore.StripSurroundingQuotes(args.RequireNonEmpty("content-file")));
            if (!File.Exists(filePath))
                throw new WorkspaceNotFoundException("file_not_found", $"Content file '{filePath}' was not found.");
            return File.ReadAllBytes(filePath);
        }

        if (args.Has("content"))
        {
            return ConnectorUtf8NoBom.GetBytes(args.Get("content") ?? "");
        }

        throw new CliCommandException("invalid_argument", "Provide '--content', '--content-file', or '--content-base64' for connector-write.");
    }

    private static JsonElement? ParseOptionalJsonObjectArg(string? rawJson, string optionName)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new CliCommandException("invalid_argument", $"Option '--{optionName}' must be a JSON object.");
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new CliCommandException("invalid_argument", $"Malformed JSON in '--{optionName}': {ex.Message}");
        }
    }

    private static IReadOnlyDictionary<string, string>? ParseOptionalStringDictionaryJson(string? rawJson, string optionName)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new CliCommandException("invalid_argument", $"Option '--{optionName}' must be a JSON object.");

            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                dict[prop.Name] = ConvertJsonElementToString(prop.Value) ?? "";
            }

            return dict;
        }
        catch (JsonException ex)
        {
            throw new CliCommandException("invalid_argument", $"Malformed JSON in '--{optionName}': {ex.Message}");
        }
    }

    private static IReadOnlyList<string> ParseScopesArg(string? rawScopes)
    {
        if (string.IsNullOrWhiteSpace(rawScopes))
            return [];

        string trimmed = rawScopes.Trim();
        if (trimmed.StartsWith('['))
            return ParseJsonStringArray(trimmed, "scopes");

        return trimmed
            .Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToArray();
    }

    private static object FormatConnectorToolExecutionDto(
        WorkspaceProject project,
        string providerId,
        string toolName,
        string? rpcRequestId,
        ConnectorToolExecutionResult exec)
    {
        string text = exec.ToolResult?.GetCombinedText() ?? "";
        return new
        {
            status = exec.Status,
            isError = exec.IsError,
            pausedForApproval = exec.PausedForApproval,
            providerId,
            serverId = providerId,
            tool = toolName,
            requestId = rpcRequestId,
            taskId = exec.TaskId,
            stepId = exec.Step.Id,
            grantId = exec.GrantId,
            approvalId = exec.PendingApproval?.Id,
            errorCode = exec.ErrorCode,
            errorMessage = exec.ErrorMessage,
            text,
            content = exec.ToolResult?.Content.Select(static b => new
            {
                type = b.Type,
                text = b.Text,
                mimeType = b.MimeType,
                resourceUri = b.ResourceUri
            }).ToArray() ?? [],
            pendingApproval = exec.PendingApproval is null ? null : FormatAttentionApprovalDto(project, exec.PendingApproval),
            step = FormatWorkStepDto(exec.Step)
        };
    }

    private static object FormatWritebackResultDto(WorkspaceProject project, ConnectorWritebackResult res) => new
    {
        status = res.Status,
        writebackId = res.Record.Id,
        conflictDetected = res.ConflictDetected,
        remoteVersionPreserved = res.RemoteVersionPreserved,
        localVersionPreserved = res.LocalVersionPreserved,
        grantId = res.GrantId,
        approvalId = res.PendingApproval?.Id,
        resultingRevisionId = res.Record.ResultingRevisionId,
        conflictRemoteRevisionId = res.Record.ConflictRemoteRevisionId,
        conflictCopyUri = res.Record.ConflictCopyUri,
        conflictArtifactId = res.Record.ConflictArtifactId,
        diffText = res.Record.DiffText,
        summary = res.Record.Summary,
        writeback = FormatWritebackRecordDto(res.Record),
        updatedCitation = res.UpdatedCitation is null ? null : FormatExternalCitationDto(res.UpdatedCitation),
        conflictArtifact = res.ConflictArtifact is null ? null : FormatArtifactDto(res.ConflictArtifact),
        pendingApproval = res.PendingApproval is null ? null : FormatAttentionApprovalDto(project, res.PendingApproval)
    };

    private static object FormatMcpServerDto(McpServerRecord s, ConnectorRuntimeManager runtime, string? projectId) => new
    {
        id = s.Id,
        serverId = s.Id,
        name = s.DisplayName,
        displayName = s.DisplayName,
        transport = ConnectorFormatters.FormatMcpTransportKind(s.TransportKind),
        transportKind = ConnectorFormatters.FormatMcpTransportKind(s.TransportKind),
        command = s.Command,
        arguments = s.Arguments,
        workingDirectory = s.WorkingDirectory,
        endpointUrl = s.EndpointUrl,
        endpointOrigin = s.EndpointOrigin,
        requestedProtocolVersion = s.RequestedProtocolVersion,
        negotiatedProtocolVersion = s.NegotiatedProtocolVersion,
        serverName = s.ServerName,
        serverVersion = s.ServerVersion,
        status = ConnectorFormatters.FormatMcpServerStatus(s.Status),
        isSessionActive = runtime.McpServers.HasActiveSession(s.Id),
        lastPid = s.LastPid,
        lastErrorCode = s.LastErrorCode,
        lastErrorMessage = s.LastErrorMessage,
        credentialRevision = s.CredentialRevision,
        hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetMcpAuthKeyId(s.Id)),
        enabledForProject = !string.IsNullOrWhiteSpace(projectId) && runtime.Store.IsMcpServerEnabledForProject(projectId, s.Id),
        createdUtc = s.CreatedUtc,
        updatedUtc = s.UpdatedUtc
    };

    private static object FormatPluginManifestDto(PluginManifestDocument doc) => new
    {
        schemaVersion = doc.SchemaVersion,
        id = doc.Id,
        pluginId = doc.Id,
        name = doc.DisplayName,
        displayName = doc.DisplayName,
        version = doc.Version,
        description = doc.Description,
        entryKind = doc.EntryKind,
        entryTarget = doc.EntryTarget,
        manifestPath = doc.ManifestPath,
        manifestSha256 = doc.ManifestSha256,
        publisher = new
        {
            name = doc.Publisher.Name,
            domain = doc.Publisher.Domain,
            verified = doc.Publisher.Verified,
            contact = doc.Publisher.Contact
        },
        requestedCapabilities = doc.RequestedCapabilities,
        capabilityDisclosures = doc.CapabilityDisclosures.Select(FormatCapabilityDisclosureDto).ToArray(),
        declaredToolsCount = doc.DeclaredTools.Count,
        declaredResourcesCount = doc.DeclaredResources.Count,
        declaredPromptsCount = doc.DeclaredPrompts.Count,
        isHostRunning = false,
        hostPid = (int?)null
    };

    private static object FormatPluginRegistrationDto(PluginRegistrationRecord r, ConnectorRuntimeManager runtime, string? projectId)
    {
        int? livePid = runtime.Plugins.GetCurrentHostPid(r.Id);
        var disclosures = r.RequestedCapabilities
            .Select(static c => PluginCapabilities.TryGetDisclosure(c, out var d) && d is not null
                ? d
                : new PluginCapabilityDisclosure(c, c, ""))
            .Select(FormatCapabilityDisclosureDto)
            .ToArray();

        return new
        {
            id = r.Id,
            pluginId = r.Id,
            schemaVersion = r.SchemaVersion,
            name = r.DisplayName,
            displayName = r.DisplayName,
            version = r.Version,
            description = r.Description,
            manifestPath = r.ManifestPath,
            manifestSha256 = r.ManifestSha256,
            publisher = new
            {
                name = r.PublisherName,
                domain = r.PublisherDomain,
                verified = r.PublisherVerified,
                contact = r.PublisherContact
            },
            requestedCapabilities = r.RequestedCapabilities,
            capabilityDisclosures = disclosures,
            status = ConnectorFormatters.FormatPluginStatus(r.Status),
            isHostRunning = livePid.HasValue,
            hostPid = livePid,
            lastHostPid = r.LastHostPid,
            lastErrorCode = r.LastErrorCode,
            lastErrorMessage = r.LastErrorMessage,
            enabledForProject = !string.IsNullOrWhiteSpace(projectId) && runtime.Store.IsPluginEnabledForProject(projectId, r.Id),
            createdUtc = r.CreatedUtc,
            updatedUtc = r.UpdatedUtc
        };
    }

    private static object FormatCapabilityDisclosureDto(PluginCapabilityDisclosure d) => new
    {
        capability = d.Capability,
        title = d.Title,
        description = d.Description
    };

    private static object FormatCloudConnectorDto(CloudConnectorRecord c, ConnectorRuntimeManager runtime, string? projectId) => new
    {
        id = c.Id,
        connectorId = c.Id,
        providerKind = c.ProviderKind,
        name = c.DisplayName,
        displayName = c.DisplayName,
        endpointBaseUrl = c.EndpointBaseUrl,
        endpointOrigin = c.EndpointOrigin,
        authorizationEndpoint = c.AuthorizationEndpoint,
        tokenEndpoint = c.TokenEndpoint,
        revocationEndpoint = c.RevocationEndpoint,
        clientId = c.ClientId,
        grantedScopes = c.GrantedScopes,
        accountLabel = c.AccountLabel,
        lifecycleState = ConnectorFormatters.FormatConnectorLifecycleState(c.LifecycleState),
        credentialRevision = c.CredentialRevision,
        hasStoredSecret = runtime.SecretStore.HasSecret(ConnectorSecretCodec.GetConnectorOAuthKeyId(c.Id)),
        lastErrorCode = c.LastErrorCode,
        lastErrorMessage = c.LastErrorMessage,
        enabledForProject = !string.IsNullOrWhiteSpace(projectId) && runtime.Store.IsConnectorEnabledForProject(projectId, c.Id),
        createdUtc = c.CreatedUtc,
        updatedUtc = c.UpdatedUtc
    };

    private static object FormatCloudFileSummaryDto(CloudFileSummary f) => new
    {
        fileId = f.FileId,
        id = f.FileId,
        name = f.Name,
        mediaType = f.MediaType,
        byteLength = f.ByteLength,
        revisionId = f.RevisionId,
        updatedUtcMs = f.UpdatedUtcMs,
        path = f.Path
    };

    internal static object FormatExternalCitationDto(ExternalCitationRecord c) => new
    {
        citationId = c.Id,
        id = c.Id,
        projectId = c.ProjectId,
        threadId = c.ThreadId,
        turnId = c.TurnId,
        taskId = c.TaskId,
        sourceKind = ConnectorFormatters.FormatCitationSourceKind(c.SourceKind),
        providerId = c.ProviderId,
        providerLabel = c.ProviderLabel,
        resourceUri = c.ResourceUri,
        remoteItemId = c.RemoteItemId,
        remoteRevisionId = c.RemoteRevisionId,
        title = c.Title,
        mediaType = c.MediaType,
        byteLength = c.ByteLength,
        sha256 = c.ContentSha256,
        contentSha256 = c.ContentSha256,
        cachedBlobRelPath = c.CachedBlobRelPath,
        excerpt = c.Excerpt,
        createdUtc = c.CreatedUtc,
        updatedUtc = c.UpdatedUtc
    };

    private static object FormatWritebackRecordDto(ConnectorWritebackRecord w) => new
    {
        writebackId = w.Id,
        id = w.Id,
        projectId = w.ProjectId,
        connectorId = w.ConnectorId,
        citationId = w.CitationId,
        taskId = w.TaskId,
        stepId = w.StepId,
        approvalId = w.ApprovalId,
        grantId = w.GrantId,
        remoteItemId = w.RemoteItemId,
        resourceUri = w.ResourceUri,
        title = w.Title,
        baseRevisionId = w.BaseRevisionId,
        baseSha256 = w.BaseSha256,
        proposedSha256 = w.ProposedSha256,
        status = ConnectorFormatters.FormatWritebackStatus(w.Status),
        resultingRevisionId = w.ResultingRevisionId,
        conflictRemoteRevisionId = w.ConflictRemoteRevisionId,
        conflictRemoteSha256 = w.ConflictRemoteSha256,
        conflictCopyUri = w.ConflictCopyUri,
        conflictArtifactId = w.ConflictArtifactId,
        diffText = w.DiffText,
        summary = w.Summary,
        createdUtc = w.CreatedUtc,
        updatedUtc = w.UpdatedUtc
    };

    private static object FormatDiscoveredToolDto(DiscoveredMcpTool t) => new
    {
        sourceKind = t.SourceKind,
        providerId = t.ProviderId,
        providerLabel = t.ProviderLabel,
        name = t.Name,
        sanitizedToolName = ConnectorFormatters.SanitizeToolIdentifier(
            string.Equals(t.SourceKind, "plugin", StringComparison.OrdinalIgnoreCase) ? "plugin" : "mcp",
            t.ProviderId,
            t.Name),
        description = t.Description,
        inputSchema = t.InputSchema,
        negotiatedProtocolVersion = t.NegotiatedProtocolVersion
    };

    private static object FormatDiscoveredResourceDto(DiscoveredMcpResource r) => new
    {
        sourceKind = r.SourceKind,
        providerId = r.ProviderId,
        providerLabel = r.ProviderLabel,
        uri = r.Uri,
        name = r.Name,
        title = r.Title,
        description = r.Description,
        mediaType = r.MediaType,
        revision = r.Revision
    };

    private static object FormatDiscoveredPromptDto(DiscoveredMcpPrompt p) => new
    {
        sourceKind = p.SourceKind,
        providerId = p.ProviderId,
        providerLabel = p.ProviderLabel,
        name = p.Name,
        description = p.Description,
        arguments = p.Arguments.Select(static a => new
        {
            name = a.Name,
            description = a.Description,
            required = a.Required
        }).ToArray()
    };
}
