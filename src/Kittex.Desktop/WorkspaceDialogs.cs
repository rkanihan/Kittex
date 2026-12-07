using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Kittex.Core;

namespace Kittex.Desktop;

internal sealed record ProjectEditorInput(
    string Name,
    string? RootPath,
    string Instructions,
    bool DeleteRequested = false);

internal static class WorkspaceDialogs
{
    public static Border CreateBadge(string text, bool highlight = false)
    {
        string norm = (text ?? "").Trim();
        bool isSuccess = norm.Equals("Connected", StringComparison.OrdinalIgnoreCase) ||
                         norm.Equals("Verified publisher", StringComparison.OrdinalIgnoreCase) ||
                         norm.Equals("completed", StringComparison.OrdinalIgnoreCase);
        bool isDanger = norm.Equals("Server crashed", StringComparison.OrdinalIgnoreCase) ||
                        norm.Equals("Host crashed", StringComparison.OrdinalIgnoreCase) ||
                        norm.Equals("Connection error", StringComparison.OrdinalIgnoreCase) ||
                        norm.Equals("Missing external", StringComparison.OrdinalIgnoreCase) ||
                        norm.Equals("failed", StringComparison.OrdinalIgnoreCase) ||
                        norm.Equals("Faulted", StringComparison.OrdinalIgnoreCase);

        string fgKey = isDanger ? "StatusDangerInk" : (isSuccess ? "StatusSuccessInk" : (highlight ? "AccentRose" : "SecondaryInk"));
        string bgKey = isDanger ? "StatusDangerBg" : (isSuccess ? "StatusSuccessBg" : (highlight ? "Blush" : "Card"));
        string borderKey = isDanger ? "StatusDangerBorder" : (isSuccess ? "StatusSuccessBorder" : (highlight ? "AccentRose" : "Rule"));

        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = highlight || isSuccess || isDanger ? FontWeight.SemiBold : FontWeight.Medium,
            Foreground = MainWindow.Palette(fgKey),
            VerticalAlignment = VerticalAlignment.Center
        };
        label.Classes.Add("tabular");

