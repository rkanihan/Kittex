using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Kittex.Core;

namespace Kittex.Desktop;

internal sealed record McpServerEditorInput(
    string DisplayName,
    McpTransportKind TransportKind,
    bool UseBuiltInFixture,
    string? Command,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    string? EndpointUrl,
    string? BearerToken,
    string RequestedProtocolVersion,
    bool EnableInActiveProject);

internal sealed record CloudConnectorEditorInput(
    string DisplayName,
    string EndpointBaseUrl,
    string? AuthorizationEndpoint,
    string? TokenEndpoint,
    string? RevocationEndpoint,
    string ClientId,
    bool EnableInActiveProject);

internal enum PluginManifestDecision
{
    Cancel = 0,
    RegisterDisabled = 1,
    RegisterAndEnable = 2
}

internal sealed record ConnectorPickerSelection(
    ExternalCitationRecord? CitedResource = null,
    bool OpenInPreview = false,
    string? InsertedPromptText = null);

internal sealed class ConnectorManagementDialogHandles
{
    public required ChatDialog Dialog { get; init; }
    public required TabControl Tabs { get; init; }
    public required StackPanel McpCardsPanel { get; init; }
    public required StackPanel PluginCardsPanel { get; init; }
    public required StackPanel CloudCardsPanel { get; init; }
    public required Button AddMcpServerButton { get; init; }
    public required Button InspectPluginManifestButton { get; init; }
    public required Button AddCloudConnectorButton { get; init; }
    public required Func<Task> RefreshAsync { get; init; }
}

internal static class ConnectorDialogs
{
    public static string FormatMcpTransportLabel(McpTransportKind kind) => kind switch
    {
        McpTransportKind.Stdio => "Local stdio",
        McpTransportKind.StreamableHttp => "Streamable HTTP",
        _ => "MCP"
    };

    public static (string Label, bool Highlight) FormatMcpStatusBadge(McpServerStatus status) => status switch
    {
        McpServerStatus.Connected => ("Connected", true),
        McpServerStatus.AuthRequired => ("Auth required", true),
        McpServerStatus.Faulted => ("Server crashed", true),
        McpServerStatus.Revoked => ("Access revoked", false),
        _ => ("Disconnected", false)
    };

    public static (string Label, bool Highlight) FormatPluginHostBadge(
        PluginRegistrationRecord registration,
        PluginRuntimeStatusSnapshot? runtimeSnapshot)
    {
        if (runtimeSnapshot is { IsHostRunning: true, CurrentHostPid: > 0 and int livePid })
            return ($"Isolated host · PID {livePid.ToString(CultureInfo.InvariantCulture)}", true);

        if (registration.Status == PluginStatus.Faulted)
            return ("Host crashed", true);

        return ("Stopped", false);
    }

    public static (string Label, bool Highlight) FormatCloudLifecycleBadge(CloudConnectorLifecycleState state) => state switch
    {
        CloudConnectorLifecycleState.Active => ("Connected", true),
        CloudConnectorLifecycleState.ConsentPending => ("Consent pending", false),
        CloudConnectorLifecycleState.ReconsentRequired => ("Scope upgrade needed", true),
        CloudConnectorLifecycleState.Revoked => ("Access revoked", false),
        CloudConnectorLifecycleState.Expired => ("Session expired", true),
        CloudConnectorLifecycleState.Faulted => ("Connection error", true),
        _ => ("Disconnected", false)
    };

    public static (string Title, string Description) DescribeOAuthScope(string scope) =>
        scope.Trim().ToLowerInvariant() switch
        {
            PilotCloudScopes.FilesRead => (
                "Read cloud files (files.read)",
                "List cloud files and cite read-only file snapshots inside enabled projects."),
            PilotCloudScopes.FilesWrite => (
                "Write back approved revisions (files.write)",
                "Save approved document revisions back to cloud files using optimistic version checks (If-Match) that preserve both versions on conflict."),
            _ => (scope.Trim(), $"Grant '{scope.Trim()}' permission to this cloud connector.")
        };

    // ==================== 1. Plugin Manifest Disclosure Dialog ====================

