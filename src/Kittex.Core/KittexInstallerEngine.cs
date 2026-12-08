using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Win32;

namespace Kittex.Core;

public sealed record FirewallRuleSpec(
    string RuleName,
    string Direction,
    string Action,
    string Protocol,
    int LocalPort,
    string RemoteAddress,
    string ProgramPath,
    string Description);

public sealed record InstallerOptions(
    string InstallDirectory = @"C:\Program Files\Kittex",
    string? PayloadZipPath = null,
    string? PayloadSourceDirectory = null,
    bool AddFirewallRule = true,
    bool CreateStartMenuShortcut = true,
    bool CreateDesktopShortcut = true,
    bool LaunchAfterInstall = false,
    string? SandboxRoot = null,
    string AppVersion = "0.1.0");

public sealed record UninstallOptions(
    string InstallDirectory = @"C:\Program Files\Kittex",
    bool RemoveUserData = false,
    string? CustomUserProfileDirectory = null,
    string? SandboxRoot = null);

public sealed record InstallExecutionResult(
    bool Succeeded,
    string InstallDirectory,
    string InstalledKittexExePath,
    string InstalledUninstallerExePath,
    bool FirewallRuleRegistered,
    FirewallRuleSpec? FirewallRule,
    string? FirewallNetshArguments,
    string? StartMenuShortcutPath,
    string? DesktopShortcutPath,
    string UninstallRegistryKeyPath,
    bool LaunchedDeElevated,
    int InstalledFileCount,
    string? ErrorMessage = null);

public sealed record UninstallExecutionResult(
    bool Succeeded,
    string InstallDirectory,
    bool FirewallRuleRemoved,
    bool ShortcutsRemoved,
    bool RegistryEntryRemoved,
    bool UserDataRemoved,
    string? PreservedOrRemovedProfileDirectory,
    string? ErrorMessage = null);

// ==================== PE RT_MANIFEST Inspector ====================

public static class PeManifestInspector
{
    private const uint LOAD_LIBRARY_AS_DATAFILE = 0x00000002;
    private const uint LOAD_LIBRARY_AS_IMAGE_RESOURCE = 0x00000020;
    private const int RT_MANIFEST = 24;