        var badge = new Border
        {
            CornerRadius = new CornerRadius(999),
            BorderThickness = new Thickness(1),
            BorderBrush = MainWindow.Palette(borderKey),
            Background = MainWindow.Palette(bgKey),
            Padding = new Thickness(7, 1.5),
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = label
        };
        return badge;
    }

    public static async Task<bool> ConfirmDestinationSwitchAsync(
        Window owner,
        DestinationSwitchPreview preview)
    {
        string title = preview.BlocksAutomaticPaidFallback
            ? "Subscription limit reached — switch to paid API?"
            : "Switch active account & data destination?";

        var dialog = new ChatDialog(title, width: 520);
        dialog.AddText($"Destination: {preview.DataDestinationLabel}");
        dialog.AddText(preview.CostAndPrivacySummary);

        if (preview.BlocksAutomaticPaidFallback)
        {
            dialog.AddControl(new Border
            {
                Background = MainWindow.Palette("Blush"),
                BorderBrush = MainWindow.Palette("AccentRose"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 7),
                Child = new TextBlock
                {
                    Text = "Paid API fallback is paused until you explicitly confirm sending conversation context to this paid API profile.",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = MainWindow.Palette("Ink")
                }
            });
        }

        dialog.AddCancel("Stay on current account");
        var confirm = dialog.AddButton("Confirm switch", primary: true);
        confirm.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => confirm.Focus();
        return await dialog.ShowDialog<bool>(owner);
    }

    public static async Task<CodexApprovalDecision> PromptCodexApprovalAsync(
        Window owner,
        CodexApprovalRequest request)
    {
        string kindTitle = request.Kind == CodexApprovalKind.CommandExecution
            ? "Codex approval · Command execution"
            : "Codex approval · File change";

        var dialog = new ChatDialog(kindTitle, width: 560);
        var routeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        routeRow.Children.Add(CreateBadge("Subscription session", highlight: true));
        routeRow.Children.Add(new TextBlock
        {
            Text = "OpenAI Codex app server requested permission in this Work session.",
            FontSize = 12,
            Foreground = MainWindow.Palette("SecondaryInk"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        dialog.AddControl(routeRow);

        if (!string.IsNullOrWhiteSpace(request.Command))
        {
            dialog.AddControl(new Border
            {
                Background = MainWindow.Palette("Sidebar"),
                BorderBrush = MainWindow.Palette("Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8),
                Child = new SelectableTextBlock
                {
                    Text = request.Command,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 12,
                    Foreground = MainWindow.Palette("Ink")
                }
            });
        }

        if (!string.IsNullOrWhiteSpace(request.GrantRoot))
            dialog.AddText($"Requested write scope: {request.GrantRoot}");
        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
            dialog.AddText($"Working directory: {request.WorkingDirectory}");
        if (!string.IsNullOrWhiteSpace(request.Reason))
            dialog.AddText($"Reason: {request.Reason}");

        var cancelTurn = dialog.AddButton("Cancel turn");
        var decline = dialog.AddButton("Decline");
        var approveSession = dialog.AddButton("Approve for session");
        var approveOnce = dialog.AddButton("Approve once", primary: true);

        cancelTurn.Click += (_, _) => dialog.Close(CodexApprovalDecision.Cancel);
        decline.Click += (_, _) => dialog.Close(CodexApprovalDecision.Decline);
        approveSession.Click += (_, _) => dialog.Close(CodexApprovalDecision.AcceptForSession);
        approveOnce.Click += (_, _) => dialog.Close(CodexApprovalDecision.Accept);
        dialog.Opened += (_, _) => approveOnce.Focus();

        return await dialog.ShowDialog<CodexApprovalDecision?>(owner) ?? CodexApprovalDecision.Decline;
    }

    public static async Task ShowClientStatusAndHandoffAsync(
        Window owner,
        ExternalClientManager clientManager,
        ChatConnection connection,
        string? activeWorkspacePath,
        string? initialCustomExecutable = null,
        Func<ChatConnection, CodexStatusSnapshot?, string?, Task>? onCodexSessionUpdated = null)
    {
        string clientKind = connection.Provider is "codex" or "claude-code"
            ? connection.Provider
            : "claude-code";

        var dialog = new ChatDialog(
            $"Client status · {MainWindow.ProviderName(connection.Provider)}",
            width: 580,
            artVariant: KittexArtVariant.TwinSakuraBuds);
        var routeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        routeRow.Children.Add(CreateBadge(ExternalClientManager.GetRouteBadge(connection.AccessKind), highlight: true));
        routeRow.Children.Add(new TextBlock
        {
            Text = DestinationSwitchInspector.FormatDataDestinationLabel(connection),
            FontSize = 12,
            Foreground = MainWindow.Palette("SecondaryInk"),
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        });
        dialog.AddControl(routeRow);

        var exeInput = new TextBox
        {
            Text = initialCustomExecutable ?? "",
            PlaceholderText = clientKind == "codex" ? "codex (or full executable path)" : "claude (or full executable path)",
            MaxLength = 400
        };
        AutomationProperties.SetName(exeInput, "Client executable");

        var statusBox = dialog.AddText("Checking installed client version…");
        var codexDetailsBox = dialog.AddText("");
        codexDetailsBox.IsVisible = connection.Provider == "codex";
        var workspaceBox = dialog.AddText(string.IsNullOrWhiteSpace(activeWorkspacePath)
            ? "Selected workspace: None (select a project with a folder to pass its workspace path)."
            : $"Preserved workspace folder: {activeWorkspacePath}");

        CancellationTokenSource? loginCts = null;

        if (connection.Provider == "codex")
        {
            dialog.AddField("Client executable (optional override)", exeInput);
            var checkBtn = dialog.AddButton("Check version");
            var signOutBtn = dialog.AddButton("Sign out");
            var cancelLoginBtn = dialog.AddButton("Cancel sign-in");
            cancelLoginBtn.IsVisible = false;
            var signInBtn = dialog.AddButton("Sign in with ChatGPT…");
            var inspectAccountBtn = dialog.AddButton("Inspect account & limits", primary: true);

            string? CustomExe() => string.IsNullOrWhiteSpace(exeInput.Text) ? null : exeInput.Text.Trim();

            void SetBusy(bool busy, bool signingIn = false)
            {
                exeInput.IsEnabled = !busy;
                checkBtn.IsEnabled = !busy;
                inspectAccountBtn.IsEnabled = !busy;
                signInBtn.IsEnabled = !busy;
                signOutBtn.IsEnabled = !busy;
                cancelLoginBtn.IsVisible = signingIn;
                cancelLoginBtn.IsEnabled = signingIn;
            }

            async Task ApplySnapshotAsync(CodexStatusSnapshot snapshot)
            {
                var lines = new List<string>
                {
                    $"Account: {snapshot.Account.FormatAccountSummary(includeEmail: true)}",
                    snapshot.RateLimits is not null
                        ? $"Codex limits: {snapshot.RateLimits.FormatSummary()}"
                        : "Codex limits: (not reported for current auth mode)",
                    snapshot.Models.Count > 0
                        ? $"Available Codex models ({snapshot.Models.Count}): {string.Join(", ", snapshot.Models.Take(6).Select(m => m.Model))}{(snapshot.Models.Count > 6 ? "…" : "")}"
                        : "Available Codex models: Sign in with ChatGPT to load your Codex model catalog."
                };
                codexDetailsBox.Text = string.Join("\n", lines);
                codexDetailsBox.IsVisible = true;

                if (onCodexSessionUpdated is not null)
                {
                    string selectedModel = connection.Model;
                    if (string.IsNullOrWhiteSpace(selectedModel) && snapshot.Models.Count > 0)
                    {
                        selectedModel = (snapshot.Models.FirstOrDefault(m => m.IsDefault) ?? snapshot.Models[0]).Model;
                    }

                    var nextLifecycle = !snapshot.Account.IsSignedIn && snapshot.Account.RequiresOpenaiAuth
                        ? SessionLifecycleState.SignedOut
                        : snapshot.RateLimits is { IsQuotaExhausted: true }
                            ? SessionLifecycleState.QuotaExhausted
                            : SessionLifecycleState.Active;

                    string? tier = snapshot.Account.IsSignedIn ? snapshot.Account.FormatEntitlementBadge() : null;
                    connection = connection with
                    {
                        Model = selectedModel,
                        AccountTier = tier,
                        LifecycleState = nextLifecycle
                    };
                    await onCodexSessionUpdated(connection, snapshot, CustomExe());
                }
            }

            async Task RunInspectAccountAsync()
            {
                SetBusy(true);
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await using var client = await CodexAppServerClient.StartAsync(
                        CustomExe(),
                        activeWorkspacePath,
                        cancellationToken: cts.Token);
                    var snapshot = await client.InspectStatusAsync(cts.Token);
                    await ApplySnapshotAsync(snapshot);
                }
                catch (Exception ex)
                {
                    codexDetailsBox.Text = $"Codex app-server account check failed: {ex.Message}";
                    codexDetailsBox.IsVisible = true;
                }
                finally
                {
                    SetBusy(false);
                }
            }

            async Task RunCheckAsync(bool alsoInspectAccount)
            {
                SetBusy(true);
                bool available = false;
                try
                {
                    var report = await clientManager.InspectClientAsync(
                        clientKind,
                        activeWorkspacePath,
                        CustomExe());

                    statusBox.Text = $"{report.StatusMessage}\nMinimum version: {report.MinimumVersion}" +
                                     (report.DetectedVersion is { } v ? $" · Detected: {v}" : "") +
                                     $"\nFallback: {report.FallbackGuidance}";
                    workspaceBox.Text = report.PreservedWorkspacePath is { Length: > 0 } preserved
                        ? $"Preserved workspace folder: {preserved}"
                        : "Preserved workspace folder: (no project root configured)";
                    available = report.Availability == ClientAvailability.Available;
                }
                finally
                {
                    SetBusy(false);
                    inspectAccountBtn.IsEnabled = available;
                    signInBtn.IsEnabled = available;
                    signOutBtn.IsEnabled = available;
                }

                if (alsoInspectAccount && available)
                    await RunInspectAccountAsync();
            }

            checkBtn.Click += async (_, _) => await RunCheckAsync(alsoInspectAccount: false);
            inspectAccountBtn.Click += async (_, _) => await RunInspectAccountAsync();

            signInBtn.Click += async (_, _) =>
            {
                loginCts?.Cancel();
                loginCts?.Dispose();
                loginCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                SetBusy(true, signingIn: true);
                CodexAppServerClient? loginClient = null;
                string? activeLoginId = null;

                void OnCancelClicked(object? s, Avalonia.Interactivity.RoutedEventArgs e)
                {
                    if (loginClient is not null && !string.IsNullOrWhiteSpace(activeLoginId))
                        _ = loginClient.CancelLoginAsync(activeLoginId, CancellationToken.None);
                    loginCts?.Cancel();
                }

                cancelLoginBtn.Click += OnCancelClicked;
                try
                {
                    loginClient = await CodexAppServerClient.StartAsync(
                        CustomExe(),
                        activeWorkspacePath,
                        cancellationToken: loginCts.Token);
                    var challenge = await loginClient.StartChatGptLoginAsync(loginCts.Token);
                    activeLoginId = challenge.LoginId;

                    codexDetailsBox.Text = "Browser opened for managed ChatGPT sign-in. Complete authentication in your browser or click Cancel sign-in…";
                    using var _ = Process.Start(new ProcessStartInfo(challenge.AuthUrl) { UseShellExecute = true });

                    var completion = await loginClient.WaitForLoginCompletionAsync(challenge.LoginId, loginCts.Token);
                    if (!completion.Success)
                    {
                        codexDetailsBox.Text = string.IsNullOrWhiteSpace(completion.ErrorMessage)
                            ? "Managed ChatGPT sign-in did not complete."
                            : $"Managed ChatGPT sign-in failed: {completion.ErrorMessage}";
                        return;
                    }

                    var snapshot = await loginClient.InspectStatusAsync(loginCts.Token);
                    await ApplySnapshotAsync(snapshot);
                }
                catch (OperationCanceledException)
                {
                    codexDetailsBox.Text = "Managed ChatGPT sign-in was cancelled.";
                }
                catch (Exception ex)
                {
                    codexDetailsBox.Text = $"Could not complete managed ChatGPT sign-in: {ex.Message}";
                }
                finally
                {
                    cancelLoginBtn.Click -= OnCancelClicked;
                    if (loginClient is not null)
                        await loginClient.DisposeAsync();
                    SetBusy(false);
                }
            };

            signOutBtn.Click += async (_, _) =>
            {
                SetBusy(true);
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    await using var client = await CodexAppServerClient.StartAsync(
                        CustomExe(),
                        activeWorkspacePath,
                        cancellationToken: cts.Token);
                    await client.LogoutAsync(cts.Token);
                    var snapshot = await client.InspectStatusAsync(cts.Token);
                    connection = connection with
                    {
                        LifecycleState = SessionLifecycleState.SignedOut,
                        AccountTier = null
                    };
                    if (onCodexSessionUpdated is not null)
                        await onCodexSessionUpdated(connection, snapshot, CustomExe());
                    codexDetailsBox.Text = "Signed out of ChatGPT in Codex app server.";
                }
                catch (Exception ex)
                {
                    codexDetailsBox.Text = $"Could not sign out of Codex app server: {ex.Message}";
                }
                finally
                {
                    SetBusy(false);
                }
            };

            dialog.Closing += (_, _) =>
            {
                loginCts?.Cancel();
                loginCts?.Dispose();
                loginCts = null;
            };
            dialog.Opened += async (_, _) => await RunCheckAsync(alsoInspectAccount: true);
        }
        else if (connection.Provider == "claude-code")
        {
            dialog.AddField("Client executable (optional override)", exeInput);
            var checkBtn = dialog.AddButton("Check version");
            var launchBtn = dialog.AddButton("Open Claude Code handoff", primary: true);

            async Task RunCheckAsync()
            {
                checkBtn.IsEnabled = launchBtn.IsEnabled = false;
                try
                {
                    var report = await clientManager.InspectClientAsync(
                        clientKind,
                        activeWorkspacePath,
                        string.IsNullOrWhiteSpace(exeInput.Text) ? null : exeInput.Text.Trim());

                    statusBox.Text = $"{report.StatusMessage}\nMinimum version: {report.MinimumVersion}" +
                                     (report.DetectedVersion is { } v ? $" · Detected: {v}" : "") +
                                     $"\nFallback: {report.FallbackGuidance}";
                    workspaceBox.Text = report.PreservedWorkspacePath is { Length: > 0 } preserved
                        ? $"Preserved workspace folder: {preserved}"
                        : "Preserved workspace folder: (no project root configured)";
                    launchBtn.IsEnabled = report.Availability == ClientAvailability.Available;
                }
                finally
                {
                    checkBtn.IsEnabled = true;
                }
            }

            checkBtn.Click += async (_, _) => await RunCheckAsync();
            launchBtn.Click += (_, _) =>
            {
                var descriptor = ExternalClientManager.BuildClaudeCodeHandoffLaunch(activeWorkspacePath, exeInput.Text);
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = descriptor.ExecutablePath,
                        UseShellExecute = false
                    };
                    if (!string.IsNullOrWhiteSpace(descriptor.WorkingDirectory) && Directory.Exists(descriptor.WorkingDirectory))
                        psi.WorkingDirectory = descriptor.WorkingDirectory;
                    foreach (var arg in descriptor.Arguments)
                        psi.ArgumentList.Add(arg);
                    using var _ = Process.Start(psi);
                    dialog.Close();
                }
                catch (Exception ex)
                {
                    statusBox.Text = $"Could not launch '{descriptor.ExecutablePath}': {ex.Message}";
                }
            };

            dialog.Opened += async (_, _) => await RunCheckAsync();
        }
        else if (connection.AccessKind == ConnectionAccessKind.ExternalHandoff &&
                 !string.IsNullOrWhiteSpace(connection.EndpointBaseUrl))
        {
            statusBox.Text = $"This connection hands off to the first-party consumer web experience ({connection.EndpointBaseUrl}).";
            var openBrowser = dialog.AddButton("Open in browser ↗", primary: true);
            openBrowser.Click += (_, _) =>
            {
                try
                {
                    using var _ = Process.Start(new ProcessStartInfo(connection.EndpointBaseUrl) { UseShellExecute = true });
                    dialog.Close();
                }
                catch (Exception ex)
                {
                    statusBox.Text = $"Could not open browser: {ex.Message}";
                }
            };
        }

        dialog.AddCancel("Close");
        await dialog.ShowDialog(owner);
    }

    public static async Task<ProjectEditorInput?> ShowProjectEditorAsync(
        Window owner,
        WorkspaceProject? existing)
    {
        var dialog = new ChatDialog(existing is null ? "Create project workspace" : "Edit project workspace", width: 520);
        var nameInput = new TextBox
        {
            Text = existing?.Name ?? "",
            MaxLength = 120,
            PlaceholderText = "For example, Kittex Release Engineering"
        };
        var rootInput = new TextBox
        {
            Text = existing?.RootPath ?? "",
            MaxLength = 500,
            PlaceholderText = "Optional folder path confined for Explorer & FTS search"
        };
        var browseBtn = new Button { Content = "Browse…", Margin = new Thickness(6, 0, 0, 0) };
        browseBtn.Classes.Add("quiet");
        var rootRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        rootRow.Children.Add(rootInput);
        Grid.SetColumn(browseBtn, 1);
        rootRow.Children.Add(browseBtn);

        var instructionsInput = new TextBox
        {
            Text = existing?.Instructions ?? "",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 96,
            MaxHeight = 180,
            MaxLength = 8000,
            PlaceholderText = "Project-specific instructions included automatically on non-private threads…"
        };

        AutomationProperties.SetName(nameInput, "Project name");
        AutomationProperties.SetName(rootInput, "Workspace root folder");
        AutomationProperties.SetName(instructionsInput, "Project instructions");

        dialog.AddField("Project name", nameInput);
        dialog.AddField("Granted workspace folder (optional)", rootRow);
        dialog.AddField("Project instructions", instructionsInput);
        var errorText = dialog.AddText("");
        errorText.IsVisible = false;

        browseBtn.Click += async (_, _) =>
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Select workspace folder",
                AllowMultiple = false
            });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { Length: > 0 } localFolder)
                rootInput.Text = localFolder;
        };

        if (existing is not null)
        {
            var deleteBtn = dialog.AddButton("Delete project");
            deleteBtn.Click += (_, _) => dialog.Close(new ProjectEditorInput(existing.Name, existing.RootPath, existing.Instructions, DeleteRequested: true));
        }

        dialog.AddCancel();
        var saveBtn = dialog.AddButton(existing is null ? "Create project" : "Save changes", primary: true);
        saveBtn.Click += (_, _) =>
        {
            string trimmedName = (nameInput.Text ?? "").Trim();
            if (trimmedName.Length == 0)
            {
                errorText.Text = "Enter a project name.";
                errorText.IsVisible = true;
                nameInput.Focus();
                return;
            }

            string cleanedRoot = WorkspaceStore.StripSurroundingQuotes(rootInput.Text);
            string? rawRoot = string.IsNullOrWhiteSpace(cleanedRoot) ? null : cleanedRoot;
            try
            {
                ProviderRoutingHelper.ValidateProjectRootNotFile(rawRoot);
            }
            catch (WorkspaceException ex)
            {
                errorText.Text = ex.Message;
                errorText.IsVisible = true;
                rootInput.Focus();
                return;
            }

            dialog.Close(new ProjectEditorInput(trimmedName, rawRoot, instructionsInput.Text ?? ""));
        };

        dialog.Opened += (_, _) => nameInput.Focus();
        return await dialog.ShowDialog<ProjectEditorInput?>(owner);
    }

    public static async Task<LibraryItem?> PickSharedLibraryItemAsync(
        Window owner,
        IReadOnlyList<LibraryItemUsage> usages,
        string? activeProjectId = null)
    {
        var dialog = new ChatDialog("Attach reusable shared library original", width: 560);
        dialog.AddText("Shared library items are stored once by SHA-256 hash and referenced across projects with zero duplicate bytes.");

        var list = new ListBox
        {
            MaxHeight = 280,
            Background = MainWindow.Palette("Card"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        foreach (var usage in usages)
        {
            var item = usage.Item;
            bool alreadyInActive = activeProjectId is not null && usage.ProjectIds.Contains(activeProjectId, StringComparer.Ordinal);
            string projectsLine = usage.ProjectNames.Count == 0
                ? "Not currently attached to any project"
                : $"Referenced in: {string.Join(", ", usage.ProjectNames)}" +
                  (usage.SavedDuplicateBytes > 0 ? $" · saved {ChatAttachmentValidator.FormatSize(usage.SavedDuplicateBytes)}" : "");

            var titleRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            titleRow.Children.Add(new TextBlock
            {
                Text = item.FileName,
                FontWeight = FontWeight.SemiBold,
                FontSize = 13,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            if (alreadyInActive)
                titleRow.Children.Add(CreateBadge("Already in this project"));
            else if (usage.ProjectIds.Count > 0)
                titleRow.Children.Add(CreateBadge($"Shared ({usage.ProjectIds.Count})", highlight: true));

            var row = new StackPanel { Spacing = 2 };
            row.Children.Add(titleRow);
            row.Children.Add(new TextBlock
            {
                Text = $"{item.MediaType} · {ChatAttachmentValidator.FormatSize(item.ByteLength)} · sha256 {item.Sha256[..12]}…",
                FontSize = 11,
                Foreground = MainWindow.Palette("SecondaryInk")
            });
            row.Children.Add(new TextBlock
            {
                Text = projectsLine,
                FontSize = 11,
                Foreground = MainWindow.Palette("SecondaryInk"),
                TextWrapping = TextWrapping.Wrap
            });
            list.Items.Add(new ListBoxItem { Tag = item, Content = row });
        }

        if (list.Items.Count > 0)
        {
            int preferredIdx = 0;
            for (int i = 0; i < usages.Count; i++)
            {
                if (activeProjectId is null || !usages[i].ProjectIds.Contains(activeProjectId, StringComparer.Ordinal))
                {
                    preferredIdx = i;
                    break;
                }
            }
            list.SelectedIndex = preferredIdx;
        }

        dialog.AddField("Library originals", list);
        dialog.AddCancel();
        var attach = dialog.AddButton("Attach to project", primary: true);
        attach.IsEnabled = list.SelectedItem is not null;
        list.SelectionChanged += (_, _) => attach.IsEnabled = list.SelectedItem is not null;
        list.DoubleTapped += (_, _) =>
        {
            if ((list.SelectedItem as ListBoxItem)?.Tag is LibraryItem chosen)
                dialog.Close(chosen);
        };
        attach.Click += (_, _) => dialog.Close((list.SelectedItem as ListBoxItem)?.Tag as LibraryItem);
        return await dialog.ShowDialog<LibraryItem?>(owner);
    }

    public static async Task<IReadOnlyList<string>?> SelectProjectAssetsForTurnAsync(
        Window owner,
        IReadOnlyList<WorkspaceAsset> projectAssets,
        IReadOnlySet<string> currentlySelectedIds)
    {
        var dialog = new ChatDialog("Include project files in next message", width: 540);
        dialog.AddText("Select workspace assets from the active project. Private threads send ONLY explicitly selected assets.");

        var checks = new List<(WorkspaceAsset Asset, CheckBox Check)>();
        var panel = new StackPanel { Spacing = 6 };
        foreach (var asset in projectAssets)
        {
            var cb = new CheckBox
            {
                IsChecked = currentlySelectedIds.Contains(asset.Id),
                IsEnabled = asset.HealthStatus != AssetHealthStatus.MissingExternal
            };
            var content = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(CreateBadge(asset.DisplayLabel));
            content.Children.Add(new TextBlock
            {
                Text = $"{asset.FileName} (v{asset.CurrentRevisionNumber}, {ChatAttachmentValidator.FormatSize(asset.ByteLength)})" +
                       (asset.HealthStatus == AssetHealthStatus.MissingExternal ? " · Missing external file" : ""),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            cb.Content = content;
            checks.Add((asset, cb));
            panel.Children.Add(cb);
        }

        if (projectAssets.Count == 0)
            dialog.AddText("This project has no imported copies, external links, or shared library files yet.");
        else
            dialog.AddControl(panel);

        dialog.AddCancel();
        var apply = dialog.AddButton("Apply selection", primary: true);
        apply.Click += (_, _) =>
        {
            var selected = checks.Where(c => c.Check.IsChecked == true).Select(c => c.Asset.Id).ToArray();
            dialog.Close(selected);
        };
        return await dialog.ShowDialog<IReadOnlyList<string>?>(owner);
    }

    public static async Task ShowAssetRevisionsDialogAsync(
        Window owner,
        WorkspaceAsset asset,
        IReadOnlyList<FileRevision> revisions)
    {
        var dialog = new ChatDialog(
            $"Revisions · {asset.FileName}",
            width: 540,
            artVariant: KittexArtVariant.CamelliaBranch);
        dialog.AddText($"{asset.DisplayLabel} · Current status: {WorkspaceFormatters.FormatHealthStatus(asset.HealthStatus)} · SHA-256: {asset.CurrentSha256}");

        var stack = new StackPanel { Spacing = 6 };
        foreach (var rev in revisions)
        {
            var card = new Border
            {
                Background = MainWindow.Palette("Card"),
                BorderBrush = MainWindow.Palette("Rule"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 6),
                Child = new TextBlock
                {
                    Text = $"Revision v{rev.RevisionNumber} · {ChatAttachmentValidator.FormatSize(rev.ByteLength)}\nSHA-256: {rev.Sha256}\nPath: {rev.RecordedPath}",
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            stack.Children.Add(card);
        }

        dialog.AddControl(stack);
        dialog.AddCancel("Close");
        await dialog.ShowDialog(owner);
    }

    public static async Task<string?> ShowRelinkAssetDialogAsync(
        Window owner,
        WorkspaceAsset asset,
        Func<string, Task<IReadOnlyList<string>>> scanCandidatesAsync,
        string? defaultScanRoot = null)
    {
        var dialog = new ChatDialog($"Relink moved file · {asset.FileName}", width: 580);
        dialog.AddText($"Last recorded path: {asset.ResolvedPath}\nExpected SHA-256: {asset.CurrentSha256}");

        string initialScanDir = !string.IsNullOrWhiteSpace(defaultScanRoot) && Directory.Exists(defaultScanRoot)
            ? defaultScanRoot
            : Path.GetDirectoryName(asset.ResolvedPath) ?? "";

        var scanDirInput = new TextBox
        {
            Text = initialScanDir,
            PlaceholderText = "Folder to scan for matching SHA-256…"
        };
        var browseFolderBtn = new Button { Content = "Folder…", Margin = new Thickness(6, 0, 0, 0) };
        browseFolderBtn.Classes.Add("quiet");
        var scanBtn = new Button { Content = "Scan by hash", Margin = new Thickness(6, 0, 0, 0) };
        scanBtn.Classes.Add("quiet");

        var scanRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };
        scanRow.Children.Add(scanDirInput);
        Grid.SetColumn(browseFolderBtn, 1);
        scanRow.Children.Add(browseFolderBtn);
        Grid.SetColumn(scanBtn, 2);
        scanRow.Children.Add(scanBtn);
        dialog.AddField("Scan directory for moved file", scanRow);

        var candidatesBox = new ListBox
        {
            MinHeight = 72,
            MaxHeight = 160,
            Background = MainWindow.Palette("Card"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        dialog.AddField("Hash-matched candidates (double-click to relink)", candidatesBox);

        var targetFileInput = new TextBox
        {
            PlaceholderText = "Selected replacement file path…"
        };
        var pickFileBtn = new Button { Content = "Pick file…", Margin = new Thickness(6, 0, 0, 0) };
        pickFileBtn.Classes.Add("quiet");
        var targetRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        targetRow.Children.Add(targetFileInput);
        Grid.SetColumn(pickFileBtn, 1);
        targetRow.Children.Add(pickFileBtn);
        dialog.AddField("New file path", targetRow);

        var statusLabel = dialog.AddText("");
        statusLabel.IsVisible = false;

        async Task RunScanAsync()
        {
            string cleanedDir = WorkspaceStore.StripSurroundingQuotes(scanDirInput.Text);
            if (string.IsNullOrWhiteSpace(cleanedDir))
                return;
            scanBtn.IsEnabled = false;
            try
            {
                var found = await scanCandidatesAsync(cleanedDir);
                candidatesBox.Items.Clear();
                foreach (var c in found)
                    candidatesBox.Items.Add(new ListBoxItem { Tag = c, Content = new TextBlock { Text = c, FontSize = 11, TextWrapping = TextWrapping.Wrap } });

                if (found.Count > 0)
                {
                    candidatesBox.SelectedIndex = 0;
                    targetFileInput.Text = found[0];
                    statusLabel.Text = $"Found {found.Count} file(s) matching SHA-256.";
                }
                else
                {
                    statusLabel.Text = "No files in that folder matched the recorded SHA-256. Choose another folder or pick a replacement file directly.";
                }

                statusLabel.IsVisible = true;
            }
            catch (Exception ex)
            {
                statusLabel.Text = ex.Message;
                statusLabel.IsVisible = true;
            }
            finally
            {
                scanBtn.IsEnabled = true;
            }
        }

        browseFolderBtn.Click += async (_, _) =>
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Choose folder to scan" });
            if (folders.Count > 0 && folders[0].TryGetLocalPath() is { Length: > 0 } dir)
            {
                scanDirInput.Text = dir;
                await RunScanAsync();
            }
        };

        pickFileBtn.Click += async (_, _) =>
        {
            var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "Select moved file" });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { Length: > 0 } file)
                targetFileInput.Text = file;
        };

        candidatesBox.SelectionChanged += (_, _) =>
        {
            if (candidatesBox.SelectedItem is ListBoxItem { Tag: string candidatePath })
                targetFileInput.Text = candidatePath;
        };
        candidatesBox.DoubleTapped += (_, _) =>
        {
            if (candidatesBox.SelectedItem is ListBoxItem { Tag: string candidatePath } && File.Exists(candidatePath))
                dialog.Close(candidatePath);
        };

        scanBtn.Click += async (_, _) => await RunScanAsync();

        dialog.AddCancel();
        var relinkBtn = dialog.AddButton("Relink file", primary: true);
        relinkBtn.Click += (_, _) =>
        {
            string cleanedTarget = WorkspaceStore.StripSurroundingQuotes(targetFileInput.Text);
            if (string.IsNullOrWhiteSpace(cleanedTarget))
            {
                statusLabel.Text = "Select a hash-matched candidate or choose a replacement file path first.";
                statusLabel.IsVisible = true;
                targetFileInput.Focus();
                return;
            }

            if (!File.Exists(cleanedTarget))
            {
                statusLabel.Text = $"File '{cleanedTarget}' does not exist.";
                statusLabel.IsVisible = true;
                targetFileInput.Focus();
                return;
            }

            dialog.Close(cleanedTarget);
        };

        dialog.Opened += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(initialScanDir) && Directory.Exists(initialScanDir))
                await RunScanAsync();
        };

        return await dialog.ShowDialog<string?>(owner);
    }

    public static async Task ShowLibrarySharingTrialDialogAsync(
        Window owner,
        Func<Task<LibrarySharingOverview>> loadOverviewAsync,
        Func<string, Task> recordObservationAsync,
        Func<string, Task<string>> exportReportAsync,
        WorkspaceProject? activeProject)
    {
        var dialog = new ChatDialog("Cross-project file sharing, link & copy log", width: 640, maxHeight: 700);
        dialog.AddText("Tracks how shared library originals (0 duplicate bytes across projects), isolated project copies, and live external links behave across projects.");

        var summaryBadges = new WrapPanel { Orientation = Orientation.Horizontal };
        dialog.AddControl(summaryBadges);

        var librarySummaryText = dialog.AddText("");
        var eventsList = new ListBox
        {
            MinHeight = 140,
            MaxHeight = 220,
            Background = MainWindow.Palette("Card"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        dialog.AddField("Recorded sharing, link & copy events", eventsList);

        var noteInput = new TextBox
        {
            PlaceholderText = activeProject is not null
                ? $"Record an observation for {activeProject.Name} or cross-project sharing…"
                : "Record a cross-project sharing, link, or copy observation…",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 52,
            MaxLength = 1500
        };
        dialog.AddField("Add trial observation note", noteInput);
        var statusText = dialog.AddText("");
        statusText.IsVisible = false;

        async Task RefreshUiAsync()
        {
            var overview = await loadOverviewAsync();
            summaryBadges.Children.Clear();
            summaryBadges.Children.Add(CreateBadge($"{overview.TotalProjects} project(s)"));
            summaryBadges.Children.Add(CreateBadge($"{overview.CrossProjectSharedOriginalsCount}/{overview.SharedLibraryOriginalsCount} shared across 2+ projects", highlight: overview.CrossProjectSharedOriginalsCount > 0));
            summaryBadges.Children.Add(CreateBadge($"{ChatAttachmentValidator.FormatSize(overview.TotalDeduplicatedBytesSaved)} deduplicated"));
            summaryBadges.Children.Add(CreateBadge($"{overview.ProjectCopyCount} copy · {overview.ExternalLinkCount} link"));

            if (overview.LibraryUsage.Count == 0)
            {
                librarySummaryText.Text = "Shared library originals: none yet. Import a file with ‘+ Shared library…’ in Project A and attach it with ‘Reuse library…’ in Project B to verify zero-duplication sharing.";
            }
            else
            {
                librarySummaryText.Text = "Shared library originals:\n" + string.Join("\n",
                    overview.LibraryUsage.Select(u =>
                    {
                        string where = u.ProjectNames.Count == 0 ? "(unattached)" : string.Join(", ", u.ProjectNames);
                        return $"• {u.Item.FileName} ({ChatAttachmentValidator.FormatSize(u.Item.ByteLength)}) → {where}";
                    }));
            }

            eventsList.Items.Clear();
            foreach (var ev in overview.TrialEvents)
            {
                var stack = new StackPanel { Spacing = 2 };
                var topRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                topRow.Children.Add(CreateBadge(ev.LinkModeLabel, highlight: ev.EventKind == "library_shared_across_projects"));
                string title = string.IsNullOrWhiteSpace(ev.FileName)
                    ? ev.ProjectName
                    : $"{ev.ProjectName} · {ev.FileName}";
                topRow.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 12, VerticalAlignment = VerticalAlignment.Center });
                stack.Children.Add(topRow);
                stack.Children.Add(new TextBlock
                {
                    Text = ev.BehaviorSummary,
                    FontSize = 11,
                    Foreground = MainWindow.Palette("SecondaryInk"),
                    TextWrapping = TextWrapping.Wrap
                });
                eventsList.Items.Add(new ListBoxItem { Tag = ev, Content = stack });
            }
        }

        var recordBtn = dialog.AddButton("Record note", primary: true);
        var exportMdBtn = dialog.AddButton("Export Markdown…");
        var exportJsonBtn = dialog.AddButton("Export JSON…");
        dialog.AddCancel("Close");

        recordBtn.Click += async (_, _) =>
        {
            string note = (noteInput.Text ?? "").Trim();
            if (note.Length == 0)
            {
                statusText.Text = "Enter an observation note before recording.";
                statusText.IsVisible = true;
                return;
            }

            await recordObservationAsync(note);
            noteInput.Clear();
            statusText.Text = "Trial observation recorded.";
            statusText.IsVisible = true;
            await RefreshUiAsync();
        };

        async Task SaveExportAsync(string format, string ext)
        {
            string report = await exportReportAsync(format);
            var saveFile = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Export sharing & link/copy trial report ({format})",
                SuggestedFileName = $"kittex-library-trial.{ext}",
                DefaultExtension = ext
            });
            if (saveFile is not null)
            {
                await using var stream = await saveFile.OpenWriteAsync();
                stream.SetLength(0);
                byte[] bytes = System.Text.Encoding.UTF8.GetBytes(report);
                await stream.WriteAsync(bytes);
                statusText.Text = $"Exported trial report ({format.ToUpperInvariant()}).";
                statusText.IsVisible = true;
            }
        }

        exportMdBtn.Click += async (_, _) => await SaveExportAsync("markdown", "md");
        exportJsonBtn.Click += async (_, _) => await SaveExportAsync("json", "json");
        dialog.Opened += async (_, _) => await RefreshUiAsync();
        await dialog.ShowDialog(owner);
    }

    public static async Task ShowOutboundContextPreviewDialogAsync(
        Window owner,
        OutboundContextPreview preview)
    {
        var dialog = new ChatDialog("Outbound request context preview", width: 620, maxHeight: 680);

        var headerBadges = new WrapPanel { Orientation = Orientation.Horizontal };
        headerBadges.Children.Add(CreateBadge(preview.IsPrivateThread ? "Private thread · isolated" : "Project thread", highlight: preview.IsPrivateThread));
        headerBadges.Children.Add(CreateBadge($"~{preview.EstimatedTokens:N0} tokens · {ChatAttachmentValidator.FormatSize(preview.EstimatedBytes)}"));
        dialog.AddControl(headerBadges);

        dialog.AddText($"Destination: {preview.DestinationLabel}");
        dialog.AddText(string.IsNullOrWhiteSpace(preview.IncludedInstructions)
            ? "Project instructions: (none included)"
            : $"Project instructions:\n{preview.IncludedInstructions}");

        string assetsSummary = preview.IncludedAssets.Count == 0
            ? "Included workspace assets: none"
            : "Included workspace assets:\n" + string.Join("\n", preview.IncludedAssets.Select(a => $"• [{a.DisplayLabel}] {a.FileName} ({ChatAttachmentValidator.FormatSize(a.ByteLength)})"));
        dialog.AddText(assetsSummary);

        string memoriesSummary = preview.IncludedMemories.Count == 0
            ? "Included memories: none"
            : "Included memories:\n" + string.Join("\n", preview.IncludedMemories.Select(m => $"• [{WorkspaceFormatters.FormatMemoryScope(m.Scope)}] {m.FactText} (source: {m.SourceLabel})"));
        dialog.AddText(memoriesSummary);

        if (preview.OmittedItems.Count > 0)
        {
            string omittedSummary = "Omitted or isolated items:\n" +
                                    string.Join("\n", preview.OmittedItems.Select(o => $"• {o.ItemKind} ({o.ItemLabel}): {o.Reason}"));
            dialog.AddText(omittedSummary);
        }

        var payloadViewer = new TextBox
        {
            Text = preview.SerializedPayloadPreview,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 160,
            FontFamily = new FontFamily("Consolas, monospace"),
            FontSize = 11,
            Background = MainWindow.Palette("Card")
        };
        AutomationProperties.SetName(payloadViewer, "Serialized outbound payload preview");
        dialog.AddField("Payload envelope preview", payloadViewer);

        dialog.AddCancel("Close");
        await dialog.ShowDialog(owner);
    }
}
