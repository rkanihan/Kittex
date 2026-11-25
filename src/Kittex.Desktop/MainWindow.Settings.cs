using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Kittex.Core;

namespace Kittex.Desktop;

public partial class MainWindow
{
    private readonly List<ChatConnection> _connections = [];
    private readonly Dictionary<string, bool> _keyPresence = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IReadOnlyList<string>> _validatedModels = new(StringComparer.Ordinal);
    private bool _updatingConnectionPickers;
    private ChatConnection SelectedConnection =>
        (ConnectionPicker?.SelectedItem as ComboBoxItem)?.Tag as ChatConnection ?? DemoConnection;

    internal static string ProviderName(string provider) => provider switch
    {
        "openai" => "OpenAI API",
        "anthropic" => "Anthropic API",
        _ => "Local demo",
    };

    private static string AccountLabel(ChatConnection connection) =>
        connection.DisplayName == ProviderName(connection.Provider)
            ? connection.DisplayName
            : $"{connection.DisplayName} · {ProviderName(connection.Provider)}";

    private static ComboBoxItem PickerItem(string label, object value)
    {
        var item = new ComboBoxItem
        {
            Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis },
            Tag = value,
        };
        AutomationProperties.SetName(item, label);
        ToolTip.SetTip(item, label);
        return item;
    }

    private bool HasKey(string id) => _keyPresence.GetValueOrDefault(id);

    private void SetKeyPresence(string id, bool present)
    {
        _keyPresence[id] = present;
        if (!present)
            _validatedModels.Remove(id);
    }

    private async Task LoadConnectionsAsync()
    {
        try
        {
            var saved = await InStorageAsync(() => _store!.ListConnections());
            _connections.Clear();
            _connections.AddRange(saved);
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t read the saved API connections.", "settings", "read_failed");
        }

        RefreshConnectionPickers();
    }

    private void RememberConnection(ChatConnection connection)
    {
        _connections.RemoveAll(existing => existing.Id == connection.Id);
        _connections.Add(connection);
    }

    private IEnumerable<ChatConnection> OrderedConnections() =>
        _connections.OrderBy(AccountLabel, StringComparer.CurrentCultureIgnoreCase);

    private void RefreshConnectionPickers()
    {
        var selected = SelectedConnection.Id;
        _updatingConnectionPickers = true;
        try
        {
            ComboBoxItem? choice = null;
            ConnectionPicker.Items.Clear();
            foreach (var connection in OrderedConnections().Prepend(DemoConnection))
            {
                var item = PickerItem(AccountLabel(connection), connection);
                ConnectionPicker.Items.Add(item);
                if (connection.Id == selected)
                    choice = item;
            }

            ConnectionPicker.SelectedItem = choice ?? ConnectionPicker.Items[0];
            RefreshModelPicker();
        }
        finally
        {
            _updatingConnectionPickers = false;
        }
        RefreshControls();
    }

    private void RefreshModelPicker()
    {
        var connection = SelectedConnection;
        ToolTip.SetTip(ConnectionPicker, AccountLabel(connection));
        ModelPicker.Items.Clear();
        _validatedModels.TryGetValue(connection.Id, out var models);
        if (connection.Provider != "local")
        {
            var known = _connections
                .Where(account => account.Provider == connection.Provider && account.Model.Length > 0)
                .Select(account => account.Model)
                .Concat(models ?? [])
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            models = known;
        }

        ModelPicker.IsVisible = connection.Provider != "local" && models is { Count: > 1 }
            || (_validatedModels.ContainsKey(connection.Id) && models is { Count: > 0 });
        if (!ModelPicker.IsVisible)
            return;

        if (connection.Model.Length > 0 && !models!.Contains(connection.Model, StringComparer.Ordinal))
            models = new[] { connection.Model }.Concat(models!).ToArray();

        foreach (var model in models!)
        {
            var item = PickerItem(model, model);
            ModelPicker.Items.Add(item);
            if (model == connection.Model)
                ModelPicker.SelectedItem = item;
        }
        ModelPicker.PlaceholderText = "Choose model";
        ToolTip.SetTip(ModelPicker, connection.Model);
    }

    private void ConnectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingConnectionPickers)
            return;

        var connection = SelectedConnection;
        StartAction(async () =>
        {
            ClearNotice();
            if (connection.Provider != "local")
            {
                try
                {
                    SetKeyPresence(connection.Id, await InStorageAsync(() => WindowsCredentialStore.HasKey(connection.Id)));
                }
                catch (Exception)
                {
                    SetKeyPresence(connection.Id, false);
                    ShowNotice("Kittex couldn’t check this account’s API key in Windows Credential Manager.", "settings", "read_failed");
                }
            }

            _updatingConnectionPickers = true;
            try
            {
                RefreshModelPicker();
            }
            finally
            {
                _updatingConnectionPickers = false;
            }
        });
    }

    private void ModelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _updatingConnectionPickers || ModelPicker.SelectedItem is not ComboBoxItem { Tag: string model })
            return;

        var connection = SelectedConnection;
        if (model == connection.Model)
            return;

        StartAction(async () =>
        {
            try
            {
                RememberConnection(await InStorageAsync(() => _store!.SaveConnection(connection with { Model = model })));
            }
            finally
            {
                RefreshConnectionPickers();
            }
            FocusComposer();
        });
    }

    private async Task<IChatProvider?> PrepareProviderAsync(ChatConnection connection)
    {
        if (connection.Provider == "local")
            return _demo;

        string? key;
        try
        {
            key = await InStorageAsync(() => WindowsCredentialStore.ReadKey(connection.Id));
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t read the selected account’s API key. Check the key in Connections.", "settings", "read_failed");
            return null;
        }

        if (string.IsNullOrEmpty(key) || connection.Model.Length == 0)
        {
            SetKeyPresence(connection.Id, !string.IsNullOrEmpty(key));
            RefreshConnectionPickers();
            ShowNotice("Save an API key and select or enter a model in Connections before sending.");
            return null;
        }

        return connection.Provider switch
        {
            "openai" => new OpenAiChatProvider(_http, () => key),
            "anthropic" => new AnthropicChatProvider(_http, () => key),
            _ => throw new InvalidOperationException("Unsupported provider."),
        };
    }

    private void OpenSettings(object? sender, RoutedEventArgs e) => StartAction(ShowSettingsAsync);

    private async Task ShowSettingsAsync()
    {
        try
        {
            var imported = await InStorageAsync(() =>
            {
                if (!_store!.CanImportLegacyOpenAiConnection() || !WindowsCredentialStore.HasKey(ChatStore.LegacyOpenAiConnectionId))
                    return false;
                _store.ImportLegacyOpenAiConnection();
                return true;
            });
            if (imported)
                await LoadConnectionsAsync();
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t check for an existing OpenAI configuration.", "settings", "import_failed");
        }

        var selectedId = SelectedConnection.Id;
        while (!_closing)
        {
            var dialog = new ChatDialog("Connections");
            dialog.AddText("OpenAI and Anthropic charge the selected API account. Windows Credential Manager stores each account’s key.");
            var accounts = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, PlaceholderText = "No API accounts saved" };
            AutomationProperties.SetName(accounts, "Saved API accounts");
            foreach (var connection in OrderedConnections())
            {
                var item = PickerItem(AccountLabel(connection), connection);
                accounts.Items.Add(item);
                if (connection.Id == selectedId)
                    accounts.SelectedItem = item;
            }

            if (accounts.SelectedItem is null && accounts.Items.Count > 0)
                accounts.SelectedIndex = 0;
            accounts.IsEnabled = accounts.Items.Count > 0;
            dialog.AddField("Saved accounts", accounts);
            var remove = dialog.AddButton("Remove account");
            var edit = dialog.AddButton("Edit account");
            dialog.AddCancel("Close");
            var add = dialog.AddButton("Add account", primary: true);
            remove.IsEnabled = edit.IsEnabled = accounts.SelectedItem is not null;
            accounts.SelectionChanged += (_, _) => remove.IsEnabled = edit.IsEnabled = accounts.SelectedItem is not null;
            remove.Click += (_, _) => dialog.Close("remove");
            edit.Click += (_, _) => dialog.Close("edit");
            add.Click += (_, _) => dialog.Close("add");
            dialog.Opened += (_, _) => (accounts.IsEnabled ? (Control)accounts : add).Focus();
            var operation = await dialog.ShowDialog<string?>(this);
            var selected = (accounts.SelectedItem as ComboBoxItem)?.Tag as ChatConnection;
            selectedId = selected?.Id;

            switch (operation)
            {
                case "add":
                    selectedId = (await EditConnectionAsync(null))?.Id ?? selectedId;
                    break;
                case "edit" when selected is not null:
                    await EditConnectionAsync(selected);
                    break;
                case "remove" when selected is not null:
                    await RemoveConnectionAsync(selected);
                    break;
                default:
                    return;
            }
        }
    }

    private async Task<ChatConnection?> EditConnectionAsync(ChatConnection? current)
    {
        var keyReadFailed = false;
        if (current is { } existing)
        {
            try
            {
                SetKeyPresence(existing.Id, await InStorageAsync(() => WindowsCredentialStore.HasKey(existing.Id)));
            }
            catch (Exception)
            {
                keyReadFailed = true;
                SetKeyPresence(existing.Id, false);
            }
            RefreshConnectionPickers();
        }

        if (_closing)
            return null;

        var dialog = new ChatDialog(current is null ? "Add API account" : "Edit API account");
        var provider = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch };
        provider.Items.Add(PickerItem("OpenAI API", "openai"));
        provider.Items.Add(PickerItem("Anthropic API", "anthropic"));
        provider.SelectedIndex = current?.Provider == "anthropic" ? 1 : 0;
        string SelectedProvider() => (string)((ComboBoxItem)provider.SelectedItem!).Tag!;
        var name = new TextBox { Text = current?.DisplayName, MaxLength = 80, PlaceholderText = "For example, Personal or Work" };
        var key = new TextBox { PasswordChar = '●', MaxLength = 1200 };
        var workspace = new TextBox { Text = current?.WorkspaceId, MaxLength = 256, PlaceholderText = "For keys that span workspaces" };
        var model = new TextBox { Text = current?.Model, MaxLength = 200, PlaceholderText = "Choose or enter a model ID" };
        var models = new ComboBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, PlaceholderText = "Choose a discovered model" };
        AutomationProperties.SetName(provider, "Provider");
        AutomationProperties.SetName(name, "Account name");
        AutomationProperties.SetName(key, "API key");
        AutomationProperties.SetName(workspace, "Anthropic workspace ID");
        AutomationProperties.SetName(model, "Model ID");
        AutomationProperties.SetName(models, "Discovered models");
        dialog.AddField("Provider", provider);
        dialog.AddField("Account name", name);
        dialog.AddField("API key", key);
        var workspaceField = dialog.AddField("Workspace ID (optional)", workspace);
        dialog.AddField("Model ID", model);
        var modelField = dialog.AddField("Discovered models", models);
        var message = dialog.AddText("");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);

        var pending = false;
        var discovered = current is null ? null : _validatedModels.GetValueOrDefault(current.Id);
        var removeKey = dialog.AddButton("Remove key");
        var validate = dialog.AddButton("Validate & list models");
        var cancel = dialog.AddCancel();
        var save = dialog.AddButton("Save account", primary: true);

        string EnteredKey() => (key.Text ?? "").Trim();
        string? WorkspaceId() => SelectedProvider() == "anthropic" && !string.IsNullOrWhiteSpace(workspace.Text)
            ? workspace.Text.Trim() : null;

        bool StoredKey() => current is not null && HasKey(current.Id);

        void UpdateEditor()
        {
            var hasKey = StoredKey();
            provider.IsEnabled = !pending && current is null;
            name.IsEnabled = key.IsEnabled = workspace.IsEnabled = model.IsEnabled = models.IsEnabled = !pending;
            workspaceField.IsVisible = SelectedProvider() == "anthropic";
            modelField.IsVisible = discovered is { Count: > 0 };
            key.PlaceholderText = hasKey ? "Key saved. Enter a key to replace it." : "Enter the account’s API key";
            removeKey.IsVisible = current is not null;
            removeKey.IsEnabled = !pending && current is not null && (hasKey || keyReadFailed);
            validate.IsEnabled = !pending && (hasKey || EnteredKey().Length > 0);
            cancel.IsEnabled = save.IsEnabled = !pending;
        }

        void Report(string text)
        {
            message.Text = text;
            message.IsVisible = text.Length > 0;
        }

        void FillModels(IReadOnlyList<string>? catalog)
        {
            discovered = catalog;
            models.Items.Clear();
            foreach (var id in catalog ?? [])
                models.Items.Add(PickerItem(id, id));
            UpdateEditor();
        }

        void OnDestinationChanged()
        {
            var usingStoredAccount = current is not null && EnteredKey().Length == 0 && WorkspaceId() == current.WorkspaceId;
            var catalog = usingStoredAccount ? _validatedModels.GetValueOrDefault(current!.Id) : null;
            FillModels(catalog);
            Report(catalog is null ? "" : "Account validated for this session. Choose a discovered model or enter a model ID.");
        }

        bool CheckCredentialInputs()
        {
            if (EnteredKey().Any(character => character is < '!' or > '~'))
            {
                Report("Enter an API key without spaces, line breaks, or non-ASCII characters.");
                key.Focus();
                return false;
            }

            if (WorkspaceId() is { } workspaceId && workspaceId.Any(c => c is < '!' or > '~'))
            {
                Report("Enter a workspace ID without spaces.");
                workspace.Focus();
                return false;
            }
            return true;
        }

        FillModels(discovered);
        Report(keyReadFailed ? "Kittex couldn’t read the saved key from Windows Credential Manager."
            : discovered is not null ? "Account validated for this session." : "");
        provider.SelectionChanged += (_, _) => OnDestinationChanged();
        workspace.TextChanged += (_, _) => OnDestinationChanged();
        key.TextChanged += (_, _) => OnDestinationChanged();
        models.SelectionChanged += (_, _) =>
        {
            if (models.SelectedItem is ComboBoxItem { Tag: string selected })
                model.Text = selected;
        };
        dialog.Closing += (_, args) => args.Cancel |= pending;
        dialog.Opened += (_, _) => name.Focus();

        validate.Click += async (_, _) =>
        {
            if (!CheckCredentialInputs())
                return;

            pending = true;
            var enteredKey = EnteredKey();
            var workspaceId = WorkspaceId();
            var usingSaved = current is not null && enteredKey.Length == 0 && workspaceId == current.WorkspaceId;
            if (usingSaved)
                _validatedModels.Remove(current!.Id);
            FillModels(null);
            Report($"Checking the key and fetching models from {ProviderName(SelectedProvider())}…");
            try
            {
                var apiKey = enteredKey.Length > 0 ? enteredKey
                    : current is not null ? await InStorageAsync(() => WindowsCredentialStore.ReadKey(current.Id)) : null;
                if (string.IsNullOrEmpty(apiKey))
                {
                    if (current is not null)
                        SetKeyPresence(current.Id, false);
                    Report("Enter an API key to validate this account.");
                    return;
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var catalog = await ProviderModelCatalog.ListAsync(_http, SelectedProvider(), apiKey, timeout.Token, workspaceId);
                if (usingSaved)
                    _validatedModels[current!.Id] = catalog;
                FillModels(catalog);
                Report(catalog.Count > 0
                    ? "Key validated. Choose a discovered model or enter a model ID."
                    : "Key validated. The provider returned no models. Enter a model ID if you know one.");
            }
            catch (ProviderServiceException error)
            {
                Report(error.Message + " You can enter a model ID manually.");
                RecordDiagnostic("catalog", error.Kind.ToString());
            }
            catch (OperationCanceledException)
            {
                Report("Model discovery timed out. Try again or enter a model ID manually.");
                RecordDiagnostic("catalog", "timeout");
            }
            catch (Exception)
            {
                Report("Kittex couldn’t check this key or fetch models. Try again or enter a model ID manually.");
                RecordDiagnostic("catalog", "read_failed");
            }
            finally
            {
                pending = false;
                UpdateEditor();
                RefreshConnectionPickers();
            }
        };

        removeKey.Click += async (_, _) =>
        {
            if (current is not { } account || !await ConfirmKeyRemovalAsync(dialog, account))
                return;
            pending = true;
            UpdateEditor();
            try
            {
                await InStorageAsync(() => WindowsCredentialStore.RemoveKey(account.Id));
                SetKeyPresence(account.Id, false);
                keyReadFailed = false;
                key.Clear();
                FillModels(null);
                Report("API key removed from Windows Credential Manager.");
            }
            catch (Exception)
            {
                Report("Kittex couldn’t remove the API key from Windows Credential Manager.");
                RecordDiagnostic("settings", "remove_key_failed");
            }
            finally
            {
                pending = false;
                UpdateEditor();
                RefreshConnectionPickers();
            }
        };

        save.Click += async (_, _) =>
        {
            var enteredName = (name.Text ?? "").Trim();
            var modelId = (model.Text ?? "").Trim();
            var enteredKey = EnteredKey();
            var workspaceId = WorkspaceId();
            if (enteredName.Length == 0)
            {
                Report("Enter a name that identifies this account.");
                name.Focus();
                return;
            }
            if (_connections.Any(account => account.Id != current?.Id && account.Provider == SelectedProvider()
                && string.Equals(account.DisplayName, enteredName, StringComparison.OrdinalIgnoreCase)))
            {
                Report("Use a different name for this provider’s account.");
                name.Focus();
                return;
            }
            if (modelId.Any(character => !char.IsAsciiLetterOrDigit(character) && !".:_-/".Contains(character)))
            {
                Report("Enter a model ID without spaces.");
                model.Focus();
                return;
            }
            if (!CheckCredentialInputs())
                return;

            var catalog = discovered;
            var saved = false;
            pending = true;
            UpdateEditor();
            try
            {
                if (current is null)
                {
                    var connection = new ChatConnection(Guid.NewGuid().ToString("N"), enteredName, modelId, SelectedProvider(), WorkspaceId: workspaceId);
                    current = await InStorageAsync(() => _store!.SaveConnection(connection));
                    RememberConnection(current);
                }
                else if (enteredKey.Length > 0)
                {
                    // Record the new billing revision first, so even a partially applied edit requires review.
                    var connection = current;
                    current = await InStorageAsync(() => _store!.AdvanceCredentialRevision(connection.Id));
                    RememberConnection(current);
                }

                if (enteredKey.Length > 0)
                {
                    var id = current.Id;
                    _validatedModels.Remove(id);
                    await InStorageAsync(() => WindowsCredentialStore.SaveKey(id, enteredKey));
                    SetKeyPresence(id, true);
                    keyReadFailed = false;
                    key.Clear();
                }

                var updated = current with { DisplayName = enteredName, Model = modelId, WorkspaceId = workspaceId };
                if (current.WorkspaceId != workspaceId)
                    _validatedModels.Remove(current.Id);
                if (current != updated)
                    current = await InStorageAsync(() => _store!.SaveConnection(updated));

                RememberConnection(current);
                if (catalog is not null)
                    _validatedModels[current.Id] = catalog;
                saved = true;
            }
            catch (Exception)
            {
                Report("Kittex couldn’t finish saving the account. Check Windows Credential Manager and profile access, then retry.");
                RecordDiagnostic("settings", "write_failed");
            }
            finally
            {
                pending = false;
                UpdateEditor();
                RefreshConnectionPickers();
            }

            if (saved)
            {
                RecordDiagnostic("settings", "saved");
                ClearNotice();
                dialog.Close(current);
            }
        };

        try
        {
            return await dialog.ShowDialog<ChatConnection?>(this) ?? current;
        }
        finally
        {
            key.Clear();
        }
    }

    private static async Task<bool> ConfirmKeyRemovalAsync(Window owner, ChatConnection connection)
    {
        var dialog = new ChatDialog("Remove API key?");
        dialog.AddText($"Remove the saved key for {AccountLabel(connection)} from Windows Credential Manager.");
        dialog.AddCancel();
        var remove = dialog.AddButton("Remove key", primary: true);
        remove.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(owner);
    }

    private async Task RemoveConnectionAsync(ChatConnection connection)
    {
        var dialog = new ChatDialog("Remove API account?");
        dialog.AddText($"Remove {AccountLabel(connection)} and its saved API key from this Kittex profile.");
        dialog.AddCancel();
        var remove = dialog.AddButton("Remove account", primary: true);
        remove.Click += (_, _) => dialog.Close(true);
        if (!await dialog.ShowDialog<bool>(this))
            return;

        try
        {
            var selected = SelectedConnection.Id == connection.Id;
            await InStorageAsync(() => WindowsCredentialStore.RemoveKey(connection.Id));
            SetKeyPresence(connection.Id, false);
            await InStorageAsync(() => _store!.DeleteConnection(connection.Id));
            _connections.RemoveAll(account => account.Id == connection.Id);
            _keyPresence.Remove(connection.Id);
            ShowNotice(selected ? "Account removed. Local demo is selected." : "Account removed.");
            RecordDiagnostic("settings", "account_removed");
        }
        catch (Exception)
        {
            ShowNotice("Kittex couldn’t finish removing the account. Check Windows Credential Manager and profile access, then retry.",
                "settings", "remove_account_failed");
        }
        finally
        {
            RefreshConnectionPickers();
        }
    }
}
