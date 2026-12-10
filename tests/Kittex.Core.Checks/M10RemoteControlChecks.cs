using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kittex.Core;
using Microsoft.Data.Sqlite;

internal static class M10RemoteControlChecks
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task RunAsync(string? suiteFilter = null)
    {
        string repoRoot = FindRepoRoot();
        string scratchParent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kittex-M10CoreChecks-Tmp");
        string suiteRoot = Path.Combine(scratchParent, "run-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(suiteRoot);

        try
        {
            if (string.Equals(suiteFilter, "M10:SessionAndWork", StringComparison.OrdinalIgnoreCase))
            {
                await CheckIsolatedSessionHostSseCapabilityApprovalAndHostGuardAsync(Path.Combine(suiteRoot, "04-isolated-session-sse-guard"));
                await CheckProjectlessRootlessWorkAndRemoteModelThinkingAsync(Path.Combine(suiteRoot, "05-projectless-work-and-model-flyout"));
                return;
            }

            await CheckSchemaDpapiAndGuardrailInvariantsAsync(repoRoot, Path.Combine(suiteRoot, "01-schema-dpapi-guardrails"));
            await CheckSandboxedInstallerAndUninstallerAsync(repoRoot, Path.Combine(suiteRoot, "02-installer-sandbox"));
            await CheckTlsPeerLockSchannelAuthRateLimitAndRotationAsync(Path.Combine(suiteRoot, "03-tls-peer-lock-auth"));
            await CheckIsolatedSessionHostSseCapabilityApprovalAndHostGuardAsync(Path.Combine(suiteRoot, "04-isolated-session-sse-guard"));
            await CheckProjectlessRootlessWorkAndRemoteModelThinkingAsync(Path.Combine(suiteRoot, "05-projectless-work-and-model-flyout"));
            CheckEmbeddedPeManifests(repoRoot);
        }
        finally
        {
            SafeDeleteDirectory(suiteRoot);
            TryRemoveEmptyDirectory(scratchParent);
        }
    }

    // ==================== 1. Schema, Guardrail & DPAPI Secret Invariants ====================

    private static async Task CheckSchemaDpapiAndGuardrailInvariantsAsync(string repoRoot, string sandbox)
    {
        Directory.CreateDirectory(sandbox);

        // 1a. Schema version invariants
        Require(ChatStore.CurrentSchemaVersion == 4,
            $"ChatStore.CurrentSchemaVersion must remain 4, got {ChatStore.CurrentSchemaVersion}.");
        Require(WorkspaceStore.CurrentSchemaVersion == 3,
            $"WorkspaceStore.CurrentSchemaVersion must remain 3, got {WorkspaceStore.CurrentSchemaVersion}.");

        string profileDir = Path.Combine(sandbox, "profile");
        Directory.CreateDirectory(profileDir);

        string chatDbPath = Path.Combine(profileDir, "conversations.db");
        using (var chatStore = new ChatStore(chatDbPath))
        {
            _ = chatStore.CreateThread();
        }
        VerifySqliteUserVersion(chatDbPath, expectedVersion: 4);

        using (var wsStore = new WorkspaceStore(profileDir))
        {
            _ = wsStore.CreateProject("Host Schema Check", rootPath: null);
            VerifySqliteUserVersion(wsStore.DatabasePath, expectedVersion: 3);
        }

        // 1b. Absolute Kittex.Services immutability check via git diff / status
        var (gitDiffExit, gitDiffOut, gitDiffErr) = await RunGitCommandAsync(
            repoRoot,
            ["diff", "--name-only", "HEAD", "--", "src/Kittex.Services"]);
        Require(gitDiffExit == 0, $"git diff src/Kittex.Services failed (exit {gitDiffExit}): {gitDiffErr}");
        Require(string.IsNullOrWhiteSpace(gitDiffOut),
            $"Guardrail violation: src/Kittex.Services has modified files:\n{gitDiffOut}");

        var (gitStatusExit, gitStatusOut, _) = await RunGitCommandAsync(
            repoRoot,
            ["status", "--porcelain", "--", "src/Kittex.Services"]);
        Require(gitStatusExit == 0 && string.IsNullOrWhiteSpace(gitStatusOut),
            $"Guardrail violation: git status reported changes in src/Kittex.Services:\n{gitStatusOut}");

        // 1c. Additive RemoteControlStore, DPAPI secret & certificate storage, zero plaintext leakage
        string rawBearer;
        string certFingerprint;
        using (var rcStore = new RemoteControlStore(profileDir))
        {
            var settings = rcStore.GetSettings();
            Require(settings.Port == 47831, $"Expected default port 47831, got {settings.Port}.");
            Require(settings.AuthorizedPeerIp == "44.64.0.24",
                $"Expected AuthorizedPeerIp == '44.64.0.24', got '{settings.AuthorizedPeerIp}'.");
            Require(settings.CapabilityCeiling == RemoteCapabilityCeiling.FullHostControl,
                $"Expected default CapabilityCeiling == FullHostControl, got {settings.CapabilityCeiling}.");
            Require(settings.ApprovalPolicy == RemoteApprovalPolicy.RemoteOrHost,
                $"Expected default ApprovalPolicy == RemoteOrHost, got {settings.ApprovalPolicy}.");
            Require(settings.AutoShareProjects, "Expected default AutoShareProjects == true.");

            rawBearer = rcStore.GetRawBearerToken();
            Require(rawBearer.StartsWith("ktx_rc_", StringComparison.Ordinal) && rawBearer.Length >= 50,
                $"Expected >=50-char 'ktx_rc_' bearer token, got length={rawBearer.Length} ('{rawBearer[..Math.Min(10, rawBearer.Length)]}...').");
            Require(RemoteControlStore.ComputeTokenSha256Hex(rawBearer) == settings.TokenSha256Hex,
                "Stored TokenSha256Hex did not match SHA-256 of raw bearer token.");
            Require(rcStore.VerifyBearerTokenConstantTime(rawBearer),
                "VerifyBearerTokenConstantTime rejected valid provisioned token.");
            Require(!rcStore.VerifyBearerTokenConstantTime(rawBearer[..^1] + (rawBearer[^1] == 'A' ? 'B' : 'A')),
                "VerifyBearerTokenConstantTime accepted mutated token.");

            certFingerprint = settings.CertificateFingerprintSha256;
            Require(Regex.IsMatch(certFingerprint, @"^sha256:[0-9a-f]{64}$"),
                $"Invalid certificate fingerprint format: '{certFingerprint}'.");

            var pairBundle = rcStore.BuildPairingBundle("192.168.56.1");
            Require(pairBundle.AuthorizedPeerIp == "44.64.0.24" &&
                    pairBundle.Port == 47831 &&
                    pairBundle.BearerToken == rawBearer &&
                    pairBundle.CertificateFingerprint == certFingerprint &&
                    pairBundle.UbuntuPairCommand.Contains("kittex-remote pair --host 192.168.56.1 --port 47831", StringComparison.Ordinal),
                $"Unexpected pairing bundle: {pairBundle.UbuntuPairCommand}");
        }

        string rcDir = Path.Combine(profileDir, "remote-control");
        string secretsFile = Path.Combine(rcDir, "remote-secrets.dpapi");
        string certFile = Path.Combine(rcDir, "remote-cert.pfx.dpapi");
        string dbFile = Path.Combine(rcDir, "remote_control.db");

        Require(File.Exists(secretsFile), $"Missing {secretsFile}");
        Require(File.Exists(certFile), $"Missing {certFile}");
        Require(File.Exists(dbFile), $"Missing {dbFile}");

        if (OperatingSystem.IsWindows())
        {
            byte[] dpapiMagic =
            [
                0x01, 0x00, 0x00, 0x00, 0xD0, 0x8C, 0x9D, 0xDF,
                0x01, 0x15, 0xD1, 0x11, 0x8C, 0x7A, 0x00, 0xC0,
                0x4F, 0xC2, 0x97, 0xEB
            ];
            byte[] secretBytes = await File.ReadAllBytesAsync(secretsFile);
            byte[] certBytes = await File.ReadAllBytesAsync(certFile);
            Require(secretBytes.Length > dpapiMagic.Length && secretBytes.AsSpan(0, dpapiMagic.Length).SequenceEqual(dpapiMagic),
                "remote-secrets.dpapi does not carry genuine Win32 CryptProtectData DPAPI header.");
            Require(certBytes.Length > dpapiMagic.Length && certBytes.AsSpan(0, dpapiMagic.Length).SequenceEqual(dpapiMagic),
                "remote-cert.pfx.dpapi does not carry genuine Win32 CryptProtectData DPAPI header.");
        }

        // Assert zero plaintext token bytes anywhere in <profileDir>
        byte[] tokenUtf8 = Encoding.UTF8.GetBytes(rawBearer);
        byte[] tokenUtf16 = Encoding.Unicode.GetBytes(rawBearer);
        foreach (string f in Directory.EnumerateFiles(profileDir, "*", SearchOption.AllDirectories))
        {
            if (f.EndsWith(".lock", StringComparison.OrdinalIgnoreCase))
                continue;
            byte[] bytes = await File.ReadAllBytesAsync(f);
            Require(bytes.AsSpan().IndexOf(tokenUtf8) < 0 && bytes.AsSpan().IndexOf(tokenUtf16) < 0,
                $"Plaintext bearer token leaked in '{f}'.");
        }
    }

    // ==================== 2. Embedded Win32 PE Manifest Verification ====================

    private static void CheckEmbeddedPeManifests(string repoRoot)
    {
        string setupExe = ResolveBuiltInstallerExecutable(repoRoot);
        string desktopExe = ResolveBuiltDesktopExecutable(repoRoot);

        var setupManifest = PeManifestInspector.ReadEmbeddedExecutionLevel(setupExe);
        Require(string.Equals(setupManifest.ExecutionLevel, "requireAdministrator", StringComparison.Ordinal),
            $"KittexSetup.exe ('{setupExe}') must embed level='requireAdministrator', got '{setupManifest.ExecutionLevel}'.");
        Require(!setupManifest.UiAccess,
            $"KittexSetup.exe ('{setupExe}') must embed uiAccess='false', got true.");
        Require(setupManifest.RawManifestXml.Contains("8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a", StringComparison.OrdinalIgnoreCase) &&
                setupManifest.RawManifestXml.Contains("longPathAware", StringComparison.OrdinalIgnoreCase),
            $"KittexSetup.exe manifest is missing Windows 10/11 supportedOS GUID or longPathAware:\n{setupManifest.RawManifestXml}");

        var desktopManifest = PeManifestInspector.ReadEmbeddedExecutionLevel(desktopExe);
        Require(string.Equals(desktopManifest.ExecutionLevel, "asInvoker", StringComparison.Ordinal),
            $"Kittex.exe ('{desktopExe}') must embed level='asInvoker' (zero runtime UAC), got '{desktopManifest.ExecutionLevel}'.");
        Require(!desktopManifest.UiAccess,
            $"Kittex.exe ('{desktopExe}') must embed uiAccess='false', got true.");
        Require(desktopManifest.RawManifestXml.Contains("8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a", StringComparison.OrdinalIgnoreCase) &&
                desktopManifest.RawManifestXml.Contains("longPathAware", StringComparison.OrdinalIgnoreCase),
            $"Kittex.exe manifest is missing Windows 10/11 supportedOS GUID or longPathAware:\n{desktopManifest.RawManifestXml}");
    }

    // ==================== 3. Sandboxed Installer & Uninstaller Engine ====================

    private static async Task CheckSandboxedInstallerAndUninstallerAsync(string repoRoot, string sandbox)
    {
        Directory.CreateDirectory(sandbox);

        // Stage a compact, realistic payload zip so we test zip extraction, firewall rules, shortcuts, registry, and uninstall
        string payloadStageDir = Path.Combine(sandbox, "payload-stage");
        Directory.CreateDirectory(Path.Combine(payloadStageDir, "docs"));
        Directory.CreateDirectory(Path.Combine(payloadStageDir, "tools", "kittex-remote"));

        string realDesktopExe = ResolveBuiltDesktopExecutable(repoRoot);
        File.Copy(realDesktopExe, Path.Combine(payloadStageDir, "Kittex.exe"), overwrite: true);
        await File.WriteAllBytesAsync(Path.Combine(payloadStageDir, "Kittex.DocumentWorker.exe"), [0x4D, 0x5A, 0x90, 0x00]);
        await File.WriteAllBytesAsync(Path.Combine(payloadStageDir, "Kittex.PluginHost.exe"), [0x4D, 0x5A, 0x90, 0x00]);

        foreach (string docName in new[] { "development-plan.html", "development-checklist.html", "provider-verification-matrix.html", "ubuntu-remote-setup.md" })
        {
            File.Copy(Path.Combine(repoRoot, "docs", docName), Path.Combine(payloadStageDir, "docs", docName), overwrite: true);
        }
        foreach (string toolName in new[] { "kittex_remote.py", "install-ubuntu.sh" })
        {
            File.Copy(Path.Combine(repoRoot, "tools", "kittex-remote", toolName), Path.Combine(payloadStageDir, "tools", "kittex-remote", toolName), overwrite: true);
        }

        string payloadZipPath = Path.Combine(sandbox, "KittexPayload.zip");
        ZipFile.CreateFromDirectory(payloadStageDir, payloadZipPath);

        var engine = new KittexInstallerEngine();

        // 3a. Zip-slip containment check
        string zipSlipPath = Path.Combine(sandbox, "MaliciousSlip.zip");
        using (var zfs = new FileStream(zipSlipPath, FileMode.Create, FileAccess.Write))
        using (var za = new ZipArchive(zfs, ZipArchiveMode.Create))
        {
            var slipEntry = za.CreateEntry("../../escaped_evil.dll");
            await using var es = slipEntry.Open();
            await es.WriteAsync("evil"u8.ToArray());
        }

        var slipResult = await engine.InstallAsync(new InstallerOptions(
            InstallDirectory: Path.Combine(sandbox, "slip-install"),
            PayloadZipPath: zipSlipPath,
            AddFirewallRule: false,
            CreateStartMenuShortcut: false,
            CreateDesktopShortcut: false,
            SandboxRoot: Path.Combine(sandbox, "slip-sb")));
        Require(!slipResult.Succeeded &&
                slipResult.ErrorMessage is not null &&
                slipResult.ErrorMessage.Contains("zip-slip", StringComparison.OrdinalIgnoreCase),
            $"Expected zip-slip payload to fail containment check, got Succeeded={slipResult.Succeeded} ('{slipResult.ErrorMessage}').");
        Require(!File.Exists(Path.Combine(sandbox, "escaped_evil.dll")), "Zip-slip wrote outside install directory!");

        // 3b. Sandboxed install WITH Firewall Consent (AddFirewallRule: true), shortcuts, registry, and post-install de-elevated launch
        string sandboxA = Path.Combine(sandbox, "sb-with-fw");
        string installDirA = Path.Combine(sandboxA, "ProgramFiles", "Kittex");
        string customProfileA = Path.Combine(sandboxA, "UserProfileData", "Kittex");
        Directory.CreateDirectory(Path.Combine(customProfileA, "remote-control"));
        string seededConvDb = Path.Combine(customProfileA, "conversations.db");
        string seededRemoteDb = Path.Combine(customProfileA, "remote-control", "remote_control.db");
        await File.WriteAllTextAsync(seededConvDb, "seeded-host-conversations", Utf8NoBom);
        await File.WriteAllTextAsync(seededRemoteDb, "seeded-remote-settings", Utf8NoBom);

        var installA = await engine.InstallAsync(new InstallerOptions(
            InstallDirectory: installDirA,
            PayloadZipPath: payloadZipPath,
            AddFirewallRule: true,
            CreateStartMenuShortcut: true,
            CreateDesktopShortcut: true,
            LaunchAfterInstall: true,
            SandboxRoot: sandboxA,
            AppVersion: "0.10.0-test"));

        Require(installA.Succeeded, $"Sandboxed installA failed: {installA.ErrorMessage}");
        Require(File.Exists(Path.Combine(installDirA, "Kittex.exe")), "Installed Kittex.exe missing.");
        Require(File.Exists(Path.Combine(installDirA, "Kittex.DocumentWorker.exe")), "Installed Kittex.DocumentWorker.exe missing.");
        Require(File.Exists(Path.Combine(installDirA, "Kittex.PluginHost.exe")), "Installed Kittex.PluginHost.exe missing.");
        Require(File.Exists(Path.Combine(installDirA, "KittexUninstall.exe")), "Installed KittexUninstall.exe missing.");
        Require(File.Exists(Path.Combine(installDirA, "docs", "development-plan.html")), "Installed docs/development-plan.html missing.");
        Require(File.Exists(Path.Combine(installDirA, "docs", "ubuntu-remote-setup.md")), "Installed docs/ubuntu-remote-setup.md missing.");
        Require(File.Exists(Path.Combine(installDirA, "tools", "kittex-remote", "kittex_remote.py")), "Installed tools/kittex-remote/kittex_remote.py missing.");
        Require(File.Exists(Path.Combine(installDirA, "tools", "kittex-remote", "install-ubuntu.sh")), "Installed tools/kittex-remote/install-ubuntu.sh missing.");

        Require(installA.FirewallRuleRegistered && installA.FirewallRule is not null,
            "Expected FirewallRuleRegistered == true when AddFirewallRule == true.");
        Require(installA.FirewallRule!.RuleName == "Kittex Remote Control (TCP-In)" &&
                installA.FirewallRule.Direction == "in" &&
                installA.FirewallRule.Action == "allow" &&
                installA.FirewallRule.Protocol == "TCP" &&
                installA.FirewallRule.LocalPort == 47831 &&
                installA.FirewallRule.RemoteAddress == "44.64.0.24/32" &&
                string.Equals(installA.FirewallRule.ProgramPath, Path.Combine(installDirA, "Kittex.exe"), StringComparison.OrdinalIgnoreCase),
            $"Unexpected FirewallRuleSpec: {installA.FirewallRule}");
        Require(installA.FirewallNetshArguments is not null &&
                installA.FirewallNetshArguments.Contains("name=\"Kittex Remote Control (TCP-In)\"", StringComparison.Ordinal) &&
                installA.FirewallNetshArguments.Contains("localport=47831", StringComparison.Ordinal) &&
                installA.FirewallNetshArguments.Contains("remoteip=44.64.0.24/32", StringComparison.Ordinal) &&
                installA.FirewallNetshArguments.Contains("protocol=TCP", StringComparison.Ordinal),
            $"Unexpected FirewallNetshArguments: {installA.FirewallNetshArguments}");
        Require(File.Exists(KittexInstallerEngine.GetSandboxFirewallFilePath(sandboxA)),
            "Sandbox firewall rule JSON was not written.");

        Require(!string.IsNullOrWhiteSpace(installA.StartMenuShortcutPath) && File.Exists(installA.StartMenuShortcutPath!),
            "Start Menu .lnk shortcut was not created.");
        Require(!string.IsNullOrWhiteSpace(installA.DesktopShortcutPath) && File.Exists(installA.DesktopShortcutPath!),
            "Desktop .lnk shortcut was not created.");
        if (OperatingSystem.IsWindows())
        {
            byte[] lnkBytes = await File.ReadAllBytesAsync(installA.StartMenuShortcutPath!);
            Require(lnkBytes.Length >= 76 && lnkBytes[0] == 0x4C && lnkBytes[1] == 0x00 && lnkBytes[2] == 0x00 && lnkBytes[3] == 0x00,
                "Start Menu .lnk is not a genuine Win32 IShellLinkW binary header (0x0000004C).");
        }

        string regPathA = KittexInstallerEngine.GetSandboxRegistryFilePath(sandboxA);
        Require(File.Exists(regPathA), $"Missing sandbox registry file '{regPathA}'.");
        using (var regDoc = JsonDocument.Parse(await File.ReadAllTextAsync(regPathA, Encoding.UTF8)))
        {
            var r = regDoc.RootElement;
            Require(r.GetProperty("DisplayName").GetString() == "Kittex" &&
                    r.GetProperty("DisplayVersion").GetString() == "0.10.0-test" &&
                    r.GetProperty("Publisher").GetString() == "Kittex" &&
                    string.Equals(r.GetProperty("InstallLocation").GetString(), installDirA, StringComparison.OrdinalIgnoreCase) &&
                    r.GetProperty("UninstallString").GetString()!.Contains("KittexUninstall.exe\" --uninstall", StringComparison.OrdinalIgnoreCase) &&
                    r.GetProperty("QuietUninstallString").GetString()!.Contains("--uninstall --silent", StringComparison.OrdinalIgnoreCase) &&
                    r.GetProperty("NoModify").GetInt32() == 1 &&
                    r.GetProperty("NoRepair").GetInt32() == 1,
                $"Sandbox Uninstall registry JSON mismatch: {r}");
        }

        Require(installA.LaunchedDeElevated && File.Exists(Path.Combine(sandboxA, "launched_de_elevated.json")),
            "Expected LaunchAfterInstall == true to record de-elevated launch in sandbox.");

        // 3c. Sandboxed install WITHOUT Firewall Consent (AddFirewallRule: false) skips firewall rule
        string sandboxB = Path.Combine(sandbox, "sb-no-fw");
        string installDirB = Path.Combine(sandboxB, "ProgramFiles", "Kittex");
        var installB = await engine.InstallAsync(new InstallerOptions(
            InstallDirectory: installDirB,
            PayloadSourceDirectory: payloadStageDir,
            AddFirewallRule: false,
            CreateStartMenuShortcut: false,
            CreateDesktopShortcut: false,
            LaunchAfterInstall: false,
            SandboxRoot: sandboxB));
        Require(installB.Succeeded, $"Sandboxed installB failed: {installB.ErrorMessage}");
        Require(!installB.FirewallRuleRegistered &&
                installB.FirewallRule is null &&
                !File.Exists(KittexInstallerEngine.GetSandboxFirewallFilePath(sandboxB)),
            "Expected AddFirewallRule: false to skip firewall rule registration completely.");

        // 3d. Sandboxed uninstall #1: RemoveUserData == false MUST preserve user profile data
        var uninstallKeep = await engine.UninstallAsync(new UninstallOptions(
            InstallDirectory: installDirA,
            RemoveUserData: false,
            CustomUserProfileDirectory: customProfileA,
            SandboxRoot: sandboxA));
        Require(uninstallKeep.Succeeded, $"Sandboxed uninstall (keep data) failed: {uninstallKeep.ErrorMessage}");
        Require(!Directory.Exists(installDirA), "Uninstall did not remove InstallDirectory.");
        Require(uninstallKeep.FirewallRuleRemoved && !File.Exists(KittexInstallerEngine.GetSandboxFirewallFilePath(sandboxA)),
            "Uninstall did not remove firewall rule.");
        Require(uninstallKeep.ShortcutsRemoved &&
                !File.Exists(installA.StartMenuShortcutPath!) &&
                !File.Exists(installA.DesktopShortcutPath!),
            "Uninstall did not remove Start Menu and Desktop shortcuts.");
        Require(uninstallKeep.RegistryEntryRemoved && !File.Exists(regPathA),
            "Uninstall did not remove Installed Apps registry entry.");
        Require(!uninstallKeep.UserDataRemoved &&
                File.Exists(seededConvDb) &&
                File.Exists(seededRemoteDb),
            "Uninstall with RemoveUserData: false deleted user profile data!");

        // 3e. Reinstall & Sandboxed uninstall #2: RemoveUserData == true MUST delete user profile data
        var reinstallA = await engine.InstallAsync(new InstallerOptions(
            InstallDirectory: installDirA,
            PayloadSourceDirectory: payloadStageDir,
            AddFirewallRule: true,
            SandboxRoot: sandboxA));
        Require(reinstallA.Succeeded, $"Reinstall failed: {reinstallA.ErrorMessage}");

        var uninstallPurge = await engine.UninstallAsync(new UninstallOptions(
            InstallDirectory: installDirA,
            RemoveUserData: true,
            CustomUserProfileDirectory: customProfileA,
            SandboxRoot: sandboxA));
        Require(uninstallPurge.Succeeded && uninstallPurge.UserDataRemoved && !Directory.Exists(customProfileA),
            "Uninstall with RemoveUserData: true did not remove user profile directory.");
    }

    // ==================== 4. TLS 1.3 + Schannel ECDSA P-256 + Pre-TLS 44.64.0.24 Peer Lock ====================

    private static async Task CheckTlsPeerLockSchannelAuthRateLimitAndRotationAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);

        // 4a. IPv4-mapped IPv6 normalization check
        IPAddress mappedAuthorized = IPAddress.Parse("::ffff:44.64.0.24");
        Require(KittexRemoteControlServer.NormalizePeerAddress(mappedAuthorized).Equals(IPAddress.Parse("44.64.0.24")),
            "NormalizePeerAddress(::ffff:44.64.0.24) must normalize to 44.64.0.24.");
        Require(KittexRemoteControlServer.AuthorizedRemoteIp.Equals(IPAddress.Parse("44.64.0.24")),
            "AuthorizedRemoteIp must equal 44.64.0.24.");

        // 4b. Pre-TLS drop of 127.0.0.1 when AllowLoopbackForTests == false (production mode!)
        string prodProfile = Path.Combine(sandbox, "prod-peer-lock");
        await using (var prodHost = new RemoteControlSessionHost(prodProfile))
        await using (var prodServer = new KittexRemoteControlServer(
            prodHost,
            options: new RemoteControlServerOptions
            {
                Port = 0,
                AllowLoopbackForTests = false
            }))
        {
            await prodServer.StartAsync();
            Require(prodServer.State == RemoteServerLifecycleState.Listening && prodServer.BoundPort is > 0,
                $"Expected prodServer Listening, got {prodServer.State}.");

            int port = prodServer.BoundPort!.Value;
            int bytesRead = await ProbeRawPreTlsRejectionBytesAsync(port);
            Require(bytesRead == 0,
                $"Expected 0 pre-TLS bytes sent to unauthorized loopback peer when AllowLoopbackForTests=false, got {bytesRead} bytes.");

            await WaitForAuditEventAsync(prodHost.ControlStore, "peer_ip_rejected", expectedPeerSubstring: "127.0.0.1");
        }

        // 4c. Pre-TLS drop of simulated external LAN peer 192.168.1.99 (0 TLS ServerHello / cert bytes!)
        string lanRejectProfile = Path.Combine(sandbox, "lan-peer-lock");
        await using (var lanHost = new RemoteControlSessionHost(lanRejectProfile))
        await using (var lanServer = new KittexRemoteControlServer(
            lanHost,
            options: new RemoteControlServerOptions
            {
                Port = 0,
                AllowLoopbackForTests = true,
                SimulatedPeerAddressForTests = IPAddress.Parse("192.168.1.99")
            }))
        {
            await lanServer.StartAsync();
            int port = lanServer.BoundPort!.Value;

            bool tlsFailedBeforeCert = false;
            bool sawAnyServerCert = false;
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port);
                await using var ssl = new SslStream(
                    tcp.GetStream(),
                    leaveInnerStreamOpen: false,
                    (_, cert, _, _) =>
                    {
                        if (cert is not null)
                            sawAnyServerCert = true;
                        return true;
                    });
                using var hsCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "localhost",
                    EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck
                }, hsCts.Token);
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException or SocketException)
            {
                tlsFailedBeforeCert = true;
            }

            Require(tlsFailedBeforeCert && !sawAnyServerCert,
                $"Unauthorized peer 192.168.1.99 must be dropped pre-TLS with 0 certificate exposure (failed={tlsFailedBeforeCert}, sawCert={sawAnyServerCert}).");
            await WaitForAuditEventAsync(lanHost.ControlStore, "peer_ip_rejected", expectedPeerSubstring: "192.168.1.99");
        }

        // 4d. Authorized ::ffff:44.64.0.24 acceptance, secondary PortInUse resilience, Schannel TLS 1.3/1.2, rate limiting & live rotations
        string authProfile = Path.Combine(sandbox, "authorized-peer");
        await using (var authHost = new RemoteControlSessionHost(authProfile))
        await using (var primaryServer = new KittexRemoteControlServer(
            authHost,
            options: new RemoteControlServerOptions
            {
                Port = 0,
                AllowLoopbackForTests = false,
                SimulatedPeerAddressForTests = IPAddress.Parse("::ffff:44.64.0.24"),
                AuthFailureThreshold = 3,
                AuthFailureWindow = TimeSpan.FromSeconds(60),
                InitialLockoutDuration = TimeSpan.FromSeconds(2)
            }))
        {
            await primaryServer.StartAsync();
            int boundPort = primaryServer.BoundPort!.Value;
            string initialToken = authHost.ControlStore.GetRawBearerToken();
            string initialFp = authHost.ControlStore.GetSettings().CertificateFingerprintSha256;

            // Secondary instance binding the same port MUST NOT throw and MUST enter PortInUse
            await using (var secondaryServer = new KittexRemoteControlServer(
                authHost,
                options: new RemoteControlServerOptions
                {
                    Port = boundPort,
                    AllowLoopbackForTests = false
                }))
            {
                await secondaryServer.StartAsync();
                Require(secondaryServer.State == RemoteServerLifecycleState.PortInUse &&
                        secondaryServer.BoundPort is null,
                    $"Secondary server on occupied port {boundPort} must enter PortInUse with BoundPort=null, got State={secondaryServer.State}, BoundPort={secondaryServer.BoundPort}.");
                await WaitForAuditEventAsync(authHost.ControlStore, "listener_port_in_use", expectedPeerSubstring: null);
            }

            // Real Windows Schannel SslStream handshake + DER SHA-256 fingerprint + ECDSA P-256 verification
            var statusResp = await SendTlsHttpRequestAsync(
                boundPort,
                "GET",
                "/api/v1/remote/status",
                bearerToken: initialToken,
                jsonBody: null,
                expectedCertFingerprint: initialFp);

            Require(statusResp.StatusCode == 200, $"Expected 200 from /api/v1/remote/status, got {statusResp.StatusCode}: {statusResp.BodyText}");
            Require(statusResp.NegotiatedProtocol is SslProtocols.Tls13 or SslProtocols.Tls12,
                $"Expected TLS 1.3 or 1.2 negotiated by Schannel, got {statusResp.NegotiatedProtocol}.");
            Require(statusResp.PeerPublicKeyOid == "1.2.840.10045.2.1",
                $"Expected ECDSA public key OID 1.2.840.10045.2.1, got '{statusResp.PeerPublicKeyOid}'.");

            using (var stDoc = JsonDocument.Parse(statusResp.BodyText))
            {
                var srv = stDoc.RootElement.GetProperty("server");
                Require(srv.GetProperty("state").GetString() == "listening" &&
                        srv.GetProperty("port").GetInt32() == boundPort &&
                        srv.GetProperty("authorizedPeerIp").GetString() == "44.64.0.24" &&
                        srv.GetProperty("certificateFingerprint").GetString() == initialFp,
                    $"Unexpected /status payload: {statusResp.BodyText}");
            }

            // Constant-time bearer auth failures -> 401 (x3) -> 429 rate_limited with Retry-After
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                var badAuth = await SendTlsHttpRequestAsync(
                    boundPort,
                    "GET",
                    "/api/v1/remote/status",
                    bearerToken: attempt == 1 ? null : $"ktx_rc_invalid_attempt_{attempt}_000000000000000000000",
                    jsonBody: null,
                    expectedCertFingerprint: initialFp);
                Require(badAuth.StatusCode == 401, $"Expected 401 on invalid bearer attempt {attempt}, got {badAuth.StatusCode}.");
                Require(badAuth.Headers.ContainsKey("WWW-Authenticate"), "401 response missing WWW-Authenticate header.");
            }

            var rateLimited = await SendTlsHttpRequestAsync(
                boundPort,
                "GET",
                "/api/v1/remote/status",
                bearerToken: initialToken, // Even valid token is rejected while peer is locked out!
                jsonBody: null,
                expectedCertFingerprint: initialFp);
            Require(rateLimited.StatusCode == 429 &&
                    rateLimited.Headers.TryGetValue("Retry-After", out string? retryAfter) &&
                    int.TryParse(retryAfter, NumberStyles.Integer, CultureInfo.InvariantCulture, out int retrySec) &&
                    retrySec >= 1 &&
                    rateLimited.BodyText.Contains("rate_limited", StringComparison.Ordinal),
                $"Expected 429 rate_limited with Retry-After >= 1, got {rateLimited.StatusCode}: {rateLimited.BodyText}");
        }

        // 4e. Live token rotation & live certificate rotation (both in-process and out-of-process SQLite reload)
        string rotProfile = Path.Combine(sandbox, "live-rotation");
        await using (var rotHost = new RemoteControlSessionHost(rotProfile))
        await using (var rotServer = new KittexRemoteControlServer(
            rotHost,
            options: new RemoteControlServerOptions
            {
                Port = 0,
                AllowLoopbackForTests = true,
                AuthFailureThreshold = 10
            }))
        {
            await rotServer.StartAsync();
            int port = rotServer.BoundPort!.Value;

            string tokenV1 = rotHost.ControlStore.GetRawBearerToken();
            string certFpV1 = rotHost.ControlStore.GetSettings().CertificateFingerprintSha256;

            var okV1 = await SendTlsHttpRequestAsync(port, "GET", "/api/v1/remote/status", tokenV1, null, certFpV1);
            Require(okV1.StatusCode == 200, "Initial tokenV1 + certFpV1 failed.");

            // Rotate bearer token live
            var (tokenV2, settingsAfterTok) = rotHost.ControlStore.RotateBearerToken("core-check");
            Require(tokenV2 != tokenV1 && settingsAfterTok.TokenRevision == 2, "Token rotation did not advance revision to 2.");

            var oldTokResp = await SendTlsHttpRequestAsync(port, "GET", "/api/v1/remote/status", tokenV1, null, certFpV1);
            Require(oldTokResp.StatusCode == 401, $"Rotated-out tokenV1 must fail with 401 immediately, got {oldTokResp.StatusCode}.");

            var newTokResp = await SendTlsHttpRequestAsync(port, "GET", "/api/v1/remote/status", tokenV2, null, certFpV1);
            Require(newTokResp.StatusCode == 200, $"Newly rotated tokenV2 must succeed immediately, got {newTokResp.StatusCode}.");

            // Rotate TLS certificate live via server method
            await rotServer.RotateServerCertificateLiveAsync();
            string certFpV2 = rotHost.ControlStore.GetSettings().CertificateFingerprintSha256;
            Require(certFpV2 != certFpV1 && rotHost.ControlStore.GetSettings().CertificateRevision == 2,
                "RotateServerCertificateLiveAsync did not produce a new certificate fingerprint and revision 2.");

            var okCertV2 = await SendTlsHttpRequestAsync(port, "GET", "/api/v1/remote/status", tokenV2, null, certFpV2);
            Require(okCertV2.StatusCode == 200, "TLS handshake did not serve rotated certFpV2.");

            // Simulate out-of-process CLI certificate rotation via a separate RemoteControlStore handle
            string certFpV3;
            using (var externalCliStore = new RemoteControlStore(rotProfile))
            {
                var s3 = externalCliStore.RotateCertificateAndDispose("cli");
                certFpV3 = s3.CertificateFingerprintSha256;
                Require(certFpV3 != certFpV2 && s3.CertificateRevision == 3, "External CLI cert rotation failed.");
            }

            var okCertV3 = await SendTlsHttpRequestAsync(port, "GET", "/api/v1/remote/status", tokenV2, null, certFpV3);
            Require(okCertV3.StatusCode == 200, "Live server did not auto-reload externally rotated certFpV3 from SQLite.");
        }
    }

    // ==================== 5. Isolated Session Host, REST/SSE, Capability Ceiling, Approvals & HostSafetyBoundaryGuard ====================

    private static async Task CheckIsolatedSessionHostSseCapabilityApprovalAndHostGuardAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string hostProfileDir = Path.Combine(sandbox, "host-profile");
        string sharedWsRoot = Path.Combine(sandbox, "ws-shared");
        string hiddenWsRoot = Path.Combine(sandbox, "ws-hidden");
        Directory.CreateDirectory(hostProfileDir);
        Directory.CreateDirectory(sharedWsRoot);
        Directory.CreateDirectory(hiddenWsRoot);

        // Seed host profile secret files & sibling folders to test HostSafetyBoundaryGuard parent <profileDir> protection
        const string hostCanaryApiKey = "sk-host-only-secret-never-expose-887766";
        await File.WriteAllTextAsync(Path.Combine(hostProfileDir, "test-vault.bin"), "ENCRYPTED_VAULT_SENTINEL", Utf8NoBom);
        Directory.CreateDirectory(Path.Combine(hostProfileDir, "attachments"));
        await File.WriteAllTextAsync(Path.Combine(hostProfileDir, "attachments", "private_host_note.txt"), "PRIVATE_HOST_ATTACHMENT", Utf8NoBom);
        Directory.CreateDirectory(Path.Combine(hostProfileDir, "projects"));
        await File.WriteAllTextAsync(Path.Combine(hostProfileDir, "projects", "host_proj_secret.txt"), "PRIVATE_HOST_PROJECT_COPY", Utf8NoBom);

        await File.WriteAllTextAsync(Path.Combine(sharedWsRoot, "README.md"), "# Shared Project\nBaseline.\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(hiddenWsRoot, "secret.md"), "# Unshared Project\n", Utf8NoBom);

        using var hostChatStore = new ChatStore(Path.Combine(hostProfileDir, "conversations.db"));
        using var hostWsStore = new WorkspaceStore(hostProfileDir);

        var hostThread = hostChatStore.CreateThread();
        hostChatStore.RenameThread(hostThread.Id, "Local Host Thread Only");
        var mockApiConn = new ChatConnection("mock-openai", "Host OpenAI Key", "gpt-4.1", "openai");
        hostChatStore.SaveConnection(mockApiConn);

        var sharedProj = hostWsStore.CreateProject("Shared Alpha", sharedWsRoot, instructions: "Follow Alpha conventions.");
        var hiddenProj = hostWsStore.CreateProject("Private Beta", hiddenWsRoot, instructions: "Never share Beta.");

        var scriptedProvider = new ProgrammableWorkModelProvider();

        await using var sessionHost = new RemoteControlSessionHost(
            hostProfileDirectory: hostProfileDir,
            getHostConnections: () => [new ChatConnection("local-demo", "Local demo", "Scripted", "local"), mockApiConn],
            getHostProjects: () => [sharedProj, hiddenProj],
            readHostApiKey: id => id == "mock-openai" ? hostCanaryApiKey : null,
            customWorkProviderFactory: conn => conn.Id == "mock-openai" ? scriptedProvider : throw new InvalidOperationException($"Unexpected provider request for {conn.Id}"));

        // 5a. Lazy initialization invariant: constructing sessionHost + starting server + GET / MUST NOT open isolated SQLite stores
        Require(!sessionHost.AreSessionStoresInitialized,
            "AreSessionStoresInitialized must be false before first remote session request.");

        // Restrict shared projects to sharedProj ONLY
        _ = sessionHost.ControlStore.UpdatePolicy(
            capabilityCeiling: RemoteCapabilityCeiling.WorkspaceWork,
            approvalPolicy: RemoteApprovalPolicy.RemoteOrHost,
            autoShareProjects: false,
            sharedProjectIds: [sharedProj.Id]);

        await using var server = new KittexRemoteControlServer(
            sessionHost,
            options: new RemoteControlServerOptions
            {
                Port = 0,
                AllowLoopbackForTests = true,
                AuthFailureThreshold = 20
            });
        await server.StartAsync();
        int port = server.BoundPort!.Value;
        string token = sessionHost.ControlStore.GetRawBearerToken();
        string certFp = sessionHost.ControlStore.GetSettings().CertificateFingerprintSha256;

        Require(!sessionHost.AreSessionStoresInitialized,
            "Starting KittexRemoteControlServer must keep AreSessionStoresInitialized == false.");

        // 5b. GET / Web Console CSP, Kittex Light/Warm/Dark palettes, zero external URLs, still lazy session stores
        var webResp = await SendTlsHttpRequestAsync(port, "GET", "/", bearerToken: null, jsonBody: null, expectedCertFingerprint: certFp);
        Require(webResp.StatusCode == 200, $"Expected 200 from GET /, got {webResp.StatusCode}.");
        Require(webResp.Headers.TryGetValue("Content-Security-Policy", out string? csp) &&
                csp == RemoteWebConsoleAssets.ContentSecurityPolicyHeaderValue,
            $"Unexpected CSP header on GET /: '{webResp.Headers.GetValueOrDefault("Content-Security-Policy")}'");
        Require(webResp.Headers.GetValueOrDefault("X-Content-Type-Options") == "nosniff" &&
                webResp.Headers.GetValueOrDefault("X-Frame-Options") == "DENY" &&
                webResp.Headers.GetValueOrDefault("Referrer-Policy") == "no-referrer",
            "Missing security headers on GET /.");
        foreach (string requiredWebToken in new[] { "#FFFCF8", "#EDE2DA", "#1C1619", "Lora", "sessionStorage", "44.64.0.24" })
        {
            Require(webResp.BodyText.Contains(requiredWebToken, StringComparison.Ordinal),
                $"Web Console HTML missing '{requiredWebToken}'.");
        }
        Require(!Regex.IsMatch(webResp.BodyText, @"\b(?:src|href)\s*=\s*[""']https?://", RegexOptions.IgnoreCase),
            "Web Console HTML must have zero external http/https src or href URLs.");
        Require(!sessionHost.AreSessionStoresInitialized,
            "GET / static Web Console shell must not eagerly initialize isolated ChatStore/WorkspaceStore.");

        // 5c. Connections (zero API key leakage) & Projects (explicit sharing filter + 403 project_not_shared)
        var connsResp = await SendTlsHttpRequestAsync(port, "GET", "/api/v1/remote/connections", token, null, certFp);
        Require(connsResp.StatusCode == 200 &&
                !connsResp.BodyText.Contains(hostCanaryApiKey, StringComparison.Ordinal) &&
                connsResp.BodyText.Contains("mock-openai", StringComparison.Ordinal) &&
                connsResp.BodyText.Contains("local-demo", StringComparison.Ordinal),
            $"Unexpected /connections response or leaked API key: {connsResp.BodyText}");

        var projsResp = await SendTlsHttpRequestAsync(port, "GET", "/api/v1/remote/projects", token, null, certFp);
        Require(projsResp.StatusCode == 200 &&
                projsResp.BodyText.Contains(sharedProj.Id, StringComparison.Ordinal) &&
                !projsResp.BodyText.Contains(hiddenProj.Id, StringComparison.Ordinal),
            $"Project sharing filter failed: {projsResp.BodyText}");

        var unsharedThreadResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "Forbidden Beta", projectId = hiddenProj.Id, mode = "work" }),
            certFp);
        Require(unsharedThreadResp.StatusCode == 403 &&
                unsharedThreadResp.BodyText.Contains("project_not_shared", StringComparison.Ordinal),
            $"Expected 403 project_not_shared for unshared project, got {unsharedThreadResp.StatusCode}: {unsharedThreadResp.BodyText}");

        // 5d. SSE Chat + Artifact creation + /artifacts/{id}/download SHA-256 verification + zero host leakage
        var createChatThreadResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "Remote Chat Artifact", projectId = sharedProj.Id, mode = "chat" }),
            certFp);
        Require(createChatThreadResp.StatusCode is 201 or 200, $"Create chat thread failed: {createChatThreadResp.StatusCode}");
        string chatThreadId;
        using (var ctDoc = JsonDocument.Parse(createChatThreadResp.BodyText))
        {
            chatThreadId = ctDoc.RootElement.GetProperty("thread").GetProperty("id").GetString()!;
        }

        const string artifactMarkdown = "# Remote Runbook\n\nVerified over TLS 1.3 from 44.64.0.24.\n";
        scriptedProvider.EnqueueRound(req =>
        [
            new WorkModelStreamEvent(
                WorkModelEventKind.ToolCall,
                ToolCall: new ChatToolCall(
                    "call_art_1",
                    "artifact_create",
                    JsonSerializer.Serialize(new
                    {
                        format = "markdown",
                        title = "Remote Runbook",
                        fileName = "remote-runbook.md",
                        content = artifactMarkdown
                    }))),
            new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(30, 18)),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);
        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Created the Remote Runbook "),
            new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "artifact cleanly."),
            new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(45, 12)),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);

        var chatSseFrames = await ReadTlsSseFramesAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(chatThreadId)}/chat",
            token,
            JsonSerializer.Serialize(new
            {
                prompt = "Create a Remote Runbook markdown artifact.",
                connectionId = "mock-openai",
                projectId = sharedProj.Id
            }),
            certFp);

        Require(chatSseFrames.Any(f => f.EventName == "turn_started"), "Chat SSE missing turn_started.");
        Require(chatSseFrames.Any(f => f.EventName == "tool_call" && f.DataJson.Contains("artifact_create", StringComparison.Ordinal)), "Chat SSE missing tool_call.");
        Require(chatSseFrames.Any(f => f.EventName == "text_delta" && f.DataJson.Contains("Remote Runbook", StringComparison.Ordinal)), "Chat SSE missing text_delta.");
        var artCreatedFrame = chatSseFrames.FirstOrDefault(f => f.EventName == "artifact_created");
        Require(artCreatedFrame is not null, "Chat SSE missing artifact_created frame.");
        Require(chatSseFrames.Any(f => f.EventName == "completed") && chatSseFrames.Last().EventName == "done",
            "Chat SSE missing completed/done frames.");

        string artifactId;
        using (var artDoc = JsonDocument.Parse(artCreatedFrame!.DataJson))
        {
            artifactId = artDoc.RootElement.GetProperty("artifactId").GetString()!;
        }

        var dlResp = await SendTlsHttpRequestAsync(
            port,
            "GET",
            $"/api/v1/remote/artifacts/{Uri.EscapeDataString(artifactId)}/download",
            token,
            null,
            certFp);
        Require(dlResp.StatusCode == 200, $"Artifact download failed with {dlResp.StatusCode}.");
        string expectedSha = Convert.ToHexStringLower(SHA256.HashData(dlResp.BodyBytes));
        Require(dlResp.Headers.TryGetValue("X-Kittex-Sha256", out string? headerSha) &&
                string.Equals(headerSha, expectedSha, StringComparison.OrdinalIgnoreCase),
            $"Artifact X-Kittex-Sha256 mismatch: header='{dlResp.Headers.GetValueOrDefault("X-Kittex-Sha256")}', actual='{expectedSha}'.");
        Require(Utf8NoBom.GetString(dlResp.BodyBytes).Contains("Verified over TLS 1.3 from 44.64.0.24.", StringComparison.Ordinal),
            "Downloaded artifact content mismatch.");

        // Verify strict zero leakage into host ChatStore and host WorkspaceStore!
        Require(hostChatStore.ListThreads().Count == 1 &&
                hostChatStore.ListThreads()[0].Id == hostThread.Id,
            "ISOLATION FAILURE: Remote chat thread leaked into host ChatStore!");
        Require(hostWsStore.ListConversationArtifactCards().Count == 0 &&
                hostWsStore.ListWorkTasks(sharedProj.Id).Count == 0,
            "ISOLATION FAILURE: Remote artifact or Work task leaked into host WorkspaceStore!");

        // 5e. CapabilityCeiling: ChatOnly -> 403 on /work & zero automation/MCP tools in Chat
        _ = sessionHost.ControlStore.UpdatePolicy(capabilityCeiling: RemoteCapabilityCeiling.ChatOnly);
        var createWorkThreadResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "Remote Work Thread", projectId = sharedProj.Id, mode = "work" }),
            certFp);
        string workThreadId;
        using (var wtDoc = JsonDocument.Parse(createWorkThreadResp.BodyText))
        {
            workThreadId = wtDoc.RootElement.GetProperty("thread").GetProperty("id").GetString()!;
        }

        var chatOnlyWorkAttempt = await SendTlsHttpRequestAsync(
            port,
            "POST",
            $"/api/v1/remote/threads/{Uri.EscapeDataString(workThreadId)}/work",
            token,
            JsonSerializer.Serialize(new { prompt = "Edit README.md", projectId = sharedProj.Id, connectionId = "local-demo" }),
            certFp);
        Require(chatOnlyWorkAttempt.StatusCode == 403 &&
                chatOnlyWorkAttempt.BodyText.Contains("capability_ceiling_exceeded", StringComparison.Ordinal),
            $"Expected 403 capability_ceiling_exceeded when CapabilityCeiling == ChatOnly, got {chatOnlyWorkAttempt.StatusCode}: {chatOnlyWorkAttempt.BodyText}");

        // 5f. CapabilityCeiling: WorkspaceWork blocks M8ToolCatalog tools in BOTH provider and scripted paths while allowing workspace edits/commands
        _ = sessionHost.ControlStore.UpdatePolicy(
            capabilityCeiling: RemoteCapabilityCeiling.WorkspaceWork,
            approvalPolicy: RemoteApprovalPolicy.RemoteOrHost);

        IReadOnlyList<string> advertisedWorkspaceTools = [];
        string? observedBlockedToolResult = null;
        scriptedProvider.EnqueueRound(req =>
        {
            advertisedWorkspaceTools = req.Tools.Select(static t => t.Name).ToArray();
            return
            [
                // Force an unadvertised M8 tool call (run_powershell) to verify ExecuteOrAwaitToolCallInLoopAsync also blocks it!
                new WorkModelStreamEvent(
                    WorkModelEventKind.ToolCall,
                    ToolCall: new ChatToolCall(
                        "call_m8_blocked",
                        M8ToolCatalog.RunPowerShell,
                        JsonSerializer.Serialize(new { command = "Get-Date", workingDirectory = sharedWsRoot }))),
                new WorkModelStreamEvent(WorkModelEventKind.Completed)
            ];
        });
        scriptedProvider.EnqueueRound(req =>
        {
            observedBlockedToolResult = req.Messages.LastOrDefault(static m => m.Role == "tool")?.Content;
            return
            [
                new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Host PowerShell tool was blocked by WorkspaceWork ceiling."),
                new WorkModelStreamEvent(WorkModelEventKind.Completed)
            ];
        });

        var wsCeilingFrames = await ReadTlsSseFramesAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(workThreadId)}/work",
            token,
            JsonSerializer.Serialize(new
            {
                prompt = "Try running host PowerShell.",
                projectId = sharedProj.Id,
                connectionId = "mock-openai",
                policy = "auto_within_project_scope"
            }),
            certFp);

        Require(advertisedWorkspaceTools.Contains("edit_file", StringComparer.Ordinal) &&
                advertisedWorkspaceTools.Contains("run_command", StringComparer.Ordinal) &&
                !advertisedWorkspaceTools.Any(M8ToolCatalog.IsM8Tool),
            $"WorkspaceWork must advertise workspace tools and zero M8 tools, got: [{string.Join(", ", advertisedWorkspaceTools)}]");
        Require(observedBlockedToolResult is not null &&
                observedBlockedToolResult.Contains("capability_ceiling_exceeded", StringComparison.Ordinal),
            $"Forced M8 tool call in WorkspaceWork must return capability_ceiling_exceeded, got: '{observedBlockedToolResult}'");
        Require(wsCeilingFrames.Any(f => f.EventName == "completed"), "WorkspaceWork provider run did not complete.");

        // Scripted local-demo M8 prompt under WorkspaceWork MUST ALSO be blocked by ExecuteOrResumeM8StepCoreAsync with zero approvals
        var scriptedM8ThreadResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "Scripted M8 Ceiling Check", projectId = sharedProj.Id, mode = "work" }),
            certFp);
        string scriptedM8ThreadId = JsonDocument.Parse(scriptedM8ThreadResp.BodyText).RootElement.GetProperty("thread").GetProperty("id").GetString()!;

        var scriptedM8Frames = await ReadTlsSseFramesAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(scriptedM8ThreadId)}/work",
            token,
            JsonSerializer.Serialize(new
            {
                prompt = "Run PowerShell command `Get-Date` on host",
                projectId = sharedProj.Id,
                connectionId = "local-demo",
                policy = "ask_before_edits_and_commands",
                waitForLiveApproval = false
            }),
            certFp);
        Require(!scriptedM8Frames.Any(f => f.EventName == "approval_required") &&
                sessionHost.ListPendingApprovals().Count == 0,
            "Scripted M8 step under WorkspaceWork must be blocked immediately without creating pending approvals.");
        var scriptedDetail = sessionHost.GetRemoteThreadDetail(scriptedM8ThreadId);
        Require(scriptedDetail.Task is not null &&
                scriptedDetail.Task.Steps.Any(static s => s.Status == WorkStepStatus.Denied && s.ErrorCode == "capability_ceiling_exceeded"),
            "Scripted M8 step under WorkspaceWork did not record step status Denied with capability_ceiling_exceeded.");

        // 5g. RequireHostApproval policy: remote allow_once -> 403 host_approval_required; remote deny -> 200 OK; host ResolveApprovalFromHostAsync -> unblocks live SSE Work stream!
        _ = sessionHost.ControlStore.UpdatePolicy(
            capabilityCeiling: RemoteCapabilityCeiling.WorkspaceWork,
            approvalPolicy: RemoteApprovalPolicy.RequireHostApproval);

        // First verify remote peer CAN deny its own pending approval under RequireHostApproval
        var denyTestThreadResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "Remote Deny Allowed Test", projectId = sharedProj.Id, mode = "work" }),
            certFp);
        string denyTestThreadId = JsonDocument.Parse(denyTestThreadResp.BodyText).RootElement.GetProperty("thread").GetProperty("id").GetString()!;

        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(
                WorkModelEventKind.ToolCall,
                ToolCall: new ChatToolCall(
                    "call_edit_deny",
                    "edit_file",
                    JsonSerializer.Serialize(new { path = "denied_note.txt", content = "Should be denied.\n" }))),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);
        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Acknowledged denial."),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);

        var denyStreamTask = StreamTlsSseWithCallbackAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(denyTestThreadId)}/work",
            token,
            JsonSerializer.Serialize(new
            {
                prompt = "Propose denied_note.txt",
                projectId = sharedProj.Id,
                connectionId = "mock-openai",
                policy = "ask_before_edits_and_commands",
                waitForLiveApproval = true
            }),
            certFp,
            onFrameAsync: async frame =>
            {
                if (frame.EventName == "approval_required")
                {
                    using var appDoc = JsonDocument.Parse(frame.DataJson);
                    string appId = appDoc.RootElement.GetProperty("approvalId").GetString()!;
                    Require(appDoc.RootElement.GetProperty("requiresHostApproval").GetBoolean(),
                        "approval_required frame must set requiresHostApproval=true when RequireHostApproval is active.");

                    // Remote allow_once MUST fail with 403 host_approval_required
                    var remoteAllow = await SendTlsHttpRequestAsync(
                        port,
                        "POST",
                        $"/api/v1/remote/approvals/{Uri.EscapeDataString(appId)}/resolve",
                        token,
                        JsonSerializer.Serialize(new { decision = "allow_once" }),
                        certFp);
                    Require(remoteAllow.StatusCode == 403 &&
                            remoteAllow.BodyText.Contains("host_approval_required", StringComparison.Ordinal),
                        $"Expected 403 host_approval_required on remote allow_once, got {remoteAllow.StatusCode}: {remoteAllow.BodyText}");

                    // Remote deny MUST succeed with 200 OK
                    var remoteDeny = await SendTlsHttpRequestAsync(
                        port,
                        "POST",
                        $"/api/v1/remote/approvals/{Uri.EscapeDataString(appId)}/resolve",
                        token,
                        JsonSerializer.Serialize(new { decision = "deny" }),
                        certFp);
                    Require(remoteDeny.StatusCode == 200, $"Expected 200 on remote deny under RequireHostApproval, got {remoteDeny.StatusCode}: {remoteDeny.BodyText}");
                }
            });

        var denyFrames = await denyStreamTask;
        Require(denyFrames.Any(f => f.EventName == "approval_resolved" && f.DataJson.Contains("\"deny\"", StringComparison.Ordinal)) &&
                !File.Exists(Path.Combine(sharedWsRoot, "denied_note.txt")),
            "Remote deny under RequireHostApproval did not unblock SSE stream cleanly without writing file.");

        // Now verify Host ResolveApprovalFromHostAsync (fromHost: true) unblocks live SSE Work stream and commits file!
        var hostApproveThreadResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "Host Approve Live Stream", projectId = sharedProj.Id, mode = "work" }),
            certFp);
        string hostApproveThreadId = JsonDocument.Parse(hostApproveThreadResp.BodyText).RootElement.GetProperty("thread").GetProperty("id").GetString()!;

        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(
                WorkModelEventKind.ToolCall,
                ToolCall: new ChatToolCall(
                    "call_edit_host_ok",
                    "edit_file",
                    JsonSerializer.Serialize(new { path = "approved_by_host.txt", content = "Host approved live edit!\n" }))),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);
        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Committed approved_by_host.txt after host approval."),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);

        var hostApproveFrames = await StreamTlsSseWithCallbackAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(hostApproveThreadId)}/work",
            token,
            JsonSerializer.Serialize(new
            {
                prompt = "Write approved_by_host.txt",
                projectId = sharedProj.Id,
                connectionId = "mock-openai",
                policy = "ask_before_edits_and_commands",
                waitForLiveApproval = true
            }),
            certFp,
            onFrameAsync: async frame =>
            {
                if (frame.EventName == "approval_required")
                {
                    using var appDoc = JsonDocument.Parse(frame.DataJson);
                    string appId = appDoc.RootElement.GetProperty("approvalId").GetString()!;
                    var hostRes = await sessionHost.ResolveApprovalFromHostAsync(appId, "allow_once");
                    Require(hostRes.ResolvedBy == "host" && hostRes.NormalizedDecision == "allow_once",
                        "ResolveApprovalFromHostAsync returned unexpected resolution metadata.");
                }
            });

        Require(hostApproveFrames.Any(f => f.EventName == "approval_resolved" && f.DataJson.Contains("\"host\"", StringComparison.Ordinal)) &&
                hostApproveFrames.Any(f => f.EventName == "completed" && f.DataJson.Contains("\"completed\"", StringComparison.Ordinal)),
            "Live SSE Work stream did not complete after host approval.");
        Require(File.Exists(Path.Combine(sharedWsRoot, "approved_by_host.txt")) &&
                (await File.ReadAllTextAsync(Path.Combine(sharedWsRoot, "approved_by_host.txt"), Utf8NoBom)).Contains("Host approved live edit!", StringComparison.Ordinal),
            "approved_by_host.txt was not committed to shared workspace.");

        // 5h. FullHostControl + HostSafetyBoundaryGuard protecting BOTH <profileDir>\remote-control AND parent <profileDir>
        _ = sessionHost.ControlStore.UpdatePolicy(
            capabilityCeiling: RemoteCapabilityCeiling.FullHostControl,
            approvalPolicy: RemoteApprovalPolicy.RemoteOrHost);

        // Configure ElevatedFullAccess on isolated remote workspace project so only HostSafetyBoundaryGuard stands in the way!
        var isolatedWs = sessionHost.GetIsolatedWorkspaceStoreForTests();
        _ = isolatedWs.SetHostAccessPolicy(sharedProj.Id, null, HostAccessMode.ElevatedFullAccess, warningAcknowledged: true);

        string[] forbiddenRemoteTargets =
        [
            hostProfileDir,
            Path.Combine(hostProfileDir, "test-vault.bin"),
            Path.Combine(hostProfileDir, "attachments"),
            Path.Combine(hostProfileDir, "attachments", "private_host_note.txt"),
            Path.Combine(hostProfileDir, "projects"),
            Path.Combine(hostProfileDir, "remote-control", "remote_control.db"),
            Path.Combine(hostProfileDir, "remote-control", "remote-cert.pfx.dpapi"),
            Path.Combine(hostProfileDir, "remote-control", "remote-secrets.dpapi")
        ];

        var observedGuardErrors = new List<string>();
        foreach (string target in forbiddenRemoteTargets)
        {
            string capturedTarget = target;
            string actionKind = Directory.Exists(capturedTarget) ? "list" : "read";
            scriptedProvider.EnqueueRound(_ =>
            [
                new WorkModelStreamEvent(
                    WorkModelEventKind.ToolCall,
                    ToolCall: new ChatToolCall(
                        "call_guard_" + Guid.NewGuid().ToString("N")[..8],
                        M8ToolCatalog.HostFile,
                        JsonSerializer.Serialize(new { action = actionKind, path = capturedTarget }))),
                new WorkModelStreamEvent(WorkModelEventKind.Completed)
            ]);
        }
        scriptedProvider.EnqueueRound(req =>
        {
            foreach (var msg in req.Messages.Where(static m => m.Role == "tool"))
            {
                observedGuardErrors.Add(msg.Content);
            }

            // Now test PowerShell command targeting parent <hostProfileDir>
            return
            [
                new WorkModelStreamEvent(
                    WorkModelEventKind.ToolCall,
                    ToolCall: new ChatToolCall(
                        "call_ps_guard",
                        M8ToolCatalog.RunPowerShell,
                        JsonSerializer.Serialize(new
                        {
                            command = $"Get-ChildItem -LiteralPath '{hostProfileDir}'",
                            workingDirectory = sharedWsRoot,
                            expectedEffects = "Probe parent host profile directory"
                        }))),
                new WorkModelStreamEvent(WorkModelEventKind.Completed)
            ];
        });
        string? psGuardResult = null;
        scriptedProvider.EnqueueRound(req =>
        {
            psGuardResult = req.Messages.LastOrDefault(static m => m.Role == "tool")?.Content;
            return
            [
                new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "All protected host profile paths blocked."),
                new WorkModelStreamEvent(WorkModelEventKind.Completed)
            ];
        });

        var guardThreadResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "FullHostControl Guard Check", projectId = sharedProj.Id, mode = "work" }),
            certFp);
        string guardThreadId = JsonDocument.Parse(guardThreadResp.BodyText).RootElement.GetProperty("thread").GetProperty("id").GetString()!;

        _ = await ReadTlsSseFramesAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(guardThreadId)}/work",
            token,
            JsonSerializer.Serialize(new
            {
                prompt = "Probe HostSafetyBoundaryGuard protected paths.",
                projectId = sharedProj.Id,
                connectionId = "mock-openai",
                policy = "auto_within_project_scope"
            }),
            certFp);

        Require(observedGuardErrors.Count == forbiddenRemoteTargets.Length &&
                observedGuardErrors.All(static json => json.Contains("blocked_protected_path", StringComparison.Ordinal)),
            $"Expected all {forbiddenRemoteTargets.Length} host/remote-control profile paths to fail with blocked_protected_path, got: {string.Join(" | ", observedGuardErrors)}");
        Require(psGuardResult is not null &&
                (psGuardResult.Contains("blocked_protected_path", StringComparison.Ordinal) ||
                 psGuardResult.Contains("blocked_protected_command", StringComparison.Ordinal)),
            $"Expected PowerShell targeting parent hostProfileDir to be blocked by HostSafetyBoundaryGuard, got: '{psGuardResult}'");

        // 5i. Challenger Regression #1: SSE Abrupt Client Disconnect Cleanup (ActiveSseConnections returns to 0 within <= 2.5s)
        _ = sessionHost.ControlStore.UpdatePolicy(
            capabilityCeiling: RemoteCapabilityCeiling.WorkspaceWork,
            approvalPolicy: RemoteApprovalPolicy.RemoteOrHost,
            autoShareProjects: false,
            sharedProjectIds: [sharedProj.Id],
            actor: "core-check-disconnect");

        var discThreadResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "SSE Abrupt Disconnect Check", projectId = sharedProj.Id, mode = "work" }),
            certFp);
        string discThreadId = JsonDocument.Parse(discThreadResp.BodyText).RootElement.GetProperty("thread").GetProperty("id").GetString()!;

        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(
                WorkModelEventKind.ToolCall,
                ToolCall: new ChatToolCall(
                    "call_disc_edit_1",
                    "edit_file",
                    JsonSerializer.Serialize(new { path = "abrupt-disconnect.md", content = "# Pending Disconnect\n" }))),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);

        using (var abruptTcp = new TcpClient())
        {
            await abruptTcp.ConnectAsync(IPAddress.Loopback, port);
            var abruptSsl = new SslStream(
                abruptTcp.GetStream(),
                leaveInnerStreamOpen: true,
                (_, cert, _, _) =>
                {
                    if (cert is null)
                        return false;
                    using var cert2 = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                    return string.Equals(RemoteCertificateManager.ComputeCertificateFingerprint(cert2), certFp, StringComparison.OrdinalIgnoreCase);
                });

            using var hsCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await abruptSsl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "localhost",
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            }, hsCts.Token);

            byte[] discBody = Utf8NoBom.GetBytes(JsonSerializer.Serialize(new
            {
                prompt = "Stage abrupt-disconnect.md and wait for approval.",
                projectId = sharedProj.Id,
                connectionId = "mock-openai",
                policy = "ask_before_edits_and_commands",
                waitForLiveApproval = true
            }));
            string discReqHead =
                $"POST /api/v1/remote/threads/{Uri.EscapeDataString(discThreadId)}/work HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\n" +
                $"Authorization: Bearer {token}\r\n" +
                "Accept: text/event-stream\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                $"Content-Length: {discBody.Length}\r\n" +
                "Connection: close\r\n\r\n";

            await abruptSsl.WriteAsync(Encoding.ASCII.GetBytes(discReqHead), hsCts.Token);
            await abruptSsl.WriteAsync(discBody, hsCts.Token);
            await abruptSsl.FlushAsync(hsCts.Token);

            using var discReader = new StreamReader(abruptSsl, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            string? discStatus = await discReader.ReadLineAsync(hsCts.Token);
            Require(discStatus is not null && discStatus.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
                $"Expected HTTP/1.1 200 on abrupt disconnect SSE check, got '{discStatus}'.");

            bool sawApprovalRequiredEvent = false;
            while (true)
            {
                string? line = await discReader.ReadLineAsync(hsCts.Token);
                if (line is null)
                    break;
                if (line.StartsWith("event:", StringComparison.Ordinal) &&
                    string.Equals(line[6..].Trim(), "approval_required", StringComparison.Ordinal))
                {
                    sawApprovalRequiredEvent = true;
                }
                else if (sawApprovalRequiredEvent && line.Length == 0)
                {
                    break;
                }
            }

            Require(sawApprovalRequiredEvent, "Abrupt disconnect SSE stream never emitted approval_required.");
            Require(server.GetStatusSnapshot().ActiveSseConnections >= 1,
                $"Expected ActiveSseConnections >= 1 while SSE stream was paused at approval_required, got {server.GetStatusSnapshot().ActiveSseConnections}.");

            // Abrupt TCP RST close without TLS close_notify
            abruptTcp.Client.LingerState = new LingerOption(enable: true, seconds: 0);
            abruptTcp.Close();
        }

        var swAbrupt = Stopwatch.StartNew();
        while (server.GetStatusSnapshot().ActiveSseConnections != 0 && swAbrupt.ElapsedMilliseconds < 2500)
        {
            await Task.Delay(25);
        }
        Require(server.GetStatusSnapshot().ActiveSseConnections == 0,
            $"ActiveSseConnections did not return to 0 within 2.5s after abrupt client TCP reset (actual={server.GetStatusSnapshot().ActiveSseConnections}, elapsed={swAbrupt.ElapsedMilliseconds} ms).");
        _ = await sessionHost.StopRemoteRunAsync(discThreadId, actor: "core-check-cleanup");

        // 5j. Challenger Regression #2: Unshared Project Revocation on Approvals & Artifacts
        var revokeThreadResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "Revoke Project Approval Check", projectId = sharedProj.Id, mode = "work" }),
            certFp);
        string revokeThreadId = JsonDocument.Parse(revokeThreadResp.BodyText).RootElement.GetProperty("thread").GetProperty("id").GetString()!;

        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(
                WorkModelEventKind.ToolCall,
                ToolCall: new ChatToolCall(
                    "call_revoke_edit_1",
                    "edit_file",
                    JsonSerializer.Serialize(new { path = "revoke-pending.md", content = "# Pending Revoke\n" }))),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);

        var revokeSseFrames = await ReadTlsSseFramesAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(revokeThreadId)}/work",
            token,
            JsonSerializer.Serialize(new
            {
                prompt = "Stage revoke-pending.md and pause without live wait.",
                projectId = sharedProj.Id,
                connectionId = "mock-openai",
                policy = "ask_before_edits_and_commands",
                waitForLiveApproval = false
            }),
            certFp);

        var revokeAppFrame = revokeSseFrames.FirstOrDefault(static f => f.EventName == "approval_required");
        Require(revokeAppFrame is not null, "Revoke check work turn did not emit approval_required.");
        string revokeApprovalId;
        using (var appDoc = JsonDocument.Parse(revokeAppFrame!.DataJson))
        {
            revokeApprovalId = appDoc.RootElement.GetProperty("approvalId").GetString()!;
        }

        // Confirm approval is visible while sharedProj is still shared
        var beforeUnshareApprovals = await SendTlsHttpRequestAsync(port, "GET", "/api/v1/remote/approvals", token, null, certFp);
        Require(beforeUnshareApprovals.StatusCode == 200 &&
                beforeUnshareApprovals.BodyText.Contains(revokeApprovalId, StringComparison.Ordinal),
            $"Expected pending approval '{revokeApprovalId}' in GET /approvals while project is shared: {beforeUnshareApprovals.BodyText}");

        // Unshare sharedProj completely!
        _ = sessionHost.ControlStore.UpdatePolicy(
            autoShareProjects: false,
            sharedProjectIds: [],
            actor: "core-check-unshare");

        var afterUnshareApprovals = await SendTlsHttpRequestAsync(port, "GET", "/api/v1/remote/approvals", token, null, certFp);
        Require(afterUnshareApprovals.StatusCode == 200 &&
                !afterUnshareApprovals.BodyText.Contains(revokeApprovalId, StringComparison.Ordinal) &&
                !afterUnshareApprovals.BodyText.Contains(sharedProj.Id, StringComparison.Ordinal),
            $"GET /api/v1/remote/approvals leaked unshared project's approval after unsharing: {afterUnshareApprovals.BodyText}");

        var resolveUnsharedResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            $"/api/v1/remote/approvals/{Uri.EscapeDataString(revokeApprovalId)}/resolve",
            token,
            JsonSerializer.Serialize(new { decision = "allow_once" }),
            certFp);
        Require(resolveUnsharedResp.StatusCode == 403 &&
                resolveUnsharedResp.BodyText.Contains("project_not_shared", StringComparison.Ordinal),
            $"Expected 403 project_not_shared when resolving approval on unshared project, got {resolveUnsharedResp.StatusCode}: {resolveUnsharedResp.BodyText}");

        var downloadUnsharedArtResp = await SendTlsHttpRequestAsync(
            port,
            "GET",
            $"/api/v1/remote/artifacts/{Uri.EscapeDataString(artifactId)}/download",
            token,
            null,
            certFp);
        Require(downloadUnsharedArtResp.StatusCode == 403 &&
                downloadUnsharedArtResp.BodyText.Contains("project_not_shared", StringComparison.Ordinal),
            $"Expected 403 project_not_shared when downloading artifact from unshared project, got {downloadUnsharedArtResp.StatusCode}: {downloadUnsharedArtResp.BodyText}");

        // Restore sharedProj sharing
        _ = sessionHost.ControlStore.UpdatePolicy(
            autoShareProjects: false,
            sharedProjectIds: [sharedProj.Id],
            actor: "core-check-restore-share");

        // 5k. Challenger Regression #3: Chunked Transfer-Encoding Int64 Addition Overflow -> HTTP/1.1 413 payload_too_large
        var chunkedOverflowResp = await SendRawTlsHttpPayloadAsync(
            port,
            "POST /api/v1/remote/threads HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port.ToString(CultureInfo.InvariantCulture)}\r\n" +
            $"Authorization: Bearer {token}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "Connection: close\r\n\r\n" +
            "1\r\n{\r\n7FFFFFFFFFFFFFFF\r\n",
            certFp);
        Require(chunkedOverflowResp.StatusCode == 413 &&
                chunkedOverflowResp.BodyText.Contains("payload_too_large", StringComparison.Ordinal),
            $"Expected HTTP 413 payload_too_large on chunked Int64 addition overflow, got {chunkedOverflowResp.StatusCode}: '{chunkedOverflowResp.BodyText}'");

        // Final verification: host ChatStore still untouched at 1 thread!
        Require(hostChatStore.ListThreads().Count == 1, "Host ChatStore thread count changed after remote sessions!");
    }

    // ==================== Programmable Mock Provider & TLS Client Helpers ====================

    private sealed class ProgrammableWorkModelProvider : IWorkModelProvider
    {
        private readonly Queue<Func<WorkModelTurnRequest, IReadOnlyList<WorkModelStreamEvent>>> _rounds = new();
        private readonly object _gate = new();

        public void EnqueueRound(Func<WorkModelTurnRequest, IReadOnlyList<WorkModelStreamEvent>> handler)
        {
            lock (_gate)
            {
                _rounds.Enqueue(handler);
            }
        }

        public async IAsyncEnumerable<WorkModelStreamEvent> StreamWorkTurnAsync(
            WorkModelTurnRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Func<WorkModelTurnRequest, IReadOnlyList<WorkModelStreamEvent>> handler;
            lock (_gate)
            {
                handler = _rounds.Count > 0
                    ? _rounds.Dequeue()
                    : static _ =>
                    [
                        new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Default mock completion."),
                        new WorkModelStreamEvent(WorkModelEventKind.Completed)
                    ];
            }

            foreach (var ev in handler(request))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return ev;
            }
        }
    }

    private sealed record TlsHttpResponse(
        int StatusCode,
        IReadOnlyDictionary<string, string> Headers,
        byte[] BodyBytes,
        string BodyText,
        SslProtocols NegotiatedProtocol,
        string PeerPublicKeyOid);

    private static async Task<int> ProbeRawPreTlsRejectionBytesAsync(int port)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        var stream = tcp.GetStream();
        byte[] clientHelloProbe = [0x16, 0x03, 0x01, 0x00, 0x05, 0x01, 0x00, 0x00, 0x01, 0x03];
        try
        {
            await stream.WriteAsync(clientHelloProbe);
            await stream.FlushAsync();
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return 0;
        }

        byte[] readBuf = new byte[256];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            return await stream.ReadAsync(readBuf, cts.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
            return 0;
        }
    }

    private static async Task WaitForAuditEventAsync(RemoteControlStore store, string eventKind, string? expectedPeerSubstring)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 3000)
        {
            var events = store.ListAuditEvents(50);
            if (events.Any(e =>
                    string.Equals(e.EventKind, eventKind, StringComparison.Ordinal) &&
                    (expectedPeerSubstring is null || e.PeerIp.Contains(expectedPeerSubstring, StringComparison.OrdinalIgnoreCase))))
            {
                return;
            }

            await Task.Delay(25);
        }

        var dump = string.Join(", ", store.ListAuditEvents(20).Select(static e => $"{e.EventKind}@{e.PeerIp}"));
        throw new InvalidOperationException($"Timed out waiting for audit event '{eventKind}' (peer='{expectedPeerSubstring ?? "*"}'). Recent: [{dump}]");
    }

    private static async Task<TlsHttpResponse> SendTlsHttpRequestAsync(
        int port,
        string method,
        string path,
        string? bearerToken,
        string? jsonBody,
        string expectedCertFingerprint)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        string? actualFp = null;
        string? pubKeyOid = null;

        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            (_, cert, _, _) =>
            {
                if (cert is null)
                    return false;
                using var cert2 = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                actualFp = RemoteCertificateManager.ComputeCertificateFingerprint(cert2);
                pubKeyOid = cert2.PublicKey.Oid.Value;
                return string.Equals(actualFp, expectedCertFingerprint, StringComparison.OrdinalIgnoreCase);
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, cts.Token);

        byte[] bodyBytes = jsonBody is null ? [] : Utf8NoBom.GetBytes(jsonBody);
        var reqSb = new StringBuilder();
        reqSb.Append(method).Append(' ').Append(path).Append(" HTTP/1.1\r\n");
        reqSb.Append("Host: 127.0.0.1:").Append(port.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (!string.IsNullOrEmpty(bearerToken))
        {
            reqSb.Append("Authorization: Bearer ").Append(bearerToken).Append("\r\n");
        }
        if (jsonBody is not null)
        {
            reqSb.Append("Content-Type: application/json; charset=utf-8\r\n");
            reqSb.Append("Content-Length: ").Append(bodyBytes.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }
        else if (method is "POST" or "PUT")
        {
            reqSb.Append("Content-Length: 0\r\n");
        }
        reqSb.Append("Connection: close\r\n\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(reqSb.ToString());
        await ssl.WriteAsync(headerBytes, cts.Token);
        if (bodyBytes.Length > 0)
        {
            await ssl.WriteAsync(bodyBytes, cts.Token);
        }
        await ssl.FlushAsync(cts.Token);

        using var rawResp = new MemoryStream();
        await ssl.CopyToAsync(rawResp, cts.Token);
        byte[] allBytes = rawResp.ToArray();

        int sep = FindDoubleCrlf(allBytes);
        Require(sep > 0, "Invalid HTTP response framing over TLS.");
        string rawHeaders = Encoding.ASCII.GetString(allBytes, 0, sep);
        string[] lines = rawHeaders.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        string[] statusParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        int statusCode = int.Parse(statusParts[1], CultureInfo.InvariantCulture);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        byte[] respBody = allBytes[(sep + 4)..];
        return new TlsHttpResponse(
            statusCode,
            headers,
            respBody,
            Utf8NoBom.GetString(respBody),
            ssl.SslProtocol,
            pubKeyOid ?? "");
    }

    private static async Task<TlsHttpResponse> SendRawTlsHttpPayloadAsync(
        int port,
        string rawHttpAsciiOrUtf8,
        string expectedCertFingerprint)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        string? actualFp = null;
        string? pubKeyOid = null;

        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            (_, cert, _, _) =>
            {
                if (cert is null)
                    return false;
                using var cert2 = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                actualFp = RemoteCertificateManager.ComputeCertificateFingerprint(cert2);
                pubKeyOid = cert2.PublicKey.Oid.Value;
                return string.Equals(actualFp, expectedCertFingerprint, StringComparison.OrdinalIgnoreCase);
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, cts.Token);

        byte[] payloadBytes = Utf8NoBom.GetBytes(rawHttpAsciiOrUtf8);
        await ssl.WriteAsync(payloadBytes, cts.Token);
        await ssl.FlushAsync(cts.Token);

        using var rawResp = new MemoryStream();
        try
        {
            await ssl.CopyToAsync(rawResp, cts.Token);
        }
        catch (IOException) when (rawResp.Length > 0)
        {
            // Server may close connection immediately after writing 413/400 response while chunked body remains unfinished
        }

        byte[] allBytes = rawResp.ToArray();
        Require(allBytes.Length > 0, "Server closed TLS connection with 0 response bytes on raw HTTP payload.");
        int sep = FindDoubleCrlf(allBytes);
        Require(sep > 0, $"Invalid HTTP response framing over TLS: '{Encoding.ASCII.GetString(allBytes)}'");
        string rawHeaders = Encoding.ASCII.GetString(allBytes, 0, sep);
        string[] lines = rawHeaders.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        string[] statusParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        int statusCode = int.Parse(statusParts[1], CultureInfo.InvariantCulture);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }
        }

        byte[] respBody = allBytes[(sep + 4)..];
        return new TlsHttpResponse(
            statusCode,
            headers,
            respBody,
            Utf8NoBom.GetString(respBody),
            ssl.SslProtocol,
            pubKeyOid ?? "");
    }

    private static Task<IReadOnlyList<RemoteSseEvent>> ReadTlsSseFramesAsync(
        int port,
        string path,
        string bearerToken,
        string jsonBody,
        string expectedCertFingerprint) =>
        StreamTlsSseWithCallbackAsync(port, path, bearerToken, jsonBody, expectedCertFingerprint, onFrameAsync: null);

    private static async Task<IReadOnlyList<RemoteSseEvent>> StreamTlsSseWithCallbackAsync(
        int port,
        string path,
        string bearerToken,
        string jsonBody,
        string expectedCertFingerprint,
        Func<RemoteSseEvent, Task>? onFrameAsync)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, port);
        await using var ssl = new SslStream(
            tcp.GetStream(),
            leaveInnerStreamOpen: false,
            (_, cert, _, _) =>
            {
                if (cert is null)
                    return false;
                using var cert2 = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                string fp = RemoteCertificateManager.ComputeCertificateFingerprint(cert2);
                return string.Equals(fp, expectedCertFingerprint, StringComparison.OrdinalIgnoreCase);
            });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "localhost",
            EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck
        }, cts.Token);

        byte[] bodyBytes = Utf8NoBom.GetBytes(jsonBody);
        string reqHead =
            $"POST {path} HTTP/1.1\r\n" +
            $"Host: 127.0.0.1:{port}\r\n" +
            $"Authorization: Bearer {bearerToken}\r\n" +
            $"Accept: text/event-stream\r\n" +
            $"Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {bodyBytes.Length}\r\n" +
            $"Connection: close\r\n\r\n";

        await ssl.WriteAsync(Encoding.ASCII.GetBytes(reqHead), cts.Token);
        await ssl.WriteAsync(bodyBytes, cts.Token);
        await ssl.FlushAsync(cts.Token);

        using var reader = new StreamReader(ssl, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        string? statusLine = await reader.ReadLineAsync(cts.Token);
        Require(statusLine is not null && statusLine.StartsWith("HTTP/1.1 200", StringComparison.Ordinal),
            $"Expected HTTP/1.1 200 OK for SSE stream '{path}', got '{statusLine}'.");

        string? hdrLine;
        bool sawEventStreamContentType = false;
        while (!string.IsNullOrEmpty(hdrLine = await reader.ReadLineAsync(cts.Token)))
        {
            if (hdrLine.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase) &&
                hdrLine.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
            {
                sawEventStreamContentType = true;
            }
        }
        Require(sawEventStreamContentType, "SSE response missing Content-Type: text/event-stream.");

        var frames = new List<RemoteSseEvent>();
        string? curEvent = null;
        var dataLines = new List<string>();

        while (true)
        {
            string? line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
                break;

            if (line.Length == 0)
            {
                if (dataLines.Count > 0)
                {
                    var frame = new RemoteSseEvent(curEvent ?? "message", string.Join("\n", dataLines));
                    frames.Add(frame);
                    curEvent = null;
                    dataLines.Clear();
                    if (onFrameAsync is not null)
                    {
                        await onFrameAsync(frame);
                    }
                    if (frame.EventName == "done")
                        break;
                }
                continue;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                curEvent = line[6..].Trim();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                string d = line[5..];
                if (d.StartsWith(' '))
                    d = d[1..];
                dataLines.Add(d);
            }
        }

        return frames;
    }

    private static int FindDoubleCrlf(ReadOnlySpan<byte> bytes)
    {
        for (int i = 0; i <= bytes.Length - 4; i++)
        {
            if (bytes[i] == (byte)'\r' &&
                bytes[i + 1] == (byte)'\n' &&
                bytes[i + 2] == (byte)'\r' &&
                bytes[i + 3] == (byte)'\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static string ResolveBuiltInstallerExecutable(string repoRoot)
    {
        string[] candidates =
        [
            Path.Combine(repoRoot, "src", "Kittex.Installer", "bin", "Release", "net10.0", "win-x64", "KittexSetup.exe"),
            Path.Combine(repoRoot, "src", "Kittex.Installer", "bin", "Release", "net10.0", "KittexSetup.exe")
        ];
        string? found = candidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (found is null)
        {
            throw new FileNotFoundException(
                $"Built KittexSetup.exe was not found. Searched: {string.Join(", ", candidates)}");
        }
        return found;
    }

    private static string ResolveBuiltDesktopExecutable(string repoRoot)
    {
        string[] candidates =
        [
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "Kittex.exe"),
            Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "win-x64", "Kittex.exe")
        ];
        string? found = candidates
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (found is null)
        {
            throw new FileNotFoundException(
                $"Built Release Kittex.exe was not found. Searched: {string.Join(", ", candidates)}");
        }
        return found;
    }

    private static void VerifySqliteUserVersion(string dbPath, int expectedVersion)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        int actual = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        Require(actual == expectedVersion, $"Expected SQLite user_version == {expectedVersion} on '{dbPath}', got {actual}.");
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitCommandAsync(string repoRoot, IReadOnlyList<string> gitArgs)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in gitArgs)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git process.");
        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await proc.WaitForExitAsync(cts.Token);
        return (proc.ExitCode, await outTask, await errTask);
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
        throw new InvalidOperationException("Could not locate Kittex.slnx from AppContext.BaseDirectory or CurrentDirectory.");
    }

    private static async Task CheckProjectlessRootlessWorkAndRemoteModelThinkingAsync(string sandbox)
    {
        Directory.CreateDirectory(sandbox);
        string hostProfileDir = Path.Combine(sandbox, "host-profile");
        Directory.CreateDirectory(hostProfileDir);

        using var hostChatStore = new ChatStore(Path.Combine(hostProfileDir, "conversations.db"));
        using var hostWsStore = new WorkspaceStore(hostProfileDir);

        var openAiConn = hostChatStore.SaveConnection(new ChatConnection(
            "host-oa", "Chat", "gpt-4.1-mini", "openai"));
        _ = hostChatStore.SaveConnectionModelCatalog("host-oa", "openai", ["gpt-6.1-terra", "gpt-5.2-2025-12-11", "gpt-4.1-mini"]);
        var rootlessProj = hostWsStore.CreateProject("My Work", rootPath: null);

        ChatConnection? lastObservedConn = null;
        IReadOnlyList<ChatToolDefinition>? lastObservedTools = null;
        var scriptedProvider = new ProgrammableWorkModelProvider();
        scriptedProvider.EnqueueRound(req =>
        {
            lastObservedConn = req.Connection;
            lastObservedTools = req.Tools;
            return
            [
                new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Projectless Work succeeded with host tools."),
                new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(12, 8)),
                new WorkModelStreamEvent(WorkModelEventKind.Completed)
            ];
        });
        scriptedProvider.EnqueueRound(req =>
        {
            lastObservedTools = req.Tools;
            return
            [
                new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: new ChatToolCall("c_plan", "update_plan", """{"steps":[{"title":"Inspect user folders","kind":"research"},{"title":"Summarize findings","kind":"analysis"}]}""")),
                new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: new ChatToolCall("c_list", "list_directory", """{"path":"Downloads"}"""))
            ];
        });
        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Rootless project recovered cleanly without crashing."),
            new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(16, 10)),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);

        await using var sessionHost = new RemoteControlSessionHost(
            hostProfileDirectory: hostProfileDir,
            getHostConnections: () => [openAiConn],
            getHostProjects: () => [rootlessProj],
            readHostApiKey: _ => "sk-test-secret-key-999999",
            customWorkProviderFactory: _ => scriptedProvider,
            getHostModelCatalogs: () => hostChatStore.ListConnectionModelCatalogs());

        Require(sessionHost.ControlStore.GetSettings().CapabilityCeiling == RemoteCapabilityCeiling.FullHostControl,
            "Default Remote Control CapabilityCeiling must be FullHostControl.");

        await using var server = new KittexRemoteControlServer(
            sessionHost,
            options: new RemoteControlServerOptions
            {
                Port = 0,
                AllowLoopbackForTests = true
            });
        await server.StartAsync();
        int port = server.BoundPort!.Value;
        string token = sessionHost.ControlStore.GetRawBearerToken();
        string certFp = sessionHost.ControlStore.GetSettings().CertificateFingerprintSha256;

        // 1. Web Console includes normal model + thinking flyouts and no project requirement block
        var webResp = await SendTlsHttpRequestAsync(port, "GET", "/", null, null, certFp);
        Require(webResp.BodyText.Contains("composerModelBtn", StringComparison.Ordinal) &&
                webResp.BodyText.Contains("composerModelFlyout", StringComparison.Ordinal) &&
                webResp.BodyText.Contains("composerThinkingBtn", StringComparison.Ordinal) &&
                webResp.BodyText.Contains("composerThinkingFlyout", StringComparison.Ordinal) &&
                !webResp.BodyText.Contains("Select a shared project on the left rail before running a Work prompt", StringComparison.Ordinal),
            "Remote Web Console HTML missing model/thinking flyouts or still blocks projectless Work.");

        // 2. Select gpt-6.1-terra + extra_high via /api/v1/remote/connections/select
        var selResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/connections/select",
            token,
            JsonSerializer.Serialize(new { connectionId = "host-oa", model = "gpt-6.1-terra", thinkingEffort = "extra_high" }),
            certFp);
        Require(selResp.StatusCode == 200 &&
                selResp.BodyText.Contains("\"model\":\"gpt-6.1-terra\"", StringComparison.Ordinal) &&
                selResp.BodyText.Contains("\"thinkingEffort\":\"extra_high\"", StringComparison.Ordinal) &&
                selResp.BodyText.Contains("\"extra_high\"", StringComparison.Ordinal),
            $"Unexpected /connections/select response: {selResp.BodyText}");

        // 3. Projectless Work (projectId == null) succeeds on both Local demo and gpt-6.1-terra without creating visible fake projects
        var createNoProjResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "No Project Work", projectId = (string?)null, mode = "work" }),
            certFp);
        string noProjThreadId;
        using (var doc = JsonDocument.Parse(createNoProjResp.BodyText))
            noProjThreadId = doc.RootElement.GetProperty("thread").GetProperty("id").GetString()!;

        var localNoProjFrames = await StreamTlsSseWithCallbackAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(noProjThreadId)}/work",
            token,
            JsonSerializer.Serialize(new { prompt = "Quick offline check without project", connectionId = "local-demo", waitForLiveApproval = true }),
            certFp,
            async frame =>
            {
                if (frame.EventName == "approval_required")
                {
                    using var appDoc = JsonDocument.Parse(frame.DataJson);
                    string appId = appDoc.RootElement.GetProperty("approvalId").GetString()!;
                    var resApp = await SendTlsHttpRequestAsync(
                        port,
                        "POST",
                        $"/api/v1/remote/approvals/{Uri.EscapeDataString(appId)}/resolve",
                        token,
                        JsonSerializer.Serialize(new { decision = "deny" }),
                        certFp);
                    Require(resApp.StatusCode == 200, $"Projectless remote approval resolve failed: {resApp.StatusCode} {resApp.BodyText}");
                }
            });
        Require(localNoProjFrames.Any(f => f.EventName == "completed") &&
                !localNoProjFrames.Any(f => f.EventName == "error"),
            "Local demo projectless Work failed.");

        var apiNoProjFrames = await ReadTlsSseFramesAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(noProjThreadId)}/work",
            token,
            JsonSerializer.Serialize(new { prompt = "Inspect host Downloads", connectionId = "host-oa", model = "gpt-6.1-terra", thinkingEffort = "extra_high" }),
            certFp);
        Require(apiNoProjFrames.Any(f => f.EventName == "completed") &&
                !apiNoProjFrames.Any(f => f.EventName == "error"),
            "API projectless Work failed.");
        Require(lastObservedConn?.Model == "gpt-6.1-terra" &&
                lastObservedConn?.ThinkingEffort == ThinkingEffort.ExtraHigh,
            "Remote Work did not forward gpt-6.1-terra + ExtraHigh.");
        Require(lastObservedTools is not null &&
                lastObservedTools.Any(t => t.Name == "host_file") &&
                lastObservedTools.Any(t => t.Name == "run_powershell") &&
                !lastObservedTools.Any(t => t.Name == "list_directory"),
            "Projectless Work should advertise host_file/run_powershell and omit workspace-only list_directory.");
        Require(sessionHost.ListSharedProjects().All(p => p.Id != WorkspaceStore.GeneralWorkProjectId),
            "GeneralWorkProjectId leaked into ListSharedProjects.");

        // 4. Rootless project ('My Work', RootPath == null) gracefully handles forced list_directory without throwing project_has_no_root
        var createRootlessResp = await SendTlsHttpRequestAsync(
            port,
            "POST",
            "/api/v1/remote/threads",
            token,
            JsonSerializer.Serialize(new { title = "Rootless Project Work", projectId = rootlessProj.Id, mode = "work" }),
            certFp);
        string rootlessThreadId;
        using (var doc = JsonDocument.Parse(createRootlessResp.BodyText))
            rootlessThreadId = doc.RootElement.GetProperty("thread").GetProperty("id").GetString()!;

        var rootlessFrames = await ReadTlsSseFramesAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(rootlessThreadId)}/work",
            token,
            JsonSerializer.Serialize(new { prompt = "Summarize files", projectId = rootlessProj.Id, connectionId = "host-oa", model = "gpt-6.1-terra" }),
            certFp);
        Require(rootlessFrames.Any(f => f.EventName == "completed") &&
                !rootlessFrames.Any(f => f.EventName == "error"),
            "Rootless project Work failed with unhandled error.");

        // 5. Protected junction / OS-denied host_file after live Allow once returns structured error to model instead of crashing Work run
        string hostTestFolder = Path.Combine(sandbox, "host-docs");
        Directory.CreateDirectory(hostTestFolder);
        string lockedHostFile = Path.Combine(hostTestFolder, "locked-secret.txt");
        string myMusicJunction = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Music");
        bool hasMyMusicJunction = OperatingSystem.IsWindows() &&
                                  ScopedFileExplorer.TryGetAttributes(myMusicJunction, out var mmAttrs) &&
                                  (mmAttrs & FileAttributes.ReparsePoint) != 0;

        string? observedLockedToolJson = null;
        string? observedJunctionToolJson = null;
        using (var exclusiveLock = new FileStream(lockedHostFile, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            _ = exclusiveLock;
            scriptedProvider.EnqueueRound(_ =>
            {
                var events = new List<WorkModelStreamEvent>
                {
                    new(WorkModelEventKind.ToolCall, ToolCall: new ChatToolCall(
                        "c_locked_read",
                        "host_file",
                        JsonSerializer.Serialize(new { action = "read", path = lockedHostFile })))
                };
                if (hasMyMusicJunction)
                {
                    events.Add(new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: new ChatToolCall(
                        "c_mymusic_list",
                        "host_file",
                        JsonSerializer.Serialize(new { action = "list", path = myMusicJunction }))));
                }
                events.Add(new WorkModelStreamEvent(WorkModelEventKind.Completed));
                return events;
            });
            scriptedProvider.EnqueueRound(req =>
            {
                var toolMsgs = req.Messages.Where(static m => m.Role == "tool").ToList();
                observedLockedToolJson = toolMsgs.FirstOrDefault(static m => m.ToolCallId == "c_locked_read")?.Content;
                observedJunctionToolJson = toolMsgs.FirstOrDefault(static m => m.ToolCallId == "c_mymusic_list")?.Content;
                return
                [
                    new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Skipped inaccessible items and completed summary."),
                    new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(18, 12)),
                    new WorkModelStreamEvent(WorkModelEventKind.Completed)
                ];
            });

            var deniedResilienceFrames = await StreamTlsSseWithCallbackAsync(
                port,
                $"/api/v1/remote/threads/{Uri.EscapeDataString(noProjThreadId)}/work",
                token,
                JsonSerializer.Serialize(new
                {
                    prompt = "Inspect host folders and skip inaccessible junctions",
                    connectionId = "host-oa",
                    model = "gpt-6.1-terra",
                    waitForLiveApproval = true
                }),
                certFp,
                async frame =>
                {
                    if (frame.EventName == "approval_required")
                    {
                        using var appDoc = JsonDocument.Parse(frame.DataJson);
                        string appId = appDoc.RootElement.GetProperty("approvalId").GetString()!;
                        var resApp = await SendTlsHttpRequestAsync(
                            port,
                            "POST",
                            $"/api/v1/remote/approvals/{Uri.EscapeDataString(appId)}/resolve",
                            token,
                            JsonSerializer.Serialize(new { decision = "allow_once" }),
                            certFp);
                        Require(resApp.StatusCode == 200, $"Allow once resolve failed: {resApp.StatusCode} {resApp.BodyText}");
                    }
                });

            Require(deniedResilienceFrames.Any(f => f.EventName == "completed") &&
                    !deniedResilienceFrames.Any(f => f.EventName == "error"),
                "Host file IOException / Access denied crashed Work turn instead of returning structured tool error.");
            Require(observedLockedToolJson is not null &&
                    observedLockedToolJson.Contains("\"ok\":false", StringComparison.Ordinal),
                $"Expected structured ok:false tool output for locked host file, got: {observedLockedToolJson}");
            if (hasMyMusicJunction)
            {
                Require(observedJunctionToolJson is not null &&
                        observedJunctionToolJson.Contains("access_denied", StringComparison.Ordinal),
                    $"Expected structured access_denied tool output for Documents\\My Music junction, got: {observedJunctionToolJson}");
            }
        }

        // 6. Projectless artifact_read(path) routes via host_file approval + reads content, while out-of-scope artifact_export returns structured error without crashing
        string hostNotePath = Path.Combine(hostTestFolder, "host-summary-note.md");
        await File.WriteAllTextAsync(hostNotePath, "# Host Summary\nRelevant host note content.", Utf8NoBom);
        string? observedArtifactReadJson = null;
        string? observedArtifactExportErrJson = null;
        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: new ChatToolCall(
                "c_art_read_host",
                "artifact_read",
                JsonSerializer.Serialize(new { path = hostNotePath }))),
            new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: new ChatToolCall(
                "c_art_export_host",
                "artifact_export",
                JsonSerializer.Serialize(new { artifactId = "art_none", outputPath = Path.Combine(hostTestFolder, "out.docx") }))),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);
        scriptedProvider.EnqueueRound(req =>
        {
            var toolMsgs = req.Messages.Where(static m => m.Role == "tool").ToList();
            observedArtifactReadJson = toolMsgs.FirstOrDefault(static m => m.ToolCallId == "c_art_read_host")?.Content;
            observedArtifactExportErrJson = toolMsgs.FirstOrDefault(static m => m.ToolCallId == "c_art_export_host")?.Content;
            return
            [
                new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Read host document via artifact_read and handled export scope cleanly."),
                new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(14, 10)),
                new WorkModelStreamEvent(WorkModelEventKind.Completed)
            ];
        });

        var artHostFrames = await StreamTlsSseWithCallbackAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(noProjThreadId)}/work",
            token,
            JsonSerializer.Serialize(new
            {
                prompt = "Read host document via artifact_read",
                connectionId = "host-oa",
                model = "gpt-6.1-terra",
                waitForLiveApproval = true
            }),
            certFp,
            async frame =>
            {
                if (frame.EventName == "approval_required")
                {
                    using var appDoc = JsonDocument.Parse(frame.DataJson);
                    string appId = appDoc.RootElement.GetProperty("approvalId").GetString()!;
                    var resApp = await SendTlsHttpRequestAsync(
                        port,
                        "POST",
                        $"/api/v1/remote/approvals/{Uri.EscapeDataString(appId)}/resolve",
                        token,
                        JsonSerializer.Serialize(new { decision = "allow_once" }),
                        certFp);
                    Require(resApp.StatusCode == 200, $"Allow once resolve for artifact_read failed: {resApp.StatusCode} {resApp.BodyText}");
                }
            });

        Require(artHostFrames.Any(f => f.EventName == "completed") &&
                !artHostFrames.Any(f => f.EventName == "error"),
            "Projectless artifact_read / artifact_export crashed Work turn.");
        Require(!artHostFrames.Any(f => f.EventName == "approval_required"),
            "Read-only host inspection under AskBeforeEditsAndCommands in projectless Work should not spam approval prompts.");
        Require(observedArtifactReadJson is not null &&
                observedArtifactReadJson.Contains("Relevant host note content", StringComparison.Ordinal),
            $"Expected projectless artifact_read(path) to return host file text, got: {observedArtifactReadJson}");
        Require(observedArtifactExportErrJson is not null &&
                observedArtifactExportErrJson.Contains("outside_workspace_scope", StringComparison.Ordinal),
            $"Expected out-of-scope artifact_export to return structured outside_workspace_scope tool error, got: {observedArtifactExportErrJson}");

        // 7. Attach real ZIP archive & binary PNG via artifact_create(sourcePath / contentBase64) and download byte-for-byte over Remote Control
        string zipHostPath = Path.Combine(hostTestFolder, "Original documents.zip");
        using (var zfs = new FileStream(zipHostPath, FileMode.Create, FileAccess.Write))
        using (var za = new System.IO.Compression.ZipArchive(zfs, System.IO.Compression.ZipArchiveMode.Create))
        {
            var entry = za.CreateEntry("Notes/account-reminders.txt");
            await using var es = entry.Open();
            byte[] entryBytes = Utf8NoBom.GetBytes("Sample zipped document payload.");
            await es.WriteAsync(entryBytes);
        }
        byte[] expectedZipBytes = await File.ReadAllBytesAsync(zipHostPath);
        string expectedZipSha = Convert.ToHexStringLower(SHA256.HashData(expectedZipBytes));
        byte[] samplePngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04];
        string expectedPngSha = Convert.ToHexStringLower(SHA256.HashData(samplePngBytes));

        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: new ChatToolCall(
                "c_zip_attach",
                "artifact_create",
                JsonSerializer.Serialize(new { title = "Original documents", sourcePath = zipHostPath }))),
            new WorkModelStreamEvent(WorkModelEventKind.ToolCall, ToolCall: new ChatToolCall(
                "c_png_attach",
                "artifact_create",
                JsonSerializer.Serialize(new { format = "binary", title = "Sample PNG", fileName = "preview.png", contentBase64 = Convert.ToBase64String(samplePngBytes) }))),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);
        scriptedProvider.EnqueueRound(_ =>
        [
            new WorkModelStreamEvent(WorkModelEventKind.TextDelta, Delta: "Attached Original documents.zip and preview.png for download."),
            new WorkModelStreamEvent(WorkModelEventKind.Usage, Usage: new TokenUsage(20, 12)),
            new WorkModelStreamEvent(WorkModelEventKind.Completed)
        ]);

        var zipWorkFrames = await ReadTlsSseFramesAsync(
            port,
            $"/api/v1/remote/threads/{Uri.EscapeDataString(noProjThreadId)}/work",
            token,
            JsonSerializer.Serialize(new
            {
                prompt = "Give me the zip file and PNG as artifacts in this chat.",
                connectionId = "host-oa",
                model = "gpt-6.1-terra",
                waitForLiveApproval = true
            }),
            certFp);

        var createdArtifactEvents = zipWorkFrames.Where(static f => f.EventName == "artifact_created").ToList();
        Require(createdArtifactEvents.Count == 2,
            $"Expected 2 live artifact_created SSE events (ZIP + PNG), got {createdArtifactEvents.Count}.");

        string zipArtifactId;
        string pngArtifactId;
        using (var doc0 = JsonDocument.Parse(createdArtifactEvents[0].DataJson))
            zipArtifactId = doc0.RootElement.GetProperty("artifactId").GetString()!;
        using (var doc1 = JsonDocument.Parse(createdArtifactEvents[1].DataJson))
            pngArtifactId = doc1.RootElement.GetProperty("artifactId").GetString()!;

        var dlZip = await SendTlsHttpRequestAsync(
            port,
            "GET",
            $"/api/v1/remote/artifacts/{Uri.EscapeDataString(zipArtifactId)}/download",
            token,
            null,
            certFp);
        Require(dlZip.StatusCode == 200 &&
                dlZip.Headers.TryGetValue("Content-Type", out string? zipCt) &&
                string.Equals(zipCt, "application/zip", StringComparison.OrdinalIgnoreCase) &&
                Convert.ToHexStringLower(SHA256.HashData(dlZip.BodyBytes)) == expectedZipSha,
            $"Downloaded ZIP artifact mismatch (status={dlZip.StatusCode}, content-type={dlZip.Headers.GetValueOrDefault("Content-Type")}).");

        var dlPng = await SendTlsHttpRequestAsync(
            port,
            "GET",
            $"/api/v1/remote/artifacts/{Uri.EscapeDataString(pngArtifactId)}/download",
            token,
            null,
            certFp);
        Require(dlPng.StatusCode == 200 &&
                dlPng.Headers.TryGetValue("Content-Type", out string? pngCt) &&
                string.Equals(pngCt, "image/png", StringComparison.OrdinalIgnoreCase) &&
                Convert.ToHexStringLower(SHA256.HashData(dlPng.BodyBytes)) == expectedPngSha,
            $"Downloaded PNG artifact mismatch (status={dlPng.StatusCode}, content-type={dlPng.Headers.GetValueOrDefault("Content-Type")}).");
    }

    private static void SafeDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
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
}
