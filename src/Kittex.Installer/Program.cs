using System.Text;
using System.Text.Json;
using Avalonia;
using Kittex.Core;

namespace Kittex.Installer;

public sealed record InstallerCliArguments
{
    public bool ShowHelp { get; init; }
    public bool IsSilent { get; init; }
    public bool IsUninstall { get; init; }
    public string? ExplicitInstallDirectory { get; init; }
    public string? PayloadZipPath { get; init; }
    public string? PayloadSourceDirectory { get; init; }
    public bool FirewallConsent { get; init; } = true;
    public bool CreateDesktopShortcut { get; init; } = true;
    public bool CreateStartMenuShortcut { get; init; } = true;
    public bool? LaunchAfterInstall { get; init; }
    public bool RemoveUserData { get; init; }
    public string? CustomUserProfileDirectory { get; init; }
    public string? SandboxRoot { get; init; }
    public string AppVersion { get; init; } = "0.1.0";
    public string? InitialTheme { get; init; }

    public string ResolveEffectiveInstallDirectory()
    {
        if (!string.IsNullOrWhiteSpace(ExplicitInstallDirectory))
        {
            return ExplicitInstallDirectory.Trim();
        }

        if (!string.IsNullOrWhiteSpace(SandboxRoot))
        {
            return Path.Combine(Path.GetFullPath(SandboxRoot.Trim()), "ProgramFiles", "Kittex");
        }

        if (IsUninstall && IsRunningAsUninstallerExecutable(out string? exeDirectory) && !string.IsNullOrWhiteSpace(exeDirectory))
        {
            return exeDirectory;
        }

        return KittexInstallerEngine.DefaultInstallDirectory;
    }

    public static bool IsRunningAsUninstallerExecutable(out string? executableDirectory)
    {
        executableDirectory = null;
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath))
        {
            string fileName = Path.GetFileName(processPath);
            if (fileName.StartsWith("KittexUninstall", StringComparison.OrdinalIgnoreCase))
            {
                executableDirectory = Path.GetDirectoryName(processPath);
                return true;
            }
        }

        string[] cmdArgs = Environment.GetCommandLineArgs();
        if (cmdArgs.Length > 0 && !string.IsNullOrWhiteSpace(cmdArgs[0]))
        {
            string arg0Name = Path.GetFileName(cmdArgs[0]);
            if (arg0Name.StartsWith("KittexUninstall", StringComparison.OrdinalIgnoreCase))
            {
                executableDirectory = Path.GetDirectoryName(Path.GetFullPath(cmdArgs[0]));
                return true;
            }
        }

        return false;
    }
}

internal static class Program
{
    private static readonly JsonSerializerOptions SingleLineJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    internal static InstallerCliArguments CurrentCliArguments { get; private set; } = new();

