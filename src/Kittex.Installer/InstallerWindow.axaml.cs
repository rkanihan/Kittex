using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Kittex.Core;

namespace Kittex.Installer;

public partial class InstallerWindow : Window
{
    private readonly InstallerCliArguments _cli;
    private readonly KittexInstallerEngine _engine;
    private bool _isBusy;
    private InstallExecutionResult? _completedInstallResult;

    public InstallerWindow()
        : this(new InstallerCliArguments())
    {
    }

    public InstallerWindow(InstallerCliArguments cli)
    {
        _cli = cli ?? new InstallerCliArguments();
        _engine = new KittexInstallerEngine(typeof(Program).Assembly);

        InitializeComponent();

        InstallDirTextBox.Text = _cli.ResolveEffectiveInstallDirectory();
        LaunchAfterInstallCheckBox.IsChecked = _cli.LaunchAfterInstall ?? true;
        DeleteUserDataCheckBox.IsChecked = _cli.RemoveUserData;

        if (_cli.IsUninstall)
        {
            Title = "Uninstall Kittex";
            InstallerHeadingText.Text = "Uninstall Kittex";
            InstallPanel.IsVisible = false;
            UninstallPanel.IsVisible = true;
            InstallNowButton.IsVisible = false;
            UninstallButton.IsVisible = true;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape && !_isBusy)
        {
            Close();
            e.Handled = true;
        }
    }

    private async void OnBrowseInstallDirClicked(object? sender, RoutedEventArgs e)
    {
        if (_isBusy || StorageProvider is null)
            return;

        IReadOnlyList<IStorageFolder> picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Install Location",
            AllowMultiple = false
        });

        if (picked.Count > 0)
        {
            string? localPath = picked[0].TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath))
            {
                InstallDirTextBox.Text = localPath;
            }
        }
    }

    private async void OnInstallNowClicked(object? sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        string targetDir = string.IsNullOrWhiteSpace(InstallDirTextBox.Text)
            ? KittexInstallerEngine.DefaultInstallDirectory
            : InstallDirTextBox.Text.Trim();

        _isBusy = true;
        _completedInstallResult = null;
        InstallLocationSection.IsVisible = false;
        InstallProgressSection.IsVisible = true;
        InstallErrorText.IsVisible = false;
        LaunchAfterInstallCheckBox.IsVisible = false;
        InstallProgressBar.IsVisible = true;
        InstallProgressBar.IsIndeterminate = !InstallerApp.IsReducedMotionEnabled();
        InstallProgressBar.Value = 35;
        InstallStatusText.Text = "Installing Kittex…";
        InstallNowButton.IsVisible = false;
        CancelButton.IsVisible = false;

        var options = new InstallerOptions(
            InstallDirectory: targetDir,
            PayloadZipPath: _cli.PayloadZipPath,
            PayloadSourceDirectory: _cli.PayloadSourceDirectory,
            AddFirewallRule: _cli.FirewallConsent,
            CreateStartMenuShortcut: _cli.CreateStartMenuShortcut,
            CreateDesktopShortcut: _cli.CreateDesktopShortcut,
            LaunchAfterInstall: false,
            SandboxRoot: _cli.SandboxRoot,
            AppVersion: _cli.AppVersion);

        InstallExecutionResult result = await Task.Run(() =>
            _engine.InstallAsync(
                options,
                progressMessage => Dispatcher.UIThread.Post(() => InstallStatusText.Text = progressMessage)));

        _isBusy = false;
        _completedInstallResult = result;
        InstallProgressBar.IsIndeterminate = false;
        InstallProgressBar.Value = result.Succeeded ? 100 : 0;

        if (result.Succeeded)
        {
            InstallProgressBar.IsVisible = false;
            InstallStatusText.Text = $"Installed to {result.InstallDirectory}";
            LaunchAfterInstallCheckBox.IsVisible = true;
            FinishButton.IsVisible = true;
            FinishButton.Focus();
        }
        else
        {
            InstallProgressBar.IsVisible = false;
            InstallLocationSection.IsVisible = true;
            InstallStatusText.Text = "Installation failed.";
            InstallErrorText.Text = result.ErrorMessage ?? "Unknown error.";
            InstallErrorText.IsVisible = true;
            InstallNowButton.IsVisible = true;
            CancelButton.IsVisible = true;
        }
    }

    private async void OnUninstallClicked(object? sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        bool removeUserData = DeleteUserDataCheckBox.IsChecked == true;
        string targetDir = _cli.ResolveEffectiveInstallDirectory();

        _isBusy = true;
        UninstallButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        DeleteUserDataCheckBox.IsEnabled = false;
        UninstallProgressPanel.IsVisible = true;
        UninstallProgressBar.IsIndeterminate = !InstallerApp.IsReducedMotionEnabled();
        UninstallProgressBar.Value = 40;
        UninstallStatusText.Text = "Uninstalling Kittex…";

        var options = new UninstallOptions(
            InstallDirectory: targetDir,
            RemoveUserData: removeUserData,
            CustomUserProfileDirectory: _cli.CustomUserProfileDirectory,
            SandboxRoot: _cli.SandboxRoot);

        UninstallExecutionResult result = await Task.Run(() =>
            _engine.UninstallAsync(
                options,
                progressMessage => Dispatcher.UIThread.Post(() => UninstallStatusText.Text = progressMessage)));

        _isBusy = false;
        UninstallProgressBar.IsIndeterminate = false;
        UninstallProgressBar.Value = result.Succeeded ? 100 : 0;

        if (result.Succeeded)
        {
            UninstallProgressBar.IsVisible = false;
            DeleteUserDataCheckBox.IsVisible = false;
            UninstallStatusText.Text = "Kittex has been uninstalled.";
            UninstallButton.IsVisible = false;
            CancelButton.IsVisible = false;
            FinishButton.IsVisible = true;
            FinishButton.Focus();
        }
        else
        {
            UninstallStatusText.Text = $"Uninstall failed: {result.ErrorMessage}";
            UninstallButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
            DeleteUserDataCheckBox.IsEnabled = true;
        }
    }

    private void OnFinishClicked(object? sender, RoutedEventArgs e)
    {
        if (_isBusy)
            return;

        if (!_cli.IsUninstall &&
            _completedInstallResult is { Succeeded: true } installRes &&
            LaunchAfterInstallCheckBox.IsChecked == true &&
            string.IsNullOrWhiteSpace(_cli.SandboxRoot) &&
            File.Exists(installRes.InstalledKittexExePath))
        {
            _ = DeElevatedProcessLauncher.LaunchDeElevated(
                installRes.InstalledKittexExePath,
                workingDirectory: installRes.InstallDirectory);
        }

        Close();
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e)
    {
        if (!_isBusy)
        {
            Close();
        }
    }
}