    public static ChatDialog CreatePluginManifestDisclosureDialog(
        PluginManifestDocument manifest,
        WorkspaceProject? activeProject,
        bool alreadyRegistered = false)
    {
        ArgumentNullException.ThrowIfNull(manifest);

        var dialog = new ChatDialog($"Plugin manifest · {manifest.DisplayName}", width: 560, maxHeight: 680);

        var topBadges = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        topBadges.Children.Add(WorkspaceDialogs.CreateBadge(manifest.SchemaVersion, highlight: true));
        topBadges.Children.Add(WorkspaceDialogs.CreateBadge($"v{manifest.Version}"));
        topBadges.Children.Add(WorkspaceDialogs.CreateBadge("Isolated worker host"));
        dialog.AddControl(topBadges);

        if (!string.IsNullOrWhiteSpace(manifest.Description))
            dialog.AddText(manifest.Description);

        // Publisher identity card
        var publisherStack = new StackPanel { Spacing = 4 };
        var pubHeader = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        pubHeader.Children.Add(new TextBlock
        {
            Text = manifest.Publisher.Name,
            FontWeight = FontWeight.SemiBold,
            FontSize = 13,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        pubHeader.Children.Add(WorkspaceDialogs.CreateBadge(
            manifest.Publisher.Verified ? "Verified publisher" : "Unverified publisher",
            highlight: manifest.Publisher.Verified));
        publisherStack.Children.Add(pubHeader);

        var pubMetaParts = new List<string>();
        if (!string.IsNullOrWhiteSpace(manifest.Publisher.Domain))
            pubMetaParts.Add($"Domain: {manifest.Publisher.Domain}");
        if (!string.IsNullOrWhiteSpace(manifest.Publisher.Contact))
            pubMetaParts.Add($"Contact: {manifest.Publisher.Contact}");
        pubMetaParts.Add($"Plugin ID: {manifest.Id}");
        publisherStack.Children.Add(new SelectableTextBlock
        {
            Text = string.Join(" · ", pubMetaParts),
            FontSize = 11.5,
            Foreground = MainWindow.Palette("SecondaryInk"),
            TextWrapping = TextWrapping.Wrap
        });

        var publisherCard = new Border
        {
            Name = "PluginManifestPublisherCard",
            Background = MainWindow.Palette("Sidebar"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(12, 9),
            Child = publisherStack
        };
        AutomationProperties.SetName(publisherCard, $"Publisher {manifest.Publisher.Name}");
        dialog.AddField("Publisher", publisherCard);

        // Requested capabilities disclosure card
        var capsStack = new StackPanel { Name = "PluginManifestCapabilitiesList", Spacing = 7 };
        if (manifest.CapabilityDisclosures.Count == 0)
        {
            capsStack.Children.Add(new TextBlock
            {
                Text = "No capabilities requested. This plugin cannot expose tools, read files, or access the network.",
                FontSize = 12,
                Foreground = MainWindow.Palette("SecondaryInk"),
                TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            foreach (var disclosure in manifest.CapabilityDisclosures)
            {
                var itemStack = new StackPanel { Spacing = 2 };
                var titleRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                titleRow.Children.Add(new TextBlock
                {
                    Text = disclosure.Title,
                    FontWeight = FontWeight.SemiBold,
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                });
                titleRow.Children.Add(WorkspaceDialogs.CreateBadge(disclosure.Capability));
                itemStack.Children.Add(titleRow);
                itemStack.Children.Add(new TextBlock
                {
                    Text = disclosure.Description,
                    FontSize = 11.5,
                    Foreground = MainWindow.Palette("SecondaryInk"),
                    TextWrapping = TextWrapping.Wrap
                });
                capsStack.Children.Add(itemStack);
            }
        }

        var capsCard = new Border
        {
            Name = "PluginManifestCapabilitiesCard",
            Background = MainWindow.Palette("Card"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(12, 9),
            Child = capsStack
        };
        AutomationProperties.SetName(capsCard, "Requested plugin capabilities");
        dialog.AddField("Requested capabilities", capsCard);

        var declaredStatsBlock = new TextBlock
        {
            Text = $"Declared surface: {manifest.DeclaredTools.Count} tool(s) · {manifest.DeclaredResources.Count} resource(s) · {manifest.DeclaredPrompts.Count} prompt(s). " +
                   "Plugins run inside an isolated Kittex.PluginHost worker process only while enabled and stop immediately when disabled.",
            FontSize = 11.5,
            Foreground = MainWindow.Palette("SecondaryInk"),
            TextWrapping = TextWrapping.Wrap
        };
        declaredStatsBlock.Classes.Add("tabular");
        dialog.AddControl(declaredStatsBlock);

        if (alreadyRegistered)
        {
            var closeBtn = dialog.AddCancel("Close");
            AutomationProperties.SetName(closeBtn, "Close plugin manifest");
        }
        else
        {
            var cancelBtn = dialog.AddButton("Cancel");
            cancelBtn.IsCancel = true;
            cancelBtn.Click += (_, _) => dialog.Close(PluginManifestDecision.Cancel);

            var registerBtn = dialog.AddButton("Register (disabled)", primary: activeProject is null);
            AutomationProperties.SetName(registerBtn, $"Register {manifest.DisplayName} disabled");
            registerBtn.Click += (_, _) => dialog.Close(PluginManifestDecision.RegisterDisabled);

            if (activeProject is not null)
            {
                var enableBtn = dialog.AddButton($"Register & enable in {activeProject.Name}", primary: true);
                AutomationProperties.SetName(enableBtn, $"Register and enable {manifest.DisplayName} in {activeProject.Name}");
                enableBtn.Click += (_, _) => dialog.Close(PluginManifestDecision.RegisterAndEnable);
                dialog.Opened += (_, _) => enableBtn.Focus();
            }
            else
            {
                dialog.Opened += (_, _) => registerBtn.Focus();
            }
        }

        return dialog;
    }

    public static async Task<PluginManifestDecision> ShowPluginManifestDisclosureDialogAsync(
        Window owner,
        PluginManifestDocument manifest,
        WorkspaceProject? activeProject,
        bool alreadyRegistered = false)
    {
        var dialog = CreatePluginManifestDisclosureDialog(manifest, activeProject, alreadyRegistered);
        if (alreadyRegistered)
        {
            await dialog.ShowDialog(owner);
            return PluginManifestDecision.Cancel;
        }

        return await dialog.ShowDialog<PluginManifestDecision?>(owner) ?? PluginManifestDecision.Cancel;
    }

    // ==================== 2. OAuth Scope Consent Dialog ====================

    public static ChatDialog CreateOAuthScopeConsentDialog(
        CloudConnectorRecord connector,
        IReadOnlyList<string> currentScopes,
        IReadOnlyList<string> requestedScopes)
    {
        ArgumentNullException.ThrowIfNull(connector);
        var normCurrent = NormalizeScopes(currentScopes);
        var normRequested = NormalizeScopes(
            requestedScopes.Count > 0 ? requestedScopes : [PilotCloudScopes.FilesRead]);
        var missing = ComputeMissingScopes(normCurrent, normRequested);
        bool isIncremental = normCurrent.Count > 0 && missing.Count > 0;

        string title = isIncremental
            ? $"Additional permission requested · {connector.DisplayName}"
            : $"Connect {connector.DisplayName}";

        var dialog = new ChatDialog(title, width: 540, maxHeight: 660, artVariant: KittexArtVariant.StarJasmineVine);

        var originRow = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        originRow.Children.Add(WorkspaceDialogs.CreateBadge("OAuth 2.0 + PKCE", highlight: true));
        originRow.Children.Add(WorkspaceDialogs.CreateBadge(connector.EndpointOrigin));
        if (!string.IsNullOrWhiteSpace(connector.AccountLabel))
            originRow.Children.Add(WorkspaceDialogs.CreateBadge(connector.AccountLabel));
        dialog.AddControl(originRow);

        dialog.AddText(isIncremental
            ? $"Writing revisions back to “{connector.DisplayName}” requires expanding your OAuth scope. Cancelling keeps your existing read-only access intact."
            : $"Review the permissions requested for “{connector.DisplayName}” before continuing to provider-hosted sign-in.");

        if (normCurrent.Count > 0)
        {
            var existingWrap = new WrapPanel { Name = "OAuthExistingScopesPanel", Orientation = Orientation.Horizontal };
            foreach (string scope in normCurrent)
                existingWrap.Children.Add(WorkspaceDialogs.CreateBadge(scope));
            dialog.AddField("Currently granted", existingWrap);
        }

        var scopesToHighlight = missing.Count > 0 ? missing : normRequested;
        var requestedStack = new StackPanel { Name = "OAuthRequestedScopesPanel", Spacing = 7 };
        foreach (string scope in normRequested)
        {
            bool isNewlyRequested = scopesToHighlight.Contains(scope, StringComparer.OrdinalIgnoreCase);
            var (scopeTitle, scopeDesc) = DescribeOAuthScope(scope);
            var rowStack = new StackPanel { Spacing = 2 };
            var head = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            head.Children.Add(new TextBlock
            {
                Text = scopeTitle,
                FontWeight = FontWeight.SemiBold,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });
            head.Children.Add(WorkspaceDialogs.CreateBadge(
                isNewlyRequested && isIncremental ? "New permission" : scope,
                highlight: isNewlyRequested));
            rowStack.Children.Add(head);
            rowStack.Children.Add(new TextBlock
            {
                Text = scopeDesc,
                FontSize = 11.5,
                Foreground = MainWindow.Palette("SecondaryInk"),
                TextWrapping = TextWrapping.Wrap
            });
            requestedStack.Children.Add(rowStack);
        }

        var scopesCard = new Border
        {
            Background = MainWindow.Palette("Card"),
            BorderBrush = MainWindow.Palette(isIncremental ? "AccentRose" : "Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(12, 9),
            Child = requestedStack
        };
        AutomationProperties.SetName(scopesCard, "Requested OAuth scopes");
        dialog.AddField(isIncremental ? "Permissions after approval" : "Requested permissions", scopesCard);

        dialog.AddControl(new TextBlock
        {
            Text = $"Tokens are stored in your encrypted OS credential vault and bound strictly to {connector.EndpointOrigin}. You can disconnect at any time to revoke local access.",
            FontSize = 11.5,
            Foreground = MainWindow.Palette("SecondaryInk"),
            TextWrapping = TextWrapping.Wrap
        });

        var cancelBtn = dialog.AddButton(isIncremental ? "Keep read-only" : "Cancel");
        cancelBtn.IsCancel = true;
        AutomationProperties.SetName(cancelBtn, "Cancel OAuth scope consent");
        cancelBtn.Click += (_, _) => dialog.Close(false);

        var continueBtn = dialog.AddButton("Continue to sign-in", primary: true);
        AutomationProperties.SetName(continueBtn, "Approve scope request and continue to provider sign-in");
        continueBtn.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => continueBtn.Focus();

        return dialog;
    }

    public static async Task<bool> ShowOAuthScopeConsentDialogAsync(
        Window owner,
        CloudConnectorRecord connector,
        IReadOnlyList<string> currentScopes,
        IReadOnlyList<string> requestedScopes)
    {
        var dialog = CreateOAuthScopeConsentDialog(connector, currentScopes, requestedScopes);
        return await dialog.ShowDialog<bool>(owner);
    }

    // ==================== 3. Cloud Write-Back Unified Diff & Confirmation Dialog ====================

    public static ChatDialog CreateCloudWriteBackPreviewDialog(
        ExternalCitationRecord citation,
        string baseRevisionId,
        string diffText,
        int linesAdded,
        int linesRemoved)
    {
        ArgumentNullException.ThrowIfNull(citation);
        var dialog = new ChatDialog($"Write back to {citation.ProviderLabel}", width: 600, maxHeight: 680);

        var badges = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        badges.Children.Add(WorkspaceDialogs.CreateBadge(citation.ProviderLabel, highlight: true));
        badges.Children.Add(WorkspaceDialogs.CreateBadge($"Base revision · {baseRevisionId}"));
        badges.Children.Add(MainWindow.CreateDiffDeltaBadge(linesAdded, linesRemoved));
        dialog.AddControl(badges);

        dialog.AddText($"Target cloud file: {citation.Title} ({citation.ResourceUri})\n" +
                       "Kittex sends an If-Match version check so any concurrent remote edit is preserved alongside your revision without overwriting.");

        var diffViewer = new TextBox
        {
            Name = "CloudWriteBackDiffViewer",
            Text = string.IsNullOrWhiteSpace(diffText) ? "(No textual line changes)" : diffText,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            MinHeight = 140,
            MaxHeight = 280,
            FontFamily = new FontFamily("Consolas, monospace"),
            FontSize = 11.5,
            Background = MainWindow.Palette("Paper")
        };
        AutomationProperties.SetName(diffViewer, "Proposed cloud write-back unified diff");
        dialog.AddField("Unified diff preview", diffViewer);

        var cancelBtn = dialog.AddButton("Cancel");
        cancelBtn.IsCancel = true;
        cancelBtn.Click += (_, _) => dialog.Close(false);

        var confirmBtn = dialog.AddButton("Write back revision", primary: true);
        AutomationProperties.SetName(confirmBtn, "Confirm and write back revision to cloud connector");
        confirmBtn.Click += (_, _) => dialog.Close(true);
        dialog.Opened += (_, _) => confirmBtn.Focus();

        return dialog;
    }

    public static async Task<bool> ShowCloudWriteBackPreviewDialogAsync(
        Window owner,
        ExternalCitationRecord citation,
        string baseRevisionId,
        string diffText,
        int linesAdded,
        int linesRemoved)
    {
        var dialog = CreateCloudWriteBackPreviewDialog(citation, baseRevisionId, diffText, linesAdded, linesRemoved);
        return await dialog.ShowDialog<bool>(owner);
    }

    // ==================== 4. Add MCP Server & Add Cloud Connector Sub-Dialogs ====================

    public static async Task<McpServerEditorInput?> ShowAddMcpServerDialogAsync(
        Window owner,
        WorkspaceProject? activeProject)
    {
        var dialog = new ChatDialog("Add MCP server", width: 520, maxHeight: 680);
        dialog.AddText("Connect a local stdio MCP server or an origin-bound remote Streamable HTTP server.");

        var nameInput = new TextBox
        {
            PlaceholderText = "For example, Local Docs MCP or Engineering HTTP MCP",
            MaxLength = 120
        };
        AutomationProperties.SetName(nameInput, "MCP server name");

        var transportPicker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var stdioFixtureItem = new ComboBoxItem { Content = "Local stdio · Built-in MCP fixture server", Tag = "stdio_fixture" };
        var stdioCustomItem = new ComboBoxItem { Content = "Local stdio · Custom command", Tag = "stdio_custom" };
        var httpItem = new ComboBoxItem { Content = "Streamable HTTP · Remote endpoint", Tag = "http" };
        transportPicker.Items.Add(stdioFixtureItem);
        transportPicker.Items.Add(stdioCustomItem);
        transportPicker.Items.Add(httpItem);
        transportPicker.SelectedItem = stdioFixtureItem;
        AutomationProperties.SetName(transportPicker, "MCP transport");

        var cmdInput = new TextBox { PlaceholderText = "Executable (for example, npx or python)", MaxLength = 400 };
        AutomationProperties.SetName(cmdInput, "Stdio command executable");
        var argsInput = new TextBox { PlaceholderText = "Optional space-separated arguments", MaxLength = 500 };
        AutomationProperties.SetName(argsInput, "Stdio command arguments");
        var workDirInput = new TextBox { PlaceholderText = "Optional working directory", MaxLength = 400 };
        AutomationProperties.SetName(workDirInput, "Stdio working directory");

        var endpointInput = new TextBox { PlaceholderText = "https://mcp.example.com/mcp", MaxLength = 400 };
        AutomationProperties.SetName(endpointInput, "Streamable HTTP endpoint URL");
        var tokenInput = new TextBox { PasswordChar = '•', PlaceholderText = "Optional Bearer token (stored in Windows Credential Manager)", MaxLength = 900 };
        AutomationProperties.SetName(tokenInput, "Bearer token");

        var protocolPicker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        protocolPicker.Items.Add(new ComboBoxItem { Content = "2025-03-26 (Latest)", Tag = McpProtocolVersions.Latest });
        protocolPicker.Items.Add(new ComboBoxItem { Content = "2024-11-05 (Fallback)", Tag = McpProtocolVersions.Fallback });
        protocolPicker.SelectedIndex = 0;
        AutomationProperties.SetName(protocolPicker, "Requested MCP protocol version");

        var enableToggle = new CheckBox
        {
            Content = activeProject is not null ? $"Enable in {activeProject.Name}" : "Enable when a project is selected",
            IsChecked = true,
            IsVisible = activeProject is not null,
            FontSize = 12
        };

        dialog.AddField("Display name", nameInput);
        dialog.AddField("Transport", transportPicker);
        var cmdField = dialog.AddField("Command executable", cmdInput);
        var argsField = dialog.AddField("Arguments (optional)", argsInput);
        var workDirField = dialog.AddField("Working directory (optional)", workDirInput);
        var endpointField = dialog.AddField("Endpoint URL", endpointInput);
        var tokenField = dialog.AddField("Bearer token (optional)", tokenInput);
        dialog.AddField("Protocol revision", protocolPicker);
        if (activeProject is not null)
            dialog.AddControl(enableToggle);

        var errorLabel = dialog.AddText("");
        errorLabel.Foreground = MainWindow.Palette("AccentRose");
        errorLabel.IsVisible = false;

        string SelectedMode() => (transportPicker.SelectedItem as ComboBoxItem)?.Tag as string ?? "stdio_fixture";

        void SyncFields()
        {
            string mode = SelectedMode();
            cmdField.IsVisible = mode == "stdio_custom";
            argsField.IsVisible = mode == "stdio_custom";
            workDirField.IsVisible = mode == "stdio_custom";
            endpointField.IsVisible = mode == "http";
            tokenField.IsVisible = mode == "http";
            if (string.IsNullOrWhiteSpace(nameInput.Text) && mode == "stdio_fixture")
                nameInput.PlaceholderText = "Built-in MCP Fixture";
        }

        transportPicker.SelectionChanged += (_, _) => SyncFields();
        SyncFields();

        dialog.AddCancel();
        var saveBtn = dialog.AddButton("Save server", primary: true);
        AutomationProperties.SetName(saveBtn, "Save MCP server");
        saveBtn.Click += (_, _) =>
        {
            string mode = SelectedMode();
            string displayName = (nameInput.Text ?? "").Trim();
            if (displayName.Length == 0 && mode == "stdio_fixture")
                displayName = "Built-in MCP Fixture";

            if (displayName.Length == 0)
            {
                errorLabel.Text = "Enter a display name for this MCP server.";
                errorLabel.IsVisible = true;
                nameInput.Focus();
                return;
            }

            if (mode == "stdio_custom" && string.IsNullOrWhiteSpace(cmdInput.Text))
            {
                errorLabel.Text = "Enter an executable command for this stdio MCP server.";
                errorLabel.IsVisible = true;
                cmdInput.Focus();
                return;
            }

            if (mode == "http" && string.IsNullOrWhiteSpace(endpointInput.Text))
            {
                errorLabel.Text = "Enter an HTTP/HTTPS endpoint URL for Streamable HTTP.";
                errorLabel.IsVisible = true;
                endpointInput.Focus();
                return;
            }

            string proto = (protocolPicker.SelectedItem as ComboBoxItem)?.Tag as string ?? McpProtocolVersions.Latest;
            string[] parsedArgs = string.IsNullOrWhiteSpace(argsInput.Text)
                ? []
                : argsInput.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            dialog.Close(new McpServerEditorInput(
                DisplayName: displayName,
                TransportKind: mode == "http" ? McpTransportKind.StreamableHttp : McpTransportKind.Stdio,
                UseBuiltInFixture: mode == "stdio_fixture",
                Command: mode == "stdio_custom" ? cmdInput.Text!.Trim() : null,
                Arguments: parsedArgs,
                WorkingDirectory: mode == "stdio_custom" && !string.IsNullOrWhiteSpace(workDirInput.Text) ? workDirInput.Text.Trim() : null,
                EndpointUrl: mode == "http" ? endpointInput.Text!.Trim() : null,
                BearerToken: mode == "http" && !string.IsNullOrWhiteSpace(tokenInput.Text) ? tokenInput.Text.Trim() : null,
                RequestedProtocolVersion: proto,
                EnableInActiveProject: enableToggle.IsChecked == true));
        };

        dialog.Opened += (_, _) => nameInput.Focus();
        return await dialog.ShowDialog<McpServerEditorInput?>(owner);
    }

    public static async Task<CloudConnectorEditorInput?> ShowAddCloudConnectorDialogAsync(
        Window owner,
        WorkspaceProject? activeProject)
    {
        var dialog = new ChatDialog("Configure cloud file connector", width: 520, maxHeight: 680);
        dialog.AddText("Configure an origin-bound OAuth 2.0 + PKCE cloud-file connector.");

        var nameInput = new TextBox { Text = "Pilot Cloud Files", MaxLength = 120 };
        AutomationProperties.SetName(nameInput, "Connector display name");
        var baseUrlInput = new TextBox { PlaceholderText = "https://files.example.com", MaxLength = 400 };
        AutomationProperties.SetName(baseUrlInput, "Cloud API base URL");
        var clientIdInput = new TextBox { Text = "kittex-desktop", MaxLength = 160 };
        AutomationProperties.SetName(clientIdInput, "OAuth client ID");
        var enableToggle = new CheckBox
        {
            Content = activeProject is not null ? $"Enable in {activeProject.Name}" : "Enable in project",
            IsChecked = true,
            IsVisible = activeProject is not null,
            FontSize = 12
        };

        dialog.AddField("Display name", nameInput);
        dialog.AddField("Endpoint base URL", baseUrlInput);
        dialog.AddField("OAuth client ID", clientIdInput);
        if (activeProject is not null)
            dialog.AddControl(enableToggle);

        var errorLabel = dialog.AddText("");
        errorLabel.Foreground = MainWindow.Palette("AccentRose");
        errorLabel.IsVisible = false;

        dialog.AddCancel();
        var saveBtn = dialog.AddButton("Save connector", primary: true);
        AutomationProperties.SetName(saveBtn, "Save cloud connector");
        saveBtn.Click += (_, _) =>
        {
            string name = (nameInput.Text ?? "").Trim();
            string baseUrl = (baseUrlInput.Text ?? "").Trim().TrimEnd('/');
            string clientId = string.IsNullOrWhiteSpace(clientIdInput.Text) ? "kittex-desktop" : clientIdInput.Text.Trim();

            if (name.Length == 0 || baseUrl.Length == 0 || !Uri.TryCreate(baseUrl, UriKind.Absolute, out _))
            {
                errorLabel.Text = "Enter a display name and valid absolute base URL.";
                errorLabel.IsVisible = true;
                return;
            }

            dialog.Close(new CloudConnectorEditorInput(
                DisplayName: name,
                EndpointBaseUrl: baseUrl,
                AuthorizationEndpoint: $"{baseUrl}/oauth/authorize",
                TokenEndpoint: $"{baseUrl}/oauth/token",
                RevocationEndpoint: $"{baseUrl}/oauth/revoke",
                ClientId: clientId,
                EnableInActiveProject: enableToggle.IsChecked == true));
        };

        dialog.Opened += (_, _) => baseUrlInput.Focus();
        return await dialog.ShowDialog<CloudConnectorEditorInput?>(owner);
    }

    // ==================== 5. Cloud File Browser & Connector Resource/Prompt Picker ====================

    public static async Task<(CloudFileSummary File, bool OpenInPreview)?> ShowCloudFileBrowserDialogAsync(
        Window owner,
        CloudConnectorRecord connector,
        WorkspaceProject project,
        IReadOnlyList<CloudFileSummary> files)
    {
        var dialog = new ChatDialog($"{connector.DisplayName} · Cloud files", width: 580, maxHeight: 660);
        dialog.AddText($"Select a file from “{connector.DisplayName}” to cite in “{project.Name}”.");

        var listBox = new ListBox
        {
            Name = "CloudConnectorFilesList",
            MinHeight = 150,
            MaxHeight = 280,
            Background = MainWindow.Palette("Card"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        AutomationProperties.SetName(listBox, "Cloud connector files");

        foreach (var file in files)
        {
            var stack = new StackPanel { Spacing = 2 };
            var row = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new TextBlock
            {
                Text = file.Name,
                FontWeight = FontWeight.SemiBold,
                FontSize = 12.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0)
            });
            row.Children.Add(WorkspaceDialogs.CreateBadge(file.RevisionId));
            row.Children.Add(WorkspaceDialogs.CreateBadge(ChatAttachmentValidator.FormatSize(file.ByteLength)));
            stack.Children.Add(row);
            if (!string.IsNullOrWhiteSpace(file.Path))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = $"{file.Path} · {file.MediaType}",
                    FontSize = 11,
                    Foreground = MainWindow.Palette("SecondaryInk")
                });
            }

            var item = new ListBoxItem { Tag = file, Content = stack };
            AutomationProperties.SetName(item, $"{file.Name} ({file.RevisionId})");
            listBox.Items.Add(item);
        }

        if (listBox.Items.Count > 0)
            listBox.SelectedIndex = 0;

        dialog.AddField(files.Count == 0 ? "No files returned by cloud connector" : $"Available files ({files.Count})", listBox);

        dialog.AddCancel("Close");
        var citeBtn = dialog.AddButton("Cite in message");
        var previewBtn = dialog.AddButton("Cite & open in Preview", primary: true);
        citeBtn.IsEnabled = listBox.SelectedItem is not null;
        previewBtn.IsEnabled = listBox.SelectedItem is not null;

        listBox.SelectionChanged += (_, _) =>
        {
            bool hasSel = listBox.SelectedItem is not null;
            citeBtn.IsEnabled = hasSel;
            previewBtn.IsEnabled = hasSel;
        };

        citeBtn.Click += (_, _) =>
        {
            if ((listBox.SelectedItem as ListBoxItem)?.Tag is CloudFileSummary sel)
                dialog.Close((sel, false));
        };
        previewBtn.Click += (_, _) =>
        {
            if ((listBox.SelectedItem as ListBoxItem)?.Tag is CloudFileSummary sel)
                dialog.Close((sel, true));
        };
        listBox.DoubleTapped += (_, _) =>
        {
            if ((listBox.SelectedItem as ListBoxItem)?.Tag is CloudFileSummary sel)
                dialog.Close((sel, true));
        };

        return await dialog.ShowDialog<(CloudFileSummary, bool)?>(owner);
    }

    public static async Task<ConnectorPickerSelection?> ShowConnectorResourcePickerDialogAsync(
        Window owner,
        WorkspaceProject project,
        ConnectorRuntimeManager runtime,
        string? threadId,
        Action? onOpenManageConnectors = null)
    {
        var dialog = new ChatDialog($"Add from connectors & MCP · {project.Name}", width: 620, maxHeight: 680);
        dialog.AddText("Cite an external MCP, plugin, or cloud resource in this message, or insert a reusable MCP prompt template.");

        var tabs = new TabControl { Name = "ConnectorResourcePickerTabs" };
        AutomationProperties.SetName(tabs, "External resources and prompts");

        var resourcesList = new ListBox
        {
            Name = "DiscoveredExternalResourcesList",
            MinHeight = 180,
            MaxHeight = 290,
            Background = MainWindow.Palette("Card"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        AutomationProperties.SetName(resourcesList, "Discovered MCP, plugin and cloud resources");

        var promptsList = new ListBox
        {
            Name = "DiscoveredPromptsList",
            MinHeight = 140,
            MaxHeight = 220,
            Background = MainWindow.Palette("Card"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6)
        };
        AutomationProperties.SetName(promptsList, "Discovered MCP and plugin prompts");

        var promptArgInput = new TextBox
        {
            PlaceholderText = "Optional prompt argument value…",
            FontSize = 12,
            MaxLength = 400
        };
        AutomationProperties.SetName(promptArgInput, "Prompt template argument");

        var resEmptyText = new TextBlock
        {
            Text = "Loading enabled MCP servers, plugins, and cloud connectors…",
            FontSize = 12,
            Foreground = MainWindow.Palette("SecondaryInk"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 6)
        };
        var resTabBody = new StackPanel { Spacing = 6, Margin = new Thickness(0, 6, 0, 0), Children = { resEmptyText, resourcesList } };

        var prmEmptyText = new TextBlock
        {
            Text = "Loading prompt templates…",
            FontSize = 12,
            Foreground = MainWindow.Palette("SecondaryInk"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 6)
        };
        var prmTabBody = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 6, 0, 0),
            Children =
            {
                prmEmptyText,
                promptsList,
                new TextBlock { Text = "Argument value (if prompt accepts an argument)", FontSize = 11.5, Foreground = MainWindow.Palette("SecondaryInk") },
                promptArgInput
            }
        };

        tabs.Items.Add(new TabItem { Header = "Resources & cloud files", Tag = "resources", Content = resTabBody });
        tabs.Items.Add(new TabItem { Header = "Prompt templates", Tag = "prompts", Content = prmTabBody });
        dialog.AddControl(tabs);

        var statusLabel = dialog.AddText("");
        statusLabel.Foreground = MainWindow.Palette("AccentRose");
        statusLabel.IsVisible = false;

        var manageBtn = dialog.AddButton("Manage connectors…");
        dialog.AddCancel("Close");
        var secondaryBtn = dialog.AddButton("Open in Preview");
        var primaryBtn = dialog.AddButton("Cite in message", primary: true);

        void SyncActionButtons()
        {
            bool onPrompts = tabs.SelectedIndex == 1;
            if (onPrompts)
            {
                secondaryBtn.IsVisible = false;
                primaryBtn.Content = "Insert prompt";
                primaryBtn.IsEnabled = promptsList.SelectedItem is not null;
            }
            else
            {
                secondaryBtn.IsVisible = true;
                primaryBtn.Content = "Cite in message";
                bool hasRes = resourcesList.SelectedItem is not null;
                primaryBtn.IsEnabled = hasRes;
                secondaryBtn.IsEnabled = hasRes;
            }
        }

        tabs.SelectionChanged += (_, _) => SyncActionButtons();
        resourcesList.SelectionChanged += (_, _) => SyncActionButtons();
        promptsList.SelectionChanged += (_, _) =>
        {
            if ((promptsList.SelectedItem as ListBoxItem)?.Tag is DiscoveredMcpPrompt p && p.Arguments.Count > 0)
                promptArgInput.PlaceholderText = $"Value for '{p.Arguments[0].Name}'…";
            SyncActionButtons();
        };

        async Task PopulateCatalogAsync()
        {
            try
            {
                var catalog = await Task.Run(() => runtime.DiscoverProjectCatalogAsync(project.Id, forceRefresh: true));
                var cloudFiles = new List<(CloudConnectorRecord Connector, CloudFileSummary File)>();
                foreach (var conn in runtime.ListEnabledConnectorsForProject(project.Id))
                {
                    if (conn.LifecycleState == CloudConnectorLifecycleState.Active &&
                        conn.GrantedScopes.Contains(PilotCloudScopes.FilesRead, StringComparer.OrdinalIgnoreCase))
                    {
                        try
                        {
                            var listed = await Task.Run(() => runtime.ListCloudFilesAsync(project.Id, conn.Id));
                            foreach (var f in listed)
                                cloudFiles.Add((conn, f));
                        }
                        catch (WorkspaceException)
                        {
                        }
                    }
                }

                resourcesList.Items.Clear();
                foreach (var res in catalog.Resources)
                {
                    var stack = new StackPanel { Spacing = 2 };
                    var row = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    row.Children.Add(WorkspaceDialogs.CreateBadge(res.ProviderLabel, highlight: true));
                    row.Children.Add(new TextBlock
                    {
                        Text = res.Title,
                        FontWeight = FontWeight.SemiBold,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(2, 0, 6, 0)
                    });
                    if (!string.IsNullOrWhiteSpace(res.Revision))
                        row.Children.Add(WorkspaceDialogs.CreateBadge(res.Revision));
                    stack.Children.Add(row);
                    stack.Children.Add(new TextBlock
                    {
                        Text = $"{res.Uri} · {res.MediaType}",
                        FontSize = 11,
                        Foreground = MainWindow.Palette("SecondaryInk")
                    });
                    resourcesList.Items.Add(new ListBoxItem { Tag = res, Content = stack });
                }

                foreach (var (conn, cf) in cloudFiles)
                {
                    var stack = new StackPanel { Spacing = 2 };
                    var row = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    row.Children.Add(WorkspaceDialogs.CreateBadge(conn.DisplayName, highlight: true));
                    row.Children.Add(new TextBlock
                    {
                        Text = cf.Name,
                        FontWeight = FontWeight.SemiBold,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(2, 0, 6, 0)
                    });
                    row.Children.Add(WorkspaceDialogs.CreateBadge(cf.RevisionId));
                    stack.Children.Add(row);
                    stack.Children.Add(new TextBlock
                    {
                        Text = $"cloud://{conn.Id}/files/{cf.FileId} · {ChatAttachmentValidator.FormatSize(cf.ByteLength)}",
                        FontSize = 11,
                        Foreground = MainWindow.Palette("SecondaryInk")
                    });
                    resourcesList.Items.Add(new ListBoxItem { Tag = (conn, cf), Content = stack });
                }

                if (resourcesList.Items.Count > 0)
                {
                    resourcesList.SelectedIndex = 0;
                    resEmptyText.IsVisible = false;
                }
                else
                {
                    resEmptyText.Text = "No enabled MCP, plugin, or cloud resources in this project yet. Open ‘Manage connectors…’ to connect one.";
                    resEmptyText.IsVisible = true;
                }

                promptsList.Items.Clear();
                foreach (var prm in catalog.Prompts)
                {
                    var stack = new StackPanel { Spacing = 2 };
                    var row = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    row.Children.Add(WorkspaceDialogs.CreateBadge(prm.ProviderLabel, highlight: true));
                    row.Children.Add(new TextBlock
                    {
                        Text = prm.Name,
                        FontWeight = FontWeight.SemiBold,
                        FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(2, 0, 6, 0)
                    });
                    stack.Children.Add(row);
                    if (!string.IsNullOrWhiteSpace(prm.Description))
                    {
                        stack.Children.Add(new TextBlock
                        {
                            Text = prm.Description,
                            FontSize = 11,
                            Foreground = MainWindow.Palette("SecondaryInk"),
                            TextWrapping = TextWrapping.Wrap
                        });
                    }
                    promptsList.Items.Add(new ListBoxItem { Tag = prm, Content = stack });
                }

                if (promptsList.Items.Count > 0)
                {
                    promptsList.SelectedIndex = 0;
                    prmEmptyText.IsVisible = false;
                }
                else
                {
                    prmEmptyText.Text = "No prompt templates advertised by enabled MCP servers or plugins in this project.";
                    prmEmptyText.IsVisible = true;
                }

                SyncActionButtons();
            }
            catch (Exception ex)
            {
                statusLabel.Text = ex.Message;
                statusLabel.IsVisible = true;
            }
        }

        async Task ResolveResourceSelectionAsync(bool openPreview)
        {
            if (resourcesList.SelectedItem is not ListBoxItem item)
                return;

            primaryBtn.IsEnabled = false;
            secondaryBtn.IsEnabled = false;
            try
            {
                ExternalCitationRecord citation;
                if (item.Tag is DiscoveredMcpResource mcpRes)
                {
                    citation = string.Equals(mcpRes.SourceKind, "plugin", StringComparison.OrdinalIgnoreCase)
                        ? await Task.Run(() => runtime.ReadPluginResourceAndCiteAsync(project.Id, mcpRes.ProviderId, mcpRes.Uri, threadId: threadId))
                        : await Task.Run(() => runtime.ReadMcpResourceAndCiteAsync(project.Id, mcpRes.ProviderId, mcpRes.Uri, threadId: threadId));
                }
                else if (item.Tag is ValueTuple<CloudConnectorRecord, CloudFileSummary> cloudPair)
                {
                    var read = await Task.Run(() => runtime.ReadCloudFileAndCiteAsync(project.Id, cloudPair.Item1.Id, cloudPair.Item2.FileId, threadId: threadId));
                    citation = read.Citation;
                }
                else
                {
                    return;
                }

                dialog.Close(new ConnectorPickerSelection(CitedResource: citation, OpenInPreview: openPreview));
            }
            catch (Exception ex)
            {
                statusLabel.Text = ex.Message;
                statusLabel.IsVisible = true;
                SyncActionButtons();
            }
        }

        primaryBtn.Click += async (_, _) =>
        {
            if (tabs.SelectedIndex == 1)
            {
                if ((promptsList.SelectedItem as ListBoxItem)?.Tag is not DiscoveredMcpPrompt pickedPrompt)
                    return;

                primaryBtn.IsEnabled = false;
                try
                {
                    Dictionary<string, string>? args = null;
                    string argVal = (promptArgInput.Text ?? "").Trim();
                    if (pickedPrompt.Arguments.Count > 0 && argVal.Length > 0)
                    {
                        args = new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            [pickedPrompt.Arguments[0].Name] = argVal
                        };
                    }

                    var resolved = await Task.Run(() => runtime.GetProjectPromptAsync(project.Id, pickedPrompt.ProviderId, pickedPrompt.Name, args));
                    string joined = string.Join("\n\n", resolved.Messages.Select(static m => m.Text).Where(static t => !string.IsNullOrWhiteSpace(t)));
                    dialog.Close(new ConnectorPickerSelection(InsertedPromptText: joined));
                }
                catch (Exception ex)
                {
                    statusLabel.Text = ex.Message;
                    statusLabel.IsVisible = true;
                    SyncActionButtons();
                }
            }
            else
            {
                await ResolveResourceSelectionAsync(openPreview: false);
            }
        };

        secondaryBtn.Click += async (_, _) => await ResolveResourceSelectionAsync(openPreview: true);
        resourcesList.DoubleTapped += async (_, _) => await ResolveResourceSelectionAsync(openPreview: true);

        manageBtn.Click += (_, _) =>
        {
            dialog.Close(null);
            onOpenManageConnectors?.Invoke();
        };

        SyncActionButtons();
        dialog.Opened += async (_, _) => await PopulateCatalogAsync();
        return await dialog.ShowDialog<ConnectorPickerSelection?>(owner);
    }

    // ==================== 6. Unified 3-Tab Management Dialog (MCP Servers · Plugins · Cloud Connectors) ====================

    public static ConnectorManagementDialogHandles CreateManagementDialog(
        Window owner,
        ConnectorRuntimeManager runtime,
        WorkspaceProject? activeProject,
        string? activeThreadId,
        int initialTabIndex = 0,
        Func<Task<PilotCloudLoopbackServer>>? ensureDemoCloudServerAsync = null,
        Func<ExternalCitationRecord, bool, Task>? onCitationCreatedAsync = null,
        Action<string, NoticeSeverity>? onSurfaceNotice = null,
        Func<CloudConnectorRecord, IReadOnlyList<string>, Task<CloudConnectorRecord?>>? runOAuthFlowOverride = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        var dialog = new ChatDialog("Connectors, plugins & MCP", width: 660, maxHeight: 720);
        dialog.AddText(activeProject is not null
            ? $"Manage local and remote MCP servers, isolated plugins, and cloud-file connectors. Toggle which integrations are enabled in “{activeProject.Name}”."
            : "Manage local and remote MCP servers, isolated plugins, and cloud-file connectors. Select a project workspace to enable project-scoped tools and resources.");

        var statusBannerText = new SelectableTextBlock
        {
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetLiveSetting(statusBannerText, AutomationLiveSetting.Polite);
        var statusBannerDismiss = new Button
        {
            Content = "×",
            FontSize = 13,
            Padding = new Thickness(5, 1),
            MinHeight = 0,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusBannerDismiss.Classes.Add("quiet");
        AutomationProperties.SetName(statusBannerDismiss, "Dismiss dialog status message");

        var statusBannerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        statusBannerGrid.Children.Add(statusBannerText);
        Grid.SetColumn(statusBannerDismiss, 1);
        statusBannerGrid.Children.Add(statusBannerDismiss);

        var statusBanner = new Border
        {
            Name = "ConnectorsDialogStatusBanner",
            IsVisible = false,
            Background = MainWindow.Palette("Blush"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 6),
            Child = statusBannerGrid
        };
        statusBannerDismiss.Click += (_, _) => statusBanner.IsVisible = false;
        dialog.AddControl(statusBanner);

        void ShowInlineStatus(string message, bool isWarningOrError = false)
        {
            statusBannerText.Text = message;
            statusBanner.Background = MainWindow.Palette(isWarningOrError ? "Blush" : "Sidebar");
            statusBanner.BorderBrush = MainWindow.Palette(isWarningOrError ? "AccentRose" : "Rule");
            statusBanner.IsVisible = true;
        }

        // ---- Tab 1: MCP Servers ----
        var mcpCountLabel = new TextBlock
        {
            FontSize = 12,
            Foreground = MainWindow.Palette("SecondaryInk"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var addMcpBtn = new Button
        {
            Name = "AddMcpServerButton",
            Content = "+ Add MCP Server…",
            FontSize = 12,
            MinHeight = 28,
            Padding = new Thickness(11, 4)
        };
        addMcpBtn.Classes.Add("primary");
        AutomationProperties.SetName(addMcpBtn, "Add MCP server");

        var mcpHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 6) };
        mcpHeader.Children.Add(mcpCountLabel);
        Grid.SetColumn(addMcpBtn, 1);
        mcpHeader.Children.Add(addMcpBtn);

        var mcpCardsPanel = new StackPanel { Name = "McpServersCardsPanel", Spacing = 8 };
        var mcpScroll = new ScrollViewer
        {
            MaxHeight = 360,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = mcpCardsPanel
        };
        var mcpTabRoot = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0), Children = { mcpHeader, mcpScroll } };

        // ---- Tab 2: Plugins ----
        var pluginSummaryLabel = new TextBlock
        {
            Text = "Isolated worker boundary · kittex.plugin.v1",
            FontSize = 12,
            Foreground = MainWindow.Palette("SecondaryInk"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var inspectManifestBtn = new Button
        {
            Name = "InspectPluginManifestButton",
            Content = "+ Inspect Manifest…",
            FontSize = 12,
            MinHeight = 28,
            Padding = new Thickness(11, 4)
        };
        inspectManifestBtn.Classes.Add("primary");
        AutomationProperties.SetName(inspectManifestBtn, "Inspect and register plugin manifest");

        var pluginHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 6) };
        pluginHeader.Children.Add(pluginSummaryLabel);
        Grid.SetColumn(inspectManifestBtn, 1);
        pluginHeader.Children.Add(inspectManifestBtn);

        var pluginCardsPanel = new StackPanel { Name = "PluginsCardsPanel", Spacing = 8 };
        var pluginScroll = new ScrollViewer
        {
            MaxHeight = 360,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = pluginCardsPanel
        };
        var pluginTabRoot = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0), Children = { pluginHeader, pluginScroll } };

        // ---- Tab 3: Cloud Connectors ----
        var cloudSummaryLabel = new TextBlock
        {
            Text = "OAuth 2.0 + PKCE · Origin-bound vault credentials",
            FontSize = 12,
            Foreground = MainWindow.Palette("SecondaryInk"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var startDemoCloudBtn = new Button
        {
            Name = "StartPilotDemoConnectorButton",
            Content = "Add local pilot demo",
            FontSize = 12,
            MinHeight = 28,
            Padding = new Thickness(10, 4),
            Margin = new Thickness(0, 0, 6, 0),
            IsVisible = ensureDemoCloudServerAsync is not null
        };
        startDemoCloudBtn.Classes.Add("quiet");
        AutomationProperties.SetName(startDemoCloudBtn, "Add local pilot cloud connector demo");

        var addCloudBtn = new Button
        {
            Name = "AddCloudConnectorButton",
            Content = "+ Configure Connector…",
            FontSize = 12,
            MinHeight = 28,
            Padding = new Thickness(11, 4)
        };
        addCloudBtn.Classes.Add("primary");
        AutomationProperties.SetName(addCloudBtn, "Configure cloud file connector");

        var cloudHeaderActions = new StackPanel { Orientation = Orientation.Horizontal, Children = { startDemoCloudBtn, addCloudBtn } };
        var cloudHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 4, 0, 6) };
        cloudHeader.Children.Add(cloudSummaryLabel);
        Grid.SetColumn(cloudHeaderActions, 1);
        cloudHeader.Children.Add(cloudHeaderActions);

        var cloudCardsPanel = new StackPanel { Name = "CloudConnectorsCardsPanel", Spacing = 8 };
        var cloudScroll = new ScrollViewer
        {
            MaxHeight = 360,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            Content = cloudCardsPanel
        };
        var cloudTabRoot = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 0), Children = { cloudHeader, cloudScroll } };