    public static (string ExecutionLevel, bool UiAccess, string RawManifestXml) ReadEmbeddedExecutionLevel(string peFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peFilePath);
        string fullPath = Path.GetFullPath(peFilePath.Trim());
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"PE executable '{fullPath}' was not found.", fullPath);

        byte[]? manifestBytes = null;
        if (OperatingSystem.IsWindows())
        {
            manifestBytes = TryReadWin32ManifestResourceBytes(fullPath);
        }

        string rawXml = manifestBytes is { Length: > 0 }
            ? DecodeAndCleanManifestXml(manifestBytes)
            : ExtractManifestXmlFromPeBytesFallback(fullPath);

        var doc = XDocument.Parse(rawXml, LoadOptions.PreserveWhitespace);
        var execLevelElement = doc
            .Descendants()
            .FirstOrDefault(static e => string.Equals(e.Name.LocalName, "requestedExecutionLevel", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"PE manifest in '{fullPath}' does not contain a <requestedExecutionLevel> element.");

        string level = execLevelElement.Attributes()
            .FirstOrDefault(static a => string.Equals(a.Name.LocalName, "level", StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim()
            ?? throw new InvalidOperationException($"PE manifest in '{fullPath}' is missing requestedExecutionLevel/@level.");

        string? uiAccessAttr = execLevelElement.Attributes()
            .FirstOrDefault(static a => string.Equals(a.Name.LocalName, "uiAccess", StringComparison.OrdinalIgnoreCase))
            ?.Value?.Trim();

        bool uiAccess = bool.TryParse(uiAccessAttr, out bool parsedUiAccess) && parsedUiAccess;
        return (level, uiAccess, rawXml);
    }

    [SupportedOSPlatform("windows")]
    private static byte[]? TryReadWin32ManifestResourceBytes(string fullPath)
    {
        nint hModule = LoadLibraryExW(
            fullPath,
            nint.Zero,
            LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);

        if (hModule == nint.Zero)
            return null;

        try
        {
            foreach (int resourceId in new[] { 1, 2, 3 })
            {
                nint hResInfo = FindResourceW(hModule, (nint)resourceId, (nint)RT_MANIFEST);
                if (hResInfo == nint.Zero)
                    continue;

                uint size = SizeofResource(hModule, hResInfo);
                if (size == 0)
                    continue;

                nint hResData = LoadResource(hModule, hResInfo);
                if (hResData == nint.Zero)
                    continue;

                nint pBytes = LockResource(hResData);
                if (pBytes == nint.Zero)
                    continue;

                byte[] buffer = new byte[size];
                Marshal.Copy(pBytes, buffer, 0, (int)size);
                return buffer;
            }

            return null;
        }
        finally
        {
            _ = FreeLibrary(hModule);
        }
    }

    private static string DecodeAndCleanManifestXml(ReadOnlySpan<byte> rawBytes)
    {
        ReadOnlySpan<byte> slice = rawBytes;
        if (slice.Length >= 3 && slice[0] == 0xEF && slice[1] == 0xBB && slice[2] == 0xBF)
        {
            slice = slice[3..];
        }

        while (!slice.IsEmpty && slice[^1] == 0)
        {
            slice = slice[..^1];
        }

        string decoded = Encoding.UTF8.GetString(slice).Trim('\uFEFF', '\0', ' ', '\t', '\r', '\n');
        int startIdx = decoded.IndexOf('<');
        int endIdx = decoded.LastIndexOf('>');
        if (startIdx >= 0 && endIdx > startIdx)
        {
            decoded = decoded[startIdx..(endIdx + 1)];
        }

        return decoded;
    }

    private static string ExtractManifestXmlFromPeBytesFallback(string fullPath)
    {
        byte[] fileBytes = File.ReadAllBytes(fullPath);
        ReadOnlySpan<byte> startMarker = "<assembly"u8;
        ReadOnlySpan<byte> endMarker = "</assembly>"u8;

        int searchFrom = 0;
        while (searchFrom < fileBytes.Length)
        {
            int relStart = fileBytes.AsSpan(searchFrom).IndexOf(startMarker);
            if (relStart < 0)
                break;

            int absStart = searchFrom + relStart;
            int relEnd = fileBytes.AsSpan(absStart).IndexOf(endMarker);
            if (relEnd > 0)
            {
                int totalLen = relEnd + endMarker.Length;
                if (totalLen <= 65536)
                {
                    string candidate = DecodeAndCleanManifestXml(fileBytes.AsSpan(absStart, totalLen));
                    if (candidate.Contains("requestedExecutionLevel", StringComparison.OrdinalIgnoreCase))
                    {
                        return candidate;
                    }
                }
            }

            searchFrom = absStart + startMarker.Length;
        }

        throw new InvalidOperationException($"No embedded RT_MANIFEST XML resource was found in '{fullPath}'.");
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint LoadLibraryExW(string lpLibFileName, nint hFile, uint dwFlags);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FreeLibrary(nint hLibModule);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint FindResourceW(nint hModule, nint lpName, nint lpType);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint SizeofResource(nint hModule, nint hResInfo);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint LoadResource(nint hModule, nint hResInfo);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint LockResource(nint hResData);
}

// ==================== De-Elevated Desktop Process Launcher ====================

public static class DeElevatedProcessLauncher
{
    public static bool IsCurrentProcessElevated()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        return IsCurrentProcessElevatedWindows();
    }

    public static bool LaunchDeElevated(string executablePath, string? arguments = null, string? workingDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        string fullExe = Path.GetFullPath(executablePath.Trim());
        string effectiveWorkDir = !string.IsNullOrWhiteSpace(workingDirectory)
            ? Path.GetFullPath(workingDirectory.Trim())
            : (Path.GetDirectoryName(fullExe) ?? Environment.CurrentDirectory);

        if (OperatingSystem.IsWindows() && IsCurrentProcessElevatedWindows())
        {
            if (TryLaunchViaDesktopShellTokenWindows(fullExe, arguments, effectiveWorkDir))
            {
                return true;
            }
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fullExe,
                Arguments = arguments ?? "",
                WorkingDirectory = effectiveWorkDir,
                UseShellExecute = false
            };
            using var proc = Process.Start(psi);
            return proc is not null;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool IsCurrentProcessElevatedWindows()
    {
        const uint TOKEN_QUERY = 0x0008;
        const int TokenElevationClass = 20;

        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out nint hToken) || hToken == nint.Zero)
            return false;

        try
        {
            if (GetTokenInformation(hToken, TokenElevationClass, out uint isElevated, sizeof(uint), out _))
            {
                return isElevated != 0;
            }

            return false;
        }
        finally
        {
            _ = CloseHandle(hToken);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryLaunchViaDesktopShellTokenWindows(string fullExe, string? arguments, string workingDir)
    {
        const uint PROCESS_QUERY_INFORMATION = 0x0400;
        const uint TOKEN_DUPLICATE = 0x0002;
        const uint MAXIMUM_ALLOWED = 0x02000000;
        const int SecurityImpersonation = 2;
        const int TokenPrimary = 1;
        const uint LOGON_WITH_PROFILE = 0x00000001;

        nint shellWnd = GetShellWindow();
        if (shellWnd == nint.Zero)
            return false;

        _ = GetWindowThreadProcessId(shellWnd, out uint shellPid);
        if (shellPid == 0 || shellPid == (uint)Environment.ProcessId)
            return false;

        nint hShellProc = OpenProcess(PROCESS_QUERY_INFORMATION, bInheritHandle: false, shellPid);
        if (hShellProc == nint.Zero)
            return false;

        try
        {
            if (!OpenProcessToken(hShellProc, TOKEN_DUPLICATE, out nint hShellToken) || hShellToken == nint.Zero)
                return false;

            try
            {
                if (!DuplicateTokenEx(
                        hShellToken,
                        MAXIMUM_ALLOWED,
                        nint.Zero,
                        SecurityImpersonation,
                        TokenPrimary,
                        out nint hPrimaryToken) ||
                    hPrimaryToken == nint.Zero)
                {
                    return false;
                }

                try
                {
                    string cmdLine = string.IsNullOrWhiteSpace(arguments)
                        ? $"\"{fullExe}\""
                        : $"\"{fullExe}\" {arguments}";
                    var cmdLineSb = new StringBuilder(cmdLine);

                    var si = new STARTUPINFOW
                    {
                        cb = (uint)Marshal.SizeOf<STARTUPINFOW>()
                    };

                    if (!CreateProcessWithTokenW(
                            hPrimaryToken,
                            LOGON_WITH_PROFILE,
                            fullExe,
                            cmdLineSb,
                            0,
                            nint.Zero,
                            workingDir,
                            ref si,
                            out var pi))
                    {
                        return false;
                    }

                    if (pi.hThread != nint.Zero)
                        _ = CloseHandle(pi.hThread);
                    if (pi.hProcess != nint.Zero)
                        _ = CloseHandle(pi.hProcess);

                    return true;
                }
                finally
                {
                    _ = CloseHandle(hPrimaryToken);
                }
            }
            finally
            {
                _ = CloseHandle(hShellToken);
            }
        }
        finally
        {
            _ = CloseHandle(hShellProc);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public uint cb;
        public nint lpReserved;
        public nint lpDesktop;
        public nint lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public nint lpReserved2;
        public nint hStdInput;
        public nint hStdOutput;
        public nint hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public nint hProcess;
        public nint hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern nint GetCurrentProcess();

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetShellWindow();

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(
        nint tokenHandle,
        int tokenInformationClass,
        out uint tokenInformation,
        uint tokenInformationLength,
        out uint returnLength);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(
        nint hExistingToken,
        uint dwDesiredAccess,
        nint lpTokenAttributes,
        int impersonationLevel,
        int tokenType,
        out nint phNewToken);

    [SupportedOSPlatform("windows")]
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithTokenW(
        nint hToken,
        uint dwLogonFlags,
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        uint dwCreationFlags,
        nint lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);
}

// ==================== Windows Installer & Uninstaller Engine ====================

public sealed class KittexInstallerEngine
{
    public const string DefaultInstallDirectory = @"C:\Program Files\Kittex";
    public const string FirewallRuleName = "Kittex Remote Control (TCP-In)";
    public const int RemoteControlPort = 47831;
    public const string AuthorizedRemoteIp = "44.64.0.24";
    public const string AuthorizedRemoteCidr = "44.64.0.24/32";
    public const string UninstallRegistrySubKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Kittex";
    public const string UninstallRegistryFullKeyPath = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Uninstall\Kittex";
    public const string EmbeddedPayloadResourceName = "Kittex.Installer.Payload.zip";

    private static readonly JsonSerializerOptions MetadataJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly Assembly? _payloadAssembly;

    public KittexInstallerEngine(Assembly? payloadAssembly = null)
    {
        _payloadAssembly = payloadAssembly;
    }

    public static FirewallRuleSpec BuildFirewallRuleSpec(string installDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installDirectory);
        string fullInstallDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(installDirectory.Trim()));
        string programPath = Path.Combine(fullInstallDir, "Kittex.exe");
        return new FirewallRuleSpec(
            RuleName: FirewallRuleName,
            Direction: "in",
            Action: "allow",
            Protocol: "TCP",
            LocalPort: RemoteControlPort,
            RemoteAddress: AuthorizedRemoteCidr,
            ProgramPath: programPath,
            Description: "Allows encrypted TLS 1.3 Kittex Remote Control connections exclusively from Ubuntu VM 44.64.0.24 on TCP 47831.");
    }

    public static string BuildAddFirewallRuleNetshArgs(FirewallRuleSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"advfirewall firewall add rule name=\"{spec.RuleName}\" dir={spec.Direction} action={spec.Action} program=\"{spec.ProgramPath}\" enable=yes profile=any localport={spec.LocalPort} remoteip={spec.RemoteAddress} protocol={spec.Protocol} description=\"{spec.Description}\"");
    }

    public static string BuildDeleteFirewallRuleNetshArgs() =>
        $"advfirewall firewall delete rule name=\"{FirewallRuleName}\"";

    public static string GetSandboxRegistryFilePath(string sandboxRoot) =>
        Path.Combine(Path.GetFullPath(sandboxRoot.Trim()), "registry", "HKLM_Uninstall_Kittex.json");

    public static string GetSandboxFirewallFilePath(string sandboxRoot) =>
        Path.Combine(Path.GetFullPath(sandboxRoot.Trim()), "firewall", "Kittex_Remote_Control_TCP_In.json");

    public InstallExecutionResult Install(InstallerOptions options, Action<string>? onProgress = null) =>
        InstallAsync(options, onProgress, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<InstallExecutionResult> InstallAsync(
        InstallerOptions options,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.InstallDirectory))
            throw new ArgumentException("InstallDirectory is required.", nameof(options));

        string fullInstallDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(options.InstallDirectory.Trim()));
        string? fullSandboxRoot = string.IsNullOrWhiteSpace(options.SandboxRoot)
            ? null
            : ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(options.SandboxRoot.Trim()));

        string installedKittexExe = Path.Combine(fullInstallDir, "Kittex.exe");
        string installedUninstallerExe = Path.Combine(fullInstallDir, "KittexUninstall.exe");

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (fullSandboxRoot is null)
            {
                onProgress?.Invoke("Closing running Kittex instances…");
                StopRunningProcessesInInstallDir(fullInstallDir);
            }

            Directory.CreateDirectory(fullInstallDir);

            onProgress?.Invoke("Extracting Kittex application files…");
            await ExtractOrCopyPayloadAsync(options, fullInstallDir, cancellationToken).ConfigureAwait(false);

            EnsureUninstallerExecutablePresent(fullInstallDir, installedUninstallerExe);
            VerifyRequiredInstalledFilesOrThrow(fullInstallDir);

            int installedFileCount = Directory.EnumerateFiles(fullInstallDir, "*", SearchOption.AllDirectories).Count();

            // Firewall Rule
            bool firewallRegistered = false;
            FirewallRuleSpec? firewallSpec = null;
            string? firewallNetshArgs = null;

            if (options.AddFirewallRule)
            {
                onProgress?.Invoke($"Registering Windows Defender Firewall rule for {AuthorizedRemoteIp} on TCP {RemoteControlPort}…");
                firewallSpec = BuildFirewallRuleSpec(fullInstallDir);
                firewallNetshArgs = BuildAddFirewallRuleNetshArgs(firewallSpec);

                if (fullSandboxRoot is not null)
                {
                    string sbFwPath = GetSandboxFirewallFilePath(fullSandboxRoot);
                    Directory.CreateDirectory(Path.GetDirectoryName(sbFwPath)!);
                    string fwJson = JsonSerializer.Serialize(new
                    {
                        rule = firewallSpec,
                        netshAddArgs = firewallNetshArgs,
                        netshDeleteArgs = BuildDeleteFirewallRuleNetshArgs()
                    }, MetadataJsonOptions);
                    await File.WriteAllTextAsync(sbFwPath, fwJson, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                    firewallRegistered = true;
                }
                else if (OperatingSystem.IsWindows())
                {
                    // Idempotent pre-add delete so upgrades never accumulate duplicate rules
                    _ = await RunNetshAsync(BuildDeleteFirewallRuleNetshArgs(), cancellationToken).ConfigureAwait(false);
                    var (addExit, addErr) = await RunNetshAsync(firewallNetshArgs, cancellationToken).ConfigureAwait(false);
                    if (addExit != 0)
                    {
                        throw new InvalidOperationException($"Failed to register Windows Defender Firewall rule (netsh exit {addExit}): {addErr}");
                    }

                    firewallRegistered = true;
                }
            }

            // Shortcuts (.lnk)
            string? startMenuShortcutPath = null;
            if (options.CreateStartMenuShortcut)
            {
                onProgress?.Invoke("Creating Start Menu shortcut…");
                startMenuShortcutPath = ResolveStartMenuShortcutPath(fullSandboxRoot);
                WindowsShellLinkCreator.CreateShortcut(
                    shortcutPath: startMenuShortcutPath,
                    targetPath: installedKittexExe,
                    workingDirectory: fullInstallDir,
                    description: "Kittex — Workspace & Encrypted Remote Control",
                    iconPath: installedKittexExe,
                    iconIndex: 0);
            }

            string? desktopShortcutPath = null;
            if (options.CreateDesktopShortcut)
            {
                onProgress?.Invoke("Creating Desktop shortcut…");
                desktopShortcutPath = ResolveDesktopShortcutPath(fullSandboxRoot);
                WindowsShellLinkCreator.CreateShortcut(
                    shortcutPath: desktopShortcutPath,
                    targetPath: installedKittexExe,
                    workingDirectory: fullInstallDir,
                    description: "Kittex — Workspace & Encrypted Remote Control",
                    iconPath: installedKittexExe,
                    iconIndex: 0);
            }

            // Windows Installed Apps Uninstall Registry Metadata
            onProgress?.Invoke("Registering in Windows Installed Apps…");
            string version = string.IsNullOrWhiteSpace(options.AppVersion) ? "0.1.0" : options.AppVersion.Trim();
            WriteUninstallRegistration(fullInstallDir, installedKittexExe, installedUninstallerExe, version, fullSandboxRoot);

            // Post-install De-Elevated Launch
            bool launchedDeElevated = false;
            if (options.LaunchAfterInstall)
            {
                onProgress?.Invoke("Launching Kittex…");
                if (fullSandboxRoot is not null)
                {
                    string launchMarker = Path.Combine(fullSandboxRoot, "launched_de_elevated.json");
                    Directory.CreateDirectory(fullSandboxRoot);
                    await File.WriteAllTextAsync(
                        launchMarker,
                        JsonSerializer.Serialize(new { executable = installedKittexExe, deElevated = true }, MetadataJsonOptions),
                        Encoding.UTF8,
                        cancellationToken).ConfigureAwait(false);
                    launchedDeElevated = true;
                }
                else
                {
                    launchedDeElevated = DeElevatedProcessLauncher.LaunchDeElevated(installedKittexExe, workingDirectory: fullInstallDir);
                }
            }

            onProgress?.Invoke("Installation complete.");
            return new InstallExecutionResult(
                Succeeded: true,
                InstallDirectory: fullInstallDir,
                InstalledKittexExePath: installedKittexExe,
                InstalledUninstallerExePath: installedUninstallerExe,
                FirewallRuleRegistered: firewallRegistered,
                FirewallRule: firewallSpec,
                FirewallNetshArguments: firewallNetshArgs,
                StartMenuShortcutPath: startMenuShortcutPath,
                DesktopShortcutPath: desktopShortcutPath,
                UninstallRegistryKeyPath: UninstallRegistryFullKeyPath,
                LaunchedDeElevated: launchedDeElevated,
                InstalledFileCount: installedFileCount,
                ErrorMessage: null);
        }
        catch (Exception ex)
        {
            return new InstallExecutionResult(
                Succeeded: false,
                InstallDirectory: fullInstallDir,
                InstalledKittexExePath: installedKittexExe,
                InstalledUninstallerExePath: installedUninstallerExe,
                FirewallRuleRegistered: false,
                FirewallRule: null,
                FirewallNetshArguments: null,
                StartMenuShortcutPath: null,
                DesktopShortcutPath: null,
                UninstallRegistryKeyPath: UninstallRegistryFullKeyPath,
                LaunchedDeElevated: false,
                InstalledFileCount: 0,
                ErrorMessage: ex.Message);
        }
    }

    public UninstallExecutionResult Uninstall(UninstallOptions options, Action<string>? onProgress = null) =>
        UninstallAsync(options, onProgress, CancellationToken.None).GetAwaiter().GetResult();

    public async Task<UninstallExecutionResult> UninstallAsync(
        UninstallOptions options,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.InstallDirectory))
            throw new ArgumentException("InstallDirectory is required.", nameof(options));

        string fullInstallDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(options.InstallDirectory.Trim()));
        string? fullSandboxRoot = string.IsNullOrWhiteSpace(options.SandboxRoot)
            ? null
            : ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(options.SandboxRoot.Trim()));

        string targetProfileDir = ResolveUserProfileDirectory(options.CustomUserProfileDirectory, fullSandboxRoot);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (fullSandboxRoot is null)
            {
                onProgress?.Invoke("Closing running Kittex instances…");
                StopRunningProcessesInInstallDir(fullInstallDir, excludeCurrentProcess: true);
            }

            // 1. Remove Firewall Rule
            onProgress?.Invoke("Removing Windows Defender Firewall rule…");
            bool firewallRemoved = false;
            if (fullSandboxRoot is not null)
            {
                string sbFwPath = GetSandboxFirewallFilePath(fullSandboxRoot);
                if (File.Exists(sbFwPath))
                {
                    File.Delete(sbFwPath);
                    firewallRemoved = true;
                }
            }
            else if (OperatingSystem.IsWindows())
            {
                _ = await RunNetshAsync(BuildDeleteFirewallRuleNetshArgs(), cancellationToken).ConfigureAwait(false);
                firewallRemoved = true;
            }

            // 2. Remove Shortcuts
            onProgress?.Invoke("Removing shortcuts…");
            bool shortcutsRemoved = false;
            foreach (string lnkPath in new[] { ResolveStartMenuShortcutPath(fullSandboxRoot), ResolveDesktopShortcutPath(fullSandboxRoot) })
            {
                if (File.Exists(lnkPath))
                {
                    try
                    {
                        File.Delete(lnkPath);
                        shortcutsRemoved = true;
                    }
                    catch
                    {
                    }
                }
            }

            // 3. Remove Windows Installed Apps Registry Entry
            onProgress?.Invoke("Removing Installed Apps registration…");
            bool registryRemoved = RemoveUninstallRegistration(fullSandboxRoot);

            // 4. Remove Application Directory (with self-delete support when running from <InstallDir>\KittexUninstall.exe)
            onProgress?.Invoke("Removing installed application files…");
            RemoveInstallDirectory(fullInstallDir, fullSandboxRoot);

            // 5. User Profile Data Choice (Preserve by default; delete only if RemoveUserData == true)
            bool userDataRemoved = false;
            if (options.RemoveUserData)
            {
                onProgress?.Invoke("Removing Kittex user profile data…");
                if (Directory.Exists(targetProfileDir))
                {
                    Directory.Delete(targetProfileDir, recursive: true);
                }

                userDataRemoved = true;
            }

            onProgress?.Invoke("Uninstallation complete.");
            return new UninstallExecutionResult(
                Succeeded: true,
                InstallDirectory: fullInstallDir,
                FirewallRuleRemoved: firewallRemoved,
                ShortcutsRemoved: shortcutsRemoved,
                RegistryEntryRemoved: registryRemoved,
                UserDataRemoved: userDataRemoved,
                PreservedOrRemovedProfileDirectory: targetProfileDir,
                ErrorMessage: null);
        }
        catch (Exception ex)
        {
            return new UninstallExecutionResult(
                Succeeded: false,
                InstallDirectory: fullInstallDir,
                FirewallRuleRemoved: false,
                ShortcutsRemoved: false,
                RegistryEntryRemoved: false,
                UserDataRemoved: false,
                PreservedOrRemovedProfileDirectory: targetProfileDir,
                ErrorMessage: ex.Message);
        }
    }

    // ==================== Payload & Extraction Helpers ====================

    private async Task ExtractOrCopyPayloadAsync(
        InstallerOptions options,
        string fullInstallDir,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(options.PayloadZipPath))
        {
            string zipPath = Path.GetFullPath(options.PayloadZipPath.Trim());
            if (!File.Exists(zipPath))
                throw new FileNotFoundException($"Payload archive '{zipPath}' was not found.", zipPath);

            await using var fs = File.OpenRead(zipPath);
            ExtractZipWithPathContainment(fs, fullInstallDir, ct);
            return;
        }

        if (!string.IsNullOrWhiteSpace(options.PayloadSourceDirectory))
        {
            string srcDir = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(options.PayloadSourceDirectory.Trim()));
            if (!Directory.Exists(srcDir))
                throw new DirectoryNotFoundException($"Payload source directory '{srcDir}' was not found.");

            CopyDirectoryContained(srcDir, fullInstallDir, ct);
            SupplementCompanionRepoArtifactsIfSourceHasKittexExe(srcDir, fullInstallDir, ct);
            return;
        }

        await using Stream? embedded = TryOpenEmbeddedPayloadZipStream();
        if (embedded is not null)
        {
            ExtractZipWithPathContainment(embedded, fullInstallDir, ct);
            return;
        }

        string adjacentZip = Path.Combine(AppContext.BaseDirectory, "KittexPayload.zip");
        if (File.Exists(adjacentZip))
        {
            await using var fs = File.OpenRead(adjacentZip);
            ExtractZipWithPathContainment(fs, fullInstallDir, ct);
            return;
        }

        // Developer build fallback if invoked directly inside repo build output
        string? repoRoot = PluginHostExecutableResolver.TryFindRepoRoot(AppContext.BaseDirectory)
            ?? PluginHostExecutableResolver.TryFindRepoRoot(Environment.CurrentDirectory);
        if (repoRoot is not null)
        {
            string winX64Dir = Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0", "win-x64");
            string defaultDesktopDir = Path.Combine(repoRoot, "src", "Kittex.Desktop", "bin", "Release", "net10.0");
            string chosenDesktopDir = File.Exists(Path.Combine(winX64Dir, "Kittex.exe")) ? winX64Dir : defaultDesktopDir;
            if (File.Exists(Path.Combine(chosenDesktopDir, "Kittex.exe")))
            {
                CopyDirectoryContained(chosenDesktopDir, fullInstallDir, ct);
                SupplementCompanionRepoArtifactsIfSourceHasKittexExe(chosenDesktopDir, fullInstallDir, ct);
                return;
            }
        }

        throw new InvalidOperationException("No installer payload archive (--payload-zip, embedded Kittex.Installer.Payload.zip, or --source-dir) was found.");
    }

    private Stream? TryOpenEmbeddedPayloadZipStream()
    {
        var candidates = new List<Assembly>();
        if (_payloadAssembly is not null)
            candidates.Add(_payloadAssembly);
        if (Assembly.GetEntryAssembly() is { } entry && !candidates.Contains(entry))
            candidates.Add(entry);

        foreach (var asm in candidates)
        {
            var stream = asm.GetManifestResourceStream(EmbeddedPayloadResourceName);
            if (stream is not null)
                return stream;
        }

        return null;
    }

    private static void ExtractZipWithPathContainment(Stream zipStream, string fullInstallDir, CancellationToken ct)
    {
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            string relativeEntry = entry.FullName.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(relativeEntry))
                continue;

            string destFull = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(Path.Combine(fullInstallDir, relativeEntry)));
            if (!ScopedFileExplorer.IsSameOrDescendantPath(destFull, fullInstallDir))
            {
                throw new InvalidOperationException($"Blocked zip-slip archive entry '{entry.FullName}' escaping install directory.");
            }

            bool isDirectory = string.IsNullOrEmpty(entry.Name) &&
                               (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'));
            if (isDirectory)
            {
                Directory.CreateDirectory(destFull);
                continue;
            }

            string? parentDir = Path.GetDirectoryName(destFull);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            using var entryStream = entry.Open();
            using var outStream = new FileStream(destFull, FileMode.Create, FileAccess.Write, FileShare.None);
            entryStream.CopyTo(outStream);
        }
    }

    private static void CopyDirectoryContained(string sourceDir, string destRootDir, CancellationToken ct, string? destSubfolder = null)
    {
        string canonicalSource = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(sourceDir));
        string targetBase = string.IsNullOrWhiteSpace(destSubfolder)
            ? destRootDir
            : Path.Combine(destRootDir, destSubfolder);

        foreach (string file in Directory.EnumerateFiles(canonicalSource, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(canonicalSource, file);
            string destFile = ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(Path.Combine(targetBase, rel)));
            if (!ScopedFileExplorer.IsSameOrDescendantPath(destFile, destRootDir))
            {
                throw new InvalidOperationException($"Blocked source copy '{rel}' escaping install directory.");
            }

            string? parent = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            File.Copy(file, destFile, overwrite: true);
        }
    }

    private static void SupplementCompanionRepoArtifactsIfSourceHasKittexExe(string sourceDir, string fullInstallDir, CancellationToken ct)
    {
        // Only supplement companion worker/docs/tools if Kittex.exe was genuinely present in sourceDir
        if (!File.Exists(Path.Combine(fullInstallDir, "Kittex.exe")))
            return;

        string? repoRoot = PluginHostExecutableResolver.TryFindRepoRoot(sourceDir)
            ?? PluginHostExecutableResolver.TryFindRepoRoot(AppContext.BaseDirectory)
            ?? PluginHostExecutableResolver.TryFindRepoRoot(Environment.CurrentDirectory);
        if (repoRoot is null)
            return;

        if (!File.Exists(Path.Combine(fullInstallDir, "Kittex.DocumentWorker.exe")))
        {
            foreach (string sub in new[]
                     {
                         Path.Combine(repoRoot, "src", "Kittex.DocumentWorker", "bin", "Release", "net10.0", "win-x64"),
                         Path.Combine(repoRoot, "src", "Kittex.DocumentWorker", "bin", "Release", "net10.0")
                     })
            {
                if (File.Exists(Path.Combine(sub, "Kittex.DocumentWorker.exe")))
                {
                    CopyMatchingPrefixFiles(sub, "Kittex.DocumentWorker", fullInstallDir);
                    break;
                }
            }
        }

        if (!File.Exists(Path.Combine(fullInstallDir, "Kittex.PluginHost.exe")))
        {
            foreach (string sub in new[]
                     {
                         Path.Combine(repoRoot, "src", "Kittex.PluginHost", "bin", "Release", "net10.0", "win-x64"),
                         Path.Combine(repoRoot, "src", "Kittex.PluginHost", "bin", "Release", "net10.0")
                     })
            {
                if (File.Exists(Path.Combine(sub, "Kittex.PluginHost.exe")))
                {
                    CopyMatchingPrefixFiles(sub, "Kittex.PluginHost", fullInstallDir);
                    break;
                }
            }
        }
    }

    private static void CopyMatchingPrefixFiles(string dir, string prefix, string destDir)
    {
        foreach (string f in Directory.EnumerateFiles(dir, $"{prefix}*"))
        {
            string name = Path.GetFileName(f);
            if (name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                continue;
            string dest = Path.Combine(destDir, name);
            if (!File.Exists(dest))
                File.Copy(f, dest, overwrite: false);
        }
    }

    private void EnsureUninstallerExecutablePresent(string fullInstallDir, string installedUninstallerExe)
    {
        if (File.Exists(installedUninstallerExe))
            return;

        // 1. Check if current process is KittexSetup.exe or KittexUninstall.exe
        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath) &&
            File.Exists(procPath) &&
            (Path.GetFileName(procPath).StartsWith("KittexSetup", StringComparison.OrdinalIgnoreCase) ||
             Path.GetFileName(procPath).StartsWith("KittexUninstall", StringComparison.OrdinalIgnoreCase)))
        {
            File.Copy(procPath, installedUninstallerExe, overwrite: true);
            CopyManagedCompanionFilesIfPresent(Path.GetDirectoryName(procPath)!, "KittexSetup", fullInstallDir, "KittexUninstall");
            return;
        }

        // 2. Check base directory and managed entry command-line argument (e.g. when invoked via `dotnet exec KittexSetup.dll`)
        var candidateDirs = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
        {
            candidateDirs.Add(AppContext.BaseDirectory);
        }

        string[] cmdArgs = Environment.GetCommandLineArgs();
        if (cmdArgs.Length > 0 && !string.IsNullOrWhiteSpace(cmdArgs[0]))
        {
            try
            {
                string? arg0Dir = Path.GetDirectoryName(Path.GetFullPath(cmdArgs[0]));
                if (!string.IsNullOrWhiteSpace(arg0Dir) && !candidateDirs.Contains(arg0Dir, StringComparer.OrdinalIgnoreCase))
                {
                    candidateDirs.Add(arg0Dir);
                }
            }
            catch
            {
            }
        }

        foreach (string candidateDir in candidateDirs)
        {
            string candidateSetupExe = Path.Combine(candidateDir, "KittexSetup.exe");
            if (File.Exists(candidateSetupExe))
            {
                File.Copy(candidateSetupExe, installedUninstallerExe, overwrite: true);
                CopyManagedCompanionFilesIfPresent(candidateDir, "KittexSetup", fullInstallDir, "KittexUninstall");
                return;
            }
        }

        // 3. Check repo build output for KittexSetup.exe
        string? repoRoot = PluginHostExecutableResolver.TryFindRepoRoot(AppContext.BaseDirectory)
            ?? PluginHostExecutableResolver.TryFindRepoRoot(Environment.CurrentDirectory);
        if (repoRoot is not null)
        {
            foreach (string cfg in new[] { "Release", "Debug" })
            {
                string repoSetupDir = Path.Combine(repoRoot, "src", "Kittex.Installer", "bin", cfg, "net10.0");
                string repoSetupExe = Path.Combine(repoSetupDir, "KittexSetup.exe");
                if (File.Exists(repoSetupExe))
                {
                    File.Copy(repoSetupExe, installedUninstallerExe, overwrite: true);
                    CopyManagedCompanionFilesIfPresent(repoSetupDir, "KittexSetup", fullInstallDir, "KittexUninstall");
                    return;
                }
            }
        }

        // 4. Fallback in pure Core unit tests before Kittex.Installer is built: copy Kittex.exe apphost stub
        string installedKittexExe = Path.Combine(fullInstallDir, "Kittex.exe");
        if (File.Exists(installedKittexExe))
        {
            File.Copy(installedKittexExe, installedUninstallerExe, overwrite: true);
        }
    }

    private static void CopyManagedCompanionFilesIfPresent(string srcDir, string srcStem, string destDir, string destStem)
    {
        foreach (string suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
        {
            string s = Path.Combine(srcDir, srcStem + suffix);
            if (File.Exists(s))
            {
                File.Copy(s, Path.Combine(destDir, srcStem + suffix), overwrite: true);
                File.Copy(s, Path.Combine(destDir, destStem + suffix), overwrite: true);
            }
        }
    }

    private static void VerifyRequiredInstalledFilesOrThrow(string fullInstallDir)
    {
        string[] requiredRelativePaths =
        [
            "Kittex.exe",
            "Kittex.DocumentWorker.exe",
            "Kittex.PluginHost.exe",
            "KittexUninstall.exe",
            Path.Combine("docs", "development-plan.html")
        ];

        foreach (string rel in requiredRelativePaths)
        {
            string full = Path.Combine(fullInstallDir, rel);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"Installer payload verification failed: missing required file '{rel}' in '{fullInstallDir}'.", full);
            }
        }
    }

    // ==================== Platform, Registry, Shortcuts & Cleanup ====================

    private static string ResolveStartMenuShortcutPath(string? fullSandboxRoot)
    {
        if (fullSandboxRoot is not null)
            return Path.Combine(fullSandboxRoot, "StartMenu", "Programs", "Kittex.lnk");

        string commonStartMenu = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu);
        if (!string.IsNullOrWhiteSpace(commonStartMenu))
            return Path.Combine(commonStartMenu, "Programs", "Kittex.lnk");

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Kittex.lnk");
    }

    private static string ResolveDesktopShortcutPath(string? fullSandboxRoot)
    {
        if (fullSandboxRoot is not null)
            return Path.Combine(fullSandboxRoot, "Desktop", "Kittex.lnk");

        string publicDesktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        if (!string.IsNullOrWhiteSpace(publicDesktop))
            return Path.Combine(publicDesktop, "Kittex.lnk");

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Kittex.lnk");
    }

    private static string ResolveUserProfileDirectory(string? customProfileDir, string? fullSandboxRoot)
    {
        if (!string.IsNullOrWhiteSpace(customProfileDir))
            return ScopedFileExplorer.TrimTrailingSeparator(Path.GetFullPath(customProfileDir.Trim()));

        if (fullSandboxRoot is not null)
            return Path.Combine(fullSandboxRoot, "LocalAppData", "Kittex");

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Kittex");
    }

    private static void WriteUninstallRegistration(
        string fullInstallDir,
        string installedKittexExe,
        string installedUninstallerExe,
        string version,
        string? fullSandboxRoot)
    {
        string displayIcon = $"{installedKittexExe},0";
        string uninstallString = $"\"{installedUninstallerExe}\" --uninstall";
        string quietUninstallString = $"\"{installedUninstallerExe}\" --uninstall --silent";

        if (fullSandboxRoot is not null)
        {
            string regFile = GetSandboxRegistryFilePath(fullSandboxRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(regFile)!);
            var metadata = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["KeyPath"] = UninstallRegistryFullKeyPath,
                ["DisplayName"] = "Kittex",
                ["DisplayIcon"] = displayIcon,
                ["DisplayVersion"] = version,
                ["Publisher"] = "Kittex",
                ["InstallLocation"] = fullInstallDir,
                ["UninstallString"] = uninstallString,
                ["QuietUninstallString"] = quietUninstallString,
                ["NoModify"] = 1,
                ["NoRepair"] = 1
            };
            File.WriteAllText(regFile, JsonSerializer.Serialize(metadata, MetadataJsonOptions), Encoding.UTF8);
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            WriteWindowsRegistryUninstallKey(fullInstallDir, displayIcon, version, uninstallString, quietUninstallString);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void WriteWindowsRegistryUninstallKey(
        string fullInstallDir,
        string displayIcon,
        string version,
        string uninstallString,
        string quietUninstallString)
    {
        using var key = Registry.LocalMachine.CreateSubKey(UninstallRegistrySubKey, writable: true)
            ?? throw new InvalidOperationException($"Could not open HKLM\\{UninstallRegistrySubKey} for writing.");
        key.SetValue("DisplayName", "Kittex", RegistryValueKind.String);
        key.SetValue("DisplayIcon", displayIcon, RegistryValueKind.String);
        key.SetValue("DisplayVersion", version, RegistryValueKind.String);
        key.SetValue("Publisher", "Kittex", RegistryValueKind.String);
        key.SetValue("InstallLocation", fullInstallDir, RegistryValueKind.String);
        key.SetValue("UninstallString", uninstallString, RegistryValueKind.String);
        key.SetValue("QuietUninstallString", quietUninstallString, RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static bool RemoveUninstallRegistration(string? fullSandboxRoot)
    {
        if (fullSandboxRoot is not null)
        {
            string regFile = GetSandboxRegistryFilePath(fullSandboxRoot);
            if (File.Exists(regFile))
            {
                File.Delete(regFile);
                return true;
            }

            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return RemoveWindowsRegistryUninstallKey();
        }

        return false;
    }

    [SupportedOSPlatform("windows")]
    private static bool RemoveWindowsRegistryUninstallKey()
    {
        try
        {
            using var existing = Registry.LocalMachine.OpenSubKey(UninstallRegistrySubKey, writable: false);
            if (existing is null)
                return false;

            Registry.LocalMachine.DeleteSubKeyTree(UninstallRegistrySubKey, throwOnMissingSubKey: false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void StopRunningProcessesInInstallDir(string fullInstallDir, bool excludeCurrentProcess = false)
    {
        int currentPid = Environment.ProcessId;
        foreach (string procName in new[] { "Kittex", "Kittex.DocumentWorker", "Kittex.PluginHost" })
        {
            Process[] matches;
            try
            {
                matches = Process.GetProcessesByName(procName);
            }
            catch
            {
                continue;
            }

            foreach (var proc in matches)
            {
                using (proc)
                {
                    try
                    {
                        if (excludeCurrentProcess && proc.Id == currentPid)
                            continue;

                        string? exePath = proc.MainModule?.FileName;
                        if (string.IsNullOrWhiteSpace(exePath))
                            continue;

                        if (!ScopedFileExplorer.IsSameOrDescendantPath(Path.GetFullPath(exePath), fullInstallDir))
                            continue;

                        if (!proc.HasExited)
                        {
                            try { _ = proc.CloseMainWindow(); } catch { }
                            if (!proc.WaitForExit(1500))
                            {
                                proc.Kill(entireProcessTree: true);
                                _ = proc.WaitForExit(3000);
                            }
                        }
                    }
                    catch (Win32Exception)
                    {
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    catch
                    {
                    }
                }
            }
        }
    }

    private static void RemoveInstallDirectory(string fullInstallDir, string? fullSandboxRoot)
    {
        if (!Directory.Exists(fullInstallDir))
            return;

        if (fullSandboxRoot is not null)
        {
            Directory.Delete(fullInstallDir, recursive: true);
            return;
        }

        string? selfExe = Environment.ProcessPath;
        bool runningInsideInstallDir = !string.IsNullOrWhiteSpace(selfExe) &&
                                       ScopedFileExplorer.IsSameOrDescendantPath(Path.GetFullPath(selfExe), fullInstallDir);

        if (!runningInsideInstallDir)
        {
            Directory.Delete(fullInstallDir, recursive: true);
            return;
        }

        string canonicalSelf = Path.GetFullPath(selfExe!);
        foreach (string subDir in Directory.EnumerateDirectories(fullInstallDir))
        {
            if (!ScopedFileExplorer.IsSameOrDescendantPath(canonicalSelf, subDir))
            {
                try { Directory.Delete(subDir, recursive: true); } catch { }
            }
        }

        foreach (string file in Directory.EnumerateFiles(fullInstallDir, "*", SearchOption.AllDirectories))
        {
            if (ScopedFileExplorer.PathsEqual(file, canonicalSelf))
                continue;

            try { File.Delete(file); } catch { }
        }

        if (OperatingSystem.IsWindows())
        {
            ScheduleSelfDeleteWindows(canonicalSelf, fullInstallDir);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ScheduleSelfDeleteWindows(string selfExePath, string fullInstallDir)
    {
        const uint MOVEFILE_DELAY_UNTIL_REBOOT = 0x00000004;
        try { _ = MoveFileExW(selfExePath, null, MOVEFILE_DELAY_UNTIL_REBOOT); } catch { }
        try { _ = MoveFileExW(fullInstallDir, null, MOVEFILE_DELAY_UNTIL_REBOOT); } catch { }

        try
        {
            string sysDir = Environment.SystemDirectory;
            string cmdExe = string.IsNullOrWhiteSpace(sysDir) ? "cmd.exe" : Path.Combine(sysDir, "cmd.exe");
            string cmdArgs = $"/d /c \"ping -n 2 127.0.0.1 >nul & del /f /q \"{selfExePath}\" & rmdir \"{fullInstallDir}\"\"";
            using var _ = Process.Start(new ProcessStartInfo
            {
                FileName = cmdExe,
                Arguments = cmdArgs,
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch
        {
        }
    }

    private static async Task<(int ExitCode, string ErrorText)> RunNetshAsync(string arguments, CancellationToken ct)
    {
        string sysDir = Environment.SystemDirectory;
        string netshExe = string.IsNullOrWhiteSpace(sysDir) ? "netsh.exe" : Path.Combine(sysDir, "netsh.exe");

        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = netshExe,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };

        if (!proc.Start())
            return (-1, "Failed to launch netsh.exe.");

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        string combined = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
        return (proc.ExitCode, combined);
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileExW(string lpExistingFileName, string? lpNewFileName, uint dwFlags);
}

// ==================== Win32 COM IShellLinkW + IPersistFile Shortcut Creator ====================

internal static class WindowsShellLinkCreator
{
    private const uint CLSCTX_INPROC_SERVER = 0x1;
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const int RPC_E_CHANGED_MODE = unchecked((int)0x80010106);

    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidIShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid IidIPersistFile = new("0000010B-0000-0000-C000-000000000046");

    // IShellLinkW vtable slot indices (shobjidl_core.h)
    private const int Slot_IUnknown_QueryInterface = 0;
    private const int Slot_IUnknown_Release = 2;
    private const int Slot_IShellLinkW_SetDescription = 7;
    private const int Slot_IShellLinkW_SetWorkingDirectory = 9;
    private const int Slot_IShellLinkW_SetArguments = 11;
    private const int Slot_IShellLinkW_SetIconLocation = 17;
    private const int Slot_IShellLinkW_SetPath = 20;

    // IPersistFile vtable slot indices (objidl.h)
    private const int Slot_IPersistFile_Save = 6;

    public static void CreateShortcut(
        string shortcutPath,
        string targetPath,
        string workingDirectory,
        string description,
        string? iconPath = null,
        int iconIndex = 0,
        string? arguments = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shortcutPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        string fullShortcut = Path.GetFullPath(shortcutPath.Trim());
        string? parentDir = Path.GetDirectoryName(fullShortcut);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        if (OperatingSystem.IsWindows())
        {
            CreateShortcutWindows(fullShortcut, targetPath, workingDirectory, description, iconPath, iconIndex, arguments);
            return;
        }

        File.WriteAllText(
            fullShortcut,
            $"[InternetShortcut]\nTarget={targetPath}\nWorkingDirectory={workingDirectory}\nDescription={description}\n",
            Encoding.UTF8);
    }

    [SupportedOSPlatform("windows")]
    private static void CreateShortcutWindows(
        string fullShortcut,
        string targetPath,
        string workingDirectory,
        string description,
        string? iconPath,
        int iconIndex,
        string? arguments)
    {
        int coInitHr = CoInitializeEx(nint.Zero, COINIT_APARTMENTTHREADED);
        bool mustUninit = coInitHr >= 0;

        try
        {
            if (coInitHr < 0 && coInitHr != RPC_E_CHANGED_MODE)
            {
                Marshal.ThrowExceptionForHR(coInitHr);
            }

            Guid clsid = ClsidShellLink;
            Guid iidShellLink = IidIShellLinkW;
            int hr = CoCreateInstance(ref clsid, nint.Zero, CLSCTX_INPROC_SERVER, ref iidShellLink, out nint pShellLink);
            Marshal.ThrowExceptionForHR(hr);

            try
            {
                InvokeSetString(pShellLink, Slot_IShellLinkW_SetPath, targetPath);
                if (!string.IsNullOrWhiteSpace(workingDirectory))
                    InvokeSetString(pShellLink, Slot_IShellLinkW_SetWorkingDirectory, workingDirectory);
                if (!string.IsNullOrWhiteSpace(description))
                    InvokeSetString(pShellLink, Slot_IShellLinkW_SetDescription, description);
                if (!string.IsNullOrWhiteSpace(arguments))
                    InvokeSetString(pShellLink, Slot_IShellLinkW_SetArguments, arguments);
                if (!string.IsNullOrWhiteSpace(iconPath))
                    InvokeSetIconLocation(pShellLink, iconPath, iconIndex);

                Guid iidPersist = IidIPersistFile;
                int qiHr = InvokeQueryInterface(pShellLink, ref iidPersist, out nint pPersistFile);
                Marshal.ThrowExceptionForHR(qiHr);

                try
                {
                    InvokePersistFileSave(pPersistFile, fullShortcut);
                }
                finally
                {
                    InvokeRelease(pPersistFile);
                }
            }
            finally
            {
                InvokeRelease(pShellLink);
            }
        }
        finally
        {
            if (mustUninit)
                CoUninitialize();
        }
    }

    [SupportedOSPlatform("windows")]
    private static nint GetVtableSlot(nint comPtr, int slotIndex)
    {
        nint vtable = Marshal.ReadIntPtr(comPtr);
        return Marshal.ReadIntPtr(vtable, slotIndex * nint.Size);
    }

    [SupportedOSPlatform("windows")]
    private static int InvokeQueryInterface(nint comPtr, ref Guid riid, out nint ppv)
    {
        var fn = Marshal.GetDelegateForFunctionPointer<QueryInterfaceDelegate>(GetVtableSlot(comPtr, Slot_IUnknown_QueryInterface));
        return fn(comPtr, ref riid, out ppv);
    }

    [SupportedOSPlatform("windows")]
    private static void InvokeRelease(nint comPtr)
    {
        if (comPtr == nint.Zero)
            return;
        var fn = Marshal.GetDelegateForFunctionPointer<ReleaseDelegate>(GetVtableSlot(comPtr, Slot_IUnknown_Release));
        _ = fn(comPtr);
    }

    [SupportedOSPlatform("windows")]
    private static void InvokeSetString(nint shellLinkPtr, int slotIndex, string value)
    {
        var fn = Marshal.GetDelegateForFunctionPointer<ShellLinkSetStringDelegate>(GetVtableSlot(shellLinkPtr, slotIndex));
        int hr = fn(shellLinkPtr, value);
        Marshal.ThrowExceptionForHR(hr);
    }

    [SupportedOSPlatform("windows")]
    private static void InvokeSetIconLocation(nint shellLinkPtr, string iconPath, int iconIndex)
    {
        var fn = Marshal.GetDelegateForFunctionPointer<ShellLinkSetIconLocationDelegate>(
            GetVtableSlot(shellLinkPtr, Slot_IShellLinkW_SetIconLocation));
        int hr = fn(shellLinkPtr, iconPath, iconIndex);
        Marshal.ThrowExceptionForHR(hr);
    }

    [SupportedOSPlatform("windows")]
    private static void InvokePersistFileSave(nint persistFilePtr, string fileName)
    {
        var fn = Marshal.GetDelegateForFunctionPointer<PersistFileSaveDelegate>(
            GetVtableSlot(persistFilePtr, Slot_IPersistFile_Save));
        int hr = fn(persistFilePtr, fileName, true);
        Marshal.ThrowExceptionForHR(hr);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryInterfaceDelegate(nint thisPtr, ref Guid riid, out nint ppvObject);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ReleaseDelegate(nint thisPtr);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkSetStringDelegate(nint thisPtr, [MarshalAs(UnmanagedType.LPWStr)] string value);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int ShellLinkSetIconLocationDelegate(nint thisPtr, [MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iIcon);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PersistFileSaveDelegate(
        nint thisPtr,
        [MarshalAs(UnmanagedType.LPWStr)] string pszFileName,
        [MarshalAs(UnmanagedType.Bool)] bool fRemember);

    [SupportedOSPlatform("windows")]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);

    [SupportedOSPlatform("windows")]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [SupportedOSPlatform("windows")]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out nint ppv);
}