    [STAThread]
    public static int Main(string[] args)
    {
        bool requestedSilent = Array.Exists(args, static a =>
            string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--quiet", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "-q", StringComparison.OrdinalIgnoreCase));

        InstallerCliArguments parsed;
        try
        {
            parsed = ParseArguments(args);
        }
        catch (Exception ex)
        {
            ConfigureUtf8ConsoleOutput();
            if (requestedSilent)
            {
                WriteJsonLine(new
                {
                    ok = false,
                    succeeded = false,
                    errorMessage = ex.Message
                });
            }
            else
            {
                Console.Error.WriteLine($"KittexSetup error: {ex.Message}");
            }

            return 1;
        }

        CurrentCliArguments = parsed;

        if (parsed.ShowHelp)
        {
            ConfigureUtf8ConsoleOutput();
            PrintHelp();
            return 0;
        }

        if (parsed.IsSilent)
        {
            return RunSilent(parsed);
        }

        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp()
    {
        var win32Options = new Win32PlatformOptions();
        if (Environment.GetEnvironmentVariable("KITTEX_GPU_RENDER") == "1")
        {
            win32Options.RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software];
        }
        else
        {
            win32Options.RenderingMode = [Win32RenderingMode.Software];
        }

        return AppBuilder.Configure<InstallerApp>()
            .UsePlatformDetect()
            .With(win32Options);
    }

    internal static InstallerCliArguments ParseArguments(string[] args)
    {
        bool showHelp = false;
        bool isSilent = false;
        bool explicitUninstall = false;
        bool explicitInstall = false;
        string? installDir = null;
        string? payloadZip = null;
        string? sourceDir = null;
        bool firewallConsent = true;
        bool desktopShortcut = true;
        bool startMenuShortcut = true;
        bool? launchAfterInstall = null;
        bool removeUserData = false;
        string? profileDir = null;
        string? sandboxRoot = null;
        string appVersion = "0.1.0";
        string? initialTheme = null;

        for (int i = 0; i < args.Length; i++)
        {
            string raw = args[i];
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            string flag = raw;
            string? inlineValue = null;
            int eqIdx = raw.IndexOf('=');
            if (eqIdx > 0 && raw.StartsWith('-'))
            {
                flag = raw[..eqIdx];
                inlineValue = raw[(eqIdx + 1)..];
            }

            switch (flag.ToLowerInvariant())
            {
                case "--help":
                case "-h":
                case "/?":
                case "/help":
                    showHelp = true;
                    break;

                case "--silent":
                case "--quiet":
                case "-q":
                case "/s":
                case "/quiet":
                    isSilent = true;
                    break;

                case "--uninstall":
                case "/uninstall":
                    explicitUninstall = true;
                    break;

                case "--install":
                    explicitInstall = true;
                    break;

                case "--install-dir":
                    installDir = ReadRequiredValue(args, ref i, flag, inlineValue);
                    break;

                case "--payload-zip":
                    payloadZip = ReadRequiredValue(args, ref i, flag, inlineValue);
                    break;

                case "--source-dir":
                    sourceDir = ReadRequiredValue(args, ref i, flag, inlineValue);
                    break;

                case "--firewall-consent":
                    firewallConsent = ReadOptionalBoolean(args, ref i, flag, inlineValue, defaultIfFlagOnly: true);
                    break;

                case "--no-firewall-consent":
                    firewallConsent = false;
                    break;

                case "--desktop-shortcut":
                    desktopShortcut = ReadOptionalBoolean(args, ref i, flag, inlineValue, defaultIfFlagOnly: true);
                    break;

                case "--no-desktop-shortcut":
                    desktopShortcut = false;
                    break;

                case "--start-menu-shortcut":
                    startMenuShortcut = ReadOptionalBoolean(args, ref i, flag, inlineValue, defaultIfFlagOnly: true);
                    break;

                case "--no-start-menu-shortcut":
                    startMenuShortcut = false;
                    break;

                case "--launch-after-install":
                    launchAfterInstall = ReadOptionalBoolean(args, ref i, flag, inlineValue, defaultIfFlagOnly: true);
                    break;

                case "--remove-user-data":
                    removeUserData = ReadOptionalBoolean(args, ref i, flag, inlineValue, defaultIfFlagOnly: true);
                    break;

                case "--profile-dir":
                    profileDir = ReadRequiredValue(args, ref i, flag, inlineValue);
                    break;

                case "--sandbox-root":
                    sandboxRoot = ReadRequiredValue(args, ref i, flag, inlineValue);
                    break;

                case "--app-version":
                case "--version":
                    appVersion = ReadRequiredValue(args, ref i, flag, inlineValue);
                    break;

                case "--theme":
                    initialTheme = ReadRequiredValue(args, ref i, flag, inlineValue);
                    break;

                default:
                    throw new ArgumentException($"Unrecognized installer option '{raw}'. Pass --help for usage.");
            }
        }

        bool autoUninstallByExeName = !explicitInstall && InstallerCliArguments.IsRunningAsUninstallerExecutable(out _);
        return new InstallerCliArguments
        {
            ShowHelp = showHelp,
            IsSilent = isSilent,
            IsUninstall = explicitUninstall || autoUninstallByExeName,
            ExplicitInstallDirectory = installDir,
            PayloadZipPath = payloadZip,
            PayloadSourceDirectory = sourceDir,
            FirewallConsent = firewallConsent,
            CreateDesktopShortcut = desktopShortcut,
            CreateStartMenuShortcut = startMenuShortcut,
            LaunchAfterInstall = launchAfterInstall,
            RemoveUserData = removeUserData,
            CustomUserProfileDirectory = profileDir,
            SandboxRoot = sandboxRoot,
            AppVersion = appVersion,
            InitialTheme = initialTheme
        };
    }

    private static string ReadRequiredValue(string[] args, ref int index, string flagName, string? inlineValue)
    {
        if (inlineValue is not null)
        {
            if (string.IsNullOrWhiteSpace(inlineValue))
                throw new ArgumentException($"Option '{flagName}' requires a non-empty value.");
            return inlineValue;
        }

        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
            throw new ArgumentException($"Option '{flagName}' requires a value.");

        index++;
        return args[index];
    }

    private static bool ReadOptionalBoolean(string[] args, ref int index, string flagName, string? inlineValue, bool defaultIfFlagOnly)
    {
        if (inlineValue is not null)
        {
            return ParseBoolToken(flagName, inlineValue);
        }

        if (index + 1 < args.Length && !args[index + 1].StartsWith('-'))
        {
            if (TryParseBoolToken(args[index + 1], out bool parsed))
            {
                index++;
                return parsed;
            }

            throw new ArgumentException($"Invalid boolean value '{args[index + 1]}' for '{flagName}'. Expected true or false.");
        }

        return defaultIfFlagOnly;
    }

    private static bool ParseBoolToken(string flagName, string token)
    {
        if (TryParseBoolToken(token, out bool result))
            return result;

        throw new ArgumentException($"Invalid boolean value '{token}' for '{flagName}'. Expected true or false.");
    }

    private static bool TryParseBoolToken(string token, out bool value)
    {
        switch (token.Trim().ToLowerInvariant())
        {
            case "true":
            case "1":
            case "yes":
            case "on":
                value = true;
                return true;

            case "false":
            case "0":
            case "no":
            case "off":
                value = false;
                return true;

            default:
                value = false;
                return false;
        }
    }

    private static int RunSilent(InstallerCliArguments cli)
    {
        ConfigureUtf8ConsoleOutput();
        var engine = new KittexInstallerEngine(typeof(Program).Assembly);
        string targetInstallDir = cli.ResolveEffectiveInstallDirectory();

        if (cli.IsUninstall)
        {
            var uninstallOptions = new UninstallOptions(
                InstallDirectory: targetInstallDir,
                RemoveUserData: cli.RemoveUserData,
                CustomUserProfileDirectory: cli.CustomUserProfileDirectory,
                SandboxRoot: cli.SandboxRoot);

            UninstallExecutionResult result = engine.Uninstall(uninstallOptions);
            WriteJsonLine(new
            {
                ok = result.Succeeded,
                mode = "uninstall",
                succeeded = result.Succeeded,
                installDirectory = result.InstallDirectory,
                firewallRuleRemoved = result.FirewallRuleRemoved,
                shortcutsRemoved = result.ShortcutsRemoved,
                registryEntryRemoved = result.RegistryEntryRemoved,
                userDataRemoved = result.UserDataRemoved,
                preservedOrRemovedProfileDirectory = result.PreservedOrRemovedProfileDirectory,
                errorMessage = result.ErrorMessage
            });

            return result.Succeeded ? 0 : 1;
        }
        else
        {
            var installOptions = new InstallerOptions(
                InstallDirectory: targetInstallDir,
                PayloadZipPath: cli.PayloadZipPath,
                PayloadSourceDirectory: cli.PayloadSourceDirectory,
                AddFirewallRule: cli.FirewallConsent,
                CreateStartMenuShortcut: cli.CreateStartMenuShortcut,
                CreateDesktopShortcut: cli.CreateDesktopShortcut,
                LaunchAfterInstall: cli.LaunchAfterInstall ?? false,
                SandboxRoot: cli.SandboxRoot,
                AppVersion: cli.AppVersion);

            InstallExecutionResult result = engine.Install(installOptions);
            WriteJsonLine(new
            {
                ok = result.Succeeded,
                mode = "install",
                succeeded = result.Succeeded,
                installDirectory = result.InstallDirectory,
                installedKittexExePath = result.InstalledKittexExePath,
                installedUninstallerExePath = result.InstalledUninstallerExePath,
                firewallRuleRegistered = result.FirewallRuleRegistered,
                firewallRule = result.FirewallRule,
                firewallNetshArguments = result.FirewallNetshArguments,
                startMenuShortcutPath = result.StartMenuShortcutPath,
                desktopShortcutPath = result.DesktopShortcutPath,
                uninstallRegistryKeyPath = result.UninstallRegistryKeyPath,
                launchedDeElevated = result.LaunchedDeElevated,
                installedFileCount = result.InstalledFileCount,
                errorMessage = result.ErrorMessage
            });

            return result.Succeeded ? 0 : 1;
        }
    }

    private static void ConfigureUtf8ConsoleOutput()
    {
        try
        {
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        }
        catch
        {
            // Ignore when stdout handle is unavailable in GUI-detached context.
        }
    }

    private static void WriteJsonLine<T>(T payload)
    {
        string json = JsonSerializer.Serialize(payload, SingleLineJsonOptions);
        Console.Out.WriteLine(json);
        Console.Out.Flush();
    }

    private static void PrintHelp()
    {
        Console.Out.WriteLine(
            """
            KittexSetup — Kittex Windows Installer & Uninstaller

            Usage:
              KittexSetup.exe [options]
              KittexUninstall.exe --uninstall [options]

            Options:
              --silent, -q                        Run headlessly and emit single-line UTF-8 JSON to stdout
              --uninstall                         Run in uninstaller mode (auto-enabled for KittexUninstall.exe)
              --install-dir <path>                Target folder (default: C:\Program Files\Kittex)
              --payload-zip <path>                Explicit KittexPayload.zip path override
              --source-dir <path>                 Explicit payload source directory override
              --firewall-consent <true|false>     Register inbound TCP 47831 firewall rule for 44.64.0.24 (default: true)
              --start-menu-shortcut <true|false>  Create Start Menu shortcut (default: true)
              --desktop-shortcut <true|false>     Create Desktop shortcut (default: true)
              --launch-after-install <true|false> Launch Kittex de-elevated after setup
              --remove-user-data <true|false>     Delete %LOCALAPPDATA%\Kittex during uninstall (default: false)
              --profile-dir <path>                Custom user profile directory for uninstall data retention
              --sandbox-root <path>               Redirect shortcuts, registry, and firewall metadata into sandbox directory
              --theme <light|warm|dark>           Initial wizard visual mode
              --help, -h                          Show this help message
            """);
    }
}
