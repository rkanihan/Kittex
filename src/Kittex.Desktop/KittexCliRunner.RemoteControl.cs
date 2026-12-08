using System.Text.Json;
using Kittex.Core;

namespace Kittex.Desktop;

internal static partial class KittexCliRunner
{
    private static Task<object> HandleRemoteCommandAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string action = NormalizeKey(args.Get("action") ?? "status");

        return action switch
        {
            "status" => Task.FromResult<object>(HandleRemoteStatus(session, args)),
            "pairinfo" => Task.FromResult<object>(HandleRemotePairInfo(session, args)),
            "rotatetoken" => Task.FromResult<object>(HandleRemoteRotateToken(session, args)),
            "rotatecert" => Task.FromResult<object>(HandleRemoteRotateCert(session, args)),
            "policy" => Task.FromResult<object>(HandleRemotePolicy(session, args)),
            "servetest" => throw new CliCommandException(
                "invalid_argument",
                "'remote serve-test' must be invoked as a standalone '--cli remote serve-test' process rather than inside NDJSON batch mode."),
            _ => throw new CliCommandException(
                "invalid_argument",
                $"Unsupported remote action '{args.Get("action")}'. Expected status, pair-info, rotate-token, rotate-cert, policy, or serve-test.")
        };
    }

    private static RemoteControlStore CreateLockFreeRemoteControlStore(CliSessionContext session)
    {
        var secretBridge = CreateVaultConnectorSecretStore(session);
        return new RemoteControlStore(
            hostOrRemoteProfileDirectory: session.ProfileDirectory,
            mirrorSecretStore: secretBridge);
    }

    private static IConnectorSecretStore CreateVaultConnectorSecretStore(CliSessionContext session) =>
        new DelegateConnectorSecretStore(
            readSecret: keyId => session.Vault.ReadKey(keyId),
            saveSecret: (keyId, val) => session.Vault.SaveKey(keyId, val),
            removeSecret: keyId => session.Vault.RemoveKey(keyId),
            hasSecret: keyId => session.Vault.HasKey(keyId));

    private static object HandleRemoteStatus(CliSessionContext session, CliArgBag args)
    {
        // Strictly lock-free: opens ONLY <profileDir>\remote-control\remote_control.db (SQLite WAL, no .lock file).
        using var controlStore = CreateLockFreeRemoteControlStore(session);
        var settings = controlStore.GetSettings();
        int auditLimit = args.GetInt32("limit", 25);
        var auditEvents = controlStore.ListAuditEvents(auditLimit);

        return new
        {
            port = settings.Port,
            authorizedPeerIp = settings.AuthorizedPeerIp,
            capabilityCeiling = RemoteControlFormatters.FormatCapabilityCeiling(settings.CapabilityCeiling),
            approvalPolicy = RemoteControlFormatters.FormatApprovalPolicy(settings.ApprovalPolicy),
            autoShareProjects = settings.AutoShareProjects,
            sharedProjectIds = settings.SharedProjectIds,
            tokenHint = settings.TokenHint,
            tokenRevision = settings.TokenRevision,
            certificateFingerprint = settings.CertificateFingerprintSha256,
            certificateSubject = settings.CertificateSubject,
            certificateNotBeforeUtcMs = settings.CertificateNotBeforeUtcMs,
            certificateNotAfterUtcMs = settings.CertificateNotAfterUtcMs,
            certificateRevision = settings.CertificateRevision,
            updatedUtcMs = settings.UpdatedUtcMs,
            auditEvents = auditEvents.Select(static e => new
            {
                id = e.Id,
                eventKind = e.EventKind,
                peerIp = e.PeerIp,
                summary = e.Summary,
                detailsJson = e.DetailsJson,
                createdUtcMs = e.CreatedUtcMs
            }).ToArray()
        };
    }

    private static object HandleRemotePairInfo(CliSessionContext session, CliArgBag args)
    {
        using var controlStore = CreateLockFreeRemoteControlStore(session);
        string? hostOverride = args.Get("host");
        int? portOverride = args.GetOptionalInt32("port");

        var bundle = controlStore.BuildPairingBundle(hostAddressOverride: hostOverride, portOverride: portOverride);
        var settings = controlStore.GetSettings();

        return new
        {
            host = bundle.HostAddressHint,
            hostAddressHint = bundle.HostAddressHint,
            port = bundle.Port,
            authorizedPeerIp = bundle.AuthorizedPeerIp,
            certificateFingerprint = bundle.CertificateFingerprint,
            bearerToken = bundle.BearerToken,
            tokenHint = settings.TokenHint,
            tokenRevision = bundle.TokenRevision,
            certificateRevision = bundle.CertificateRevision,
            ubuntuPairCommand = bundle.UbuntuPairCommand
        };
    }

    private static object HandleRemoteRotateToken(CliSessionContext session, CliArgBag args)
    {
        using var controlStore = CreateLockFreeRemoteControlStore(session);
        var (newToken, settings) = controlStore.RotateBearerToken(actor: "cli");
        var bundle = controlStore.BuildPairingBundle(
            hostAddressOverride: args.Get("host"),
            portOverride: args.GetOptionalInt32("port"));

        return new
        {
            rotated = true,
            port = settings.Port,
            authorizedPeerIp = settings.AuthorizedPeerIp,
            bearerToken = newToken,
            tokenHint = settings.TokenHint,
            tokenRevision = settings.TokenRevision,
            certificateFingerprint = settings.CertificateFingerprintSha256,
            certificateRevision = settings.CertificateRevision,
            ubuntuPairCommand = bundle.UbuntuPairCommand,
            updatedUtcMs = settings.UpdatedUtcMs
        };
    }

    private static object HandleRemoteRotateCert(CliSessionContext session, CliArgBag args)
    {
        using var controlStore = CreateLockFreeRemoteControlStore(session);
        var settings = controlStore.RotateCertificateAndDispose(actor: "cli");
        var bundle = controlStore.BuildPairingBundle(
            hostAddressOverride: args.Get("host"),
            portOverride: args.GetOptionalInt32("port"));

        return new
        {
            rotated = true,
            port = settings.Port,
            authorizedPeerIp = settings.AuthorizedPeerIp,
            certificateFingerprint = settings.CertificateFingerprintSha256,
            certificateSubject = settings.CertificateSubject,
            certificateNotBeforeUtcMs = settings.CertificateNotBeforeUtcMs,
            certificateNotAfterUtcMs = settings.CertificateNotAfterUtcMs,
            certificateRevision = settings.CertificateRevision,
            tokenHint = settings.TokenHint,
            tokenRevision = settings.TokenRevision,
            ubuntuPairCommand = bundle.UbuntuPairCommand,
            updatedUtcMs = settings.UpdatedUtcMs
        };
    }

    private static object HandleRemotePolicy(CliSessionContext session, CliArgBag args)
    {
        using var controlStore = CreateLockFreeRemoteControlStore(session);

        RemoteCapabilityCeiling? nextCapability = null;
        if (args.Get("capability", "capability-ceiling") is { Length: > 0 } rawCap)
        {
            nextCapability = RemoteControlFormatters.ParseCapabilityCeiling(rawCap);
        }

        RemoteApprovalPolicy? nextApprovalPolicy = null;
        if (args.Get("approval-policy", "policy") is { Length: > 0 } rawApproval)
        {
            nextApprovalPolicy = RemoteControlFormatters.ParseApprovalPolicy(rawApproval);
        }

        bool? nextAutoShare = null;
        if (args.Has("auto-share-projects", "auto-share"))
        {
            string key = args.Has("auto-share-projects") ? "auto-share-projects" : "auto-share";
            nextAutoShare = args.GetBool(key, defaultValue: true);
        }

        IReadOnlyList<string>? nextSharedIds = null;
        if (args.Has("shared-project-ids", "shared-project-ids-json"))
        {
            string? rawShared = args.Get("shared-project-ids", "shared-project-ids-json");
            nextSharedIds = ParseSharedProjectIdsArg(rawShared);
        }

        bool hasMutation = nextCapability.HasValue ||
                           nextApprovalPolicy.HasValue ||
                           nextAutoShare.HasValue ||
                           nextSharedIds is not null;

        var settings = hasMutation
            ? controlStore.UpdatePolicy(
                capabilityCeiling: nextCapability,
                approvalPolicy: nextApprovalPolicy,
                autoShareProjects: nextAutoShare,
                sharedProjectIds: nextSharedIds,
                actor: "cli")
            : controlStore.GetSettings();

        return new
        {
            port = settings.Port,
            authorizedPeerIp = settings.AuthorizedPeerIp,
            capabilityCeiling = RemoteControlFormatters.FormatCapabilityCeiling(settings.CapabilityCeiling),
            approvalPolicy = RemoteControlFormatters.FormatApprovalPolicy(settings.ApprovalPolicy),
            autoShareProjects = settings.AutoShareProjects,
            sharedProjectIds = settings.SharedProjectIds,
            updatedUtcMs = settings.UpdatedUtcMs
        };
    }

    private static IReadOnlyList<string> ParseSharedProjectIdsArg(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return [];

        string trimmed = raw.Trim();
        if (trimmed.StartsWith('['))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<string[]>(trimmed);
                return parsed is null
                    ? []
                    : parsed.Where(static s => !string.IsNullOrWhiteSpace(s)).Select(static s => s.Trim()).Distinct(StringComparer.Ordinal).ToArray();
            }
            catch (JsonException ex)
            {
                throw new CliCommandException("invalid_argument", $"Invalid JSON array for --shared-project-ids: {ex.Message}");
            }
        }

        return trimmed
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task<int> RunRemoteServeTestCliAsync(
        CliSessionContext session,
        CliArgBag args,
        CancellationToken cancellationToken)
    {
        try
        {
            int requestedPort = args.GetInt32("port", RemoteControlSessionHost.DefaultPort);
            if (requestedPort is < 0 or > 65535)
            {
                throw new CliCommandException("invalid_argument", $"Invalid TCP port '{requestedPort}'.");
            }

            bool allowLoopback = args.Has("allow-loopback-test")
                ? args.GetBool("allow-loopback-test", defaultValue: false)
                : args.GetBool("allow-loopback", defaultValue: false);

            var secretBridge = CreateVaultConnectorSecretStore(session);
            using var controlStore = new RemoteControlStore(
                hostOrRemoteProfileDirectory: session.ProfileDirectory,
                mirrorSecretStore: secretBridge);

            // Short-lived host DB snapshot delegates: never hold persistent conversations.db.lock or workspace.db.lock!
            string profileDir = session.ProfileDirectory;
            await using var sessionHost = new RemoteControlSessionHost(
                hostProfileDirectory: profileDir,
                controlStore: controlStore,
                secretStore: secretBridge,
                getHostConnections: () => ReadShortLivedHostChatSnapshot(profileDir, static chat => chat.ListConnections(), fallback: []),
                getHostProjects: () => ReadShortLivedHostWorkspaceSnapshot(profileDir, static ws => ws.ListProjects(), fallback: []),
                readHostApiKey: connId => string.IsNullOrWhiteSpace(connId) ? null : session.Vault.ReadKey(connId.Trim()),
                httpClient: session.OriginBoundHttp,
                documentWorker: null,
                getHostMcpServers: () => ReadShortLivedHostWorkspaceSnapshot(profileDir, static ws => ws.ListMcpServers(), fallback: []),
                getHostProjectMcpBindings: pid => string.IsNullOrWhiteSpace(pid)
                    ? []
                    : ReadShortLivedHostWorkspaceSnapshot(profileDir, ws => ws.ListProjectMcpBindings(pid), fallback: []),
                getHostPlugins: () => ReadShortLivedHostWorkspaceSnapshot(profileDir, static ws => ws.ListPluginRegistrations(), fallback: []),
                getHostProjectPluginBindings: pid => string.IsNullOrWhiteSpace(pid)
                    ? []
                    : ReadShortLivedHostWorkspaceSnapshot(profileDir, ws => ws.ListProjectPluginBindings(pid), fallback: []));

            var options = new RemoteControlServerOptions
            {
                Port = requestedPort,
                AllowLoopbackForTests = allowLoopback
            };

            await using var server = new KittexRemoteControlServer(
                sessionHost: sessionHost,
                certificateManager: controlStore.CertificateManager,
                options: options);

            await server.StartAsync(cancellationToken).ConfigureAwait(false);

            var statusSnap = server.GetStatusSnapshot();
            int effectivePort = server.BoundPort ?? (requestedPort > 0 ? requestedPort : statusSnap.ConfiguredPort);
            var bundle = controlStore.BuildPairingBundle(
                hostAddressOverride: args.Get("host") ?? "127.0.0.1",
                portOverride: effectivePort);

            var readyData = new
            {
                state = RemoteControlFormatters.FormatServerLifecycleState(server.State),
                port = server.BoundPort ?? 0,
                boundPort = server.BoundPort,
                configuredPort = requestedPort,
                authorizedPeerIp = RemoteControlStore.ExclusiveAuthorizedPeerIp,
                certificateFingerprint = bundle.CertificateFingerprint,
                bearerToken = bundle.BearerToken,
                tokenHint = statusSnap.TokenHint,
                tokenRevision = bundle.TokenRevision,
                certificateRevision = bundle.CertificateRevision,
                capabilityCeiling = RemoteControlFormatters.FormatCapabilityCeiling(statusSnap.CapabilityCeiling),
                approvalPolicy = RemoteControlFormatters.FormatApprovalPolicy(statusSnap.ApprovalPolicy),
                allowLoopbackForTests = allowLoopback,
                ubuntuPairCommand = bundle.UbuntuPairCommand,
                statusMessage = server.StatusMessage
            };

            await WriteEnvelopeAsync(SerializeDualSuccessJson(readyData)).ConfigureAwait(false);

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    string? line = await Console.In.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line is null)
                        break;

                    string cmd = line.Trim();
                    if (string.Equals(cmd, "stop", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cmd, "quit", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cmd, "exit", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }

            await server.StopAsync(CancellationToken.None).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            var (code, message, preview) = MapException(ex);
            await WriteEnvelopeAsync(BuildDualErrorJson(code, message, preview)).ConfigureAwait(false);
            return 2;
        }
    }

    private static T ReadShortLivedHostChatSnapshot<T>(string profileDir, Func<ChatStore, T> reader, T fallback)
    {
        string dbPath = Path.Combine(profileDir, "conversations.db");
        if (!File.Exists(dbPath))
            return fallback;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var chat = new ChatStore(dbPath);
                return reader(chat);
            }
            catch (IOException) when (attempt == 0)
            {
                Thread.Sleep(25);
            }
            catch
            {
                return fallback;
            }
        }

        return fallback;
    }

    private static T ReadShortLivedHostWorkspaceSnapshot<T>(string profileDir, Func<WorkspaceStore, T> reader, T fallback)
    {
        string dbPath = Path.Combine(profileDir, "workspace.db");
        if (!File.Exists(dbPath))
            return fallback;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var ws = new WorkspaceStore(profileDir);
                return reader(ws);
            }
            catch (IOException) when (attempt == 0)
            {
                Thread.Sleep(25);
            }
            catch
            {
                return fallback;
            }
        }

        return fallback;
    }
}
