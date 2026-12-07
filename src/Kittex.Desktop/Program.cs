using Avalonia;
using Kittex.Core;

namespace Kittex.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0)
        {
            if (Array.Exists(args, static a => string.Equals(a, "--document-worker", StringComparison.OrdinalIgnoreCase)))
                return DocumentWorkerHost.RunAsync(args).GetAwaiter().GetResult();

            if (Array.Exists(args, static a => string.Equals(a, "--plugin-host", StringComparison.OrdinalIgnoreCase)))
                return PluginHostWorker.RunAsync(args).GetAwaiter().GetResult();

            if (Array.Exists(args, static a => string.Equals(a, "--mcp-fixture-server", StringComparison.OrdinalIgnoreCase)))
                return McpStdioFixtureServer.RunAsync(args).GetAwaiter().GetResult();

            int cliIndex = Array.FindIndex(args, static a => string.Equals(a, "--cli", StringComparison.OrdinalIgnoreCase));
            if (cliIndex >= 0)
                return KittexCliRunner.Run(args, cliIndex);

            if (Array.Exists(args, static a => string.Equals(a, "--ui-self-check", StringComparison.OrdinalIgnoreCase)))
                return UiSelfCheckRunner.Run(args);
        }

        MainWindow.StartDesktopStartupPrewarm();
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

        return AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(win32Options);
    }
}