        var tabs = new TabControl
        {
            Name = "ConnectorsManagementTabs",
            Padding = new Thickness(0, 2, 0, 0),
            SelectedIndex = Math.Clamp(initialTabIndex, 0, 2)
        };
        AutomationProperties.SetName(tabs, "Connectors, plugins and MCP categories");
        tabs.Items.Add(new TabItem { Name = "McpServersTab", Header = "MCP Servers", Tag = "mcp", Content = mcpTabRoot });
        tabs.Items.Add(new TabItem { Name = "PluginsTab", Header = "Plugins", Tag = "plugins", Content = pluginTabRoot });
        tabs.Items.Add(new TabItem { Name = "CloudConnectorsTab", Header = "Cloud Connectors", Tag = "cloud", Content = cloudTabRoot });
        dialog.AddControl(tabs);

        var closeBtn = dialog.AddCancel("Close");
        AutomationProperties.SetName(closeBtn, "Close connectors dialog");

        var discoveredCountsByServer = new Dictionary<string, (int Tools, int Resources, int Prompts)>(StringComparer.Ordinal);

        async Task RefreshAllTabsAsync()
        {
            var servers = await Task.Run(() => runtime.Store.ListMcpServers());
            var plugins = await Task.Run(() => runtime.Store.ListPluginRegistrations());
            var connectors = await Task.Run(() => runtime.Store.ListCloudConnectors());

            var mcpEnabledMap = new Dictionary<string, bool>(StringComparer.Ordinal);
            var pluginEnabledMap = new Dictionary<string, bool>(StringComparer.Ordinal);
            var cloudEnabledMap = new Dictionary<string, bool>(StringComparer.Ordinal);
            var pluginRuntimeMap = new Dictionary<string, PluginRuntimeStatusSnapshot>(StringComparer.Ordinal);

            await Task.Run(() =>
            {
                if (activeProject is not null)
                {
                    foreach (var s in servers)
                        mcpEnabledMap[s.Id] = runtime.Store.IsMcpServerEnabledForProject(activeProject.Id, s.Id);
                    foreach (var p in plugins)
                        pluginEnabledMap[p.Id] = runtime.Store.IsPluginEnabledForProject(activeProject.Id, p.Id);
                    foreach (var c in connectors)
                        cloudEnabledMap[c.Id] = runtime.Store.IsConnectorEnabledForProject(activeProject.Id, c.Id);
                }

                foreach (var p in plugins)
                    pluginRuntimeMap[p.Id] = runtime.Plugins.GetPluginStatus(p.Id);
            });

            foreach (var s in servers.Where(static s => s.Status == McpServerStatus.Connected))
            {
                if (!discoveredCountsByServer.ContainsKey(s.Id) && runtime.McpServers.HasActiveSession(s.Id))
                {
                    try
                    {
                        var snap = await Task.Run(() => runtime.McpServers.DiscoverServerCatalogAsync(s.Id));
                        discoveredCountsByServer[s.Id] = (snap.Tools.Count, snap.Resources.Count, snap.Prompts.Count);
                    }
                    catch
                    {
                    }
                }
            }

            // Render MCP Servers
            mcpCountLabel.Text = servers.Count == 0
                ? "No MCP servers configured yet"
                : $"{servers.Count} server{(servers.Count == 1 ? "" : "s")} configured";
            mcpCardsPanel.Children.Clear();
            if (servers.Count == 0)
            {
                mcpCardsPanel.Children.Add(BuildEmptyStateCard(
                    "No MCP servers added yet",
                    "Connect a local stdio MCP server or an authenticated Streamable HTTP server to expose tools, cited resources, and reusable prompts in your selected project."));
            }
            else
            {
                foreach (var server in servers)
                {
                    var captured = server;
                    var (statusLabel, highlightStatus) = FormatMcpStatusBadge(captured.Status);
                    string protoRev = !string.IsNullOrWhiteSpace(captured.NegotiatedProtocolVersion)
                        ? $"MCP {captured.NegotiatedProtocolVersion}"
                        : $"MCP {captured.RequestedProtocolVersion}";

                    var badges = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    badges.Children.Add(new TextBlock
                    {
                        Text = captured.DisplayName,
                        FontWeight = FontWeight.SemiBold,
                        FontSize = 13,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0)
                    });
                    badges.Children.Add(WorkspaceDialogs.CreateBadge(FormatMcpTransportLabel(captured.TransportKind)));
                    badges.Children.Add(WorkspaceDialogs.CreateBadge(protoRev));
                    badges.Children.Add(WorkspaceDialogs.CreateBadge(statusLabel, highlight: highlightStatus));

                    var actions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    bool isConnected = captured.Status == McpServerStatus.Connected;
                    var connectToggleBtn = new Button
                    {
                        Content = isConnected ? "Disconnect" : "Connect",
                        FontSize = 11.5,
                        MinHeight = 26,
                        Padding = new Thickness(10, 3),
                        Margin = new Thickness(0, 0, 5, 0)
                    };
                    connectToggleBtn.Classes.Add(isConnected ? "quiet" : "primary");
                    AutomationProperties.SetName(connectToggleBtn, $"{(isConnected ? "Disconnect" : "Connect")} {captured.DisplayName}");
                    connectToggleBtn.Click += async (_, _) =>
                    {
                        connectToggleBtn.IsEnabled = false;
                        try
                        {
                            if (isConnected)
                            {
                                await Task.Run(() => runtime.DisconnectMcpServerAsync(captured.Id, markRevoked: true));
                                discoveredCountsByServer.Remove(captured.Id);
                                string msg = $"Disconnected “{captured.DisplayName}” and cleared local credentials.";
                                ShowInlineStatus(msg, isWarningOrError: true);
                                onSurfaceNotice?.Invoke(msg, NoticeSeverity.Warning);
                            }
                            else
                            {
                                var connected = await Task.Run(() => runtime.ConnectMcpServerAsync(captured.Id));
                                var snap = await Task.Run(() => runtime.McpServers.DiscoverServerCatalogAsync(connected.Id, forceRefresh: true));
                                discoveredCountsByServer[connected.Id] = (snap.Tools.Count, snap.Resources.Count, snap.Prompts.Count);
                                ShowInlineStatus($"Connected “{connected.DisplayName}” (MCP {connected.NegotiatedProtocolVersion}).");
                            }
                        }
                        catch (Exception ex)
                        {
                            ShowInlineStatus(ex.Message, isWarningOrError: true);
                            onSurfaceNotice?.Invoke(ex.Message, NoticeSeverity.Warning);
                        }
                        finally
                        {
                            await RefreshAllTabsAsync();
                        }
                    };
                    actions.Children.Add(connectToggleBtn);

                    var removeBtn = new Button
                    {
                        Content = "Remove",
                        FontSize = 11.5,
                        MinHeight = 26,
                        Padding = new Thickness(8, 3)
                    };
                    removeBtn.Classes.Add("quiet");
                    AutomationProperties.SetName(removeBtn, $"Remove {captured.DisplayName}");
                    removeBtn.Click += async (_, _) =>
                    {
                        removeBtn.IsEnabled = false;
                        try
                        {
                            await Task.Run(() => runtime.DisconnectMcpServerAsync(captured.Id, markRevoked: true));
                            await Task.Run(() => runtime.Store.DeleteMcpServer(captured.Id));
                            discoveredCountsByServer.Remove(captured.Id);
                            ShowInlineStatus($"Removed “{captured.DisplayName}”.");
                        }
                        catch (Exception ex)
                        {
                            ShowInlineStatus(ex.Message, isWarningOrError: true);
                        }
                        finally
                        {
                            await RefreshAllTabsAsync();
                        }
                    };
                    actions.Children.Add(removeBtn);

                    var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    topRow.Children.Add(badges);
                    Grid.SetColumn(actions, 1);
                    topRow.Children.Add(actions);

                    var metaParts = new List<string>();
                    if (discoveredCountsByServer.TryGetValue(captured.Id, out var counts))
                        metaParts.Add($"{counts.Tools} tools · {counts.Resources} resources · {counts.Prompts} prompts");
                    if (captured.TransportKind == McpTransportKind.StreamableHttp && !string.IsNullOrWhiteSpace(captured.EndpointOrigin))
                        metaParts.Add(captured.EndpointOrigin);
                    else if (captured.TransportKind == McpTransportKind.Stdio)
                        metaParts.Add(string.IsNullOrWhiteSpace(captured.Command) ? "Built-in stdio worker" : Path.GetFileName(captured.Command));

                    var bottomGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    bottomGrid.Children.Add(new TextBlock
                    {
                        Text = string.Join(" · ", metaParts),
                        FontSize = 11.5,
                        Foreground = MainWindow.Palette("SecondaryInk"),
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap
                    });

                    if (activeProject is not null)
                    {
                        var projToggle = new CheckBox
                        {
                            Content = $"Enable in {activeProject.Name}",
                            IsChecked = mcpEnabledMap.GetValueOrDefault(captured.Id),
                            FontSize = 11.5,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        AutomationProperties.SetName(projToggle, $"Enable {captured.DisplayName} in {activeProject.Name}");
                        projToggle.Click += async (_, _) =>
                        {
                            bool target = projToggle.IsChecked == true;
                            await Task.Run(() => runtime.Store.SetProjectMcpBinding(activeProject.Id, captured.Id, target));
                            ShowInlineStatus($"{(target ? "Enabled" : "Disabled")} “{captured.DisplayName}” in {activeProject.Name}.");
                        };
                        Grid.SetColumn(projToggle, 1);
                        bottomGrid.Children.Add(projToggle);
                    }

                    var cardStack = new StackPanel { Spacing = 6, Children = { topRow, bottomGrid } };
                    if (captured.Status is McpServerStatus.Faulted or McpServerStatus.AuthRequired &&
                        !string.IsNullOrWhiteSpace(captured.LastErrorMessage))
                    {
                        cardStack.Children.Add(new SelectableTextBlock
                        {
                            Text = captured.LastErrorMessage,
                            FontSize = 11.5,
                            Foreground = MainWindow.Palette("AccentRose"),
                            TextWrapping = TextWrapping.Wrap
                        });
                    }

                    var cardBorder = new Border
                    {
                        Tag = captured,
                        Background = MainWindow.Palette("Card"),
                        BorderBrush = MainWindow.Palette(captured.Status is McpServerStatus.Faulted or McpServerStatus.AuthRequired ? "AccentRose" : "Rule"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(12, 9),
                        Child = cardStack
                    };
                    AutomationProperties.SetName(cardBorder, $"MCP server {captured.DisplayName}");
                    mcpCardsPanel.Children.Add(cardBorder);
                }
            }

            // Render Plugins
            pluginCardsPanel.Children.Clear();
            if (plugins.Count == 0)
            {
                pluginCardsPanel.Children.Add(BuildEmptyStateCard(
                    "No external plugins registered",
                    "Select ‘+ Inspect Manifest…’ to review a kittex.plugin.v1 manifest’s publisher identity and requested capabilities before registering."));
            }
            else
            {
                foreach (var reg in plugins)
                {
                    var captured = reg;
                    pluginRuntimeMap.TryGetValue(captured.Id, out var snap);
                    var (hostLabel, hostHighlight) = FormatPluginHostBadge(captured, snap);
                    bool enabledInActive = activeProject is not null && pluginEnabledMap.GetValueOrDefault(captured.Id);
                    bool isRunning = snap?.IsHostRunning == true;

                    var badges = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    badges.Children.Add(new TextBlock
                    {
                        Text = $"{captured.DisplayName} · v{captured.Version}",
                        FontWeight = FontWeight.SemiBold,
                        FontSize = 13,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0)
                    });
                    badges.Children.Add(WorkspaceDialogs.CreateBadge(
                        captured.PublisherVerified ? $"{captured.PublisherName} · Verified" : $"{captured.PublisherName} · Unverified",
                        highlight: captured.PublisherVerified));
                    badges.Children.Add(WorkspaceDialogs.CreateBadge(captured.SchemaVersion));
                    badges.Children.Add(WorkspaceDialogs.CreateBadge(hostLabel, highlight: hostHighlight));

                    var actions = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    if (activeProject is not null)
                    {
                        bool showDisable = enabledInActive && isRunning && captured.Status == PluginStatus.Enabled;
                        string toggleLabel = showDisable
                            ? "Disable"
                            : (captured.Status == PluginStatus.Faulted ? "Re-enable" : "Enable");
                        var toggleHostBtn = new Button
                        {
                            Content = toggleLabel,
                            FontSize = 11.5,
                            MinHeight = 26,
                            Padding = new Thickness(10, 3),
                            Margin = new Thickness(0, 0, 5, 0)
                        };
                        toggleHostBtn.Classes.Add(showDisable ? "quiet" : "primary");
                        AutomationProperties.SetName(toggleHostBtn, $"{toggleLabel} {captured.DisplayName}");
                        toggleHostBtn.Click += async (_, _) =>
                        {
                            toggleHostBtn.IsEnabled = false;
                            try
                            {
                                if (showDisable)
                                {
                                    await Task.Run(() => runtime.DisablePluginAsync(captured.Id, activeProject.Id));
                                    ShowInlineStatus($"Disabled “{captured.DisplayName}” and stopped its isolated host.");
                                }
                                else
                                {
                                    var started = await Task.Run(() => runtime.EnablePluginInProjectAsync(activeProject.Id, captured.Id));
                                    ShowInlineStatus($"Enabled “{captured.DisplayName}” in isolated host (PID {started.CurrentHostPid}).");
                                }
                            }
                            catch (Exception ex)
                            {
                                ShowInlineStatus(ex.Message, isWarningOrError: true);
                                onSurfaceNotice?.Invoke(ex.Message, NoticeSeverity.Warning);
                            }
                            finally
                            {
                                await RefreshAllTabsAsync();
                            }
                        };
                        actions.Children.Add(toggleHostBtn);
                    }

                    var manifestBtn = new Button
                    {
                        Content = "Manifest…",
                        FontSize = 11.5,
                        MinHeight = 26,
                        Padding = new Thickness(8, 3),
                        Margin = new Thickness(0, 0, 4, 0)
                    };
                    manifestBtn.Classes.Add("quiet");
                    AutomationProperties.SetName(manifestBtn, $"Inspect manifest for {captured.DisplayName}");
                    manifestBtn.Click += async (_, _) =>
                    {
                        try
                        {
                            var parsed = runtime.InspectPluginManifestJson(captured.ManifestJson, captured.ManifestPath);
                            await ShowPluginManifestDisclosureDialogAsync(dialog, parsed, activeProject, alreadyRegistered: true);
                        }
                        catch (Exception ex)
                        {
                            ShowInlineStatus(ex.Message, isWarningOrError: true);
                        }
                    };
                    actions.Children.Add(manifestBtn);

                    var removePluginBtn = new Button
                    {
                        Content = "Remove",
                        FontSize = 11.5,
                        MinHeight = 26,
                        Padding = new Thickness(8, 3)
                    };
                    removePluginBtn.Classes.Add("quiet");
                    AutomationProperties.SetName(removePluginBtn, $"Remove plugin {captured.DisplayName}");
                    removePluginBtn.Click += async (_, _) =>
                    {
                        removePluginBtn.IsEnabled = false;
                        try
                        {
                            await Task.Run(() => runtime.DisablePluginAsync(captured.Id));
                            await Task.Run(() => runtime.Store.DeletePluginRegistration(captured.Id));
                            ShowInlineStatus($"Removed plugin “{captured.DisplayName}”.");
                        }
                        catch (Exception ex)
                        {
                            ShowInlineStatus(ex.Message, isWarningOrError: true);
                        }
                        finally
                        {
                            await RefreshAllTabsAsync();
                        }
                    };
                    actions.Children.Add(removePluginBtn);

                    var topRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    topRow.Children.Add(badges);
                    Grid.SetColumn(actions, 1);
                    topRow.Children.Add(actions);

                    var capPills = new WrapPanel { Orientation = Orientation.Horizontal };
                    if (captured.RequestedCapabilities.Count == 0)
                    {
                        capPills.Children.Add(WorkspaceDialogs.CreateBadge("No capabilities"));
                    }
                    else
                    {
                        foreach (string cap in captured.RequestedCapabilities)
                        {
                            string capTitle = PluginCapabilities.TryGetDisclosure(cap, out var disc) && disc is not null
                                ? disc.Title
                                : cap;
                            capPills.Children.Add(WorkspaceDialogs.CreateBadge(capTitle));
                        }
                    }

                    var cardStack = new StackPanel { Spacing = 6, Children = { topRow, capPills } };
                    if (captured.Status == PluginStatus.Faulted && !string.IsNullOrWhiteSpace(captured.LastErrorMessage))
                    {
                        cardStack.Children.Add(new SelectableTextBlock
                        {
                            Text = captured.LastErrorMessage,
                            FontSize = 11.5,
                            Foreground = MainWindow.Palette("AccentRose"),
                            TextWrapping = TextWrapping.Wrap
                        });
                    }

                    var cardBorder = new Border
                    {
                        Tag = captured,
                        Background = MainWindow.Palette("Card"),
                        BorderBrush = MainWindow.Palette(captured.Status == PluginStatus.Faulted ? "AccentRose" : "Rule"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(12, 9),
                        Child = cardStack
                    };
                    AutomationProperties.SetName(cardBorder, $"Plugin {captured.DisplayName}");
                    pluginCardsPanel.Children.Add(cardBorder);
                }
            }

            // Render Cloud Connectors
            startDemoCloudBtn.IsVisible = ensureDemoCloudServerAsync is not null && connectors.Count == 0;
            cloudCardsPanel.Children.Clear();
            if (connectors.Count == 0)
            {
                cloudCardsPanel.Children.Add(BuildEmptyStateCard(
                    "No cloud-file connectors configured",
                    "Configure an OAuth 2.0 + PKCE cloud-file connector (or add the local pilot demo) to browse, cite, and safely write back cloud documents."));
            }
            else
            {
                foreach (var conn in connectors)
                {
                    var captured = conn;
                    var (stateLabel, stateHighlight) = FormatCloudLifecycleBadge(captured.LifecycleState);
                    bool isActive = captured.LifecycleState == CloudConnectorLifecycleState.Active;
                    bool hasRead = captured.GrantedScopes.Contains(PilotCloudScopes.FilesRead, StringComparer.OrdinalIgnoreCase);
                    bool hasWrite = captured.GrantedScopes.Contains(PilotCloudScopes.FilesWrite, StringComparer.OrdinalIgnoreCase);

                    var badges = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    badges.Children.Add(new TextBlock
                    {
                        Text = captured.DisplayName,
                        FontWeight = FontWeight.SemiBold,
                        FontSize = 13,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0)
                    });
                    badges.Children.Add(WorkspaceDialogs.CreateBadge(captured.EndpointOrigin));
                    badges.Children.Add(WorkspaceDialogs.CreateBadge(stateLabel, highlight: stateHighlight));
                    if (!string.IsNullOrWhiteSpace(captured.AccountLabel))
                        badges.Children.Add(WorkspaceDialogs.CreateBadge(captured.AccountLabel));

                    var scopeWrap = new WrapPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    scopeWrap.Children.Add(new TextBlock
                    {
                        Text = "Granted scopes:",
                        FontSize = 11.5,
                        Foreground = MainWindow.Palette("SecondaryInk"),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0)
                    });
                    if (captured.GrantedScopes.Count == 0)
                    {
                        scopeWrap.Children.Add(WorkspaceDialogs.CreateBadge("None"));
                    }
                    else
                    {
                        foreach (string sc in captured.GrantedScopes)
                            scopeWrap.Children.Add(WorkspaceDialogs.CreateBadge(sc, highlight: true));
                    }

                    var scopeAndProjectRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    scopeAndProjectRow.Children.Add(scopeWrap);
                    if (activeProject is not null)
                    {
                        var enableCheck = new CheckBox
                        {
                            Content = $"Enable in {activeProject.Name}",
                            IsChecked = cloudEnabledMap.GetValueOrDefault(captured.Id),
                            FontSize = 11.5,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        AutomationProperties.SetName(enableCheck, $"Enable {captured.DisplayName} in {activeProject.Name}");
                        enableCheck.Click += async (_, _) =>
                        {
                            bool target = enableCheck.IsChecked == true;
                            await Task.Run(() => runtime.Store.SetProjectConnectorBinding(activeProject.Id, captured.Id, target));
                            ShowInlineStatus($"{(target ? "Enabled" : "Disabled")} “{captured.DisplayName}” in {activeProject.Name}.");
                        };
                        Grid.SetColumn(enableCheck, 1);
                        scopeAndProjectRow.Children.Add(enableCheck);
                    }

                    var actionBar = new WrapPanel { Orientation = Orientation.Horizontal };

                    async Task ExecuteInteractiveConsentAsync(IReadOnlyList<string> targetScopes)
                    {
                        try
                        {
                            CloudConnectorRecord? updated;
                            if (runOAuthFlowOverride is not null)
                            {
                                updated = await runOAuthFlowOverride(captured, targetScopes);
                            }
                            else
                            {
                                updated = await RunInteractiveOAuthConsentFlowAsync(dialog, runtime, captured, targetScopes);
                            }

                            if (updated is not null)
                            {
                                ShowInlineStatus($"Connected “{updated.DisplayName}” ({string.Join(", ", updated.GrantedScopes)}).");
                            }
                        }
                        catch (Exception ex)
                        {
                            ShowInlineStatus(ex.Message, isWarningOrError: true);
                            onSurfaceNotice?.Invoke(ex.Message, NoticeSeverity.Warning);
                        }
                        finally
                        {
                            await RefreshAllTabsAsync();
                        }
                    }

                    if (!isActive || !hasRead)
                    {
                        var connectReadBtn = new Button
                        {
                            Content = "Connect (Read-only)…",
                            FontSize = 11.5,
                            MinHeight = 26,
                            Padding = new Thickness(10, 3),
                            Margin = new Thickness(0, 0, 6, 2)
                        };
                        connectReadBtn.Classes.Add("primary");
                        AutomationProperties.SetName(connectReadBtn, $"Connect {captured.DisplayName} with read-only access");
                        connectReadBtn.Click += async (_, _) => await ExecuteInteractiveConsentAsync([PilotCloudScopes.FilesRead]);
                        actionBar.Children.Add(connectReadBtn);
                    }

                    if (isActive && hasRead && !hasWrite)
                    {
                        var upgradeWriteBtn = new Button
                        {
                            Content = "Request write access…",
                            FontSize = 11.5,
                            MinHeight = 26,
                            Padding = new Thickness(10, 3),
                            Margin = new Thickness(0, 0, 6, 2)
                        };
                        upgradeWriteBtn.Classes.Add("quiet");
                        AutomationProperties.SetName(upgradeWriteBtn, $"Request write scope for {captured.DisplayName}");
                        upgradeWriteBtn.Click += async (_, _) =>
                            await ExecuteInteractiveConsentAsync([PilotCloudScopes.FilesRead, PilotCloudScopes.FilesWrite]);
                        actionBar.Children.Add(upgradeWriteBtn);
                    }

                    if (isActive && hasRead && activeProject is not null)
                    {
                        var browseBtn = new Button
                        {
                            Content = "Browse files…",
                            FontSize = 11.5,
                            MinHeight = 26,
                            Padding = new Thickness(10, 3),
                            Margin = new Thickness(0, 0, 6, 2)
                        };
                        browseBtn.Classes.Add("primary");
                        AutomationProperties.SetName(browseBtn, $"Browse cloud files on {captured.DisplayName}");
                        browseBtn.Click += async (_, _) =>
                        {
                            browseBtn.IsEnabled = false;
                            try
                            {
                                if (!runtime.Store.IsConnectorEnabledForProject(activeProject.Id, captured.Id))
                                    await Task.Run(() => runtime.Store.SetProjectConnectorBinding(activeProject.Id, captured.Id, true));

                                var files = await Task.Run(() => runtime.ListCloudFilesAsync(activeProject.Id, captured.Id));
                                var picked = await ShowCloudFileBrowserDialogAsync(dialog, captured, activeProject, files);
                                if (picked is { } choice)
                                {
                                    var read = await Task.Run(() => runtime.ReadCloudFileAndCiteAsync(
                                        activeProject.Id,
                                        captured.Id,
                                        choice.File.FileId,
                                        threadId: activeThreadId));
                                    if (onCitationCreatedAsync is not null)
                                        await onCitationCreatedAsync(read.Citation, choice.OpenInPreview);

                                    if (choice.OpenInPreview)
                                        dialog.Close();
                                    else
                                        ShowInlineStatus($"Cited “{read.Citation.Title}” ({read.Citation.RemoteRevisionId}) in message.");
                                }
                            }
                            catch (Exception ex)
                            {
                                ShowInlineStatus(ex.Message, isWarningOrError: true);
                                onSurfaceNotice?.Invoke(ex.Message, NoticeSeverity.Warning);
                            }
                            finally
                            {
                                browseBtn.IsEnabled = true;
                                await RefreshAllTabsAsync();
                            }
                        };
                        actionBar.Children.Add(browseBtn);
                    }

                    if (isActive || captured.GrantedScopes.Count > 0)
                    {
                        var disconnectBtn = new Button
                        {
                            Content = "Disconnect",
                            FontSize = 11.5,
                            MinHeight = 26,
                            Padding = new Thickness(9, 3),
                            Margin = new Thickness(0, 0, 6, 2)
                        };
                        disconnectBtn.Classes.Add("quiet");
                        AutomationProperties.SetName(disconnectBtn, $"Disconnect {captured.DisplayName} and revoke local access");
                        disconnectBtn.Click += async (_, _) =>
                        {
                            disconnectBtn.IsEnabled = false;
                            try
                            {
                                await Task.Run(() => runtime.DisconnectCloudConnectorAsync(captured.Id, markRevoked: true));
                                string msg = $"Disconnected “{captured.DisplayName}” and revoked local credentials.";
                                ShowInlineStatus(msg, isWarningOrError: true);
                                onSurfaceNotice?.Invoke(msg, NoticeSeverity.Warning);
                            }
                            catch (Exception ex)
                            {
                                ShowInlineStatus(ex.Message, isWarningOrError: true);
                            }
                            finally
                            {
                                await RefreshAllTabsAsync();
                            }
                        };
                        actionBar.Children.Add(disconnectBtn);
                    }

                    var cardStack = new StackPanel { Spacing = 7, Children = { badges, scopeAndProjectRow, actionBar } };
                    if (captured.LifecycleState == CloudConnectorLifecycleState.Faulted &&
                        !string.IsNullOrWhiteSpace(captured.LastErrorMessage))
                    {
                        cardStack.Children.Add(new SelectableTextBlock
                        {
                            Text = captured.LastErrorMessage,
                            FontSize = 11.5,
                            Foreground = MainWindow.Palette("AccentRose"),
                            TextWrapping = TextWrapping.Wrap
                        });
                    }

                    var cardBorder = new Border
                    {
                        Tag = captured,
                        Background = MainWindow.Palette("Card"),
                        BorderBrush = MainWindow.Palette(captured.LifecycleState == CloudConnectorLifecycleState.Faulted ? "AccentRose" : "Rule"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(12, 9),
                        Child = cardStack
                    };
                    AutomationProperties.SetName(cardBorder, $"Cloud connector {captured.DisplayName}");
                    cloudCardsPanel.Children.Add(cardBorder);
                }
            }
        }

        addMcpBtn.Click += async (_, _) =>
        {
            var input = await ShowAddMcpServerDialogAsync(dialog, activeProject);
            if (input is null)
                return;

            try
            {
                var saved = await Task.Run(() => runtime.SaveMcpServer(
                    id: null,
                    displayName: input.DisplayName,
                    transportKind: input.TransportKind,
                    command: input.UseBuiltInFixture ? null : input.Command,
                    arguments: input.UseBuiltInFixture ? null : input.Arguments,
                    workingDirectory: input.WorkingDirectory,
                    endpointUrl: input.EndpointUrl,
                    bearerToken: input.BearerToken,
                    requestedProtocolVersion: input.RequestedProtocolVersion,
                    projectId: activeProject?.Id,
                    enableInProject: input.EnableInActiveProject));

                ShowInlineStatus($"Saved MCP server “{saved.DisplayName}”. Select Connect to negotiate MCP {saved.RequestedProtocolVersion}.");
            }
            catch (Exception ex)
            {
                ShowInlineStatus(ex.Message, isWarningOrError: true);
            }
            finally
            {
                await RefreshAllTabsAsync();
            }
        };

        inspectManifestBtn.Click += async (_, _) =>
        {
            var picked = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select plugin manifest (kittex.plugin.v1)",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("Plugin manifest JSON") { Patterns = ["*.json"] },
                    FilePickerFileTypes.All
                ]
            });
            if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { Length: > 0 } localPath)
                return;

            try
            {
                var manifest = await Task.Run(() => runtime.InspectPluginManifestFile(localPath));
                var decision = await ShowPluginManifestDisclosureDialogAsync(dialog, manifest, activeProject, alreadyRegistered: false);
                if (decision == PluginManifestDecision.Cancel)
                    return;

                var (reg, _) = await Task.Run(() => runtime.RegisterPluginFromFile(localPath));
                if (decision == PluginManifestDecision.RegisterAndEnable && activeProject is not null)
                {
                    var snap = await Task.Run(() => runtime.EnablePluginInProjectAsync(activeProject.Id, reg.Id));
                    ShowInlineStatus($"Registered and enabled “{reg.DisplayName}” in isolated host (PID {snap.CurrentHostPid}).");
                }
                else
                {
                    ShowInlineStatus($"Registered “{reg.DisplayName}” (disabled — zero host processes running).");
                }
            }
            catch (Exception ex)
            {
                ShowInlineStatus(ex.Message, isWarningOrError: true);
            }
            finally
            {
                await RefreshAllTabsAsync();
            }
        };

        addCloudBtn.Click += async (_, _) =>
        {
            var input = await ShowAddCloudConnectorDialogAsync(dialog, activeProject);
            if (input is null)
                return;

            try
            {
                var saved = await Task.Run(() => runtime.SaveCloudConnector(
                    id: null,
                    displayName: input.DisplayName,
                    endpointBaseUrl: input.EndpointBaseUrl,
                    authorizationEndpoint: input.AuthorizationEndpoint,
                    tokenEndpoint: input.TokenEndpoint,
                    revocationEndpoint: input.RevocationEndpoint,
                    clientId: input.ClientId,
                    projectId: activeProject?.Id,
                    enableInProject: input.EnableInActiveProject));
                ShowInlineStatus($"Saved cloud connector “{saved.DisplayName}”.");
            }
            catch (Exception ex)
            {
                ShowInlineStatus(ex.Message, isWarningOrError: true);
            }
            finally
            {
                await RefreshAllTabsAsync();
            }
        };

        startDemoCloudBtn.Click += async (_, _) =>
        {
            if (ensureDemoCloudServerAsync is null)
                return;

            startDemoCloudBtn.IsEnabled = false;
            try
            {
                var demoServer = await ensureDemoCloudServerAsync();
                var saved = await Task.Run(() => runtime.SaveCloudConnector(
                    id: "pilot-cloud-demo",
                    displayName: "Pilot Cloud Files",
                    endpointBaseUrl: demoServer.BaseUrl,
                    authorizationEndpoint: demoServer.AuthorizationEndpoint,
                    tokenEndpoint: demoServer.TokenEndpoint,
                    revocationEndpoint: demoServer.RevocationEndpoint,
                    clientId: "kittex-desktop",
                    projectId: activeProject?.Id,
                    enableInProject: true));
                ShowInlineStatus($"Added “{saved.DisplayName}” on {saved.EndpointOrigin}. Select ‘Connect (Read-only)…’ to sign in.");
            }
            catch (Exception ex)
            {
                ShowInlineStatus(ex.Message, isWarningOrError: true);
            }
            finally
            {
                startDemoCloudBtn.IsEnabled = true;
                await RefreshAllTabsAsync();
            }
        };

        dialog.Opened += async (_, _) => await RefreshAllTabsAsync();

        return new ConnectorManagementDialogHandles
        {
            Dialog = dialog,
            Tabs = tabs,
            McpCardsPanel = mcpCardsPanel,
            PluginCardsPanel = pluginCardsPanel,
            CloudCardsPanel = cloudCardsPanel,
            AddMcpServerButton = addMcpBtn,
            InspectPluginManifestButton = inspectManifestBtn,
            AddCloudConnectorButton = addCloudBtn,
            RefreshAsync = RefreshAllTabsAsync
        };
    }

    public static async Task<CloudConnectorRecord?> RunInteractiveOAuthConsentFlowAsync(
        Window owner,
        ConnectorRuntimeManager runtime,
        CloudConnectorRecord connector,
        IReadOnlyList<string> requestedScopes)
    {
        bool approved = await ShowOAuthScopeConsentDialogAsync(
            owner,
            connector,
            connector.GrantedScopes,
            requestedScopes);
        if (!approved)
            return null;

        // If connecting to a loopback PilotCloudLoopbackServer (127.0.0.1), complete the PKCE consent handshake cleanly over HTTP.
        if (Uri.TryCreate(connector.AuthorizationEndpoint, UriKind.Absolute, out var authUri) &&
            authUri.IsLoopback)
        {
            var session = runtime.BeginConnectorConsentFlow(connector.Id, requestedScopes);
            try
            {
                using var http = OriginCredentialGuard.CreateOriginBoundHttpClient();
                string sep = session.AuthorizationUrl.Contains('?', StringComparison.Ordinal) ? "&" : "?";
                string approveUrl = $"{session.AuthorizationUrl}{sep}approve=1&account={Uri.EscapeDataString("pilot-user@example.com")}";
                using var resp = await http.GetAsync(approveUrl);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync();
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    string? code = doc.RootElement.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == System.Text.Json.JsonValueKind.String
                        ? codeEl.GetString()
                        : null;
                    string? state = doc.RootElement.TryGetProperty("state", out var stateEl) && stateEl.ValueKind == System.Text.Json.JsonValueKind.String
                        ? stateEl.GetString()
                        : null;
                    if (!string.IsNullOrWhiteSpace(code))
                    {
                        return await runtime.CompleteConnectorConsentFlowAsync(session.SessionId, code, state);
                    }
                }
            }
            catch
            {
                try { runtime.CancelConnectorConsentFlow(session.SessionId); } catch { }
                throw;
            }
        }

        // General external provider-hosted OAuth flow with ephemeral loopback listener + browser launch
        using var callbackListener = new TcpListener(IPAddress.Loopback, 0);
        callbackListener.Start();
        int callbackPort = ((IPEndPoint)callbackListener.LocalEndpoint).Port;
        string redirectUri = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{callbackPort}/oauth/callback");

        var pendingSession = runtime.BeginConnectorConsentFlow(connector.Id, requestedScopes, redirectUri);
        using var waitCts = new CancellationTokenSource();

        var waitDialog = new ChatDialog($"Completing sign-in · {connector.DisplayName}", width: 500, artVariant: KittexArtVariant.StarJasmineVine);
        waitDialog.AddText("Complete provider-hosted consent in your browser, or paste the authorization code below.");
        var manualCodeInput = new TextBox { PlaceholderText = "Authorization code (optional manual fallback)", MaxLength = 512 };
        AutomationProperties.SetName(manualCodeInput, "Authorization code");
        waitDialog.AddField("Authorization code", manualCodeInput);

        string? capturedCode = null;
        string? capturedState = pendingSession.State;

        var cancelBtn = waitDialog.AddButton("Cancel sign-in");
        cancelBtn.IsCancel = true;
        cancelBtn.Click += (_, _) =>
        {
            waitCts.Cancel();
            waitDialog.Close(false);
        };

        var submitCodeBtn = waitDialog.AddButton("Complete sign-in", primary: true);
        submitCodeBtn.IsEnabled = false;
        manualCodeInput.TextChanged += (_, _) => submitCodeBtn.IsEnabled = !string.IsNullOrWhiteSpace(manualCodeInput.Text);
        submitCodeBtn.Click += (_, _) =>
        {
            capturedCode = manualCodeInput.Text?.Trim();
            waitCts.Cancel();
            waitDialog.Close(true);
        };

        _ = Task.Run(async () =>
        {
            try
            {
                using var tcp = await callbackListener.AcceptTcpClientAsync(waitCts.Token);
                await using var stream = tcp.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string? reqLine = await reader.ReadLineAsync(waitCts.Token);
                if (!string.IsNullOrWhiteSpace(reqLine))
                {
                    string[] parts = reqLine.Split(' ');
                    if (parts.Length >= 2 && Uri.TryCreate($"http://127.0.0.1{parts[1]}", UriKind.Absolute, out var cbUri))
                    {
                        var query = ParseQueryStringSimple(cbUri.Query);
                        if (query.TryGetValue("code", out string? qCode) && !string.IsNullOrWhiteSpace(qCode))
                        {
                            capturedCode = qCode;
                            if (query.TryGetValue("state", out string? qState))
                                capturedState = qState;
                        }
                    }
                }

                const string html = "<html><body style='font-family:system-ui;background:#fffcf8;color:#413238;padding:2rem;'><h2>Kittex sign-in complete</h2><p>You can close this tab and return to Kittex.</p></body></html>";
                byte[] bodyBytes = Encoding.UTF8.GetBytes(html);
                byte[] headerBytes = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(headerBytes, waitCts.Token);
                await stream.WriteAsync(bodyBytes, waitCts.Token);
                if (!string.IsNullOrWhiteSpace(capturedCode))
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => waitDialog.Close(true));
                }
            }
            catch
            {
            }
        });

        try
        {
            using var _ = Process.Start(new ProcessStartInfo(pendingSession.AuthorizationUrl) { UseShellExecute = true });
        }
        catch
        {
        }

        bool ok = await waitDialog.ShowDialog<bool>(owner);
        waitCts.Cancel();
        callbackListener.Stop();

        if (!ok || string.IsNullOrWhiteSpace(capturedCode))
        {
            runtime.CancelConnectorConsentFlow(pendingSession.SessionId);
            return null;
        }

        return await runtime.CompleteConnectorConsentFlowAsync(pendingSession.SessionId, capturedCode, capturedState);
    }

    // ==================== 7. Outbound Request Preview With External Citations ====================

    public static async Task ShowOutboundContextPreviewWithCitationsDialogAsync(
        Window owner,
        OutboundContextPreview preview)
    {
        var dialog = new ChatDialog("Outbound request context preview", width: 620, maxHeight: 680);

        var headerBadges = new WrapPanel { Orientation = Orientation.Horizontal };
        headerBadges.Children.Add(WorkspaceDialogs.CreateBadge(
            preview.IsPrivateThread ? "Private thread · isolated" : "Project thread",
            highlight: preview.IsPrivateThread));
        headerBadges.Children.Add(WorkspaceDialogs.CreateBadge(
            $"~{preview.EstimatedTokens:N0} tokens · {ChatAttachmentValidator.FormatSize(preview.EstimatedBytes)}"));
        dialog.AddControl(headerBadges);

        dialog.AddText($"Destination: {preview.DestinationLabel}");
        dialog.AddText(string.IsNullOrWhiteSpace(preview.IncludedInstructions)
            ? "Project instructions: (none included)"
            : $"Project instructions:\n{preview.IncludedInstructions}");

        string assetsSummary = preview.IncludedAssets.Count == 0
            ? "Included workspace assets: none"
            : "Included workspace assets:\n" + string.Join("\n",
                preview.IncludedAssets.Select(a => $"• [{a.DisplayLabel}] {a.FileName} ({ChatAttachmentValidator.FormatSize(a.ByteLength)})"));
        dialog.AddText(assetsSummary);

        var extList = preview.IncludedExternalResources ?? [];
        string extSummary = extList.Count == 0
            ? "Included external citations: none"
            : "Included external citations:\n" + string.Join("\n",
                extList.Select(c =>
                {
                    string rev = string.IsNullOrWhiteSpace(c.RemoteRevisionId) ? "" : $" · {c.RemoteRevisionId}";
                    return $"• [{c.ProviderLabel}] {c.Title}{rev} ({c.ResourceUri})";
                }));
        dialog.AddText(extSummary);

        string memoriesSummary = preview.IncludedMemories.Count == 0
            ? "Included memories: none"
            : "Included memories:\n" + string.Join("\n",
                preview.IncludedMemories.Select(m => $"• [{WorkspaceFormatters.FormatMemoryScope(m.Scope)}] {m.FactText} (source: {m.SourceLabel})"));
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

    private static Border BuildEmptyStateCard(string heading, string body)
    {
        var stack = new StackPanel { Spacing = 3 };
        stack.Children.Add(new TextBlock
        {
            Text = heading,
            FontWeight = FontWeight.SemiBold,
            FontSize = 12.5
        });
        stack.Children.Add(new TextBlock
        {
            Text = body,
            FontSize = 11.5,
            Foreground = MainWindow.Palette("SecondaryInk"),
            TextWrapping = TextWrapping.Wrap
        });

        return new Border
        {
            Background = MainWindow.Palette("Sidebar"),
            BorderBrush = MainWindow.Palette("Rule"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(13, 10),
            Child = stack
        };
    }

    private static Dictionary<string, string> ParseQueryStringSimple(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
            return map;

        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0)
                continue;
            string k = Uri.UnescapeDataString(part[..eq]);
            string v = Uri.UnescapeDataString(part[(eq + 1)..]);
            map[k] = v;
        }

        return map;
    }

    public static (string UnifiedDiff, int LinesAdded, int LinesRemoved) ComputeCloudWriteBackDiff(
        string title,
        ReadOnlySpan<byte> baseBytes,
        ReadOnlySpan<byte> proposedBytes)
    {
        string safeName = string.IsNullOrWhiteSpace(title) ? "document.txt" : Path.GetFileName(title.Trim());
        string diff = WorkDiffEngine.BuildUnifiedDiff(safeName, sourceExists: true, baseBytes, proposedBytes);
        int added = 0;
        int removed = 0;
        foreach (string line in diff.Split('\n'))
        {
            if (line.StartsWith("+", StringComparison.Ordinal) && !line.StartsWith("+++", StringComparison.Ordinal))
                added++;
            else if (line.StartsWith("-", StringComparison.Ordinal) && !line.StartsWith("---", StringComparison.Ordinal))
                removed++;
        }

        return (diff, added, removed);
    }

    private static IReadOnlyList<string> NormalizeScopes(IEnumerable<string>? scopes)
    {
        if (scopes is null)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (string raw in scopes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            foreach (string token in raw.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string norm = token.ToLowerInvariant();
                if (seen.Add(norm))
                    list.Add(norm);
            }
        }
        return list;
    }

    private static IReadOnlyList<string> ComputeMissingScopes(
        IReadOnlyList<string> currentScopes,
        IReadOnlyList<string> requiredScopes)
    {
        var currentSet = new HashSet<string>(currentScopes, StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        foreach (string req in requiredScopes)
        {
            if (!currentSet.Contains(req))
                missing.Add(req);
        }
        return missing;
    }
}
